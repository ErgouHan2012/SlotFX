using SlotFX.Render;

namespace SlotFX.Game;

// Exactly one producer per framework frame. Rendering the ImGui fallback
// and queuing a scene batch are mutually exclusive, including on timeouts.
internal enum LayerRoute { Idle, Addon, Hud, Photo2D, PhotoAddon, Overlay }
internal enum RecordPoint { None, PreDraw, Draw2D, HudCommands }
internal static class LayerPlan
{
    internal static LayerRoute Choose(bool active,bool hidden,bool listener,bool hud,bool photo,bool draw2D,bool present){
        if(!active)return LayerRoute.Idle;
        if(!hidden)return hud?LayerRoute.Hud:listener?LayerRoute.Addon:LayerRoute.Idle;
        if(photo&&present){
            if(draw2D)return LayerRoute.Photo2D;
            if(listener)return LayerRoute.PhotoAddon;
        }
        return LayerRoute.Overlay;
    }
    internal static RecordPoint Producer(this LayerRoute route)=>route switch{
        LayerRoute.Addon or LayerRoute.PhotoAddon=>RecordPoint.PreDraw,
        LayerRoute.Photo2D=>RecordPoint.Draw2D,
        LayerRoute.Hud=>RecordPoint.HudCommands,
        _=>RecordPoint.None
    };
    internal static bool Photo(this LayerRoute route)=>route is LayerRoute.Photo2D or LayerRoute.PhotoAddon;
}

// Count complete frames only. One hitch or a single missed callback must
// not select a second route. The owner invalidates every in-flight ticket
// before switching and clears this latch on HUD/device/active state changes.
internal sealed class LayerWatch
{
    private int seen,frames;
    private long start;
    internal string? Fallback{get;private set;}
    internal void Reset(int successes){
        Fallback=null;
        frames=0;start=0;seen=successes;
    }
    internal void Observe(int successes,int failures,SceneResult result,long now){
        if(Fallback!=null)return;
        if(seen!=successes){Reset(successes);return;}
        if(frames++==0)start=now;
        if(failures>=3||frames>=8&&Stopwatch.GetElapsedTime(start,now).TotalSeconds>=.75)
            Fallback=result is SceneResult.Waiting or SceneResult.Presented?"No callback":result.ToString();
    }
}
