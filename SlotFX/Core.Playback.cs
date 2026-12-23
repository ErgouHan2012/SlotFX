namespace SlotFX.Core;

// Draw identity is part of the key. No actor pointer is reused after a redraw.
internal readonly record struct PoseSource(ulong GameId,ushort Index,nint Address,nint Draw,bool Story=false);
internal readonly record struct ActorId(ulong GameId,ushort Index,nint Address,nint Draw,nint Skeleton,uint Territory)
{
    // A pose copy owns its geometry and handles. The world actor authorizes it.
    // Include both identities in equality so an index reused after a redraw cannot inherit a lease.
    internal PoseSource PoseSource {get;init;}
    internal bool IsPose=>PoseSource.Address!=0;
    internal nint SourceAddress=>IsPose?PoseSource.Address:Address;
}
internal readonly record struct ActorSample(ActorId Key,Matrix4x4 Root,bool Self,Gear Gear,bool Authorized,EmoteSignal Emote=default);
internal sealed record Choice(Project Project,Binding Binding,bool Enabled,bool ShowMesh,bool ShowFx,bool Shared,uint MuteMask,float Scale,Vector3 Offset,Clip? LocalClip=null,float ModelDelay=0)
{
    internal SocketAdjustment[]? Sockets {get;init;}
    internal uint SampleMask {get;init;}
    internal Matrix4x4? Placement {get;init;}
    internal Matrix4x4 Local=>Placement is {} t?Project.Local*t:
        Project.Local*Matrix4x4.CreateScale(Scale)*Matrix4x4.CreateTranslation(Offset);
    internal bool Grouped=>Project.ContinuousMotion&&ShowFx&&(~MuteMask&((1u<<Project.Layers.Length)-1))!=0;
    internal int EmoteMotion {get;init;}
    internal uint EmoteReplay {get;init;}
    internal float Delay=>Grouped&&!Project.DirectSockets&&float.IsFinite(ModelDelay)?Math.Clamp(ModelDelay,-15,15):0;
}
internal readonly record struct InstanceId(ActorId Actor, Slot Slot, string Project);
internal readonly record struct MeshFrame(Rig Rig,Pose Pose,Matrix4x4 World,IReadOnlyList<FxDraw>? Particles=null,double Seconds=0,
    float Opacity=1,Vector3? SkinColor=null,int Clothing=0,float MuscleTone=1,
    Vector3? HairColor=null,Vector3? HighlightColor=null);
