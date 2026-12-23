using SlotFX.Wardrobe;

namespace SlotFX.Core;

internal static partial class Avfx
{
    // Ordinary equipment can legitimately use references that the native
    // SlotFX path rejects (weapon ATEX, empty targets and trigger clips).
    // This is a separate, read-only compiler; its output never reaches the
    // native effect APIs. The preflight for native playback remains strict.
    internal static GearVfx? ReadGear(byte[] raw,GearVfxAssets assets,int race,CancellationToken token,out string reason){
        token.ThrowIfCancellationRequested();
        if(raw.Length is <16 or >12<<20)throw new InvalidDataException("装备光效长度无效");
        var top=Tags(raw,0,raw.Length);
        if(top.Length!=1||top[0].Name!="AVFX"||top[0].Size!=raw.Length-8)
            throw new InvalidDataException("装备光效文件头无效");
        var root=Tags(raw,8,raw.Length-8);
        foreach(var (name,entry,limit) in new[]{("ScCn","Schd",1),("TlCn","TmLn",48),("BdCn","Bind",32),
            ("EmCn","Emit",31),("PrCn","Ptcl",127),("TxCn","Tex",127),("MdCn","Modl",127),("EfCn","Efct",16)}){
            int n=root.Count(t=>t.Name==entry);
            if(n>limit||root.Count(t=>t.Name==name)!=1||Field(raw,root,name)!=n)
                throw new InvalidDataException("装备光效资源数量异常 "+entry);
        }
        string[] paths=root.Where(t=>t.Name=="Tex").Select(t=>{
            if(t.Size is <2 or >196)throw new InvalidDataException("装备光效贴图路径过长");
            var path=Encoding.ASCII.GetString(raw,t.At,t.Size).TrimEnd('\0').ToLowerInvariant();
            if(!GearVfx.Texture(path))throw new InvalidDataException("装备光效引用了无效贴图路径");
            return path;
        }).ToArray();
        var reader=new FootReader(raw,paths,assets.Image,token);
        return reader.Gear(root,assets,race,out reason);
    }

    private sealed partial class FootReader
    {
        private readonly record struct GearPoint(GearSocket Socket,bool Scaled);
        private readonly record struct GearStart(int Emitter,int Point,int Tick,int End);
        private sealed class GearState
        {
            internal readonly List<GearCue> Cues=[];
            internal readonly List<string> Missed=[];
            internal readonly Dictionary<int,GearLayer> Layers=[];
            internal readonly Dictionary<int,string> Unsupported=[];
            internal readonly Dictionary<int,bool> Opaque=[];
            internal long Discarded;
            internal int Peak,Triangles;
            internal float Scale=1;
            internal Vector4 Tint=Vector4.One;
            internal void Skip(string why){
                if(Missed.Count<6&&!Missed.Contains(why))Missed.Add(why);
            }
        }

