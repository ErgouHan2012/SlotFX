namespace SlotFX.Core;

// A bounded reader for the flat, bone-bound model emitters supported by Studio.
// The active ambient timeline is still played by the game. Only explicitly
// disabled items on the named model binders enter the mesh renderer.
internal static partial class Avfx
{
    internal static BoneProgram ReadBones(byte[] raw,int period,IEnumerable<int> requested,
        Func<string,byte[]>? texture=null){
        var tex=Check(raw);
        var root=Tags(raw,8,raw.Length-8);
        static void Guard(bool ok,string message){
            if(!ok)throw new InvalidDataException("原骨骼光效 · "+message);
        }
        Tag[] Rows(Tag t)=>Tags(raw,t.At,t.Size);
        Tag One(Tag[] tags,string name){
            var hit=tags.LastOrDefault(t=>t.Name==name);
            Guard(hit.Name!=null,"缺少 "+name);
            return hit;
        }
        Tag[] Sub(Tag[] tags,string name)=>Rows(One(tags,name));
        int N(Tag[] tags,string name)=>Field(raw,tags,name);
        int N16(int at)=>BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(at));
        float Float(int at){
            float v=BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(at));
            Guard(float.IsFinite(v)&&Math.Abs(v)<1e6f,"曲线数值越界");
            return v;
        }
        float HalfAt(int at){
            float v=(float)BinaryPrimitives.ReadHalfLittleEndian(raw.AsSpan(at));
            Guard(float.IsFinite(v)&&Math.Abs(v)<1000,"模型坐标越界");
            return v;
        }
        FxKeys Key(Tag[] tags,string label,FxKeys? fallback=null){
            var field=tags.LastOrDefault(x=>x.Name==label);
            if(field.Name==null)return fallback??throw new InvalidDataException("缺少粒子通道 "+label);
            var t=Rows(field);
            int count=N(t,"KeyC"), behavior=N(t,"BvPo");
            var bytes=One(t,"Keys");
            Guard(count>=1&&count<=118&&bytes.Size==count*16&&behavior is 0 or 1,"无效的关键帧 "+label);
            var ticks=new int[count];var values=new Vector3[count];var step=new bool[count];
            for(int i=0;i<count;i++){
                int p=bytes.At+16*i;
                ticks[i]=N16(p);
                int mode=N16(p+2);
                Guard((i==0||ticks[i]>ticks[i-1])&&mode is 1 or 2&&ticks[i]<=16384,"关键帧顺序或插值模式错误 "+label);
                step[i]=mode==2;
                values[i]=label=="RGB"?new(Float(p+4),Float(p+8),Float(p+12)):new(Float(p+12));
            }
            Guard(behavior==0||ticks[^1]>0,"循环长度为零");
            return new(ticks,values,step,behavior==1);
        }
        FxVector Channels(Tag[] tags,string kind){
            var v=Sub(tags,kind);
            FxKeys fallback=kind=="Scl"?FxKeys.One:FxKeys.Zero;
            return new(Key(v,"X",fallback),Key(v,"Y",fallback),Key(v,"Z",fallback),
                       Key(v,"XR",FxKeys.Zero),Key(v,"YR",FxKeys.Zero),Key(v,"ZR",FxKeys.Zero));
        }
        var binders=root.Where(t=>t.Name=="Bind").ToArray();
        var sources=root.Where(t=>t.Name=="Emit").ToArray();
        var particles=root.Where(t=>t.Name=="Ptcl").ToArray();
        var models=root.Where(t=>t.Name=="Modl").ToArray();
        var timeline=Rows(root.First(t=>t.Name=="TmLn"));
        var ids=requested.ToArray();
        Guard(ids.Length is >0 and <=11&&period is >=3 and <=4095&&
            ids.Distinct().Count()==ids.Length&&ids.Length+1==binders.Length,"挂点清单或周期不符");
        int range=period*2,total=0,emitterCount=0;
        var heat=new int[range+1];var triangleCounts=new int[range+1];
        var definitions=new Dictionary<int,FxPart>();
        var geometries=new List<Geometry>();
        var geometryIds=new Dictionary<int,int>();
        var images=new List<RawPixels>();
        var imageIds=new Dictionary<string,int>(StringComparer.Ordinal);
        var channels=ids.ToDictionary(k=>k,_=>new List<FxBurst>());
        long bytesUsed=0;
        int Image(int idx){
            Guard((uint)idx<tex.Length,"贴图索引错误");
            var path=tex[idx];
            if(imageIds.TryGetValue(path,out int existing))return existing;
            Guard(path.StartsWith(PenFormat.Short,StringComparison.Ordinal)&&images.Count<48,"贴图必须来自本作品");
            RawPixels pixels=default;
            if(texture!=null){
                var data=texture(path);
                Guard(data.Length>80&&data.Length<=24*1024*1024&&BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4))==PenFormat.Bgra,
                    "光效贴图必须为 BGRA8");
                int width=RigAtlas.Read16(data,8),height=RigAtlas.Read16(data,10);
                Guard(width is >0 and <=4096&&height is >0 and <=4096&&RigAtlas.Read16(data,12)==1&&
                      BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(28))==80&&data.Length>=80+width*height*4,
                      "光效贴图尺寸错误");
                bytesUsed+=data.Length;
                Guard(bytesUsed<=96L*1024*1024,"贴图组超出 96 MiB");
                pixels=new(width,height,data.AsMemory(80,width*height*4));
            }
            int number=images.Count;
            images.Add(pixels);imageIds[path]=number;
            return number;
        }
        int Mesh(int idx){
            Guard((uint)idx<models.Length,"模型索引错误");
            if(geometryIds.TryGetValue(idx,out int result))return result;
            var chunks=Rows(models[idx]);
            var points=One(chunks,"VDrw");var index=One(chunks,"VIdx");
            Guard(points.Size%36==0&&points.Size is >0 and <=36*16384&&index.Size%6==0&&index.Size is >0 and <=6*16384,
                  "不支持的模型数据");
            var vertices=new Vertex[points.Size/36];var faces=new uint[index.Size/2];
            for(int i=0;i<vertices.Length;i++){
                int p=points.At+36*i;
                vertices[i]=new Vertex{Position=new(HalfAt(p),HalfAt(p+2),HalfAt(p+4)),Normal=Vector3.UnitZ,
                    Color=new Vector4(raw[p+16],raw[p+17],raw[p+18],raw[p+19])/255f,
                    UV=new(HalfAt(p+20),HalfAt(p+22))};
            }
            for(int i=0;i<faces.Length;i++){
                faces[i]=(uint)N16(index.At+2*i);
                Guard(faces[i]<vertices.Length,"三角形索引越界");
            }
            bytesUsed+=vertices.LongLength*Vertex.Stride+faces.LongLength*4;
            Guard(bytesUsed<=96L*1024*1024,"粒子资源过大");
            result=geometries.Count;
            geometries.Add(new(vertices,faces,new(Vector4.One,Vector3.Zero,-1,AlphaMode.Blend,0,true,true),0,false));
            geometryIds[idx]=result;
            return result;
        }
        FxMaterial Material(Tag[] p){
            var slots=p.Where(v=>v.Name=="UvSt").ToArray();
            var uv=new[]{FxUv.Plain,FxUv.Plain,FxUv.Plain,FxUv.Plain};
            int modes=0;var power=FxKeys.Zero;
            int Stage(int slot,string label){
                var d=Sub(p,label);
                if(N(d,"bEna")==0)return -1;
                int which=N(d,"UvSN");
                Guard((uint)which<slots.Length&&which<4&&N(d,"TBUT")==0&&N(d,"TBVT") is 0 or 1,"不支持的 UV 组");
                var layout=Rows(slots[which]);
                var scale=Sub(layout,"Scl");var scroll=Sub(layout,"Scr");
                Guard(N(layout,"CUvT")==0,"不支持的 UV 坐标系");
                uv[slot]=new(Key(scale,"X",FxKeys.One),Key(scale,"Y",FxKeys.One),Key(scroll,"X",FxKeys.Zero),Key(scroll,"Y",FxKeys.Zero));
                modes|=1<<slot;
                modes|=N(d,"TBVT")<<(4+slot);
                if(label=="TD"){
                    Guard(N(d,"bT1")==1&&N(d,"bT2")==0&&N(d,"bT3")==1,"未知扰动目标");
                    power=Key(d,"DPow");
                }else if(slot!=0){
                    Guard(N(d,"TCCT") is 0 or 1&&N(d,"TCAT")==0,"未知的颜色叠加方式");
                    modes|=N(d,"TCCT")<<(8+slot);
                }
                var tag=One(d,slot==0?"TLst":"TxNo");
                int index=tag.Size==1?raw[tag.At]:Int(raw,tag);
                return Image(index);
            }
            int a=Stage(0,"TC1"),b=Stage(1,"TC2"),c=Stage(2,"TC3"),d=Stage(3,"TD");
            Guard(a>=0,"缺少主贴图");
            return new(a,b,c,d,modes,power,uv);
        }
        FxPart Part(int id){
            if(definitions.TryGetValue(id,out var v))return v;
            Guard((uint)id<particles.Length&&definitions.Count<64,"粒子引用超限");
            var p=Rows(particles[id]);var data=Sub(p,"Data");var model=One(data,"MdNo");
            var life=Sub(p,"Life");float duration=Float(One(life,"Val").At);
            Guard(N(p,"PrVT")==5&&N(p,"RBDT") is 2 or 6&&N(p,"RoOT")==2&&N(p,"CCOT")==0&&
                N(p,"RMT") is 0 or 2&&model.Size==1&&duration>=1&&duration<=range&&N(life,"Type")==0&&
                N(life,"ValR")==0&&N(p,"LpSt")==0&&N(p,"LpEd")==0,"需要单模型粒子、固定寿命和支持的混合模式");
            var color=Sub(p,"Col");
            var part=new FxPart(id,Mesh(raw[model.At]),(int)MathF.Round(duration),N(p,"RBDT")==6,N(p,"RMT")==2,
                Channels(p,"Pos"),Channels(p,"Rot"),Channels(p,"Scl"),Key(color,"RGB"),Key(color,"A",FxKeys.One),
                Key(color,"Bri",FxKeys.One),Key(color,"RanR",FxKeys.Zero),Key(color,"RanG",FxKeys.Zero),Key(color,"RanB",FxKeys.Zero),Material(p));
            definitions.Add(id,part);
            return part;
        }
        var bound=new int[binders.Length];
        for(int i=0;i<bound.Length;i++){
            var b=Rows(binders[i]);var props=Sub(b,"PrpS");
            int point=N(props,"BPID");
            Guard(N(b,"BnVr")==0&&N(b,"Life")==-1&&N(props,"BPT")==0&&N(props,"GenD")==0&&N(props,"bRng")==0&&
                (i==0?point==0&&N(props,"BPTP")==0:N(props,"BPTP")==3&&channels.ContainsKey(point)),"道具绑定超出支持范围");
            Guard(Sub(props,"Pos").All(t=>t.Name is "ACT" or "ACTR"&&Int(raw,t)==0),"道具挂点已有额外位移");
            bound[i]=point;
        }
        Guard(bound.Distinct().Count()==bound.Length,"重复的挂点编号");
        var seen=new HashSet<int>();
        foreach(var row in timeline.Where(v=>v.Name=="Item")){
            var item=Rows(row);
            int binder=N(item,"BdNo"),emitter=N(item,"EmNo"),start=N(item,"StTm");
            Guard((uint)binder<bound.Length&&(uint)emitter<sources.Length&&seen.Add(emitter)&&start>=0&&start<period&&N(item,"EdTm")==-1,
                "发射时序重复或无效");
            if(binder==0){Guard(N(item,"bEna")!=0,"角色光效未启用");continue;}
            Guard(N(item,"bEna")==0,"同一挂点不能重复交给原生角色层");
            var e=Rows(sources[emitter]);
            Guard(N(e,"EmCn")==0&&N(e,"EfNo")==-1&&N(e,"LpSt")==0&&N(e,"LpEd")==0&&N(e,"EVT")==0&&
                Float(One(Sub(e,"Life"),"Val").At)==-1,"未知的发射器类型或独立循环");
            foreach(string tag in new[]{"Pos","Rot","Scl"})
                Guard(Sub(e,tag).All(x=>(x.Name is "ACT" or "ACTR")&&Int(raw,x)==0),"发射器含额外位置或变换曲线");
            var count=Key(e,"CrC");var interval=Key(e,"CrI");
            var channel=channels[bound[binder]];emitterCount++;
            var children=e.Where(t=>t.Name=="ItPr").Select(Rows).ToArray();
            int calls=0;
            for(int tick=0;tick<range;){
                int step=(int)MathF.Round(interval.Value(tick)),copies=(int)MathF.Round(count.Value(tick));
                Guard(++calls<=4096&&step>=1&&step<=range&&copies is 0 or 1,"无法解析的发射间隔");
                if(copies!=0)foreach(var child in children){
                    if(N(child,"bEnb")==0)continue;
                    int delay=N(child,"GenD"),reps=N(child,"CrCn"),influence=N(child,"PICd");
                    Guard(delay>=0&&delay<range&&reps is >=1 and <=32&&influence is 2 or 3&&N(child,"CrTm")==0&&
                        N(child,"StFr")==0&&N(child,"PrLk")==-1&&N(child,"CrPr")==100&&N(child,"OvrR")==0,
                        "粒子需要有界的数量、生成延迟及继承模式");
                    var part=Part(N(child,"TgtB"));
                    int life=N(child,"bOvr")==0?part.Lifetime:N(child,"OvrV");
                    Guard(life>=1&&life<=range&&total+reps<=20000,"粒子寿命或发射数量超出预算");
                    int first=start+tick+delay,at=first%range;
                    int tris=geometries[part.Mesh].Triangles.Length/3*reps;
                    void Span(int lo,int hi){
                        heat[lo]+=reps;heat[hi]-=reps;
                        triangleCounts[lo]+=tris;triangleCounts[hi]-=tris;
                    }
                    Span(at,Math.Min(range,at+life));
                    if(at+life>range)Span(0,at+life-range);
                    for(int k=0;k<reps;k++)channel.Add(new(at,first,life,++total,influence==2,part));
                }
                tick+=step;
                Guard(tick<=range,"发射周期未闭合");
            }
        }
        int peak=0,active=0,triangles=0;
        for(int i=0;i<range;i++){
            active+=heat[i];triangles+=triangleCounts[i];
            peak=Math.Max(peak,active);
            Guard(active<=2048&&triangles<=80000,"同时显示的骨骼粒子超出预算");
        }
        Guard(seen.Count==sources.Length&&channels.All(x=>x.Value.Count!=0),"挂点组不完整");
        var rig=new Rig([new Node("attachment",-1,Vector3.One,Quaternion.Identity,Vector3.Zero,null)],
            [0],[],geometries.ToArray(),[],[],[]){Pixels=images.ToArray()};
        return new(rig,range,channels.ToDictionary(v=>v.Key,v=>v.Value.ToArray()),emitterCount,definitions.Count,
            peak,bytesUsed+total*40L+definitions.Count*131072L);
    }
}
