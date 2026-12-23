using SlotFX.Core;

namespace SlotFX.Wardrobe;

// Expansions append resources and cues after a stable first pass. Keep only
// the slice lengths, never a second set of textures, meshes or schedules.
internal sealed class PortablePrefix(PortableProgram? original)
{
    internal readonly long Bytes=original?.Bytes??0;
    internal readonly int Emitters=original?.Emitters??0;
    private readonly ulong mask=original?.Mask??0;
    private readonly int geometry=original?.Rig.Geometry.Length??0,images=original?.Rig.Pixels!.Length??0;
    private readonly int peak=original?.Peak??0,triangles=original?.Triangles??0;
    private readonly int extra=original?.ExtraDraws??0,faces=original?.ExtraTriangles??0;
    private readonly (int Count,int Emitters,int Particles,int Peak)[] programs=original?.Programs
        .Select(p=>(p.Channels[0].Length,p.Emitters,p.Particles,p.Peak)).ToArray()??[];

    internal PortableProgram Restore(PortableProgram full){
        var rig=full.Rig with{Geometry=full.Rig.Geometry[..geometry],Pixels=full.Rig.Pixels![..images]};
        var rows=new BoneProgram[programs.Length];
        for(int i=0;i<rows.Length;i++){
            var (n,e,p,h)=programs[i];
            var row=full.Programs[i];
            rows[i]=new(rig,row.Period,new(){[0]=row.Channels[0][..n]},e,p,h,0);
        }
        return new(rig,rows,Emitters,peak,triangles,Bytes){Mask=mask,ExtraDraws=extra,ExtraTriangles=faces};
    }
}

internal sealed partial class PortableLight
{
    internal long Charge(HashSet<object> charged){
        long result=0;
        foreach(var block in blocks.Values)if(charged.Add(block))result+=block.Bytes;
        return result;
    }
    // Called only after every input digest and timing field has matched.
    // Lookup keys must belong to the new project's own layer objects.
    internal PortableLight BindTo(Project source,Project next){
        var copy=new PortableLight{TotalEmitters=TotalEmitters,Emitters=Emitters,Bytes=Bytes,Rigs=Rigs,MaxColorEdge=MaxColorEdge};
        for(int i=0;i<source.Layers.Length;i++)
            if(blocks.TryGetValue(source.Layers[i],out var part))copy.blocks.Add(next.Layers[i],part);
        return copy;
    }
    // Preview blocks are optional. Under pressure retain the base meshes and
    // skeletal programs first, and only trim whole, independently timed layers.
    internal static void Fit(List<LoadedPiece> items,long room){
        long wanted=0;
        var charged=new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach(var item in items)wanted+=item.Effect?.Portable?.Charge(charged)??0;
        if(wanted<=room)return;
        static long BaseCost(PortableProgram b)=>b.Prefix?.Bytes??b.Bytes;
        static int BaseCount(PortableProgram b)=>b.Prefix?.Emitters??b.Emitters;
        var allowed=new Dictionary<PortableProgram,PortableProgram>(ReferenceEqualityComparer.Instance);
        var sources=items.Where(x=>x.Effect?.Portable!=null).Select(x=>x.Effect!.Portable!).ToArray();
        var candidates=sources.SelectMany(x=>x.blocks.Values.Where(b=>BaseCount(b)>0).OrderBy(BaseCost)
            .Select((b,n)=>(Part:b,First:n==0,Full:x.blocks.Values.Sum(BaseCount)==x.TotalEmitters)));
        // Choose precisely the same baseline layers as an unexpanded build.
        // Only pay for extra emitters after all those layers are secured.
        foreach(var option in candidates.DistinctBy(c=>c.Part,ReferenceEqualityComparer.Instance)
            .OrderByDescending(c=>c.First).ThenByDescending(c=>c.Full)
            .ThenByDescending(c=>(double)BaseCount(c.Part)/Math.Max(1,BaseCost(c.Part)))){
            long cost=BaseCost(option.Part);
            if(cost>room)continue;
            room-=cost;
            allowed[option.Part]=option.Part;
        }
        foreach(var part in sources.SelectMany(s=>s.blocks.Values).Where(b=>b.Prefix!=null).Distinct<PortableProgram>(ReferenceEqualityComparer.Instance)
            .OrderByDescending(b=>(double)(b.Emitters-BaseCount(b))/Math.Max(1,b.Bytes-BaseCost(b)))){
            if(!allowed.ContainsKey(part)&&BaseCount(part)>0)continue;
            long delta=part.Bytes-BaseCost(part);
            if(delta<=room){room-=delta;allowed[part]=part;}
            else if(BaseCount(part)>0)allowed[part]=part.Prefix!.Restore(part);
        }
        for(int i=0;i<items.Count;i++){
            var item=items[i];
            if(item.Effect is not {Portable:{} source} work||
                source.blocks.Values.All(b=>ReferenceEquals(allowed.GetValueOrDefault(b),b)))continue;
            var slim=new PortableLight{TotalEmitters=source.TotalEmitters,MaxColorEdge=source.MaxColorEdge};
            foreach(var (key,full) in source.blocks){
                if(!allowed.TryGetValue(full,out var program))continue;
                slim.blocks.Add(key,program);
                slim.Bytes+=program.Bytes;
                slim.Emitters+=program.Emitters;
            }
            slim.Rigs=slim.blocks.Values.Select(b=>b.Rig).ToArray();
            items[i]=item with{Effect=work with{Portable=slim.Layers==0?null:slim,Trimmed=true}};
        }
    }
}
