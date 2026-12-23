using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Shader;
using SlotFX.Core;
using SlotFX.Game;
using NativeColor=FFXIVClientStructs.FFXIV.Common.Math.Vector4;
using NativeHair=FFXIVClientStructs.FFXIV.Common.Math.Vector3;

namespace SlotFX.Wardrobe;

// A copy has its own customization, including temporary appearance changes.
// Read the human actually being drawn. Never request a writable GPU mapping.
internal static class LatePoseSkin
{
    private static readonly bool Supported=Inspect();
    private static readonly bool HairSupported=InspectHair();
    private static bool Inspect(){
        try{Validate();return true;}
        catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void Validate(){
        ClientCompatibility.Layout<Human>(3280,("CustomizeParameterCBuffer",3056,typeof(ConstantBuffer*)));
        ClientCompatibility.Layout<ConstantBuffer>(112,("ByteSize",32,typeof(int)),("Flags",36,typeof(int)),
            ("UnsafeSourcePointer",40,typeof(void*)));
        ClientCompatibility.Method<ConstantBuffer>("TryGetSourcePointer",typeof(void*));
        ClientCompatibility.Layout<CustomizeParameter>(112,("SkinColor",0,typeof(NativeColor)));
        ClientCompatibility.Layout<NativeColor>(16,("X",0,typeof(float)),("Y",4,typeof(float)),("Z",8,typeof(float)),("W",12,typeof(float)));
    }
    // The body-hair permutation is optional. Changes to its layout must not
    // disable skin tint or normal strength for other characters.
    private static bool InspectHair(){
        try{
            ClientCompatibility.Layout<CustomizeParameter>(112,("MainColor",32,typeof(NativeHair)),("MeshColor",48,typeof(NativeHair)));
            ClientCompatibility.Layout<NativeHair>(16,("X",0,typeof(float)),("Y",4,typeof(float)),("Z",8,typeof(float)));
            return true;
        }catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void ReadHair(CustomizeParameter* parameters,out Vector3? hair,out Vector3? highlight){
        static Vector3? Valid(NativeHair c)=>c.X is >=0 and <=16&&c.Y is >=0 and <=16&&c.Z is >=0 and <=16?
            new Vector3(c.X,c.Y,c.Z):null;
        hair=Valid(parameters->MainColor);
        highlight=hair.HasValue?Valid(parameters->MeshColor):null;
    }
    internal static Vector3? Read(ActorId actor)=>Read(actor,out _);
    internal static Vector3? Read(ActorId actor,out float muscleTone)=>Read(actor,out muscleTone,out _,out _);
    internal static Vector3? Read(ActorId actor,out float muscleTone,out Vector3? hair,out Vector3? highlight){
        muscleTone=1;
        hair=highlight=null;
        return Supported&&BodyPose.ReadRace(actor)>0?ReadHuman(actor.Draw,ref muscleTone,ref hair,ref highlight):null;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe Vector3? ReadHuman(nint address,ref float muscleTone,ref Vector3? hair,ref Vector3? highlight){
        var buffer=((Human*)address)->CustomizeParameterCBuffer;
        if(buffer==null||buffer->ByteSize<sizeof(CustomizeParameter)||buffer->ByteSize>4096)return null;
        var parameters=(CustomizeParameter*)buffer->TryGetSourcePointer();
        if(parameters==null)return null;
        // XYZ is already squared RGB in the game's linear shader space.
        // W is muscle tone, not coverage. Do not gamma-decode or premultiply.
        var c=parameters->SkinColor;
        static bool Valid(float v)=>v is >=0 and <=16;
        if(!Valid(c.X)||!Valid(c.Y)||!Valid(c.Z))return null;
        // A bad optional tone must not invalidate a usable skin tint.
        if(c.W is >=0 and <=1)muscleTone=c.W;
        if(HairSupported)ReadHair(parameters,out hair,out highlight);
        return new Vector3(c.X,c.Y,c.Z);
    }
}
