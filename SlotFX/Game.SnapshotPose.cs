using System.Runtime.CompilerServices;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using static SlotFX.Game.ClientCompatibility;

namespace SlotFX.Game;

// The two pose arrays can contain a mixture of old and current bones.
// Read their existing synchronization evidence without mutating Havok or
// retaining pointers past this sampling call. Flag enum values are bit indices.
internal readonly unsafe ref struct SnapshotPose
{
    internal static readonly bool SupportsFlags=Inspect();
    private const uint LocalDirty=1u<<(int)hkaPose.BoneFlag.BoneLocalDirty;
    private const uint ModelDirty=1u<<(int)hkaPose.BoneFlag.BoneModelDirty;
    private readonly hkQsTransformf* model;
    private readonly hkQsTransformf* local;
    private readonly uint* flags;
    private readonly bool modelSynced,localSynced;
    private readonly int count;

    private static bool Inspect(){
        try{Validate();return true;}catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Validate(){
        Layout<hkaPose>(80,("BoneFlags",40,typeof(hkArray<uint>)));
        Layout<hkArray<uint>>(16,("Data",0,typeof(uint*)),("Length",8,typeof(int)));
        Constant<hkaPose.BoneFlag>("BoneLocalDirty",0);
        Constant<hkaPose.BoneFlag>("BoneModelDirty",1);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadFlags(hkaPose* pose,int count,out uint* flags){
        var bits=pose->BoneFlags;
        flags=bits.Data;
        return flags==null?bits.Length==0:bits.Length==count;
    }
    private SnapshotPose(int count,hkQsTransformf* model,hkQsTransformf* local,uint* flags,bool modelSynced,bool localSynced){
        this.count=count;this.model=model;this.local=local;this.flags=flags;
        this.modelSynced=modelSynced;this.localSynced=localSynced;
    }
    internal static bool Open(hkaPose* pose,int count,out SnapshotPose snapshot){
        snapshot=default;
        if(pose==null||count is <1 or >4096||pose->ModelInSync>1||pose->LocalInSync>1)return false;
        uint* flags=null;
        if(SupportsFlags&&!ReadFlags(pose,count,out flags))return false;
        var m=pose->ModelPose;var l=pose->LocalPose;
        var model=m.Length>=count&&m.Length<=4096&&(flags!=null||pose->ModelInSync!=0)?m.Data:null;
        var local=l.Length>=count&&l.Length<=4096&&(flags!=null||pose->LocalInSync!=0)?l.Data:null;
        if(model==null&&local==null)return false;
        snapshot=new(count,model,local,flags,pose->ModelInSync==1,pose->LocalInSync==1);
        return true;
    }
    internal bool Read(int index,out hkQsTransformf transform,out bool isLocal){
        transform=default;isLocal=false;
        if((uint)index>=(uint)count)return false;
        uint dirty=flags==null?0:flags[index];
        // Unexpected auxiliary bits cannot certify a partially evaluated
        // pose. A complete synchronized array remains valid unless its
        // own dirty bit explicitly contradicts that global guarantee.
        bool known=(dirty&~(LocalDirty|ModelDirty))==0;
        bool useModel=model!=null&&(dirty&ModelDirty)==0&&(known||modelSynced);
        bool useLocal=local!=null&&(dirty&LocalDirty)==0&&(known||localSynced);
        if(!useModel&&!useLocal)return false;
        isLocal=useLocal&&(!useModel||!modelSynced&&localSynced);
        transform=isLocal?local[index]:model[index];
        return true;
    }
}
