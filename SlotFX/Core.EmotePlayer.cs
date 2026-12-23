namespace SlotFX.Core;

// A single update contains values, never an actor or scheduler pointer.
// Elapsed is seconds for explicit observations. SDK timestamps are qualified
// separately so a missing clock cannot stop ID-based playback.
internal readonly record struct EmoteSignal(ushort Emote,ushort Line=0,double Elapsed=double.NaN,
    bool Holding=false,bool Scheduler=false,bool EmptyRows=false)
{
    // Per-frame observation only. A different active slot owns a different
    // scheduler clock even when the timeline row itself did not change.
    internal byte? ClockSlot {get;init;}
}

internal sealed class EmotePlayer(int bones)
{
    private readonly EmoteLocal[] local=new EmoteLocal[bones],from=new EmoteLocal[bones];
    private EmoteRule rule;
    private int manual;
    private uint replay;
    private double cue,fadeStart;
    private int fade;
    private bool started,hadLine,heldByMode,paused,calibrating,clockAnchored;
    private ushort consumed,lastLine,stale;
    private byte? lastSlot;
    private double lastStamp=double.NaN,lastClock,emptyAt=double.NaN;
    private double rewindAt=double.NaN,rewindPeak;
    internal int Track {get;private set;}
    internal double Frame {get;private set;}
    internal int Triggers {get;private set;}
    internal bool Mixing=>fade>0;
    internal void CopyFrom(EmotePlayer previous){
        previous.local.CopyTo(local,0);previous.from.CopyTo(from,0);
        rule=previous.rule;manual=previous.manual;replay=previous.replay;cue=previous.cue;
        fadeStart=previous.fadeStart;fade=previous.fade;started=previous.started;hadLine=previous.hadLine;
        paused=previous.paused;consumed=previous.consumed;stale=previous.stale;lastLine=previous.lastLine;
        heldByMode=previous.heldByMode;clockAnchored=previous.clockAnchored;calibrating=previous.calibrating;
        lastSlot=previous.lastSlot;
        lastClock=previous.lastClock;lastStamp=previous.lastStamp;emptyAt=previous.emptyAt;
        rewindAt=previous.rewindAt;rewindPeak=previous.rewindPeak;
        Track=previous.Track;Frame=previous.Frame;Triggers=previous.Triggers;
    }
    private static double Cycle(double frame,int length){
        double f=frame%length;
        if(f<0)f+=length;
        return f<1e-7||f>=length-1e-7?0:f;
    }
    private void Enter(int track,double age,double clock,int frames){
        Track=track;cue=clock-age;
        fade=frames;fadeStart=clock;
        if(frames>0)local.CopyTo(from,0);
    }
    private void Advance(EmoteSet set,double clock){
        var clip=set.Tracks[Track];
        double age=Math.Max(0,clock-cue);
        if(!clip.Loop&&age>=clip.End-1e-7){
            double over=Math.Max(0,age-clip.End);
            // The common end keys already agree. A natural join never
            // starts a second dissolve or repeats the closing sample.
            if(Track==rule.Start&&rule.Hold!=0){
                Track=rule.Hold;age=over;
            }else{
                Track=0;age=rule.ReturnFrame+over;
            }
            cue=clock-age;
            clip=set.Tracks[Track];
        }
        Frame=clip.Loop?Cycle(age,clip.End):age;
    }

    private static EmoteRule Find(EmoteSet set,ushort id){
        if(id!=0)foreach(var candidate in set.Rules)if(candidate.Emote==id)return candidate;
        return default;
    }
    private void Manual(EmoteSet set,int selected,double clock,bool held){
        int target=selected-1;
        rule=default;
        foreach(var item in set.Rules)
            if(target!=0&&(item.Start==target||item.Hold==target||item.Release==target)){rule=item;break;}
        Enter(target,held?Math.Min(Frame,set.Tracks[target].End):0,clock,held?0:set.Blend);
    }

