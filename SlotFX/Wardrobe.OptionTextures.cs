using SlotFX.Game;

namespace SlotFX.Wardrobe;

internal sealed partial class LocalFiles
{
    // A single model may replace several different in-game items. Its
    // selectable texture can be referenced only by one of their material sets.
    // Substituting the first IMC row unconditionally makes such a picker inert.
    internal ModGroup[] Controls {private get;init;}=[];
    private Dictionary<string,(ModGroup Group,string Before,string After)>? replaced;
    private Dictionary<ModGroup,(string Key,string File)>? resets;
    internal void RememberChoice(ModGroup group,ModData data,ModData baseline){
        if(variant!=0||LightOnly||Key.Effect||Original!=null)return;
        // An empty swatch can explicitly restore the package's own map.
        // Require single-texture alternatives, the same path on every row,
        // and a surviving DefaultData mapping, never an external fallback.
        if(data.Files.Count==0&&group.Options.Length is >=3 and <=64){
            string? key=null;
            foreach(var opt in group.Options){
                var row=opt.Files;
                if(row.Masks.Length+row.Policies.Length+row.Swaps.Count+row.Sockets.Length!=0)return;
                if(ReferenceEquals(data,row))continue;
                if(row.Files.Count!=1||!row.Files.ContainsKey(key??=row.Files.Keys.First()))return;
            }
            if(key!=null&&baseline.Files.TryGetValue(key,out var source)&&paths.GetValueOrDefault(key)==source)
                (resets??=new(ReferenceEqualityComparer.Instance))[group]=(key,source);
        }
        foreach(var (key,file) in data.Files){
            if(!key.EndsWith(".mtrl",StringComparison.Ordinal)||!paths.TryGetValue(key,out var previous)||
                previous.Equals(file,StringComparison.OrdinalIgnoreCase))continue;
            if(replaced?.Count>=512)return;
            (replaced??=new(StringComparer.Ordinal))[key]=(group,previous,file);
        }
    }

    // A row number alone never identifies a material. Honor a user-facing
    // visibility control only if its explicit target and material both agree.
    private int ControlMask(int id)=>!explicitMask&&maskById.TryGetValue(id,out var row)&&row.Control&&
        !row.Rule.OnlyAttributes&&row.Rule.Material==id&&row.Rule.VfxId<=0&&VfxId<=0?MaskFor(id):Mask;

    // Find paths that actually switch between two files in an option group.
    // A large base mapping with no alternatives is not evidence of a swatch.
    private bool SwitchedTextures(HashSet<string> output,
            Dictionary<string,(string Previous,HashSet<string> Options)> materials,CancellationToken token){
        int scanned=0;
        foreach(var group in Controls){
            if(group.Options.Length<2||group.Imc!=null)continue;
            var declared=new Dictionary<string,string>(StringComparer.Ordinal);
            HashSet<string>? alternatives=null;
            List<string>? overrides=null;
            foreach(var row in group.Combinations??group.Options.Select(o=>o.Files)){
                token.ThrowIfCancellationRequested();
                foreach(var (key,file) in row.Files){
                    if(++scanned>65536)return false;
                    if(!GamePath(key))continue;
                    paths.TryGetValue(key,out var active);
                    if(replaced!=null&&replaced.TryGetValue(key,out var change)&&ReferenceEquals(group,change.Group)
                       &&active==change.After&&active==file)(overrides??=[]).Add(key);
                    if(!key.EndsWith(".tex",StringComparison.Ordinal))continue;
                    // Ignore paths overwritten by another group. At least
                    // one alternative must supply the currently selected file.
                    if(declared.TryGetValue(key,out var other)){
                        if(other.Equals(file,StringComparison.OrdinalIgnoreCase))continue;
                        if(replaced!=null)(alternatives??=new(StringComparer.Ordinal)).Add(key);
                        if(file==active||other==active||
                           resets!=null&&resets.TryGetValue(group,out var reset)&&reset.Key==key&&reset.File==active)
                            output.Add(key);
                    }else declared.Add(key,file);
                }
            }
            // A palette-only option can replace the MTRL itself and drop
            // the diffuse texture used by its ordinary color alternatives.
            if(alternatives!=null&&overrides!=null)foreach(var key in overrides)
                materials[key]=(replaced![key].Before,alternatives);
            if(output.Count+materials.Count>512)return false;
        }
        return output.Count+materials.Count>0;
    }

