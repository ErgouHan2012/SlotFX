using SlotFX.Core;
using SlotFX.Game;
using SlotFX.Footprints;
using static SlotFX.Core.PenFormat;

namespace SlotFX.Wardrobe;

// One block per original AVFX. Within a block, independent emitter groups
// with different exact recurrence periods share geometry and texture uploads.
internal sealed record PortableProgram(Rig Rig,BoneProgram[] Programs,int Emitters,int Peak,int Triangles,long Bytes)
{
    // Only the difference in peak occupancy is charged when a previously
    // admitted layer has the exact same start time and recurrence.
    internal int ExtraDraws {get;init;}=Peak;
    internal int Expected {get;init;}
    internal int ExtraTriangles {get;init;}=Triangles;
    internal ulong Mask {get;init;}
    internal PortablePrefix? Prefix {get;init;}
}

internal sealed partial class PortableLight
{
    private readonly Dictionary<EffectLayer,PortableProgram> blocks=new(ReferenceEqualityComparer.Instance);
    internal Rig[] Rigs {get;private set;}=[];
    internal long Bytes {get;private set;}
    internal int Emitters {get;private set;}
    internal int TotalEmitters {get;private set;}
    internal int MaxColorEdge {get;private set;}
    internal int Layers=>blocks.Count;
    internal bool Complete=>Emitters==TotalEmitters&&Layers>0;
    internal bool Supports(EffectLayer layer)=>blocks.ContainsKey(layer);
    // Only a complete local layer may displace an available native one.
    internal uint Supported(Project p,uint requested,bool complete){
        uint mask=0;
        for(int i=0;i<p.Layers.Length;i++)
            if((requested&(1u<<i))!=0&&blocks.TryGetValue(p.Layers[i],out var b)&&
                (!complete||b.Expected==b.Emitters))mask|=1u<<i;
        return mask;
    }
    internal PortableProgram Program(EffectLayer layer)=>blocks[layer];

    internal bool Includes(PortableLight other)=>TotalEmitters==other.TotalEmitters&&other.blocks.All(b=>
        blocks.TryGetValue(b.Key,out var program)&&(program.Mask&b.Value.Mask)==b.Value.Mask);
    // A smaller mip cannot buy more coverage at the expense of any original
    // emitter. The rack retains its explicit quality switch. An edited trial
    // or worn work only accepts a fallback that covers every selected layer.
    internal static PortableLight? Sample(Project project,IReadOnlyDictionary<string,PenFile> mounts,
        IReadOnlyDictionary<string,EffectLayer> aliases,Func<string,byte[]?>? vanilla,CancellationToken token,
        bool preferCoverage,PortableLight? original=null,uint selected=uint.MaxValue){
        token.ThrowIfCancellationRequested();
        if(vanilla==null)return null;
        var standard=original??TryBuild(project,mounts,aliases,vanilla,token,selected:selected);
        bool placement=selected!=uint.MaxValue;
        if(!preferCoverage||(placement?standard?.Supported(project,selected,true)==selected:standard?.Complete==true))return standard;
        var best=standard;
        // Try the finer level first for light works. A dense work would
        // re-read hundreds of MiB to exceed the layer budget at 1024.
        int first=standard?.Bytes>80L<<20?512:1024;
        for(int edge=first;edge>=512;edge>>=1){
            var candidate=TryBuild(project,mounts,aliases,vanilla,token,maximumEdge:edge,selected:selected);
            if(placement&&candidate?.Supported(project,selected,true)!=selected)continue;
            if(candidate==null||candidate.Emitters<=(best?.Emitters??0)||standard!=null&&!candidate.Includes(standard))continue;
            best=candidate;
            if(best.Complete)break;
        }
        return best;
    }

