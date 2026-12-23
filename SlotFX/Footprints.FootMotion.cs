namespace SlotFX.Footprints;

internal readonly record struct FootContact(bool Right,FootPlacement Placement);
internal delegate bool FootRay(Vector3 sole,out FootSurface hit);

// Tracks a swing and a landing on each foot independently. These thresholds
// describe the shape of the motion; no cadence or left/right alternation is
// assumed. The signal is relative to the actor to avoid a downhill false hit.
internal struct FootSwing
{
    private float floor,peak,priorElapsed;
    private bool up;
    internal void Seed(float height){
        up=false;peak=height;priorElapsed=0;floor=Math.Clamp(height,-.06f,.012f);
    }
    // 0: no strike, 1: this sample, -1: previous sample at a skipped minimum.
    internal int Observe(float previous,float height,float span,float elapsed){
        // Either interval around a sampled minimum can hide the contact.
        float window=Math.Max(elapsed,priorElapsed);
        priorElapsed=elapsed;
        float size=Math.Clamp(span/.127f,.38f,2);
        float raise=Math.Min(.052f*size,.072f),touch=.016f*size;
        if(!up){
            // A coarse touchdown can still be above the lift threshold.
            // Continuing the descent must not arm the same foot again.
            if(height>previous&&height-floor>=raise){up=true;peak=height;}
            else floor=Math.Min(floor,height);
            return 0;
        }
        float priorPeak=peak;
        peak=Math.Max(peak,height);
        bool large=peak-floor>.265f*size;
        // Fast strides spend fewer frames on the ground. A low-rate sample
        // can straddle the minimum entirely, unlike a walking heel swing.
        if(large)touch+=Math.Clamp((elapsed-.045f)*.64f,0,.05f)*size;
        if(height<previous&&height<=floor+touch&&peak-height>=raise*.58f){
            floor=Math.Min(floor,height);up=false;return 1;
        }
        // The peak must have preceded the valley. Counting the new ascent
        // as the peak would spuriously trigger a second print on toe-off.
        float valley=Math.Max(.059f*size,Math.Clamp((window-.04f)*1.6f,0,.135f));
        if(large&&window>.031f&&height>previous&&previous<floor+valley&&priorPeak-previous>raise*1.4f){
            // A large step in time may already include the next lift.
            floor=Math.Min(floor,previous);up=height-previous>=raise;peak=height;return -1;
        }
        return 0;
    }
}

