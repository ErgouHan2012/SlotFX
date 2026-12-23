using SlotFX.Core;
using SlotFX.Game;
using SlotFX.Wardrobe;

namespace SlotFX.Footprints;

// Metadata only. A normal Studio export has one work per mod. Keep its selection
// across re-exports even though all the content-addressed paths have changed.
internal sealed record FootSource(LocalMod Mod,string Id,bool Multiple)
{
    // A new export changes both the package ID and its mapped game paths.
    // Keep the library identity, but retire the old work as one unit.
    private string? Version {get;init;}
    private static string Stamp(string folder,CancellationToken token=default){
        var sb=new StringBuilder();
        void Append(string file){
            token.ThrowIfCancellationRequested();
            var info=new FileInfo(file);
            if(info.Exists)sb.Append(info.Name.Length).Append(':').Append(info.Name).Append('/')
                .Append(info.Length).Append('/').Append(info.LastWriteTimeUtc.Ticks).Append(';');
        }
        Append(Path.Combine(folder,"meta.json"));
        Append(Path.Combine(folder,"default_mod.json"));
        foreach(var group in Directory.EnumerateFiles(folder,"group_*.json").Take(258).Order(StringComparer.OrdinalIgnoreCase))Append(group);
        return sb.ToString();
    }
    internal enum Change { None, Files, Metadata }
    internal Change Check(FootAssets? current)=>CheckInputs(current?.Inputs,default);
    internal Change CheckInputs(Dictionary<string,PenFile>? inputs,CancellationToken token){
        try{
            token.ThrowIfCancellationRequested();
            if(Version!=null&&Version!=Stamp(Mod.Folder,token))return Change.Metadata;
            if(inputs!=null)foreach(var file in inputs.Values){
                token.ThrowIfCancellationRequested();
                if(!file.Current())return Change.Files;
            }
            return Change.None;
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException){
            return Change.Metadata;
        }
    }
    internal string Key=>Multiple?Mod.Id+"|"+Id:Mod.Id;
    internal string Name=>Mod.Name.Replace(" · SlotFX 特效脚印","",StringComparison.Ordinal)+(Multiple?" · "+Id[..6]:"");
    internal static IEnumerable<FootSource> Index(LocalMod mod){
        var all=mod.Groups.SelectMany(g=>g.Options.Select(o=>o.Files).Concat(g.Combinations??[])).Prepend(mod.Base);
        var ids=new HashSet<string>(StringComparer.Ordinal);
        foreach(var data in all)foreach(var path in data.Files.Keys.Concat(data.Swaps.Keys)){
            if(!path.Contains("sfp1",StringComparison.Ordinal)||!FootprintFormat.TryRoot(path,out var root))continue;
            ids.Add(root.Id);
            if(ids.Count>128)yield break;
        }
        if(ids.Count==0)yield break;
        var stamp=Directory.Exists(mod.Folder)?Stamp(mod.Folder):null;
        foreach(string id in ids.Order(StringComparer.Ordinal))yield return new(mod,id,ids.Count>1){Version=stamp};
    }
    internal Dictionary<string,PenFile> Snapshot(Dictionary<string,List<string>>? settings,CancellationToken token){
        // This resolver intentionally has no PartKey (no fake shoe or other IMC).
        Dictionary<string,string> paths=new(StringComparer.Ordinal);
        void Add(ModData data){
            foreach(var (game,_) in data.Swaps)if(game.Contains("sfp1",StringComparison.Ordinal))paths.Remove(game);
            foreach(var (game,value) in data.Files)
                if(game.StartsWith("vfx/common/eff/sfp1",StringComparison.Ordinal)||game.StartsWith("vfx/texture/sfp1/",StringComparison.Ordinal))
                    paths[game]=value;
        }
        Add(Mod.Base);
        foreach(var group in Mod.Groups.OrderBy(g=>g.Priority)){
            if(group.Imc!=null)continue;
            var selected=settings!=null&&settings.TryGetValue(group.Name,out var names)
                ?group.Options.Where(o=>names.Contains(o.Name)).ToArray():group.Selected(null).ToArray();
            if(group.Combinations is {} combo){
                int bits=0;
                foreach(var o in selected)bits|=1<<Array.IndexOf(group.Options,o);
                if((uint)bits<(uint)combo.Length)Add(combo[bits]);
            }else foreach(var o in group.MergeOrder(selected))Add(o.Files);
        }
        var map=new Dictionary<string,PenFile>(StringComparer.Ordinal);
        var referenced=new HashSet<string>(StringComparer.Ordinal);
        foreach(var (game,source) in paths){
            token.ThrowIfCancellationRequested();
            if(!FootprintFormat.TryRoot(game,out var entry)||entry.Id!=Id)continue;
            if(map.Count>=4)throw new InvalidDataException("脚印入口过多");
            var file=PenFile.From(LocalFiles.ResolveChild(Mod.Folder,source),entry.Layer==StepLayer.Effect?
                FootprintFormat.MaxAvfx:FootprintFormat.MaxTexture)??throw new InvalidDataException("脚印资源缺失或大小异常");
            map.Add(game,file);
            if(entry.Layer==StepLayer.Effect)foreach(string path in Avfx.CheckFoot(file.Read())){
                if(!FootAssets.IsTexture(path))continue;
                if(referenced.Add(path)&&referenced.Count>254)throw new InvalidDataException("脚印贴图过多");
            }
        }
        foreach(string name in referenced){
            token.ThrowIfCancellationRequested();
            if(!paths.TryGetValue(name,out var source))throw new InvalidDataException("脚印光效贴图未收齐");
            map.Add(name,PenFile.From(LocalFiles.ResolveChild(Mod.Folder,source),FootprintFormat.MaxTexture)
                ??throw new InvalidDataException("脚印光效贴图缺失或大小异常"));
        }
        return map;
    }
}

