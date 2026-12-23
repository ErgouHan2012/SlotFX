using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class BodyPose
{
    internal bool SocketParent(int index,string name)=>sampleReady&&!owner.IsPose&&names.TryGetValue(name,out int bone)&&
        index==bone&&(uint)index<(uint)count&&valid[index];
}

internal sealed partial class SocketMotion
{
    internal sealed class Player
    {
        private readonly Strand[] strands;
        private BodyPose? previousActor;
        private int generation;
        private Vector3 root;
        internal int Active {get;private set;}
        internal Player(SocketMotion motion)=>strands=motion.chains.Select(c=>new Strand(c)).ToArray();
        internal void Reset(){
            foreach(var strand in strands)strand.Reset();
            previousActor=null;Active=0;
        }
        // Called only on the pose sampling thread. Every fresh skin palette
        // still starts with Garment's current body and any live partial poses.
        internal void Apply(BodyPose actor,int[] lookup,Matrix4x4[] palette,double? seconds){
            if(seconds is not {} now||!double.IsFinite(now)||lookup.Length!=palette.Length){Reset();return;}
            var position=actor.World.Translation;
            if(previousActor!=actor||generation!=actor.Generation||Vector3.DistanceSquared(position,root)>4)Reset();
            previousActor=actor;generation=actor.Generation;root=position;
            Active=0;
            foreach(var strand in strands){
                if(strand.Sample(actor,lookup,palette,now))Active++;
                else strand.Reset();
            }
        }
    }

