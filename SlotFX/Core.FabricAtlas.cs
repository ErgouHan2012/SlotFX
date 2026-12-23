namespace SlotFX.Core;

// The two character tile arrays are read from the local game, once. The
// plugin contains no fabric images. Caches span wardrobe changes, not devices.
internal sealed record FabricAtlas(ReadOnlyMemory<byte> Normal,ReadOnlyMemory<byte> Orb)
{
    internal const int Side=64, Layers=64, Levels=7, Bytes=351232;
    internal static int PlaneSize(int level)=>Math.Max(16,4096>>(2*level));
    internal bool Valid=>Normal.Length==Bytes&&Orb.Length==Bytes;
}
