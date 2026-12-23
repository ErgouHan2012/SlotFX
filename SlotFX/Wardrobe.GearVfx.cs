using SlotFX.Core;
using SlotFX.Footprints;

namespace SlotFX.Wardrobe;

// One selected ordinary equipment IMC row, one package, one AVFX. Never
// request a native AVFX handle or substitute another enabled mod's files.
internal sealed record GearVfx(Rig Rig,int Race,GearCue[] Cues,long Bytes,int Peak,int Triangles,bool Complete)
{
    internal const int MaxDraws=32,MaxTriangles=120000,MaxBytes=64<<20;
    internal const int MorphMode=1<<21;
    internal bool HasVisibleGeometry {get;init;}
    internal bool HasResidentModel=>Cues.Any(c=>c.ResidentModel);
    internal GearVfxPlayer CreatePlayer()=>new(this);

    internal static string Path(PartKey key,int id){
        if(id is <1 or >255||key.Effect||key.Old||!key.Slot.IsGear()||!key.Slot.Valid(key.Model,key.Body))return "";
        if(key.Slot.IsWeapon())
            return FormattableString.Invariant($"chara/weapon/w{key.Model:D4}/obj/body/b{key.Body:D4}/vfx/eff/vw{id:D4}.avfx");
        if(key.Slot<Slot.Ears||key.Slot==Slot.Facewear)
            return FormattableString.Invariant($"chara/equipment/e{key.Model:D4}/vfx/eff/ve{id:D4}.avfx");
        return FormattableString.Invariant($"chara/accessory/a{key.Model:D4}/vfx/eff/va{id:D4}.avfx");
    }
    internal static bool Candidate(LocalFiles files){
        if(files.Original!=null||files.VfxId<=0)return false;
        var path=Path(files.Key,files.VfxId);
        return path.Length!=0&&files.Paths.Contains(path,StringComparer.Ordinal);
    }
    private static bool ResourceId(string part,char type)=>part.Length==5&&part[0]==type&&
        part.AsSpan(1).IndexOfAnyExceptInRange('0','9')<0&&part.AsSpan(1).IndexOfAnyExcept('0')>=0;
    // The original archive reader may supply only a character skeleton's
    // own EID, or a valid ATEX dependency. Never pass it a package AVFX.
    internal static bool Asset(string path){
        if(!LocalFiles.GamePath(path))return false;
        if(path.EndsWith(".atex",StringComparison.Ordinal))return Texture(path);
        const string human="chara/human/c";
        return path.StartsWith(human,StringComparison.Ordinal)&&path.Length>human.Length+4&&
            int.TryParse(path.AsSpan(human.Length,4),out int race)&&ValidRace(race)&&path==FootMarkers.Path(race);
    }
    internal static bool ValidRace(int race)=>race is >=101 and <=1801&&race%100==1;
    internal static bool Texture(string path){
        if(path.Length is <10 or >192||!LocalFiles.GamePath(path)||!path.EndsWith(".atex",StringComparison.Ordinal)||
            path.Contains("/.",StringComparison.Ordinal)||path.Contains("./",StringComparison.Ordinal)||
            path.Any(c=>c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '/' or '_' or '-' or '.')))return false;
        if(path.StartsWith("vfx/",StringComparison.Ordinal))
            return !path.StartsWith("vfx/texture/sfp1/",StringComparison.Ordinal)&&
                !path.StartsWith(PenFormat.Short,StringComparison.Ordinal);
        var p=path.Split('/');
        return p[0]=="chara"&&
            (p.Length==9&&p[1]=="weapon"&&ResourceId(p[2],'w')&&p[3]=="obj"&&p[4]=="body"&&ResourceId(p[5],'b')&&
               p[6]=="vfx"&&p[7]=="texture"||
             p.Length==6&&(p[1]=="equipment"&&ResourceId(p[2],'e')||p[1]=="accessory"&&ResourceId(p[2],'a'))&&
               p[3]=="vfx"&&p[4]=="texture");
    }

    internal static GearVfx? Load(LocalFiles files,int race,Func<string,byte[]?>? vanilla,
            CancellationToken token,out string reason){
        token.ThrowIfCancellationRequested();
        reason="";
        if(!Candidate(files))return null;
        try{
            if(!ValidRace(race))throw new InvalidDataException("装备光效需要有效体型");
            var entry=files.FileFor(Path(files.Key,files.VfxId),12<<20);
            var assets=new GearVfxAssets(files,race,vanilla,token);
            var work=Avfx.ReadGear(entry.Read(),assets,race,token,out reason);
            token.ThrowIfCancellationRequested();
            return work;
        }catch(Exception e)when(e is not (OperationCanceledException or OutOfMemoryException)){
            reason=e is InvalidDataException?e.Message:"无法读取所选装备的光效资源";
            return null;
        }
    }
}

