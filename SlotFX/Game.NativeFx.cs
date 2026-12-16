using System.Security.Cryptography;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using VfxObject=FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject;

namespace SlotFX.Game;

// One explicitly supported CN DX11 build. Never try a nearby release or a guessed signature.
// The disk hash is checked once in the background, and the loaded module is checked at each open.
internal sealed class NativeFxFactory(ISigScanner scanner,IGameInteropProvider interop,IFramework framework)
{
    internal const string Client="2026.11.25.0000.0000";
    internal const string Digest="15a24e8e26491b0cd0cb210897b8cc3540b786cf9d982e4102f6681fefdb3fb4";
    internal const int FileSize=51916032,Stamp=1795540815,ImageSize=58793984;
    internal const int ActorCreate=8741200,ActorTable=34980688,ActorDestroy=4240672;
    private const string Unsupported="内置 AVFX 仅支持已核对的国服 DX11 "+Client+" · 可取消内置播放并启用 VFXEditor";
    private Task<bool>? validation;
    internal static bool FileMatches(string file){
        try{
            using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,65536,FileOptions.SequentialScan);
            return stream.Length==FileSize&&Convert.ToHexStringLower(SHA256.HashData(stream))==Digest;
        }catch(Exception){return false;}
    }
    internal static bool LayoutMatches()=>Scene.Compatibility.CanPlayNative&&LayoutMatchesCore();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static unsafe bool LayoutMatchesCore(){
        VfxObject obj=default;
        return sizeof(VfxObject)==912&&(byte*)&obj.Position-(byte*)&obj==80&&(byte*)&obj.VirtualTable==(byte*)&obj;
    }
    internal static bool ImageMatches(nint start,int size){
        if(start==0||size!=ImageSize||Marshal.ReadInt16(start)!=0x5a4d)return false;
        var header=Marshal.ReadInt32(start,0x3c);
        return header is >=64 and <4096&&Marshal.ReadInt32(start,header)==0x4550
            &&Marshal.ReadInt32(start,header+8)==Stamp
            &&Marshal.ReadIntPtr(start,ActorTable)==start+ActorDestroy;
    }
    internal IAvfxPlayer Open(){
        if(!framework.IsInFrameworkUpdateThread||framework.IsFrameworkUnloading)
            throw new InvalidOperationException("正在等待游戏主线程");
        if(!LayoutMatches())throw new NotSupportedException("光效结构不兼容 · "+Unsupported);
        var module=scanner.Module;
        if(!string.Equals(module.ModuleName,"ffxiv_dx11.exe",StringComparison.OrdinalIgnoreCase)||
            !ImageMatches(module.BaseAddress,module.ModuleMemorySize))throw new NotSupportedException("当前游戏版本不匹配 · "+Unsupported);
        if(validation==null){
            var file=module.FileName;
            validation=Task.Run(()=>FileMatches(file));
        }
        if(!validation.IsCompleted)throw new InvalidOperationException("正在核对内置 AVFX 的游戏版本");
        if(!validation.IsCompletedSuccessfully||!validation.Result)throw new NotSupportedException("游戏文件校验未通过 · "+Unsupported);
        try{return new ActorEffects(new NativeActorApi(interop,module.BaseAddress));}
        catch(Exception){throw new NotSupportedException("内置 AVFX 回收监听未就绪，未创建光效 · 可在诊断页手动重新连接");}
    }
}

// Small, typed boundary for actor-bound AVFX only. No changes to the character's draw object,
// equipment, resource loader or Penumbra collections. Both kinds of layer use the actor's owner.
internal readonly unsafe struct ActorCalls(nint create,nint table)
{
    internal nint Create(string path,nint owner){
        Span<byte> name=stackalloc byte[path.Length+1];
        Encoding.ASCII.GetBytes(path,name);
        name[^1]=0;
        var start=(delegate* unmanaged<byte*,nint,nint,float,byte,ushort,byte,nint>)create;
        fixed(byte* p=name)return start(p,owner,owner,-1f,0,0,0);
    }
    internal bool Matches(nint ptr)=>ptr!=0&&(nint)((VfxObject*)ptr)->VirtualTable==table;
    internal static void Move(nint ptr,Vector3 position)=>((VfxObject*)ptr)->Position=position;
    internal static void Release(nint ptr)=>((VfxObject*)ptr)->Dtor(1);
}

internal sealed class NativeActorApi:IActorApi
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint Destroy(nint actorVfx,byte flags);
    private readonly Hook<Destroy> end;
    private readonly ActorCalls calls;
    public event Action<nint>? Removed;
    internal NativeActorApi(IGameInteropProvider interop,nint module){
        calls=new(module+NativeFxFactory.ActorCreate,module+NativeFxFactory.ActorTable);
        end=interop.HookFromAddress<Destroy>(module+NativeFxFactory.ActorDestroy,OnDestroy);
        try{end.Enable();}
        catch{end.Dispose();throw;}
    }
    public bool Online=>!end.IsDisposed&&end.IsEnabled;
    private nint OnDestroy(nint effect,byte flags){
        // The original must run even when this is not one of our effects.
        try{Removed?.Invoke(effect);}catch(Exception){}
        return end.OriginalDisposeSafe(effect,flags);
    }
    public nint Create(string path,nint owner)=>calls.Create(path,owner);
    public bool IsActorEffect(nint effect)=>calls.Matches(effect);
    public void Move(nint effect,Vector3 position)=>ActorCalls.Move(effect,position);
    public void Release(nint effect)=>ActorCalls.Release(effect);
    public void Dispose(){
        if(end.IsDisposed)return;
        try{if(end.IsEnabled)end.Disable();}
        finally{end.Dispose();}
    }
}
