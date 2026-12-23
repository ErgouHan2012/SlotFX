using Dalamud.Plugin.Services;
using Lumina.Data;
using Lumina.Excel;
using Item=Lumina.Excel.Sheets.Item;
using EquipSlots=Lumina.Excel.Sheets.EquipSlotCategory;
using SlotFX.Core;

namespace SlotFX.Wardrobe;

// Optional, metadata-only index. No model, material, IMC or texture is opened
// when this list is created. The existing outfit worker resolves only choices.
internal static partial class GameCatalog
{
    internal const string Prefix="game:item:";
    private static readonly ModData Empty=new([],[],[],[]);
    internal sealed record Source(uint ItemId,PartKey Key,byte Variant,string Chinese,string English,
        byte Dyes,Func<string,bool> Exists);
    internal readonly record struct Appearance(PartKey Key,byte Variant);

    internal static ModPart[] Load(IDataManager game,CancellationToken token=default)
        =>Read(game.Excel,game.FileExists,token);
    internal static ModPart[] Read(ExcelModule sheets,Func<string,bool> exists,CancellationToken token=default){
        token.ThrowIfCancellationRequested();
        var local=sheets.GetSheet<Item>();
        var layout=sheets.GetSheet<EquipSlots>();
        var zh=OtherLanguage(local,Language.ChineseSimplified);
        var en=OtherLanguage(local,Language.English);
        var parts=new List<ModPart>(Math.Clamp(local.Count*2/3,256,65536));
        Span<Appearance> appearances=stackalloc Appearance[2];
        foreach(var row in local){
            token.ThrowIfCancellationRequested();
            if(row.RowId==0||row.ModelMain==0||row.EquipSlotCategory.RowId==0||
               !layout.TryGetRow(row.EquipSlotCategory.RowId,out var slot))continue;
            int count=Expand(Positive(slot),slot.OffHand,row.ModelMain,row.ModelSub,appearances);
            if(count==0)continue;
            string name=Text(row);
            string chinese=local.Language is Language.ChineseSimplified or Language.ChineseTraditional or Language.TraditionalChinese
                ?name:Translated(zh,row);
            string english=local.Language==Language.English?name:Translated(en,row);
            if(name.Length==0)name=chinese.Length>0?chinese:english;
            if(name.Length==0)continue;
            for(int i=0;i<count;i++)
                parts.Add(Part(row.RowId,appearances[i],name,chinese,english,row.DyeCount,exists));
        }
        token.ThrowIfCancellationRequested();
        try{parts.AddRange(ReadFacewear(sheets,exists,token));}
        catch(Exception ex)when(ex is not OperationCanceledException and not OutOfMemoryException){
            // The optional bonus-item sheets need not exist on every data
            // pack. An unavailable sheet must not empty the equipment tab.
        }
        return parts.ToArray();
    }
    private static ExcelSheet<T>? OtherLanguage<T>(ExcelSheet<T> local,Language language) where T:struct,IExcelRow<T>{
        if(local.Language==language)return null;
        try{
            var other=local.Module.GetSheet<T>(language);
            // Some regional clients silently provide the local sheet for every
            // language. Never label that fallback as a genuine translation.
            return other.Language==language?other:null;
        }catch(Exception ex)when(ex is not OperationCanceledException and not OutOfMemoryException){
            return null;
        }
    }
    private static string Text(Item row)=>Clean(row.Name.ExtractText());
    private static string Clean(string value){
        string s=value.Trim();
        return s.Length is >0 and <=256&&!s.StartsWith("_rsv_",StringComparison.OrdinalIgnoreCase)?s:"";
    }
    private static string Translated(ExcelSheet<Item>? sheet,Item row)
        =>sheet!=null&&sheet.TryGetRow(row.RowId,out var other)&&row.ModelMain==other.ModelMain&&
            row.ModelSub==other.ModelSub?Text(other):"";

