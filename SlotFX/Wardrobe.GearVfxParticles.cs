using SlotFX.Wardrobe;

namespace SlotFX.Core;

internal static partial class Avfx
{
    private sealed partial class FootReader
    {
        private GearCurve GearValues(Tag[] set,string name,GearCurve? fallback,float limit,bool additive=false,bool child=false){
            if(!set.Any(t=>t.Name==name))return fallback??throw new InvalidDataException("缺少曲线 "+name);
            var track=Sub(set,name);
            Allow(track,"KeyC","BvPr","BvPo","RanT","Keys");
            var keys=One(track,"Keys");
            int count=N(track,"KeyC"),tail=N(track,"BvPo");
            Need(count is >=0 and <=118&&keys.Size==count*16&&N(track,"BvPr") is 0 or 1 or 2&&tail is 0 or 1 or 2,name);
            int initial=track.Any(t=>t.Name=="RanT")?N(track,"RanT"):0;
            Need(initial==0||child&&initial is 1 or 2&&name is "XR" or "YR" or "ZR","随机曲线类型");
            if(count==0)return fallback??throw new InvalidDataException("空曲线 "+name);
            Need((bytes+=count*32L+128)<=GearVfx.MaxBytes,"装备光效曲线预算");
            var rows=new GearKey[count];
            for(int i=0;i<count;i++){
                int at=keys.At+16*i,time=U16(at),mode=U16(at+2);
                Need(time<=maxTick&&(i==0||time>rows[i-1].Tick)&&mode is 0 or 1 or 2,name);
                var x=Float(at+4);var y=Float(at+8);var z=Float(at+12);
                bool rgb=name=="RGB";
                if(rgb&&mode==0)mode=1;
                // The handles belong to the segment starting at this key.
                // The final key only supplies a value, never a segment.
                if(mode==0&&(!child||i+1<count))Need(x is >=0 and <=2&&y is >=0 and <=2,name);
                var v=rgb?new Vector3(x,y,z):new Vector3(z);
                Need(MathF.Abs(v.X)<=limit&&MathF.Abs(v.Y)<=limit&&MathF.Abs(v.Z)<=limit,name);
                rows[i]=new(time,mode,x,y,v);
            }
            Need(tail==0||count==1||rows[^1].Tick>0,name);
            Need(rows[0].Tick==0||N(track,"BvPr")==0,name);
            Need(tail!=2||count==1||rows[^1].Value==rows[0].Value||additive,"增量循环");
            return new(rows,tail){Initial=initial};
        }

        private GearVector GearAxes(Tag[] values,string name,bool random,bool child=false){
            var v=Sub(values,name);
            Allow(v,"ACT","ACTR","X","Y","Z","XR","YR","ZR");
            var baseline=name=="Scl"?GearCurve.One:GearCurve.Zero;
            int max=name=="Rot"?1024:64;
            static void Connect(int kind,ref GearCurve x,ref GearCurve y,ref GearCurve z){
                switch(kind){
                    case 0:break;
                    case 1:y=z=x;break;
                    case 2:y=x;break;
                    case 3:z=x;break;
                    case 4:x=z=y;break;
                    case 5:x=y;break;
                    case 6:z=y;break;
                    case 7:x=y=z;break;
                    case 8:x=z;break;
                    case 9:y=z;break;
                    default:throw new InvalidDataException("未知的轴关联");
                }
            }
            bool angular=name=="Rot";
            var x=GearValues(v,"X",baseline,max,angular,child);var y=GearValues(v,"Y",baseline,max,angular,child);
            var z=GearValues(v,"Z",baseline,max,angular,child);
            Connect(N(v,"ACT"),ref x,ref y,ref z);
            var rx=GearValues(v,"XR",GearCurve.Zero,max,child:child);var ry=GearValues(v,"YR",GearCurve.Zero,max,child:child);
            var rz=GearValues(v,"ZR",GearCurve.Zero,max,child:child);
            Connect(N(v,"ACTR"),ref rx,ref ry,ref rz);
            if(!random)Need(rx==GearCurve.Zero&&ry==GearCurve.Zero&&rz==GearCurve.Zero,"随机发射器");
            return new(x,y,z,rx,ry,rz,N(v,"ACTR"));
        }
        private GearMotion GearTransform(Tag[] fields,string axes,bool random,bool child=false){
            int order=N(fields,"CCOT"),rotate=N(fields,axes);
            Need(order is >=0 and <=5&&rotate is >=0 and <=5,"空间变换顺序");
            return new(GearAxes(fields,"Pos",random,child),GearAxes(fields,"Rot",random,child),GearAxes(fields,"Scl",random,child),rotate,order);
        }
        private GearPaint GearColor(Tag[] fields){
            var c=Sub(fields,"Col");Allow(c,"RGB","A","Bri","SclR","SclG","SclB","SclA");
            return new(GearValues(c,"RGB",GearCurve.One,128),GearValues(c,"A",GearCurve.One,64),
                GearValues(c,"Bri",GearCurve.One,256),GearValues(c,"SclR",GearCurve.One,16),
                GearValues(c,"SclG",GearCurve.One,16),GearValues(c,"SclB",GearCurve.One,16),
                GearValues(c,"SclA",GearCurve.One,16));
        }

