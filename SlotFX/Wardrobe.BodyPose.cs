using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using GameObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using Character=FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

// Snapshot in framework update or immediately before scene submission on the
// same thread. Workers and the D3D callback never dereference a game object.
internal sealed partial class BodyPose
{
    private static readonly string? Layout=ClientCompatibility.InspectClothing();
    private static readonly string? HeldLayout=ClientCompatibility.InspectHeldModel();
    private ActorId owner;
    private nint bindAddress,namesAddress;
    private int count;
    private bool sampleReady;
    private readonly Dictionary<string,int> names=new(StringComparer.Ordinal);
    private Matrix4x4[] inverse=[],current=[],bind=[];
    private int[] parents=[];
    private bool[] valid=[];
    internal static bool Available=>Scene.CanReadScene&&Layout==null;
    internal int Generation {get;private set;}
    internal Matrix4x4 World {get;private set;}
    internal int Race {get;private set;}
    internal void Clear(){
        owner=default;count=0;names.Clear();Race=0;World=default;sampleReady=false;Generation++;
        branches=null;extraNames=null;
    }
    internal static int ReadRace(ActorId id)=>Available&&id.Draw!=0&&id.Skeleton!=0&&id.Address!=0?RaceCore(id):0;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe int RaceCore(ActorId id){
        var human=(Human*)id.Draw;
        if((nint)((GameObject*)id.Address)->DrawObject!=id.Draw||(nint)human->Skeleton!=id.Skeleton)return 0;
        return human->RaceSexId;
    }
    internal readonly record struct HandSample(nint Draw,nint Table,SnapshotIdentity Rig,
        ushort Id,ushort Part,ushort Variant,ushort RecordId,ushort RecordType,ushort RecordVariant);
    internal bool Capture(ActorId id,Slot? hand=null,bool includeAttachments=false){
        HandSample sample=default;
        return Capture(id,hand,includeAttachments,ref sample,false,false);
    }
    internal bool Capture(ActorId id,Slot? hand,bool includeAttachments,ref HandSample sample,bool late,bool parentCleared){
        sampleReady=false;
        int race=ReadRace(id);
        if(race is <=0 or >9999)return false;
        if(hand is Slot.MainHand or Slot.OffHand){
            if(!Scene.Compatibility.CanReadHandAppearance||HeldLayout!=null)return false;
            var skeleton=HeldSkeleton(id,hand.Value,ref sample,late,parentCleared);
            if(skeleton==0)return false;
            return sampleReady=CaptureCore(id with{Skeleton=skeleton},race,true,includeAttachments);
        }
        return sampleReady=CaptureCore(id,race,false,includeAttachments);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe nint HeldSkeleton(ActorId id,Slot hand,ref HandSample sample,bool late,bool parentCleared){
        var pair=((Character*)id.Address)->DrawData.WeaponData;
        if(pair.Length<2)return 0;
        ref var slot=ref pair[hand==Slot.MainHand?0:1];
        var draw=slot.DrawData.DrawObject;
        if(draw==null||late&&(sample.Draw!=(nint)draw||sample.Table!=(nint)draw->VirtualTable))return 0;
        if(draw->VirtualTable==null||draw->VirtualTable->GetObjectType==null||
            !draw->IsVisible&&!(late&&parentCleared)||
            draw->GetObjectType()!=ObjectType.CharacterBase)return 0;
        var model=(CharacterBase*)draw;
        if(model->VirtualTable->GetModelType==null||model->GetModelType()!=CharacterBase.ModelType.Weapon)return 0;
        var weapon=(Weapon*)draw;
        if(weapon->ModelSetId==0||!SnapshotIdentity.TryRead((nint)weapon->Skeleton,out var rig))return 0;
        var record=slot.ModelId;
        var observed=new HandSample((nint)draw,(nint)draw->VirtualTable,rig,weapon->ModelSetId,weapon->SecondaryId,weapon->Variant,
            record.Id,record.Type,record.Variant);
        if(late&&observed!=sample)return 0;
        sample=observed;
        return rig.Skeleton;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private unsafe bool CaptureCore(ActorId id,int race,bool weapon,bool includeAttachments){
        var sk=(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton*)id.Skeleton;
        if(sk->PartialSkeletonCount==0||sk->PartialSkeletons==null)return false;
        var t=sk->Transform;
        if(!FxMath.TryTrs(t.Scale,t.Rotation,t.Position,out var world)||
            !Snapshot(sk->PartialSkeletons[0].GetHavokPose(0),id,race,weapon,false))return false;
        World=world;
        if(includeAttachments&&Connections&&sk->PartialSkeletonCount is >1 and <=32)
            Attach(sk,id,race,sk->PartialSkeletonCount);
        else if(branches!=null){
            branches=null;extraNames=null;Generation++;
        }
        return valid[names["n_root"]];
    }
    private unsafe bool Snapshot(hkaPose* pose,ActorId id,int race,bool weapon,bool child){
        if(pose==null||pose->Skeleton==null)return false;
        var bones=pose->Skeleton->Bones;
        var rest=pose->Skeleton->ReferencePose;
        var parent=pose->Skeleton->ParentIndices;
        int n=bones.Length;
        if(n is <=0 or >4096||bones.Data==null||rest.Data==null||parent.Data==null||parent.Length<n||rest.Length<n)return false;
        if(child&&n>1024)return false;
        if(id!=owner||race!=Race||n!=count||bindAddress!=(nint)rest.Data||namesAddress!=(nint)bones.Data){
            Clear();
            Allocate(n);
            for(int i=0;i<n;i++){
                int p=parent.Data[i];
                if(p< -1||p>=i||!Matrix(rest.Data[i],out var transform))return false;
                string? name=bones.Data[i].Name.String;
                if(!string.IsNullOrWhiteSpace(name))names.TryAdd(name,i);
                if(!Bind(i,p,transform))return false;
            }
            if(!child&&!names.ContainsKey("n_root")){
                if(!weapon||!names.TryGetValue("n_hara",out var hara))return false;
                names["n_root"]=hara;
            }
            owner=id;Race=race;count=n;bindAddress=(nint)rest.Data;namesAddress=(nint)bones.Data;
        }
        if(!SnapshotPose.Open(pose,n,out var snapshot))return false;
        for(int i=0;i<n;i++){
            if(!snapshot.Read(i,out var transform,out bool local)||!Matrix(transform,out var frame)){
                current[i]=default;valid[i]=false;continue;
            }
            valid[i]=true;
            if(local&&parents[i]>=0){
                frame*=current[parents[i]];
                valid[i]=valid[parents[i]]&&FxMath.Safe(frame);
            }
            current[i]=frame;
        }
        return true;
    }
    private static bool Matrix(hkQsTransformf a,out Matrix4x4 m)=>FxMath.TryTrs(
        new(a.Scale.X,a.Scale.Y,a.Scale.Z),new(a.Rotation.X,a.Rotation.Y,a.Rotation.Z,a.Rotation.W),
        new(a.Translation.X,a.Translation.Y,a.Translation.Z),out m);
    private void Allocate(int n){
        if(inverse.Length==n)return;
        inverse=new Matrix4x4[n];bind=new Matrix4x4[n];current=new Matrix4x4[n];parents=new int[n];valid=new bool[n];
    }
    private bool Bind(int i,int parent,Matrix4x4 matrix){
        parents[i]=parent;
        bind[i]=parent>=0?matrix*bind[parent]:matrix;
        return Matrix4x4.Invert(bind[i],out inverse[i])&&FxMath.Safe(inverse[i]);
    }
    internal int Resolve(string bone,Slot slot,out bool fallback){
        fallback=false;
        if(names.TryGetValue(bone,out int found))return found;
        if(extraNames!=null&&extraNames.TryGetValue(bone,out int extra)&&extra>=0)return extra;
        fallback=true;
        if(slot.IsWeapon())return names.GetValueOrDefault("n_hara",names.GetValueOrDefault("n_root",-1));
        // Equipment-specific secondary bones can be absent on another hat.
        // In that case the corresponding body joint still follows the pose.
        return names.GetValueOrDefault(Primary(bone,slot),-1);
    }
    internal static string Primary(string bone,Slot slot)=>slot switch{
            Slot.Head or Slot.Ears=>"j_kao",
            Slot.Neck=>"j_kubi",
            Slot.Hands or Slot.Wrists=>bone.EndsWith("_l",StringComparison.Ordinal)?"j_te_l":"j_te_r",
            Slot.LeftRing=>"j_te_l",Slot.RightRing=>"j_te_r",
            Slot.Feet=>bone.EndsWith("_l",StringComparison.Ordinal)?"j_asi_b_l":"j_asi_b_r",
            Slot.Body=>"j_sebo_c",Slot.Legs=>"j_kosi",
            _=>"n_root"
        };
    // Foot/contact samples are model-space bones transformed into world
    // space exactly once. Skinning palettes contain the inverse bind and
    // must never be used as bone sockets.
    internal bool TryBoneWorld(string name,out Matrix4x4 world){
        if(names.TryGetValue(name,out int index))return TryBoneWorld(index,out world);
        return TryBoneWorld(extraNames?.GetValueOrDefault(name,-1)??-1,out world);
    }
    internal bool TryBoneWorld(int index,out Matrix4x4 world){
        world=default;
        if(index>=FirstExtra&&sampleReady)return TryExtra(index,true,out world);
        if(!sampleReady||(uint)index>=(uint)count||!valid[index])return false;
        world=current[index]*World;
        return FxMath.Safe(world);
    }
    internal bool TryPalette(int index,out Matrix4x4 m){
        m=default;
        if(index>=FirstExtra&&sampleReady)return TryExtra(index,false,out m);
        if(!sampleReady||(uint)index>=(uint)count||!valid[index])return false;
        m=inverse[index]*current[index];
        return FxMath.Safe(m);
    }
}

internal sealed class Garment
{
    internal readonly EquipmentModel Model;
    internal readonly bool HasSkin;
    internal readonly GearVfxPlayer? Light;
    private double? lightEpoch;
    internal double Phase(double seconds)=>Math.Max(0,seconds-(lightEpoch??=seconds));
    private readonly Slot slot;
    internal Slot Slot=>slot;
    private readonly Pose pose;
    private readonly int[] lookup;
    private int version=-1;
    private BodyPose? bound;
    private readonly SocketMotion.Player? motion;
    internal int MovingChains=>motion?.Active??0;
    internal void ResetMotion()=>motion?.Reset();
    internal int Substitutions {get;private set;}
    internal Garment(EquipmentModel model,Slot slot){
        this.slot=slot;Model=model;
        Light=model.Light?.CreatePlayer();
        motion=model.Motion?.Create();
        HasSkin=!model.LightOnly&&model.Rig.Parts.Any(p=>model.Rig.Geometry[p.Geometry].Surface.Gear is {} g&&(g.Maps&GearMaps.Skin)!=0);
        pose=new Pose(model.Rig);pose.Evaluate(null,0);
        lookup=new int[model.Rig.Nodes.Length];
    }
    internal bool Frame(BodyPose actor,out MeshFrame frame,Vector3? skinColor=null,double? motionSeconds=null){
        frame=default;
        if(Model.LightOnly||actor.Race!=Model.Race){ResetMotion();return false;}
        if(!ReferenceEquals(bound,actor)||actor.Generation!=version){
            Substitutions=0;
            for(int i=0;i<lookup.Length;i++){
                lookup[i]=actor.ResolveGarment(Model.Rig.Nodes[i].Name,slot,Model.Anchors?[i],out bool fallback);
                if(fallback)Substitutions++;
            }
            bound=actor;version=actor.Generation;
        }
        for(int i=0;i<lookup.Length;i++){
            if(!actor.TryPalette(lookup[i],out var matrix)){ResetMotion();return false;}
            pose.Palettes[0][i]=Model.Deform is {} adjustment?adjustment[i]*matrix:matrix;
        }
        motion?.Apply(actor,lookup,pose.Palettes[0],motionSeconds);
        frame=new(Model.Rig,pose,actor.World,SkinColor:skinColor,Clothing:1<<(int)slot);
        return true;
    }
}
