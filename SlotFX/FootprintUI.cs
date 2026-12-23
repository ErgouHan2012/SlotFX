namespace SlotFX;

public sealed partial class Plugin
{
    // Preserve old selections on upgrade. No footprint editor, automatic
    // scan or playback in this release. Explicit clearing remains available.
    private bool LegacyFootprint(string id)=>
        config.Footprint==id||config.Footprint.StartsWith(id+"|",StringComparison.Ordinal);

    private void ClearLegacyFootprint(){
        if(config.Footprint.Length==0)return;
        config.Footprint="";
        SaveImportSettings();
    }
}
