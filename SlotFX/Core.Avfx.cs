namespace SlotFX.Core;

// Structural preflight for native layers. The bounds below are conservative project budgets.
internal static partial class Avfx
{
    private readonly record struct Tag(string Name,int At,int Size);
    private static Tag[] Tags(byte[] raw,int at,int size)
    {
        var list=new List<Tag>();
        int end=checked(at+size);
        Span<byte> name=stackalloc byte[4];
        while(at<end){
            if(end-at<8 || list.Count>=4096) throw new InvalidDataException("AVFX 记录数量或长度异常");
            raw.AsSpan(at,4).CopyTo(name);
            name.Reverse();
            int n=BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(at+4));
            at+=8;
            if(n<0 || n>end-at)throw new InvalidDataException("AVFX 数据段越界");
            list.Add(new Tag(Encoding.ASCII.GetString(name).TrimStart('\0'),at,n));
            at+=(n+3)&~3;
        }
        if(at!=end)throw new InvalidDataException("AVFX 填充长度错误");
        return list.ToArray();
    }
    private static int Int(byte[] raw,Tag t) => t.Size==4?BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(t.At)):
        throw new InvalidDataException("AVFX 标量长度错误");
    private static int Field(byte[] data,Tag[] tags,string name){
        var t=tags.LastOrDefault(v=>v.Name==name);
        if(t.Name==null)throw new InvalidDataException("AVFX 缺少字段 "+name);
        return Int(data,t);
    }
    private static void CheckIndex(int index,int count,bool optional,string name){
        if(index<0&&optional&&index==-1)return;
        if((uint)index>=(uint)count)throw new InvalidDataException($"AVFX {name} 的引用 {index} 越界");
    }
    internal static string[] Check(byte[] raw)
    {
        var top=Tags(raw,0,raw.Length);
        if(top.Length!=1||top[0].Name!="AVFX")throw new InvalidDataException("AVFX 文件头无效");
        var root=Tags(raw,top[0].At,top[0].Size);
        foreach(var (count,entry,limit) in new[]{("ScCn","Schd",32),("TlCn","TmLn",48),("EmCn","Emit",31),
            ("PrCn","Ptcl",127),("BdCn","Bind",32),("TxCn","Tex",127),("MdCn","Modl",127)}){
            int actual=root.Count(t=>t.Name==entry);
            if(actual>limit || root.Count(t=>t.Name==count)!=1 || actual!=Field(raw,root,count))
                throw new InvalidDataException($"AVFX {entry} 条数 {actual} 与声明不符或超过项目预算 {limit}");
        }
        int timelines=Field(raw,root,"TlCn"),emits=Field(raw,root,"EmCn"),particles=Field(raw,root,"PrCn"),binders=Field(raw,root,"BdCn");
        foreach(var e in root.Where(t=>t.Name=="Schd")){
            var tags=Tags(raw,e.At,e.Size);
            if(tags.Count(t=>t.Name=="Item")!=Field(raw,tags,"ItCn"))throw new InvalidDataException("AVFX 调度数量不一致");
            foreach(var row in tags.Where(t=>t.Name=="Item"))
                CheckIndex(Field(raw,Tags(raw,row.At,row.Size),"TlNo"),timelines,true,"调度时间轴");
        }
        foreach(var e in root.Where(t=>t.Name=="TmLn")){
            var tags=Tags(raw,e.At,e.Size);
            if(tags.Count(t=>t.Name=="Item")!=Field(raw,tags,"TICn"))throw new InvalidDataException("AVFX 时间轴条数不一致");
            foreach(var row in tags.Where(t=>t.Name=="Item")){
                var sub=Tags(raw,row.At,row.Size);
                CheckIndex(Field(raw,sub,"EmNo"),emits,true,"时间轴发射器");
                CheckIndex(Field(raw,sub,"BdNo"),binders,true,"时间轴挂点");
            }
        }
        foreach(var e in root.Where(t=>t.Name=="Emit")){
            var tags=Tags(raw,e.At,e.Size);
            int count=tags.Count(t=>t.Name=="ItPr");
            if(count>36 || count!=Field(raw,tags,"PrCn"))throw new InvalidDataException("AVFX 单发射器粒子数量不符或超过 36");
            if(tags.Count(t=>t.Name=="ItEm")!=Field(raw,tags,"EmCn"))throw new InvalidDataException("AVFX 子发射器条数不一致");
            foreach(var row in tags.Where(t=>t.Name is "ItPr" or "ItEm")){
                var sub=Tags(raw,row.At,row.Size);
                CheckIndex(Field(raw,sub,"TgtB"),row.Name=="ItPr"?particles:emits,false,"发射目标");
            }
        }
        for(int at=8;at+16<=raw.Length;at+=4){
            if(!raw.AsSpan(at,8).SequenceEqual("CyeK\u0004\0\0\0"u8))continue;
            int count=BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(at+8));
            if(count<0||count>118)throw new InvalidDataException($"AVFX 曲线含 {count} 键，超过 118 键的项目预算");
        }
        return root.Where(t=>t.Name=="Tex").Select(t=>{
            var s=Encoding.ASCII.GetString(raw,t.At,t.Size).TrimEnd('\0');
            if(!s.StartsWith("vfx/",StringComparison.Ordinal)||s.Contains("..")||s.Length>150 || s.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not '/' and not '_' and not '-' and not '.')||!s.EndsWith(".atex",StringComparison.Ordinal))
                throw new InvalidDataException("无效的 AVFX 纹理路径 "+s);
            return s;
        }).ToArray();
    }
}
