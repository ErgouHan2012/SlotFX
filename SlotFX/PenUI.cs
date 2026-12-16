using Dalamud.Bindings.ImGui;
using SlotFX.Game;
using SlotFX.Core;
namespace SlotFX;

public sealed partial class Plugin
{
    private string GearRow(Gear[] gear)=>string.Join("  ",Enumerable.Range(0,gear.Length)
        .Where(i=>((Slot)i).IsGear()).Select(i=>Slots[i]+" "+gear[i]));
    private IEnumerable<string> PeerRows(){
        int n=0;
        foreach(var peer in pen.RemoteGear()){
            yield return $"配对 {++n} · {(peer.Eligible?"临时收藏集":"未确认临时收藏集")}    "+GearRow(peer.Gear);
            if(peer.Hands.Main.Relevant)yield return peer.Hands.Main.Describe($"配对 {n} 主手");
            if(peer.Hands.Off.Relevant)yield return peer.Hands.Off.Describe($"配对 {n} 副手");
        }
    }
    private string Reception(){
        var r=pen.Reception();
        if(!Scene.CanReadScene)return "结构检查未通过，尚未读取配对角色";
        return $"接收端统计 · 范围内 {r.Seen} 人 · 有临时收藏集 {r.Eligible} 人 · 已见入口 {r.Roots} 件 · 已还原 {pen.Remote} 件";
    }
    private void SceneRows(List<string> rows){
        var flags=$"35/{signals.Event35} 58/{signals.Movie58} 78/{signals.Movie78} UI/{signals.Host}";
        rows.Add(T($"GPose {signals.GPose} · 过场标记 {flags} · 过场隐藏 {config.HideInCutscenes}",
            $"GPose {signals.GPose} · cutscene flags {flags} · hide in cutscenes {config.HideInCutscenes}"));
        if(mode==PlaybackScene.World||mode==PlaybackScene.Cutscene&&config.HideInCutscenes)return;
        string kind=self.IsPose?(poseActors.LocalFallback?T("身份核对","identity match"):T("分身映射","mapped")):
            localState==Scene.Status.Ready?T("本人原角色","world actor"):T("等待角色","waiting");
        string name=mode==PlaybackScene.GPose?"GPose":T("过场","Cutscene");
        string slot=localState==Scene.Status.Ready?self.Index.ToString():"—";
        rows.Add(T($"{name} · 本人对象 {slot} · {kind} · 本人收藏集 {pen.LocalPoseResolved} · 配对收藏集 {pen.RemotePoseResolved}/{poseActors.Peers} · 同步星点暂停",
            $"{name} · self object {slot} · {kind} · self collection {pen.LocalPoseResolved} · peer collections {pen.RemotePoseResolved}/{poseActors.Peers} · sync marker paused"));
        rows.Add(T("分身 → 原角色    ","Copy → original    ")+poseActors.Describe(english));
    }
    private string PenSummary(){
        var rows=new List<string>{
            $"SlotFX {typeof(Plugin).Assembly.GetName().Version} · 总开关 {config.Enabled} · {activity} · {graphics}",
            $"卫月 {typeof(Dalamud.Plugin.IDalamudPlugin).Assembly.GetName().Version} · {Scene.Compatibility.Summary}",
            $"{pen.Status} · 选择 {(config.PenBuiltin?"内置 AVFX":"VFXEditor")} · {pen.Lights} · 事件订阅 {pen.Events.Connected}",
            $"本人 模型/额外光效 {config.PenSelf}/{config.PenLights} · 自动同步 {config.PenAutoSync} · 主动入口 {pen.HasEntryVfx} · 配对 模型/额外光效 {config.PenRemote}/{config.PenRemoteLights}",
            $"普通作品共同周期 {config.PenClock} · 常驻作品 {(config.PenMotionClock?"共同周期":"就绪同起")} · 旧轨迹延后 {config.PenMotionDelay:0.##} 帧 · {(Scene.CanReadScene?pairs.Status:"尚未查询同步服务")}",
            $"站姿扩展 {config.PenStanding} · 当前循环 {pen.LastStand.Number} · 动作槽 {pen.LastStand.Primary}/{pen.LastStand.Overlay} · 人物 {pen.LastStand.Race:D4}",
            Reception(),
            $"播放 {playback.Running.Count} 件 · 额外光效 {playback.ActiveLayers} 层 · 超出预算 {playback.Skipped} 件 / {playback.Suppressed} 层"
        };
        SceneRows(rows);
        foreach(var e in pen.Entries){
            var kind=e.Self?"本人":"远端";
            rows.Add($"{kind} {Slots[(int)e.Slot]} {e.Gear} · {e.Route} · {e.Status} {e.Mesh?.Labels.Name??e.Header?.Id??"-"} {e.Header?.Fingerprint[..12]??"-"}");
            if(e.Header is not {} h)continue;
            var scroll=h.ScrollStarts.Length>0?$" · 滚动材质 {e.Mesh?.Work.Rig?.ScrollMaterials??0}/{h.ScrollStarts.Length}":"";
            rows.Add($"模型贴图路径 {e.Found}/{h.Textures.Length}"+scroll);
            if(e.Mesh!=null)rows.Add(pen.Inspect(e,playback).Describe());
            if(e.Mesh?.Work.ContinuousMotion==true)rows.Add(MotionStatus(e));
            if(e.Missing!=null)rows.Add("首个缺失项 "+e.Missing);
            if(e.Self&&mode==PlaybackScene.World){
                rows.Add(e.EntryStatus);
                rows.Add(LoadCounts(e));
                var missing=h.Textures.Where(t=>(!h.NativeInputs||pen.IsArmed(e))&&!pen.Events.Has(t.Path)).Select(t=>t.Role).Take(10).ToArray();
                if(missing.Length>0)rows.Add("未见加载事件 "+string.Join("  ",missing));
            }
            if((e.BoneMask&e.Requested)!=0)rows.Add(e.BoneStatus);
            for(int i=0;i<e.Lights.Length;i++)if((e.Requested&(1u<<i))!=0&&!e.Lights[i].Ready&&(e.BoneMask&(1u<<i))==0)
                rows.Add($"  {i+1} {e.Lights[i].Status} {e.Lights[i].Missing}");
        }
        rows.AddRange(PeerRows());
        if(localState==Scene.Status.Ready){
            rows.Add("本人装备    "+GearRow(selfGear));
            if(Scene.Compatibility.CanReadHands){
                rows.Add(selfHands.Main.Describe("本人主手"));
                rows.Add(selfHands.Off.Describe("本人副手"));
            }
        }
        return string.Join(Environment.NewLine,rows);
    }
    private string LoadCounts(PenEntry e){
        if(!pen.Events.Connected)return "未订阅 Penumbra 加载事件";
        var h=e.Header!;
        var paths=e.Mesh?.Work.Layers.Select(l=>l.GamePath).Distinct().ToArray()??[];
        int layers=paths.Count(pen.Events.Has);
        int textures=h.Textures.Count(t=>pen.Events.Has(t.Path));
        var maps=e.Lights.SelectMany(l=>l.Textures??Array.Empty<string>()).Where(t=>t.StartsWith("vfx/texture/slotfx/",StringComparison.Ordinal)).Distinct().ToArray();
        var extra=maps.Length==0?"":$"    光效贴图 {maps.Count(pen.Events.Has)}/{maps.Length}";
        string Seen(string? path)=>path==null?"不支持":pen.Events.Has(path)?"已见":"未见";
        string title=h.NativeInputs&&!pen.IsArmed(e)?"本机加载事件（同步星点当前关闭）":"本机累计加载事件";
        return $"{title}    {(h.NativeInputs?"角色入口":"旧版装备入口")} {Seen(h.GamePath)}    模型贴图 {textures}/{h.Textures.Length}    星点贴图 {Seen(h.Glint)}    附加光效 {layers}/{paths.Length}"+extra;
    }
    private string MotionStatus(PenEntry e){
        bool direct=e.Mesh?.Work.DirectSockets==true;
        string prefix=direct?"原骨骼直挂 · ":"常驻轨迹 · ";
        if(e.Holding)return prefix+(direct&&(e.Requested&e.BoneMask)!=0&&e.Bones==null?e.BoneStatus:"等待所选光效和播放端就绪");
        if(e.SoloFallback)return prefix+"资源或播放端未就绪，暂时单独显示模型";
        if(e.Mesh==null||!playback.Running.TryGetValue(new(e.Actor,e.Slot,e.Mesh.Work.Spec.Id),out var v))
            return prefix+"未起播";
        if(!v.Choice.Grouped)return prefix+"仅模型";
        string mode=v.Choice.Shared?"共同周期":"就绪同起";
        var state=v.Waiting?"起播等待 "+Math.Max(0,Math.Ceiling(v.Choice.Delay)-v.Frame)+" 帧":
            $"第 {v.Frame/v.Choice.Project.Spec.LoopFrames+1} 轮 · 模型第 {v.PoseFrame:0.#} 帧";
        string delay=direct?"与模型同帧 · 不用时间补偿":$"模型延后 {v.Choice.Delay:0.##} 帧";
        return $"{prefix}{mode} · {state} · {delay} · 光效累计创建 {v.Starts} 次";
    }
    private void MyMods(){
        int count=0;
        foreach(var e in pen.Entries.Where(v=>v.Self&&v.Mesh!=null).OrderBy(v=>v.Slot)){
            count++;
            var info=e.Mesh!;
            var p=info.Work;
            var w=config.ForPen(p);
            ImGui.PushID((int)e.Slot);
            try{
                Line(Slots[(int)e.Slot]+"    "+info.Labels.Name);
                Flag(T("显示此作品","Show this mod"),ref w.Active);
                if(!w.Active)continue;
                Flag(T("显示模型","Show model"),ref w.Model);
                var clips=info.Labels.Clips;
                int clip=(uint)w.Clip<clips.Length?w.Clip:0;
                if(clips.Length>1&&ImGui.BeginCombo(T("动画","Animation"),clips[clip])){
                    try{
                        for(int i=0;i<clips.Length;i++)if(ImGui.Selectable(clips[i]+"##"+i,i==clip)){w.Clip=i;Changed();}
                    }finally{ImGui.EndCombo();}
                }
                Section(T("位置与大小","Position and size")+"###transform",()=>Transform(ref w.Size,ref w.X,ref w.Y,ref w.Z));
                if(config.PenLights&&p.Layers.Length>0)
                    Section(T("光效分层","VFX layers")+"###layers",()=>LayerControls(info.Labels.Layers,ref w.Mute));
                if(pen.CanArm(e)){
                    if(pen.IsArmed(e)){
                        if(ImGui.Button(T("本次停止同步星点","Stop for this equip")))pen.Disarm(e);
                    }else if(ImGui.Button(T("本次启用同步星点","Start sync marker once")))pen.Arm(e);
                }
                ImGui.Spacing();
            }finally{ImGui.PopID();}
        }
        if(count==0)Line(T("还没有匹配的作品","No matching mods"));
    }
    private void LayerControls(string[] labels,ref uint mute){
        if(ImGui.Button(T("全开","All on"))){mute=0;Changed();}
        ImGui.SameLine();
        if(ImGui.Button(T("全关","All off"))){mute=(1u<<labels.Length)-1;Changed();}
        for(int i=0;i<labels.Length;i++){
            bool on=(mute&(1u<<i))==0;
            if(ImGui.Checkbox(labels[i]+"###layer"+i,ref on)){mute^=1u<<i;Changed();}
        }
    }
    private void Transform(ref float size,ref float x,ref float y,ref float z){
        Adjust(T("大小","Size"),ref size,.05f,5);
        Adjust("X",ref x,-5,5);Adjust(T("高度","Height"),ref y,-5,5);Adjust("Z",ref z,-5,5);
        if(ImGui.Button(T("恢复默认位置","Reset position"))){size=1;x=y=z=0;Changed();}
    }
    private string Diagnostics(){
        var lines=new List<string>{english?EnglishSummary():PenSummary()};
        if(config.LegacyFolders){
            lines.Add(T("旧版配对匹配 ","Legacy matches ")+pairs.Verified);
            foreach(var p in catalog.Projects){
                var w=config.For(p);
                lines.Add($"{p.Spec.Id} v{p.Spec.Version} {p.Fingerprint[..12]}  {BindingLabel(w.GetBinding(p))}  {T("信任","Trusted")} {w.Trusted(p)}  {T("本机","Local")} {w.Self}  {T("模型","Model")} {w.Mesh}  VFX {w.Lights}  {T("静音","Muted")} 0x{w.Mute:X}");
            }
            if(!english&&senderProject!=null)lines.Add(senderInfo);
        }
        // Do not copy raw error messages. They can contain private filesystem paths.
        if(notices.Count+catalog.Errors.Length>0)
            lines.Add(T("详细错误请查看卫月日志","See the Dalamud log for errors"));
        return string.Join(Environment.NewLine,lines);
    }
    private string EnglishSummary(){
        var r=pen.Reception();
        var rows=new List<string>{
            $"SlotFX {typeof(Plugin).Assembly.GetName().Version} · enabled {config.Enabled} · {BriefStatus()} · scene {localState}",
            $"Dalamud {typeof(Dalamud.Plugin.IDalamudPlugin).Assembly.GetName().Version} · ClientStructs {Scene.Current} · scene {Scene.CanReadScene} · hands {Scene.Compatibility.CanReadHands} · idle {Scene.Compatibility.CanReadStand} · facewear {Scene.Compatibility.CanReadFacewear}",
            $"Penumbra {pen.Connected} · {(config.PenBuiltin?"Built-in VFX":"VFXEditor")} online {pen.PlayerOnline} · events {pen.Events.Connected} · depth {depthAvailable}",
            $"Self models/VFX {config.PenSelf}/{config.PenLights} · auto-sync {config.PenAutoSync} · sync marker {pen.HasEntryVfx} · paired models/VFX {config.PenRemote}/{config.PenRemoteLights}",
            $"Shared loops {config.PenClock} · sync persistent {config.PenMotionClock} · legacy delay {config.PenMotionDelay:0.##} frames · idle props {config.PenStanding} · idle {pen.LastStand.Number} · slots {pen.LastStand.Primary}/{pen.LastStand.Overlay}",
            $"{pairs.Service??"Sync"} · managed {pairs.Handled} · nearby {r.Seen} · temporary collections {r.Eligible} · entries {r.Roots} · decoded {pen.Remote}",
            $"Running {playback.Running.Count} · VFX {playback.ActiveLayers} · skipped {playback.Skipped} · suppressed {playback.Suppressed}"
        };
        SceneRows(rows);
        foreach(var e in pen.Entries){
            string route=e.Conflict?"conflict":e.Slot==Slot.Standing?"idle":e.ActorRoute?"actor":e.EquipmentRoute?"equipment":"pending";
            rows.Add($"{(e.Self?"Self":"Peer")} {Slots[(int)e.Slot]} {e.Gear} · {route} · model ready {e.Matched} · {e.Header?.Id??"-"} {e.Header?.Fingerprint[..12]??"-"}");
            if(e.Header is not {} h)continue;
            rows.Add($"Model textures {e.Found}/{h.Textures.Length} · scrolling materials {e.Mesh?.Work.Rig?.ScrollMaterials??0}/{h.ScrollStarts.Length}");
            if(e.Mesh!=null){
                var a=pen.Inspect(e,playback);
                rows.Add($"VFX files {a.Files}/{(a.FileCount==0?a.Requested:a.FileCount)} · VFX textures {a.Present}/{a.Maps} · ready {a.Ready}/{a.Requested} · playing {a.Playing}/{a.Requested} · failed {a.Failed} · bone attachments {a.Direct} · waiting {a.Holding} · model only {a.SoloFallback}");
                if(playback.Running.TryGetValue(new(e.Actor,e.Slot,e.Mesh.Work.Spec.Id),out var v))
                    rows.Add($"Pose frame {v.PoseFrame:0.#} · waiting for loop {v.Waiting} · VFX starts {v.Starts}");
            }
            if(e.Missing!=null)rows.Add("Missing "+e.Missing);
            if(e.Self&&mode==PlaybackScene.World&&pen.Events.Connected)
                rows.Add($"Local loads · entry {pen.Events.Has(h.GamePath)} · model textures {h.Textures.Count(t=>pen.Events.Has(t.Path))}/{h.Textures.Length} · marker {e.Marker}");
        }
        void AddGear(string label,Gear[] gear,HandReadings hands){
            rows.Add(label+"    "+GearRow(gear));
            void Hand(string name,HandAppearance hand){
                if(hand.Relevant)rows.Add($"{label} {name} · {hand.Source} · drawn {hand.Display} · equipped {hand.Record} · matched {hand.Effective}");
            }
            Hand("Main hand",hands.Main);Hand("Off hand",hands.Off);
        }
        int n=0;
        foreach(var peer in pen.RemoteGear())AddGear($"Peer {++n} · temporary collection {peer.Eligible}",peer.Gear,peer.Hands);
        if(localState==Scene.Status.Ready)AddGear("Self",selfGear,selfHands);
        return string.Join(Environment.NewLine,rows);
    }
}
