using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class LocalFiles
{
    // Penumbra.GameData ItemData.AdaptOffhandImc uses the weapon family,
    // not the hand the user chose in the wardrobe. The partner still has its
    // own bNNNN, MDL, attachment and possibly a complete set of materials.
    internal static ushort ImcModel(PartKey key)=>
        !key.Effect&&key.Slot.IsWeapon()&&key.Model%100>50&&key.Model/100 is 3 or 16 or 18 or 26 or 30 or 31
            ?(ushort)(key.Model-50):key.Model;

    private static string WeaponImc(ushort model,ushort body)=>
        $"chara/weapon/w{model:D4}/obj/body/b{body:D4}/b{body:D4}.imc";

    // Some paired meshes point directly at a main-hand material. Others use
    // their own weapon code even when only the main hand has that swatch.
    // This fallback runs after exact package, linked and archive paths. It
    // only accepts standard mt_wNNNNbNNNN_x labels and never scans other mods.
    internal byte[]? WeaponMaterial(string name,Func<string,byte[]?> vanilla){
        if(!Key.Slot.IsWeapon()||Key.Effect||Material is <1 or >255||name.Length!=20||
           !name.StartsWith("mt_w",StringComparison.Ordinal)||name[8]!='b'||name[13]!='_'||
           name[14] is <'a' or >'z'||!name.EndsWith(".mtrl",StringComparison.Ordinal)||
           name.AsSpan(4,4).ContainsAnyExceptInRange('0','9')||name.AsSpan(9,4).ContainsAnyExceptInRange('0','9')||
           !ushort.TryParse(name.AsSpan(4,4),out var model)||!ushort.TryParse(name.AsSpan(9,4),out var body)||
           !Key.Slot.Valid(model,body))return null;

        char suffix=name[14];
        byte[]? Archive(ushort w,ushort b,int id){
            string path=$"chara/weapon/w{w:D4}/obj/body/b{b:D4}/material/v{id:D4}/mt_w{w:D4}b{b:D4}_{suffix}.mtrl";
            return vanilla(path) is {Length:>0 and <=1048576} asset?asset:null;
        }
        if(model!=Key.Model||body!=Key.Body){
            if(Archive(model,body,Material) is {} shared)return shared;
            // A shared part (e.g. a firearm's accessory) can have just one
            // swatch while the selected weapon has many. Consult that part's
            // own IMC first and never substitute a different selectable set.
            if(Material>1&&vanilla(WeaponImc(model,body)) is {Length:16} imc&&
               BinaryPrimitives.ReadUInt16LittleEndian(imc)==1&&ReadImc(imc,Key,1,out int only,out _)&&
               only!=Material&&Archive(model,body,only) is {} single)return single;
        }
        ushort primary=ImcModel(Key);
        if(primary==Key.Model||body!=Key.Body||model==primary||model!=Key.Model&&Original==null)return null;
        return Archive(primary,body,Material);
    }
}
