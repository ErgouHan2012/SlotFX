using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class LocalFiles
{
    private HashSet<string>? suppliedSockets;
    private List<LocalFiles>? prerequisites;
    internal IReadOnlyCollection<string> SocketPaths=>suppliedSockets is {} paths?paths:Array.Empty<string>();
    internal IReadOnlyList<LocalFiles> Prerequisites=>prerequisites is {} links?links:Array.Empty<LocalFiles>();
    internal bool SocketOptions=>suppliedSockets!=null||prerequisites is {Count:>0}||socketRows!=null;
    internal Slot? SocketOwner=>Key.Slot switch{
        Slot.Head=>Slot.Head,Slot.Body or Slot.Hands or Slot.Legs or Slot.Feet=>Slot.Body,_=>null
    };
    private void Remember(ModData data){
        if(Key.Model==0||Key.Effect||Key.Slot.IsWeapon())return;
        foreach(string path in data.Files.Keys)Track(path);
        foreach(string path in data.Swaps.Keys)Track(path);
        void Track(string path){
            if(path.EndsWith(".sklb",StringComparison.Ordinal)&&SocketFallback.BranchAsset(path))
                (suppliedSockets??=new(StringComparer.Ordinal)).Add(path);
        }
    }
    internal void AddPrerequisite(LocalFiles selected){
        if(ReferenceEquals(this,selected)||Key!=selected.Key||Key.Effect||Key.Slot.IsWeapon()||
            selected.SocketPaths.Count==0||prerequisites is {Count:>=MaterialLink.Limit})return;
        (prerequisites??=[]).Add(selected);
    }
    internal void ClearPrerequisites()=>prerequisites?.Clear();
}

internal static partial class SocketFallback
{
    private static bool BranchAsset(string path,out int race,out Slot slot,out int id){
        slot=Slot.Body;id=0;
        if(!Human(path,out race)||path.Length!=56||!int.TryParse(path.AsSpan(path.Length-9,4),out id)||
            id is <1 or >9999)return false;
        if(path==Branch(race,Slot.Body,id))return true;
        slot=Slot.Head;
        return path==Branch(race,Slot.Head,id);
    }
    internal static bool BranchAsset(string path)=>BranchAsset(path,out _,out _,out _);
    internal static bool OffersBranch(LocalMod mod){
        if(mod.Original!=null)return false;
        foreach(var data in mod.Groups.SelectMany(g=>g.Combinations??g.Options.Select(o=>o.Files)).Prepend(mod.Base))
            if(data.Files.Keys.Any(BranchAsset)||data.Swaps.Keys.Any(BranchAsset))return true;
        return false;
    }
    internal static void Linked(LocalFiles target,LocalFiles chosen)=>target.AddPrerequisite(chosen);
    internal static void ResetLinks(LocalFiles target)=>target.ClearPrerequisites();

    private static Dictionary<string,string>? Supplement(LocalFiles files,int from,int race,RaceMap? races,
        int? declared,Tree game,Func<string,byte[]?> vanilla,CancellationToken token,List<SocketMotion.Source>? motion){
        if(declared==0||!files.SocketOptions)return null;
        var chain=(races?.Ancestors(race)??[]).Concat(LocalFiles.Candidates(race)).Append(from)
            .Where(n=>n is >=1 and <=9999).Distinct().ToArray();
        var sources=files.Prerequisites.Reverse().Prepend(files);
        var paths=new HashSet<string>(StringComparer.Ordinal);
        var supplements=new List<(LocalFiles Files,string Path,int Race)>();
        foreach(var source in sources){
            foreach(string path in source.SocketPaths){
                if(!BranchAsset(path,out var r,out var slot,out int number)||!chain.Contains(r)||
                    files.SocketOwner is {} owner&&owner!=slot||declared!=null&&number!=declared||
                    !paths.Add(path))continue;
                // The ordinary top/head reader already owns the selected
                // garment's exact EST resource. Never open it a second time.
                if(ReferenceEquals(files,source)&&declared!=null)continue;
                if(supplements.Count>=4)return null;
                supplements.Add((source,path,r));
            }
        }
        Dictionary<string,string>? matches=null;
        HashSet<string>? conflicts=null;
        foreach(var (source,path,r) in supplements){
            token.ThrowIfCancellationRequested();
            try{
                // This source is already scoped to one explicitly selected
                // package and set of options. It cannot borrow any game files.
                var tree=Decode(source.Read(path,FileLimit),r,false,motion!=null);
                if(tree==null)continue;
                var basis=r==race?game:For(vanilla).Primary(r,vanilla);
                if(basis==null)continue;
                var connections=Connections(tree,game,basis);
                if(tree.Rest!=null)motion?.Add(new(source,path,tree,connections,null));
                foreach(var (name,parent) in connections){
                    if(conflicts?.Contains(name)==true)continue;
                    if(matches!=null&&matches.TryGetValue(name,out var known)&&known!=parent){
                        matches.Remove(name);(conflicts??=new(StringComparer.Ordinal)).Add(name);
                    }else (matches??=new(StringComparer.Ordinal))[name]=parent;
                }
            }catch(Exception e)when(Optional(e)){/* A missing optional dependency cannot remove existing garment data. */}
        }
        return matches;
    }
}
