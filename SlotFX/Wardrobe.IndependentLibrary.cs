using System.IO.Compression;
using System.Security.Cryptography;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

// The private library coexists with the Penumbra folder. Imports never
// install, enable, disable or replace anything in a third-party collection.
internal static class IndependentLibrary
{
    private const int MaxEntries=16384;
    private const long MaxExpanded=2L<<30;
    internal static string DirectoryFor(string config)=>Path.Combine(config,"LocalMods");
    internal static string Import(string configRoot,string archive,CancellationToken token){
        if(!Path.IsPathFullyQualified(archive)||archive.StartsWith('\\')||archive.AsSpan(2).Contains(':')||
            !Path.GetExtension(archive).Equals(".pmp",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择本机 PMP 文件");
        using var stream=File.Open(archive,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length is <32 or >MaxExpanded)throw new InvalidDataException("PMP 大小无效");
        token.ThrowIfCancellationRequested();
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] block=new byte[81920];
        int read;
        while((read=stream.Read(block))>0){
            token.ThrowIfCancellationRequested();
            hash.AppendData(block,0,read);
        }
        string digest=Convert.ToHexStringLower(hash.GetHashAndReset());stream.Position=0;
        using var zip=new ZipArchive(stream,ZipArchiveMode.Read,true,Encoding.UTF8);
        if(zip.Entries.Count is <1 or >MaxEntries)throw new InvalidDataException("PMP 文件数量超出限制");
        string root=DirectoryFor(configRoot);
        string final=Path.Combine(root,"pmp-"+digest[..32]);
        var meta=Path.Combine(final,"meta.json");
        var items=new Dictionary<string,ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long size=0;
        foreach(var entry in zip.Entries){
            token.ThrowIfCancellationRequested();
            string path=entry.FullName.Replace('\\','/');
            bool folder=path.EndsWith('/');
            if(folder)path=path[..^1];
            if(path.Length is 0 or >700||path.IndexOfAny([':', '*','?','"','<','>','|','\0'])>=0||
                path.Split('/').Any(UnsafePart)||((entry.ExternalAttributes>>16)&0xf000)==0xa000||
                (entry.ExternalAttributes&(int)FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("PMP 内有无效路径");
            if(folder)continue;
            if(Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".dll" or ".ps1" or ".bat" or ".com" or ".lnk" or
                ".url" or ".cmd" or ".msi" or ".scr" or ".hta" or ".vbs" or ".reg" or ".wsf" or ".pif" or ".js" or ".jse")
                throw new InvalidDataException("PMP 含程序或脚本");
            if(entry.Length<0||entry.Length>512L<<20||(size+=entry.Length)>MaxExpanded||!items.TryAdd(path,entry))
                throw new InvalidDataException("PMP 内有重复文件或资源过大");
        }
        if(!items.ContainsKey("meta.json"))throw new InvalidDataException("缺少 meta.json");
        if(!Path.IsPathFullyQualified(configRoot)||configRoot.StartsWith('\\'))throw new InvalidDataException();
        Directory.CreateDirectory(root);
        if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))throw new IOException("模组目录不可用");
        if(Directory.Exists(final)){
            if(File.GetAttributes(final).HasFlag(FileAttributes.ReparsePoint)||!File.Exists(meta))throw new IOException("旧模组目录不完整");
            return final;
        }
        string temp=Path.Combine(configRoot,".install-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var outputs=new List<string>();
        var dirs=new HashSet<string>(StringComparer.OrdinalIgnoreCase){temp};
        bool moved=false;
        try{
            byte[] buffer=new byte[81920];
            foreach(var (name,entry) in items){
                token.ThrowIfCancellationRequested();
                string local=Path.GetFullPath(Path.Combine(temp,name));
                if(!local.StartsWith(temp+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException();
                string parent=Path.GetDirectoryName(local)!;
                for(string? p=parent;p!=null&&dirs.Add(p);p=Path.GetDirectoryName(p)){}
                Directory.CreateDirectory(parent);
                using var from=entry.Open();using var to=File.Open(local,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                outputs.Add(local);
                long left=entry.Length;
                while(left>0){
                    token.ThrowIfCancellationRequested();
                    int n=from.Read(buffer,0,(int)Math.Min(buffer.Length,left));
                    if(n<=0)throw new InvalidDataException("PMP 文件不完整");
                    to.Write(buffer,0,n);left-=n;
                }
                if(from.ReadByte()!=-1)throw new InvalidDataException("PMP 与声明长度不一致");
            }
            _=ModLibrary.ReadMetadata(temp,token);
            token.ThrowIfCancellationRequested();
            Directory.Move(temp,final);
            moved=true;
            return final;
        }finally{
            if(!moved){
                foreach(var file in outputs)try{File.Delete(file);}catch(IOException){}
                foreach(var dir in dirs.OrderByDescending(k=>k.Length))
                    if(dir==temp||dir.StartsWith(temp+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                        try{Directory.Delete(dir,false);}catch(IOException){}
            }
        }
    }
    private static bool UnsafePart(string part){
        if(part.Length is 0 or >255||part[^1] is '.' or ' '||part.Any(char.IsControl))return true;
        var stem=part.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"||
            stem.Length==4&&(stem.StartsWith("COM",StringComparison.Ordinal)||stem.StartsWith("LPT",StringComparison.Ordinal))&&
                (char.IsAsciiDigit(stem[3])||"¹²³".Contains(stem[3]));
    }
    internal static ModIndex Scan(string? directory,string privateRoot,CancellationToken token)=>
        Profile(directory,privateRoot,[],token);
    internal static ModIndex Profile(string? directory,string privateRoot,string[] disabled,CancellationToken token){
        ModIndex? first=null;
        bool unavailable=false;
        if(!string.IsNullOrWhiteSpace(directory)&&!string.Equals(Path.TrimEndingDirectorySeparator(directory),
            Path.TrimEndingDirectorySeparator(privateRoot),StringComparison.OrdinalIgnoreCase)){
            try{first=ModLibrary.Scan(directory,token);}
            catch(Exception e)when((e is IOException or UnauthorizedAccessException or ArgumentException)&&Directory.Exists(privateRoot)){
                // An unmounted or moved external collection must not take down
                // a private library which can be read independently.
                unavailable=true;
            }
        }
        if(!Directory.Exists(privateRoot))return first??new ModIndex(privateRoot,[],0,0);
        var local=ModLibrary.Scan(privateRoot,token);
        var hidden=disabled.ToHashSet(StringComparer.Ordinal);
        bool On(LocalMod mod)=>!hidden.Contains(mod.Id);
        return new ModIndex(first?.Root??privateRoot,local.Parts.Where(p=>On(p.Mod)).Concat(first?.Parts??[])
            .DistinctBy(p=>(p.Mod.Id,p.Key)).ToArray(),(first?.Scanned??0)+local.Scanned,(first?.Skipped??0)+local.Skipped,
            local.Footprints.Where(p=>On(p.Mod)).Concat(first?.Footprints??[]).DistinctBy(p=>p.Key).ToArray(),
            local.Skins.Where(On).Concat(first?.Skins??[]).DistinctBy(m=>m.Id).ToArray()){
            Imports=local.Packages,ExternalUnavailable=unavailable,
            Packages=local.Packages.Where(On).Concat(first?.Packages??[]).DistinctBy(m=>m.Id).ToArray(),
            Skeletons=local.Skeletons.Where(On).Concat(first?.Skeletons??[]).DistinctBy(m=>m.Id).ToArray(),
            Resources=local.Resources.Where(On).Concat(first?.Resources??[]).DistinctBy(m=>m.Id).ToArray()
        };
    }
}

internal sealed partial class DressingRoom
{
    private readonly string privateRoot;
    internal string LibraryDirectory=>config.StandaloneWardrobe?config.StandaloneFolder:config.ModDirectory;
    internal string ObservedFolder=>Index!=ModIndex.Empty&&!Index.ExternalUnavailable&&
        !string.Equals(Index.Root,privateRoot,StringComparison.OrdinalIgnoreCase)?Index.Root:"";
    private bool sourceChanged;
    internal void ImportsAdded()=>rescan=true;
    internal void SwitchSource(){
        // Queue only the user's identifiers. Drop old file handles and
        // collection permissions on the next framework tick, before playback.
        if(!clear)Apply(Selection);
        Index=ModIndex.Empty;
        sourceChanged=true;rescan=true;
    }
    private Func<string,PenFile?>? IndependentSkin(string root,LocalMod? active,bool useCollection,CancellationToken token,MaterialLink? selected){
        if(active==null)return useCollection?skinFiles.Worker(root,token):null;
        var chosen=OutfitBody.Resolve(active,selected);
        return path=>{
            token.ThrowIfCancellationRequested();
            return SkinFiles.Accept(path)?chosen.Resolve(path,path.EndsWith(".tex",StringComparison.Ordinal)?160<<20:1<<20,out _):null;
        };
    }
}
