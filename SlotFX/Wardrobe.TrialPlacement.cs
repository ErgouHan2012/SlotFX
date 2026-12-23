using SlotFX.Core;

namespace SlotFX.Wardrobe;

// A changed outfit can reuse its rig, animation epoch and live attachments
// while the existing wardrobe worker prepares the optional color mip.
internal static class TrialSampling
{
    internal static bool NeedsChange(LocalEffect work,OutfitPiece piece){
        if(piece.Manual!=null||work.Trimmed)return false;
        bool whole=SocketAdjustment.Find(piece.Sockets,0)!=null;
        uint mask=SocketSpace.Requested(work.Project,whole,piece.Sockets);
        if(mask==0)return work.MoreLights;
        return !work.MoreLights&&work.Portable is {} original&&original.Supported(work.Project,mask,true)!=mask;
    }
    internal static LocalEffect Prepare(LocalEffect work,Func<string,byte[]?> vanilla,CancellationToken token){
        if(work.MoreLights)return work.Resample(false,null,vanilla,token);
        // Retain the other layers as well. A future native disconnect must
        // still have the original independent preview available.
        uint all=SocketSpace.Requested(work.Project,true,null);
        var next=PortableLight.Sample(work.Project,work.Mounts,work.Aliases,vanilla,token,true,work.Portable,all);
        return work with{MoreLights=true,Portable=next};
    }
}

internal sealed partial class DressingRoom
{
    internal uint TrialNativeOnly(LoadedPiece item)=>animations.FirstOrDefault(a=>ReferenceEquals(a.Piece,item.Piece))?.Player.NativeOnly??0;
    internal void PrepareTrial(LoadedPiece item){
        if(Loading||Error!=null||item.Effect is not {} work||!TrialSampling.NeedsChange(work,item.Piece))return;
        // A synchronized reset keeps rendering the unedited local sampler
        // until the native cue. Do not discard it while the photo is held.
        if(work.MoreLights&&animations.Any(a=>ReferenceEquals(a.Piece,item.Piece)&&a.Player.ReturningToNative))return;
        Change(item.Piece);
    }
    internal bool TuneTrial(LoadedPiece item,SocketAdjustment next){
        if(Loading||!next.Sane||!Worn.Any(x=>ReferenceEquals(x,item)))return false;
        if(item.Effect is {} work){
            if(!SocketSpace.HasSockets(work.Project))return false;
            if(next.Target!=0&&((uint)(next.Target-1)>=(uint)work.Project.Layers.Length||
                !SocketSpace.Adjustable(work.Project.Layers[next.Target-1])))return false;
        }else if(item.Model?.Light is not {} gear||!gear.Cues.Any(c=>c.Socket.Eid==next.Target&&
                 c.Socket.Adjustable(item.Key.Slot.IsWeapon())))return false;
        item.Piece.Sockets=SocketAdjustment.Set(item.Piece.Sockets,next);
        return true;
    }
}