internal interface IEffect : IDisposable
{
    bool Alive { get; }
    void Position(Vector3 position);
}
internal interface ILayerPlayer
{
    IEffect Start(Project project, EffectLayer layer,ActorId actor,Vector3 position);
}
internal sealed class Instance : IDisposable
{
    private sealed class Track
    {
        public IEffect? Fx;
        public long Fired=-1;
        public long Cycle=-1;
        public long? ArmAt;
        internal void Stop(Action<string> report){
            var old=Fx;Fx=null;
            if(old==null)return;
            try { old.Dispose(); }catch(Exception e){ report("光效回收失败 "+e.GetBaseException().Message); }
        }
    }
    private readonly Track[] tracks;
    private double start;
    private readonly double emotePreroll;
    private bool anchored,shown;
    private readonly Action<string> report;
    private Matrix4x4 local;
    internal readonly Pose? Pose;
    internal readonly EmotePlayer? Emotes;
    // Local multi-clip entries only. Content and layer identities must both
    // survive a rescan before the photo clock can transfer to a new player.
    internal (Guid Id,string Layers) Rack {get;init;}
    internal Choice Choice {get;private set;}
    internal ActorSample Sample {get;private set;}
    internal int StandingBone=-1;
    internal int Starts {get;private set;}
    internal void Collect(List<MeshFrame> frames){
        if(Draw is MeshFrame mesh)frames.Add(mesh);
        foreach(var track in tracks)if(track.Fx is BoneEffect {Alive:true} fx)frames.Add(fx.Frame);
        foreach(var track in tracks)if(track.Fx is ISampledEffect {Alive:true} fx)fx.Collect(frames);
    }
    private Matrix4x4 Socket(int index,in Matrix4x4 model){
        var layer=Choice.Project.Layers[index];
        var edit=Sample.Self?SocketAdjustment.Find(Choice.Sockets,index+1):null;
        var joint=SocketSpace.World(layer,Pose,model,edit);
        if(!layer.Info.NeedsWorldPosition||SocketSpace.Prop(Choice.Project)||joint==default)return joint;
        // A root work's authored point follows position only. Resolve offsets
        // in the animated joint's local axes, but inherit only explicit user
        // scale/rotation on its particles. Neutral settings retain the exact
        // world-facing point behavior of existing packages.
        var basis=Choice.Placement??Matrix4x4.CreateScale(Choice.Scale);
        if(edit!=null)basis=Matrix4x4.CreateScale(edit.Size)*basis;
        basis.Translation=joint.Translation;
        return basis;
    }
    // Re-bind only already admitted graphics. The frame clock, cues, native
    // handles and actor authorization all remain owned by the framework tick.
    internal bool Reanchor(List<MeshFrame> frames,int start,int count,in Matrix4x4 root){
        if(start<0||count<=0||frames.Count-start<count)return false;
        int i=start,end=start+count;
        var world=local*root;
        if(!FxMath.Safe(world))return false;
        if(Draw is {} mesh){
            if(!ReferenceEquals(frames[i].Pose,mesh.Pose))return false;
            frames[i++]=mesh with{World=world};
        }
        for(int k=0;k<tracks.Length;k++){
            if(tracks[k].Fx is not BoneEffect {Alive:true} effect)continue;
            var layer=Choice.Project.Layers[k];
            if(i>=end||Pose==null||!layer.Info.Attached||layer.BoneIndex<0||
               !ReferenceEquals(frames[i].Particles,effect.Frame.Particles))return false;
            // Reuse the original skin palette and the authored socket.
            // Released world particles keep their birth transforms.
            var joint=Socket(k,world);
            if(!effect.Reanchor(joint))return false;
            frames[i++]=effect.Frame;
        }
        for(int k=0;k<tracks.Length;k++){
            if(tracks[k].Fx is ISampledEffect {Alive:true} fx&&!fx.Reanchor(frames,ref i,end,Socket(k,world)))return false;
        }
        return i==end;
    }
    internal BoneEffect? Attached(int index)=>(uint)index<tracks.Length?tracks[index].Fx as BoneEffect:null;
    internal int AttachedParticles=>tracks.Sum(t=>(t.Fx as BoneEffect)?.DrawCount??0);
    internal int LayerCount => tracks.Count(t=>t.Fx!=null);
    internal bool Active(int index)=>(uint)index<(uint)tracks.Length&&tracks[index].Fx!=null;
    internal int FailedLayers=>tracks.Count(t=>t.Fired==long.MaxValue);
    internal long Frame { get;private set; }=-1;
    internal double EffectFrame {get;private set;}=-1;
    internal bool Jumped {get;private set;}
    private bool frozen;
    internal MeshFrame? Draw { get;private set; }
    internal bool Waiting => Frame<0||Choice.Grouped&&!shown&&Choice.ShowMesh;
    internal double PoseFrame {get;private set;}=-1;
    internal Instance(Choice choice,double now,double utc,Action<string> report)
    {
        Choice=choice;this.report=report;
        var p=choice.Project;
        Pose=p.Rig==null?null:new Pose(p.Rig);
        if(p.Rig?.Emotes is {} set)Emotes=new(set.Joints.Length);
        var preroll=(double)p.PreRoll/p.Spec.Fps;
        if(p.ContinuousMotion){
            // Only the selected layers need preroll. Solo model playback has no AVFX cue.
            preroll=0;
            if(choice.Grouped)for(int i=0;i<p.Layers.Length;i++)
                if((choice.MuteMask&(1u<<i))==0)preroll=Math.Max(preroll,-(double)p.Layers[i].Info.StartFrame/p.Spec.Fps);
        }
        // Anchor the common cycle to Unix seconds, then advance using a monotonic clock.
        start=choice.Shared&&(!p.ContinuousMotion||choice.Grouped)?now+Math.Ceiling((utc+preroll)/p.Seconds)*p.Seconds-utc:now+preroll;
        // Shared Pen models are visible before the next common epoch. Keep
        // scrolling from their current positive phase through that boundary.
        if(Emotes!=null&&choice.Shared&&start>now)emotePreroll=p.Spec.LoopFrames;
        local=choice.Local;
        tracks=p.Layers.Select(_=>new Track()).ToArray();
    }
    internal bool Adopt(Choice c)
    {
        if(Choice==c)return true;
        // The built-in marker bridge can become ready one update after the
        // first model. A bridge change must not restart an observed gesture.
        bool resetFx=Choice.ShowFx!=c.ShowFx;
        if(!ReferenceEquals(Choice.Project,c.Project)||Choice.Binding!=c.Binding||Choice.Shared!=c.Shared||
            (resetFx&&Emotes==null)||Choice.Grouped!=c.Grouped)return false;
        for(int i=0;i<tracks.Length;i++){
            if(!resetFx&&(((Choice.MuteMask^c.MuteMask)|(Choice.SampleMask^c.SampleMask))&(1u<<i))==0)continue;
            tracks[i].Stop(report);
            tracks[i].Fired=-1;
            tracks[i].Cycle=-1;
            tracks[i].ArmAt=null;
        }
        Choice=c;
        local=c.Local;
        return true;
    }
    private static long ArmAt(long frame,int period)=>
        frame>0&&frame%period>Math.Min(2,period/5)?(frame/period+1)*period:0;
    // Reset the matrix immediately. If the native player can only rejoin
    // on its next cue, keep this exact local handle until that cue. Never
    // extend a layer whose source, visibility or authorization was lost.
    internal uint UntilNativeCue(double now,uint requested){
        uint stopping=Choice.SampleMask&~requested;
        if(stopping==0||!Sample.Self||!Choice.Project.FromPen)return 0;
        if(!frozen&&!Choice.Shared&&!Choice.Grouped)return 0;
        var p=Choice.Project;
        long frame=(long)Math.Floor((now-start)*p.Spec.Fps+1e-6);
        uint keep=0;
        for(int i=0;i<tracks.Length;i++){
            if((stopping&(1u<<i))==0||tracks[i].Fx is not ISampledEffect{Alive:true})continue;
            if(frozen){keep|=1u<<i;continue;}
            var cue=p.Layers[i].Info;
            long f=frame-cue.StartFrame;
            if(f<ArmAt(f,cue.RepeatFrames>0?cue.RepeatFrames:p.Spec.LoopFrames))keep|=1u<<i;
        }
        return keep;
    }
    // Replace local samplers only after new textures are ready. Keep the
    // GPose key, original native leases, pose and attachment tracks intact.
    internal void ResetAmbient(bool sampledOnly=false){
        for(int i=0;i<tracks.Length;i++){
            if(Choice.Project.Layers[i].Info.Attached)continue;
            var track=tracks[i];
            if(sampledOnly&&track.Fx is not ISampledEffect)continue;
            track.Stop(report);track.Fired=track.Cycle=-1;track.ArmAt=null;
        }
    }
    internal void Tick(ILayerPlayer player,ActorSample actor,double now,bool captureHeld=false,
                       PhotoTimeline? photo=null,bool portable=false)
    {
        Draw=null;Sample=actor;
        var p=Choice.Project;
        double frames=(now-start)*p.Spec.Fps;
        // In the immediate mode, a long update during preroll must not advance the pose
        // ahead of the first actual native start. Later updates never reset this epoch.
        if(!anchored&&Choice.Grouped&&!Choice.Shared&&frames>=-1e-6){
            start=now;frames=0;anchored=true;
        }
        EffectFrame=frames;
        Frame=(long)Math.Floor(frames+0.000001);
        Matrix4x4 toWorld=local*actor.Root;
        // AVFX cues keep their original clock. Positive compensation holds the pose
        // back, including its first visible frame. Modulo applies only after offset.
        var modelFrames=frames-Choice.Delay;
        bool seek=false,edited=false;
        bool controlled=photo!=null&&actor.Self&&actor.Authorized&&photo.Owns(actor.Key);
        frozen=controlled&&photo!.Held;
        if(controlled){
            bool animated=Choice.ShowMesh&&Pose!=null;
            if(Choice.ShowFx)for(int i=0;i<tracks.Length;i++){
                if((Choice.MuteMask&(1u<<i))!=0)continue;
                if(p.Layers[i].Info.Attached||portable||(Choice.SampleMask&(1u<<i))!=0)animated=true;
                else photo!.MarkNative();
            }
            if(animated){
                modelFrames=photo!.Map(this,p.Spec.Name,p.Spec.Fps,p.Spec.LoopFrames,modelFrames,out seek,out edited);
                if(edited)EffectFrame=modelFrames+Choice.Delay;
            }
        }
        bool visible=edited||(Choice.Grouped?shown||Frame>=0&&modelFrames>=-1e-6:Frame>=0||p.FromPen&&Choice.Shared);
        if(visible&&Pose!=null){
            shown=true;
            double localFrame=(Choice.Grouped?Math.Max(0,modelFrames):modelFrames)%p.Spec.LoopFrames;
            if(localFrame<0)localFrame+=p.Spec.LoopFrames;
            PoseFrame=localFrame;
            float t=(float)(localFrame/p.Spec.Fps);
            var clip=Choice.LocalClip??p.Clip;
            if(Emotes!=null&&p.Rig?.Emotes is {} set){
                var control=controlled?photo!.ForMotion(this):null;
                seek|=Emotes.Evaluate(set,Pose,actor.Emote,actor.Self?Choice.EmoteMotion:0,Choice.EmoteReplay,modelFrames,
                    control!=null&&photo!.Held,seek,control?.Frame??0);
                PoseFrame=Emotes.Frame;
                control?.Display(set.Tracks[Emotes.Track],PoseFrame);
            }else if(Rack.Id!=Guid.Empty&&clip?.Frames!=null){
                // A frozen clip edit is a discontinuity for sampled particle
                // origins, just like seeking. Neither changes the cue clock.
                seek|=Pose.EvaluateRack(clip,t,modelFrames/p.Spec.Fps,controlled&&photo!.Held,seek);
            }else Pose.Evaluate(clip,t);
            if(!Pose.Valid)throw new InvalidDataException("动作变换超出范围");
            if(Choice.ShowMesh)Draw=new MeshFrame(p.Rig!,Pose,toWorld,Seconds:Math.Max(0,modelFrames+emotePreroll)/p.Spec.Fps);
        }
        Jumped=seek;
        if(!Choice.ShowFx)return;
        for(int i=0;i<tracks.Length;i++){
            if((Choice.MuteMask&(1u<<i))!=0)continue;
            var track=tracks[i];var layer=p.Layers[i];var info=layer.Info;
            // Only our own samplers can be rewound safely. A native effect
            // never receives a second creation cue because a slider moved.
            bool localSample=(Choice.SampleMask&(1u<<i))!=0;
            bool sampled=edited&&(info.Attached||portable||localSample);
            long f=(sampled?(long)Math.Floor(EffectFrame+1e-6):Frame)-info.StartFrame;
            if(sampled&&f<0&&track.Fx!=null){
                track.Stop(report);track.Fired=track.Cycle=-1;track.ArmAt=null;
            }
            if(!sampled&&!localSample&&p.FromPen&&!info.Attached&&(Choice.Shared||Choice.Grouped)){
                // A layer received after its cue must not restart out of phase with the owner.
                if(track.ArmAt==null){
                    int period=info.RepeatFrames>0?info.RepeatFrames:p.Spec.LoopFrames;
                    track.ArmAt=ArmAt(f,period);
                }
                if(f<track.ArmAt.Value)continue;
            }
            if(f<0)continue;
            long trigger=info.RepeatFrames>0?f/info.RepeatFrames:0;
            var point=info.NeedsWorldPosition?Socket(i,toWorld):toWorld;
            var pos=point.Translation;
            try{
                // Recover an expired resident effect only at a subsequent loop boundary.
                // Never respawn a missing native handle on every update.
                long cycle=f/p.Spec.LoopFrames;
                if(track.Fx!=null&&!track.Fx.Alive){
                    track.Stop(report);
                    track.Cycle=f%p.Spec.LoopFrames==0?Math.Max(0,cycle-1):cycle;
                }
                bool expired=info.RepeatFrames==0 && info.RestartOnEnd && track.Fx==null && track.Cycle>=0 && cycle>track.Cycle;
                if(track.Fired!=long.MaxValue && (track.Fired!=trigger||expired)){
                    track.Stop(report);
                    track.Fired=trigger;track.Cycle=cycle;
                    track.Fx=player.Start(p,layer,actor.Key,pos);Starts++;
                }
                if(info.Attached){
                    if(track.Fx is not BoneEffect effect||Pose==null||layer.BoneIndex<0)
                        throw new InvalidDataException("找不到原骨骼光效实例");
                    // The same skinned joint used for drawing this exact model frame.
                    var joint=Socket(i,toWorld);
                    if(seek)effect.ResetOrigins();
                    effect.Evaluate(Math.Max(0,modelFrames),joint,captureHeld);
                }else if(track.Fx is ISampledEffect localFx){
                    double time=Math.Max(0,(info.NativeMotion?modelFrames:EffectFrame)-info.StartFrame);
                    if(info.RepeatFrames>0)time%=info.RepeatFrames;
                    var joint=info.NeedsWorldPosition?point:Socket(i,toWorld);
                    localFx.Evaluate(time*30d/p.Spec.Fps,joint,seek,captureHeld);
                }else if(info.NeedsWorldPosition)track.Fx?.Position(pos);
            }catch(Exception e){
                track.Stop(report);
                track.Fired=long.MaxValue;
                report(p.Spec.Name+" · "+info.Name+" "+e.GetBaseException().Message);
            }
        }
    }
    public void Dispose(){Draw=null;Sample=default;foreach(var t in tracks)t.Stop(report);}
}

