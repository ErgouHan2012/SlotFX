using Dalamud.Bindings.ImGui;
using SlotFX.Game;
using SlotFX.Core;
using SlotFX.Render;

namespace SlotFX;

public sealed partial class Plugin
{
    private bool resetDevice, graphicsFailed, depthAvailable;
    private string graphics="等待模型";
    private Renderer? renderer;
    private Textures? images;
    private nint device,sourceDevice;
    private double nextPrune;
    private readonly HashSet<Rig> visibleRigs=new(ReferenceEqualityComparer.Instance);
    private static readonly Guid DeviceId=new("db6f6ddb-ac77-4e88-8253-819df9bbf140");

    private void ReleaseDevice(){
        images?.Dispose();images=null;
        foreach(var entry in pen.Entries)entry.Uploaded=false;
        renderer?.Dispose();renderer=null;
        if(device!=0)Marshal.Release(device);
        device=sourceDevice=0;
        graphicsFailed=depthAvailable=resetDevice=false;
        graphics="等待模型";
    }
    private void RenderScene(){
        if(resetDevice)ReleaseDevice();
        if(renderer!=null&&clock.Elapsed.TotalSeconds>=nextPrune){
            nextPrune=clock.Elapsed.TotalSeconds+1.25;
            visibleRigs.Clear();
            foreach(var frame in meshFrames)visibleRigs.Add(frame.Rig);
            foreach(var e in pen.Entries)if(e.Bones is {} b&&e.Mesh?.Work.Rig is {} rig){
                visibleRigs.Add(b.Rig);visibleRigs.Add(rig);
            }
            renderer.Prune(visibleRigs);
            images?.Prune(visibleRigs);
            visibleRigs.Clear();
        }
        if(graphicsFailed||!config.Enabled||meshFrames.Count==0&&!pen.Entries.Any(e=>e.Bones!=null))return;
        if(!Scene.Camera(out var camera)){graphics=Scene.Compatibility.CanReadCamera?"摄像机尚未就绪":"相机布局不兼容，已暂停模型绘制";return;}
        var source=pi.UiBuilder.DeviceHandle;
        if(source==0){graphics="未找到图形设备";return;}
        if(source!=sourceDevice)ReleaseDevice();
        if(renderer==null){
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(source,in DeviceId,out device));
            if(device==0)throw new InvalidOperationException("卫月无法提供 D3D11 设备");
            sourceDevice=source;
            renderer=new Renderer(device);
            images=new Textures(textures,Report);
        }
        // Upload both sets before the first visible pose. Skipping individual
        // frames until each particle happened to be sampled could reveal it late.
        foreach(var entry in pen.Entries)if(entry.Bones is {} bones&&entry.Mesh?.Work.Rig is {} rig&&!entry.Uploaded){
            bool complete=images!.Prepare(rig)&images.Prepare(bones.Rig);
            entry.Uploaded=complete;
            if(!complete)graphics="正在准备模型和挂点贴图";
        }
        if(meshFrames.Count==0)return;
        var vp=ImGui.GetMainViewport();
        var size=vp.Size;
        if(size.X<2||size.Y<2||size.X>8192||size.Y>8192||size.X*size.Y>16777216){
            graphics="窗口大小超出绘制预算";return;
        }
        var depth=config.UseDepth?Scene.SceneDepth():0;
        depthAvailable=depth!=0;
        var image=renderer.Draw(meshFrames,camera,(uint)size.X,(uint)size.Y,depth,images!.Get);
        if(image==0){graphics="没有可绘制的模型";return;}
        ImGui.GetBackgroundDrawList(vp).AddImage(new ImTextureID(image),vp.Pos,vp.Pos+size);
        graphics=depthAvailable?"D3D11 · 已接入场景深度":config.UseDepth?"D3D11 · 深度不可用，模型可能穿过遮挡物":"D3D11 · 场景遮挡已关闭";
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
                bool visible=settingsWindow.IsOpen;
                using var theme=new OmniaReborn.Brand.Scope(visible);
                // Leave the native SlotFX title and close button on the right.
                if(visible)ImGui.PushStyleVar(ImGuiStyleVar.WindowTitleAlign,new Vector2(1,.5f));
                try{windows.Draw();}
                finally{if(visible)ImGui.PopStyleVar();}
            }
            catch(Exception e){
                settingsWindow.IsOpen=false;
                Report("设置窗口已关闭 · "+e.GetBaseException().Message);
                log.Error(e,"SlotFX UI failed");
            }
        }
    }
}
