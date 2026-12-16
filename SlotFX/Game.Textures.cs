using SlotFX.Core;
using Dalamud.Plugin.Services;
using Dalamud.Interface.Textures.TextureWraps;

namespace SlotFX.Game;

internal sealed class Textures(ITextureProvider provider,Action<string> report):IDisposable
{
    private readonly CancellationTokenSource cancel=new();
    private readonly Dictionary<(Rig,int),Task<IDalamudTextureWrap>> loading=new();
    private readonly HashSet<(Rig,int)> warned=new();
    internal nint Get(Rig rig,int image)
    {
        var key=(rig,image);
        if(!loading.TryGetValue(key,out var pending)){
            if(rig.Pixels is { } pixels){
                var p=pixels[image];
                var spec=Dalamud.Interface.Textures.RawImageSpecification.Bgra32(p.Width,p.Height);
                pending=provider.CreateFromRawAsync(spec,p.Bgra,"SlotFX / Penumbra "+image,cancel.Token);
            }else pending=provider.CreateFromImageAsync(rig.Images[image],"SlotFX / image "+image,cancel.Token);
            loading.Add(key,pending);
        }
        if(pending.IsCompletedSuccessfully)return unchecked((nint)pending.Result.Handle.Handle);
        if(pending.IsFaulted && warned.Add(key))report($"第 {image+1} 张贴图无法读取 "+pending.Exception!.GetBaseException().Message);
        return 0;
    }
    internal bool Prepare(Rig rig){
        if(rig.Pixels is not {} pixels)return false;
        bool ready=true;
        for(int image=0;image<pixels.Length;image++)ready&=Get(rig,image)!=0;
        return ready;
    }
    internal void Prune(IReadOnlySet<Rig> visible){
        foreach(var key in loading.Keys.Where(k=>!visible.Contains(k.Item1)).ToArray()){
            if(loading.Remove(key,out var pending))_=DisposeAfter(pending);
            warned.Remove(key);
        }
    }
    public void Dispose(){
        cancel.Cancel();
        foreach(var task in loading.Values){
            if(task.IsCompletedSuccessfully)task.Result.Dispose();
            else _=DisposeAfter(task);
        }
        loading.Clear();cancel.Dispose();
    }
    private static async Task DisposeAfter(Task<IDalamudTextureWrap> task){
        try{(await task.ConfigureAwait(false)).Dispose();}catch(Exception){ /* Texture creation was cancelled or failed. */ }
    }
}
