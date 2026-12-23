using System.Text.RegularExpressions;
using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

// The index is built from metadata only. Never enumerate resolved Penumbra
// paths: those paths have already lost all but the winning mod in a conflict.
internal static class ModLibrary
{
    private static readonly Regex GearPath=new(
        @"\Achara/(equipment|accessory)/([ea])([0-9]{4})/model/c([0-9]{4})\2\3_(met|top|glv|dwn|sho|ear|nek|wrs|rir|ril)\.mdl\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex ActorPath=new(
        @"\Avfx/common/eff/slotfx3s([0-9]{2})m([0-9]{4})(?:b([0-9]{4}))?\.avfx\z",RegexOptions.CultureInvariant);
    private static readonly Regex WeaponPath=new(
        @"\Achara/weapon/w([0-9]{4})/obj/body/b([0-9]{4})/model/w\1b\2\.mdl\z",RegexOptions.CultureInvariant);
    private static readonly Regex OldPath=new(
        @"\Achara/(?:equipment|accessory)/[ea]([0-9]{4})/vfx/eff/v[ea]0(23[2-9]|24[01])\.avfx\z",RegexOptions.CultureInvariant);
    private static readonly string[] Codes=["met","top","glv","dwn","sho","ear","nek","wrs","rir","ril"];
    private static readonly string[] Names=["Head","Body","Hands","Legs","Feet","Ears","Neck","Wrists","RFinger","LFinger"];
    internal static string ApiSlot(Slot s)=>Names[(int)s];
    internal static string Game(string key)=>key.Replace('\\','/').ToLowerInvariant();
    internal static bool Part(string path,out PartKey key,out int race){
        key=default;race=0;
        if(path.EndsWith(".mdl",StringComparison.Ordinal)){
            if(path.StartsWith("chara/weapon/",StringComparison.Ordinal)){
                var w=WeaponPath.Match(path);
                if(!w.Success)return false;
                key=new(Slot.MainHand,ushort.Parse(w.Groups[1].Value),ushort.Parse(w.Groups[2].Value),false);
                return key.Slot.Valid(key.Model,key.Body);
            }
            var m=GearPath.Match(path);
            if(!m.Success)return false;
            Slot slot=(Slot)Array.IndexOf(Codes,m.Groups[5].Value);
            ushort id=ushort.Parse(m.Groups[3].Value);
            bool accessory=(int)slot>=5;
            if(!slot.Valid(id,0)||accessory!=(m.Groups[2].Value=="a")||accessory!=(m.Groups[1].Value=="accessory"))return false;
            race=int.Parse(m.Groups[4].Value);key=new(slot,id,0,false);
            return race!=0;
        }
        if(!path.EndsWith(".avfx",StringComparison.Ordinal))return false;
        var match=ActorPath.Match(path);
        if(match.Success){
            Slot slot=(Slot)int.Parse(match.Groups[1].Value);
            ushort id=ushort.Parse(match.Groups[2].Value),body=match.Groups[3].Success?ushort.Parse(match.Groups[3].Value):(ushort)0;
            // This is a local SlotFX entry. Standing props carry an explicit
            // pose number and hold bone and never become equipment slots.
            if(!slot.Valid(id,body))return false;
            key=new(slot,id,body,true);
            return path==key.Entry;
        }
        match=OldPath.Match(path);
        if(match.Success){
            ushort id=ushort.Parse(match.Groups[1].Value);
            for(int i=0;i<10;i++){
                if(id==0||path!=PenFormat.RootPath((Slot)i,id))continue;
                key=new((Slot)i,id,0,true,true);return true;
            }
        }
        return false;
    }
    internal static ModIndex Scan(string directory,CancellationToken token=default){
        string root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if(!Path.IsPathFullyQualified(directory)||root.StartsWith('\\')||!Directory.Exists(root))
            throw new DirectoryNotFoundException("请检查模组目录");
        if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))throw new IOException("不读取模组目录链接");
        int scanned=0,skipped=0;
        var parts=new List<ModPart>();
        var prints=new List<Footprints.FootSource>();
        var skins=new List<LocalMod>();
        var resources=new List<LocalMod>();
        var packages=new List<LocalMod>();
        foreach(string folder in Directory.EnumerateDirectories(root)){
            token.ThrowIfCancellationRequested();
            string meta=Path.Combine(folder,"meta.json");
            if(!File.Exists(meta))continue;
            scanned++;
            try{
                if(File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))throw new IOException();
                var mod=ReadMod(folder,meta,token);
                packages.Add(mod);
                if(mod.Groups.SelectMany(g=>g.Options.Select(o=>o.Files).Concat(g.Combinations??[])).Prepend(mod.Base)
                    .Any(d=>d.Files.Keys.Concat(d.Swaps.Keys).Any(k=>k.EndsWith(".mtrl",StringComparison.Ordinal)||k.EndsWith(".tex",StringComparison.Ordinal)))||
                    SocketFallback.OffersBranch(mod))
                    resources.Add(mod);
                // SFP1 works have no MDL, and never create a synthetic equipment key.
                prints.AddRange(Footprints.FootSource.Index(mod));
                if(mod.Groups.SelectMany(g=>g.Options.Select(o=>o.Files).Concat(g.Combinations??[])).Prepend(mod.Base)
                    .Any(d=>d.Files.Keys.Any(p=>p.EndsWith(".mtrl",StringComparison.Ordinal)&&SkinFiles.Accept(p))))skins.Add(mod);
                var keys=mod.Base.Parts.Concat(mod.Groups.SelectMany(g=>g.Options).SelectMany(o=>o.Files.Parts))
                    .Concat(mod.Groups.SelectMany(g=>g.Combinations??[]).SelectMany(o=>o.Parts)).Distinct().ToArray();
                foreach(var key in keys){
                    if(key.Old&&!mod.Base.Files.Keys.Concat(mod.Groups.SelectMany(g=>g.Options).SelectMany(o=>o.Files.Files.Keys))
                            .Any(t=>t.StartsWith(PenFormat.Prefix,StringComparison.Ordinal)))continue;
                    parts.Add(new(mod,key));
                }
                parts.AddRange(GearEntries.Discover(mod,keys));
            }catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
                    or ArgumentException or OverflowException or InvalidOperationException){skipped++;}
        }
        return new ModIndex(root,parts.OrderBy(p=>p.Mod.Name,StringComparer.OrdinalIgnoreCase)
            .ThenBy(p=>p.Mod.Id,StringComparer.Ordinal).ThenBy(p=>p.Key.Slot).ThenBy(p=>p.Key.Model)
            .ThenBy(p=>p.Key.Effect).ToArray(),scanned,skipped,prints.OrderBy(s=>s.Mod.Name,StringComparer.OrdinalIgnoreCase)
                .ThenBy(s=>s.Key,StringComparer.Ordinal).ToArray(),skins.OrderBy(s=>s.Name,StringComparer.OrdinalIgnoreCase).ToArray()){
            Resources=resources.OrderBy(m=>m.Name,StringComparer.OrdinalIgnoreCase).ToArray(),
            Skeletons=packages.Where(SocketFallback.Offers).OrderBy(m=>m.Name,StringComparer.OrdinalIgnoreCase).ToArray(),
            Packages=packages.OrderBy(m=>m.Name,StringComparer.OrdinalIgnoreCase).ThenBy(m=>m.Id,StringComparer.Ordinal).ToArray()
        };
    }

    private static JsonDocument ReadJson(string path){
        var file=PenFile.From(path,8<<20)??throw new InvalidDataException("模组信息不可用");
        var bytes=file.Read();
        int bom=bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)?3:0;
        return JsonDocument.Parse(bytes.AsMemory(bom),new(){MaxDepth=32,AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip});
    }
    private static JsonElement Get(this JsonElement obj,string name)=>obj.ValueKind==JsonValueKind.Object
        &&obj.TryGetProperty(name,out var val)?val:default;
    private static string Text(this JsonElement obj,string name,string fallback=""){
        var raw=obj.Get(name);
        if(raw.ValueKind!=JsonValueKind.String)return fallback;
        var s=raw.GetString()!.Replace('\0',' ').Replace('\r',' ').Replace('\n',' ').Trim();
        return s.Length==0?fallback:s[..Math.Min(220,s.Length)];
    }
    private static int Int(this JsonElement obj,string name,int fallback=0)=>obj.Get(name) is {ValueKind:JsonValueKind.Number} e
        &&e.TryGetInt32(out int n)?n:fallback;
    private static IEnumerable<JsonElement> List(this JsonElement obj,string name){
        if(obj.Get(name) is {ValueKind:JsonValueKind.Array} a)foreach(var entry in a.EnumerateArray())yield return entry;
    }
    private static string Identity(JsonElement element,string field,int number){
        if(Guid.TryParse(element.Text(field),out var id)&&id!=Guid.Empty)return id.ToString("N");
        return number.ToString()+"-"+PenFormat.Hex(Encoding.UTF8.GetBytes(element.Text("Name")))[..16];
    }
    internal static LocalMod ReadMetadata(string folder,CancellationToken token)=>ReadMod(folder,Path.Combine(folder,"meta.json"),token);
    private static LocalMod ReadMod(string folder,string meta,CancellationToken token){
        using var doc=ReadJson(meta);
        var obj=doc.RootElement;
        string leaf=Path.GetFileName(folder);
        // A folder can be copied with the *same* Identifier. Keep both selectable.
        string id=Guid.TryParse(obj.Text("Identifier"),out var guid)&&guid!=Guid.Empty
            ?guid.ToString("N")+":" : "legacy:";
        id+=leaf.ToLowerInvariant();
        var groups=new List<ModGroup>();
        ModData data;
        if(obj.Get("DefaultData").ValueKind==JsonValueKind.Object||obj.Get("Groups").ValueKind==JsonValueKind.Array||obj.Int("FileVersion")>=4){
            data=Data(obj.Get("DefaultData"));
            foreach(var g in obj.List("Groups")){
                token.ThrowIfCancellationRequested();
                if(groups.Count>=256)throw new InvalidDataException();
                if(Group(g,groups.Count) is {} next)groups.Add(next);
            }
        }else{
            string file=Path.Combine(folder,"default_mod.json");
            using var baseDoc=File.Exists(file)?ReadJson(file):null;
            data=Data(baseDoc?.RootElement??default);
            foreach(var name in Directory.EnumerateFiles(folder,"group_*.json").Order(StringComparer.OrdinalIgnoreCase)){
                token.ThrowIfCancellationRequested();
                if(groups.Count>=256)throw new InvalidDataException();
                using var group=ReadJson(name);
                if(Group(group.RootElement,groups.Count) is {} next)groups.Add(next);
            }
        }
        if(groups.DistinctBy(g=>g.Id).Count()!=groups.Count)throw new InvalidDataException("重复的选项组");
        return new(id,obj.Text("Name",leaf),folder,obj.Text("Author"),data,groups.ToArray());
    }
    private static ModGroup? Group(JsonElement g,int index){
        string kind=g.Text("Type","Single").ToLowerInvariant();
        if(kind is not ("single" or "multi" or "combining" or "imc"))return null;
        var options=g.List("Options").Select((o,n)=>new ModOption(Identity(o,"Id",n),o.Text("Name",$"#{n+1}"),
            o.Int("Priority"),Data(o),o.Int("AttributeMask")){
                DisablesImc=kind=="imc"&&o.Get("IsDisableSubMod").ValueKind==JsonValueKind.True}).ToArray();
        if(options.Length==0)return null;
        if(options.Length>(kind=="single"?4096:128)||options.DistinctBy(o=>o.Id).Count()!=options.Length)throw new InvalidDataException();
        Visibility? imc=kind=="imc"?Mask(g.Get("Identifier"),g.Get("DefaultEntry")):null;
        if(kind=="imc"&&imc==null)return null;
        if(imc!=null&&g.Get("AllVariants").ValueKind==JsonValueKind.True)imc=imc with{Variant=0};
        if(imc!=null&&g.Get("OnlyAttributes").ValueKind==JsonValueKind.True)imc=imc with{OnlyAttributes=true};
        var combo=kind=="combining"?g.List("DataContainers").Select(Data).ToArray():null;
        if(combo!=null&&options.Length>16)throw new InvalidDataException();
        ulong def=g.Get("DefaultSettings") is {ValueKind:JsonValueKind.Number} val&&val.TryGetUInt64(out ulong num)?num:0;
        return new(Identity(g,"Id",index),g.Text("Name",$"#{index+1}"),g.Int("Priority"),kind!="single",def,options,imc,combo);
    }
    private static Visibility? Mask(JsonElement id,JsonElement entry){
        int model=id.Int("PrimaryId"),slot=Array.IndexOf(Names,id.Text("EquipSlot"));
        if(model is <1 or >9999)return null;
        int body=0;
        if(id.Text("ObjectType").Equals("Weapon",StringComparison.OrdinalIgnoreCase)){
            // The IMC is shared by both hands. Its secondary id selects bNNNN,
            // independent of which hand the player chooses to wear it on.
            body=id.Int("SecondaryId");
            if(body is <1 or >9999)return null;
            slot=(int)Slot.MainHand;
        }else if(slot<0)return null;
        int effect=entry.Int("VfxId",-1);
        return new(new((Slot)slot,(ushort)model,(ushort)body,false),entry.Int("AttributeMask",1023),id.Int("Variant"),entry.Int("MaterialId",1)){
            VfxId=effect is >=0 and <=255?effect:-1
        };
    }
    private static ModData Data(JsonElement o){
        var parts=new HashSet<PartKey>();
        var masks=new List<Visibility>();
        List<EquipmentPolicy>? policies=null;
        foreach(var x in o.List("Manipulations")){
            if(x.Text("Type").Equals("Eqp",StringComparison.OrdinalIgnoreCase)){
                var p=x.Get("Manipulation");
                int slot=Array.IndexOf(Names,p.Text("Slot")),set=p.Int("SetId");
                if(slot is >=0 and <=4&&set is >=1 and <=9999&&p.Get("Entry") is {ValueKind:JsonValueKind.Number} value&&
                   value.TryGetUInt64(out var flags))
                    (policies??=[]).Add(new((Slot)slot,(ushort)set,flags));
                continue;
            }
            if(!x.Text("Type").Equals("Imc",StringComparison.OrdinalIgnoreCase))continue;
            var v=x.Get("Manipulation");
            if(Mask(v,v.Get("Entry")) is {} mask)masks.Add(mask);
        }
        Dictionary<string,string> Map(string field){
            var map=new Dictionary<string,string>(StringComparer.Ordinal);
            if(o.Get(field) is not {ValueKind:JsonValueKind.Object} entries)return map;
            foreach(var kv in entries.EnumerateObject()){
                if(kv.Value.ValueKind!=JsonValueKind.String||kv.Name.Length>260)continue;
                string k=Game(kv.Name);
                if(!k.StartsWith("chara/",StringComparison.Ordinal)&&!k.StartsWith("vfx/",StringComparison.Ordinal)
                    &&!k.StartsWith("common/",StringComparison.Ordinal))continue;
                if(Part(k,out var part,out _)){
                    parts.Add(part);
                    if(!part.Effect&&part.Slot==Slot.MainHand)parts.Add(part with{Slot=Slot.OffHand});
                }
                map[k]=kv.Value.GetString()!;
            }
            return map;
        }
        return new(Map("Files"),Map("FileSwaps"),masks.ToArray(),parts){
            Policies=policies?.ToArray()??[],Sockets=SocketFallback.Parse(o)};
    }
}
