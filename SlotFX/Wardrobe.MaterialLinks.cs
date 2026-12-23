using SlotFX.Game;

namespace SlotFX.Wardrobe;

// A companion supplies material paths to one garment, or a verified parent
// chain for missing joints. No companion can change the chosen model or IMC.
[Serializable]
public sealed class MaterialLink
{
    public string Source="";
    public bool Prefer;
    public Dictionary<string,List<string>> Options=[];
    internal MaterialLink Copy()=>new(){Source=Source,Prefer=Prefer,Options=Options.ToDictionary(g=>g.Key,g=>g.Value.ToList())};
    internal bool Sane=>Source is {Length:>0 and <=300}&&Options is {Count:<=256}&&Options.All(g=>
        g.Key.Length<=128&&g.Value is {Count:<=128}&&g.Value.All(o=>o is {Length:<=128}));
    internal bool Matches(MaterialLink other)=>other.Source==Source&&other.Prefer==Prefer&&Options.Count==other.Options.Count&&
        Options.All(o=>other.Options.TryGetValue(o.Key,out var x)&&x.SequenceEqual(o.Value));

    internal const int Limit=8;
    internal static bool Accept(string path)=>LocalFiles.GamePath(path)&&
        (path.EndsWith(".mtrl",StringComparison.Ordinal)||path.EndsWith(".tex",StringComparison.Ordinal));
    internal static Func<string,PenFile?>? Resolve(ModIndex index,PartKey key,OutfitPiece piece,CancellationToken token,
        LocalFiles? garment=null){
        if(garment!=null){garment.PreferredMaterials=null;SocketFallback.ResetLinks(garment);}
        if(piece.Materials.Count==0)return null;
        if(key.Effect||piece.Materials.Count>Limit)throw new InvalidDataException("材质包选择无效");
        var sources=new List<LocalFiles>();
        var priority=new List<LocalFiles>();
        foreach(var link in piece.Materials){
            token.ThrowIfCancellationRequested();
            if(!link.Sane||link.Source==piece.Source&&link.Prefer)throw new InvalidDataException("材质包选择无效");
            var resource=index.Resources.FirstOrDefault(m=>m.Id==link.Source)
                ??throw new InvalidDataException("缺少已选配套模组，请重新选择");
            var choice=new OutfitPiece{Key=key.Id,Source=link.Source,Options=link.Options};
            var map=new ModPart(resource,key).Resolve(choice);
            if(garment!=null&&link.Source!=piece.Source&&SocketFallback.OffersBranch(resource))SocketFallback.Linked(garment,map);
            sources.Add(map);
            if(link.Prefer)priority.Add(map);
        }
        if(priority.Count!=0&&garment!=null)garment.PreferredMaterials=Resolver(priority,token);
        return Resolver(sources,token);
    }
    private static Func<string,PenFile?> Resolver(List<LocalFiles> sources,CancellationToken token){
        var cache=new Dictionary<string,PenFile?>(StringComparer.Ordinal);
        return path=>{
            token.ThrowIfCancellationRequested();
            if(!Accept(path))return null;
            if(cache.TryGetValue(path,out var result))return result;
            int limit=path.EndsWith(".mtrl",StringComparison.Ordinal)?1<<20:160<<20;
            // Last selected wins within a priority band.
            for(int i=sources.Count-1;i>=0;i--){
                if(sources[i].Resolve(path,limit,out _) is {} value)return cache[path]=value;
            }
            return cache[path]=null;
        };
    }
}

// Match the selected MDL's missing references against declared game paths.
// Do not search by basename or by the physical paths under another mod.
internal sealed record LinkSuggestion(LocalMod Mod,int Count,int Overlap=0)
{
    internal bool Skeleton {get;init;}
    internal bool ExactBone {get;init;}
    internal bool HasTextures {get;init;}=true;
    private static IEnumerable<ModData> Choices(ModGroup group)=>
        group.Combinations??group.Options.Select(o=>o.Files);
    private static IEnumerable<string> Paths(ModData data)=>data.Files.Keys.Concat(data.Swaps.Keys);
    internal static bool ProvidesMaterials(ModGroup group)=>group.Imc==null&&
        Choices(group).Any(d=>Paths(d).Any(p=>MaterialLink.Accept(p)||SocketFallback.BranchAsset(p)));

