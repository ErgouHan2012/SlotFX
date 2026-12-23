using SlotFX.Core;

namespace SlotFX.Wardrobe;

// Persist identifiers only. A preset cannot supply a filesystem or game path.
[Serializable]
public sealed class Outfit
{
    public string Name="";
    public List<OutfitPiece> Pieces=[];
    public string Preview="";
    public OutfitBody? Body;
    internal const int MaxPieces=24, MaxSaved=100;
    internal Outfit Copy()=>new(){Name=Name,Preview=Preview,Body=Body?.Copy(),Pieces=Pieces.Select(p=>p.Copy()).ToList()};
    internal bool Sane=>!string.IsNullOrWhiteSpace(Name)&&Name.Length<=100&&Pieces is {Count:>0 and <=MaxPieces}
        &&(Body==null||Body.Sane)&&Pieces.All(p=>p!=null&&p.Manual==null&&p.Sane)&&Pieces.DistinctBy(p=>(p.Source,p.Key)).Count()==Pieces.Count;
}

[Serializable]
public sealed class OutfitPiece
{
    public EffectInstance? Manual;
    public SocketAdjustment[]? Sockets;
    public string Source="", Key="", Title="";
    public int Variant; // 0 follows the mod's IMC, 1..255 select a material set.
    public ushort Stain1,Stain2;
    public List<MaterialLink> Materials=[];
    public List<MaterialRepair> Repairs=[];
    public Dictionary<string,List<string>> Options=[];
    internal OutfitPiece Copy()=>new(){Source=Source,Key=Key,Title=Title,Variant=Variant,Stain1=Stain1,Stain2=Stain2,Manual=Manual?.Copy(),
        Sockets=Sockets?.ToArray(),
        Materials=Materials.Select(m=>m.Copy()).ToList(),
        Repairs=Repairs.Select(m=>m.Copy()).ToList(),
        Options=Options.ToDictionary(k=>k.Key,k=>k.Value.ToList())};
    internal bool Sane=>Source is {Length:>0 and <=300}&&Key is {Length:>0 and <=60}&&Title is {Length:<=256}
        &&SocketAdjustment.Valid(Sockets)&&(Manual==null||Sockets==null)
        &&Variant is >=0 and <=255&&Stain1<=255&&Stain2<=255&&Options is {Count:<=256}
        &&Materials is {Count:<=MaterialLink.Limit}&&Materials.All(m=>m!=null&&m.Sane&&(m.Source!=Source||!m.Prefer))
        &&Materials.Select(m=>m.Source).Distinct(StringComparer.Ordinal).Count()==Materials.Count
        &&Repairs is {Count:<=MaterialRepair.Limit}&&Repairs.All(m=>m!=null&&m.Sane)
        &&Repairs.Select(m=>m.TargetId).Distinct(StringComparer.Ordinal).Count()==Repairs.Count
        &&Options.All(g=>g.Key.Length<=128&&g.Value is {Count:<=128}&&g.Value.All(o=>o is {Length:<=128}))
        &&(Manual==null||Manual.Sane&&Materials.Count==0&&Repairs.Count==0&&Variant==0&&Stain1==0&&Stain2==0
            &&LibraryId(Source)&&Key.All(c=>char.IsAsciiDigit(c)||c=='/')
            &&Options.All(g=>OptionId(g.Key)&&g.Value.All(OptionId)));
    private static bool LibraryId(string source){
        int at=source.IndexOf(':');
        if(at<0||at==source.Length-1||source.AsSpan(at+1).IndexOfAny(':','/','\\')>=0||source.Any(char.IsControl))return false;
        return (source.StartsWith("legacy:",StringComparison.Ordinal)||Guid.TryParseExact(source.AsSpan(0,at),"N",out _))
            &&source[(at+1)..] is not ("." or "..");
    }
    private static bool OptionId(string id)=>id.Length is >0 and <=64&&id.All(c=>char.IsAsciiHexDigit(c)||c=='-');
    internal bool Same(OutfitPiece other)=>Source==other.Source&&Key==other.Key;
    internal bool SameOptions(OutfitPiece other)=>Options.Count==other.Options.Count
        &&Options.All(g=>other.Options.TryGetValue(g.Key,out var value)&&value.SequenceEqual(g.Value));
    internal bool Matches(OutfitPiece other)=>Same(other)&&Variant==other.Variant&&Stain1==other.Stain1&&Stain2==other.Stain2&&SameOptions(other)
        &&Materials.Count==other.Materials.Count&&Materials.Zip(other.Materials).All(x=>x.First.Matches(x.Second))
        &&Repairs.Count==other.Repairs.Count&&Repairs.Zip(other.Repairs).All(x=>x.First.Matches(x.Second));
}

