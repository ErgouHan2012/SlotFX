using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class LocalFiles
{
    private bool explicitMask,onlyAttributes;
    internal static string ImcPath(PartKey key){
        if(key.Effect)return "";
        if(key.Slot.IsWeapon())return WeaponImc(ImcModel(key),key.Body);
        return (int)key.Slot<5?$"chara/equipment/e{key.Model:D4}/e{key.Model:D4}.imc":
            $"chara/accessory/a{key.Model:D4}/a{key.Model:D4}.imc";
    }
    // Each variant contains only the entries corresponding to the set bits.
    // A material set is not an equipment variant. A manual material choice
    // must not accidentally change the visible submeshes on a vanilla item.
    internal static bool ReadImc(ReadOnlySpan<byte> data,PartKey key,int row,out int material,out int mask)=>
        ReadImcRow(data,key,row,out material,out mask,out _,out _);
    internal static bool ReadImcRow(ReadOnlySpan<byte> data,PartKey key,int row,out int material,out int mask,
        out int effect,out int actual){
        material=mask=actual=0;effect=-1;
        if(key.Effect||data.Length<10||row<0)return false;
        int count=BinaryPrimitives.ReadUInt16LittleEndian(data);
        uint parts=BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        int index=key.Slot.IsWeapon()?0:(int)key.Slot%5;
        uint bit=1u<<index;
        int n=BitOperations.PopCount(parts);
        if((parts&bit)==0||n>16||4+6*n*(count+1)>data.Length)return false;
        actual=row<=count?row:0;
        int at=4+6*(actual*n+BitOperations.PopCount(parts&(bit-1)));
        material=data[at];
        mask=BinaryPrimitives.ReadUInt16LittleEndian(data[(at+2)..])&1023;
        effect=data[at+4];
        return material!=0;
    }
    internal void ReadOriginalImc(Func<string,byte[]?>? vanilla){
        if(Original!=null){ReadGameImc(vanilla);return;}
        ReadBaseImc(vanilla);
        if(!Key.Effect&&variant==0)TryCompleteMaterialSet();
    }
    private void ReadBaseImc(Func<string,byte[]?>? vanilla){
        if(Key.Effect||explicitMask&&!onlyAttributes&&VfxId>=0)return;
        string name=ImcPath(Key);
        if(ImcModel(Key)!=Key.Model&&Paths.Contains(WeaponImc(Key.Model,Key.Body)))
            name=WeaponImc(Key.Model,Key.Body);
        if(vanilla==null&&!Paths.Contains(name))return;
        byte[]? raw;
        try{raw=Read(name,1<<20,vanilla);}catch(FileNotFoundException){return;}
        if(raw==null||!ReadImcRow(raw,Key,ImcRow,out int value,out int mask,out int effect,out int row))return;
        // A mask-only group toggles mesh visibility. Its placeholder entry
        // supplies the material and VFX only if this IMC row does not exist.
        if(onlyAttributes){
            if(row==ImcRow){
                VfxId=effect;
                if(variant==0)Material=value;
            }
            return;
        }
        if(VfxId<0){VfxId=effect;ImcRow=row;}
        if(explicitMask)return;
        Mask=defaultMask=mask;
        if(variant==0){
            var choices=Variants();
            // A PMP can supply a single new material directory even if its
            // original row points to another directory.
            Material=choices.Length==1?choices[0]:value;
        }
    }
}
