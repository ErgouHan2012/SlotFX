using Microsoft.Win32.SafeHandles;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.FILE;
using Win=TerraFX.Interop.Windows.Windows;

namespace SlotFX.Wardrobe;

// Only for packages unpacked by IndependentLibrary, never for a Penumbra
// collection or an archive. The caller serializes imports and deletions.
internal static class LocalPackageFiles
{
    private static string Library(string configRoot){
        if(string.IsNullOrWhiteSpace(configRoot)||!Path.IsPathFullyQualified(configRoot)||
            !char.IsAsciiLetter(configRoot[0])||configRoot[1]!=':'||configRoot.AsSpan(2).Contains(':'))
            throw new InvalidDataException("需要本机 SlotFX 配置目录。");
        string path=Path.TrimEndingDirectorySeparator(configRoot.Replace('/','\\'));
        if(path.Length<=3||path[3..].Split('\\').Any(InvalidName)||Path.GetFullPath(path)!=path||
            new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new InvalidDataException("本地作品目录路径无效。");
        return IndependentLibrary.DirectoryFor(path);
    }
    private static readonly char[] invalidChars=Path.GetInvalidFileNameChars();
    private static bool InvalidName(string value){
        if(value.Length is 0 or >255||value[^1] is ' ' or '.'||value.IndexOfAny(invalidChars)>=0||value.Any(char.IsControl))
            return true;
        // Match the importer's rejection of DOS device names even if an
        // extended Win32 path would allow creating them on disk.
        int dot=value.IndexOf('.');
        var stem=value.AsSpan(0,dot<0?value.Length:dot).TrimEnd();
        if(stem.Length is <3 or >7)return false;
        string key=stem.ToString().ToUpperInvariant();
        return key is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"||
            key.Length==4&&(key[..3] is "COM" or "LPT")&&(char.IsAsciiDigit(key[3])||"¹²³".Contains(key[3]));
    }

    internal static string EnsureDirectory(string configRoot){
        string root=Library(configRoot);
        using var pins=new Pins();
        pins.LibraryPath(root,create:true);
        return root;
    }

    internal static bool IsPackageName(string leaf)=>leaf.Length==36&&leaf.StartsWith("pmp-",StringComparison.Ordinal)&&
        leaf.AsSpan(4).IndexOfAnyExcept("0123456789abcdef")<0;

    internal static void Delete(string configRoot,LocalMod mod){
        ArgumentNullException.ThrowIfNull(mod);
        string root=Library(configRoot);
        string leaf=Path.GetFileName(mod.Folder);
        if(mod.Original!=null||!IsPackageName(leaf)||mod.Folder!=Path.Combine(root,leaf))
            throw new InvalidDataException("只能删除 SlotFX 本地导入的 PMP 解包。");

        using var pins=new Pins();
        pins.LibraryPath(root,create:false);
        var package=pins.Open(mod.Folder,directory:true,remove:true);
        // Win32 lookup ignores case on most volumes. Check the spelling that
        // is actually stored on disk, not just the caller's path.
        if(!Directory.EnumerateDirectories(root,leaf).Contains(mod.Folder,StringComparer.Ordinal))
            throw new InvalidDataException("本地作品目录已变化，请刷新后重试。");

        // Breadth first, including hidden entries. No mapped game path, swap
        // or user-supplied relative path participates in deletion.
        var folders=new List<(string Path,SafeFileHandle Handle)>{(mod.Folder,package)};
        var files=new List<SafeFileHandle>();
        var metadata=new List<(string Path,SafeFileHandle Handle)>();
        var names=new HashSet<string>(StringComparer.Ordinal);
        for(int i=0;i<folders.Count;i++){
            foreach(var entry in new DirectoryInfo(folders[i].Path).EnumerateFileSystemInfos()){
                string path=entry.FullName;
                if(InvalidName(entry.Name)||Path.GetDirectoryName(path)!=folders[i].Path||
                    path.Length-mod.Folder.Length-1>700||!names.Add(path)||names.Count>65536)
                    throw new InvalidDataException("解包目录含异常路径或文件过多，已停止删除。");
                if(entry.Name.EndsWith(".pmp",StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("解包目录里还有 PMP 文件，请先将它移出再删除。");
                // These files cannot have come through IndependentLibrary.Import.
                // Stop on a foreign script or shortcut instead of removing it.
                if(entry is FileInfo&&Path.GetExtension(entry.Name).ToLowerInvariant() is
                    ".exe" or ".dll" or ".ps1" or ".bat" or ".com" or ".lnk" or ".url" or ".cmd" or ".msi" or
                    ".scr" or ".hta" or ".vbs" or ".reg" or ".wsf" or ".pif" or ".js" or ".jse")
                    throw new InvalidDataException("解包中有无法通过 PMP 导入的文件，请先检查本地目录。");
                if(entry is DirectoryInfo){
                    folders.Add((path,pins.Open(path,directory:true,remove:true)));
                    continue;
                }
                bool read=i==0&&(entry.Name.Equals("meta.json",StringComparison.OrdinalIgnoreCase)||
                    entry.Name.Equals("default_mod.json",StringComparison.OrdinalIgnoreCase)||
                    entry.Name.StartsWith("group_",StringComparison.OrdinalIgnoreCase)&&entry.Name.EndsWith(".json",StringComparison.OrdinalIgnoreCase));
                var handle=pins.Open(path,directory:false,remove:true,readable:read);
                if(read)metadata.Add((path,handle));
                else files.Add(handle);
            }
        }
        if(!metadata.Any(m=>Path.GetFileName(m.Path).Equals("meta.json",StringComparison.OrdinalIgnoreCase))||
            !Matches(mod,ModLibrary.ReadMetadata(mod.Folder,default)))
            throw new InvalidDataException("作品信息已变化，请刷新后重新确认删除。");

        // ReadMetadata needs read sharing. Once it returns, exclude any
        // outstanding readers too, even if they originally shared delete.
        foreach(var item in metadata){
            pins.Seal(item.Path);
            files.Add(item.Handle);
        }
        Commit(files,folders,names,metadata.Count,pins);
    }

    // Legacy identifiers depend on the directory name alone. Also compare
    // the parsed metadata and options so that a stale selection fails closed.
    private static bool Matches(LocalMod a,LocalMod b){
        // ReadMetadata can fall back to the leaf for both the legacy Id and
        // the title. An empty JSON placeholder then identifies no work at all.
        if(b.Id.StartsWith("legacy:",StringComparison.Ordinal)&&b.Name==Path.GetFileName(b.Folder)&&
            b.Author.Length==0&&b.Groups.Length==0&&b.Base.Files.Count==0&&b.Base.Swaps.Count==0&&
            b.Base.Masks.Length==0&&b.Base.Policies.Length==0&&b.Base.Sockets.Length==0)return false;
        static bool Map(Dictionary<string,string> x,Dictionary<string,string> y)=>
            x.Count==y.Count&&x.All(p=>y.TryGetValue(p.Key,out var value)&&value==p.Value);
        static bool Data(ModData x,ModData y)=>Map(x.Files,y.Files)&&Map(x.Swaps,y.Swaps)&&
            x.Parts.SetEquals(y.Parts)&&x.Masks.SequenceEqual(y.Masks)&&x.Policies.SequenceEqual(y.Policies)&&x.Sockets.SequenceEqual(y.Sockets);
        static bool Group(ModGroup x,ModGroup y){
            if(x.Id!=y.Id||x.Name!=y.Name||x.Priority!=y.Priority||x.Multi!=y.Multi||x.Default!=y.Default||
                x.Imc!=y.Imc||x.Options.Length!=y.Options.Length||x.Combinations?.Length!=y.Combinations?.Length)return false;
            for(int i=0;i<x.Options.Length;i++){
                var p=x.Options[i];var q=y.Options[i];
                if(p.Id!=q.Id||p.Name!=q.Name||p.Priority!=q.Priority||p.Mask!=q.Mask||
                    p.DisablesImc!=q.DisablesImc||!Data(p.Files,q.Files))return false;
            }
            if(x.Combinations!=null)
                for(int i=0;i<x.Combinations.Length;i++)if(!Data(x.Combinations[i],y.Combinations![i]))return false;
            return true;
        }
        return a.Id==b.Id&&a.Name==b.Name&&a.Author==b.Author&&a.Folder==b.Folder&&Data(a.Base,b.Base)&&
            a.Groups.Length==b.Groups.Length&&a.Groups.Zip(b.Groups,Group).All(same=>same);
    }

    // Mark by handle. A classic Windows delete disposition can be cancelled
    // before the last handle closes. Do not unlink any file during preflight.
    private static unsafe bool Disposition(SafeFileHandle handle,bool remove){
        var info=new FILE_DISPOSITION_INFO{DeleteFile=(byte)(remove?1:0)};
        return Win.SetFileInformationByHandle((HANDLE)handle.DangerousGetHandle(),
            FILE_INFO_BY_HANDLE_CLASS.FileDispositionInfo,&info,(uint)sizeof(FILE_DISPOSITION_INFO));
    }
    private static void Commit(List<SafeFileHandle> files,List<(string Path,SafeFileHandle Handle)> folders,
        HashSet<string> names,int metadata,Pins pins){
        var guards=new List<SafeFileHandle>(folders.Count);
        int marked=0;
        try{
            for(;marked<files.Count;marked++)
                if(!Disposition(files[marked],true))throw new IOException("文件无法删除，请关闭占用程序后重试。");
            // A new file or directory must never be swept up by this operation.
            foreach(var dir in folders)
                foreach(string path in Directory.EnumerateFileSystemEntries(dir.Path))
                    if(!names.Remove(path))throw new IOException("删除时目录内容已变化，请刷新后重试。");
            if(names.Count!=0)throw new IOException("删除时目录内容已变化，请刷新后重试。");
            // A directory reader sharing delete can otherwise keep a child
            // pending until after the parent removal fails. Seal every folder
            // before releasing a single file, while rollback is still possible.
            foreach(var dir in folders)guards.Add(pins.SealDirectory(dir.Path));
            for(int i=0;i<files.Count-metadata;i++)files[i].Dispose();
            // Retain the metadata until the inner directories have gone so
            // an exceptional late failure still leaves a discoverable entry.
            for(int i=folders.Count-1;i>0;i--)RemoveEmpty(i);
            pins.CloseReaders();
            for(int i=files.Count-metadata;i<files.Count;i++)files[i].Dispose();
            RemoveEmpty(0);
        }catch{
            bool restored=true;
            for(int i=0;i<marked;i++)
                if(!files[i].IsClosed)restored&=Disposition(files[i],false);
            if(!restored)throw new IOException("无法完整撤销删除标记，请检查本地作品目录。");
            throw;
        }
        void RemoveEmpty(int index){
            var dir=folders[index].Handle;
            // Removal still requires an empty directory. Never sweep a late addition.
            if(!Disposition(dir,true))throw new IOException("无法移除目录，请检查占用或新增的文件。");
            guards[index].Dispose();
            dir.Dispose();
        }
    }

    // Pin each ancestor before descending. OPEN_REPARSE_POINT inspects
    // the entry itself. No pinned directory can be renamed under a lookup.
    private sealed class Pins:IDisposable
    {
        private readonly List<SafeFileHandle> held=[],readers=[];
        private long bytes;
        private int count;
        internal void LibraryPath(string root,bool create){
            string path=root[..3];
            foreach(string segment in root[3..].Split('\\')){
                path=Path.Combine(path,segment);
                Open(path,directory:true,remove:false,create:create);
            }
        }
        private unsafe SafeFileHandle Pin(string path,uint access,uint share,bool create=false){
            const uint flags=FILE_FLAG_BACKUP_SEMANTICS|FILE_FLAG_OPEN_REPARSE_POINT;
            HANDLE raw;
            fixed(char* p=@"\\?\"+path){
                raw=Win.CreateFileW(p,access,share,null,OPEN.OPEN_EXISTING,flags,default);
                if(raw==HANDLE.INVALID_VALUE&&create&&Win.GetLastError() is ERROR.ERROR_FILE_NOT_FOUND or ERROR.ERROR_PATH_NOT_FOUND){
                    Win.CreateDirectoryW(p,null);
                    raw=Win.CreateFileW(p,access,share,null,OPEN.OPEN_EXISTING,flags,default);
                }
            }
            if(raw==HANDLE.INVALID_VALUE)throw new IOException("本地目录或文件不存在、被占用或无权访问，请刷新后重试。");
            var handle=new SafeFileHandle((nint)raw,true);
            held.Add(handle);
            return handle;
        }
        internal SafeFileHandle SealDirectory(string path)=>Pin(path,FILE_LIST_DIRECTORY,FILE_SHARE_DELETE);
        internal unsafe SafeFileHandle Open(string path,bool directory,bool remove,bool readable=false,bool create=false){
            uint access=(uint)(FILE_READ_ATTRIBUTES|(remove?Win.DELETE:FILE_LIST_DIRECTORY));
            uint share=(uint)(directory||readable?FILE_SHARE_READ:0);
            var handle=Pin(path,access,share,create);
            var raw=(HANDLE)handle.DangerousGetHandle();
            BY_HANDLE_FILE_INFORMATION info;
            if(!Win.GetFileInformationByHandle(raw,&info))throw new IOException("无法核实本地文件。");
            var attributes=(FileAttributes)info.dwFileAttributes;
            if((attributes&FileAttributes.ReparsePoint)!=0||directory!=attributes.HasFlag(FileAttributes.Directory)||
                !directory&&info.nNumberOfLinks!=1)throw new IOException("本地作品目录中含链接或类型异常的文件。");
            if(remove&&(attributes&FileAttributes.ReadOnly)!=0)throw new IOException("作品含只读文件，请检查后重试。");
            if(!directory){
                long size=((long)info.nFileSizeHigh<<32)|info.nFileSizeLow;
                if(++count>16384||size>512L<<20||(bytes+=size)>2L<<30)
                    throw new InvalidDataException("文件数量或大小超出 PMP 导入范围。");
            }
            return handle;
        }
        internal void Seal(string path)=>readers.Add(Pin(path,FILE_READ_DATA,FILE_SHARE_DELETE));
        internal void CloseReaders(){foreach(var reader in readers)reader.Dispose();}
        public void Dispose(){
            CloseReaders();
            for(int i=held.Count-1;i>=0;i--)held[i].Dispose();
        }
    }
}