internal readonly record struct PartKey(Slot Slot,ushort Model,ushort Body,bool Effect,bool Old=false)
{
    internal string Id=>$"{(int)Slot}/{Model}/{Body}/{(Old?2:Effect?1:0)}";
    internal string Number=>Body==0?Model.ToString():$"{Model}/{Body}";
    internal string Entry=>Old?PenFormat.RootPath(Slot,Model):PenFormat.ActorPath(Slot,Model,Body);
    internal bool Replaceable=>(int)Slot<SlotRules.Wearables||Slot==Slot.Facewear;
}

internal sealed record ModPart(LocalMod Mod,PartKey Key)
{
    internal int LightRow {get;init;}
    internal bool LightOnly=>LightRow>0;
    internal OutfitPiece NewSelection(Dictionary<string,List<string>>? current=null)=>SelectFor(0,current);
    internal OutfitPiece SelectFor(int race,Dictionary<string,List<string>>? current=null){
        var p=new OutfitPiece{Source=Mod.Id,Title=Mod.Name,Key=Key.Id};
        var candidates=LocalFiles.Candidates(race);
        // c1201 is a child of c1101. Keep legacy cross-body try-on when
        // requested, but use a legal PBD parent first for automatic picks.
        bool sibling=race==1101&&!Key.Effect&&!Key.Slot.IsWeapon()&&!LightOnly;
        int Rank(ModData data){
            if(LightOnly)return GearEntries.Rank(data,Key,LightRow);
            if(!data.Contains(Key))return 0;
            if(Key.Effect||Key.Slot.IsWeapon()||race==0)return 6;
            int result=1;
            foreach(var path in data.Files.Keys.Concat(data.Swaps.Keys)){
                if(!ModLibrary.Part(path,out var part,out int id)||part!=Key)continue;
                int n=Array.IndexOf(candidates,id);
                if(n==0)return 6;
                if(n>0)result=Math.Max(result,sibling&&id==1201?2:6-n);
            }
            return result;
        }
        int currentRank=Rank(Mod.Base);
        bool supplied=currentRank>=(sibling?3:2);
        void Consider(int rank,bool chosen){
            currentRank=Math.Max(currentRank,rank);
            supplied|=rank>=(sibling&&!chosen?3:2);
        }
        int best=0;
        (ModGroup Group,List<string> Ids)? fallback=null;
        foreach(var group in Mod.Groups){
            if(!group.Applies(Key))continue;
            var selected=group.Selected(null).ToList();
            bool explicitChoice=false;
            if(current!=null&&current.TryGetValue(group.Name,out var names)){
                var known=group.Options.Where(o=>names.Contains(o.Name)).ToList();
                if(known.Count==names.Count&&(group.Multi||known.Count==1)){selected=known;explicitChoice=true;}
            }
            if(group.Imc is {} rule&&!explicitChoice&&!selected.Any(o=>o.DisablesImc)){
                int mask=selected.Aggregate(rule.Mask,(bits,o)=>bits^o.Mask);
                // Unused IMC bits can be set even when every selectable
                // component is hidden, e.g. 1008 for a four-part hat.
                int selectable=group.Options.Aggregate(0,(bits,o)=>bits|o.Mask)&1023;
                if(selectable!=0&&(mask&selectable)==0){
                    selected.Clear();
                    if((rule.Mask&selectable)==0)selected.Add(group.Options.First(o=>(o.Mask&selectable)!=0));
                }
            }
            var ids=selected.Select(o=>o.Id).ToList();
            p.Options[group.Id]=ids;
            if(group.Combinations is {} combos){
                int bits=0;
                foreach(var o in selected)bits|=1<<Array.IndexOf(group.Options,o);
                if((uint)bits<(uint)combos.Length)Consider(Rank(combos[bits]),explicitChoice);
                if(!supplied)for(int index=0;index<combos.Length&&index<(1<<group.Options.Length)&&best<6;index++){
                    int rank=Rank(combos[index]);
                    if(rank<=best)continue;
                    best=rank;
                    fallback=(group,group.Options.Where((_,i)=>(index&(1<<i))!=0).Select(o=>o.Id).ToList());
                }
            }else{
                foreach(var option in selected)Consider(Rank(option.Files),explicitChoice);
                if(!supplied&&best<6)foreach(var option in group.Options){
                    int rank=Rank(option.Files);
                    if(rank<=best||ids.Contains(option.Id))continue;
                    best=rank;
                    fallback=(group,group.Multi?[..ids,option.Id]:[option.Id]);
                    if(rank==6)break;
                }
            }
        }
        // Fill in at most one missing source. An explicit, compatible choice
        // in any other group wins, including an existing base-race model.
        if(!supplied&&(!sibling||best>currentRank)&&fallback is {} available)p.Options[available.Group.Id]=available.Ids;
        return p;
    }
    internal LocalFiles Resolve(OutfitPiece piece){
        if(piece.Source!=Mod.Id||piece.Key!=Key.Id)throw new InvalidDataException("模组或部位已变更");
        var map=new LocalFiles(Mod.Folder,Key,LightOnly?LightRow:piece.Variant){
            Original=Mod.Original,LightOnly=LightOnly,Controls=Mod.Groups};
        map.Merge(Mod.Base);
        foreach(var orphan in piece.Options.Keys)
            if(!Mod.Groups.Any(g=>g.Id==orphan))throw new InvalidDataException("模组选项已变更，请重新选择");
        // Later choices of equal priority override DefaultData. Multi options
        // are sorted by priority, independently of the order of user clicks.
        foreach(var group in Mod.Groups.OrderBy(g=>g.Priority)){
            if(!group.Applies(Key))continue;
            var selected=group.Selected(piece.Options.GetValueOrDefault(group.Id)).ToArray();
            if(group.Imc is {} imc){
                if(selected.Any(o=>o.DisablesImc))continue;
                int mask=imc.Mask;
                foreach(var option in selected)mask^=option.Mask;
                map.SetMask(imc with {Mask=mask},control:true);
            }else if(group.Combinations is {} combo){
                int bits=0;
                foreach(var option in selected)bits|=1<<Array.IndexOf(group.Options,option);
                if((uint)bits<(uint)combo.Length)map.Merge(combo[bits]);
            }else foreach(var option in group.MergeOrder(selected)){
                if(!group.Multi&&group.Options.Length>1)map.RememberChoice(group,option.Files,Mod.Base);
                map.Merge(option.Files);
            }
        }
        return map;
    }
}

