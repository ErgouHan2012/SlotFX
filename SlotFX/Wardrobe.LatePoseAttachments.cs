using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

internal sealed partial class BodyPose
{
    // A hat, hairstyle or accessory can have its own hkaPose. Its shared
    // bone connects it to the primary skeleton in both bind and pose space.
    // Encoded indices are private to this snapshot and never sent to Havok.
    private const int FirstExtra=4096;
    private static readonly bool Connections=CheckConnections();
    private sealed class Branch
    {
        internal readonly BodyPose Bones=new();
        internal bool Active;
        internal Matrix4x4 BindCorrection,PoseCorrection;
    }
    private List<Branch>? branches;
    private Dictionary<string,int>? extraNames;
    private static bool CheckConnections(){
        try{ConnectionLayout();return true;}
        catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void ConnectionLayout(){
        ClientCompatibility.Layout<PartialSkeleton>(560,
            ("ConnectedParentBoneIndex",288,typeof(short)),("ConnectedBoneIndex",290,typeof(short)),
            ("Skeleton",360,typeof(Skeleton*)));
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private unsafe void Attach(Skeleton* skeleton,ActorId actor,int race,int partialCount){
        branches??=[];
        bool changed=false;
        for(int i=1;i<partialCount;i++){
            if(branches.Count<i)branches.Add(new());
            var link=branches[i-1];
            var child=link.Bones;
            int version=child.Generation;
            ref var partial=ref skeleton->PartialSkeletons[i];
            var parent=partial.ConnectedParentBoneIndex;
            var shared=partial.ConnectedBoneIndex;
            // A partially reloaded optional skeleton must not invalidate
            // primary body joints or other successfully attached branches.
            bool active=false;
            if((partial.Skeleton==null||partial.Skeleton==skeleton)&&
                (uint)parent<(uint)count&&valid[parent]&&shared>=0&&
                child.Snapshot(partial.GetHavokPose(0),actor,race,false,true)&&
                shared<child.count&&child.valid[shared]&&Matrix4x4.Invert(child.current[shared],out var inverseShared)){
                // finalBind = localBind * inverse(sharedBind) * parentBind
                // finalPose = localPose * inverse(sharedPose) * parentPose.
                // Already-connected global poses therefore receive no second
                // root transform, even if the actor has moved or been scaled.
                link.BindCorrection=inverse[parent]*child.bind[shared];
                link.PoseCorrection=inverseShared*current[parent];
                active=FxMath.Safe(link.BindCorrection)&&FxMath.Safe(link.PoseCorrection);
            }
            changed|=active!=link.Active||active&&version!=child.Generation;
            link.Active=active;
        }
        if(branches.Count>=partialCount){
            branches.RemoveRange(partialCount-1,branches.Count-partialCount+1);
            changed=true;
        }
        if(!changed)return;
        Generation++;
        extraNames??=new(StringComparer.Ordinal);
        extraNames.Clear();
        for(int i=0;i<branches.Count;i++){
            var link=branches[i];
            if(!link.Active)continue;
            foreach(var (name,index) in link.Bones.names){
                if(names.ContainsKey(name))continue;
                // Duplicates on two independent accessories are ambiguous.
                // Prefer the established body fallback over a wrong accessory.
                if(!extraNames.TryAdd(name,(i+1)*FirstExtra+index))extraNames[name]=-1;
            }
        }
    }
    private bool TryExtra(int encoded,bool world,out Matrix4x4 result){
        result=default;
        int branch=encoded/FirstExtra-1,index=encoded%FirstExtra;
        if(branches==null||(uint)branch>=(uint)branches.Count)return false;
        var link=branches[branch];var bones=link.Bones;
        if(!link.Active||index>=bones.count||!bones.valid[index])return false;
        var currentModel=bones.current[index]*link.PoseCorrection;
        result=world?currentModel*World:link.BindCorrection*bones.inverse[index]*currentModel;
        return FxMath.Safe(result);
    }
}
