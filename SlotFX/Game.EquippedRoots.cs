using System.Runtime.CompilerServices;
using Dalamud.Plugin.Services;
using SlotFX.Core;
using SlotFX.Wardrobe;
using Human=FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human;

namespace SlotFX.Game;

// Ordinary equipment triggers (self, paired and pose copies). The framework
// has already accepted each work and advanced its timeline. Only re-sample
// its exact actor on the same thread, just before recording the scene.
// Wardrobe items precede this range. Ground marks follow it.
internal sealed class EquippedRoots(Func<Instance,bool> permit)
{
    private sealed class Subject
    {
        internal readonly LatePose Guard=new();
        internal bool Available,Checked,Character;
        internal Vector3 Before,Position;
        internal Matrix4x4 Root;
    }
    private readonly record struct Row(InstanceId Key,Instance Item,Subject Subject,int Start,int Count);
    private readonly List<Row> rows=new(16);
    private readonly Dictionary<ActorId,Subject> actors=[];
    private readonly List<Subject> pool=[];
    private readonly HashSet<Instance> visible=new(ReferenceEqualityComparer.Instance);
    private List<MeshFrame>? destination;
    private int thread;
    internal bool Pending=>destination!=null&&rows.Count!=0;
    internal bool Revoked {get;private set;}
    internal int Resampled {get;private set;}
    internal int Moved {get;private set;}
    internal int Dropped {get;private set;}

    internal void Clear(){
        visible.Clear();Reset();
    }
    private void Reset(){
        foreach(var value in actors.Values)value.Guard.Reset();
        actors.Clear();rows.Clear();destination=null;Revoked=false;
    }
    private static bool Current(Playback playback,Row row)=>
        playback.Running.TryGetValue(row.Key,out var live)&&ReferenceEquals(live,row.Item);
    internal bool Collect(Playback playback,IObjectTable objects,List<MeshFrame> frames){
        bool retired=false;
        foreach(var old in rows)if(!Current(playback,old))retired|=visible.Remove(old.Item);
        Reset();
        thread=Environment.CurrentManagedThreadId;destination=frames;
        foreach(var (key,item) in playback.Running){
            int first=frames.Count;
            item.Collect(frames);
            if(frames.Count==first){retired|=visible.Remove(item);continue;}
            if(!actors.TryGetValue(key.Actor,out var actor)){
                if(pool.Count<=actors.Count)pool.Add(new());
                actor=pool[actors.Count];actors.Add(key.Actor,actor);
                actor.Checked=actor.Available=false;
                try{actor.Available=actor.Guard.Watch(key.Actor,objects,frames,out actor.Before);}
                catch(Exception){ /* The object table can disappear at logout. */ }
            }
            rows.Add(new(key,item,actor,first,frames.Count-first));
        }
        return retired;
    }
    private bool Update(Row row,Playback playback,IObjectTable objects,List<MeshFrame> frames,uint zone){
        var sample=row.Item.Sample;
        if(zone==0||row.Key.Actor.Territory!=zone||sample.Key!=row.Key.Actor||!sample.Authorized||
            !Current(playback,row)||!permit(row.Item))return false;
        var actor=row.Subject;
        if(!actor.Checked){
            actor.Checked=true;
            bool found=actor.Available;
            actor.Available=false;
            if(found)actor.Available=actor.Guard.Resample(objects,out actor.Root,out actor.Position,out actor.Character);
            if(actor.Available)Resampled++;
        }
        if(!actor.Available||!Scene.LiveAnchor(row.Item,actor.Root,actor.Before,actor.Position,actor.Character,out var anchor))return false;
        if(anchor==sample.Root)return true;
        if(!row.Item.Reanchor(frames,row.Start,row.Count,anchor))return false;
        Moved++;
        return true;
    }
    internal bool Refresh(Playback playback,IObjectTable objects,List<MeshFrame> frames,uint zone){
        if(!Pending||!ReferenceEquals(destination,frames)||thread!=Environment.CurrentManagedThreadId)return false;
        destination=null;
        bool removed=false;
        // Run before the dressing room removes any earlier entries.
        for(int i=rows.Count-1;i>=0;i--){
            var row=rows[i];
            if(row.Start<0||row.Count>frames.Count-row.Start)continue;
            try{
                if(Update(row,playback,objects,frames,zone)){
                    visible.Add(row.Item);continue;
                }
            }
            catch(Exception){ /* An actor becoming unavailable invalidates only its range. */ }
            // Cancel older pending scenes at the transition only. An
            // unavailable peer must not keep clearing everyone else's frames.
            Revoked|=visible.Remove(row.Item);
            frames.RemoveRange(row.Start,row.Count);Dropped++;removed=true;
        }
        return removed;
    }
}

internal static unsafe partial class Scene
{
    // Called only for a live, revalidated Human. Equipment determines
    // eligibility while the authored root or standing bone determines pose.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool LiveAnchor(Instance item,in Matrix4x4 root,Vector3 before,Vector3 position,bool character,out Matrix4x4 anchor){
        anchor=root;
        var actor=item.Sample.Key;
        var slot=item.Choice.Binding.Slot;
        var expected=item.Sample.Gear;
        if(slot==Slot.Standing){
            if(!character||actor.IsPose||!Compatibility.CanReadStand||
                Vector3.DistanceSquared(before,position)>.000009f||item.Choice.Project.Spec.Stand is not {} rule)return false;
            var now=Standing(actor,position,root,null);
            if(!now.Valid||now.Number!=expected.Id)return false;
            if(rule.Bone!="n_root")now=Attach(actor,now,rule.Bone,ref item.StandingBone);
            anchor=now.World;
            return now.Bone==rule.Bone&&FxMath.Safe(anchor)&&anchor!=default;
        }
        var human=(Human*)actor.Draw;
        if((uint)slot<SlotRules.Wearables){
            var gear=human->EquipmentModels[(int)slot];
            return gear.Id==expected.Id&&gear.Variant==expected.Variant;
        }
        if(slot==Slot.Facewear)return Compatibility.CanReadFacewear&&ReadFacewear(human)==expected;
        if(!character||!slot.IsWeapon()||!Compatibility.CanReadHands)return false;
        Span<Gear> hands=stackalloc Gear[SlotRules.Count];
        hands.Clear();ReadHands(actor.Address,hands);
        return hands[(int)slot]==expected;
    }
}
