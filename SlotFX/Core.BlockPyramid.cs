namespace SlotFX.Core;

// TEX levels are already block-compressed. Keep the author's bytes intact
// for Direct3D. Only ordinary clothing opts into this representation.
internal sealed record BlockPyramid(int Width,int Height,int Levels,uint Format,ReadOnlyMemory<byte> Data)
{
    internal static int BlockSize(uint format)=>format switch{
        0x3420=>8, 0x3430 or 0x3431 or 0x6432=>16, _=>0
    };
    internal static int Pitch(uint format,int w)=>((w+3)/4)*BlockSize(format);
    internal static int Bytes(uint format,int w,int h)=>Pitch(format,w)*((h+3)/4);
    internal bool Valid{
        get{
            if(BlockSize(Format)==0||Width is <4 or >4096||Height is <4 or >4096||
                !BitOperations.IsPow2(Width)||!BitOperations.IsPow2(Height)||
                Levels is <1 or >13||Levels>BitOperations.Log2((uint)Math.Max(Width,Height))+1)return false;
            int total=0;
            for(int i=0;i<Levels;i++)
                total+=Bytes(Format,Math.Max(1,Width>>i),Math.Max(1,Height>>i));
            return total==Data.Length&&total<=24<<20;
        }
    }
    internal BlockPyramid? Smaller(int fallbackWidth,int fallbackHeight){
        if(Levels<2||Width<8||Height<8||Width/2<=fallbackWidth&&Height/2<=fallbackHeight)return null;
        // Detach the previous top level to return its space to the outfit.
        return new(Width/2,Height/2,Levels-1,Format,Data[Bytes(Format,Width,Height)..].ToArray());
    }
}
