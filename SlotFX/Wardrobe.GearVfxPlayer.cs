using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal readonly record struct GearKey(int Tick,int Mode,float Left,float Right,Vector3 Value);

internal sealed class GearCurve(GearKey[] keys,int tail)
{
    internal static readonly GearCurve Zero=Constant(0),One=Constant(1);
    internal static GearCurve Constant(float value)=>new([new(0,1,0,0,new(value))],0);
    internal int Initial{get;init;}
    internal float Offset(double frame,float random)=>Value(frame)*(Initial switch {
        1=>(random+1)*.5f,2=>-(random+1)*.5f,_=>random});
    internal int End=>keys[^1].Tick;
    internal bool Fixed=>keys.Length==1;
    internal Vector3 At(double frame){
        if(Fixed||frame<=keys[0].Tick)return keys[0].Value;
        var add=Vector3.Zero;
        if(frame>End){
            if(tail==0)return keys[^1].Value;
            if(tail==2)add=(keys[^1].Value-keys[0].Value)*(float)Math.Floor(frame/End);
            frame%=End;
        }
        if(frame<=keys[0].Tick)return keys[0].Value+add;
        if(frame>=End)return keys[^1].Value+add;
        int lo=0,hi=keys.Length-1;
        while(hi-lo>1){
            int mid=(lo+hi)>>1;
            if(keys[mid].Tick<=frame)lo=mid;else hi=mid;
        }
        ref readonly var a=ref keys[lo];
        ref readonly var b=ref keys[hi];
        if(a.Mode==2||frame==a.Tick)return a.Value+add;
        float t=(float)((frame-a.Tick)/(b.Tick-a.Tick));
        if(a.Mode==0){
            // AVFX scalar splines specify horizontal Bézier handles in units
            // of half the segment length. Solve x(s)=t before evaluating y.
            float l=0,h=1;
            for(int i=0;i<18;i++){
                float s=(l+h)*.5f,r=1-s;
                float x=s*(1.5f*r*r*a.Left+s*(3*r*(1-.5f*a.Right)+s));
                if(x<t)l=s;else h=s;
            }
            float u=(l+h)*.5f;
            t=u*u*(3-2*u);
        }
        return Vector3.Lerp(a.Value,b.Value,t)+add;
    }
    internal float Value(double frame)=>At(frame).X;
}

internal sealed record GearVector(GearCurve X,GearCurve Y,GearCurve Z,GearCurve RX,GearCurve RY,GearCurve RZ,int Link)
{
    internal Vector3 At(double t,Vector3 random){
        var (x,y,z)=(random.X,random.Y,random.Z);
        if(Link is 4 or 5)x=random.Y;
        if(Link is 7 or 8)x=random.Z;
        if(Link is 1 or 2)y=random.X;
        if(Link is 7 or 9)y=random.Z;
        if(Link is 1 or 3)z=random.X;
        if(Link is 4 or 6)z=random.Y;
        return new(X.Value(t)+RX.Offset(t,x),Y.Value(t)+RY.Offset(t,y),Z.Value(t)+RZ.Offset(t,z));
    }
}
internal sealed record GearMotion(GearVector Position,GearVector Rotation,GearVector Scale,int Axes,int Order)
{
    internal Matrix4x4 Matrix(double t,Vector3 a,Vector3 b,Vector3 c){
        var r=Rotation.At(t,b);
        var x=Matrix4x4.CreateRotationX(r.X);
        var y=Matrix4x4.CreateRotationY(r.Y);
        var z=Matrix4x4.CreateRotationZ(r.Z);
        var turn=Axes switch{0=>x*y*z,1=>y*z*x,2=>z*x*y,3=>x*z*y,4=>y*x*z,_=>z*y*x};
        var move=Matrix4x4.CreateTranslation(Position.At(t,a));
        var size=Matrix4x4.CreateScale(Scale.At(t,c));
        return Order switch{0=>size*turn*move,1=>move*size*turn,2=>turn*move*size,
            3=>move*turn*size,4=>size*move*turn,_=>turn*size*move};
    }
}
internal sealed record GearPaint(GearCurve Color,GearCurve Alpha,GearCurve Light,GearCurve Red,GearCurve Green,GearCurve Blue,GearCurve Opacity)
{
    internal Vector4 At(double t){
        var scale=new Vector3(Red.Value(t),Green.Value(t),Blue.Value(t));
        return new(Vector3.Max(Vector3.Zero,Color.At(t)*scale)*Math.Clamp(Light.Value(t),0,256),
            Math.Clamp(Alpha.Value(t)*Opacity.Value(t),0,1));
    }
}
internal sealed record GearUvTrack(GearCurve U,GearCurve V,GearCurve X,GearCurve Y,
    GearCurve RU,GearCurve RV,GearCurve RX,GearCurve RY,bool Uniform,bool Shared,GearCurve Angle,int Mirror)
{
    internal static readonly GearUvTrack Plain=new(GearCurve.One,GearCurve.One,GearCurve.Zero,GearCurve.Zero,
        GearCurve.Zero,GearCurve.Zero,GearCurve.Zero,GearCurve.Zero,false,false,GearCurve.Zero,0);
    internal Vector4 At(double t,Vector4 random){
        if(Uniform)random.Y=random.X;
        if(Shared)random.W=random.Z;
        return new(U.Value(t)+RU.Offset(t,random.X),V.Value(t)+RV.Offset(t,random.Y),
            X.Value(t)+RX.Offset(t,random.Z),Y.Value(t)+RY.Offset(t,random.W));
    }
}
internal sealed record GearLayer(int Particle,int Geometry,bool Billboard,bool Additive,int Life,
    GearMotion Motion,GearPaint Paint,FxMaterial Material,GearCurve? Morph,GearUvTrack[] Uv)
{
    internal GearPowder? Powder {get;init;}
}
internal sealed record GearCue(GearSocket Socket,bool InheritScale,GearMotion Emitter,GearPaint? Color,GearLayer Layer,
    int Start,int Delay,int Lifetime,int Interval,int Copies,int End,float OverallScale,Vector4 OverallColor)
{
    internal GearSequence? Sequence {get;init;}
    internal bool ResidentModel=>!Layer.Billboard&&Lifetime==int.MaxValue&&Interval==0&&End==int.MaxValue;
}

