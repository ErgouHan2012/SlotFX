using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using FFXIVClientStructs.Interop;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using SlotFX.Render;
using SlotFX.Wardrobe;
using static SlotFX.Game.ClientCompatibility;

namespace SlotFX.Game;

// Use the game's own context and sort key. With visible HUD, execute just
// before the HUD. With hidden HUD, the callback consumes the scene depth
// while drawing into a private texture. Present can precede installation of the
// next command table, so "most recently recorded" is not a frame boundary.
internal sealed unsafe class SceneQueue:IDisposable
{
    internal enum Status { Idle, Queued, Layout, Context, Allocation, Backlog, Closed, Failed, Duplicate, Target }
    // Every value here belongs to the same callback. Identity values are
    // snapshots, not COM references, and must never be dereferenced.
    internal readonly record struct Execution(long Frame,long Recorded,long Callback,long Completed,
        int ThreadId,SceneResult Result,nint ExpectedColor,nint Color,
        uint Width,uint Height,uint OutputWidth,uint OutputHeight,int OutputFormat,
        bool Hidden,long PresentAt,int MarkerThread,long PreparedAt=0);
    internal static readonly bool Compatible=CheckLayout();
    private static bool CheckLayout(){
        try{Validate();return true;}
        catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Validate(){
        Layout<ThreadLocals>(0,("GraphicsKernelContext",568,typeof(Context*)));
        Method<ThreadLocals>("ThreadLocalInstance",typeof(ThreadLocals*),true);
        Layout<Context>(12152,("SortKey",8,typeof(uint)));
        Method<Context>("AllocateCommand",typeof(void*),false,typeof(ulong));
        Method<Context>("PushBackCommand",typeof(void),false,typeof(void*));
        Layout<RenderCommandCallback>(32,("Type",0,typeof(RenderCommandType)),
            ("Function",8,typeof(delegate* unmanaged<void*,void>)),("Argument",16,typeof(void*)),("Flags",24,typeof(uint)));
        Constant<RenderCommandType>("Callback",14);
    }

    // A queued callback can outlive a plugin reload. Its small ticket keeps
    // the callback code alive until delivery. Closing a queue immediately
    // releases all of its D3D references without waiting on the render thread.
    private sealed class Ticket(SceneQueue owner,SceneBatch batch,LayerVisibility.Presentation? receipt,
        long frameId,nint expectedColor,SceneSurface photo)
    {
        internal readonly long Sequence=++owner.sequence;
        internal readonly long Frame=frameId;
        internal readonly nint ExpectedColor=expectedColor;
        internal readonly SceneSurface Photo=photo;
        internal long Marker,PreparedAt;
        internal int MarkerThread;
        internal readonly nint Token=(nint)Interlocked.Increment(ref counter);
        internal readonly long Recorded=Stopwatch.GetTimestamp();
        internal bool Expired=>SceneBatch.PastDeadline(Recorded);
        internal readonly SceneQueue Owner=owner;
        internal SceneBatch? Batch=batch;
        internal LayerVisibility.Presentation? Receipt=receipt;
        internal GCHandle Root;
        internal void Cancel(){
            Batch?.Dispose();Batch=null;Receipt=null;
            Cancelled.Retire(this);
        }
    }
    // The game owns the native command and can still invoke Render after
    // cancellation or plugin unload. Keep one managed code root and one bit
    // per retired token. A late or duplicate call never touches its old queue.
    private sealed class Cancelled
    {
        private static readonly Dictionary<nint,ulong> words=[];
        private static GCHandle code;
        private static volatile int blocks;
        // Apply backpressure if the host stops returning callbacks for hours.
        internal static bool Full=>blocks>=4096;
        internal static void Retire(Ticket ticket){
            lock(words){
                // A concurrently dispatched callback holds its own handle
                // through Finish, even while it waits for the active lock.
                if(!jobs.TryRemove(ticket.Token,out _))return;
                if(!code.IsAllocated)code=GCHandle.Alloc(new Cancelled());
                var key=ticket.Token>>6;
                words[key]=words.GetValueOrDefault(key)|(1UL<<(int)(ticket.Token&63));
                blocks=words.Count;
                ticket.Root.Free();
            }
        }
        internal static void Return(nint token){
            lock(words){
                var key=token>>6;
                if(!words.TryGetValue(key,out ulong bits))return;
                bits&=~(1UL<<(int)(token&63));
                if(bits!=0){words[key]=bits;return;}
                words.Remove(key);
                blocks=words.Count;
                if(words.Count==0)code.Free();
            }
        }
    }
    private static readonly ConcurrentDictionary<nint,Ticket> jobs=new();
    private static long counter;
    private readonly HashSet<Ticket> active=[];
    private bool disposed;
    private volatile Status state;
    private volatile SceneResult last;
    private int submitted,callbacks,presented;
    private long sequence,processed,latestFrame,lastPresentedFrame;
    private Execution execution;
    private Ticket? ready;
    private long lastPhotoChain;
    private int photoSubmitted,photoMarkers,photoPrepared,photoAttempts,photoPresented,photoFailures;
    private int expiredInQueue,expiredAtScreen,replacedBeforeScreen;
    // Lifetime counts. One terminal outcome per accepted ticket. Duplicate
    // and other admission failures never enter that balance. All mutations
    // share the existing active lock. No formatting on the render thread.
    private int expiredHud,resized,wrongTarget,skipped,superseded,cleared,duplicates,rejected,recovered;
    private bool awaitingRecovery;
    private long failedFrame,recoveryFrame;
    internal readonly record struct Totals(int Submitted,int Presented,int Pending,
        int ExpiredHud,int ExpiredInQueue,int ExpiredAtScreen,int Resized,int WrongTarget,int Skipped,
        int Superseded,int Cleared,int Duplicates,int Rejected,int Recovered,
        bool AwaitingRecovery,long FailedFrame,long RecoveryFrame);
    internal Totals Statistics{
        get{lock(active)return new(submitted,presented,active.Count+(ready!=null?1:0),
            expiredHud,expiredInQueue,expiredAtScreen,resized,wrongTarget,skipped,
            superseded,cleared,duplicates,rejected,recovered,awaitingRecovery,failedFrame,recoveryFrame);}
    }
    internal string Diagnostic(bool english){
        var s=Statistics;
        return (english?"Scene queue":"场景队列")+
            $" · sent={s.Submitted} drawn={s.Presented} pending={s.Pending} expired(hud/marker/display)={s.ExpiredHud}/{s.ExpiredInQueue}/{s.ExpiredAtScreen}"+
            $" size={s.Resized} wrongTarget={s.WrongTarget} skipped={s.Skipped} superseded={s.Superseded} cleared={s.Cleared}"+
            $" duplicate={s.Duplicates} rejected={s.Rejected} recovered={s.Recovered} waiting={s.AwaitingRecovery} last(failed/recovered)=#{s.FailedFrame}/#{s.RecoveryFrame}";
    }
    private void Failure(Ticket ticket,SceneResult result,bool expired){
        failedFrame=ticket.Frame;
        awaitingRecovery=true;
        if(expired){
            if(!ticket.Photo.Known)expiredHud++;
            else if(ticket.PreparedAt==0)expiredInQueue++;
            else expiredAtScreen++;
            Interlocked.Increment(ref stale);
        }else if(result==SceneResult.SizeChanged)resized++;
        else if(result==SceneResult.WrongTarget)wrongTarget++;
        else skipped++;
    }
    private void Supersede(Ticket ticket){
        superseded++;
        if(ticket.Photo.Known)replacedBeforeScreen++;
        Interlocked.Increment(ref stale);
    }
    // Monotonic counters survive Clear so restoring the HUD can report
    // exactly the preceding hidden interval. Read together under active.
    internal readonly record struct PhotoProgress(int Sent,int Marker,int Prepared,int Attempts,int Displayed,
        int ExpiredInQueue,int ExpiredAtScreen,int Replaced){
        internal PhotoProgress Since(PhotoProgress other)=>new(Sent-other.Sent,Marker-other.Marker,
            Prepared-other.Prepared,Attempts-other.Attempts,Displayed-other.Displayed,
            ExpiredInQueue-other.ExpiredInQueue,ExpiredAtScreen-other.ExpiredAtScreen,Replaced-other.Replaced);
    }
    internal PhotoProgress Progress{
        get{lock(active)return new(photoSubmitted,photoMarkers,photoPrepared,photoAttempts,photoPresented,
            expiredInQueue,expiredAtScreen,replacedBeforeScreen);}
    }
    internal int PhotoSubmitted=>Volatile.Read(ref photoSubmitted);
    internal int PhotoMarkers=>Volatile.Read(ref photoMarkers);
    internal int PhotoPrepared=>Volatile.Read(ref photoPrepared);
    internal int PhotoAttempts=>Volatile.Read(ref photoAttempts);
    internal int PhotoPresented=>Volatile.Read(ref photoPresented);
    internal int PhotoFailures=>Volatile.Read(ref photoFailures);
    private int stale;
    internal int Stale=>Volatile.Read(ref stale);
    private long lastDraw;
    // Time between CPU command submission and the game's render callback.
    // Do not conflate it with pose error, GPU cost or end-to-end latency.
    private readonly long[] queueTicks=new long[120];
    private int delayCursor,delayCount;
    internal (int Count,double Median,double P95) WaitTimes(){
        Span<long> copy=stackalloc long[120];
        lock(active){
            if(delayCount==0)return default;
            copy=copy[..delayCount];
            queueTicks.AsSpan(0,copy.Length).CopyTo(copy);
        }
        copy.Sort();
        double scale=1000d/Stopwatch.Frequency;
        return (copy.Length,copy[(copy.Length-1)/2]*scale,copy[(copy.Length*95-1)/100]*scale);
    }
    private LayerVisibility.Presentation? shown;
    internal LayerVisibility.Presentation? Shown=>HasRecentFrame?Volatile.Read(ref shown):null;
    internal void Revoke(){
        // Even a later successful GPU callback cannot reinstate a revoked
        // appearance after an outfit, UI mode or actor transition.
        lock(active){
            Volatile.Write(ref shown,null);
            if(ready!=null)ready.Receipt=null;
            foreach(var pending in active)pending.Receipt=null;
        }
    }
    internal Status State=>state;
    internal SceneResult Last=>last;
    internal int Presented=>Volatile.Read(ref presented);
    internal int Submitted=>Volatile.Read(ref submitted);
    internal int Callbacks=>Volatile.Read(ref callbacks);
    internal Execution LastExecution{get{lock(active)return execution;}}
    internal long LastFrame=>LastExecution.Frame;
    internal long LastPresentedFrame=>Volatile.Read(ref lastPresentedFrame);
    // Historical success is useful in diagnostics, but a rejected later
    // colour pass must not lend that older pose to an external depth filter.
    internal long CurrentPresentedFrame{
        get{lock(active)return last==SceneResult.Presented&&HasRecentFrame?lastPresentedFrame:0;}
    }
    internal nint LastColor=>LastExecution.Color;
    internal nint LastExpectedColor=>LastExecution.ExpectedColor;
    internal string Target{
        get{
            var sample=LastExecution;
            return sample.OutputFormat==0||sample.Result==SceneResult.Presented?"":
                $" · {sample.OutputWidth}×{sample.OutputHeight} / {sample.Width}×{sample.Height} · DXGI {sample.OutputFormat}";
        }
    }
    internal bool HasRecentFrame{
        get{
            long tick=Volatile.Read(ref lastDraw);
            return tick>0&&Stopwatch.GetElapsedTime(tick).TotalSeconds<.25;
        }
    }
    internal int Pending {get{lock(active)return active.Count+(ready!=null?1:0);}}
    internal long ReadyFrame{get{lock(active)return ready?.Frame??0;}}
    internal bool Accepting{get{lock(active)return HasRoom();}}
    // The game can omit callbacks during long stalls or target changes.
    // Reclaim expired GPU work at admission as well as delivery.
    private void InvalidateDisplay(){
        Volatile.Write(ref shown,null);
        Volatile.Write(ref lastDraw,0);
    }
    internal void Sweep(){lock(active)Reap();}
    private void Reap(){
        if(ready is {Expired:true})DiscardReady(true);
        if(active.Count!=0)active.RemoveWhere(static ticket=>{
            var owner=ticket.Owner;
            if(ticket.Sequence>owner.processed){
                if(!ticket.Expired)return false;
                owner.Failure(ticket,SceneResult.Cancelled,true);
                owner.InvalidateDisplay();
                owner.last=SceneResult.Cancelled;
            }else owner.Supersede(ticket);
            ticket.Cancel();
            return true;
        });
    }
    private bool HasRoom(){
        if(disposed)return false;
        Reap();
        return active.Count+(ready!=null?1:0)<3&&!Cancelled.Full;
    }
    // A failed allocation also consumes its input, without ever assigning
    // QueuedAt. Only a newly recorded command list can take a frame number.
    private bool Duplicate(SceneBatch batch,long frameId)=>
        batch.QueuedAt!=0||batch.Commands==null||frameId>0&&frameId<=latestFrame;
    private bool Reject(Status reason,SceneBatch? batch){
        lock(active){
            // A failed second allocation must not release the original
            // ticket or revoke its receipt, even after its marker ran.
            if(batch!=null&&(batch.QueuedAt!=0||reason==Status.Duplicate)){
                if(batch.QueuedAt==0)batch.Dispose();
                duplicates++;
                state=disposed?Status.Closed:Status.Duplicate;
                return false;
            }
            rejected++;
            state=disposed?Status.Closed:reason;
            InvalidateDisplay();
            if(ready!=null)ready.Receipt=null;
            foreach(var ticket in active)ticket.Receipt=null;
            batch?.Dispose();
            return false;
        }
    }
    internal void MarkBacklog()=>Reject(Status.Backlog,null);
    internal bool Submit(SceneBatch batch,LayerVisibility.Presentation? receipt=null,long frameId=0,nint expectedColor=0,
        SceneSurface photo=default){
        if(!Compatible)return Reject(Status.Layout,batch);
        lock(active){
            if(disposed)return Reject(Status.Closed,batch);
            if(Duplicate(batch,frameId))return Reject(Status.Duplicate,batch);
        }
        try{
            return SubmitCurrent(batch,receipt,frameId,expectedColor,photo);
        }
        catch(Exception){return Reject(Status.Failed,batch);}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool SubmitCurrent(SceneBatch batch,LayerVisibility.Presentation? receipt,long frameId,nint expectedColor,SceneSurface photo){
        if(Context.MemberFunctionPointers.AllocateCommand==null||Context.MemberFunctionPointers.PushBackCommand==null){
            return Reject(Status.Context,batch);
        }
        var tls=ThreadLocals.ThreadLocalInstance();
        var context=tls==null?null:tls->GraphicsKernelContext;
        if(context==null)return Reject(Status.Context,batch);
        var command=(RenderCommandCallback*)context->AllocateCommand((ulong)sizeof(RenderCommandCallback));
        if(command==null)return Reject(Status.Allocation,batch);
        if(!Bind(batch,command,receipt,frameId,expectedColor,photo))return false;
        // Command storage belongs to the host once PushBackCommand starts.
        var token=(nint)command->Argument;
        try{context->PushBackCommand(command);return true;}
        catch(Exception){
            lock(active){
                // Delivery is uncertain. Retire the token as in Clear instead
                // of freeing a code root the host may still call through.
                if(jobs.TryGetValue(token,out var ticket)&&active.Remove(ticket)){
                    ticket.Cancel();
                    Interlocked.Decrement(ref submitted);
                    if(photo.Known)Interlocked.Decrement(ref photoSubmitted);
                }
                return Reject(Status.Failed,null);
            }
        }
    }
    internal bool Bind(SceneBatch batch,RenderCommandCallback* command,LayerVisibility.Presentation? receipt=null,
        long frameId=0,nint expectedColor=0,SceneSurface photo=default){
        lock(active){
            if(disposed)return Reject(Status.Closed,batch);
            if(Duplicate(batch,frameId))return Reject(Status.Duplicate,batch);
            if(command==null)return Reject(Status.Allocation,batch);
            if(photo!=default&&(!photo.Known||frameId<=0||photo.Color!=expectedColor||
               photo.Width!=batch.Width||photo.Height!=batch.Height))return Reject(Status.Target,batch);
            if(!HasRoom())return Reject(Status.Backlog,batch);
            var ticket=new Ticket(this,batch,receipt,frameId,expectedColor,photo);
            var token=ticket.Token;
            ticket.Root=GCHandle.Alloc(ticket);
            if(!jobs.TryAdd(token,ticket)){
                ticket.Root.Free();return Reject(Status.Failed,batch);
            }
            active.Add(ticket);
            batch.QueuedAt=ticket.Recorded;
            *command=default;
            command->Type=RenderCommandType.Callback;
            command->Function=&Render;
            command->Argument=(void*)token;
            // Preserve the bound UI color target. ExecuteCommandList restores
            // all state; requesting a device reset here would unbind the view.
            command->Flags=0;
            if(frameId>0)latestFrame=frameId;
            state=Status.Queued;
            Interlocked.Increment(ref submitted);
            if(photo.Known)Interlocked.Increment(ref photoSubmitted);
            return true;
        }
    }
    [UnmanagedCallersOnly]
    private static void Render(void* argument){
        try{Finish((nint)argument);}
        catch(Exception){ /* Never unwind through the game's render queue. */ }
    }
    private static void Finish(nint token){
        long callback=Stopwatch.GetTimestamp();
        if(!jobs.TryRemove(token,out var ticket)){Cancelled.Return(token);return;}
        try{
            var queue=ticket.Owner;
            lock(queue.active){
                if(!queue.active.Remove(ticket)||ticket.Batch is not {} batch)return;
                Interlocked.Increment(ref queue.callbacks);
                if(ticket.Sequence<=queue.processed){
                    queue.Supersede(ticket);
                    ticket.Receipt=null;ticket.Batch=null;batch.Dispose();return;
                }
                queue.processed=ticket.Sequence;
                queue.DiscardReady(true);
                ticket.Marker=callback;
                ticket.MarkerThread=Environment.CurrentManagedThreadId;
                if(ticket.Photo.Known&&!ticket.Expired&&!queue.disposed){
                    // Depth is transient. Consume it now, release the command
                    // list, and keep only the private color view until Present.
                    // Neither this step nor recording ahead can hide gear.
                    Interlocked.Increment(ref queue.photoMarkers);
                    SceneResult prepared;
                    try{prepared=batch.PreparePhoto();}
                    catch(Exception){prepared=SceneResult.Error;}
                    if(prepared==SceneResult.Prepared&&ticket.Expired)prepared=SceneResult.Cancelled;
                    if(prepared!=SceneResult.Prepared){
                        queue.Execute(ticket,batch,0,prepared);
                        return;
                    }
                    ticket.PreparedAt=Stopwatch.GetTimestamp();
                    Interlocked.Increment(ref queue.photoPrepared);
                    queue.ready=ticket;
                    Volatile.Write(ref queue.lastPhotoChain,(long)ticket.Photo.Chain);
                    return;
                }
                queue.Execute(ticket,batch,0);
            }
        }finally{ticket.Root.Free();}
    }
    // Caller holds active. A marked ticket no longer has a callback root.
    private void DiscardReady(bool staleFrame){
        if(ready is not {} ticket)return;
        ready=null;
        if(staleFrame){
            if(ticket.Expired)Failure(ticket,SceneResult.Cancelled,true);
            else Supersede(ticket);
            InvalidateDisplay();last=SceneResult.Cancelled;
        }
        ticket.Receipt=null;ticket.Batch?.Dispose();ticket.Batch=null;
    }
    // Only called from the game's matching SwapChain.Present boundary.
    // Does not acquire the framework gate, inspect actors, or touch ImGui.
    internal void PresentPhoto(nint liveChain){
        if(liveChain==0||Volatile.Read(ref lastPhotoChain)!=(long)liveChain)return;
        lock(active){
            if(disposed||ready is not {} ticket||ticket.Photo.Chain!=liveChain||ticket.Batch is not {} batch)return;
            ready=null;
            Interlocked.Increment(ref photoAttempts);
            Execute(ticket,batch,liveChain);
        }
    }
    private void Execute(Ticket ticket,SceneBatch batch,nint liveChain,SceneResult? rejected=null){
        bool photo=ticket.Photo.Known;
        long presentAt=liveChain==0?0:Stopwatch.GetTimestamp();
        ticket.Batch=null;
        var result=SceneResult.Error;
        try{
            if(rejected.HasValue)result=rejected.Value;
            else if(disposed||ticket.Expired||photo&&liveChain==0)result=SceneResult.Cancelled;
            else result=photo?ticket.Photo.Composite(batch,liveChain):batch.PresentBound(ticket.ExpectedColor);
        }catch(Exception){result=SceneResult.Error;}
        finally{
            long completed=Stopwatch.GetTimestamp();
            execution=new(ticket.Frame,ticket.Recorded,ticket.Marker,completed,Environment.CurrentManagedThreadId,
                result,ticket.ExpectedColor,batch.OutputColor,batch.Width,batch.Height,batch.OutputWidth,batch.OutputHeight,
                batch.OutputFormat,photo,presentAt,ticket.MarkerThread,ticket.PreparedAt);
            if(result==SceneResult.Presented){
                if(awaitingRecovery){
                    awaitingRecovery=false;
                    recoveryFrame=ticket.Frame;
                    recovered++;
                }
                queueTicks[delayCursor]=ticket.Marker-ticket.Recorded;
                delayCursor=(delayCursor+1)%queueTicks.Length;
                delayCount=Math.Min(queueTicks.Length,delayCount+1);
                Volatile.Write(ref shown,ticket.Receipt);
                Volatile.Write(ref lastDraw,completed);
                Volatile.Write(ref lastPresentedFrame,ticket.Frame);
                Interlocked.Increment(ref presented);
                if(photo){Interlocked.Increment(ref photoPresented);Volatile.Write(ref photoFailures,0);}
            }else{
                Failure(ticket,result,result==SceneResult.Cancelled&&ticket.Expired);
                InvalidateDisplay();
                if(photo)Interlocked.Increment(ref photoFailures);
            }
            last=result;
            ticket.Receipt=null;batch.Dispose();
        }
    }
    internal void Clear(){
        lock(active){
            cleared+=active.Count+(ready!=null?1:0);
            awaitingRecovery=false;
            DiscardReady(false);
            Volatile.Write(ref lastPhotoChain,0);Volatile.Write(ref photoFailures,0);
            foreach(var ticket in active)ticket.Cancel();
            active.Clear();
            InvalidateDisplay();execution=default;Volatile.Write(ref lastPresentedFrame,0);
            delayCursor=delayCount=0;
            last=SceneResult.Waiting;
            state=disposed?Status.Closed:Status.Idle;
        }
    }
    public void Dispose(){
        lock(active){disposed=true;Clear();}
    }
}
