namespace SlotFX.Wardrobe;

// Dye IDs index the game's per-material templates. Stain sheet swatches
// alone cannot reproduce dyed highlights, emissive rows or the second dye.
internal sealed class StainTemplates(Func<string,byte[]?>? game,ushort first,ushort second)
{
    internal const string Current="chara/base_material/stainingtemplate_gud.stm";
    internal const string Legacy="chara/base_material/stainingtemplate.stm";
    private byte[]? modern,old;
    private byte[] Table(bool classic){
        ref var bytes=ref (classic?ref old:ref modern);
        if(bytes!=null)return bytes;
        byte[]? loaded=game?.Invoke(classic?Legacy:Current);
        return bytes=loaded is {Length:>=8 and <=(4<<20)}?loaded:[];
    }

    // Fields 3 and 7 of the expanded legacy shader carry shininess and
    // specular strength in the opposite order from the old 4x16 table.
    private static ReadOnlySpan<byte> LegacyFields=>[0,4,8,3,7];
    private static ReadOnlySpan<byte> CurrentFields=>[0,4,8,11,18,16,12,13,14,19,27,21];
    internal bool Apply(Span<float> row,uint rule){
        if((rule&0xfff)==0)return false;
        int id=((rule>>27)&3) switch{0=>first,1=>second,_=>0};
        if(id is <=0 or >=254)return false;
        int template=(int)(rule>>16)&0x7ff;
        if(template==0)return false;
        bool classic=template<1000;
        var bytes=Table(classic);
        ReadOnlySpan<byte> positions=classic?LegacyFields:CurrentFields;
        if(row.Length<32||bytes.Length<8||BinaryPrimitives.ReadUInt16LittleEndian(bytes)!=0x534d||
           bytes[2]!=1||bytes[3]!=(classic?1:2))return false;
        int count=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4)),entries=8+8*count;
        if(count is 0 or >4096||bytes.Length<entries)return false;
        if(!classic&&(bytes[6]!=3||bytes[7]!=9))return false;
        var d=new PackedData(bytes);
        int entry=-1;
        for(int i=0;i<count;i++)if(d.U32(8+4*i)==template){entry=i;break;}
        if(entry<0)return false;
        long start=entries+d.U32(8+4*(count+entry))*2L;
        long end=entry+1<count?entries+d.U32(8+4*(count+entry+1))*2L:bytes.Length;
        long dataBase=start+positions.Length*2;
        if(start<entries||dataBase>end||end>bytes.Length)return false;
        // A malformed column must not leave a partially dyed material.
        Span<float> staged=stackalloc float[32];
        row[..32].CopyTo(staged);
        int before=0;
        for(int col=0;col<positions.Length;col++){
            int after=d.U16((int)start+2*col)*2;
            if(after<before||dataBase+after>end)return false;
            int length=after-before,offset=(int)dataBase+before;
            before=after;
            if((rule&(1u<<col))==0)continue;
            int size=col<3?3:1;
            var target=staged.Slice(positions[col],size);
            if(length==0){target.Clear();continue;}
            int stride=2*size;
            if(length==254*stride)offset+=(id-1)*stride;
            else if(length!=stride){
                // Compressed columns end in a 254-byte 1-based lookup,
                // including a sentinel for "no dye" in element zero.
                int codes=length-254;
                if(codes<=0||codes%stride!=0)return false;
                int code=bytes[offset+codes+id];
                // Zero is a genuine all-zero value (for example the
                // non-metallic dyes in metallic template 1520).
                if(code==0){target.Clear();continue;}
                if(code==255)return false;
                if(code>codes/stride)return false;
                offset+=(code-1)*stride;
            }
            for(int k=0;k<size;k++){
                float value=d.Half(offset+2*k);
                if(!float.IsFinite(value))return false;
                target[k]=value;
            }
        }
        staged.CopyTo(row);
        return true;
    }
}