        private GearLayer GearReadLayer(int id,GearState state,bool child){
            // Keep the nested-only profile separate even when both branches
            // reference the same asset in one AVFX.
            int key=child?~id:id;
            if(state.Layers.TryGetValue(key,out var found))return found;
            if(state.Unsupported.TryGetValue(key,out var reason))throw new InvalidDataException(reason);
            Need(state.Discarded<GearVfx.MaxBytes,"装备光效已跳过的资源超限");
            int beforeMesh=geometry.Count,beforeImage=pixels.Count;
            long before=bytes;
            try{
                var layer=GearParticle(id,state,child);
                state.Layers.Add(key,layer);return layer;
            }catch(InvalidDataException error){
                // Roll back live allocations, not the work already done.
                // Many distinct particle IDs may reference one broken mesh.
                state.Discarded+=Math.Max(0,bytes-before);
                state.Unsupported.Add(key,error.Message);
                geometry.RemoveRange(beforeMesh,geometry.Count-beforeMesh);
                pixels.RemoveRange(beforeImage,pixels.Count-beforeImage);
                foreach(int k in models.Keys)if(models[k]>=beforeMesh)models.Remove(k);
                foreach(string k in images.Keys)if(images[k]>=beforeImage)images.Remove(k);
                foreach(int k in state.Opaque.Keys)if(k>=beforeImage)state.Opaque.Remove(k);
                bytes=before;
                throw;
            }
        }
        private GearLayer GearParticle(int id,GearState state,bool child){
            var p=Rows(particles[id]);
            int kind=N(p,"PrVT"),basis=N(p,"RBDT"),mode=N(p,"RMT");
            if(child)Need(kind==13&&basis==2&&mode==10,"子发射器仅支持直挂发光模型");
            Need(kind is 1 or 5 or 8 or 13,"模型粒子类型 "+kind);
            Allow(p,"LpSt","LpEd","PrVT","RBDT","RoOT","CCOT","RMT","CulT","EnvT","DirT","UVPT","DwPr","DsDt",
                "DsDw","DsSp","Coll","bATM","bAFg","bNea","bFar","NeSt","NeEd","FaSt","FaEd","FaBP","UvSN","EvAR",
                "DlAR","LBAR","DpOf","bSCt","Life","ARs","Scl","Rot","Pos","Col","UvSt","Data","TC1","TC2","TC3",
                "TC4","TN","TR","TD","TP","bS11","DOTy","ShUT","ShR","ShT","UniV","HybV","bE24","Smpl");
            Need(N(p,"LpEd")==0&&N(p,"LpSt") is >=0 and <=65535,"粒子循环区间");
            Zero(p,"EnvT","DirT","UVPT","bNea","bFar","FaBP","EvAR","LBAR");
            if(kind==1)Need(basis==10&&mode==2&&GearFlag(p,"bSCt"),"星屑动画类型");
            else Need(!p.Any(t=>t.Name=="Smpl")&&N(p,"bSCt")==0&&basis is 2 or 5 or 6,"模型粒子朝向");
            foreach(var item in p)if(item.Name is "bS11" or "DOTy" or "ShUT" or "ShR" or "ShT" or "UniV" or "HybV" or "bE24")
                Need(Int(raw,item)==0,item.Name);
            Need((mode is 0 or 2||child&&mode==10)&&N(p,"DsDt")==1&&N(p,"Coll")==-1&&
                N(p,"DsSp") is 0 or 1&&N(p,"DsDw") is 0 or 1&&N(p,"CulT") is 0 or 3,"模型混合或朝向");
            if(mode==10)state.Skip("第 10 类发光模型按加法预览");
            if(GearFlag(p,"bAFg"))state.Skip("场景雾");
            if(GearFlag(p,"DsDw")||N(p,"DpOf")!=0)state.Skip("原生光效深度写入");
            if(N(p,"DlAR")!=0||GearFlag(p,"bATM"))state.Skip("场景光照或色调映射");
            Unit(p,"ARs");
            GearCurve? morph=null;
            int mesh;
            GearPowder? powder=null;
            if(kind==1){
                powder=ReadGearPowder(p);
                mesh=GearQuad();
            }else if(kind==8){
                Need(basis is 5 or 6&&!p.Any(t=>t.Name=="Data"),"非标准矩形粒子");
                mesh=GearQuad();
            }else if(kind==13){
                var data=Sub(p,"Data");
                Allow(data,"MNO");
                int index=N(data,"MNO");
                Need((uint)index<meshes.Length,"发光模型编号");
                mesh=child?GearLightMesh(index):Mesh(index);
            }else{
                var data=Sub(p,"Data");
                Allow(data,"MNRv","MNRt","MNRi","FrsT","DLT","PLT","bLgt","bShp","MdNo","FrC","FrRt","ColB","ColE","Moph");
                Zero(data,"MNRv","MNRt","MNRi","DLT","PLT","bLgt");
                if(N(data,"FrsT")!=0)state.Skip("相机菲涅尔");
                var numbers=One(data,"MdNo");
                if(GearFlag(data,"bShp")){
                    Need(numbers.Size is >=2 and <=4,"形变模型数量");
                    morph=GearValues(data,"Moph",null,numbers.Size-1);
                    mesh=GearMorph(numbers,state);
                }else{
                    Need(numbers.Size==1,"多模型序列");
                    mesh=Mesh(raw[numbers.At]);
                }
            }
            var motion=GearTransform(p,"RoOT",powder==null);var color=GearColor(p);
            int life=Life(p,true);
            var material=GearMaterial(p,state,out var uv,child);
            if(morph!=null){
                Need(material.Distort<0,"形变与扭曲同时使用");
                material=material with{Modes=material.Modes|GearVfx.MorphMode};
            }
            if(powder!=null){
                CheckPowderUv(powder,uv,material,pixels[material.Base]);
                state.Skip("星屑随机序列与重力积分独立计算");
            }
            return new(id,mesh,powder!=null||basis is 5 or 6,mode is 2 or 10,life,motion,color,material,morph,uv){Powder=powder};
        }

