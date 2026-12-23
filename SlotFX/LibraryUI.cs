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
            libraryNote=failed.Length==0?ImportText($"已导入 {count} 个包。在特效栏（/slotfx fx）选择「作品库」，脚印可在「特效脚印」中选择。",
                $"已匯入 {count} 個套件。在特效欄（/slotfx fx）選擇「作品庫」，腳印可在「特效腳印」中選擇。",
                $"Imported {count}. Find effects in /slotfx fx > Library and prints under Footprints."):
                ImportText($"导入 {count} 个，失败 {failed.Length} 个。",$"匯入 {count} 個，失敗 {failed.Length} 個。",
                    $"{count} imported, {failed.Length} failed.")+" "+failed[0];
            foreach(string error in failed)Report("PMP · "+error);
        }else if(job.Exception!=null){
            libraryNote=ImportText("导入失败，请检查 PMP 文件。","匯入失敗，請檢查 PMP 檔案。","Import failed. Check the PMP file.");
            Report("PMP · "+job.Exception.GetBaseException().Message);
        }
    }
    private void SaveSource(string directory,string skin){
        if(config.StandaloneWardrobe){config.StandaloneFolder=directory;config.StandaloneConfigured=true;}
        else config.ModDirectory=directory;
        if(config.WardrobeSkin!=skin)config.WardrobePalette=null;
        if(skin==""&&directory!=room.ObservedFolder)config.WardrobeSkeleton="";
        config.WardrobeSkin=skin;
        folderInput=directory;
        room.SwitchSource();feet.Reset();saved=false;saveAt=clock.Elapsed.TotalSeconds+.35;
        libraryNote="";
    }
    private void DrawModFolders(float em){
        Divider();
        Pane("###localLibrary",new(0,0),()=>{
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(ImportText("本地导入","本機匯入","Local import"));
            ImGui.SameLine();
            if(ImGui.Checkbox(ImportText("独立试穿","獨立試穿","Standalone mode")+"###standalone",ref config.StandaloneWardrobe)){
                if(config.StandaloneWardrobe&&!config.StandaloneConfigured&&config.StandaloneFolder=="")
                    config.StandaloneFolder=config.ModDirectory.Length>0?config.ModDirectory:room.ObservedFolder;
                SaveSource(room.LibraryDirectory,config.WardrobeSkin);
            }
            Tip(ImportText("试衣间和脚印只读本地文件。可直接导入 PMP，或指定模组目录。",
                "試衣間與腳印只讀取本機檔案。可直接匯入 PMP，或指定模組目錄。",
                "Use local files for outfits and footprints. Import PMPs or choose a mod folder."));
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
            float folderButton=Math.Min(9*em,(ImGui.GetContentRegionAvail().X-ImGui.GetStyle().ItemSpacing.X)*.5f);
            if(ImGui.Button(ImportText("使用目录","使用目錄","Use folder")+"###useFolder",new(folderButton,0))){
                var input=folderInput.Trim().Trim('"');
                if(input.Length==0||ValidLibrary(input))SaveSource(input,"");
                else libraryNote=ImportText("请选择包含模组文件夹的本地目录。","請選擇包含模組資料夾的本機目錄。","Choose a local folder containing mod directories.");
            }
            ImGui.SameLine();
            if(ImGui.Button((config.StandaloneWardrobe?ImportText("仅已导入","僅已匯入","Imports only"):ImportText("自动读取","自動讀取","Automatic"))+"###autoFolder",new(folderButton,0)))
                SaveSource("","");
            Divider();
            Line(ImportText("身体与皮肤","身體與皮膚","Body and skin"));
            var mods=room.Index.Skins;
            int pick=Array.FindIndex(mods,x=>x.Id==room.EditingSkin);
            string normal=!config.StandaloneWardrobe&&pen.Connected&&config.ModDirectory==""?ImportText("跟随本人收藏集","跟隨本人收藏集","My collection"):
                ImportText("游戏默认","遊戲預設","Game default");
            string label=pick>=0?mods[pick].Name:normal;
            if(DropDown("###wardrobeSkin",label,-1,mods.Select((m,i)=>(i,Fit(m.Name,ImGui.GetContentRegionAvail().X-3*em)+"###skin"+i))
                .Prepend((-1,normal)),ref pick))
            {
                var body=room.CopyBody();
                body.Skin=pick<0?null:new(){Source=mods[pick].Id};
                room.ApplyBody(body);
            }
            Tip(T("只给缺少身体材质的衣服补充皮肤。","Only fills missing body materials on clothing."));
            if(pick>=0&&room.EditingSkin==mods[pick].Id)SkinChoices(mods[pick],em);
            var skeletons=room.Index.Skeletons;
            if(skeletons.Length!=0||room.EditingSkeleton!=""){
                Line(ImportText("身体骨架","身體骨架","Body skeleton"));
                int selected=Array.FindIndex(skeletons,x=>x.Id==room.EditingSkeleton);
                var game=ImportText("游戏默认","遊戲預設","Game default");
                if(DropDown("###wardrobeSkeleton",selected>=0?skeletons[selected].Name:game,-1,
                    skeletons.Select((m,i)=>(i,Fit(m.Name,ImGui.GetContentRegionAvail().X-3*em)+"###skeleton"+i))
                        .Prepend((-1,game)),ref selected)){
                    var body=room.CopyBody();
                    body.Skeleton=selected<0?"":skeletons[selected].Id;
                    room.ApplyBody(body);
                }
                Tip(T("缺少附加骨骼时，按所选骨架跟随上级关节。","Use the selected skeleton’s parent joints for missing bones."));
            }
            bool motion=config.WardrobeMotion;
            if(ImGui.Checkbox(ImportText("衣饰摆动（实验）","衣飾擺動（實驗）","Cloth motion (experimental)")+"###clothMotion",ref motion)){
                room.SetMotion(motion);
                saved=false;saveAt=clock.Elapsed.TotalSeconds+.35;
            }
            Tip(T("只给带简易物理骨骼的衣饰补摆动。合影时暂停。","Simulate supported accessory chains when their bones are missing. Paused in GPose."));
            if(motion&&room.Worn.Count!=0&&!room.Loading)
                Line(room.MotionChains==0?T("这套衣饰没有可用的摆动骨骼","No supported motion on this outfit."):
                    T($"摆动骨链 {room.MovingChains}/{room.MotionChains}",$"Active chains {room.MovingChains}/{room.MotionChains}"));
            Divider();
            if(room.Error!=null)Line(T(room.Error,"Check the selected mod folder."));
            else if(room.Index.ExternalUnavailable)Line(T("外部目录不可用，已显示本地导入。","External folder unavailable. Showing local imports."));
            if(!room.Scanning)Line(ImportText($"可选 {room.Index.Parts.Length} 件 · 脚印 {room.Index.Footprints.Length} 款",
                $"可選 {room.Index.Parts.Length} 件 · 腳印 {room.Index.Footprints.Length} 款",
                $"{room.Index.Parts.Length} pieces · {room.Index.Footprints.Length} footprints"));
        },false);
    }
    private void SkinChoices(LocalMod skin,float em){
        if(!skin.Groups.Any(OutfitBody.HasChoices))return;
        if(ImGui.SmallButton(T("皮肤选项","Skin options")+"###bodyOptions"))ImGui.OpenPopup("###bodyPalette");
        ImGui.SetNextWindowSizeConstraints(new(20*em,5*em),new(34*em,22*em));
        if(!ImGui.BeginPopup("###bodyPalette"))return;
        try{
            var body=room.CopyBody();
            var link=body.Skin!;
            ImGui.TextUnformatted(Fit(skin.Name,19*em));
            ImGui.SameLine();
            if(ImGui.SmallButton(T("完成","Done")+"###finishSkin"))ImGui.CloseCurrentPopup();
            if(ImGui.SmallButton(T("恢复默认选项","Restore defaults")+"###resetSkin")){
                link.Options.Clear();room.ApplyBody(body);
            }
            Divider();
            bool changed=false;
            foreach(var group in skin.Groups.Where(OutfitBody.HasChoices)){
                var ids=OutfitBody.Choices(group,link);
                if(LinkOptions(group,ids,em)){link.Options[group.Id]=ids;changed=true;}
            }
            if(changed)room.ApplyBody(body);
        }finally{ImGui.EndPopup();}
    }
    private static bool ValidLibrary(string input){
        try{return Path.IsPathFullyQualified(input)&&!input.StartsWith('\\')&&!input.AsSpan(2).Contains(':')&&
            Directory.Exists(input)&&!File.GetAttributes(input).HasFlag(FileAttributes.ReparsePoint);}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException){return false;}
    }
}