    internal static ModIndex Merge(ModIndex index,ModPart[] parts){
        // A repeated refresh replaces the game list, never duplicate it or
        // discard independent resources, footprints and body overrides.
        var combined=index.Parts.Where(p=>p.Mod.Original==null).Concat(parts).ToArray();
        return new(index.Root,combined,index.Scanned,index.Skipped,index.Footprints,index.Skins){
            Resources=index.Resources,Skeletons=index.Skeletons,ExternalUnavailable=index.ExternalUnavailable,Imports=index.Imports,Packages=index.Packages};
    }
    internal static ModPart Part(uint rowId,Appearance appearance,string title,string zh,string en,byte dyes,Func<string,bool> exists){
        var original=new Source(rowId,appearance.Key,appearance.Variant,zh,en,dyes,exists);
        string prefix=appearance.Key.Slot==Slot.Facewear?FacePrefix:Prefix;
        return new(new(prefix+rowId,title,"","FFXIV",Empty,[],original),appearance.Key);
    }
    internal static string Name(ModPart part,bool english){
        if(part.Mod.Original is not {} item)return part.Mod.Name;
        string translated=english?item.English:item.Chinese;
        return translated.Length>0?translated:part.Mod.Name;
    }
    internal static bool Matches(ModPart part,string query){
        if(query.Length==0||part.Mod.Name.Contains(query,StringComparison.OrdinalIgnoreCase)||
           part.Mod.Author.Contains(query,StringComparison.OrdinalIgnoreCase))return true;
        if(part.Mod.Original is {} source){
            if(source.Chinese.Contains(query,StringComparison.OrdinalIgnoreCase)||
               source.English.Contains(query,StringComparison.OrdinalIgnoreCase)||
               part.Mod.Id.AsSpan(part.Mod.Id.LastIndexOf(':')+1).Contains(query.AsSpan(),StringComparison.Ordinal))return true;
        }else if(Path.GetFileName(part.Mod.Folder).Contains(query,StringComparison.OrdinalIgnoreCase))return true;
        if(!char.IsAsciiDigit(query[0]))return false;
        // Filtering may visit more than 30,000 rows on a keystroke.
        // Format into a temporary span rather than allocating one string per item.
        Span<char> digits=stackalloc char[24];
        if(!part.Key.Model.TryFormat(digits,out int count))return false;
        if(part.Key.Body!=0){
            digits[count++]='/';
            if(!part.Key.Body.TryFormat(digits[count..],out int length))return false;
            count+=length;
        }
        if(part.Mod.Original is {} original&&query.Contains('/')){
            digits[count++]='/';
            if(!original.Variant.TryFormat(digits[count..],out int length))return false;
            count+=length;
        }
        return digits[..count].Contains(query.AsSpan(),StringComparison.Ordinal);
    }
    private static int Positive(EquipSlots row){
        // -1 means that the slot is occupied / blocked, not that the item's
        // main model should be applied to it.
        static int Bit(Slot slot,sbyte equipped)=>equipped>0?1<<(int)slot:0;
        return Bit(Slot.MainHand,row.MainHand)|Bit(Slot.OffHand,row.OffHand)|
            Bit(Slot.Head,row.Head)|Bit(Slot.Body,row.Body)|Bit(Slot.Hands,row.Gloves)|
            Bit(Slot.Legs,row.Legs)|Bit(Slot.Feet,row.Feet)|Bit(Slot.Ears,row.Ears)|
            Bit(Slot.Neck,row.Neck)|Bit(Slot.Wrists,row.Wrists)|
            Bit(Slot.LeftRing,row.FingerL)|Bit(Slot.RightRing,row.FingerR);
    }
    internal static int Expand(int positive,sbyte offHand,ulong main,ulong sub,Span<Appearance> target){
        const int right=1<<(int)Slot.RightRing,left=1<<(int)Slot.LeftRing;
        const int primary=1<<(int)Slot.MainHand,secondary=1<<(int)Slot.OffHand;
        if(positive==0)return 0;
        if(positive==(right|left)){
            if(!Decode(Slot.RightRing,main,out target[0])||!Decode(Slot.LeftRing,main,out target[1]))return 0;
            return 2;
        }
        if((positive&primary)!=0){
            if((positive&~(primary|secondary))!=0||!Decode(Slot.MainHand,main,out target[0]))return 0;
            // The paired model on a two-handed item is distinct from the
            // main model. Standalone tools can carry a third, job-specific
            // attachment; it cannot be selected as the other hand.
            if(offHand!=0&&sub!=0&&Decode(Slot.OffHand,sub,out target[1]))return 2;
            return 1;
        }
        if(!BitOperations.IsPow2(positive))return 0;
        var slot=(Slot)BitOperations.TrailingZeroCount((uint)positive);
        return Decode(slot,main,out target[0])?1:0;
    }
    internal static bool Decode(Slot slot,ulong packed,out Appearance appearance){
        appearance=default;
        if((uint)slot>(int)Slot.OffHand)return false;
        ushort model=(ushort)packed;
        ushort body=slot.IsWeapon()?(ushort)(packed>>16):(ushort)0;
        ulong row=packed>>(slot.IsWeapon()?32:16);
        if(!slot.Valid(model,body)||row is <1 or >255)return false;
        appearance=new(new(slot,model,body,false),(byte)row);
        return true;
    }
}