        // PrVT=8 explicitly requests a centered quad; this primitive has no
        // embedded mesh index. Its authored size, UVs and textures are still
        // read from the AVFX and its position must pass the socket checks.
        private int GearQuad(){
            if(models.TryGetValue(-1,out var found))return found;
            static Vertex Corner(float x,float y)=>new(){
                Position=new(x,y,0),Normal=Vector3.UnitZ,UV=new(x,-y),Color=Vector4.One};
            int index=geometry.Count;
            var surface=Surface.Plain with{Alpha=AlphaMode.Blend,DoubleSided=true,Unlit=true};
            geometry.Add(new([Corner(-.5f,-.5f),Corner(-.5f,.5f),Corner(.5f,.5f),Corner(.5f,-.5f)],
                [0,1,2,0,2,3],surface,0,false));
            models.Add(-1,index);bytes+=4*Vertex.Stride+24;
            return index;
        }
        private int GearMorph(Tag numbers,GearState state){
            // The four VDrw position streams share a single draw. The
            // renderer retains the first target's UV and topology. Report
            // differences, never interpolate unrelated vertex counts.
            var sources=new Geometry[numbers.Size];
            for(int i=0;i<sources.Length;i++){
                var next=geometry[Mesh(raw[numbers.At+i])];sources[i]=next;
                Need(next.Vertices.Length==sources[0].Vertices.Length&&next.Triangles.Length==sources[0].Triangles.Length,
                    "形变网格拓扑");
            }
            var baseMesh=sources[0];
            if(sources.Any(g=>!baseMesh.Triangles.AsSpan().SequenceEqual(g.Triangles)))state.Skip("形变沿用首帧三角形");
            bytes+=baseMesh.Vertices.Length*(long)Vertex.Stride+baseMesh.Triangles.Length*4L;
            Need(bytes<=GearVfx.MaxBytes,"形变网格总量");
            var vertices=baseMesh.Vertices.ToArray();
            int different=0;
            for(int i=0;i<vertices.Length;i++){
                ref var vertex=ref vertices[i];
                var b=sources[1].Vertices[i];var c=sources[Math.Min(sources.Length-1,2)].Vertices[i];
                var d=sources[^1].Vertices[i];
                if(vertex.UV!=b.UV||vertex.UV!=c.UV||vertex.UV!=d.UV)different++;
                Need(vertex.Color==b.Color&&vertex.Color==c.Color&&vertex.Color==d.Color,"形变顶点颜色");
                vertex.Normal=b.Position;vertex.Weights=new(c.Position,0);vertex.ExtraWeights=new(d.Position,0);
            }
            if(different>0)state.Skip("形变沿用首帧 UV");
            int index=geometry.Count;
            geometry.Add(baseMesh with{Vertices=vertices});return index;
        }

