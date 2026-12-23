namespace SlotFX.Core;

internal sealed partial class Pose
{
    // Only manual, multi-clip Pen atlases enter this path. The columns are
    // final skin transforms followed by authored points, not local bones.
    // Blend in that space before the same tick reads either kind of column.
    private Clip? rackClip;
    private sealed class Transition(int columns)
    {
        internal readonly Matrix4x4[] From=new Matrix4x4[columns];
        internal BoneFrames? Moving;
        internal double Start;
        internal bool Active;
    }
    private Transition? transition;

    internal bool EvaluateRack(Clip clip,float time,double clock,bool held,bool seek){
        const double duration=.2;
        bool changed=rackClip!=null&&!ReferenceEquals(clip,rackClip);
        bool cut=seek||changed&&held;
        if(cut){
            if(transition!=null)transition.Active=false;
        }else if(changed){
            var next=transition??=new(Global.Length);
            // Normal switches advance both clips at the existing loop phase.
            // Retargeting a blend starts at the last displayed pose, without
            // stacking transitions or retaining additional pose histories.
            next.Moving=next.Active?null:rackClip!.Frames;
            if(next.Moving==null)Global.CopyTo(next.From,0);
            next.Start=clock;
            next.Active=true;
        }
        rackClip=clip;
        Evaluate(clip,time);
        if(transition is not {Active:true} blend)return cut;
        double elapsed=clock-blend.Start;
        if(elapsed>=duration-1e-9||elapsed< -1e-9){
            blend.Active=false;
            return cut;
        }
        blend.Moving?.Sample(time,blend.From);
        float u=(float)Math.Max(0,elapsed/duration);
        float weight=u*u*(3-2*u);
        for(int i=0;i<Global.Length;i++)
            Global[i]=MixAtlas(blend.From[i],Global[i],weight);
        Global.AsSpan(0,Palettes[0].Length).CopyTo(Palettes[0]);
        return cut;
    }

    // A linear average can flatten a turning wing. Blend the rigid part as
    // a dual quaternion: translations rotate together with their offsets,
    // so a socket and a skin column with a fixed relative transform stay
    // together without guessing a rest pivot. Preserve authored scale.
    internal static Matrix4x4 MixAtlas(in Matrix4x4 a,in Matrix4x4 b,float t){
        if(t<=0||a==b)return a;
        if(t>=1)return b;
        // Vanishing atlas columns (e.g. an emitter scaled to 1e-5) have no
        // reliable rotation. Mixing their rotations can tear a shrinking mesh.
        if(!Matrix4x4.Decompose(a,out var sa,out var qa,out var pa)||
           !Matrix4x4.Decompose(b,out var sb,out var qb,out var pb)||
           Vector3.Min(sa,sb) is {X:<.0001f} or {Y:<.0001f} or {Z:<.0001f})
            return Matrix4x4.Lerp(a,b,t);
        // Ease back to the packed affine path as the scales diverge.
        // Keep subframe rounding (<1%) from affecting the rigid blend.
        var ratio=Vector3.Min(sa,sb)/Vector3.Max(sa,sb);
        float rigid=Math.Clamp((Math.Min(ratio.X,Math.Min(ratio.Y,ratio.Z))-.9f)/.09f,0,1);
        if(rigid==0)return Matrix4x4.Lerp(a,b,t);
        qa=Quaternion.Normalize(qa);
        qb=Quaternion.Normalize(qb);
        if(Quaternion.Dot(qa,qb)<0)qb=-qb;
        var left=qa*(1-t);
        var right=qb*t;
        var q=left+right;
        // The factors 1/2 and 2 in dual-quaternion encoding/decoding cancel.
        var d=(new Quaternion(pa,0)*left+new Quaternion(pb,0)*right)*Quaternion.Conjugate(q);
        var result=Matrix4x4.CreateScale(Vector3.Lerp(sa,sb,t))*Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
        result.Translation=new Vector3(d.X,d.Y,d.Z)/q.LengthSquared();
        if(!FxMath.Safe(result)||result.Translation.LengthSquared()>40000)return Matrix4x4.Lerp(a,b,t);
        return rigid>=1?result:Matrix4x4.Lerp(Matrix4x4.Lerp(a,b,t),result,rigid);
    }
}
