using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using AtkServer=FFXIVClientStructs.FFXIV.Component.GUI.AtkServer;
using RaptureAtkModule=FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkModule;
using SwapChain=FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.SwapChain;
using Texture=FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;
using UIModule=FFXIVClientStructs.FFXIV.Client.UI.UIModule;

namespace SlotFX.Game;

// The UI first collects all AtkUnitBase draws, *then* selects the HUD view,
// sort key and swap chain render target. AtkServer.Draw calls one of the two
// ProcessUICommands functions immediately after Context.SetRenderTargets.
// Enqueue here, before the actual HUD commands. Never hook generic D3D calls.
internal sealed class FrameStageHooks : IDisposable
{
    internal const int PresentRva=0x21B4F0, PresentLength=719, UiRva=0x786F10, UiLength=22;
    private readonly record struct Signature(int Rva,int Length,string Hash);
    private static readonly Signature Present=new(PresentRva,PresentLength,"1CF34032940E094B4017E28636989389CD552BE8F6336CDD9E389C007F19E166");
    private static readonly Signature Ui=new(UiRva,UiLength,"9EA8B2C3005C8B866FD2C4F03288D6E1B2C2E0E09C6D9759BB75FC4B3EFB20CB");
    // Hash the complete first unwind range of each variant in addition to
    // NativeFxFactory's whole-file digest and the SDK's resolved addresses.
    private static readonly Signature Hud=new(0x6E4720,137,"4462279A5A07908804A3B9D2D02F01C861642BE1B336969DAB1888A58D0D1250");
    private static readonly Signature HudAlt=new(0x6E52C0,138,"38AE1483BB52F4E0F7D535352ACE923324ECF17D81ECE5B6A2A55F36566F65F7");

    private readonly ISigScanner scanner;
    private readonly IGameInteropProvider interop;
    private readonly IFramework framework;
    private readonly Action<nint>? beforePresent;
    private readonly Action? beforeUi,beforeHud,afterPresent;
    private readonly Point<Entry> present,ui;
    private readonly Point<HudEntry> hud,hudAlt;
    private Task<bool>? validation;
    private bool finished;
    private volatile bool closed,watching;
    private int uiThread;
    private nint uiServer;
    private enum State { Off, Waiting, Checking, Layout, Client, Address, Code, Failed, Active, Paused, Fault, Closed }

    internal FrameStageHooks(ISigScanner scanner,IGameInteropProvider interop,IFramework framework,
                             Action<nint>? beforePresent,Action? beforeUi,Action? beforeHud=null,Action? afterPresent=null){
        this.scanner=scanner;this.interop=interop;this.framework=framework;
        this.beforePresent=beforePresent;this.beforeUi=beforeUi;this.beforeHud=beforeHud;this.afterPresent=afterPresent;
        present=new(this,beforePresent!=null);
        ui=new(this,beforeUi!=null||beforeHud!=null);
        hud=new(this,beforeHud!=null);hudAlt=new(this,beforeHud!=null);
    }
    internal bool CanPresent=>!closed&&watching&&present.Ready;
    internal bool CanDraw2D=>!closed&&watching&&ui.Ready;
    internal bool CanHud=>CanDraw2D&&hud.Ready&&hudAlt.Ready;
    internal string Status=>$"Draw2D={ui.Status} · HUD={hud.Status}/{hudAlt.Status} · Present={present.Status}";
    private bool Busy=>present.Busy||ui.Busy||hud.Busy||hudAlt.Busy;

