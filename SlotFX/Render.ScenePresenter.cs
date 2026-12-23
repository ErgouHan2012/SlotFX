using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace SlotFX.Render;

internal enum SceneResult { Waiting, Presented, Cancelled, NoTarget, SizeChanged, Format, Error, WrongTarget, Alias, DeviceLost, WrongDevice, Prepared }

// A receiver may retain only the two private SRVs. No host depth or swap-chain
// resource ever crosses this boundary. Reusing either target revokes the pair.
internal interface IDepthReceiver
{
    void Published(nint surface,nint layer,bool reverse);
    void Revoked();
}

// The game render callback sees only an immutable GPU command list and its
// result view. No actor, ImGui, IPC, plugin state or mutable pose references.
internal sealed unsafe class SceneBatch(ScenePresenter owner,ID3D11CommandList* commands,
    ID3D11ShaderResourceView* result,uint width,uint height,ID3D11ShaderResourceView* surface=null,bool reverse=false):IDisposable
{
    internal readonly uint Width=width,Height=height;
    // One queue admission for the lifetime of a batch. Retain only the
    // timestamp after release. Direct Studio draws have no queue deadline.
    internal long QueuedAt {get;set;}
    internal static bool PastDeadline(long stamp)=>Stopwatch.GetElapsedTime(stamp).TotalSeconds>=.25;
    internal bool Expired=>QueuedAt!=0&&PastDeadline(QueuedAt);
    internal uint OutputWidth,OutputHeight;
    internal int OutputFormat;
    // Identity only. Never dereference this value after the callback or keep
    // any reference to a swap-chain resource across frames.
    internal nint OutputColor;
    internal ID3D11CommandList* Commands=commands;
    internal ID3D11ShaderResourceView* Result=result;
    private ID3D11ShaderResourceView* surfaceView=surface;
    // Borrow only at the presentation boundary after PreparePhoto succeeds.
    // No borrowed game depth or writable game target is exposed here.
    internal ID3D11ShaderResourceView* Surface=>Commands==null?surfaceView:null;
    internal readonly bool Reverse=reverse;
    internal IDepthReceiver? Receiver{get;set;}
    internal IDepthReceiver? Publish(){
        if(Receiver==null||surfaceView==null||Result==null)return null;
        try{Receiver.Published((nint)surfaceView,(nint)Result,Reverse);return Receiver;}
        catch(Exception){return null;} // Optional depth must never invalidate a completed colour pass.
    }
    // Run the depth-dependent pass at the render marker. No screen target
    // is inspected and no display receipt is issued until the later blend.
    internal SceneResult PreparePhoto()=>owner.PreparePhoto(this);
    internal SceneResult Present()=>PresentBound(0);
    // A queued identity can be compared to a live view, never dereferenced.
    internal SceneResult PresentBound(nint expectedColor)=>owner.Finish(this,ScenePresenter.Route.Bound,expectedColor);
    // Render thread only. The caller must hold a live ID3D11Texture2D for
    // the duration of this call, obtained at the current presentation point.
    internal SceneResult PresentTo(nint colorTexture,DXGI_FORMAT verifiedViewFormat=DXGI_FORMAT_UNKNOWN)=>
        owner.Finish(this,ScenePresenter.Route.Explicit,colorTexture,verifiedViewFormat);
    public void Dispose()=>owner.Finish(this,ScenePresenter.Route.Discard,0);
    internal void ReleaseCommands(){
        if(Commands!=null){Commands->Release();Commands=null;}
    }
    internal void Release(){
        ReleaseCommands();
        if(Result!=null){Result->Release();Result=null;}
        if(surfaceView!=null){surfaceView->Release();surfaceView=null;}
    }
}

