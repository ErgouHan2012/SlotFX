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
internal readonly record struct ActorSample(ActorId Key,Matrix4x4 Root,bool Self,Gear Gear,bool Authorized);
internal sealed record Choice(Project Project,Binding Binding,bool Enabled,bool ShowMesh,bool ShowFx,bool Shared,uint MuteMask,float Scale,Vector3 Offset,Clip? LocalClip=null,float ModelDelay=0)
{
    internal bool Grouped=>Project.ContinuousMotion&&ShowFx&&(~MuteMask&((1u<<Project.Layers.Length)-1))!=0;
    internal float Delay=>Grouped&&!Project.DirectSockets&&float.IsFinite(ModelDelay)?Math.Clamp(ModelDelay,-15,15):0;
}
internal readonly record struct InstanceId(ActorId Actor, Slot Slot, string Project);
internal readonly record struct MeshFrame(Rig Rig,Pose Pose,Matrix4x4 World,IReadOnlyList<FxDraw>? Particles=null,double Seconds=0);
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
    private bool anchored,shown;
    private readonly Action<string> report;
    private Matrix4x4 local;
    internal readonly Pose? Pose;
    internal Choice Choice {get;private set;}
    internal int Starts {get;private set;}
    internal void Collect(List<MeshFrame> frames){
        if(Draw is MeshFrame mesh)frames.Add(mesh);
        foreach(var track in tracks)if(track.Fx is BoneEffect {Alive:true} fx)frames.Add(fx.Frame);
    }
    internal BoneEffect? Attached(int index)=>(uint)index<tracks.Length?tracks[index].Fx as BoneEffect:null;
    internal int AttachedParticles=>tracks.Sum(t=>(t.Fx as BoneEffect)?.DrawCount??0);
    internal int LayerCount => tracks.Count(t=>t.Fx!=null);
    internal bool Active(int index)=>(uint)index<(uint)tracks.Length&&tracks[index].Fx!=null;
    internal int FailedLayers=>tracks.Count(t=>t.Fired==long.MaxValue);
    internal long Frame { get;private set; }=-1;
    internal MeshFrame? Draw { get;private set; }
    internal bool Waiting => Frame<0||Choice.Grouped&&!shown&&Choice.ShowMesh;
    internal double PoseFrame {get;private set;}=-1;
    internal Instance(Choice choice,double now,double utc,Action<string> report)
    {
        Choice=choice;this.report=report;
        var p=choice.Project;
        Pose=p.Rig==null?null:new Pose(p.Rig);
        var preroll=(double)p.PreRoll/p.Spec.Fps;
        if(p.ContinuousMotion){
            // Only the selected layers need preroll. Solo model playback has no AVFX cue.
            preroll=0;
            if(choice.Grouped)for(int i=0;i<p.Layers.Length;i++)
                if((choice.MuteMask&(1u<<i))==0)preroll=Math.Max(preroll,-(double)p.Layers[i].Info.StartFrame/p.Spec.Fps);
        }
        // Anchor the common cycle to Unix seconds, then advance using a monotonic clock.
        start=choice.Shared&&(!p.ContinuousMotion||choice.Grouped)?now+Math.Ceiling((utc+preroll)/p.Seconds)*p.Seconds-utc:now+preroll;
        local=p.Local * Matrix4x4.CreateScale(choice.Scale) * Matrix4x4.CreateTranslation(choice.Offset);
        tracks=p.Layers.Select(_=>new Track()).ToArray();
    }
    internal bool Adopt(Choice c)
    {
        if(Choice==c)return true;
        if(!ReferenceEquals(Choice.Project,c.Project)||Choice.Binding!=c.Binding||Choice.Shared!=c.Shared||Choice.ShowFx!=c.ShowFx||Choice.Grouped!=c.Grouped)return false;
        for(int i=0;i<tracks.Length;i++){
            if(((Choice.MuteMask^c.MuteMask)&(1u<<i))==0)continue;
            tracks[i].Stop(report);
            tracks[i].Fired=-1;
            tracks[i].Cycle=-1;
            tracks[i].ArmAt=null;
        }
        Choice=c;
        local=c.Project.Local*Matrix4x4.CreateScale(c.Scale)*Matrix4x4.CreateTranslation(c.Offset);
        return true;
    }
    internal void Tick(ILayerPlayer player,ActorSample actor,double now)
    {
        Draw=null;
        var p=Choice.Project;
        double frames=(now-start)*p.Spec.Fps;
        // In the immediate mode, a long update during preroll must not advance the pose
        // ahead of the first actual native start. Later updates never reset this epoch.
        if(!anchored&&Choice.Grouped&&!Choice.Shared&&frames>=-1e-6){
            start=now;frames=0;anchored=true;
        }
        Frame=(long)Math.Floor(frames+0.000001);
        Matrix4x4 toWorld=local*actor.Root;
        // AVFX cues keep their original clock. Positive compensation holds the pose
        // back, including its first visible frame. Modulo applies only after offset.
        var modelFrames=frames-Choice.Delay;
        bool visible=Choice.Grouped?shown||Frame>=0&&modelFrames>=-1e-6:Frame>=0||p.FromPen&&Choice.Shared;
        if(visible&&Pose!=null){
            shown=true;
            double localFrame=(Choice.Grouped?Math.Max(0,modelFrames):modelFrames)%p.Spec.LoopFrames;
            if(localFrame<0)localFrame+=p.Spec.LoopFrames;
            PoseFrame=localFrame;
            float t=(float)(localFrame/p.Spec.Fps);
            Pose.Evaluate(Choice.LocalClip??p.Clip,t);
            if(!Pose.Valid)throw new InvalidDataException("动作变换超出范围");
            if(Choice.ShowMesh)Draw=new MeshFrame(p.Rig!,Pose,toWorld,Seconds:Math.Max(0,modelFrames)/p.Spec.Fps);
        }
        if(!Choice.ShowFx)return;
        for(int i=0;i<tracks.Length;i++){
            if((Choice.MuteMask&(1u<<i))!=0)continue;
            var track=tracks[i];var layer=p.Layers[i];var info=layer.Info;
            long f=Frame-info.StartFrame;
            if(p.FromPen&&!info.Attached&&(Choice.Shared||Choice.Grouped)){
                // A layer received after its cue must not restart out of phase with the owner.
                if(track.ArmAt==null){
                    int period=info.RepeatFrames>0?info.RepeatFrames:p.Spec.LoopFrames;
                    track.ArmAt=f>0&&f%period>Math.Min(2,period/5)?(f/period+1)*period:0;
                }
                if(f<track.ArmAt.Value)continue;
            }
            if(f<0)continue;
            long trigger=info.RepeatFrames>0?f/info.RepeatFrames:0;
            var pos=!info.NeedsWorldPosition||layer.BoneIndex<0?toWorld.Translation:(Pose!.Global[layer.BoneIndex]*toWorld).Translation;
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
                    var joint=layer.AttachmentMatrix(Pose,toWorld);
                    effect.Evaluate(Math.Max(0,modelFrames),joint);
                }else if(info.NeedsWorldPosition)track.Fx?.Position(pos);
            }catch(Exception e){
                track.Stop(report);
                track.Fired=long.MaxValue;
                report(p.Spec.Name+" · "+info.Name+" "+e.GetBaseException().Message);
            }
        }
    }
    public void Dispose(){Draw=null;foreach(var t in tracks)t.Stop(report);}
}

