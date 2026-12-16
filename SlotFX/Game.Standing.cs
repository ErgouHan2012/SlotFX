using System.Runtime.CompilerServices;
using Character=FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using SlotFX.Core;

namespace SlotFX.Game;

// The loop must be active. A saved /cpose choice, the transition and queued
// timelines never activate a work. Read only the current full-body / stance slots.
internal readonly record struct StandFrame(ushort Race,ushort Primary,ushort Overlay,Vector3 Position,
    string? Bone,Matrix4x4 World)
{
    internal ushort Number=>Identify(Primary,Overlay);
    internal bool Valid=>Number!=0&&Race is >0 and <=9999&&float.IsFinite(Position.LengthSquared());
    internal static ushort Identify(ushort first,ushort overlay){
        // ActionTimeline.Key == emote/poseNN_loop, including resident 01–04.
        static ushort Loop(ushort id)=>id switch{
            1052 or 3124=>1, 1053 or 3126=>2, 1054 or 3182=>3, 1055 or 3184=>4,
            7405=>5, 7407=>6, _=>0
        };
        var a=Loop(first);var b=Loop(overlay);
        if(a!=0)return overlay==0||a==b?a:(ushort)0;
        return first is 0 or 3 or 783 or 9082 or 9084?b:(ushort)0;
    }
}