        private GearUvTrack GearUv(Tag[] sets,Tag[] stage,int slot,ref int modes,GearState state,bool child){
            int id=N(stage,"UvSN"),u=N(stage,"TBUT"),v=N(stage,"TBVT");
            Need((uint)id<sets.Length&&u is >=0 and <=2&&v is >=0 and <=2&&N(stage,"TFT") is >=0 and <=4,"装备光效 UV 采样");
            if(N(stage,"TFT")!=1)state.Skip("纹理过滤模式");
            var set=Rows(sets[id]);Allow(set,"CUvT","Scl","Scr","Rot");Zero(set,"CUvT");
            var angle=GearValues(set,"Rot",GearCurve.Zero,512);
            (GearCurve X,GearCurve Y,GearCurve RX,GearCurve RY,bool Linked) Pair(string name,GearCurve fallback){
                var pair=Sub(set,name);
                Allow(pair,"ACT","ACTR","X","Y","XR","YR");
                var x=GearValues(pair,"X",fallback,1024,name=="Scr"&&u==0);
                var y=GearValues(pair,"Y",fallback,1024,name=="Scr"&&v==0);
                var rx=GearValues(pair,"XR",GearCurve.Zero,32,child:child);
                var ry=GearValues(pair,"YR",GearCurve.Zero,32,child:child);
                int connect=N(pair,"ACT"),random=N(pair,"ACTR");
                Need(connect is 0 or 1 or 2&&random is 0 or 1 or 2,"UV 轴关联");
                return (connect==2?y:x,connect==1?x:y,random==2?ry:rx,random==1?rx:ry,random!=0);
            }
            var scale=Pair("Scl",GearCurve.One);var scroll=Pair("Scr",GearCurve.Zero);
            int mirror=(u==2?1<<slot:0)|(v==2?16<<slot:0);
            // Mirrored coordinates reach an exact texture edge at integer
            // UVs. Clamp there to avoid a bilinear seam on the wrap sampler.
            modes|=(1<<19)|(1<<slot)|(v==0?0:16<<slot)|(u==0?0:4096<<slot);
            if(mirror!=0||angle!=GearCurve.Zero)modes|=1<<22;
            return new(scale.X,scale.Y,scroll.X,scroll.Y,scale.RX,scale.RY,scroll.RX,scroll.RY,scale.Linked,scroll.Linked,angle,mirror);
        }
        private int GearMask(int index,bool additive,GearState state){
            // The additive shader already converts channel energy to
            // coverage. Applying the same mask twice would square the glow.
            if(additive)return index;
            string key="mask:"+index;
            if(images.TryGetValue(key,out var cached))return cached;
            var source=pixels[index];var span=source.Bgra.Span;
            Need((bytes+=span.Length)<=GearVfx.MaxBytes&&pixels.Count<64,"装备光效蒙版预算");
            var mask=new byte[span.Length];bool colored=false;
            for(int i=0;i<span.Length;i+=4){
                if((i&65535)==0)token.ThrowIfCancellationRequested();
                int b=span[i],g=span[i+1],r=span[i+2],peak=Math.Max(b,Math.Max(g,r));
                colored|=b!=r||g!=r;
                if(peak==0||b==r&&g==r)mask[i]=mask[i+1]=mask[i+2]=255;
                else{
                    mask[i]=(byte)(255*b/peak);mask[i+1]=(byte)(255*g/peak);mask[i+2]=(byte)(255*r/peak);
                }
                mask[i+3]=(byte)((peak*span[i+3]+127)/255);
            }
            if(colored)state.Skip("彩色蒙版按亮度保留原色");
            int result=pixels.Count;
            pixels.Add(new(source.Width,source.Height,mask));images.Add(key,result);return result;
        }
        private FxMaterial GearMaterial(Tag[] p,GearState state,out GearUvTrack[] tracks,bool child){
            var sets=p.Where(t=>t.Name=="UvSt").ToArray();
            Need(sets.Length is >=1 and <=4&&sets.Length==N(p,"UvSN"),"装备光效 UV 数量");
            foreach(string label in new[]{"TC4","TN","TR","TP"})
                if(p.Any(t=>t.Name==label))Zero(Sub(p,label),"bEna");
            int modes=0;
            GearUvTrack[] uv=[GearUvTrack.Plain,GearUvTrack.Plain,GearUvTrack.Plain,GearUvTrack.Plain];tracks=uv;
            int Stage(string label,int slot){
                if(!p.Any(t=>t.Name==label))return -1;
                var stage=Sub(p,label);
                if(!GearFlag(stage,"bEna"))return -1;
                Allow(stage,"bEna","bC2A","bUSC","bPFC","UvSN","TFT","TBUT","TBVT","TCCT","TCAT","bUOS",
                    slot==0?"TLst":"TxNo");
                Zero(stage,"bUSC","bPFC");
                Need(!GearFlag(stage,"bUOS",true),"额外 UV 偏移");
                int blend=N(stage,"TCCT"),alpha=N(stage,"TCAT");
                Need(blend is 0 or 1&&(slot==0?alpha is 0 or 1:alpha is 0 or 3),"装备光效颜色混合");
                if(slot==0)Need(One(stage,"TLst").Size==1,"帧动画贴图");
                uv[slot]=GearUv(sets,stage,slot,ref modes,state,child);
                if(slot!=0)modes|=blend<<(8+slot);
                int index=Index(stage,slot==0?"TLst":"TxNo");
                int image=Image(index);
                Need(halfMaps?.Contains(paths[index])!=true,"半浮点颜色贴图");
                if(GearFlag(stage,"bC2A"))image=GearMask(image,N(p,"RMT") is 2 or 10,state);
                if(alpha==3){
                    if(!state.Opaque.TryGetValue(image,out bool opaque)){
                        var data=pixels[image].Bgra.Span;
                        opaque=true;
                        for(int i=3;i<data.Length;i+=4){
                            if((i&65535)==3)token.ThrowIfCancellationRequested();
                            if(data[i]!=255){opaque=false;break;}
                        }
                        state.Opaque.Add(image,opaque);
                    }
                    Need(opaque,"附加贴图透明度");
                }
                return image;
            }
            int primary=Stage("TC1",0);Need(primary>=0,"装备光效主贴图");
            int second=Stage("TC2",1),third=Stage("TC3",2),distort=-1;
            var power=FxKeys.Zero;
            if(p.Any(t=>t.Name=="TD")){
                var stage=Sub(p,"TD");
                if(GearFlag(stage,"bEna")){
                    Allow(stage,"bEna","bT1","bT2","bT3","bT4","UvSN","TFT","TBUT","TBVT","TxNo","DPow");
                    int targets=0;
                    for(int i=0;i<4;i++)if(GearFlag(stage,"bT"+(i+1)))targets|=1<<i;
                    Need(targets>0&&(targets&modes)==targets,"扰动目标");
                    modes|=targets<<16;
                    uv[3]=GearUv(sets,stage,3,ref modes,state,child);
                    int index=Index(stage,"TxNo");distort=Image(index);
                    if(halfMaps?.Contains(paths[index])==true){
                        Need(uv[3].Mirror==0,"半浮点贴图镜像");modes|=1<<20;
                    }
                    // Several legacy exporters mark single keys as looping.
                    // Their one key at frame 0 is constant, never a modulo-0.
                    power=N(Sub(stage,"DPow"),"KeyC")==1?
                        FxKeys.Constant(GearValues(stage,"DPow",null,128).Value(0)):Key(stage,"DPow",limit:128);
                }
            }
            float fade=GearFlag(p,"DsSp")?softRange:0;
            Need(fade is >=0 and <=16,"软粒子距离");
            return new(primary,second,third,distort,modes,power,[FxUv.Plain,FxUv.Plain,FxUv.Plain,FxUv.Plain],fade);
        }
    }
}

