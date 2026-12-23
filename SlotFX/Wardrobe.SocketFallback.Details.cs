using System.Runtime.CompilerServices;
using SlotFX.Core;

namespace SlotFX.Wardrobe;

// Accessories may occupy a finger or wrist while their vertices are
// weighted to a face or hair. Consult only the body's own archive for
// these references. No active face, hairstyle or appearance is changed.
internal static partial class SocketFallback
{
    private const string FaceTable="chara/xls/charadb/faceskeletontemplate.est";
    private static string Detail(int race,bool hair,int number){
        string part=(hair?"h":"f")+number.ToString("D4");
        return $"chara/human/c{race:D4}/skeleton/{(hair?"hair":"face")}/{part}/skl_c{race:D4}{part}.sklb";
    }
    private static int HairId(string name){
        if(name.Length<12||!name.StartsWith("j_ex_h",StringComparison.Ordinal)||name[10]!='_')return 0;
        int value=0;
        for(int i=6;i<10;i++){
            if(name[i] is <'0' or >'9')return 0;
            value=10*value+name[i]-'0';
        }
        return value;
    }
    private static bool Facial(string name)=>name.StartsWith("j_f_",StringComparison.Ordinal);
    private static bool DetailBone(Node n)=>Facial(n.Name)||HairId(n.Name)>0;
    private static readonly ConditionalWeakTable<object,Archive> Archives=new();
    private static Archive For(Func<string,byte[]?> read){
        // The instance method group can be allocated again for each load.
        // A weak owner keeps this immutable game-only cache session-local.
        object key=read.Target is DressingRoom room?room:read;
        return Archives.GetValue(key,static _=>new());
    }

    private sealed class Archive
    {
        private readonly Dictionary<int,Tree> bases=[];
        private readonly Dictionary<int,Dictionary<string,string>> faces=[];
        internal Tree? Primary(int race,Func<string,byte[]?> read){
            lock(bases)if(bases.TryGetValue(race,out var found))return found;
            var table=Decode(read(Base(race)),race,true);
            if(table!=null)lock(bases)if(bases.Count<32)bases[race]=table;
            return table;
        }
        internal Dictionary<string,string>? Faces(int race,Tree body,Func<string,byte[]?> read,CancellationToken token){
            lock(faces)if(faces.TryGetValue(race,out var seen))return seen;
            var raw=read(FaceTable);
            if(raw==null||raw.Length<4)return null;
            int n=BinaryPrimitives.ReadInt32LittleEndian(raw);
            if(n is <1 or >65536||raw.Length!=4+n*6)return null;
            var ids=new HashSet<int>();
            for(int i=0;i<n;i++){
                if(BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(6+4*i))!=race)continue;
                int id=BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(4+n*4+2*i));
                if(id==0)continue;
                ids.Add(id);
                if(id>9999||ids.Count>24)return null;
            }
            Dictionary<string,string> result=new(StringComparer.Ordinal);
            HashSet<string> conflicts=new(StringComparer.Ordinal);
            foreach(int id in ids){
                token.ThrowIfCancellationRequested();
                var tree=Decode(read(Detail(race,false,id)),race,false);
                if(tree==null)return null;
                foreach(var (bone,anchor) in Connections(tree,body,body)){
                    if(!Facial(bone)||conflicts.Contains(bone))continue;
                    if(result.TryGetValue(bone,out var old)&&old!=anchor){
                        conflicts.Add(bone);
                        result.Remove(bone);
                    }else result[bone]=anchor;
                }
            }
            lock(faces)if(faces.Count<32)faces[race]=result;
            return result;
        }
    }
    private static Dictionary<string,string>? Details(Rig rig,int race,Tree game,Func<string,byte[]?> read,
        CancellationToken token){
        Dictionary<string,string>? result=null;
        if(rig.Nodes.Any(n=>Facial(n.Name))){
            // Accept a name only if all archived faces that define it agree.
            // The actual facial hkaPose, when available, always wins.
            var matching=For(read).Faces(race,game,read,token);
            if(matching!=null)result=new(matching,StringComparer.Ordinal);
        }
        foreach(int id in rig.Nodes.Select(n=>HairId(n.Name)).Where(i=>i!=0).Distinct().Take(4)){
            token.ThrowIfCancellationRequested();
            var tree=Decode(read(Detail(race,true,id)),race,false);
            if(tree==null)continue;
            foreach(var (bone,anchor) in Connections(tree,game,game))
                if(HairId(bone)==id)(result??=new(StringComparer.Ordinal))[bone]=anchor;
        }
        return result;
    }
}
