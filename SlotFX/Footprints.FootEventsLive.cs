using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Animation;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.Havok.Animation;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Types;
using FFXIVClientStructs.Interop;
using FFXIVClientStructs.STD;
using SlotFX.Core;
using Pap=FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.PartialAnimationPackResourceHandle;
using static SlotFX.Game.ClientCompatibility;

namespace SlotFX.Footprints;

internal readonly record struct FootTrack(int Key,float LocalTime,float Duration,float Speed,uint Cycles,
    FootEvents? Events,bool Blocked=false);

// Inspect only the current tick's primary skeleton. Resolve the actual loaded
// PAP by Havok binding, so a collection's replacement inherits no vanilla
// schedule. Only managed cue records and an opaque identity survive this call.
internal sealed unsafe class FootLiveTrack
{
    internal static readonly bool Available=Check();
    private static bool Check(){
        try{Validate();return true;}catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Validate(){
        Layout<PartialSkeleton>(560,("AnimationControllers",408,typeof(StdSet<Pointer<AnimationController>>)));
        Layout<StdSet<Pointer<AnimationController>>>(16);
        Method<StdSet<Pointer<AnimationController>>>("get_LongCount",typeof(long));
        Method<Pointer<AnimationController>>("get_Value",typeof(AnimationController*));
        Layout<AnimationController>(88,("HavokAnimationControl",56,typeof(hkaDefaultAnimationControl*)),
            ("PapResourceHandle",64,typeof(Pap*)),("IsInIntro",82,typeof(bool)),("CurrentWeight",84,typeof(float)));
        Layout<hkaDefaultAnimationControl>(192,("LocalTime",16,typeof(float)),("Weight",20,typeof(float)),
            ("Binding",56,typeof(hkRefPtr<hkaAnimationBinding>)),("PlaybackSpeed",92,typeof(float)),("OverflowCount",96,typeof(uint)));
        Layout<hkaAnimationContainer>(96,("Bindings",48,typeof(hkArray<hkRefPtr<hkaAnimationBinding>>)));
        Layout<hkArray<hkRefPtr<hkaAnimationBinding>>>(16,("Data",0,typeof(hkRefPtr<hkaAnimationBinding>*)),("Length",8,typeof(int)));
        Layout<hkRefPtr<hkaAnimationBinding>>(8,("ptr",0,typeof(hkaAnimationBinding*)));
        Layout<hkaAnimationBinding>(88,("Animation",24,typeof(hkRefPtr<hkaAnimation>)));
        Layout<hkRefPtr<hkaAnimation>>(8,("ptr",0,typeof(hkaAnimation*)));
        Layout<hkaAnimation>(56,("Duration",20,typeof(float)));
        Layout<Pap>(280,("Data",176,typeof(byte*)),("Length",184,typeof(ulong)),
            ("HavokAnimationContainer",192,typeof(hkaAnimationContainer*)),("AnimationCount",216,typeof(ushort)),
            ("AnimationsPtr",240,typeof(Pap.Animation*)));
        Layout<Pap.Animation>(40,("HavokIndex",34,typeof(ushort)),("Flags",36,typeof(byte)));
        Inline<Pap.Animation,byte>("_name",0,32);
        Method<Pap.Animation>("get_Name",typeof(Span<byte>));
        Method<Pap.Animation>("get_IsFaceAnimation",typeof(bool));
    }
    private bool disabled,cached;
    private int key;
    private FootEvents? cues;
    internal void Clear(){cached=false;cues=null;}
    internal FootTrack Current(ActorId actor){
        if(!Available||disabled||actor.Skeleton==0)return default;
        try{return Sample(actor);}
        catch(Exception){disabled=true;Clear();return default;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private FootTrack Sample(ActorId actor){
        var skeleton=(Skeleton*)actor.Skeleton;
        if(skeleton->PartialSkeletonCount==0||skeleton->PartialSkeletons==null)return default;
        ref var controllers=ref skeleton->PartialSkeletons[0].AnimationControllers;
        long remaining=controllers.LongCount;
        if(remaining is <1 or >64||controllers.WithOps.Tree.Head==null)return default;
        AnimationController* selected=null;
        int index=-1;bool jump=false;
        float best=.04f;
        foreach(var ptr in controllers){
            if(--remaining<0)return default;
            var control=ptr.Value;
            if(!Match(control,out int part,out float weight,out bool airborne)||weight<=best)continue;
            best=weight;selected=control;index=part;jump=airborne;
        }
        if(selected==null)return default;
        if(jump||selected->IsInIntro)return new(0,0,0,0,0,null,true);
        return Read(selected,index);
    }

    // Binding IDs refer to the Havok animation container, not to the order
    // of TMLB chunks. Easing-out controls may still exist with zero weight.
    internal static bool Match(AnimationController* control,out int index,out float weight,out bool airborne){
        index=-1;weight=0;airborne=false;
        if(control==null||control->HavokAnimationControl==null||control->PapResourceHandle==null)return false;
        var havok=control->HavokAnimationControl;
        weight=havok->Weight;
        if(!(weight is >0 and <=4)||control->CurrentWeight<0||!float.IsFinite(control->CurrentWeight))return false;
        if(control->CurrentWeight>0)weight=Math.Min(weight,control->CurrentWeight);
        var binding=havok->Binding.ptr;
        var pap=control->PapResourceHandle;
        if(binding==null||pap->HavokAnimationContainer==null||pap->AnimationCount is 0 or >256||pap->AnimationsPtr==null)return false;
        var refs=pap->HavokAnimationContainer->Bindings;
        if(refs.Data==null||refs.Length is <=0 or >256)return false;
        for(int i=0;i<pap->AnimationCount;i++){
            ref var clip=ref pap->AnimationsPtr[i];
            if(clip.HavokIndex>=refs.Length||refs.Data[clip.HavokIndex].ptr!=binding||clip.IsFaceAnimation)continue;
            var name=FootEvents.Name(clip.Name);
            airborne=name.StartsWith("cbnm_jump_"u8);
            if(!airborne&&!FootEvents.Movement(name))continue;
            index=i;
            return true;
        }
        return false;
    }
    internal FootTrack Read(AnimationController* control,int index){
        var havok=control->HavokAnimationControl;
        var pap=control->PapResourceHandle;
        var animation=havok->Binding.ptr->Animation.ptr;
        if(animation==null||animation->Duration is not (>=.05f and <=120)||havok->LocalTime<0||
            !(havok->LocalTime<=animation->Duration+.01f))return default;
        if(havok->PlaybackSpeed is not (>0 and <=12))return new(0,0,0,0,0,null,true);
        ref var clip=ref pap->AnimationsPtr[index];
        var name=FootEvents.Name(clip.Name);
        var raw=pap->Data!=null&&pap->Length is >=26 and <=32*1024*1024?new ReadOnlySpan<byte>(pap->Data,(int)pap->Length):default;
        var timeline=FootEvents.Timeline(raw,index,clip.HavokIndex,name);
        if(timeline.Length>65536)timeline=default;
        var identity=new HashCode();
        identity.Add((nint)control);identity.Add((nint)havok);identity.Add((nint)pap);
        identity.Add((nint)pap->Data);identity.Add((nint)animation);identity.Add(index);identity.AddBytes(timeline);
        int next=identity.ToHashCode();
        if(!cached||next!=key){
            cues=FootEvents.Read(timeline);
            cached=true;key=next;
        }
        return new(key,havok->LocalTime,animation->Duration,havok->PlaybackSpeed,havok->OverflowCount,cues);
    }
}