        private Tag[] GearRow(Tag tag,string first,params ReadOnlySpan<string> keys){
            // Old writers serialize each row as all preceding rows followed
            // by the current one. Scalars can be 1 or 4 bytes long.
            var fields=Rows(tag);int start=Array.FindLastIndex(fields,t=>t.Name==first);
            Need(start>=0&&fields.Length-start<=keys.Length&&fields.Length<=64*keys.Length,first);
            var tail=fields[start..];Allow(tail,keys);
            Need(tail.All(t=>t.Size is 1 or 4)&&tail.Select(t=>t.Name).Distinct().Count()==tail.Length,first);
            return tail;
        }
        private bool GearFlag(Tag[] fields,string label,bool optional=false){
            if(optional&&!fields.Any(t=>t.Name==label))return false;
            int v=Index(fields,label);
            Need(v is 0 or 1 or 255,label);
            return v!=0;
        }
        private float GearFloat(Tag[] fields,string label){
            var t=One(fields,label);Need(t.Size==4,label);return Float(t.At);
        }
        private GearStart[] GearStarts(Tag[] root,GearState state){
            var schedule=Sub(root,"Schd");
            Allow(schedule,"Item","ItCn","TrCn","Trgr");
            var timelines=root.Where(t=>t.Name=="TmLn").ToArray();
            int sources=N(root,"EmCn"),count=N(root,"BdCn");
            int actions=schedule.Count(t=>t.Name=="Item"),triggers=schedule.Count(t=>t.Name=="Trgr");
            Need(actions is >=1 and <=16&&N(schedule,"ItCn")==actions&&triggers<=16&&
                (triggers==0&&!schedule.Any(t=>t.Name=="TrCn")||N(schedule,"TrCn")==triggers),"调度数量");
            var events=new List<GearStart>();
            foreach(var action in schedule.Where(t=>t.Name is "Item" or "Trgr")){
                var a=GearRow(action,"bEna","bEna","StTm","TlNo");
                int index=N(a,"TlNo"),offset=N(a,"StTm");
                Need(index>=-1&&index<timelines.Length&&offset is >=0 and <=16384,"时间轴编号或时间");
                if(index<0||!GearFlag(a,"bEna"))continue;
                var line=Rows(timelines[index]);
                Allow(line,"LpSt","LpEd","BnNo","TICn","CpCn","Item","Clip");
                int items=line.Count(t=>t.Name=="Item"),clips=line.Count(t=>t.Name=="Clip");
                Need(items<=64&&N(line,"TICn")==items&&clips<=32&&N(line,"CpCn")==clips,"时间轴条数");
                if(action.Name=="Trgr"){
                    // Secondary schedules are event-driven. Playing them as
                    // extra independent resident layers changes the design.
                    foreach(var tag in line.Where(t=>t.Name=="Item"))
                        if(Field(raw,Rows(tag),"EmNo")>=0){state.Skip("条件触发时间轴");break;}
                    continue;
                }
                if(N(line,"LpSt")!=0||N(line,"LpEd")!=0){state.Skip("循环时间轴");continue;}
                int fallback=N(line,"BnNo");
                Need(fallback>=-1&&fallback<count,"时间轴默认挂点");
                foreach(var tag in line.Where(t=>t.Name=="Item")){
                    var row=GearRow(tag,"bEna","bEna","StTm","EdTm","BdNo","EmNo","EfNo","Plfm","ClNo");
                    int emitter=N(row,"EmNo"),point=N(row,"BdNo"),start=N(row,"StTm"),end=N(row,"EdTm");
                    Need(emitter>=-1&&emitter<sources&&point>=-2&&point<count&&N(row,"EfNo")==-1&&
                        start is >=0 and <=16384&&(end==-1||end>start&&end<=65535),"时间轴引用或时长");
                    if(!GearFlag(row,"bEna"))continue;
                    if(emitter<0||point==-2||row.Any(t=>t.Name=="ClNo"&&Int(raw,t)>=0)){
                        state.Skip("触发片段");continue;
                    }
                    if(N(row,"Plfm")!=0){state.Skip("受平台限制的发射器");continue;}
                    if(point==-1)point=fallback;
                    Need(events.Count<64,"发射器实例数");
                    events.Add(new(emitter,point,start+offset,end<0?int.MaxValue:end-start));
                }
            }
            return events.ToArray();
        }
        private GearPoint GearAnchor(Tag tag,GearVfxAssets assets){
            var bind=Rows(tag);
            Allow(bind,"bStG","bVSc","bVSb","bVSd","bVSi","bTSc","bTSd","bTSi","bFTO","bDSE","bATS",
                "bIFY","bBET","Life","RoTp","BnVr","PrpS","Data");
            Zero(bind,"RoTp","BnVr");
            Need(N(bind,"Life")==-1&&!GearFlag(bind,"bDSE")&&!GearFlag(bind,"bATS")&&
                !GearFlag(bind,"bIFY",true)&&!GearFlag(bind,"bBET",true),"绑定器变换");
            var source=Sub(bind,"PrpS");
            Allow(source,"BPT","BPTP","Name","BPID","GenD","CoUF","bRng","RnPT","RnPX","RnPY","RnPZ","RnRd","BCT","Pos");
            Need(Index(source,"BPT")==0&&Index(source,"GenD")==0&&!GearFlag(source,"bRng")&&
                N(source,"CoUF")==-1&&(!source.Any(t=>t.Name=="BCT")||N(source,"BCT")==0),"绑定来源");
            int kind=N(source,"BPTP"),id=N(source,"BPID");
            Need(kind==0&&id==0||kind==3&&id is >=1 and <=65535&&GearFlag(bind,"bFTO"),"挂点类型或朝向");
            var name=One(source,"Name");
            Need(name.Size<=64&&Encoding.ASCII.GetString(raw,name.At,name.Size).TrimEnd('\0') is "" or "null","动态挂点名称");
            var offset=GearAxes(source,"Pos",false);
            Need(offset.X.Fixed&&offset.Y.Fixed&&offset.Z.Fixed,"移动挂点偏移");
            var shift=offset.At(0,default);
            Need(shift.LengthSquared()<=64,"挂点偏移范围");
            var data=Sub(bind,"Data");Allow(data,"SpS");Unit(data,"SpS");
            var socket=assets.Socket(id);
            return new(socket with{Local=Matrix4x4.CreateTranslation(shift)*socket.Local},GearFlag(bind,"bTSc"));
        }
        internal GearVfx? Gear(Tag[] root,GearVfxAssets assets,int race,out string reason){
            readLimit=8192;maxVertices=49152;maxCoordinate=64;
            Allow(root,"Ver","bDFP","bFG","bTS","bASH","bCBC","bCul","CBPx","CBPy","CBPz","CBSx","CBSy",
                "CBSz","ZBMs","ZBMd","bCmS","bFEL","bOSE","bOSt","SPFR","SKO","DwLy","DwOT","DLST","PL1S","PL2S",
                "RvPx","RvPy","RvPz","RvRx","RvRy","RvRz","RvSx","RvSy","RvSz","RvR","RvG","RvB",
                "AFXe","AFXi","AFXo","AFYe","AFYi","AFYo","AFZe","AFZi","AFZo","bGFE","GFIM","bLTS","bAGS","APri","DPri",
                "ScCn","TlCn","EmCn","PrCn","EfCn","BdCn","TxCn","MdCn","Schd","TmLn","Emit","Ptcl","Bind","Tex","Modl",
                "NCB","NCE","bSBV","Efct");
            Zero(root,"bFG","bTS","bASH","ZBMd","bCmS","bFEL","bOSt","RvPx","RvPy","RvPz",
                "RvRx","RvRy","RvRz","AFXe","AFYe","AFZe","bGFE");
            Need(N(root,"Ver")==0x20110913&&N(root,"DwLy")==2&&N(root,"DwOT") is 0 or 1 or 2&&
                !GearFlag(root,"bLTS",true)&&!GearFlag(root,"bAGS",true),"装备光效版本或场景层");
            Need(GearFloat(root,"SKO") is 0 or -1&&N(root,"DLST") is >=0 and <=2&&GearFloat(root,"ZBMs")==1,"场景参数");
            foreach(string key in new[]{"NCB","NCE","bSBV"})if(root.Any(t=>t.Name==key))Zero(root,key);
            var tint=new Vector4(GearFloat(root,"RvR"),GearFloat(root,"RvG"),GearFloat(root,"RvB"),1);
            Need(tint.X is >=0 and <=16&&tint.Y is >=0 and <=16&&tint.Z is >=0 and <=16,"整体颜色");
            float scale=GearFloat(root,"RvSx");
            Need(scale is >0 and <=16&&scale==GearFloat(root,"RvSy")&&scale==GearFloat(root,"RvSz"),"全局比例");
            softRange=GearFloat(root,"SPFR");halfMaps=assets.HalfMaps;
            var state=new GearState{Scale=scale,Tint=tint};
            if(N(root,"DLST")!=0)state.Skip("场景光源");
            var binders=root.Where(t=>t.Name=="Bind").ToArray();
            var emitters=root.Where(t=>t.Name=="Emit").ToArray();
            particles=root.Where(t=>t.Name=="Ptcl").ToArray();
            meshes=root.Where(t=>t.Name=="Modl").ToArray();
            foreach(var start in GearStarts(root,state)){
                token.ThrowIfCancellationRequested();
                try{
                    var point=start.Point<0?new GearPoint(new(null,Matrix4x4.Identity),true):
                        GearAnchor(binders[start.Point],assets);
                    GearEmitter(emitters,point,start,state);
                }catch(InvalidDataException ex){state.Skip(ex.Message);}
            }
            if(assets.Reduced)state.Skip("使用原包缩小层");
            reason=string.Join(" · ",state.Missed);
            if(state.Cues.Count==0){
                if(reason.Length==0)reason="没有可独立播放的装备光效";
                return null;
            }
            // A parsed layer can still be too expensive to emit. Neither
            // those assets nor temporary morph/alpha sources belong on GPU.
            var mapping=new Dictionary<int,int>();var used=new List<Geometry>();
            var pinned=new Dictionary<int,int>();var maps=new List<RawPixels>();
            int Retain(int index){
                if(index<0)return -1;
                if(!pinned.TryGetValue(index,out int target)){
                    pinned.Add(index,target=maps.Count);maps.Add(pixels[index]);
                }
                return target;
            }
            for(int i=0;i<state.Cues.Count;i++){
                var cue=state.Cues[i];int source=cue.Layer.Geometry;
                if(!mapping.TryGetValue(source,out int id)){
                    mapping.Add(source,id=used.Count);used.Add(geometry[source]);
                }
                var material=cue.Layer.Material;
                var mapped=material with{Base=Retain(material.Base),Second=Retain(material.Second),
                    Third=Retain(material.Third),Distort=Retain(material.Distort)};
                state.Cues[i]=cue with{Layer=cue.Layer with{Geometry=id,Material=mapped}};
            }
            var rig=new Rig([new Node("gear_vfx",-1,Vector3.One,Quaternion.Identity,Vector3.Zero,null)],
                [0],[],used.ToArray(),[],[],[]){Pixels=maps.ToArray()};
            long resident=bytes+(state.Layers.Count+state.Cues.Count)*65536L;
            Need(resident<=GearVfx.MaxBytes,"装备光效总量");
            var result=new GearVfx(rig,race,state.Cues.ToArray(),resident,state.Peak,state.Triangles,state.Missed.Count==0);
            if(GearVfxVisibility.Check(result,token))return result with{HasVisibleGeometry=true};
            reason=reason.Length==0?"装备光效没有可见图形":"装备光效没有可见图形 · "+reason;
            return result with{Complete=false};
        }
        private Tag[] GearPointEmitter(Tag tag){
            var e=Rows(tag);
            Allow(e,"SdNm","SdNo","LpSt","LpEd","ClCn","EfNo","bAD","EVT","RBDT","CCOT","ROT","PrCn","EmCn",
                "Life","CrC","CrI","CrCR","CrIR","ARs","Col","Pos","Rot","Scl","ItPr","ItEm","Data");
            Need(N(e,"EfNo")==-1&&!GearFlag(e,"bAD")&&N(e,"EVT")==0&&N(e,"RBDT") is 0 or 2,"点发射器");
            Zero(e,"LpSt");Need(N(e,"LpEd") is -1 or 0,"发射器循环终点");Unit(e,"ARs");
            int targets=e.Count(t=>t.Name=="ItPr");
            Need(targets==N(e,"PrCn")&&targets<=36&&N(e,"EmCn")==e.Count(t=>t.Name=="ItEm"),"发射器子项数量");
            return e;
        }
        private void GearEmitter(Tag[] emitters,GearPoint point,GearStart start,GearState state){
            var e=GearPointEmitter(emitters[start.Emitter]);
            int end=Math.Min(start.End,Life(e,true));
            GearSequence? sequence=null;
            if(N(e,"EmCn")==1&&N(e,"PrCn")==0){
                sequence=GearChild(emitters,start,ref e,ref end);
                state.Skip("子发射器按原始曲线独立采样，仅预览发光模型");
            }else if(N(e,"EmCn")>0)state.Skip("嵌套发射器");
            if(N(e,"SdNo")!=-1||e.Any(t=>t.Name=="SdNm"))state.Skip("音频");
            var emitter=GearTransform(e,"ROT",sequence!=null,sequence!=null);
            var color=GearColor(e);
            foreach(var entry in e.Where(t=>t.Name=="ItPr")){
                token.ThrowIfCancellationRequested();
                Need(state.Peak<GearVfx.MaxDraws&&state.Triangles<GearVfx.MaxTriangles,"装备光效绘制预算");
                var row=GearTarget(entry);
                int id=N(row,"TgtB");
                if(id==-1||N(row,"CrPr")==0)continue;
                try{
                    Need((uint)id<particles.Length,"粒子编号");
                    int timing=N(row,"CrTm"),delay=Index(row,"GenD"),count=N(row,"CrCn");
                    if(timing==1&&count==0)continue;
                    Need(delay is >=0 and <=16384&&N(row,"CrPr")==100&&N(row,"PrLk")==-1&&
                        N(row,"PICd")==2&&N(row,"PICo") is 0 or 2,"非固定生成或非直挂粒子");
                    Zero(row,"LoDr","ICSK","IPbV","IPbL","StFr","OvrR","bGD","BIAX","BIAY","BIAZ");
                    Need(!GearFlag(row,"bStN"),"粒子预热");
                    // Legacy exports can retain bEnb=0 even for an explicit
                    // one-shot target. Retain only a complete resident morph
                    // in that case, and disclose the uncertain flag to callers.
                    bool legacy=!GearFlag(row,"bEnb");
                    Need(!legacy||timing==1&&count==1,"旧版发射开关");
                    int interval=0;
                    if(timing==0){
                        Need(count is 0 or 1&&!e.Any(t=>t.Name is "CrIR" or "CrCR"),"随机发射间隔");
                        Unit(e,"CrC");var step=GearValues(e,"CrI",null,16384);
                        float n=step.Value(0);Need(step.Fixed&&n>=1&&n==(int)n,"发射间隔");
                        interval=(int)n;
                    }else Need(timing==1&&count==1,"生成次数");
                    var layer=GearReadLayer(id,state,sequence!=null);
                    int life=GearFlag(row,"bOvr")?N(row,"OvrV"):layer.Life;
                    Need(life==int.MaxValue||life is >=1 and <=65535,"粒子寿命");
                    Need(!legacy||layer.Morph!=null&&life==int.MaxValue,"旧版发射开关");
                    if(legacy)state.Skip("旧版形变模型发射标记");
                    if(sequence!=null){
                        Need(!legacy&&delay==0&&interval==0&&life<=end&&layer.Powder==null&&GearInheritsTransform(row),
                            "子发射器粒子寿命或继承方式");
                        interval=sequence.Interval;
                    }
                    Need(interval==0||life!=int.MaxValue,"无期限重复粒子");
                    int copies=interval==0?1:(life+interval-1)/interval;
                    if(layer.Powder!=null)Need(interval==0&&life==int.MaxValue&&end==int.MaxValue&&GearInheritsTransform(row),
                        "星屑外层重复或继承方式");
                    int peak=layer.Powder?.Count??copies;
                    long cost=(long)peak*(geometry[layer.Geometry].Triangles.Length/3);
                    Need(peak<=GearVfx.MaxDraws-state.Peak&&cost<=GearVfx.MaxTriangles-state.Triangles,"装备光效绘制预算");
                    state.Cues.Add(new(point.Socket,point.Scaled,emitter,N(row,"PICo")==2?color:null,
                        layer,start.Tick,delay,life,interval,copies,sequence!=null?start.End:end,state.Scale,state.Tint){Sequence=sequence});
                    state.Peak+=peak;state.Triangles+=(int)cost;
                }catch(InvalidDataException ex){state.Skip(ex.Message);}
            }
        }
    }
}

