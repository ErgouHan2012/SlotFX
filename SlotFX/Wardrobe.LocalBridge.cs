using Dalamud.Plugin;
using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

internal sealed class LocalBridge(IDalamudPluginInterface pi,PenSession pen,Vfx vfx,Action<string> report,
    string tag="SlotFX.DressingRoom")
{
    private const int Priority=8122;
    private Guid mounted;
    private ActorId wearer;
    private double next;
    private double nextCleanup;
    private bool ready;
    internal bool CleanupPending=>!ready&&mounted!=Guid.Empty;
    internal void Poll(double now){
        if(!CleanupPending||now<nextCleanup)return;
        nextCleanup=now+1.5;
        Revoke();
    }
    private Dictionary<string,PenFile>? active;
    internal string Directory()=>pi.GetIpcSubscriber<string>("Penumbra.GetModDirectory").InvokeFunc();
    internal string Skin(string path)=>vfx.GamePath(path,0);
    internal Dictionary<string,List<string>>? CurrentOptions(LocalMod mod){
        try{
            // A copied or independently imported mod may have the same title,
            // identifier or folder name as a Penumbra mod. Do not borrow choices.
            string penPath=Directory();
            if(string.IsNullOrWhiteSpace(penPath)||!string.Equals(Path.TrimEndingDirectorySeparator(penPath),
                Path.GetDirectoryName(mod.Folder),StringComparison.OrdinalIgnoreCase))return null;
            var (valid,_,(id,_))=pi.GetIpcSubscriber<int,(bool,bool,(Guid,string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(0);
            if(!valid||id==Guid.Empty)return null;
            try{
                var (code,live)=pi.GetIpcSubscriber<Guid,string,string,bool,bool,int,
                    (int,(bool,int,Dictionary<string,List<string>>,bool,bool)?)>("Penumbra.GetCurrentModSettingsWithTemp")
                    .InvokeFunc(id,Path.GetFileName(mod.Folder),mod.Name,false,false,0);
                if(code==0)return live?.Item3;
            }catch(Exception){/* Older versions only expose V5. */}
            var (ec,settings)=pi.GetIpcSubscriber<Guid,string,string,bool,
                (int,(bool,int,Dictionary<string,List<string>>,bool)?)>("Penumbra.GetCurrentModSettings.V5")
                .InvokeFunc(id,Path.GetFileName(mod.Folder),mod.Name,false);
            return ec==0?settings?.Item3:null;
        }catch(Exception){return null;}
    }
    internal bool Verify(string name,PenFile file){
        return mounted!=Guid.Empty&&vfx.ActorPresent(wearer)&&file.Current()&&active!=null&&active.TryGetValue(name,out var mapped)
            &&mapped.Length==file.Length&&(file==mapped||mapped.Current())
            &&string.Equals(vfx.GamePath(name,wearer.Index)?.Replace('/','\\'),mapped.Path,StringComparison.OrdinalIgnoreCase);
    }
    internal bool Ensure(ActorId actor,Dictionary<string,PenFile> paths,double now){
        if(paths.Count==0)return true;
        if(ready&&active!=null&&!ReferenceEquals(paths,active)&&paths.Count==active.Count&&
            paths.All(p=>active.TryGetValue(p.Key,out var known)&&p.Value==known))active=paths;
        if(now<next&&wearer==actor&&ReferenceEquals(paths,active))return ready;
        next=now+1.5;
        try{
            if(!pen.Connected||!vfx.ActorPresent(actor)||!pen.AssignedToLocal(actor,out var id)){
                Revoke();wearer=actor;active=paths;next=now+1.5;return false;
            }
            if(!ready||mounted!=id||!ReferenceEquals(paths,active)||wearer!=actor){
                if(!Revoke())return false;
                wearer=actor;active=paths;next=now+1.5;
                var files=new Dictionary<string,string>(StringComparer.Ordinal);
                foreach(var (game,file) in paths){
                    if(!file.Current())throw new IOException("光效资源已变更，请刷新");
                    files.Add(game,file.Path);
                }
                int ec=pi.GetIpcSubscriber<string,Guid,Dictionary<string,string>,string,int,int>("Penumbra.AddTemporaryMod.V5")
                    .InvokeFunc(tag,id,files,"",Priority);
                if(ec is not (0 or 1))throw new InvalidOperationException("Penumbra "+ec);
                mounted=id;
                // Authorize every route before spawning. Refresh the alias on
                // subsequent starts to guard against collection changes.
                if(!Confirm(id,paths))throw new IOException("光效路径已被替换");
            }else{
                foreach(var kv in paths)
                    if(kv.Key.EndsWith(".avfx",StringComparison.Ordinal)&&!Verify(kv.Key,kv.Value))
                        throw new IOException("光效资源变更");
            }
            return ready=true;
        }catch(Exception e){
            report("试衣间 · "+e.GetBaseException().Message);
            Revoke();wearer=actor;active=paths;next=now+2;
            return false;
        }
    }
    private bool Confirm(Guid id,Dictionary<string,PenFile> paths){
        var names=paths.Keys.ToArray();
        try{
            var (code,locations,_)=pi.GetIpcSubscriber<Guid,string[],string[],(int,string[],string[][])>("Penumbra.ResolvePaths")
                .InvokeFunc(id,names,[]);
            if(code!=0||locations==null||locations.Length!=names.Length)return false;
            for(int i=0;i<names.Length;i++)
                if(!string.Equals(locations[i]?.Replace('/','\\'),paths[names[i]].Path,StringComparison.OrdinalIgnoreCase))return false;
            return true;
        }catch(Exception){
            return paths.All(kv=>Verify(kv.Key,kv.Value));
        }
    }
    internal bool Revoke(){
        ready=false;active=null;wearer=default;
        if(mounted==Guid.Empty)return true;
        try{
            int ec=pi.GetIpcSubscriber<string,Guid,int,int>("Penumbra.RemoveTemporaryMod.V5").InvokeFunc(tag,mounted,Priority);
            if(ec is not (0 or 1 or 2 or 3))return false;
            mounted=Guid.Empty;
            return true;
        }catch(Exception){return false;}
    }
}