internal sealed record LocalMod(string Id,string Name,string Folder,string Author,ModData Base,ModGroup[] Groups,
    GameCatalog.Source? Original=null);
internal sealed record ModOption(string Id,string Name,int Priority,ModData Files,int Mask)
{
    internal bool DisablesImc {get;init;}
}
internal sealed record Visibility(PartKey Key,int Mask,int Variant,int Material)
{
    internal int VfxId {get;init;}=-1;
    internal bool OnlyAttributes {get;init;}
    internal bool Applies(PartKey target)=>Key==target||(!target.Effect&&!Key.Effect&&Key.Slot.IsWeapon()
        &&target.Slot.IsWeapon()&&Key.Body==target.Body&&(Key.Model==target.Model||Key.Model==LocalFiles.ImcModel(target)));
}
internal sealed record ModGroup(string Id,string Name,int Priority,bool Multi,ulong Default,ModOption[] Options,
    Visibility? Imc,ModData[]? Combinations)
{
    internal bool Applies(PartKey key)=>Imc==null||Imc.Applies(key);
    // Penumbra tries the highest priority first. Within one multi group
    // the first declared option wins a tie. Our merge overwrites existing
    // values, so feed it that order backwards, independent of click order.
    internal IEnumerable<ModOption> MergeOrder(ModOption[] selected){
        if(selected.Length<2)return selected;
        var ids=selected.Select(o=>o.Id).ToHashSet(StringComparer.Ordinal);
        return Options.Reverse().Where(o=>ids.Contains(o.Id)).OrderBy(o=>o.Priority);
    }
    internal IEnumerable<ModOption> Selected(List<string>? ids){
        if(ids!=null){
            if((!Multi&&ids.Count!=1)||ids.Distinct().Count()!=ids.Count)throw new InvalidDataException("选项数量无效");
            foreach(string id in ids)yield return Options.FirstOrDefault(o=>o.Id==id)
                ??throw new InvalidDataException("原选项已移除，请重新选择");
        }else if(!Multi){
            if(Options.Length>0)yield return Options[Default<(ulong)Options.Length?(int)Default:0];
        }else{
            for(int i=0;i<Math.Min(Options.Length,64);i++)if((Default&(1UL<<i))!=0)yield return Options[i];
        }
    }
}
internal sealed record ModData(Dictionary<string,string> Files,Dictionary<string,string> Swaps,Visibility[] Masks,
    HashSet<PartKey> Parts)
{
    internal EquipmentPolicy[] Policies {get;init;}=[];
    internal SocketFallback.Entry[] Sockets {get;init;}=[];
    internal bool Contains(PartKey key)=>Parts.Contains(key);
}