    private sealed class Snapshot(int count)
    {
        internal double Stamp,Carry;
        internal bool Ready;
        internal readonly Vector3[] Reference=new Vector3[count+1],Axes=new Vector3[count];
        internal readonly Vector3[] Position=new Vector3[count+1],Velocity=new Vector3[count+1];
    }
    private sealed class Strand(Chain chain)
    {
        private Snapshot prior=new(chain.Links.Length),pending=new(chain.Links.Length);
        internal void Reset()=>pending.Ready=prior.Ready=false;
        private static Vector3 Limit(Vector3 v,float max)=>v.LengthSquared()>max*max?Vector3.Normalize(v)*max:v;
        private static Vector3 Unit(Vector3 v,Vector3 fallback)=>v.LengthSquared()>1e-12f?Vector3.Normalize(v):fallback;
        private static Vector3 Tangent(Vector3 normal)=>Vector3.Cross(normal,MathF.Abs(normal.X)>.7f?Vector3.UnitY:Vector3.UnitX);
        private static Quaternion Align(Vector3 from,Vector3 to){
            var middle=from+to;
            if(middle.LengthSquared()<1e-12f)return new(Vector3.Normalize(Tangent(from)),0);
            middle=Vector3.Normalize(middle);
            return Quaternion.Normalize(new(Vector3.Cross(from,middle),Vector3.Dot(from,middle)));
        }
        private static Vector3 Constrain(Vector3 ray,Vector3 reference,Vector3 axis,float angle){
            float dot=Vector3.Dot(ray,axis);
            float max=MathF.Cos(angle);
            if(dot>=max)return ray;
            var side=ray-dot*axis;
            if(side.LengthSquared()<1e-12f)side=reference-Vector3.Dot(reference,axis)*axis;
            if(side.LengthSquared()<1e-12f)side=Tangent(axis);
            return Vector3.Normalize(axis*max+Vector3.Normalize(side)*MathF.Sin(angle));
        }
        internal bool Sample(BodyPose actor,int[] lookup,Matrix4x4[] palette,double now){
            var links=chain.Links;
            int n=links.Length,first=links[0].Index;
            if((uint)first>=(uint)lookup.Length||!actor.SocketParent(lookup[first],chain.Anchor))return false;
            var skin=palette[first];
            if(!FxMath.Safe(skin))return false;
            // A live branch, a different parent or per-joint PBD takes
            // precedence. Never move just part of a connected chain.
            foreach(var link in links)
                if((uint)link.Index>=(uint)lookup.Length||lookup[link.Index]!=lookup[first]||skin!=palette[link.Index])return false;
            // Collect and late submission can sample the same logical instant.
            // Recompute from the previous committed sample. Only the final
            // pose at that stamp becomes input to the following frame.
            if(pending.Ready){
                if(now<pending.Stamp)Reset();
                else if(now>pending.Stamp)(prior,pending)=(pending,prior);
            }
            var target=pending.Reference;
            var axes=pending.Axes;
            for(int i=0;i<n;i++){
                target[i]=Vector3.Transform(links[i].Position,skin);
                axes[i]=Vector3.TransformNormal(links[i].Axis,skin);
                if(!(axes[i].LengthSquared() is >1e-10f and <1000))return false;
            }
            target[n]=Vector3.Transform(chain.End,skin);
            for(int i=0;i<n;i++)if(!(Vector3.DistanceSquared(target[i],target[i+1]) is >1e-7f and <16))return false;
            pending.Stamp=now;pending.Ready=true;
            double gap=now-prior.Stamp;
            if(!prior.Ready||gap<=0||gap>.15||Vector3.DistanceSquared(target[0],prior.Reference[0])>.49f){
                target.CopyTo(pending.Position.AsSpan());
                Array.Clear(pending.Velocity);pending.Carry=0;
                return true;
            }
            return Integrate(palette,skin,gap);
        }
        private bool Integrate(Matrix4x4[] palette,Matrix4x4 skin,double gap){
            const double step=1.0/120;
            var links=chain.Links;
            int n=links.Length;
            var target=pending.Reference;
            var position=pending.Position;var velocity=pending.Velocity;
            prior.Position.CopyTo(position.AsSpan());
            prior.Velocity.CopyTo(velocity.AsSpan());
            double elapsed=prior.Carry+gap;
            int ticks=(int)Math.Floor((elapsed+1e-9)/step);
            double remainder=Math.Max(0,elapsed-ticks*step);
            pending.Carry=remainder;
            int total=ticks+(remainder>1e-9||ticks==0?1:0);
            Span<Matrix4x4> solved=stackalloc Matrix4x4[n];
            // Integrate only complete 120 Hz steps. A partial projection keeps
            // the visible pin current and is discarded before the next step.
            for(int k=1;k<=total;k++){
                bool advance=k<=ticks,display=k==total;
                float dt=(float)(advance?step:remainder);
                float retain=MathF.Pow(1-chain.Damping,dt*60);
                float t=display?1:Math.Clamp((float)((k*step-prior.Carry)/gap),0,1);
                var pin=Vector3.Lerp(prior.Reference[0],target[0],t);
                Quaternion parent=Quaternion.Identity;
                for(int i=0;i<n;i++){
                    var link=links[i];
                    Vector3 segment=Vector3.Lerp(prior.Reference[i+1]-prior.Reference[i],target[i+1]-target[i],t);
                    float length=segment.Length();
                    Vector3 cone=Vector3.Lerp(prior.Axes[i],pending.Axes[i],t);
                    if(!(length is >.0001f and <=4)||!(cone.LengthSquared()>1e-12f))return false;
                    var axis=Vector3.Normalize(Vector3.Transform(cone,parent));
                    var reference=Vector3.Transform(segment/length,parent);
                    var v=Limit(retain*velocity[i+1]+chain.Gravity*link.Scale*dt,chain.Speed);
                    var direction=Constrain(Unit(position[i+1]+v*dt-pin,reference),reference,axis,link.Angle);
                    var next=pin+length*direction;
                    if(!float.IsFinite(next.LengthSquared()))return false;
                    if(advance){
                        velocity[i+1]=Limit((next-position[i+1])/dt,chain.Speed);
                        position[i+1]=next;
                    }
                    parent=Quaternion.Normalize(Quaternion.Concatenate(parent,Align(reference,direction)));
                    if(display){
                        var movement=Matrix4x4.CreateTranslation(-target[i])*Matrix4x4.CreateFromQuaternion(parent)*Matrix4x4.CreateTranslation(pin);
                        var m=skin*movement;
                        var tip=i+1==n?chain.End:links[i+1].Position;
                        if(!FxMath.Safe(m)||!(Vector3.DistanceSquared(Vector3.Transform(tip,m),next)<1e-8f))return false;
                        solved[i]=m;
                    }
                    pin=next;
                }
            }
            // Commit all links atomically after every final transform passed.
            for(int i=0;i<n;i++)palette[links[i].Index]=solved[i];
            return true;
        }
    }
}
