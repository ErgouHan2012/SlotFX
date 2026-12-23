using SlotFX.Core;
using TerraFX.Interop.DirectX;

namespace SlotFX.Render;

// Two device-local immutable BC7 arrays shared across all models.
internal sealed unsafe class FabricViews:IDisposable
{
    private readonly Owned owned=new();
    private ID3D11ShaderResourceView* normals;
    private ID3D11ShaderResourceView* orb;
    private bool attempted;
    internal bool Available=>normals!=null&&orb!=null;
    internal void Prepare(ID3D11Device* device,FabricAtlas? data){
        if(attempted||data is not {Valid:true}||device==null)return;
        attempted=true;
        try{
            normals=Upload(device,data.Normal.Span);
            orb=Upload(device,data.Orb.Span);
        }catch(Exception ex)when(ex is not OutOfMemoryException){
            Dispose();
        }
    }
    private ID3D11ShaderResourceView* Upload(ID3D11Device* device,ReadOnlySpan<byte> bytes){
        var desc=new D3D11_TEXTURE2D_DESC{
            Width=FabricAtlas.Side,Height=FabricAtlas.Side,MipLevels=FabricAtlas.Levels,ArraySize=FabricAtlas.Layers,
            Format=DXGI_FORMAT.DXGI_FORMAT_BC7_UNORM,SampleDesc=new DXGI_SAMPLE_DESC{Count=1},
            Usage=D3D11_USAGE.D3D11_USAGE_IMMUTABLE,BindFlags=(uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE};
        var sources=new D3D11_SUBRESOURCE_DATA[FabricAtlas.Levels*FabricAtlas.Layers];
        ID3D11Texture2D* texture=null;
        fixed(byte* start=bytes)
        fixed(D3D11_SUBRESOURCE_DATA* rows=sources){
            // TEX is mip-major. D3D is array-slice-major.
            int at=0;
            for(int level=0;level<FabricAtlas.Levels;level++){
                int pitch=4*Math.Max(4,FabricAtlas.Side>>level),n=FabricAtlas.PlaneSize(level);
                for(int layer=0;layer<FabricAtlas.Layers;layer++){
                    if(bytes.Length-at<n)throw new InvalidDataException("织纹贴图不完整");
                    sources[layer*FabricAtlas.Levels+level]=new(){pSysMem=start+at,SysMemPitch=(uint)pitch};
                    at+=n;
                }
            }
            if(at!=bytes.Length)throw new InvalidDataException("织纹层数无效");
            Owned.Check(device->CreateTexture2D(&desc,rows,&texture));
        }
        if(texture==null)throw new InvalidDataException("织纹贴图不可用");
        try{
            ID3D11ShaderResourceView* view=null;
            return owned.Add(device->CreateShaderResourceView((ID3D11Resource*)texture,null,&view),view);
        }finally{texture->Release();}
    }
    internal void Bind(ID3D11DeviceContext* ctx){
        if(!Available)return;
        var pair=stackalloc ID3D11ShaderResourceView*[2]{normals,orb};
        ctx->PSSetShaderResources(12,2,pair);
    }
    public void Dispose(){
        normals=orb=null;
        owned.Dispose();
    }
}
