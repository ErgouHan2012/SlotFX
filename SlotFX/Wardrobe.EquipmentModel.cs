using SlotFX.Core;
using static SlotFX.Core.PenFormat;

namespace SlotFX.Wardrobe;

internal readonly struct PackedData(byte[] raw)
{
    internal byte Byte(int at)=>raw[at];
    internal ushort U16(int at)=>BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(at,2));
    internal uint U32(int at)=>BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(at,4));
    internal int Size(int at)=>checked((int)U32(at));
    internal float Half(int at)=>(float)BitConverter.UInt16BitsToHalf(U16(at));
    internal float Float(int at)=>BitConverter.UInt32BitsToSingle(U32(at));
    internal void Bounds(int at,int count)=>Require(at>=0&&count>=0&&at<=raw.Length-count,"文件数据不完整");
    internal string Text(int start,int length,int offset){
        Require((uint)offset<(uint)length,"字符串偏移无效");
        var b=raw.AsSpan(start+offset,length-offset);
        int n=b.IndexOf((byte)0);
        Require(n is >=0 and <=256,"文件名或骨骼名过长");
        return Encoding.UTF8.GetString(b[..n]);
    }
}

// Bounded LoD0 reader. Version 6 uses relative, variable-sized bone
// tables, unlike the fixed 64-entry lists in version 5.
internal sealed record EquipmentModel(Rig Rig,string Source,int Race,int MissingMaterials,int MissingTextures)
{
    internal Matrix4x4[]? Deform {get;init;}
    internal string?[]? Anchors {get;init;}
    internal SocketMotion? Motion {get;init;}
    internal bool MotionEnabled {get;init;}
    internal int QualityBudget {get;init;}=int.MaxValue;
    internal int MaterialSet {get;init;}
    internal int AttributeMask {get;init;}
    internal UnarmedGrip? Grip {get;init;}
    internal GearVfx? Light {get;init;}
    internal bool LightOnly {get;init;}
    internal string? LightIssue {get;init;}
    internal const string ConditionalLight="原版装备的条件光效暂未播放";
    internal bool Trimmed {get;init;}
    internal uint Coverage {get;init;}
    internal string[] MissingPaths {get;init;}=[];
    internal string[] MaterialInputs {get;init;}=[];
    internal string[] SocketInputs {get;init;}=[];
    internal IReadOnlyDictionary<string,string>? UsedRepairs {get;init;}
    internal static EquipmentModel Load(LocalFiles files,int race,Func<string,byte[]?>? vanilla,CancellationToken token,RaceMap? map=null,
        Func<string,Game.PenFile?>? skin=null,ushort stain1=0,ushort stain2=0,uint coverage=0,int textureBudget=64<<20,
        Func<string,Game.PenFile?>? dependencies=null,LocalMod? bodySkeleton=null,bool socketPhysics=false){
        var issue="";
        var light=GearVfx.Candidate(files)?GearVfx.Load(files,race,vanilla,token,out issue):null;
        string? missing=light?.Complete==true?null:issue.Length!=0?issue:light==null?null:"部分装备光效暂不支持";
        if(files.Original!=null&&files.VfxId>0&&light==null)missing=ConditionalLight;
        EquipmentModel LightModel(){
            if(light==null||!light.HasVisibleGeometry)
                throw new InvalidDataException(missing??"所选选项没有可播放的装备光效");
            return new(light.Rig,GearVfx.Path(files.Key,files.VfxId),race,0,0){
                LightOnly=true,Light=light,LightIssue=missing,Coverage=coverage};
        }
        if(files.LightOnly)return LightModel();
        string source=files.PickModel(race,map);
        ModLibrary.Part(source,out _,out int from);
        var raw=files.Read(source,64<<20,vanilla)??throw new InvalidDataException("找不到装备模型");
        if(light!=null&&NoMainMesh(raw))return LightModel();
        files.FollowOptions(source,raw,token);
        files.Inputs??=new HashSet<string>(StringComparer.Ordinal);
        var materials=new EquipmentMaterials(files,source,vanilla,token,race,skin,map,stain1,stain2,textureBudget,dependencies);
        var rig=Read(raw,files.Mask,materials.Get,materials.Images,token,coverage,race,files.Key.Slot);
        var anchors=SocketFallback.Resolve(files,rig,from,race,map,vanilla,token,bodySkeleton,socketPhysics,out var motion);
        return new(rig,source,race,materials.Missing,materials.MissingTextures){
            Motion=motion,MotionEnabled=socketPhysics,QualityBudget=materials.QualityBudget,MaterialSet=files.Material,AttributeMask=files.Mask,
            Light=light,LightIssue=missing,
            Grip=UnarmedGrip.Prepare(files.Key,race,rig,vanilla),
            Anchors=anchors,Deform=map?.Adjust(rig,from,race,files.Key.Slot,anchors),Coverage=coverage,
            MissingPaths=materials.MissingPaths.Order(StringComparer.Ordinal).ToArray(),
            SocketInputs=files.Inputs.Where(SocketFallback.BranchAsset).Order(StringComparer.Ordinal).ToArray(),
            UsedRepairs=files.UsedRepairs.Count==0?null:files.UsedRepairs,
            MaterialInputs=files.Inputs.Where(MaterialLink.Accept).Order(StringComparer.Ordinal).ToArray()};
    }
    // Some packages use an empty main LOD to carry only their own equipment
    // effect. A malformed or mismatched model must not silently take this path.
    private static bool NoMainMesh(byte[] raw){
        var d=new PackedData(raw);
        d.Bounds(0,68);
        int declarations=d.U16(12);
        if(d.Byte(0) is not (5 or 6)||declarations>512)return false;
        int strings=68+136*declarations;
        d.Bounds(strings,8);
        int size=d.Size(strings+4);
        d.Bounds(strings+8,size);
        int header=strings+8+size;
        d.Bounds(header,56);
        if(d.U16(header+4)>declarations)return false;
        int lod=header+56+d.U16(header+24)*32;
        d.Bounds(lod,180);
        d.Bounds(d.Size(lod+52),d.Size(lod+44));
        d.Bounds(d.Size(lod+56),d.Size(lod+48));
        return d.U16(lod+2)==0;
    }
    internal static Rig Read(byte[] raw,int mask,Func<string,Surface> material,List<RawPixels> images,CancellationToken token,
        uint coverage=0,int race=0,Slot? sourceSlot=null){
        var d=new PackedData(raw);
        d.Bounds(0,68);
        int version=d.Byte(0),declarations=d.U16(12);
        Require(version is 5 or 6&&declarations is >0 and <=512,"仅支持第 5 或 6 版装备模型");
        int strings=68+136*declarations;
        int size=d.Size(strings+4);
        d.Bounds(strings+8,size);
        int header=strings+8+size;
        d.Bounds(header,56);
        int meshCount=d.U16(header+4),attributes=d.U16(header+6),subCount=d.U16(header+8),matCount=d.U16(header+10);
        int bones=d.U16(header+12),tables=d.U16(header+14);
        Require(meshCount<=declarations&&bones<=Rig.MaxJoints&&tables<=512&&attributes<=32&&matCount is >0 and <=256,
            "装备模型超出读取范围");
        int lod=header+56+d.U16(header+24)*32;
        int first=d.U16(lod),end=first+d.U16(lod+2);
        int vBase=d.Size(lod+52),iBase=d.Size(lod+56);
        int vBytes=d.Size(lod+44),iBytes=d.Size(lod+48);
        d.Bounds(vBase,vBytes);d.Bounds(iBase,iBytes);
        int meshes=lod+180+((d.Byte(header+27)&16)!=0?120:0);
        int attr=meshes+meshCount*36;
        int subs=attr+4*attributes+20*d.Byte(header+26);
        int mats=subs+16*subCount+12*d.U16(header+38);
        int names=mats+4*matCount,bt=names+4*bones;
        Require(end>first&&end<=meshCount&&bt<=vBase,"模型没有可用的近景网格");
        var shapes=GeometryAuditShapes.Find(d,strings,header,bt,vBase,end-first,sourceSlot,coverage);
        string Name(int at)=>d.Text(strings+8,size,d.Size(at));
        uint banned=0;
        for(int i=0;i<attributes;i++){
            string a=Name(attr+i*4);
            if(EquipmentPolicy.Suppressed(a,mask,coverage,race))banned|=1u<<i;
        }
        var nodes=Enumerable.Range(0,bones).Select(i=>new Node(Name(names+4*i),-1,Vector3.One,Quaternion.Identity,Vector3.Zero,null)).ToArray();
        if(nodes.Length==0)nodes=[new("n_root",-1,Vector3.One,Quaternion.Identity,Vector3.Zero,null)];
        var geometry=new List<Geometry>();
        int verts=0,triangles=0;
        for(int i=first;i<end;i++){
            token.ThrowIfCancellationRequested();
            int m=meshes+36*i,n=d.Size(m),length=d.Size(m+4),start=d.Size(m+16);
            if(n==0||length==0)continue;
            Require(n<=450000&&length%3==0&&start<=iBytes/2&&length<=iBytes/2-start&&(verts+=n)<=450000&&(triangles+=length/3)<=400000,
                "装备顶点或三角面过多");
            int mat=d.U16(m+8),sub=d.U16(m+10),num=d.U16(m+12),table=d.U16(m+14);
            Require(mat<matCount&&sub+num<=subCount,"材质或子网格索引越界");
            var replacements=shapes.ForMesh(d,start,length,n);
            var indices=new List<uint>(length);
            void Add(int offset,int count){
                Require(offset>=start&&offset<=start+length&&count<=start+length-offset&&count%3==0&&indices.Count+count<=length,
                    "子网格范围无效");
                for(int j=0;j<count;j++){
                    int v=d.U16(iBase+2*(offset+j));Require(v<n,"三角面索引越界");
                    if(replacements!=null&&replacements.TryGetValue(offset+j,out var alt))v=alt;
                    indices.Add((uint)v);
                }
            }
            if(num==0||banned==0)Add(start,length);
            else for(int j=0;j<num;j++){
                int sm=subs+16*(sub+j);
                if((d.U32(sm+8)&banned)==0)Add(d.Size(sm),d.Size(sm+4));
            }
            if(indices.Count==0)continue;
            int map=0,total=0;
            if(bones>0&&table<tables){
                int t=bt+table*(version==6?4:132);
                map=version==6?t+d.U16(t)*4:t;
                total=version==6?d.U16(t+2):d.Size(t+128);
                Require(total<=(version==6?256:64)&&map<=vBase-2*total,"骨骼表越界");
            }else Require(table==65535||bones==0,"模型骨骼表缺失");
            var vertices=Vertices(d,i,m,n,vBase,vBytes,map,total,bones);
            var surface=material(Name(mats+4*mat));
            if(surface.Gear is { } gear&&(gear.Maps&GearMaps.Skin)==0&&
                surface.Alpha==AlphaMode.Opaque&&vertices.Any(v=>v.Color.W<1))
                surface=surface with{Alpha=AlphaMode.Mask};
            geometry.Add(new(vertices,indices.ToArray(),surface,nodes.Length-1,true));
        }
        Require(geometry.Count>0,"当前选项隐藏了全部网格，请勾选要显示的部件");
        int[] order=Enumerable.Range(0,nodes.Length).ToArray();
        var skin=new Skin(order,Enumerable.Repeat(Matrix4x4.Identity,nodes.Length).ToArray());
        return new Rig(nodes,order,[skin],geometry.ToArray(),Enumerable.Range(0,geometry.Count)
            .Select(i=>new DrawPart(0,0,i)).ToArray(),[],[]){Pixels=images.ToArray()};
    }