    internal static PortableLight? TryBuild(Project project,IReadOnlyDictionary<string,PenFile> mounts,
        IReadOnlyDictionary<string,EffectLayer> aliases,Func<string,byte[]?>? vanilla,CancellationToken token,bool expand=true,Action<string>? trace=null,
        int maximumEdge=0,uint selected=uint.MaxValue){
        if(maximumEdge is not (0 or 1024 or 512))throw new ArgumentOutOfRangeException(nameof(maximumEdge));
        var result=new PortableLight{MaxColorEdge=maximumEdge};
        var pending=new List<(EffectLayer Layer,PenFile File,string Hash)>();
        BoneProgram[] Aligned(EffectLayer layer)=>layer.Info.RepeatFrames==0?
            result.blocks.Where(b=>!ReferenceEquals(layer,b.Key)&&b.Key.Info.RepeatFrames==0&&
                b.Key.Info.StartFrame==layer.Info.StartFrame).SelectMany(b=>b.Value.Programs).ToArray():[];
        var cache=new Dictionary<string,RawPixels>(StringComparer.Ordinal);
        var halfMaps=new HashSet<string>(StringComparer.Ordinal);
        long decoded=0,totalRaw=0;
        int draws=0,triangles=0;
        RawPixels Image(string key){
            token.ThrowIfCancellationRequested();
            if(cache.TryGetValue(key,out var image))return image;
            // More small levels can fit in the same decoded-byte allowance.
            // Keep a separate hard descriptor limit, including failed groups.
            if(cache.Count>=(maximumEdge==0?128:160))throw new InvalidDataException("独立光效贴图数量超限");
            if(!key.StartsWith("vfx/",StringComparison.Ordinal)||!key.EndsWith(".atex",StringComparison.Ordinal)||
                key.Contains("//",StringComparison.Ordinal)||key.Contains("/.",StringComparison.Ordinal)||
                key!=key.ToLowerInvariant()||key.StartsWith("vfx/texture/sfp1/",StringComparison.Ordinal))
                throw new InvalidDataException("本地光效贴图路径无效");
            byte[]? data;
            if(key.StartsWith(Short,StringComparison.Ordinal)){
                if(key.Length!=Short.Length+24+5||!mounts.TryGetValue(key,out var file)||file.Length>FootprintFormat.MaxTexture)
                    throw new InvalidDataException("缺少本作品的光效贴图");
                data=file.Read();
                if(!Hex(data).StartsWith(key[Short.Length..^5],StringComparison.Ordinal))
                    throw new InvalidDataException("光效贴图摘要不符");
            }else data=vanilla?.Invoke(key);
            if(data==null)throw new InvalidDataException("找不到游戏贴图");
            var (w,h,offset)=ImageLevel(data,maximumEdge);
            uint format=BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
            int size=checked(w*h*4);
            if(decoded+size>112L<<20)throw new InvalidDataException("本地光效贴图超限");
            if(format is Bgra or 0x2250){
                // R16G16F displacement channels are retained bit-for-bit in
                // the raw upload. The AVFX shader reconstructs both halfs
                // before bilinear filtering, including values close to zero.
                if(format==0x2250){
                    for(int at=offset;at<offset+size;at+=2){
                        var value=(float)BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan(at));
                        if(!float.IsFinite(value)||MathF.Abs(value)>16)
                            throw new InvalidDataException("扰动贴图数值无效");
                    }
                    halfMaps.Add(key);
                }
                image=new(w,h,data.Length==size+80?data.AsMemory(offset,size):data.AsSpan(offset,size).ToArray());
            }else{
                if(w>1024||h>1024||format is not (0x1451 or 0x3420 or 0x3430 or 0x3431 or 0x6432))
                    throw new InvalidDataException("不支持的本地光效贴图格式");
                using var stream=new MemoryStream(data,false);
                image=EquipmentTextures.Decode(stream);
            }
            if(image.Width!=w||image.Height!=h||image.Bgra.Length!=size)
                throw new InvalidDataException("光效贴图解码不完整");
            decoded+=size;cache.Add(key,image);
            return image;
        }

