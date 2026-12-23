using System.Collections.Concurrent;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

// Body materials can be supplied by a separate skin mod. Only a body MTRL
// and the skin textures it names may use the wearer's current collection.
// No equipment path goes through this queue, even for a missing file.
internal sealed class SkinFiles
{
    private sealed record Query(string Game,string Root,TaskCompletionSource<PenFile?> Reply,CancellationToken Token);
    private readonly ConcurrentQueue<Query> pending=new();
    internal static bool Accept(string name){
        if(!LocalFiles.GamePath(name)||!name.StartsWith("chara/",StringComparison.Ordinal))return false;
        if(name.EndsWith(".mtrl",StringComparison.Ordinal))
            return name.StartsWith("chara/human/c",StringComparison.Ordinal)&&name.Contains("/obj/body/b",StringComparison.Ordinal)
                &&name.Contains("/material/v",StringComparison.Ordinal);
        return name.EndsWith(".tex",StringComparison.Ordinal)
            &&!name.StartsWith("chara/equipment/",StringComparison.Ordinal)
            &&!name.StartsWith("chara/accessory/",StringComparison.Ordinal)
            &&!name.StartsWith("chara/weapon/",StringComparison.Ordinal);
    }
    internal Func<string,PenFile?> Worker(string root,CancellationToken token){
        var cache=new Dictionary<string,PenFile?>(StringComparer.Ordinal);
        return name=>{
            token.ThrowIfCancellationRequested();
            if(!Accept(name))return null;
            if(cache.TryGetValue(name,out var previous))return previous;
            if(cache.Count>=128)return null;
            var reply=new TaskCompletionSource<PenFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Enqueue(new(name,root,reply,token));
            return cache[name]=reply.Task.WaitAsync(token).GetAwaiter().GetResult();
        };
    }
    internal void Serve(Func<string,string> lookup){
        for(int i=0;i<8&&pending.TryDequeue(out var q);i++){
            if(q.Token.IsCancellationRequested){q.Reply.TrySetCanceled();continue;}
            PenFile? file=null;
            try{
                string path=lookup(q.Game);
                if(!string.IsNullOrEmpty(path)&&Path.IsPathFullyQualified(path)&&!path.StartsWith('\\')&&
                    (Path.GetExtension(path).Length==0||Path.GetExtension(q.Game).Equals(Path.GetExtension(path),StringComparison.OrdinalIgnoreCase))){
                    var relative=Path.GetRelativePath(q.Root,path);
                    if(!relative.StartsWith("..",StringComparison.Ordinal)&&!Path.IsPathRooted(relative))
                        file=PenFile.From(LocalFiles.ResolveChild(q.Root,relative),q.Game.EndsWith(".tex",StringComparison.Ordinal)?160<<20:1<<20);
                }
            }catch(Exception){ /* Missing, vanilla, or inaccessible: use the game fallback. */ }
            q.Reply.TrySetResult(file);
        }
    }
}
