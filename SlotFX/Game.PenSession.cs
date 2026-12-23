using Dalamud.Plugin;
using SlotFX.Core;
namespace SlotFX.Game;

internal sealed class PenLight
{
    internal PenFile? Source;
    internal Task<string[]>? Scan;
    internal string[]? Textures;
    internal bool[]? Present;
    internal PenFile?[]? Resolved;
    internal int Revision;
    internal double Probe;
    internal int Position,Confirmed;
    internal bool Ready;
    internal string Status="等待光效";
    internal string? Missing;
    internal void Forget(PenFile? source=null){
        Revision++;Resolved=null;Source=source;Scan=null;Textures=null;Present=null;Ready=false;Position=Confirmed=0;Probe=0;Missing=null;
        Status=source.HasValue?"检查光效文件":"等待光效资源";
    }
}

internal sealed partial class PenEntry(ActorId actor,Slot slot,Gear gear,bool self)
{
    internal readonly ActorId Actor=actor;
    internal readonly Slot Slot=slot;
    internal Gear Gear {get;private set;}=gear;
    // Recheck the collection on a color change, even though the actor path is
    // unchanged. Only an already verified all-colors binding can keep its loop.
    internal bool MatchesAppearance(Gear current){
        if(Gear==current)return true;
        if(Slot!=Slot.Facewear||Header?.Binding is not {Variant:null} binding||!binding.Matches(current))
            return false;
        Gear=current;
        Next=0;
        return true;
    }
    internal readonly bool Self=self;
    internal HandReadings Hands;
    internal readonly string GamePath=slot.ActorOnly()?"":PenFormat.RootPath(slot,gear.Id);
    internal readonly string ActorPath=PenFormat.ActorPath(slot,gear.Id,gear.Body);
    internal bool EquipmentRoute,ActorRoute,Conflict;
    internal string Route=>Slot==Slot.Standing?"站姿循环":Conflict?"入口冲突":EquipmentRoute?(ActorRoute?"装备和角色双入口":"装备入口"):ActorRoute?"角色入口":"等待入口";
    internal readonly CancellationTokenSource Cancel=new();
    internal int Tick,Observed;
    internal long DeferredBytes;
    internal Guid Collection;
    internal double Next,NextAssets;
    internal PenFile? Root;
    internal Task<PenHeader?>? Opening;
    internal PenHeader? Header;
    internal Task<PenMesh>? Decoding;
    internal PenMesh? Mesh;
    internal Dictionary<string,PenFile>? Assets;
    internal string Status="未启用作品";
    internal string? Missing;
    internal bool Eligible;
    internal PenLight[] Lights=[];
    internal int Found;
    internal uint BoneMask;
    internal int BoneOwner=-1,BoneRevision=-1;
    internal BoneProgram? Bones;
    internal Task<BoneProgram>? ReadingBones;
    internal CancellationTokenSource? BoneCancel;
    internal long BoneBytes;
    internal double RetryBones;
    internal bool Uploaded;
    internal string BoneStatus="等待挂点资源";
    internal bool Ignore,Retry;
    internal uint Ready;
    internal uint Requested;
    internal IAvfxPlayer? LastPlayer;
    internal bool Holding {get;private set;}
    internal bool SoloFallback {get;private set;}
    private double? waitingSince;
    private int progress;
    private bool launched;
    internal void ResetMotion(){
        Holding=SoloFallback=launched=false;
        waitingSince=null;progress=0;
    }
    // Polling for files and the selected player must continue during this wait.
    // Missing resources cannot block the independent model indefinitely. After a
    // successful launch a temporary loss of one layer must not restart its siblings.
    internal void PrepareMotion(double now,uint wanted,bool online){
        if(wanted==0){ResetMotion();return;}
        if(online&&(Ready==wanted||launched&&Ready!=0)){
            launched=true;Holding=SoloFallback=false;waitingSince=null;return;
        }
        if(!launched&&!SoloFallback){
            // Do not give up halfway through an active Mare transfer. Only a new
            // high-water mark counts, so a periodic rescan cannot postpone fallback.
            int received=BitOperations.PopCount(Ready);
            for(int i=0;i<Lights.Length;i++)if((BoneMask&(1u<<i))==0)
                received+=Lights[i].Confirmed+(Lights[i].Source.HasValue?1:0);
            if(ReadingBones!=null)received++;
            if(Bones!=null)received+=2;
            if(received>progress){progress=received;waitingSince=now;}
            waitingSince??=now;
            SoloFallback=now-waitingSince.Value>=3;
        }else SoloFallback=true;
        Holding=!SoloFallback;
    }
    internal bool Matched=>Mesh!=null&&(Slot!=Slot.Standing||StandReady);
    internal bool Used=>Root!=null||Opening!=null||Mesh!=null;
    internal void Retire(){
        StopEntry();
        Placement?.Dispose();Placement=null;
        Cancel.Cancel();BoneCancel?.Dispose();Cancel.Dispose();
        // A worker may already have finished on another thread. Drop the tasks
        // and their results even if a view still holds the retired entry.
        Opening=null;Decoding=null;ReadingBones=null;BoneCancel=null;
        Mesh=null;Assets=null;Header=null;Root=null;Bones=null;Lights=[];LastPlayer=null;
        Ready=Requested=0;Eligible=Uploaded=false;
    }
}

