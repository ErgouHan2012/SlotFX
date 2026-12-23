using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using SlotFX.Core;
using SlotFX.Game;
using SlotFX.Wardrobe;

namespace SlotFX.Footprints;

internal enum FootState { Off, Index, Missing, Reading, Invalid, Upload, Mapping, Backend, Ready, Hidden, Fault }

internal sealed class FootRuntime : IDisposable
{
    private readonly IDalamudPluginInterface pi;
    private readonly IDataManager data;
    private readonly Vfx routes;
    private readonly PenSession session;
    private readonly LocalBridge bridge;
    private readonly Action<string> report;
    private readonly FootDetector detector;
    private readonly FootTrail trail=new();
    private readonly CancellationToken lifetime;
    private readonly SemaphoreSlim reader=new(1,1);
    private FootSource? selected;
    private ActorId actor;
    private Guid collection;
    private bool assigned;
    private CancellationTokenSource? stop;
    private Task<FootAssets>? loading;
    private Task<FootSource.Change>? checking;
    internal bool RefreshRequested {get;private set;}
    private FootAssets? assets;
    private bool uploaded,mapped,wasReady,uploadFailed;
    private double nextCheck,nextTry,checkMap;
    private IAvfxPlayer? player;
    private bool standalone;
    private string options="";
    private string? issue;
    internal bool HasPrints=>assets is {Rigs.Length:>0};
    internal bool NeedsPlayer=>assets is {Work.Effect:not null,LocalVfx:null};
    internal FootState State {get;private set;}
    internal string Diagnostics=>$"SFP1 · {State} · {detector.Status} · C042 {FootDetector.EventsAvailable} · "+
        $"{assets?.Work.Id??"-"} · L {left} / R {right} · PNG {(assets?.Work.Print!=null?trail.Count:0)} · AVFX {trail.Effects} · "+
        $"{(assets?.LocalVfx!=null?"D3D11":NeedsPlayer?"Native":"Print")} · {trail.ExpiredEarly}";
    internal string? Issue=>issue;
    private int left,right;
    internal FootRuntime(IDalamudPluginInterface pi,IDataManager data,Vfx routes,PenSession session,
        CancellationToken token,Action<string> report){
        this.pi=pi;this.data=data;this.routes=routes;this.session=session;lifetime=token;this.report=report;
        detector=new(data);bridge=new(pi,session,routes,report,"SlotFX.Footprints");
    }
    internal void Keep(HashSet<Rig> keep){
        if(assets!=null)foreach(var rig in assets.Rigs)keep.Add(rig);
    }
    internal void Prepare(Textures images){
        if(assets==null||uploaded||uploadFailed)return;
        bool ready=true;
        foreach(var rig in assets.Rigs){
            ready&=images.Prepare(rig);
            if(images.Failed(rig)){uploadFailed=true;State=FootState.Fault;return;}
        }
        uploaded=ready;
    }
    internal void DeviceLost(){uploaded=assets is {Rigs.Length:0};Suspend();}
    internal void Poll(double now){bridge.Poll(now);}
    private void Suspend(){
        if(wasReady||trail.Count!=0){trail.Dispose();detector.Clear();}
        wasReady=false;player=null;
    }
    private void Unload(){
        Suspend();detector.Clear();
        stop?.Cancel();stop?.Dispose();stop=null;loading=null;
        bridge.Revoke();
        mapped=false;assets=null;uploaded=uploadFailed=false;checking=null;checkMap=nextTry=0;
    }
    internal void Reset(){
        if(selected!=null||loading!=null||assets!=null||bridge.CleanupPending)Unload();
        actor=default;collection=Guid.Empty;assigned=false;options="";selected=null;nextCheck=0;issue=null;
        checking=null;RefreshRequested=false;
        left=right=0;State=FootState.Off;
    }
    private void Failure(Exception ex,FootState state,double now){
        Suspend();
        string message=ex.GetBaseException().Message;
        if(issue!=message){issue=message;report("SFP1 · "+message);}
        State=state;nextTry=now+3;
    }
    // File checks and loads belong to one selection. Retiring it cancels
    // both, including any request waiting behind a slow filesystem call.
    private Task<T> Read<T>(Func<CancellationToken,T> read){
        var token=(stop??=CancellationTokenSource.CreateLinkedTokenSource(lifetime)).Token;
        var task=Task.Run(async ()=>{
            await reader.WaitAsync(token).ConfigureAwait(false);
            try{
                token.ThrowIfCancellationRequested();
                return read(token);
            }finally{reader.Release();}
        },token);
        _=task.ContinueWith(t=>_=t.Exception,CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted,TaskScheduler.Default);
        return task;
    }
    private void CheckFiles(FootSource source){
        // A pending timestamp probe needs only paths and stamps. It must
        // never retain the previous decoded print and AVFX texture arrays.
        var inputs=assets?.Inputs;
        checking=Read(ct=>source.CheckInputs(inputs,ct));
    }
    private void Load(FootSource source,Dictionary<string,List<string>>? choice){
        var settings=choice?.ToDictionary(x=>x.Key,x=>x.Value.ToList());
        loading=Read(ct=>{
            var map=source.Snapshot(settings,ct);
            return FootAssets.Load(source.Id,map,data.FileExists,ct,p=>data.GetFile(p)?.Data);
        });
        State=FootState.Reading;
    }
    internal void Begin(ActorId id,string key,ModIndex index,bool enabled,double now,bool independent=false){
        if(standalone!=independent){Reset();standalone=independent;}
        if(!enabled||key.Length==0||id.IsPose||id.Address==0){
            Reset();if(key.Length!=0)State=FootState.Hidden;return;
        }
        var source=index.FindFootprint(key);
        if(source==null){
            Reset();State=index==ModIndex.Empty?FootState.Index:FootState.Missing;return;
        }
        if(actor!=id||!ReferenceEquals(selected,source)){
            Reset();selected=source;actor=id;
        }
        try{
            Dictionary<string,List<string>>? choice=null;
            if(RefreshRequested)return;
            if(checking is {IsCompleted:true} check){
                checking=null;
                var difference=check.GetAwaiter().GetResult();
                if(difference!=FootSource.Change.None){
                    Unload();nextCheck=0;
                    if(difference==FootSource.Change.Metadata){
                        RefreshRequested=true;State=FootState.Index;return;
                    }
                }
            }
            if(now>=nextCheck){
                nextCheck=now+1;
                var cid=Guid.Empty;bool own=false;
                if(!standalone)try{
                    var c=pi.GetIpcSubscriber<int,(bool,bool,(Guid,string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(id.Index);
                    if(c.Item1){cid=c.Item3.Item1;own=c.Item2;}
                    if(source.Mod.Groups.Length!=0)choice=bridge.CurrentOptions(source.Mod);
                }catch(Exception){/* A local image-only pack also works without Penumbra. */}
                var fingerprint=choice==null?"":JsonSerializer.Serialize(choice.OrderBy(x=>x.Key,StringComparer.Ordinal));
                if(cid!=collection||own!=assigned||options!=fingerprint){
                    Unload();collection=cid;assigned=own;options=fingerprint;
                }
                if(checking==null)CheckFiles(source);
            }
            if(now<nextTry)return;
            if(loading is {IsCompleted:true} job){
                loading=null;
                assets=job.GetAwaiter().GetResult();issue=null;
                uploaded=assets.Rigs.Length==0;
            }
            if(assets==null&&loading==null){
                if(!standalone&&choice==null&&source.Mod.Groups.Length!=0)choice=bridge.CurrentOptions(source.Mod);
                Load(source,choice);
            }
        }catch(Exception e){
            Unload();Failure(e,FootState.Invalid,now);
        }
    }
    private bool Resolved(FootAssets work){
        foreach(var (path,file) in work.Mounts)
            if(PenFile.From(routes.GamePath(path,actor.Index),FootprintFormat.MaxTexture)!=file)return false;
        foreach(var path in work.Original)
            if(!string.Equals(routes.GamePath(path,actor.Index)?.Replace('\\','/'),path,StringComparison.OrdinalIgnoreCase))return false;
        return true;
    }
    private bool Authorize(FootAssets work,double now){
        if(work.Mounts.Count==0)return true;
        if(!session.Connected||collection==Guid.Empty)return false;
        if(now>=checkMap||!mapped){
            if(now<checkMap)return false;
            checkMap=now+.8;
            mapped=Resolved(work);
            // Reuse an exact actor mapping first. Never install aliases into a
            // shared default collection. Only an individual assignment may mount.
            if(!mapped&&assigned&&session.OwnCollection(actor,out var own)&&own==collection&&
                bridge.Ensure(actor,work.Mounts,now))mapped=Resolved(work);
        }
        return mapped;
    }
    private IEffect Spawn(ActorId a,StepRoot root,Vector3 pos){
        if(assets==null||a!=actor||player is not {Online:true} active||!session.OwnCollection(a,out var cid)||cid!=collection||
            !assets.Mounts.ContainsKey(root.Path)||!Resolved(assets))
            throw new InvalidOperationException("脚印光效的角色或映射已变更");
        var layer=new EffectLayer(new Layer{Name="SFP1",File=root.Path,Follow=Follow.Point},root.Path,-1);
        return active is EditorAdapter editor?editor.SpawnBound(layer,a,pos,true):active.Spawn(layer,a,pos);
    }
    internal void Frame(ICondition condition,double now,List<MeshFrame> frames,int availableLights){
        if(assets is not {} work||now<nextTry)return;
        try{
            if(uploadFailed){
                Unload();Failure(new IOException("脚印贴图上传失败，稍后重试"),FootState.Fault,now);return;
            }
            if(!uploaded){Suspend();if(State!=FootState.Fault)State=FootState.Upload;return;}
            if(work.Work.Effect!=null){
                trail.Limit(availableLights);
                if(availableLights<=0){
                    if(wasReady)detector.Clear();
                    wasReady=false;player=null;State=FootState.Backend;
                    trail.Collect(now,frames);return;
                }
            }
            if(NeedsPlayer){
                if(standalone){Suspend();State=FootState.Backend;return;}
                if(!Authorize(work,now)){Suspend();State=FootState.Mapping;return;}
                var current=session.LocalPlayerFor(actor,true);
                if(current==null){Suspend();State=FootState.Backend;return;}
                // A zero-light interval retires the effects but keeps their
                // ground marks. Only tear them down for an actual player swap.
                if(player!=null&&!ReferenceEquals(player,current))Suspend();
                player=current;
            }
            issue=null;State=FootState.Ready;wasReady=true;
            Span<FootContact> hits=stackalloc FootContact[2];
            int n=detector.Sample(actor,now,condition,hits);
            for(int i=0;i<n;i++){
                var h=hits[i];
                if(trail.Add(actor,work,h.Right,h.Placement,now,Spawn,availableLights)){
                    if(h.Right)right++;else left++;
                }
            }
            trail.Collect(now,frames);
        }catch(Exception e){
            mapped=false;checkMap=0;Failure(e,FootState.Fault,now);
        }
    }
    public void Dispose(){Reset();if(bridge.CleanupPending)bridge.Revoke();}
}
