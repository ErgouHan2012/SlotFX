using Dalamud.Plugin.Services;
using SlotFX.Core;
using SlotFX.Wardrobe;

namespace SlotFX.Footprints;

internal readonly record struct FootMarkers(Vector3 Left,Vector3 Right)
{
    internal static string Path(int race)=>$"chara/human/c{race:D4}/skeleton/base/b0001/eid_c{race:D4}b0001.eid";
    internal static bool TryRead(ReadOnlySpan<byte> eid,out FootMarkers markers){
        markers=default;
        if(eid.Length<16||!eid.StartsWith("die\0"u8)||!eid[4..].StartsWith("2101"u8))return false;
        int count=BinaryPrimitives.ReadInt32LittleEndian(eid[8..]);
        if(count is <2 or >2048||eid.Length!=16+64*count)return false;
        int mask=0;
        Vector3 left=default,right=default;
        for(int i=0;i<count;i++){
            var record=eid.Slice(16+i*64,64);
            int id=BinaryPrimitives.ReadInt32LittleEndian(record[32..]);
            if(id is not (34 or 35))continue;
            int bit=id==34?1:2;
            if((mask&bit)!=0||!record.StartsWith(id==34?"j_asi_d_r\0"u8:"j_asi_d_l\0"u8))return false;
            var offset=new Vector3(BinaryPrimitives.ReadSingleLittleEndian(record[36..]),
                BinaryPrimitives.ReadSingleLittleEndian(record[40..]),BinaryPrimitives.ReadSingleLittleEndian(record[44..]));
            if(!float.IsFinite(offset.LengthSquared())||offset.LengthSquared() is <.0001f or >.16f)return false;
            if(id==34)right=offset;else left=offset;
            mask|=bit;
        }
        if(mask!=3)return false;
        markers=new(left,right);
        return true;
    }
}

internal readonly record struct FootPoint(Vector3 Sole,Vector3 Ankle,Vector3 Toe)
{
    internal static FootPoint Transform(Vector3 marker,Matrix4x4 ankle,Matrix4x4 toe)=>
        new(Vector3.Transform(marker,ankle),ankle.Translation,toe.Translation);
    internal static FootPoint Mix(FootPoint a,FootPoint b,float t)=>new(
        Vector3.Lerp(a.Sole,b.Sole,t),Vector3.Lerp(a.Ankle,b.Ankle,t),Vector3.Lerp(a.Toe,b.Toe,t));
    internal bool Valid(Vector3 at)=>Vector3.DistanceSquared(at,Sole)<9&&
        Vector3.DistanceSquared(Sole,Ankle)<1&&Vector3.DistanceSquared(Toe,Ankle) is >.000001f and <1;
}

internal readonly record struct FootPose(Vector3 Position,Vector3 Forward,FootPoint Left,FootPoint Right)
{
    internal FootPoint Select(bool right)=>right?Right:Left;
    internal bool Valid=>Left.Valid(Position)&&Right.Valid(Position)&&Forward.LengthSquared() is >.000001f and <100;
}

internal sealed class FootBones(IDataManager game)
{
    private readonly BodyPose body=new();
    private FootMarkers markers;
    private int race;
    private double retryAt;
    internal int Generation=>body.Generation;
    internal bool HasMarkers=>race!=0;
    internal void Clear(){
        body.Clear();race=0;retryAt=0;
    }
    internal bool Read(ActorId actor,Vector3 position,double now,out FootPose pose){
        pose=default;
        if(!body.Capture(actor))return false;
        if(race!=body.Race){
            if(now<retryAt)return false;
            race=0;retryAt=now+2;
            // One small base-skeleton EID per body, not tied to a shoe slot.
            if(!FootMarkers.TryRead(game.GetFile(FootMarkers.Path(body.Race))?.Data,out markers))return false;
            race=body.Race;retryAt=0;
        }
        if(!body.TryBoneWorld("j_asi_d_l",out var left)||!body.TryBoneWorld("j_asi_e_l",out var leftToe)||
            !body.TryBoneWorld("j_asi_d_r",out var right)||!body.TryBoneWorld("j_asi_e_r",out var rightToe))return false;
        // TryBoneWorld already includes the full skeleton transform exactly once.
        pose=new(position,Vector3.TransformNormal(Vector3.UnitZ,body.World),
            FootPoint.Transform(markers.Left,left,leftToe),FootPoint.Transform(markers.Right,right,rightToe));
        return pose.Valid;
    }
}
