namespace SlotFX.Core;

internal static partial class Avfx
{
    private sealed partial class FootReader
    {
        // This decoder supplies exactly position, color and UV. The normal is
        // fixed and all other fields are zero. Preserve every triangle and its
        // original ordering, including coincident vertices with a different UV.
        private Vertex[] ShareResidentVertices(Vertex[] vertices,uint[] indices){
            var seen=new Dictionary<(Vector3,Vector4,Vector2),uint>();
            var map=new uint[vertices.Length];
            int count=0;
            for(int i=0;i<vertices.Length;i++){
                if((i&1023)==0)token.ThrowIfCancellationRequested();
                var v=vertices[i];
                var key=(v.Position,v.Color,v.UV);
                if(!seen.TryGetValue(key,out var id)){
                    seen.Add(key,id=(uint)count);vertices[count++]=v;
                }
                map[i]=id;
            }
            if(count==vertices.Length)return vertices;
            for(int i=0;i<indices.Length;i++)indices[i]=map[indices[i]];
            return vertices[..count];
        }

        private FxVector ResidentChannels(Tag[] p,string kind){
            var v=Sub(p,kind);
            Allow(v,"ACT","ACTR","X","Y","Z","XR","YR","ZR");
            int mode=N(v,"ACT");
            if(mode!=0)return Channels(p,kind);
            bool uniform=extended&&kind=="Scl"&&N(v,"ACTR")==1&&v.Any(t=>t.Name=="XR")&&
                !v.Any(t=>t.Name is "YR" or "ZR");
            if(!uniform)Zero(v,"ACTR");
            var def=kind=="Scl"?FxKeys.One:FxKeys.Zero;
            float limit=kind=="Rot"?4096:128;
            return new(Key(v,"X",def,limit),Key(v,"Y",def,limit),Key(v,"Z",def,limit),
                Key(v,"XR",FxKeys.Zero,limit),Key(v,"YR",FxKeys.Zero,limit),Key(v,"ZR",FxKeys.Zero,limit))
                {UniformVariation=uniform};
        }
        private FxPart ResidentParticle(int id){
            Need((uint)id<particles.Length,"粒子编号");
            var p=Rows(particles[id]);
            int basis=N(p,"RBDT");
            Need(N(p,"PrVT")==5&&(basis is 2 or 5 or 6||extended&&basis==8)&&N(p,"RMT") is 0 or 2&&N(p,"DsDt")==1&&
                N(p,"Coll")==-1&&N(p,"bATM") is 0 or 1,"模型粒子类型或混合方式");
            Allow(p,"LpSt","LpEd","PrVT","RBDT","RoOT","CCOT","RMT","CulT","EnvT","DirT","UVPT","DwPr","DsDt",
                "DsDw","DsSp","Coll","bATM","bAFg","bNea","bFar","NeSt","NeEd","FaSt","FaEd","FaBP","UvSN","EvAR",
                "DlAR","LBAR","DpOf","bSCt","Life","ARs","Scl","Rot","Pos","Col","UvSt","Data","TC1","TC2","TC3",
                "TC4","TN","TR","TD","TP","bS11","DOTy");
            if(p.Any(t=>t.Name=="bS11"))Zero(p,"bS11");
            if(p.Any(t=>t.Name=="DOTy"))Zero(p,"DOTy");
            Need(N(p,"DsSp")==0||N(p,"DsSp")==1&&softRange is >0 and <=16,"软粒子距离");
            Zero(p,"LpSt","LpEd","CCOT","CulT","EnvT","DirT","UVPT","DsDw","bAFg","bNea","bFar",
                "FaBP","EvAR","DlAR","LBAR","DpOf","bSCt");
            int order=N(p,"RoOT");
            Need(order is 0 or 2,"旋转顺序");
            Unit(p,"ARs");
            var data=Sub(p,"Data");
            Allow(data,"MNRv","MNRt","MNRi","FrsT","DLT","PLT","bLgt","bShp","MdNo","FrC","FrRt","ColB","ColE","NoAn");
            Zero(data,"MNRv","MNRt","MNRi","FrsT","DLT","PLT","bLgt","bShp");
            var entries=One(data,"MdNo");
            FxModels? sequence=null;
            if(entries.Size!=1||data.Any(t=>t.Name=="NoAn")){
                Need(extended&&entries.Size is >=2 and <=32,"多模型序列");
                // Only accept bounded step curves with valid, integral indices.
                // A morph, random selection or interpolated index is different.
                var index=Key(data,"NoAn",limit:entries.Size-1);
                var keys=One(Sub(data,"NoAn"),"Keys");
                for(int offset=keys.At;offset<keys.At+keys.Size;offset+=16){
                    float v=Float(offset+12);
                    Need(U16(offset+2)==2&&v>=0&&v==(int)v,"模型切换曲线");
                }
                var ids=new int[entries.Size];
                int faces=0;
                for(int i=0;i<ids.Length;i++){
                    ids[i]=Mesh(raw[entries.At+i]);
                    faces=Math.Max(faces,geometry[ids[i]].Triangles.Length/3);
                }
                sequence=new(ids,index,faces);
            }
            var color=Sub(p,"Col");Allow(color,"RGB","A","Bri","RanR","RanG","RanB","RanA");
            var span=Sub(p,"Life");Allow(span,"Type","Val","ValR");Zero(span,"Type");
            int Time(string key){
                var field=One(span,key);Need(field.Size==4,"粒子时间");
                float value=Float(field.At);
                Need(value is >=0 and <=65535&&value==(int)value,key);
                return (int)value;
            }
            int life=Time("Val"),random=Time("ValR");
            Need(life>0&&life+random<=65535,"随机寿命");
            return new(id,sequence?.At(0)??Mesh(Index(data,"MdNo")),life,basis is 5 or 6 or 8,N(p,"RMT")==2,
                ResidentChannels(p,"Pos"),ResidentChannels(p,"Rot"),ResidentChannels(p,"Scl"),
                Key(color,"RGB",limit:128),Key(color,"A",FxKeys.One,64),Key(color,"Bri",FxKeys.One,extended?8192:256),
                Key(color,"RanR",FxKeys.Zero,128),Key(color,"RanG",FxKeys.Zero,128),Key(color,"RanB",FxKeys.Zero,128),
                ResidentMaterial(p),order==0,color.Any(t=>t.Name=="RanA")?Key(color,"RanA",limit:64):null,random)
                {Models=sequence,Upright=basis==8};
        }

