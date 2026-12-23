using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class LocalFiles
{
    private Dictionary<int,int>? socketRows;
    private void MergeSockets(ModData data){
        Remember(data);
        foreach(var row in data.Sockets){
            if(Key.Effect||row.Slot!=SocketOwner||row.SetId!=Key.Model)continue;
            (socketRows??=[])[row.Race]=row.Skeleton;
        }
    }
    internal int? SocketRow(int race)=>socketRows!=null&&socketRows.TryGetValue(race,out int id)?id:null;
    internal bool HasSocketAsset(string path)=>paths.ContainsKey(path)||swaps.ContainsKey(path);
}

internal static partial class SocketFallback
{
    internal readonly record struct Entry(Slot Slot,int SetId,int Race,int Skeleton);
    internal static Entry[] Parse(JsonElement data){
        if(data.ValueKind!=JsonValueKind.Object||!data.TryGetProperty("Manipulations",out var list)||
            list.ValueKind!=JsonValueKind.Array)return [];
        static string? Word(JsonElement row,string key)=>row.TryGetProperty(key,out var value)&&
            value.ValueKind==JsonValueKind.String?value.GetString():null;
        static int Id(JsonElement row,string key)=>row.TryGetProperty(key,out var value)&&
            value.ValueKind==JsonValueKind.Number&&value.TryGetInt32(out int n)?n:-1;
        List<Entry>? result=null;
        foreach(var item in list.EnumerateArray()){
            if(item.ValueKind!=JsonValueKind.Object||!string.Equals(Word(item,"Type"),"Est",StringComparison.OrdinalIgnoreCase)||
                !item.TryGetProperty("Manipulation",out var row)||row.ValueKind!=JsonValueKind.Object)continue;
            Slot? slot=Word(row,"Slot") switch{"Head"=>Slot.Head,"Body"=>Slot.Body,_=>null};
            if(slot==null)continue;
            int id=Id(row,"SetId"),number=Id(row,"Entry");
            int male=Word(row,"Race") switch{
                "Midlander"=>101,"Highlander"=>301,"Elezen"=>501,"Miqote"=>701,
                "Roegadyn"=>901,"Lalafell"=>1101,"AuRa"=>1301,"Hrothgar"=>1501,"Viera"=>1701,_=>0
            };
            int gender=Word(row,"Gender") switch{"Male"=>0,"Female"=>100,_=>-1};
            if(id is <1 or >9999||number is <0 or >9999||gender<0||male==0)continue;
            (result??=[]).Add(new(slot.Value,id,male+gender,number));
        }
        return result?.ToArray()??[];
    }

    private const string HeadTable="chara/xls/charadb/extra_met.est",BodyTable="chara/xls/charadb/extra_top.est";
    internal static string Base(int race)=>$"chara/human/c{race:D4}/skeleton/base/b0001/skl_c{race:D4}b0001.sklb";
    internal static string Branch(int race,Slot slot,int number){
        var dir=slot==Slot.Head?"met":"top";
        string part=$"{dir[0]}{number:D4}";
        return $"chara/human/c{race:D4}/skeleton/{dir}/{part}/skl_c{race:D4}{part}.sklb";
    }
    private static bool Human(string path,out int race){
        race=0;
        return path.Length is 56 or 57&&path.StartsWith("chara/human/c",StringComparison.Ordinal)&&
            path.EndsWith(".sklb",StringComparison.Ordinal)&&int.TryParse(path.AsSpan(13,4),out race)&&race is >=1 and <=9999;
    }
    internal static bool Asset(string path){
        if(path is HeadTable or BodyTable or FaceTable)return true;
        if(path.Length==56&&path.EndsWith(".phyb",StringComparison.Ordinal)){
            var branch=path.Replace("/phy_","/skl_",StringComparison.Ordinal)[..^5]+".sklb";
            return BranchAsset(branch)&&SocketMotion.Resource(branch)==path;
        }
        if(!Human(path,out int race))return false;
        if(path==Base(race))return true;
        if(!int.TryParse(path.AsSpan(path.Length-9,4),out int number)||number is <1 or >9999)return false;
        return path==Branch(race,Slot.Head,number)||path==Branch(race,Slot.Body,number)||
            path==Detail(race,true,number)||path==Detail(race,false,number);
    }
    internal static bool Offers(LocalMod mod){
        if(mod.Original!=null)return false;
        foreach(var data in mod.Groups.SelectMany(g=>g.Combinations??g.Options.Select(o=>o.Files)).Prepend(mod.Base)){
            foreach(var path in data.Files.Keys.Concat(data.Swaps.Keys))
                if(Human(path,out int race)&&path==Base(race))return true;
        }
        return false;
    }
    internal static int? Table(ReadOnlySpan<byte> data,int race,int set){
        if(data.Length<4)return null;
        int n=BinaryPrimitives.ReadInt32LittleEndian(data);
        if(n is <1 or >65536||data.Length!=4+6*n)return null;
        int? found=null;
        uint key=((uint)race<<16)|(uint)set;
        for(int i=0;i<n;i++){
            if(BinaryPrimitives.ReadUInt32LittleEndian(data[(4+4*i)..])!=key)continue;
            int number=BinaryPrimitives.ReadUInt16LittleEndian(data[(4+4*n+2*i)..]);
            if(number>9999||found!=null&&found!=number)return null;
            found=number;
        }
        return found;
    }
    private static Tree? SelectedBase(LocalMod mod,int race){
        // Only the selected dependency's default options. No equipment,
        // materials, effects or physics are taken from this package.
        var files=new LocalFiles(mod.Folder,default,0);
        files.Merge(mod.Base);
        foreach(var group in mod.Groups.OrderBy(g=>g.Priority)){
            if(group.Imc!=null)continue;
            var choices=group.Selected(null).ToArray();
            if(group.Combinations is {} items){
                int bits=0;
                foreach(var item in choices)bits|=1<<Array.IndexOf(group.Options,item);
                if((uint)bits<(uint)items.Length)files.Merge(items[bits]);
            }else foreach(var selected in group.MergeOrder(choices))files.Merge(selected.Files);
        }
        return Decode(files.Read(Base(race),FileLimit),race,true);
    }

