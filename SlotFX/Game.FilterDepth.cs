using System.Security.Cryptography;
using SlotFX.Render;
using TerraFX.Interop.DirectX;
using KernelChain=FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.SwapChain;

namespace SlotFX.Game;

[StructLayout(LayoutKind.Sequential)]
internal struct FilterDepthStatus
{
    public int Version, Registered, Code, HResult;
    public ulong Submitted, Applied, Restored, Skipped, LastSubmitted, LastApplied;
}

internal interface IFilterDepthApi : IDisposable
{
    bool Init();
    bool Submit(nint depth,nint layer,bool reverse,nint dxgi,ulong frame);
    void Clear();
    void Stop();
    FilterDepthStatus Status();
}

// No search of the game's directories or PATH. The only native library this
// loader accepts is the optional companion built and archived with this DLL.
internal sealed unsafe class NativeFilterDepth:IFilterDepthApi
{
    internal const string FileName="SlotFX.Depth.dll";
    internal const int ExpectedVersion=2;
    internal const string Digest="3F1AEF43CD02E46828E47B0F075D73B4667E31EC89832CA095894D4033BCF9A2";
    private nint module;
    private readonly delegate* unmanaged[Cdecl]<int> init;
    private readonly delegate* unmanaged[Cdecl]<nint,nint,int,nint,ulong,int> submit;
    private readonly delegate* unmanaged[Cdecl]<void> clear,stop;
    private readonly delegate* unmanaged[Cdecl]<FilterDepthStatus*,void> status;
    internal NativeFilterDepth(string folder){
        if(!OperatingSystem.IsWindows()||RuntimeInformation.ProcessArchitecture!=Architecture.X64||
           !Path.IsPathFullyQualified(folder)||sizeof(FilterDepthStatus)!=64)throw new PlatformNotSupportedException();
        string path=Path.Combine(folder,FileName);
        using var source=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(!Convert.ToHexString(SHA256.HashData(source)).Equals(Digest,StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected SlotFX depth companion");
        module=NativeLibrary.Load(path);
        try{
            nint Lookup(string symbol)=>NativeLibrary.GetExport(module,"slotfx_depth_"+symbol);
            init=(delegate* unmanaged[Cdecl]<int>)Lookup("init");
            submit=(delegate* unmanaged[Cdecl]<nint,nint,int,nint,ulong,int>)Lookup("submit");
            clear=(delegate* unmanaged[Cdecl]<void>)Lookup("clear");
            stop=(delegate* unmanaged[Cdecl]<void>)Lookup("stop");
            status=(delegate* unmanaged[Cdecl]<FilterDepthStatus*,void>)Lookup("status");
            // Check the loaded code as well as the file. Never start legacy
            // callbacks even if Windows returns a previously mapped module.
            if(Status().Version!=ExpectedVersion)throw new InvalidDataException("Unsupported SlotFX depth ABI");
        }catch{NativeLibrary.Free(module);module=0;throw;}
    }
    public bool Init()=>init()==1;
    public bool Submit(nint depth,nint layer,bool reverse,nint dxgi,ulong frame)=>submit(depth,layer,reverse?1:0,dxgi,frame)==1;
    public void Clear()=>clear();
    public void Stop()=>stop();
    public FilterDepthStatus Status(){FilterDepthStatus s=default;status(&s);return s;}
    public void Dispose(){
        var handle=Interlocked.Exchange(ref module,0);
        // The native module holds its own loader reference for as long as
        // ReShade can call it. There are no native-to-managed callbacks.
        if(handle!=0)NativeLibrary.Free(handle);
    }
}

// The render callback publishes a private surface pair only after the colour
// pass succeeds. Both paths use the same matching Kernel.Present scope. No
// framework/UI lock is acquired from the code below. No game COM object is held.
internal sealed unsafe class FilterDepth:IDisposable
{
    private sealed class Delivery(FilterDepth sink,SceneSurface target,long frame,int generation):IDepthReceiver
    {
        internal readonly SceneSurface Target=target;
        internal readonly long Frame=frame;
        internal readonly int Generation=generation;
        internal readonly long Stamp=Stopwatch.GetTimestamp();
        public void Published(nint surface,nint layer,bool reverse)=>sink.Publish(this,surface,layer,reverse);
        public void Revoked()=>sink.Revoke(this);
    }
    private readonly object sync=new();
    private readonly Func<string,IFilterDepthApi> open;
    private IFilterDepthApi? api;
    private bool enabled,registered,attempted,closed,scope,badSurface;
    private int generation,error;
    private Delivery? ready;
    private ID3D11ShaderResourceView* surface;
    private ID3D11ShaderResourceView* layer;
    private bool reverse;
    private long dropped,expired,retryAt;
    private int lastDrop;
    internal long Expired{get{lock(sync)return expired;}}
    private FilterDepthStatus last;
    internal FilterDepth(Func<string,IFilterDepthApi>? factory=null)=>open=factory??(path=>new NativeFilterDepth(path));
    // A host can appear after the first Present. Back off between discovery
    // attempts without rendering an unused depth pair on every frame. Never
    // retry a rejected registration, loader mismatch or fault automatically.
    private bool CanCapture=>enabled&&!closed&&api!=null&&error==0&&
        (!attempted||registered||(retryAt!=0&&Stopwatch.GetTimestamp()>=retryAt));
    internal bool Capture{get{lock(sync)return CanCapture;}}
    internal bool Pending{get{lock(sync)return ready!=null;}}
    internal void Configure(bool use,string folder){
        lock(sync){
            if(closed||enabled==use)return;
            if(!use){Stop();return;}
            enabled=true;error=lastDrop=0;attempted=false;retryAt=0;last=default;badSurface=false;
            try{api??=open(folder);}
            catch(FileNotFoundException){error=30;}
            catch(InvalidDataException){error=31;}
            catch(Exception){error=32;}
        }
    }
    internal void Attach(SceneBatch batch,SceneSurface target,long id,bool unavailable=false){
        lock(sync){
            badSurface=unavailable;
            if(!CanCapture||unavailable||!target.Known||id<=0)return;
            batch.Receiver=new Delivery(this,target,id,generation);
        }
    }
    private void Publish(Delivery delivery,nint depth,nint image,bool reverseZ){
        lock(sync){
            if(!CanCapture||delivery.Generation!=generation||depth==0||image==0)return;
            Release();
            surface=(ID3D11ShaderResourceView*)depth;surface->AddRef();
            layer=(ID3D11ShaderResourceView*)image;layer->AddRef();
            reverse=reverseZ;
            ready=delivery;
        }
    }
    private void Revoke(Delivery delivery){
        lock(sync){if(ReferenceEquals(ready,delivery))Release();}
    }
    private void Release(){
        ready=null;
        if(surface!=null){surface->Release();surface=null;}
        if(layer!=null){layer->Release();layer=null;}
    }
    internal void Cancel(){
        lock(sync){generation++;Release();}
    }
    private bool RejectExpired(Delivery delivery){
        if(Stopwatch.GetElapsedTime(delivery.Stamp).TotalSeconds<.25)return false;
        expired++;dropped++;lastDrop=34;
        return true;
    }
    // live is the argument supplied by the running host, never the stored
    // pointer. Comparing the identity before reading protects unrelated chains.
    internal void BeginPresent(nint live,long presented){
        lock(sync){
            if(closed||!enabled||scope||api==null||ready is not {} d||live==0||d.Target.Chain!=live)return;
            try{
                if(RejectExpired(d))return;
                if(!SceneSurface.Available||d.Generation!=generation||d.Frame!=presented||SceneSurface.Inspect((KernelChain*)live)!=d.Target){
                    dropped++;lastDrop=13;return;
                }
                lastDrop=0;
                if(!registered){
                    if(!CanCapture)return;
                    attempted=true;retryAt=0;
                    registered=api.Init();
                    last=api.Status();
                    if(!registered&&last.Code is 10 or 21 or 22 or 23)
                        retryAt=Stopwatch.GetTimestamp()+5L*Stopwatch.Frequency;
                    // First-time host discovery and registration may stall.
                    // Retain the registration, never submit its now-stale views.
                    if(registered&&RejectExpired(d))return;
                }
                if(!registered)return;
                scope=true;
                if(!api.Submit((nint)surface,(nint)layer,reverse,d.Target.Dxgi,(ulong)d.Frame))dropped++;
            }catch(Exception){error=33;registered=false;}
            finally{Release();}
        }
    }
    internal void EndPresent(){
        lock(sync){
            if(!scope)return;
            try{
                api!.Clear();
                last=api.Status();
                if(last.Registered==0){registered=false;attempted=false;}
            }catch(Exception){error=33;registered=false;}
            finally{
                scope=false;
                if(closed){api?.Dispose();api=null;}
            }
        }
    }
    internal void Stop(){
        lock(sync){
            Cancel();
            bool active=enabled;
            enabled=registered=attempted=false;retryAt=0;
            if(active&&api!=null){
                try{api.Stop();}catch(Exception){error=33;}
            }
        }
    }
    internal string Describe(bool english){
        lock(sync){
            string T(string zh,string en)=>english?en:zh;
            if(!enabled)return T("等待当前画面的模型。","Waiting for a model in this scene.");
            int code=error!=0?error:badSurface?17:lastDrop!=0?lastDrop:last.Code;
            return code switch{
                3 or 4=>T("景深已收到模型深度。","Model depth reached the DOF pass."),
                10=>T("等待兼容的滤镜加载，将自动重试。","Waiting for a compatible filter. Retrying automatically."),
                11=>T("滤镜未接受景深组件。","The filter declined registration."),
                12 or 13=>T("等待当前画面与交换链匹配。","Waiting for a matching frame and swap chain."),
                14=>T("等待启用支持的景深，如 ADOF。","Enable a supported DOF effect such as ADOF."),
                15=>T("滤镜没有可用的场景深度。","No scene depth is available to the filter."),
                16=>T("当前深度格式或景深设置不兼容。","Unsupported depth format or DOF configuration."),
                17=>T("模型深度资源不可用，保留原画面。","Model depth unavailable. Original image retained."),
                18 or 33=>T("景深连接异常，请复制诊断。","DOF connection failed. Copy diagnostics."),
                19=>T("本帧未收到滤镜回调。","No filter callback for this frame."),
                20 or 21=>T("滤镜忙或正在重载。","Filter busy or reloading."),
                22=>T("滤镜缺少扩展接口，将自动重试。","Missing add-on interfaces. Retrying automatically."),
                23=>T("检测到多个滤镜宿主，等待唯一连接。","Multiple filter hosts. Waiting for a single provider."),
                30=>T("缺少 SlotFX.Depth.dll，请完整解压测试包。","Missing SlotFX.Depth.dll. Extract the full ZIP."),
                31 or 32=>T("景深组件版本不匹配或无法加载。","Depth companion mismatch or load failure."),
                34=>T("本帧深度已过期，等待下一帧。","Depth expired. Waiting for the next frame."),
                _=>T("等待绘制模型和景深。","Waiting for a model and DOF.")
            };
        }
    }
    internal string Diagnostic(bool english){
        lock(sync)return $"{Describe(english)} bridge={last.Version}/{last.Registered} code={last.Code} error={error} hr={last.HResult:X8} surface={!badSurface} sent={last.Submitted} applied={last.Applied} restored={last.Restored} skipped={last.Skipped} invalid={dropped} expired={expired} lastDrop={lastDrop} last=#{last.LastSubmitted}/#{last.LastApplied}";
    }
    public void Dispose(){
        lock(sync){
            if(closed)return;
            closed=true;Stop();
            if(!scope){api?.Dispose();api=null;}
        }
    }
}
