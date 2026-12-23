using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using SlotFX.Render;
using TerraFX.Interop.DirectX;
using static SlotFX.Game.ClientCompatibility;
using Device=FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;

namespace SlotFX.Game;

// A frame carries identity values, never a live pointer to a swap-chain buffer.
// The only code that uses a swap chain is running inside its own Present call.
internal readonly unsafe record struct SceneSurface(nint Chain,nint Dxgi,nint Color,uint Width,uint Height)
{
    internal bool Known=>Chain!=0&&Dxgi!=0&&Color!=0&&InBudget(Width,Height);
    internal static bool InBudget(uint w,uint h)=>w is >=2 and <=8192&&h is >=2 and <=8192&&(ulong)w*h<=16777216;
    internal static readonly bool Available=Check();
    internal static readonly bool HudAvailable=CheckHud();
    private static readonly Guid TextureId=typeof(ID3D11Texture2D).GUID;
    private static bool Check(){
        try{Validate();return true;}catch(Exception){return false;}
    }
    private static bool CheckHud(){
        try{ValidateHud();return true;}catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ValidateHud(){
        Layout<RenderTargetManager>(1856,("SwapChainBackBuffer",1392,typeof(Texture*)));
        Method<RenderTargetManager>("Instance",typeof(RenderTargetManager*),true);
        Layout<Texture>(200,("D3D11Texture2D",104,typeof(void*)),
            ("ActualWidth",56,typeof(uint)),("ActualHeight",60,typeof(uint)),
            ("AllocatedWidth",64,typeof(uint)),("AllocatedHeight",68,typeof(uint)));
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Validate(){
        Layout<Device>(920264,("SwapChain",112,typeof(SwapChain*)),("RequestResolutionChange",122,typeof(byte)));
        Method<Device>("Instance",typeof(Device*),true);
        Layout<SwapChain>(120,("Width",56,typeof(uint)),("Height",60,typeof(uint)),
            ("BackBuffer",88,typeof(Texture*)),("DXGISwapChain",104,typeof(void*)));
        Layout<Texture>(200,("D3D11Texture2D",104,typeof(void*)));
    }
    internal static SceneSurface Current(){
        if(!Available||!Scene.CanReadScene)return default;
        try{return Read();}catch(Exception){return default;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SceneSurface Read(){
        if(Device.Addresses.Instance.Value==0)return default;
        var device=Device.Instance();
        if(device==null||device->RequestResolutionChange!=0)return default;
        return Inspect(device->SwapChain);
    }
    // On the framework thread this method merely copies comparable values.
    internal static SceneSurface Inspect(SwapChain* chain){
        if(chain==null||chain->BackBuffer==null||chain->DXGISwapChain==null||
           !InBudget(chain->Width,chain->Height))return default;
        return new((nint)chain,(nint)chain->DXGISwapChain,(nint)chain->BackBuffer->D3D11Texture2D,chain->Width,chain->Height);
    }
    // The HUD can be redirected to an intermediate target. Use a distinct
    // type so this identity can never serve as the swap chain at Present.
    internal readonly record struct Target(nint Color,uint Width,uint Height);
    internal Target TargetFor(bool hud){
        if(!Known)return default;
        if(!hud)return new(Color,Width,Height);
        if(!HudAvailable)return default;
        try{return ReadHud();}catch(Exception){return default;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Target ReadHud()=>RenderTargetManager.Addresses.Instance.Value==0?default:InspectHud(RenderTargetManager.Instance());
    internal Target InspectHud(RenderTargetManager* manager){
        if(!Known||manager==null||manager->SwapChainBackBuffer==null)return default;
        var texture=manager->SwapChainBackBuffer;
        var color=(nint)texture->D3D11Texture2D;
        if(color==0)return default;
        if(color==Color)return new(Color,Width,Height);
        uint w=texture->ActualWidth,h=texture->ActualHeight;
        if(!InBudget(w,h)||(texture->AllocatedWidth!=0&&texture->AllocatedWidth!=w)||
            (texture->AllocatedHeight!=0&&texture->AllocatedHeight!=h)||
            Math.Abs((long)w*Height-(long)h*Width)>(long)Width+Height)return default;
        return new(color,w,h);
    }
    internal SceneResult Composite(SceneBatch batch,nint liveChain){
        if(!Known||!Available||liveChain==0||liveChain!=Chain)return SceneResult.WrongTarget;
        return CompositeCurrent(batch,(SwapChain*)liveChain);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SceneResult CompositeCurrent(SceneBatch batch,SwapChain* live){
        // The pointer is the argument provided by the game for this invocation.
        // Never dereference addresses captured by the framework thread.
        var now=Inspect(live);
        if(!now.Known)return SceneResult.NoTarget;
        if(now.Width!=batch.Width||now.Height!=batch.Height||now.Width!=Width||now.Height!=Height)
            return SceneResult.SizeChanged;
        if(now!=this)return SceneResult.WrongTarget;
        var dxgi=(IDXGISwapChain*)live->DXGISwapChain;
        ID3D11Texture2D* buffer=null;
        try{
            var id=TextureId;
            if(dxgi->GetBuffer(0,&id,(void**)&buffer).Value<0||buffer==null)return SceneResult.NoTarget;
            if((nint)buffer!=now.Color)return SceneResult.WrongTarget;
            DXGI_SWAP_CHAIN_DESC desc=default;
            if(dxgi->GetDesc(&desc).Value<0)return SceneResult.NoTarget;
            if(desc.BufferDesc.Width!=Width||desc.BufferDesc.Height!=Height)return SceneResult.SizeChanged;
            return batch.PresentTo((nint)buffer,desc.BufferDesc.Format);
        }finally{if(buffer!=null)buffer->Release();}
    }
}