// This lock is independent of the UI/framework gate. The render thread must
// never block waiting for the game to finish preparing another character.
internal sealed unsafe class ScenePresenter:IDisposable
{
    internal enum Route { Discard, Bound, Explicit }
    private static readonly Guid TextureId=typeof(ID3D11Texture2D).GUID;
    private static readonly Guid UnknownId=typeof(IUnknown).GUID;
    private readonly Pipeline pipe;
    private ID3D11DeviceContext* overlay;
    private readonly HashSet<SceneBatch> pending=[];
    private SceneBatch? prepared;
    private IDepthReceiver? lastSurface;
    private void RevokeSurface(){
        var target=lastSurface;
        lastSurface=null;
        try{target?.Revoked();}catch(Exception){}
    }
    private bool closed;
    internal ScenePresenter(Pipeline pipeline){
        pipe=pipeline;
        CreateOverlay();
    }
    private void CreateOverlay(){
        ID3D11DeviceContext* context=null;
        Owned.Check(pipe.Device->CreateDeferredContext(0,&context));
        if(context==null)throw new InvalidOperationException("创建合成上下文失败");
        overlay=context;
    }
    private void ReleaseOverlay(){
        if(overlay!=null){overlay->Release();overlay=null;}
    }
    internal SceneBatch Retain(ID3D11CommandList* commands,ID3D11ShaderResourceView* result,uint width,uint height,
        ID3D11ShaderResourceView* surface=null,bool reverse=false){
        lock(pending){
            ObjectDisposedException.ThrowIf(closed,this);
            if(commands==null||result==null)throw new InvalidOperationException("合成指令或纹理不可用");
            var batch=new SceneBatch(this,commands,result,width,height,surface,reverse);
            pending.Add(batch);
            commands->AddRef();result->AddRef();
            if(surface!=null)surface->AddRef();
            return batch;
        }
    }
    // Renderer reuses a single writable result. Recording another batch is
    // harmless, but executing any model pass supersedes the prepared image.
    // All writes, invalidation and final blending share the same lock.
    private bool ExecuteModels(ID3D11CommandList* commands,SceneBatch? frame=null){
        RevokeSurface();
        if(prepared is {} previous){
            prepared=null;
            pending.Remove(previous);
            previous.Release();
        }
        // Acquiring the presenter lock or revoking a previous pair can stall.
        if(frame is {Expired:true})return false;
        pipe.Main->ExecuteCommandList(commands,true);
        return true;
    }
    internal void DrawImmediate(ID3D11CommandList* commands){
        lock(pending){
            ObjectDisposedException.ThrowIf(closed,this);
            ExecuteModels(commands);
        }
    }
    internal SceneResult PreparePhoto(SceneBatch batch){
        lock(pending){
            if(closed||!pending.Contains(batch))return SceneResult.Cancelled;
            if(ReferenceEquals(prepared,batch))return SceneResult.Prepared;
            try{
                if(batch.Commands==null||batch.Result==null)return SceneResult.Cancelled;
                if(!ExecuteModels(batch.Commands,batch))return SceneResult.Cancelled;
                if(pipe.Device->GetDeviceRemovedReason().Value<0)return SceneResult.DeviceLost;
                prepared=batch;
                return SceneResult.Prepared;
            }catch(Exception){return SceneResult.Error;}
            finally{
                // Release the command list and its host depth/environment
                // references before the marker returns, even on failure.
                batch.ReleaseCommands();
                if(!ReferenceEquals(prepared,batch)){
                    pending.Remove(batch);
                    batch.Release();
                }
            }
        }
    }
    internal SceneResult Finish(SceneBatch batch,Route route,nint color,DXGI_FORMAT verifiedViewFormat=DXGI_FORMAT_UNKNOWN){
        lock(pending){
            if(!pending.Remove(batch))return SceneResult.Cancelled;
            bool ready=ReferenceEquals(prepared,batch);
            if(ready)prepared=null;
            try{
                if(closed||route==Route.Discard||batch.Result==null||(!ready&&batch.Commands==null))
                    return SceneResult.Cancelled;
                var result=route==Route.Explicit?ExplicitTarget(batch,color,verifiedViewFormat):BoundTarget(batch,color);
                if(result==SceneResult.Presented)lastSurface=batch.Publish();
                return result;
            }
            finally{batch.Release();}
        }
    }
    private SceneResult BoundTarget(SceneBatch frame,nint expectedColor){
        // Query the current color view only at execution time. An earlier
        // view may be obsolete after a resize or a change of internal scale.
        ID3D11RenderTargetView* target=null;
        pipe.Main->OMGetRenderTargets(1,&target,null);
        if(target==null)return SceneResult.NoTarget;
        try{
            D3D11_RENDER_TARGET_VIEW_DESC view;target->GetDesc(&view);
            frame.OutputFormat=(int)view.Format;
            if(view.ViewDimension!=D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D||view.Texture2D.MipSlice!=0)return SceneResult.Format;
            ID3D11Resource* resource=null;
            target->GetResource(&resource);
            if(resource==null)return SceneResult.NoTarget;
            frame.OutputColor=(nint)resource;
            D3D11_TEXTURE2D_DESC desc;
            try{((ID3D11Texture2D*)resource)->GetDesc(&desc);}
            finally{resource->Release();}
            frame.OutputWidth=desc.Width;frame.OutputHeight=desc.Height;
            if(desc.Width!=frame.Width||desc.Height!=frame.Height||desc.ArraySize!=1)return SceneResult.SizeChanged;
            // A different pass may have identical size and format. The
            // submitted identity is not guaranteed to be alive at this point.
            if(expectedColor!=0&&frame.OutputColor!=expectedColor)return SceneResult.WrongTarget;
            // Preserve the legacy 10-bit UI path. Standalone presentation
            // below requires an unambiguous SDR surface.
            if(!Sdr(view.Format)&&view.Format!=DXGI_FORMAT_R10G10B10A2_UNORM)return SceneResult.Format;
            return Composite(frame,target,view.Format);
        }finally{target->Release();}
    }

