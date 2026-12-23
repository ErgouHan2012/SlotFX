using System.Runtime.CompilerServices;
using Lumina.Data;
using Lumina.Excel;
using Glasses=Lumina.Excel.Sheets.Glasses;
using Style=Lumina.Excel.Sheets.GlassesStyle;
using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal static partial class GameCatalog
{
    // Remain discoverable by the existing saved-outfit path while keeping
    // Glasses.RowId and Item.RowId in disjoint namespaces.
    internal const string FacePrefix=Prefix+"glasses:";
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<ModPart> ReadFacewear(ExcelModule sheets,Func<string,bool> exists,CancellationToken token){
        var frames=sheets.GetSheet<Glasses>();
        var styles=sheets.GetSheet<Style>();
        var zh=OtherLanguage(frames,Language.ChineseSimplified);
        var en=OtherLanguage(frames,Language.English);
        var seen=new HashSet<uint>();
        var parts=new List<ModPart>(Math.Min(4096,frames.Count));
        foreach(var style in styles){
            token.ThrowIfCancellationRequested();
            // This is the same bonus slot targeted by Scene.ReadFacewear.
            // Style row zero is valid. Glasses row zero is the empty choice.
            if(style.GlassesSlot!=0)continue;
            foreach(var reference in style.Glasses){
                uint id=reference.RowId;
                if(id==0||!frames.TryGetRow(id,out var frame)||frame.Style.RowId!=style.RowId||
                   !DecodeFacewear(style.GlassesSlot,frame.Model,out var appearance)||!seen.Add(id))continue;
                string name=Clean(frame.Name.ExtractText());
                string chinese=frames.Language is Language.ChineseSimplified or Language.ChineseTraditional or Language.TraditionalChinese
                    ?name:Translated(zh,frame);
                string english=frames.Language==Language.English?name:Translated(en,frame);
                if(name.Length==0)name=chinese.Length>0?chinese:english;
                if(name.Length!=0)parts.Add(Part(id,appearance,name,chinese,english,0,exists));
            }
        }
        return parts;
    }
    private static string Translated(ExcelSheet<Glasses>? sheet,Glasses frame)
        =>sheet!=null&&sheet.TryGetRow(frame.RowId,out var other)&&frame.Model==other.Model&&
          frame.Style.RowId==other.Style.RowId?Clean(other.Name.ExtractText()):"";
    internal static bool DecodeFacewear(short slot,uint packed,out Appearance appearance){
        appearance=default;
        ushort model=(ushort)packed;
        uint variant=packed>>16;
        if(slot!=0||!Slot.Facewear.Valid(model,0)||variant is <1 or >255)return false;
        appearance=new(new(Slot.Facewear,model,0,false),(byte)variant);
        return true;
    }
}
