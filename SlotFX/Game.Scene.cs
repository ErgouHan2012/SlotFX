using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using GameObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using VisibilityFlags=FFXIVClientStructs.FFXIV.Client.Game.Object.VisibilityFlags;
using SlotFX.Core;
using TerraFX.Interop.DirectX;

namespace SlotFX.Game;

// All FFXIVClientStructs access is read-only, synchronous and re-resolved for the current frame.
internal unsafe static partial class Scene
{
    internal static readonly ClientCompatibility Compatibility=ClientCompatibility.Inspect();
    internal static readonly string Current=Compatibility.Version;
    internal static bool CanReadScene=>Compatibility.CanRead;
    internal enum Status { Ready, Inactive, NotVisible, NotHuman, Loading, MissingRoot, InvalidTransform, IncompatibleLayout }
    internal static string Reason(Status s)=>s switch {
        Status.Ready=>"已读取角色根骨",
        Status.NotVisible=>"角色暂时不可见",
        Status.NotHuman=>"当前角色不使用人形骨架",
        Status.Loading=>"等待模型和骨架",
        Status.MissingRoot=>"当前姿势没有可读取的 n_root",
        Status.InvalidTransform=>"根骨变换无效",
        Status.IncompatibleLayout=>"角色读取已暂停 · "+Compatibility.SceneError,
        _=>"等待可用的角色"
    };
    internal static Status Read(IPlayerCharacter player,uint territory,Span<Gear> gear,out ActorId id,out Matrix4x4 anchor)
        =>Read(player,territory,gear,out id,out anchor,out _);
    internal static Status Read(IPlayerCharacter player,uint territory,Span<Gear> gear,out ActorId id,out Matrix4x4 anchor,out HandReadings hands)
    {
        gear.Clear();hands=default;
        id=default;anchor=default;
        if(!CanReadScene)return Status.IncompatibleLayout;
        var status=ReadCore(player,territory,gear,out id,out anchor);
        if(status==Status.Ready&&gear.Length>(int)Slot.OffHand&&Compatibility.CanReadHands)
            hands=ReadHands(id.Address,gear);
        return status;
    }
    // CN facewear styles use GlassesSlot 0. This is the model and color rendered
    // on this Human, including overrides and pose copies. GlassesIds are sheet rows.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Gear ReadFacewear(Human* human){
        var glasses=human->GlassesModels;
        if(glasses.IsEmpty)return default;
        var model=glasses[0];
        return Slot.Facewear.Valid(model.Id,0)?new Gear(model.Id,model.Variant):default;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Status ReadCore(IGameObject player,uint territory,Span<Gear> gear,out ActorId id,out Matrix4x4 anchor)
    {
        id=default;anchor=default;
        if(!player.IsValid()||player.Address==0 || gear.Length<SlotRules.Wearables)return Status.Inactive;
        var obj=(GameObject*)player.Address;
        var draw=obj->DrawObject;
        if(draw==null||draw->VirtualTable==null)return Status.Loading;
        if(!draw->IsVisible || (obj->RenderFlags & VisibilityFlags.Model)!=0)return Status.NotVisible;
        if(draw->GetObjectType()!=ObjectType.CharacterBase || ((CharacterBase*)draw)->GetModelType()!=CharacterBase.ModelType.Human)return Status.NotHuman;
        var human=(Human*)draw;
        var equipment=human->EquipmentModels;
        if(equipment.Length<SlotRules.Wearables)return Status.Loading;
        for(int i=0;i<SlotRules.Wearables;i++)gear[i]=new Gear(equipment[i].Id,equipment[i].Variant);
        if(gear.Length>(int)Slot.Facewear&&Compatibility.CanReadFacewear)
            gear[(int)Slot.Facewear]=ReadFacewear(human);
        var sk=human->Skeleton;
        if(sk==null||sk->PartialSkeletonCount==0||sk->PartialSkeletons==null)return Status.Loading;
        var pose=sk->PartialSkeletons[0].GetHavokPose(0);
        if(pose==null||pose->Skeleton==null)return Status.Loading;
        var bones=pose->Skeleton->Bones;
        if(bones.Data==null||bones.Length is <=0 or >4096)return Status.Loading;
        // The root has no parent. Local and model pose are equivalent at that node.
        int index=-1;
        for(int i=0;i<Math.Min(bones.Length,64);i++){
            if(bones.Data[i].Name.String=="n_root"){index=i;break;}
        }
        if(index<0)return Status.MissingRoot;
        bool localFirst=pose->ModelInSync==0 && pose->LocalInSync!=0;
        var model=localFirst?pose->LocalPose:pose->ModelPose;
        if(model.Data==null||index>=model.Length){
            model=localFirst?pose->ModelPose:pose->LocalPose;
            if(model.Data==null||index>=model.Length)return Status.MissingRoot;
        }
        var a=model.Data[index];var r=sk->Transform;
        if(!FxMath.TryTrs(new(a.Scale.X,a.Scale.Y,a.Scale.Z),new(a.Rotation.X,a.Rotation.Y,a.Rotation.Z,a.Rotation.W),
            new(a.Translation.X,a.Translation.Y,a.Translation.Z),out var bone) ||
            !FxMath.TryTrs(r.Scale,r.Rotation,r.Position,out var world))return Status.InvalidTransform;
        anchor=bone*world;
        if(!FxMath.Safe(anchor)||Vector3.DistanceSquared(anchor.Translation,player.Position)>2500)return Status.InvalidTransform;
        id=new ActorId(player.GameObjectId,player.ObjectIndex,player.Address,(nint)draw,(nint)sk,territory);
        return Status.Ready;
    }

    internal static bool Camera(out Matrix4x4 vp){
        vp=default;
        return Compatibility.CanReadCamera&&ReadCamera(out vp);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadCamera(out Matrix4x4 vp){
        vp=default;
        var control=Control.Instance();
        if(control==null)return false;
        vp=control->ViewProjectionMatrix;
        return FxMath.Safe(vp)&&vp!=default;
    }
    // Only use an existing readable depth SRV. Never replace, bind for writes or alter the game texture.
    internal static nint SceneDepth()=>Compatibility.CanReadDepth?ReadDepth():0;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint ReadDepth()
    {
        var rt=RenderTargetManager.Instance();
        if(rt==null || rt->DepthStencil==null)return 0;
        var view=(ID3D11ShaderResourceView*)rt->DepthStencil->D3D11ShaderResourceView;
        if(view==null)return 0;
        D3D11_SHADER_RESOURCE_VIEW_DESC desc;view->GetDesc(&desc);
        if(desc.ViewDimension!=D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D)return 0;
        return desc.Format is DXGI_FORMAT.DXGI_FORMAT_R24_UNORM_X8_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT or
            DXGI_FORMAT.DXGI_FORMAT_R16_UNORM or DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS ? (nint)view : 0;
    }
}