    private static bool Srgb(DXGI_FORMAT format)=>format is DXGI_FORMAT_R8G8B8A8_UNORM_SRGB
        or DXGI_FORMAT_B8G8R8A8_UNORM_SRGB or DXGI_FORMAT_B8G8R8X8_UNORM_SRGB;
    private static bool Sdr(DXGI_FORMAT format)=>Srgb(format)||format is DXGI_FORMAT_R8G8B8A8_UNORM
        or DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT_B8G8R8X8_UNORM;
    // Only accept a typed format verified by the caller against the current
    // swap chain. An 8-bit view must not reinterpret HDR or reorder channels.
    private static bool CompatibleView(DXGI_FORMAT texture,DXGI_FORMAT view)=>texture switch{
        DXGI_FORMAT_R8G8B8A8_TYPELESS=>view is DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT_R8G8B8A8_UNORM_SRGB,
        DXGI_FORMAT_B8G8R8A8_TYPELESS=>view is DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT_B8G8R8A8_UNORM_SRGB,
        DXGI_FORMAT_B8G8R8X8_TYPELESS=>view is DXGI_FORMAT_B8G8R8X8_UNORM or DXGI_FORMAT_B8G8R8X8_UNORM_SRGB,
        _=>texture==view&&Sdr(view)
    };

