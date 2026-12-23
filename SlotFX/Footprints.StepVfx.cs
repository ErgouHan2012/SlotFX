using SlotFX.Core;
using SlotFX.Wardrobe;

namespace SlotFX.Footprints;

// Compile once per selected work. A footprint never looks up a character's
// current collection, weapon or skeleton after the instant of contact.
internal sealed class StepVfx
{
    private readonly BoneProgram left,right;
    private readonly int lifetime;
    internal Rig[] Rigs {get;}
    internal long Bytes {get;}
    private StepVfx(BoneProgram left,BoneProgram right,int lifetime){
        this.left=left;this.right=right;this.lifetime=lifetime;
        bool shared=ReferenceEquals(left,right);
        Rigs=shared?[left.Rig]:[left.Rig,right.Rig];
        Bytes=left.Bytes+(shared?0:right.Bytes);
    }

    // The caller verified the SFP1 root hashes. Only accept hash-addressed
    // custom textures in that snapshot or original game files via vanilla.
    // Never mix a native left foot with a partial decode of the right foot.
    internal static StepVfx? TryBuild(StepWork work,IReadOnlyDictionary<string,byte[]> verified,
        Func<string,byte[]?>? vanilla,CancellationToken token){
        token.ThrowIfCancellationRequested();
        if(work.Effect is not {} pair)return null;
        try{
            if(!verified.TryGetValue(pair.Left.Path,out var a)||!verified.TryGetValue(pair.Right.Path,out var b)||
                pair.Left.LifeMs!=pair.Right.LifeMs||pair.Left.LifeMs is <FootprintFormat.MinMs or >FootprintFormat.MaxMs)
                return null;
            var images=new Dictionary<string,RawPixels>(StringComparer.Ordinal);
            long decoded=0;
            RawPixels Image(string path){
                token.ThrowIfCancellationRequested();
                if(images.TryGetValue(path,out var prior))return prior;
                if(images.Count>=32)throw new InvalidDataException("脚印贴图过多");
                byte[]? data;
                if(path.StartsWith("vfx/texture/sfp1/",StringComparison.Ordinal)){
                    if(!FootAssets.IsTexture(path)||!verified.TryGetValue(path,out data)||
                        data.Length>FootprintFormat.MaxTexture||FootprintFormat.Texture(data)!=path)
                        throw new InvalidDataException("缺少脚印光效原始贴图");
                }else data=vanilla?.Invoke(path);
                if(data==null)throw new InvalidDataException("缺少游戏原始贴图");
                FootprintFormat.CheckTexture(data,false);
                int w=BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8));
                int h=BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10));
                uint format=BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
                if((decoded+=4L*w*h)>48L<<20||w>1024||h>1024||
                    format is not (0x1450 or 0x1451 or 0x3420 or 0x3430 or 0x3431 or 0x6432))
                    throw new InvalidDataException("独立脚印贴图格式或尺寸超限");
                using var stream=new MemoryStream(data,false);
                var pixels=EquipmentTextures.Decode(stream);
                if(pixels.Width!=w||pixels.Height!=h||pixels.Bgra.Length!=w*h*4)
                    throw new InvalidDataException("脚印光效贴图解码失败");
                images.Add(path,pixels);
                return pixels;
            }
            var l=Avfx.ReadFoot(a,pair.Left.LifeMs,Image,token);
            var r=a.AsSpan().SequenceEqual(b)?l:Avfx.ReadFoot(b,pair.Right.LifeMs,Image,token);
            token.ThrowIfCancellationRequested();
            var result=new StepVfx(l,r,pair.Left.LifeMs);
            return result.Bytes<=FootprintFormat.MaxWork?result:null;
        }catch(Exception e) when(e is not (OperationCanceledException or OutOfMemoryException)){
            // Full native playback is still available for valid AVFX outside
            // the flat world-space subset. Never render just a few emitters.
            return null;
        }
    }
    internal StepVfxInstance Start(bool right,FootPlacement placement)=>new(right?this.right:left,placement,lifetime);
}

internal sealed class StepVfxInstance : IEffect
{
    private readonly BoneEffect effect;
    private readonly Matrix4x4 world;
    private readonly int lifeMs;
    internal StepVfxInstance(BoneProgram program,FootPlacement placement,int lifeMs){
        this.lifeMs=lifeMs;
        // Rest pose faces +Z and the actor's anatomical right is -X.
        var x=-placement.Right;var y=placement.Normal;var z=placement.Forward;var r=placement.Center;
        world=new(x.X,x.Y,x.Z,0,y.X,y.Y,y.Z,0,z.X,z.Y,z.Z,0,r.X,r.Y,r.Z,1);
        if(!FxMath.Safe(world)||MathF.Abs(x.LengthSquared()-1)>.001f||MathF.Abs(y.LengthSquared()-1)>.001f||
            MathF.Abs(z.LengthSquared()-1)>.001f||Vector3.DistanceSquared(Vector3.Cross(x,y),z)>.000001f)
            throw new InvalidDataException("脚印落点或朝向无效");
        effect=new(program,0);
    }
    public bool Alive=>effect.Alive;
    public void Position(Vector3 _){ } // Fixed world transform captured above.
    internal void Collect(double ageMs,List<MeshFrame> frames){
        if(!Alive||!double.IsFinite(ageMs)||ageMs<0||ageMs+1e-6>=lifeMs)return;
        effect.Evaluate(ageMs*.03,world);
        if(effect.DrawCount!=0)frames.Add(effect.Frame);
    }
    public void Dispose()=>effect.Dispose();
}