// Each update is a complete snapshot. Lost authorization, invisible actors and absent equipment
// are reconciled before any new layer is started.
internal sealed class Playback(ILayerPlayer player,Action<string> report) : IDisposable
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
    private int maxInstances,maxLayers,maxTriangles;
    private int layers,triangles;
    internal void Begin(int instanceLimit=8,int layerLimit=20,int triangleLimit=400000){
        next.Clear();occupied.Clear();Skipped=Suppressed=0;layers=0;triangles=0;
        maxInstances=Math.Clamp(instanceLimit,1,32);maxLayers=Math.Clamp(layerLimit,1,64);maxTriangles=Math.Clamp(triangleLimit,1000,1200000);
    }
    internal void Offer(Choice c, ActorSample a){
        if(!c.Enabled || !a.Authorized || !c.Binding.Matches(a.Gear) || !FxMath.Safe(a.Root) ||
            !c.ShowMesh&&!c.ShowFx || !a.Self && (c.Project.Spec.MareSignal==null || c.Binding!=c.Project.Spec.Equipment))return;
        var key=new InstanceId(a.Key,c.Binding.Slot,c.Project.Spec.Id);
        if(next.ContainsKey(key))return;
        var t=c.ShowMesh ? c.Project.Rig?.TriangleCount??0 : 0;
        var l=c.ShowFx?c.Project.Layers.Length-BitOperations.PopCount(c.MuteMask&((1u<<c.Project.Layers.Length)-1)):0;
        if(t==0&&l==0)return;
        if(next.Count>=maxInstances||triangles+t>maxTriangles||occupied.Contains((a.Key,c.Binding.Slot))){Skipped++;return;}
        if(layers+l>maxLayers){
            if(!c.Project.FromPen||t==0){Skipped++;return;}
            // A late native effect must never make an already visible equipped mesh disappear.
            Suppressed+=l;l=0;c=c with{MuteMask=uint.MaxValue};
        }
        occupied.Add((a.Key,c.Binding.Slot));
        next.Add(key,(c,a));triangles+=t;layers+=l;
    }
    internal void End(double now,double utc)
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
                v.Tick(player,pair.Actor,now);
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
    }
    public void Dispose()=>Clear();
}
