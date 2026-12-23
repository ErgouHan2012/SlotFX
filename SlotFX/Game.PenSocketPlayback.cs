using SlotFX.Core;
using SlotFX.Wardrobe;

namespace SlotFX.Game;

internal sealed partial class PenEntry
{
    internal PenSocketPlayback? Placement;
    internal uint SampleMask=>Placement is {Uploaded:true} p?p.Supported&p.Active:0;
}

// One optional sampler per local Pen work. Its inputs are snapshots of the
// same actor collection that already passed the ordinary layer checks.
internal sealed class PenSocketPlayback(uint requested,int[] revisions):IDisposable
{
    internal readonly uint Requested=requested;
    internal uint Active=requested;
    internal ActorId Owner;
    internal int Seen;
    internal uint Supported;
    internal long Bytes;
    internal double Retry;
    internal bool Uploaded,Done;
    internal PortableLight? Lights;
    internal PortableLightPlayer? Player;
    internal Task<PortableLight?>? Reading;
    internal CancellationTokenSource? Stop;
    internal bool Matches(PenEntry e,uint mask){
        if(Requested!=mask||revisions.Length!=e.Lights.Length)return false;
        for(int i=0;i<revisions.Length;i++)
            if((mask&(1u<<i))!=0&&revisions[i]!=e.Lights[i].Revision)return false;
        return true;
    }
    public void Dispose(){
        Stop?.Cancel();Stop?.Dispose();Stop=null;
        Lights=null;Player=null;Reading=null;Uploaded=false;
    }
    internal static PortableLight? Decode(Project work,uint mask,Dictionary<string,PenFile> files,
        Func<string,byte[]?> vanilla,CancellationToken token){
        if(!work.FromPen){
            // Only an already trusted legacy folder can reach this path.
            // Game-only AVFX and unsupported texture layouts remain native.
            work.ConfirmResources();
            foreach(var (path,file) in work.Paths){
                token.ThrowIfCancellationRequested();
                if(PenFile.From(file,24<<20) is {} snapshot)files.Add(path,snapshot);
            }
        }
        var aliases=new Dictionary<string,EffectLayer>(StringComparer.Ordinal);
        var mounts=new Dictionary<string,PenFile>(files,StringComparer.Ordinal);
        for(int i=0;i<work.Layers.Length;i++){
            if((mask&(1u<<i))==0)continue;
            token.ThrowIfCancellationRequested();
            var layer=work.Layers[i];
            if(!files.TryGetValue(layer.GamePath,out var file)||aliases.ContainsKey(layer.GamePath))continue;
            string hash=PenFormat.Hex(file.Read());
            if(!work.FromPen&&work.ResourceHashes[layer.GamePath]!=hash)throw new IOException("已信任的光效文件已变化");
            string path=PenFormat.LayerPath(hash[..20],i);
            aliases.Add(layer.GamePath,layer with{GamePath=path});
            mounts[path]=file;
        }
        var result=PortableLight.Sample(work,mounts,aliases,vanilla,token,true,selected:mask);
        foreach(var file in files.Values){
            token.ThrowIfCancellationRequested();
            if(!file.Current())throw new IOException("本地挂点资源已变化");
        }
        return result;
    }
}

internal sealed partial class PenSession
{
    private void DropPlacement(PenEntry e){
        if(e.Placement is not {} previous)return;
        e.Placement=null;bytes-=previous.Bytes;
        previous.Dispose();
    }
    private void CheckPlacement(PenEntry e,PenSettings? options,Playback playback){
        // Let required attachment data finish its existing reservation first.
        // Otherwise faster ambient files can prevent the original joints
        // from ever starting, even when both decoded results fit together.
        if(!e.Self||options==null||e.Requested==0||(e.Requested&e.BoneMask)!=0&&e.Bones==null||e.Mesh?.Work is not {} p){
            DropPlacement(e);return;
        }
        bool moved=options.Size!=1||options.X!=0||options.Y!=0||options.Z!=0;
        uint mask=SocketSpace.Requested(p,moved,options.Sockets)&e.Ready&e.Requested;
        if(e.Placement is {Uploaded:true,Supported:>0} previous&&(mask&~previous.Requested)==0&&
           (previous.Requested&e.Ready&e.Requested)==previous.Requested&&previous.Matches(e,previous.Requested)){
            uint keep=0;
            if((e.SampleMask&~mask)!=0&&playback.Running.TryGetValue(new(e.Actor,e.Slot,p.Spec.Id),out var live)&&
               ReferenceEquals(live.Choice.Project,p))keep=live.UntilNativeCue(now,mask);
            if((mask|keep)!=0){previous.Active=mask|keep;return;}
        }
        if(mask==0||e.Placement?.Matches(e,mask)==false)DropPlacement(e);
        if(mask==0)return;
        var state=e.Placement??=new(mask,e.Lights.Select(x=>x.Revision).ToArray());
        PreparePlacement(p,state,e);
    }
    private void PreparePlacement(Project p,PenSocketPlayback state,PenEntry? e){
        if(state.Done||now<state.Retry)return;
        uint mask=state.Requested;
        try{
            if(state.Reading==null){
                // Only the aggregate limit may be disabled. The decoder's
                // reservation remains a hard per-work bound in either mode.
                const long reserve=128L<<20;
                if(!settings.UnlimitedEffects&&bytes+reserve>DecodeBudget){state.Retry=now+1;return;}
                var files=new Dictionary<string,PenFile>(StringComparer.Ordinal);
                if(e!=null)for(int i=0;i<e.Lights.Length;i++){
                    if((mask&(1u<<i))==0)continue;
                    var ticket=e.Lights[i];
                    if(ticket.Source is not {} file||ticket.Textures is not {} paths||ticket.Resolved is not {} textures)return;
                    files.Add(p.Layers[i].GamePath,file);
                    for(int n=0;n<paths.Length;n++)if(textures[n] is {} texture){
                        if(files.TryGetValue(paths[n],out var previous)&&previous!=texture)return;
                        files[paths[n]]=texture;
                    }
                }
                state.Stop=e==null?new CancellationTokenSource():CancellationTokenSource.CreateLinkedTokenSource(e.Cancel.Token);
                var token=state.Stop.Token;
                state.Bytes=reserve;bytes+=reserve;
                var source=legacy;
                state.Reading=read.Begin(()=>PenSocketPlayback.Decode(p,mask,files,source.OriginalLight,token),token);
                // Even an already completed worker crosses a tick boundary.
                // A replacement using the same mask must retire old handles.
                return;
            }
            if(!state.Reading.IsCompleted)return;
            var lights=state.Reading.GetAwaiter().GetResult();
            state.Stop?.Dispose();state.Stop=null;state.Reading=null;state.Done=true;
            state.Supported=lights?.Supported(p,mask,true)??0;
            if(state.Supported==0)lights=null;
            long cost=lights?.Bytes??0;
            if(cost>state.Bytes)throw new InvalidDataException("本机挂点光效超过解码预算");
            bytes+=cost-state.Bytes;state.Bytes=cost;
            state.Lights=lights;
            if(lights!=null)state.Player=new(lights);
            state.Uploaded=!RequireUpload||lights==null;
        }catch(Exception ex) when(ex is not OutOfMemoryException){
            // Never fail the mesh or native siblings for an optional sampler.
            bytes-=state.Bytes;state.Bytes=0;
            state.Dispose();state.Done=false;state.Supported=0;state.Retry=now+6;
        }
    }
}