// Each update is a complete snapshot. Lost authorization, invisible actors and absent equipment
// are reconciled before any new layer is started.
internal sealed partial class Playback(ILayerPlayer player,Action<string> report) : IDisposable
{
    private readonly Dictionary<InstanceId,Instance> running=new();
    private readonly Dictionary<InstanceId,(Choice Choice, ActorSample Actor)> next=new();
    private readonly List<InstanceId> retire=new();
    private readonly HashSet<InstanceId> failed=new();
    private readonly HashSet<(ActorId,Slot)> occupied=new();
    internal IReadOnlyDictionary<InstanceId,Instance> Running=>running;
    internal int ActiveLayers{get;private set;}
    internal int Skipped{get;private set;}
    internal int Suppressed{get;private set;}
    private int maxInstances,maxLayers,maxTriangles,layers;
    private long triangles;
    private bool unlimited;
    internal void Begin(int instanceLimit=8,int layerLimit=20,int triangleLimit=TriangleBudget,bool unlimited=false){
        next.Clear();occupied.Clear();Skipped=Suppressed=0;layers=0;triangles=0;
        ResetBudget();
        this.unlimited=unlimited;
        maxInstances=Math.Clamp(instanceLimit,1,32);maxLayers=Math.Clamp(layerLimit,1,64);maxTriangles=Math.Clamp(triangleLimit,1000,1200000);
    }
    // Called immediately after Begin, before offering any equipped works.
    // A manual work can legitimately consume the last instance or layer.
    internal void ReserveLocal(int works,int lights,int faces){
        if(unlimited)return;
        maxInstances=Math.Max(0,maxInstances-Math.Clamp(works,0,maxInstances));
        maxLayers=Math.Max(0,maxLayers-Math.Clamp(lights,0,maxLayers));
        maxTriangles=Math.Max(0,maxTriangles-Math.Clamp(faces,0,maxTriangles));
    }
    internal void Offer(Choice c, ActorSample a){
        if(!c.Enabled || !a.Authorized || !c.Binding.Matches(a.Gear) || !FxMath.Safe(a.Root) ||
            !c.ShowMesh&&!c.ShowFx || !a.Self && (c.Project.Spec.MareSignal==null || c.Binding!=c.Project.Spec.Equipment))return;
        var key=new InstanceId(a.Key,c.Binding.Slot,c.Project.Spec.Id);
        if(next.ContainsKey(key))return;
        var t=c.ShowMesh ? c.Project.Rig?.TriangleCount??0 : 0;
        var l=c.ShowFx?c.Project.Layers.Length-BitOperations.PopCount(c.MuteMask&((1u<<c.Project.Layers.Length)-1)):0;
        if(t==0&&l==0)return;
        // Preserve the order supplied by Penumbra and the pairing service.
        if(!a.Self)peers.Add(a.Key.SourceAddress);
        if(occupied.Contains((a.Key,c.Binding.Slot))){Skipped++;slotClashes++;return;}
        if(!unlimited&&next.Count>=maxInstances){Skipped++;instanceSkips++;return;}
        if(!unlimited&&triangles+t>maxTriangles){Skipped++;triangleSkips++;return;}
        if(!unlimited&&layers+l>maxLayers){
            if(!c.Project.FromPen||t==0){Skipped++;layerSkips++;return;}
            // A late native effect must never make an already visible equipped mesh disappear.
            Suppressed+=l;l=0;c=c with{MuteMask=uint.MaxValue};
        }
        occupied.Add((a.Key,c.Binding.Slot));
        next.Add(key,(c,a));triangles+=t;layers+=l;
    }
    internal void End(double now,double utc,PhotoTimeline? photo=null)
    {
        retire.Clear();
        foreach(var (key,instance) in running)
            if(!next.TryGetValue(key,out var row)||!instance.Adopt(row.Choice))retire.Add(key);
        foreach(var key in retire)Stop(key);
        failed.RemoveWhere(k=>!next.ContainsKey(k));
        ActiveLayers=0;
        foreach(var (key,pair) in next){
            if(failed.Contains(key))continue;
            try{
                if(!running.TryGetValue(key,out var v)){
                    v=new Instance(pair.Choice,now,utc,report);running.Add(key,v);
                }
                v.Tick(player,pair.Actor,now,captureHeld:true,photo:photo);
                ActiveLayers+=v.LayerCount;
            }catch(Exception e){
                Stop(key);failed.Add(key);report(pair.Choice.Project.Spec.Name+" 已停止 "+e.GetBaseException().Message);
            }
        }
    }
    private void Stop(InstanceId k){if(running.Remove(k,out var v))v.Dispose();}
    internal void Clear(){
        foreach(var row in running.Values)row.Dispose();
        running.Clear();failed.Clear();next.Clear();occupied.Clear();retire.Clear();ActiveLayers=0;Skipped=Suppressed=0;
        ResetBudget();triangles=layers=0;
    }
    public void Dispose()=>Clear();
}
