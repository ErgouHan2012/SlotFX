using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX.Footprints;

// Age, owner and world transform belong to an individual step, never to the
// wearer. Leaving a mark does not restart the preceding effect or move it.
internal sealed class FootTrail : IDisposable
{
    private sealed class Mark(ActorId actor,FootAssets work,bool right,FootPlacement placement,double birth,
        IEffect? fx,int effectMs)
    {
        internal readonly ActorId Actor=actor;
        internal readonly string Id=work.Work.Id;
        internal readonly double Birth=birth;
        internal readonly FootPlacement Placement=placement;
        internal readonly PrintMesh? Image=work.Prints.Length==0?null:work.Prints[right?1:0];
        internal readonly StepRoot? Print=work.Work.Print?.Left;
        internal readonly int EffectMs=effectMs;
        internal IEffect? Fx=fx;
        internal void End(){
            var current=Fx;Fx=null;
            try{current?.Dispose();}catch(Exception){}
        }
    }
    private readonly List<Mark> active=[];
    internal const int MaxPerActor=24,MaxTotal=96,MaxFx=16;
    internal int Count=>active.Count;
    internal int Effects=>active.Count(m=>m.Fx!=null);
    internal long Total {get;private set;}
    internal int ExpiredEarly {get;private set;}
    internal double LastPrintTime {get;private set;}
    private void Remove(int index){var m=active[index];active.RemoveAt(index);m.End();}
    internal void Limit(int availableLights){
        int remove=Effects-Math.Clamp(availableLights,0,MaxFx);
        for(int i=0;i<active.Count&&remove>0;){
            var mark=active[i];
            if(mark.Fx==null){i++;continue;}
            mark.End();remove--;
            if(mark.Image==null)Remove(i);else i++;
        }
    }
    internal bool Add(ActorId actor,FootAssets work,bool right,FootPlacement place,double now,
        Func<ActorId,StepRoot,Vector3,IEffect>? start,int maxFx=MaxFx){
        if(!double.IsFinite(now)||!(place.Center.LengthSquared()<1e10f))return false;
        var effect=right?work.Work.Effect?.Right:work.Work.Effect?.Left;
        if(effect!=null&&work.LocalVfx==null&&start==null)return false;
        if(effect!=null&&maxFx<=0)return false;
        if(active.Count(m=>m.Actor==actor)>=MaxPerActor)Remove(active.FindIndex(m=>m.Actor==actor));
        if(active.Count>=MaxTotal)Remove(0);
        IEffect? instance=null;
        try{
            if(effect!=null){
                Limit(Math.Min(maxFx,MaxFx)-1);
                instance=work.LocalVfx?.Start(right,place)??start!(actor,effect,place.Center);
                if(!instance.Alive){instance.Dispose();return false;}
                instance.Position(place.Center);
            }
            active.Add(new(actor,work,right,place,now,instance,effect?.LifeMs??0));
            LastPrintTime=now;Total++;return true;
        }catch{
            try{instance?.Dispose();}catch(Exception){}
            throw;
        }
    }
    internal void Collect(double now,List<MeshFrame> frames){
        for(int i=0;i<active.Count;){
            var mark=active[i];
            double age=(now-mark.Birth)*1000;
            if(!double.IsFinite(age)||age<0){Remove(i);continue;}
            if(mark.Fx is {} fx){
                if(age+1e-6>=mark.EffectMs)mark.End();
                else try{
                    if(fx is StepVfxInstance local)local.Collect(age,frames);
                    else if(fx.Alive)fx.Position(mark.Placement.Center);
                    else{ExpiredEarly++;mark.End();}
                }catch(Exception){ExpiredEarly++;mark.End();}
            }
            double alpha=mark.Print is {} print&&age+1e-6<print.LifeMs?FootRhythm.Alpha(age,print.LifeMs,print.FadeMs):0;
            if(alpha>0&&mark.Image is {} mesh)frames.Add(mesh.Frame(mark.Placement,(float)alpha));
            else if(mark.Fx==null){Remove(i);continue;}
            i++;
        }
    }
    internal void Clear(ActorId actor,string? id=null){
        for(int i=active.Count-1;i>=0;i--)
            if(active[i].Actor==actor&&(id==null||id==active[i].Id))Remove(i);
    }
    public void Dispose(){
        for(int i=active.Count-1;i>=0;i--)Remove(i);
    }
}
