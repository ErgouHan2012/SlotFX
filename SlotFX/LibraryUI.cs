using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using SlotFX.Wardrobe;

namespace SlotFX;

public sealed partial class Plugin
{
    private string folderInput="",pmpInput="",libraryNote="";
    private FileDialogManager? picker;
    private Task<(string[] Ids,string[] Failures)>? importing;
    private void ImportFiles(IEnumerable<string> paths){
        if(importing!=null||importRemoval!=null)return;
        var files=paths.Select(p=>p.Trim().Trim('"')).Where(p=>p.Length>0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToArray();
        if(files.Length==0)return;
        try{
            string folder=pi.GetPluginConfigDirectory();
            var token=cancel.Token;
            libraryNote=importNote="";
            importing=Task.Run(()=>{
                var ids=new List<string>();
                var errors=new List<string>();
                foreach(string file in files){
                    token.ThrowIfCancellationRequested();
                    try{
                        string path=IndependentLibrary.Import(folder,file,token);
                        ids.Add(ModLibrary.ReadMetadata(path,token).Id);
                    }
                    catch(Exception e)when(e is not OperationCanceledException and not OutOfMemoryException){
                        errors.Add(Path.GetFileName(file)+" · "+e.GetBaseException().Message);
                    }
                }
                return (ids.ToArray(),errors.ToArray());
            },token);
            _=importing.ContinueWith(t=>{_=t.Exception;},CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }catch(Exception){libraryNote=ImportText("无法创建本地模组目录。","無法建立本機模組目錄。","Cannot create the local mod folder.");}
    }
    private void BrowseMods(bool pmp){
        try{
            picker??=new FileDialogManager();
            if(pmp)picker.OpenFileDialog(ImportText("选择 PMP 文件","選擇 PMP 檔案","Choose PMP files"),"PMP{.pmp,.PMP}",(ok,files)=>{
                if(ok&&!disposed)ImportFiles(files);
            },32,null,true);
            else picker.OpenFolderDialog(ImportText("选择模组目录","選擇模組目錄","Choose mod folder"),(ok,path)=>{
                if(ok&&!disposed)folderInput=path;
            },ValidLibrary(folderInput)?folderInput:null,true);
        }catch(Exception){
            picker=null;
            libraryNote=ImportText("也可以直接粘贴路径。","也可以直接貼上路徑。","You can also paste a path.");
        }
    }
    private void PollImport(){
        PollImportRemoval();
        if(importing is not {IsCompleted:true} job)return;
        importing=null;
        if(job.IsCompletedSuccessfully){
            var (ids,failed)=job.Result;
            int count=ids.Length;
            if(count!=0){
                pmpInput="";
                // A deleted or previously hidden copy can be imported again.
                if(config.DisabledImports.RemoveAll(id=>ids.Contains(id,StringComparer.Ordinal))!=0)SaveImportSettings();
                room.ImportsAdded();
            }
            libraryNote=failed.Length==0?ImportText($"已导入 {count} 个包。在特效栏（/slotfx fx）的「作品库」中选择作品。",
                $"已匯入 {count} 個套件。在特效欄（/slotfx fx）的「作品庫」中選擇作品。",
                $"Imported {count}. Find effects in /slotfx fx > Library."):
                ImportText($"导入 {count} 个，失败 {failed.Length} 个。",$"匯入 {count} 個，失敗 {failed.Length} 個。",
                    $"{count} imported, {failed.Length} failed.")+" "+failed[0];
            foreach(string error in failed)Report("PMP · "+error);
        }else if(job.Exception!=null){
            libraryNote=ImportText("导入失败，请检查 PMP 文件。","匯入失敗，請檢查 PMP 檔案。","Import failed. Check the PMP file.");
            Report("PMP · "+job.Exception.GetBaseException().Message);
        }
    }
    private void SaveSource(string directory){
        if(config.StandaloneWardrobe){config.StandaloneFolder=directory;config.StandaloneConfigured=true;}
        else config.ModDirectory=directory;
        folderInput=directory;
        room.SwitchSource();SaveImportSettings();
        libraryNote="";
    }
    private void DrawModFolders(float em){
        Divider();
        Pane("###localLibrary",new(0,0),()=>{
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(ImportText("本地导入","本機匯入","Local import"));
            ImGui.SameLine();
            if(ImGui.Checkbox(ImportText("仅本地来源","僅本機來源","Local sources only")+"###standalone",ref config.StandaloneWardrobe)){
                if(config.StandaloneWardrobe&&!config.StandaloneConfigured&&config.StandaloneFolder=="")
                    config.StandaloneFolder=config.ModDirectory.Length>0?config.ModDirectory:room.ObservedFolder;
                SaveSource(room.LibraryDirectory);
            }
            Tip(ImportText("特效栏只读取已导入的 PMP 和下方指定的目录。",
                "特效欄只讀取已匯入的 PMP 和下方指定的目錄。",
                "The effects panel will use imported PMPs and the mod folder below."));
            float refresh=7*em;
            if(ImGui.GetContentRegionAvail().X>=24*em)
                ImGui.SameLine(ImGui.GetCursorPosX()+ImGui.GetContentRegionAvail().X-refresh);
            if(ImGui.Button(ImportText("刷新模组","重新整理","Refresh")+"###refreshMods",new(refresh,0)))room.Scan();
            ImportManager(em);
            if(importRemoval!=null)Line(RemovalStatus());
            else if(importing!=null)Line(ImportText("正在导入…","正在匯入…","Importing…"));
            else{
                bool wrap=ImGui.GetContentRegionAvail().X<23*em;
                if(Accent(ImportText("选择 PMP 导入","選擇 PMP 匯入","Import PMPs")+"###choosePmp",new(wrap?-1:9*em,0)))BrowseMods(true);
                Tip(ImportText("支持多选，只导入 SlotFX。","支援多選，只匯入 SlotFX。","Select multiple files. Only imports to SlotFX."));
                if(!wrap)ImGui.SameLine();
                ImGui.SetNextItemWidth(Math.Max(4*em,ImGui.GetContentRegionAvail().X-5*em));
                ImGui.InputTextWithHint("###importPmp",ImportText("或粘贴 .pmp 文件路径","或貼上 .pmp 檔案路徑","Or paste a .pmp file path"),ref pmpInput,1024);
                ImGui.SameLine();
                if(ImGui.Button(ImportText("导入","匯入","Import")+"###installPmp",new(-1,0)))ImportFiles([pmpInput]);
                if(libraryNote!="")Line(libraryNote);
            }
            Divider();
            Line(ImportText("已解包的模组目录","已解壓縮的模組目錄","Unpacked mod library"));
            ImGui.SetNextItemWidth(Math.Max(4*em,ImGui.GetContentRegionAvail().X-6.5f*em));
            ImGui.InputTextWithHint("###modFolder",config.StandaloneWardrobe?ImportText("留空只读已导入的 PMP","留空只讀取已匯入的 PMP","Blank for imported PMPs only"):
                ImportText("留空自动读取 Penumbra 目录","留空自動讀取 Penumbra 目錄","Blank uses the Penumbra directory"),ref folderInput,1024);
            ImGui.SameLine();
            if(ImGui.Button(ImportText("浏览","瀏覽","Browse")+"###browseFolder",new(-1,0)))BrowseMods(false);
            float folderButton=(ImGui.GetContentRegionAvail().X-ImGui.GetStyle().ItemSpacing.X)*.5f;
            if(ImGui.Button(ImportText("使用目录","使用目錄","Use folder")+"###useFolder",new(folderButton,0))){
                var input=folderInput.Trim().Trim('"');
                if(input.Length==0||ValidLibrary(input))SaveSource(input);
                else libraryNote=ImportText("请选择包含模组文件夹的本地目录。","請選擇包含模組資料夾的本機目錄。","Choose a local folder containing mod directories.");
            }
            ImGui.SameLine();
            if(ImGui.Button((config.StandaloneWardrobe?ImportText("仅已导入","僅已匯入","Imports only"):ImportText("自动读取","自動讀取","Automatic"))+"###autoFolder",new(-1,0)))
                SaveSource("");
            if(room.Error!=null||room.Index.ExternalUnavailable||room.Scanning)Divider();
            if(room.Error!=null)Line(T(room.Error,"Check the selected mod folder."));
            else if(room.Index.ExternalUnavailable)Line(T("外部目录不可用，已显示本地导入。","External folder unavailable. Showing local imports."));
            if(room.Scanning)Line(ImportText("正在刷新作品库…","正在重新整理作品庫…","Refreshing library…"));
        },false);
    }
    private static bool ValidLibrary(string input){
        try{return Path.IsPathFullyQualified(input)&&!input.StartsWith('\\')&&!input.AsSpan(2).Contains(':')&&
            Directory.Exists(input)&&!File.GetAttributes(input).HasFlag(FileAttributes.ReparsePoint);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException){return false;}
    }
}
