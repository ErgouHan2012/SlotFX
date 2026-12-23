using SlotFX.Core;
using SlotFX.Game;
using static SlotFX.Core.PenFormat;

namespace SlotFX.Wardrobe;

// A local selection bypasses only the equipped-item trigger. The decoder,
// timeline, actor validity checks and native layer limits remain in force.
internal sealed record LocalEffect(Project Project,BoneProgram? Bones,Dictionary<string,PenFile> Mounts,
    Dictionary<string,EffectLayer> Aliases,bool Native)
{
    internal PortableLight? Portable {get;init;}
    internal bool MoreLights {get;init;}
    internal bool Trimmed {get;init;}
    internal string LayerFingerprint {get;init;}="";
    internal string[] MotionLabels {get;private init;}=[];
    // PenDecoder has already checked the shared atlas dimensions and FPS.
    // One baked emitter path cannot be retargeted to another clip.
    internal bool HasMotion(int index)=>HasMotion(index,0);
    internal bool HasMotion(int index,int emote){
        if(emote!=0)return index==0&&Project.Rig is {Emotes:{} set} bound&&
            bound.PenFingerprint==Project.Fingerprint&&(uint)(emote-1)<set.Tracks.Length;
        if(index==0)return true;
        var rig=Project.Rig;
        return rig!=null&&(uint)index<rig.Clips.Length&&rig.PenFingerprint==Project.Fingerprint&&
            rig.Clips[index].Frames is {} frames&&frames.Bytes==64L*rig.Nodes.Length*(Project.Spec.LoopFrames+1)&&
            !Project.Layers.Any(layer=>layer.Info.NativeMotion||layer.Info.Attached);
    }
    private PenFile[] Inputs {get;init;}=[];
    internal bool Fresh(CancellationToken token){
        foreach(var file in Inputs){
            token.ThrowIfCancellationRequested();
            if(!file.Current())return false;
        }
        return true;
    }
    // The program contains only local particle geometry, schedules and
    // pixels. Attachment matrices, alias mappings and clocks stay per work.
    internal bool SameProgram(Project other,string digest){
        if(Trimmed||LayerFingerprint!=digest||Project.Spec.LoopFrames!=other.Spec.LoopFrames||
            Project.Spec.Fps!=other.Spec.Fps||Project.Layers.Length!=other.Layers.Length)return false;
        for(int i=0;i<Project.Layers.Length;i++){
            var a=Project.Layers[i].Info;var b=other.Layers[i].Info;
            if(a.AttachmentId!=b.AttachmentId||a.SourceLayer!=b.SourceLayer||a.Follow!=b.Follow||
                a.NativeMotion!=b.NativeMotion||a.StartFrame!=b.StartFrame||a.RepeatFrames!=b.RepeatFrames||
                a.RestartOnEnd!=b.RestartOnEnd)return false;
        }
        return true;
    }
    // Preserve the already verified model and bone program across a manual
    // quality change. Each distinct sampler mode owns separate draw programs.
    internal LocalEffect Resample(bool prefer,IReadOnlyList<LoadedPiece>? manual,Func<string,byte[]?>? vanilla,CancellationToken token){
        var donor=manual?.FirstOrDefault(x=>x.Piece.Manual!=null&&x.Effect is {} other&&
            other.MoreLights==prefer&&other.SameProgram(Project,LayerFingerprint))?.Effect;
        var old=!MoreLights&&!Trimmed?Portable:null;
        var lights=donor!=null?donor.Portable?.BindTo(donor.Project,Project):
            PortableLight.Sample(Project,Mounts,Aliases,vanilla,token,prefer,old);
        return this with{MoreLights=prefer,Portable=lights,Trimmed=false};
    }
    internal static LocalEffect Load(LocalFiles files,Func<string,bool> original,CancellationToken token,
        Func<string,byte[]?>? vanilla=null,IReadOnlyList<LoadedPiece>? manual=null,bool prefer=false){
        var key=files.Key;
        var entry=files.FileFor(key.Entry,MaxRoot);
        var header=PenHeader.Read(entry.Read(),key.Slot,key.Model,key.Body)
            ??throw new InvalidDataException("没有可用的 SlotFX 入口");
        Require(header.GamePath==key.Entry&&header.Binding.Slot==key.Slot,"SlotFX 部位不匹配");
        long bytes=0;
        var inputs=new Dictionary<string,PenFile>(StringComparer.Ordinal);
        foreach(var picture in header.Textures){
            token.ThrowIfCancellationRequested();
            var file=files.FileFor(picture.Path,MaxPicture);
            Require((bytes+=file.Length)<=160L<<20,"模型资源过大");
            inputs.Add(picture.Path,file);
        }
        var mesh=PenRead.Mesh(header,entry,true,inputs,token);
        var project=mesh.Work;
        // Native ATEX files are streamed by the game and shared by hash.
        // Do not charge model pixels to the native texture read budget.
        long textureBytes=0;
        var mounts=new Dictionary<string,PenFile>(StringComparer.Ordinal);
        var aliases=new Dictionary<string,EffectLayer>(StringComparer.Ordinal);
        var signature=new StringBuilder();
        byte[]? boneInput=null;
        var attached=project.Layers.Where(x=>x.Info.Attached).ToArray();
        foreach(var layer in project.Layers.Where(x=>!x.Info.Attached)){
            token.ThrowIfCancellationRequested();
            var file=files.FileFor(layer.GamePath,24<<20);
            var raw=file.Read();
            var hash=Hex(raw);
            signature.Append('L').Append(hash);
            // Only hashed layer paths are mapped. Neither equipment nor a
            // slotfx3 marker is registered or requested by the dressing room.
            int n=Array.IndexOf(project.Layers,layer);
            var name=LayerPath(hash[..20],n);
            aliases.Add(layer.GamePath,layer with {GamePath=name});
            mounts.Add(name,file);
            foreach(string path in Avfx.Check(raw).Distinct(StringComparer.Ordinal)){
                token.ThrowIfCancellationRequested();
                if(!path.StartsWith(Short,StringComparison.Ordinal)){
                    Require(original(path),"缺少光效需要的游戏贴图");
                    continue;
                }
                if(mounts.ContainsKey(path))continue;
                var texture=files.FileFor(path,24<<20);
                Require((textureBytes+=texture.Length)<=512L<<20&&mounts.Count<1024,"光效贴图过多");
                string leaf=path[Short.Length..^5];
                using var source=File.Open(texture.Path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                var digest=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(source));
                Require(leaf.Length==24&&source.Length==texture.Length&&digest.StartsWith(leaf,StringComparison.Ordinal)&&texture.Current(),
                    "光效贴图与文件指纹不符");
                signature.Append('T').Append(digest);
                mounts.Add(path,texture);
            }
            if(attached.Any(x=>x.Info.SourceLayer==n)){
                Require(boneInput==null,"挂点光效来源不唯一");
                boneInput=raw;
            }
        }
        string layers=Hex(Encoding.ASCII.GetBytes(signature.ToString()));
        var shared=manual?.FirstOrDefault(x=>x.Piece.Manual!=null&&x.Effect?.SameProgram(project,layers)==true)?.Effect;
        var bones=shared?.Bones;
        if(boneInput!=null&&bones==null){
            bones=Avfx.ReadBones(boneInput,project.Spec.LoopFrames,attached.Select(l=>l.Info.AttachmentId),path=>{
                token.ThrowIfCancellationRequested();
                return mounts.TryGetValue(path,out var f)?f.Read():throw new InvalidDataException("找不到挂点光效贴图");
            });
            Require(bones.Bytes<=112L<<20,"挂点光效超过预算");
        }
        Require(bones!=null||attached.Length==0,"原挂点光效不完整");
        return new LocalEffect(project,bones,mounts,aliases,header.NativeInputs){
            Inputs=[entry,..inputs.Values,..mounts.Values],LayerFingerprint=layers,
            MotionLabels=mesh.Work.Rig!.Emotes==null?mesh.Labels.Clips:mesh.Labels.EmoteClips??[]
        }.Resample(prefer&&manual!=null,manual,vanilla,token);
    }
}

