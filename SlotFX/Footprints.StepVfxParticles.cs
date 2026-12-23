namespace SlotFX.Core;

internal static partial class Avfx
{
    private sealed partial class FootReader
    {
        private int maxTick=16384,maxVertices=16384,maxCoordinate=16;
        private int U16(int at)=>BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(at));
        private float HalfAt(int at){
            float f=(float)BinaryPrimitives.ReadHalfLittleEndian(raw.AsSpan(at));
            Need(float.IsFinite(f)&&MathF.Abs(f)<=maxCoordinate,"模型坐标");
            return f;
        }
        private FxKeys Key(Tag[] group,string key,FxKeys? fallback=null,float limit=65536,float? fixedValue=null){
            if(fallback!=null&&!group.Any(t=>t.Name==key))return fallback;
            var ch=Sub(group,key);
            Allow(ch,"KeyC","BvPr","BvPo","RanT","Keys");
            int n=N(ch,"KeyC"),after=N(ch,"BvPo");
            var data=One(ch,"Keys");
            Need(n is >=1 and <=118&&N(ch,"BvPr")==0&&after is 0 or 1&&data.Size==16*n,key);
            if(ch.Any(t=>t.Name=="RanT"))Zero(ch,"RanT");
            int[] times=new int[n];Vector3[] values=new Vector3[n];bool[] step=new bool[n];
            for(int i=0;i<n;i++){
                int p=data.At+i*16,t=U16(p),mode=U16(p+2);
                Need(t<=maxTick&&(i==0||t>times[i-1])&&mode is 1 or 2,key);
                times[i]=t;step[i]=mode==2;
                var v=key=="RGB"?new Vector3(Float(p+4),Float(p+8),Float(p+12)):new Vector3(Float(p+12));
                Need(MathF.Abs(v.X)<=limit&&MathF.Abs(v.Y)<=limit&&MathF.Abs(v.Z)<=limit,key);
                if(fixedValue is {} constant)Need(v==new Vector3(constant),key);
                values[i]=v;
            }
            Need(after==0||times[^1]>0,key);
            return new(times,values,step,after==1);
        }
        private void Unit(Tag[] group,string key,bool optional=false)=>
            Key(group,key,optional?FxKeys.One:null,fixedValue:1);

        private FxVector Channels(Tag[] p,string label){
            var channels=Sub(p,label);
            Allow(channels,"ACT","ACTR","X","Y","Z");
            int kind=N(channels,"ACT");
            Need(N(channels,"ACTR")==0&&(kind==0||kind==1&&label=="Scl"),label);
            var def=label=="Scl"?FxKeys.One:FxKeys.Zero;
            int limit=label switch{"Scl"=>16,"Pos"=>8,_=>1024};
            var x=Key(channels,"X",def,limit);
            // AVFX uniform scale stores just the X curve. Using 1 for Y/Z
            // would squash a rising star as soon as the first key plays.
            if(kind==1){
                Need(channels.All(t=>t.Name is not ("Y" or "Z"))&&channels.Any(t=>t.Name=="X"),label);
                return new(x,x,x,FxKeys.Zero,FxKeys.Zero,FxKeys.Zero);
            }
            return new(x,Key(channels,"Y",def,limit),Key(channels,"Z",def,limit),FxKeys.Zero,FxKeys.Zero,FxKeys.Zero);
        }
        private int Mesh(int index){
            if(models.TryGetValue(index,out var existing))return existing;
            Need((uint)index<meshes.Length,"模型编号");
            var data=Rows(meshes[index]);
            Allow(data,"VDrw","VIdx");
            return DrawMesh(index,data);
        }
        private int DrawMesh(int index,Tag[] data){
            var draw=One(data,"VDrw");var faces=One(data,"VIdx");
            Need(draw.Size>0&&draw.Size%36==0&&draw.Size<=maxVertices*36&&faces.Size>0&&faces.Size%6==0&&
                faces.Size<=maxVertices*6,"模型数据");
            long original=draw.Size/36L*Vertex.Stride+faces.Size*2L;
            Need(extended||bytes+original<=64L<<20,"模型总量");
            var vertices=new Vertex[draw.Size/36];var indices=new uint[faces.Size/2];
            for(int i=0;i<vertices.Length;i++){
                int at=draw.At+i*36;
                vertices[i]=new Vertex{
                    Position=new(HalfAt(at),HalfAt(at+2),HalfAt(at+4)),
                    Normal=Vector3.UnitY,
                    Color=new Vector4(raw[at+16],raw[at+17],raw[at+18],raw[at+19])/255f,
                    UV=new(HalfAt(at+20),HalfAt(at+22))};
            }
            for(int i=0;i<indices.Length;i++){
                indices[i]=(uint)U16(faces.At+2*i);
                Need(indices[i]<vertices.Length,"三角形编号");
            }
            if(extended&&vertices.Length>=256)vertices=ShareResidentVertices(vertices,indices);
            bytes+=vertices.Length*(long)Vertex.Stride+indices.Length*4L;
            Need(bytes<=64L<<20,"模型总量");
            int id=geometry.Count;
            var surface=Surface.Plain with{Alpha=AlphaMode.Blend,DoubleSided=true,Unlit=true};
            geometry.Add(new(vertices,indices,surface,0,false));
            models.Add(index,id);
            return id;
        }
        private int Image(int index){
            Need((uint)index<paths.Length,"贴图编号");
            string path=paths[index];
            if(images.TryGetValue(path,out int prior))return prior;
            var image=texture(path);
            bytes+=image.Bgra.Length;
            Need(bytes<=64L<<20,"贴图总量");
            int id=pixels.Count;pixels.Add(image);images.Add(path,id);
            return id;
        }

