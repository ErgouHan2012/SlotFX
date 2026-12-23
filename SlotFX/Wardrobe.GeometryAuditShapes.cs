using SlotFX.Core;

namespace SlotFX.Wardrobe;

// Geometry used to close the visible edge of a glove, sleeve, trouser or boot.
// A shape replaces individual index-buffer entries, not the entire source
// vertex. The alternate vertex already carries its own UV, normal and weights.
internal readonly record struct GeometryAuditShapes(int Meshes,int Count,int Values,int Limit)
{
    internal const uint SleeveWrist=1u<<10,SleeveElbow=1u<<11,SleeveShoulder=1u<<12,
        LegAnkle=1u<<13,LegKnee=1u<<14,LegThigh=1u<<15,Glove=1u<<16,Shoe=1u<<17;

    internal static GeometryAuditShapes Find(PackedData d,int strings,int header,int tablesStart,int vBase,
        int lodMeshes,Slot? slot,uint coverage){
        int count=d.U16(header+16);
        if(count==0||coverage==0)return default;
        // Only one length per seam. A top can carry a shape named shp_mom
        // too, so a match on the name alone is insufficient.
        string? target=slot switch{
            Slot.Body when (coverage&SleeveShoulder)!=0=>"shp_kat",
            Slot.Body when (coverage&SleeveElbow)!=0=>"shp_ude",
            Slot.Body when (coverage&SleeveWrist)!=0=>"shp_hij",
            Slot.Legs when (coverage&LegThigh)!=0=>"shp_mom",
            Slot.Legs when (coverage&LegKnee)!=0=>"shp_hiz",
            Slot.Legs when (coverage&LegAnkle)!=0=>"shp_sne",
            Slot.Hands when (coverage&Glove)!=0=>"shp_arm",
            Slot.Feet when (coverage&Shoe)!=0=>"shp_leg",
            _=>null
        };
        if(target==null)return default;
        int tables=d.U16(header+14),meshes=d.U16(header+18),values=d.U16(header+20);
        // V6 stores a directory followed by a padded ushort bone array.
        int shapes=tablesStart+(d.Byte(0)==6?4*tables+2*d.U16(header+44):132*tables);
        int refs=shapes+16*count,data=refs+12*meshes;
        int bytes=header-strings-8;
        if(data+4*values>vBase||bytes<=target.Length)return default;
        for(int i=0;i<count;i++){
            int p=shapes+16*i;
            uint offset=d.U32(p);
            if(offset>=(uint)(bytes-target.Length))continue;
            int text=strings+8+(int)offset;
            int k=0;
            while(k<target.Length&&d.Byte(text+k)==target[k])k++;
            if(k!=target.Length||d.Byte(text+k)!=0)continue;
            int start=d.U16(p+4),n=d.U16(p+10); // LOD0 only.
            if(n==0||n>lodMeshes||start+n>meshes)return default;
            return new(refs+12*start,n,data,values);
        }
        return default;
    }

    internal Dictionary<int,ushort>? ForMesh(PackedData d,int start,int length,int vertices){
        for(int i=0;i<Count;i++){
            int p=Meshes+i*12;
            if(d.U32(p)!=(uint)start)continue;
            uint n=d.U32(p+4),first=d.U32(p+8);
            if(n==0||n>(uint)Limit||n>(uint)length||first>(uint)Limit-n)return null;
            var map=new Dictionary<int,ushort>((int)n);
            int data=Values+(int)first*4;
            for(int j=0;j<(int)n;j++){
                int index=d.U16(data+j*4);
                ushort vertex=d.U16(data+j*4+2);
                if(index>=length||vertex>=vertices||!map.TryAdd(start+index,vertex))return null;
            }
            return map;
        }
        return null;
    }
}
