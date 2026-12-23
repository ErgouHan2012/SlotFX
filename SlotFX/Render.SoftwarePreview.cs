using SlotFX.Core;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DirectX;
using System.IO.Compression;

namespace SlotFX.Render;

internal unsafe class SoftwarePreview : IDisposable
{
    private readonly Owned owned=new();
    internal readonly ID3D11Device* Device;
    internal readonly ID3D11DeviceContext* Context;
    internal readonly Renderer Renderer;
    internal SoftwarePreview()
    {
        ID3D11Device* device=null;ID3D11DeviceContext* context=null;
        var hr=D3D11CreateDevice(null,D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP,default,0,null,0,7,&device,null,&context);
        try{
            Device=owned.Add(hr,device); Context=owned.Add(default,context);
            Renderer=new Renderer((nint)Device);
        }catch{owned.Dispose();throw;}
    }
    internal byte[] Capture()=>CaptureTarget((ID3D11Texture2D*)Renderer.OutputTexture);
    internal byte[] CaptureTarget(ID3D11Texture2D* source){
        D3D11_TEXTURE2D_DESC desc;
        source->GetDesc(&desc);
        desc.Usage=D3D11_USAGE.D3D11_USAGE_STAGING;
        desc.BindFlags=0;
        desc.CPUAccessFlags=(uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        ID3D11Texture2D* copy=null;
        Owned.Check(Device->CreateTexture2D(&desc,null,&copy));
        try{
            Context->CopyResource((ID3D11Resource*)copy,(ID3D11Resource*)source);
            D3D11_MAPPED_SUBRESOURCE map;
            Owned.Check(Context->Map((ID3D11Resource*)copy,0,D3D11_MAP.D3D11_MAP_READ,0,&map));
            try{
                var data=new byte[desc.Width*desc.Height*4];
                for(int y=0;y<desc.Height;y++){
                    int n=(int)desc.Width*4;
                    new ReadOnlySpan<byte>((byte*)map.pData+y*map.RowPitch,n).CopyTo(data.AsSpan(y*n,n));
                }
                return data;
            }finally{Context->Unmap((ID3D11Resource*)copy,0);}
        }finally{copy->Release();}
    }
    protected virtual RawPixels Decode(byte[] image)=>throw new InvalidDataException("No embedded texture decoder");
    private readonly Dictionary<(Rig,int),nint> resources=new();
    internal nint Texture(Rig rig,int index){
        if(resources.TryGetValue((rig,index),out var cached))return cached;
        var decoded=rig.Pixels!=null?rig.Pixels[index]:Decode(rig.Images[index]);
        if(!decoded.Mips.IsEmpty)return resources[(rig,index)]=PrintTexture.Create(owned,(nint)Device,decoded);
        int width=decoded.Width,height=decoded.Height;
        var pixels=decoded.Bgra.Span;
        var desc=new D3D11_TEXTURE2D_DESC{Width=(uint)width,Height=(uint)height,MipLevels=1,ArraySize=1,
            Format=DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,SampleDesc=new DXGI_SAMPLE_DESC{Count=1},
            BindFlags=(uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE};
        fixed(byte* v=pixels){
            D3D11_SUBRESOURCE_DATA data=new(){pSysMem=v,SysMemPitch=(uint)width*4};
            ID3D11Texture2D* t=null;
            var tex=owned.Add(Device->CreateTexture2D(&desc,&data,&t),t);
            ID3D11ShaderResourceView* view=null;
            return resources[(rig,index)]=(nint)owned.Add(Device->CreateShaderResourceView((ID3D11Resource*)tex,null,&view),view);
        }
    }
    internal nint SolidDepth(float depth){
        var desc=new D3D11_TEXTURE2D_DESC{Width=4,Height=4,MipLevels=1,ArraySize=1,Format=DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT,
            SampleDesc=new DXGI_SAMPLE_DESC{Count=1}, BindFlags=(uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE};
        float* values=stackalloc float[16];for(int i=0;i<16;i++)values[i]=depth;
        D3D11_SUBRESOURCE_DATA data=new(){pSysMem=values,SysMemPitch=16};
        ID3D11Texture2D* t=null;
        var tex=owned.Add(Device->CreateTexture2D(&desc,&data,&t),t);
        ID3D11ShaderResourceView* view=null;
        return (nint)owned.Add(Device->CreateShaderResourceView((ID3D11Resource*)tex,null,&view),view);
    }
    public void Dispose(){Renderer.Dispose();owned.Dispose();}
}

internal static class PreviewPng
{
    internal static void Write(Stream stream, int w,int h,byte[] data)
    {
        stream.Write(new byte[]{137,80,78,71,13,10,26,10});
        void Chunk(string name,byte[] content){
            Span<byte> field=stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(field,content.Length);stream.Write(field);
            var n=Encoding.ASCII.GetBytes(name);stream.Write(n);stream.Write(content);
            uint crc=uint.MaxValue;
            foreach(var block in new[]{n,content}){
                foreach(var b in block){
                    crc^=b;
                    for(int i=0;i<8;i++)crc=(crc&1)!=0?0xEDB88320u^(crc>>1):crc>>1;
                }
            }
            BinaryPrimitives.WriteUInt32BigEndian(field,~crc);stream.Write(field);
        }
        var hdr=new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(hdr,w);BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(4),h);
        hdr[8]=8;hdr[9]=6;Chunk("IHDR",hdr);
        using var buf=new MemoryStream();
        using(var zip=new ZLibStream(buf,CompressionLevel.Fastest,true)){
            for(int y=0;y<h;y++){
                zip.WriteByte(0);zip.Write(data,y*w*4,w*4);
            }
        }
        Chunk("IDAT",buf.ToArray());Chunk("IEND",[]);
    }
}
