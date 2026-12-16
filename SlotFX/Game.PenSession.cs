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
    internal int Tick;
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
        Cancel.Cancel();BoneCancel?.Dispose();Cancel.Dispose();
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
    private int epoch,remaining,active;
    private long bytes;
    private double now,nextEnabled,nextPlayerCheck;
    internal string Status{get;private set;}="等待启用";
    internal string Lights{get;private set;}="未启用额外光效";
    internal bool RequireUpload;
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
        scene=mode;LocalPoseResolved=false;RemotePoseResolved=0;
        LastStand=default;
        now=time;epoch++;remaining=36;
        Events.Target(InPreview?0:local.Address);
        UpdateSender(local);
        if(builtin!=settings.PenBuiltin){
            Disconnect();builtin=settings.PenBuiltin;
        }
        if(!settings.PenSelf&&!settings.PenRemote){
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
        if(!(settings.PenSelf&&(settings.PenLights||HasEntryVfx)||settings.PenRemote&&settings.PenRemoteLights)){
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
            if(!avfx.Online)throw new InvalidOperationException(builtin?"内置 AVFX 尚未就绪":"VFXEditor 尚未就绪");
            Lights=(builtin?"内置 AVFX 已连接 · 无需 VFXEditor":"已连接 VFXEditor "+EditorAdapter.Expected)+" · 使用角色收藏集";
        }catch(Exception e){
            Disconnect();Lights="模型可独立播放 · "+e.GetBaseException().Message;
            nextPlayerCheck=builtin&&e is NotSupportedException?double.PositiveInfinity:now+(builtin?.8:3);
        }
    }
    internal void Observe(Playback playback,ActorId actor,ReadOnlySpan<Gear> equipment,Matrix4x4 root,bool self,StandFrame stand=default,HandReadings hands=default){
        if(!enabled||equipment.Length<SlotRules.Wearables||!Accepts(actor,self)||
           (self?!settings.PenSelf:!settings.PenRemote||!pairing.HandledActor(actor.SourceAddress)))return;
        Guid? collection=null;
        bool valid=true;
        if(InPreview){
            if(!legacy.ActorPresent(actor))return;
            try{
                if(!resolver.Collection(actor,self,now,out var actual))return;
                collection=actual;
                if(self)LocalPoseResolved=true;else RemotePoseResolved++;
            }catch(Exception){return;}
        }
        int count=Math.Min(equipment.Length,SlotRules.Count);
        bool hasStand=!InPreview&&settings.PenStanding&&Scene.Compatibility.CanReadStand&&stand.Valid;
        for(int i=0;i<count+(hasStand?1:0);i++){
            bool standing=i==count;
            if(!standing&&!((Slot)i).IsGear())continue;
            var gear=standing?new Gear(stand.Number,0):equipment[i];
            var slot=standing?Slot.Standing:(Slot)i;
            if(!slot.Valid(gear.Id,gear.Body))continue;
            var key=(actor,slot);
            if(entries.TryGetValue(key,out var entry)&&(entry.Self!=self||
                InPreview&&entry.Collection!=collection&&!entry.Retry||!entry.MatchesAppearance(gear))){
                Remove(key);entry=null;
            }
            if(entry==null){
                if(entries.Count>=320)continue;
                entry=new PenEntry(actor,slot,gear,self);
                entries.Add(key,entry);
            }
            entry.Tick=epoch;
            try{
                if(now>=entry.Next){
                    if(collection==null){
                        valid=resolver.Collection(actor,self,now,out var coll);
                        collection=coll;
                    }
                    var equipmentFile=valid?resolver.Entry(entry,false):null;
                    var actorFile=valid?resolver.Entry(entry,true):null;
                    bool conflict=equipmentFile.HasValue&&actorFile.HasValue;
                    var source=conflict?null:equipmentFile??actorFile;
                    if(entry.Retry||entry.Collection!=collection||entry.Root!=source||entry.Conflict!=conflict){
                        Remove(key);
                        entry=new PenEntry(actor,slot,gear,self){Tick=epoch,Collection=collection.Value};
                        entries.Add(key,entry);
                        if(conflict)entry.Status="同槽还有旧装备入口，请停用 0.2.1 或其他冲突的 PMP";
                        if(source.HasValue){
                            if(active>=Math.Min(settings.MaxInstances+5,21)||bytes>224L*1024*1024){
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
                entry.Hands=hands;
                if(standing)entry.StandReady=false;
                if(!entry.Used||entry.Ignore)continue;
                if(!UpdateAssets(entry)){entry.PauseEntry();continue;}
                var p=entry.Mesh!.Work;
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
                CheckLights(entry,wanted);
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
                playback.Offer(choice,new(actor,anchor,self,gear,true));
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
        if(e.Decoding!=null){
            if(!e.Decoding.IsCompleted)return false;
            var decoded=e.Decoding.GetAwaiter().GetResult();
            if(bytes+decoded.Work.Size>256L*1024*1024)throw new InvalidDataException("超过 256 MiB 解码预算");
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
            e.Decoding=read.Begin(()=>PenRead.Mesh(h,root,self,files,token),token);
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
                    ReleaseBones(e);e.BoneOwner=-1;e.BoneMask=0;
                    bytes-=e.Mesh.Work.Size;e.Mesh=null;e.NextAssets=now+.35;e.Lights=[];e.Ready=e.Requested=0;e.LastPlayer=null;e.ResetMotion();
                    e.Status="角色模型资源已变化";e.Found=0;e.Missing=t.Role;e.Assets=null;return false;
                }
            }
            e.Found=found;e.NextAssets=now+1.25;
        }
        return true;
    }
    private void CheckLights(PenEntry e,uint wanted){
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
                    if(i==e.BoneOwner)ticket.Resolved=new PenFile?[ticket.Textures.Length];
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
    public IEffect Start(Project project,EffectLayer layer,ActorId owner,Vector3 position){
        if(!project.FromPen)return legacy.Start(project,layer,owner,position);
        var bridge=avfx;
        if(bridge==null||!bridge.Online||!legacy.ActorPresent(owner)||!entries.TryGetValue((owner,project.Spec.Equipment.Slot),out var e)||
           e.Tick!=epoch||!e.Matched||e.Mesh?.Work!=project||builtin&&e.Header?.NativeInputs!=true||
           !Accepts(owner,e.Self)||!e.Self&&!pairing.HandledActor(owner.SourceAddress))
            throw new InvalidOperationException("等待有效的 Penumbra 光效宿主");
        int n=Array.IndexOf(project.Layers,layer);
        if(n<0||(e.Ready&(1u<<n))==0||e.Lights[n].Source is not PenFile file||
           resolver.Resolve(owner,e.Self,layer.GamePath,24*1024*1024)!=file)
            throw new InvalidOperationException("层资源已变化");
        if(layer.Info.Attached)
            return new BoneEffect(e.Bones??throw new InvalidOperationException("挂点资源已变化"),layer.Info.AttachmentId);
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
        gone.Clear();
        foreach(var row in entries)if(row.Value.Tick!=epoch)gone.Add(row.Key);
        foreach(var key in gone)Remove(key);
    }
    private void Remove((ActorId,Slot) key){
        if(!entries.Remove(key,out var old))return;
        if(old.Used&&!old.Ignore)active--;
        ReleaseBones(old);
        if(old.Mesh!=null)bytes-=old.Mesh.Work.Size;
        old.Retire();
    }
    internal void Reset(){
        LastStand=default;nextManual=nextAutomatic=0;scene=PlaybackScene.World;hadSync=autoSender=LocalPoseResolved=false;RemotePoseResolved=0;
        Events.Target(0);
        foreach(var e in entries.Values)e.Retire();
        entries.Clear();gone.Clear();bytes=0;active=0;
        nextEnabled=nextPlayerCheck=0;enabled=false;
        Disconnect();Status="等待角色";Lights="等待光效";
    }
    public void Dispose(){Reset();Events.Dispose();}
}