internal sealed record PrintMesh(Rig Rig,Pose Pose)
{
    internal static PrintMesh Decode(StepRoot stamp,byte[] bytes){
        FootprintFormat.CheckTexture(bytes,true);
        int width=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8));
        int height=BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(10));
        // Filter straight-alpha artwork as premultiplied samples. Never mutate
        // the verified bytes or recompute the artist's mirrored right foot.
        var chain=bytes.AsSpan(80).ToArray();
        for(int i=0;i<chain.Length;i+=4){
            int a=chain[i+3];
            if(a==255)continue;
            for(int c=0;c<3;c++)chain[i+c]=(byte)((chain[i+c]*a+127)/255);
        }
        var image=new RawPixels(width,height,chain.AsMemory(0,checked(width*height*4)),chain);
        Vertex V(float u,float v)=>new(){Position=new((u-.5f)*(stamp.WidthMm*.001f),(.5f-v)*(stamp.LengthMm*.001f),0),
            Normal=Vector3.UnitZ,UV=new(u,v),Color=Vector4.One};
        var material=Surface.Plain with{Image=0,Alpha=AlphaMode.Blend,DoubleSided=true,Unlit=true,FloorDecal=true};
        var quad=new Geometry([V(0,0),V(1,0),V(1,1),V(0,1)],[0,2,1,0,3,2],material,0,false);
        var rig=new Rig([new Node("print",-1,Vector3.One,Quaternion.Identity,Vector3.Zero,null)],[0],[],[quad],
            [new DrawPart(0,-1,0)],[],[]){Pixels=[image]};
        var pose=new Pose(rig);pose.Evaluate(null,0);
        return new(rig,pose);
    }
    internal MeshFrame Frame(FootPlacement p,float alpha){
        var x=p.Right;var y=p.Forward;var z=p.Normal;var r=p.Center;
        var world=new Matrix4x4(x.X,x.Y,x.Z,0,y.X,y.Y,y.Z,0,z.X,z.Y,z.Z,0,r.X,r.Y,r.Z,1);
        return new(Rig,Pose,world,Opacity:alpha);
    }
}

