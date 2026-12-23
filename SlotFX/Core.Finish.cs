namespace SlotFX.Core;

// A built-in surface layer, independent of the optional B1/B2 accent.
// Position is relative to the settings row. Standing rigs use this area for
// loop identities and must not interpret or write the table.
internal enum FinishMode : byte { Gloss=1, Brushed, Silk, Lacquer, Film, Toon, Stars, Jade }
internal enum SurfaceDetail : byte { Smooth, Emboss, Brushed, Weave, Hammered }
internal enum FinishMask : byte { All, Luma, Red, Green, Blue, Alpha, VertexR, VertexG, VertexB, VertexA, Cool, Warm, Saturation }

[StructLayout(LayoutKind.Sequential,Pack=4)]
internal struct FinishUniforms
{
    internal Vector4 Color, Optics, Pattern, Mask;
}

internal readonly record struct Finish(FinishMode Mode,byte Strength,byte R,byte G,byte B,byte Roughness,
    byte Character,byte Direction,byte Coat,SurfaceDetail Detail,byte Relief,byte Scale,FinishMask Mask,
    bool Invert,byte Threshold,byte Softness,byte Period,byte Fill)
{
    internal const int Offset=1024,Size=20,Slots=64;
    internal const byte Tag=0xD6,Version=1,Tail=0x4D;
    internal bool Valid=>(byte)Mode is >=1 and <=8&&Strength is >=1 and <=200&&Roughness is >=4 and <=100&&
        Character<=100&&Direction<180&&Coat<=100&&(byte)Detail<=4&&Relief<=100&&Scale is >=1 and <=200&&
        (byte)Mask<=12&&(!Invert||Mask!=FinishMask.All)&&Threshold<=100&&Softness is >=1 and <=100&&
        Period is >=5 and <=200&&Fill<=100;
    internal bool RequiresUv=>Mode==FinishMode.Stars||Detail!=SurfaceDetail.Smooth&&Relief>0;
    internal static Finish Read(ReadOnlySpan<byte> r){
        if(r.Length!=Size||r[0]!=Tag||r[1]!=Version||r[19]!=Tail)return default;
        var value=new Finish((FinishMode)r[2],r[3],r[4],r[5],r[6],r[7],r[8],r[9],r[10],
            (SurfaceDetail)r[11],r[12],r[13],(FinishMask)(r[14]&127),(r[14]&128)!=0,r[15],r[16],r[17],r[18]);
        return value.Valid?value:default;
    }
    internal static Finish FromAtlas(byte[] data,int first){
        if((uint)first>=Slots)return default;
        int offset=RigAtlas.Start+(RigAtlas.Rows-1)*PenFormat.SkinWidth*4+Offset+first*Size;
        return offset+Size<=data.Length?Read(data.AsSpan(offset,Size)):default;
    }
    internal FinishUniforms Parameters(double seconds){
        if(!Valid)return default;
        double cycle=Period/10d;
        double phase=Mode==FinishMode.Stars&&double.IsFinite(seconds)?seconds%cycle/cycle:0;
        static float Linear(byte c)=>c<=10?c/(255f*12.92f):MathF.Pow((c/255f+.055f)/1.055f,2.4f);
        return new FinishUniforms{
            Color=new(Linear(R),Linear(G),Linear(B),Strength*.01f),
            Optics=new(Roughness*.01f,Character*.01f,Coat*.01f,Fill*.01f),
            Pattern=new((byte)Detail,Relief*.01f,Scale,Direction*(MathF.PI/90f)),
            Mask=new((int)Mask*(Invert?-1:1),Threshold*.01f,Softness*.01f,(float)(phase<0?phase+1:phase))};
    }
    internal void Write(Span<byte> r){
        if(r.Length!=Size||this!=default&&!Valid)throw new InvalidDataException("表面材质记录无效");
        if(this==default){r.Clear();return;}
        r[0]=Tag;r[1]=Version;r[2]=(byte)Mode;r[3]=Strength;
        r[4]=R;r[5]=G;r[6]=B;r[7]=Roughness;
        r[8]=Character;r[9]=Direction;r[10]=Coat;
        r[11]=(byte)Detail;r[12]=Relief;r[13]=Scale;r[14]=(byte)((int)Mask|(Invert?128:0));
        r[15]=Threshold;r[16]=Softness;r[17]=Period;r[18]=Fill;r[19]=Tail;
    }
}
