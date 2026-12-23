using J = System.Text.Json.JsonElement;
using static System.Buffers.Binary.BinaryPrimitives;
namespace SlotFX.Core;

// Closed, bounded subset of glTF 2.0. No resolver, URI, extension code, network or disk access.
internal sealed partial class Glb
{
    private readonly ReadOnlyMemory<byte> binary;
    private readonly J root;
    private readonly J[] views, accessors;
    private int vertices, indices, keyBudget = 2_000_000;
    private int pixelsLeft = 24_000_000;
    internal static Rig Read(byte[] data,bool allowFinish=true,bool motionLibrary=false)
    {
        Must(data.Length is >= 28 and <= 96*1024*1024, "GLB 长度不在允许范围");
        Must(U32(data,0)==0x46546C67 && U32(data,4)==2 && U32(data,8)==data.Length,"需要 glTF 2.0 二进制 GLB");
        int jsonSize=checked((int)U32(data,12));
        Must(U32(data,16)==0x4E4F534A && jsonSize>0 && jsonSize<=8*1024*1024 && jsonSize<=data.Length-28 && jsonSize%4==0,"GLB JSON 段无效");
        int chunk = 20+jsonSize;
        Must(U32(data,chunk+4)==0x004E4942 && U32(data,chunk)==data.Length-chunk-8,"GLB 只能包含 JSON 和内嵌 BIN");
        using var json=JsonDocument.Parse(data.AsMemory(20,jsonSize),new JsonDocumentOptions{MaxDepth=40});
        var reader=new Glb(json.RootElement,data.AsMemory(chunk+8)){allowFinish=allowFinish};
        var rig=reader.Load(motionLibrary);
        return reader.finishNotes.Count==0?rig:rig with{FinishNotes=reader.finishNotes.ToArray()};
    }
    private Glb(J doc,ReadOnlyMemory<byte> bin)
    {
        root=doc;
        Must(root.GetProperty("asset").GetProperty("version").GetString()=="2.0","仅支持 GLB 2.0");
        foreach(var ext in List(root,"extensionsRequired",16)){
            if(ext.GetString()=="KHR_materials_specular"){requiredSpecular=true;continue;}
            Must(ext.GetString()=="KHR_materials_unlit","不支持必需扩展 "+ext.GetString());
        }
        J buf=List(root,"buffers",1).Single();
        int size=Int(buf,"byteLength",-1);
        Must(!Has(buf,"uri") && size>0 && size<=bin.Length && bin.Length-size<=3,"请内嵌所有 GLB 资源");
        binary=bin[..size];
        views=List(root,"bufferViews",20000);
        accessors=List(root,"accessors",20000);
    }

