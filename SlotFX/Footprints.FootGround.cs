using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control.MoveControl;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using SlotFX.Core;
using Framework=FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;
using GameObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using GameVector=FFXIVClientStructs.FFXIV.Common.Math.Vector3;
using static SlotFX.Game.ClientCompatibility;

namespace SlotFX.Footprints;

internal readonly record struct FootSurface(Vector3 Point,Vector3 Normal);

// Collision tests are read-only and restricted to the current framework tick.
// Being on a surface where the game's own snow print is disabled is fine.
internal static unsafe class FootGround
{
    private const float Above=.13f,Below=.18f;
    internal static readonly bool Available=Check();
    private static bool Check(){
        try{Validate();return true;}catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Validate(){
        Layout<Framework>(0,("BGCollisionModule",11096,typeof(BGCollisionModule*)));
        Method<Framework>("Instance",typeof(Framework*),true);
        Layout<BGCollisionModule>(160,("ShuttingDown",1,typeof(bool)),("SceneManager",16,typeof(SceneManager*)));
        Method<BGCollisionModule>("RaycastMaterialFilter",typeof(bool),true,typeof(Vector3),typeof(Vector3),typeof(RaycastHit).MakeByRefType(),typeof(float));
        Layout<RaycastHit>(88,("Point",0,typeof(Vector3)),("V1",12,typeof(Vector3)),("V2",24,typeof(Vector3)),
            ("V3",36,typeof(Vector3)),("Normal",48,typeof(Vector3)),("Distance",72,typeof(float)));
        Layout<Character>(9072,("GameObject",0,typeof(GameObject)),("Mode",9060,typeof(CharacterModes)),
            ("MoveController",496,typeof(MoveController)),("Mount",1648,typeof(MountContainer)));
        Layout<GameObject>(416,("Position",176,typeof(GameVector)),("ObjectIndex",140,typeof(ushort)));
        Layout<MountContainer>(104,("MountId",24,typeof(ushort)));
        Layout<MoveController>(1088,("MovementState",1040,typeof(MovementStateOptions)));
        Method<MoveController>("get_IsSwimming",typeof(bool));
        Method<Character>("IsJumping",typeof(bool));
        Constant<CharacterModes>("Mounted",(byte)4);
        Constant<CharacterModes>("RidingPillion",(byte)10);
        Constant<CharacterModes>("Dead",(byte)2);
        Constant<CharacterModes>("RaceChocobo",(byte)12);
        Constant<MovementStateOptions>("Normal",(byte)0);
    }

    internal static bool Suspended(ICondition? local)=>local!=null&&(
        local[ConditionFlag.Jumping]||local[ConditionFlag.Jumping61]||local[ConditionFlag.InFlight]||
        local[ConditionFlag.Swimming]||local[ConditionFlag.Diving]||local[ConditionFlag.Mounted]||
        local[ConditionFlag.Mounting]||local[ConditionFlag.Mounting71]||local[ConditionFlag.MountOrOrnamentTransition]||
        local[ConditionFlag.BetweenAreas]||local[ConditionFlag.BetweenAreas51]||local[ConditionFlag.LoggingOut]);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool Ready(){
        if(Framework.StaticAddressPointers.ppInstance==null||BGCollisionModule.MemberFunctionPointers.RaycastMaterialFilter==null||
           Character.MemberFunctionPointers.IsJumping==null)return false;
        var host=Framework.Instance();
        if(host==null)return false;
        var collision=host->BGCollisionModule;
        return collision!=null&&!collision->ShuttingDown&&collision->SceneManager!=null;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool Grounded(ActorId id,out Vector3 position){
        position=default;
        if(id.IsPose||id.Address==0||id.Draw==0||id.Skeleton==0)return false;
        var actor=(Character*)id.Address;
        if(actor->GameObject.ObjectIndex!=id.Index||(nint)actor->GameObject.DrawObject!=id.Draw||
            actor->Mode is CharacterModes.Mounted or CharacterModes.RidingPillion or CharacterModes.RaceChocobo or CharacterModes.Dead||
            actor->Mount.MountId!=0||actor->MoveController.MovementState!=MovementStateOptions.Normal||
            actor->MoveController.IsSwimming||actor->IsJumping())return false;
        position=actor->GameObject.Position;
        return float.IsFinite(position.LengthSquared());
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool Trace(Vector3 sole,out FootSurface surface){
        surface=default;
        if(!float.IsFinite(sole.LengthSquared())||!BGCollisionModule.RaycastMaterialFilter(
            sole+Vector3.UnitY*Above,-Vector3.UnitY,out var hit,Above+Below))return false;
        return Surface(sole,hit.Point,hit.Normal,hit.V1,hit.V2,hit.V3,hit.Distance,out surface);
    }
    internal static bool Surface(Vector3 sole,Vector3 point,Vector3 normal,Vector3 a,Vector3 b,Vector3 c,float distance,out FootSurface surface){
        surface=default;
        if(!float.IsFinite(distance)||distance<0||distance>Above+Below+.001f||
           !float.IsFinite(point.LengthSquared())||!float.IsFinite(sole.LengthSquared()))return false;
        var delta=point-sole;
        if(delta.Y>Above||delta.Y< -Below||delta.X*delta.X+delta.Z*delta.Z>.0001f)return false;
        // Some collider types return the triangle, but leave Normal zero.
        if(normal.LengthSquared()<1e-8f){
            normal=Vector3.Cross(b-a,c-a);
            if(normal.Y<0)normal=-normal;
        }
        float size=normal.LengthSquared();
        if(!float.IsFinite(size)||size<1e-8f)return false;
        normal/=MathF.Sqrt(size);
        if(normal.Y<.55f)return false;
        surface=new(point,normal);
        return true;
    }
}
