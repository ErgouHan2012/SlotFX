using Lumina.Data.Files;
using Lumina.Data.Parsing.Tex.Buffers;
using Lumina.Data.Structs;
using SlotFX.Core;
using SlotFX.Game;
using static SlotFX.Core.PenFormat;

namespace SlotFX.Wardrobe;

internal static class EquipmentTextures
{
    internal static RawPixels? Read(LocalFiles files,string name,Func<string,byte[]?>? vanilla,Func<string,PenFile?>? skin=null,
        bool normal=false,int maxSide=1024,Func<string,PenFile?>? dependencies=null,bool dx11=false,bool index=false,
        HashSet<string>? missing=null,bool color=false,bool preserveBlocks=false){
        if(!LocalFiles.GamePath(name)||!name.EndsWith(".tex",StringComparison.Ordinal))return null;
        const int limit=160<<20;
        int split=name.LastIndexOf('/')+1;
        bool alternate=dx11&&split>0&&name.Length<=254&&!name.AsSpan(split).StartsWith("--",StringComparison.Ordinal);
        string[] paths=alternate?[name.Insert(split,"--"),name]:[name];
        PenFile? file=null;
        if(files.PreferredMaterials is {} selected)foreach(var primary in paths){
            files.Inputs?.Add(primary);
            if((file=selected(primary))!=null)break;
        }
        for(int i=0;i<paths.Length&&file==null;i++){
            file=files.Resolve(paths[i],limit,out var target);
            if(file!=null)break;
            paths[i]=target;
        }
        // A -- DX11 alias from another mod must never shadow a texture
        // explicitly mapped by this garment. Try both within each source.
        if(file==null&&skin!=null)foreach(var game in paths)if((file=skin(game))!=null)break;
        if(file==null&&dependencies!=null)foreach(var game in paths)if((file=dependencies(game))!=null)break;
        if(file==null){
            if(vanilla!=null)foreach(var game in paths){
                if(vanilla(game) is not {} data||data.Length>limit)continue;
                using var ms=new MemoryStream(data,false);
                return ReadPixels(ms,normal,maxSide,index,!index,color,preserveBlocks);
            }
            if(files.Repair!=null)foreach(var game in paths)if((file=files.RepairMissing(game))!=null)break;
            if(file==null){missing?.UnionWith(paths);return null;}
        }
        var local=file.Value;
        Require(local.Length is >0 and <=limit,"装备贴图大小无效");
        using var stream=File.Open(local.Path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(stream.Length!=local.Length)throw new InvalidDataException("贴图发生变化，请刷新");
        var image=ReadPixels(stream,normal,maxSide,index,!index,color,preserveBlocks);
        if(!local.Current())throw new InvalidDataException("贴图发生变化，请刷新");
        return image;
    }

    internal static RawPixels Decode(Stream stream)=>ReadPixels(stream,false);
    private static RawPixels ReadPixels(Stream stream,bool normal,int maxSide=1024,bool index=false,bool pyramid=false,bool color=false,
        bool preserveBlocks=false){
        Require(maxSide is >0 and <=8192,"贴图尺寸无效");
        maxSide=Math.Clamp(maxSide,64,2048);
        byte[] header=new byte[80];
        stream.ReadExactly(header);
        var d=new PackedData(header);
        int width=d.U16(8),height=d.U16(10),levels=Math.Max(1,d.Byte(14)&127);
        var format=(TexFile.TextureFormat)d.U32(4);
        Require(width is >=1 and <=8192&&height is >=1 and <=8192&&levels<=13,"贴图尺寸超限");
        int mip=0;
        int offset=d.Size(28);
        Require(offset>=80,"贴图数据偏移无效");
        // Retain the original encoded levels on capable devices. BGRA remains
        // a small, independent fallback for unsupported formats or devices.
        BlockPyramid? blocks=preserveBlocks&&pyramid&&!index
            ?ReadBlocks(stream,d,width,height,levels,(uint)format,offset,maxSide*2):null;
        if(blocks!=null)maxSide=Math.Min(256,maxSide);
        bool NextLevel(){
            if(mip+1>=levels||width==1&&height==1)return false;
            int nextWidth=Math.Max(1,width/2),nextHeight=Math.Max(1,height/2);
            long end=(long)offset+EncodedBytes(format,width,height);
            long last=stream.Length-EncodedBytes(format,nextWidth,nextHeight);
            // Some exports report a byte offset INSIDE the previous mip
            // (even inside a BGRA pixel), or pre-compression offsets on BC.
            // Allow padding but never sample overlapping surfaces. If the
            // next surface is absent, resize the last complete level instead.
            if(end>last)return false;
            long declared=d.U32(32+4*mip);
            offset=checked((int)(declared>=end&&declared<=last?declared:end));
            width=nextWidth;height=nextHeight;mip++;
            return true;
        }
        while((width>maxSide||height>maxSide)&&NextLevel()){}
        Require(width*height<=16777216,"贴图尺寸无效");
        var result=DecodeLevel(stream,normal,format,width,height,offset);
        bool fallback=false;
        while(result.Width>maxSide||result.Height>maxSide){
            result=Reduce(result,index,color);
            fallback=true;
        }
        if(!pyramid||index||result.Width==1&&result.Height==1)return result;
        int count=BitOperations.Log2((uint)Math.Max(result.Width,result.Height))+1;
        int bytes=0;
        for(int i=0;i<count;i++)bytes+=Math.Max(1,result.Width>>i)*Math.Max(1,result.Height>>i)*4;
        var chain=new byte[bytes];
        int at=0;
        var level=result;
        for(int i=0;i<count;i++){
            if(i!=0){
                // Respect hand-painted mips, including short chains. Supply a
                // consistently filtered tail for incomplete third-party TEX.
                RawPixels? decoded=null;
                if(!fallback&&NextLevel()){
                    try{decoded=DecodeLevel(stream,normal,format,width,height,offset);}
                    catch(Exception e)when(e is InvalidDataException or ArgumentException or InvalidOperationException or
                        NotSupportedException or OverflowException or IndexOutOfRangeException){fallback=true;}
                }
                if(decoded is null)fallback=true;
                level=decoded??Reduce(level,false,color);
            }
            level.Bgra.Span.CopyTo(chain.AsSpan(at));
            at+=level.Bgra.Length;
        }
        return new(result.Width,result.Height,chain.AsMemory(0,result.Bgra.Length),chain){Blocks=blocks};
    }
    private static BlockPyramid? ReadBlocks(Stream stream,PackedData d,int width,int height,int levels,uint format,int offset,int maxSide){
        if(BlockPyramid.BlockSize(format)==0||levels<2||Math.Max(width,height)<512||
           ((TexFile.Attribute)d.U32(0)&(TexFile.Attribute.TextureTypeMask|TexFile.Attribute.TextureSwizzle))!=TexFile.Attribute.TextureType2D||
           d.U16(12)>1||d.Byte(15)>1||
           !BitOperations.IsPow2(width)||!BitOperations.IsPow2(height))return null;
        Span<(int Offset,int Size)> parts=stackalloc (int,int)[13];
        int count=0,bytes=0,w=0,h=0;
        for(int i=0;i<levels;i++){
            int length=BlockPyramid.Bytes(format,width,height);
            if(offset<80||offset>stream.Length-length)break;
            if(Math.Max(width,height)<=maxSide){
                if(count==0){
                    if(width<4||height<4||Math.Max(width,height)<512)return null;
                    w=width;h=height;
                }
                parts[count++]=(offset,length);
                bytes+=length;
            }
            if(i+1==levels||width==1&&height==1)break;
            width=Math.Max(1,width/2);height=Math.Max(1,height/2);
            long declared=d.U32(32+4*i),end=(long)offset+length,last=stream.Length-BlockPyramid.Bytes(format,width,height);
            if(end>last)break;
            // A few exporters store their BGRA offsets after encoding BC.
            // Accept real padding and never overlap two consecutive surfaces.
            offset=checked((int)(declared>=end&&declared<=last?declared:end));
        }
        if(count==0||bytes>24<<20||Math.Max(w,h)>>(count-1)>4)return null;
        byte[] buffer=new byte[bytes];
        int pos=0;
        for(int i=0;i<count;i++){
            var (start,length)=parts[i];
            stream.Position=start;
            stream.ReadExactly(buffer.AsSpan(pos,length));
            pos+=length;
        }
        return new(w,h,count,format,buffer);
    }
    private static RawPixels DecodeLevel(Stream stream,bool normal,TexFile.TextureFormat format,int width,int height,int offset){
        int size=EncodedBytes(format,width,height);
        Require(offset<=stream.Length-size,"贴图数据不全");
        stream.Position=offset;
        var texels=new byte[size];
        stream.ReadExactly(texels);
        if((uint)format!=0x1450){
            var tex=TextureBuffer.FromTextureFormat(TexFile.Attribute.TextureType2D,format,width,height,1,[size],texels,PlatformId.Win32);
            texels=tex.Filter(0,0,TexFile.TextureFormat.B8G8R8A8).RawData;
            Require(texels.Length>=width*height*4,"贴图解码不完整");
        }
        // BC5 and single-channel maps have no stored normal.B opacity.
        if(normal&&(uint)format is 0x6230 or 0x6120 or 0x1130 or 0x1131)
            for(int p=0;p<width*height*4;p+=4)texels[p]=255;
        return new RawPixels(width,height,texels.AsMemory(0,width*height*4));
    }
    private static readonly int[] ToLinear=Enumerable.Range(0,256).Select(i=>(int)Math.Round(Math.Pow(i/255d,2.2)*65535)).ToArray();
    private static readonly byte[] FromLinear=Enumerable.Range(0,65536).Select(i=>(byte)Math.Round(Math.Pow(i/65535d,1/2.2)*255)).ToArray();
    internal static RawPixels Reduce(RawPixels image,bool index,bool color=false){
        if(image.Blocks is {} blocks)return image with{Blocks=blocks.Smaller(image.Width,image.Height)};
        int w=Math.Max(1,image.Width/2),h=Math.Max(1,image.Height/2);
        if(!image.Mips.IsEmpty&&image.Bgra.Length>4){
            // Detach the old top level so budget reductions actually return memory.
            byte[] tail=image.Mips[image.Bgra.Length..].ToArray();
            return new(w,h,tail.AsMemory(0,w*h*4),tail.Length>4?tail:default);
        }
        var src=image.Bgra.Span;
        byte[] dst=new byte[checked(w*h*4)];
        int dx=image.Width>1?4:0,dy=image.Height>1?image.Width*4:0;
        for(int y=0;y<h;y++){
            int r=2*y*image.Width;
            for(int x=0;x<w;x++){
                int a=(r+2*x)*4,k=(y*w+x)*4;
                if(index){
                    // The red byte encodes a discrete ID. Averaging IDs
                    // would create an unrelated material at every seam.
                    src.Slice(a,4).CopyTo(dst.AsSpan(k,4));
                }else for(int c=0;c<4;c++){
                    int p=a+c;
                    dst[k+c]=color&&c<3
                        ?FromLinear[(ToLinear[src[p]]+ToLinear[src[p+dx]]+ToLinear[src[p+dy]]+ToLinear[src[p+dx+dy]]+2)/4]
                        :(byte)((src[p]+src[p+dx]+src[p+dy]+src[p+dx+dy]+2)/4);
                }
            }
        }
        return new(w,h,dst);
    }
    private static int EncodedBytes(TexFile.TextureFormat format,int width,int height){
        int blocks=((width+3)/4)*((height+3)/4);
        return (uint)format switch{
            0x1450 or 0x1451 or 0x1452=>width*height*4,
            0x1130 or 0x1131=>width*height,
            0x1440 or 0x1441=>width*height*2,
            0x3420 or 0x6120=>blocks*8,
            0x3430 or 0x3431 or 0x6230 or 0x6432=>blocks*16,
            _=>throw new InvalidDataException("不支持此贴图编码")
        };
    }
}
