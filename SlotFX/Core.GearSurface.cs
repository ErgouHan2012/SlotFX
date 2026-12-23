namespace SlotFX.Core;

// Internal rendering data for independent MDL garments. No client handles,
// filenames or shader code leave the wardrobe loader.
[Flags]
internal enum GearMaps
{
    Base=1, Normal=2, Mask=4, Index=8, Specular=16, Scroll=32, Legacy=64,
    Skin=128, VertexColor=256, LayeredScroll=512, Glass=1024, Hair=2048,
    Character=4096, OldRows=8192, AlphaInNormal=16384, OmitSpecular=32768,
    SpecularInMask=65536, BodySkin=131072, StandardCloth=262144, BodyHair=524288,
    FabricDetail=1048576, ViewBlend=2097152, LegacyGloss=4194304
}

internal sealed record GearSurface(int Normal,int Mask,int Index,int Specular,int Flow,
    GearMaps Maps,uint Addresses,float NormalScale,Vector4[] Table,Vector4 ScrollA,Vector4 ScrollB)
{
    // Four float4s per row in PS b2, shared by the direct and WARP paths.
    internal const int RowSize=4, Rows=32;
    // Standard fabrics use the three lanes reserved for the skin tint.
    internal Vector3 OpacityProfile {get;init;}
    // Per-row UV matrix and (tile, strength, bias, view exponent) in PS b3.
    // View blending also works when the game atlas is unavailable.
    internal Vector4[]? Weave {get;init;}
    internal static Vector4 Sample(Vector4 profile,double time)=>new(profile.X,profile.Y,
        (float)(profile.Z*time%1d),(float)(profile.W*time%1d));
}
