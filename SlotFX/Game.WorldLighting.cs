using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static SlotFX.Game.ClientCompatibility;

namespace SlotFX.Game;

// Called on the framework thread immediately before recording. Only borrow
// a location that still belongs to this scene. Never dereference AmbientSet,
// guess a CubemapArray index or retain game pointers between frames.
internal static unsafe class WorldLighting
{
    internal static readonly bool Available=Check();

    private static bool Check(){
        try{Validate();return true;}catch(Exception){return false;}
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Validate(){
        Layout<EnvManager>(3056,("EnvScene",8,typeof(EnvScene*)),("EnvSpace",56,typeof(EnvSpace*)));
        Method<EnvManager>("Instance",typeof(EnvManager*),true);
        Layout<EnvScene>(2288,("Locations",2176,typeof(EnvLocation**)),("LocationCount",2184,typeof(uint)));
        Layout<EnvSpace>(240,("EnvLocation",176,typeof(EnvLocation*)));
        Layout<EnvLocation>(1248,("EnvironmentCubemapResource",152,typeof(TextureResourceHandle*)),
            ("EnvironmentCubemap",168,typeof(Texture*)));
        Layout<TextureResourceHandle>(336,("Texture",296,typeof(Texture*)));
        Layout<Texture>(200,("ActualWidth",56,typeof(uint)),("ActualHeight",60,typeof(uint)),
            ("Flags",92,typeof(TextureFlags)),("D3D11Texture2D",104,typeof(void*)),
            ("D3D11ShaderResourceView",112,typeof(void*)));
        Constant<TextureFlags>("TextureTypeCube",0x02000000u);
        Constant<TextureFlags>("TextureTypeMask",0x13C00000u);
        Constant<TextureFlags>("NoGpuRead",64u);
        Constant<TextureFlags>("TextureRenderTarget",0x00100000u);
        Constant<TextureFlags>("TextureDepthStencil",0x00200000u);
    }

    // One owned reference on success. Release in finally after Draw/Record.
    // The deferred D3D command list maintains its own references until playback.
    internal static (nint Cube,int Levels) Read(nint device){
        if(device==0||!Available||!Scene.CanReadScene)return default;
        try{return Current(device);}catch(Exception){return default;}
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (nint Cube,int Levels) Current(nint device)=>FromScene(EnvManager.Instance(),device);

    internal static void Release(nint cube){
        if(cube!=0)((ID3D11ShaderResourceView*)cube)->Release();
    }

    internal static (nint Cube,int Levels) FromScene(EnvManager* manager,nint device){
        if(device==0||manager==null||manager->EnvScene==null||manager->EnvSpace==null)return default;
        var scene=manager->EnvScene;
        var location=manager->EnvSpace->EnvLocation;
        var count=scene->LocationCount;
        var locations=scene->Locations;
        if(location==null||locations==null||count is 0 or >32)return default;
        int i=0;
        while(i<count&&locations[i]!=location)i++;
        if(i==count)return default;
        var handle=location->EnvironmentCubemapResource;
        var texture=location->EnvironmentCubemap;
        if(handle==null||texture==null||handle->Texture!=texture)return default;
        const TextureFlags excluded=TextureFlags.NoGpuRead|TextureFlags.TextureRenderTarget|TextureFlags.TextureDepthStencil;
        if((texture->Flags&(TextureFlags.TextureTypeMask|excluded))!=TextureFlags.TextureTypeCube||
            texture->ActualWidth is 0 or >16384||texture->ActualWidth!=texture->ActualHeight||
            texture->D3D11Texture2D==null||texture->D3D11ShaderResourceView==null)return default;

        var view=(ID3D11ShaderResourceView*)texture->D3D11ShaderResourceView;
        D3D11_SHADER_RESOURCE_VIEW_DESC desc;
        view->GetDesc(&desc);
        // The renderer recognizes unconverted BC7 envl views separately.
        // Never decode a float or an sRGB view as packed game radiance.
        if(desc.ViewDimension!=D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURECUBE||
            desc.Format is not (DXGI_FORMAT_BC7_UNORM or DXGI_FORMAT_BC7_UNORM_SRGB or
                DXGI_FORMAT_R8G8B8A8_UNORM_SRGB or DXGI_FORMAT_B8G8R8A8_UNORM_SRGB or
                DXGI_FORMAT_BC6H_UF16 or DXGI_FORMAT_R11G11B10_FLOAT or
                DXGI_FORMAT_R16G16B16A16_FLOAT or DXGI_FORMAT_R32G32B32A32_FLOAT))return default;
        ID3D11Device* owner=null;
        ID3D11Resource* resource=null;
        try{
            view->GetDevice(&owner);
            if((nint)owner!=device)return default;
            view->GetResource(&resource);
            if(resource==null||resource!=texture->D3D11Texture2D)return default;
            D3D11_TEXTURE2D_DESC image;
            ((ID3D11Texture2D*)resource)->GetDesc(&image);
            if(image.ArraySize!=6||image.Width!=texture->ActualWidth||image.Height!=image.Width||
                image.MipLevels is 0 or >15||image.SampleDesc.Count!=1||
                (image.MiscFlags&(uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_TEXTURECUBE)==0)return default;
            var first=desc.TextureCube.MostDetailedMip;
            if(first>=image.MipLevels)return default;
            var levels=desc.TextureCube.MipLevels;
            if(levels==uint.MaxValue)levels=image.MipLevels-first;
            if(levels==0||levels>image.MipLevels-first)return default;
            view->AddRef();
            return ((nint)view,(int)levels);
        }finally{
            if(resource!=null)resource->Release();
            if(owner!=null)owner->Release();
        }
    }
}
