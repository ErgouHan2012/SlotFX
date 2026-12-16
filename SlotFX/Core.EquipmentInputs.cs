namespace SlotFX.Core;

internal static partial class Avfx
{
    // Verify the complete path from the startup schedule to real texture samplers.
    // Tex entries alone are not evidence that a particle will ever request a texture.
    internal static void CheckEquipmentInputs(byte[] raw,int modelTextures){
        void Assert(bool ok)=>PenFormat.Require(ok,"装备星点的发射或贴图引用不完整");
        Tag[] Sub(Tag t)=>Tags(raw,t.At,t.Size);
        Tag Get(Tag[] list,string n){
            var found=list.Where(t=>t.Name==n).ToArray();
            Assert(found.Length==1);
            return found[0];
        }
        var top=Tags(raw,8,raw.Length-8);
        var schedule=Sub(Get(top,"Schd"));
        var begin=Sub(Get(schedule,"Item"));
        var lines=top.Where(t=>t.Name=="TmLn").ToArray();
        var emitters=top.Where(t=>t.Name=="Emit").ToArray();
        var particles=top.Where(t=>t.Name=="Ptcl").ToArray();
        Assert(modelTextures is >=3 and <=70&&particles.Length==modelTextures+1&&
               emitters.Length==(modelTextures+36)/36&&Field(raw,top,"TxCn")==modelTextures+1&&
               Field(raw,begin,"bEna")==1&&Field(raw,begin,"TlNo")==0&&Field(raw,begin,"StTm")==0&&lines.Length>0);
        var targets=new HashSet<int>();var channels=new HashSet<int>();var active=new HashSet<int>();
        foreach(var record in Sub(lines[0]).Where(t=>t.Name=="Item")){
            var row=Sub(record);
            int em=Field(raw,row,"EmNo");
            Assert(Field(raw,row,"bEna")==1&&Field(raw,row,"StTm")==0&&(uint)em<emitters.Length&&active.Add(em));
            foreach(var item in Sub(emitters[em]).Where(t=>t.Name=="ItPr")){
                var spawn=Sub(item);int n=Field(raw,spawn,"TgtB");
                Assert((uint)n<particles.Length&&targets.Add(n)&&Field(raw,spawn,"bEnb")==1&&
                       Field(raw,spawn,"CrPr")==100&&Field(raw,spawn,"CrCn")==1&&Field(raw,spawn,"CrTm")==0);
                var node=Sub(particles[n]);
                var geom=Get(Sub(Get(node,"Data")),"MdNo");
                Assert(Field(raw,node,"PrVT")==5&&geom.Size==1&&raw[geom.At]==0);
                var tc1=Sub(Get(node,"TC1"));var lst=Get(tc1,"TLst");
                Assert(Field(raw,tc1,"bEna")==1&&lst.Size==1&&raw[lst.At]<=modelTextures&&channels.Add(raw[lst.At]));
                // Reusing any of the 0.2.1 distortion samplers is forbidden.
                Assert(Field(raw,Sub(Get(node,"TD")),"bEna")==0);
                foreach(var name in new[]{"TC2","TC3","TC4","TN","TR"})
                    foreach(var channel in node.Where(x=>x.Name==name))Assert(Field(raw,Sub(channel),"bEna")==0);
            }
        }
        Assert(active.Count==emitters.Length&&targets.Count==particles.Length&&channels.Count==particles.Length);
    }
}
