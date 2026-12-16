using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using SlotFX.Core;
using SlotFX.Game;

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
    private readonly IGameGui gui;
    private readonly string root;
    private readonly Configuration config;
    private readonly Vfx vfx;
    private readonly Pairing pairs;
    private readonly PenSession pen;
    private readonly Playback playback;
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
    private bool disposed, saved=true, dirty=true, remount=true, restart, mounted, commandRegistered,refreshPen;
    private double saveAt, nextCheck;
    private Scene.Status localState;
    private string activity="等待载入";
    private uint territory;
    private string senderInfo="请穿戴作品并启用总开关后核对";
    private Project? senderProject;
    private double nextSenderCheck;
    private Matrix4x4 localRoot;
    private ActorId self;

    public Plugin(IDalamudPluginInterface pi,IFramework framework,IClientState client,ICondition condition,
        IObjectTable objects,ICommandManager commands,IDataManager data,IPluginLog log,ITextureProvider textures,IGameGui gui,
        ISigScanner scanner,IGameInteropProvider interop)
    {
        this.pi=pi;this.framework=framework;this.client=client;this.condition=condition;
        this.objects=objects;this.commands=commands;this.log=log;this.textures=textures;this.gui=gui;
        settingsWindow=new SettingsWindow(this);
        root=pi.AssemblyLocation.DirectoryName??throw new InvalidOperationException("找不到插件目录");
        config=pi.GetPluginConfig() as Configuration??new Configuration();
        if(config.Version<Configuration.CurrentVersion)saved=false;
        config.Sanitize();
        vfx=new Vfx(pi,data,objects,Report);
        pairs=new Pairing(pi,vfx,PlayerAddresses);
        pen=new PenSession(pi,vfx,config,pairs,new NativeFxFactory(scanner,interop,framework).Open){RequireUpload=true};
        playback=new Playback(pen,Report);
        try{
            windows.AddWindow(settingsWindow);
            commandInfo=new CommandInfo(OnCommand);
            UpdateLanguage();
            commandRegistered=commands.AddHandler(Command,commandInfo);
            if(!commandRegistered)Report("命令 /slotfx 已被占用，请从插件列表打开设置");
            pi.UiBuilder.DisableUserUiHide=true;
            pi.UiBuilder.Draw+=Draw;
            pi.UiBuilder.OpenMainUi+=Open;
            pi.UiBuilder.OpenConfigUi+=Open;
            framework.Update+=Update;
            Scan();
        }catch{Dispose();throw;}
    }
    private void Open(){lock(gate){if(disposed)return;advanced=false;settingsWindow.IsOpen=true;}}
    private void OnCommand(string command,string args){
        lock(gate){
            if(disposed)return;
            switch(args.Trim().ToLowerInvariant()){
                case "on": SetEnabled(true);break;
                case "stop":case "off":SetEnabled(false);break;
                case "reload":Scan();break;
                case "restart":restart=true;break;
                case "more":advanced=true;settingsWindow.IsOpen=true;break;
                default:settingsWindow.Toggle();advanced=false;break;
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
        if(!enabled)resetDevice=true;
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
    private void Stop(){
        meshFrames.Clear();
        playback.Clear();
        pen.Reset();
        if(mounted){vfx.Revoke();mounted=false;}
        pairs.Reset();
        mine.Clear();others.Clear();
        senderProject=null;nextSenderCheck=0;
        remount=dirty=true;
    }
    private IEnumerable<nint> PlayerAddresses(){
        foreach(var candidate in objects.PlayerObjects)
            if(candidate is IPlayerCharacter player&&player.IsValid())yield return player.Address;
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
        if(client.IsGPosing)return "集体动作模式已暂停";
        if(condition[ConditionFlag.BetweenAreas]||condition[ConditionFlag.BetweenAreas51])return "等待切换区域";
        if(condition[ConditionFlag.WatchingCutscene]||condition[ConditionFlag.WatchingCutscene78]||
           condition[ConditionFlag.OccupiedInCutSceneEvent]||pi.UiBuilder.CutsceneActive)return "过场期间已暂停";
        return null;
    }
    private void Update(IFramework _)
    {
        lock(gate){
            if(disposed)return;
            try{Advance();}
            catch(Exception e){
                SetEnabled(false);
                Stop();
                activity="运行异常，已停止";
                Report(activity+" · "+e.GetBaseException().Message);
                log.Error(e,"SlotFX update failed");
            }
        }
    }
    private void Advance(){
        double now=clock.Elapsed.TotalSeconds;
        if(!saved&&now>=saveAt)Save();
        if(loading is {IsCompleted:true} job){
            loading=null;
            if(job.IsCompletedSuccessfully){
                Stop();
                catalog=job.Result;
                foreach(var p in catalog.Projects)config.For(p);
                resetDevice=true;selected=0;
            }else if(job.Exception!=null)Report("目录读取失败 "+job.Exception.GetBaseException().Message);
        }
        localState=Scene.Status.Inactive;self=default;localRoot=default;
        meshFrames.Clear();
        if(!config.Enabled&&!settingsWindow.IsOpen){
            if(mounted)Stop();
            activity="已停用";return;
        }
        var pause=PauseReason();
        if(pause!=null){
            activity=pause;
            if(mounted)Stop();
            return;
        }
        uint zone=client.TerritoryType;
        if(territory!=zone){Stop();territory=zone;}
        var player=objects.LocalPlayer;
        pen.Events.Target(player?.Address??0);
        if(player!=null)localState=Scene.Read(player,zone,selfGear,out self,out localRoot,out selfHands);
        activity=Scene.Reason(localState);
        if(!config.Enabled){
            if(mounted)Stop();
            activity="已停用 · "+activity;return;
        }
        if(localState!=Scene.Status.Ready||player==null){
            if(mounted)Stop();
            return;
        }
        if(mounted&&now>=nextCheck){
            nextCheck=now+1;
            if(!vfx.CheckAvailable())dirty=remount=true;
        }
        if(restart){playback.Clear();restart=false;}
        if(refreshPen){playback.Clear();pen.Reset();refreshPen=false;}
        if(dirty)Prepare();
        if(settingsWindow.IsOpen && advanced && (uint)selected<catalog.Projects.Length && (now>=nextSenderCheck||senderProject!=catalog.Projects[selected])){
            nextSenderCheck=now+1;
            senderProject=catalog.Projects[selected];
            senderInfo=config.For(senderProject).Trusted(senderProject)
                ?pairs.CheckSender(senderProject,selfGear[(int)senderProject.Spec.Equipment.Slot]):"请先在作品页确认来源";
        }
        playback.Begin(config.MaxInstances,config.MaxLayers,400000);
        bool pairedReady=(others.Count!=0||config.PenRemote)&&pairs.Poll(now);
        pen.Begin(now,self);
        pen.Observe(playback,self,selfGear,localRoot,true,pen.ReadStand(self,player.Position,localRoot,true),selfHands);
        foreach(var choice in mine){
            var gear=selfGear[(int)choice.Binding.Slot];
            playback.Offer(choice,new ActorSample(self,localRoot,true,gear,true));
        }
        if(pairedReady){
            var origin=player.Position;
            foreach(var candidate in objects.PlayerObjects){
                if(candidate is not IPlayerCharacter remote || remote.Address==self.Address ||
                   !pairs.HandledActor(remote.Address)||!remote.IsValid()||
                   Vector3.DistanceSquared(origin,remote.Position)>config.Range*config.Range)continue;
                if(Scene.Read(remote,zone,otherGear,out var id,out var rootOfPlayer,out var otherHands)!=Scene.Status.Ready)continue;
                pen.Observe(playback,id,otherGear,rootOfPlayer,false,pen.ReadStand(id,remote.Position,rootOfPlayer,false),otherHands);
                foreach(var choice in others){
                    var gear=otherGear[(int)choice.Binding.Slot];
                    if(pairs.Permit(choice,id,gear,true))
                        playback.Offer(choice,new ActorSample(id,rootOfPlayer,false,gear,true));
                }
            }
        }
        pen.End();
        playback.End(now,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()*.001);
        foreach(var item in playback.Running.Values)item.Collect(meshFrames);
        if(playback.Running.Count==0&&pen.Entries.Any())activity=pen.Entries.First().Status;
        else if(playback.Running.Count==0)activity=config.PenSelf?"等待 Penumbra 装备作品":"等待匹配的装备外观";
        else activity="正在播放";
    }
    public void Dispose(){
        if(disposed)return;
        framework.Update-=Update;
        pi.UiBuilder.Draw-=Draw;
        pi.UiBuilder.OpenMainUi-=Open;
        pi.UiBuilder.OpenConfigUi-=Open;
        if(commandRegistered)commands.RemoveHandler(Command);
        lock(gate){
            if(disposed)return;
            disposed=true;cancel.Cancel();
            windows.RemoveAllWindows();
            try{Stop();Save();}
            finally{
                pen.Dispose();ReleaseDevice();cancel.Dispose();
            }
        }
    }
}
