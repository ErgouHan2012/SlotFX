using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using SlotFX.Core;
using GameObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace SlotFX.Game;

internal enum PlaybackScene { World, GPose, Cutscene }

// The game can set one or more event conditions during GPose. These signals
// must come from the same framework tick for playback and for diagnostics.
internal readonly record struct SceneSignals(bool GPose,bool Event35,bool Movie58,bool Movie78,bool Host)
{
    internal bool Cutscene=>Event35||Movie58||Movie78||Host;
    internal PlaybackScene Mode=>GPose?PlaybackScene.GPose:Cutscene?PlaybackScene.Cutscene:PlaybackScene.World;
}

// CN API 15. Object 0 stays in the world. The GPose subject lives at 201.
// Stop before the character screen (440). Never match a copy by display name.
internal sealed class GPoseActors(IDalamudPluginInterface pi,IObjectTable objects)
{
    internal const int LocalSlot=201, End=440;
    private ICallGateSubscriber<int,int>? parent;
    private readonly HashSet<ushort> occupied=[];
    internal int Peers {get;private set;}
    internal bool LocalFallback {get;private set;}
    internal void Reset(){occupied.Clear();Peers=0;LocalFallback=false;parent=null;}
    private int Lookup(int index){
        try{
            parent??=pi.GetIpcSubscriber<int,int>("Penumbra.GetCutsceneParentIndex");
            return parent.InvokeFunc(index);
        }catch(Exception){parent=null;return -1;}
    }
    internal static bool Subject(IGameObject obj)=>obj.ObjectIndex is >=LocalSlot and <End &&
        obj.Address!=0&&obj.IsValid()&&obj.ObjectKind is ObjectKind.Pc or ObjectKind.BattleNpc or ObjectKind.EventNpc or ObjectKind.Cutscene;
    private bool Present(IGameObject actor)=>actor.Address!=0&&actor.IsValid()&&
        objects.GetObjectAddress(actor.ObjectIndex)==actor.Address;

    internal IGameObject? Local(IPlayerCharacter? original){
        occupied.Clear();Peers=0;LocalFallback=false;
        if(original==null||original.ObjectIndex!=0||!Present(original)||objects.Length<=LocalSlot||
           objects[LocalSlot] is not {} clone||clone.ObjectIndex!=LocalSlot||
           !Subject(clone)||!Present(clone)||clone.Address==original.Address)return null;
        var source=Lookup(LocalSlot);
        if(source!=0){
            // Only the reserved local seat has a fallback while Penumbra initializes.
            if(source!=-1)return null;
            LocalFallback=true;
        }
        return clone;
    }

    // Story scenes do not reserve 201 for the player. Require Penumbra to
    // explicitly trace each replacement back to the real actor, even for self.
    internal IGameObject? CutsceneLocal(IPlayerCharacter? original){
        occupied.Clear();Peers=0;LocalFallback=false;
        if(original==null||original.ObjectIndex!=0||!Present(original))return null;
        foreach(var candidate in objects.ClientObjects){
            if(Original(candidate,true) is {ObjectIndex:0} owner&&owner.Address==original.Address)
                return candidate;
        }
        // Some dialogue events retain the regular player object. ReadCore
        // will reject a hidden, loading or non-human character.
        return original;
    }
    internal IPlayerCharacter? Original(IGameObject clone,bool story=false){
        if(!Subject(clone)||(!story&&clone.ObjectIndex==LocalSlot)||!Present(clone))return null;
        int i=clone.ObjectIndex;
        // A copied actor can itself have a parent. Bound the traversal, reject
        // cycles and dangling parents, and never let a second copy claim self.
        Span<int> seen=stackalloc int[8];
        for(int depth=0;depth<seen.Length;depth++){
            if(seen[..depth].Contains(i))return null;
            seen[depth]=i;
            i=Lookup(i);
            if(i<0||i>=objects.Length||i>=End||i==200||(!story&&(i==0||i==LocalSlot)))return null;
            if(i<200){
                if(objects[i] is not IPlayerCharacter source||source.ObjectIndex!=i||
                   !Present(source)||source.Address==clone.Address)return null;
                return source;
            }
            if(objects[i] is not {} link||link.ObjectIndex!=i||!Subject(link)||!Present(link))return null;
        }
        return null;
    }
    internal bool Claimed(ushort index)=>occupied.Contains(index);
    internal void Claim(ushort index){occupied.Add(index);Peers=occupied.Count;}
}

internal unsafe static partial class Scene
{
    // The world character may be hidden while posing. Only its identity and
    // draw token are used for authorization, never its equipment or transform.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static Status ReadPose(IGameObject copy,IPlayerCharacter source,uint zone,Span<Gear> gear,
        out ActorId id,out Matrix4x4 anchor,out HandReadings hands,bool story=false)
    {
        gear.Clear();id=default;anchor=default;hands=default;
        if(!CanReadScene)return Status.IncompatibleLayout;
        if(!GPoseActors.Subject(copy)||!source.IsValid()||source.Address==0||
           source.Address==copy.Address||source.ObjectIndex>=200||
           (!story&&(copy.ObjectIndex==GPoseActors.LocalSlot)!=(source.ObjectIndex==0)))return Status.Inactive;
        var status=ReadCore(copy,zone,gear,out id,out anchor);
        if(status!=Status.Ready)return status;
        id=id with {PoseSource=new(source.GameObjectId,source.ObjectIndex,source.Address,
            (nint)((GameObject*)source.Address)->DrawObject)};
        if(gear.Length>=SlotRules.Count&&Compatibility.CanReadHands&&copy is ICharacter)
            hands=ReadHands(id.Address,gear);
        return Status.Ready;
    }
}
