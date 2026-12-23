using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace SlotFX.Render;

internal sealed unsafe class Owned : IDisposable
{
    private readonly List<nint> handles=new();
    internal T* Add<T>(HRESULT hr,T* ptr) where T:unmanaged
    {
        Check(hr);
        if(ptr==null)throw new InvalidOperationException("空的 Direct3D 资源");
        handles.Add((nint)ptr);return ptr;
    }
    internal static void Check(HRESULT hr) {if(hr.Value<0)Marshal.ThrowExceptionForHR(hr.Value);}
    public void Dispose(){
        for(int i=handles.Count-1;i>=0;i--)((IUnknown*)handles[i])->Release();
        handles.Clear();
    }
}

internal unsafe sealed class Targets : IDisposable
{
    private readonly Owned owned=new();
    internal readonly uint Width,Height;
    internal readonly ID3D11Texture2D* Color,Result;
    internal readonly ID3D11RenderTargetView* ColorTarget,Output;
    internal readonly ID3D11ShaderResourceView* Source,Image;
    internal readonly ID3D11DepthStencilView* Depth;
    internal readonly ID3D11RenderTargetView* SumTarget,RevealTarget,LightTarget,GlowTarget,BlurTarget;
    internal readonly ID3D11ShaderResourceView* Sum,Reveal,Light,Glow,Blur;
    internal Targets(ID3D11Device* device,uint width,uint height,bool transparent,bool luminous)
    {
        if(width==0||height==0||width>8192||height>8192||(ulong)width*height>18_000_000)
            throw new InvalidOperationException("视口大小超出预算");
        Width=width;Height=height;
        try{
            var desc=new D3D11_TEXTURE2D_DESC{Width=width,Height=height,ArraySize=1,MipLevels=1,
                Format=DXGI_FORMAT_R8G8B8A8_UNORM,SampleDesc=new DXGI_SAMPLE_DESC{Count=1},
                BindFlags=(uint)(D3D11_BIND_RENDER_TARGET|D3D11_BIND_SHADER_RESOURCE)};
            ID3D11Texture2D* t=null; ID3D11RenderTargetView* target=null;ID3D11ShaderResourceView* image=null;
            Color=owned.Add(device->CreateTexture2D(&desc,null,&t),t);
            ColorTarget=owned.Add(device->CreateRenderTargetView((ID3D11Resource*)Color,null,&target),target);
            Source=owned.Add(device->CreateShaderResourceView((ID3D11Resource*)Color,null,&image),image);
            Result=owned.Add(device->CreateTexture2D(&desc,null,&t),t);
            Output=owned.Add(device->CreateRenderTargetView((ID3D11Resource*)Result,null,&target),target);
            Image=owned.Add(device->CreateShaderResourceView((ID3D11Resource*)Result,null,&image),image);
            if(transparent){
                desc.Format=DXGI_FORMAT_R16G16B16A16_FLOAT;
                var sum=owned.Add(device->CreateTexture2D(&desc,null,&t),t);
                SumTarget=owned.Add(device->CreateRenderTargetView((ID3D11Resource*)sum,null,&target),target);
                Sum=owned.Add(device->CreateShaderResourceView((ID3D11Resource*)sum,null,&image),image);
                desc.Format=DXGI_FORMAT_R8_UNORM;
                var reveal=owned.Add(device->CreateTexture2D(&desc,null,&t),t);
                RevealTarget=owned.Add(device->CreateRenderTargetView((ID3D11Resource*)reveal,null,&target),target);
                Reveal=owned.Add(device->CreateShaderResourceView((ID3D11Resource*)reveal,null,&image),image);
            }
            if(luminous){
                // Extra radiance lives in the plugin's own render targets. Only
                // the attached-particle pass needs these, never a plain rig.
                desc.Format=DXGI_FORMAT_R11G11B10_FLOAT;
                var light=owned.Add(device->CreateTexture2D(&desc,null,&t),t);
                LightTarget=owned.Add(device->CreateRenderTargetView((ID3D11Resource*)light,null,&target),target);
                Light=owned.Add(device->CreateShaderResourceView((ID3D11Resource*)light,null,&image),image);
                desc.Width=(width+3)/4;desc.Height=(height+3)/4;
                var glow=owned.Add(device->CreateTexture2D(&desc,null,&t),t);
                GlowTarget=owned.Add(device->CreateRenderTargetView((ID3D11Resource*)glow,null,&target),target);
                Glow=owned.Add(device->CreateShaderResourceView((ID3D11Resource*)glow,null,&image),image);
                var blur=owned.Add(device->CreateTexture2D(&desc,null,&t),t);
                BlurTarget=owned.Add(device->CreateRenderTargetView((ID3D11Resource*)blur,null,&target),target);
                Blur=owned.Add(device->CreateShaderResourceView((ID3D11Resource*)blur,null,&image),image);
                desc.Width=width;desc.Height=height;
            }
            desc.BindFlags=(uint)D3D11_BIND_DEPTH_STENCIL;desc.Format=DXGI_FORMAT_D32_FLOAT;
            var z=owned.Add(device->CreateTexture2D(&desc,null,&t),t);
            ID3D11DepthStencilView* depth=null;
            Depth=owned.Add(device->CreateDepthStencilView((ID3D11Resource*)z,null,&depth),depth);
        }catch{Dispose();throw;}
    }
    public void Dispose()=>owned.Dispose();
}

