using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class RaceMap
{
    private readonly Func<string,byte[]?>? archive;
    private readonly Dictionary<string,byte[]?> tables=new(StringComparer.Ordinal);

    private static string Table(int race,bool accessory)=>
        $"chara/xls/charadb/{(accessory?"accessory":"equipment")}deformerparameter/c{race:D4}.eqdp";
    private static readonly HashSet<string> AllowedTables=Enumerable.Range(1,18)
        .SelectMany(n=>new[]{Table(n*100+1,false),Table(n*100+1,true)}).ToHashSet(StringComparer.Ordinal);
    internal static bool IsEquipmentTable(string path)=>path.EndsWith(".eqdp",StringComparison.Ordinal)&&AllowedTables.Contains(path);

    // Optional SqPack metadata for original items only. The mere presence
    // of a stale race MDL does not mean the client selects it. Package paths
    // and material names remain entirely under the selected author's control.
    internal bool AllowsModel(int race,PartKey key){
        if(archive==null||race is <101 or >1801||race%100!=1||key.Effect||(uint)key.Slot>=10)return true;
        string path=Table(race,key.Slot>=Slot.Ears);
        byte[]? data;
        lock(tables){
            if(!tables.TryGetValue(path,out data)){
                try{data=archive(path);}
                catch(Exception ex)when(ex is IOException or InvalidDataException or UnauthorizedAccessException){data=null;}
                if(data is not {Length:>=6 and <=65536})data=null;
                tables[path]=data;
            }
        }
        return ModelFlag(data,key)!=false;
    }

    // EQDP 0x0101 uses sparse 64-entry pages indexed in ushort units.
    // The high bit of each slot pair selects a model, not its material.
    internal static bool? ModelFlag(ReadOnlySpan<byte> data,PartKey key){
        if(data.Length<6||key.Model==0||(uint)key.Slot>=10||
           BinaryPrimitives.ReadUInt16LittleEndian(data)!=0x0101||
           BinaryPrimitives.ReadUInt16LittleEndian(data[2..])!=64)return null;
        int pages=BinaryPrimitives.ReadUInt16LittleEndian(data[4..]),page=key.Model/64;
        int start=6+pages*2;
        if(page>=pages||start>data.Length)return null;
        int offset=BinaryPrimitives.ReadUInt16LittleEndian(data[(6+page*2)..]);
        if(offset==ushort.MaxValue)return false;
        if(offset%64!=0||start+2*(offset+64)>data.Length)return null;
        int at=start+2*(offset+key.Model%64);
        return (BinaryPrimitives.ReadUInt16LittleEndian(data[at..])&(2<<(2*((int)key.Slot%5))))!=0;
    }
}