internal sealed class ModIndex
{
    internal static readonly ModIndex Empty=new("",[],0,0);
    internal readonly string Root;
    internal readonly ModPart[] Parts;
    internal readonly Footprints.FootSource[] Footprints;
    internal readonly LocalMod[] Skins;
    internal readonly int Scanned, Skipped;
    internal bool ExternalUnavailable;
    internal LocalMod[] Packages {get;init;}=[];
    internal LocalMod[] Imports {get;init;}=[];
    internal LocalMod[] Resources {get;init;}=[];
    internal LocalMod[] Skeletons {get;init;}=[];
    private readonly Dictionary<(string,string),ModPart> lookup;
    private readonly Dictionary<string,Footprints.FootSource> prints;
    private readonly Dictionary<ModPart,string> labels=new(ReferenceEqualityComparer.Instance);
    internal ModIndex(string root,ModPart[] parts,int scanned,int skipped,Footprints.FootSource[]? footprints=null,LocalMod[]? skins=null){
        Root=root;Parts=parts;Scanned=scanned;Skipped=skipped;Footprints=footprints??[];
        // A multi-work package composes a key per entry. Do this once per
        // index, including for missing selections, never on framework ticks.
        prints=new(Footprints.Length,StringComparer.Ordinal);
        foreach(var work in Footprints)prints.TryAdd(work.Key,work);
        Skins=skins??[];
        lookup=parts.ToDictionary(p=>(p.Mod.Id,p.Key.Id));
        // Same author, same slot, different models. Only disambiguate the
        // collisions. Ordinary unique names and game titles stay compact.
        foreach(var group in parts.Where(p=>p.Mod.Original==null).GroupBy(p=>(p.Mod.Name,p.Key.Slot,p.Key.Effect))){
            if(group.Count()<2)continue;
            foreach(var models in group.GroupBy(p=>p.Key.Number)){
                int sequence=0;
                foreach(var part in models){
                    string key=models.Count()>1?models.Key+" #"+(++sequence):models.Key;
                    labels[part]=key+"  "+part.Mod.Name;
                }
            }
        }
    }
    internal string Label(ModPart item,bool english)=>labels.TryGetValue(item,out var title)?title:GameCatalog.Name(item,english);
    internal string Label(OutfitPiece piece,bool english)=>Find(piece) is {} p?Label(p,english):piece.Title;
    internal ModPart? Find(OutfitPiece p)=>lookup.GetValueOrDefault((p.Source,p.Key));
    internal Footprints.FootSource? FindFootprint(string key)=>prints.GetValueOrDefault(key);
    internal ModPart Require(OutfitPiece p)=>Find(p)??throw new InvalidDataException($"找不到 {p.Title}，请刷新或重新选择");
}