internal unsafe sealed class Pipeline : IDisposable
{
    internal readonly ID3D11Device* Device;
    internal readonly ID3D11DeviceContext* Main,Deferred;
    internal readonly ID3D11VertexShader* Vs,BlitVs;
    internal readonly ID3D11PixelShader* Ps,BlitPs,TransparentPs,CompositePs,ReducePs,LightPs,BlurXPs,BlurYPs,PresentPs,PresentSrgbPs;
    internal readonly ID3D11InputLayout* Layout;
    internal readonly ID3D11BlendState* Blend,Accumulate,OverScene;
    internal readonly ID3D11SamplerState* Sampler,Clamp,FinishSampler;
    internal readonly ID3D11DepthStencilState* Forward,Reverse,TestForward,TestReverse;
    internal readonly ID3D11RasterizerState* FillBoth,FillFront;
    internal readonly ID3D11Buffer* Scene,Palette;
    private readonly Owned owned=new();
    internal Pipeline(ID3D11Device* device)
    {
        if(device==null)throw new InvalidOperationException("找不到 D3D11 设备");
        Device=device;
        try{
            ID3D11DeviceContext* c=null;
            device->GetImmediateContext(&c);Main=owned.Add(default,c);
            Deferred=owned.Add(device->CreateDeferredContext(0,&c),c);
            using var src=typeof(Pipeline).Assembly.GetManifestResourceStream("Skin.hlsl")??throw new InvalidOperationException("缺少着色器");
            using var reader=new StreamReader(src);
            var source=Encoding.UTF8.GetBytes(reader.ReadToEnd());
            using var blobs=new Owned();
            var vert=Compile(blobs,source,"VertexMain","vs_5_0");
            Vs=VertexShader(vert);
            Ps=PixelShader(Compile(blobs,source,"PixelMain","ps_5_0"));
            BlitVs=VertexShader(Compile(blobs,source,"BlitVS","vs_5_0"));
            BlitPs=PixelShader(Compile(blobs,source,"BlitPS","ps_5_0"));
            PresentPs=PixelShader(Compile(blobs,source,"PresentPS","ps_5_0"));
            PresentSrgbPs=PixelShader(Compile(blobs,source,"PresentSrgbPS","ps_5_0"));
            TransparentPs=PixelShader(Compile(blobs,source,"TransparentPS","ps_5_0"));
            CompositePs=PixelShader(Compile(blobs,source,"CompositePS","ps_5_0"));
            ReducePs=PixelShader(Compile(blobs,source,"ReducePS","ps_5_0"));
            BlurXPs=PixelShader(Compile(blobs,source,"BlurXPS","ps_5_0"));
            BlurYPs=PixelShader(Compile(blobs,source,"BlurYPS","ps_5_0"));
            LightPs=PixelShader(Compile(blobs,source,"LightPS","ps_5_0"));
            Layout=Input(vert);
            D3D11_BLEND_DESC d=default;
            d.RenderTarget[0]=new D3D11_RENDER_TARGET_BLEND_DESC{
                BlendEnable=true, SrcBlend=D3D11_BLEND.D3D11_BLEND_ONE, DestBlend=D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
                BlendOp=D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,SrcBlendAlpha=D3D11_BLEND.D3D11_BLEND_ONE,
                DestBlendAlpha=D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,BlendOpAlpha=D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,RenderTargetWriteMask=15
            };
            ID3D11BlendState* b=null; Blend=owned.Add(device->CreateBlendState(&d,&b),b);
            var over=d;
            over.RenderTarget[0].SrcBlend=D3D11_BLEND.D3D11_BLEND_SRC_ALPHA;
            over.RenderTarget[0].RenderTargetWriteMask=7; // RGB only. Preserve the game's alpha channel.
            OverScene=owned.Add(device->CreateBlendState(&over,&b),b);
            Forward=DepthState(D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS_EQUAL);
            Reverse=DepthState(D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER_EQUAL);
            TestForward=DepthState(D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS_EQUAL,false);
            TestReverse=DepthState(D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER_EQUAL,false);
            d.IndependentBlendEnable=true;
            d.RenderTarget[0].DestBlend=D3D11_BLEND.D3D11_BLEND_ONE;
            d.RenderTarget[0].DestBlendAlpha=D3D11_BLEND.D3D11_BLEND_ONE;
            d.RenderTarget[1]=new D3D11_RENDER_TARGET_BLEND_DESC{
                BlendEnable=true,SrcBlend=D3D11_BLEND.D3D11_BLEND_ZERO,DestBlend=D3D11_BLEND.D3D11_BLEND_INV_SRC_COLOR,
                BlendOp=D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,SrcBlendAlpha=D3D11_BLEND.D3D11_BLEND_ZERO,
                DestBlendAlpha=D3D11_BLEND.D3D11_BLEND_ONE,BlendOpAlpha=D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,RenderTargetWriteMask=1
            };
            d.RenderTarget[2]=d.RenderTarget[0];
            for(int i=3;i<8;i++){d.RenderTarget[i]=d.RenderTarget[0];d.RenderTarget[i].BlendEnable=false;}
            Accumulate=owned.Add(device->CreateBlendState(&d,&b),b);
            FillBoth=Raster(false);FillFront=Raster(true);
            D3D11_SAMPLER_DESC s=default;
            s.Filter=D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR;
            s.AddressU=s.AddressV=s.AddressW=D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP;
            s.MaxLOD=float.MaxValue;s.MaxAnisotropy=1;s.ComparisonFunc=D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER;
            ID3D11SamplerState* sampler=null;Sampler=owned.Add(device->CreateSamplerState(&s,&sampler),sampler);
            var detail=s;
            detail.Filter=D3D11_FILTER.D3D11_FILTER_ANISOTROPIC;
            detail.MaxAnisotropy=8;
            sampler=null;
            FinishSampler=owned.Add(device->CreateSamplerState(&detail,&sampler),sampler);
            s.AddressU=s.AddressV=s.AddressW=D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP;
            Clamp=owned.Add(device->CreateSamplerState(&s,&sampler),sampler);
            Scene=Constant((uint)sizeof(DrawConstants));Palette=Constant((uint)(sizeof(Matrix4x4)*Core.Rig.MaxJoints));
        }catch{Dispose();throw;}
    }
    internal static ID3DBlob* Compile(Owned pool,byte[] shader,string name,string profile)
    {
        using var compiled=typeof(Pipeline).Assembly.GetManifestResourceStream(name+".cso");
        if(compiled!=null){
            ID3DBlob* loaded=null;
            var hr=D3DCreateBlob((nuint)compiled.Length,&loaded);
            var blob=pool.Add(hr,loaded);
            compiled.ReadExactly(new Span<byte>(blob->GetBufferPointer(),checked((int)compiled.Length)));
            return blob;
        }
        var a=Encoding.ASCII.GetBytes(name+"\0");var p=Encoding.ASCII.GetBytes(profile+"\0");
        fixed(byte* code=shader,entry=a,target=p){
            ID3DBlob* result=null;ID3DBlob* err=null;
            var hr=D3DCompile(code,(nuint)shader.Length,null,null,null,(sbyte*)entry,(sbyte*)target,0,0,&result,&err);
            if(err!=null){
                string? msg=Marshal.PtrToStringUTF8((nint)err->GetBufferPointer());
                err->Release();if(hr.Value<0)throw new InvalidDataException(msg);
            }
            return pool.Add(hr,result);
        }
    }
    private ID3D11InputLayout* Input(ID3DBlob* blob)
    {
        if(sizeof(Core.Vertex)!=Core.Vertex.Stride)throw new InvalidOperationException("顶点布局不匹配");
        D3D11_INPUT_ELEMENT_DESC* a=stackalloc D3D11_INPUT_ELEMENT_DESC[10];
        static D3D11_INPUT_ELEMENT_DESC Field(byte* name,uint i,uint offset,DXGI_FORMAT f)
            =>new(){SemanticName=(sbyte*)name,SemanticIndex=i,Format=f,AlignedByteOffset=offset};
        fixed(byte* pos="POSITION\0"u8,nrm="NORMAL\0"u8,uv="TEXCOORD\0"u8,col="COLOR\0"u8,j="BLENDINDICES\0"u8,w="BLENDWEIGHT\0"u8,b="BINORMAL\0"u8){
            a[0]=Field(pos,0,0,DXGI_FORMAT_R32G32B32_FLOAT);a[1]=Field(nrm,0,12,DXGI_FORMAT_R32G32B32_FLOAT);
            a[2]=Field(uv,0,24,DXGI_FORMAT_R32G32_FLOAT);a[3]=Field(col,0,32,DXGI_FORMAT_R32G32B32A32_FLOAT);
            a[4]=Field(j,0,48,DXGI_FORMAT_R16G16B16A16_UINT);a[5]=Field(j,1,56,DXGI_FORMAT_R16G16B16A16_UINT);
            a[6]=Field(w,0,64,DXGI_FORMAT_R32G32B32A32_FLOAT);a[7]=Field(w,1,80,DXGI_FORMAT_R32G32B32A32_FLOAT);
            a[8]=Field(uv,1,96,DXGI_FORMAT_R32G32_FLOAT);
            a[9]=Field(b,0,104,DXGI_FORMAT_R8G8B8A8_UNORM);
            ID3D11InputLayout* t=null;
            return owned.Add(Device->CreateInputLayout(a,10,blob->GetBufferPointer(),blob->GetBufferSize(),&t),t);
        }
    }
    private ID3D11VertexShader* VertexShader(ID3DBlob* b){
        ID3D11VertexShader* v=null;
        return owned.Add(Device->CreateVertexShader(b->GetBufferPointer(),b->GetBufferSize(),null,&v),v);
    }
    private ID3D11PixelShader* PixelShader(ID3DBlob* b){
        ID3D11PixelShader* p=null;
        return owned.Add(Device->CreatePixelShader(b->GetBufferPointer(),b->GetBufferSize(),null,&p),p);
    }
    private ID3D11RasterizerState* Raster(bool cull){
        var d=new D3D11_RASTERIZER_DESC{FillMode=D3D11_FILL_MODE.D3D11_FILL_SOLID,DepthClipEnable=true,FrontCounterClockwise=true,
            CullMode=cull?D3D11_CULL_MODE.D3D11_CULL_BACK:D3D11_CULL_MODE.D3D11_CULL_NONE};
        ID3D11RasterizerState* r=null; return owned.Add(Device->CreateRasterizerState(&d,&r),r);
    }
    private ID3D11DepthStencilState* DepthState(D3D11_COMPARISON_FUNC op,bool write=true){
        var d=new D3D11_DEPTH_STENCIL_DESC{DepthEnable=true,DepthWriteMask=write?D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL:D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO,DepthFunc=op};
        ID3D11DepthStencilState* t=null;return owned.Add(Device->CreateDepthStencilState(&d,&t),t);
    }
    private ID3D11Buffer* Constant(uint size){
        var d=new D3D11_BUFFER_DESC{ByteWidth=size,BindFlags=(uint)D3D11_BIND_CONSTANT_BUFFER};
        ID3D11Buffer* p=null;return owned.Add(Device->CreateBuffer(&d,null,&p),p);
    }
    public void Dispose()=>owned.Dispose();
}
[StructLayout(LayoutKind.Sequential)]
internal struct DrawConstants
{
    internal Matrix4x4 World, Camera;
    internal Vector4 Tint, LightCutoff, Modes, Depth;
    internal Vector4 Uv0, Uv1, Uv2, Uv3, Fx, DepthRect;
    internal Core.FinishUniforms Finish;
}
