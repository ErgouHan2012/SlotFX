namespace SlotFX.Core;

// Counts describe the current equipment snapshot, before the render queue.
// A running instance can still be waiting for a cue, the first frame or a layer.
internal readonly record struct PlaybackBudget(
    int PeerCandidates,int PeerPlaying,int PeerWorks,int SelfWorks,
    int Meshes,int ActiveLayers,long Triangles,int InstanceSkips,int TriangleSkips,
    int LayerSkips,int SlotClashes,int MutedLayers,int Failed)
{
    internal int Skipped=>InstanceSkips+TriangleSkips+LayerSkips+SlotClashes;
}

internal sealed partial class Playback
{
    internal const int TriangleBudget=400_000;
    private int instanceSkips,triangleSkips,layerSkips,slotClashes;
    private readonly HashSet<nint> peers=[],playingSources=[];

    private void ResetBudget(){
        instanceSkips=triangleSkips=layerSkips=slotClashes=0;
        peers.Clear();playingSources.Clear();
    }

    // Called by diagnostics/UI only. Count the source player once across
    // multiple slots and GPose copies. No names or object addresses leave here.
    internal PlaybackBudget Budget(){
        playingSources.Clear();
        int remote=0,local=0,meshes=0;
        foreach(var item in running.Values){
            if(item.Draw.HasValue)meshes++;
            if(item.Sample.Self){local++;continue;}
            remote++;
            if(!item.Draw.HasValue&&item.LayerCount==0)continue;
            playingSources.Add(item.Sample.Key.SourceAddress);
        }
        return new(peers.Count,playingSources.Count,remote,local,meshes,ActiveLayers,triangles,
            instanceSkips,triangleSkips,layerSkips,slotClashes,Suppressed,failed.Count);
    }
}
