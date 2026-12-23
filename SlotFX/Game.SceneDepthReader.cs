using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace SlotFX.Game;

// One caller-owned SRV reference until Draw/Record completes. The deferred
// command list holds its own reference. No game pointer crosses that boundary.
internal unsafe ref struct DepthFrame : IDisposable
{
    internal nint View {get; private set;}
    internal readonly Vector2 ActiveSize;
    internal readonly uint TextureWidth,TextureHeight;
    private readonly string? detail;
    private readonly uint renderHeight;
    private readonly Vector2 allocation;
    private readonly bool verifiedViewport;

    internal DepthFrame(string detail,Vector2 active=default,uint width=0,uint height=0,uint renderHeight=0,nint view=0,
        Vector2 allocation=default,bool verifiedViewport=false){
        this.detail=detail;ActiveSize=active;TextureWidth=width;TextureHeight=height;
        this.renderHeight=renderHeight;View=view;this.allocation=allocation;
        this.verifiedViewport=verifiedViewport;
    }
    internal readonly string Diagnostic {
        get {
            if(detail==null)return "depth=off";
            if(View!=0){
                var source=!verifiedViewport?"":ActiveSize.Y==TextureHeight?" native":" scaled";
                return $"depth={ActiveSize.X}x{ActiveSize.Y}/{TextureWidth}x{TextureHeight} {detail}{source} h={renderHeight}";
            }
            if(detail=="allocation")
                return $"depth=skip:allocation {ActiveSize.X}x{ActiveSize.Y}/{allocation.X}x{allocation.Y} d3d={TextureWidth}x{TextureHeight} h={renderHeight}";
            if(ActiveSize==default)return $"depth=skip:{detail}";
            return $"depth=skip:{detail} {ActiveSize.X}x{ActiveSize.Y}/{TextureWidth}x{TextureHeight} h={renderHeight}";
        }
    }
    public void Dispose(){
        var held=View;View=0;
        if(held!=0)((ID3D11ShaderResourceView*)held)->Release();
    }
}

