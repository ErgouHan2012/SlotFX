using static SlotFX.Core.PenFormat;
namespace SlotFX.Core;

// A BGRA8 lookup texture for the equipment renderer. The first 4 rows are the
// color strip and sampling settings. Vertex influences are joint/weight pairs.
// The pose texture uses one 4-channel texel per scalar of the 3x4 transforms.
// No file, path, script, or variable-length metadata is accepted in these texels.
internal static class RigAtlas
{
    internal const int Start=80, Rows=4;
    // Stored after the fixed-size standing-action and direct attachment areas.
    internal static int ScrollOffset(int first)=>2304+20*first;
    internal static ScrollMap Scroll(byte[] data,int first,int image){
        var row=data.AsSpan(Start+(Rows-1)*SkinWidth*4+ScrollOffset(first),20);
        Require(BinaryPrimitives.ReadUInt32LittleEndian(row)==1,"滚动材质记录缺失或版本无效");
        static float F(ReadOnlySpan<byte> a,int offset)=>BinaryPrimitives.ReadSingleLittleEndian(a[offset..]);
        var scroll=new ScrollMap(image,new(F(row,4),F(row,8)),new(F(row,12),F(row,16)));
        Require(scroll.Valid,"滚动材质采样参数无效");
        return scroll;
    }
    internal static int AttachmentOffset(int i)=>128+52*i;
    internal static int Read16(ReadOnlySpan<byte> data,int off)=>BinaryPrimitives.ReadUInt16LittleEndian(data[off..]);
    internal static int MipBytes(int width,int height,out int count){
        count=0;int total=0;
        for(;;){
            count++;total=checked(total+width*height*4);
            if(width==1&&height==1)return total;
            width=Math.Max(1,width/2);height=Math.Max(1,height/2);
        }
    }
    internal static (int Width,int Height) Size(byte[] a){
        Require(a.Length>=84&&BinaryPrimitives.ReadUInt32LittleEndian(a)==0x800000&&
            BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(4))==Bgra&&Read16(a,12)==1&&a[15]==0,
            "角色星点只接受单层 BGRA8");
        int w=Read16(a,8),h=Read16(a,10);
        Require(w is >0 and <=4096&&h is >0 and <=4096,"角色贴图尺寸超出范围");
        int length=MipBytes(w,h,out int count);
        Require(count<=13&&a[14]==count&&a.Length==Start+length&&a.Length<=MaxPicture,"贴图缩略层大小错误");
        for(int i=0,offset=Start;i<count;i++){
            Require(BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(28+4*i))==offset,"贴图缩略层偏移错误");
            offset+=4*Math.Max(1,w>>i)*Math.Max(1,h>>i);
        }
        return (w,h);
    }
    internal static (int Offset,int W,int H,Layer[] Layers) Rig(byte[] a,PenHeader h,bool skin,int count){
        var (w,height)=Size(a);
        Require(w==SkinWidth&&height>=16&&BitOperations.IsPow2(height),"关节纹理布局异常");
        int offset=Start+Rows*w*4;
        var table=a.AsSpan(Start+(Rows-1)*w*4,w*4);
        int logicalW=Read16(table,0),logicalH=Read16(table,2);
        Require(logicalW>0&&logicalH is >0 and <=4096&&table[4]==3&&table[5]==(skin?1:2)&&
            table[6]==(int)h.Binding.Slot&&Read16(table,8)==h.Binding.Model&&table[10]==h.Fps&&
            Read16(table,14)==h.Binding.Body&&Read16(table,12)==(h.Binding.Variant is byte v?v:256),"贴图与当前装备、帧率或版本不一致");
        long expected=skin?32L*count:16L*logicalW*logicalH;
        Require(expected<=4L*(height-Rows)*w&&(skin?logicalW==SkinWidth&&logicalH==(count+255)/256:
            logicalW<=3*(SlotFX.Core.Rig.MaxJoints+12)&&logicalW%3==0&&logicalH>=2),"关节纹理查找范围错误");
        if(!skin){Require(table[7]==0,"动作图层数不为零");return (offset,logicalW,logicalH,[]);}
        Require(table[7]<=12,"附加光效超出上限");
        var layers=new Layer[table[7]];
        for(int i=0;i<layers.Length;i++){
            var sample=table[(16+8*i)..];
            int flags=sample[0];
            Require(flags<=3,"光效挂点标志错误");
            // For an AVFX with baked motion the original point column remains available, but
            // the engine follows its own emitter curves. Older readers see an actor layer
            // and an unweighted joint, so they don't move the whole effect a second time.
            if(sample[1]==2){
                int owner=sample[6],attachment=sample[7];
                Require(h.Binding.Slot!=Slot.Standing&&h.Fps==30&&flags==2&&Read16(sample,2)==0&&Read16(sample,4)==0&&owner<i&&
                    attachment>0&&layers[owner].Follow==Follow.Actor&&layers[owner].StartFrame==0&&layers[owner].RepeatFrames==0&&
                    !layers.Take(i).Any(l=>l.AttachmentId==attachment),"原始模型挂点与光效索引不符");
                var bind=table.Slice(AttachmentOffset(i),52);
                var a0=MemoryMarshal.Cast<byte,float>(bind[4..]);
                var rest=new Matrix4x4(a0[0],a0[4],a0[8],0,a0[1],a0[5],a0[9],0,a0[2],a0[6],a0[10],0,a0[3],a0[7],a0[11],1);
                Require(Read16(bind,2)==1&&FxMath.Safe(rest)&&rest.Translation.LengthSquared()<=40000&&
                    Matrix4x4.Invert(rest,out var inv)&&FxMath.Safe(inv),"模型挂点绑定矩阵无效");
                var joint=Read16(bind,0);
                layers[i]=new Layer{Name=$"原骨骼挂点 {attachment}",Follow=Follow.Point,Target="model/joint_"+joint,
                    File=$"layer{owner:D2}.avfx",AttachmentId=attachment,SourceLayer=owner,Joint=joint,JointRest=rest};
                continue;
            }
            Require(sample[1]<=1,"不支持的挂点版本");
            bool nativeMotion=sample[1]==1&&(flags&1)==0;
            var follow=(flags&1)!=0||nativeMotion?Follow.Point:Follow.Actor;
            layers[i]=new Layer{Name=nativeMotion?$"轨迹光效 {i+1:D2}":LayerName(i,follow),Follow=follow,NativeMotion=nativeMotion,Target=follow==Follow.Actor?"n_root":"model/socket_"+i,
                File=$"layer{i:D2}.avfx",StartFrame=BinaryPrimitives.ReadInt16LittleEndian(sample[2..]),
                RepeatFrames=Read16(sample,4),RestartOnEnd=(flags&2)!=0};
        }
        return (offset,logicalW,logicalH,layers);
    }
}