internal static unsafe partial class Scene
{
    // Called with the identity just obtained for this actor in the same framework
    // update. Copy transforms by value. No pointer or pose escapes to a worker.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static StandFrame Standing(ActorId actor,Vector3 position,Matrix4x4 root,PenEntry? active){
        if(!Compatibility.CanReadStand||actor.Address==0||actor.Draw==0||actor.Skeleton==0)return default;
        return StandingCore(actor,position,root,active);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static StandFrame StandingCore(ActorId actor,Vector3 position,Matrix4x4 root,PenEntry? active){
        var character=(Character*)actor.Address;
        var human=(Human*)actor.Draw;
        if((nint)character->GameObject.DrawObject!=actor.Draw||(nint)human->Skeleton!=actor.Skeleton)return default;
        var current=character->Timeline.TimelineSequencer.TimelineIds;
        if(current.Length<3)return default;
        var state=new StandFrame(human->RaceSexId,current[0],current[2],position,"n_root",root);
        if(!state.Valid||active==null||active.Gear.Id!=state.Number||active.Mesh?.Work.Spec.Stand is not {} source||
            source.Bone=="n_root")return state;

        return Attach(actor,state,source.Bone,ref active.BoneIndex);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static StandFrame Attach(ActorId actor,StandFrame state,string bone,ref int hint){
        if(!Compatibility.CanReadStand||!state.Valid||actor.Draw==0||actor.Skeleton==0)return state;
        var sk=((Human*)actor.Draw)->Skeleton;
        if((nint)sk!=actor.Skeleton)return state;
        if(sk->PartialSkeletonCount==0||sk->PartialSkeletons==null)return state;
        var pose=sk->PartialSkeletons[0].GetHavokPose(0);
        if(pose==null||pose->Skeleton==null)return state;
        var bones=pose->Skeleton->Bones;
        if(bones.Data==null||bones.Length is <=0 or >4096)return state;
        int index=hint;
        if((uint)index>=(uint)bones.Length||bones.Data[index].Name.String!=bone){
            index=-1;
            for(int i=0;i<bones.Length;i++)if(bones.Data[i].Name.String==bone){index=i;break;}
            hint=index;
        }
        if(index<0)return state;
        var matrix=Matrix4x4.Identity;
        if(pose->ModelInSync!=0&&pose->ModelPose.Data!=null&&index<pose->ModelPose.Length){
            if(!ToMatrix(pose->ModelPose.Data[index],out matrix))return state;
        }else{
            var local=pose->LocalPose;
            var parents=pose->Skeleton->ParentIndices;
            if(pose->LocalInSync==0||local.Data==null||parents.Data==null||local.Length<bones.Length||
               parents.Length!=bones.Length)return state;
            int depth=0;
            while(index>=0){
                if(index>=bones.Length||++depth>128||!ToMatrix(local.Data[index],out var m))return state;
                matrix*=m;
                int parent=parents.Data[index];
                if(parent>=index||parent< -1)return state;
                index=parent;
            }
        }
        var t=sk->Transform;
        if(!FxMath.TryTrs(t.Scale,t.Rotation,t.Position,out var world))return state;
        var result=matrix*world;
        return FxMath.Safe(result)&&Vector3.DistanceSquared(result.Translation,state.Position)<100
            ?state with{Bone=bone,World=result}:state;
    }
    private static bool ToMatrix(hkQsTransformf a,out Matrix4x4 transform)=>FxMath.TryTrs(
        new(a.Scale.X,a.Scale.Y,a.Scale.Z),new(a.Rotation.X,a.Rotation.Y,a.Rotation.Z,a.Rotation.W),
        new(a.Translation.X,a.Translation.Y,a.Translation.Z),out transform);
}

internal sealed partial class PenEntry
{
    internal int BoneIndex=-1;
    internal bool StandReady;
    internal ushort StandRace;
    internal PenFile? LoopFile;
    internal Task<string>? LoopRead;
    internal string? LoopHash;
    internal double NextLoopCheck;
    private Vector3 origin;
    private double stillAfter;
    private bool started;
    internal bool Still(Vector3 at,double time){
        if(!started){started=true;origin=at;}
        if(Vector3.DistanceSquared(at,origin)>.000009f){origin=at;stillAfter=time+.18;}
        return time>=stillAfter;
    }
}

internal sealed partial class PenSession
{
    internal StandFrame LastStand{get;private set;}
    internal StandFrame ReadStand(ActorId actor,Vector3 position,Matrix4x4 root,bool self){
        if(self)LastStand=default;
        if(!enabled||!settings.PenStanding||!Scene.Compatibility.CanReadStand||
            (self?!settings.PenSelf:!settings.PenRemote))return default;
        entries.TryGetValue((actor,Slot.Standing),out var entry);
        var state=Scene.Standing(actor,position,root,entry);
        if(self)LastStand=state;
        return state;
    }
    private bool MatchStand(PenEntry e,StandFrame sample,out Matrix4x4 anchor){
        anchor=default;e.StandReady=false;
        if(e.Mesh?.Work.Spec.Stand is not {} rule||!sample.Valid||sample.Number!=e.Gear.Id)return false;
        if(!e.Still(sample.Position,now)){e.Status="正在移动，站姿已收起";return false;}
        if(e.StandRace!=sample.Race||now>=e.NextLoopCheck){
            var file=resolver.Resolve(e.Actor,e.Self,StandBinding.Pap(sample.Race,sample.Number),StandBinding.MaxPap);
            if(file!=e.LoopFile||e.StandRace!=sample.Race){
                e.StandRace=sample.Race;e.LoopFile=file;e.LoopHash=null;e.BoneIndex=-1;
                e.LoopRead=file is {} pap?read.Begin(()=>PenFormat.Hex(pap.Read()),e.Cancel.Token):null;
            }
            e.NextLoopCheck=now+.45;
        }
        if(e.LoopFile==null){e.Status="等待角色收藏集中的站姿循环 PAP";return false;}
        if(e.LoopRead is {} job){
            if(!job.IsCompleted){e.Status="核对站姿循环";return false;}
            e.LoopHash=job.GetAwaiter().GetResult();e.LoopRead=null;
        }
        if(e.LoopHash==null||!rule.Loops.Contains(e.LoopHash,StringComparer.Ordinal)){
            e.Status="同号站姿来自其他作品，已收起";return false;
        }
        if(sample.Bone!=rule.Bone||!FxMath.Safe(sample.World)||sample.World==default){
            e.Status="等待人物挂点 "+rule.Bone;return false;
        }
        e.Status=$"站姿 {sample.Number:D2} · PAP 已匹配 · {rule.Bone}";
        anchor=sample.World;e.StandReady=true;
        return true;
    }
}
