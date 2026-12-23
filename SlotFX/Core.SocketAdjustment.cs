namespace SlotFX.Core;

// A setting identifies a target in its owning work only. No actor, pointer,
// bone name or package path is ever taken from a saved placement.
[Serializable]
public sealed record SocketAdjustment(int Target,float Size=1,float X=0,float Y=0,float Z=0)
{
    internal bool Sane=>Target is >=0 and <=65535&&Size is >=.05f and <=5&&X is >=-5 and <=5&&Y is >=-5 and <=5&&Z is >=-5 and <=5;
    internal bool Neutral=>Size==1&&X==0&&Y==0&&Z==0;
    internal Matrix4x4 Matrix=>Matrix4x4.CreateScale(Size)*Matrix4x4.CreateTranslation(X,Y,Z);

    // Target 0 is the trial work as a whole, 1..12 are its layer numbers.
    // An ordinary gear piece uses its own EID numbers instead.
    internal static bool Valid(SocketAdjustment[]? items){
        if(items==null)return true;
        if(items.Length>32)return false;
        for(int i=0;i<items.Length;i++){
            if(items[i] is not {Sane:true})return false;
            for(int j=0;j<i;j++)if(items[j].Target==items[i].Target)return false;
        }
        return true;
    }
    internal static SocketAdjustment? Find(SocketAdjustment[]? items,int target){
        if(items is {Length:<=32})foreach(var item in items)
            if(item is {Sane:true,Neutral:false}&&item.Target==target)return item;
        return null;
    }
    internal static SocketAdjustment[]? Set(SocketAdjustment[]? items,SocketAdjustment edit){
        if(!edit.Sane)return items;
        var next=Valid(items)&&items!=null?items.Where(x=>x.Target!=edit.Target&&!x.Neutral).ToList():[];
        if(!edit.Neutral)next.Add(edit);
        if(next.Count>32)return items;
        next.Sort((a,b)=>a.Target.CompareTo(b.Target));
        return next.Count==0?null:next.ToArray();
    }
    internal static bool Same(SocketAdjustment[]? a,SocketAdjustment[]? b)=>
        ReferenceEquals(a,b)||(a??[]).AsSpan().SequenceEqual(b??[]);
}

internal static class SocketSpace
{
    internal static bool Prop(Project work)=>work.Spec.Stand is {Bone:not "n_root"};
    internal static bool Adjustable(EffectLayer layer)=>layer.Info.Follow==Follow.Point&&layer.BoneIndex>=0;
    internal static bool HasSockets(Project work){
        if(Prop(work))return true;
        foreach(var layer in work.Layers)if(Adjustable(layer))return true;
        return false;
    }
    // A native lease accepts only a point. Use an existing local sampler
    // when a work needs a full matrix. Leave untouched root works alone.
    internal static uint Requested(Project p,bool moved,SocketAdjustment[]? edits){
        if(!moved&&edits==null&&!Prop(p))return 0;
        bool whole=Prop(p)||moved&&HasSockets(p);
        uint mask=0;
        for(int i=0;i<p.Layers.Length;i++){
            var layer=p.Layers[i];
            if(!layer.Info.Attached&&(whole||Adjustable(layer)&&SocketAdjustment.Find(edits,i+1)!=null))mask|=1u<<i;
        }
        return mask;
    }
    // System.Numerics uses row vectors. A local edit precedes its socket,
    // whose model matrix already contains the single whole-work adjustment.
    internal static Matrix4x4 World(EffectLayer layer,Pose? pose,in Matrix4x4 model,SocketAdjustment? edit){
        if(!Adjustable(layer))return model;
        if(pose==null||(uint)layer.BoneIndex>=(uint)pose.Global.Length)return default;
        if(layer.Info.NativeMotion){
            // The emitter already contains the authored trajectory. Apply
            // just the edit about its current pivot, never the trajectory twice.
            if(edit==null)return model;
            var pivot=pose.Global[layer.BoneIndex];
            if(!Matrix4x4.Invert(pivot,out var inverse)||!FxMath.Safe(inverse))return default;
            return inverse*edit.Matrix*pivot*model;
        }
        var joint=layer.Info.Attached?layer.AttachmentMatrix(pose,model):pose.Global[layer.BoneIndex]*model;
        return edit==null?joint:edit.Matrix*joint;
    }
}

// The framework tick owns all times and admission. A second, late sample
// updates only held geometry, without replaying the local emitter program.
internal interface ISampledEffect:IEffect
{
    void Evaluate(double time,in Matrix4x4 anchor,bool seek,bool captureHeld);
    void Collect(List<MeshFrame> frames);
    bool Reanchor(List<MeshFrame> frames,ref int index,int end,in Matrix4x4 anchor);
}
