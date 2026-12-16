namespace SlotFX.Core;

// A stand is a separate activation channel. It is never an inventory slot.
// Keep the only variable input here bounded to a set of hashes, never a resource
// path. All character paths are built locally from a checked pose and race ID.
internal sealed partial record StandBinding(string Bone,string[] Loops)
{
    internal const int MaxLoops=64, MaxPap=32*1024*1024;
    private static readonly string[] Anchors=["n_root","n_buki_l","n_buki_r","n_throw","j_te_l","j_te_r","j_sebo_c"];
    internal static string Pap(ushort race,ushort pose){
        PenFormat.Require(race is >0 and <=9999&&pose is >=1 and <=6,"站姿或种族编号无效");
        return $"chara/human/c{race:D4}/animation/a0001/bt_common/emote/pose{pose:D2}_loop.pap";
    }
    internal void Validate(){
        PenFormat.Require(Array.IndexOf(Anchors,Bone)>=0,"站姿挂点不受支持");
        PenFormat.Require(Loops is { Length: >0 and <=MaxLoops }&&Loops.All(s=>s is {Length:64}&&
            s.All(c=>char.IsAsciiHexDigit(c)&&!char.IsUpper(c)))&&Loops.Distinct().Count()==Loops.Length,
            "站姿循环指纹缺失、重复或超出上限");
    }
    internal static StandBinding Read(byte[] weights){
        var table=weights.AsSpan(RigAtlas.Start+(RigAtlas.Rows-1)*PenFormat.SkinWidth*4,PenFormat.SkinWidth*4);
        PenFormat.Require(table[112]==1&&table[113]<Anchors.Length&&table[114] is >0 and <=MaxLoops&&table[115]==0,
            "不支持的站姿绑定表");
        var loops=new string[table[114]];
        for(int i=0;i<loops.Length;i++)loops[i]=Convert.ToHexStringLower(table.Slice(116+32*i,32));
        var stand=new StandBinding(Anchors[table[113]],loops);
        stand.Validate();
        return stand;
    }
}
