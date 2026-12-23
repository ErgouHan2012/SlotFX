using SlotFX.Core;

namespace SlotFX.Game;

// Never persist a marker or transfer one to a different slot, actor, or redraw.
internal enum MarkerMode { Off, Automatic, Manual, Muted, Blocked, Finished }

internal sealed partial class PenEntry
{
    internal IEffect? EntryEffect;
    internal MarkerMode Marker;
    internal int MappingChecks;
    internal double ProbeEntry;
    internal string EntryStatus="等待装备模型";
    internal void PauseEntry()=>StopEntry(Marker is MarkerMode.Muted or MarkerMode.Blocked or MarkerMode.Finished?Marker:MarkerMode.Off);
    internal void StopEntry(MarkerMode mode=MarkerMode.Off){
        var previous=EntryEffect;EntryEffect=null;
        Marker=mode;MappingChecks=0;ProbeEntry=0;
        if(previous!=null)try{previous.Dispose();}catch(Exception){EntryStatus="星点回收失败";}
    }
}

internal sealed partial class PenSession
{
    private double nextManual,nextAutomatic;
    private bool hadSync,autoSender;
    internal bool IsArmed(PenEntry e)=>e.Self&&e.Marker is MarkerMode.Automatic or MarkerMode.Manual;
    internal bool HasEntryVfx {
        get{foreach(var e in entries.Values)if(IsArmed(e))return true;return false;}
    }
    internal bool CanArm(PenEntry e)=>!InPreview&&!e.Actor.IsPose&&(e.Slot!=Slot.Standing||e.StandReady)&&settings.PenSelf&&e.Self&&e.ActorRoute&&!e.EquipmentRoute&&
        e.Header is {NativeInputs:true}&&e.Mesh!=null&&!LocalOverride(e.Mesh.Work)&&settings.ForPen(e.Mesh.Work).Active;
    internal void Arm(PenEntry e){
        if(!CanArm(e)||now<nextManual||IsArmed(e)||e.EntryEffect!=null)return;
        nextManual=now+2;e.Marker=MarkerMode.Manual;e.MappingChecks=0;e.ProbeEntry=0;
    }
    // ImGui only records intent. Effect handles are acquired and retired on framework update.
    internal void Disarm(PenEntry e){if(e.Self)e.Marker=MarkerMode.Muted;}
    private void UpdateSender(ActorId local){
        bool sync=settings.SyncVfx;
        bool previous=autoSender;
        autoSender=!InPreview&&sync&&settings.PenAutoSync&&settings.Enabled&&settings.PenSelf&&settings.PenLights&&
                   pairing.HasPeer(local.Address);
        if(!autoSender&&(previous||hadSync&&!sync)){
            foreach(var e in entries.Values){
                if(!e.Self)continue;
                if(e.Marker==MarkerMode.Automatic||e.Marker==MarkerMode.Manual&&hadSync&&!sync)e.StopEntry();
                if(e.Marker==MarkerMode.Finished&&!pairing.HasPeer(local.Address))e.StopEntry();
            }
        }
        hadSync=sync;
    }

    // A sender marker makes Penumbra observe the actual actor entry and model textures.
    // The paired client continues to read its own temporary collection. No transfer IPC.
    private void CheckEntry(PenEntry e,Vector3 at,bool play,Playback playback){
        var h=e.Header!;
        if(InPreview){
            e.PauseEntry();
            e.EntryStatus="只预览，不发送同步星点";
            return;
        }
        if(!play||!CanArm(e)){
            e.PauseEntry();
            e.EntryStatus=!h.NativeInputs?"旧版作品，仅本机读取，不能启用新版星点":"同步星点未启用";
            return;
        }
        if(e.Marker==MarkerMode.Muted){
            if(e.EntryEffect!=null)e.StopEntry(MarkerMode.Muted);
            e.EntryStatus="本次穿戴已手动停止同步星点";return;
        }
        if(e.Marker is MarkerMode.Blocked or MarkerMode.Finished)return;
        if(e.Marker!=MarkerMode.Manual){
            // Wait for admission to the playback budget. This also verifies the current
            // idle loop, including a fresh match after a move, instead of probing every slot.
            var p=e.Mesh!.Work;
            bool playing=autoSender&&playback.Running.TryGetValue(new(e.Actor,e.Slot,p.Spec.Id),out var instance)&&
                         ReferenceEquals(instance.Choice.Project,p);
            if(!playing){
                if(e.Marker==MarkerMode.Automatic)e.StopEntry();
                e.EntryStatus=!settings.SyncVfx?"同步 VFX 已关闭":!settings.PenAutoSync?"自动同步已关闭":
                    !settings.PenLights?"本人附加光效已关闭":!autoSender?"自动同步 · 等待配对玩家":"自动同步 · 等待本机播放";
                return;
            }
            e.Marker=MarkerMode.Automatic;
        }
        if(avfx is not {Online:true} bridge){
            if(e.EntryEffect!=null)e.StopEntry(MarkerMode.Blocked);
            e.EntryStatus="同步星点等待光效播放端";return;
        }
        if(now<e.ProbeEntry)return;
        try{
            if(e.EntryEffect!=null){
                e.ProbeEntry=now+1;
                if(!e.EntryEffect.Alive){
                    e.StopEntry(MarkerMode.Finished);
                    e.EntryStatus="星点已结束，未自动重试";
                }
                return;
            }
            if(bridge is ActorEffects {Full:true}){e.EntryStatus="同步星点等待光效空位";return;}
            if(e.Marker==MarkerMode.Automatic){
                // Spread simultaneous outfit changes across updates without delaying local playback.
                if(now<nextAutomatic){e.EntryStatus="自动同步 · 等待其他槽位启动";return;}
                nextAutomatic=now+.35;
            }
            // Fail closed if Penumbra resolves different files for the player and the actor.
            bool Ready(string path,PenFile file,int limit)=>resolver.Resolve(e.Actor,true,path,limit)==file&&
                PenFile.From(legacy.PlayerPath(path),limit)==file&&file.Current();
            var glow=resolver.Resolve(e.Actor,true,h.Glint!,8192);
            if(!legacy.ActorPresent(e.Actor)||e.Root is not PenFile root||!Ready(h.ActorPath,root,PenFormat.MaxRoot)||
                resolver.Entry(e,false)!=null||glow is not PenFile glint||!Ready(h.Glint!,glint,8192)||
                RigAtlas.Size(glint.Read())!=(32,32)||
                h.Textures.Any(t=>!Ready(t.Path,e.Assets![t.Path],PenFormat.MaxPicture))){
                // A collection may still be redrawing. Retest only the prerequisites, never a failed native call.
                if(e.Marker==MarkerMode.Automatic&&++e.MappingChecks<3){
                    e.ProbeEntry=now+.8;
                    e.EntryStatus="自动同步 · 等待本人收藏集与贴图映射";return;
                }
                e.StopEntry(MarkerMode.Blocked);
                e.EntryStatus="已阻止启动 · 请检查本人收藏集、入口与贴图映射";return;
            }
            var layer=new EffectLayer(new Layer{Name="装备星点",File="slot.avfx",Follow=Follow.Actor},h.ActorPath,-1);
            e.EntryEffect=bridge.Spawn(layer,e.Actor,at);
            e.ProbeEntry=now+1;
            e.EntryStatus=e.Marker==MarkerMode.Automatic?"已自动请求同步星点，加载结果见下方事件":"已手动请求同步星点，加载结果见下方事件";
        }catch(Exception){
            e.StopEntry(MarkerMode.Blocked);
            e.EntryStatus="同步星点检查或加载失败，未自动重试";
        }
    }
}
