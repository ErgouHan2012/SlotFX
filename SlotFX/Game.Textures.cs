using SlotFX.Core;
using SlotFX.Render;
using Dalamud.Plugin.Services;
using Dalamud.Interface.Textures.TextureWraps;

namespace SlotFX.Game;

internal sealed class Textures(ITextureProvider provider,Action<string> report,nint device=0):IDisposable
{
    // The renderer and its keep-set use rig identity. A value-equal clone
    // must not inherit an upload or warning that will retire with its source.
    private readonly record struct View(Rig Rig,int Image){
        public bool Equals(View other)=>Image==other.Image&&ReferenceEquals(Rig,other.Rig);
        public override int GetHashCode()=>HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Rig),Image);
    }
    private readonly Dictionary<Rig,CancellationTokenSource> transfers=new(ReferenceEqualityComparer.Instance);
    private CancellationToken UploadToken(Rig rig){
        if(!transfers.TryGetValue(rig,out var stop))transfers.Add(rig,stop=new());
        return stop.Token;
    }
    private readonly Dictionary<View,Task<IDalamudTextureWrap>> loading=new();
    private readonly HashSet<View> warned=new();
    // Immutable surfaces can survive a dye or option change. Equality here
    // is buffer identity only. Decoded data is compared on the loader thread.
    private sealed class Shared(RawPixels pixels,Owned owner,nint image)
    {
        internal readonly RawPixels Pixels=pixels;
        internal readonly Owned Owner=owner;
        internal readonly nint Image=image;
        internal int References=1;
    }
    private readonly Dictionary<View,Shared> mipViews=new();
    private readonly Dictionary<RawPixels,Shared> surfaces=[];
    internal int UploadedSurfaces=>surfaces.Count;
    private const int Budget=24<<20;
    private int copied;
    internal void BeginFrame()=>copied=0;
    internal nint Get(Rig rig,int image)
    {
        var key=new View(rig,image);
        if(mipViews.Count!=0&&mipViews.TryGetValue(key,out var print))return print.Image;
        if(warned.Count!=0&&warned.Contains(key))return 0;
        try{return Load(key);}
        catch(Exception e)when(e is not OutOfMemoryException){
            if(warned.Add(key))report($"第 {image+1} 张贴图无法上传 "+e.GetBaseException().Message);
            return 0;
        }
    }
    private nint Load(View key){
        var (rig,image)=key;
        if(!loading.TryGetValue(key,out var pending)){
            if(rig.Pixels is { } pixels){
                var p=pixels[image];
                if(device!=0&&!p.Mips.IsEmpty){
                    if(surfaces.TryGetValue(p,out var copy)){
                        mipViews.Add(key,copy);
                        copy.References++;
                        return copy.Image;
                    }
                    // Throttle new immutable surfaces. Prepared outfits are
                    // swapped as a unit, and keep drawing while others upload.
                    if(copied>0&&p.UploadBytes>Budget-copied)return 0;
                    var holder=new Owned();
                    try{
                        var srv=PrintTexture.Create(holder,device,p);
                        var value=new Shared(p,holder,srv);
                        surfaces.Add(p,value);mipViews.Add(key,value);
                        copied+=p.UploadBytes;return srv;
                    }catch(Exception e)when(e is not OutOfMemoryException){
                        holder.Dispose();report("贴图使用单层分辨率 · "+e.GetBaseException().Message);
                    }
                }
                var spec=Dalamud.Interface.Textures.RawImageSpecification.Bgra32(p.Width,p.Height);
                pending=provider.CreateFromRawAsync(spec,p.Bgra,"SlotFX / Penumbra "+image,UploadToken(rig));
            }else pending=provider.CreateFromImageAsync(rig.Images[image],"SlotFX / image "+image,UploadToken(rig));
            loading.Add(key,pending);
        }
        if(pending.IsCompletedSuccessfully){
            var handle=unchecked((nint)pending.Result.Handle.Handle);
            if(handle==0&&warned.Add(key))report($"第 {image+1} 张贴图句柄为空");
            return handle;
        }
        if(pending.IsFaulted && warned.Add(key))report($"第 {image+1} 张贴图无法读取 "+pending.Exception!.GetBaseException().Message);
        if(pending.IsCanceled&&warned.Add(key))report($"第 {image+1} 张贴图上传已取消");
        return 0;
    }
    internal bool Prepare(Rig rig){
        if(rig.Pixels is not {} pixels)return false;
        bool ready=true;
        for(int image=0;image<pixels.Length;image++)ready&=Get(rig,image)!=0;
        return ready;
    }
    internal bool Failed(Rig rig){
        foreach(var key in warned)if(ReferenceEquals(key.Rig,rig))return true;
        return false;
    }
    internal void Prune(IReadOnlySet<Rig> visible){
        foreach(var key in mipViews.Keys.Where(k=>!visible.Contains(k.Rig)).ToArray()){
            if(!mipViews.Remove(key,out var item)||--item.References!=0)continue;
            surfaces.Remove(item.Pixels);item.Owner.Dispose();
        }
        foreach(var (rig,stop) in transfers){
            if(visible.Contains(rig))continue;
            transfers.Remove(rig);_=CancelUploads(stop);
        }
        foreach(var key in loading.Keys.Where(k=>!visible.Contains(k.Rig)).ToArray()){
            if(loading.Remove(key,out var pending))_=DisposeAfter(pending);
        }
        warned.RemoveWhere(k=>!visible.Contains(k.Rig));
    }
    public void Dispose(){
        foreach(var print in surfaces.Values)print.Owner.Dispose();
        surfaces.Clear();mipViews.Clear();warned.Clear();
        foreach(var stop in transfers.Values)_=CancelUploads(stop);
        transfers.Clear();
        foreach(var task in loading.Values){
            if(task.IsCompletedSuccessfully)task.Result.Dispose();
            else _=DisposeAfter(task);
        }
        loading.Clear();
    }
    // Signal immediately without running host cancellation callbacks on the
    // drawing thread. Still dispose any result delivered after cancellation.
    private static async Task CancelUploads(CancellationTokenSource stop){
        try{await stop.CancelAsync().ConfigureAwait(false);}
        catch(Exception){ /* A provider callback must not block the rest of the cleanup. */ }
        finally{stop.Dispose();}
    }
    private static async Task DisposeAfter(Task<IDalamudTextureWrap> task){
        try{(await task.ConfigureAwait(false)).Dispose();}catch(Exception){ /* Texture creation was cancelled or failed. */ }
    }
}
