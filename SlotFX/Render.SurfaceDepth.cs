using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.DirectX.D3D11_BLEND;
using static TerraFX.Interop.DirectX.D3D11_BLEND_OP;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_FORMAT_SUPPORT;

namespace SlotFX.Render;

// Optional, private MRT. Keep colour, weighted OIT and light blending exactly
// as in the normal pipeline. The extra channel reduces only accepted visible
// material fragments, with no second geometry pass or scene-depth copy.
internal sealed unsafe class SurfaceDepth:IDisposable
{
    private readonly Owned owned=new();
    internal readonly uint Width,Height;
    internal readonly ID3D11ShaderResourceView* View;
    private readonly ID3D11RenderTargetView* target;
    private readonly ID3D11PixelShader* opaque,transparent,luminous;
    private readonly States forward,reverse;
    private readonly struct States(ID3D11BlendState* solid,ID3D11BlendState* alpha,ID3D11BlendState* glow)
    {
        public readonly ID3D11BlendState* Solid=solid,Alpha=alpha,Glow=glow;
    }

    internal SurfaceDepth(Pipeline pipe,uint width,uint height){
        Width=width;Height=height;
        var device=pipe.Device;
        try{
            const uint required=(uint)(D3D11_FORMAT_SUPPORT_RENDER_TARGET|D3D11_FORMAT_SUPPORT_BLENDABLE|
                D3D11_FORMAT_SUPPORT_TEXTURE2D|D3D11_FORMAT_SUPPORT_SHADER_LOAD);
            uint flags;
            Owned.Check(device->CheckFormatSupport(DXGI_FORMAT_R32_FLOAT,&flags));
            if((flags&required)!=required)throw new NotSupportedException("设备不支持 R32_FLOAT 混合");
            D3D11_TEXTURE2D_DESC desc=new(){
                Width=width,Height=height,ArraySize=1,MipLevels=1,Format=DXGI_FORMAT_R32_FLOAT,
                SampleDesc=new(){Count=1},BindFlags=(uint)(D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE)
            };
            ID3D11Texture2D* image=null;
            owned.Add(device->CreateTexture2D(&desc,null,&image),image);
            ID3D11RenderTargetView* rt=null;
            target=owned.Add(device->CreateRenderTargetView((ID3D11Resource*)image,null,&rt),rt);
            ID3D11ShaderResourceView* srv=null;
            View=owned.Add(device->CreateShaderResourceView((ID3D11Resource*)image,null,&srv),srv);
            using var src=typeof(Pipeline).Assembly.GetManifestResourceStream("Skin.hlsl")??throw new InvalidDataException("缺少着色器");
            using var reader=new StreamReader(src);
            var bytes=Encoding.UTF8.GetBytes(reader.ReadToEnd());
            using var blobs=new Owned();
            ID3D11PixelShader* Shader(string entry){
                var code=Pipeline.Compile(blobs,bytes,entry,"ps_5_0");
                ID3D11PixelShader* shader=null;
                return owned.Add(device->CreatePixelShader(code->GetBufferPointer(),code->GetBufferSize(),null,&shader),shader);
            }
            opaque=Shader("OpaqueSurfacePS");
            transparent=Shader("TransparentSurfacePS");
            luminous=Shader("LuminousSurfacePS");
            ID3D11BlendState* Make(ID3D11BlendState* basis,int slot,D3D11_BLEND_OP op){
                D3D11_BLEND_DESC d;
                basis->GetDesc(&d);
                d.IndependentBlendEnable=true;
                d.RenderTarget[slot]=new D3D11_RENDER_TARGET_BLEND_DESC{
                    BlendEnable=true,SrcBlend=D3D11_BLEND_ONE,DestBlend=D3D11_BLEND_ONE,BlendOp=op,
                    SrcBlendAlpha=D3D11_BLEND_ONE,DestBlendAlpha=D3D11_BLEND_ONE,BlendOpAlpha=op,RenderTargetWriteMask=1
                };
                ID3D11BlendState* result=null;
                return owned.Add(device->CreateBlendState(&d,&result),result);
            }
            States Create(D3D11_BLEND_OP op)=>new(Make(pipe.Blend,1,op),Make(pipe.Accumulate,2,op),Make(pipe.Accumulate,3,op));
            forward=Create(D3D11_BLEND_OP_MIN);
            reverse=Create(D3D11_BLEND_OP_MAX);
        }catch{Dispose();throw;}
    }

    internal void BindOpaque(ID3D11DeviceContext* ctx,Targets targets,bool reversed){
        float far=reversed?0:1;
        float* clear=stackalloc float[4]{far,far,far,far};
        ctx->ClearRenderTargetView(target,clear);
        ID3D11RenderTargetView** rt=stackalloc ID3D11RenderTargetView*[2]{targets.ColorTarget,target};
        ctx->OMSetRenderTargets(2,rt,targets.Depth);
        ctx->OMSetBlendState((reversed?reverse:forward).Solid,null,uint.MaxValue);
        ctx->PSSetShader(opaque,null,0);
    }
    internal void BindTransparent(ID3D11DeviceContext* ctx,Targets targets,bool reversed,bool glow){
        ID3D11RenderTargetView** rt=stackalloc ID3D11RenderTargetView*[4]{
            targets.SumTarget,targets.RevealTarget,glow?targets.LightTarget:target,target
        };
        ctx->OMSetRenderTargets(glow?4u:3u,rt,targets.Depth);
        var states=reversed?reverse:forward;
        ctx->OMSetBlendState(glow?states.Glow:states.Alpha,null,uint.MaxValue);
        ctx->PSSetShader(glow?luminous:transparent,null,0);
    }
    public void Dispose()=>owned.Dispose();
}