    private bool SameDevice(ID3D11Texture2D* texture){
        ID3D11Device* device=null;
        texture->GetDevice(&device);
        if(device==null)return false;
        IUnknown* a=null;IUnknown* b=null;
        try{
            if(device==pipe.Device)return true;
            var iid=UnknownId;
            return device->QueryInterface(&iid,(void**)&a).Value>=0&&a!=null&&
                pipe.Device->QueryInterface(&iid,(void**)&b).Value>=0&&a==b;
        }finally{
            if(a!=null)a->Release();
            if(b!=null)b->Release();
            device->Release();
        }
    }
    private SceneResult ExplicitTarget(SceneBatch frame,nint color,DXGI_FORMAT verifiedViewFormat){
        if(color==0)return SceneResult.NoTarget;
        ID3D11Texture2D* texture=null;
        ID3D11RenderTargetView* current=null;
        ID3D11RenderTargetView* temporary=null;
        try{
            var iid=TextureId;
            if(((IUnknown*)color)->QueryInterface(&iid,(void**)&texture).Value<0||texture==null)return SceneResult.Format;
            frame.OutputColor=(nint)texture;
            D3D11_TEXTURE2D_DESC desc;texture->GetDesc(&desc);
            frame.OutputWidth=desc.Width;frame.OutputHeight=desc.Height;frame.OutputFormat=(int)desc.Format;
            if(!SameDevice(texture))return SceneResult.WrongDevice;
            if(desc.Width!=frame.Width||desc.Height!=frame.Height)return SceneResult.SizeChanged;
            if(desc.ArraySize!=1||desc.SampleDesc.Count!=1||
               (desc.BindFlags&(uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET)==0)return SceneResult.Format;
            if(verifiedViewFormat!=DXGI_FORMAT_UNKNOWN&&!CompatibleView(desc.Format,verifiedViewFormat))return SceneResult.Format;

            // The game may already have unbound its final surface. Preserve an
            // existing typed (including sRGB) view if it actually targets it.
            pipe.Main->OMGetRenderTargets(1,&current,null);
            if(current!=null){
                ID3D11Resource* resource=null;
                current->GetResource(&resource);
                bool same=resource==(ID3D11Resource*)texture;
                if(resource!=null)resource->Release();
                if(same){
                    D3D11_RENDER_TARGET_VIEW_DESC view;current->GetDesc(&view);
                    frame.OutputFormat=(int)view.Format;
                    if(view.ViewDimension!=D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D||
                       view.Texture2D.MipSlice!=0||!Sdr(view.Format))return SceneResult.Format;
                    return Composite(frame,current,view.Format);
                }
            }
            // A typeless back buffer without a live typed view requires the
            // matching swap-chain description from this very callback.
            DXGI_FORMAT format=verifiedViewFormat==DXGI_FORMAT_UNKNOWN?desc.Format:verifiedViewFormat;
            if(!Sdr(format))return SceneResult.Format;
            D3D11_RENDER_TARGET_VIEW_DESC typed=new(){
                ViewDimension=D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D,Format=format
            };
            var hr=pipe.Device->CreateRenderTargetView((ID3D11Resource*)texture,&typed,&temporary);
            if(hr.Value<0||temporary==null)return SceneResult.Error;
            frame.OutputFormat=(int)format;
            return Composite(frame,temporary,format);
        }finally{
            if(temporary!=null)temporary->Release();
            if(current!=null)current->Release();
            if(texture!=null)texture->Release();
        }
    }
    private SceneResult Composite(SceneBatch frame,ID3D11RenderTargetView* target,DXGI_FORMAT format){
        ID3D11Resource* source=null;
        frame.Result->GetResource(&source);
        if(source==null)return SceneResult.NoTarget;
        bool alias=(nint)source==frame.OutputColor;
        source->Release();
        return alias?SceneResult.Alias:Execute(frame,target,Srgb(format));
    }

    private SceneResult Execute(SceneBatch frame,ID3D11RenderTargetView* target,bool srgb){
        if(overlay==null)CreateOverlay();
        ID3D11CommandList* composite=null;
        bool recorded=false;
        try{
            var image=frame.Result;
            D3D11_VIEWPORT vp=new(){Width=frame.Width,Height=frame.Height,MaxDepth=1};
            overlay->RSSetViewports(1,&vp);
            overlay->RSSetState(pipe.FillBoth);
            overlay->OMSetRenderTargets(1,&target,null);
            overlay->OMSetBlendState(pipe.OverScene,null,uint.MaxValue);
            overlay->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            overlay->VSSetShader(pipe.BlitVs,null,0);
            overlay->PSSetShader(srgb?pipe.PresentSrgbPs:pipe.PresentPs,null,0);
            overlay->PSSetShaderResources(0,1,&image);
            overlay->Draw(3,0);
            Owned.Check(overlay->FinishCommandList(false,&composite));
            if(composite==null)return SceneResult.Error;
            recorded=true;
            // A prepared photo already consumed the model list at the render
            // marker, before the host could recycle its depth buffer. Restore
            // immediate-context state at both stages without waiting on GPU.
            if(frame.Commands!=null&&!ExecuteModels(frame.Commands,frame))return SceneResult.Cancelled;
            // Last reversible boundary for both routes, after target checks,
            // deferred recording and any private model pass.
            if(frame.Expired)return SceneResult.Cancelled;
            pipe.Main->ExecuteCommandList(composite,true);
            // Execution on the immediate context is all this can confirm.
            // GPU completion, a visible pixel and a screenshot are separate.
            return pipe.Device->GetDeviceRemovedReason().Value<0?SceneResult.DeviceLost:SceneResult.Presented;
        }finally{
            if(composite!=null)composite->Release();
            // A failed deferred recording can still own the target view and
            // the partial commands. Drop both before a resize or retry.
            if(!recorded)ReleaseOverlay();
        }
    }
    public void Dispose(){
        lock(pending){
            if(closed)return;
            closed=true;
            RevokeSurface();
            prepared=null;
            foreach(var frame in pending)frame.Release();
            pending.Clear();
            ReleaseOverlay();
        }
    }
}
