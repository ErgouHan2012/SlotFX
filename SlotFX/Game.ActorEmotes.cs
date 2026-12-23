using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Base;
using FFXIVClientStructs.Interop;
using SlotFX.Core;
using Human=FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human;
using Sequence=FFXIVClientStructs.FFXIV.Client.Game.Control.ActionTimelineSequencer;
using static SlotFX.Game.ClientCompatibility;

namespace SlotFX.Game;

// Optional read-only SDK surfaces. Neither EmoteController nor the elapsed
// timestamp is a prerequisite for the current timeline IDs. A missing API
// must not prevent ordinary Pen works or manual preview from loading.
internal static unsafe class ActorEmotes
{
    internal static readonly bool HasController=Check(ControllerLayout);
    internal static readonly bool HasLines=Check(LineLayout);
    internal static readonly bool HasTime=HasLines&&Check(ClockLayout);
    private static bool Check(Action shape){
        try{shape();return true;}catch(Exception){return false;}
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ControllerLayout(){
        Layout<Character>(9072,("EmoteController",1584,typeof(EmoteController)),("Mode",9060,typeof(CharacterModes)));
        Layout<EmoteController>(64,("EmoteId",20,typeof(ushort)));
        Constant<CharacterModes>("EmoteLoop",(byte)3);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LineLayout(){
        Layout<Character>(9072,("Timeline",2608,typeof(TimelineContainer)));
        Layout<TimelineContainer>(848,("TimelineSequencer",16,typeof(Sequence)));
        Layout<Sequence>(496);
        Inline<Sequence,ushort>("_timelineIds",224,14);
        Method<Sequence>("get_TimelineIds",typeof(Span<ushort>));
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ClockLayout(){
        Inline<Sequence,Pointer<Pointer<SchedulerTimeline>>>("_schedulerTimelines",112,14);
        Method<Sequence>("get_SchedulerTimelines",typeof(Span<Pointer<Pointer<SchedulerTimeline>>>));
        Method<Pointer<SchedulerTimeline>>("get_Value",typeof(SchedulerTimeline*));
        Method<Pointer<Pointer<SchedulerTimeline>>>("get_Value",typeof(Pointer<SchedulerTimeline>*));
        Layout<SchedulerTimeline>(640,("CurrentTimestamp",52,typeof(float)),("OwningGameObjectIndex",396,typeof(uint)));
    }

    // These are alternate active rows for the same gesture. Never infer
    // neighboring IDs: e.g. 3754 and 3757 belong to neither slap nor hug.
    private static ushort Gesture(ushort row)=>row switch{
        3752 or 3755 or 3758=>111,        // slap
        3753 or 3756 or 3759=>112,        // hug
        706 or 663 or 652 or 681=>16,     // wave
        _=>0
    };

    private static bool AcceptVariant(EmoteSet set,ushort gesture,ushort line){
        bool bound=false;
        foreach(var rule in set.Rules){
            // A custom work may have explicitly assigned this row to a
            // different event. A contradictory controller cannot steal it.
            if(rule.StartLine==line||rule.LoopLine==line)return false;
            if(rule.Emote==gesture&&rule.Hold==0&&Gesture(rule.StartLine)==gesture)bound=true;
        }
        return bound;
    }

    // Only current slots, never queued TimelineIds2..4 or the selected
    // target. An explicit work binding always takes precedence over aliases.
    internal static EmoteSignal Match(EmoteSet set,ushort id,bool loop,ReadOnlySpan<ushort> lines,out int slot){
        slot=-1;
        EmoteRule? controller=null;
        ReadOnlySpan<int> slots=[0,1,2,3,12];
        foreach(var rule in set.Rules){
            if(id!=0&&id!=rule.Emote)continue;
            if(id==rule.Emote)controller=rule;
            // If the start and loop overlap, the loop wins for a late join.
            foreach(int index in slots){
                if(index>=lines.Length)continue;
                ushort line=lines[index];
                if(line!=0&&line==rule.LoopLine){
                    slot=index;
                    return new(rule.Emote,line,Holding:true);
                }
                if(line==rule.StartLine)slot=index;
            }
            if(slot>=0)return new(rule.Emote,rule.StartLine);
        }
        foreach(int index in slots){
            if(index>=lines.Length)continue;
            ushort line=lines[index],gesture=Gesture(line);
            if(gesture==0||id!=0&&id!=gesture||!AcceptVariant(set,gesture,line))continue;
            // The gesture owns the occurrence. Keep the actual timeline for
            // its scheduler, diagnostics and rewind detection during handoff.
            slot=index;
            return new(gesture,line);
        }
        if(controller is not {} fallback)return default;
        // EmoteId can lead the scheduler by an update. An unrelated body or
        // upper-body row is not evidence for an authored action.
        foreach(int index in slots)
            if(index<lines.Length&&lines[index] is not (0 or 3 or 783 or 9082 or 9084))return default;
        return new(id,Holding:loop&&fallback.Hold!=0);
    }

    // Revalidate the table slot, including the underlying GPose owner, before
    // touching the draw or skeleton that Scene.Read just confirmed.
    internal static Func<ActorId,EmoteSet,EmoteSignal> ForScene(Vfx host)=>
        (actor,set)=>actor.Address!=0&&actor.Draw!=0&&actor.Skeleton!=0&&host.ActorPresent(actor)?Read(actor,set):default;

    // Called in the same framework update as Scene.Read, after pairing,
    // collection and visibility checks. Do not retain any actor pointers.
    internal static EmoteSignal Read(ActorId actor,EmoteSet? set){
        if(set==null||!Scene.CanReadScene||(!HasController&&!HasLines)||
            actor.Address==0||actor.Draw==0||actor.Skeleton==0)return default;
        return ReadCore(actor,set);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EmoteSignal ReadCore(ActorId actor,EmoteSet set){
        var character=(Character*)actor.Address;
        if((nint)character->GameObject.DrawObject!=actor.Draw||(nint)((Human*)actor.Draw)->Skeleton!=actor.Skeleton)return default;
        ushort id=0;bool loop=false;
        if(HasController)Controller(character,out id,out loop);
        var lines=HasLines?Lines(character):default;
        var match=Match(set,id,loop,lines,out int index);
        // During a slot handoff the live actor can have empty current rows
        // for one update. A known neutral row or a different emote is final.
        if(index<0&&lines.Length>12&&(id==0||id==match.Emote)&&!match.Holding&&
            (lines[0]|lines[1]|lines[2]|lines[3]|lines[12])==0)
            return match with{EmptyRows=true};
        if(index<0||!HasTime)return match;
        return match with{Elapsed=Timestamp(character,index,actor.Index),Scheduler=true,ClockSlot=(byte)index};
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Controller(Character* c,out ushort id,out bool loop){
        id=c->EmoteController.EmoteId;loop=c->Mode==CharacterModes.EmoteLoop;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReadOnlySpan<ushort> Lines(Character* c)=>c->Timeline.TimelineSequencer.TimelineIds;
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Timestamp(Character* c,int index,ushort owner){
        var slots=c->Timeline.TimelineSequencer.SchedulerTimelines;
        if((uint)index>=slots.Length)return double.NaN;
        var handle=slots[index].Value;
        if(handle==null)return double.NaN;
        var current=handle->Value;
        if(current==null||current->OwningGameObjectIndex!=owner)return double.NaN;
        float stamp=current->CurrentTimestamp;
        return stamp is >=0 and <=108000?stamp:double.NaN;
    }
}
