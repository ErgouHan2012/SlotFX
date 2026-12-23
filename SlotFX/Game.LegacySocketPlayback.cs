using SlotFX.Core;

namespace SlotFX.Game;

internal sealed partial class PenSession
{
    private ActorId localOwner;
    private readonly Dictionary<Project,PenSocketPlayback> folders=[];
    internal PenSocketPlayback? LegacyPlacement(Project p)=>folders.GetValueOrDefault(p);
    internal IEnumerable<PenSocketPlayback> PreparedSockets(){
        foreach(var e in entries.Values)if(e.Placement is {Lights:not null} sample)yield return sample;
        foreach(var sample in folders.Values)if(sample.Lights!=null)yield return sample;
    }
    // A legacy folder is already mounted by the user's opt-in trust flow.
    // Do not create another mapping, change the remote choice or bypass the
    // editor's live owner and file checks to obtain a local matrix.
    internal Choice PlaceLegacy(Choice c,ActorId owner,Gear gear){
        var p=c.Project;
        if(p.FromPen||p.DirectSockets||p.Spec.Stand!=null||!c.Enabled||!c.ShowFx||!c.Binding.Matches(gear)||
            owner!=localOwner||!Accepts(owner,true)||!settings.LegacyFolders||!legacy.Ready(p)||
            !settings.Works.TryGetValue(p.Spec.Id,out var local)||local is not {Self:true}||!local.Trusted(p))return c;
        uint mask=SocketSpace.Requested(p,c.Scale!=1||c.Offset!=default,c.Sockets)&~c.MuteMask;
        if(mask==0)return c;
        if(folders.TryGetValue(p,out var state)&&(state.Owner!=owner||state.Requested!=mask)){
            DropFolder(p,state);state=null;
        }
        if(state==null)folders.Add(p,state=new(mask,[]){Owner=owner});
        state.Seen=epoch;
        PreparePlacement(p,state,null);
        return state.Uploaded&&state.Supported!=0?c with{SampleMask=state.Supported}:c;
    }
    private IEffect LegacyStart(Project p,EffectLayer layer,ActorId owner,Vector3 position){
        if(owner==localOwner&&folders.TryGetValue(p,out var state)&&state.Seen==epoch&&state.Uploaded&&
           state.Owner==owner&&state.Player is {} player&&Array.IndexOf(p.Layers,layer) is >=0 and var n&&
           (state.Supported&(1u<<n))!=0){
            legacy.VerifyLayer(p,layer,owner);
            return player.Start(layer);
        }
        return legacy.Start(p,layer,owner,position);
    }
    private void DropFolder(Project p,PenSocketPlayback state){
        folders.Remove(p);bytes-=state.Bytes;state.Dispose();
    }
    private void RetireLegacy(bool all){
        foreach(var (p,sample) in folders)
            if(all||sample.Seen!=epoch)DropFolder(p,sample);
    }
}
