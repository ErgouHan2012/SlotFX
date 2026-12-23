using Dalamud.Plugin.Services;
using SlotFX.Core;
using SlotFX.Wardrobe;

namespace SlotFX.Footprints;

// One detector per visible world actor. Call only after Scene.Read succeeded
// for this very framework tick. Consumers receive immutable world placements.
internal sealed class FootDetector(IDataManager data)
{
    private readonly FootBones bones=new(data);
    private readonly FootLiveTrack source=new();
    private readonly FootMotion motion=new();
    private ActorId owner;
    private int generation;
    private double retryAt;
    internal static bool Available=>BodyPose.Available&&FootGround.Available;
    internal static bool EventsAvailable=>FootLiveTrack.Available;
    internal string Status {get;private set;}="Ready";
    internal void Clear(){
        owner=default;generation=0;retryAt=0;
        bones.Clear();source.Clear();motion.Clear();Status="Reset";
    }
    private int Pause(string status){
        motion.Clear();Status=status;return 0;
    }
    internal int Sample(ActorId actor,double now,ICondition? localConditions,Span<FootContact> hits){
        if(!Available)return Pause("Layout");
        if(owner!=actor){Clear();owner=actor;}
        if(hits.IsEmpty||!double.IsFinite(now)||actor.IsPose||actor.Address==0||actor.Draw==0||actor.Skeleton==0)return Pause("Paused");
        if(now<retryAt)return 0;
        try{
            if(FootGround.Suspended(localConditions))return Pause("Paused");
            if(!FootGround.Ready())return Pause("NoGround");
            if(!FootGround.Grounded(actor,out var position))return Pause("Airborne");
            if(!bones.Read(actor,position,now,out var pose))return Pause(bones.HasMarkers?"NoPose":"NoEID");
            if(generation!=bones.Generation){
                generation=bones.Generation;motion.Clear();source.Clear();
            }
            var live=source.Current(actor);
            int count=motion.Update(pose,live,now,FootGround.Trace,hits);
            Status=motion.Status;
            return count;
        }catch(Exception){
            source.Clear();retryAt=now+1;
            return Pause("Fault");
        }
    }
}