    // Prefer the actual playhead on entry, not the time at which the model
    // finished decoding. If the SDK reports frame units, calibrate against
    // the next moving sample once, then leave the authored clock alone.
    private static double InitialAge(EmoteSignal signal,int end){
        if(!double.IsFinite(signal.Elapsed)||signal.Elapsed<0)return 0;
        if(!signal.Scheduler)return Math.Min(108000,signal.Elapsed)*EmoteSet.Fps;
        return signal.Elapsed*EmoteSet.Fps<=end?signal.Elapsed*EmoteSet.Fps:
               signal.Elapsed<=end?signal.Elapsed:0;
    }
    private void Observe(EmoteSet set,EmoteSignal signal,double clock,bool changed){
        ushort id=signal.Emote;
        // Debounce a completely empty scheduler snapshot for at most one
        // authored frame. An explicit stop or replacement never waits here.
        if(!changed&&!paused&&signal.EmptyRows&&consumed!=0&&(id==0||id==consumed&&(hadLine||heldByMode))){
            if(double.IsNaN(emptyAt))emptyAt=clock;
            if(clock>=emptyAt&&clock-emptyAt<1-1e-7&&clock-lastClock<2.5)return;
        }
        emptyAt=double.NaN;
        if(signal.Line!=0||id!=stale)stale=0;
        if(signal.Line==0&&id==consumed&&!signal.Holding&&(hadLine||heldByMode))stale=id;
        if(id==stale)id=0;
        var incoming=Find(set,id);
        if(incoming.Emote==0)id=0;
        bool sameLine=id!=0&&id==consumed&&lastLine==signal.Line&&lastSlot==signal.ClockSlot;
        // Switching target, body layer or adjustment row is one occurrence.
        // A timer first observed on the replacement scheduler measures that
        // row, not the age of the already-visible gesture.
        if(id!=0&&id==consumed&&rule.Hold==0&&hadLine&&signal.Line!=0&&!sameLine)clockAnchored=true;
        bool timestamp=double.IsFinite(signal.Elapsed)&&signal.Elapsed>=0;
        // Only an actual rewind of a one-shot is a new occurrence. A hold
        // looping, and the switch from its start row to its loop row, are not.
        bool restarted=sameLine&&!paused&&rule.Hold==0&&timestamp&&double.IsFinite(lastStamp)&&
            (signal.Elapsed<=.25||signal.Scheduler&&lastStamp>6&&signal.Elapsed<=3)&&
            lastStamp-signal.Elapsed>.1&&signal.Elapsed*2<lastStamp;
        // An SDK playhead can briefly read zero while its row stays live.
        // Distinguish this from a replay by waiting for forward progress on
        // the new near-zero clock. Adopt its elapsed time when confirmed.
        if(!sameLine||paused||!signal.Scheduler||!timestamp||clock-rewindAt>3)rewindAt=double.NaN;
        if(restarted&&signal.Scheduler){
            rewindAt=clock;rewindPeak=lastStamp;restarted=false;calibrating=false;
        }else if(!double.IsNaN(rewindAt)&&signal.Elapsed!=lastStamp){
            restarted=signal.Elapsed>lastStamp&&signal.Elapsed*2<rewindPeak;
            rewindAt=double.NaN;
        }
        if(id!=consumed||restarted||changed){
            hadLine=heldByMode=clockAnchored=false;
            calibrating=false;
            if(id!=0){
                int duration=Track==0?set.Blend:set.Cancel;
                rule=incoming;
                int target=signal.Holding&&rule.Hold!=0?rule.Hold:rule.Start;
                double age=InitialAge(signal,set.Tracks[target].End);
                Enter(target,age,clock,duration);
                calibrating=signal.Scheduler&&timestamp&&signal.Elapsed>0;
                Triggers++;
            }else if(changed||Track!=0){
                if(!changed&&rule.Hold!=0&&(Track==rule.Hold||Track==rule.Start&&Frame>=set.Tracks[Track].End*.5))
                    Enter(rule.Release,0,clock,rule.ReleaseBlend);
                else Enter(0,Cycle(clock,set.Tracks[0].End),clock,set.Cancel);
            }
            consumed=id;
        }else if(id!=0&&!hadLine&&Track==rule.Hold&&rule.Hold!=0&&signal.Line==rule.StartLine){
            // A controller-only loop observation may precede its first
            // authoritative start row. Keep the occurrence, fix the phase.
            Enter(rule.Start,InitialAge(signal,set.Tracks[rule.Start].End),clock,set.Blend);
            calibrating=signal.Scheduler&&timestamp&&signal.Elapsed>0;
        }else if(id!=0&&!clockAnchored&&timestamp&&!paused&&Track!=0&&
                 (Track==rule.Start&&!signal.Holding||Track==rule.Hold&&signal.Holding)){
            // The scheduler handle can arrive a few frames after the ID.
            // Only catch up forward and only while this is still the same row.
            var age=InitialAge(signal,set.Tracks[Track].End);
            if(age>Frame+1)cue=clock-age;
            calibrating=signal.Scheduler&&signal.Elapsed>0;
        }else if(calibrating&&sameLine&&!paused&&timestamp&&signal.Elapsed>lastStamp&&clock>lastClock){
            double rate=(signal.Elapsed-lastStamp)*EmoteSet.Fps/(clock-lastClock);
            double age=rate switch{
                >=10 and <=90=>signal.Elapsed,
                >=.25 and <=3=>signal.Elapsed*EmoteSet.Fps,
                _=>-1
            };
            if(Track==rule.Hold&&rule.Hold!=0&&!signal.Holding)age-=set.Tracks[rule.Start].End;
            if(age>=0&&Track!=0)cue=clock-age;
            calibrating=false;
        }else if(!sameLine||paused||clock-fadeStart>set.Blend)calibrating=false;
        hadLine|=id!=0&&signal.Line!=0;
        heldByMode|=id!=0&&signal.Holding;
        clockAnchored|=id!=0&&timestamp;
        lastLine=signal.Line;lastSlot=signal.ClockSlot;lastStamp=timestamp?signal.Elapsed:double.NaN;
    }