    private static uint U32(byte[] a,int i) => ReadUInt32LittleEndian(a.AsSpan(i,4));
    private static void Must(bool test,string msg) { if (!test) throw new InvalidDataException(msg); }
    private static bool Has(J o,string name)=>o.ValueKind==JsonValueKind.Object && o.TryGetProperty(name,out _);
    private static int Int(J o,string key,int def=0) => o.TryGetProperty(key,out var n)?n.GetInt32():def;
    private static string Text(J o,string key,string def="")=>o.TryGetProperty(key,out var n)?n.GetString()??def:def;
    private static J[] List(J o,string key,int cap)
    {
        if(!o.TryGetProperty(key,out var list)) return [];
        Must(list.ValueKind==JsonValueKind.Array && list.GetArrayLength()<=cap,"GLB 数组无效或过大 "+key);
        return list.EnumerateArray().ToArray();
    }
    private static T Pick<T>(T[] a,int index) =>
        (uint)index < (uint)a.Length?a[index]:throw new InvalidDataException($"GLB 引用越界 {index}");
    private static float Finite(float v)
    {
        Must(float.IsFinite(v) && MathF.Abs(v)<=1e6f,"GLB 含无穷值或异常数值");
        return v;
    }
    private static Vector4 V(J o,string key,Vector4 def,int n)
    {
        if(!o.TryGetProperty(key,out var a))return def;
        Must(a.GetArrayLength()==n,"GLB 向量维数不匹配 "+key);
        for(int i=0;i<n;i++) def[i]=Finite(a[i].GetSingle());
        return def;
    }
    private static Vector3 XYZ(Vector4 v)=>new(v.X,v.Y,v.Z);
    private static Quaternion Unit(Vector4 v)
    {
        Must(v.LengthSquared() is > .1f and < 4,"无效四元数");
        return Quaternion.Normalize(new Quaternion(v.X,v.Y,v.Z,v.W));
    }
    private ReadOnlyMemory<byte> View(int i,out int stride)
    {
        var v=Pick(views,i);
        int start=Int(v,"byteOffset"),length=Int(v,"byteLength",-1);
        stride=Int(v,"byteStride");
        Must(Int(v,"buffer",-1)==0 && start>=0 && length>0 && start<=binary.Length-length &&
             (stride==0||stride is >=4 and <=252 && stride%4==0),"GLB 数据段越界");
        return binary.Slice(start,length);
    }
    private readonly struct Access
    {
        private readonly ReadOnlyMemory<byte> data;
        private readonly int stride,width;
        internal readonly int Count, Components, Type;
        internal readonly bool Normalized;
        internal Access(Glb g,int index, string expected, int? count=null)
        {
            var a=Pick(g.accessors,index);
            Must(!Has(a,"sparse"),"首版不支持 sparse accessor，请在导出时实体化");
            var dataView=g.View(Int(a,"bufferView",-1),out int pitch);
            var kind=Text(a,"type");
            Must(kind==expected || (expected=="COLOR" && kind is "VEC3" or "VEC4"),"GLB 属性格式错误 "+expected);
            Components=kind switch { "SCALAR"=>1,"VEC2"=>2,"VEC3"=>3,"VEC4"=>4,"MAT4"=>16,_=>throw new InvalidDataException(kind)};
            Count=Int(a,"count");
            Type=Int(a,"componentType");
            Normalized=a.TryGetProperty("normalized",out var flag) && flag.GetBoolean();
            width=Type switch{5120 or 5121=>1, 5122 or 5123=>2,5125 or 5126=>4,_=>throw new InvalidDataException("GLB 数值类型错误")};
            int packed=Components*width;
            int offset=Int(a,"byteOffset");
            stride=pitch==0?packed:pitch;
            Must((count==null||Count==count) && Count is >=1 and <=1_000_000 && stride>=packed && stride%width==0 &&
                 offset>=0 && offset%width==0 && (long)offset+(long)(Count-1)*stride+packed<=dataView.Length,"GLB 数据索引范围无效");
            Must(!Normalized || Type is >=5120 and <=5123, "GLB 归一化标志无效");
            data=dataView[offset..];
        }
        internal float F(int i,int k=0)
        {
            var b=data.Span[(i*stride+k*width)..];
            return Type switch{
                5120=>Normalized?Math.Max(-1,(sbyte)b[0]/127f):(sbyte)b[0],
                5121=>Normalized?b[0]/255f:b[0],
                5122=>Normalized?Math.Max(-1,ReadInt16LittleEndian(b)/32767f):ReadInt16LittleEndian(b),
                5123=>Normalized?ReadUInt16LittleEndian(b)/65535f:ReadUInt16LittleEndian(b),
                5125=>ReadUInt32LittleEndian(b),
                _=>Finite(ReadSingleLittleEndian(b))
            };
        }
        internal uint Index(int i) => Type==5125 ? ReadUInt32LittleEndian(data.Span[(i*stride)..]) : (uint)F(i);
        internal Vector3 Vec3(int i)=>new(F(i),F(i,1),F(i,2));
        internal Vector4 Vec4(int i,float w=0)=>new(F(i),F(i,1),F(i,2),Components==4?F(i,3):w);
        internal JointSet Ids(int i)=>new(){X=(ushort)F(i),Y=(ushort)F(i,1),Z=(ushort)F(i,2),W=(ushort)F(i,3)};
        internal Matrix4x4 Matrix(int i)
        {
            Must(Type==5126 && Components==16,"需要浮点矩阵");
            Span<float> f=stackalloc float[16];
            for(int k=0;k<16;k++)f[k]=F(i,k);
            return MemoryMarshal.Read<Matrix4x4>(MemoryMarshal.AsBytes(f));
        }
    }
    private byte[] ReadImage(J item)
    {
        Must(!Has(item,"uri"),"请内嵌贴图");
        var b=View(Int(item,"bufferView",-1),out _).Span;
        Must(b.Length is >=24 and <=16*1024*1024, "贴图文件过大或损坏");
        int w=0,h=0;
        if(Text(item,"mimeType")=="image/png" && ReadUInt64BigEndian(b)==0x89504E470D0A1A0A && ReadUInt32BigEndian(b[12..])==0x49484452) {
            w=ReadInt32BigEndian(b[16..]);h=ReadInt32BigEndian(b[20..]);
        } else if(Text(item,"mimeType")=="image/jpeg" && b[0]==255 && b[1]==216){
            int p=2;
            while(p+9<=b.Length && b[p++]==255){
                while(p+9<=b.Length && b[p]==255)p++;
                byte code=b[p++]; int len=ReadUInt16BigEndian(b[p..]);
                if(len<2 || len>b.Length-p)break;
                if(code is 192 or 193 or 194 && len>=8){h=ReadUInt16BigEndian(b[(p+3)..]);w=ReadUInt16BigEndian(b[(p+5)..]);break;}
                p+=len;
            }
        }
        Must(w is >0 and <=4096 && h is >0 and <=4096 && (pixelsLeft-=w*h)>=0,"GLB 贴图格式或像素数超出范围");
        return b.ToArray();
    }
    private Surface ReadSurface(J m, int[] textureSlots)
    {
        var color=Vector4.One;
        int tex=-1;
        if(m.TryGetProperty("pbrMetallicRoughness",out var pbr)){
            color=V(pbr,"baseColorFactor",color,4);
            if(pbr.TryGetProperty("baseColorTexture",out var binding)){
                Must(Int(binding,"texCoord")==0 && !Has(binding,"extensions"),"请使用第一套 UV 并烘焙贴图变换");
                tex=Pick(textureSlots,Int(binding,"index",-1));
            }
        }
        var glow=XYZ(V(m,"emissiveFactor",Vector4.Zero,3));
        ScrollMap? scroll=null;
        if(m.TryGetProperty("extras",out var extras)&&Has(extras,"slotfxScroll")){
            var spec=extras.GetProperty("slotfxScroll");
            Must(tex>=0&&Has(m,"emissiveTexture")&&Has(spec,"scale")&&Has(spec,"speed")&&Has(spec,"emission"),"滚动材质缺少贴图或采样参数");
            var map=m.GetProperty("emissiveTexture");
            Must(Int(map,"texCoord")==1&&!Has(map,"extensions"),"滚动贴图需要第二套 UV");
            var scale=V(spec,"scale",default,2);var speed=V(spec,"speed",default,2);
            glow=XYZ(V(spec,"emission",default,3));
            scroll=new(Pick(textureSlots,Int(map,"index",-1)),new(scale.X,scale.Y),new(speed.X,speed.Y));
            Must(scroll.Valid&&glow.X>=0&&glow.Y>=0&&glow.Z>=0&&glow.LengthSquared()<=25,"滚动材质参数异常");
        }
        bool unlit=m.TryGetProperty("extensions",out var extensions) && Has(extensions,"KHR_materials_unlit");
        var alpha=Text(m,"alphaMode","OPAQUE") switch {
            "OPAQUE"=>AlphaMode.Opaque, "MASK"=>AlphaMode.Mask, "BLEND"=>AlphaMode.Blend,_=>throw new InvalidDataException("未知透明模式")};
        var finish=ReadFinish(m,pbr,extensions,textureSlots,unlit,out var maps);
        return new Surface(color,glow,tex,alpha,m.TryGetProperty("alphaCutoff",out var cut)?Finite(cut.GetSingle()):.5f,
            m.TryGetProperty("doubleSided",out var ds)&&ds.GetBoolean(),unlit,scroll){Finish=finish,Maps=maps};
    }
    private Geometry ReadGeometry(J p,Surface[] materials)
    {
        Must(Int(p,"mode",4)==4 && !Has(p,"targets") && !Has(p,"extensions"),"仅支持未压缩的三角网格，暂不支持形态键");
        var a=p.GetProperty("attributes");
        var pos=new Access(this,Int(a,"POSITION",-1),"VEC3");
        Must(pos.Type==5126 && (vertices+=pos.Count)<=300000,"顶点超出预算或格式不符");
        Access? Attr(string name,string kind)=>Has(a,name)?new Access(this,Int(a,name),kind,pos.Count):null;
        var mat=Has(p,"material")?Pick(materials,Int(p,"material")):Surface.Plain;
        var second=mat.Scroll==null?null:Attr("TEXCOORD_1","VEC2");
        Must(mat.Scroll==null||second!=null,"滚动材质缺少第二套 UV");
        var normal=Attr("NORMAL","VEC3");var uv=Attr("TEXCOORD_0","VEC2");var color=Attr("COLOR_0","COLOR");
        var j0=Attr("JOINTS_0","VEC4");var w0=Attr("WEIGHTS_0","VEC4");
        var j1=Attr("JOINTS_1","VEC4");var w1=Attr("WEIGHTS_1","VEC4");
        Must(!Has(a,"JOINTS_2")&&!Has(a,"WEIGHTS_2") && j0.HasValue==w0.HasValue && j1.HasValue==w1.HasValue && (!j1.HasValue||j0.HasValue),"每顶点可有 1 至 8 个成对骨骼权重");
        foreach(var j in new[]{j0,j1})if(j is Access ji) Must(ji.Type is 5121 or 5123 && !ji.Normalized,"无效骨骼索引");
        foreach(var w in new[]{w0,w1})if(w is Access wt) Must(wt.Type==5126 || wt.Type is 5121 or 5123 && wt.Normalized,"无效蒙皮权重");
        var verts=new Vertex[pos.Count];
        int maxJoint=0;
        for(int i=0;i<verts.Length;i++){
            ref var v=ref verts[i];
            v.Position=pos.Vec3(i);
            v.Normal=normal?.Vec3(i)??Vector3.Zero;
            if(second is Access uv2){
                v.ScrollUV=new(uv2.F(i),uv2.F(i,1));
                Must(v.ScrollUV.LengthSquared()<4000000,"滚动材质 UV 异常");
            }
            v.UV=uv is Access u ? new Vector2(u.F(i),u.F(i,1)):Vector2.Zero;
            v.Color=color?.Vec4(i,1)??Vector4.One;
            v.Joints=j0?.Ids(i)??default;v.ExtraJoints=j1?.Ids(i)??default;
            maxJoint=Math.Max(maxJoint,Math.Max(v.Joints.Maximum,v.ExtraJoints.Maximum));
            v.Weights=w0?.Vec4(i)??Vector4.UnitX;v.ExtraWeights=w1?.Vec4(i)??Vector4.Zero;
            var sum=Vector4.Dot(v.Weights+v.ExtraWeights,Vector4.One);
            Must(sum>.00001f &&
                Vector4.Min(v.Weights,Vector4.Zero)==Vector4.Zero && Vector4.Min(v.ExtraWeights,Vector4.Zero)==Vector4.Zero,"蒙皮权重无效");
            v.Weights/=sum;v.ExtraWeights/=sum;
        }
        Access? ia=Has(p,"indices")? new Access(this,Int(p,"indices"),"SCALAR"):null;
        if(ia is Access idx) Must(idx.Type is 5121 or 5123 or 5125 && !idx.Normalized,"无效三角索引格式");
        int count=ia?.Count??pos.Count;
        Must(count%3==0 && (indices+=count)<=900000,"三角面索引超出预算");
        uint[] list=new uint[count];
        for(int i=0;i<count;i++){
            list[i]=ia?.Index(i)??(uint)i;
            Must(list[i]<verts.Length,"三角面引用越界");
        }
        if(normal==null){
            for(int t=0;t<count;t+=3){
                ref var x=ref verts[list[t]];ref var y=ref verts[list[t+1]];ref var z=ref verts[list[t+2]];
                var n=Vector3.Cross(y.Position-x.Position,z.Position-x.Position);
                x.Normal+=n; y.Normal+=n; z.Normal+=n;
            }
        }
        foreach(ref var v in verts.AsSpan())v.Normal=v.Normal.LengthSquared()<1e-16f?Vector3.UnitY:Vector3.Normalize(v.Normal);
        Must(mat.Image<0 || uv!=null,"使用底色贴图时必须有 UV");
        if(mat.Maps.Any){
            bool hasUv=false;
            for(int j=0;j+2<list.Length&&!hasUv;j+=3){
                var start=verts[list[j]].UV;
                var b=verts[list[j+1]].UV-start;var c=verts[list[j+2]].UV-start;
                hasUv=MathF.Abs(b.X*c.Y-b.Y*c.X)>1e-12f;
            }
            if(!hasUv){
                finishNotes.Add("GLB 网格缺少可用的主 UV，已保留原始着色。");
                mat=mat with{Maps=default,Finish=default};
            }
        }
        return new Geometry(verts,list,mat,maxJoint,j0.HasValue);
    }
}
