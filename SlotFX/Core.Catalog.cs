namespace SlotFX.Core;

internal sealed record Catalog(Project[] Projects, string[] Errors)
{
    internal static readonly Catalog Empty=new([],[]);
    internal static Catalog Scan(string root,CancellationToken token=default)
    {
        var projects=new List<Project>();
        var errors=new List<string>();
        var ids=new HashSet<string>(StringComparer.Ordinal);
        long bytes=0,weight=0;
        int count=0;
        foreach(string location in new[]{"Examples","Works"}){
            var parent=Path.Combine(root,location);
            if(!Directory.Exists(parent))continue;
            try{
                _=new PackageReader(parent);
                foreach(var folder in Directory.EnumerateDirectories(parent).Take(65).Order(StringComparer.OrdinalIgnoreCase)){
                    token.ThrowIfCancellationRequested();
                    if(++count>64){errors.Add("扫描上限为 64 个一级目录");break;}
                    try{
                        if(!File.Exists(Path.Combine(folder,"effect.json")))continue;
                        var work=Project.Open(folder);
                        if(work.DirectSockets)throw new InvalidDataException("原骨骼光效需要通过 Penumbra 读取，请从制作工具导出 PMP");
                        if(work.Spec.Stand!=null)throw new InvalidDataException("站姿需要从 Penumbra 读取实际动作，请安装完整站姿 PMP");
                        if(ids.Contains(work.Spec.Id))throw new InvalidDataException("与已读入的作品标识重复 "+work.Spec.Id);
                        long geometry=work.Rig?.Geometry.Sum(g=>g.Vertices.LongLength*Vertex.Stride+g.Triangles.LongLength*4L)??0L;
                        long keys=work.Rig?.Clips.Sum(c=>c.Curves.Sum(k=>k.Times.LongLength*4L+k.Values.LongLength*16L))??0L;
                        if(bytes+work.Size>768L*1024*1024 || weight+geometry+keys>512L*1024*1024)
                            throw new InvalidDataException("作品总量超过内存预算，请减少同时安装的作品");
                        ids.Add(work.Spec.Id);projects.Add(work);
                        bytes+=work.Size;weight+=geometry+keys;
                    }catch(Exception e)when(e is not OperationCanceledException){
                        errors.Add(location+"/"+Path.GetFileName(folder)+" · "+e.GetBaseException().Message);
                    }
                }
            }catch(Exception e)when(e is not OperationCanceledException){
                errors.Add(location+" · "+e.GetBaseException().Message);
            }
        }
        return new Catalog(projects.ToArray(),errors.ToArray());
    }
}