    internal bool Evaluate(EmoteSet set,Pose pose,EmoteSignal signal,int selected,uint restart,double clock,bool held,bool seek,int targetFrame){
        if((uint)selected>set.Tracks.Length)selected=0;
        bool repeated=selected!=0&&selected==manual&&restart!=replay;
        bool changed=selected!=manual||repeated;
        replay=restart;
        if(!started){
            Frame=Cycle(clock,set.Tracks[0].End);
            cue=clock-Frame;
            set.Tracks[0].Sample(set.Joints,Frame,local);
            started=true;
        }else if(held&&!changed&&!seek){
            paused=true;
            pose.ApplyEmotes(set,local);
            return false;
        }
        if(!seek)Advance(set,clock);
        if(changed){
            manual=selected;
            consumed=stale=0;hadLine=heldByMode=calibrating=clockAnchored=false;emptyAt=rewindAt=double.NaN;
            if(selected!=0)Manual(set,selected,clock,held);
        }
        if(manual==0&&(!held||changed||!pose.Valid))
            Observe(set,signal,clock,changed);
        if(seek||changed&&held){
            int last=set.Tracks[Track].End-(set.Tracks[Track].Loop?1:0);
            Frame=repeated?0:Math.Clamp(targetFrame,0,last);
            cue=clock-Frame;
            fade=0;calibrating=false;
        }else Advance(set,clock);
        paused=held;lastClock=clock;
        set.Tracks[Track].Sample(set.Joints,Frame,local);
        if(fade>0){
            double elapsed=clock-fadeStart;
            if(elapsed>=fade-1e-7||elapsed< -1e-7)fade=0;
            else{
                float t=(float)Math.Clamp(elapsed/fade,0,1);
                float weight=t*t*(3-2*t);
                for(int i=0;i<local.Length;i++)local[i]=EmoteLocal.Mix(from[i],local[i],weight);
            }
        }
        pose.ApplyEmotes(set,local);
        return seek||changed&&held;
    }
}

internal sealed partial class Pose
{
    private Matrix4x4[]? emoteWorld;
    private static bool EmoteMatrix(in Matrix4x4 m)=>FxMath.Safe(m)&&m.Translation.LengthSquared()<=40000&&
        m.M11*m.M11+m.M12*m.M12+m.M13*m.M13<=2500&&m.M21*m.M21+m.M22*m.M22+m.M23*m.M23<=2500&&
        m.M31*m.M31+m.M32*m.M32+m.M33*m.M33<=2500;
    internal void ApplyEmotes(EmoteSet set,ReadOnlySpan<EmoteLocal> local){
        Valid=false;
        var world=set.Points.Length==0&&set.SkinCount==set.Joints.Length?Global:
            emoteWorld??=new Matrix4x4[set.Joints.Length];
        foreach(int i in set.Order){
            int parent=set.Joints[i].Parent;
            var m=local[i].Matrix*(parent<0?set.Local:world[parent]);
            if(!FxMath.Safe(m))return;
            world[i]=m;
        }
        // Match the Pen matrix contract after local-space slerp. No changes
        // to the game's skeleton or a different instance sharing this Rig.
        for(int i=0;i<set.SkinCount;i++){
            var m=set.Joints[i].Inverse*world[i];
            if(!EmoteMatrix(m))return;
            Global[i]=Palettes[0][i]=m;
        }
        for(int i=0;i<set.Points.Length;i++){
            int node=set.Points[i];
            var m=node<0?set.Local:world[node];
            if(!EmoteMatrix(m))return;
            Global[set.SkinCount+i]=m;
        }
        Valid=true;
    }
}
