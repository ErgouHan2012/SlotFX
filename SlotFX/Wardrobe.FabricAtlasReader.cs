using System.IO.Compression;
using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class DressingRoom
{
    private bool readFabric;
    internal volatile FabricAtlas? Fabric;
    private void LoadFabric(CancellationToken token){
        if(readFabric)return;
        try{Fabric=FabricAtlasReader.Read(game.GameData,token);}
        catch(Exception ex)when(ex is not (OutOfMemoryException or OperationCanceledException)){
            // Keep the individual garment's normal and mask maps on failure.
            Fabric=null;
        }
        readFabric=true;
    }
}

internal static class FabricAtlasReader
{
    internal const string Normals="chara/common/texture/tile_norm_array.tex";
    internal const string Orb="chara/common/texture/tile_orb_array.tex";
    private const int Header=9984,Count=FabricAtlas.Layers*FabricAtlas.Levels;
    private const int TexSize=80+FabricAtlas.Bytes;

    internal static FabricAtlas? Read(Lumina.GameData game,CancellationToken token){
        if(One(game,Normals,token) is not {} normal||One(game,Orb,token) is not {} orb)return null;
        return new(normal,orb);
    }
    private static byte[]? One(Lumina.GameData game,string name,CancellationToken token){
        token.ThrowIfCancellationRequested();
        if(game.GetFileMetadata(name) is not {RawFileSize:TexSize,NumberOfBlocks:Count,Size:Header})return null;
        // Lumina's flat TEX reader cannot decode this multi-slice layout in
        // the current host. Use its public index and DAT positions, and accept
        // only the fixed 448-block layout for these two built-in resources.
        var parsed=Lumina.GameData.ParseFilePath(name);
        if(parsed==null||!game.Repositories.TryGetValue("ffxiv",out var repo)||
            !repo.Categories.TryGetValue(4,out var categories))return null;
        foreach(var category in categories){
            if(!category.TryGetFileDatOffset(parsed,out var dat,out long offset))continue;
            if(category.GetDat(dat) is not {} package)continue;
            using var fs=new FileStream(package.File.FullName,FileMode.Open,FileAccess.Read,
                FileShare.ReadWrite|FileShare.Delete,65536,FileOptions.SequentialScan);
            if(offset<0||offset>fs.Length-Header-80)return null;
            fs.Position=offset;
            return Decode(fs,token);
        }
        return null;
    }
    internal static byte[]? Decode(Stream source,CancellationToken token){
        token.ThrowIfCancellationRequested();
        byte[] raw=new byte[Header+80];
        source.ReadExactly(raw);
        var d=new PackedData(raw);
        if(d.U32(0)!=Header||d.U32(4)!=4||d.U32(8)!=TexSize||d.U32(20)!=Count||
            d.U32(Header)!=0x10000000||d.U32(Header+4)!=0x6432||d.U16(Header+8)!=FabricAtlas.Side||
            d.U16(Header+10)!=FabricAtlas.Side||d.U16(Header+12)!=1||d.Byte(Header+14)!=FabricAtlas.Levels||
            d.Byte(Header+15)!=FabricAtlas.Layers)return null;
        var output=new byte[FabricAtlas.Bytes];
        var buffer=new byte[4352];
        var block=new PackedData(buffer);
        int cursor=80,at=0;
        for(int i=0;i<Count;i++){
            if((i&31)==0)token.ThrowIfCancellationRequested();
            int level=i/FabricAtlas.Layers;
            int row=24+20*i,n=FabricAtlas.PlaneSize(level),packed=d.U16(24+20*Count+2*i);
            if(i%FabricAtlas.Layers==0&&d.U32(Header+28+4*level)!=80+at)return null;
            if(packed<128||packed>buffer.Length||(packed&127)!=0||d.U32(row)!=cursor||d.U32(row+4)!=packed||
                d.U32(row+8)!=n||d.U32(row+12)!=i||d.U32(row+16)!=1)return null;
            source.ReadExactly(buffer,0,packed);
            if(block.U32(0)!=16||block.U32(4)!=0||block.U32(12)!=n)return null;
            uint size=block.U32(8);
            if(size==32000){
                if(n>packed-16)return null;
                Buffer.BlockCopy(buffer,16,output,at,n);
            }else{
                if(size==0||size>packed-16)return null;
                using var input=new MemoryStream(buffer,16,(int)size,false);
                using var unzip=new DeflateStream(input,CompressionMode.Decompress);
                unzip.ReadExactly(output,at,n);
                if(unzip.ReadByte()!=-1)return null;
            }
            at+=n;cursor+=packed;
        }
        return at==output.Length?output:null;
    }
}