// A complete snapshot of live Penumbra assignments. The remote branch uses the other
// character's collection for every resolved file, including meshes, clips, layers and ATEX.
internal sealed partial class PenSession:ILayerPlayer,IDisposable
{
    private readonly Vfx legacy;
    private readonly PenResolver resolver;
    private readonly PenRead read=new();
    private readonly Configuration settings;
    private readonly Pairing pairing;
    private readonly Dictionary<(ActorId,Slot),PenEntry> entries=new();
    private readonly List<(ActorId,Slot)> gone=[];
    // A later slot can discover that this actor's entire assignment changed.
    // Keep only the current Observe call's proposals until all slots agree.
    private readonly List<(PenEntry Entry,Choice Choice,ActorSample Sample)> peerOffers=new(SlotRules.Count);
    private IAvfxPlayer? avfx;
    private readonly Func<IAvfxPlayer>? openBuiltin;
    private bool builtin;
    private bool enabled;
    private PlaybackScene scene;
    private bool InPreview=>scene!=PlaybackScene.World;
    private bool Accepts(ActorId actor,bool self){
        if(scene==PlaybackScene.World)return !actor.IsPose;
        if(!actor.IsPose)return scene==PlaybackScene.Cutscene&&actor.Index<200&&(actor.Index==0)==self;
        return actor.Index is >=GPoseActors.First and <GPoseActors.End&&
            actor.PoseSource.Index<GPoseActors.First&&(actor.PoseSource.Index==0)==self&&
            actor.PoseSource.Story==(scene==PlaybackScene.Cutscene)&&actor.SourceAddress!=actor.Address;
    }
    private int epoch,remaining,active,observed;
    private long bytes;
    private bool wasUnlimited;
    private const long DecodeBudget=256L*1024*1024;
    private bool FullCache=>!settings.UnlimitedEffects&&(active>=settings.MaxInstances+5||bytes>224L*1024*1024);