// Pure phase evaluation. Re-sampling a late pose during the same framework
// tick recomputes exactly the same particles, only the actual sockets move.
internal sealed class GearVfxPlayer
{
    internal OutfitPiece? Selection;
    internal bool Weapon;
    private readonly GearVfx work;
    private readonly Pose neutral;
    private readonly List<FxDraw> draws;
    private readonly GearPowder.Runtime?[]? powder;
    private BodyPose? previous;
    private int generation;
    internal GearVfxPlayer(GearVfx source){
        work=source;neutral=new(source.Rig);neutral.Evaluate(null,0);
        draws=new(source.Peak);
        if(source.Cues.Any(c=>c.Layer.Powder!=null))
            powder=source.Cues.Select((c,i)=>c.Layer.Powder==null?null:new GearPowder.Runtime(c.Layer.Powder,c.Layer.Particle+127*i)).ToArray();
    }
    internal bool Frame(BodyPose host,double seconds,out MeshFrame frame){
        frame=default;
        if(host.Race!=work.Race){ResetPowder();return false;}
        return Evaluate(host,null,host.World,seconds,out frame);
    }
    internal bool Sample(Matrix4x4 origin,Func<string,Matrix4x4?> lookup,double seconds,out MeshFrame frame)=>
        Evaluate(null,lookup,origin,seconds,out frame);