// Never enter the paired playback dictionary. The same local slot can own
// several independent instances, even when two works share an equipment ID.
internal sealed class LocalAnimation(LocalEffect initial,Action<string> report):ILayerPlayer,IDisposable
{
    private LocalEffect work=initial;
    private Instance? running;
    internal Instance? Live=>running;
    internal bool Owns(Instance instance)=>ReferenceEquals(running,instance);
    private PortableLightPlayer? portable=initial.Portable is {} p?new(p):null;
    internal void ReplaceSampling(LocalEffect next){
        if(ReferenceEquals(next,work))return;
        if((usingNative||player!=null)&&!ReferenceEquals(next.Mounts,work.Mounts)||
           !ReferenceEquals(next.Project,work.Project)||!ReferenceEquals(next.Bones,work.Bones))
            throw new InvalidOperationException("不能替换不同作品的采样器");
        if(!ReferenceEquals(work.Portable,next.Portable)){
            running?.ResetAmbient(usingNative);
            portable=next.Portable is {} fresh?new(fresh):null;
        }
        work=next;
    }
    private bool usingNative;
    private uint sampleMask;
    internal bool ReturningToNative=>usingNative&&sampleMask!=0;
    internal uint NativeOnly {get;private set;}
    private ActorId owner;
    private IAvfxPlayer? player;
    private Func<string,PenFile,bool>? verify;
    internal int ActiveLayers=>running?.LayerCount??0;
    internal int Failures=>running?.FailedLayers??0;
    internal void Draw(ActorId actor,Matrix4x4 root,IAvfxPlayer? bridge,Func<string,PenFile,bool> check,
        double now,float delay,List<MeshFrame> output,bool allowLights=true,PhotoTimeline? photo=null,EffectInstance? manual=null,
        EmoteSignal signal=default,SocketAdjustment[]? trial=null){
        bool native=allowLights&&bridge!=null&&bridge.Online;
        if(actor!=owner||!ReferenceEquals(player,bridge)||usingNative!=native){
            Dispose();owner=actor;player=bridge;usingNative=native;
        }
        verify=check;
        var p=work.Project;
        var binding=p.Spec.Equipment;
        var placement=manual?.Transform??SocketAdjustment.Find(trial,0)?.Matrix;
        var sockets=manual?.Sockets??trial;
        uint requested=SocketSpace.Requested(p,placement.HasValue&&placement.Value!=Matrix4x4.Identity,sockets);
        sampleMask=work.Portable?.Supported(p,native?requested:uint.MaxValue,native)??0;
        if(native&&running!=null)sampleMask|=running.UntilNativeCue(now,sampleMask);
        NativeOnly=native?requested&~sampleMask:0;
        uint muted=0;
        for(int i=0;i<p.Layers.Length;i++)
            if(!native&&!p.Layers[i].Info.Attached&&work.Portable?.Supports(p.Layers[i])!=true)muted|=1u<<i;
        bool lights=allowLights&&p.Layers.Length>0&&(native||work.Bones!=null||portable!=null);
        // Only validated manual entries have a clip ordinal. Keep the same
        // Instance, timeline key and cue tracks across live motion edits.
        var clip=manual is {Motion:>0}?p.Rig!.Clips[manual.Motion]:null;
        var choice=new Choice(p,binding,true,true,lights,false,muted,1,Vector3.Zero,clip,delay){
            EmoteMotion=manual?.EmoteMotion??0,EmoteReplay=manual?.EmoteReplay??0,
            Placement=placement,Sockets=sockets,SampleMask=sampleMask
        };
        if(running!=null&&!running.Adopt(choice))DisposeInstance();
        running??=new(choice,now,0,report){
            Rack=manual!=null&&(p.Rig!.Clips.Length>1||p.Rig.Emotes!=null)?(manual.Id,work.LayerFingerprint):default
        };
        running.Tick(this,new(actor,root,true,new Gear(binding.Model,binding.Variant??1,binding.Body),true,signal),now,
            captureHeld:SocketSpace.HasSockets(p),photo:photo,portable:!native&&portable!=null);
        running.Collect(output);
    }
    public IEffect Start(Project project,EffectLayer layer,ActorId actor,Vector3 position){
        if(actor!=owner||!ReferenceEquals(project,work.Project))throw new InvalidOperationException("角色已切换");
        if(layer.Info.Attached&&work.Bones is {} bones)return new BoneEffect(bones,layer.Info.AttachmentId);
        int index=Array.IndexOf(project.Layers,layer);
        if(index>=0&&(sampleMask&(1u<<index))!=0&&portable!=null)return portable.Start(layer);
        if(player==null||!player.Online||!work.Aliases.TryGetValue(layer.GamePath,out var alias)||
            !work.Mounts.TryGetValue(alias.GamePath,out var file)||verify?.Invoke(alias.GamePath,file)!=true)
            throw new InvalidOperationException("试衣间光效资源已变更");
        return player is EditorAdapter api?api.SpawnBound(alias,owner,position,true):player.Spawn(alias,owner,position);
    }
    private void DisposeInstance(){running?.Dispose();running=null;}
    public void Dispose(){DisposeInstance();owner=default;player=null;verify=null;usingNative=false;sampleMask=NativeOnly=0;}
}
