using static SlotFX.Core.PenFormat;
namespace SlotFX.Core;

// Image indices are one-based. Zero keeps the default struct completely inert.
// No UV2, vertex colour, draw-time opacity or skeleton channel is borrowed.
internal readonly record struct FinishMaps(int Specular,int Color,int MetalRough,int Normal,bool MetalMask=false)
{
    internal bool Any=>this!=default;
    internal int Flags=>(Specular!=0?1:0)|(Color!=0?2:0)|(MetalRough!=0?4:0)|(Normal!=0?8:0);
    // A metallic map without a dielectric lobe also selects coverage.
    // Store this in bit 7 of the MR index. Values 1..64 fit in bits 0..6.
    internal const byte MetalMaskBit=0x80;
    internal int ShaderFlags=>Flags|(MetalMask?16:0);
    internal int At(int i)=>i switch{0=>Specular,1=>Color,2=>MetalRough,_=>Normal};

    internal const int Offset=752,Header=16,MaxImages=64,MaxSide=512,MaxBytes=8*1024*1024;
    internal static int TableStart=>RigAtlas.Start+(RigAtlas.Rows-1)*SkinWidth*4+Offset;
    internal static bool Present(byte[] weights)=>weights.Length>=TableStart+4&&
        weights.AsSpan(TableStart,3).SequenceEqual("FMP"u8);
    // A bounded, sequential series of independent BGRA8 pixel rectangles.
    // Verify the whole directory before appending any views to the rig.
    internal static FinishMaps[]? Decode(byte[] weights,int[] starts,ref RawPixels[] pictures,EmoteSet? emotes){
        var directory=weights.AsSpan(TableStart,Header+MaxImages*4);
        int count=directory[5],row=RigAtlas.Read16(directory,6);
        int total=BinaryPrimitives.ReadInt32LittleEndian(directory[8..]);
        int minRow=EmoteAtlas.FirstFreeRow(EmoteAtlas.BaseBytes(weights,true),true,emotes);
        if(!directory[..4].SequenceEqual("FMP1"u8)||directory[4]!=1||count is <1 or >MaxImages||
            !directory[12..16].SequenceEqual("BGRA"u8)||row<minRow||total is <=0 or >MaxBytes||
            (long)row*SkinWidth*4+total>(long)RigAtlas.Read16(weights,10)*SkinWidth*4)return null;
        int origin=RigAtlas.Start+row*SkinWidth*4;
        if(origin+total>weights.Length)return null;
        int next=origin,end=origin+total;
        var all=new RawPixels[pictures.Length+count];
        pictures.CopyTo(all,0);
        for(int i=pictures.Length;i<all.Length;i++){
            if(next+4>end)return null;
            int w=RigAtlas.Read16(weights,next),h=RigAtlas.Read16(weights,next+2);
            next+=4;
            if(w is <1 or >MaxSide||h is <1 or >MaxSide||next+w*h*4>end)return null;
            all[i]=new(w,h,weights.AsMemory(next,w*h*4));
            next+=w*h*4;
        }
        if(next!=end)return null;
        var result=new FinishMaps[MaxImages];
        int first=pictures.Length;
        int Index(int value)=>value==0?0:first+value;
        ulong used=0;
        for(int i=0;i<MaxImages;i++){
            var cells=directory.Slice(Header+4*i,4);
            if(cells.IndexOfAnyExcept((byte)0)<0)continue;
            if(Array.IndexOf(starts,i)<0)return null;
            bool metalMask=(cells[2]&MetalMaskBit)!=0;
            int packed=cells[2]&~MetalMaskBit;
            if(metalMask&&(packed==0||cells[0]!=0||cells[1]!=0))return null;
            for(int j=0;j<4;j++){
                int cell=j==2?packed:cells[j];
                if(cell>count)return null;
                if(cell>0)used|=1UL<<(cell-1);
            }
            result[i]=new(Index(cells[0]),Index(cells[1]),Index(packed),Index(cells[3]),metalMask);
        }
        if(used!=(count==64?ulong.MaxValue:(1UL<<count)-1))return null;
        for(int i=first;i<all.Length;i++)all[i]=Pyramid(all[i]);
        pictures=all;
        return result;
    }
    // Build the mip chain once on the loader thread. Keep colour and alpha
    // independent: e.g. KHR specular A is a scalar, not coverage for RGB.
    private static RawPixels Pyramid(RawPixels image){
        int width=image.Width,height=image.Height;
        var chain=new byte[RigAtlas.MipBytes(width,height,out int levels)];
        image.Bgra.Span.CopyTo(chain);
        int origin=0;
        for(int level=1;level<levels;level++){
            int target=origin+width*height*4;
            int w=Math.Max(1,width/2),h=Math.Max(1,height/2);
            for(int y=0;y<h;y++)for(int x=0;x<w;x++){
                int x0=x*width/w,x1=(x+1)*width/w,y0=y*height/h,y1=(y+1)*height/h;
                int count=(x1-x0)*(y1-y0);
                int b=0,g=0,r=0,a=0;
                for(int j=y0;j<y1;j++)for(int i=x0;i<x1;i++){
                    int at=origin+4*(j*width+i);
                    b+=chain[at];g+=chain[at+1];r+=chain[at+2];a+=chain[at+3];
                }
                int next=target+4*(y*w+x);
                chain[next]=(byte)((b+count/2)/count);chain[next+1]=(byte)((g+count/2)/count);
                chain[next+2]=(byte)((r+count/2)/count);chain[next+3]=(byte)((a+count/2)/count);
            }
            origin=target;width=w;height=h;
        }
        return new(image.Width,image.Height,chain.AsMemory(0,image.Bgra.Length),chain);
    }
}
