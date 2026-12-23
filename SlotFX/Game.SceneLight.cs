using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using GameMatrix=FFXIVClientStructs.FFXIV.Common.Math.Matrix4x4;
using static SlotFX.Game.ClientCompatibility;

namespace SlotFX.Game;

// Read the current shadow camera on the framework thread. A camera whose
// axes are invalid or absent falls back to the offline preview lighting.
internal static unsafe class SceneLight
{
    internal static readonly bool Available=Check();
    private static bool Check(){
        try{Validate();return true;}catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Validate(){
        Layout<EnvManager>(3056,("ShadowCamera",2272,typeof(ShadowCamera)));
        Layout<ShadowCamera>(688,("ViewMatrix",16,typeof(GameMatrix)));
        Method<EnvManager>("Instance",typeof(EnvManager*),true);
    }
    internal static Vector3? FromView(in Matrix4x4 m){
        Vector3 dir=new(m.M13,m.M23,m.M33);
        Vector3 x=new(m.M11,m.M21,m.M31);
        Vector3 y=new(m.M12,m.M22,m.M32);
        if(!(dir.LengthSquared() is >.97f and <1.03f&&x.LengthSquared() is >.97f and <1.03f&&
            y.LengthSquared() is >.97f and <1.03f&&Math.Abs(Vector3.Dot(dir,x))<.02f&&
            Math.Abs(Vector3.Dot(dir,y))<.02f&&Math.Abs(dir.Y)>.001f))return null;
        return Vector3.Normalize(dir.Y>0?dir:-dir);
    }
    internal static Vector3? Read(){
        if(!Available)return null;
        try{return Current();}catch(Exception){return null;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector3? Current(){
        var env=EnvManager.Instance();
        if(env==null)return null;
        Matrix4x4 view=env->ShadowCamera.ViewMatrix;
        return FromView(view);
    }
}
