using System.Security.Cryptography;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

// Inspect only the selected model. No texture decoding or filesystem access
// on the UI thread and no whole-library scan when switching options.
internal sealed record PieceMenu(int Preferred,int[][] Variants,ModGroup[] Main,ModGroup[] Other)
{
    internal bool SharedDefault {get;init;}
    internal IEnumerable<int> Choices(int chosen){
        yield return 0;
        foreach(var ids in Variants){
            if(ids.Contains(chosen))yield return chosen;
            else if(!SharedDefault||!ids.Contains(Preferred))yield return ids[0];
        }
    }
    private static ModGroup[] Groups(ModPart part)=>part.Mod.Groups
        .Where(g=>g.Applies(part.Key)&&(g.Multi||g.Options.Length>1)).ToArray();
    internal static PieceMenu Basic(ModPart part,int[] variants,int preferred)=>
        new(preferred,variants.Select(id=>new[]{id}).ToArray(),Groups(part),[]);

    internal static PieceMenu Inspect(ModPart part,OutfitPiece selection,int race,RaceMap? races,CancellationToken token,Func<string,byte[]?>? vanilla=null){
        token.ThrowIfCancellationRequested();
        var automatic=selection.Copy();automatic.Variant=0;
        var files=part.Resolve(automatic);
        files.ReadOriginalImc(vanilla);
        int[] ids=files.Variants();
        var menu=Basic(part,ids,files.Material);
        if(part.Key.Effect||part.LightOnly||ids.Length<2&&menu.Main.Length<2)return menu;
        try{
            string model=files.PickModel(race,races);
            var inputs=new HashSet<string>(StringComparer.Ordinal);
            files.Inputs=inputs;
            var labels=Labels(files.FileFor(model,64<<20),out var header);
            files.FollowOptions(model,header,token);
            menu=menu with{Preferred=files.Material};
            if(labels.Length==0||labels.Length>64)return menu;
            var reader=new Fingerprint(files,model,labels,token);
            var sets=new Dictionary<string,List<int>>(StringComparer.Ordinal);
            bool comparable=(long)ids.Length*labels.Length<=512;
            foreach(int id in comparable?ids:[files.Material]){
                token.ThrowIfCancellationRequested();
                var stamp=reader.Set(id,out bool supplied);
                if(!supplied&&id!=selection.Variant)continue;
                if(!sets.TryGetValue(stamp,out var numbers))sets.Add(stamp,numbers=[]);
                numbers.Add(id);
            }
            if(!ids.Contains(files.Material)&&comparable)reader.Set(files.Material,out _);
            if(comparable&&sets.Count!=0)menu=menu with{Variants=sets.Values.Select(s=>s.ToArray()).ToArray(),
                SharedDefault=files.MaskFor(files.Material)==files.Mask};
            // Groups that touch the chosen model's resources come first.
            // Keep indirect options accessible, including publisher-specific
            // combinations, dependencies on other model groups and swaps.
            int Rank(ModGroup group){
                if(group.Imc!=null)return 0;
                int best=3;
                foreach(var data in group.Combinations??group.Options.Select(o=>o.Files)){
                    if(data.Masks.Any(v=>v.Applies(part.Key)))return 0;
                    if(data.Contains(part.Key))best=2;
                    foreach(var p in data.Files.Keys.Concat(data.Swaps.Keys)){
                        if(!inputs.Contains(p)||p.EndsWith(".mdl",StringComparison.Ordinal))continue;
                        return group.Multi?1:0;
                    }
                }
                return best;
            }
            var ranked=menu.Main.Select(g=>(Group:g,Rank:Rank(g))).OrderBy(t=>t.Rank).ToArray();
            if(ranked.Length==0||ranked[0].Rank==3)return menu;
            return menu with{Main=ranked.Where(t=>t.Rank<3).Select(t=>t.Group).ToArray(),
                Other=ranked.Where(t=>t.Rank==3).Select(t=>t.Group).ToArray()};
        }catch(OperationCanceledException){throw;}
        catch(Exception e)when(e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OverflowException){
            // Incomplete mods and unsupported layouts keep their raw choices.
            // The ordinary loader reports the error if the user tries to wear one.
            return menu;
        }
    }