    private void ResetPowder(){
        if(powder==null)return;
        foreach(var layer in powder)layer?.Reset();
        previous=null;generation=0;
    }
    private bool Evaluate(BodyPose? body,Func<string,Matrix4x4?>? lookup,Matrix4x4 origin,double seconds,out MeshFrame frame){
        draws.Clear();frame=default;
        if(!double.IsFinite(seconds)||seconds is <0 or >1e9||!FxMath.Safe(origin)){ResetPowder();return false;}
        double tick=seconds*30;
        bool located=false;
        if(powder!=null&&(previous!=body||generation!=(body?.Generation??0))){
            ResetPowder();
            previous=body;generation=body?.Generation??0;
        }
        for(int i=0;i<work.Cues.Length;i++){
            var cue=work.Cues[i];
            var joint=origin;
            if(cue.Socket.Bone is {} name){
                if(body!=null){if(!body.TryBoneWorld(name,out joint)){powder?[i]?.Reset();continue;}}
                else if(lookup?.Invoke(name) is {} sampled)joint=sampled;
                else{powder?[i]?.Reset();continue;}
            }
            var anchor=cue.Socket.Local*joint;
            if(!FxMath.Safe(anchor)){powder?[i]?.Reset();continue;}
            if(!cue.InheritScale){
                if(!Matrix4x4.Decompose(anchor,out _,out var rotation,out var translation)){powder?[i]?.Reset();continue;}
                anchor=Matrix4x4.CreateFromQuaternion(rotation)*Matrix4x4.CreateTranslation(translation);
            }
            // bTSc applies to the host only. An explicit local size must
            // survive even when the binder strips inherited body scale.
            var edit=cue.Socket.Adjustable(Weapon)?SocketAdjustment.Find(Selection?.Sockets,cue.Socket.Eid):null;
            if(edit!=null){
                anchor=edit.Matrix*anchor;
                if(!FxMath.Safe(anchor)){powder?[i]?.Reset();continue;}
            }
            located=true;
            double t=tick-cue.Start,age=t-cue.Delay;
            if(age<0||t>=cue.End){powder?[i]?.Reset();continue;}
            var root=cue.Sequence?.Root??cue.Emitter;
            var parent=root.Matrix(t,default,default,default)*Matrix4x4.CreateScale(cue.OverallScale)*anchor;
            if(cue.Sequence is {} sequence){
                long latest=(long)Math.Floor(age/cue.Interval);
                for(int n=0;n<cue.Copies&&n<=latest;n++){
                    long birth=latest-n;
                    double elapsed=age-birth*cue.Interval;
                    if(elapsed>=cue.Lifetime)break;
                    // The child transforms belong to the emission, not
                    // the particle ID. All its targets share the same pose.
                    uint seed=unchecked(((uint)sequence.Emitter+1)*0x27d4eb2du+(uint)birth*0x85ebca6bu)|1;
                    var child=cue.Emitter.Matrix(elapsed,Variation(ref seed),Variation(ref seed),Variation(ref seed));
                    if(sequence.HalfTurn&&(birth&1)!=0)child*=Matrix4x4.CreateScale(-1,1,-1);
                    var tint=(cue.Color?.At(elapsed)??Vector4.One)*cue.OverallColor;
                    Draw(cue,elapsed,birth,child*parent,tint);
                }
                continue;
            }
            var color=(cue.Color?.At(t)??Vector4.One)*cue.OverallColor;
            if(powder?[i] is {} spray){
                var pixels=work.Rig.Pixels![cue.Layer.Material.Base];
                spray.Draw(cue,age,parent,color,pixels.Width,pixels.Height,draws,body!=null,edit?.Size??1);
                continue;
            }
            if(cue.Interval==0){
                if(age<cue.Lifetime)Draw(cue,age,0,parent,color);
            }else{
                long latest=(long)Math.Floor(age/cue.Interval);
                // A compile-time overlap budget limits this loop independently
                // of elapsed time and missed frames.
                for(int n=0;n<cue.Copies&&n<=latest;n++){
                    double elapsed=age-(latest-n)*cue.Interval;
                    if(elapsed>=cue.Lifetime)break;
                    Draw(cue,elapsed,latest-n,parent,color);
                }
            }
        }
        if(!located)return false;
        frame=new(work.Rig,neutral,Matrix4x4.Identity,draws,seconds);return true;
    }
    private static float Next(ref uint state){
        state^=state<<13;state^=state>>17;state^=state<<5;
        return (state>>8)*(2f/16777216f)-1;
    }
    private static Vector3 Variation(ref uint state)=>new(Next(ref state),Next(ref state),Next(ref state));
    private static Vector4 Variation4(ref uint state)=>new(Next(ref state),Next(ref state),Next(ref state),Next(ref state));
    private void Draw(GearCue cue,double age,long birth,Matrix4x4 parent,Vector4 color){
        var layer=cue.Layer;
        uint state=unchecked(((uint)layer.Particle+1)*0x9e3779b9u+(uint)birth*0x85ebca6bu)|1;
        var local=layer.Motion.Matrix(age,Variation(ref state),Variation(ref state),Variation(ref state));
        var world=local*parent;
        if(layer.Billboard){
            if(!Matrix4x4.Decompose(parent,out var scale,out _,out _))return;
            var at=world.Translation;
            world=local*Matrix4x4.CreateScale(scale);world.Translation=at;
        }
        var tint=Vector4.Min(layer.Paint.At(age)*color,new(256,256,256,1));
        if(tint.W<=.000001f||!float.IsFinite(tint.LengthSquared())||!FxMath.Safe(world))return;
        var material=layer.Material;
        float t=(float)age;
        var first=layer.Uv[0].At(age,Variation4(ref state));
        var second=layer.Uv[1].At(age,Variation4(ref state));
        var third=layer.Uv[2].At(age,Variation4(ref state));
        var fourth=layer.Uv[3].At(age,Variation4(ref state));
        if(layer.Morph!=null)fourth.X=layer.Morph.Value(age);
        var angles=new Vector4(layer.Uv[0].Angle.Value(age),layer.Uv[1].Angle.Value(age),
            layer.Uv[2].Angle.Value(age),layer.Uv[3].Angle.Value(age));
        int mirrored=layer.Uv[0].Mirror|layer.Uv[1].Mirror|layer.Uv[2].Mirror|layer.Uv[3].Mirror;
        draws.Add(new(layer.Particle,true,layer.Geometry,world,tint,layer.Billboard,layer.Additive,material,
            first,second,third,fourth,material.Strength.Value(t),angles,mirrored));
    }
}

