using SlotFX.Core;
using SlotFX.Game;
using TerraFX.Interop.Windows;

namespace SlotFX.Wardrobe;

internal sealed record RepairCandidate(string Label,string Detail,MaterialRepair Pick);

// A repair belongs to one unresolved game key and one explicit declaration.
// Neither an outfit nor the picker can pass a filesystem name to the reader.
[Serializable]
public sealed class MaterialRepair
{
    public string TargetId {get;set;}="";
    public string FileId {get;set;}="";
    internal const int Limit=16;
    private const int MaxEntries=65536,MaxCandidates=512,MaxProbes=1024;
    internal MaterialRepair Copy()=>new(){TargetId=TargetId,FileId=FileId};
    internal bool Matches(MaterialRepair other)=>TargetId==other.TargetId&&FileId==other.FileId;
    private static bool Digest(string s)=>s is {Length:64}&&s.All(c=>c is >= 'a' and <= 'f' or >= '0' and <= '9');
    internal bool Sane=>Digest(TargetId)&&Digest(FileId);
    private static string Hash(string text)=>PenFormat.Hex(Encoding.UTF8.GetBytes(text));
    private static bool GameKey(string path)=>path is {Length:>0 and <=256}&&MaterialLink.Accept(path)
        &&!path.Contains("/./",StringComparison.Ordinal)&&path.LastIndexOf('.')>path.LastIndexOf('/')+1;
    internal static string Id(string target)=>GameKey(target)?Hash("target-v1\0"+target):"";

    private readonly record struct GroupData(ModData Data,ModGroup? Group=null,ModOption? Option=null,int Bits=0){
        internal string Key=>Group==null?"base":Group.Id+"/"+(Option?.Id??"#"+Bits);
        // Combination names can be long. Expand them only after ranking,
        // deduplication and the file check, never while resolving a preset.
        internal string Caption(){
            if(Group==null)return "";
            if(Option!=null)return Group.Name+" · "+Option.Name;
            int bits=Bits;
            var names=Group.Options.Where((_,i)=>(bits&(1<<i))!=0).Select(o=>o.Name);
            return Group.Name+" · "+string.Join(" + ",names);
        }
    }
    private sealed record Entry(string Game,string Relative,GroupData Group){
        internal string Bind(string owner,string targetId)=>
            Hash($"repair-v1\0{owner}\0{targetId}\0{Group.Key}\0{Game}\0{Relative.Replace('\\','/').ToLowerInvariant()}");
    }

    private static bool Available(LocalMod mod)=>mod.Original==null&&mod.Id is {Length:>0 and <=300}
        &&mod.Folder is {Length:>0 and <=1024}&&mod.Folder[0] is not ('\\' or '/')&&Path.IsPathFullyQualified(mod.Folder);

    private static IEnumerable<GroupData> Groups(LocalMod mod){
        yield return new(mod.Base);
        foreach(var g in mod.Groups){
            foreach(var o in g.Options)yield return new(o.Files,g,o);
            if(g.Combinations==null||g.Options.Length>16)continue;
            int count=Math.Min(g.Combinations.Length,1<<g.Options.Length);
            for(int bits=0;bits<count;bits++)yield return new(g.Combinations[bits],g,null,bits);
        }
    }

    private static IEnumerable<Entry> Declarations(LocalMod mod,string ext,CancellationToken token){
        int remaining=MaxEntries;
        foreach(var group in Groups(mod)){
            token.ThrowIfCancellationRequested();
            if(--remaining<0)yield break;
            // No swaps, model keys, IMC, generated paths or directory searches.
            foreach(var (key,file) in group.Data.Files){
                token.ThrowIfCancellationRequested();
                if(--remaining<0)yield break;
                if(!GameKey(key)||!key.EndsWith(ext,StringComparison.Ordinal)||file is not {Length:>0 and <=768}
                    ||!file.EndsWith(ext,StringComparison.OrdinalIgnoreCase)||file.Any(char.IsControl)
                    ||file.Count(c=>c is '/' or '\\')>=48)continue;
                yield return new(key,file,group);
            }
        }
    }

