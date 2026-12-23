using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using Character=FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using VisibilityFlags=FFXIVClientStructs.FFXIV.Client.Game.Object.VisibilityFlags;
using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

internal sealed unsafe partial class LayerVisibility
{
    // CN DX11 2026.11.25 only. No version search or near matches. The sole call
    // in the draw loop passes (renderer, OnRenderModelParams*, modelResource,
    // meshIndex) in RCX/RDX/R8/R9D. The caller increments its own iterator and
    // consumes no return. A missing material already exits this routine before
    // submission. OnRenderMaterial itself has no "skip" return contract.
    internal const int MeshRva=0x2827B0,MeshBytes=3468,LoopRva=0x28276E-13;
    internal const int MaterialRva=0x281F40,MaterialCall=0x2828A6;
    private const string MeshDigest="52727265EBDA9866E5B4796B697E58331BD21BD8600D7832C00A39ED825A0D30";
    private const string LoopCode="468D0C234D8BC6488BD7488BCDE83D000000FFC3413BDF72E7";
    internal static bool CodeMatches(ReadOnlySpan<byte> mesh,ReadOnlySpan<byte> loop,int materialRva){
        const int call=MaterialCall-MeshRva;
        return mesh.Length==MeshBytes&&materialRva==MaterialRva&&
            loop.SequenceEqual(Convert.FromHexString(LoopCode))&&
            mesh[call]==0xE8&&MaterialCall+5+BinaryPrimitives.ReadInt32LittleEndian(mesh[(call+1)..])==materialRva&&
            SHA256.HashData(mesh).AsSpan().SequenceEqual(Convert.FromHexString(MeshDigest));
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CheckImage(ProcessModule module){
        nint start=module.BaseAddress;
        return NativeFxFactory.ImageMatches(start,module.ModuleMemorySize)&&
            (nint)ModelRenderer.MemberFunctionPointers.OnRenderMaterial==start+MaterialRva&&
            CodeMatches(new((void*)(start+MeshRva),MeshBytes),new((void*)(start+LoopRva),LoopCode.Length/2),MaterialRva);
    }
    internal static bool LayoutMatches(){
        try{
            if(!Scene.CanReadScene||!Scene.Compatibility.CanReadDepth)return false;
            InspectLayout();
            return true;
        }catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InspectLayout(){
        ClientCompatibility.Layout<CharacterBase>(2592,("SlotCount",156,typeof(int)),("Skeleton",160,typeof(Skeleton*)),
            ("Models",168,typeof(Model**)),("RenderModelCallback",376,typeof(ModelRenderer.Callback)),
            ("RenderMaterialCallback",408,typeof(ModelRenderer.Callback)));
        ClientCompatibility.Layout<Model>(384,("ModelResourceHandle",48,typeof(ModelResourceHandle*)),
            ("Skeleton",64,typeof(Skeleton*)),("RenderModelCallback",72,typeof(ModelRenderer.Callback*)),
            ("RenderMaterialCallback",80,typeof(ModelRenderer.Callback*)),("SlotIndex",280,typeof(uint)),
            ("Materials",152,typeof(Material**)),("MaterialCount",160,typeof(int)));
        ClientCompatibility.Layout<ModelResourceHandle>(672,("ModelData",200,typeof(byte*)));
        ClientCompatibility.Layout<ModelRenderer>(1096);
        ClientCompatibility.Layout<ModelRenderer.Callback>(32);
        ClientCompatibility.Layout<ModelRenderer.OnRenderModelParams>(32,("Model",0,typeof(Model*)));
        ClientCompatibility.Layout<ModelRenderer.OnRenderMaterialParams2>(72);
        ClientCompatibility.Method<ModelRenderer>("OnRenderMaterial",typeof(ushort*),false,
            typeof(ModelRenderer.OnRenderMaterialParams2*),typeof(Material*),typeof(uint));
        InspectMeshLayout();
    }

    // Never chase a stored object in the draw callback. These are comparison
    // keys only. All object and array traversal stays on the update thread.
    internal readonly record struct Target(nint Address,nint Skeleton,nint ModelOwner,nint MaterialOwner,uint Index,int Bit);
    internal sealed class Targets
    {
        internal readonly ActorId Actor;
        internal readonly object Outfit;
        internal readonly int Slots,Epoch,SkinSlots;
        private readonly Target[] models;
        private readonly ulong membership;
        private Targets(ActorId actor,object outfit,ReadOnlySpan<Target> list,int epoch,int skinSlots){
            Actor=actor;Outfit=outfit;models=list.ToArray();Epoch=epoch;SkinSlots=skinSlots;
            foreach(ref readonly var model in list){
                Slots|=model.Bit;
                membership|=Flag(model.Address);
            }
        }
        // Pointer hashing only rejects misses. A hit still needs full identity.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong Flag(nint address)=>1UL<<(int)((address>>4)^(address>>12));
        internal static Targets? Build(ActorId actor,object outfit,ReadOnlySpan<Target> entries,int epoch,Targets? previous,int skinSlots){
            if(entries.IsEmpty)return null;
            if(previous!=null&&previous.Epoch==epoch&&previous.SkinSlots==skinSlots&&
                previous.Actor==actor&&ReferenceEquals(previous.Outfit,outfit)&&
                entries.SequenceEqual(previous.models))return previous;
            for(int i=0;i<entries.Length;i++)
                for(int j=i+1;j<entries.Length;j++)
                    if(entries[i].Address==entries[j].Address)return null;
            return new(actor,outfit,entries,epoch,skinSlots);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int Match(nint parameters,nint resource){
            if(parameters==0||resource==0)return 0;
            var model=((ModelRenderer.OnRenderModelParams*)parameters)->Model;
            if(model==null||(membership&Flag((nint)model))==0)return 0;
            return MatchModel(model,resource);
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private int MatchModel(Model* model,nint resource){
            foreach(ref readonly var item in models.AsSpan()){
                if(item.Address!=(nint)model)continue;
                if((nint)model->ModelResourceHandle!=resource||(nint)model->Skeleton!=item.Skeleton||
                    model->SlotIndex!=item.Index)return 0;
                // An actual callback owned by this precise character or
                // weapon subobject is required, even if an address was reused.
                nint owner=(nint)model->RenderModelCallback,material=(nint)model->RenderMaterialCallback;
                if(owner!=0&&owner!=item.ModelOwner||material!=0&&material!=item.MaterialOwner)return 0;
                return (owner|material)!=0?item.Bit:0;
            }
            return 0;
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static Targets? Capture(ActorId actor,object outfit,int slots,int epoch,Targets? previous,int skinSlots=0){
        var game=(GameObject*)actor.Address;
        var draw=game->DrawObject;
        if(draw==null||(nint)draw!=actor.Draw||!draw->IsVisible||(game->RenderFlags&VisibilityFlags.Model)!=0)return null;
        var human=(CharacterBase*)draw;
        if((nint)human->Skeleton!=actor.Skeleton||!ValidModels(human))return null;
        Span<Target> entries=stackalloc Target[SlotRules.Count];
        int count=CollectHuman(human,slots,entries);
        if((slots&Weapons)!=0)count+=CollectHands(actor,slots,entries[count..]);
        return Targets.Build(actor,outfit,entries[..count],epoch,previous,skinSlots);
    }
    private static bool ValidModels(CharacterBase* draw)=>draw!=null&&draw->Skeleton!=null&&draw->Models!=null&&
        draw->SlotCount is >0 and <=32;
    internal static int CollectHuman(CharacterBase* human,int slots,Span<Target> entries){
        if(!ValidModels(human)||human->SlotCount<SlotRules.Wearables)return 0;
        int count=0;
        for(int i=0;i<SlotRules.Wearables;i++)
            if((slots&(1<<i))!=0&&TryTarget(human,i,1<<i,out entries[count]))count++;
        // Human model slot 16 is Glasses. Human 10..15 include hair, face and
        // racial parts; they must never be addressed through Slot.MainHand etc.
        if((slots&Glasses)!=0&&TryTarget(human,16,Glasses,out entries[count]))count++;
        return count;
    }
    internal static bool TryTarget(CharacterBase* draw,int index,int bit,out Target target){
        target=default;
        if(!ValidModels(draw)||(uint)index>=(uint)draw->SlotCount)return false;
        var model=draw->Models[index];
        if(model==null)return false;
        // Do not hide a shared pointer belonging to multiple slots.
        for(int i=0;i<draw->SlotCount;i++)if(i!=index&&draw->Models[i]==model)return false;
        target=new((nint)model,(nint)draw->Skeleton,(nint)(&draw->RenderModelCallback),
            (nint)(&draw->RenderMaterialCallback),(uint)index,bit);
        return true;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CollectHands(ActorId actor,int slots,Span<Target> entries){
        var weapons=((Character*)actor.Address)->DrawData.WeaponData;
        if(weapons.Length<2)return 0;
        var main=weapons[0].DrawData.DrawObject;
        var off=weapons[1].DrawData.DrawObject;
        if(main==off)return 0;
        // Job-specific models in the third entry are never equipment hands.
        var extra=weapons.Length>2?weapons[2].DrawData.DrawObject:null;
        int count=0;
        nint otherModel=0;
        for(int hand=0;hand<2;hand++){
            int bit=1<<((int)Slot.MainHand+hand);
            var draw=hand==0?main:off;
            if(draw==null||draw==extra||(nint)draw==actor.Draw||draw->VirtualTable==null||draw->VirtualTable->GetObjectType==null||
               !draw->IsVisible||draw->GetObjectType()!=ObjectType.CharacterBase)continue;
            var owner=(CharacterBase*)draw;
            if(owner->VirtualTable->GetModelType==null||owner->GetModelType()!=CharacterBase.ModelType.Weapon)continue;
            var weapon=(Weapon*)owner;
            if(weapon->Variant>byte.MaxValue||!Slot.MainHand.Valid(weapon->ModelSetId,weapon->SecondaryId))continue;
            if(!TryTarget(owner,0,bit,out var item))continue;
            if(item.Address==otherModel)return 0;
            otherModel=item.Address;
            if((slots&bit)!=0)entries[count++]=item;
        }
        return count;
    }
}
