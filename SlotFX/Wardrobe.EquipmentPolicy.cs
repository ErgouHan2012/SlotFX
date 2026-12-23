using SlotFX.Core;

namespace SlotFX.Wardrobe;

// The independent wardrobe never writes a game's EQP entry. Its visibility
// rules only trim and fit seams between selected models.
internal readonly record struct EquipmentPolicy(Slot Slot,ushort SetId,ulong Flags)
{
    internal const string File="chara/xls/equipmentparameter/equipmentparameter.eqp";
    private const uint Neck=1,Elbow=2,Wrist=4,Waist=8,Knee=16,Shin=32,Cuff=64,Gorget=128,
        KneePad=256,Boot=512;
    internal bool Applies(PartKey k)=>!k.Effect&&Slot==k.Slot&&SetId==k.Model;
    internal static ulong GameFlags(ReadOnlySpan<byte> data,ushort id){
        // Block 0 uses its first eight bytes as a sparse availability mask.
        if(data.Length<8||id is 0 or >=10240)return 0;
        ulong blocks=BinaryPrimitives.ReadUInt64LittleEndian(data),bit=1UL<<(id/160);
        if((blocks&bit)==0)return 0;
        int pos=(BitOperations.PopCount(blocks&(bit-1))*160+id%160)*8;
        return pos>=8&&pos<=data.Length-8?BinaryPrimitives.ReadUInt64LittleEndian(data[pos..]):0;
    }
    internal static uint Coverage(IEnumerable<LocalFiles> selected,Func<string,byte[]?>? vanilla){
        int slots=0;
        foreach(var local in selected)if(!local.Key.Effect&&(uint)local.Key.Slot<5)slots|=1<<(int)local.Key.Slot;
        if(BitOperations.PopCount((uint)slots)<2)return 0;
        bool Has(Slot slot)=>(slots&(1<<(int)slot))!=0;
        uint shared=0;
        int body=0,legs=0,hands=0,feet=0;
        // Hands and feet encode a length, not three independent masks.
        // 03 and 0B both stop below the first removable sleeve/shin seam.
        static int Length(int flags)=>(flags&15) switch{
            3=>1,11=>2,5 or 13=>3,7 or 15=>4,_=>0
        };
        byte[]? data=null;
        foreach(var local in selected){
            if(local.Key.Effect||(uint)local.Key.Slot>=5)continue;
            ulong flags=local.Eqp??GameFlags(data??=vanilla?.Invoke(File)??[],local.Key.Model);
            bool Flag(int bit)=>(flags&(1UL<<bit))!=0;
            switch(local.Key.Slot){
                case Slot.Head when Flag(40):
                    if(Has(Slot.Body)&&Flag(44))shared|=Neck;
                    break;
                case Slot.Body when Flag(0):
                    if(Has(Slot.Legs)&&Flag(1))shared|=Waist;
                    body|=(int)(flags&0x78);
                    if(Has(Slot.Head)&&Flag(7))shared|=Gorget;
                    break;
                case Slot.Hands when Flag(24):
                    if(Has(Slot.Body))hands=Math.Max(hands,Length((int)(flags>>24&15)));
                    break;
                case Slot.Legs when Flag(16):
                    if(Has(Slot.Feet)&&Flag(17))shared|=KneePad;
                    legs|=(int)(flags>>16&0x1c);
                    break;
                case Slot.Feet when Flag(32):
                    if(Has(Slot.Legs))feet=Math.Max(feet,Length((int)(flags>>32&15)));
                    break;
            }
        }
        // Keep one continuous side of each seam. Removing both sides leaves
        // a bare gap between the wrist and elbow, or ankle and knee.
        shared|=hands switch{
            1 when (body&0x18)!=0=>Cuff|GeometryAuditShapes.Glove,
            2 when (body&0x10)!=0=>Cuff|GeometryAuditShapes.Glove,
            3 when (body&0x20)!=0=>Cuff|GeometryAuditShapes.Glove,
            4 when (body&0x40)!=0=>Cuff|GeometryAuditShapes.Glove,
            2=>GeometryAuditShapes.SleeveWrist,
            3=>Wrist|GeometryAuditShapes.SleeveElbow,
            4=>Wrist|Elbow|GeometryAuditShapes.SleeveShoulder,
            _=>0u
        };
        shared|=feet switch{
            1 when (legs&0x0c)!=0=>Boot|GeometryAuditShapes.Shoe,
            2 when (legs&0x08)!=0=>Boot|GeometryAuditShapes.Shoe,
            3 when (legs&0x10)!=0=>Boot|GeometryAuditShapes.Shoe,
            2=>GeometryAuditShapes.LegAnkle,
            3=>Shin|GeometryAuditShapes.LegKnee,
            4=>Shin|Knee|GeometryAuditShapes.LegThigh,
            _=>0u
        };
        return shared;
    }

    internal static bool Suppressed(string attr,int mask,uint coverage,int race){
        if(!attr.StartsWith("atr_",StringComparison.Ordinal))return false;
        if(attr[^1] is >= 'a' and <= 'j'&&
            ((attr.Length==8&&attr[5]=='v'&&attr[6]=='_'&&"mtgdsenwrb".Contains(attr[4]))||
             (attr.Length==11&&attr.StartsWith("atr_parts_",StringComparison.Ordinal))))
            return (mask&(1<<(attr[^1]-'a')))==0;
        if(race>0&&attr is ("atr_tlh" or "atr_tls")){
            bool hasTail=race is 701 or 801 or 1301 or 1401 or 1501 or 1601;
            return attr=="atr_tlh"?hasTail:!hasTail;
        }
        uint hidden=attr switch{
            "atr_nek"=>Neck,"atr_ude"=>Elbow,"atr_hij"=>Wrist,"atr_kod"=>Waist,
            "atr_hiz"=>Knee,"atr_sne"=>Shin,"atr_arm"=>Cuff,"atr_inr"=>Gorget,
            "atr_lpd"=>KneePad,"atr_leg"=>Boot,_=>0u
        };
        return (coverage&hidden)!=0;
    }
}
