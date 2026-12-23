using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

internal sealed partial class DressingRoom
{
    private readonly Configuration config;
    private readonly CancellationToken lifetime;
    private readonly IDataManager game;
    private readonly PenSession pen;
    private readonly LocalBridge bridge;
    private readonly Action<string> report;
    private readonly SemaphoreSlim worker=new(1,1);
    private readonly LatePose poses=new();
    private RaceMap? races;
    private readonly SkinFiles skinFiles=new();
    private readonly List<Garment> clothing=[];
    private readonly List<LocalPlayback> animations=[];
    private Task<ModIndex>? scan;
    private Task<ModPart[]>? originalScan;
    private ModPart[]? originals;
    internal bool HasCatalog=>originals!=null;
    private Task<OutfitLoad>? loading;
    private CancellationTokenSource? stop;
    private OutfitLoad? current,candidate;
    private OutfitPiece[]? requested;
    private OutfitBody? requestedBody;
    internal OutfitBody? WornBody {get;private set;}
    // Queue successive clicks against the same staged profile. In particular,
    // a pending explicit default skin is different from no pending request.
    internal string EditingSkin=>requestedBody==null?config.WardrobeSkin:requestedBody.Skin?.Source??"";
    internal string EditingSkeleton=>requestedBody?.Skeleton??config.WardrobeSkeleton;
    internal OutfitBody CopyBody()=>requestedBody?.Copy()??OutfitBody.Current(config);
    internal bool ProfileChanged;
    internal void ApplyBody(OutfitBody body){
        if(Selection.Count!=0)Apply(Selection,body);
        else{body.Remember(config);ProfileChanged=true;}
    }
    private ModIndex? loadedFrom;
    private ulong wearer;
    private bool rescan,clear,mountIssue,waitingPose;
    private int requestedRace;
    private double waitingSince;
    private int slots;
    internal bool Override;
    internal Func<ModIndex,ModIndex> CatalogView {private get;init;}=PlayerCatalog.Project;
    internal ModIndex Index {get;private set=>field=CatalogView(value);} = ModIndex.Empty;
    internal bool Scanning=>rescan||scan!=null||originalScan!=null;
    internal bool Loading=>loading!=null||candidate!=null||requested!=null||clear;
    internal bool HasFrames=>slots!=0||poses.Lights>0;
    internal bool HasRigs=>current!=null||candidate!=null;
    internal object? ActiveOutfit {get;private set;}
    internal int OriginalSlots=>poses.Drawn&slots&~poses.Missing;
    internal int SkinSlots=>poses.Skinned&OriginalSlots;
    internal bool WaitingPose=>waitingPose;
    internal bool MissingLight=>mountIssue||config.PenLights&&(poses.LightUnavailable||clothing.Any(p=>p.Model.LightIssue!=null));
    internal bool InUse=>Scanning||Loading||current!=null||bridge.CleanupPending;
    internal int MissingMaterials=>clothing.Sum(g=>g.Model.MissingMaterials+g.Model.MissingTextures);
    internal int Fallbacks=>clothing.Sum(g=>g.Substitutions);
    internal int MovingChains=>clothing.Sum(g=>g.MovingChains);
    internal int MotionChains=>clothing.Sum(g=>g.Model.Motion?.Count??0);
    internal void SetMotion(bool enabled){
        if(config.WardrobeMotion==enabled)return;
        config.WardrobeMotion=enabled;
        foreach(var g in clothing)g.ResetMotion();
        if(!clear&&Selection.Any(p=>Index.Find(p) is {Key.Effect:false,LightOnly:false}))
            Apply(Selection,requestedBody);
    }
    internal int Layers=>poses.Lights+animations.Sum(a=>a.Player.ActiveLayers);
    internal int Triangles=>current?.Triangles??0;
    internal string? Error {get;private set;}
    internal IReadOnlyList<LoadedPiece> Worn=>current?.OutfitItems??Array.Empty<LoadedPiece>();
    private IReadOnlyList<OutfitPiece> AllSelected=>requested??(clear||current==null?Array.Empty<OutfitPiece>():current.Items.Select(x=>x.Piece).ToArray());
    internal IReadOnlyList<OutfitPiece> Selection=>AllSelected.Where(x=>x.Manual==null).ToArray();
    internal string State=>$"试衣间 · {Worn.Count} 件 · {Triangles} 面 · 光效 {Layers}/{current?.Layers??0} · 替代挂点 {Fallbacks} · 缺图 {MissingMaterials} · 覆盖 {Override}"+(Error==null?"":" · "+Error);
    internal string PoseState(bool en)=>en
        ?$"Scene poses {poses.Captured} · moved roots {poses.Moved} · discarded {poses.Dropped}"
        :$"绘制前重采 {poses.Captured} · 根位置变化 {poses.Moved} · 失效帧 {poses.Dropped}";
    internal DressingRoom(IDalamudPluginInterface pi,IDataManager data,Vfx vfx,PenSession session,Configuration settings,
        CancellationToken lifetime,Action<string> report){
        this.lifetime=lifetime;game=data;pen=session;config=settings;this.report=report;
        bridge=new(pi,session,vfx,report);
        string? privateFolder=null;
        try{privateFolder=pi.GetPluginConfigDirectory();}catch(Exception){}
        privateRoot=string.IsNullOrWhiteSpace(privateFolder)?"":IndependentLibrary.DirectoryFor(privateFolder);
    }
    internal void Scan(){if(scan==null)rescan=true;}
    internal void LoadCatalog(){
        if(originalScan!=null||originals!=null)return;
        if(Index==ModIndex.Empty)Scan();
        originalScan=Task.Run(()=>GameCatalog.Load(game,lifetime),lifetime);
        Observe(originalScan);
    }
    private int pickerRace;
    internal void ObserveBody(ActorId actor)=>pickerRace=BodyPose.ReadRace(actor);
    internal OutfitPiece Choose(ModPart item)=>item.SelectFor(pickerRace,
        !config.StandaloneWardrobe&&item.Mod.Original==null&&config.ModDirectory==""&&item.Mod.Groups.Length!=0?bridge.CurrentOptions(item.Mod):null);
    internal Task<PieceMenu> InspectOptions(ModPart item,OutfitPiece choice,CancellationToken token){
        var snapshot=choice.Copy();
        var race=pickerRace;
        var tree=races;
        var task=Task.Run(()=>PieceMenu.Inspect(item,snapshot,race,tree,token,Vanilla),token);
        Observe(task);
        return task;
    }
    private void Cancel(){
        stop?.Cancel();stop?.Dispose();stop=null;requested=null;requestedBody=null;candidate=null;loading=null;requestedRace=0;waitingSince=0;
    }
    private void Failed(string issue){Cancel();Error=issue;report("试衣间 · "+issue);}
    internal void Apply(IEnumerable<OutfitPiece> selection,OutfitBody? body=null)=>
        QueueAll(selection.Where(p=>p.Manual==null).Concat(ManualSelection),body);
    private void QueueAll(IEnumerable<OutfitPiece> selection,OutfitBody? body=null){
        var list=selection.Select(p=>p.Copy()).ToArray();
        // A clear retires the previous display on the next framework tick.
        // A second click can replace the next selection, not undo retirement.
        Cancel();Error=null;
        if(list.Length==0){clear=true;return;}
        if(list.Count(p=>p.Manual==null)>Outfit.MaxPieces){Error="最多穿戴 "+Outfit.MaxPieces+" 件";return;}
        if(body!=null&&!body.Sane){Error="身体选项已变更，请重新选择";return;}
        requested=list;requestedBody=body?.Copy();
        if(Index==ModIndex.Empty)Scan();
        if(list.Any(p=>p.Source.StartsWith(GameCatalog.Prefix,StringComparison.Ordinal)))LoadCatalog();
    }
    internal void Change(OutfitPiece p,bool remove=false){
        var items=Selection.ToList();
        int at=items.FindIndex(p.Same);
        if(at>=0){
            if(remove)items.RemoveAt(at);
            else items[at]=p;
        }else if(!remove)items.Add(p);
        Apply(items,requestedBody);
    }
    internal void CancelChange(){Cancel();Error=null;}
    internal void ClearOutfit(){Apply([]);Override=false;}
    internal void Clear(){QueueAll([]);Override=false;}
    internal void Poll(ulong id,double now){
        bridge.Poll(now);
        skinFiles.Serve(bridge.Skin);
        if(id!=0&&wearer!=0&&wearer!=id){
            Clear();previousManual=null;
        }
        if(id!=0)wearer=id;
        if(clear||sourceChanged&&current!=null){
            clear=false;Retire();current=null;loadedFrom=null;
        }
        if(rescan)ObserveDisabledImports();
        // A scan from a previous source can finish at any time. Never publish
        // its index, even if the replacement directory fails to open.
        if(rescan&&scan is {IsCompleted:true})scan=null;
        if(rescan&&scan==null){
            rescan=false;
            try{
                string? directory=LibraryDirectory;
                if(!config.StandaloneWardrobe&&string.IsNullOrWhiteSpace(directory))try{directory=bridge.Directory();}catch(Exception){directory=null;}
                scan=ScanImports(directory);
                Observe(scan);
            }catch(Exception){Error="请检查模组来源";Cancel();}
        }
        if(!rescan&&scan is {IsCompleted:true} task){
            scan=null;
            try{
                var next=task.GetAwaiter().GetResult();
                bool importEdit=FinishImportScan();
                Index=originals!=null?GameCatalog.Merge(next,originals):next;Error=null;
                if(sourceChanged&&!rescan){
                    sourceChanged=false;
                    // An explicitly changed library cannot keep drawing an
                    // absent old mod or silently swap in a namesake.
                    if(requested!=null||current!=null){
                        var keep=AllSelected.Where(p=>Index.Find(p)!=null||
                            p.Source.StartsWith(GameCatalog.Prefix,StringComparison.Ordinal)&&originalScan!=null)
                            .Select(p=>p.Copy()).ToArray();
                        var sources=Index.Resources.Select(m=>m.Id).ToHashSet(StringComparer.Ordinal);
                        foreach(var piece in keep)piece.Materials.RemoveAll(m=>m.Source!=piece.Source&&!sources.Contains(m.Source));
                        if(keep.Length!=AllSelected.Count)Clear();
                        if(keep.Length>0){
                            if(clear){Retire();current=null;loadedFrom=null;}
                            QueueAll(keep,requestedBody);
                        }
                    }
                }else if(requested!=null)QueueAll(requested,requestedBody);
                else if(current!=null&&!importEdit){
                    if(ChangesImportOrigin(current))Failed("模组来源已变更，请重新选择");
                    else QueueAll(AllSelected,requestedBody);
                }
            }catch(Exception e){
                if(sourceChanged){
                    sourceChanged=false;Override=false;
                    Index=originals!=null?GameCatalog.Merge(ModIndex.Empty,originals):ModIndex.Empty;
                }
                Failed("读取模组目录失败 · "+e.GetBaseException().Message);
            }
        }
        if(originalScan is {IsCompleted:true} catalog){
            originalScan=null;
            try{
                originals=catalog.GetAwaiter().GetResult();
                var prior=Index;
                Index=GameCatalog.Merge(prior,originals);
                if(ReferenceEquals(loadedFrom,prior))loadedFrom=Index;
            }catch(Exception e){
                string error="读取原版物品失败 · "+e.GetBaseException().Message;
                if(requested?.Any(p=>p.Source.StartsWith(GameCatalog.Prefix,StringComparison.Ordinal))==true)Failed(error);
                else{Error=error;report(error);}
            }
        }
        if(loading is {IsCompleted:true} load){
            loading=null;
            try{
                candidate=load.GetAwaiter().GetResult();
                waitingSince=now;
            }catch(Exception e){Failed(e.GetBaseException().Message);}
        }
        if(candidate is {} nextSet&&(nextSet.UploadError!=null||!nextSet.Ready&&now-waitingSince>25))
            Failed(nextSet.UploadError??"贴图未就绪，请重新应用");
    }
    private static void Observe(Task job)=>_=job.ContinueWith(t=>{_=t.Exception;},CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    internal static bool VanillaAsset(string path)=>LocalFiles.GamePath(path)&&
        (Path.GetExtension(path) is ".tex" or ".mtrl" or ".mdl" or ".imc"||
         path.StartsWith("vfx/",StringComparison.Ordinal)&&path.EndsWith(".atex",StringComparison.Ordinal)||
         UnarmedGrip.Asset(path)||GearVfx.Asset(path)||SocketFallback.Asset(path)||RaceMap.IsEquipmentTable(path)||
         path is "chara/xls/equipmentparameter/equipmentparameter.eqp" or
            "chara/base_material/stainingtemplate_gud.stm" or "chara/base_material/stainingtemplate.stm");
    private byte[]? Vanilla(string path){
        if(lifetime.IsCancellationRequested||!VanillaAsset(path))return null;
        return game.GetFile(path)?.Data;
    }
    private void Begin(int race){
        if(requested is not {} goal||Scanning||Index==ModIndex.Empty)return;
        var index=Index;
        // A failed scan can leave the old catalog visible. It cannot grant
        // a new lease on a disabled private source.
        if(disabledImports.Count!=0&&goal.Any(p=>Revoked(p,index,disabledImports))){
            Failed("本地模组已停用，请刷新后重新选择");return;
        }
        if(current!=null&&ChangesImportOrigin(current,goal)){
            Failed("模组来源已变更，请重新选择");return;
        }
        var profile=requestedBody??OutfitBody.Current(config);
        var body=index.Skins.FirstOrDefault(s=>s.Id==profile.Skin?.Source);
        var skeleton=index.Skeletons.FirstOrDefault(s=>s.Id==profile.Skeleton);
        bool missingBody=profile.Skin!=null&&body==null||profile.Skeleton.Length>0&&skeleton==null;
        if(requestedBody!=null&&missingBody){Failed("套装需要的皮肤或骨架不在当前模组库");return;}
        if(body==null)profile.Skin=null;
        if(skeleton==null)profile.Skeleton="";
        requestedBody=profile;
        var useCollection=!config.StandaloneWardrobe&&pen.Connected&&body==null&&config.ModDirectory.Length==0;
        var keep=ReferenceEquals(index,loadedFrom)&&profile.Matches(WornBody)?current:null;
        int max=config.WorkLimit,layers=config.LayerLimit;
        bool motion=config.WardrobeMotion;
        stop=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token=stop.Token;
        requestedRace=race;
        loading=Task.Run(async ()=>{
            await worker.WaitAsync(token).ConfigureAwait(false);
            try{
                token.ThrowIfCancellationRequested();
                if(races==null){
                    try{races=game.GetFile(RaceMap.Path)?.Data is {} raw?new RaceMap(raw,Vanilla):RaceMap.Empty;}
                    catch(Exception){races=RaceMap.Empty;}
                }
                var result=OutfitLoad.Load(index,goal,race,max,layers,Vanilla,game.FileExists,token,keep,races,
                    IndependentSkin(index.Root,body,useCollection,token,profile.Skin),skeleton,motion);
                if(!readFabric&&result.Items.Any(p=>p.Model!=null&&p.Rig.Geometry.Any(g=>
                    g.Surface.Gear is {} surface&&(surface.Maps&GearMaps.FabricDetail)!=0)))
                    LoadFabric(token);
                return result;
            }finally{worker.Release();}
        },token);
        Observe(loading);
    }
    internal void PrepareTextures(Textures images){
        current?.Prepare(images);
        candidate?.Prepare(images);
    }
    internal void Keep(HashSet<Rig> set){
        if(current!=null)set.UnionWith(current.Rigs);
        if(candidate!=null)set.UnionWith(candidate.Rigs);
    }
    internal void DeviceLost(){
        if(current!=null)current.Uploaded=false;
        if(candidate!=null)candidate.Uploaded=false;
    }
    private void Retire(){
        foreach(var a in animations)a.Player.Dispose();
        animations.Clear();clothing.Clear();bridge.Revoke();poses.Clear();
        ActiveOutfit=null;WornBody=null;
        slots=0;mountIssue=waitingPose=false;
    }
    internal void Pause(ulong id,double now,bool transient=false){
        slots=0;pen.ResetWardrobe();ResetReservation();
        foreach(var g in clothing)g.ResetMotion();
        foreach(var a in animations)a.Player.Dispose();
        bridge.Revoke();poses.Clear();
    }
    private void RetireMissing(OutfitLoad next){
        // An unchanged piece keeps its timeline and its own native handles,
        // even when an adjacent piece in the same slot is taken off.
        for(int i=animations.Count-1;i>=0;i--){
            var old=animations[i];
            if(next.Items.Any(old.Matches))continue;
            old.Player.Dispose();animations.RemoveAt(i);
        }
        if(next.Mounts.Count==0)bridge.Revoke();
    }
    private void Commit(OutfitLoad next){
        RetireMissing(next);
        var before=clothing.ToArray();
        clothing.Clear();mountIssue=waitingPose=false;
        RememberManual(next.ManualItems);
        current=next;loadedFrom=Index;ActiveOutfit=new object();
        WornBody=requestedBody;
        if(WornBody!=null&&!WornBody.Matches(OutfitBody.Current(config))){
            WornBody.Remember(config);ProfileChanged=true;
        }
        foreach(var item in next.Items){
            if(item.Model is {} m){
                var garment=before.FirstOrDefault(x=>ReferenceEquals(x.Model,m)&&x.Slot==item.Key.Slot)??new(m,item.Key.Slot);
                if(garment.Light is {} player){
                    player.Selection=item.Piece;
                    player.Weapon=item.Key.Slot.IsWeapon();
                }
                clothing.Add(garment);
            }
            if(item.Effect is {} e){
                var existing=animations.FirstOrDefault(a=>a.Matches(item));
                if(existing==null)animations.Add(new LocalPlayback(e,item.Piece,report));
                else existing.Adopt(item);
            }
        }
        Cancel();Error=null;
    }
    // Called after the normal scene policy has validated the player, before
    // PenSession scans slots. Garments reserve slots, effects reserve works.
    internal void Before(ActorId actor,bool preview,double now,List<MeshFrame> output,bool sceneReady=true,bool character=false,
                         PhotoTimeline? photo=null){
        poses.Reset();
        slots=0;pen.ResetWardrobe();ResetReservation();
        waitingPose=false;
        if(current==null&&requested==null)return;
        int race=BodyPose.ReadRace(actor);
        if(race==0&&requested!=null&&requested.Any(p=>Index.Find(p) is {Key.Effect:false})){
            if(!BodyPose.Available)Failed("当前结构库不支持普通装备");
            else waitingPose=true;
            return;
        }
        if(requested!=null&&requestedRace!=race&&(candidate!=null||loading!=null))QueueAll(requested,requestedBody);
        if(current is {OrdinarySlots:>0} old&&old.Race!=race&&requested==null&&Error==null)Apply(Selection);
        if(requested!=null&&candidate==null&&loading==null)Begin(race);
        if(!rescan&&scan==null&&candidate is {Ready:true} next){
            if(!config.UnlimitedEffects&&next.ManualItems.Length>0&&!next.ReducingRack&&
                (next.Items.Count(x=>x.Effect!=null||x.Model?.LightOnly==true)>config.MaxInstances||
                 next.Layers>config.MaxLayers||next.Items.Where(x=>x.Effect!=null).Sum(x=>(long)x.Rig.TriangleCount)>Playback.TriangleBudget))
                Failed("超过特效上限，可在显示选项中调整");
            else Commit(next);
        }
        var set=current;
        if(set is not {Ready:true}||set.OrdinarySlots!=0&&set.Race!=race){
            foreach(var piece in clothing)piece.ResetMotion();
            return;
        }
        poses.PreviewEmpty=config.PreviewEmptyHands;
        poses.MoveChains=config.WardrobeMotion&&!preview&&!actor.IsPose;
        poses.Begin(actor,output,!actor.IsPose||character);
        foreach(var piece in clothing){
            if(!piece.Model.LightOnly){
                if(!poses.Collect(piece,now)){waitingPose=true;continue;}
                slots|=1<<(int)piece.Slot;
            }
            if(config.PenLights&&piece.Light!=null&&poses.Lights<config.LayerLimit)poses.CollectLight(piece,now,photo);
        }
        pen.GearOverrideSlots=slots;
        if(config.PenSelf)ReserveEffects(set);
        pen.WardrobeSlots=slots;
        pen.WardrobeLights=!config.StandaloneWardrobe&&config.PenSelf&&config.PenLights&&set.Mounts.Count!=0;
        // Original gear stays equipped. Only a completed graphics submission
        // for this exact outfit may authorize hiding individual draw calls.
    }
    internal bool RefreshPose(ActorId actor,IObjectTable objects,List<MeshFrame> output){
        int previous=poses.Captured;
        if(!poses.Refresh(actor,objects,output))waitingPose=true;
        return poses.Captured!=previous;
    }
    internal void Effects(ActorId actor,Matrix4x4 root,double now,List<MeshFrame> output,PhotoTimeline? photo=null){
        mountIssue=false;
        if(current==null||animations.Count==0)return;
        if(!config.PenSelf||!current.Ready||(slots&current.EffectSlots)==0){
            foreach(var a in animations)a.Player.Dispose();
            bridge.Revoke();return;
        }
        bool mapped=config.PenLights&&!config.StandaloneWardrobe&&bridge.Ensure(actor,current.Mounts,now);
        if(!config.PenLights||config.StandaloneWardrobe)bridge.Revoke();
        foreach(var a in animations){
            if(!a.Playing){a.Player.Dispose();continue;}
            if(!poses.Anchor(a.Work.Project,root,out var anchor)){
                waitingPose=true;a.Player.Dispose();continue;
            }
            int first=output.Count;
            var settings=a.Piece.Manual;
            var player=mapped&&settings==null?pen.LocalPlayerFor(actor,a.Work.Native):null;
            mountIssue|=a.Lights&&a.Work.Mounts.Count!=0&&player?.Online!=true&&a.Work.Portable?.Complete!=true;
            var signal=settings is {EmoteMotion:>0}?default:pen.ReadEmote(actor,a.Work.Project.Rig?.Emotes);
            a.Player.Draw(actor,anchor,player,bridge.Verify,now,config.PenMotionDelay,output,a.Lights,photo,settings,signal,a.Piece.Sockets);
            poses.CollectEffects(output,first,root,a.Player.Live);
            mountIssue|=a.Player.Failures>0;
        }
    }
    internal void Shutdown(ulong id,double now){
        Cancel();Retire();current=null;
        if(bridge.CleanupPending&&!bridge.Revoke())report("试衣间 · 仍有临时光效资源，请重载 Penumbra");
    }
    internal void Fault(ulong id,double now,Exception error){
        Pause(id,now);Clear();Error=error.GetBaseException().Message;
        report("试衣间 · "+Error);
    }
}
