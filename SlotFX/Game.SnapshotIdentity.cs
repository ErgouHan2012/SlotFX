using FFXIVClientStructs.FFXIV.Client.Graphics.Render;

namespace SlotFX.Game;

// Addresses here are compared as identities only. Every read starts from the
// currently validated actor or hand. Animation buffers may legitimately swap.
internal readonly record struct SnapshotIdentity(nint Skeleton,nint Parts,int Count,nint Definition,nint Names,int Bones)
{
    internal unsafe bool SameContainer(nint address){
        var sk=(Skeleton*)address;
        return address!=0&&address==Skeleton&&(nint)sk->PartialSkeletons==Parts&&sk->PartialSkeletonCount==Count;
    }
    internal static unsafe bool TryRead(nint address,out SnapshotIdentity identity){
        identity=default;
        var sk=(Skeleton*)address;
        if(sk==null||sk->PartialSkeletons==null||sk->PartialSkeletonCount<1)return false;
        var pose=sk->PartialSkeletons[0].GetHavokPose(0);
        if(pose==null||pose->Skeleton==null)return false;
        var bones=pose->Skeleton->Bones;
        if(bones.Data==null||bones.Length is <=0 or >4096)return false;
        identity=new(address,(nint)sk->PartialSkeletons,sk->PartialSkeletonCount,(nint)pose->Skeleton,(nint)bones.Data,bones.Length);
        return true;
    }
}
