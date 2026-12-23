namespace SlotFX.Core;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct JointSet
{
    internal ushort X, Y, Z, W;
    internal readonly int Maximum => Math.Max(Math.Max(X, Y), Math.Max(Z, W));
    internal readonly int At(int i) => i switch { 0 => X, 1 => Y, 2 => Z, _ => W };
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct Vertex
{
    internal Vector3 Position, Normal;
    internal Vector2 UV;
    internal Vector4 Color;
    internal JointSet Joints, ExtraJoints;
    internal Vector4 Weights, ExtraWeights;
    internal Vector2 ScrollUV;
    // The game MDL tangent basis is stored as four UNORM bytes. This is
    // GPU memory only. The portable SlotFX vertex format is independent.
    internal uint PackedBitangent;
    internal const int Stride=108;
}

internal enum AlphaMode { Opaque, Mask, Blend }
// The second UV set is animated in seconds, independently of the looping pose.
internal sealed record ScrollMap(int Image,Vector2 Scale,Vector2 Speed)
{
    internal bool Valid => Image>=0 && float.IsFinite(Scale.X+Scale.Y+Speed.X+Speed.Y) &&
        MathF.Max(MathF.Max(MathF.Abs(Scale.X),MathF.Abs(Scale.Y)),MathF.Max(MathF.Abs(Speed.X),MathF.Abs(Speed.Y)))<=128;
    // Bound the offset before converting from the (unwrapped) double clock to float.
    internal Vector4 Sample(double seconds)=>new(Scale,(float)(seconds*Speed.X%1d),(float)(seconds*Speed.Y%1d));
}
// Shares the author slot with RimLight. Width is full UV coverage in percent.
// The high bit distinguishes a sweep from a rim whose tag alone was changed.
internal readonly record struct UvSweep(byte R,byte G,byte B,byte Strength,byte Direction,byte Width,byte Period)
{
    internal const byte Tag=0xB2, WidthFlag=0x80;
    internal bool Valid=>Strength is >=1 and <=200&&Direction<180&&Width is >=2 and <=100&&Period is >=5 and <=200;
    internal static UvSweep Read(ReadOnlySpan<byte> record){
        if(record.Length!=RimLight.Size||record[0]!=Tag||(record[6]&WidthFlag)==0)return default;
        var s=new UvSweep(record[1],record[2],record[3],record[4],record[5],(byte)(record[6]&0x7F),record[7]);
        return s.Valid?s:default;
    }
    internal static UvSweep FromAtlas(byte[] data,int first){
        if((uint)first>=RimLight.Slots)return default;
        int offset=RigAtlas.Start+(RigAtlas.Rows-1)*PenFormat.SkinWidth*4+RimLight.Offset+first*RimLight.Size;
        return offset+RimLight.Size<=data.Length?Read(data.AsSpan(offset,RimLight.Size)):default;
    }
    internal (Vector4 Color,Vector4 Motion) Parameters(double seconds){
        if(!Valid)return default;
        // Use the same sRGB conversion and steady linear gain as a non-pulsing rim.
        var color=new RimLight(R,G,B,Strength,10,0,Period).Parameters(0);
        color.W=Width*.005f;
        double length=Period/10d;
        double phase=double.IsFinite(seconds)?seconds%length/length:0;
        var (sin,cos)=double.SinCosPi(Direction/90d);
        return (color,new((float)cos,(float)sin,(float)(phase<0?phase+1:phase),0));
    }
    // Test the baked, indexed coordinates. Missing UVs decode to zero. Never
    // treat an unused vertex or a collinear strip as a valid material mapping.
    internal static bool HasUv(Rig rig,int start,int end){
        for(int i=start;i<end;i++){
            var g=rig.Geometry[rig.Parts[i].Geometry];
            var t=g.Triangles;var v=g.Vertices;
            for(int j=0;j+2<t.Length;j+=3){
                var a=v[t[j]].UV;
                var b=v[t[j+1]].UV-a;var c=v[t[j+2]].UV-a;
                if(MathF.Abs(b.X*c.Y-b.Y*c.X)>1e-12f)return true;
            }
        }
        return false;
    }
}
internal sealed record Surface(Vector4 Tint, Vector3 Light, int Image, AlphaMode Alpha, float Cutoff, bool DoubleSided, bool Unlit, ScrollMap? Scroll=null)
{
    internal RimLight Rim {get;init;}
    internal UvSweep Sweep {get;init;}
    internal Finish Finish {get;init;}
    internal GearSurface? Gear {get;init;}
    internal bool FloorDecal {get;init;}
    internal FinishMaps Maps {get;init;}
    internal static readonly Surface Plain = new(Vector4.One, Vector3.Zero, -1, AlphaMode.Opaque, .5f, false, false);
}

internal sealed record Geometry(Vertex[] Vertices, uint[] Triangles, Surface Surface, int MaxJoint, bool HasWeights);
internal sealed record Skin(int[] Joints, Matrix4x4[] InverseBind);
internal sealed record Node(string Name, int Parent, Vector3 Scale, Quaternion Rotation, Vector3 Translation, Matrix4x4? StaticMatrix);
internal sealed record DrawPart(int Node, int Skin, int Geometry);
internal enum Property { Translate, Rotate, Scale }
internal enum Blend { Linear, Step, Cubic }

internal sealed record Curve(int Node, Property Target, Blend Blend, float[] Times, Vector4[] Values)
{
    // Times are in seconds. glTF rotation keys use xyzw and Hermite derivatives are per second.
    internal Vector4 Sample(float time)
    {
        int last = Times.Length - 1;
        int offset = Blend == Blend.Cubic ? 1 : 0;
        int step = 1 + offset * 2;
        if (time <= Times[0]) return Values[offset];
        if (time >= Times[last]) return Values[last * step + offset];
        int index = Array.BinarySearch(Times, time);
        if (index >= 0) return Values[index * step + offset];
        int b = ~index, a = b - 1;
        var left = Values[a * step + offset];
        if (Blend == Blend.Step) return left;
        var right = Values[b * step + offset];
        float dt = Times[b] - Times[a], x = (time - Times[a]) / dt;
        if (Blend == Blend.Cubic)
        {
            float x2 = x * x, x3 = x2 * x;
            var v = left * (2 * x3 - 3 * x2 + 1) + right * (3 * x2 - 2 * x3)
                  + Values[3 * a + 2] * (dt * (x3 - 2 * x2 + x)) + Values[3 * b] * (dt * (x3 - x2));
            return Target != Property.Rotate ? v : v.LengthSquared() > 1e-12f ? Vector4.Normalize(v) : left;
        }
        if (Target != Property.Rotate) return Vector4.Lerp(left, right, x);
        var q = Quaternion.Slerp(new Quaternion(left.X,left.Y,left.Z,left.W), new Quaternion(right.X,right.Y,right.Z,right.W),x);
        return new Vector4(q.X,q.Y,q.Z,q.W);
    }
}

internal sealed record Clip(string Name, float Duration, Curve[] Curves)
{
    internal BoneFrames? Frames {get;init;}
}
internal readonly record struct RawPixels(int Width,int Height,ReadOnlyMemory<byte> Bgra,ReadOnlyMemory<byte> Mips=default)
{
    // Packed pyramids include the first level. Bgra is a view into that storage.
    internal BlockPyramid? Blocks {get;init;}
    internal int StoredBytes=>(Mips.IsEmpty?Bgra.Length:Mips.Length)+(Blocks?.Data.Length??0);
    internal int UploadBytes=>Blocks?.Data.Length??(Mips.IsEmpty?Bgra.Length:Mips.Length);
    internal int DisplayWidth=>Blocks?.Width??Width;
    internal int DisplayHeight=>Blocks?.Height??Height;
}
internal sealed class BoneFrames(int fps,int stride,Matrix4x4[] matrices)
{
    internal long Bytes=>matrices.LongLength*64;
    internal void Sample(float seconds,Span<Matrix4x4> dst)
    {
        float at=Math.Clamp(seconds*fps,0,matrices.Length/stride-1);
        int i=(int)at, j=Math.Min(i+1,matrices.Length/stride-1);
        float alpha=at-i;
        if(alpha<1e-5f){matrices.AsSpan(i*stride,stride).CopyTo(dst);return;}
        for(int k=0;k<stride;k++)dst[k]=Matrix4x4.Lerp(matrices[i*stride+k],matrices[j*stride+k],alpha);
    }
}
internal sealed record Rig(Node[] Nodes, int[] Order, Skin[] Skins, Geometry[] Geometry,
    DrawPart[] Parts, Clip[] Clips, byte[][] Images)
{
    internal const int MaxJoints = 512;
    internal RawPixels[]? Pixels {get;init;}
    internal string[] FinishNotes {get;init;}=[];
    // In-memory provenance only. Unpacked GLBs, equipment and particle rigs have none.
    internal string? PenFingerprint {get;init;}
    // Immutable author data. Playback cursors belong to individual instances.
    internal EmoteSet? Emotes {get;init;}
    // The atlas addresses each run by its first draw. A repeated material
    // separated by another draw has a distinct start even with shared pixels.
    internal bool StartsMaterial(int i)=>i==0||Geometry[Parts[i].Geometry].Surface!=Geometry[Parts[i-1].Geometry].Surface;
    internal int ScrollMaterials=>Enumerable.Range(0,Parts.Length).Count(i=>
        Geometry[Parts[i].Geometry].Surface.Scroll!=null&&StartsMaterial(i));
    internal int SweepMaterials {
        get {
            int total=0;
            for(int i=0;i<Parts.Length;i++)
                if(Geometry[Parts[i].Geometry].Surface.Sweep.Valid&&StartsMaterial(i))total++;
            return total;
        }
    }
    internal int RimMaterials {
        get {
            int total=0;
            for(int i=0;i<Parts.Length;i++)
                if(Geometry[Parts[i].Geometry].Surface.Rim.Valid&&StartsMaterial(i))total++;
            return total;
        }
    }
    internal int FinishMaterials {
        get {
            int total=0;
            for(int i=0;i<Parts.Length;i++)
                if(Geometry[Parts[i].Geometry].Surface.Finish.Valid&&StartsMaterial(i))total++;
            return total;
        }
    }
    internal bool HasBlending {get;} = Geometry.Any(g=>g.Surface.Alpha==AlphaMode.Blend);
    internal int TriangleCount {get;} = Parts.Sum(p => Geometry[p.Geometry].Triangles.Length / 3);
    internal Clip? FindClip(string? name)
    {
        if (string.IsNullOrEmpty(name)) return Clips.FirstOrDefault();
        return Clips.FirstOrDefault(c => c.Name == name) ?? throw new InvalidDataException($"找不到动画 {name}");
    }
    internal int RequireBone(string name)
    {
        int i = Array.FindIndex(Nodes, b => b.Name == name);
        if (i < 0 || Array.FindIndex(Nodes, i + 1, b => b.Name == name) >= 0)
            throw new InvalidDataException($"挂点 {name} 缺失或重名");
        return i;
    }
}

// A pose belongs to a single equipment instance. It never references the actor's writable skeleton.
internal sealed partial class Pose
{
    private readonly Rig rig;
    private readonly Vector3[] translations, scales;
    private readonly Quaternion[] rotations;
    internal Matrix4x4[] Global { get; }
    internal Matrix4x4[][] Palettes { get; }
    internal bool Valid { get; private set; }
    internal Pose(Rig rig)
    {
        this.rig = rig;
        Global = new Matrix4x4[rig.Nodes.Length];
        translations = new Vector3[rig.Nodes.Length];
        scales = new Vector3[rig.Nodes.Length];
        rotations = new Quaternion[rig.Nodes.Length];
        Palettes = rig.Skins.Select(s => new Matrix4x4[s.Joints.Length]).ToArray();
    }

    internal void Evaluate(Clip? clip, float seconds)
    {
        Valid = false;
        if(clip?.Frames is { } frames){
            frames.Sample(seconds,Global);
            Global.AsSpan(0,Palettes[0].Length).CopyTo(Palettes[0]);
            Valid=true;
            return;
        }
        for (int i = 0; i < rig.Nodes.Length; i++)
        {
            var node = rig.Nodes[i];
            translations[i] = node.Translation;
            scales[i] = node.Scale;
            rotations[i] = node.Rotation;
        }
        if (clip != null)
        {
            foreach (var c in clip.Curves)
            {
                var v = c.Sample(seconds);
                switch (c.Target)
                {
                    case Property.Translate: translations[c.Node] = new Vector3(v.X, v.Y, v.Z); break;
                    case Property.Rotate: rotations[c.Node] = Quaternion.Normalize(new Quaternion(v.X, v.Y, v.Z, v.W)); break;
                    case Property.Scale: scales[c.Node] = new Vector3(v.X, v.Y, v.Z); break;
                }
            }
        }
        foreach (int i in rig.Order)
        {
            Node node = rig.Nodes[i];
            var m = node.StaticMatrix ?? (Matrix4x4.CreateScale(scales[i]) *
                 Matrix4x4.CreateFromQuaternion(rotations[i]) * Matrix4x4.CreateTranslation(translations[i]));
            if (node.Parent >= 0) m *= Global[node.Parent];
            if (!FxMath.Safe(m)) return;
            Global[i] = m;
        }
        for (int i = 0; i < rig.Skins.Length; i++)
        {
            Skin skin = rig.Skins[i];
            var palette = Palettes[i];
            for (int k = 0; k < skin.Joints.Length; k++)
            {
                var m = skin.InverseBind[k] * Global[skin.Joints[k]];
                if (!FxMath.Safe(m)) return;
                palette[k] = m;
            }
        }
        Valid = true;
    }

}

internal static class FxMath
{
    internal static bool Safe(Matrix4x4 m)
    {
        var span = MemoryMarshal.Cast<Matrix4x4, float>(MemoryMarshal.CreateReadOnlySpan(ref m, 1));
        foreach (float v in span) if (!float.IsFinite(v) || MathF.Abs(v) > 100000f) return false;
        return true;
    }

    internal static bool TryTrs(Vector3 scale, Quaternion rotation, Vector3 position, out Matrix4x4 m)
    {
        m = default;
        if (rotation.LengthSquared() is < .5f or > 1.5f || scale.X is <= 0 or > 50 ||
            scale.Y is <= 0 or > 50 || scale.Z is <= 0 or > 50) return false;
        m = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation))
          * Matrix4x4.CreateTranslation(position);
        return Safe(m);
    }
}