internal sealed class FootMotion
{
    private FootPose last,before;
    private FootTrack track;
    private FootSwing left,right;
    private double tick,leftAt=double.NegativeInfinity,rightAt=double.NegativeInfinity;
    private bool ready;
    internal string Status {get;private set;}="Ready";
    internal void Clear(){
        ready=false;before=last=default;track=default;left=right=default;
        leftAt=rightAt=double.NegativeInfinity;Status="Reset";
    }
    private void Seed(FootPose pose,FootTrack live,double now,string reason){
        before=last=pose;tick=now;track=live;ready=true;Status=reason;
        left.Seed(pose.Left.Sole.Y-pose.Position.Y);
        right.Seed(pose.Right.Sole.Y-pose.Position.Y);
    }
    internal int Update(FootPose pose,FootTrack live,double now,FootRay ground,Span<FootContact> hits){
        if(live.Blocked||!pose.Valid||!double.IsFinite(now)){Clear();Status=live.Blocked?"Paused":"NoPose";return 0;}
        double elapsed=now-tick;
        var travel=pose.Position-last.Position;
        if(!ready||elapsed<=0||elapsed>.24||travel.Length()>.35f+14*elapsed||
            track.Key!=live.Key||!ReferenceEquals(track.Events,live.Events)){
            Seed(pose,live,now,"Reset");return 0;
        }
        if(travel.X*travel.X+travel.Z*travel.Z<Math.Max(1e-9f,elapsed*elapsed*.0016)){
            // Two framework ticks can observe the same animation sample.
            // Keep a short duplicate from clearing a swing or shortening its
            // elapsed interval. Genuine pauses still reset the cursor.
            if(elapsed<=.125&&pose==last&&live==track){Status="Ready";return 0;}
            Seed(pose,live,now,"Ready");return 0;
        }
        int count=0;
        if(live.Events is {} events){
            Status="C042";
            // Half-open (last, current] in the clip's frame domain. Use the
            // real local time, duration and wrap count, never the outer TMB.
            double cycle=live.Duration;
            uint wraps=unchecked(live.Cycles-track.Cycles);
            if(wraps==0&&live.LocalTime<track.LocalTime&&track.LocalTime>cycle*.65&&live.LocalTime<cycle*.35)wraps=1;
            double dt=live.LocalTime+cycle*wraps-track.LocalTime;
            if(cycle<=0||cycle!=track.Duration||wraps>1||!double.IsFinite(dt)||dt<0||
                dt>cycle*.6||dt>elapsed*Math.Max(live.Speed,track.Speed)*1.85+.045){
                Seed(pose,live,now,"Reset");return 0;
            }
            if(dt>0){
                double from=(double)track.LocalTime*events.Period/cycle;
                double to=(live.LocalTime+cycle*wraps)*events.Period/cycle;
                for(int i=0;i<=1&&i*events.Period<=to&&count<hits.Length;i++){
                    foreach(var cue in events.Cues){
                        double at=i*events.Period+cue.Frame;
                        if(at<=from||at>to||!cue.Enabled||cue.BindId is not (34 or 35))continue;
                        bool isRight=cue.BindId==34;
                        float t=(float)((at-from)/(to-from));
                        var point=FootPoint.Mix(last.Select(isRight),pose.Select(isRight),t);
                        Emit(point,Vector3.Lerp(last.Forward,pose.Forward,t),isRight,now,ground,hits,ref count);
                    }
                }
            }
        }else{
            Status="Bones";
            Follow(ref left,false,pose,now,(float)elapsed,ground,hits,ref count);
            Follow(ref right,true,pose,now,(float)elapsed,ground,hits,ref count);
        }
        before=last;last=pose;tick=now;track=live;
        return count;
    }
    private void Follow(ref FootSwing swing,bool isRight,FootPose pose,double now,float elapsed,
        FootRay ground,Span<FootContact> hits,ref int count){
        var previous=last.Select(isRight);
        var current=pose.Select(isRight);
        int at=swing.Observe(previous.Sole.Y-last.Position.Y,current.Sole.Y-pose.Position.Y,
            Vector3.Distance(current.Toe,current.Ankle),elapsed);
        if(at==0)return;
        var foot=at>0?current:previous;
        var forward=at>0?pose.Forward:last.Forward;
        var toe=foot.Toe-foot.Ankle;
        // If the lowest available sample already rolled over the toe, use
        // that same foot's measured heading on descent, not the lift-off twist.
        if(toe.Y<0&&Vector3.Dot(toe,forward)<0){
            var prior=at>0?previous:before.Select(isRight);
            var heading=prior.Toe-prior.Ankle;
            if(Vector3.Dot(heading,forward)>0)foot=foot with{Toe=foot.Ankle+heading};
        }
        Emit(foot,forward,isRight,now,ground,hits,ref count);
    }
    private void Emit(FootPoint foot,Vector3 forward,bool isRight,double now,FootRay ground,Span<FootContact> hits,ref int count){
        ref double at=ref (isRight?ref rightAt:ref leftAt);
        if(count>=hits.Length||now-at<.09)return;
        // A missing/invalid surface drops just this step. Do not queue it up
        // for another frame or silently project to the actor's own height.
        if(!ground(foot.Sole,out var hit)||!FootPlacement.TryPlace(foot.Sole,foot.Ankle,foot.Toe,forward,hit.Point,hit.Normal,out var mark)){
            Status="NoGround";return;
        }
        at=now;
        hits[count++]=new(isRight,mark);
    }
}
