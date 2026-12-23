using SlotFX.Core;
using static SlotFX.Core.PenFormat;

namespace SlotFX.Wardrobe;

// Resolve the original character maps and their material parameters on the
// worker thread. Only validated scalar data and image planes reach D3D.
internal sealed class EquipmentMaterials(LocalFiles files,string model,Func<string,byte[]?>? vanilla,CancellationToken token,
    int race,Func<string,Game.PenFile?>? skinFiles,RaceMap? races=null,ushort stain1=0,ushort stain2=0,int textureBudget=64<<20,
    Func<string,Game.PenFile?>? dependencies=null)
{
    private readonly Dictionary<string,Surface> cache=new(StringComparer.Ordinal);
    internal readonly List<RawPixels> Images=[];
    internal int Missing,MissingTextures;
    internal readonly HashSet<string> MissingPaths=new(StringComparer.Ordinal);
    private long allocated;
    // If a small outfit replaces a crowded one, a previously downscaled
    // neighbour must be allowed to load its original detail again.
    internal int QualityBudget {get;private set;}=int.MaxValue;

    // MDL body vertex colors are masks. A plain color shader turns unpainted
    // masks cyan or black. Keep just the actor tint, with no borrowed images,
    // and omit Skin so this stand-in can never authorize native body hiding.
    private static readonly Surface FallbackBody=CreateFallbackBody();
    private static Surface CreateFallbackBody(){
        var table=new Vector4[GearSurface.Rows*GearSurface.RowSize];
        table[0]=table[GearSurface.RowSize]=new(1,1,1,.5f);
        return Surface.Plain with{DoubleSided=true,Gear=new GearSurface(-1,-1,-1,-1,-1,
            GearMaps.BodySkin|GearMaps.OmitSpecular,0,1,table,default,default)};
    }

    internal Surface Get(string label){
        token.ThrowIfCancellationRequested();
        string name=ModLibrary.Game(label).TrimStart('/');
        if(cache.TryGetValue(name,out var result))return result;
        Require(cache.Count<64&&name.EndsWith(".mtrl",StringComparison.Ordinal),"材质数量或文件名无效");
        string? path=files.MaterialPath(model,name,files.Material,out var expected);
        string leaf=name[(name.LastIndexOf('/')+1)..];
        bool skin=leaf.StartsWith("mt_c",StringComparison.Ordinal)&&leaf.Length>12&&leaf[8]=='b';
        string[] paths;
        if(path==null&&skin){
            string human=leaf.Substring(3,5),body=leaf.Substring(8,5);
            if(leaf==name)expected=$"chara/human/{human}/obj/body/{body}/material/v0001/{leaf}";
            // Shared meshes can refer to c0101 even for a female actor.
            // Keep body and material names intact across the PBD parent chain.
            paths=race==0?[expected]:(races?.Ancestors(race)??LocalFiles.Candidates(race))
                .Where(v=>v/100%2==race/100%2)
                .Select(v=>expected.Replace(human,$"c{v:D4}",StringComparison.Ordinal))
                .Append(expected).Distinct(StringComparer.Ordinal).ToArray();
        }else paths=[path??expected];
        var data=ReadMaterial(paths,skin);
        if(data!=null&&files.Original!=null&&vanilla!=null&&dependencies==null&&files.Key.Slot==Slot.OffHand)
            data=files.PairedSwatch(name,data,vanilla,token)??data;
        if(data==null&&vanilla!=null&&leaf==name&&files.Key.Slot.IsWeapon())
            data=files.WeaponMaterial(name,vanilla);
        if(data==null&&!skin&&vanilla!=null&&LocalFiles.OriginalMaterial(leaf,files.Material) is {} original&&
            !paths.Contains(original,StringComparer.Ordinal)){
            // A borrowed vanilla mesh can retain another set's exact MTRL
            // name. Consult SqPack only, never search other installed mods.
            if(vanilla(original) is {Length:>0 and <=1048576} asset)data=asset;
        }
        if(data==null&&files.Repair!=null)foreach(var target in paths){
            if(files.RepairMissing(target) is not {Length:>0 and <=1048576} repair)continue;
            data=repair.Read();break;
        }
        if(data==null){
            foreach(var target in paths)if(LocalFiles.GamePath(target))MissingPaths.Add(target);
            Missing++;
            result=skin?FallbackBody:Surface.Plain with{DoubleSided=true,Tint=new(.68f,.68f,.68f,1)};
        }else result=Build(data,skin);
        cache[name]=result;
        return result;
    }

    // Use the exact game path in each priority band. A basename alone
    // must never link a material from a different mod.
    private byte[]? ReadMaterial(string[] paths,bool skin){
        const int limit=1<<20;
        static byte[] Read(Game.PenFile file){
            Require(file.Length is >0 and <=limit,"材质大小无效");
            return file.Read();
        }
        if(files.PreferredMaterials is {} selected)foreach(var name in paths){
            files.Inputs?.Add(name);
            if(selected(name) is {} material)return Read(material);
        }
        for(int i=0;i<paths.Length;i++){
            if(!LocalFiles.GamePath(paths[i]))return null;
            if(files.Resolve(paths[i],limit,out var target) is {} own)return Read(own);
            paths[i]=target;
        }
        if(skin&&skinFiles!=null)foreach(var target in paths)
            if(skinFiles(target) is {} body)return Read(body);
        if(dependencies!=null)foreach(var target in paths)
            if(dependencies(target) is {} extra)return Read(extra);
        if(vanilla!=null)foreach(var target in paths){
            if(vanilla(target) is not {} raw)continue;
            Require(raw.Length<=limit,"材质大小无效");
            return raw;
        }
        return null;
    }

    private readonly StainTemplates stains=new(vanilla,stain1,stain2);
    private readonly Dictionary<(string,bool,bool,bool,bool,bool),int> loaded=[];
    private readonly HashSet<int> ids=[];

    private int LoadTexture(string path,bool skin,bool normal,bool id,bool dx11,bool color){
        if(string.IsNullOrEmpty(path)||path=="dummy.tex")return -1;
        var key=(path,skin,normal,id,dx11,color);
        if(loaded.TryGetValue(key,out int cached))return cached;
        token.ThrowIfCancellationRequested();
        RawPixels? result=null;
        try{
            result=EquipmentTextures.Read(files,path,vanilla,skin?skinFiles:null,normal,
                textureBudget>=24<<20?2048:1024,dependencies,dx11,id,MissingPaths,color,
                preserveBlocks:true);
        }catch(Exception e)when(e is InvalidDataException or IOException or ArgumentException or NotSupportedException or InvalidOperationException or OverflowException){
            if(MaterialLink.Accept(path))MissingPaths.Add(path);
            result=null;
        }
        if(result is not {} pixels){MissingTextures++;return loaded[key]=-1;}
        int index=Images.Count;
        Require(index<384,"装备贴图数量过多");
        Images.Add(pixels);allocated+=pixels.StoredBytes;
        if(id)ids.Add(index);
        if(textureBudget<24<<20&&Math.Max(pixels.DisplayWidth,pixels.DisplayHeight)>=(pixels.Blocks==null?1024:2048))
            QualityBudget=(24<<20)-1;
        // A detailed top can have many material groups. Reduce the largest
        // maps progressively to fit the outfit instead of losing whole meshes.
        long budget=Math.Clamp(textureBudget,4<<20,128<<20);
        while(allocated>budget){
            token.ThrowIfCancellationRequested();
            int biggest=0;
            for(int i=1;i<Images.Count;i++)if(Images[i].StoredBytes>Images[biggest].StoredBytes)biggest=i;
            var before=Images[biggest];
            Require(before.Bgra.Length>4,"装备贴图预算异常");
            var reduced=EquipmentTextures.Reduce(before,ids.Contains(biggest));
            QualityBudget=textureBudget;
            Images[biggest]=reduced;
            allocated+=reduced.StoredBytes-before.StoredBytes;
        }
        return loaded[key]=index;
    }

    private Surface Build(byte[] raw,bool bodyPath){
        var d=new PackedData(raw);d.Bounds(0,16);
        int count=d.Byte(12),strings=16+(count+d.Byte(13)+d.Byte(14))*4;
        int size=d.U16(8),colors=strings+size+d.Byte(15),colorSize=d.U16(6);
        d.Bounds(strings,size);d.Bounds(colors,colorSize);
        int shader=colors+colorSize;
        d.Bounds(shader,12);
        int keys=shader+12,constants=keys+8*d.U16(shader+2),sampler=constants+8*d.U16(shader+4);
        int num=d.U16(shader+6),values=sampler+num*12,bytes=d.U16(shader);
        d.Bounds(sampler,num*12);d.Bounds(values,bytes);
        Require(count<=64&&num<=64&&sampler-keys<=65536,"材质参数过多");
        string shpk=ModLibrary.Game(d.Text(strings,size,d.U16(10)));
        bool character=shpk.StartsWith("character",StringComparison.Ordinal);
        bool skin=shpk=="skin.shpk",hair=shpk=="hair.shpk",glass=shpk=="characterglass.shpk";
        bool shortTable=colorSize is >=512 and <2048;
        bool legacy=shpk=="characterlegacy.shpk"||shortTable;
        bool scroll=shpk=="characterscroll.shpk";
        uint flags=d.U32(shader+8);
        uint Key(uint id){
            for(int at=keys;at<constants;at+=8)if(d.U32(at)==id)return d.U32(at+4);
            return 0;
        }
        float Number(uint id,float fallback,int component=0,float limit=128){
            for(int at=constants;at<sampler;at+=8){
                if(d.U32(at)!=id)continue;
                int n=component*4,offset=d.U16(at+4)+n;
                if(d.U16(at+6)<n+4||offset>bytes-4)return fallback;
                float value=d.Float(values+offset);
                return float.IsFinite(value)?Math.Clamp(value,-limit,limit):fallback;
            }
            return fallback;
        }
        Vector3 Color(uint id,float fallback)=>Vector3.Max(Vector3.Zero,new(Number(id,fallback),Number(id,fallback,1),Number(id,fallback,2)));
        float cutoff=Math.Clamp(Number(0x29ac0223,.5f),1/255f,1);
        float normalScale=Math.Clamp(Number(0xb5545fbb,1),-8,8);
        uint modes=0;
        int Texture(uint sample,int slot,bool normal=false,bool id=false){
            for(int i=0;i<num;i++){
                int at=sampler+i*12,n=d.Byte(at+8);
                if(n>=count||d.U32(at)!=sample)continue;
                int ptr=16+4*n;
                string path=ModLibrary.Game(d.Text(strings,size,d.U16(ptr)));
                modes|=(d.U32(at+4)&15)<<(4*slot);
                return LoadTexture(path,bodyPath,normal,id,(d.U16(ptr+2)&0x8000)!=0,slot is 0 or 4 or 5);
            }
            return -1;
        }
        // Only the known body permutations use CustomizeParameter.W and
        // squared skin parameters. Face and custom shaders keep their path.
        uint bodyMode=skin&&colorSize==0?Key(0x380caed0):0;
        bool body=bodyMode is 0x2bdb45f1 or 0x57ff3b64;
        int diffuse=Texture(0x115306be,0);
        // Skip secondary images when the body base failed. A color-only
        // material (no samplers at all) can still render its own constants
        // but cannot vouch for full native body coverage.
        if(body&&diffuse<0&&num!=0)return FallbackBody;
        int normal=Texture(0x0c5ec1f1,1,true);
        int mask=Texture(0x8a4e82b6,2),index=Texture(0x565f8fd8,3,false,true);
        int spec=Texture(0x2b99e025,4),flow=scroll?Texture(0xfea0f3d2,5):-1;
        var maps=(diffuse>=0?GearMaps.Base:0)|(normal>=0?GearMaps.Normal:0)|
            (mask>=0?GearMaps.Mask:0)|(index>=0?GearMaps.Index:0)|(spec>=0?GearMaps.Specular:0)|
            (flow>=0?GearMaps.Scroll:0)|(legacy?GearMaps.Legacy:0)|(skin&&(!body||diffuse>=0)?GearMaps.Skin:0)|
            (hair?GearMaps.Hair:0)|(glass?GearMaps.Glass:0)|(character?GearMaps.Character:0)|
            (shortTable?GearMaps.OldRows:0);
        if(body)maps|=GearMaps.BodySkin;
        if(bodyMode==0x57ff3b64)maps|=GearMaps.BodyHair;
        uint vertexMode=Key(0xf52ccf05);
        bool standard=(shpk is "character.shpk" or "characterscroll.shpk" or "characterlegacy.shpk")
            &&vertexMode is 0 or 0xa7d2ff60 or 0xdfe74bac;
        if(standard)maps|=GearMaps.StandardCloth;
        if(character&&(vertexMode==0xdfe74bac||standard&&vertexMode==0))maps|=GearMaps.VertexColor;
        bool layered=scroll&&!legacy&&Key(0xf886e10e)==0x9a8a46f5;
        if(layered)maps|=GearMaps.LayeredScroll;
        if(normal>=0&&(character||hair))maps|=GearMaps.AlphaInNormal;
        uint specularKey=Key(0xc8bd1def);
        bool fullRows=colorSize>=2048&&index>=0;
        bool legacyGloss=fullRows&&standard&&shpk=="characterlegacy.shpk"
            &&specularKey is 0 or 0x198d11cd or 0xa02f4828;
        if(legacyGloss){
            // The legacy 32-row material has two packed mask layouts.
            // With no diffuse texture both use R strength, G gloss tint
            // and B diffuse. A separate diffuse can repurpose all of RGB.
            maps|=GearMaps.LegacyGloss;
            if(diffuse>=0&&specularKey!=0xa02f4828)maps|=GearMaps.SpecularInMask;
        }else{
            if(specularKey==0xa02f4828)maps|=GearMaps.OmitSpecular;
            if(specularKey==0x198d11cd)maps|=GearMaps.SpecularInMask;
        }
        var baseColor=Color(0x2c2a34dd,1);
        if(body)baseColor*=baseColor;
        var specColor=Color(0x141722d5,1)*Math.Max(0,Number(0x36080ad0,1));
        var emission=Color(0x38a64362,0);
        var table=new Vector4[GearSurface.Rows*GearSurface.RowSize];
        Vector4[]? weave=null;
        float lodBias=Math.Clamp(Number(0x6421dd30,0),-8,8);
        bool useTiles=fullRows&&standard&&(!legacy||legacyGloss);
        bool angleRows=fullRows&&(standard||glass)&&!legacy;
        Span<float> row=stackalloc float[32];
        for(int i=0;i<GearSurface.Rows;i++){
            row.Clear();
            row[0]=row[1]=row[2]=row[4]=row[5]=row[6]=row[11]=1;
            row[3]=legacy?16:1;row[7]=legacy?1:0;
            row[16]=Math.Clamp(Number(0x3e87fa33,.5f),0,1);
            int src=shortTable?i/2:i;
            if(colorSize>=512){
                int at=colors+(shortTable?32:64)*src;
                for(int k=0;k<(shortTable?16:32);k++){
                    float v=d.Half(at+2*k);
                    if(float.IsFinite(v))row[k]=v;
                }
                if(shortTable){
                    (row[3],row[7])=(row[7],row[3]);
                    row[11]=1;row[12]=row[13]=row[14]=row[15]=0;
                }
                uint dye=0;
                if(colorSize>=2176)dye=d.U32(colors+2048+4*src);
                else if(colorSize==2112||shortTable&&colorSize>=544){
                    uint compact=d.U16(colors+(shortTable?512:2048)+2*src);
                    dye=(compact&31)|((compact>>5)<<16);
                }
                if(dye!=0)stains.Apply(row,dye);
            }
            static Vector3 RGB(ReadOnlySpan<float> r,int k)=>Vector3.Clamp(new(r[k],r[k+1],r[k+2]),Vector3.Zero,new(16));
            var albedo=RGB(row,0)*baseColor;
            var reflection=RGB(row,4)*specColor;
            var light=RGB(row,8)+emission;
            int r=i*GearSurface.RowSize;
            table[r]=new(albedo,Math.Clamp(row[16],0,1));
            table[r+1]=new(reflection,legacy?0:Math.Clamp(row[18],0,1));
            // The scroll selector is the fourth component of vector 5.
            // Vector 6 starts with the shared material shader ID.
            table[r+2]=new(light,scroll?Math.Clamp(row[23],0,2):0);
            // Scroll gains in row[21] are paired with the unblended selector.
            // The first lane is otherwise used only by legacy gloss.
            // Keep the original gloss until the two rows have been blended.
            table[r+3]=new(legacyGloss?Math.Max(0,row[3]):legacy?Math.Clamp(row[3]/16,0,1):layered?row[21]:1,legacy?Math.Clamp(row[7],0,4):1,
                legacy?0:Math.Clamp(row[12],0,1),legacy?0:Math.Clamp(row[13],0,1));
            if(useTiles&&row[25] is >=(1f/64) and <1&&row[26]!=0){
                var transform=new Vector4(row[28],row[29],row[30],row[31]);
                float sx=new Vector2(transform.X,transform.Z).Length();
                float sy=new Vector2(transform.Y,transform.W).Length();
                if(sx>1e-5f&&sy>1e-5f){
                    weave??=new Vector4[GearSurface.Rows*2];
                    maps|=GearMaps.FabricDetail;
                    weave[2*i]=transform;
                    // The bias acts on gradients. Bake the logarithm here so
                    // changing a selected color row never perturbs derivatives.
                    weave[2*i+1]=new((int)(row[25]*64),row[26],
                        Math.Max(1,Math.Min(sx,sy)/128)*MathF.Pow(2,lodBias),0);
                }
            }
            // The first row controls the pair. Blend using the underlying
            // garment normal before either row's fabric texture is applied.
            if(angleRows&&(i&1)==0&&row[19]>0){
                weave??=new Vector4[GearSurface.Rows*2];
                weave[2*i+1].W=1/row[19];
                maps|=GearMaps.ViewBlend;
            }
        }
        var flowA=scroll?new Vector4(Number(0x43345395,1),Number(0x4172edcc,1),Number(0x738a241c,0),Number(0x71cc9a45,0)):default;
        var flowB=scroll?new Vector4(Number(0xd87bbc76,1),Number(0xda3d022f,1),Number(0xe8c5cbff,0),Number(0xea8375a6,0)):default;
        var gear=new GearSurface(normal,mask,index,spec,flow,maps,modes,normalScale,table,flowA,flowB){Weave=weave};
        var alpha=(flags&16)!=0||glass?AlphaMode.Blend:
            (maps&GearMaps.AlphaInNormal)!=0||diffuse>=0?AlphaMode.Mask:AlphaMode.Opaque;
        if(standard&&alpha==AlphaMode.Blend){
            // In the blend passes this parameter divides coverage. Authors
            // routinely use values well above one for translucent fabrics.
            cutoff=Math.Max(0,Number(0x29ac0223,0,limit:65504));
            gear=gear with{OpacityProfile=new(Number(0xad94e254,0),Math.Max(0,Number(0xd62bf368,2)),
                legacy?0:Math.Max(0,Number(0xd07a6a65,0)))};
        }
        if(body&&alpha==AlphaMode.Mask&&Number(0x29ac0223,0)==0)alpha=AlphaMode.Opaque;
        return new Surface(Vector4.One,Vector3.Zero,diffuse,alpha,cutoff,(flags&1)==0,false){Gear=gear};
    }
}
