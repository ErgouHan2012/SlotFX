namespace SlotFX.Wardrobe;

// Presets remember only the explicitly selected skeleton, skin and palette.
// An automatic profile never stores any collection, absolute path or IPC id.
[Serializable]
public sealed class OutfitBody
{
    public string Skeleton="";
    public MaterialLink? Skin;
    internal bool Sane=>Skeleton is {Length:<=300}&&(Skin==null||Skin is {Prefer:false,Sane:true});
    internal OutfitBody Copy()=>new(){Skeleton=Skeleton,Skin=Skin?.Copy()};
    internal bool Matches(OutfitBody? other)=>other!=null&&Skeleton==other.Skeleton&&
        (Skin==null?other.Skin==null:other.Skin!=null&&Skin.Matches(other.Skin));
    internal static OutfitBody Current(Configuration config){
        var skin=config.WardrobeSkin;
        return new(){
            Skeleton=config.WardrobeSkeleton,
            Skin=skin.Length==0?null:config.WardrobePalette is {Sane:true,Prefer:false} m&&m.Source==skin?m.Copy():new(){Source=skin}
        };
    }
    internal void Remember(Configuration config){
        config.WardrobeSkeleton=Skeleton;
        config.WardrobeSkin=Skin?.Source??"";
        config.WardrobePalette=Skin?.Copy();
    }
    internal static bool HasChoices(ModGroup group)=>
        group.Imc==null&&(group.Multi||group.Options.Length>1)&&
        (group.Combinations??group.Options.Select(o=>o.Files)).Any(data=>data.Files.Keys.Concat(data.Swaps.Keys).Any(SkinFiles.Accept));
    internal static List<string> Choices(ModGroup group,MaterialLink? skin){
        try{
            return group.Selected(skin?.Options.GetValueOrDefault(group.Id)).Select(o=>o.Id).ToList();
        }catch(InvalidDataException){
            // A mod author can delete an option. The UI lets the user replace
            // it; workers independently reject a stale saved preset.
            return group.Selected(null).Select(o=>o.Id).ToList();
        }
    }
    internal static LocalFiles Resolve(LocalMod mod,MaterialLink? link){
        if(link!=null&&(!link.Sane||link.Source!=mod.Id||link.Prefer||
            link.Options.Keys.Any(id=>!mod.Groups.Any(g=>g.Id==id&&HasChoices(g)))))
            throw new InvalidDataException("皮肤选项已变更，请重新选择");
        var map=new LocalFiles(mod.Folder,default,0);
        // Keep only the selected body's own character textures and body
        // materials. A swap cannot use an unrelated piece as its source.
        void Merge(ModData data){
            map.Merge(new(data.Files.Where(k=>SkinFiles.Accept(k.Key)).ToDictionary(StringComparer.Ordinal),
                data.Swaps.Where(k=>SkinFiles.Accept(k.Key)&&SkinFiles.Accept(k.Value)).ToDictionary(StringComparer.Ordinal),[],[]));
        }
        Merge(mod.Base);
        foreach(var group in mod.Groups.OrderBy(g=>g.Priority)){
            if(group.Imc!=null)continue;
            var options=group.Selected(link?.Options.GetValueOrDefault(group.Id)).ToArray();
            if(group.Combinations is {} containers){
                int mask=0;
                foreach(var option in options)mask|=1<<Array.IndexOf(group.Options,option);
                if((uint)mask<(uint)containers.Length)Merge(containers[mask]);
            }else foreach(var option in group.MergeOrder(options))Merge(option.Files);
        }
        return map;
    }
}
