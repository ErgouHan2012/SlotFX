using SlotFX.Core;
using TerraFX.Interop.DirectX;

namespace SlotFX.Render;

// Upload the complete print or material pyramid in one immutable resource.
// The SRV retains its texture and queued command lists retain the SRV.
internal static unsafe class PrintTexture
{
    internal static nint Create(Owned owner,nint device,RawPixels image){
        var gpu=(ID3D11Device*)device;
        if(gpu==null||image.Width is <1 or >2048||image.Height is <1 or >2048||
            image.Bgra.Length!=image.Width*image.Height*4)throw new InvalidDataException("贴图尺寸错误");
        if(image.Blocks is {Valid:true} blocks){
            nint source=TryBlocks(owner,gpu,blocks);
            if(source!=0)return source;
        }
        int levels=BitOperations.Log2((uint)Math.Max(image.Width,image.Height))+1;
        var desc=new D3D11_TEXTURE2D_DESC{
            Width=(uint)image.Width,Height=(uint)image.Height,MipLevels=(uint)levels,ArraySize=1,
            Format=DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,SampleDesc=new DXGI_SAMPLE_DESC{Count=1},
            Usage=D3D11_USAGE.D3D11_USAGE_IMMUTABLE,BindFlags=(uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE};
        var data=stackalloc D3D11_SUBRESOURCE_DATA[levels];
        ID3D11Texture2D* texture=null;
        fixed(byte* start=image.Mips.Span){
            int at=0;
            for(int i=0;i<levels;i++){
                int w=Math.Max(1,image.Width>>i),h=Math.Max(1,image.Height>>i);
                if(image.Mips.Length-at<w*h*4)throw new InvalidDataException("贴图缩小层不完整");
                data[i]=new(){pSysMem=start+at,SysMemPitch=(uint)w*4};
                at+=w*h*4;
            }
            if(at!=image.Mips.Length)throw new InvalidDataException("贴图缩小层长度错误");
            Owned.Check(gpu->CreateTexture2D(&desc,data,&texture));
        }
        if(texture==null)throw new InvalidDataException("贴图缩小层不可用");
        try{
            ID3D11ShaderResourceView* view=null;
            return (nint)owner.Add(gpu->CreateShaderResourceView((ID3D11Resource*)texture,null,&view),view);
        }finally{texture->Release();}
    }

    // Validate the exact length before pinning any compressed subresource.
    // Failed creation leaves the independently decoded BGRA view available.
    private static nint TryBlocks(Owned owner,ID3D11Device* gpu,BlockPyramid blocks){
        var format=blocks.Format switch{
            0x3420=>DXGI_FORMAT.DXGI_FORMAT_BC1_UNORM,0x3430=>DXGI_FORMAT.DXGI_FORMAT_BC2_UNORM,
            0x3431=>DXGI_FORMAT.DXGI_FORMAT_BC3_UNORM,0x6432=>DXGI_FORMAT.DXGI_FORMAT_BC7_UNORM,
            _=>DXGI_FORMAT.DXGI_FORMAT_UNKNOWN
        };
        if(format==DXGI_FORMAT.DXGI_FORMAT_UNKNOWN)return 0;
        var desc=new D3D11_TEXTURE2D_DESC{
            Width=(uint)blocks.Width,Height=(uint)blocks.Height,MipLevels=(uint)blocks.Levels,
            Format=format,ArraySize=1,SampleDesc=new DXGI_SAMPLE_DESC{Count=1},
            Usage=D3D11_USAGE.D3D11_USAGE_IMMUTABLE,BindFlags=(uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE};
        var data=stackalloc D3D11_SUBRESOURCE_DATA[blocks.Levels];
        ID3D11Texture2D* texture=null;
        try{
            fixed(byte* start=blocks.Data.Span){
                int at=0;
                for(int i=0;i<blocks.Levels;i++){
                    int w=Math.Max(1,blocks.Width>>i),h=Math.Max(1,blocks.Height>>i);
                    data[i]=new(){pSysMem=start+at,SysMemPitch=(uint)BlockPyramid.Pitch(blocks.Format,w)};
                    at+=BlockPyramid.Bytes(blocks.Format,w,h);
                }
                if(gpu->CreateTexture2D(&desc,data,&texture).Value<0||texture==null)return 0;
            }
            ID3D11ShaderResourceView* view=null;
            var hr=gpu->CreateShaderResourceView((ID3D11Resource*)texture,null,&view);
            if(hr.Value<0||view==null){
                if(view!=null)view->Release();
                return 0;
            }
            return (nint)owner.Add(hr,view);
        }finally{if(texture!=null)texture->Release();}
    }
}