        private bool White(int image){
            if(white.TryGetValue(image,out bool answer))return answer;
            return white[image]=pixels[image].Bgra.Span.IndexOfAnyExcept((byte)255)<0;
        }
        private FxMaterial ResidentMaterial(Tag[] p){
            var sets=p.Where(t=>t.Name=="UvSt").ToArray();
            Need(sets.Length is >0 and <=4&&sets.Length==N(p,"UvSN"),"UV 分组");
            foreach(string name in new[]{"TN","TR","TP"})if(p.Any(t=>t.Name==name))Zero(Sub(p,name),"bEna");
            FxUv[] uv=[FxUv.Plain,FxUv.Plain,FxUv.Plain,FxUv.Plain];
            int[] map=[-1,-1,-1,-1],imagesBySlot=[-1,-1,-1,-1];
            var stages=new List<(int Number,Tag[] Data)>();
            for(int n=0;n<4;n++){
                string name="TC"+(n+1);
                if(!p.Any(t=>t.Name==name))continue;
                var stage=Sub(p,name);
                int enabled=N(stage,"bEna");
                if(enabled==0)continue;
                Need(enabled==1,"颜色贴图开关");
                Allow(stage,"bEna","bC2A","bUSC","bPFC","UvSN","TFT","TBUT","TBVT","TCCT","TCAT",n==0?"TLst":"TxNo");
                Zero(stage,"bC2A","bUSC","bPFC");
                int blend=N(stage,"TCCT"),alpha=N(stage,"TCAT");
                Need(blend is 0 or 1&&(n==0?alpha==blend:alpha==0),"颜色混合模式");
                Need(n!=0||One(stage,"TLst").Size==1,"帧动画贴图");
                stages.Add((n,stage));
            }
            Need(stages.Count>0&&stages[0].Number==0,"主颜色层");
            // An opaque white multiply is exactly the identity. Remove it
            // only after checking every decoded texel, never by file name.
            int modes=0;
            if(stages.Count==4){
                int index=Index(stages[0].Data,"TLst"),first=Image(index);
                Need(halfMaps?.Contains(paths[index])!=true,"半浮点颜色层");
                if(White(first)&&N(stages[1].Data,"TCCT")==0)stages.RemoveAt(0);
                else{
                    // Without distortion its SRV and UV transform are free.
                    // Bit 23 is still exact in the float material register.
                    Need(extended&&(!p.Any(t=>t.Name=="TD")||N(Sub(p,"TD"),"bEna")==0),"第四颜色层");
                    modes|=1<<23;
                }
            }
            for(int slot=0;slot<stages.Count;slot++){
                var (n,stage)=stages[slot];map[n]=slot;
                uv[slot]=StageUv(sets,stage,slot,ref modes,1024);
                if(slot!=0)modes|=N(stage,"TCCT")<<(8+slot);
                int index=Index(stage,n==0?"TLst":"TxNo");
                imagesBySlot[slot]=Image(index);
                Need(halfMaps?.Contains(paths[index])!=true,"半浮点颜色层");
            }
            FxKeys power=FxKeys.Zero;
            if(p.Any(t=>t.Name=="TD")){
                var distort=Sub(p,"TD");
                if(N(distort,"bEna")!=0){
                    Allow(distort,"bEna","bT1","bT2","bT3","bT4","UvSN","TFT","TBUT","TBVT","TxNo","DPow");
                    int targets=0;
                    for(int j=0;j<4;j++){
                        int flag=N(distort,"bT"+(j+1));
                        Need(flag is 0 or 1,"扰动目标");
                        if(flag==1&&map[j]>=0)targets|=1<<map[j];
                    }
                    Need(N(distort,"bEna")==1&&targets!=0,"贴图扰动");
                    modes|=targets<<16;
                    uv[3]=StageUv(sets,distort,3,ref modes,1024);
                    int index=N(distort,"TxNo");
                    imagesBySlot[3]=Image(index);
                    if(halfMaps?.Contains(paths[index])==true)modes|=1<<20;
                    power=Key(distort,"DPow",limit:128);
                }
            }
            return new(imagesBySlot[0],imagesBySlot[1],imagesBySlot[2],imagesBySlot[3],modes,power,uv,
                N(p,"DsSp")==1?softRange:0);
        }
    }
}