    // A package can name a file many times. Candidate discovery visits each
    // actual file only once. A source is rechecked on use, including all parent
    // components inside the package, hard-link count, size and format header.
    private static unsafe PenFile? Inspect(LocalMod mod,Entry item){
        try{
            foreach(string component in item.Relative.Split('/','\\')){
                string stem=component.Split('.')[0].TrimEnd().ToUpperInvariant();
                if(stem is "CON" or "AUX" or "NUL" or "PRN" or "CONIN$" or "CONOUT$"||
                    stem.Length==4&&(stem.StartsWith("COM",StringComparison.Ordinal)||stem.StartsWith("LPT",StringComparison.Ordinal))
                        &&(char.IsAsciiDigit(stem[3])||"¹²³".Contains(stem[3])))return null;
            }
            string path=LocalFiles.ResolveChild(mod.Folder,item.Relative);
            bool mtrl=item.Game.EndsWith(".mtrl",StringComparison.Ordinal);
            var saved=PenFile.From(path,mtrl?1<<20:160<<20);
            if(saved is not {} file||file.Length<(mtrl?28:81))return null;
            using var input=File.Open(file.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
            BY_HANDLE_FILE_INFORMATION info=default;
            if(!TerraFX.Interop.Windows.Windows.GetFileInformationByHandle((HANDLE)input.SafeFileHandle.DangerousGetHandle(),&info)||
                info.nNumberOfLinks!=1||input.Length!=file.Length)return null;
            Span<byte> head=stackalloc byte[80];
            input.ReadExactly(head[..(mtrl?16:80)]);
            if(mtrl){
                int strings=16+4*(head[12]+head[13]+head[14]);
                int size=BinaryPrimitives.ReadUInt16LittleEndian(head[8..]),name=BinaryPrimitives.ReadUInt16LittleEndian(head[10..]);
                int after=strings+size+head[15]+BinaryPrimitives.ReadUInt16LittleEndian(head[6..]);
                if(size==0||name>=size||head[12]>64||after+12>file.Length)return null;
                input.Position=strings+name;
                Span<byte> shader=stackalloc byte[257];
                var text=shader[..Math.Min(shader.Length,size-name)];
                input.ReadExactly(text);
                int end=text.IndexOf((byte)0);
                if(end<6||!Encoding.ASCII.GetString(text[..end]).EndsWith(".shpk",StringComparison.OrdinalIgnoreCase))return null;
            }else{
                int width=BinaryPrimitives.ReadUInt16LittleEndian(head[8..]),height=BinaryPrimitives.ReadUInt16LittleEndian(head[10..]);
                uint first=BinaryPrimitives.ReadUInt32LittleEndian(head[28..]);
                if(width is 0 or >8192||height is 0 or >8192||first<80||first>=file.Length)return null;
            }
            return file.Current()&&LocalFiles.ResolveChild(mod.Folder,item.Relative)==path?file:null;
        }catch(Exception e)when(e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or NotSupportedException){
            return null;
        }
    }

    // Proximity only affects how the manual list is sorted. It never supplies
    // a file to the renderer, even when there is just one exact match.
    private static int Rank(string game,string wanted,string source){
        int score=Path.GetDirectoryName(game)==Path.GetDirectoryName(source)?450:0;
        string stem=Path.GetFileNameWithoutExtension(source).ToLowerInvariant();
        if(stem==wanted)return score+10000;
        int common=Math.Min(wanted.Length,stem.Length);
        int start=0,end=0;
        while(start<common&&wanted[start]==stem[start])start++;
        while(end<common&&wanted[^(end+1)]==stem[^(end+1)])end++;
        if(wanted.Length==stem.Length&&start+end==common-1&&end>=2)score+=2400;
        if(end>=4&&end>=wanted.Length-wanted.LastIndexOf('_'))score+=800;
        return score+Math.Min(start,48)*3+Math.Min(end,48)*6;
    }
    private static string Shown(string text){
        string clean=text.Replace("##","＃＃",StringComparison.Ordinal);
        return clean.Length>220?clean[..219]+"…":clean;
    }
    internal static RepairCandidate[] Candidates(LocalMod mod,string target,CancellationToken token){
        token.ThrowIfCancellationRequested();
        string targetId=Id(target);
        if(targetId.Length==0||!Available(mod))return [];
        string ext=Path.GetExtension(target),stem=Path.GetFileNameWithoutExtension(target);
        var items=new Dictionary<string,(Entry Entry,int Rank)>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in Declarations(mod,ext,token)){
            string name=entry.Relative.Replace('\\','/');
            int rank=Math.Max(Rank(target,stem,entry.Game),Rank(target,stem,name));
            if(!items.TryGetValue(name,out var old)||old.Rank<rank)items[name]=(entry,rank);
        }
        var result=new List<RepairCandidate>();
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var (entry,_) in items.Values.OrderByDescending(x=>x.Rank)
            .ThenBy(x=>x.Entry.Game,StringComparer.Ordinal).ThenBy(x=>x.Entry.Group.Key,StringComparer.Ordinal).Take(MaxProbes)){
            token.ThrowIfCancellationRequested();
            if(Inspect(mod,entry) is not {} file||!seen.Add(file.Path))continue;
            string game=Path.GetFileName(entry.Game),leaf=Path.GetFileName(file.Path);
            bool same=leaf.Equals(game,StringComparison.OrdinalIgnoreCase);
            string label=same?game:game+" · "+leaf;
            string caption=entry.Group.Caption();
            string note=caption.Length>0?Shown(caption)+"\n":"";
            string detail=note+entry.Game+(same?"":"\n"+leaf);
            result.Add(new(Shown(label),detail,new(){TargetId=targetId,FileId=entry.Bind(mod.Id,targetId)}));
            if(result.Count==MaxCandidates)break;
        }
        return result.ToArray();
    }

    internal static Func<string,PenFile?>? Resolve(LocalMod mod,OutfitPiece piece,CancellationToken token){
        token.ThrowIfCancellationRequested();
        if(piece.Repairs is {Count:0})return null;
        if(!Available(mod)||piece.Source!=mod.Id||piece.Repairs is not {Count:<=Limit})
            throw new InvalidDataException("材质修复选择无效");
        var selected=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var fix in piece.Repairs)
            if(fix==null||!fix.Sane||!selected.TryAdd(fix.TargetId,fix.FileId))
                throw new InvalidDataException("材质修复选择无效");
        var found=new Dictionary<string,Entry?>(StringComparer.Ordinal);
        return target=>{
            token.ThrowIfCancellationRequested();
            string id=Id(target);
            if(id.Length==0||!selected.TryGetValue(id,out var fileId))return null;
            if(!found.TryGetValue(id,out var entry)){
                entry=Declarations(mod,Path.GetExtension(target),token)
                    .FirstOrDefault(e=>e.Bind(mod.Id,id)==fileId);
                found.Add(id,entry);
            }
            // A removed declaration leaves the original reference unresolved.
            // Never fall back to the new first row or a same-name file.
            return entry==null?null:Inspect(mod,entry);
        };
    }
}