internal static unsafe class SceneDepthReader
{
    internal static readonly bool Available=Check();
    internal static readonly bool ViewportAvailable=CheckViewport();
    private static bool Check(){
        try{Validate();return true;}catch(Exception){return false;}
    }
    private static bool CheckViewport(){
        try{
            ClientCompatibility.Layout<RenderTargetManager>(1856,
                ("Resolution_Width",0x428,typeof(uint)),("Resolution_Height",0x42C,typeof(uint)),
                ("GraphicsRezoScale",0x720,typeof(float)),("GraphicsRezoScaleY",0x724,typeof(float)));
            return true;
        }catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Validate(){
        // Keep dynamic-resolution fields optional across SDK revisions. The
        // scene and camera can still work if a depth field is unavailable.
        ClientCompatibility.Layout<RenderTargetManager>(1856,("DepthStencil",112,typeof(Texture*)),
            ("RenderHeight",1794,typeof(ushort)));
        ClientCompatibility.Layout<Texture>(200,("ActualWidth",56,typeof(uint)),("ActualHeight",60,typeof(uint)),
            ("AllocatedWidth",64,typeof(uint)),("AllocatedHeight",68,typeof(uint)),
            ("D3D11Texture2D",104,typeof(void*)),("D3D11ShaderResourceView",112,typeof(void*)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static DepthFrame Current(nint device,uint width,uint height)=>
        FromScene(RenderTargetManager.Instance(),device,width,height);

    // Called only for a full output-sized texture whose height disagrees
    // with the render controller. The manager publishes BOTH dimensions
    // used by the scene and the two ratios of active to allocated pixels.
    // Keep optional SDK fields out of the ordinary reader's JIT boundary.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? ViewportError(RenderTargetManager* manager,uint width,uint height,uint renderHeight,
        out Vector2 active){
        active=default;
        uint x=manager->Resolution_Width,y=manager->Resolution_Height;
        if(x<2||y<2||x>width||y>height)return "viewport-size";
        // A lower controller setting can coexist with a native viewport.
        // Otherwise require the reported height AND the exact integer
        // projection used by the scene. Never infer a missing dimension.
        if((y!=height&&y!=renderHeight)||x!=(ulong)width*y/height)return "viewport-pair";
        if(!Matches(manager->GraphicsRezoScale,width,x)||!Matches(manager->GraphicsRezoScaleY,height,y))return "viewport-scale";
        active=new(x,y);
        return null;

        // Tolerate float roundoff well below one texel, independently per axis.
        static bool Matches(float ratio,uint total,uint used)=>
            ratio is >0 and <=1&&MathF.Abs(ratio*total-used)<=1f/64;
    }

    internal static DepthFrame FromScene(RenderTargetManager* manager,nint device,uint width,uint height){
        if(manager==null||manager->DepthStencil==null)return new("missing");
        var texture=manager->DepthStencil;
        var view=(ID3D11ShaderResourceView*)texture->D3D11ShaderResourceView;
        var image=texture->D3D11Texture2D;
        if(view==null||image==null)return new("missing");
        var w=texture->ActualWidth;
        var h=texture->ActualHeight;
        var allocatedWidth=texture->AllocatedWidth;
        var allocatedHeight=texture->AllocatedHeight;
        var renderHeight=manager->RenderHeight;
        var active=new Vector2(w,h);
        if(width is <2 or >16384||height is <2 or >16384||w is <2 or >16384||h is <2 or >16384)
            return new("extent",active,allocatedWidth,allocatedHeight,renderHeight);
        // During a target rebuild, never stretch a different projection or
        // an old scene over the new viewport. Allow one texel of independent
        // integer rounding per axis when checking the two scale factors.
        bool checkViewport=renderHeight!=0&&renderHeight!=h;
        if(checkViewport){
            // Reject cropped, padded, transitioning or incomplete metadata.
            // The original texture dimensions stay intact for D3D validation.
            if(renderHeight<2||renderHeight>=h||w!=width||h!=height||allocatedWidth!=w||allocatedHeight!=h)
                return new("height",active,allocatedWidth,allocatedHeight,renderHeight);
            if(!ViewportAvailable)return new("viewport-layout",active,allocatedWidth,allocatedHeight,renderHeight);
            if(ViewportError(manager,width,height,renderHeight,out var viewport) is {} reason)
                return new(reason,active,allocatedWidth,allocatedHeight,renderHeight);
            active=viewport;
        }
        if(Math.Abs((long)active.X*height-(long)active.Y*width)>(long)width+height)
            return new("aspect",active,allocatedWidth,allocatedHeight,renderHeight);

        ID3D11Device* owner=null;
        ID3D11Resource* resource=null;
        bool retained=false;
        view->AddRef();
        try{
            D3D11_SHADER_RESOURCE_VIEW_DESC desc;
            view->GetDesc(&desc);
            if(desc.ViewDimension!=D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D||desc.Texture2D.MostDetailedMip!=0)
                return new("view");
            var format=desc.Format switch{
                DXGI_FORMAT_R24_UNORM_X8_TYPELESS=>"R24",
                DXGI_FORMAT_R32_FLOAT=>"R32",
                DXGI_FORMAT_R16_UNORM=>"R16",
                DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS=>"R32X",
                _=>null
            };
            if(format==null)return new("format");
            view->GetDevice(&owner);
            if(owner==null||(nint)owner!=device)return new("device");
            view->GetResource(&resource);
            if(resource==null||resource!=image)return new("resource");
            D3D11_TEXTURE2D_DESC info;
            ((ID3D11Texture2D*)resource)->GetDesc(&info);
            if(info.ArraySize!=1||info.SampleDesc.Count!=1||w>info.Width||h>info.Height||
               (allocatedWidth!=0&&allocatedWidth!=info.Width)||(allocatedHeight!=0&&allocatedHeight!=info.Height))
                return new("allocation",active,info.Width,info.Height,renderHeight,
                    allocation:new(allocatedWidth,allocatedHeight));
            retained=true;
            return new(format,active,info.Width,info.Height,renderHeight,(nint)view,verifiedViewport:checkViewport);
        }finally{
            if(resource!=null)resource->Release();
            if(owner!=null)owner->Release();
            if(!retained)view->Release();
        }
    }
}
