using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using SlotFX.Game;
using SlotFX.Core;
using SlotFX.Render;
using SlotFX.Wardrobe;

namespace SlotFX;

public sealed partial class Plugin
{
    private volatile bool resetDevice;
    private bool graphicsFailed,depthAvailable;
    private string graphics="等待模型";
    private Renderer? renderer;
    private Textures? images;
    private nint device,sourceDevice;
    private double nextPrune;
    private readonly SceneQueue sceneQueue=new();
    private readonly FilterDepth filterDepth=new();
    private readonly FrameStageHooks frameHooks;
    private readonly LayerTrace layerTrace=new();
    private readonly EquippedRoots equippedRoots;
    // No game callbacks enter the framework gate while holding this lock.
    // A resize invalidates a recording even when its dimensions are unchanged.
    private readonly object publication=new();
    private int generation,drawPending;
    private bool listening,listenerFailed,recordedFrame,activeScene;
    private int uiPasses,foreignPasses;
    private long drawFrame,overlayFrame;
    private Vector3? sceneLight;
    private volatile bool hiddenMode;
    private volatile LayerRoute drawRoute;
    private bool photoMode=>drawRoute.Photo();
    private readonly LayerWatch layerWatch=new();
    private bool lastPhotoOption;
    private bool verifiedLocalPose;
    private readonly record struct PhotoCamera(long Frame,Matrix4x4 Value);
    private PhotoCamera compatibilityCamera;
    private LayerVisibility.Presentation? ShownOutfit()=>sceneQueue.Shown;
    private LayerVisibility.Presentation? Receipt(bool sampled){
        if(!sampled||!CanFilterGear||renderer==null||room.ActiveOutfit is not {} owner)return null;
        int shown=room.OriginalSlots&renderer.RenderedClothing;
        return shown!=0?new(self,owner,shown,shown&room.SkinSlots&renderer.RenderedSkin):null;
    }
    private bool CanFilterGear=>config.Enabled&&room.Override&&room.ActiveOutfit!=null&&room.OriginalSlots!=0&&
        localState==Scene.Status.Ready&&(mode==PlaybackScene.World||verifiedLocalPose)&&!graphicsFailed&&!resetDevice&&
        drawRoute.Producer()!=RecordPoint.None&&meshFrames.Count!=0;
    private bool SceneReady=>!graphicsFailed&&!resetDevice&&sceneQueue.HasRecentFrame;
    private void DropOldScene(){
        lock(publication){
            Interlocked.Increment(ref generation);
            visibility.Invalidate();
            sceneQueue.Clear();
            filterDepth.Cancel();
        }
    }
    private void OnResize(){
        // ResizeBuffers can run outside the framework. Do not acquire gate,
        // re-resolve game data or create any D3D objects from this notification.
        resetDevice=true;
        Volatile.Write(ref drawPending,0);
        layerTrace.Resize();
        DropOldScene();
    }
    private bool RefreshScenePose(){
        if(equippedRoots.Pending){
            uint zone=0;
            if(config.Enabled&&PauseReason()==null&&ReadSceneSignals().Mode==mode&&
               !(mode==PlaybackScene.Cutscene&&config.HideInCutscenes))zone=client.TerritoryType;
            if(equippedRoots.Refresh(playback,objects,meshFrames,zone)&&equippedRoots.Revoked)DropOldScene();
        }
        return room.HasFrames&&room.RefreshPose(self,objects,meshFrames);
    }
    private void BeginSceneFrame(){
        Volatile.Write(ref drawPending,0);
        layerTrace.Collect(sceneQueue.LastExecution);
        sceneQueue.Sweep();
        recordedFrame=false;
        drawFrame++;
        bool hidden=gui.GameUiHidden;
        var photoProgress=hidden||hiddenMode?sceneQueue.Progress:default;
        bool active=meshFrames.Count!=0&&config.Enabled;
        bool reset=hiddenMode!=hidden||active!=activeScene||resetDevice||lastPhotoOption!=config.PhotoComposite;
        if(reset)layerWatch.Reset(sceneQueue.Presented);
        hiddenMode=hidden;
        activeScene=active;
        lastPhotoOption=config.PhotoComposite;
        sceneLight=room.HasFrames?SceneLight.Read():null;
        if(active&&!listening&&!listenerFailed){
            try{
                addons.RegisterListener(AddonEvent.PreDraw,BeforeGameUi);
                listening=true;
            }catch(Exception e){listenerFailed=true;Report("游戏界面绘制事件不可用 · "+e.GetBaseException().Message);}
        }
        if(!active&&listening)EndSceneFrames();

        if(active&&(!hidden||config.PhotoComposite)&&SceneSurface.Available&&SceneQueue.Compatible)frameHooks.Ensure();
        else frameHooks.Suspend();
        if(!reset&&(photoMode||drawRoute==LayerRoute.Hud&&listening)&&renderer!=null&&!graphicsFailed){
            layerWatch.Observe(sceneQueue.Presented,photoMode?sceneQueue.PhotoFailures:0,
                sceneQueue.Last,Stopwatch.GetTimestamp());
        }
        bool primary=layerWatch.Fallback==null;
        var next=LayerPlan.Choose(active,hidden,listening,primary&&frameHooks.CanHud&&SceneSurface.HudAvailable,
            primary&&config.PhotoComposite,frameHooks.CanDraw2D,frameHooks.CanPresent);
        if(drawRoute!=next||reset&&active)DropOldScene();
        drawRoute=next;
        filterDepth.Configure(config.FilterDepthV2&&active&&frameHooks.CanPresent&&
            (photoMode||drawRoute==LayerRoute.Hud),root);
        layerTrace.Begin(drawFrame,mode,hidden,next,playback.Running.Count,meshFrames.Count,config.Enabled,layerWatch.Fallback,photoProgress);
        compatibilityCamera=default;
        if(next==LayerRoute.Overlay&&renderer!=null&&!resetDevice&&framework.IsInFrameworkUpdateThread&&Scene.Camera(out var camera))
            compatibilityCamera=new(drawFrame,camera);
        Volatile.Write(ref drawPending,next.Producer()!=RecordPoint.None?1:0);
    }
    private void EndSceneFrames(){
        Volatile.Write(ref drawPending,0);
        if(!listening)return;
        listening=false;
        try{addons.UnregisterListener(AddonEvent.PreDraw,BeforeGameUi);}
        catch(Exception e){log.Warning(e,"SlotFX could not unregister the UI event");}
    }
    private void BeforePresent(nint chain){
        layerTrace.Present();
        if(photoMode&&!resetDevice)sceneQueue.PresentPhoto(chain);
        if(!resetDevice&&filterDepth.Pending)filterDepth.BeginPresent(chain,sceneQueue.CurrentPresentedFrame);
    }
    private void BeforeDraw2D(){
        layerTrace.Draw2D();
        ProduceScene(RecordPoint.Draw2D);
    }
    private void BeforeHud(){
        layerTrace.Hud();
        ProduceScene(RecordPoint.HudCommands);
    }
    private void BeforeGameUi(AddonEvent type,AddonArgs args){
        // Count even when hidden or after another native addon consumed this
        // frame. Do not inspect any addon name, rectangle or UI contents.
        layerTrace.Pre(hiddenMode);
        ProduceScene(RecordPoint.PreDraw);
    }
    private void ProduceScene(RecordPoint source){
        if(Volatile.Read(ref drawPending)==0||drawRoute.Producer()!=source)return;
        if(!framework.IsInFrameworkUpdateThread){
            Interlocked.Increment(ref foreignPasses);
            return;
        }
        if(Interlocked.Exchange(ref drawPending,0)==0)return;
        lock(gate){
            if(disposed||!activeScene||!config.Enabled||graphicsFailed||resetDevice||meshFrames.Count==0||drawRoute.Producer()!=source)return;
            uiPasses++;
            layerTrace.StartRecord(source);
            if(renderer==null||images==null){layerTrace.Step(LayerTrace.Stage.Device);return;}
            SceneBatch? owned=null;
            try{
                if(gui.GameUiHidden!=hiddenMode||sourceDevice!=pi.UiBuilder.DeviceHandle){
                    DropOldScene();layerTrace.Step(LayerTrace.Stage.Changed);return;
                }
                int epoch=Volatile.Read(ref generation);
                var surface=SceneSurface.Current();
                var target=surface.TargetFor(source==RecordPoint.HudCommands);
                if(target.Color==0){
                    DropOldScene();layerTrace.Step(LayerTrace.Stage.Target);return;
                }
                var poses=equippedRoots.Resampled;
                bool sampled=RefreshScenePose();
                layerTrace.Geometry(meshFrames.Count,sampled||poses!=equippedRoots.Resampled);
                if(meshFrames.Count==0){layerTrace.Step(LayerTrace.Stage.Pose);return;}
                if(!sceneQueue.Accepting){sceneQueue.MarkBacklog();layerTrace.Step(LayerTrace.Stage.Busy);return;}
                if(!Scene.Camera(out var camera)){layerTrace.Step(LayerTrace.Stage.Camera);return;}
                renderer.SceneLight=sceneLight;
                using var depth=config.UseDepth?Scene.CaptureDepth(device,target.Width,target.Height):default;
                layerTrace.Camera(target.Width,target.Height,depth.Diagnostic,target.Color!=surface.Color);
                depthAvailable=depth.View!=0;
                var environment=room.HasFrames?WorldLighting.Read(device):default;
                bool capture=filterDepth.Capture;
                try{owned=renderer.Record(meshFrames,camera,target.Width,target.Height,depth.View,images.Get,environment,depth.ActiveSize,capture);}
                finally{WorldLighting.Release(environment.Cube);}
                if(owned==null){layerTrace.Step(LayerTrace.Stage.Record);return;}
                if(capture)filterDepth.Attach(owned,surface,drawFrame,renderer.SurfaceError!=null);
                var receipt=Receipt(sampled);
                lock(publication){
                    if(epoch!=generation||resetDevice){
                        layerTrace.Step(LayerTrace.Stage.Changed);return;
                    }
                    // In photo mode this transfers a marker, never a command
                    // that paints whichever surface Draw2D happened to bind.
                    recordedFrame=sceneQueue.Submit(owned,receipt,drawFrame,target.Color,photoMode?surface:default);
                    owned=null;
                }
                if(recordedFrame)layerTrace.Enqueued();
                else layerTrace.Step(LayerTrace.Stage.Submit);
                if(receipt==null)visibility.Invalidate();
            }catch(Exception e){
                graphicsFailed=true;graphics="场景合成已暂停 · "+e.GetBaseException().Message;
                layerTrace.Step(LayerTrace.Stage.Failed);
                DropOldScene();Report(graphics);log.Error(e,"SlotFX scene preparation failed");
            }finally{
                owned?.Dispose();
                if(!recordedFrame){sceneQueue.Revoke();visibility.Invalidate();}
            }
        }
    }
    private readonly HashSet<Rig> visibleRigs=new(ReferenceEqualityComparer.Instance);
    private static readonly Guid DeviceId=new("db6f6ddb-ac77-4e88-8253-819df9bbf140");

