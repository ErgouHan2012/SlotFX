using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class LocalFiles
{
    // Some mirrored weapons ship a real off-hand MDL plus a placeholder
    // MTRL. Verify the complete swatch AND each UV triangle before using
    // the partner's material. Never alter the model, IMC, grip or socket.
    internal byte[]? PairedSwatch(string name,byte[] data,Func<string,byte[]?> vanilla,CancellationToken token){
        if(Key.Slot!=Slot.OffHand||Original is not {} item||item.Key!=Key||item.ItemId==0||item.Variant!=ImcRow||
           ImcModel(Key)==Key.Model||paths.Count!=0||swaps.Count!=0||PreferredMaterials!=null||Repair!=null||
           Material is <1 or >255||name!=$"mt_w{Key.Model:D4}b{Key.Body:D4}_a.mtrl")return null;
        token.ThrowIfCancellationRequested();
        string Code(ushort model)=>$"w{model:D4}b{Key.Body:D4}";
        string Root(ushort model)=>$"chara/weapon/w{model:D4}/obj/body/b{Key.Body:D4}";
        bool Swatch(byte[] raw,ushort model,bool placeholder){
            int channels=0;
            var d=new PackedData(raw);d.Bounds(0,16);
            if(d.U16(6) is not (2048 or 2176)||placeholder&&d.U16(6)!=2048||d.Byte(12) is <1 or >4)return false;
            int start=16+4*(d.Byte(12)+d.Byte(13)+d.Byte(14)),size=d.U16(8),colors=start+size+d.Byte(15);
            d.Bounds(start,size);d.Bounds(colors,d.U16(6));
            bool flat=true;
            for(int i=1;i<32&&flat;i++)flat=raw.AsSpan(colors,64).SequenceEqual(raw.AsSpan(colors+64*i,64));
            if(flat!=placeholder||d.Text(start,size,d.U16(10)) is not ("character.shpk" or "characterlegacy.shpk"))return false;
            string prefix=$"{Root(model)}/texture/v{Material:D2}_{Code(model)}_";
            for(int i=0;i<d.Byte(12);i++){
                string path=d.Text(start,size,d.U16(16+4*i));
                if(path=="dummy.tex"&&placeholder)continue;
                if(!path.StartsWith(prefix,StringComparison.Ordinal))return false;
                int channel=path[prefix.Length..] switch{"n.tex" or "norm.tex"=>1,"m.tex" or "mask.tex"=>2,"id.tex"=>4,_=>0};
                if(channel==0||(channels&channel)!=0||item.Exists(path)==placeholder||
                   placeholder&&item.Exists(path.Insert(path.LastIndexOf('/')+1,"--")))return false;
                channels|=channel;
            }
            return channels==7||placeholder&&channels==4;
        }
        (ulong,ulong,ulong)[] Layout(ushort model){
            var path=$"{Root(model)}/model/{Code(model)}.mdl";
            if(vanilla(path) is not {Length:>0 and <=2097152} raw)throw new InvalidDataException();
            var expected=$"/mt_{Code(model)}_a.mtrl";
            var rig=EquipmentModel.Read(raw,Mask,label=>label==expected?Surface.Plain:throw new InvalidDataException(),[],token);
            if(rig.TriangleCount is <1 or >16384)throw new InvalidDataException();
            var triangles=new (ulong,ulong,ulong)[rig.TriangleCount];
            int at=0;
            foreach(var geo in rig.Geometry){
                ulong Point(int i){
                    var uv=geo.Vertices[geo.Triangles[i]].UV;
                    return ((ulong)BitConverter.SingleToUInt32Bits(uv.X)<<32)|BitConverter.SingleToUInt32Bits(uv.Y);
                }
                for(int i=0;i<geo.Triangles.Length;i+=3){
                    ulong a=Point(i),b=Point(i+1),c=Point(i+2);
                    if(a>b)(a,b)=(b,a);
                    if(b>c)(b,c)=(c,b);
                    if(a>b)(a,b)=(b,a);
                    triangles[at++]=(a,b,c);
                }
            }
            if(!triangles.Any(t=>t.Item1!=t.Item2&&t.Item2!=t.Item3))throw new InvalidDataException();
            Array.Sort(triangles);
            return triangles;
        }
        try{
            if(!Swatch(data,Key.Model,true))return null;
            ushort primary=ImcModel(Key);
            string path=$"{Root(primary)}/material/v{Material:D4}/mt_{Code(primary)}_a.mtrl";
            if(vanilla(path) is not {Length:>0 and <=1048576} other||!Swatch(other,primary,false)||
               !Layout(Key.Model).AsSpan().SequenceEqual(Layout(primary)))return null;
            Inputs?.Add(path);
            return other;
        }catch(Exception e)when(e is InvalidDataException or IOException or ArgumentException or OverflowException or InvalidOperationException){
            return null;
        }
    }
}
