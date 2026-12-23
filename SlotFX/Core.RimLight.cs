namespace SlotFX.Core;

// Optional authored rim, stored in the final 512 bytes of the skin settings
// row, after all 64 existing scroll records. No space is added to the atlas.
// Only the first draw of a material run has a record. Missing / unrecognized
// records select ordinary shading. V1 units are fixed throughout the pipeline.
internal readonly record struct RimLight(byte R,byte G,byte B,byte Strength,byte Power,byte Pulse,byte Period)
{
    internal const int Offset=3584,Size=8,Slots=64;
    internal const byte Tag=0xB1;
    internal bool Valid=>Strength is >=1 and <=200&&Power is >=5 and <=120&&Pulse<=100&&Period is >=5 and <=200;
    internal static RimLight Read(ReadOnlySpan<byte> record){
        if(record.Length!=Size||record[0]!=Tag)return default;
        var result=new RimLight(record[1],record[2],record[3],record[4],record[5],record[6],record[7]);
        return result.Valid?result:default;
    }
    internal static RimLight FromAtlas(byte[] data,int first){
        if((uint)first>=Slots)return default;
        int offset=RigAtlas.Start+(RigAtlas.Rows-1)*PenFormat.SkinWidth*4+Offset+first*Size;
        return offset+Size<=data.Length?Read(data.AsSpan(offset,Size)):default;
    }
    // Color is supplied as sRGB. The multiplier and falloff are applied in
    // linear space. One full cycle takes Period/10 seconds of sampled time.
    internal Vector4 Parameters(double seconds){
        if(!Valid)return default;
        double length=Period*.1d;
        double phase=Pulse==0||!double.IsFinite(seconds)?0:(seconds%length)/length;
        float gain=Strength*.02f*(float)(1-Pulse*.005d*(1-Math.Cos(Math.Tau*phase)));
        static float Linear(byte c)=>c<=10?c/(255f*12.92f):MathF.Pow((c/255f+.055f)/1.055f,2.4f);
        return new(Linear(R)*gain,Linear(G)*gain,Linear(B)*gain,Power*.1f);
    }
}
