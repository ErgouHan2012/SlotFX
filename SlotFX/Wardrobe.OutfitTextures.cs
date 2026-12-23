using SlotFX.Core;

namespace SlotFX.Wardrobe;

// One worker request, including the previous visible outfit. No paths or
// material declarations cross garment boundaries. A match requires identical
// decoded texels, *all* mip levels and, when present, original BC payloads.
internal sealed class OutfitTextures
{
    private readonly record struct Shape(int Width,int Height,int SideX,int SideY,uint Format,
        int Levels,int Mips,int Encoded,int Sample);
    private readonly Dictionary<Shape,RawPixels> candidates=[];
    private static Shape Key(in RawPixels p){
        var blocks=p.Blocks;
        // Only a prefilter: a collision costs at most one full comparison.
        // This stays bounded even for intentionally identical first levels.
        var bytes=blocks!=null?blocks.Data.Span:p.Mips.Span;
        int sample=0;
        if(bytes.Length>0)for(int i=0;i<=16;i++)sample=unchecked((sample*31)^bytes[(int)((bytes.Length-1L)*i/16)]);
        return new(p.Width,p.Height,p.DisplayWidth,p.DisplayHeight,blocks?.Format??0,blocks?.Levels??0,
            p.Mips.Length,blocks?.Data.Length??0,sample);
    }
    internal OutfitTextures(OutfitLoad? previous){
        if(previous==null)return;
        foreach(var item in previous.Items){
            if(item.Model is not {LightOnly:false}||item.Rig.Pixels is not {} maps)continue;
            foreach(var p in maps)if(!p.Mips.IsEmpty)candidates.TryAdd(Key(p),p);
        }
    }
    internal void Share(RawPixels[]? planes,CancellationToken token){
        if(planes==null)return;
        foreach(ref var p in planes.AsSpan()){
            token.ThrowIfCancellationRequested();
            if(p.Mips.IsEmpty)continue;
            var key=Key(p);
            if(!candidates.TryGetValue(key,out var prior)){
                candidates.Add(key,p);continue;
            }
            if((p.Blocks==null)!=(prior.Blocks==null))continue;
            if(p.Blocks!=null&&!p.Blocks.Data.Span.SequenceEqual(prior.Blocks!.Data.Span))continue;
            if(!p.Mips.Span.SequenceEqual(prior.Mips.Span))continue;
            // The fallback usually aliases mip 0. Check it separately in
            // case a decoder supplies a separate compatible-device image.
            if(!p.Bgra.Span.SequenceEqual(prior.Bgra.Span))continue;
            p=prior;
        }
    }

    // Compact pieces release their unused allowance to subsequent garments.
    // Use a stable order only when there are no light priorities to preserve.
    // Rendering and storage always keep the user's original layer order.
    internal static int[]? Plan(LocalFiles[] maps,IReadOnlyList<OutfitPiece> selected){
        if(maps.Length<2||maps.Any(m=>m.Key.Effect||m.LightOnly||
            m.Paths.Any(p=>p.EndsWith(".avfx",StringComparison.Ordinal))))return null;
        static int Rank(Slot slot)=>slot switch{
            Slot.Body=>5,Slot.Legs=>4,Slot.Hands or Slot.Feet=>3,
            Slot.Head or Slot.MainHand or Slot.OffHand=>2,_=>1
        };
        return Enumerable.Range(0,maps.Length).OrderBy(i=>Rank(maps[i].Key.Slot))
            .ThenBy(i=>maps[i].Key.Id,StringComparer.Ordinal)
            .ThenBy(i=>selected[i].Source,StringComparer.Ordinal).ToArray();
    }
    internal const int Limit=160<<20;
    internal static int Allowance(int remaining,int pieces)=>
        Math.Min(128<<20,remaining/Math.Max(1,pieces));
}