internal sealed class FootAssets
{
    internal readonly StepWork Work;
    internal readonly PrintMesh[] Prints;
    internal readonly Dictionary<string,PenFile> Mounts;
    internal readonly Dictionary<string,PenFile> Inputs;
    internal readonly string[] Original;
    internal readonly long Bytes;
    internal StepVfx? LocalVfx {get;private init;}
    internal Rig[] Rigs {get;private init;}=[];
    private FootAssets(StepWork work,PrintMesh[] prints,Dictionary<string,PenFile> mounts,
        Dictionary<string,PenFile> inputs,string[] original,long bytes){
        Work=work;Prints=prints;Mounts=mounts;Inputs=inputs;Original=original;Bytes=bytes;
    }
    internal static bool IsTexture(string path){
        const string prefix="vfx/texture/sfp1/";
        return path.Length==prefix.Length+24+5&&path.StartsWith(prefix,StringComparison.Ordinal)&&
            path.EndsWith(".atex",StringComparison.Ordinal)&&path.AsSpan(prefix.Length,24).IndexOfAnyExcept("0123456789abcdef")<0;
    }
    internal static FootAssets Load(string id,IReadOnlyDictionary<string,PenFile> paths,Func<string,bool> original,CancellationToken token,
        Func<string,byte[]?>? vanilla=null){
        var roots=new List<StepRoot>();
        foreach(var path in paths.Keys)if(FootprintFormat.TryRoot(path,out var r)&&r.Id==id)roots.Add(r);
        var work=FootprintFormat.Read(roots);
        Dictionary<string,PenFile> mounts=new(StringComparer.Ordinal),inputs=new(StringComparer.Ordinal);
        Dictionary<string,byte[]> raw=new(StringComparer.Ordinal);
        HashSet<string> stock=new(StringComparer.Ordinal);
        long total=0;
        byte[] Get(string path,int limit){
            token.ThrowIfCancellationRequested();
            if(!paths.TryGetValue(path,out var file)||file.Length<=0||file.Length>limit||
                (total+=file.Length)>FootprintFormat.MaxWork)throw new InvalidDataException("脚印资源未收齐或超出预算");
            inputs.Add(path,file);
            return file.Read();
        }
        foreach(var root in work.Roots)
            raw[root.Path]=Get(root.Path,root.Layer==StepLayer.Print?FootprintFormat.MaxTexture:FootprintFormat.MaxAvfx);
        FootprintFormat.VerifyId(work,path=>raw[path]);
        List<PrintMesh> geometry=[];
        int textureCount=0;
        foreach(var root in work.Roots){
            token.ThrowIfCancellationRequested();
            var data=raw[root.Path];
            if(root.Layer==StepLayer.Print){
                geometry.Add(PrintMesh.Decode(root,data));continue;
            }
            mounts.Add(root.Path,inputs[root.Path]);
            foreach(string path in Avfx.CheckFoot(data).Distinct(StringComparer.Ordinal)){
                token.ThrowIfCancellationRequested();
                if(path.Contains("//",StringComparison.Ordinal)||path!=path.ToLowerInvariant())throw new InvalidDataException("脚印光效路径不合法");
                if(!path.StartsWith("vfx/texture/sfp1/",StringComparison.Ordinal)){
                    if(!original(path))throw new InvalidDataException("脚印引用了未知的游戏贴图");
                    stock.Add(path);continue;
                }
                if(mounts.ContainsKey(path))continue;
                if(!IsTexture(path)||++textureCount>254)throw new InvalidDataException("脚印贴图路径或数量错误");
                var bytes=Get(path,FootprintFormat.MaxTexture);
                FootprintFormat.CheckTexture(bytes,false);
                if(FootprintFormat.Texture(bytes)!=path)throw new InvalidDataException("脚印贴图内容与路径不匹配");
                raw.Add(path,bytes);
                mounts.Add(path,inputs[path]);
            }
        }
        var local=vanilla==null?null:StepVfx.TryBuild(work,raw,vanilla,token);
        return new(work,geometry.ToArray(),mounts,inputs,stock.ToArray(),total){
            LocalVfx=local,Rigs=[..geometry.Select(p=>p.Rig),..local?.Rigs??[]]
        };
    }
}