// Kept only on the outfit worker. Compiled cues retain numeric data, pixels
// and bone names, never the mod index, game data callback or file handles.
internal sealed class GearVfxAssets(LocalFiles files,int race,Func<string,byte[]?>? vanilla,CancellationToken token)
{
    private readonly Dictionary<string,RawPixels> textures=new(StringComparer.Ordinal);
    private readonly HashSet<string> attemptedTextures=new(StringComparer.Ordinal);
    private readonly Dictionary<int,GearSocket> sockets=[];
    private byte[]? points;
    private bool attempted;
    private long encoded,decoded;
    internal bool Reduced {get;private set;}
    internal HashSet<string> HalfMaps {get;}=new(StringComparer.Ordinal);
    internal RawPixels Image(string name){
        token.ThrowIfCancellationRequested();
        if(textures.TryGetValue(name,out var ready))return ready;
        // A failed decode counts too. Otherwise each rejected layer can
        // force a repeated read/validation of the same large bad texture.
        if(attemptedTextures.Count>=32||!GearVfx.Texture(name)||!attemptedTextures.Add(name))
            throw new InvalidDataException("装备光效贴图路径或数量异常");
        if(encoded>=GearVfx.MaxBytes||decoded>=GearVfx.MaxBytes)
            throw new InvalidDataException("装备光效贴图预算不足");
        var file=files.Resolve(name,FootprintFormat.MaxTexture,out var original);
        if(!GearVfx.Texture(original))throw new InvalidDataException("装备光效贴图交换越界");
        if(file is {} local&&local.Length>4<<20&&LargeColor(local) is {} smaller){
            textures.Add(name,smaller);return smaller;
        }
        if(file is {} next&&encoded+next.Length>GearVfx.MaxBytes)throw new InvalidDataException("装备光效贴图文件总量超限");
        var raw=file?.Read()??vanilla?.Invoke(original)??throw new InvalidDataException("缺少装备光效贴图");
        if((encoded+=raw.Length)>GearVfx.MaxBytes||raw.Length>FootprintFormat.MaxTexture)
            throw new InvalidDataException("装备光效贴图文件总量超限");
        FootprintFormat.CheckTexture(raw,false);
        var d=new PackedData(raw);
        int w=d.U16(8),h=d.U16(10),size=checked(w*h*4);
        if(w>2048||h>2048||(decoded+=size)>GearVfx.MaxBytes)throw new InvalidDataException("装备光效贴图解码超限");
        uint format=d.U32(4);
        RawPixels image;
        if(format is 0x1450 or 0x2250){
            int at=d.Size(28);
            if(format==0x2250){
                for(int i=at;i<at+size;i+=2){
                    if(((i-at)&65535)==0)token.ThrowIfCancellationRequested();
                    float f=d.Half(i);
                    if(!float.IsFinite(f)||MathF.Abs(f)>16)throw new InvalidDataException("装备光效扰动数据无效");
                }
                HalfMaps.Add(name);
            }
            image=new(w,h,raw.AsSpan(at,size).ToArray());
        }else{
            if(w>1024||h>1024||format is not (0x1130 or 0x1131 or 0x1451 or 0x3420 or 0x3430 or 0x3431 or 0x6432))
                throw new InvalidDataException("装备光效贴图格式不支持");
            using var stream=new MemoryStream(raw,false);
            image=EquipmentTextures.Decode(stream);
        }
        textures.Add(name,image);return image;
    }

