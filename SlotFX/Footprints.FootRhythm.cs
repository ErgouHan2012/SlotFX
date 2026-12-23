// Offline pace preview. c0101 and c0801 movement clips, sampled at 30 fps.
// Runtime callers must supply the actual clip, active events and unwrapped animation time.
using System;
using System.Collections.Generic;
using System.Linq;
namespace SlotFX.Footprints;
public readonly record struct StepCue(int Frame,int BindId,bool Enabled=true);
public readonly record struct StepHit(double Frame,bool Right);

public static class FootRhythm
{
    public static IEnumerable<StepHit> Crossed(double previous,double current,int period,IReadOnlyList<StepCue> cues)
    {
        if(!double.IsFinite(previous)||!double.IsFinite(current)||previous>=current||
           period is <1 or >65535||cues.Count>512||current-previous>period*16||Math.Abs(previous)>1e12)yield break;
        var enabled=cues.Where(x=>x.Enabled&&x.BindId is 34 or 35&&x.Frame>=0&&x.Frame<period)
            .Distinct().OrderBy(x=>x.Frame).ToArray();
        for(double start=Math.Floor(previous/period)*period;start<=current;start+=period){
            foreach(var cue in enabled){
                var frame=start+cue.Frame;
                if(frame>previous&&frame<=current)yield return new StepHit(frame,cue.BindId==34);
            }
        }
    }
    public static (int Period,StepCue[] Cues) Preview(int index)=>index switch {
        1=>(20,[new(8,34),new(18,35)]),
        2=>(20,[new(8,34),new(19,35)]),
        3=>(30,[new(7,35),new(22,34)]),
        _=>(32,[new(9,34),new(25,35)])
    };
    public static int Peak(int index,int ms){
        if(ms<=0)return 0;
        var (period,cues)=Preview(index);
        return cues.Max(c=>Crossed(c.Frame-ms*.03,c.Frame,period,cues).Count());
    }
    public static double Alpha(double ageMs,int lifeMs,int fadeMs){
        if(ageMs<0||ageMs>=lifeMs)return 0;
        return fadeMs==0?1:Math.Min(1,(lifeMs-ageMs)/fadeMs);
    }
}