        token.ThrowIfCancellationRequested();
        int remaining=0;
        for(int i=0;i<project.Layers.Length;i++)if(!project.Layers[i].Info.Attached&&(selected&(1u<<i))!=0)remaining++;
        for(int i=0;i<project.Layers.Length;i++){
            var layer=project.Layers[i];
            if(layer.Info.Attached||(selected&(1u<<i))==0)continue; // Already owned by the original skeletal program.
            token.ThrowIfCancellationRequested();
            int enabled=0;
            try{
                if(!aliases.TryGetValue(layer.GamePath,out var alias)||!mounts.TryGetValue(alias.GamePath,out var file)||
                    file.Length>24<<20||(totalRaw+=file.Length)>96L<<20)continue;
                var raw=file.Read();
                string hash=Hex(raw);
                if(alias.GamePath!=LayerPath(hash[..20],i))continue;
                // Leave capacity for later layers; do not let one large
                // ambient group consume every draw in a composite outfit.
                int maxDraws=Math.Min(768-draws,Math.Max(64,(768-draws)*2/(remaining+1)));
                var program=Avfx.ReadPortable(raw,Image,token,out enabled,halfMaps,maxDraws,120000-triangles,Aligned(layer),
                    trace:trace==null?null:s=>trace($"base {i} · {s}"),extended:maximumEdge>0);
                trace?.Invoke($"summary base {i} · {program?.Emitters}/{enabled} · {program?.Bytes} B · {program?.ExtraDraws}/{maxDraws} draws · {program?.ExtraTriangles}/{120000-triangles} faces");
                if(expand&&enabled>(program?.Emitters??0))pending.Add((layer,file,hash));
                if(program==null||result.Bytes+program.Bytes>128L<<20||
                    draws+program.ExtraDraws>768||triangles+program.ExtraTriangles>120000)continue;
                result.blocks.Add(layer,program with{Expected=enabled});
                result.Bytes+=program.Bytes;result.Emitters+=program.Emitters;
                draws+=program.ExtraDraws;triangles+=program.ExtraTriangles;
            }catch(Exception e) when(e is not (OperationCanceledException or OutOfMemoryException)){
                trace?.Invoke($"base {i} · {e.GetBaseException().Message}");
                // Native playback and the other independent layers remain available.
            }finally{
                result.TotalEmitters+=Math.Max(1,enabled);
                remaining--;
            }
        }
        // A proportional draw quota protects later AVFXs on the first pass.
        // Once those are known, admit only additions that fit alongside all
        // earlier results, charging the exact delta of aligned phase peaks.
        foreach(var (layer,file,hash) in pending){
            token.ThrowIfCancellationRequested();
            try{
                var old=result.blocks.GetValueOrDefault(layer);
                long bytes=old?.Bytes??0;
                var used=result.blocks.Values.SelectMany(p=>p.Rig.Pixels!).ToHashSet();
                foreach(string key in cache.Keys.ToArray()){
                    if(used.Contains(cache[key]))continue;
                    decoded-=cache[key].Bgra.Length;
                    cache.Remove(key);halfMaps.Remove(key);
                }
                var raw=file.Read();
                if(Hex(raw)!=hash)continue;
                var next=Avfx.ReadPortable(raw,Image,token,out var enabled,halfMaps,768-draws,120000-triangles,
                    Aligned(layer),old,(128L<<20)-result.Bytes+bytes,
                    trace==null?null:s=>trace($"expand {Array.IndexOf(project.Layers,layer)} · {s}"),extended:maximumEdge>0);
                trace?.Invoke($"summary expand {Array.IndexOf(project.Layers,layer)} · {next?.Emitters} · {next?.Bytes} B · {next?.ExtraDraws} draws · {next?.ExtraTriangles} faces");
                if(next==null||next.Emitters<=(old?.Emitters??0))continue;
                int extra=next.ExtraDraws-(old?.ExtraDraws??0),faces=next.ExtraTriangles-(old?.ExtraTriangles??0);
                if(extra<0||faces<0||draws+extra>768||triangles+faces>120000||
                    result.Bytes+next.Bytes-bytes>128L<<20)continue;
                result.blocks[layer]=next with{Prefix=new PortablePrefix(old),Expected=enabled};
                result.Bytes+=next.Bytes-bytes;result.Emitters+=next.Emitters-(old?.Emitters??0);
                draws+=extra;triangles+=faces;
            }catch(Exception e) when(e is not (OperationCanceledException or OutOfMemoryException)){
                trace?.Invoke($"expand {Array.IndexOf(project.Layers,layer)} · {e.GetBaseException().Message}");
                // No commit until the entire layer has been validated again.
            }
        }
        token.ThrowIfCancellationRequested();
        trace?.Invoke($"cache {cache.Count} · {decoded} B");
        result.Rigs=result.blocks.Values.Select(b=>b.Rig).ToArray();
        return result.Layers==0?null:result;
    }

    // Validate the entire source before taking an existing color mip. Do not
    // synthesize levels, reinterpret half-float offsets or widen input limits.
    internal static (int Width,int Height,int Offset) ImageLevel(ReadOnlySpan<byte> data,int maximumEdge){
        FootprintFormat.CheckTexture(data,false);
        int w=BinaryPrimitives.ReadUInt16LittleEndian(data[8..]),h=BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
        if(w>2048||h>2048)throw new InvalidDataException("本地光效贴图超限");
        int level=0;
        if(maximumEdge>0&&BinaryPrimitives.ReadUInt32LittleEndian(data[4..])==Bgra){
            int count=data[14]&127;
            while(Math.Max(w,h)>maximumEdge&&level+1<count){
                w=Math.Max(1,w>>1);h=Math.Max(1,h>>1);level++;
            }
        }
        return(w,h,BinaryPrimitives.ReadInt32LittleEndian(data[(28+4*level)..]));
    }
}

// Instance continues to own enablement, preroll, restarts, layer count and
// disposal. This adapter owns only the draw lists of its non-native handles.
internal sealed class PortableLightPlayer(PortableLight lights)
{
    private sealed class Handle(PortableProgram program) : ISampledEffect
    {
        private readonly BoneEffect[] effects=program.Programs.Select(p=>new BoneEffect(p,0)).ToArray();
        public bool Alive {get;private set;}=true;
        public void Position(Vector3 p)=>throw new InvalidOperationException("本地光效需要完整挂点变换");
        public void Evaluate(double time,in Matrix4x4 anchor,bool seek,bool captureHeld){
            foreach(var effect in effects){
                if(seek)effect.ResetOrigins();
                effect.Evaluate(anchor==default?-1:time,anchor,captureHeld);
            }
        }
        public void Collect(List<MeshFrame> output){
            foreach(var effect in effects)if(effect.DrawCount!=0)output.Add(effect.Frame);
        }
        public bool Reanchor(List<MeshFrame> frames,ref int index,int end,in Matrix4x4 anchor){
            foreach(var effect in effects){
                if(effect.DrawCount==0)continue;
                if(index>=end||!ReferenceEquals(frames[index].Particles,effect.Frame.Particles)||!effect.Reanchor(anchor))return false;
                frames[index++]=effect.Frame;
            }
            return true;
        }
        public void Dispose(){
            if(!Alive)return;
            Alive=false;
            foreach(var effect in effects)effect.Dispose();
        }
    }
    internal IEffect Start(EffectLayer layer)=>new Handle(lights.Program(layer));
}
