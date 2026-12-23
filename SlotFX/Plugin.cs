using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using SlotFX.Core;
using SlotFX.Game;
using SlotFX.Wardrobe;
using SlotFX.Footprints;

namespace SlotFX;

public sealed partial class Plugin : IDalamudPlugin
{
    private const string Command="/slotfx";
    private readonly IDalamudPluginInterface pi;
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly ICondition condition;
    private readonly IObjectTable objects;
    private readonly ICommandManager commands;
    private readonly IPluginLog log;
    private readonly ITextureProvider textures;
    private readonly IDataManager gameData;
    private readonly IGameGui gui;
    private readonly IAddonLifecycle addons;
    private readonly string root;
    private readonly Configuration config;
    private readonly Vfx vfx;
    private readonly Pairing pairs;
    private readonly GPoseActors poseActors;
    private PlaybackScene mode;
    private SceneSignals signals;
    private readonly PenSession pen;
    private readonly Playback playback;
    private readonly PhotoTimeline photo=new();
    private readonly object gate=new();
    private readonly CancellationTokenSource cancel=new();
    private HandReadings selfHands;
    private readonly Gear[] selfGear=new Gear[SlotRules.Count], otherGear=new Gear[SlotRules.Count];
    private readonly List<Choice> mine=[], others=[];
    private readonly List<MeshFrame> meshFrames=[];
    private readonly Queue<string> notices=new();
    private readonly Stopwatch clock=Stopwatch.StartNew();
    private Catalog catalog=Catalog.Empty;
    private Task<Catalog>? loading;
    private readonly WindowSystem windows=new("SlotFX");
    private readonly SettingsWindow settingsWindow;
    private readonly DressingRoom room;
    private readonly FootRuntime feet;
    private readonly LayerVisibility visibility;
    private readonly Portraits portraits=new();
    private readonly FittingWindow fittingWindow;
    private readonly EffectsWindow effectsWindow;
    private bool disposed, saved=true, dirty=true, remount=true, restart, mounted, commandRegistered,refreshPen;
    private double saveAt, nextCheck;
    private Scene.Status localState=Scene.Status.Inactive;
    private string activity="等待载入";
    private uint territory;
    private string senderInfo="请穿戴作品并启用总开关后核对";
    private Project? senderProject;
    private double nextSenderCheck;
    private Matrix4x4 localRoot;
    private ActorId self;

