using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class LocalFiles
{
    private bool MissingLocalFile(string path){
        if(folder.Length==0||!paths.TryGetValue(path,out var file))return false;
        // Test only direct declarations. Do not mask swaps, malformed
        // mappings, permission errors or links by silently trying other files.
        try{ResolveChild(folder,file);return false;}
        catch(Exception e)when(e is FileNotFoundException or DirectoryNotFoundException){return true;}
    }
    private void TryCompleteMaterialSet(){
        if(folder.Length==0||Material is <1 or >255)return;
        string set=Key.Slot.IsWeapon()?$"chara/weapon/w{Key.Model:D4}/obj/body/b{Key.Body:D4}":
            (int)Key.Slot<5?$"chara/equipment/e{Key.Model:D4}":$"chara/accessory/a{Key.Model:D4}";
        string prefix=set+"/material/v";
        string current=prefix+Material.ToString("D4")+"/";
        var listed=paths.Keys.Where(p=>p.StartsWith(current,StringComparison.Ordinal)&&p.EndsWith(".mtrl",StringComparison.Ordinal))
            .Take(65).ToArray();
        if((uint)Key.Slot<OriginalSuffix.Length&&listed.Length<=64){
            // A ring and a bracelet can live under the same accessory ID.
            // Both hands may share right-ring material names.
            string target="_"+OriginalSuffix[(int)Key.Slot]+"_";
            bool ring=Key.Slot is Slot.LeftRing or Slot.RightRing;
            var local=listed.Where(p=>p.Contains(target,StringComparison.Ordinal)||
                ring&&(p.Contains("_rir_",StringComparison.Ordinal)||p.Contains("_ril_",StringComparison.Ordinal))).ToArray();
            if(local.Length>0)listed=local;
        }
        if(listed.Length is 0 or >64||listed.Any(p=>!MissingLocalFile(p)))return;
        int alternative=0;
        var versions=Variants();
        if(versions.Length*listed.Length>512)return;
        foreach(int id in versions){
            if(id==Material)continue;
            string other=prefix+id.ToString("D4")+"/";
            if(!listed.All(p=>{
                string candidate=other+p[current.Length..];
                return paths.ContainsKey(candidate)&&!MissingLocalFile(candidate);
            }))continue;
            if(alternative!=0)return;
            alternative=id;
        }
        // Only a unique complete same-package alternative may repair the
        // automatic swatch. A hand-picked variant must never switch on its own.
        if(alternative!=0)Material=alternative;
    }

    internal static string? OriginalMaterial(string leaf,int id){
        if(id is <1 or >255||leaf.Length!=24||!leaf.StartsWith("mt_c",StringComparison.Ordinal)||
            !leaf.EndsWith(".mtrl",StringComparison.Ordinal)||leaf[13]!='_'||leaf[17]!='_'||
            leaf[18] is <'a' or >'z'||leaf.AsSpan(4,4).ContainsAnyExceptInRange('0','9')||
            leaf.AsSpan(9,4).ContainsAnyExceptInRange('0','9'))return null;
        string? root=leaf[8] switch{'a'=>"accessory",'e'=>"equipment",_=>null};
        int slot=Array.IndexOf(OriginalSuffix,leaf.Substring(14,3));
        if(root==null||slot<0||(slot>=5)!=(leaf[8]=='a'))return null;
        return $"chara/{root}/{leaf.Substring(8,5)}/material/v{id:D4}/{leaf}";
    }
}