    private static string[] Labels(PenFile model,out byte[] bytes){
        using var s=File.Open(model.Path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        bytes=new byte[(int)Math.Min(model.Length,1<<20)];
        s.ReadExactly(bytes);
        if(!model.Current())throw new IOException("模型发生变化");
        var d=new PackedData(bytes);d.Bounds(0,68);
        int table=68+136*d.U16(12);
        d.Bounds(table,8);
        int length=d.Size(table+4);
        d.Bounds(table+8,length);
        var data=bytes.AsSpan(table+8,length);
        var labels=new HashSet<string>(StringComparer.Ordinal);
        while(!data.IsEmpty){
            int end=data.IndexOf((byte)0);
            if(end<0)break;
            if(end is >5 and <=256){
                var name=ModLibrary.Game(Encoding.UTF8.GetString(data[..end])).TrimStart('/');
                if(name.EndsWith(".mtrl",StringComparison.Ordinal))labels.Add(name);
            }
            data=data[(end+1)..];
        }
        return labels.ToArray();
    }

    // Equality includes every referenced texture, the material bytes
    // (shader keys, palette, flags, constants, sampler order) and IMC mask.
    // Only normalize a texture name after resolving it. Large images are
    // compared by file identity to bound the cost of opening the menu.
    private sealed class Fingerprint(LocalFiles files,string model,string[] labels,CancellationToken token)
    {
        private long budget=12<<20;
        private readonly Dictionary<PenFile,string> known=[];
        private string Texture(string path){
            if(files.Resolve(path,160<<20,out var original) is not {} file)return "game/"+original;
            if(known.TryGetValue(file,out string? result))return result;
            if(file.Length>256<<10||file.Length>budget)return "file/"+file.Path;
            budget-=file.Length;
            return known[file]=Convert.ToHexString(SHA256.HashData(file.Read()));
        }
        private string Material(string path){
            if(files.Resolve(path,1<<20,out var original) is not {} material)return "game/"+original;
            if(known.TryGetValue(material,out string? result))return result;
            if(material.Length>budget)throw new InvalidDataException("材质信息过大");
            budget-=material.Length;
            var raw=material.Read();
            var d=new PackedData(raw);d.Bounds(0,16);
            int textures=d.Byte(12),start=16+(textures+d.Byte(13)+d.Byte(14))*4,length=d.U16(8);
            d.Bounds(start,length);
            var stamp=new StringBuilder();
            var refs=new List<(int Offset,int Length)>();
            for(int i=0;i<textures;i++){
                token.ThrowIfCancellationRequested();
                int offset=d.U16(16+4*i);
                var name=ModLibrary.Game(d.Text(start,length,offset));
                if(!name.EndsWith(".tex",StringComparison.Ordinal))continue;
                stamp.Append(Texture(name)).Append('|');
                refs.Add((start+offset,raw.AsSpan(start+offset,length-offset).IndexOf((byte)0)));
            }
            foreach(var field in refs)Array.Clear(raw,field.Offset,field.Length);
            return known[material]=stamp.Append(Convert.ToHexString(SHA256.HashData(raw))).ToString();
        }
        internal string Set(int id,out bool supplied){
            supplied=false;
            var stamp=new StringBuilder().Append(files.MaskFor(id));
            string version=$"/material/v{id:D4}/";
            foreach(var label in labels){
                token.ThrowIfCancellationRequested();
                string? actual=files.MaterialPath(model,label,id,out string expected);
                supplied|=actual?.Contains(version,StringComparison.Ordinal)==true;
                files.Inputs!.Add(expected);
                stamp.Append('|').Append(Material(actual??expected));
            }
            return stamp.ToString();
        }
    }
}
