using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace SlotFX.Core;

// A Penumbra work uses native mesh records, ordinary diffuse maps and sampled skeletal animation
// textures. There is no executable, compressed archive, JSON or glTF carried in a game resource.
internal static partial class PenFormat
{
    internal const string Prefix="vfx/texture/slotfx/m2/";
    internal const int MaxRoot=8*1024*1024, MaxPicture=32*1024*1024, MaxRig=96*1024*1024;
    internal const int SkinWidth=1024;
    internal const uint Float4=0x2470, Half4=0x2460, Bgra=0x1450;
    internal static int RootNumber(Slot slot)=>slot switch{
        Slot.Wrists=>240,Slot.RightRing=>239,Slot.LeftRing=>241,_=>232+(int)slot
    };
    internal static string RootPath(Slot slot,ushort id)=>slot.ActorOnly()?throw new ArgumentException("此槽位仅使用角色入口"):(int)slot>=5
        ?$"chara/accessory/a{id:D4}/vfx/eff/va{RootNumber(slot):D4}.avfx"
        :$"chara/equipment/e{id:D4}/vfx/eff/ve{RootNumber(slot):D4}.avfx";
    internal static string LayerPath(string key,int n)=>$"vfx/common/eff/slotfx2{key}l{n:D2}.avfx";
    internal static string ActorPath(Slot slot,ushort model,ushort body=0){
        Require(slot.Valid(model,body),"装备模型或部件编号无效");
        var suffix=slot.IsWeapon()?$"b{body:D4}":"";
        return $"vfx/common/eff/slotfx3s{(int)slot:D2}m{model:D4}{suffix}.avfx";
    }
    internal const string Short="vfx/texture/slotfx/";
    internal static string Star(string key,byte? variant)=>$"{Short}g{key}{variant?.ToString("D3")??"any"}.atex";
    internal static string Hex(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string SlotName(Slot s)=>s.ToString().ToLowerInvariant();
    internal static void Require(bool yes,string message){
        if(!yes)throw new InvalidDataException(message);
    }
    internal static string LayerName(int index,Follow follow)=> (follow==Follow.Actor?"角色光效 ":"挂点光效 ")+(index+1).ToString("D2");
    internal static string ClipName(int n)=>n==0?"默认循环":"备选动画 "+n;
    internal static Layer[] Schedule(string schedule,int fps,int period){
        if(schedule=="none")return [];
        var parts=schedule.Split('.');
        Require(parts.Length is >=1 and <=12,"光效层数不合法");
        var layers=new Layer[parts.Length];
        for(int i=0;i<parts.Length;i++){
            var m=Regex.Match(parts[i],@"\A([ap])(-?[0-9]{1,5})?(r[0-9]{0,5}|s)?\z",RegexOptions.CultureInvariant);
            Require(m.Success,"不支持的光效时间轴");
            var kind=m.Groups[1].Value=="a"?Follow.Actor:Follow.Point;
            int start=m.Groups[2].Success?int.Parse(m.Groups[2].Value):0;
            string repeat=m.Groups[3].Value;
            int step=repeat=="r"?period:repeat.Length>1?int.Parse(repeat[1..]):0;
            Require(start>=-fps*10&&start<period&&(kind==Follow.Actor||start>=0) &&
                (step==0||step>=Math.Max(1,fps/2)&&step<=period),"光效起始帧或周期无效");
            layers[i]=new Layer{Name=LayerName(i,kind),Follow=kind,StartFrame=start,RepeatFrames=step,RestartOnEnd=repeat!="s",
                File=$"layer{i:D2}.avfx",Target=kind==Follow.Actor?"n_root":"model/socket_"+i};
        }
        return layers;
    }
}

internal static partial class Avfx
{
    internal static (int Vertices,int Count,int Indices,int IndexCount)[] MeshRanges(byte[] raw){
        var rows=Tags(raw,8,raw.Length-8).Where(t=>t.Name=="Modl").Skip(1);
        return rows.Select(t=>{
            var elements=Tags(raw,t.At,t.Size);
            var v=elements.Single(x=>x.Name=="VDrw");var i=elements.Single(x=>x.Name=="VIdx");
            PenFormat.Require(v.Size>0 && v.Size%36==0 && v.Size/36<=65535 && i.Size>0 && i.Size%6==0,"装备特效网格表损坏");
            return (v.At,v.Size/36,i.At,i.Size/2);
        }).ToArray();
    }
}

internal readonly record struct PenTexture(string Path,string Role,string Hash)
{
    internal bool Alternate=>Role is "pose1" or "pose2" or "pose3";
}
internal sealed partial class PenHeader
{
    internal required string GamePath,Id,Key,Fingerprint;
    internal string ActorPath=>PenFormat.ActorPath(Binding.Slot,Binding.Model,Binding.Body);
    internal string? Glint;
    internal bool NativeInputs=>Glint!=null;
    internal required Binding Binding;
    internal required PenTexture[] Textures;
    internal required byte[] Asset;
    internal required int Fps;
    internal required string Schedule;
    internal required int ClipCount,MaterialCount;
    internal required int[] MaterialStarts;
    internal int[] ScrollStarts=[];
    internal static PenHeader? Read(byte[] raw,Slot slot,ushort model,ushort body=0){
        if(raw.Length<16 || raw.Length>PenFormat.MaxRoot)return null;
        if(raw.AsSpan().IndexOf("vfx/texture/slotfx/glint/"u8)>=0)
            throw new InvalidDataException("已拦截 0.2.1 入口，请立即在 Penumbra 停用旧作品并更换 0.2.2 或更新的作品");
        if(raw.AsSpan().IndexOf("vfx/texture/slotfx/g"u8)>=0)return ReadActor(raw,slot,model,body);
        if(slot.ActorOnly()||body!=0)return null;
        if(raw.AsSpan().IndexOf("vfx/texture/slotfx/m2/"u8)<0)return null;
        var all=Avfx.Check(raw);
        var names=all.Where(x=>x.StartsWith(PenFormat.Prefix,StringComparison.Ordinal)).ToArray();
        PenFormat.Require(names.Length is >=3 and <=70 && all.Length==names.Length+1,"模型贴图引用数异常");
        var bits=names[0][PenFormat.Prefix.Length..].Split('/');
        PenFormat.Require(bits.Length==6 && bits[0]==PenFormat.SlotName(slot) && bits[1]==model.ToString() &&
                          Regex.IsMatch(bits[3],@"\A[a-z][a-z0-9_.-]{1,39}\z") && !bits[3].EndsWith('.') &&
                          Regex.IsMatch(bits[4],@"\A[0-9a-f]{20}\z"),"外观与资源的槽位不一致");
        byte? variant=bits[2]=="any"?null:byte.Parse(bits[2]);
        string root=names[0][..(names[0].LastIndexOf('/')+1)];
        var tx=new List<PenTexture>();
        foreach(string path in names){
            PenFormat.Require(path.StartsWith(root,StringComparison.Ordinal)&&path.Length<=150,"同一模型的资源来自不同目录");
            var name=path[root.Length..^5];
            int cut=name.LastIndexOf('_');
            PenFormat.Require(cut>0 && Regex.IsMatch(name[(cut+1)..],@"\A[0-9a-f]{20}\z"),"缺少贴图内容指纹");
            tx.Add(new(path,name[..cut],name[(cut+1)..]));
        }
        PenFormat.Require(tx[0].Role=="weights"&&tx.Count==tx.Select(x=>x.Path).Distinct().Count(),"蒙皮贴图缺失或重复");
        var head=tx[1].Role.Split('_');
        PenFormat.Require(head.Length==3&&head[0]=="pose0"&&head[1].Length is >=1 and <=3,"第一条动画名称无效");
        int fps=int.Parse(head[1]);
        PenFormat.Require(fps is >=1 and <=120,"动画帧率无效");
        int clips=1;
        while(1+clips<tx.Count&&tx[1+clips].Role=="pose"+clips)clips++;
        int shapes=tx.Count-clips-1;
        PenFormat.Require(clips<=4&&shapes is >=1 and <=64,"请减少片段或网格数量");
        int[] starts=new int[shapes];
        for(int i=0;i<shapes;i++){
            var role=tx[1+clips+i].Role;
            var code=Regex.Match(role,@"\Adiffuse([0-9]{1,2})_[012][01][01]\z");
            PenFormat.Require(code.Success,"材质格式异常");
            starts[i]=int.Parse(code.Groups[1].Value);
            PenFormat.Require(i==0?starts[i]==0:starts[i]>starts[i-1],"材质顺序异常");
        }
        PenFormat.Require(all[0]=="vfx/common/texture/blnk001cj.atex","不支持的旧装备光效");
        return new PenHeader{GamePath=PenFormat.RootPath(slot,model),Id=bits[3],Key=bits[4],Binding=new(slot,model,variant),
            Textures=tx.ToArray(),Fps=fps,Schedule=head[2],ClipCount=clips,MaterialCount=shapes,
            MaterialStarts=starts,Asset=raw,Fingerprint=PenFormat.Hex(raw)};
    }
}

internal static class PenDecoder
{
    private static void Check(bool ok,string s)=>PenFormat.Require(ok,s);
    private static ushort U16(ReadOnlySpan<byte> v,int at)=>BinaryPrimitives.ReadUInt16LittleEndian(v[at..]);
    private static uint U32(ReadOnlySpan<byte> v,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(v[at..]);
    private static float HalfAt(ReadOnlySpan<byte> v,int at)=>(float)BinaryPrimitives.ReadHalfLittleEndian(v[at..]);
    private static (int W,int H) Header(byte[] a,uint fmt,int bpp){
        Check(a.Length>80&&U32(a,0)==0x800000&&U32(a,4)==fmt&&U16(a,12)==1&&(a[14]&127)==1&&a[15]<=1&&U32(a,28)==80,
            "模型贴图不是受支持的单层二维 ATEX");
        int w=U16(a,8),h=U16(a,10);
        Check(w is >0 and <=4096&&h is >0 and <=4096&&a.Length==80+w*h*bpp,"贴图尺寸或数据长度异常");
        return (w,h);
    }
    internal static Project Decode(PenHeader header,Func<string,byte[]> read,CancellationToken token=default,bool primaryOnly=false,
                                   Action<string,int,string>? verifiedInput=null){
        long bytes=header.Asset.Length;
        byte[] Get(int index){
            token.ThrowIfCancellationRequested();
            var tx=header.Textures[index];var data=read(tx.Path);
            bytes+=data.LongLength;
            Check(data.Length<=PenFormat.MaxPicture&&bytes<=PenFormat.MaxRig,"模型超出读取预算");
            var digest=PenFormat.Hex(data);
            Check(digest.StartsWith(tx.Hash,StringComparison.Ordinal),"贴图指纹不一致，等待完整同步");
            verifiedInput?.Invoke(tx.Path,data.Length,digest);
            return data;
        }
        var ranges=Avfx.MeshRanges(header.Asset);
        int total=ranges.Sum(g=>g.Count);
        Check(ranges.Length<=64 && header.MaterialStarts[^1]<ranges.Length && total<=160000&&ranges.Sum(g=>g.IndexCount)<=600000,"网格或顶点预算超限");
        var weights=Get(0);
        int weightOffset=80;
        Layer[] sampled=[];
        StandBinding? stand=null;
        if(header.NativeInputs){
            var info=RigAtlas.Rig(weights,header,true,total);
            weightOffset=info.Offset;sampled=info.Layers;
            if(header.Binding.Slot==Slot.Standing)stand=StandBinding.Read(weights);
        }else{
            var (sw,sh)=Header(weights,PenFormat.Half4,8);
            Check(sw==PenFormat.SkinWidth&&sh==(total+255)/256,"模型的权重图尺寸不匹配");
        }
        int stride=0,period=0,bones=0;
        EmoteSet? emotes=null;
        Layer[] timeline=[];
        var clips=new Clip[primaryOnly?1:header.ClipCount];
        long ram=bytes;
        for(int i=0;i<clips.Length;i++){
            var source=Get(i+1);
            int w,h,poseOffset=80;
            if(header.NativeInputs){
                var info=RigAtlas.Rig(source,header,false,total);
                w=info.W;h=info.H;poseOffset=info.Offset;
            }else (w,h)=Header(source,PenFormat.Float4,16);
            if(i==0){
                period=h-1;stride=w/3;
                Check(w%3==0 && period>=Math.Max(1,header.Fps/10) && stride>0,"姿势贴图的时间轴无效");
                if(header.NativeInputs){
                    timeline=sampled;
                    foreach(var l in timeline)
                        Check(l.StartFrame>=-header.Fps*10&&l.StartFrame<period&&(l.Follow==Follow.Actor||l.StartFrame>=0)&&
                            (l.RepeatFrames==0||l.RepeatFrames>=Math.Max(1,header.Fps/2)&&l.RepeatFrames<=period),"动作时间表无效");
                }else timeline=PenFormat.Schedule(header.Schedule,header.Fps,period);
                bones=stride-timeline.Count(a=>a.Follow==Follow.Point&&!a.Attached);
                if(timeline.Any(l=>l.Attached)){
                    Check(header.ClipCount==1&&timeline.All(l=>l.RepeatFrames==0&&l.RestartOnEnd&&(l.Follow==Follow.Actor||l.Attached&&l.Joint>=0&&l.Joint<bones))&&
                        timeline.Where(l=>l.Attached).Select(l=>l.SourceLayer).Distinct().Count()==1,
                        "同一动作的原始骨骼挂点与关节表不一致");
                }
                Check(bones is >=1 and <=Rig.MaxJoints,"骨骼数超限");
                if(header.NativeInputs&&header.ClipCount==1&&header.Binding.Slot!=Slot.Standing&&
                   header.Fps==EmoteSet.Fps&&timeline.All(x=>!x.Attached&&!x.NativeMotion)){
                    emotes=EmoteAtlas.Read(weights,source,bones,period,token,stride-bones);
                    ram+=emotes?.Bytes??0;
                }
            }
            Check(w==stride*3&&h==period+1,"动画帧数或骨骼数不符");
            var matrices=new Matrix4x4[stride*h];
            ram+=matrices.LongLength*64;
            Check(ram<=PenFormat.MaxRig,"动画总量超限");
            var f=MemoryMarshal.Cast<byte,float>(source.AsSpan(poseOffset,checked(w*h*16)));
            for(int j=0;j<matrices.Length;j++){
                int b=j*12;
                var m=new Matrix4x4(f[b],f[b+4],f[b+8],0,f[b+1],f[b+5],f[b+9],0,
                    f[b+2],f[b+6],f[b+10],0,f[b+3],f[b+7],f[b+11],1);
                if(!FxMath.Safe(m)||m.Translation.LengthSquared()>40000||
                   m.M11*m.M11+m.M12*m.M12+m.M13*m.M13>2500||m.M21*m.M21+m.M22*m.M22+m.M23*m.M23>2500||
                   m.M31*m.M31+m.M32*m.M32+m.M33*m.M33>2500)throw new InvalidDataException("骨架姿势超出允许范围");
                matrices[j]=m;
            }
            clips[i]=new Clip(PenFormat.ClipName(i),(float)period/header.Fps,[]){Frames=new(header.Fps,stride,matrices)};
        }
        var nodes=Enumerable.Range(0,stride).Select(i=>new Node("joint_"+i,-1,Vector3.One,Quaternion.Identity,Vector3.Zero,null)).ToArray();
        var layers=new List<EffectLayer>();
        int socket=bones;
        for(int i=0;i<timeline.Length;i++){
            var item=timeline[i];
            int index=-1;
            if(item.Attached)index=item.Joint;
            else if(item.Follow==Follow.Point){index=socket++;nodes[index]=nodes[index] with{Name="socket_"+i};}
            layers.Add(new(item,PenFormat.LayerPath(header.Key,item.Attached?item.SourceLayer:i),index));
        }
        var parts=new DrawPart[ranges.Length];var geometry=new Geometry[ranges.Length];
        var pictures=new RawPixels[header.MaterialCount+header.ScrollStarts.Length];
        var pixelCache=new Dictionary<string,RawPixels>(StringComparer.Ordinal);
        RawPixels ReadPixels(int k){
            var resource=header.Textures[k];
            if(!pixelCache.TryGetValue(resource.Hash,out var pixels)){
                var diffuse=Get(k);var (w,h)=header.NativeInputs?RigAtlas.Size(diffuse):Header(diffuse,PenFormat.Bgra,4);
                pixels=new RawPixels(w,h,diffuse.AsMemory(80,w*h*4));
                pixelCache.Add(resource.Hash,pixels);ram+=diffuse.Length;
                Check(ram<=PenFormat.MaxRig,"材质总量超限");
            }
            return pixels;
        }
        int firstImage=1+header.ClipCount;
        var scrolls=new Dictionary<int,ScrollMap>();
        for(int j=0;j<pictures.Length;j++){
            pictures[j]=ReadPixels(firstImage+j);
            if(j>=header.MaterialCount){
                var first=header.ScrollStarts[j-header.MaterialCount];
                scrolls.Add(first,RigAtlas.Scroll(weights,first,j));
            }
        }
        bool hasMaps=header.NativeInputs&&header.Binding.Slot!=Slot.Standing&&FinishMaps.Present(weights);
        int baseImages=pictures.Length;
        var maps=hasMaps?FinishMaps.Decode(weights,header.MaterialStarts,ref pictures,emotes):null;
        for(int j=baseImages;j<pictures.Length;j++)ram+=pictures[j].Mips.Length;
        Check(ram<=PenFormat.MaxRig,"表面材质总量超限");
        int vertex=0,material=0;
        for(int i=0;i<ranges.Length;i++){
            if(material+1<header.MaterialCount&&i==header.MaterialStarts[material+1])material++;
            var resource=header.Textures[firstImage+material];
            scrolls.TryGetValue(header.MaterialStarts[material],out var scroll);
            var g=ranges[i];
            var vtx=new Vertex[g.Count];
            var indices=new uint[g.IndexCount];
            for(int j=0;j<indices.Length;j++){
                uint index=U16(header.Asset,g.Indices+2*j);
                Check(index<g.Count,"三角形引用越界");indices[j]=index;
            }
            for(int j=0;j<vtx.Length;j++,vertex++){
                var a=header.Asset.AsSpan(g.Vertices+36*j,36);
                ref var v=ref vtx[j];
                v.Position=new(HalfAt(a,0),HalfAt(a,2),HalfAt(a,4));
                v.Normal=Vector3.Normalize(new Vector3(a[8],a[9],a[10])/127.5f-Vector3.One);
                v.Color=new Vector4(a[16],a[17],a[18],a[19])/255;
                v.UV=new(HalfAt(a,20),HalfAt(a,22));
                if(scroll!=null){
                    v.ScrollUV=new(HalfAt(a,24),HalfAt(a,26));
                    Check(v.ScrollUV.LengthSquared()<4000000,"滚动贴图 UV 异常");
                }
                if(!(v.Position.LengthSquared()<40000&&v.UV.LengthSquared()<4000000&&float.IsFinite(v.Normal.X)))
                    throw new InvalidDataException("顶点或 UV 非法");
                DecodeWeights(weights.AsSpan(weightOffset+32*vertex,32),ref v,bones);
            }
            var properties=header.Asset.AsSpan(g.Vertices,36);
            Vector3 light=new(HalfAt(properties,30),HalfAt(properties,32),HalfAt(properties,34));
            float cutoff=HalfAt(properties,28);
            Check(light.LengthSquared()<=100&&cutoff is >=0 and <=1,"材质参数异常");
            var mode=resource.Role;
            var mat=new Surface(Vector4.One,light,material,(AlphaMode)(mode[^3]-'0'),cutoff,mode[^2]=='1',mode[^1]=='1',scroll);
            if(header.NativeInputs){
                int first=header.MaterialStarts[material];
                mat=mat with{Rim=RimLight.FromAtlas(weights,first),Sweep=UvSweep.FromAtlas(weights,first),
                    Finish=header.Binding.Slot==Slot.Standing||hasMaps&&maps==null?default:Finish.FromAtlas(weights,first),
                    Maps=maps?[first]??default};
            }
            geometry[i]=new(vtx,indices,mat,bones-1,true);parts[i]=new(0,0,i);
        }
        var skin=new Skin(Enumerable.Range(0,bones).ToArray(),Enumerable.Repeat(Matrix4x4.Identity,bones).ToArray());
        var rig=new Rig(nodes,Enumerable.Range(0,stride).ToArray(),[skin],geometry,parts,clips,[]){
            Pixels=pictures,PenFingerprint=header.Fingerprint,Emotes=emotes};
        // Keep the entire run on one material, even if it spans several draws.
        for(int m=0;m<header.MaterialCount;m++){
            int start=header.MaterialStarts[m],end=m+1<header.MaterialCount?header.MaterialStarts[m+1]:parts.Length;
            var surface=geometry[start].Surface;
            if((!surface.Sweep.Valid&&!surface.Finish.RequiresUv&&!surface.Maps.Any)||UvSweep.HasUv(rig,start,end))continue;
            for(int i=start;i<end;i++)geometry[i]=geometry[i] with{Surface=geometry[i].Surface with{
                Sweep=default,Finish=surface.Finish.RequiresUv||surface.Maps.Any?default:surface.Finish,Maps=default}};
        }
        var spec=new Blueprint{Id="pen."+header.Key,Name=header.Id,SchemaVersion=2,Version="2.0",Fps=header.Fps,LoopFrames=period,
            Equipment=header.Binding,Stand=stand,Layers=timeline,Animation=clips[0].Name,Phase=stand==null?Phase.Shared:Phase.Equip,
            MareSignal=new Signal{GamePath=header.GamePath,Sha256=header.Fingerprint}};
        return new Project(spec,rig,layers.ToArray(),header.Fingerprint,ram+total*Vertex.Stride+ranges.Sum(g=>(long)g.IndexCount*4));
    }
    private static void DecodeWeights(ReadOnlySpan<byte> data,ref Vertex v,int bones){
        Span<ushort> joint=stackalloc ushort[8];
        Span<float> w=stackalloc float[8];
        float sum=0;
        for(int i=0;i<8;i++){
            float j=HalfAt(data,i*2),s=HalfAt(data,i*2+16);
            if(!(j>=0&&j<bones&&j==(int)j&&s>=0&&s<=1))throw new InvalidDataException("蒙皮关节或权重不合法");
            joint[i]=(ushort)j;w[i]=s;sum+=s;
        }
        Check(sum is >=.995f and <=1.005f,"权重之和异常");
        v.Joints=new(){X=joint[0],Y=joint[1],Z=joint[2],W=joint[3]};
        v.ExtraJoints=new(){X=joint[4],Y=joint[5],Z=joint[6],W=joint[7]};
        v.Weights=new Vector4(w[0],w[1],w[2],w[3])/sum;
        v.ExtraWeights=new Vector4(w[4],w[5],w[6],w[7])/sum;
    }
}
