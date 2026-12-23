using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using SlotFX.Core;

namespace SlotFX.Game;

// IPC is sampled only during Framework.Update. The worker receives immutable local file
// names and file stamps. Nobody asks the sync service to transfer a path or to write a mod.
internal readonly record struct PenFile(string Path,long Length,long Stamp)
{
    internal static PenFile? From(string? path,int limit){
        if(string.IsNullOrEmpty(path)||path.Length>1024||!System.IO.Path.IsPathFullyQualified(path)||
            path.StartsWith('\\')||path.StartsWith('/')||path.AsSpan(2).Contains(':'))return null;
        var f=new FileInfo(path);
        if(!f.Exists||f.Length<=0||f.Length>limit||f.Attributes.HasFlag(FileAttributes.ReparsePoint))return null;
        return new(f.FullName,f.Length,f.LastWriteTimeUtc.Ticks);
    }
    internal bool Current()=>From(Path,checked((int)Length))==this;
    internal byte[] Read(){
        if(!Current())throw new IOException("等待文件写入完成");
        using var s=File.Open(Path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(s.Length!=Length)throw new IOException("资源大小已更改");
        var bytes=new byte[checked((int)Length)];s.ReadExactly(bytes);
        if(!Current())throw new IOException("读取期间资源发生变化");
        return bytes;
    }
}

internal sealed class PenResolver(IDalamudPluginInterface pi,Vfx vfx)
{
    private HashSet<Guid>? permanent;
    private ICallGateSubscriber<nint,(nint,(Guid,string))>? drawInfo;
    private ICallGateSubscriber<int,(bool,bool,(Guid,string))>? objectCollection;
    private (nint,(Guid,string)) DrawInfo(nint draw)=>
        (drawInfo??=pi.GetIpcSubscriber<nint,(nint,(Guid,string))>("Penumbra.GetDrawObjectInfo.V5")).InvokeFunc(draw);
    private (bool,bool,(Guid,string)) CollectionInfo(int index)=>
        (objectCollection??=pi.GetIpcSubscriber<int,(bool,bool,(Guid,string))>("Penumbra.GetCollectionForObject.V5")).InvokeFunc(index);
    private double refresh;
    internal bool Enabled()=>pi.GetIpcSubscriber<bool>("Penumbra.GetEnabledState").InvokeFunc();
    // A valid resolution can point to a shared default. Temporary aliases
    // require an explicit assignment to the local player, including in GPose.
    internal bool AssignedToLocal(ActorId actor,out Guid id){
        id=Guid.Empty;
        if(actor.Address==0||(actor.IsPose?actor.PoseSource.Index:actor.Index)!=0)return false;
        var (valid,assigned,(local,_))=CollectionInfo(0);
        if(!valid||!assigned||local==Guid.Empty)return false;
        if(actor.IsPose){
            var (owner,(copy,_))=DrawInfo(actor.Draw);
            if(owner!=actor.Address||copy!=local)return false;
        }
        id=local;return true;
    }
    internal bool Collection(ActorId a,bool self,double now,out Guid id){
        if(a.IsPose){
            // Resolve files and spawn AVFX on the SAME object. An override on
            // a pose model must never grant another player's sync permissions.
            var (owner,(drawCollection,_))=DrawInfo(a.Draw);
            id=drawCollection;
            if(owner!=a.Address||id==Guid.Empty)return false;
            if(self)return a.PoseSource.Index==0&&a.Index is >=GPoseActors.First and <GPoseActors.End;
            var s=a.PoseSource;
            if(s.Index is 0 or >=200)return false;
            if(s.Draw==0){
                // GPose may unload the original draw object. Keep the live
                // source requirement. For masked assignments Resolve also
                // verifies each non-default file against the original actor.
                var (present,masked,(sourceId,_))=CollectionInfo(s.Index);
                return present&&Temporary(id,now)&&(masked||sourceId==id);
            }
            var source=new ActorId(s.GameId,s.Index,s.Address,s.Draw,0,a.Territory);
            return Collection(source,false,now,out var original)&&original==id;
        }
        var (valid,assigned,(coll,_))=CollectionInfo(a.Index);
        id=coll;
        if(!valid||self)return valid;
        // In Penumbra 1.7 the second flag means an explicit permanent individual setting.
        // Mare uses a temporary collection. A permanent setting can mask its effective ID.
        if(assigned){
            if(a.Draw==0)return false;
            var (owner,(actual,_))=DrawInfo(a.Draw);
            if(owner!=a.Address)return false;
            id=actual;
        }
        return Temporary(id,now);
    }
    private bool Temporary(Guid id,double now){
        if(id==Guid.Empty)return false;
        if(permanent==null||now>=refresh){
            var stored=pi.GetIpcSubscriber<Dictionary<Guid,string>>("Penumbra.GetCollections.V5").InvokeFunc();
            permanent=stored.Keys.ToHashSet();
            refresh=now+.55;
        }
        return !permanent.Contains(id);
    }
    private static bool Same(string a,string b)=>string.Equals(a.Replace('/','\\'),b.Replace('/','\\'),StringComparison.OrdinalIgnoreCase);
    internal PenFile? Resolve(ActorId actor,bool self,string game,int limit){
        string path=vfx.GamePath(game,actor.Index);
        if(string.IsNullOrWhiteSpace(path)||!Path.IsPathFullyQualified(path))return null;
        if(!self&&(Same(path,vfx.DefaultPath(game))||Same(path,vfx.PlayerPath(game))))return null;
        if(!self&&actor.IsPose&&actor.PoseSource.Draw==0&&
           !Same(path,vfx.GamePath(game,actor.PoseSource.Index)))return null;
        return PenFile.From(path,limit);
    }
    internal PenFile? Entry(PenEntry e,bool actorRoute){
        if(!actorRoute&&e.Slot.ActorOnly())return null;
        string path=actorRoute?e.ActorPath:e.GamePath;
        var file=Resolve(e.Actor,e.Self,path,PenFormat.MaxRoot);
        if(file==null||e.Self||e.Slot.ActorOnly())return file;
        // Both aliases identify one file. Exclude local overrides under either name.
        string alias=actorRoute?e.GamePath:e.ActorPath;
        return Same(file.Value.Path,vfx.DefaultPath(alias))||Same(file.Value.Path,vfx.PlayerPath(alias))?null:file;
    }
}

// Counts only the slots and paths relevant to this extension, never arbitrary character data.
// This is an observation of Penumbra's real notification, not proof of server transmission.
internal sealed class PenEvents:IDisposable
{
    private readonly ConcurrentDictionary<string,byte> observed=new(StringComparer.OrdinalIgnoreCase);
    private ICallGateSubscriber<nint,string,string,object>? hook;
    private nint local;
    internal bool Connected=>hook!=null;
    internal PenEvents(IDalamudPluginInterface pi){
        try{
            var gate=pi.GetIpcSubscriber<nint,string,string,object>("Penumbra.GameObjectResourcePathResolved");
            gate.Subscribe(Resolved);hook=gate;
        }catch(Exception){hook=null;}
    }
    internal void Target(nint address){
        if(address==Volatile.Read(ref local))return;
        Volatile.Write(ref local,address);observed.Clear();
    }
    internal void Resolved(nint actor,string gamePath,string localPath){
        if(actor==0||actor!=Volatile.Read(ref local)||string.IsNullOrEmpty(gamePath)||gamePath.Length>200)return;
        if(gamePath.StartsWith("vfx/texture/slotfx/",StringComparison.OrdinalIgnoreCase)||
           gamePath.StartsWith("vfx/common/eff/slotfx2",StringComparison.OrdinalIgnoreCase)||
           gamePath.StartsWith("vfx/common/eff/slotfx3",StringComparison.OrdinalIgnoreCase)||
           (gamePath.StartsWith("chara/",StringComparison.OrdinalIgnoreCase)&&gamePath.EndsWith(".avfx",StringComparison.OrdinalIgnoreCase)))
            if(observed.Count<2048)observed.TryAdd(gamePath,0);
    }
    internal bool Has(string path)=>observed.ContainsKey(path);
    internal void Clear()=>observed.Clear();
    public void Dispose(){
        try{hook?.Unsubscribe(Resolved);}catch(Exception){ }
        hook=null;Target(0);
    }
}

internal sealed record PenLabels(string Name,string[] Clips,string[] Layers)
{
    public string[]? EmoteClips {get;init;}
    internal static PenLabels Get(Project p,PenFile root,bool self){
        var fallback=new PenLabels(p.Spec.Name,p.Rig!.Clips.Select(c=>c.Name).ToArray(),p.Layers.Select(l=>l.Info.Name).ToArray());
        if(!self||!string.Equals(Path.GetFileName(root.Path),"slot.avfx",StringComparison.OrdinalIgnoreCase))return fallback;
        try{
            var addr=Path.Combine(Path.GetDirectoryName(root.Path)!,"labels.json");
            var file=PenFile.From(addr,16384);
            if(file==null)return fallback;
            using var doc=JsonDocument.Parse(file.Value.Read(),new JsonDocumentOptions{MaxDepth=4});
            var o=doc.RootElement;
            if(o.GetProperty("Fingerprint").GetString()!=p.Fingerprint)return fallback;
            var labels=o.Deserialize<PenLabels>()!;
            if(labels.Clips.Length!=fallback.Clips.Length||labels.Layers.Length!=fallback.Layers.Length||
                labels.Clips.Concat(labels.Layers).Append(labels.Name).Any(s=>string.IsNullOrWhiteSpace(s)||s.Length>64||s.Any(char.IsControl)||s.Contains("##")))return fallback;
            if(labels.EmoteClips is {} titles&&(titles.Length!=p.Rig.Emotes?.Tracks.Length||
                titles.Any(s=>string.IsNullOrWhiteSpace(s)||s.Length>64||s.Any(char.IsControl)||s.Contains("##"))))
                labels=labels with{EmoteClips=null};
            return labels;
        }catch(Exception){return fallback;}
    }
}

// GamePath is the virtual texture role. Cache paths and file stamps stay on
// the actor's own PenEntry and cannot establish content equality.
internal readonly record struct PenInputProof(string GamePath,int Length,string Digest);
internal sealed record PenMesh(Project Work,PenLabels Labels)
{
    internal PenInputProof[]? ModelInputs {get;init;}
    internal bool SameModel(PenMesh other)=>ModelInputs is {Length:>0} mine&&other.ModelInputs is {} theirs&&
        Work.Spec.Equipment==other.Work.Spec.Equipment&&Work.Fingerprint.Length==64&&
        Work.Fingerprint==other.Work.Fingerprint&&mine.All(t=>t.Digest.Length==64)&&mine.AsSpan().SequenceEqual(theirs);
}
internal sealed class PenRead
{
    // Remote playback uses only the primary clip. Do not decode extra poses
    // or require their transfer. When all optional files are already present,
    // a verified complete package can also qualify for immutable rig reuse.
    private static bool VerifyAlternates(PenHeader header,Dictionary<string,PenFile> assets,
        List<PenInputProof> proof,CancellationToken token){
        if(header.ClipCount==1)return true;
        if(assets.Count!=header.Textures.Length)
            return false;
        foreach(var map in header.Textures){
            if(!map.Alternate)continue;
            token.ThrowIfCancellationRequested();
            if(!assets.TryGetValue(map.Path,out var file)||file.Length is <1 or >PenFormat.MaxPicture)return false;
            try{
                if(!file.Current())return false;
                using var stream=new FileStream(file.Path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,
                                                4096,FileOptions.SequentialScan);
                if(stream.Length!=file.Length)return false;
                string digest=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
                token.ThrowIfCancellationRequested();
                if(!digest.StartsWith(map.Hash,StringComparison.Ordinal)||!file.Current())return false;
                proof.Add(new(map.Path,checked((int)file.Length),digest));
            }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){
                return false; // An optional clip must not block an otherwise valid remote work.
            }
        }
        return true;
    }
    // Bound concurrent decodes across all observed characters to reduce frame stalls in crowds.
    private readonly SemaphoreSlim slots=new(2,2);
    internal Task<T> Begin<T>(Func<T> read,CancellationToken token){
        var job=Task.Run(async()=>{
            await slots.WaitAsync(token).ConfigureAwait(false);
            try{token.ThrowIfCancellationRequested();return read();}
            finally{slots.Release();}
        },token);
        _=job.ContinueWith(t=>{_=t.Exception;},CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        return job;
    }
    internal static PenMesh Mesh(PenHeader header,PenFile root,bool self,Dictionary<string,PenFile> assets,CancellationToken token,
                                 bool collectProof=false){
        // Only complete, verified remote model reads can contribute a Rig.
        // PenDecoder checks the short authoring tags. For sharing we also keep
        // the full SHA-256 of each exact input on this worker, never in Draw.
        var proof=collectProof&&!self&&header.NativeInputs&&header.Binding.Slot!=Slot.Standing
            ?new List<PenInputProof>(header.Textures.Length):null;
        var p=PenDecoder.Decode(header,n=>assets[n].Read(),token,!self,
            proof==null?null:(path,length,digest)=>proof.Add(new(path,length,digest)));
        if(proof!=null&&(p.DirectSockets||p.ContinuousMotion||!VerifyAlternates(header,assets,proof,token)))proof=null;
        if(!root.Current())throw new IOException("装备入口已更新");
        return new PenMesh(p,PenLabels.Get(p,root,self)){
            ModelInputs=proof!=null&&proof.Count==header.Textures.Length
                ?proof.ToArray():null
        };
    }
    internal static string[] Layer(PenFile file){
        var paths=Avfx.Check(file.Read());
        var unique=paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if(unique.Length>256)throw new InvalidDataException("光效贴图数量超出 256 张");
        return unique;
    }
}
