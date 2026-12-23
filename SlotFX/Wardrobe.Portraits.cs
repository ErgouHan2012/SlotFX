using SlotFX.Core;
using SlotFX.Render;

namespace SlotFX.Wardrobe;

// Offscreen, once per save. No game device, player data, frame-buffer capture,
// AVFX creation or readback from the game. Store only a random ID in config.
internal sealed class Portraits
{
    internal const int Width=288,Height=192;
    private readonly SemaphoreSlim one=new(1,1);
    private readonly Dictionary<Outfit,(CancellationTokenSource Cancel,Task<byte[]> Result)> jobs=new();
    private string directory="";
    internal bool Pending(Outfit outfit)=>jobs.ContainsKey(outfit);
    internal bool Working=>jobs.Count>0;
    internal void SetDirectory(string config){
        if(string.IsNullOrWhiteSpace(config)||!Path.IsPathFullyQualified(config))return;
        directory=Path.Combine(config,"FittingRoom");
    }
    internal string? FileName(Outfit outfit)=>directory!=""&&Guid.TryParseExact(outfit.Preview,"N",out var id)
        ?Path.Combine(directory,id.ToString("N")+".png"):null;
    internal void Make(Outfit set,LoadedPiece[] pieces,CancellationToken lifetime){
        if(directory.Length==0||pieces.Length==0||jobs.Count>=4)return;
        var cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token=cancel.Token;
        var job=Task.Run(async ()=>{
            await one.WaitAsync(token).ConfigureAwait(false);
            try{return Render(pieces,token);}
            finally{one.Release();}
        },token);
        _=job.ContinueWith(t=>{_=t.Exception;},CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        jobs[set]=(cancel,job);
    }
    internal bool Finish(IReadOnlyList<Outfit> sets){
        if(jobs.Count==0)return false;
        bool saved=false;
        foreach(var (set,task) in jobs.Where(p=>p.Value.Result.IsCompleted).ToArray()){
            jobs.Remove(set);task.Cancel.Dispose();
            if(!sets.Contains(set)||!task.Result.IsCompletedSuccessfully)continue;
            try{
                Directory.CreateDirectory(directory);
                if(File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))continue;
                string id=Guid.NewGuid().ToString("N");
                using(var file=new FileStream(Path.Combine(directory,id+".png"),FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    file.Write(task.Result.Result);
                set.Preview=id;saved=true;
            }catch(Exception){ /* Saving a preview is optional. */ }
        }
        return saved;
    }
    internal void Drop(Outfit old){
        if(jobs.Remove(old,out var task)){task.Cancel.Cancel();task.Cancel.Dispose();}
        try{
            var path=FileName(old);
            if(path!=null&&File.Exists(path)&&!File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)
               &&!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))File.Delete(path);
        }catch(Exception){ /* A locked thumbnail never blocks an outfit change. */ }
    }
    internal void Cancel(){
        foreach(var job in jobs.Values){job.Cancel.Cancel();job.Cancel.Dispose();}
        jobs.Clear();
    }
    internal static byte[] Render(LoadedPiece[] pieces,CancellationToken token){
        // A detached effect rig has no valid fitting-room bind pose. Omit it
        // unless an actual body is available to sample its precise EID.
        if(pieces.Any(p=>p.Model?.LightOnly==true))pieces=pieces.Where(p=>p.Model?.LightOnly!=true).ToArray();
        if(pieces.Length==0)throw new InvalidDataException("装备光效需在角色上预览");
        var gear=pieces.Where(x=>x.Model!=null).ToArray();
        var effects=pieces.Where(x=>x.Effect!=null).ToArray();
        var pixels=new byte[Width*Height*4];
        using var gpu=new SoftwarePreview();
        if(gear.Length==0||effects.Length==0)Panel(gpu,pieces,token,pixels,0,Width);
        else{
            Panel(gpu,gear,token,pixels,0,Width*3/5);
            Panel(gpu,effects,token,pixels,Width*3/5,Width-Width*3/5);
        }
        using var result=new MemoryStream();
        PreviewPng.Write(result,Width,Height,pixels);
        return result.ToArray();
    }
    private static void Panel(SoftwarePreview gpu,LoadedPiece[] pieces,CancellationToken token,byte[] dest,int left,int width){
        var frames=new List<MeshFrame>();
        var low=new Vector3(float.MaxValue);
        var high=new Vector3(float.MinValue);
        foreach(var piece in pieces){
            token.ThrowIfCancellationRequested();
            var rig=piece.Rig;
            var project=piece.Effect?.Project;
            var pose=new Pose(rig);
            pose.Evaluate(project?.Clip,(float)Math.Min(1.2,(project?.Seconds??0)*.25));
            if(!pose.Valid)continue;
            var world=project?.Local??Matrix4x4.Identity;
            frames.Add(new(rig,pose,world));
            foreach(var part in rig.Parts){
                var g=rig.Geometry[part.Geometry];
                var used=new bool[g.Vertices.Length];
                foreach(uint index in g.Triangles){
                    if(used[index])continue;
                    used[index]=true;
                    ref var v=ref g.Vertices[index];
                    var pos=v.Position;
                    if(part.Skin>=0){
                        var palette=pose.Palettes[part.Skin];
                        pos=Vector3.Zero;
                        for(int j=0;j<4;j++){
                            if(v.Weights[j]>0)pos+=v.Weights[j]*Vector3.Transform(v.Position,palette[v.Joints.At(j)]);
                            if(v.ExtraWeights[j]>0)pos+=v.ExtraWeights[j]*Vector3.Transform(v.Position,palette[v.ExtraJoints.At(j)]);
                        }
                    }else pos=Vector3.Transform(pos,pose.Global[part.Node]);
                    pos=Vector3.Transform(pos,world);
                    low=Vector3.Min(low,pos);high=Vector3.Max(high,pos);
                }
            }
        }
        var size=high-low;
        var center=(high+low)*.5f;
        float span=Math.Max(size.Y+.25f*size.Z,(size.X+.35f*size.Z)/1.5f)*1.2f;
        if(span is <=.0001f or >500||!float.IsFinite(span))throw new InvalidDataException();
        float distance=Math.Max(1,span*3);
        var vp=Matrix4x4.CreateLookAt(center+distance*new Vector3(.23f,.15f,1),center,Vector3.UnitY)
            *Matrix4x4.CreateOrthographic(span*1.5f,span,.001f,distance*3);
        token.ThrowIfCancellationRequested();
        const int w=Width*3,h=Height*3;
        if(gpu.Renderer.Draw(frames,vp,w,h,0,gpu.Texture)==0)throw new InvalidDataException();
        var pixels=gpu.Capture();
        token.ThrowIfCancellationRequested();
        int x0=w,x1=-1,y0=h,y1=-1;
        for(int y=0;y<h;y++)for(int x=0;x<w;x++){
            if(pixels[(y*w+x)*4+3]<20)continue;
            x0=Math.Min(x,x0);x1=Math.Max(x,x1);y0=Math.Min(y,y0);y1=Math.Max(y,y1);
        }
        if(x0>x1||y0>y1)return;
        float scale=Math.Min((width-12f)/(x1-x0+1),(Height-12f)/(y1-y0+1));
        int samples=Math.Clamp((int)Math.Ceiling(1/scale),1,5);
        for(int y=0;y<Height;y++){
            for(int x=0;x<width;x++){
                int a=0,r=0,g=0,b=0;
                for(int v=0;v<samples;v++)for(int u=0;u<samples;u++){
                    int px=(int)MathF.Floor((x+(u+.5f)/samples-width*.5f)/scale+(x0+x1+1)*.5f);
                    int py=(int)MathF.Floor((y+(v+.5f)/samples-Height*.5f)/scale+(y0+y1+1)*.5f);
                    if((uint)px>=w||(uint)py>=h)continue;
                    int src=(py*w+px)*4;int alpha=pixels[src+3];
                    a+=alpha;r+=pixels[src]*alpha;g+=pixels[src+1]*alpha;b+=pixels[src+2]*alpha;
                }
                if(a==0)continue;
                int at=(y*Width+left+x)*4;
                dest[at]=(byte)(r/a);dest[at+1]=(byte)(g/a);dest[at+2]=(byte)(b/a);dest[at+3]=(byte)(a/(samples*samples));
            }
        }
    }
}
