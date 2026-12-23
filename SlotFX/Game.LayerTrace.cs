using SlotFX.Render;

namespace SlotFX.Game;

// Only the framework and UiBuilder access the history, under the plugin gate.
// Render callbacks publish an immutable Execution through SceneQueue. Join by
// frame number, because the game may be several frames ahead of the GPU.
internal sealed class LayerTrace
{
    internal enum Stage { Idle,Empty,Waiting,Disabled,Device,Changed,Target,Camera,Pose,Busy,Record,Submit,Queued,Overlay,Failed }
    private struct Row
    {
        internal long Id,Start,AtUi,RecordStart,Queued;
        internal bool Hidden,Resampled,HasCamera,Redirected;
        internal int Playing,Meshes,Thread;
        internal RecordPoint AtRecord;
        internal LayerRoute Route;
        internal string? Fallback;
        internal PlaybackScene Mode;
        internal Stage State;
        internal string? Depth;
        internal uint Width,Height;
        internal SceneQueue.Execution Execution;
    }
    private readonly Row[] recent=new Row[64];
    private Row lastVisible,lastPhoto,lastHidden,failure,lastFallback;
    private long current,hiddenStart;
    private SceneQueue.PhotoProgress firstProgress,interval;
    private int intervalOverlays;
    private int rawPre,rawHidden,rawTwo,rawHud,rawPresent,overlayCount,resizes;
    internal void Pre(bool hidden){
        Interlocked.Increment(ref rawPre);
        if(hidden)Interlocked.Increment(ref rawHidden);
    }
    internal void Draw2D()=>Interlocked.Increment(ref rawTwo);
    internal void Hud()=>Interlocked.Increment(ref rawHud);
    internal void Present()=>Interlocked.Increment(ref rawPresent);
    internal void Resize()=>Interlocked.Increment(ref resizes);
    private ref Row Now=>ref recent[(int)(current&63)];
    internal void Begin(long id,PlaybackScene mode,bool hidden,LayerRoute route,int count,int meshes,bool enabled,string? fallback,
        SceneQueue.PhotoProgress progress=default){
        if(current!=0&&Now.Hidden&&Now.State!=Stage.Disabled)interval=progress.Since(firstProgress);
        if(hidden&&enabled&&(current==0||!Now.Hidden||Now.State==Stage.Disabled||Now.Mode!=mode)){
            hiddenStart=id;firstProgress=progress;interval=default;intervalOverlays=0;
        }
        current=id;
        Now=new(){Id=id,Start=Stopwatch.GetTimestamp(),Mode=mode,Playing=count,Meshes=meshes,Hidden=hidden,
            Route=route,Fallback=fallback,State=!enabled?Stage.Disabled:meshes==0?Stage.Empty:Stage.Waiting};
        if(hidden&&enabled)lastHidden=Now;
        if(fallback!=null)lastFallback=Now;
    }
    internal void Step(Stage state){
        Now.State=state;
        if(Now.Hidden)lastHidden=Now;
    }
    internal void StartRecord(RecordPoint source){
        Now.RecordStart=Stopwatch.GetTimestamp();
        Now.AtRecord=source;
        Now.Thread=Environment.CurrentManagedThreadId;
    }
    internal void Geometry(int meshes,bool sampled){Now.Meshes=meshes;Now.Resampled=sampled;}
    internal void Camera(uint w,uint h,string depth,bool redirected=false){
        Now.HasCamera=true;Now.Width=w;Now.Height=h;Now.Depth=depth;Now.Redirected=redirected;
    }
    internal void Enqueued(){Now.Queued=Stopwatch.GetTimestamp();Step(Stage.Queued);}
    internal void Overlay(){overlayCount++;intervalOverlays++;Step(Stage.Overlay);}
    internal void Ui(){
        if(current==0)return;
        Now.AtUi=Stopwatch.GetTimestamp();
        if(Now.Hidden)lastHidden=Now;
    }
    internal void Collect(in SceneQueue.Execution execution){
        if(execution.Frame<=0)return;
        ref var row=ref recent[(int)(execution.Frame&63)];
        if(row.Id!=execution.Frame||row.Execution.Frame!=0)return;
        row.Execution=execution;
        if(execution.Hidden)lastPhoto=row;
        else lastVisible=row;
        if(execution.Result!=SceneResult.Presented)failure=row;
    }
    // User-facing summary for the most recent hidden interval only. A valid
    // queue result says nothing about how a third-party filter saved its file.
    internal bool HasHidden=>lastHidden.Id!=0;
    internal string HiddenSummary(bool english){
        if(!HasHidden)return "";
        var row=lastHidden;
        if(row.Meshes==0)return english?"Last hidden HUD · No models":"上次隐藏界面 · 没有活动模型";
        if(row.Route==LayerRoute.Overlay){
            if(row.State!=Stage.Overlay)return english?"Last hidden HUD · No overlay confirmed":"上次隐藏界面 · 未确认兼容显示";
            return english?"Last hidden HUD · Overlay only":"上次隐藏界面 · 兼容显示，截图可能漏图";
        }
        bool recent=lastPhoto.Id>=hiddenStart&&lastPhoto.Id<=row.Id&&row.Id-lastPhoto.Id<=3;
        if(recent&&lastPhoto.Execution.Result==SceneResult.Presented&&row.State is Stage.Waiting or Stage.Queued)
            return english?"Last hidden HUD · Submitted to display":"上次隐藏界面 · 已合成到主画面";
        if(row.State==Stage.Target||recent&&lastPhoto.Execution.Result is SceneResult.NoTarget or SceneResult.WrongTarget)
            return english?"Last hidden HUD · Target unavailable":"上次隐藏界面 · 画面目标不可用";
        if(row.State==Stage.Camera)return english?"Last hidden HUD · Camera unavailable":"上次隐藏界面 · 相机不可用";
        if(interval.ExpiredAtScreen>0)return english?"Last hidden HUD · Display timeout":"上次隐藏界面 · 等待显示超时";
        if(interval.ExpiredInQueue>0)return english?"Last hidden HUD · Queue timeout":"上次隐藏界面 · 等待绘制超时";
        return english?"Last hidden HUD · Not confirmed":"上次隐藏界面 · 未确认合成，请复制诊断";
    }
    private static string Time(long start,long stamp)=>stamp==0?"-":
        ((stamp-start)*(1000.0/Stopwatch.Frequency)).ToString("0.00",System.Globalization.CultureInfo.InvariantCulture);
    private string Format(Row saved){
        // Include UiBuilder time if it arrived after execution was observed.
        var row=recent[(int)(saved.Id&63)];
        if(row.Id!=saved.Id)row=saved;
        var e=row.Execution;
        string source=row.AtRecord==RecordPoint.None?"-":row.AtRecord.ToString();
        string target=e.Color==0?"-":e.ExpectedColor==0?"unverified":e.ExpectedColor==e.Color?"matched":"different";
        string path=!row.Hidden?"HUD":row.Route.Photo()?"photo":row.Route==LayerRoute.Overlay?"compat":"hidden";
        var text=$"#{row.Id} {row.Mode}/{path} {source} {row.State} mods={row.Playing} meshes={row.Meshes} refresh={row.Resampled} camera={row.HasCamera} {row.Width}x{row.Height} {row.Depth??"depth=-"}";
        if(row.Redirected)text+=" redirected";
        if(e.Frame!=0)text+=$" {e.Result} color={target} {e.OutputWidth}x{e.OutputHeight} DXGI={e.OutputFormat}";
        if(row.Fallback!=null)text+=" fallback="+row.Fallback;
        text+=$" ms(record/submit/callback/prepared/present/done/ui)={Time(row.Start,row.RecordStart)}/{Time(row.Start,e.Recorded!=0?e.Recorded:row.Queued)}/{Time(row.Start,e.Callback)}/{Time(row.Start,e.PreparedAt)}/{Time(row.Start,e.PresentAt)}/{Time(row.Start,e.Completed)}/{Time(row.Start,row.AtUi)} threads={row.Thread}/{e.MarkerThread}/{e.ThreadId}";
        return text;
    }
    internal void Describe(List<string> rows,bool english,SceneQueue queue,string hooks,bool enabled){
        Collect(queue.LastExecution);
        rows.Add((english?"Render stages":"绘制层")+ $" · PreDraw={Volatile.Read(ref rawPre)} hidden={Volatile.Read(ref rawHidden)} Draw2D={Volatile.Read(ref rawTwo)} HUD={Volatile.Read(ref rawHud)} Present={Volatile.Read(ref rawPresent)} resize={Volatile.Read(ref resizes)}");
        rows.Add((english?"Hidden HUD":"隐藏界面")+$" · enabled={enabled} hooks={hooks} sent={queue.PhotoSubmitted} reached={queue.PhotoMarkers} prepared={queue.PhotoPrepared} attempted={queue.PhotoAttempts} drawn={queue.PhotoPresented} overlay={overlayCount}");
        if(HasHidden){
            var p=Now.Hidden&&Now.State!=Stage.Disabled?queue.Progress.Since(firstProgress):interval;
            rows.Add(HiddenSummary(english)+$" · #{hiddenStart}–{lastHidden.Id} {lastHidden.Mode} sent={p.Sent} reached={p.Marker} prepared={p.Prepared} attempted={p.Attempts} drawn={p.Displayed} overlay={intervalOverlays} expired(queue/display)={p.ExpiredInQueue}/{p.ExpiredAtScreen} replaced={p.Replaced}");
        }
        if(Now.Id>0)rows.Add((english?"Current ":"当前 ")+Format(Now));
        if(lastVisible.Id>0)rows.Add((english?"Before HUD ":"界面前 ")+Format(lastVisible));
        if(lastPhoto.Id>0)rows.Add((english?"Before Present ":"提交显示前 ")+Format(lastPhoto));
        if(lastHidden.Id>lastPhoto.Id&&lastHidden.Id!=current)rows.Add((english?"Last hidden ":"上次隐藏 ")+Format(lastHidden));
        if(lastFallback.Id>0&&lastFallback.Id!=current&&lastFallback.Id!=lastHidden.Id)rows.Add((english?"Last fallback ":"上次回退 ")+Format(lastFallback));
        if(failure.Id>0&&failure.Id!=lastPhoto.Id&&failure.Id!=lastVisible.Id)rows.Add((english?"Rejected ":"拒绝绘制 ")+Format(failure));
    }
}