    // A multi-layer ring can contain several full 2k BGRA mip chains.
    // Read one authored mip directly instead of allocating all of them.
    // Validate every level against the same open stream before seeking.
    private RawPixels? LargeColor(Game.PenFile file){
        using var stream=File.Open(file.Path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(stream.Length!=file.Length||!file.Current())throw new InvalidDataException("装备光效贴图已变化");
        byte[] header=new byte[80];stream.ReadExactly(header);
        var d=new PackedData(header);int width=d.U16(8),height=d.U16(10),levels=d.Byte(14)&127;
        if(d.U32(4)!=0x1450||levels<2||Math.Max(width,height)<=1024)return null;
        if(width is <1 or >2048||height is <1 or >2048||levels>13||
            levels>BitOperations.Log2((uint)Math.Max(width,height))+1||d.Byte(15)>1||d.U16(12)!=1||
            (d.U32(0)&0x03c00000u)!=0x00800000u)throw new InvalidDataException("装备光效贴图格式无效");
        long end=80;
        for(int i=0;i<levels;i++){
            int from=d.Size(28+4*i);end=from>=end?(long)from+width*height*4L:long.MaxValue;
            if(end>file.Length)throw new InvalidDataException("装备光效贴图缩小层越界");
            width=Math.Max(1,width/2);height=Math.Max(1,height/2);
        }
        width=Math.Max(1,d.U16(8)/2);height=Math.Max(1,d.U16(10)/2);
        int length=width*height*4;
        if(encoded+length>GearVfx.MaxBytes||decoded+length>GearVfx.MaxBytes)
            throw new InvalidDataException("装备光效贴图预算不足");
        encoded+=length;decoded+=length;
        var pixels=new byte[length];
        stream.Position=d.Size(32);stream.ReadExactly(pixels);
        if(!file.Current())throw new InvalidDataException("装备光效贴图已变化");
        Reduced=true;
        return new RawPixels(width,height,pixels);
    }

    internal GearSocket Socket(int id){
        if(id==0)return new(null,Matrix4x4.Identity);
        if(sockets.TryGetValue(id,out var result))return result;
        token.ThrowIfCancellationRequested();
        if(!attempted){
            attempted=true;
            // Weapon EIDs are embedded in the selected MDL. A replacement
            // can have a different parent bone even with the same EID.
            if(files.Key.Slot.IsWeapon()){
                var key=files.Key;
                var model=FormattableString.Invariant($"chara/weapon/w{key.Model:D4}/obj/body/b{key.Body:D4}/model/w{key.Model:D4}b{key.Body:D4}.mdl");
                points=ReadTable(model,24<<20);
            }else points=ReadTable(FootMarkers.Path(race),16+64*2048);
        }
        if(points==null)throw new InvalidDataException("缺少装备挂点表");
        result=files.Key.Slot.IsWeapon()?GearSocket.Weapon(points,id):GearSocket.Human(points,id);
        sockets.Add(id,result);return result;
    }
    private byte[]? ReadTable(string path,int maximum){
        if(files.Resolve(path,maximum,out string target) is {} file)return file.Read();
        // A package swap can supply its own MDL/EID, but cannot redirect
        // the original archive callback to a different race or weapon.
        if(target!=path)throw new InvalidDataException("不读取其他角色或武器的挂点表");
        var data=vanilla?.Invoke(path);
        if(data?.Length>maximum)throw new InvalidDataException("挂点表过大");
        return data;
    }
}

internal readonly record struct GearSocket(string? Bone,Matrix4x4 Local)
{
    internal int Eid {get;init;}
    internal bool Adjustable(bool weapon)=>weapon||Bone is not (null or "n_root");
    private static GearSocket Create(string name,PackedData data,int offset,bool degrees){
        if(name.Length is <1 or >63||name.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='_'))
            throw new InvalidDataException("挂点骨骼名无效");
        Vector3 Read(int at)=>new(data.Float(at),data.Float(at+4),data.Float(at+8));
        var p=Read(offset);var r=Read(offset+12)*(degrees?MathF.PI/180:1);
        if(!float.IsFinite(p.LengthSquared()+r.LengthSquared())||p.LengthSquared()>256||r.LengthSquared()>256)
            throw new InvalidDataException("挂点坐标无效");
        var local=Matrix4x4.CreateRotationX(r.X)*Matrix4x4.CreateRotationY(r.Y)*Matrix4x4.CreateRotationZ(r.Z)*
            Matrix4x4.CreateTranslation(p);
        return new(name,local);
    }
    internal static GearSocket Human(byte[] raw,int id){
        if(id<=0||raw.Length<16||!raw.AsSpan().StartsWith("die\0"u8)||!raw.AsSpan(4).StartsWith("2101"u8))
            throw new InvalidDataException("角色挂点表版本不支持");
        var d=new PackedData(raw);int count=d.Size(8);
        if(count is <1 or >2048||raw.Length!=16+64*count)throw new InvalidDataException("角色挂点表长度无效");
        GearSocket? found=null;
        for(int i=0;i<count;i++){
            int at=16+i*64;
            if(d.U32(at+32)!=id)continue;
            if(found!=null)throw new InvalidDataException("角色挂点编号重复");
            found=Create(d.Text(at,32,0),d,at+36,false) with{Eid=id};
        }
        return found??throw new InvalidDataException("角色没有指定挂点 "+id);
    }
    internal static GearSocket Weapon(byte[] raw,int id){
        var d=new PackedData(raw);d.Bounds(0,68);
        int declarations=d.U16(12);
        if(id<=0||d.Byte(0) is not (5 or 6)||declarations is <1 or >512)
            throw new InvalidDataException("武器模型没有可用的挂点表");
        int strings=68+136*declarations+8;d.Bounds(strings-8,8);
        int size=d.Size(strings-4);d.Bounds(strings,size);
        int header=strings+size;d.Bounds(header,56);
        int count=d.U16(header+24);
        if(count is <1 or >256)throw new InvalidDataException("武器挂点数量无效");
        d.Bounds(header+56,32*count);
        GearSocket? found=null;
        for(int i=0;i<count;i++){
            int at=header+56+i*32;
            if(d.U32(at)!=id)continue;
            if(found!=null)throw new InvalidDataException("武器挂点编号重复");
            found=Create(d.Text(strings,size,d.Size(at+4)),d,at+8,true) with{Eid=id};
        }
        return found??throw new InvalidDataException("武器没有指定挂点 "+id);
    }
}

