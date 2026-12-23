using Dalamud.Bindings.ImGui;
using SlotFX.Wardrobe;

namespace SlotFX;

public sealed partial class Plugin
{
    private string importQuery="";
    private LocalMod? confirmImport;
    private string ImportText(string cn,string tw,string en)=>english?en:Traditional?tw:cn;

    private void ImportManager(float em){
        var list=room.Index.Imports;
        float gap=ImGui.GetStyle().ItemSpacing.X;
        float width=ImGui.GetContentRegionAvail().X;
        float manage=Math.Min(10*em,(width-gap)*.45f);
        string label=ImportText($"已导入 {list.Length}",$"已匯入 {list.Length}",$"Imports {list.Length}");
        if(ImGui.Button(label+"###myImports",new(manage,0))){
            importQuery=importNote="";confirmImport=null;
            ImGui.OpenPopup("###localPackages");
        }
        Tip(ImportText("管理 SlotFX 本地副本。","管理 SlotFX 本機副本。","Manage local SlotFX copies."));
        if(width-manage-gap>=10.5f*em)ImGui.SameLine();
        if(ImGui.Button(ImportText("打开本地目录","開啟本機目錄","Open local folder")+"###openLocalMods",new(-1,0)))
            OpenImportFolder();
        Tip(ImportText("打开 SlotFX 存放已导入 PMP 的 LocalMods 目录。","開啟 SlotFX 儲存已匯入 PMP 的 LocalMods 目錄。",
            "Open the SlotFX LocalMods folder containing unpacked PMPs."));
        var size=Vector2.Min(new(35*em,21*em),ImGui.GetIO().DisplaySize-new Vector2(32));
        ImGui.SetNextWindowSize(Vector2.Max(new(260,192),size),ImGuiCond.Always);
        if(!ImGui.BeginPopup("###localPackages"))return;
        try{
            if(confirmImport is {} target){
                // Rebuilding the list invalidates the selection even if the same
                // row index now happens to point at a package with the same name.
                if(ImportAvailable(target)){ConfirmImportDelete(target,em);return;}
                confirmImport=null;
                importNote=ImportText("列表已变化，请重新选择。","清單已變更，請重新選擇。","The list changed. Select the package again.");
            }
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(ImportText("已导入的模组","已匯入的模組","Imported mods"));
            ImGui.SameLine(ImGui.GetCursorPosX()+ImGui.GetContentRegionAvail().X-5*em);
            if(ImGui.Button(ImportText("完成","完成","Done")+"###doneImports",new(-1,0)))ImGui.CloseCurrentPopup();
            if(importRemoval!=null)Line(RemovalStatus());
            else if(importNote.Length!=0)Line(importNote);
            if(list.Length==0){
                if(importRemoval==null)Line(ImportText("还没有导入 PMP。","尚未匯入 PMP。","No PMPs imported."));
                return;
            }
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("###importFilter",ImportText("搜索模组或作者","搜尋模組或作者","Search mods or authors"),ref importQuery,140);
            string query=importQuery.Trim();
            Pane("###localPackagesList",Vector2.Zero,()=>{
                int matches=0;
                for(int i=0;i<list.Length;i++){
                    var mod=list[i];
                    if(query.Length!=0&&!mod.Name.Contains(query,StringComparison.OrdinalIgnoreCase)&&
                        !mod.Author.Contains(query,StringComparison.OrdinalIgnoreCase))continue;
                    if(matches++>0)ImGui.Separator();
                    bool duplicate=i>0&&string.Equals(list[i-1].Name,mod.Name,StringComparison.OrdinalIgnoreCase)||
                        i+1<list.Length&&string.Equals(list[i+1].Name,mod.Name,StringComparison.OrdinalIgnoreCase);
                    ImportRow(mod,i,em,duplicate);
                }
                if(matches==0)Line(ImportText("未找到匹配的模组。","找不到符合的模組。","No matching imports."));
            },false);
        }finally{ImGui.EndPopup();}
    }