    internal void Suspend(){
        watching=false;
        if(closed||!finished||Busy||!(present.Attached||ui.Attached||hud.Attached||hudAlt.Attached))return;
        if(framework.IsInFrameworkUpdateThread&&!framework.IsFrameworkUnloading){
            hudAlt.Pause();hud.Pause();ui.Pause();present.Pause();
        }
    }
    internal void Ensure(){
        if(closed||watching||Busy)return;
        try{
            if(!framework.IsInFrameworkUpdateThread||framework.IsFrameworkUnloading)return;
            if(finished){
                present.Resume();ui.Resume();
                if(ui.Ready&&hud.Status==State.Paused&&hudAlt.Status==State.Paused){
                    hud.Resume();hudAlt.Resume();
                    if(!hud.Ready||!hudAlt.Ready){hud.Pause();hudAlt.Pause();}
                }
                watching=true;return;
            }
            if(validation is {IsCompleted:false})return;
            var module=scanner.Module;
            if(module==null||!string.Equals(module.ModuleName,"ffxiv_dx11.exe",StringComparison.OrdinalIgnoreCase)||
               !NativeFxFactory.ImageMatches(module.BaseAddress,module.ModuleMemorySize)){
                Reject();return;
            }
            if(validation==null){
                string file=module.FileName;
                validation=Task.Run(()=>NativeFxFactory.FileMatches(file));
                Mark(State.Checking);
                return;
            }
            if(!validation.IsCompletedSuccessfully||!validation.Result){Reject();return;}
            var start=module.BaseAddress;
            present.Open(start,Present,()=>LayoutMatches(true),PresentAddress,OnPresent);
            ui.Open(start,Ui,()=>LayoutMatches(false),UiAddress,OnUi);
            if(ui.Ready&&beforeHud!=null){
                hud.Open(start,Hud,HudLayoutMatches,HudAddress,OnHud);
                hudAlt.Open(start,HudAlt,HudLayoutMatches,HudAltAddress,OnHudAlt);
                if(!hud.Ready||!hudAlt.Ready){hud.Pause();hudAlt.Pause();}
            }else{hud.Mark(State.Off);hudAlt.Mark(State.Off);}
            finished=true;
            watching=true;
        }catch(Exception){Reject();}
    }
    private void Mark(State state){present.Mark(state);ui.Mark(state);hud.Mark(state);hudAlt.Mark(state);}
    private void Reject(){Mark(State.Client);finished=true;}
    internal static bool LayoutMatches(bool atPresent){
        try{
            if(!OperatingSystem.IsWindows()||RuntimeInformation.ProcessArchitecture!=Architecture.X64)return false;
            if(atPresent)InspectPresent();else InspectUi();
            return true;
        }catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void InspectPresent(){
        ClientCompatibility.Layout<SwapChain>(120,("Width",56,typeof(uint)),("Height",60,typeof(uint)),
            ("BackBuffer",88,typeof(Texture*)),("DXGISwapChain",104,typeof(void*)));
        ClientCompatibility.Method<SwapChain>("Present",typeof(void));
        if(typeof(SwapChain.MemberFunctionPointers).GetProperty("Present")?.PropertyType!=typeof(delegate* unmanaged<SwapChain*,void>))
            throw new InvalidDataException("SwapChain.Present");
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void InspectUi(){
        ClientCompatibility.Layout<UIModule>(1047440,("FrameCount",2260,typeof(uint)));
        ClientCompatibility.Method<UIModule>("Draw2D",typeof(void));
        if(typeof(UIModule.MemberFunctionPointers).GetProperty("Draw2D")?.PropertyType!=typeof(delegate* unmanaged<UIModule*,void>))
            throw new InvalidDataException("UIModule.Draw2D");
    }
    internal static bool HudLayoutMatches(){
        try{InspectHud();return true;}
        catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void InspectHud(){
        ClientCompatibility.Layout<UIModule>(1047440,("VirtualTable",0,typeof(UIModule.UIModuleVirtualTable*)));
        ClientCompatibility.Layout<UIModule.UIModuleVirtualTable>(2000,
            ("GetRaptureAtkModule2",64,typeof(delegate* unmanaged<UIModule*,RaptureAtkModule*>)));
        ClientCompatibility.Layout<RaptureAtkModule>(174448,("AtkServer",304,typeof(AtkServer*)),("EnableUiDraw",33484,typeof(bool)));
        ClientCompatibility.Layout<AtkServer>(34432,("IsRenderingToTexture",34416,typeof(bool)));
        foreach(string name in new[]{"ProcessUICommands","ProcessUICommandsAlt"}){
            ClientCompatibility.Method<AtkServer>(name,typeof(void),false,typeof(bool));
            if(typeof(AtkServer.MemberFunctionPointers).GetProperty(name)?.PropertyType!=typeof(delegate* unmanaged<AtkServer*,bool,void>))
                throw new InvalidDataException("AtkServer."+name);
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe nint PresentAddress()=>(nint)SwapChain.MemberFunctionPointers.Present;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe nint UiAddress()=>(nint)UIModule.MemberFunctionPointers.Draw2D;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe nint HudAddress()=>(nint)AtkServer.MemberFunctionPointers.ProcessUICommands;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe nint HudAltAddress()=>(nint)AtkServer.MemberFunctionPointers.ProcessUICommandsAlt;

    internal static bool CodeMatches(bool atPresent,ReadOnlySpan<byte> bytes)=>CodeMatches(atPresent?Present:Ui,bytes);
    private static bool CodeMatches(Signature sig,ReadOnlySpan<byte> bytes)=>
        bytes.Length==sig.Length&&SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(sig.Hash));
    // Verify against the host copy when available, and always pass the unmodified
    // resolved SDK address to Dalamud. Never follow, replace or restore a detour.
    private unsafe bool VerifiedCode(Signature sig,nint image,nint address){
        nint search=scanner.SearchBase;
        long offset=scanner.TextSectionOffset;
        int length=scanner.TextSectionSize;
        if(search==0||(!scanner.IsCopy&&search!=image)||offset<0||offset>sig.Rva||
           length<=0||length>NativeFxFactory.ImageSize-offset||sig.Rva-offset>length-sig.Length||
           scanner.TextSectionBase!=checked(search+(nint)offset)||address!=image+sig.Rva)return false;
        return CodeMatches(sig,new ReadOnlySpan<byte>((void*)checked(search+sig.Rva),sig.Length));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Entry(nint instance);
    // Native C++ bool occupies DL on x64. Preserve all eight bits in the chain.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void HudEntry(nint server,byte flag);
    private void OnPresent(nint instance){
        bool outer=present.Enter();
        bool scope=outer&&instance!=0&&CanPresent;
        try{
            try{if(scope)beforePresent!(instance);}
            catch(Exception){present.Fail();}
            present.Original(instance);
        }finally{
            try{if(scope)afterPresent?.Invoke();}catch(Exception){present.Fail();}
            finally{present.Leave();}
        }
    }
    private void OnUi(nint instance){
        bool outer=ui.Enter();
        try{
            if(outer&&instance!=0&&CanDraw2D){
                try{beforeUi?.Invoke();}
                catch(Exception){ui.Fail();}
                try{
                    if(CanHud){
                        uiServer=GetUiServer(instance);
                        Volatile.Write(ref uiThread,Environment.CurrentManagedThreadId);
                    }
                }catch(Exception){hud.Fail();hudAlt.Fail();}
            }
            ui.Original(instance);
        }finally{
            if(outer){Volatile.Write(ref uiThread,0);uiServer=0;}
            ui.Leave();
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static unsafe nint GetUiServer(nint instance){
        if(instance==0)return 0;
        var ui=(UIModule*)instance;
        if(ui->VirtualTable==null||ui->VirtualTable->GetRaptureAtkModule2==null)return 0;
        // Draw2D itself obtains the active module from this public SDK getter.
        var module=ui->VirtualTable->GetRaptureAtkModule2(ui);
        return module!=null&&module->EnableUiDraw?(nint)module->AtkServer:0;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static unsafe bool IsHudServer(nint expected,nint server)=>
        expected!=0&&expected==server&&!((AtkServer*)server)->IsRenderingToTexture;
    private void OnHud(nint server,byte flag)=>DispatchHud(hud,server,flag);
    private void OnHudAlt(nint server,byte flag)=>DispatchHud(hudAlt,server,flag);
    private void DispatchHud(Point<HudEntry> point,nint server,byte flag){
        bool outer=point.Enter();
        try{
            try{
                if(outer&&CanHud&&Volatile.Read(ref uiThread)==Environment.CurrentManagedThreadId&&IsHudServer(uiServer,server)){
                    uiServer=0; // Consume once, even if another plugin invokes a nested UI draw.
                    beforeHud!();
                }
            }catch(Exception){point.Fail();}
            point.Original(server,flag);
        }finally{point.Leave();}
    }

    // Keep the host hook object after disposal for any late original dispatch.
    private sealed class Point<T>(FrameStageHooks owner,bool requested) where T:Delegate
    {
        private Hook<T>? hook;
        private int inDispatch;
        private volatile State state=requested?State.Waiting:State.Off;
        internal bool Ready=>state==State.Active;
        internal bool Busy=>Volatile.Read(ref inDispatch)!=0;
        internal bool Attached=>state is State.Active or State.Fault;
        internal State Status=>state;
        internal T Original=>hook!.OriginalDisposeSafe;
        internal bool Enter()=>Interlocked.Increment(ref inDispatch)==1;
        internal void Leave()=>Interlocked.Decrement(ref inDispatch);
        internal void Fail()=>state=State.Fault;
        internal void Mark(State value){if(state is State.Waiting or State.Checking)state=value;}
        internal void Open(nint image,Signature sig,Func<bool> check,Func<nint> resolve,T detour){
            if(!requested||owner.closed)return;
            try{
                if(!check()){state=State.Layout;return;}
                nint address=resolve();
                if(address==0||address!=image+sig.Rva){state=State.Address;return;}
                if(!owner.VerifiedCode(sig,image,address)){state=State.Code;return;}
                hook=owner.interop.HookFromAddress<T>(address,detour);
                state=State.Paused;
                Resume();
            }catch(Exception){Close();state=State.Failed;}
        }
        internal void Resume(){
            if(state!=State.Paused||owner.closed)return;
            try{
                hook!.Enable();
                if(!hook.IsEnabled){Close();state=State.Failed;return;}
                state=State.Active;
            }catch(Exception){Close();state=State.Failed;}
        }
        internal void Pause(){
            if(!Attached||Busy)return;
            try{
                if(hook!.IsEnabled)hook.Disable();
                state=state==State.Active?State.Paused:State.Failed;
            }catch(Exception){Close();state=State.Failed;}
        }
        internal void Close(){
            state=State.Closed;
            if(hook==null)return;
            try{if(!hook.IsDisposed&&hook.IsEnabled)hook.Disable();}
            catch(Exception){state=State.Failed;}
            try{if(!hook.IsDisposed)hook.Dispose();}
            catch(Exception){state=State.Failed;}
        }
    }
    public void Dispose(){
        if(closed)return;
        closed=true;watching=false;
        hudAlt.Close();hud.Close();ui.Close();present.Close();
    }
}
