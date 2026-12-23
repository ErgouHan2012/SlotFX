using System.Runtime.CompilerServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

// A successful scene composite leases only its ordinary clothing slots. Never
// call a wardrobe IPC, change equipment, or touch a material / GPU pointer.
internal sealed partial class LayerVisibility(ISigScanner scanner,IGameInteropProvider interop,
    IFramework framework,Action<string> report,Func<LayerVisibility.Presentation?> shown):IDisposable
{
    internal sealed record Presentation(ActorId Actor,object Outfit,int Slots,int SkinSlots=0)
    {
        // New for each submitted frame. A stalled queue cannot hold a hide indefinitely.
        internal long Submitted {get;init;}=Stopwatch.GetTimestamp();
    }

    internal const int Wearables=(1<<SlotRules.Wearables)-1;
    internal const int Weapons=(1<<(int)Slot.MainHand)|(1<<(int)Slot.OffHand);
    internal const int Glasses=1<<(int)Slot.Facewear;
    internal const int BodyParts=(1<<(int)Slot.Body)|(1<<(int)Slot.Hands)|(1<<(int)Slot.Legs)|(1<<(int)Slot.Feet);
    private const int Allowed=Wearables|Weapons|Glasses;

    internal static bool Local(ActorId actor)=>!actor.IsPose?actor.Index==0:
        actor.Index is >=GPoseActors.First and <GPoseActors.End&&
        actor.PoseSource is {Index:0,GameId:>0,Draw:not 0,Story:false} parent&&
        parent.Address!=actor.Address&&parent.Draw!=actor.Draw;
    internal static int Eligible(ActorId actor,object? outfit,int slots,Presentation? frame,long now)
        =>Local(actor)&&actor.GameId!=0&&actor.Address!=0&&actor.Draw!=0&&actor.Skeleton!=0&&
          actor.Territory!=0&&outfit!=null&&frame!=null&&ReferenceEquals(frame.Outfit,outfit)&&frame.Actor==actor&&
          (ulong)(now-frame.Submitted)<(ulong)(Stopwatch.Frequency/4)?slots&frame.Slots&Allowed:0;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DrawMesh(nint renderer,nint parameters,nint resource,uint index);
    private Hook<DrawMesh>? hook;
    private Task<bool>? validation;
    private Targets? active;
    private string status="Off";
    private long suppressed,preserved,unidentified;
    private int invalidation;
    private volatile bool closed,failed;
    internal string Status=>Volatile.Read(ref status);
    internal int Slots=>Volatile.Read(ref active)?.Slots??0;
    internal long Suppressed=>Interlocked.Read(ref suppressed);
    internal long Preserved=>Interlocked.Read(ref preserved);
    internal long Unidentified=>Interlocked.Read(ref unidentified);
    internal bool Enabled=>Slots!=0;

    internal string State(bool english){
        var bits=Slots;
        string text=Status switch{
            "Waiting"=>english?"Waiting for clothing to render":"等待衣装画面",
            "Checking"=>english?"Checking game build":"核对游戏版本",
            "Layout"=>english?"Incompatible SDK, originals kept":"结构库不兼容，保留原装",
            "Client"=>english?"Unverified game build, originals kept":"游戏版本未通过核对，保留原装",
            "Failed"=>english?"Filter unavailable, originals kept":"绘制过滤不可用，保留原装",
            "NoTarget"=>english?"No verified original models":"未确认原装模型",
            "Active" when bits!=0=>english?$"{BitOperations.PopCount((uint)bits)} slots, {Suppressed} meshes skipped":
                $"{BitOperations.PopCount((uint)bits)} 个部位，累计跳过 {Suppressed} 次网格绘制",
            _=>english?"Off":"已关"
        };
        if(bits!=0&&(Preserved|Unidentified)!=0)
            text+=english?$" · kept skin {Preserved}, unknown {Unidentified}":$" · 保留皮肤 {Preserved} 次，未识别 {Unidentified} 次";
        return (english?"Original gear · ":"原装遮挡 · ")+text;
    }

    // Framework thread, using only the identity just accepted by Scene.Read.
    internal void Update(ActorId actor,object? outfit,int slots,bool enabled=true,int skinSlots=0){
        if(closed)return;
        if(!enabled||outfit==null||(slots&Allowed)==0){Clear();return;}
        if(failed){Stop(Status);return;}
        var epoch=Volatile.Read(ref invalidation);
        try{
            if(!framework.IsInFrameworkUpdateThread||framework.IsFrameworkUnloading){Invalidate();return;}
            int granted=Eligible(actor,outfit,slots,shown(),Stopwatch.GetTimestamp());
            if(granted==0){Stop("Waiting");return;}
            if(!Ready())return;
            if(!Scene.Compatibility.CanReadFacewear)granted&=~Glasses;
            if(!Scene.Compatibility.CanReadHandAppearance)granted&=~Weapons;
            var targets=Capture(actor,outfit,granted,epoch,Volatile.Read(ref active),skinSlots&granted&BodyParts);
            if(targets==null){Stop("NoTarget");return;}
            // No live hook until a validated actor has a real model to suppress.
            if(hook==null||!hook.IsEnabled){
                var module=scanner.Module;
                if(!CheckImage(module)){Reject("Client");return;}
                hook??=interop.HookFromAddress<DrawMesh>(module.BaseAddress+MeshRva,Dispatch);
                hook.Enable();
            }
            if(!hook.IsEnabled){Reject("Failed");return;}
            Volatile.Write(ref active,targets);
            if(epoch!=Volatile.Read(ref invalidation)||closed||
               (Eligible(actor,outfit,granted,shown(),Stopwatch.GetTimestamp())&targets.Slots)==0){
                Stop("Waiting");return;
            }
            Volatile.Write(ref status,"Active");
        }catch(Exception ex){
            Reject("Failed");
            report("原装绘制过滤已关闭 · "+ex.GetType().Name);
        }
    }
    private bool Ready(){
        if(validation==null){
            if(!LayoutMatches()){Reject("Layout");return false;}
            var module=scanner.Module;
            if(!string.Equals(module.ModuleName,"ffxiv_dx11.exe",StringComparison.OrdinalIgnoreCase)||
                !NativeFxFactory.ImageMatches(module.BaseAddress,module.ModuleMemorySize)){Reject("Client");return false;}
            var file=module.FileName;
            validation=Task.Run(()=>NativeFxFactory.FileMatches(file));
        }
        if(!validation.IsCompleted){Stop("Checking");return false;}
        if(validation.IsCompletedSuccessfully&&validation.Result)return true;
        Reject("Client");return false;
    }

    // This is a per-mesh submission, never the UI or general command queue.
    // On a miss, avoid the receipt getter, timer, counters, locks and allocations.
    private void Dispatch(nint renderer,nint parameters,nint resource,uint index){
        try{
            var snapshot=Volatile.Read(ref active);
            if(snapshot!=null&&renderer!=0&&CanSkip(snapshot,parameters,resource,index)){
                Interlocked.Increment(ref suppressed);
                return;
            }
        }catch(Exception){
            Invalidate();
            Volatile.Write(ref status,"Failed");
            failed=true;
        }
        // Keep the hook reference valid across disposal for already dispatched calls.
        hook!.OriginalDisposeSafe(renderer,parameters,resource,index);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool CanSkip(Targets snapshot,nint parameters,nint resource,uint index,long? now=null){
        if(index>ushort.MaxValue)return false;
        int bit=snapshot.Match(parameters,resource);
        if(bit==0||snapshot.Epoch!=Volatile.Read(ref invalidation))return false;
        var frame=shown();
        if(Eligible(snapshot.Actor,snapshot.Outfit,bit,frame,now??Stopwatch.GetTimestamp())==0)return false;
        if((bit&BodyParts)!=0&&(bit&snapshot.SkinSlots&frame!.SkinSlots)==0){
            switch(Kind(parameters,resource,index)){
                case MeshKind.Skin:Interlocked.Increment(ref preserved);return false;
                case MeshKind.Equipment:break;
                default:Interlocked.Increment(ref unidentified);return false;
            }
        }
        return ReferenceEquals(snapshot,Volatile.Read(ref active));
    }

    // Only this fast invalidation is allowed from a render callback. Never
    // enable/disable or dispose a detour while executing it.
    internal void Invalidate(){
        Interlocked.Increment(ref invalidation);
        Volatile.Write(ref active,null);
    }
    internal void Clear()=>Stop(failed?Status:"Off");
    private void Reject(string reason){
        failed=true;Stop(reason);
    }
    private void Stop(string reason){
        Invalidate();
        Volatile.Write(ref status,reason);
        try{
            if(hook is {IsDisposed:false,IsEnabled:true})hook.Disable();
        }catch(Exception){
            failed=true;
            Volatile.Write(ref status,"Failed");
        }
    }
    public void Dispose(){
        if(closed)return;
        closed=true;
        try{Clear();}
        finally{hook?.Dispose();}
    }
}
