namespace SlotFX.Core;

// Curves here describe the particle itself. There is deliberately no track for
// the attachment's world position. That comes from this frame's skin palette.
internal sealed class FxKeys(int[] ticks,Vector3[] values,bool[] step,bool loop)
{
    public static readonly FxKeys Zero=Constant(0),One=Constant(1);
    public static FxKeys Constant(float v)=>new([0],[new(v)],[false],false);
    internal Vector3 At(float time){
        if(ticks.Length==1)return values[0];
        if(loop&&time>ticks[^1])time%=ticks[^1];
        if(time<=ticks[0])return values[0];
        if(time>=ticks[^1])return values[^1];
        int low=0,high=ticks.Length-1;
        while(high-low>1){
            int mid=(low+high)>>1;
            if(ticks[mid]<=time)low=mid;else high=mid;
        }
        if(step[low])return values[low];
        return Vector3.Lerp(values[low],values[high],(time-ticks[low])/(ticks[high]-ticks[low]));
    }
    internal float Value(float time)=>At(time).X;
}
internal sealed record FxVector(FxKeys X,FxKeys Y,FxKeys Z,FxKeys Rx,FxKeys Ry,FxKeys Rz){
    internal bool UniformVariation {get;init;}
    internal Vector3 Sample(float t,Vector3 random){
        if(UniformVariation){
            float delta=Rx.Value(t)*random.X;
            return new(X.Value(t)+delta,Y.Value(t)+delta,Z.Value(t)+delta);
        }
        return new(X.Value(t)+Rx.Value(t)*random.X,Y.Value(t)+Ry.Value(t)*random.Y,Z.Value(t)+Rz.Value(t)*random.Z);
    }
}
internal sealed record FxUv(FxKeys U,FxKeys V,FxKeys X,FxKeys Y){
    internal Vector4 Sample(float t)=>new(U.Value(t),V.Value(t),X.Value(t),Y.Value(t));
    internal static FxUv Plain=new(FxKeys.One,FxKeys.One,FxKeys.Zero,FxKeys.Zero);
}
internal sealed record FxMaterial(int Base,int Second,int Third,int Distort,int Modes,FxKeys Strength,FxUv[] Uv,
    float SoftRange=0);
// MdNo is a lookup table. NoAn indexes it by a discrete particle-age curve.
internal sealed record FxModels(int[] Meshes,FxKeys Index,int MaxFaces)
{
    internal int At(float age)=>Meshes[(int)Index.Value(age)];
}
internal sealed record FxPart(int Id,int Mesh,int Lifetime,bool Billboard,bool Additive,
    FxVector Position,FxVector Rotation,FxVector Scale,FxKeys Color,FxKeys Alpha,FxKeys Brightness,
    FxKeys R,FxKeys G,FxKeys B,FxMaterial Material,bool Xyz=false,FxKeys? RandomAlpha=null,int LifeSpread=0)
{
    internal FxModels? Models {get;init;}
    internal bool Upright {get;init;}
}
// Resident emitter motion lives in local space, independent of the current
// skeleton. Released cues sample it at birth. Held cues sample the current tick.
internal sealed record FxInitial(FxKeys Scale,FxKeys Color,FxKeys? ScaleY=null,FxKeys? ScaleZ=null);
internal sealed record FxCarrier(FxVector Position,int Start,int Period,FxInitial? Initial=null);
internal readonly record struct FxBurst(int Tick,int FirstTick,int Life,int Seed,bool Follow,FxPart Part,
    FxCarrier? Carrier=null,int LifeSpread=0,int StartFrame=0);
internal readonly record struct FxDraw(int Particle,bool Follow,int Geometry,Matrix4x4 World,Vector4 Tint,bool Billboard,bool Additive,
    FxMaterial Material,Vector4 Uv0,Vector4 Uv1,Vector4 Uv2,Vector4 Uv3,float Distortion,
    Vector4 UvAngles=default,int MirrorAxes=0,bool Upright=false);