    internal static LinkSuggestion[] Find(ModIndex index,string source,string[] requested,CancellationToken token,
        string[]? existing=null,bool keepOwn=false,string[]? sockets=null){
        var missing=requested.Where(MaterialLink.Accept).ToHashSet(StringComparer.Ordinal);
        var known=existing?.Where(MaterialLink.Accept).ToHashSet(StringComparer.Ordinal)??[];
        var wanted=sockets?.Where(SocketFallback.BranchAsset).ToHashSet(StringComparer.Ordinal);
        known.ExceptWith(missing);
        var result=new List<LinkSuggestion>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var mod in index.Resources){
            token.ThrowIfCancellationRequested();
            seen.Clear();
            if(missing.Count!=0||known.Count!=0){
                void CountMatches(ModData data){
                    foreach(string path in Paths(data))if(missing.Contains(path)||known.Contains(path))seen.Add(path);
                }
                CountMatches(mod.Base);
                foreach(var group in mod.Groups)foreach(var d in Choices(group))CountMatches(d);
            }
            int count=seen.Count(missing.Contains);
            if(mod.Id==source&&count==0&&!keepOwn)continue;
            bool skeleton=SocketFallback.OffersBranch(mod);
            bool exact=false,textures=true;
            if(skeleton){
                var files=mod.Groups.SelectMany(Choices).Prepend(mod.Base).SelectMany(Paths);
                exact=wanted is {Count:>0}&&files.Any(wanted.Contains);
                textures=files.Any(MaterialLink.Accept);
            }
            result.Add(new(mod,count,seen.Count-count){Skeleton=skeleton,ExactBone=exact,HasTextures=textures});
        }
        return result.OrderByDescending(s=>s.Mod.Id==source&&s.Count>0)
            .ThenByDescending(s=>s.Count).ThenByDescending(s=>s.ExactBone).ThenByDescending(s=>s.Overlap)
            .ThenBy(s=>s.Mod.Name,StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal MaterialLink Select(string[] requested,string[]? sockets=null){
        var entry=new MaterialLink{Source=Mod.Id};
        var missing=requested.Where(MaterialLink.Accept).ToHashSet(StringComparer.Ordinal);
        if(sockets!=null&&Skeleton)missing.UnionWith(sockets.Where(SocketFallback.BranchAsset));
        int Score(ModData data)=>Paths(data).Count(missing.Contains);
        void Accept(ModData data)=>missing.ExceptWith(Paths(data));
        Accept(Mod.Base);
        // Keep all default dependencies. Limit any suggested switch to options
        // containing actual missing paths, and expose it for manual editing.
        foreach(var group in Mod.Groups.Where(ProvidesMaterials).OrderBy(g=>g.Priority)){
            var chosen=group.Selected(null).ToList();
            if(group.Combinations is {} combinations){
                int bits=0;
                foreach(var o in chosen)bits|=1<<Array.IndexOf(group.Options,o);
                int score=bits<combinations.Length?Score(combinations[bits]):0;
                for(int n=0;n<combinations.Length&&n<(1<<group.Options.Length)&&score<missing.Count;n++){
                    int next=Score(combinations[n]);
                    if(next<=score)continue;
                    bits=n;score=next;
                }
                chosen=group.Options.Where((_,i)=>(bits&(1<<i))!=0).ToList();
                if(bits<combinations.Length)Accept(combinations[bits]);
            }else if(group.Multi){
                foreach(var option in chosen)Accept(option.Files);
                foreach(var item in group.Options){
                    if(Score(item.Files)==0)continue;
                    chosen.Add(item);Accept(item.Files);
                }
            }else{
                if(chosen.Count==0)continue;
                var best=chosen[0];
                int score=Score(best.Files);
                foreach(var option in group.Options){
                    if(score==missing.Count)break;
                    int next=Score(option.Files);
                    if(next<=score)continue;
                    score=next;best=option;
                }
                chosen=[best];Accept(best.Files);
            }
            entry.Options[group.Id]=chosen.Select(o=>o.Id).ToList();
        }
        return entry;
    }
}
