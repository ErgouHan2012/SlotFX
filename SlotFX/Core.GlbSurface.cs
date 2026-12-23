using J=System.Text.Json.JsonElement;
namespace SlotFX.Core;

internal sealed partial class Glb
{
    private bool allowFinish=true,requiredSpecular;
    private readonly List<string> finishNotes=new();
    private int sourceMaterial;

    // glTF omits its default metallic and roughness factors. Opt in only
    // on a positive, explicit metallic factor or a declared dielectric
    // specular term. Unlit, roughness alone, and plain legacy lit paint
    // retain the original path. Do not turn texture-only data into a broad
    // constant highlight when that channel cannot be sampled.
    private Finish ReadFinish(J m,J pbr,J extensions,int[] textures,bool unlit,out FinishMaps maps){
        int index=++sourceMaterial;
        maps=default;
        if(!allowFinish||unlit)return default;
        J spec=Has(extensions,"KHR_materials_specular")?extensions.GetProperty("KHR_materials_specular"):default;
        bool declared=spec.ValueKind==JsonValueKind.Object;
        var skipped=new List<string>();
        int Map(J obj,string key,bool required=false){
            if(!Has(obj,key))return 0;
            var map=obj.GetProperty(key);
            if(Int(map,"texCoord")!=0||Has(map,"extensions")||
                key=="normalTexture"&&Has(map,"scale")&&map.GetProperty("scale").GetSingle()!=1){
                if(required)throw new InvalidDataException("必需的 KHR_materials_specular 贴图仅支持无变换的主 UV。");
                skipped.Add(key);
                return 0;
            }
            return Pick(textures,Int(map,"index",-1))+1;
        }
        int level=Map(spec,"specularTexture",requiredSpecular);
        int tint=Map(spec,"specularColorTexture",requiredSpecular);
        int packed=Map(pbr,"metallicRoughnessTexture");
        int bump=Map(m,"normalTexture");
        if(skipped.Count>0)
            finishNotes.Add($"GLB 材质 {index} 未转换贴图 {string.Join("、",skipped)}。请使用未变换的主 UV 及标准法线强度。");
        if(!declared&&!Has(pbr,"metallicFactor")&&packed==0)return default;
        static float Unit(J obj,string key,float fallback){
            if(!Has(obj,key))return fallback;
            var value=obj.GetProperty(key);
            if(value.ValueKind==JsonValueKind.Number&&value.TryGetSingle(out float x)&&x is >=0 and <=1)return x;
            throw new InvalidDataException("GLB "+key+" 需要 0 到 1 之间的有限数。");
        }
        // An unsupported opacity/metal map may select only a small region.
        // Do not apply its multiplier globally when the map cannot be used.
        float metal=Has(pbr,"metallicRoughnessTexture")&&packed==0?0:Unit(pbr,"metallicFactor",packed>0?1:0);
        bool dielectric=declared&&(!Has(spec,"specularTexture")||level>0)&&(!Has(spec,"specularColorTexture")||tint>0);
        float factor=dielectric?Unit(spec,"specularFactor",1):0;
        var color=dielectric?XYZ(V(spec,"specularColorFactor",Vector4.One,3)):Vector3.One;
        Must(Vector3.Clamp(color,Vector3.Zero,Vector3.One)==color,"GLB 镜面颜色超出范围");
        dielectric=dielectric&&factor>0&&color!=Vector3.Zero;
        if(metal<=0&&!dielectric)return default;
        // A black, zero or unsupported dielectric should neither suppress
        // a separate authored metal nor add a gloss to its nonmetal region.
        if(!dielectric){level=0;tint=0;color=Vector3.One;}
        float rough=Unit(pbr,"roughnessFactor",1);
        maps=new(level,tint,packed,bump,packed>0&&!dielectric);
        // KHR_specular colours are linear. The renderer converts the stored
        // sRGB tint back to linear at upload, and samples colour maps in sRGB.
        float gain=!dielectric?1:packed==0?float.Lerp(factor,1,metal):factor;
        if(packed==0)color=Vector3.Lerp(color,Vector3.One,metal/Math.Max(.00001f,gain));
        static byte Percent(float v,int minimum)=>(byte)Math.Clamp((int)MathF.Round(v*100),minimum,100);
        static byte Srgb(float v)=>(byte)Math.Clamp((int)MathF.Round(255*(v<=.0031308f?12.92f*v:1.055f*MathF.Pow(v,1/2.4f)-.055f)),0,255);
        return new Finish(FinishMode.Gloss,Percent(gain,1),Srgb(color.X),Srgb(color.Y),Srgb(color.Z),
            Percent(rough,4),Percent(metal,0),0,0,SurfaceDetail.Smooth,0,36,FinishMask.All,false,50,24,35,42);
    }
}