    private readonly record struct Element(int Offset,int Stride,int Type,int Width)
    {
        internal float Component(PackedData d,int v,int c){
            int a=Offset+Stride*v;
            return Type switch{
                >=0 and <=3=>d.Float(a+c*4),
                13 or 14=>d.Half(a+c*2),
                5 or 8 or 16 or 17=>d.Byte(a+c)/255f,
                _=>throw new InvalidDataException("未知顶点格式")
            };
        }
    }
    private static Vertex[] Vertices(PackedData d,int index,int m,int count,int vBase,int bytes,int map,int total,int bones){
        Span<Element> elements=stackalloc Element[9];
        elements.Clear();
        for(int i=0;i<17;i++){
            int a=68+index*136+8*i,stream=d.Byte(a);
            if(stream==255)break;
            int type=d.Byte(a+2),use=d.Byte(a+3);
            if(use==4&&d.Byte(a+4)==1)use=8;
            else if(use>=8||d.Byte(a+4)!=0||use==5)continue;
            int width=type switch{0 or 5 or 8 or 13 or 16=>4,1 or 14 or 17=>8,2=>12,3=>16,_=>0};
            if(use>=6&&width==0)continue;
            Require(stream<3&&width!=0,"不支持的顶点流");
            int stride=d.Byte(m+32+stream),offset=checked(d.Size(m+20+4*stream)+d.Byte(a+1));
            Require(d.Byte(a+1)+width<=stride&&offset<=bytes-stride*(count-1)-width,"顶点缓冲越界");
            elements[use]=new(vBase+offset,stride,type,width);
        }
        var p=elements[0];var w=elements[1];var b=elements[2];var normal=elements[3];var uv=elements[4];
        var binormal=elements[6];var color=elements[7];var secondary=elements[8];
        Require(p.Type is 2 or 3 or 14&&p.Width!=0&&(uv.Width==0||uv.Type is 1 or 3 or 13 or 14)&&
            (normal.Width==0||normal.Type is 2 or 3 or 14 or 8),"模型位置、法线或 UV 不完整");
        int channels=0;
        if(total>0){
            Require(b.Type is 5 or 8 or 16 or 17&&w.Type is 5 or 8 or 16 or 17&&b.Width==w.Width,"装备权重格式不支持");
            channels=w.Width;
        }
        var vertices=new Vertex[count];
        Span<ushort> joints=stackalloc ushort[8];
        Span<float> weight=stackalloc float[8];
        for(int i=0;i<count;i++){
            ref var v=ref vertices[i];
            v.Position=new(p.Component(d,i,0),p.Component(d,i,1),p.Component(d,i,2));
            v.Normal=normal.Width==0?Vector3.UnitY:new(normal.Component(d,i,0),normal.Component(d,i,1),normal.Component(d,i,2));
            if(normal.Type==8)v.Normal=v.Normal*2-Vector3.One;
            if(uv.Width!=0)v.UV=new(uv.Component(d,i,0),uv.Component(d,i,1));
            v.ScrollUV=uv.Type is 3 or 14?new(uv.Component(d,i,2),uv.Component(d,i,3)):
                secondary.Type is 1 or 3 or 13 or 14?new(secondary.Component(d,i,0),secondary.Component(d,i,1)):v.UV;
            if(!(v.ScrollUV.LengthSquared()<1e9f))v.ScrollUV=v.UV;
            if(binormal.Type is 5 or 8)v.PackedBitangent=d.U32(binormal.Offset+i*binormal.Stride);
            // Some archive weapons store scaled half-float normals (length
            // 10 or more). Preserve the direction without weakening the
            // checks on positions, UVs or non-finite components.
            if(normal.Type==14&&v.Normal.LengthSquared()>4f&&float.IsFinite(v.Normal.LengthSquared()))
                v.Normal=Vector3.Normalize(v.Normal);
            Require(v.Position.LengthSquared()<400&&v.Normal.LengthSquared()<100&&v.UV.LengthSquared()<1e9f,"装备顶点数据无效");
            if(v.Normal.LengthSquared()<1e-8f)v.Normal=Vector3.UnitY;
            v.Color=Vector4.One;
            if(color.Type is 5 or 8 or 3 or 14){
                var tint=new Vector4(color.Component(d,i,0),color.Component(d,i,1),color.Component(d,i,2),color.Component(d,i,3));
                if(float.IsFinite(tint.LengthSquared()))v.Color=Vector4.Clamp(tint,Vector4.Zero,Vector4.One);
            }
            joints.Clear();weight.Clear();
            int sum=0;
            for(int j=0;j<channels;j++){
                byte value=d.Byte(w.Offset+i*w.Stride+j);
                if(value==0)continue;
                int local=d.Byte(b.Offset+i*b.Stride+j);
                Require(local<total,"蒙皮权重引用了不存在的局部骨骼");
                ushort global=d.U16(map+local*2);
                Require(global<bones,"蒙皮骨骼越界");
                joints[j]=global;weight[j]=value;sum+=value;
            }
            if(sum==0){weight[0]=1;sum=1;}
            v.Joints=new(){X=joints[0],Y=joints[1],Z=joints[2],W=joints[3]};
            v.ExtraJoints=new(){X=joints[4],Y=joints[5],Z=joints[6],W=joints[7]};
            v.Weights=new Vector4(weight[..4])/sum;
            v.ExtraWeights=new Vector4(weight[4..])/sum;
        }
        return vertices;
    }
}
