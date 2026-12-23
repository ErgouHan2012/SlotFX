using static SlotFX.Core.PenFormat;
using static System.Buffers.Binary.BinaryPrimitives;
namespace SlotFX.Core;

// The only extension marker is in pose0's settings row, never in the
// material / attachment table of the weight texture. Both ATEX files remain
// mandatory on the primary-only path. No optional, caller-supplied offsets.
internal static class EmoteAtlas
{
    internal const uint Tag=0x31544D45; // EMT1
    internal const int Table=RigAtlas.Start+(RigAtlas.Rows-1)*SkinWidth*4;
    internal const int TrackAt=80,RuleAt=144,PointAt=384,JointSize=112;
    internal static int EndOfBase(byte[] atlas,bool skin)=>
        RigAtlas.Start+RigAtlas.Rows*SkinWidth*4+BaseBytes(atlas,skin);
    internal static int BaseBytes(byte[] atlas,bool skin){
        var row=atlas.AsSpan(Table);
        return checked(RigAtlas.Read16(row,0)*RigAtlas.Read16(row,2)*(skin?8:16));
    }
    // EMT1 samples always start immediately after the base data. FMP1 pixels
    // may start only on the first full row following all action samples.
    internal static int PayloadBytes(bool skin,EmoteSet? set){
        if(set==null)return 0;
        if(!skin)return checked(set.Joints.Length*JointSize+4*set.Tracks[0].Samples.Length);
        int bytes=0;
        for(int i=1;i<set.Tracks.Length;i++)bytes=checked(bytes+4*set.Tracks[i].Samples.Length);
        return bytes;
    }
    internal static int FirstFreeRow(int active,bool skin,EmoteSet? set){
        const int pitch=SkinWidth*4;
        return RigAtlas.Rows+checked(active+PayloadBytes(skin,set)+pitch-1)/pitch;
    }
    private static ReadOnlySpan<byte> Tail(byte[] atlas,bool skin){
        int at=EndOfBase(atlas,skin);
        int end=RigAtlas.Start+SkinWidth*RigAtlas.Read16(atlas,10)*4;
        Require(at<=end&&end<=atlas.Length,"表情动作主层越界");
        return atlas.AsSpan(at,end-at);
    }
    private static Matrix4x4 Matrix(ReadOnlySpan<byte> data){
        var a=MemoryMarshal.Cast<byte,float>(data[..48]);
        return new(a[0],a[4],a[8],0,a[1],a[5],a[9],0,a[2],a[6],a[10],0,a[3],a[7],a[11],1);
    }
    internal static EmoteSet? Read(byte[] weights,byte[] primary,int bones,int period,CancellationToken token,int pointCount=0){
        var table=primary.AsSpan(Table,SkinWidth*4);
        if(ReadUInt32LittleEndian(table[16..])!=Tag)return null;
        int count=table[20],events=table[21];
        int nodes=RigAtlas.Read16(table,28);
        if(nodes==0)nodes=bones;
        Require(count is >=2 and <=EmoteSet.MaxTracks&&events is >=1 and <=EmoteSet.MaxRules&&
            RigAtlas.Read16(table,24)==bones&&table[26]==EmoteSet.Fps&&table[27]==pointCount&&
            pointCount is >=0 and <=12&&nodes>=bones&&nodes<=Rig.MaxJoints&&RigAtlas.Read16(table,30)==0,
            "表情动作表头无效");
        var points=new int[pointCount];
        for(int i=0;i<points.Length;i++){
            points[i]=ReadInt16LittleEndian(table[(PointAt+i*2)..]);
            Require(points[i]>=-1&&points[i]<nodes,"表情动作挂点越界");
        }
        var main=Tail(primary,false);
        var extra=Tail(weights,true);
        var binding=Matrix(table[32..]);
        var rules=new EmoteRule[events];
        for(int i=0;i<events;i++){
            var r=table.Slice(RuleAt+16*i,16);
            Require(ReadUInt32LittleEndian(r[12..])==0,"表情事件保留字段异常");
            rules[i]=new(ReadUInt16LittleEndian(r),ReadUInt16LittleEndian(r[2..]),ReadUInt16LittleEndian(r[4..]),
                         r[6],r[7],r[8],RigAtlas.Read16(r,10),r[9]);
        }
        Require(main.Length>=JointSize*nodes,"表情关节数据不完整");
        var joints=new EmoteJoint[nodes];
        for(int i=0;i<nodes;i++){
            var p=main.Slice(i*JointSize,JointSize);
            var t=MemoryMarshal.Read<Vector3>(p[4..]);
            var q=MemoryMarshal.Read<Quaternion>(p[16..]);
            var s=MemoryMarshal.Read<Vector3>(p[32..]);
            joints[i]=new(ReadInt16LittleEndian(p),new(t,q,s),Matrix(p[44..]));
        }
        var tracks=new EmoteTrack[count];
        for(int k=0;k<count;k++){
            token.ThrowIfCancellationRequested();
            var r=table.Slice(TrackAt+4*k,4);
            int end=RigAtlas.Read16(r,0);
            Require(end is >=1 and <=4095&&r[2]<=1&&r[3]==0,"表情动作帧数或循环标志无效");
            var masks=new byte[nodes];
            for(int i=0;i<nodes;i++)masks[i]=main[i*JointSize+92+k];
            int bytes=checked(4*(end+1)*EmoteTrack.Width(masks));
            var src=k==0?main[(nodes*JointSize)..]:extra;
            Require(bytes>0&&bytes<=src.Length,"表情动作采样越界");
            tracks[k]=new(end,r[2]!=0,masks,MemoryMarshal.Cast<byte,float>(src[..bytes]).ToArray());
            if(k!=0)extra=extra[bytes..];
        }
        return new(joints,binding,tracks,rules,table[22],table[23],period,token,bones,points);
    }
}
