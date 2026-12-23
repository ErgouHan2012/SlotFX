using SlotFX.Core;

namespace SlotFX.Wardrobe;

// Read the first hkaSkeleton in a known SKLB tagfile. Reference matrices
// are requested only for optional PHYB playback. No Havok object is created.
internal static partial class SocketFallback
{
    private const int FileLimit=2<<20;
    internal sealed record Tree(string[] Names,int[] Parents,int[] Pins)
    {
        internal readonly HashSet<string> Known=new(Names,StringComparer.Ordinal);
        internal Matrix4x4[]? Rest {get;init;}
    }
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static int Signed(ReadOnlySpan<byte> bytes,ref int next){
        // All accepted table sizes, indices and UTF-8 lengths fit in 14 bits.
        if((uint)next>=(uint)bytes.Length)throw new InvalidDataException();
        int encoded=bytes[next++];
        if(encoded>=128){
            if(next>=bytes.Length||bytes[next] is 0 or >=128)throw new InvalidDataException();
            encoded=(encoded&127)|(bytes[next++]<<7);
        }
        if(encoded==1)throw new InvalidDataException();
        return (encoded&1)!=0?-(encoded>>1):encoded>>1;
    }
    private static int Section(ReadOnlySpan<byte> tag,ReadOnlySpan<byte> marker){
        int at=tag.IndexOf(marker);
        return at<0?int.MaxValue:at+marker.Length;
    }
    internal static Tree? Decode(byte[]? raw,int race,bool primary,bool reference=false){
        if(raw==null||raw.Length is <64 or >FileLimit||race is <1 or >9999)return null;
        try{
            ReadOnlySpan<byte> b=raw;
            if(!b.StartsWith("blks"u8))return null;
            var version=b.Slice(4,4);
            bool narrow=version.SequenceEqual("0111"u8)||version.SequenceEqual("0021"u8);
            bool multi=version.SequenceEqual("1031"u8);
            if(!narrow&&!multi&&!version.SequenceEqual("0031"u8))return null;
            int header=narrow?12:20;
            if(BinaryPrimitives.ReadUInt32LittleEndian(b[header..])!=race)return null;
            int start=narrow?BinaryPrimitives.ReadUInt16LittleEndian(b[10..]):BinaryPrimitives.ReadInt32LittleEndian(b[12..]);
            if(start<header+4||start>b.Length-64)return null;
            var tag=b[start..];
            if(BinaryPrimitives.ReadUInt32LittleEndian(tag)!=0xCAB00D1E||tag.IndexOf("hkaSkeleton"u8)<0)return null;
            int[] pins=[];
            if(!primary){
                if(multi){
                    int end=BinaryPrimitives.ReadInt32LittleEndian(b[8..]);
                    if(end<42||end>start||end>104||(end&1)!=0)return null;
                    var list=new List<int>();
                    bool stopped=false;
                    for(int i=40;i<end;i+=2){
                        int pin=BinaryPrimitives.ReadUInt16LittleEndian(b[i..]);
                        if(pin==65535){stopped=true;continue;}
                        // Some 1301 files align the pin table by writing
                        // zero words after the 0xffff terminator (e9910).
                        if(stopped){if(pin!=0)return null;continue;}
                        if(list.Contains(pin))return null;
                        list.Add(pin);
                    }
                    if(list.Count==0)return null;
                    pins=list.ToArray();
                }else pins=[BinaryPrimitives.ReadUInt16LittleEndian(b[(narrow?8:16)..])];
            }
            int native=Section(tag,[0x3c,0,0x73]);
            int edited=Section(tag,[0x1e,0,0x7f]);
            int extended=Section(tag,[0x1e,0,0xb7,1]);
            // Body tagfiles also carry animation mapper skeletons after
            // the reference one. Never merge their names or parent tables.
            int at=Math.Min(native,Math.Min(edited,extended));
            if(at==int.MaxValue)return null;
            int count=Signed(tag,ref at);
            if(count is <1 or >1024||count<pins.Length||at>=tag.Length||tag[at++]!=8)return null;
            int[] parent=new int[count];
            for(int i=0;i<count;i++){
                int p=Signed(tag,ref at);
                if(p< -1||p>=i||primary&&i>0&&p<0)return null;
                parent[i]=p;
            }
            if(Signed(tag,ref at)!=count||at>=tag.Length||tag[at++]!=1)return null;
            string[] names=new string[count];
            for(int i=0;i<count;i++){
                int width=Signed(tag,ref at);
                if(width is <1 or >255||at>tag.Length-width)return null;
                var text=Utf8.GetString(tag.Slice(at,width));
                if(text.Any(char.IsControl))return null;
                names[i]=text;
                at+=width;
            }
            if(primary&&names[0]!="n_root"||Signed(tag,ref at)!=count||at>tag.Length-count*48)return null;
            var rest=reference?new Matrix4x4[count]:null;
            for(int i=0;i<count;i++){
                float norm=0;
                int row=at;
                for(int k=0;k<12;k++,at+=4){
                    float value=BinaryPrimitives.ReadSingleLittleEndian(tag[at..]);
                    if(!float.IsFinite(value))return null;
                    if(k is >=4 and <8)norm+=value*value;
                }
                if(!(norm>=.989f&&norm<=1.011f))return null;
                if(rest==null)continue;
                var f=MemoryMarshal.Cast<byte,float>(tag.Slice(row,48));
                var rot=Quaternion.Normalize(new(f[4],f[5],f[6],f[7]));
                var matrix=Matrix4x4.CreateScale(f[8],f[9],f[10])*Matrix4x4.CreateFromQuaternion(rot);
                matrix.Translation=new(f[0],f[1],f[2]);
                rest[i]=parent[i]<0?matrix:matrix*rest[parent[i]];
                // Keep ordinary name-based attachment if the optional rest
                // data cannot support a physically meaningful local frame.
                if(!FxMath.Safe(rest[i])||f[8]<=0||f[9]<=0||f[10]<=0)rest=null;
            }
            var tree=new Tree(names,parent,pins){Rest=rest};
            return tree.Known.Count==names.Length?tree:null;
        }catch(Exception e)when(e is InvalidDataException or DecoderFallbackException){return null;}
    }
    internal static Dictionary<string,string> Connections(Tree branch,Tree game,Tree source){
        var map=new Dictionary<string,string>(StringComparer.Ordinal);
        // In multi-pin SKLB the first N names can be nested, e.g. two arm
        // anchors inside a spine tree. Always use the closest connected pin.
        string?[] target=new string?[branch.Names.Length];
        for(int i=0;i<branch.Names.Length;i++){
            string bone=branch.Names[i];
            if(i<branch.Pins.Length){
                int pin=branch.Pins[i];
                if((uint)pin>=(uint)source.Names.Length)continue;
                var name=source.Names[pin];
                if(source.Known.Contains(bone)&&bone!=name)continue;
                if(game.Known.Contains(name))target[i]=name;
            }else if(branch.Parents[i]>=0)target[i]=target[branch.Parents[i]];
            if(target[i] is {} anchor&&!game.Known.Contains(bone))map.Add(bone,anchor);
        }
        return map;
    }
    private static Dictionary<string,string> Extensions(Tree supplied,Tree game){
        var map=new Dictionary<string,string>(StringComparer.Ordinal);
        string?[] nearest=new string?[supplied.Names.Length];
        for(int i=0;i<supplied.Names.Length;i++){
            string bone=supplied.Names[i];
            if(game.Known.Contains(bone)){nearest[i]=bone;continue;}
            int p=supplied.Parents[i];
            if(p<0||nearest[p] is not {} name)continue;
            nearest[i]=name;
            map.Add(bone,name);
        }
        return map;
    }
}

