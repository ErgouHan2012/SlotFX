// Pure .NET example for an independent player implementation. No game calls or player modifications.
using System;
using System.Numerics;
namespace SlotFX.Footprints;

public readonly record struct FootPlacement(Vector3 Center,Vector3 Right,Vector3 Forward,Vector3 Normal)
{
    // UV (0,0) is upper left in the source, positive V points towards the heel.
    public Vector3 Corner(Vector2 uv,StepRoot print)=>
        Center+(uv.X-.5f)*Right*(print.WidthMm*.001f)+(.5f-uv.Y)*Forward*(print.LengthMm*.001f);

    public static bool TryPlace(Vector3 worldSole,Vector3 worldAnkle,Vector3 worldToe,Vector3 actorForward,
                                Vector3 hit,Vector3 normal,out FootPlacement mark,
                                float maxDistance=.18f,float minUp=.55f,float lift=.003f)
    {
        mark=default;
        if(!Finite(worldSole)||!Finite(hit)||!float.IsFinite(maxDistance)||maxDistance<=0||
           !float.IsFinite(minUp)||minUp<0||minUp>1||!float.IsFinite(lift)||
           Vector3.DistanceSquared(worldSole,hit)>maxDistance*maxDistance||
           !Unit(normal,out var n)||Vector3.Dot(n,Vector3.UnitY)<minUp)return false;
        Vector3 OnSurface(Vector3 v)=>v-n*Vector3.Dot(n,v);
        if(!Unit(OnSurface(worldToe-worldAnkle),out var f)&&!Unit(OnSurface(actorForward),out f))return false;
        // Base human rest pose: forward +Z, up +Y, actor's right -X.
        if(!Unit(Vector3.Cross(f,n),out var right))return false;
        Vector3 position=hit+n*lift;
        if(!Finite(position))return false;
        mark=new(position,right,f,n);
        return true;
    }
    private static bool Finite(Vector3 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z);
    private static bool Unit(Vector3 raw,out Vector3 unit){
        unit=default;
        float d=raw.LengthSquared();
        if(!float.IsFinite(d)||d<1e-8f)return false;
        unit=raw/MathF.Sqrt(d);return true;
    }
}