    private void ReleaseDevice(){
        DropOldScene();layerWatch.Reset(sceneQueue.Presented);compatibilityCamera=default;
        images?.Dispose();images=null;
        room.DeviceLost();
        feet.DeviceLost();
        foreach(var entry in pen.Entries)entry.Uploaded=false;
        foreach(var sample in pen.PreparedSockets())sample.Uploaded=false;
        renderer?.Dispose();renderer=null;
        if(device!=0)Marshal.Release(device);
        device=sourceDevice=0;
        graphicsFailed=depthAvailable=resetDevice=false;
        graphics="等待模型";
    }
    private int observedDraws;
    private void RenderScene(){
        layerTrace.Ui();
        var execution=sceneQueue.LastExecution;
        layerTrace.Collect(execution);
        int total=sceneQueue.Presented;
        bool alreadyComposited=observedDraws!=total;
        observedDraws=total;
        if(resetDevice)ReleaseDevice();
        if(renderer!=null&&clock.Elapsed.TotalSeconds>=nextPrune){
            nextPrune=clock.Elapsed.TotalSeconds+1.25;
            visibleRigs.Clear();
            foreach(var frame in meshFrames)visibleRigs.Add(frame.Rig);
            room.Keep(visibleRigs);
            feet.Keep(visibleRigs);
            foreach(var e in pen.Entries)if(e.Bones is {} b&&e.Mesh?.Work.Rig is {} rig){
                visibleRigs.Add(b.Rig);visibleRigs.Add(rig);
            }
            foreach(var sample in pen.PreparedSockets())visibleRigs.UnionWith(sample.Lights!.Rigs);
            renderer.Prune(visibleRigs);
            images?.Prune(visibleRigs);
            visibleRigs.Clear();
        }
        bool prepareRoom=mounted&&localState==Scene.Status.Ready&&room.HasRigs;
        if(graphicsFailed||!config.Enabled||meshFrames.Count==0&&!prepareRoom&&!feet.HasPrints&&!pen.Entries.Any(e=>e.Bones!=null)&&!pen.PreparedSockets().Any())return;
        var source=pi.UiBuilder.DeviceHandle;
        if(source==0){graphics="未找到图形设备";return;}
        if(source!=sourceDevice)ReleaseDevice();
        if(renderer==null){
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(source,in DeviceId,out device));
            if(device==0)throw new InvalidOperationException("卫月无法提供 D3D11 设备");
            sourceDevice=source;
            renderer=new Renderer(device);
            images=new Textures(textures,Report,device);
        }
        images!.BeginFrame();
        // Upload both sets before the first visible pose. Skipping individual
        // frames until each particle happened to be sampled could reveal it late.
        foreach(var entry in pen.Entries)if(entry.Bones is {} bones&&entry.Mesh?.Work.Rig is {} rig&&!entry.Uploaded){
            bool complete=images!.Prepare(rig)&images.Prepare(bones.Rig);
            entry.Uploaded=complete;
            if(!complete)graphics="正在准备模型和挂点贴图";
        }
        foreach(var local in pen.PreparedSockets())if(!local.Uploaded){
            bool ready=true;
            foreach(var rig in local.Lights!.Rigs)ready&=images.Prepare(rig);
            local.Uploaded=ready;
        }
        if(prepareRoom){
            room.PrepareTextures(images!);
            renderer.PrepareFabric(room.Fabric);
        }
        if(feet.HasPrints)feet.Prepare(images!);
        if(meshFrames.Count==0)return;
        bool hidden=gui.GameUiHidden;
        if(!hidden||!hiddenMode||drawRoute!=LayerRoute.Overlay||recordedFrame){
            // No overlay above the visible HUD. A queued or marked frame is
            // never drawn again even when Present is one CPU frame behind.
            graphics=sceneQueue.HasRecentFrame?
                (photoMode?"D3D11 · 显示前合成":"D3D11 · 游戏界面前合成")+(depthAvailable?" · 场景深度":""):
                listenerFailed&&drawRoute==LayerRoute.Idle?"游戏界面绘制事件不可用":$"等待场景合成 · {sceneQueue.State}/{sceneQueue.Last}";
            return;
        }
        // Compatibility display only, for users who explicitly disable the
        // photo stage or on hosts where it is unavailable. Adding an ImGui
        // image is never proof that a native garment can safely be hidden.
        if(drawFrame==0||overlayFrame==drawFrame||alreadyComposited)return;
        var vp=ImGui.GetMainViewport();
        var size=vp.Size;
        if(!float.IsFinite(size.X)||!float.IsFinite(size.Y)||size.X<2||size.Y<2||
           size.X>8192||size.Y>8192||!SceneSurface.InBudget((uint)size.X,(uint)size.Y)){
            graphics="窗口大小超出绘制预算";return;
        }
        Matrix4x4 camera;
        bool main=framework.IsInFrameworkUpdateThread;
        if(main){
            if(room.HasFrames||equippedRoots.Pending)RefreshScenePose();
            if(meshFrames.Count==0||!Scene.Camera(out camera))return;
        }else{
            if(compatibilityCamera.Frame!=drawFrame)return;
            camera=compatibilityCamera.Value;
        }
        using var depth=config.UseDepth&&main?Scene.CaptureDepth(device,(uint)size.X,(uint)size.Y):default;
        depthAvailable=depth.View!=0;
        layerTrace.Camera((uint)size.X,(uint)size.Y,depth.Diagnostic);
        renderer.SceneLight=sceneLight;
        var environment=room.HasFrames&&main?WorldLighting.Read(device):default;
        nint image;
        try{image=renderer.Draw(meshFrames,camera,(uint)size.X,(uint)size.Y,depth.View,images!.Get,environment,depth.ActiveSize);}
        finally{WorldLighting.Release(environment.Cube);}
        if(image==0){graphics="没有可绘制的模型";return;}
        if(resetDevice||!gui.GameUiHidden)return;
        ImGui.GetBackgroundDrawList(vp).AddImage(new ImTextureID(image),vp.Pos,vp.Pos+size);
        overlayFrame=drawFrame;
        layerTrace.Overlay();
        graphics="D3D11 · 兼容显示，滤镜截图可能缺少模型";
    }
    private void Draw(){
        lock(gate){
            if(disposed)return;
            try{RenderScene();}
            catch(Exception e){
                ReleaseDevice();graphicsFailed=true;
                graphics="模型绘制已暂停 · "+e.GetBaseException().Message;
                Report(graphics);log.Error(e,"SlotFX rendering failed");
            }
            if(gui.GameUiHidden)return;
            try{
                using var theme=new OmniaReborn.Brand.Scope(settingsWindow.IsOpen || fittingWindow.IsOpen || effectsWindow.IsOpen);
                windows.Draw();
                if(picker!=null){
                    if(fittingWindow.IsOpen&&libraryTab)picker.Draw();
                    else{picker.Reset();picker=null;}
                }
            }
            catch(Exception e){
                settingsWindow.IsOpen=false;
                fittingWindow.IsOpen=false;
                effectsWindow.IsOpen=false;
                Report("设置窗口已关闭 · "+e.GetBaseException().Message);
                log.Error(e,"SlotFX UI failed");
            }
        }
    }
}
