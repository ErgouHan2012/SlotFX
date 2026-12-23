using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace SlotFX.Core;

// Slot numbers are part of the PMP path and both atlas headers.
internal enum Slot { Head, Body, Hands, Legs, Feet, Ears, Neck, Wrists, RightRing, LeftRing, MainHand, OffHand, Standing=12, Facewear=13 }
internal static class SlotRules
{
    // Storage is indexed by the wire slot. The standing slot is populated only from a timeline.
    internal const int Wearables=10, Count=(int)Slot.Facewear+1;
    internal static bool IsGear(this Slot slot)=>(uint)slot<Count&&slot!=Slot.Standing;
    internal static bool IsWeapon(this Slot slot)=>slot is Slot.MainHand or Slot.OffHand;
    internal static bool ActorOnly(this Slot slot)=>slot.IsWeapon()||slot is Slot.Standing or Slot.Facewear;
    internal static bool Valid(this Slot slot,ushort model,ushort body)=>
        slot==Slot.Standing?model is >=1 and <=6&&body==0:
        Enum.IsDefined(slot)&&model is >0 and <=9999&&(slot.IsWeapon()?body is >0 and <=9999:body==0);
}
internal enum Follow { Actor, Point }
internal enum Phase { Equip, Shared }
internal sealed record Binding(Slot Slot, ushort Model, byte? Variant = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] ushort Body=0)
{
    internal bool Matches(Gear gear) => Model!=0 && Model==gear.Id && Body==gear.Body && (Variant==null||Variant==gear.Variant);
}
internal readonly record struct Gear(ushort Id, byte Variant, ushort Body=0)
{
    public override string ToString()=>Body==0?$"{Id}/{Variant}":$"{Id}/{Body}/{Variant}";
}
internal sealed class Layer
{
    public required string Name {get;init;}
    public required string File {get;init;}
    public Follow Follow {get;init;}=Follow.Actor;
    // Only the packed timeline can select native motion. The editable source retains a bone target.
    [JsonIgnore] internal bool NativeMotion {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int AttachmentId {get;init;}
    internal bool Attached=>AttachmentId!=0;
    internal int SourceLayer {get;set;}=-1;
    internal int Joint {get;set;}=-1;
    internal Matrix4x4 JointRest {get;set;}=Matrix4x4.Identity;
    internal bool NeedsWorldPosition=>Follow==Follow.Point&&!NativeMotion&&!Attached;
    public string Target {get;init;}="n_root";
    public int StartFrame {get;init;}
    public int RepeatFrames {get;init;}
    public bool RestartOnEnd {get;init;}=true;
}
internal sealed class Signal
{
    public required string GamePath {get;init;}
    public required string Sha256 {get;init;}
}
internal sealed class Blueprint
{
    public required int SchemaVersion {get;init;}
    public required string Id {get;init;}
    public required string Name {get;init;}
    public required string Version {get;init;}
    public required Binding Equipment {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public StandBinding? Stand {get;init;}
    public string Anchor {get;init;}="n_root";
    public string? Model {get;init;}
    public string? Animation {get;init;}
    public Vector Offset {get;init;}=new();
    public Vector Rotation {get;init;}=new();
    public float Scale {get;init;}=1;
    public int Fps {get;init;}=30;
    public required int LoopFrames {get;init;}
    public Phase Phase {get;init;}
    public Layer[] Layers {get;init;}=[];
    public Dictionary<string,string> Textures {get;init;}=new();
    public Signal? MareSignal {get;init;}
}
internal sealed record Vector(float X=0,float Y=0,float Z=0)
{
    internal Vector3 ToVector()=>new(X,Y,Z);
}
internal sealed record EffectLayer(Layer Info,string GamePath,int BoneIndex){
    // In the atlas Palette[0][j] is inverseBind[j] * animatedJoint[j] * modelLocal.
    // Use the actual palette uploaded for this frame, including interpolation.
    internal Matrix4x4 AttachmentMatrix(Pose pose,Matrix4x4 modelWorld)=>
        Info.JointRest*pose.Palettes[0][BoneIndex]*modelWorld;
}
internal sealed class Project
{
    internal readonly Blueprint Spec;
    internal readonly Rig? Rig;
    internal readonly Clip? Clip;
    internal readonly Matrix4x4 Local;
    internal readonly EffectLayer[] Layers;
    internal readonly Dictionary<string,string> Paths;
    internal readonly string Fingerprint;
    internal readonly Dictionary<string,string> ResourceHashes=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,(long Length,long Stamp)> liveFiles=new(StringComparer.OrdinalIgnoreCase);
    private void Track(string name){
        var f=new FileInfo(name);liveFiles[name]=(f.Length,f.LastWriteTimeUtc.Ticks);
    }
    internal bool Current(string name){
        if(!liveFiles.TryGetValue(name,out var old))return false;
        var f=new FileInfo(name);
        return f.Exists&&!f.Attributes.HasFlag(FileAttributes.ReparsePoint)&&old==(f.Length,f.LastWriteTimeUtc.Ticks);
    }
    internal void ConfirmResources(){
        foreach(string name in liveFiles.Keys)if(!Current(name))
            throw new InvalidDataException("本地资源发生变化，请重读作品并重新检查授权");
    }
    internal readonly int PreRoll;
    internal readonly long Size;
    internal readonly HashSet<string> GameFiles;
    internal readonly string DirectoryName;
    internal readonly bool FromPen;
    internal readonly bool ContinuousMotion;
    internal bool DirectSockets=>Layers.Any(l=>l.Info.Attached);
    internal Project(Blueprint blueprint,Rig rig,EffectLayer[] layers,string fingerprint,long size)
    {
        Spec=blueprint;Rig=rig;Clip=rig.FindClip(Spec.Animation);
        Local=Matrix4x4.Identity;FromPen=true;Layers=layers;Size=size;
        ContinuousMotion=Spec.Equipment.Slot!=Slot.Standing&&Spec.Fps==30&&layers.Any(l=>l.Info.NativeMotion||l.Info.Attached)&&
            layers.All(l=>!l.Info.NeedsWorldPosition&&l.Info.RepeatFrames==0&&l.Info.RestartOnEnd);
        DirectoryName="Penumbra";Fingerprint=fingerprint;
        PreRoll=Math.Max(0,-layers.Select(l=>l.Info.StartFrame).DefaultIfEmpty(0).Min());
        GameFiles=new(StringComparer.OrdinalIgnoreCase);Paths=new(StringComparer.OrdinalIgnoreCase);
    }
    internal double Seconds => (double)Spec.LoopFrames/Spec.Fps;
    private static readonly Regex IdRule=new(@"^[a-z][a-z0-9_.-]{1,59}$",RegexOptions.CultureInvariant);
    private static readonly Regex FileRule=new(@"^[a-z0-9_/.-]{1,120}$",RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Settings=new(){
        PropertyNamingPolicy=JsonNamingPolicy.CamelCase, MaxDepth=16,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        Converters={new JsonStringEnumConverter(JsonNamingPolicy.CamelCase,allowIntegerValues:false)}
    };
    private static void Check(bool ok,string message){ if(!ok) throw new InvalidDataException(message); }
    internal static Project Open(string folder)
    {
        var resolver=new PackageReader(folder);
        var raw=resolver.Read("effect.json",65536);
        if(raw.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble))raw=raw[3..];
        var spec=JsonSerializer.Deserialize<Blueprint>(raw,Settings)??throw new InvalidDataException("空清单");
        return new Project(resolver,spec,raw);
    }
    private Project(PackageReader files, Blueprint b,byte[] raw)
    {
        Spec=b;
        DirectoryName=files.Root;
        Check(b.SchemaVersion==1 && b.Id!=null && IdRule.IsMatch(b.Id) && !b.Id.EndsWith('.') &&
              !Regex.IsMatch(b.Id,@"^(con|aux|prn|nul|lpt[0-9]|com[0-9])([.]|$)") && Version.TryParse(b.Version,out _),"清单版本或作品标识无效");
        Check(b.Name is {Length: >=1 and <=64} && !b.Name.Contains("##") && !b.Name.Any(char.IsControl),"作品名无效");
        Check(b.Equipment is {} eq && eq.Slot.Valid(eq.Model,eq.Body),"模型编号需为 1–9999，主副手还需要 1–9999 的部件编号，其他槽位请留空");
        Check((b.Equipment.Slot==Slot.Standing)==(b.Stand!=null),"站姿工程需要对应的动作指纹");
        if(b.Stand!=null){
            b.Stand.Validate();
            Check(b.Equipment.Variant==null&&b.MareSignal==null&&b.Phase==Phase.Equip&&b.Model!=null,
                  "站姿工程应带独立模型并从进入站姿起播，不使用装备变体或旧版同步入口");
        }
        Check(b.Anchor=="n_root","当前整体挂点为 n_root");
        Check(b.Fps is >=1 and <=120 && b.LoopFrames is >=1 and <=432000 && Seconds is >=.1 and <=3600,"周期须在 0.1 秒至 1 小时之间");
        Check(b.Scale is >.0001f and <=20 && b.Offset.ToVector().Length()<=10 && b.Rotation.ToVector().Length()<=1440,"缩放、偏移或旋转超出范围");
        Check(b.Layers.Length<=12 && (b.Model!=null||b.Layers.Length>0),"需要模型或光效，每件作品最多加载 12 层");
        Check(b.Textures.Count<=256,"纹理映射数超过 256");
        var degrees=b.Rotation.ToVector()*(MathF.PI/180);
        Local=Matrix4x4.CreateScale(b.Scale)*Matrix4x4.CreateFromYawPitchRoll(degrees.Y,degrees.X,degrees.Z)*Matrix4x4.CreateTranslation(b.Offset.ToVector());
        using var signature=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        signature.AppendData(SHA256.HashData(raw));
        if(b.Model!=null){
            Check(b.Model.EndsWith(".glb",StringComparison.OrdinalIgnoreCase),"模型需要自包含 GLB");
            var data=files.Read(b.Model,96*1024*1024);
            signature.AppendData(SHA256.HashData(data));
            Rig=Glb.Read(data,allowFinish:b.Equipment.Slot!=Slot.Standing);
            Clip=Rig.FindClip(b.Animation);
            if(Clip!=null)Check(Clip.Duration<=Seconds+1.01/b.Fps,"动画长度大于作品周期");
        }
        GameFiles=new(StringComparer.OrdinalIgnoreCase);
        Paths=new(StringComparer.OrdinalIgnoreCase);
        Layers=new EffectLayer[b.Layers.Length];
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var kv in b.Textures.OrderBy(p=>p.Key,StringComparer.Ordinal)){
            Check(FileRule.IsMatch(kv.Key)&&!kv.Key.Contains("..") && kv.Key.StartsWith("vfx/texture/slotfx/",StringComparison.Ordinal) &&
                  kv.Key.EndsWith(".atex",StringComparison.Ordinal)&&kv.Value.EndsWith(".atex",StringComparison.OrdinalIgnoreCase),"仅支持专用 vfx/texture/slotfx/ 下的 ATEX");
            var digest=files.TextureDigest(kv.Value);
            signature.AppendData(digest);
            ResourceHashes[kv.Key]=Convert.ToHexStringLower(digest);
            Paths.Add(kv.Key,files.PathFor(kv.Value));
        }
        for(int index=0;index<Layers.Length;index++){
            var l=b.Layers[index];
            Check(l.Name is {Length: >=1 and <=48}&&!l.Name.Contains("##")&&!l.Name.Any(char.IsControl)&&names.Add(l.Name),"光效名称为空或重复");
            Check(l.StartFrame>=-b.Fps*10 && l.StartFrame<b.LoopFrames && l.RepeatFrames>=0 &&
                  (l.RepeatFrames==0||l.RepeatFrames>=Math.Max(1,b.Fps/2)&&l.RepeatFrames<=b.LoopFrames),"光效启动帧或重复周期不合法");
            int bone=-1;
            if(l.Target!="n_root"){
                Check(l.Follow==Follow.Point && l.Target.StartsWith("model/",StringComparison.Ordinal) && Rig!=null && l.StartFrame>=0,"模型骨骼挂点需要 point 模式并从模型出现后起播");
                bone=Rig!.RequireBone(l.Target[6..]);
            }
            if(l.Attached){
                Check(l.AttachmentId is >0 and <=255&&bone>=0&&l.StartFrame==0&&l.RepeatFrames==0&&l.RestartOnEnd&&
                    b.Stand==null&&b.Fps==30&&!l.File.StartsWith("game:",StringComparison.Ordinal),"原骨骼绑定需要整轮常驻的本地模型光效");
                int owner=Array.FindIndex(b.Layers,0,index,row=>row.File==l.File&&row.Follow==Follow.Actor);
                Check(owner>=0&&b.Layers[owner].StartFrame==0&&b.Layers[owner].RepeatFrames==0&&
                    !b.Layers.Take(index).Any(row=>row.File==l.File&&row.AttachmentId==l.AttachmentId),"挂点缺少同文件的角色层或重复");
                l.SourceLayer=owner;
                int first=0;
                foreach(var skin in Rig!.Skins){
                    int j=Array.IndexOf(skin.Joints,bone);
                    if(j>=0){
                        Check(Matrix4x4.Invert(skin.InverseBind[j],out var rest)&&FxMath.Safe(rest),"原挂点的绑定矩阵不可逆");
                        l.Joint=first+j;l.JointRest=rest;break;
                    }
                    first+=skin.Joints.Length;
                }
                Check(l.Joint>=0,"原始挂点必须是蒙皮骨架的一部分");
            }
            Check(l.File.EndsWith(".avfx",StringComparison.OrdinalIgnoreCase),"光效文件必须为 AVFX");
            string path;
            if(l.File.StartsWith("game:",StringComparison.Ordinal)){
                path=l.File[5..];
                Check(FileRule.IsMatch(path)&&!path.Contains("..")&&path.StartsWith("vfx/",StringComparison.Ordinal),"无效的游戏光效路径");
                GameFiles.Add(path);
            }else{
                var bytes=files.Read(l.File,24*1024*1024);
                var hash=SHA256.HashData(bytes);
                signature.AppendData(hash);
                path="vfx/common/eff/sfx"+Convert.ToHexStringLower(hash.AsSpan(0,14))+".avfx";
                Paths.TryAdd(path,files.PathFor(l.File));
                ResourceHashes[path]=Convert.ToHexStringLower(hash);
                foreach(string tex in Avfx.Check(bytes)) if(!Paths.ContainsKey(tex)) GameFiles.Add(tex);
            }
            Layers[index]=new EffectLayer(l,path,bone);
        }
        if(DirectSockets)Check(b.Layers.All(l=>l.RepeatFrames==0&&l.RestartOnEnd&&!l.NeedsWorldPosition)&&
            b.Layers.Where(l=>l.Attached).Select(l=>l.SourceLayer).Distinct().Count()==1,
            "直接挂点仅支持同一个道具文件与常驻层");
        PreRoll=Math.Max(0,-b.Layers.Select(l=>l.StartFrame).DefaultIfEmpty(0).Min());
        if(b.MareSignal is Signal proof){
            Check(!b.Equipment.Slot.ActorOnly(),"此槽位使用独立的 SlotFX 入口，请清除旧装备同步光效字段");
            Check(Regex.IsMatch(proof.GamePath,@"^chara/(accessory/a|equipment/e)[0-9]{4}/vfx/eff/v[ae][0-9]{4}\.avfx$") &&
               Regex.IsMatch(proof.Sha256,@"\A[a-fA-F0-9]{64}\z"),"同步凭证需要一份真实的装备光效及其 SHA-256");
            var expected=(int)b.Equipment.Slot>=5?$"chara/accessory/a{b.Equipment.Model:D4}/vfx/eff/va":$"chara/equipment/e{b.Equipment.Model:D4}/vfx/eff/ve";
            Check(proof.GamePath.StartsWith(expected,StringComparison.Ordinal),"装备光效与绑定的模型编号不匹配");
        }
        foreach(string name in Paths.Values)Track(name);
        Track(files.PathFor("effect.json"));
        Fingerprint=Convert.ToHexStringLower(signature.GetHashAndReset());
        Size=files.Total;
    }
}

internal sealed class PackageReader
{
    internal string Root {get;}
    internal long Total {get;private set;}
    internal PackageReader(string dir)
    {
        Root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if(!Directory.Exists(Root) || Root.StartsWith(@"\\",StringComparison.Ordinal) ||
           File.GetAttributes(Root).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("需要本地非链接的作品文件夹");
    }
    internal string PathFor(string relative)
    {
        if(string.IsNullOrWhiteSpace(relative)||relative.Length>180||relative.Contains(':')||relative.Contains('\\')||Path.IsPathRooted(relative))
            throw new InvalidDataException("需要包内相对路径 "+relative);
        var current=Root;
        foreach(string part in relative.Split('/')){
            if(part is "" or "." or ".." || part.EndsWith('.') || part.Trim()!=part || part.IndexOfAny(Path.GetInvalidFileNameChars())>=0)
                throw new InvalidDataException("作品路径无效 "+relative);
            current=Path.Combine(current,part);
            if(File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("拒绝作品内的文件链接");
        }
        return current;
    }
    private const long MaxSize=512L*1024*1024;
    internal byte[] TextureDigest(string relative){
        using var f=File.Open(PathFor(relative),FileMode.Open,FileAccess.Read,FileShare.Read);
        if(f.Length is <=80 or >24*1024*1024 || (Total+=f.Length)>MaxSize)throw new InvalidDataException("贴图或作品过大 "+relative);
        Span<byte> header=stackalloc byte[80];
        f.ReadExactly(header);
        uint fmt=BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        int w=BinaryPrimitives.ReadUInt16LittleEndian(header[8..]),h=BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
        int mip=header[14]&127;
        if(w is <=0 or >4096 || h is <=0 or >4096 || mip is <1 or >13 || header[15]>1 ||
           BinaryPrimitives.ReadUInt16LittleEndian(header[12..])!=1 ||
           (BinaryPrimitives.ReadUInt32LittleEndian(header)&0x03c00000u)!=0x00800000u)
            throw new InvalidDataException("需要单层二维 ATEX "+relative);
        long end=80;
        for(int i=0;i<mip;i++){
            long begin=BinaryPrimitives.ReadUInt32LittleEndian(header[(28+i*4)..]);
            int blocks=((w+3)/4)*((h+3)/4);
            int count=fmt switch{
                0x1450 or 0x1451 or 0x2250 or 0x2150 => w*h*4,
                0x2460 => w*h*8,
                0x2470 => w*h*16,
                0x1130 or 0x1131 => w*h,
                0x1440 or 0x1441 or 0x2140 => w*h*2,
                0x3420 or 0x6120 => blocks*8,
                0x3430 or 0x3431 or 0x6230 or 0x6330 or 0x6432 => blocks*16,
                _=>throw new InvalidDataException($"暂不支持 ATEX 格式 0x{fmt:X} "+relative)
            };
            if(begin<end||begin+count>f.Length)throw new InvalidDataException("ATEX 层越界 "+relative);
            end=begin+count;w=Math.Max(w>>1,1);h=Math.Max(h>>1,1);
        }
        f.Position=0;
        return SHA256.HashData(f);
    }
    internal byte[] Read(string relative,int limit)
    {
        using var f=File.Open(PathFor(relative),FileMode.Open,FileAccess.Read,FileShare.Read);
        if(f.Length>limit || f.Length==0 || (Total+=f.Length)>MaxSize)
            throw new InvalidDataException("文件为空或作品超出预算 "+relative);
        byte[] data=new byte[(int)f.Length];f.ReadExactly(data);return data;
    }
}
