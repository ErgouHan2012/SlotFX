using SlotFX.Core;

namespace SlotFX.Wardrobe;

// Gear VFX-only mods can name several unrelated AVFXs. Only index a slot
// where the author's IMC and their *exact* equipment AVFX path agree.
internal static class GearEntries
{
    internal static IEnumerable<ModPart> Discover(LocalMod mod,PartKey[] existing){
        var data=mod.Groups.SelectMany(g=>g.Options.Select(o=>o.Files).Concat(g.Combinations??[])).Prepend(mod.Base).ToArray();
        var rules=data.SelectMany(d=>d.Masks).Concat(mod.Groups.Select(g=>g.Imc).OfType<Visibility>())
            .Where(r=>r.VfxId>0&&!r.Key.Effect&&r.Variant is >=0 and <=255).DistinctBy(r=>(r.Key,r.Variant,r.VfxId)).ToArray();
        if(rules.Length==0)yield break;
        var paths=data.SelectMany(d=>d.Files.Keys.Concat(d.Swaps.Keys)).Where(p=>p.StartsWith("chara/",StringComparison.Ordinal)&&
            p.EndsWith(".avfx",StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        if(paths.Count==0)yield break;
        var taken=existing.Select(k=>(k.Slot,k.Model,k.Body)).ToHashSet();
        foreach(var rule in rules.OrderBy(x=>x.Variant is 0 or 1?0:x.Variant)){
            var k=rule.Key;
            if(!paths.Contains(GearVfx.Path(k,rule.VfxId)))continue;
            if(taken.Add((k.Slot,k.Model,k.Body)))yield return new(mod,k){LightRow=Math.Max(1,rule.Variant)};
            if(k.Slot==Slot.MainHand&&taken.Add((Slot.OffHand,k.Model,k.Body)))
                yield return new(mod,k with{Slot=Slot.OffHand}){LightRow=Math.Max(1,rule.Variant)};
        }
    }
    // Prefer options that supply the complete IMC/AVFX pair. An option
    // containing just the AVFX may also be used with an IMC in DefaultData.
    internal static int Rank(ModData data,PartKey key,int row){
        bool supplied=false;
        foreach(var rule in data.Masks){
            if(!rule.Applies(key)||rule.VfxId<=0||rule.Variant!=0&&rule.Variant!=row)continue;
            string path=GearVfx.Path(key,rule.VfxId);
            if(path.Length!=0&&(data.Files.ContainsKey(path)||data.Swaps.ContainsKey(path)))return 6;
            supplied=true;
        }
        return supplied?2:0;
    }
}