    // On returning to bounded playback, drop excess cached works before
    // taking the next snapshot. Retain earlier loads and their clocks.
    private void RestoreLimits(){
        int kept=0;
        long used=0;
        gone.Clear();
        foreach(var (key,e) in entries.OrderBy(x=>x.Value.Observed)){
            if(e.Ignore||!e.Used||e.DeferredBytes!=0)continue;
            long cost=(e.Mesh?.Work.Size??0)+e.BoneBytes;
            if(kept>=settings.MaxInstances+5||used+cost>DecodeBudget){gone.Add(key);continue;}
            kept++;used+=cost;
            // A sampled socket is optional. Keep the original mesh and
            // bone program if only its extra sample exceeds the limit.
            if(e.Placement is {} state){
                if(used+state.Bytes>DecodeBudget)DropPlacement(e);
                else used+=state.Bytes;
            }
        }
        foreach(var key in gone)Remove(key);
        foreach(var (project,state) in folders){
            if(used+state.Bytes>DecodeBudget)DropFolder(project,state);
            else used+=state.Bytes;
        }
        gone.Clear();
    }
    private double now,nextEnabled,nextPlayerCheck;
    internal string Status{get;private set;}="等待启用";
    internal string Lights{get;private set;}="未启用额外光效";
    internal bool RequireUpload;
    // Scene access is explicitly installed by Plugin. Standalone sessions,
    // including synthetic load tests, never dereference an ActorId by default.
    internal Func<ActorId,EmoteSet,EmoteSignal>? EmoteReader {get;init;}
    internal EmoteSignal ReadEmote(ActorId actor,EmoteSet? set){
        if(set==null||EmoteReader==null)return default;
        try{return EmoteReader(actor,set);}
        catch(Exception){return default;}
    }
    internal bool WardrobeLights;
    // All drawn slots are useful for visibility diagnostics. Only actual
    // garments override a complete equipment slot. Works match by identity.
    internal int WardrobeSlots,GearOverrideSlots;
    private readonly HashSet<(string Id,string Fingerprint)> localProjects=[];
    internal void ResetWardrobe(){
        WardrobeLights=false;WardrobeSlots=GearOverrideSlots=0;localProjects.Clear();
    }
    internal void ReserveLocal(Project p)=>localProjects.Add((p.Spec.Id,p.Fingerprint));
    internal bool LocalOverride(Project p)=>localProjects.Contains((p.Spec.Id,p.Fingerprint));
    internal IAvfxPlayer? LocalPlayerFor(ActorId id,bool modern)=>enabled&&PlayerOnline&&(!builtin||modern)&&
        Accepts(id,true)&&legacy.ActorPresent(id)?avfx:null;
    internal bool OwnCollection(ActorId id,out Guid collection)=>resolver.Collection(id,true,now,out collection);
    internal bool AssignedToLocal(ActorId id,out Guid collection)=>resolver.AssignedToLocal(id,out collection);
    internal bool LocalPoseResolved{get;private set;}
    internal int RemotePoseResolved{get;private set;}
    internal bool Connected=>enabled;
    internal bool PlayerOnline=>avfx is {Online:true};
    internal PenEvents Events {get;}
    internal IEnumerable<PenEntry> Entries=>entries.Values.Where(e=>e.Used&&!e.Ignore||e.Retry||e.Conflict);
    internal IEnumerable<(bool Eligible,Gear[] Gear,HandReadings Hands)> RemoteGear(){
        foreach(var group in entries.Values.Where(e=>!e.Self).GroupBy(e=>e.Actor).Take(4)){
            var gear=new Gear[SlotRules.Count];
            foreach(var row in group)if(row.Slot!=Slot.Standing)gear[(int)row.Slot]=row.Gear;
            yield return (group.Any(e=>e.Eligible),gear,group.First().Hands);
        }
    }
    internal int Local=>entries.Values.Count(e=>e.Self&&e.Matched);
    internal int Remote=>entries.Values.Count(e=>!e.Self&&e.Matched);
    internal (int Seen,int Eligible,int Roots) Reception(){
        var pending=entries.Values.Where(v=>!v.Self).GroupBy(v=>v.Actor).ToArray();
        return (pending.Length,pending.Count(g=>g.Any(v=>v.Eligible)),pending.Sum(g=>g.Count(v=>v.Used&&!v.Ignore)));
    }
    internal PenSession(IDalamudPluginInterface pi,Vfx legacy,Configuration settings,Pairing pairing,Func<IAvfxPlayer>? openBuiltin=null){
        this.legacy=legacy;this.settings=settings;this.pairing=pairing;
        this.openBuiltin=openBuiltin;
        resolver=new(pi,legacy);
        Events=new(pi);
    }
    private void Disconnect(){
        var previous=avfx;avfx=null;nextPlayerCheck=0;
        previous?.Detach();
    }
    private bool WantsBuiltin(){
        if(WardrobeLights)return true;
        foreach(var e in entries.Values){
            if(!e.Matched||!e.Header!.NativeInputs)continue;
            // Do not install a removal listener merely for a model or an incomplete download.
            // A live player can briefly have no ready layer while revalidating the collection.
            bool requested=e.Requested!=0&&(e.Ready!=0||avfx!=null);
            if(e.Self?settings.PenSelf&&(IsArmed(e)||settings.PenLights&&requested):
                      settings.PenRemote&&settings.PenRemoteLights&&requested)return true;
        }
        return false;
    }
    internal void Begin(double time,ActorId local,PlaybackScene mode=PlaybackScene.World){
        localOwner=local;
        scene=mode;LocalPoseResolved=false;RemotePoseResolved=0;
        LastStand=default;
        now=time;epoch++;remaining=36;observed=0;
        if(wasUnlimited&&!settings.UnlimitedEffects)RestoreLimits();
        wasUnlimited=settings.UnlimitedEffects;
        if(avfx is ActorEffects current)current.Unlimited=settings.UnlimitedEffects;
        Events.Target(InPreview?0:local.Address);
        UpdateSender(local);
        if(builtin!=settings.PenBuiltin){
            Disconnect();builtin=settings.PenBuiltin;
        }
        if(!settings.PenSelf&&!settings.PenRemote&&!WardrobeLights){
            if(builtin)Disconnect();
            enabled=false;nextEnabled=0;Status="Penumbra 槽位关闭";Lights="仅模型";return;
        }
        if(now>=nextEnabled){
            nextEnabled=now+.45;
            try{
                enabled=resolver.Enabled();
                Status=enabled?"已连接 Penumbra":"Penumbra 已停用";
            }catch(Exception){enabled=false;Status="未连接 Penumbra";}
        }
        if(!enabled){if(builtin)Disconnect();Lights="等待 Penumbra";return;}
        if(!(WardrobeLights||settings.PenSelf&&(settings.PenLights||HasEntryVfx)||settings.PenRemote&&settings.PenRemoteLights)){
            if(builtin)Disconnect();
            Lights="仅模型";return;
        }
        if(builtin&&!WantsBuiltin()){Disconnect();Lights="内置 AVFX · 等待光效资源或同步入口";return;}
        if(now<nextPlayerCheck)return;
        nextPlayerCheck=now+1;
        try{
            if(avfx!=null&&(!avfx.Online||!builtin&&!legacy.PenEditorAlive())){
                avfx.Detach();avfx=null;
            }
            avfx??=builtin?openBuiltin?.Invoke()??throw new NotSupportedException("内置 AVFX 不可用"):legacy.PenEditor();
            if(avfx is ActorEffects native)native.Unlimited=settings.UnlimitedEffects;
            if(!avfx.Online)throw new InvalidOperationException(builtin?"内置 AVFX 尚未就绪":"VFXEditor 尚未就绪");
            Lights=(builtin?"内置 AVFX 已连接 · 无需 VFXEditor":"已连接 VFXEditor "+EditorAdapter.Expected)+" · 使用角色收藏集";
        }catch(Exception e){
            Disconnect();Lights="模型可独立播放 · "+e.GetBaseException().Message;
            nextPlayerCheck=builtin&&e is NotSupportedException?double.PositiveInfinity:now+(builtin?.8:3);
        }
    }
    internal void Observe(Playback playback,ActorId actor,ReadOnlySpan<Gear> equipment,Matrix4x4 root,bool self,StandFrame stand=default,HandReadings hands=default){
        // Also discard any proposals left by a previously interrupted observation.
        peerOffers.Clear();
        if(!enabled||equipment.Length<SlotRules.Wearables||!Accepts(actor,self)||
           (self?!settings.PenSelf:!settings.PenRemote||!pairing.HandledActor(actor)))return;
        Guid? collection=null;
        bool valid=true;
        // Recheck the temporary assignment once per actor at the sync poll,
        // even if the individual slots are still on their file cooldown.
        if(InPreview||!self&&pairing.Refreshed){
            if(InPreview&&!legacy.ActorPresent(actor))return;
            try{
                if(!resolver.Collection(actor,self,now,out var actual))return;
                collection=actual;
                if(InPreview){if(self)LocalPoseResolved=true;else RemotePoseResolved++;}
            }catch(Exception){return;}
        }
        bool checkedDuringScan=false;
        bool ResolveCollection(){
            if(collection.HasValue)return true;
            checkedDuringScan=!self;
            try{
                valid=resolver.Collection(actor,self,now,out var current);
                collection=current;
                return self||valid;
            }catch(Exception)when(!self){
                valid=false;
                return false;
            }
        }
        int count=Math.Min(equipment.Length,SlotRules.Count);
        bool hasStand=!InPreview&&settings.PenStanding&&Scene.Compatibility.CanReadStand&&stand.Valid;
        for(int i=0;i<count+(hasStand?1:0);i++){
            bool standing=i==count;
            if(!standing&&!((Slot)i).IsGear())continue;
            var gear=standing?new Gear(stand.Number,0):equipment[i];
            var slot=standing?Slot.Standing:(Slot)i;
            if(self&&(GearOverrideSlots&(1<<(int)slot))!=0)continue;
            if(!slot.Valid(gear.Id,gear.Body))continue;
            var key=(actor,slot);
            if(entries.TryGetValue(key,out var entry)&&(entry.Self!=self||
                collection.HasValue&&entry.Collection!=collection&&!entry.Retry||!entry.MatchesAppearance(gear))){
                Remove(key);entry=null;
            }
            if(entry==null){
                // A cache entry can represent an empty gear slot. Let the
                // observed actor table bound it, not a second works quota.
                entry=new PenEntry(actor,slot,gear,self);
                entries.Add(key,entry);
            }
            entry.Tick=epoch;
            try{
                // A newly decoded peer mesh may finish before the next poll.
                // Check its collection and both aliases before publishing it.
                if(!self&&entry.Decoding is {IsCompleted:false}&&now<entry.Next)continue;
                if(now>=entry.Next||!self&&entry.Decoding!=null){
                    if(!ResolveCollection())break;
                    var equipmentFile=valid?resolver.Entry(entry,false):null;
                    var actorFile=valid?resolver.Entry(entry,true):null;
                    bool conflict=equipmentFile.HasValue&&actorFile.HasValue;
                    var source=conflict?null:equipmentFile??actorFile;
                    if(entry.Retry||entry.Collection!=collection||entry.Root!=source||entry.Conflict!=conflict){
                        Remove(key);
                        entry=new PenEntry(actor,slot,gear,self){Tick=epoch,Collection=collection!.Value};
                        entries.Add(key,entry);
                        if(conflict)entry.Status="同槽还有旧装备入口，请停用 0.2.1 或其他冲突的 PMP";
                        if(source.HasValue){
                            if(FullCache){
                                entry.Status="超过同屏资源预算";Status=entry.Status;
                            }else{
                                Start(entry,source.Value);
                            }
                        }
                    }
                    entry.Eligible=valid;entry.Conflict=conflict;
                    entry.EquipmentRoute=equipmentFile.HasValue;
                    entry.ActorRoute=actorFile.HasValue;
                    entry.Next=now+(self?.4:.65);
                }
                entry.Observed=observed++;
                entry.Hands=hands;
                if(standing)entry.StandReady=false;
                if(!entry.Used||entry.Ignore)continue;
                if(!UpdateAssets(entry)){entry.PauseEntry();continue;}
                var p=entry.Mesh!.Work;
                if(self&&LocalOverride(p)){
                    entry.PauseEntry();entry.ResetMotion();CheckLights(entry,0);
                    entry.EntryStatus="本机已手动添加同一作品";
                    continue;
                }
                var anchor=root;
                if(standing&&!MatchStand(entry,stand,out anchor)){
                    CheckLights(entry,0);
                    entry.StopEntry();continue;
                }
                bool requested=self?settings.PenLights:settings.PenRemoteLights;
                bool lights=requested&&PlayerOnline&&(!builtin||entry.Header!.NativeInputs);
                var options=self?settings.ForPen(p):null;
                // Remote works use only the receiving player's explicit master permissions.
                bool play=options==null||options.Active;
                if(self)CheckEntry(entry,root.Translation,play,playback);
                // File arrival and the ability to start native AVFX are separate conditions.
                // Check only opted-in, unmuted layers, even when there is no AVFX player.
                uint wanted=play&&requested?((1u<<entry.Lights.Length)-1)&~(options?.Mute??0):0;
                var previousReady=entry.Ready;
                CheckLights(entry,wanted);
                if(self)CheckPlacement(entry,options,playback);
                // A late AVFX or socket decode may also become usable between
                // polls. Reuse the actor's check when another slot just did it.
                if(!self&&(entry.Ready&~previousReady)!=0){
                    if(!ResolveCollection())break;
                    if(entry.Collection!=collection){Remove(key);continue;}
                }
                if(!play){entry.ResetMotion();continue;}
                if(p.ContinuousMotion){
                    entry.PrepareMotion(now,wanted,lights);
                    if(entry.Holding)continue;
                    lights=lights&&!entry.SoloFallback&&wanted!=0;
                }
                bool shared=!InPreview&&(p.ContinuousMotion?lights&&settings.PenMotionClock:!standing&&settings.PenClock);
                var choice=options==null
                    ?new Choice(p,p.Spec.Equipment,true,true,lights,shared,~entry.Ready,1,Vector3.Zero)
                    :options.Select(p,shared,lights,entry.Ready);
                if(p.ContinuousMotion)choice=choice with {ModelDelay=settings.PenMotionDelay};
                if(self&&entry.SampleMask!=0)choice=choice with{SampleMask=entry.SampleMask};
                var sample=new ActorSample(actor,anchor,self,gear,true,
                    choice.EmoteMotion==0?ReadEmote(actor,p.Rig?.Emotes):default);
                if(self)playback.Offer(choice,sample);
                else peerOffers.Add((entry,choice,sample));
            }catch(Exception e){
                var source=entry.Root;
                Remove(key);
                var retry=new PenEntry(actor,slot,gear,self){Tick=epoch,Next=now+2,Root=source,
                    Status="暂停 · "+SafeError(e),Collection=Guid.Empty};
                // Use a different generation so the same file is retried without requiring an outfit change.
                retry.Ignore=retry.Retry=true;
                entries.Add(key,retry);
                Status=retry.Status;
            }
        }
        if(self)return;
        if(checkedDuringScan){
            // Include pending reads and held layers, not just visible offers.
            // A valid replacement may already own a freshly opened slot.
            for(int i=0;i<SlotRules.Count;i++){
                var key=(actor,(Slot)i);
                if(entries.TryGetValue(key,out var item)&&(!valid||item.Eligible&&item.Collection!=collection))
                    Remove(key);
            }
        }
        if(valid)foreach(var row in peerOffers)
            if(row.Entry.Eligible)playback.Offer(row.Choice,row.Sample);
        peerOffers.Clear();
    }
    private static string SafeError(Exception e)=>e.GetBaseException() switch{
        FileNotFoundException or DirectoryNotFoundException=>"资源尚未到达",
        IOException=>"本地文件正在更新或暂不可读",
        UnauthorizedAccessException=>"资源不可读取",
        InvalidDataException ex=>ex.Message,
        _=>"资源或收藏集不兼容"
    };
    private void Start(PenEntry e,PenFile file){
        e.Root=file;e.Status="读取装备 AVFX";active++;
        var slot=e.Slot;var gear=e.Gear;
        e.Opening=read.Begin(()=>PenHeader.Read(file.Read(),slot,gear.Id,gear.Body),e.Cancel.Token);
    }
    private bool ModelFilesCurrent(PenEntry entry){
        if(entry.Assets==null||entry.Header==null||entry.Assets.Count!=entry.Header.Textures.Length)return false;
        foreach(var (path,file) in entry.Assets)
            if(resolver.Resolve(entry.Actor,false,path,PenFormat.MaxPicture)!=file)return false;
        return true;
    }
    // Use the live entries themselves as a bounded lookup. Clearing the last
    // one drops the shared Rig, and the renderer prunes by reference as usual.
    // This only runs at adoption after the new actor's own decode, alias and
    // temporary collection checks. Nothing is shared across modes or sessions.
    private PenMesh ReuseRig(PenEntry entry,PenMesh incoming){
        foreach(var other in entries.Values){
            if(other.Self||other.Actor==entry.Actor||other.Actor.IsPose||!other.Eligible||
               other.Mesh is not {} donor||donor.Work.Rig is not {} rig||!incoming.SameModel(donor)||
               !pairing.HandledActor(other.Actor))continue;
            try{
                if(!legacy.ActorPresent(other.Actor)||!resolver.Collection(other.Actor,false,now,out var collection)||
                   collection!=other.Collection||resolver.Entry(other,false)!=null||resolver.Entry(other,true)!=other.Root||
                   !ModelFilesCurrent(other))continue;
            }catch(Exception){continue;} // A departing peer cannot fail the independent load.
            var work=incoming.Work;
            return incoming with{Work=new Project(work.Spec,rig,work.Layers,work.Fingerprint,work.Size)};
        }
        return incoming;
    }
    private bool UpdateAssets(PenEntry e){
        if(e.Opening!=null){
            if(!e.Opening.IsCompleted)return false;
            var header=e.Opening.GetAwaiter().GetResult();
            e.Opening=null;
            if(header==null||!header.Binding.Matches(e.Gear)){
                e.Ignore=true;active--;return false;
            }
            if(header.NativeInputs&&(!e.ActorRoute||e.EquipmentRoute))
                throw new InvalidDataException("独立模型入口不能通过原生装备光效加载");
            e.Header=header;
            e.Status="等待模型贴图";
        }
        if(e.Header==null)return false;
        var h=e.Header;
        if(e.DeferredBytes!=0){
            if(!settings.UnlimitedEffects&&(FullCache||bytes+e.DeferredBytes>DecodeBudget))return false;
            e.DeferredBytes=0;e.NextAssets=0;active++;
        }
        if(e.Decoding!=null){
            if(!e.Decoding.IsCompleted)return false;
            var decoded=e.Decoding.GetAwaiter().GetResult();
            if(!settings.UnlimitedEffects&&bytes+decoded.Work.Size>DecodeBudget){
                // Remember the cost, not the decoded model. The slot and
                // collection still get polled; wait for space or a new root.
                e.DeferredBytes=decoded.Work.Size;e.Decoding=null;e.Assets=null;active--;
                e.Status="超过 256 MiB 解码预算";return false;
            }
            if(decoded.ModelInputs!=null){
                if(!ModelFilesCurrent(e)){
                    e.Decoding=null;e.Assets=null;e.NextAssets=now+.35;e.Found=0;
                    e.Status="角色模型资源已变化";return false;
                }
                decoded=ReuseRig(e,decoded);
                e.NextAssets=now+1.25;
            }
            // Admission and release continue to charge the full per-actor size.
            e.Mesh=decoded;bytes+=decoded.Work.Size;e.Decoding=null;
            e.Lights=decoded.Work.Layers.Select(_=>new PenLight()).ToArray();
            for(int i=0;i<e.Lights.Length;i++){
                var layer=decoded.Work.Layers[i].Info;
                if(!layer.Attached)continue;
                e.BoneOwner=layer.SourceLayer;
                e.BoneMask|=1u<<i;
                e.Lights[i]=e.Lights[e.BoneOwner]; // one file and one collection scan
            }
            e.Status="模型就绪";
        }
        if(e.Mesh==null&&now>=e.NextAssets){
            var files=new Dictionary<string,PenFile>(StringComparer.Ordinal);
            int found=0;long size=0;e.Missing=null;
            foreach(var t in h.Textures){
                var f=resolver.Resolve(e.Actor,e.Self,t.Path,PenFormat.MaxPicture);
                if(f.HasValue){
                    files.Add(t.Path,f.Value);found++;
                    if((size+=f.Value.Length)>160L*1024*1024)throw new InvalidDataException("贴图总量异常");
                }else if(e.Self||!t.Alternate)e.Missing??=t.Role;
            }
            e.Found=found;
            if(e.Missing!=null){
                e.Status=$"等待模型贴图 {found} / {h.Textures.Length}";e.NextAssets=now+.7;return false;
            }
            e.Assets=files;e.Status="还原骨架与动画";
            var token=e.Cancel.Token;var root=e.Root!.Value;var self=e.Self;
            // Large peer works are worth verifying in uncapped scenes.
            // The same per-file and per-work validation still applies.
            bool collectProof=!self&&!InPreview&&(settings.UnlimitedEffects||h.Textures.Length<=8&&size<=16L*1024*1024);
            e.Decoding=read.Begin(()=>PenRead.Mesh(h,root,self,files,token,collectProof),token);
            e.NextAssets=now+1;
            return false;
        }
        if(e.Mesh==null)return false;
        if(now>=e.NextAssets){
            int found=0;
            foreach(var t in h.Textures){
                var current=resolver.Resolve(e.Actor,e.Self,t.Path,PenFormat.MaxPicture);
                if(current!=null)found++;
                if(!e.Self&&t.Alternate)continue;
                if(current!=e.Assets![t.Path]){
                    ReleaseBones(e);DropPlacement(e);e.BoneOwner=-1;e.BoneMask=0;
                    bytes-=e.Mesh.Work.Size;e.Mesh=null;e.NextAssets=now+.35;e.Lights=[];e.Ready=e.Requested=0;e.LastPlayer=null;e.ResetMotion();
                    e.Status="角色模型资源已变化";e.Found=0;e.Missing=t.Role;e.Assets=null;return false;
                }
            }
            e.Found=found;e.NextAssets=now+1.25;
        }
        return true;
    }
    private void CheckLights(PenEntry e,uint wanted){
        if(wanted==0)DropPlacement(e);
        if(wanted==0&&e.Requested==0){e.Ready=0;return;}
        uint previous=Physical(e,e.Requested);
        e.Requested=wanted;wanted=Physical(e,wanted);
        bool revalidate=PlayerOnline&&!ReferenceEquals(e.LastPlayer,avfx);
        e.LastPlayer=PlayerOnline?avfx:null;
        var project=e.Mesh!.Work;
        uint ready=0;
        for(int i=0;i<e.Lights.Length;i++){
            if((e.BoneMask&(1u<<i))!=0)continue;
            var ticket=e.Lights[i];
            if((wanted&(1u<<i))==0){
                if((previous&(1u<<i))!=0)ticket.Forget();
                continue;
            }
            if(revalidate){
                ticket.Ready=false;ticket.Probe=0;ticket.Position=0;ticket.Missing=null;
                ticket.Status="已连接播放端，重新核对文件";
            }
            var path=project.Layers[i].GamePath;
            try{
                if(now>=ticket.Probe&&ticket.Scan==null){
                    var current=resolver.Resolve(e.Actor,e.Self,path,24*1024*1024);
                    if(current!=ticket.Source){
                        ticket.Forget(current);
                        if(current is { } file)ticket.Scan=read.Begin(()=>PenRead.Layer(file),e.Cancel.Token);
                    }else if(!current.HasValue)ticket.Status="尚未收到 AVFX";
                    else if(ticket.Position<0){ticket.Position=0;ticket.Missing=null;}
                    ticket.Probe=now+(current==null?.8:1.25);
                }
                if(ticket.Scan is {IsCompleted:true} work){
                    ticket.Textures=work.GetAwaiter().GetResult();ticket.Scan=null;ticket.Position=0;
                    ticket.Present=new bool[ticket.Textures.Length];
                    if(i==e.BoneOwner||e.Self&&SocketSpace.HasSockets(project))ticket.Resolved=new PenFile?[ticket.Textures.Length];
                    ticket.Status="核对光效贴图";
                }
                if(ticket.Textures is { } maps&&ticket.Source.HasValue){
                    if(ticket.Position>=0){
                        while(remaining>0&&ticket.Position<maps.Length){
                            string tex=maps[ticket.Position];
                            remaining--;
                            bool custom=tex.StartsWith(PenFormat.Short,StringComparison.Ordinal);
                            var resolved=custom?resolver.Resolve(e.Actor,e.Self,tex,24*1024*1024):null;
                            bool found=custom?resolved.HasValue:legacy.Original(tex);
                            if(ticket.Resolved is {} files&&files[ticket.Position]!=resolved){
                                files[ticket.Position]=resolved;ticket.Revision++;
                                ticket.Ready=false;
                            }
                            if(ticket.Present![ticket.Position]!=found)ticket.Confirmed+=found?1:-1;
                            ticket.Present[ticket.Position]=found;
                            if(!found){
                                ticket.Ready=false;
                                if(ticket.Missing==null){
                                    ticket.Status=custom?"缺少光效贴图":"缺少游戏原生贴图";
                                    ticket.Missing=Path.GetFileName(tex);
                                }
                            }
                            ticket.Position++;
                        }
                        if(ticket.Position==maps.Length){
                            ticket.Ready=ticket.Missing==null;ticket.Position=-1;
                            if(ticket.Ready)ticket.Status="资源齐全";
                            else ticket.Probe=now+.9;
                        }
                    }
                }
            }catch(Exception ex){ticket.Forget();ticket.Status=SafeError(ex);ticket.Probe=now+4;}
            if(ticket.Ready)ready|=1u<<i;
        }
        if(e.BoneMask!=0&&CheckBones(e))ready|=e.BoneMask;
        e.Ready=ready&e.Requested;
    }
    // The late draw must already belong to the exact authorized work.
    // Avoid IPC, new resolves and any native handle operations here.
    internal bool PermittedFrame(Instance item){
        var a=item.Sample;var project=item.Choice.Project;
        if(!settings.Enabled||!a.Authorized||!item.Choice.Enabled||!Accepts(a.Key,a.Self)||
           !a.Self&&!pairing.HandledActor(a.Key))return false;
        if(!project.FromPen)return settings.LegacyFolders&&settings.Works.TryGetValue(project.Spec.Id,out var work)&&
            work!=null&&work.Trusted(project)&&(a.Self?work.Self:work.ShareView&&
                (item.Draw==null||settings.ReceiveMesh)&&(!item.Choice.ShowFx||settings.ReceiveVfx));
        if(!enabled||!entries.TryGetValue((a.Key,item.Choice.Binding.Slot),out var entry)||entry.Tick!=epoch||
           entry.Self!=a.Self||entry.Gear!=a.Gear||!entry.Matched||!ReferenceEquals(entry.Mesh?.Work,project))return false;
        if(entry.Slot==Slot.Standing&&!settings.PenStanding)return false;
        if(!a.Self)return settings.PenRemote&&(!item.Choice.ShowFx||settings.PenRemoteLights);
        return settings.PenSelf&&(!item.Choice.ShowFx||settings.PenLights)&&
            (!settings.PenWorks.TryGetValue(project.Spec.Id,out var local)||
             local is {Active:true}&&(item.Draw==null||local.Model));
    }
    public IEffect Start(Project project,EffectLayer layer,ActorId owner,Vector3 position){
        if(!project.FromPen)return LegacyStart(project,layer,owner,position);
        var bridge=avfx;
        if(bridge==null||!bridge.Online||!legacy.ActorPresent(owner)||!entries.TryGetValue((owner,project.Spec.Equipment.Slot),out var e)||
           e.Tick!=epoch||!e.Matched||e.Mesh?.Work!=project||builtin&&e.Header?.NativeInputs!=true||
           !Accepts(owner,e.Self)||!e.Self&&(!settings.PenRemote||!settings.PenRemoteLights||!pairing.HandledActor(owner)))
            throw new InvalidOperationException("等待有效的 Penumbra 光效宿主");
        int n=Array.IndexOf(project.Layers,layer);
        if(n<0||(e.Ready&(1u<<n))==0||e.Lights[n].Source is not PenFile file||
           resolver.Resolve(owner,e.Self,layer.GamePath,24*1024*1024)!=file)
            throw new InvalidOperationException("层资源已变化");
        if(layer.Info.Attached)
            return new BoneEffect(e.Bones??throw new InvalidOperationException("挂点资源已变化"),layer.Info.AttachmentId);
        if(e.Self&&(e.SampleMask&(1u<<n))!=0&&e.Placement?.Player is {} sampled)
            return sampled.Start(layer);
        // An automatic marker can wait. Never let it take the last native handle
        // needed by an admitted, visible layer when a new peer/outfit arrives.
        if(bridge is ActorEffects {Full:true}){
            foreach(var candidate in entries.Values){
                if(candidate.Marker!=MarkerMode.Automatic||candidate.EntryEffect==null)continue;
                candidate.StopEntry();break;
            }
        }
        return bridge is EditorAdapter api?api.SpawnBound(layer,owner,position,true):bridge.Spawn(layer,owner,position);
    }
    internal void End(){
        RetireLegacy(false);
        gone.Clear();
        foreach(var row in entries)if(row.Value.Tick!=epoch)gone.Add(row.Key);
        foreach(var key in gone)Remove(key);
    }
    private void Remove((ActorId,Slot) key){
        if(!entries.Remove(key,out var old))return;
        if(old.Used&&!old.Ignore&&old.DeferredBytes==0)active--;
        DropPlacement(old);
        ReleaseBones(old);
        if(old.Mesh!=null)bytes-=old.Mesh.Work.Size;
        old.Retire();
    }
    internal void Reset(){
        RetireLegacy(true);
        ResetWardrobe();
        LastStand=default;nextManual=nextAutomatic=0;scene=PlaybackScene.World;hadSync=autoSender=LocalPoseResolved=false;RemotePoseResolved=0;
        Events.Target(0);
        foreach(var e in entries.Values)e.Retire();
        entries.Clear();gone.Clear();peerOffers.Clear();bytes=0;active=0;
        nextEnabled=nextPlayerCheck=0;enabled=false;
        Disconnect();Status="等待角色";Lights="等待光效";
    }
    public void Dispose(){Reset();Events.Dispose();}
}