    private void ImportRow(LocalMod mod,int i,float em,bool duplicate){
        string used=ImportUse(mod.Id);
        bool on=!config.DisabledImports.Contains(mod.Id);
        bool blocked=ImportsBusy||used.Length!=0;
        float button=5.9f*em;
        float width=ImGui.GetContentRegionAvail().X;
        float gap=ImGui.GetStyle().ItemSpacing.X;
        bool compact=width<15*em;
        float nameWidth=(compact?width:width-gap-button)-ImGui.GetFrameHeight()-gap;
        if(blocked)ImGui.BeginDisabled();
        try{
            string title=Fit(mod.Name,nameWidth);
            if(ImGui.Checkbox(title+"###import"+i,ref on))EnableImport(mod,on);
            Tip(mod.Name+"\n"+mod.Author+"\n"+mod.Folder);
            if(!compact)ImGui.SameLine(ImGui.GetCursorPosX()+width-button);
            if(LocalPackageFiles.IsPackageName(Path.GetFileName(mod.Folder))){
                if(ImGui.Button(ImportText("永久删除","永久刪除","Delete")+"###deleteImport"+i,new(button,0)))
                    confirmImport=mod;
            }else ImGui.TextDisabled(ImportText("手动目录","手動目錄","Manual"));
        }finally{if(blocked)ImGui.EndDisabled();}
        if(duplicate){
            var folder=Path.GetFileName(mod.Folder);
            string tag=folder.Length==36&&folder.StartsWith("pmp-",StringComparison.Ordinal)?folder[..12]:folder;
            ImGui.TextDisabled(Fit(mod.Author.Length==0?tag:tag+"  ·  "+mod.Author,width));
            Tip(mod.Folder);
        }
        if(used.Length!=0)Line(used);
        if(!ImportsBusy&&SavedReference(mod.Id)&&!LiveReference(mod.Id)){
            if(ImGui.SmallButton(ImportText("解除旧版关联","解除舊版關聯","Unlink previous setting")+"###unlinkSaved"+i))
                UnlinkSavedReference(mod);
            Tip(ImportText("仅清除此副本的旧版选择，保留文件和模板。","只清除此副本的舊版選擇，保留檔案和範本。",
                "Clears the previous selection for this copy. Keeps files and templates."));
        }
        else if(used.Length==0&&room.ImportMounts(mod.Id)>0)Line(ImportText("停用会卸下特效栏中的该包副本。","停用會卸下特效欄中的此套件副本。",
            "Disabling also removes this package from the effects panel."));
    }

    private void ConfirmImportDelete(LocalMod mod,float em){
        ImGui.TextUnformatted(ImportText("永久删除本地副本？","永久刪除本機副本？","Permanently delete this copy?"));
        Divider();
        float width=ImGui.GetContentRegionAvail().X;
        ImGui.TextUnformatted(Fit(mod.Name,width));
        Tip(mod.Name+"\n"+mod.Author+"\n"+mod.Folder);
        if(mod.Author.Length>0)ImGui.TextDisabled(Fit(mod.Author,width));
        Line(Path.GetFileName(mod.Folder));
        int count=room.ImportMounts(mod.Id);
        if(count!=0)Line(ImportText($"将同时卸下特效栏中的 {count} 个副本。",$"將同時卸下特效欄中的 {count} 個副本。",
            $"This also removes {count} copies from the effects panel."));
        Line(ImportText("将永久删除上方文件夹及其全部内容，无法撤销。原 PMP 和 Penumbra 副本会保留。",
            "將永久刪除上方資料夾及其全部內容，無法復原。原 PMP 與 Penumbra 副本會保留。",
            "The entire folder above will be permanently deleted. The original PMP and Penumbra copy are kept. This cannot be undone."));
        Divider();
        float gap=ImGui.GetStyle().ItemSpacing.X;
        bool narrow=width<16*em;
        if(ImGui.Button(ImportText("取消","取消","Cancel")+"###cancelImportDelete",new(narrow?-1:(width-gap)*.42f,0)))
            confirmImport=null;
        if(!narrow)ImGui.SameLine();
        if(ImGui.Button(ImportText("确认删除","確認刪除","Confirm delete")+"###confirmImportDelete",new(-1,0))){
            confirmImport=null;
            BeginImportRemoval(mod);
        }
    }
}