    public Plugin(IDalamudPluginInterface pi,IFramework framework,IClientState client,ICondition condition,
        IObjectTable objects,ICommandManager commands,IDataManager data,IPluginLog log,ITextureProvider textures,IGameGui gui,
        ISigScanner scanner,IGameInteropProvider interop,IAddonLifecycle addons)
    {
        this.pi=pi;this.framework=framework;this.client=client;this.condition=condition;
        gameData=data;
        this.objects=objects;this.commands=commands;this.log=log;this.textures=textures;this.gui=gui;this.addons=addons;
        settingsWindow=new SettingsWindow(this);
        root=pi.AssemblyLocation.DirectoryName??throw new InvalidOperationException("找不到插件目录");
        config=pi.GetPluginConfig() as Configuration??new Configuration();
        if(config.Version<Configuration.CurrentVersion)saved=false;
        config.Sanitize();
        vfx=new Vfx(pi,data,objects,Report);
        pairs=new Pairing(pi,vfx,PlayerSources);
        poseActors=new GPoseActors(pi,objects);
        pen=new PenSession(pi,vfx,config,pairs,new NativeFxFactory(scanner,interop,framework).Open){
            RequireUpload=true,EmoteReader=ActorEmotes.ForScene(vfx)};
        equippedRoots=new(pen.PermittedFrame);
        playback=new Playback(pen,Report);
        room=new DressingRoom(pi,data,vfx,pen,config,cancel.Token,Report);
        feet=new FootRuntime(pi,data,vfx,pen,cancel.Token,Report);
        visibility=new LayerVisibility(scanner,interop,framework,Report,ShownOutfit);
        frameHooks=new FrameStageHooks(scanner,interop,framework,BeforePresent,BeforeDraw2D,BeforeHud,filterDepth.EndPresent);
        fittingWindow=new FittingWindow(this);
        effectsWindow=new EffectsWindow(this);
        try{
            windows.AddWindow(settingsWindow);
            windows.AddWindow(fittingWindow);
            windows.AddWindow(effectsWindow);
            commandInfo=new CommandInfo(OnCommand);
            UpdateLanguage();
            commandRegistered=commands.AddHandler(Command,commandInfo);
            if(!commandRegistered)Report("命令 /slotfx 已被占用，请从插件列表打开设置");
            pi.UiBuilder.DisableUserUiHide=true;
            pi.UiBuilder.DisableGposeUiHide=true;
            // The host may classify GPose as a cutscene as well. Keep the draw
            // callback available and let the frame's scene policy gate playback.
            pi.UiBuilder.DisableCutsceneUiHide=true;
            pi.UiBuilder.Draw+=Draw;
            pi.UiBuilder.ResizeBuffers+=OnResize;
            pi.UiBuilder.OpenMainUi+=Open;
            pi.UiBuilder.OpenConfigUi+=Open;
            framework.Update+=Update;
            Scan();
        }catch{Dispose();throw;}
    }
    private void Open(){lock(gate){if(disposed)return;advanced=photoPage=false;settingsWindow.IsOpen=true;}}
    private void OnCommand(string command,string args){
        lock(gate){
            if(disposed)return;
            if(PhotoCommand(args.Trim()))return;
            switch(args.Trim().ToLowerInvariant()){
                case "on": SetEnabled(true);break;
                case "stop":case "off":SetEnabled(false);break;
                case "reload":Scan();break;
                case "restart":restart=true;break;
                case "more":photoPage=false;advanced=true;settingsWindow.IsOpen=true;break;
                case "wardrobe":case "try":case "试衣间":OpenWardrobe();break;
                case "fx":case "特效栏":OpenEffects();break;
                case "footprints":case "脚印":OpenWardrobe();footTab=true;footFilter="";break;
                case "source":case "来源":OpenWardrobe();libraryTab=true;folderInput=room.LibraryDirectory;break;
                case "clear":room.Clear();SelectFoot(null);break;
                default:settingsWindow.Toggle();advanced=photoPage=false;break;
            }
        }
    }
    private void Scan(){
        if(loading!=null)return;
        var folder=root;
        var token=cancel.Token;
        loading=config.LegacyFolders?Task.Run(()=>Catalog.Scan(folder,token),token):Task.FromResult(Catalog.Empty);
    }
    private void Report(string text){
        if(notices.TryPeek(out _) && notices.Last()==text)return;
        if(notices.Count>=20)notices.Dequeue();
        notices.Enqueue(text);
        log.Warning("{Detail}",text);
    }
    private void SetEnabled(bool enabled){
        config.Enabled=enabled;
        Changed(true);
        if(!enabled){photo.Reset();resetDevice=true;DropOldScene();}
    }
    private void Changed(bool reloadResources=false){
        dirty=true;remount|=reloadResources;
        saved=false;saveAt=clock.Elapsed.TotalSeconds+.4;
    }
    private void Save(){
        if(saved)return;
        try{pi.SavePluginConfig(config);saved=true;}
        catch(Exception e){
            Report("无法保存设置 "+e.GetBaseException().Message);
            saveAt=clock.Elapsed.TotalSeconds+15;
        }
    }
    private ulong PlayerId(){
        try{return objects.LocalPlayer?.GameObjectId??0;}catch(Exception){return 0;}
    }
    private void Stop(bool transient=false){
        photo.Reset();
        visibility.Clear();
        equippedRoots.Clear();
        DropOldScene();
        meshFrames.Clear();
        feet.Reset();
        if(room.InUse)room.Pause(PlayerId(),clock.Elapsed.TotalSeconds,transient);
        playback.Clear();
        pen.Reset();
        poseActors.Reset();
        if(mounted){vfx.Revoke();mounted=false;}
        pairs.Reset();
        mine.Clear();others.Clear();
        senderProject=null;nextSenderCheck=0;
        remount=dirty=true;
    }
    private IEnumerable<PairSource> PlayerSources(){
        foreach(var candidate in objects.PlayerObjects)
            if(candidate is IPlayerCharacter player&&player.IsValid())
                yield return new(player.GameObjectId,player.ObjectIndex,player.Address);
    }
    private void Prepare(){
        var all=new List<Choice>();
        mine.Clear();others.Clear();
        foreach(var p in catalog.Projects){
            var options=config.For(p);
            var local=options.Select(p,config,false);var remote=options.Select(p,config,true);
            if(local.Enabled)mine.Add(local);
            if(remote.Enabled)others.Add(remote);
            if(local.Enabled||remote.Enabled)
                all.Add(local with {Enabled=true, ShowFx=local.Enabled&&local.ShowFx || remote.Enabled&&remote.ShowFx});
        }
        if(remount){
            playback.Clear();
            pairs.Reset();
            vfx.Configure(all);
            mounted=true;
            nextCheck=clock.Elapsed.TotalSeconds+1;
        }
        foreach(var choices in new[]{mine,others}){
            for(int i=0;i<choices.Count;i++){
                var c=choices[i];
                if(!vfx.Ready(c.Project))choices[i]=c with {ShowFx=false};
            }
        }
        if(others.Count==0&&!config.PenRemote)pairs.Reset();
        remount=dirty=false;
    }
    private string? PauseReason(){
        if(!Scene.CanReadScene)return Scene.Reason(Scene.Status.IncompatibleLayout);
        if(!client.IsLoggedIn||framework.IsFrameworkUnloading||condition[ConditionFlag.LoggingOut])return "等待登录";
        if(client.IsPvP)return "对战区域已暂停";
        if(condition[ConditionFlag.BetweenAreas]||condition[ConditionFlag.BetweenAreas51])return "等待切换区域";
        return null;
    }
    private void Update(IFramework _)
    {
        lock(gate){
            if(disposed)return;
            try{
                Advance();BeginSceneFrame();
                if(CanFilterGear)visibility.Update(self,room.ActiveOutfit,room.OriginalSlots,skinSlots:room.SkinSlots);
                else{visibility.Clear();sceneQueue.Revoke();}
            }
            catch(Exception e){
                SetEnabled(false);
                Stop();
                activity="运行异常，已停止";
                Report(activity+" · "+e.GetBaseException().Message);
                log.Error(e,"SlotFX update failed");
            }finally{poseActors.FinishFrame();}
        }
    }
    private SceneSignals ReadSceneSignals()=>new(client.IsGPosing,condition[ConditionFlag.OccupiedInCutSceneEvent],
        condition[ConditionFlag.WatchingCutscene],condition[ConditionFlag.WatchingCutscene78],pi.UiBuilder.CutsceneActive);
    private void Advance(){
        double now=clock.Elapsed.TotalSeconds;
        feet.Poll(now);
        PollImport();
        if(room.ProfileChanged){room.ProfileChanged=false;saved=false;saveAt=now+.35;}
        if(config.Enabled&&config.Footprint.Length>0&&room.Index==ModIndex.Empty&&!room.Scanning&&now>=retryIndex){
            retryIndex=now+8;
            room.Scan();
        }
        if(!saved&&now>=saveAt)Save();
        if(portraits.Working&&portraits.Finish(config.Outfits)){saved=false;saveAt=now+.4;}
        if(room.InUse)room.Poll(PlayerId(),now);
        if(loading is {IsCompleted:true} job){
            loading=null;
            if(job.IsCompletedSuccessfully){
                Stop();
                catalog=job.Result;
                foreach(var p in catalog.Projects)config.For(p);
                resetDevice=true;selected=0;
            }else if(job.Exception!=null)Report("目录读取失败 "+job.Exception.GetBaseException().Message);
        }
        localState=Scene.Status.Inactive;self=default;localRoot=default;verifiedLocalPose=false;
        meshFrames.Clear();
        signals=default;
        if(!config.Enabled&&!settingsWindow.IsOpen&&!fittingWindow.IsOpen){
            if(mounted)Stop();
            mode=PlaybackScene.World;
            activity="已停用";return;
        }
        var pause=PauseReason();
        if(pause!=null){
            activity=pause;
            if(mounted)Stop();
            mode=PlaybackScene.World;
            return;
        }
        signals=ReadSceneSignals();
        uint zone=client.TerritoryType;
        if(territory!=zone||mode!=signals.Mode){
            Stop();territory=zone;mode=signals.Mode;
            Array.Clear(selfGear);selfHands=default;
        }
        bool preview=mode!=PlaybackScene.World;
        bool story=mode==PlaybackScene.Cutscene;
        if(story&&config.HideInCutscenes){
            if(mounted)Stop();
            activity="过场期间已暂停";return;
        }
        var player=objects.LocalPlayer;
        pen.Events.Target(preview?0:player?.Address??0);
        IGameObject? subject=null;
        string prefix=story?"过场 · ":"GPose · ";
        if(preview){
            Array.Clear(selfGear);selfHands=default;
            poseActors.Scan(player,story);
            foreach(var link in poseActors.Links){
                if(link.Source.ObjectIndex!=0)continue;
                if(localState==Scene.Status.Ready){
                    poseActors.Mark(link.Copy.ObjectIndex,GPoseActors.Result.Duplicate);continue;
                }
                subject=link.Copy;
                localState=Scene.ReadPose(link.Copy,link.Source,zone,selfGear,out self,out localRoot,out selfHands,story);
                if(localState==Scene.Status.Ready)poseActors.ChooseLocal(link);
                else poseActors.Mark(link.Copy.ObjectIndex,GPoseActors.Result.Hidden);
            }
            // Dialogue may use the visible original. GPose must never render
            // on a hidden world actor when its copy has not been resolved.
            if(story&&subject==null&&poseActors.HasOriginal){
                subject=player;
                localState=Scene.Read(player!,zone,selfGear,out self,out localRoot,out selfHands);
            }
            activity=subject==null?(story?"过场 · 等待角色":"GPose · 等待合影角色"):prefix+Scene.Reason(localState);
        }else{
            if(player!=null)localState=Scene.Read(player,zone,selfGear,out self,out localRoot,out selfHands);
            activity=Scene.Reason(localState);
        }
        verifiedLocalPose=mode==PlaybackScene.GPose&&subject is ICharacter&&player!=null&&self.IsPose&&
            self.PoseSource.Address==player.Address&&self.PoseSource.GameId==player.GameObjectId&&
            player.ObjectIndex==0&&self.Index==subject.ObjectIndex&&self.Address==subject.Address&&LayerVisibility.Local(self);
        if((fittingWindow.IsOpen||effectsWindow.IsOpen)&&localState==Scene.Status.Ready)room.ObserveBody(self);
        if(!config.Enabled){
            if(mounted)Stop();
            activity="已停用 · "+activity;return;
        }
        // A hidden, missing or loading self copy cannot gate a verified peer.
        bool localVisible=localState==Scene.Status.Ready;
        bool mayShowPeers=preview&&config.PenRemote&&poseActors.HasOriginal&&
            poseActors.Links.Any(link=>link.Source.ObjectIndex!=0);
        if(player==null||!localVisible&&!mayShowPeers){
            if(mounted)Stop(player!=null);
            return;
        }
        if(mounted&&now>=nextCheck){
            nextCheck=now+1;
            if(!vfx.CheckAvailable())dirty=remount=true;
        }
        if(restart){photo.Reset();playback.Clear();feet.Reset();if(room.InUse)room.Pause(PlayerId(),now,true);restart=false;}
        if(refreshPen){playback.Clear();feet.Reset();pen.Reset();refreshPen=false;}
        if(dirty)Prepare();
        if(!preview && settingsWindow.IsOpen && advanced && (uint)selected<catalog.Projects.Length && (now>=nextSenderCheck||senderProject!=catalog.Projects[selected])){
            nextSenderCheck=now+1;
            senderProject=catalog.Projects[selected];
            senderInfo=config.For(senderProject).Trusted(senderProject)
                ?pairs.CheckSender(senderProject,selfGear[(int)senderProject.Spec.Equipment.Slot]):"请先在作品页确认来源";
        }
        playback.Begin(config.MaxInstances,config.MaxLayers,unlimited:config.UnlimitedEffects);
        if(mode==PlaybackScene.GPose&&localVisible&&self.IsPose)photo.Begin(self);
        else photo.Reset();
        var timeline=photo.Active?photo:null;
        bool pairedReady=(others.Count!=0||config.PenRemote)&&pairs.Poll(now);
        pen.ResetWardrobe();
        if(room.InUse){
            try{
                if(localVisible&&!graphicsFailed){
                    room.Before(self,preview,now,meshFrames,SceneReady,!preview||subject is ICharacter,timeline);
                    playback.ReserveLocal(room.ReservedWorks,room.ReservedLayers,room.ReservedTriangles);
                }
                else room.Pause(PlayerId(),now,!graphicsFailed);
            }catch(Exception ex){room.Fault(PlayerId(),now,ex);}
        }
        // Footprints have their own selection. The master switch and scene
        // checks above still apply, as does the shared remaining layer budget.
        feet.Begin(self,config.Footprint,room.Index,localVisible&&!preview&&!graphicsFailed,now,config.StandaloneWardrobe);
        if(feet.RefreshRequested&&!room.Scanning&&now>=retryIndex){
            retryIndex=now+4;
            room.Scan();
        }
        pen.WardrobeLights|=!config.StandaloneWardrobe&&feet.NeedsPlayer;
        pen.Begin(now,self,mode);
        if(localVisible){
            pen.Observe(playback,self,selfGear,localRoot,true,preview?default:pen.ReadStand(self,player.Position,localRoot,true),selfHands);
            if(self.IsPose&&config.PenSelf)poseActors.Mark(self.Index,
                pen.LocalPoseResolved?GPoseActors.Result.Collection:GPoseActors.Result.NoCollection);
            foreach(var choice in mine){
                if((pen.GearOverrideSlots&(1<<(int)choice.Binding.Slot))!=0||pen.LocalOverride(choice.Project))continue;
                var gear=selfGear[(int)choice.Binding.Slot];
                var local=pen.PlaceLegacy(preview?choice with{Shared=false}:choice,self,gear);
                playback.Offer(local,new ActorSample(self,localRoot,true,gear,true));
            }
        }
        if(preview&&config.PenRemote){
            foreach(var link in poseActors.Links){
                var source=link.Source;var copy=link.Copy;
                if(source.ObjectIndex==0)continue;
                var slot=copy.ObjectIndex;
                if(!pairedReady||!pairs.HandledActor(source.Address)){
                    poseActors.Mark(slot,GPoseActors.Result.NotPaired);continue;
                }
                if(poseActors.Claimed(source.ObjectIndex)){
                    poseActors.Mark(slot,GPoseActors.Result.Duplicate);continue;
                }
                float distance=localVisible&&subject!=null
                    ?Vector3.DistanceSquared(subject.Position,copy.Position)
                    :Vector3.DistanceSquared(player.Position,source.Position);
                if(!(distance<=config.Range*config.Range)){
                    poseActors.Mark(slot,GPoseActors.Result.Distance);continue;
                }
                if(Scene.ReadPose(copy,source,zone,otherGear,out var id,out var anchor,out var hands,story)!=Scene.Status.Ready){
                    poseActors.Mark(slot,GPoseActors.Result.Hidden);continue;
                }
                var previous=pen.RemotePoseResolved;
                poseActors.Observe(source.ObjectIndex);
                pen.Observe(playback,id,otherGear,anchor,false,default,hands);
                if(pen.RemotePoseResolved>previous){
                    poseActors.Claim(source.ObjectIndex);
                    poseActors.Mark(slot,GPoseActors.Result.Collection);
                }else poseActors.Mark(slot,GPoseActors.Result.NoCollection);
            }
        }
        if(pairedReady&&(!preview||story&&!self.IsPose&&localVisible&&config.PenRemote)){
            var origin=player.Position;
            foreach(var candidate in objects.PlayerObjects){
                if(candidate is not IPlayerCharacter remote || remote.Address==player.Address ||
                   (story&&poseActors.Claimed(remote.ObjectIndex))||
                   !pairs.HandledActor(remote.Address)||!remote.IsValid()||
                   Vector3.DistanceSquared(origin,remote.Position)>config.Range*config.Range)continue;
                if(Scene.Read(remote,zone,otherGear,out var id,out var rootOfPlayer,out var otherHands)!=Scene.Status.Ready)continue;
                pen.Observe(playback,id,otherGear,rootOfPlayer,false,story?default:pen.ReadStand(id,remote.Position,rootOfPlayer,false),otherHands);
                if(story)continue;
                foreach(var choice in others){
                    var gear=otherGear[(int)choice.Binding.Slot];
                    if(pairs.Permit(choice,id,gear,true))
                        playback.Offer(choice,new ActorSample(id,rootOfPlayer,false,gear,true));
                }
            }
        }
        pen.End();
        if(localVisible&&room.HasRigs){
            try{room.Effects(self,localRoot,now,meshFrames,timeline);}
            catch(Exception ex){room.Fault(PlayerId(),now,ex);}
        }
        playback.End(now,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()*.001,timeline);
        photo.End();
        if(equippedRoots.Collect(playback,objects,meshFrames))DropOldScene();
        feet.Frame(condition,now,meshFrames,Math.Max(0,config.LayerLimit-room.Layers-playback.ActiveLayers));
        if(room.HasFrames||feet.State==FootState.Ready)activity="试衣间";
        else if(playback.Running.Count==0&&pen.Entries.Any())activity=pen.Entries.First().Status;
        else if(playback.Running.Count==0)activity=config.PenSelf?"等待 Penumbra 装备作品":"等待匹配的装备外观";
        else activity="正在播放";
        if(preview){
            if(playback.Running.Count==0&&!room.HasFrames){
                if(!localVisible)activity=subject==null?(story?"等待角色":"等待合影角色"):Scene.Reason(localState);
                else if(self.IsPose&&config.PenSelf&&pen.Connected&&!pen.LocalPoseResolved)
                    activity=story?"等待过场角色的收藏集":"等待合影角色的收藏集";
            }
            activity=prefix+activity;
        }
    }
    public void Dispose(){
        if(disposed)return;
        framework.Update-=Update;
        EndSceneFrames();
        frameHooks.Dispose();
        filterDepth.Dispose();
        pi.UiBuilder.Draw-=Draw;
        pi.UiBuilder.ResizeBuffers-=OnResize;
        pi.UiBuilder.OpenMainUi-=Open;
        pi.UiBuilder.OpenConfigUi-=Open;
        if(commandRegistered)commands.RemoveHandler(Command);
        lock(gate){
            if(disposed)return;
            disposed=true;cancel.Cancel();CloseMenu();portraits.Cancel();
            windows.RemoveAllWindows();
            try{feet.Dispose();if(room.InUse)room.Shutdown(PlayerId(),clock.Elapsed.TotalSeconds);Stop();Save();}
            finally{
                visibility.Dispose();pen.Dispose();ReleaseDevice();sceneQueue.Dispose();cancel.Dispose();
            }
        }
    }
}