internal sealed record BoneProgram(Rig Rig,int Period,Dictionary<int,FxBurst[]> Channels,int Emitters,int Particles,int Peak,long Bytes)
{
    internal Pose Neutral(){
        var pose=new Pose(Rig);
        pose.Evaluate(null,0);
        return pose;
    }
}

// A held particle inherits the current joint. A released particle keeps the
// transform at birth. Phases are measured in model frames, not wall-clock AVFX time.
internal sealed class BoneEffect:IEffect
{
    private readonly BoneProgram program;
    private readonly FxBurst[] schedule;
    private readonly Pose neutral;
    private readonly List<FxDraw> draws=[];
    // Only ordinary equipment playback asks for a second joint sample.
    // Keep its already evaluated local matrices, never play the cue twice.
    private readonly record struct Held(int Index,Matrix4x4 Basis,Vector3 Offset);
    private List<Held>? held;
    private readonly Dictionary<int,(long Epoch,Matrix4x4 Matrix)> origins=new();
    private readonly HashSet<int> alive=[];
    internal Matrix4x4 JointWorld {get;private set;}
    internal int DrawCount=>draws.Count;
    internal int Following {get;private set;}
    internal MeshFrame Frame=>new(program.Rig,neutral,Matrix4x4.Identity,draws);
    public bool Alive{get;private set;}=true;
    internal BoneEffect(BoneProgram program,int attachment){
        this.program=program;
        schedule=program.Channels[attachment];
        neutral=program.Neutral();
    }
    // Stable within a particle's lifetime, including across a time wrap.
    private static float Signed(ref uint seed){
        seed^=seed<<13;seed^=seed>>17;seed^=seed<<5;
        return (seed>>8)*(2f/16777216f)-1;
    }
    private static Vector3 Variation(ref uint seed)=>new(Signed(ref seed),Signed(ref seed),Signed(ref seed));
    private static Matrix4x4 Place(Matrix4x4 basis,Vector3 pos,in Matrix4x4 anchor,bool billboard){
        if(!billboard)return basis*(Matrix4x4.CreateTranslation(pos)*anchor);
        var scale=new Vector3(new Vector3(anchor.M11,anchor.M12,anchor.M13).Length(),
            new Vector3(anchor.M21,anchor.M22,anchor.M23).Length(),new Vector3(anchor.M31,anchor.M32,anchor.M33).Length());
        basis*=Matrix4x4.CreateScale(scale);
        basis.Translation=Vector3.Transform(pos,anchor);
        return basis;
    }
    internal bool Reanchor(in Matrix4x4 joint){
        if(!Alive||held==null||!FxMath.Safe(joint))return false;
        if(joint==JointWorld)return true;
        var values=System.Runtime.InteropServices.CollectionsMarshal.AsSpan(draws);
        foreach(var h in held){
            if((uint)h.Index>=(uint)values.Length||!values[h.Index].Follow)return false;
            ref var d=ref values[h.Index];
            var world=Place(h.Basis,h.Offset,joint,d.Billboard);
            if(!FxMath.Safe(world))return false;
            d=d with{World=world};
        }
        JointWorld=joint;
        return true;
    }
    internal void ResetOrigins()=>origins.Clear();
    internal void Evaluate(double modelFrame,Matrix4x4 joint,bool captureHeld=false){
        draws.Clear();alive.Clear();Following=0;
        if(captureHeld)(held??=[]).Clear();else held=null;
        if(!Alive||modelFrame<0||!double.IsFinite(modelFrame)||!FxMath.Safe(joint))return;
        JointWorld=joint;
        int period=program.Period;
        long whole=(long)Math.Floor(modelFrame+1e-6);
        float fraction=(float)Math.Max(0,modelFrame-whole);
        int phase=(int)(whole%period);
        for(int i=0;i<schedule.Length;i++){
            ref readonly var cue=ref schedule[i];
            int age=phase-cue.Tick;
            if(age<0)age+=period;
            if(whole<cue.FirstTick||age>=cue.Life)continue;
            long birth=whole-age;
            uint seed=unchecked((uint)(cue.Seed+birth*2654435761L))|1;
            if(cue.LifeSpread>0){
                // Life stores the maximum for scheduling and load budgets.
                // Use the same birth seed for every evaluation of this cue.
                int span=2*cue.LifeSpread;
                int variation=(int)((Signed(ref seed)+1)*.5f*(span+1));
                if(age>=Math.Max(1,cue.Life-span+variation))continue;
            }
            Matrix4x4 anchor=joint;
            if(!cue.Follow){
                if(!origins.TryGetValue(i,out var origin)||origin.Epoch!=birth)origins[i]=(birth,joint);
                else anchor=origin.Matrix;
                alive.Add(i);
            }else Following++;
            var p=cue.Part;float t=age+cue.StartFrame+fraction;
            Vector3? parentScale=null;
            var pos=p.Position.Sample(t,Variation(ref seed));
            var rot=p.Rotation.Sample(t,Variation(ref seed));
            var size=p.Scale.Sample(t,Variation(ref seed));
            var rgb=Vector3.Max(Vector3.Zero,p.Color.At(t)+new Vector3(p.R.Value(t),p.G.Value(t),p.B.Value(t))*Variation(ref seed));
            if(cue.Carrier is {} c){
                float at=((cue.Follow?whole:birth)-c.Start)%c.Period+(cue.Follow?fraction:0);
                // AllInitial + Initial. The inherited uniform scale applies
                // before the parent translation, not to the actor or anchor.
                if(c.Initial is {} initial){
                    float factor=initial.Scale.Value(at);
                    if(initial.ScaleY is {} sy&&initial.ScaleZ is {} sz){
                        var scale=new Vector3(factor,sy.Value(at),sz.Value(at));
                        pos*=scale;parentScale=scale;
                    }else{pos*=factor;size*=factor;}
                    rgb*=Vector3.Max(Vector3.Zero,initial.Color.At(at));
                }
                pos+=c.Position.Sample(at,Vector3.Zero);
            }
            float alpha=p.Alpha.Value(t);
            if(p.RandomAlpha is {} spread)alpha+=spread.Value(t)*Signed(ref seed);
            alpha=Math.Clamp(alpha,0,1);
            if(alpha<=.000001f||size.LengthSquared()<=1e-16f)continue;
            var basis=p.Xyz?
                Matrix4x4.CreateScale(size)*Matrix4x4.CreateRotationX(rot.X)*Matrix4x4.CreateRotationY(rot.Y)*Matrix4x4.CreateRotationZ(rot.Z):
                Matrix4x4.CreateScale(size)*Matrix4x4.CreateRotationZ(rot.Z)*Matrix4x4.CreateRotationX(rot.X)*
                Matrix4x4.CreateRotationY(rot.Y);
            // Parent axes follow the child's rotation (row-vector convention).
            if(parentScale is {} axes)basis*=Matrix4x4.CreateScale(axes);
            var world=Place(basis,pos,anchor,p.Billboard);
            if(!FxMath.Safe(world))continue;
            if(cue.Follow)held?.Add(new(draws.Count,basis,pos));
            var m=p.Material;
            var tint=new Vector4(rgb*Math.Clamp(p.Brightness.Value(t),0,65536),alpha);
            draws.Add(new(p.Id,cue.Follow,p.Models?.At(t)??p.Mesh,world,tint,p.Billboard,p.Additive,m,
                m.Uv[0].Sample(t),m.Uv[1].Sample(t),m.Uv[2].Sample(t),m.Uv[3].Sample(t),m.Strength.Value(t),Upright:p.Upright));
        }
        if(alive.Count!=origins.Count)foreach(int k in origins.Keys)if(!alive.Contains(k))origins.Remove(k);
    }
    public void Position(Vector3 _)=>throw new InvalidOperationException("原骨骼光效由当帧姿势直接定位");
    public void Dispose(){Alive=false;draws.Clear();origins.Clear();alive.Clear();held=null;}
}