    internal void FollowOptions(string model,byte[] raw,CancellationToken token){
        if(variant!=0||Original!=null||Key.Effect||LightOnly||explicitMask&&!onlyAttributes||
           Controls.Length==0||folder.Length==0)return;
        token.ThrowIfCancellationRequested();
        var ids=Variants();
        if(ids.Length is <2 or >64)return;
        var selected=new HashSet<string>(StringComparer.Ordinal);
        var materials=new Dictionary<string,(string Previous,HashSet<string> Options)>(StringComparer.Ordinal);
        if(!SwitchedTextures(selected,materials,token))return;
        try{
            var labels=ActiveLabels(raw);
            if(labels.Count==0||labels.Count*ids.Length>384)return;
            int at=model.LastIndexOf("/model/",StringComparison.Ordinal);
            if(at<=0)return;
            string root=model[..at]+"/material/v";
            var hit=new Dictionary<PenFile,bool>();
            bool Bound(string name)=>paths.ContainsKey(name)||swaps.ContainsKey(name);
            bool Current(string name)=>!swaps.ContainsKey(name)&&FileFor(name,160<<20).Length>=80;
            int budget=4<<20;
            int winner=0;
            foreach(int id in ids){
                token.ThrowIfCancellationRequested();
                string directory=root+id.ToString("D4")+"/";
                foreach(string name in labels){
                    var path=directory+name;
                    if(!paths.ContainsKey(path))continue;
                    var entry=FileFor(path,1<<20);
                    if(!hit.TryGetValue(entry,out bool matched)){
                        if(entry.Length>budget)return;
                        budget-=(int)entry.Length;
                        hit.Add(entry,matched=SamplesSelectedTexture(entry.Read(),selected,Bound,Current));
                    }
                    if(materials.TryGetValue(path,out var replacement)){
                        var old=PenFile.From(ResolveChild(folder,replacement.Previous),1<<20);
                        if(old is not {} previous||previous.Length>budget)return;
                        budget-=(int)previous.Length;
                        // The replaced file must use the exact texture path
                        // that changes between this group's other options.
                        if(SamplesSelectedTexture(previous.Read(),replacement.Options,Bound,_=>true))
                            matched=true;
                    }
                    if(!matched)continue;
                    if(id==Material||winner!=0&&winner!=id)return;
                    winner=id;
                }
            }
            if(winner>0){
                // Don't discard other surfaces that are already supplied
                // by the garment while following a single option.
                foreach(var name in labels){
                    if(Bound(root+Material.ToString("D4")+"/"+name)&&
                      !Bound(root+winner.ToString("D4")+"/"+name))return;
                }
                // Resolve the authored control after identifying its set.
                // Hiding a garment can hide its only changeable surface.
                Mask=ControlMask(winner);
                Material=winner;
            }
        }catch(Exception ex)when(ex is InvalidDataException or IOException or UnauthorizedAccessException or
                                    ArgumentException or OverflowException){
            // Optional evidence is incomplete. The regular material loader
            // still validates and reports the actual selected swatch.
        }
    }
    private HashSet<string> ActiveLabels(byte[] raw){
        var d=new PackedData(raw);d.Bounds(0,68);
        int declarations=d.U16(12);
        if(d.Byte(0) is not (5 or 6)||declarations is <1 or >512)return [];
        int strings=68+136*declarations;
        d.Bounds(strings,8);
        int size=d.Size(strings+4);
        d.Bounds(strings+8,size);
        int header=strings+8+size;
        d.Bounds(header,56);
        int count=d.U16(header+4),attributes=d.U16(header+6),parts=d.U16(header+8),materials=d.U16(header+10);
        if(count>declarations||attributes>32||materials is <1 or >256)return [];
        int lod=header+56+d.U16(header+24)*32;
        d.Bounds(lod,180);
        int start=d.U16(lod),end=start+d.U16(lod+2);
        if(start>=end||end>count)return [];
        int meshes=lod+180+((d.Byte(header+27)&16)!=0?120:0);
        int attr=meshes+count*36;
        int sub=attr+4*attributes+20*d.Byte(header+26);
        int names=sub+16*parts+12*d.U16(header+38);
        d.Bounds(names,4*materials);
        uint hidden=0;
        for(int i=0;i<attributes;i++){
            string label=d.Text(strings+8,size,d.Size(attr+4*i));
            if(EquipmentPolicy.Suppressed(label,Mask,0,0))hidden|=1u<<i;
        }
        var labels=new HashSet<string>(StringComparer.Ordinal);
        int visits=0;
        for(int i=start;i<end;i++){
            int at=meshes+i*36;
            if(d.U32(at)==0||d.U32(at+4)==0)continue;
            int m=d.U16(at+8),first=d.U16(at+10),n=d.U16(at+12);
            if(m>=materials||first+n>parts||(visits+=n)>2*parts)return [];
            bool visible=n==0;
            for(int j=0;j<n&&!visible;j++){
                int p=sub+16*(first+j);
                if(d.U32(p+4)>0&&(d.U32(p+8)&hidden)==0)visible=true;
            }
            if(!visible)continue;
            string name=ModLibrary.Game(d.Text(strings+8,size,d.Size(names+4*m))).TrimStart('/');
            if(name.Contains('/')||!name.EndsWith(".mtrl",StringComparison.Ordinal)||
               name.StartsWith("mt_c",StringComparison.Ordinal)&&name.Length>8&&name[8]=='b')continue;
            labels.Add(name);
        }
        return labels;
    }
    // Consult actual material sampler references, never the author's naming
    // convention, physical directory suffix or an unused entry in the strings.
    internal static bool SamplesSelectedTexture(byte[] raw,IReadOnlySet<string> selected,
            Func<string,bool> mapped,Func<string,bool> current){
        var d=new PackedData(raw);d.Bounds(0,16);
        int count=d.Byte(12),strings=16+(count+d.Byte(13)+d.Byte(14))*4,length=d.U16(8);
        if(count is <1 or >64)return false;
        d.Bounds(strings,length);
        int shader=strings+length+d.Byte(15)+d.U16(6);
        d.Bounds(shader,12);
        int samplers=shader+12+8*(d.U16(shader+2)+d.U16(shader+4)),total=d.U16(shader+6);
        if(total is <1 or >64)return false;
        d.Bounds(samplers,12*total);
        bool scroll=ModLibrary.Game(d.Text(strings,length,d.U16(10)))=="characterscroll.shpk";
        var seen=new HashSet<uint>();
        for(int j=0;j<total;j++){
            uint id=d.U32(samplers+12*j);
            if(id is not (0x115306be or 0x0c5ec1f1 or 0x8a4e82b6 or 0x565f8fd8 or 0x2b99e025)&&
               !(scroll&&id==0xfea0f3d2))continue;
            int tex=d.Byte(samplers+12*j+8);
            if(tex>=count||!seen.Add(id))continue;
            int ptr=16+4*tex;
            string path=ModLibrary.Game(d.Text(strings,length,d.U16(ptr)));
            int split=path.LastIndexOf('/')+1;
            if((d.U16(ptr+2)&0x8000)!=0&&split>0&&path.Length<=254&&
               !path.AsSpan(split).StartsWith("--",StringComparison.Ordinal)){
                var dx11=path.Insert(split,"--");
                if(mapped(dx11))path=dx11;
            }
            if(selected.Contains(path)&&current(path))return true;
        }
        return false;
    }
}

