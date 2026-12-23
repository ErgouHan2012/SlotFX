using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

// Resolves within exactly one mod. Missing vanilla materials may come from
// the original game archives, never from a different mod or a global alias.
internal sealed partial class LocalFiles(string folder,PartKey key,int variant)
{
    private readonly Dictionary<string,string> paths=new(StringComparer.Ordinal), swaps=new(StringComparer.Ordinal);
    internal readonly PartKey Key=key;
    internal bool LightOnly {get;init;}
    internal ulong? Eqp;
    internal int Mask {get;private set;}=1023;
    internal int Material {get;private set;}=Math.Max(1,variant);
    internal int VfxId {get;private set;}=-1;
    internal int ImcRow {get;private set;}=1;
    internal IEnumerable<string> Paths=>paths.Keys.Concat(swaps.Keys);
    private readonly Dictionary<int,(Visibility Rule,bool Control)> maskById=[];
    private int defaultMask=1023;
    internal int MaskFor(int id)=>maskById.TryGetValue(id,out var row)?row.Rule.Mask&1023:defaultMask;
    internal HashSet<string>? Inputs;
    internal Func<string,PenFile?>? PreferredMaterials;
    internal Func<string,PenFile?>? Repair;
    internal readonly Dictionary<string,string> UsedRepairs=new(StringComparer.Ordinal);
    internal PenFile? RepairMissing(string name){
        if(Repair?.Invoke(name) is not {} file)return null;
        UsedRepairs[MaterialRepair.Id(name)]=name;
        return file;
    }
    internal string? MaterialPath(string model,string name,int id,out string expected){
        string prefix=model[..model.LastIndexOf("/model/",StringComparison.Ordinal)];
        expected=name.StartsWith("chara/",StringComparison.Ordinal)?name:$"{prefix}/material/v{id:D4}/{name}";
        if(paths.ContainsKey(expected)||swaps.ContainsKey(expected))return expected;
        // Some creators reuse a base-race material on a race-specific mesh.
        // Prefer the selected set even when its cNNNN differs from the MDL.
        bool human=name.StartsWith("mt_c",StringComparison.Ordinal)&&name.Length>9;
        string suffix="/"+name,tail=human?name[8..]:"",root=prefix+"/material/",version=$"/v{id:D4}/";
        return Paths.Where(k=>k.EndsWith(suffix,StringComparison.Ordinal)
                ||(human&&k.StartsWith(root,StringComparison.Ordinal)&&k.EndsWith(tail,StringComparison.Ordinal)))
            .OrderByDescending(k=>k.StartsWith(root,StringComparison.Ordinal))
            .ThenByDescending(k=>k.Contains(version,StringComparison.Ordinal))
            .ThenByDescending(k=>k.EndsWith(suffix,StringComparison.Ordinal))
            .ThenBy(k=>k,StringComparer.Ordinal).FirstOrDefault();
    }
    internal int[] Variants(){
        if(Key.Effect)return [];
        string root=Key.Slot.IsWeapon()?$"chara/weapon/w{Key.Model:D4}/obj/body/b{Key.Body:D4}":
            (int)Key.Slot<5?$"chara/equipment/e{Key.Model:D4}":$"chara/accessory/a{Key.Model:D4}";
        string prefix=root+"/material/v";
        var result=new SortedSet<int>();
        foreach(var path in Paths){
            if(!path.StartsWith(prefix,StringComparison.Ordinal)||path.Length<=prefix.Length+5||
                path[prefix.Length+4]!='/'||!path.EndsWith(".mtrl",StringComparison.Ordinal))continue;
            if(int.TryParse(path.AsSpan(prefix.Length,4),out int n)&&n is >=1 and <=255)result.Add(n);
        }
        return result.ToArray();
    }
    internal void SetMask(Visibility rule,bool control=false){
        if(!rule.Applies(Key))return;
        explicitMask|=rule.Variant==0||rule.Variant==Math.Max(1,variant);
        int m=rule.Mask&1023;
        if(rule.Variant==0){defaultMask=m;maskById.Clear();}
        else if(rule.Variant is >=1 and <=255)maskById[rule.Variant]=(rule,control);
        if(rule.Variant!=0&&rule.Variant!=Math.Max(1,variant))return;
        onlyAttributes=rule.OnlyAttributes;
        Mask=m;
        ImcRow=Math.Max(1,rule.Variant);
        if(rule.VfxId is >=0 and <=255)VfxId=rule.VfxId;
        if(variant==0&&rule.Material is >=1 and <=255)Material=rule.Material;
    }
    internal void Merge(ModData data){
        MergeSockets(data);
        foreach(var (name,value) in data.Swaps){paths.Remove(name);swaps[name]=ModLibrary.Game(value);}
        foreach(var (name,value) in data.Files){swaps.Remove(name);paths[name]=value;}
        // Within the same option an exact entry wins over the fallback,
        // regardless of JSON ordering. A later option still takes priority.
        foreach(var rule in data.Masks)if(rule.Variant==0)SetMask(rule);
        foreach(var rule in data.Masks)if(rule.Variant!=0)SetMask(rule);
        foreach(var p in data.Policies)if(p.Applies(Key))Eqp=p.Flags;
    }
    internal static bool GamePath(string path){
        return path.Length is >4 and <=256&&(path.StartsWith("chara/",StringComparison.Ordinal)||
               path.StartsWith("vfx/",StringComparison.Ordinal)||path.StartsWith("common/",StringComparison.Ordinal))
            &&!path.Contains("..",StringComparison.Ordinal)&&!path.Contains("//",StringComparison.Ordinal)
            &&path.All(c=>c is >= 'a' and <= 'z' or >= '0' and <= '9' or '/' or '.' or '_' or '-' or '#' or '{' or '}');
    }
    internal static string ResolveChild(string root,string relative){
        if(relative.Length is 0 or >768||Path.IsPathRooted(relative)||relative.IndexOfAny(['\0',':','*','?','"','<','>','|'])>=0)
            throw new InvalidDataException("模组资源路径不合法");
        string path=root;
        if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("请使用普通模组文件夹");
        foreach(string part in relative.Split(['\\','/'])){
            if(part is "" or "." or ".."||part[^1] is ' ' or '.')throw new InvalidDataException("模组路径越界");
            path=Path.Combine(path,part);
            if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new InvalidDataException("不读取模组链接");
        }
        return path;
    }
    internal PenFile? Resolve(string gamePath,int limit,out string vanilla){
        string path=ModLibrary.Game(gamePath);
        for(int step=0;step<=16;step++){
            if(!GamePath(path))throw new InvalidDataException("游戏资源路径不合法");
            Inputs?.Add(path);
            if(!swaps.TryGetValue(path,out var target))break;
            if(step==16||Path.GetExtension(target)!=Path.GetExtension(path))throw new InvalidDataException("模组文件交换无效");
            path=target;
        }
        vanilla=path;
        if(!paths.TryGetValue(path,out string? source))return null;
        var file=PenFile.From(ResolveChild(folder,source),limit);
        return file??throw new InvalidDataException("模组文件缺失或过大 "+Path.GetFileName(gamePath));
    }
    internal PenFile FileFor(string path,int limit)=>Resolve(path,limit,out _)??throw new FileNotFoundException("模组内缺少 "+Path.GetFileName(path));
    internal byte[]? Read(string path,int limit,Func<string,byte[]?>? original=null){
        if(Resolve(path,limit,out var vanilla) is {} file)return file.Read();
        var bytes=original?.Invoke(vanilla);
        if(bytes!=null&&bytes.Length>limit)throw new InvalidDataException("资源过大");
        return bytes;
    }
    internal static int[] Candidates(int race)=>race switch{
        1101=>[1101,101,1201],
        1201=>[1201,1101,101],
        1501=>[1501,901,101],
        _=>[race,race/100%2==0?201:101,101]
    };
    internal string PickModel(int race,RaceMap? map=null){
        if(Original!=null)return PickGameModel(race,map);
        var available=new Dictionary<int,string>();
        foreach(string name in Paths){
            if(!ModLibrary.Part(name,out var part,out int id))continue;
            if(Key.Slot.IsWeapon()&&part.Slot==Slot.MainHand&&!part.Effect&&Key.Model==part.Model&&Key.Body==part.Body)
                return name;
            if(Key==part)available[id]=name;
        }
        // Follow the ordinary equipment fallback by sex. Prefer an exact
        // race model and the usual Midlander base before trying unisex data.
        var candidates=Candidates(race);
        string? firstMissing=null;
        foreach(int r in map?.Ancestors(race).Concat(candidates)??candidates){
            if(!available.TryGetValue(r,out var match))continue;
            // If a creator removed a race-specific file from the package,
            // fall back only along the same actor's legal race chain.
            if(available.Count<2||!MissingLocalFile(match))return match;
            firstMissing??=match;
        }
        if(firstMissing!=null)return firstMissing;
        if(race==0&&available.Count>0)return available.OrderBy(a=>a.Key).First().Value;
        throw new InvalidDataException(available.Count==0?"所选选项未包含这件装备":"没有适用当前体型的模型");
    }
}
