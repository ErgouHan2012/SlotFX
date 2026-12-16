using System.Text.RegularExpressions;
using static SlotFX.Core.PenFormat;

namespace SlotFX.Core;

internal sealed partial class PenHeader
{
    // New packs never claim an existing equipment path. Every in-game dependency
    // is a short, flat path, just like the ordinary layer textures.
    private static PenHeader ReadActor(byte[] raw,Slot slot,ushort model,ushort body){
        var all=Avfx.Check(raw);
        Require(all.Length is >=4 and <=71&&all.Distinct().Count()==all.Length&&all.All(x=>
            x.Length<=48&&x.StartsWith(Short,StringComparison.Ordinal)&&
            Regex.IsMatch(x[Short.Length..],@"\A[a-z0-9]+\.atex\z")),"入口含重复、过长或异常的纹理路径");
        Avfx.CheckEquipmentInputs(raw,all.Length-1);
        var m=Regex.Match(all[0][Short.Length..],@"\Ag([a-f0-9]{20})(any|\d{3})\.atex\z");
        Require(m.Success,"入口缺少新版本星点纹理");
        var key=m.Groups[1].Value;
        byte? variant=m.Groups[2].Value=="any"?null:byte.Parse(m.Groups[2].Value);
        Require(slot!=Slot.Standing||variant==null,"站姿不能绑定装备变体");
        int clips=0,fps=0;
        var materials=new List<int>();var scrolls=new List<int>();var textures=new List<PenTexture>();
        for(int i=1;i<all.Length;i++){
            var filename=all[i][Short.Length..^5];
            Require(filename.Length is >=21 and <=24&&Regex.IsMatch(filename[^20..],@"\A[a-f0-9]{20}\z"),"缺少贴图指纹");
            string token=filename[..^20],role;
            if(i==1){
                Require(token=="w","缺少关节权重图");role="weights";
            }else if(i==2){
                Require(Regex.IsMatch(token,@"\Ap[0-9]{3}\z")&&int.TryParse(token[1..],out fps)&&fps is >=1 and <=120,"动作帧率异常");
                clips=1;role="pose0";
            }else if(token.StartsWith('a')){
                Require(clips<4&&materials.Count==0&&token=="a"+clips,"备用动作不连续");
                role="pose"+clips++;
            }else if(token.StartsWith('u')){
                Require(Regex.IsMatch(token,@"\Au[0-9]{2}\z"),"滚动贴图名无效");
                int first=int.Parse(token[1..]);
                Require(materials.Contains(first)&&(scrolls.Count==0||first>scrolls[^1]),"滚动贴图缺少对应材质或重复");
                scrolls.Add(first);role=$"scroll{first}";
            }else{
                Require(scrolls.Count==0,"滚动贴图必须在所有底色图之后");
                Require(Regex.IsMatch(token,@"\At[0-9]{2}[0-9ab]\z"),"材质贴图名无效");
                int first=int.Parse(token[1..3]),bits=Convert.ToInt32(token[3..],16);
                Require(first<64&&(materials.Count==0?first==0:first>materials[^1]),"材质起始网格无效");
                materials.Add(first);
                role=$"diffuse{first}_{bits>>2}{(bits>>1)&1}{bits&1}";
            }
            textures.Add(new(all[i],role,filename[^20..]));
        }
        Require(materials.Count is >=1 and <=64,"缺少外观贴图");
        return new PenHeader{GamePath=PenFormat.ActorPath(slot,model,body),Id="pen."+key,Key=key,
            Binding=new(slot,model,variant,body),Glint=all[0],Textures=textures.ToArray(),Fps=fps,
            Schedule="atlas",ClipCount=clips,MaterialCount=materials.Count,MaterialStarts=materials.ToArray(),ScrollStarts=scrolls.ToArray(),
            Asset=raw,Fingerprint=Hex(raw)};
    }
}
