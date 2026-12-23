namespace SlotFX.Footprints;

// Cues are local to a single PAP animation, in its own TMLB time domain.
// No external TMB, file name, preview schedule or feet other than 34/35 are used.
internal sealed record FootEvents(int Period,StepCue[] Cues)
{
    private const int MaxEntries=1024,MaxTmlb=1024*1024;
    internal static bool Movement(ReadOnlySpan<byte> name)=>
        name.SequenceEqual("cbnm_01f_lp0"u8)||name.SequenceEqual("cbnm_01b_lp0"u8)||
        name.SequenceEqual("cbnm_01l_lp0"u8)||name.SequenceEqual("cbnm_01r_lp0"u8)||
        name.SequenceEqual("cbnm_02f_lp0"u8)||name.SequenceEqual("cbnm_02f_f"u8)||
        name.SequenceEqual("cbnm_02l_lp0"u8)||name.SequenceEqual("cbnm_02r_lp0"u8)||
        name.SequenceEqual("cbnm_sprint_lp0"u8);

    private static int U16(ReadOnlySpan<byte> b,int n)=>BinaryPrimitives.ReadUInt16LittleEndian(b[n..]);
    private static int I32(ReadOnlySpan<byte> b,int n)=>BinaryPrimitives.ReadInt32LittleEndian(b[n..]);
    internal static ReadOnlySpan<byte> Name(ReadOnlySpan<byte> entry){
        int end=entry.IndexOf((byte)0);
        return end>=0?entry[..end]:entry;
    }

    // Also check the name and binding against the selected animation. An
    // unrelated or partially replaced motion pack must not supply its cues.
    internal static ReadOnlySpan<byte> Timeline(ReadOnlySpan<byte> pap,int clip,int binding,ReadOnlySpan<byte> name){
        if(pap.Length<26||!pap.StartsWith("pap "u8)||U16(pap,8) is not (>=1 and <=256))return default;
        int count=U16(pap,8),table=I32(pap,14),havok=I32(pap,18),pos=I32(pap,22);
        if((uint)clip>=(uint)count||table<26||table>pap.Length-40*count||havok<table+40*count||pos<havok||pos>=pap.Length)return default;
        var entry=pap.Slice(table+clip*40,40);
        if(U16(entry,34)!=binding||name.IsEmpty||!Name(entry[..32]).SequenceEqual(name))return default;
        for(int i=0;i<=clip;i++){
            if(pos>pap.Length-12||!pap[pos..].StartsWith("TMLB"u8))return default;
            int size=I32(pap,pos+4);
            if(size is <12 or >MaxTmlb||size>pap.Length-pos)return default;
            if(i==clip)return pap.Slice(pos,size);
            pos=(pos+size+3)&~3;
        }
        return default;
    }

    // IDs in TMAL/TMAC/TMTR are relative to entry+8. Detached tracks can
    // still contain valid-looking C042 entries and must remain inactive.
    private static bool References(ReadOnlySpan<byte> data,int entry,int field,int entriesEnd,out ReadOnlySpan<byte> ids){
        ids=default;
        int offset=I32(data,entry+field),count=I32(data,entry+field+4);
        if(count==0)return true;
        if(count is <0 or >MaxEntries||offset<entriesEnd-entry-8||offset>data.Length-entry-8-2*count)return false;
        ids=data.Slice(entry+8+offset,2*count);
        return true;
    }
    private static bool Block(ReadOnlySpan<byte> data,int offset,ReadOnlySpan<byte> tag,int minimum)=>
        offset>0&&I32(data,offset+4)>=minimum&&data[offset..].StartsWith(tag);

    // null means there is no readable C042 source. A non-null zero-length
    // set preserves an author's explicit choice to disable all foot events.
    internal static FootEvents? Read(ReadOnlySpan<byte> data){
        if(data.Length is <28 or >MaxTmlb||!data.StartsWith("TMLB"u8)||I32(data,4)!=data.Length)return null;
        int n=I32(data,8),end=12,period=0,actors=0;
        if(n is <1 or >MaxEntries)return null;
        var byId=new Dictionary<int,int>(n);
        for(int i=0;i<n;i++){
            if(end>data.Length-8)return null;
            int size=I32(data,end+4);
            if(size<8||size>data.Length-end)return null;
            if(Block(data,end,"TMDH"u8,16))period=U16(data,end+12);
            else if(Block(data,end,"TMAL"u8,16))actors=end;
            else if(size>=12&&!byId.TryAdd(U16(data,end+8),end))return null;
            end+=size;
        }
        if(period is <1 or >65535||actors==0||!References(data,actors,8,end,out var ids))return null;
        var visited=new HashSet<int>();
        var events=new List<StepCue>();
        int budget=MaxEntries*3;
        bool hasFoot=false;
        for(int a=0;a<ids.Length;a+=2){
            int actor=byId.GetValueOrDefault(U16(ids,a));
            if(!Block(data,actor,"TMAC"u8,28)||!visited.Add(actor))continue;
            if(!References(data,actor,20,end,out var tracks))return null;
            if((budget-=tracks.Length/2)<0)return null;
            for(int t=0;t<tracks.Length;t+=2){
                int track=byId.GetValueOrDefault(U16(tracks,t));
                if(!Block(data,track,"TMTR"u8,24)||!visited.Add(track))continue;
                if(!References(data,track,12,end,out var entries))return null;
                if((budget-=entries.Length/2)<0)return null;
                for(int k=0;k<entries.Length;k+=2){
                    int e=byId.GetValueOrDefault(U16(entries,k));
                    if(!Block(data,e,"C042"u8,28)||!visited.Add(e))continue;
                    int frame=U16(data,e+10),id=I32(data,e+20);
                    if(id is not (34 or 35)||frame>=period)continue;
                    hasFoot=true;
                    if(I32(data,e+12)!=1)continue;
                    if(events.Count>=512)return null;
                    events.Add(new(frame,id));
                }
            }
        }
        return hasFoot?new(period,events.Distinct().OrderBy(x=>x.Frame).ToArray()):null;
    }
}
