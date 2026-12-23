// SFP1. Pure .NET, shared with the player integration examples. No SDK, game, WPF or disk access.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SlotFX.Footprints;

public enum StepLayer { Print, Effect }
public sealed record StepRoot(string Path, string Id, StepLayer Layer, bool Right, int LifeMs,
                              int WidthMm=0, int LengthMm=0, int FadeMs=0);
public sealed record StepPair(StepRoot Left, StepRoot Right);
public sealed record StepWork(string Id, StepPair? Print, StepPair? Effect)
{
    public IEnumerable<StepRoot> Roots {
        get {
            if(Print is {} p) { yield return p.Left; yield return p.Right; }
            if(Effect is {} e) { yield return e.Left; yield return e.Right; }
        }
    }
}

public static class FootprintFormat
{
    public const string Placeholder = "00000000000000000000";
    public const int MinMm=20, MaxMm=1000, MinMs=100, MaxMs=6000;
    public const int MaxTexture=24*1024*1024, MaxAvfx=4*1024*1024, MaxWork=96*1024*1024;
    private const RegexOptions Options=RegexOptions.CultureInvariant|RegexOptions.NonBacktracking;
    private static readonly Regex PrintPath=new(@"\Avfx/texture/sfp1/(?<id>[0-9a-f]{20})/(?<foot>[lr])w(?<w>[0-9]{4})h(?<h>[0-9]{4})t(?<t>[0-9]{4})f(?<f>[0-9]{4})\.atex\z",Options);
    private static readonly Regex EffectPath=new(@"\Avfx/common/eff/sfp1(?<id>[0-9a-f]{20})(?<foot>[lr])(?<t>[0-9]{4})\.avfx\z",Options);
    private static int Number(Match match,string key)=>int.Parse(match.Groups[key].Value,CultureInfo.InvariantCulture);
    public static string Print(string id,bool right,int width,int length,int life,int fade)=>
        FormattableString.Invariant($"vfx/texture/sfp1/{id}/{(right?'r':'l')}w{width:D4}h{length:D4}t{life:D4}f{fade:D4}.atex");
    public static string Effect(string id,bool right,int life)=>
        FormattableString.Invariant($"vfx/common/eff/sfp1{id}{(right?'r':'l')}{life:D4}.avfx");
    public static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string Texture(ReadOnlySpan<byte> bytes)=>"vfx/texture/sfp1/"+Hash(bytes)[..24]+".atex";

    // Input is a Penumbra game path, never a physical path. Unrelated files are ignored.
    public static bool TryRoot(string path, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out StepRoot? root)
    {
        root=null;
        if(string.IsNullOrEmpty(path)||path.Length>96)return false;
        var m=PrintPath.Match(path);
        bool print=m.Success;
        if(!print)m=EffectPath.Match(path);
        if(!m.Success)return false;
        int t=Number(m,"t");
        if(t is <MinMs or >MaxMs)return false;
        int w=0,h=0,f=0;
        if(print){
            w=Number(m,"w");h=Number(m,"h");f=Number(m,"f");
            if(w is <MinMm or >MaxMm||h is <MinMm or >MaxMm||f>t)return false;
        }
        root=new StepRoot(path,m.Groups["id"].Value,print?StepLayer.Print:StepLayer.Effect,
                          m.Groups["foot"].Value=="r",t,w,h,f);
        return true;
    }

    // Use one effective file map per collection, group by work id. Fail a single work in isolation.
    public static StepWork Read(IEnumerable<StepRoot> input)
    {
        var parts=input.Take(5).ToArray();
        if(parts.Length is not (2 or 4)||parts.Any(x=>x.Id!=parts[0].Id||!TryRoot(x.Path,out var r)||r!=x))
            throw new InvalidDataException("SFP1 路径或作品分组无效");
        StepPair? Pair(StepLayer layer){
            var a=parts.Where(x=>x.Layer==layer).OrderBy(x=>x.Right).ToArray();
            if(a.Length==0)return null;
            if(a.Length!=2||a[0].Right||!a[1].Right||(a[0] with {Path=a[1].Path,Right=true})!=a[1])
                throw new InvalidDataException("SFP1 左右脚不全或参数不一致");
            return new StepPair(a[0],a[1]);
        }
        return new StepWork(parts[0].Id,Pair(StepLayer.Print),Pair(StepLayer.Effect));
    }

    // Index the two/four roots only. AVFX references use content-addressed texture names.
    public static string ComputeId(StepWork work,Func<string,byte[]> get)
    {
        var description=new StringBuilder("SFP1\n");
        foreach(var r in work.Roots.OrderBy(x=>x.Path,StringComparer.Ordinal)){
            string path=r.Path.Replace(r.Id,Placeholder,StringComparison.Ordinal);
            var raw=get(r.Path);
            if(raw.Length==0||raw.Length>(r.Layer==StepLayer.Print?MaxTexture:MaxAvfx))throw new InvalidDataException("SFP1 文件大小异常");
            description.Append(path).Append('\t').Append(Hash(raw)).Append('\n');
        }
        return Hash(Encoding.ASCII.GetBytes(description.ToString()))[..20];
    }
    public static void VerifyId(StepWork work,Func<string,byte[]> get)
    {
        if(work.Id!=ComputeId(work,get))throw new InvalidDataException("SFP1 路径和文件内容不匹配，请用 Studio 重新导出");
    }

    // Verify bounds before allocating GPU resources. Prints are straight BGRA8, full mip chains.
    public static void CheckTexture(ReadOnlySpan<byte> data,bool print)
    {
        if(data.Length<=80||data.Length>MaxTexture)throw new InvalidDataException("ATEX 大小异常");
        int w=BinaryPrimitives.ReadUInt16LittleEndian(data[8..]),h=BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
        int levels=data[14]&127;
        uint format=BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if(w is <=0 or >4096||h is <=0 or >4096||levels is <1 or >13||data[15]>1||
           BinaryPrimitives.ReadUInt16LittleEndian(data[12..])!=1||
           (BinaryPrimitives.ReadUInt32LittleEndian(data)&0x03c00000u)!=0x00800000u)
            throw new InvalidDataException("需要单层二维 ATEX");
        int full=System.Numerics.BitOperations.Log2((uint)Math.Max(w,h))+1;
        if(levels>full||print&&(format!=0x1450||w>2048||h>2048||levels!=full||data[14]!=levels))
            throw new InvalidDataException("脚印纹理尺寸、格式或缩小层数错误");
        long end=80;
        for(int i=0;i<levels;i++){
            long start=BinaryPrimitives.ReadUInt32LittleEndian(data[(28+i*4)..]);
            int blocks=((w+3)/4)*((h+3)/4);
            int bytes=format switch{
                0x1450 or 0x1451 or 0x2250 or 0x2150 => w*h*4,
                0x2460 => w*h*8, 0x2470 => w*h*16,
                0x1130 or 0x1131 => w*h,
                0x1440 or 0x1441 or 0x2140 => w*h*2,
                0x3420 or 0x6120 => blocks*8,
                0x3430 or 0x3431 or 0x6230 or 0x6330 or 0x6432 => blocks*16,
                _=>throw new InvalidDataException($"ATEX 格式不支持 0x{format:X}")
            };
            if(start<end||start+bytes>data.Length||print&&start!=end)throw new InvalidDataException("ATEX 层越界");
            end=start+bytes;w=Math.Max(1,w>>1);h=Math.Max(1,h>>1);
        }
        if(print&&end!=data.Length)throw new InvalidDataException("脚印纹理长度错误");
    }
}
