namespace SlotFX.Wardrobe;

// Local PenMod clothing is archived. Build a separate player index so a
// refresh, saved selection or mixed PMP cannot resolve those model keys.
// Keep the original scanner and its material processing unchanged.
internal static class PlayerCatalog
{
    internal static bool Available(ModPart part)=>part.Mod.Original!=null||part.Key.Effect||part.LightOnly;
    internal static ModIndex Project(ModIndex source){
        if(source==ModIndex.Empty||source.Parts.All(Available))return source;
        return new(source.Root,source.Parts.Where(Available).ToArray(),source.Scanned,source.Skipped,
                   source.Footprints,source.Skins){
            ExternalUnavailable=source.ExternalUnavailable,Packages=source.Packages,Imports=source.Imports,
            Resources=source.Resources,Skeletons=source.Skeletons
        };
    }
    // Original items are indexed on demand. Do not delete stored presets or
    // silently apply only part of an old outfit that contains a local model.
    internal static bool Available(Outfit preset,ModIndex index){
        foreach(var piece in preset.Pieces){
            if(piece.Source.StartsWith(GameCatalog.Prefix,StringComparison.Ordinal))continue;
            if(index.Find(piece) is not {} part||!Available(part))return false;
        }
        return true;
    }
}
