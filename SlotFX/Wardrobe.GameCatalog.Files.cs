using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class LocalFiles
{
    internal GameCatalog.Source? Original {get;init;}
    private static readonly string[] OriginalSuffix=["met","top","glv","dwn","sho","ear","nek","wrs","rir","ril"];
    private GameCatalog.Source OriginalItem(){
        if(Original is not {} source||source.Key!=Key||source.ItemId==0||source.Variant==0||Key.Effect||
           !Key.Slot.IsGear()||!Key.Slot.Valid(Key.Model,Key.Body))
            throw new InvalidDataException("原版物品信息不匹配");
        return source;
    }
    // Glasses share the game's _met.mdl filename convention and the first
    // IMC entry. Only the file resolver needs that distinction. The item,
    // coverage and suppression masks keep the separate facewear slot.
    private PartKey ArchiveKey=>Key.Slot==Slot.Facewear?Key with{Slot=Slot.Head}:Key;
    internal string PickGameModel(int race,RaceMap? map){
        var source=OriginalItem();
        if(Key.Slot.IsWeapon()){
            var weapon=$"chara/weapon/w{Key.Model:D4}/obj/body/b{Key.Body:D4}/model/w{Key.Model:D4}b{Key.Body:D4}.mdl";
            if(source.Exists(weapon))return weapon;
        }else{
            var slot=ArchiveKey.Slot;
            bool accessory=(int)slot>=5;
            string set=(accessory?"a":"e")+Key.Model.ToString("D4");
            string prefix=$"chara/{(accessory?"accessory":"equipment")}/{set}/model/";
            string suffix=OriginalSuffix[(int)slot];
            var candidates=race==0?[101,201]:Candidates(race);
            var chain=map?.Ancestors(race).Concat(candidates)??candidates;
            string? available=null;
            foreach(int id in chain.Distinct()){
                if(id is <1 or >9999)continue;
                string model=$"{prefix}c{id:D4}{set}_{suffix}.mdl";
                if(!source.Exists(model))continue;
                if(map?.AllowsModel(id,Key)!=false)return model;
                available??=model;
            }
            if(available!=null)return available;
        }
        throw new InvalidDataException("当前体型或部位没有可用的原版装备模型");
    }
    internal void ReadGameImc(Func<string,byte[]?>? vanilla){
        var source=OriginalItem();
        // Excel encodes an IMC row, not a material directory. Always resolve
        // the actual row and its submesh mask before loading the MDL.
        var file=ArchiveKey;
        var data=Read(ImcPath(file),1<<20,vanilla);
        if(data==null||!ReadImcRow(data,file,source.Variant,out int material,out int mask,out int effect,out int row))
            throw new InvalidDataException("无法读取原版装备的材质和部件信息");
        VfxId=effect;ImcRow=row;
        Material=material;
        Mask=defaultMask=mask;
    }
}
