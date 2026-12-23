using SlotFX.Core;
using static SlotFX.Core.PenFormat;

namespace SlotFX.Wardrobe;

// Vanilla race codes form a tree in the game's human.pbd. The matrices
// convert a parent's bind space to the child's before the live skin pose.
internal sealed partial class RaceMap
{
    internal const string Path="chara/xls/bonedeformer/human.pbd";
    private sealed record Step(int Parent,Dictionary<string,Matrix4x4> Matrices);
    private readonly Dictionary<int,Step> tree=[];
    internal static readonly RaceMap Empty=new();
    private RaceMap(){}
    internal RaceMap(byte[] bytes,Func<string,byte[]?>? archive=null){
        this.archive=archive;
        var d=new PackedData(bytes);
        int count=d.Size(0);
        Require(count is >=1 and <=256,"体型表大小无效");
        d.Bounds(4,count*20);
        int edges=4+count*12;
        for(int i=0;i<count;i++){
            int at=4+i*12;
            int race=d.U16(at),entry=d.U16(at+2),offset=d.Size(at+4);
            Require(entry<count,"体型索引越界");
            int parent=d.U16(edges+8*entry);
            int parentRace=0;
            if(parent!=65535){
                Require(parent<count,"体型父级越界");
                int owner=d.U16(edges+8*parent+6);
                Require(owner<count,"体型父模型越界");
                parentRace=d.U16(4+12*owner);
            }
            var transforms=new Dictionary<string,Matrix4x4>(StringComparer.Ordinal);
            tree.Add(race,new(parentRace,transforms));
            if(offset==0)continue;
            int n=d.Size(offset);
            Require(n<=4096,"体型骨骼过多");
            int start=offset+4+((n+1)&~1)*2;
            d.Bounds(start,48*n);
            for(int j=0;j<n;j++){
                string bone=d.Text(offset,bytes.Length-offset,d.U16(offset+4+2*j));
                int m=start+j*48;
                var value=new Matrix4x4(d.Float(m),d.Float(m+16),d.Float(m+32),0,
                    d.Float(m+4),d.Float(m+20),d.Float(m+36),0,d.Float(m+8),d.Float(m+24),d.Float(m+40),0,
                    d.Float(m+12),d.Float(m+28),d.Float(m+44),1);
                Require(FxMath.Safe(value),"体型矩阵无效");
                transforms[bone]=value;
            }
        }
    }
    internal IEnumerable<int> Ancestors(int race){
        for(int i=0;i<16&&race>0;i++){
            yield return race;
            if(!tree.TryGetValue(race,out var step))yield break;
            race=step.Parent;
        }
    }
    internal Matrix4x4[]? Adjust(Rig rig,int from,int to,Slot slot,string?[]? anchors=null){
        if(from==to||tree.Count==0)return null;
        var steps=Ancestors(to).ToList();
        int depth=steps.IndexOf(from);
        if(depth<=0)return null;
        var result=Enumerable.Repeat(Matrix4x4.Identity,rig.Nodes.Length).ToArray();
        for(int n=depth-1;n>=0;n--){
            var table=tree[steps[n]].Matrices;
            for(int i=0;i<rig.Nodes.Length;i++){
                string bone=rig.Nodes[i].Name;
                if(!table.TryGetValue(bone,out var m)&&
                    !(anchors?[i] is {} parent&&table.TryGetValue(parent,out m))&&
                    !(bone.StartsWith("j_ex_",StringComparison.Ordinal)&&table.TryGetValue(BodyPose.Primary(bone,slot),out m)))continue;
                result[i]*=m;
            }
        }
        return result;
    }
}
