using static SlotFX.Core.PenFormat;
namespace SlotFX.Core;

// A rule belongs to one verified work. Zero is idle, and also means
// "no hold/release" in a one-shot. All times below are authored frames.
internal readonly record struct EmoteRule(ushort Emote,ushort StartLine,ushort LoopLine,
    int Start,int Hold,int Release,int ReturnFrame,int ReleaseBlend);

internal readonly record struct EmoteLocal(Vector3 Translation,Quaternion Rotation,Vector3 Scale)
{
    internal bool Valid=>Translation.LengthSquared()<=40000&&Rotation.LengthSquared() is >=.998f and <=1.002f&&
        Scale.LengthSquared()<=7500;
    internal Matrix4x4 Matrix=>Matrix4x4.CreateScale(Scale)*Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(Rotation))*
        Matrix4x4.CreateTranslation(Translation);
    internal static EmoteLocal Mix(in EmoteLocal a,in EmoteLocal b,float t)=>t<=0?a:t>=1?b:new(
        Vector3.Lerp(a.Translation,b.Translation,t),Quaternion.Slerp(a.Rotation,b.Rotation,t),Vector3.Lerp(a.Scale,b.Scale,t));
}

internal readonly record struct EmoteJoint(int Parent,EmoteLocal Rest,Matrix4x4 Inverse);

internal sealed class EmoteTrack(int end,bool loop,byte[] channels,float[] samples)
{
    internal readonly int End=end;
    internal readonly bool Loop=loop;
    internal readonly byte[] Channels=channels;
    internal readonly float[] Samples=samples;
    internal readonly int Stride=Width(channels);
    internal static int Width(byte[] masks){
        int width=0;
        foreach(byte m in masks){
            Require(m<=7,"局部动作通道无效");
            width+=((m&1)!=0?3:0)+((m&2)!=0?4:0)+((m&4)!=0?3:0);
        }
        return width;
    }
    private EmoteLocal Key(ref int cursor,byte mask,in EmoteLocal rest){
        var t=rest.Translation;var q=rest.Rotation;var s=rest.Scale;
        var a=Samples;
        if((mask&1)!=0){t=new(a[cursor],a[cursor+1],a[cursor+2]);cursor+=3;}
        if((mask&2)!=0){q=new(a[cursor],a[cursor+1],a[cursor+2],a[cursor+3]);cursor+=4;}
        if((mask&4)!=0){s=new(a[cursor],a[cursor+1],a[cursor+2]);cursor+=3;}
        return new(t,q,s);
    }
    internal void Validate(EmoteJoint[] joints,CancellationToken token){
        Require(End is >=1 and <=4095&&Channels.Length==joints.Length&&Stride>0&&
            Samples.Length==Stride*(End+1),"局部动作帧表无效");
        int cursor=0;
        for(int f=0;f<=End;f++){
            if((f&31)==0)token.ThrowIfCancellationRequested();
            for(int i=0;i<joints.Length;i++)
                Require(Key(ref cursor,Channels[i],joints[i].Rest).Valid,"局部动作位移、旋转或缩放异常");
        }
    }
    internal void Sample(EmoteJoint[] joints,double frame,Span<EmoteLocal> dst){
        double at=Math.Clamp(frame,0,End);
        int i=(int)at;
        int a=Stride*i,b=Stride*Math.Min(i+1,End);
        float t=(float)(at-i);
        for(int j=0;j<joints.Length;j++){
            var left=Key(ref a,Channels[j],joints[j].Rest);
            dst[j]=t<=1e-7f?left:EmoteLocal.Mix(left,Key(ref b,Channels[j],joints[j].Rest),t);
        }
    }
}

internal sealed class EmoteSet
{
    internal const int Fps=30,MaxTracks=16,MaxRules=15;
    internal readonly EmoteJoint[] Joints;
    internal readonly int[] Order;
    // Palette columns first, followed by unweighted parents or socket helpers.
    // Ordinary point layers consume separate world matrices after the palette.
    internal readonly int SkinCount;
    internal readonly int[] Points;
    internal readonly Matrix4x4 Local;
    internal readonly EmoteTrack[] Tracks;
    internal readonly EmoteRule[] Rules;
    internal readonly int Blend,Cancel;
    internal readonly long Bytes;

    internal EmoteSet(EmoteJoint[] joints,Matrix4x4 local,EmoteTrack[] tracks,EmoteRule[] rules,
                      int blend,int cancel,int idleFrames,CancellationToken token=default,int skinCount=0,int[]? points=null){
        Require(joints.Length is >=1 and <=Rig.MaxJoints&&tracks.Length is >=2 and <=MaxTracks&&
                rules.Length is >=1 and <=MaxRules&&blend is >=0 and <=30&&cancel is >=0 and <=30&&
                tracks[0].Loop&&tracks[0].End==idleFrames&&FxMath.Safe(local),"表情动作库参数无效");
        Joints=joints;Local=local;Tracks=tracks;Rules=rules;Blend=blend;Cancel=cancel;
        SkinCount=skinCount==0?joints.Length:skinCount;
        Points=points??[];
        Require(SkinCount>0&&SkinCount<=joints.Length&&Points.Length<=12&&Points.All(i=>i>=-1&&i<joints.Length),
                "表情动作挂点列无效");
        Order=new int[joints.Length];
        int n=0;
        for(int i=0;i<joints.Length;i++){
            var bone=joints[i];
            Require(bone.Rest.Valid&&FxMath.Safe(bone.Inverse)&&bone.Inverse is {M14:0,M24:0,M34:0,M44:1}&&
                bone.Parent>=-1&&bone.Parent<joints.Length,
                "表情动作骨架无效");
            if(bone.Parent<0)Order[n++]=i;
        }
        for(int head=0;head<n;head++)
            for(int j=0;j<joints.Length;j++)
                if(joints[j].Parent==Order[head])Order[n++]=j;
        Require(n==joints.Length,"表情动作骨架循环");
        HashSet<ushort> ids=[],lines=[];
        var used=new bool[tracks.Length];used[0]=true;
        bool Use(int index,bool loop){
            if(index<=0||index>=tracks.Length||tracks[index].Loop!=loop)return false;
            used[index]=true;
            return true;
        }
        foreach(var rule in rules){
            Require(rule.Emote!=0&&ids.Add(rule.Emote)&&rule.StartLine!=0&&lines.Add(rule.StartLine)&&
                Use(rule.Start,false)&&rule.ReturnFrame>=0&&rule.ReturnFrame<idleFrames&&rule.ReleaseBlend is >=0 and <=30&&
                (rule.Hold==0?rule.LoopLine==0&&rule.Release==0:
                    rule.LoopLine!=0&&lines.Add(rule.LoopLine)&&Use(rule.Hold,true)&&Use(rule.Release,false)&&
                    rule.Start!=rule.Release),"表情事件号、时间线或动作关联无效");
        }
        Require(used.All(x=>x),"表情库含未关联片段");
        Require(tracks.Sum(x=>1L+x.End)*joints.Length<=2_000_000,"表情动作骨骼采样总量超限");
        foreach(var track in tracks)track.Validate(joints,token);
        Bytes=tracks.Sum(x=>x.Samples.LongLength*4+x.Channels.LongLength+128)+joints.Length*128+rules.Length*40+Points.Length*4+256;
    }
}
