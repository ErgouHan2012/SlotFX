using SlotFX.Footprints;

namespace SlotFX.Core;

internal static partial class Avfx
{
    // Applies to native playback as well. A footprint may depend on ATEX
    // files, never a second AVFX file or a path from a different collection.
    internal static string[] CheckFoot(byte[] raw){
        if(raw.Length is <8 or >FootprintFormat.MaxAvfx)throw new InvalidDataException("脚印 AVFX 长度无效");
        var textures=Check(raw);
        var root=Tags(raw,8,raw.Length-8);
        if(root.Count(t=>t.Name=="EfCn")>1||root.Any(t=>t.Name=="EfCn"&&Int(raw,t)!=0)||
            root.Any(t=>t.Name is "Eff" or "Efct" or "Avfx" or "AVFX")||
            Field(raw,root,"ScCn")==0||Field(raw,root,"TlCn")==0||
            Field(raw,root,"EmCn")==0||Field(raw,root,"PrCn")==0)
            throw new InvalidDataException("脚印不支持空 AVFX 或外部特效引用");
        foreach(var t in root){
            if(t.Name=="Emit")NoExternal(Tags(raw,t.At,t.Size));
            if(t.Name=="TmLn")foreach(var item in Tags(raw,t.At,t.Size))
                if(item.Name=="Item")NoExternal(Tags(raw,item.At,item.Size));
        }
        foreach(string path in textures)
            if(path!=path.ToLowerInvariant()||path.Contains("//",StringComparison.Ordinal)||
                path.Contains("/.",StringComparison.Ordinal)||
                path.StartsWith("vfx/texture/sfp1/",StringComparison.Ordinal)&&!FootAssets.IsTexture(path))
                throw new InvalidDataException("脚印光效贴图路径无效");
        return textures;

        void NoExternal(Tag[] fields){
            if(fields.Any(f=>f.Name=="EfNo"&&Int(raw,f)!=-1))
                throw new InvalidDataException("脚印不能引用其他 AVFX");
        }
    }

    internal static BoneProgram ReadFoot(byte[] raw,int lifeMs,Func<string,RawPixels> texture,CancellationToken token){
        token.ThrowIfCancellationRequested();
        if(lifeMs is <FootprintFormat.MinMs or >FootprintFormat.MaxMs)throw new InvalidDataException("脚印时长无效");
        return new FootReader(raw,CheckFoot(raw),texture,token).Read((lifeMs*30+999)/1000);
    }

    // Flat world emitters are compiled to the existing immutable bone particle
    // program. Root motions, sub-emitters, native clips and unsupported shader
    // stages reject the whole program. Only the primary schedule is started:
    // stop/impact/kill triggers never fire during the life of a stamp.
    private sealed partial class FootReader(byte[] raw,string[] paths,Func<string,RawPixels> texture,CancellationToken token)
    {
        private readonly Dictionary<int,FxPart> parts=[];
        private readonly List<Geometry> geometry=[];
        private readonly Dictionary<int,int> models=[];
        private readonly List<RawPixels> pixels=[];
        private readonly Dictionary<string,int> images=new(StringComparer.Ordinal);
        private readonly List<FxBurst> cues=[];
        private Tag[] meshes=[],particles=[];
        private long bytes;
        private int reads,records,readLimit=4096;