        private FxUv StageUv(Tag[] sets,Tag[] stage,int slot,ref int modes,float scrollLimit){
            int id=N(stage,"UvSN"),u=N(stage,"TBUT"),v=N(stage,"TBVT");
            Need((uint)id<sets.Length&&u is 0 or 1&&v is 0 or 1&&N(stage,"TFT")==1,"UV 组或过滤模式");
            var set=Rows(sets[id]);
            Allow(set,"CUvT","Scl","Scr");Zero(set,"CUvT");
            var scale=Sub(set,"Scl");var scroll=Sub(set,"Scr");
            Allow(scale,"ACT","ACTR","X","Y");Allow(scroll,"ACT","ACTR","X","Y");
            Zero(scale,"ACT","ACTR");Zero(scroll,"ACT","ACTR");
            // Clamp each axis at the actual edge texel after UV animation.
            modes|=(1<<19)|(1<<slot)|(v<<(4+slot))|(u<<(12+slot));
            return new(Key(scale,"X",FxKeys.One,256),Key(scale,"Y",FxKeys.One,256),
                Key(scroll,"X",FxKeys.Zero,scrollLimit),Key(scroll,"Y",FxKeys.Zero,scrollLimit));
        }
        private FxMaterial Material(Tag[] p){
            var sets=p.Where(t=>t.Name=="UvSt").ToArray();
            Need(sets.Length is >0 and <=4&&sets.Length==N(p,"UvSN"),"UV 组数");
            foreach(string name in new[]{"TC4","TN","TR","TD","TP"})Zero(Sub(p,name),"bEna");
            FxUv[] uv=[FxUv.Plain,FxUv.Plain,FxUv.Plain,FxUv.Plain];
            int modes=0;
            int Stage(int slot,string name){
                var stage=Sub(p,name);
                int enabled=N(stage,"bEna");
                if(enabled==0)return -1;
                Allow(stage,"bEna","bC2A","bUSC","bPFC","UvSN","TFT","TBUT","TBVT","TCCT","TCAT",slot==0?"TLst":"TxNo");
                Zero(stage,"bC2A","bUSC","bPFC","TCAT");
                int blend=N(stage,"TCCT");
                Need(enabled==1&&(blend==0||slot!=0&&blend==1),name);
                Need(slot!=0||One(stage,"TLst").Size==1,"帧动画贴图");
                uv[slot]=StageUv(sets,stage,slot,ref modes,256);
                modes|=blend<<(8+slot);
                return Image(Index(stage,slot==0?"TLst":"TxNo"));
            }
            int primary=Stage(0,"TC1"),second=Stage(1,"TC2"),third=Stage(2,"TC3");
            Need(primary>=0,"主贴图");
            return new(primary,second,third,-1,modes,FxKeys.Zero,uv);
        }

        private FxPart Particle(int id){
            if(parts.TryGetValue(id,out var known))return known;
            Need((uint)id<particles.Length,"粒子编号");
            var p=Rows(particles[id]);
            Allow(p,"LpSt","LpEd","PrVT","RBDT","RoOT","CCOT","RMT","CulT","EnvT","DirT","UVPT","DwPr","DsDt",
                "DsDw","DsSp","Coll","bATM","bAFg","bNea","bFar","NeSt","NeEd","FaSt","FaEd","FaBP","UvSN","EvAR",
                "DlAR","LBAR","DpOf","bSCt","Life","ARs","Scl","Rot","Pos","Col","UvSt","Data","TC1","TC2","TC3",
                "TC4","TN","TR","TD","TP");
            Zero(p,"LpSt","LpEd","CCOT","CulT","EnvT","DirT","UVPT","DsDw","DsSp","bATM","bAFg","bNea","bFar",
                "FaBP","EvAR","DlAR","LBAR","DpOf","bSCt");
            Need(N(p,"PrVT")==5&&N(p,"RBDT") is 2 or 6&&N(p,"RMT") is 0 or 2&&N(p,"DsDt")==1&&N(p,"Coll")==-1,
                "模型粒子类型或混合方式");
            int order=N(p,"RoOT");
            Need(order==2||order==0&&Sub(p,"Rot").Count(t=>t.Name is "X" or "Y" or "Z")<=1,"旋转顺序");
            Unit(p,"ARs");
            var data=Sub(p,"Data");
            Allow(data,"MNRv","MNRt","MNRi","FrsT","DLT","PLT","bLgt","bShp","MdNo","FrC","FrRt","ColB","ColE");
            Zero(data,"MNRv","MNRt","MNRi","FrsT","DLT","PLT","bLgt","bShp");
            int mesh=Mesh(Index(data,"MdNo"));
            var color=Sub(p,"Col");
            Allow(color,"RGB","A","Bri");
            var part=new FxPart(id,mesh,Life(p),N(p,"RBDT")==6,N(p,"RMT")==2,
                Channels(p,"Pos"),Channels(p,"Rot"),Channels(p,"Scl"),Key(color,"RGB",limit:64),
                Key(color,"A",FxKeys.One,64),Key(color,"Bri",FxKeys.One,256),
                FxKeys.Zero,FxKeys.Zero,FxKeys.Zero,Material(p));
            parts.Add(id,part);
            return part;
        }
    }
}