    private static Dictionary<string,string>? Partial(LocalFiles files,int from,int race,RaceMap? races,
        Func<string,byte[]?> vanilla,Tree game,CancellationToken token,out int? declared,List<SocketMotion.Source>? sources){
        declared=null;
        var key=files.Key;
        if(files.SocketOwner is not {} owner)return null;
        var chain=(races?.Ancestors(race)??[]).Concat(LocalFiles.Candidates(race)).Append(from)
            .Where(n=>n is >=1 and <=9999).Distinct().ToArray();
        int source=0,id=0;
        // A local EST assignment, including an explicit zero, is authoritative.
        foreach(int r in chain){
            if(files.SocketRow(r) is not {} active)continue;
            source=r;id=active;declared=active;break;
        }
        // Some gloves carry a sleeve rig in the matching set's Body EST.
        // A different garment in the same numbered set cannot opt it in.
        if(key.Slot is not (Slot.Body or Slot.Head)&&declared==null)return null;
        if(source==0){
            var table=files.Read(key.Slot==Slot.Head?HeadTable:BodyTable,1<<20,vanilla);
            if(table==null)return null;
            foreach(int r in chain){
                if(Table(table,r,key.Model) is not {} native)continue;
                source=r;id=native;declared=native;break;
            }
        }
        if(id<=0)return null;
        // A selected author's c0201 attachment may drive the c0201 model on
        // c0801, even if the archive also has an unrelated c0801tNNNN.
        foreach(int r in chain.Prepend(source).Distinct().OrderByDescending(r=>files.HasSocketAsset(Branch(r,owner,id)))){
            token.ThrowIfCancellationRequested();
            string path=Branch(r,owner,id);
            byte[]? raw=files.Read(path,FileLimit,vanilla);
            if(raw==null)continue;
            var tree=Decode(raw,r,false,sources!=null);
            if(tree==null)return null;
            var basis=r==race?game:For(vanilla).Primary(r,vanilla);
            if(basis==null)return null;
            var connections=Connections(tree,game,basis);
            if(tree.Rest!=null)sources?.Add(new(files,path,tree,connections,vanilla));
            return connections;
        }
        return null;
    }
    private static bool Optional(Exception e)=>e is not OperationCanceledException and not OutOfMemoryException;
    internal static string?[]? Resolve(LocalFiles files,Rig rig,int from,int race,RaceMap? races,
        Func<string,byte[]?>? vanilla,CancellationToken token,LocalMod? bodySkeleton=null)=>
        Resolve(files,rig,from,race,races,vanilla,token,bodySkeleton,false,out _);
    internal static string?[]? Resolve(LocalFiles files,Rig rig,int from,int race,RaceMap? races,
        Func<string,byte[]?>? vanilla,CancellationToken token,LocalMod? bodySkeleton,bool socketPhysics,out SocketMotion? motion){
        motion=null;
        token.ThrowIfCancellationRequested();
        if(files.Key.Effect||files.Key.Slot.IsWeapon()||race is <1 or >9999||vanilla==null)return null;
        bool detail=rig.Nodes.Any(DetailBone);
        if(!detail&&!files.SocketOptions&&files.Key.Slot is not (Slot.Head or Slot.Body)&&bodySkeleton==null&&!files.HasSocketAsset(Base(race)))return null;
        Tree? game;
        try{game=For(vanilla).Primary(race,vanilla);}
        catch(Exception e)when(Optional(e)){return null;}
        if(game==null||rig.Nodes.All(n=>game.Known.Contains(n.Name)))return null;
        Dictionary<string,string>? equipment=null,body=null,details=null;
        int? declared=null;
        List<SocketMotion.Source>? sources=socketPhysics?[]:null;
        try{equipment=Partial(files,from,race,races,vanilla,game,token,out declared,sources);}
        catch(Exception e)when(Optional(e)){/* Broken optional branch, still try a chosen body. */}
        token.ThrowIfCancellationRequested();
        try{
            var custom=bodySkeleton!=null?SelectedBase(bodySkeleton,race):Decode(files.Read(Base(race),FileLimit),race,true);
            if(custom!=null)body=Extensions(custom,game);
        }catch(Exception e)when(Optional(e)){/* Missing optional skeleton leaves ordinary nodes available. */}
        if(detail)try{details=Details(rig,race,game,vanilla,token);}
            catch(Exception e)when(Optional(e)){/* An unknown facial or hair variant stays optional. */}
        Dictionary<string,string>? supplement=null;
        if(files.SocketOptions&&rig.Nodes.Any(n=>!game.Known.Contains(n.Name)&&equipment?.ContainsKey(n.Name)!=true&&
            body?.ContainsKey(n.Name)!=true&&details?.ContainsKey(n.Name)!=true))
            supplement=Supplement(files,from,race,races,declared,game,vanilla,token,sources);
        if(equipment==null&&body==null&&details==null&&supplement==null)return null;
        string?[]? targets=null;
        for(int i=0;i<rig.Nodes.Length;i++){
            var name=rig.Nodes[i].Name;
            var anchor=equipment?.GetValueOrDefault(name)??body?.GetValueOrDefault(name)??details?.GetValueOrDefault(name)
                ??supplement?.GetValueOrDefault(name);
            if(anchor!=null)(targets??=new string?[rig.Nodes.Length])[i]=anchor;
        }
        if(targets!=null&&sources is {Count:>0}){
            // A prerequisite can only contribute motion to names for
            // which it actually supplied the selected attachment.
            foreach(var source in sources){
                if(source.Archive!=null)continue;
                foreach(var name in source.Parents.Keys.ToArray()){
                    if(supplement?.ContainsKey(name)!=true||equipment?.ContainsKey(name)==true||
                        body?.ContainsKey(name)==true||details?.ContainsKey(name)==true)source.Parents.Remove(name);
                }
            }
            try{motion=SocketMotion.Prepare(rig,targets,sources,token);}
            catch(Exception e)when(Optional(e)){/* Keep the verified rigid parent on an unsupported PHYB. */}
        }
        return targets;
    }
}

internal sealed partial class BodyPose
{
    // For a rigid missing child, restChild = local * restAnchor and
    // posedChild = local * posedAnchor. Its skin palette therefore reduces
    // exactly to inverse(restAnchor) * posedAnchor. No offset is added twice.
    internal int ResolveGarment(string bone,Slot slot,string? anchor,out bool fallback){
        int actual=Resolve(bone,slot,out fallback);
        if(anchor==null||slot.IsWeapon()||!names.TryGetValue(anchor,out int parent))return actual;
        if(!fallback){
            if(actual<FirstExtra||branches==null)return actual;
            int branch=actual/FirstExtra-1;
            if((uint)branch>=(uint)branches.Count)return actual;
            // Two different pieces may use the same secondary bone names.
            // Reject a live branch only if its known anchor contradicts ours.
            var arm=branches[branch].Bones;
            if(arm.names.TryGetValue(anchor,out int shared)){
                for(int child=actual%FirstExtra;child>=0;child=arm.parents[child])
                    if(child==shared)return actual;
            }else if(!arm.names.Keys.Any(names.ContainsKey))return actual;
        }
        fallback=false;
        return parent;
    }
}