        private static void Need(bool ok,string field){
            if(!ok)throw new InvalidDataException("AVFX · 不支持或缺少 "+field);
        }
        private Tag[] Rows(Tag t){
            token.ThrowIfCancellationRequested();
            Need(++reads<=readLimit,"字段组数量");
            var fields=Tags(raw,t.At,t.Size);
            Need((records+=fields.Length)<=readLimit*16,"字段总量");
            return fields;
        }
        // Some AVFX writers include the previous rows as an exact scalar
        // prefix on each successive Item or ItPr. As in Avfx.Field, the last
        // row supplies this record. Require a complete group before slicing.
        private Tag[] ItemFields(Tag row,string first,int count){
            int stride=count*12;
            Need(row.Size>=stride&&row.Size%stride==0&&row.Size/stride<=64,first);
            var fields=Rows(new Tag(row.Name,row.At+row.Size-stride,stride));
            Need(fields.Length==count&&fields[0].Name==first&&fields.All(t=>t.Size==4),first);
            return fields;
        }
        private static Tag One(Tag[] fields,string label){
            Tag found=default;
            foreach(var t in fields)if(t.Name==label){
                Need(found.Name==null,label);
                found=t;
            }
            Need(found.Name!=null,label);
            return found;
        }
        private static void Allow(Tag[] fields,params ReadOnlySpan<string> labels){
            foreach(var field in fields)Need(labels.Contains(field.Name),field.Name);
        }
        private Tag[] Sub(Tag[] fields,string name)=>Rows(One(fields,name));
        private int N(Tag[] fields,string name)=>Int(raw,One(fields,name));
        private int Index(Tag[] fields,string name){
            var value=One(fields,name);
            return value.Size==1?raw[value.At]:Int(raw,value);
        }
        private void Zero(Tag[] fields,params ReadOnlySpan<string> names){
            foreach(string name in names)Need(N(fields,name)==0,name);
        }
        private float Float(int offset){
            float value=BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(offset));
            Need(float.IsFinite(value)&&MathF.Abs(value)<=65536,"数值范围");
            return value;
        }
        private int Life(Tag[] fields,bool permitInfinite=false){
            var life=Sub(fields,"Life");
            Allow(life,"Type","ValR","Val");
            Zero(life,"Type","ValR");
            var f=One(life,"Val");Need(f.Size==4,"寿命");
            float value=Float(f.At);
            if(permitInfinite&&value==-1)return int.MaxValue;
            Need(value>=1&&value<=maxTick&&(int)value==value,"固定寿命");
            return (int)value;
        }
        private void Identity(Tag[] fields,string label){
            var values=Sub(fields,label);
            Allow(values,"ACT","ACTR");Zero(values,"ACT","ACTR");
        }
        private void Binder(Tag t){
            var bind=Rows(t);
            Allow(bind,"bStG","bVSc","bVSb","bVSd","bVSi","bTSc","bTSd","bTSi","bFTO","bDSE","bATS",
                "Life","RoTp","BnVr","PrpS","Data");
            Zero(bind,"RoTp","BnVr");
            Need(N(bind,"Life")==-1&&Index(bind,"bDSE")==0&&Index(bind,"bATS")==0,"绑定器");
            var source=Sub(bind,"PrpS");
            Allow(source,"BPT","BPTP","Name","BPID","GenD","CoUF","bRng","RnPT","RnPX","RnPY","RnPZ","RnRd","Pos");
            Zero(source,"BPT","BPTP","BPID","GenD","bRng");
            Identity(source,"Pos");
            var data=Sub(bind,"Data");
            Allow(data,"SpS");Unit(data,"SpS");
        }
        private (Tag[] Root,Tag[] Schedule,Tag[] Timelines) Header(){
            var root=Tags(raw,8,raw.Length-8);
            Allow(root,"Ver","bDFP","bFG","bTS","bASH","bCBC","bCul","CBPx","CBPy","CBPz","CBSx","CBSy",
                "CBSz","ZBMs","ZBMd","bCmS","bFEL","bOSt","SPFR","SKO","DwLy","DwOT","DLST","PL1S","PL2S",
                "RvPx","RvPy","RvPz","RvRx","RvRy","RvRz","RvSx","RvSy","RvSz","RvR","RvG","RvB","AFXe",
                "AFXi","AFXo","AFYe","AFYi","AFYo","AFZe","AFZi","AFZo","bGFE","GFIM","ScCn","TlCn","EmCn",
                "PrCn","EfCn","BdCn","TxCn","MdCn","Schd","TmLn","Emit","Ptcl","Bind","Tex","Modl");
            Zero(root,"bFG","bTS","bASH","ZBMd","bCmS","bFEL","bOSt","SKO","DwOT","DLST","RvPx","RvPy","RvPz",
                "RvRx","RvRy","RvRz","AFXe","AFYe","AFZe","bGFE");
            Need(N(root,"DwLy")==2,"场景深度");
            foreach(var key in new[]{"ZBMs","RvSx","RvSy","RvSz","RvR","RvG","RvB"})
                Need(N(root,key)==BitConverter.SingleToInt32Bits(1),key);
            var schedule=Sub(root,"Schd");
            Allow(schedule,"Item","ItCn","Trgr","TrCn");
            Need(N(schedule,"ItCn") is >=1 and <=16,"调度数量");
            var timelines=root.Where(t=>t.Name=="TmLn").ToArray();
            int triggers=schedule.Count(t=>t.Name=="Trgr");
            if(triggers!=0||schedule.Any(t=>t.Name=="TrCn"))
                Need(triggers<=16&&N(schedule,"TrCn")==triggers,"触发器数量");
            // Studio also writes stop events. A terminal clip can be retired
            // with its owner. A triggered sub-effect cannot be silently lost.
            foreach(var trigger in schedule.Where(t=>t.Name=="Trgr")){
                var entry=ItemFields(trigger,"bEna",3);
                Allow(entry,"bEna","StTm","TlNo");
                int target=N(entry,"TlNo");
                if(N(entry,"bEna")==0||target==-1)continue;
                Need(N(entry,"bEna")==1&&N(entry,"StTm")==0&&(uint)target<timelines.Length,"触发目标");
                var stop=Rows(timelines[target]);
                Need(N(stop,"TICn")<=16,"终止时间轴");
                foreach(var item in stop.Where(t=>t.Name=="Item")){
                    var row=Rows(item);
                    Need(Field(raw,row,"EmNo")==-1&&Field(raw,row,"EfNo")==-1,"触发式光效");
                }
            }
            return (root,schedule,timelines);
        }
        internal BoneProgram Read(int cutoff){
            var (root,schedule,timelines)=Header();
            var binders=root.Where(t=>t.Name=="Bind").ToArray();
            var sources=root.Where(t=>t.Name=="Emit").ToArray();
            meshes=root.Where(t=>t.Name=="Modl").ToArray();
            particles=root.Where(t=>t.Name=="Ptcl").ToArray();
            Need(timelines.Length<=16&&binders.Length<=16&&sources.Length<=16&&meshes.Length<=24&&
                particles.Length<=32&&paths.Length<=32,"资源数量");
            foreach(var b in binders)Binder(b);
            int emitters=0;
            foreach(var line in schedule.Where(t=>t.Name=="Item")){
                var action=ItemFields(line,"bEna",3);
                Allow(action,"bEna","StTm","TlNo");
                if(N(action,"bEna")==0)continue;
                int start=N(action,"StTm"),id=N(action,"TlNo");
                Need(N(action,"bEna")==1&&start is >=0 and <=16384&&(uint)id<timelines.Length,"时间轴");
                var timeline=Rows(timelines[id]);
                Allow(timeline,"LpSt","LpEd","BnNo","TICn","CpCn","Item");
                Zero(timeline,"LpSt","LpEd","CpCn");
                Need(N(timeline,"BnNo")==-1&&N(timeline,"TICn")<=32,"时间轴挂点");
                foreach(var row in timeline.Where(t=>t.Name=="Item")){
                    var item=ItemFields(row,"bEna",7);
                    Allow(item,"bEna","StTm","EdTm","BdNo","EfNo","EmNo","Plfm");
                    if(N(item,"bEna")==0)continue;
                    int offset=N(item,"StTm"),emitter=N(item,"EmNo"),point=N(item,"BdNo");
                    Need(N(item,"bEna")==1&&offset is >=0 and <=16384&&N(item,"EdTm")==-1&&
                        N(item,"EfNo")==-1&&N(item,"Plfm")==0&&(uint)point<binders.Length&&
                        (uint)emitter<sources.Length&&++emitters<=32,"发射器时间或挂点");
                    Emit(sources[emitter],start+offset,cutoff);
                }
            }
            Need(cues.Count>0,"可见粒子");
            int peak=0;
            for(int frame=0;frame<cutoff;frame++){
                int count=0,triangles=0;
                foreach(var cue in cues)if(frame>=cue.Tick&&frame-cue.Tick<cue.Life){
                    count++;triangles+=geometry[cue.Part.Mesh].Triangles.Length/3;
                }
                Need(count<=32&&triangles<=16384,"同时显示的粒子或三角形数量");
                peak=Math.Max(peak,count);
            }
            var rig=new Rig([new Node("footprint",-1,Vector3.One,Quaternion.Identity,Vector3.Zero,null)],
                [0],[],geometry.ToArray(),[],[],[]){Pixels=pixels.ToArray()};
            // No wrap: the enclosing mark expires strictly before period.
            return new(rig,cutoff+2,new(){[0]=cues.ToArray()},emitters,parts.Count,peak,
                bytes+parts.Count*131072L+cues.Count*40L);
        }
        private void Emit(Tag source,int start,int cutoff){
            var e=Rows(source);
            Allow(e,"SdNo","LpSt","LpEd","ClCn","EfNo","bAD","EVT","RBDT","CCOT","ROT","PrCn","EmCn",
                "Life","CrC","CrI","ARs","Col","Pos","Rot","Scl","ItPr");
            Zero(e,"LpSt","LpEd","EVT","CCOT","EmCn");
            Need(N(e,"EfNo")==-1&&N(e,"RBDT")==2&&Index(e,"bAD")==0,"发射器类型");
            Identity(e,"Pos");Identity(e,"Rot");Identity(e,"Scl");Unit(e,"ARs");
            var color=Sub(e,"Col");Allow(color,"RGB","Bri","A");
            Unit(color,"RGB");Unit(color,"Bri",true);Unit(color,"A",true);
            int life=Math.Min(Life(e,true),cutoff-start);
            var count=Key(e,"CrC");var interval=Key(e,"CrI");
            var children=new List<(FxPart Part,int Delay,int Life,int Reps)>();
            foreach(var c in e.Where(t=>t.Name=="ItPr")){
                var row=ItemFields(c,"bEnb",26);
                if(N(row,"bEnb")==0)continue;
                Allow(row,"bEnb","TgtB","LoDr","CrTm","CrCn","CrPr","PICd","PICo","ICbS","ICbR","ICbP",
                    "ICbB","ICSK","IPbV","IPbL","bOvr","OvrV","OvrR","PrLk","StFr","bStN","BIAX","BIAY","BIAZ","GenD","bGD");
                Zero(row,"LoDr","CrTm","PICo","ICbS","ICbR","ICbP","ICbB","ICSK","IPbV","IPbL","OvrR",
                    "StFr","bStN","BIAX","BIAY","BIAZ","bGD");
                int delay=N(row,"GenD"),reps=N(row,"CrCn");
                Need(N(row,"bEnb")==1&&N(row,"PICd") is 2 or 3&&N(row,"CrPr")==100&&N(row,"PrLk")==-1&&
                    N(row,"bOvr") is 0 or 1&&delay is >=0 and <=16384&&reps is >=1 and <=16,"粒子生成方式");
                var part=Particle(N(row,"TgtB"));
                int duration=N(row,"bOvr")==0?part.Lifetime:N(row,"OvrV");
                Need(duration is >=1 and <=16384,"粒子寿命");
                children.Add((part,delay,duration,reps));
            }
            for(int t=0;t<life;){
                float next=interval.Value(t),copies=count.Value(t);
                Need(next is >=1 and <=16384&&next==(int)next&&copies is >=0 and <=16&&copies==(int)copies,"发射频率");
                foreach(var child in children){
                    int tick=start+t+child.Delay;
                    if(tick>=cutoff)continue;
                    int n=child.Reps*(int)copies;
                    Need(cues.Count+n<=256,"总粒子数量");
                    // Both inheritance modes are world-anchored here. Keep
                    // Follow=false so late character updates cannot rebase them.
                    for(int k=0;k<n;k++)cues.Add(new(tick,tick,child.Life,cues.Count+1,false,child.Part));
                }
                t+=(int)next;
            }
        }
    }
}
