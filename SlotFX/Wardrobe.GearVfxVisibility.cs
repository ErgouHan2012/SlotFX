using SlotFX.Core;

namespace SlotFX.Wardrobe;

// Admission for equipment that intentionally has no MDL geometry. A parsed
// emitter alone is insufficient: at least one original target must have a
// usable socket, non-degenerate faces, visible pixels and a non-zero phase.
// This is evaluated on the outfit worker, never per actor frame.
internal static class GearVfxVisibility
{
    private static Vector3 Position(in Vertex vertex,bool morph,float value){
        if(!morph)return vertex.Position;
        float f=Math.Clamp(value,0,3);
        if(f<1)return Vector3.Lerp(vertex.Position,vertex.Normal,f);
        var c=new Vector3(vertex.Weights.X,vertex.Weights.Y,vertex.Weights.Z);
        if(f<2)return Vector3.Lerp(vertex.Normal,c,f-1);
        var d=new Vector3(vertex.ExtraWeights.X,vertex.ExtraWeights.Y,vertex.ExtraWeights.Z);
        return Vector3.Lerp(c,d,f-2);
    }
    internal static bool Check(GearVfx work,CancellationToken token){
        if(work.Rig.Pixels is not {} maps||maps.Length==0)return false;
        var images=new Dictionary<int,Vector4>();
        Vector4 Image(int i){
            if(images.TryGetValue(i,out var known))return known;
            var data=maps[i].Bgra.Span;
            Vector4 upper=default;
            for(int at=0;at<data.Length;at+=4){
                if((at&65535)==0)token.ThrowIfCancellationRequested();
                if(data[at+3]==0)continue;
                upper=Vector4.Max(upper,new(data[at+2],data[at+1],data[at],data[at+3]));
                if(upper==new Vector4(255))break;
            }
            return images[i]=upper/255;
        }
        // This is an upper bound on the shader's output. An opaque black
        // texture or a missing color channel cannot light an additive draw.
        Vector4 Material(FxDraw draw){
            var m=draw.Material;
            var color=Image(m.Base);
            void Combine(int id,int bit){
                if(id<0)return;
                var next=Image(id);
                if((m.Modes&bit)==0)color*=next;
                else{
                    float a=color.W*next.W;
                    color+=next;color.W=a;
                }
            }
            Combine(m.Second,512);Combine(m.Third,1024);
            return color*draw.Tint;
        }
        static float Peak(Vector4 v)=>Math.Max(v.X,Math.Max(v.Y,v.Z));
        var player=work.CreatePlayer();
        int tested=0;
        int[] offsets=[0,6,15,30,60,120,240];
        var instants=new HashSet<int>();
        foreach(var cue in work.Cues){
            foreach(int offset in offsets){
                token.ThrowIfCancellationRequested();
                int tick=cue.Start+cue.Delay+offset;
                if(!instants.Add(tick))continue;
                if(!player.Sample(Matrix4x4.Identity,static _=>Matrix4x4.Identity,tick/30d,out var frame))continue;
                foreach(var draw in frame.Particles!){
                    var upper=Material(draw);
                    bool emissive=draw.Additive||Peak(draw.Tint)>1;
                    if(upper.W<.0005f||emissive&&Peak(upper)<=0)continue;
                    bool morph=(draw.Material.Modes&GearVfx.MorphMode)!=0;
                    var mesh=work.Rig.Geometry[draw.Geometry];
                    for(int j=0;j<mesh.Triangles.Length;j+=3){
                        if(++tested>GearVfx.MaxTriangles*offsets.Length)return false;
                        if((tested&1023)==0)token.ThrowIfCancellationRequested();
                        ref readonly var a=ref mesh.Vertices[mesh.Triangles[j]];
                        ref readonly var b=ref mesh.Vertices[mesh.Triangles[j+1]];
                        ref readonly var c=ref mesh.Vertices[mesh.Triangles[j+2]];
                        var v=Vector4.Max(a.Color,Vector4.Max(b.Color,c.Color))*upper;
                        float coverage=v.W;
                        if(emissive)coverage*=draw.Additive?Peak(v):Math.Min(1,Peak(v));
                        if(coverage<.0005f)continue;
                        var p=Position(a,morph,draw.Uv3.X);
                        var x=Vector3.TransformNormal(Position(b,morph,draw.Uv3.X)-p,draw.World);
                        var y=Vector3.TransformNormal(Position(c,morph,draw.Uv3.X)-p,draw.World);
                        if(Vector3.Cross(x,y).LengthSquared()>1e-24f)return true;
                    }
                }
            }
        }
        return false;
    }
}

