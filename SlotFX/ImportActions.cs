using SlotFX.Wardrobe;

namespace SlotFX;

public sealed partial class Plugin
{
    // Selecting a package never supplies the path passed to the shell.
    private Action<string> openImportFolder=folder=>
        Process.Start(new ProcessStartInfo(folder){UseShellExecute=true,Verb="open"})?.Dispose();
    private void OpenImportFolder(){
        try{
            string folder=LocalPackageFiles.EnsureDirectory(pi.GetPluginConfigDirectory());
            openImportFolder(folder);
            libraryNote="";
        }catch(Exception e){
            libraryNote=ImportText("无法打开本地目录，请检查文件夹权限。","無法開啟本機目錄，請檢查資料夾權限。",
                "Could not open the local folder. Check folder permissions.");
            Report("LocalMods · "+e.GetBaseException().Message);
        }
    }

    private sealed class ImportRemoval(LocalMod target)
    {
        internal readonly LocalMod Target=target;
        internal Task? Job;
    }
    private ImportRemoval? importRemoval;
    private string importNote="";
    private bool ImportsBusy=>importRemoval!=null||importing!=null||room.Scanning||room.Loading;
    private void SaveImportSettings(){saved=false;saveAt=clock.Elapsed.TotalSeconds+.35;}
    private string RemovalStatus()=>importRemoval?.Job==null
        ?ImportText("正在卸下本地副本…","正在卸下本機副本…","Removing local copies…")
        :ImportText("正在删除本地文件…","正在刪除本機檔案…","Deleting local files…");

    private bool SavedReference(string id)=>
        config.WardrobeSkin==id||config.WardrobeSkeleton==id||LegacyFootprint(id);
    private bool LiveReference(string id)=>
        room.WornBody?.Skin?.Source==id||room.WornBody?.Skeleton==id||
        room.Worn.Any(item=>item.Piece.Source==id||item.Piece.Materials.Any(x=>x.Source==id));

    private string ImportUse(string id){
        if(LiveReference(id))
            return ImportText("请先卸下使用此模组的作品。","請先卸下使用此模組的作品。","Remove the works using this mod first.");
        return SavedReference(id)?ImportText("旧版设置引用了此副本。","舊版設定引用了此副本。","Linked to a previous setting."):"";
    }
    // Never require a retired editor to release a saved selection. The
    // separate delete confirmation and all live ownership checks still apply.
    private void UnlinkSavedReference(LocalMod mod){
        string id=mod.Id;
        if(ImportsBusy||LiveReference(id)||!SavedReference(id)||
           !room.Index.Imports.Any(x=>ReferenceEquals(x,mod)))return;
        if(config.WardrobeSkin==id){config.WardrobeSkin="";config.WardrobePalette=null;}
        if(config.WardrobeSkeleton==id)config.WardrobeSkeleton="";
        if(LegacyFootprint(id))config.Footprint="";
        SaveImportSettings();
    }
    private bool ImportAvailable(LocalMod mod)=>!ImportsBusy&&ImportUse(mod.Id)==""&&
        room.Index.Imports.Any(x=>ReferenceEquals(x,mod));
    private void EnableImport(LocalMod mod,bool enable){
        if(!ImportAvailable(mod))return;
        if(enable)config.DisabledImports.Remove(mod.Id);
        else{
            if(config.DisabledImports.Contains(mod.Id))return;
            if(config.DisabledImports.Count>=4096){
                importNote=ImportText("停用列表已满，请先启用或删除其他包。","停用清單已滿，請先啟用或刪除其他套件。",
                    "The disabled list is full. Enable or delete another package first.");
                return;
            }
            config.DisabledImports.Add(mod.Id);
        }
        importNote=libraryNote="";
        room.ImportsAdded();SaveImportSettings();
    }
    private void BeginImportRemoval(LocalMod mod){
        if(!ImportAvailable(mod)||!LocalPackageFiles.IsPackageName(Path.GetFileName(mod.Folder)))return;
        importNote=libraryNote="";
        importRemoval=new(mod);
        room.RemovingImport=mod.Id;
        if(!config.DisabledImports.Contains(mod.Id)||room.ImportMounts(mod.Id)>0)room.ImportsAdded();
    }
    private void FinishImportRemoval(bool deleted,string note){
        var id=importRemoval!.Target.Id;
        room.RemovingImport=null;
        importRemoval=null;
        if(deleted&&config.DisabledImports.Remove(id))SaveImportSettings();
        importNote=libraryNote=note;
        room.ImportsAdded();
    }
    private void PollImportRemoval(){
        if(importRemoval is not {} request)return;
        var target=request.Target;
        try{
            if(request.Job is {} job){
                if(!job.IsCompleted)return;
                job.GetAwaiter().GetResult();
                FinishImportRemoval(true,ImportText("已删除本地副本。","已刪除本機副本。","Local copy deleted."));
                return;
            }
            if(room.Scanning||room.Loading)return;
            // A refresh, a changed source, or a failed detach must not authorize a different
            // package (including one with an identical display name in Penumbra).
            bool Same(LocalMod m)=>m.Id==target.Id&&string.Equals(m.Folder,target.Folder,StringComparison.OrdinalIgnoreCase);
            if(!room.Index.Imports.Any(Same)||room.Index.Packages.Any(Same)||ImportUse(target.Id)!=""||room.ImportMounts(target.Id)>0){
                FinishImportRemoval(false,ImportText("未删除。请刷新列表并确认作品已卸下。","未刪除。請重新整理清單並確認作品已卸下。",
                    "Nothing deleted. Refresh the list and make sure the package is no longer in use."));
                return;
            }
            string root=pi.GetPluginConfigDirectory();
            request.Job=Task.Run(()=>LocalPackageFiles.Delete(root,target),cancel.Token);
            _=request.Job.ContinueWith(t=>{_=t.Exception;},CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        }catch(Exception e){
            FinishImportRemoval(false,ImportText("删除失败。请确认文件未被占用，文件夹内没有链接或另存的 PMP。",
                "刪除失敗。請確認檔案未被占用，資料夾內沒有連結或另存的 PMP。",
                "Deletion failed. Check permissions, open files, links and extra PMP archives in the folder."));
            Report("LocalMods · "+e.GetBaseException().Message);
        }
    }
}
