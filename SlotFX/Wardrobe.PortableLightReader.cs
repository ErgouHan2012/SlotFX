using SlotFX.Wardrobe;

namespace SlotFX.Core;

internal static partial class Avfx
{
    internal static PortableProgram? ReadPortable(byte[] source,Func<string,RawPixels> texture,CancellationToken token,out int enabled,
        IReadOnlySet<string>? halfMaps=null,int maxDraws=768,int maxTriangles=120000,BoneProgram[]? aligned=null,
        PortableProgram? baseline=null,long available=-1,Action<string>? trace=null,bool extended=false){
        enabled=0;token.ThrowIfCancellationRequested();
        if(source.Length is <8 or >24<<20)throw new InvalidDataException("光效长度无效");
        return new FootReader(source,Check(source),texture,token).ReadResident(out enabled,halfMaps,maxDraws,maxTriangles,
            aligned??[],baseline,available,trace,extended);
    }

    // The same bounded tag, model, image and key readers serve both short
    // world stamps and resident actor effects. The schedules differ: a stamp
    // has a hard cutoff, an actor layer must prove an exact repeating period.
    private sealed partial class FootReader
    {
        private readonly record struct Launch(Tag Source,int Start,int Binder);
        private readonly record struct Plan(int Period,FxBurst[] Bursts,bool Initial);
        private readonly record struct ResidentChild(FxPart Part,int Delay,int Count,int Life,bool Follow,
            FxCarrier? Carrier,int LifeSpread,int StartFrame);
        private bool extended;
        private readonly Dictionary<int,bool> white=[];
        private readonly HashSet<int> rejected=[];
        private IReadOnlySet<string>? halfMaps;
        private float softRange;
        internal PortableProgram? ReadResident(out int enabled,IReadOnlySet<string>? halves,int maxDraws,int maxTriangles,
            BoneProgram[] aligned,PortableProgram? baseline,long available,Action<string>? trace,bool extended){
            this.extended=extended;
            enabled=0;
            maxTick=65535;maxVertices=32768;maxCoordinate=96;readLimit=12288;halfMaps=halves;
            var (root,schedule,timelines)=Header();
            Zero(root,"EfCn");
            if(root.Any(t=>t.Name=="SPFR")){
                var distance=One(root,"SPFR");
                Need(distance.Size==4,"软粒子距离");
                softRange=Float(distance.At);
            }
            var binders=root.Where(t=>t.Name=="Bind").ToArray();
            var emitters=root.Where(t=>t.Name=="Emit").ToArray();
            meshes=root.Where(t=>t.Name=="Modl").ToArray();
            particles=root.Where(t=>t.Name=="Ptcl").ToArray();
            var launches=new List<Launch>();
            foreach(var item in schedule.Where(t=>t.Name=="Item")){
                var entry=ItemFields(item,"bEna",3);Allow(entry,"bEna","StTm","TlNo");
                if(N(entry,"bEna")==0)continue;
                int start=N(entry,"StTm"),id=N(entry,"TlNo");
                Need(N(entry,"bEna")==1&&start is >=0 and <=16384&&(uint)id<timelines.Length,"调度目标");
                var timeline=Rows(timelines[id]);
                Allow(timeline,"LpSt","LpEd","BnNo","TICn","CpCn","Item");
                Zero(timeline,"LpSt","LpEd","CpCn");
                Need(N(timeline,"BnNo")==-1&&N(timeline,"TICn")<=64,"循环时间轴");
                foreach(var t in timeline.Where(v=>v.Name=="Item")){
                    var row=ItemFields(t,"bEna",7);
                    // Disabled entries are live only through ReadBones. Never
                    // replay their baked trajectories on the actor root.
                    if(N(row,"bEna")==0)continue;
                    Allow(row,"bEna","StTm","EdTm","BdNo","EfNo","EmNo","Plfm");
                    int at=N(row,"StTm"),source=N(row,"EmNo"),point=N(row,"BdNo");
                    Need(N(row,"bEna")==1&&at is >=0 and <=16384&&N(row,"EdTm")==-1&&N(row,"EfNo")==-1&&
                        N(row,"Plfm")==0&&(uint)point<binders.Length&&(uint)source<emitters.Length&&launches.Count<64,"独立发射器");
                    launches.Add(new(emitters[source],start+at,point));
                }
            }
            enabled=launches.Count;
            var accepted=new List<Plan>();
            var periods=new Dictionary<int,Peak>();
            int cueCount=0,peak=0,triangles=0,basePeak=0,baseTris=0;
            ulong mask=0,keep=baseline?.Mask??0;
            long curves=0;
            // Rebuild the admitted prefix in original order first. Neither
            // its particle IDs nor its textures can be displaced by additions.
            foreach(int id in Enumerable.Range(0,launches.Count).OrderBy(i=>(keep&(1UL<<i))==0)){
                var launch=launches[id];
                bool pinned=(keep&(1UL<<id))!=0;
                token.ThrowIfCancellationRequested();
                int imagesBefore=pixels.Count,meshBefore=geometry.Count;
                long cost=bytes;
                var staged=new Dictionary<int,FxPart>();
                try{
                    Binder(binders[launch.Binder]);
                    var plan=CompileResident(launch,staged,available>=0&&!pinned);
                    Need(cueCount+plan.Bursts.Length<=8192,"发射数量");
                    long extra=plan.Initial?16384L:0;
                    if(available>=0)Need(bytes+(parts.Count+staged.Count)*65536L+curves+extra+
                        (cueCount+plan.Bursts.Length)*64L<=available,"独立光效内存");
                    var previous=periods.GetValueOrDefault(plan.Period);
                    var next=Occupancy(plan.Period,accepted.Append(plan),aligned);
                    Need(pinned||peak-previous.ExtraDraws+next.ExtraDraws<=maxDraws+basePeak&&
                        triangles-previous.ExtraTris+next.ExtraTris<=maxTriangles+baseTris,
                        "独立光效同时显示数量");
                    peak+=next.ExtraDraws-previous.ExtraDraws;triangles+=next.ExtraTris-previous.ExtraTris;
                    if(pinned){basePeak=peak;baseTris=triangles;}
                    mask|=1UL<<id;curves+=extra;
                    periods[plan.Period]=next;
                    accepted.Add(plan);cueCount+=plan.Bursts.Length;
                    foreach(var (index,part) in staged)parts.Add(index,part);
                }catch(InvalidDataException error){
                    trace?.Invoke($"E{id} · {error.Message}");
                    if(pinned)return null;
                    // Fail the entire emitter, including its earlier children.
                    // Keep previously compiled independent emitters intact.
                    if(geometry.Count>meshBefore){
                        geometry.RemoveRange(meshBefore,geometry.Count-meshBefore);
                        foreach(var key in models.Keys)if(models[key]>=meshBefore)models.Remove(key);
                    }
                    if(pixels.Count>imagesBefore){
                        pixels.RemoveRange(imagesBefore,pixels.Count-imagesBefore);
                        foreach(var key in images.Keys)if(images[key]>=imagesBefore)images.Remove(key);
                        foreach(var key in white.Keys)if(key>=imagesBefore)white.Remove(key);
                    }
                    bytes=cost;
                }
            }
            if(accepted.Count==0||(mask&keep)!=keep)return null;
            var rig=new Rig([new Node("ambient",-1,Vector3.One,Quaternion.Identity,Vector3.Zero,null)],
                [0],[],geometry.ToArray(),[],[],[]){Pixels=pixels.ToArray()};
            var programs=new List<BoneProgram>();
            foreach(var group in accepted.GroupBy(p=>p.Period)){
                var events=group.SelectMany(p=>p.Bursts).ToArray();
                programs.Add(new(rig,group.Key,new(){[0]=events},group.Count(),parts.Count,periods[group.Key].Draws,0));
            }
            return new(rig,programs.ToArray(),accepted.Count,periods.Values.Sum(a=>a.Draws),periods.Values.Sum(a=>a.Tris),
                bytes+parts.Count*65536L+cueCount*64L+curves){
                    Mask=mask,ExtraDraws=(baseline?.ExtraDraws??0)+peak-basePeak,
                    ExtraTriangles=(baseline?.ExtraTriangles??0)+triangles-baseTris};
        }
        private readonly record struct Peak(int Draws,int Tris,int ExtraDraws,int ExtraTris);
        private Peak Occupancy(int period,IEnumerable<Plan> plans,BoneProgram[] aligned){
            var load=new int[period+1];var faces=new int[period+1];
            static void Reserve(int[] draws,int[] tris,in FxBurst cue,int n,int period){
                int end=cue.Tick+cue.Life;
                // All possible geometries must fit, even if the largest
                // mesh is selected only for the last frame of a particle.
                if(cue.Part.Models is {} models)n=models.MaxFaces;
                void Span(int a,int b){draws[a]++;draws[b]--;tris[a]+=n;tris[b]-=n;}
                Span(cue.Tick,Math.Min(period,end));
                if(end>period)Span(0,end-period);
            }
            foreach(var plan in plans){
                if(plan.Period!=period)continue;
                foreach(var cue in plan.Bursts)Reserve(load,faces,cue,geometry[cue.Part.Mesh].Triangles.Length/3,period);
            }
            // All handles use Instance.EffectFrame directly. Disjoint bursts
            // in aligned layers never cost two draws in the same frame.
            int[]? prior=null,priorFaces=null;
            foreach(var program in aligned){
                if(program.Period!=period)continue;
                prior??=new int[period+1];priorFaces??=new int[period+1];
                foreach(var cue in program.Channels[0])
                    Reserve(prior,priorFaces,cue,program.Rig.Geometry[cue.Part.Mesh].Triangles.Length/3,period);
            }
            int count=0,tris=0,peak=0,maximum=0;
            int priorCount=0,priorTris=0,priorPeak=0,priorMax=0,together=0,totalFaces=0;
            for(int frame=0;frame<period;frame++){
                count+=load[frame];tris+=faces[frame];
                peak=Math.Max(count,peak);maximum=Math.Max(maximum,tris);
                priorCount+=prior?[frame]??0;priorTris+=priorFaces?[frame]??0;
                priorPeak=Math.Max(priorPeak,priorCount);priorMax=Math.Max(priorMax,priorTris);
                together=Math.Max(together,count+priorCount);totalFaces=Math.Max(totalFaces,tris+priorTris);
            }
            return new(peak,maximum,together-priorPeak,totalFaces-priorMax);
        }

        private int LoopLength(Tag[] e,string label){
            var curve=Sub(e,label);
            if(N(curve,"KeyC")==1)return 0;
            Need(N(curve,"BvPo")==1,label);
            var keys=One(curve,"Keys");
            return U16(keys.At+keys.Size-16);
        }
        private Plan CompileResident(Launch launch,Dictionary<int,FxPart> staged,bool expand){
            var e=Rows(launch.Source);
            Allow(e,"SdNo","LpSt","LpEd","ClCn","EfNo","bAD","EVT","RBDT","CCOT","ROT","PrCn","EmCn",
                "Life","CrC","CrI","ARs","Col","Pos","Rot","Scl","ItPr");
            Zero(e,"LpSt","LpEd","EVT","CCOT","EmCn");
            Need(N(e,"EfNo")==-1&&N(e,"RBDT")==2&&Index(e,"bAD")==0&&Life(e,true)==int.MaxValue,"常驻发射器");
            Identity(e,"Rot");
            var scale=Sub(e,"Scl");
            bool initial=expand&&scale.Any(t=>t.Name=="X");
            if(!initial){Allow(scale,"ACT","ACTR");Zero(scale,"ACT","ACTR");}
            Unit(e,"ARs");
            var position=Sub(e,"Pos");
            Allow(position,"ACT","ACTR","X","Y","Z");
            Zero(position,"ACT","ACTR");
            int loop=0;
            void Track(Tag[] group,string component){
                int n=LoopLength(group,component);
                Need(n==0||loop==0||n==loop,"发射器变换周期");
                loop=Math.Max(loop,n);
            }
            FxVector? motion=null;
            if(position.Length>2||initial){
                motion=ResidentChannels(e,"Pos");
                foreach(var axis in position.Where(t=>t.Name is "X" or "Y" or "Z"))Track(position,axis.Name);
            }
            var color=Sub(e,"Col");Allow(color,"RGB","Bri","A");
            FxInitial? inherited=null;
            if(initial){
                Allow(scale,"ACT","ACTR","X","Y","Z");Zero(scale,"ACT","ACTR");
                var x=One(scale,"X");var y=One(scale,"Y");var z=One(scale,"Z");
                bool uniform=raw.AsSpan(x.At,x.Size).SequenceEqual(raw.AsSpan(y.At,y.Size))&&
                    raw.AsSpan(x.At,x.Size).SequenceEqual(raw.AsSpan(z.At,z.Size));
                Need(uniform||extended,"发射器等比缩放");
                inherited=new(Key(scale,"X",limit:16),Key(color,"RGB",limit:16));
                if(!uniform){
                    inherited=inherited with{ScaleY=Key(scale,"Y",limit:16),ScaleZ=Key(scale,"Z",limit:16)};
                    Track(scale,"Y");Track(scale,"Z");
                }
                Track(scale,"X");Track(color,"RGB");
            }else Unit(color,"RGB");
            Unit(color,"Bri",true);Unit(color,"A",true);
            FxCarrier? carrier=motion==null?null:new(motion,launch.Start,Math.Max(loop,1),inherited);
            var count=Key(e,"CrC");var interval=Key(e,"CrI");
            int countPeriod=LoopLength(e,"CrC"),stepPeriod=LoopLength(e,"CrI");
            int period=Math.Max(countPeriod,stepPeriod);
            if(period==0)period=(int)interval.Value(0);
            Need(period is >=1 and <=65535&&(countPeriod==0||period%countPeriod==0)&&
                (stepPeriod==0||period%stepPeriod==0),"发射周期");
            var children=new List<ResidentChild>();
            int longest=0;
            foreach(var c in e.Where(t=>t.Name=="ItPr")){
                var row=ItemFields(c,"bEnb",26);
                if(N(row,"bEnb")==0)continue;
                Allow(row,"bEnb","TgtB","LoDr","CrTm","CrCn","CrPr","PICd","PICo","ICbS","ICbR","ICbP",
                    "ICbB","ICSK","IPbV","IPbL","bOvr","OvrV","OvrR","PrLk","StFr","bStN","BIAX","BIAY","BIAZ","GenD","bGD");
                Zero(row,"LoDr","CrTm","ICbR","ICbB","ICSK","IPbV","IPbL","OvrR",
                    "bStN","BIAX","BIAY","BIAZ","bGD");
                int delay=N(row,"GenD"),reps=N(row,"CrCn"),target=N(row,"TgtB");
                int mode=N(row,"PICd"),offset=N(row,"StFr");
                bool positionOnly=extended&&initial&&mode==1&&N(row,"PICo")==0&&N(row,"ICbP")==0&&N(row,"ICbS")==1&&delay==0;
                if(positionOnly){
                    // Initial position plus continuous scale. The only
                    // supported continuous scale here is a proven identity.
                    Unit(scale,"X");Unit(scale,"Y");Unit(scale,"Z");
                }else{
                    Zero(row,"ICbS");
                    Need(initial?mode==3&&N(row,"PICo")==1&&N(row,"ICbP")==0&&delay==0:
                        mode is 2 or 3&&N(row,"PICo")==0,"粒子继承方式");
                }
                Need(offset==0||extended&&mode==2&&N(row,"bOvr")==1&&delay==0&&offset>0,"StFr");
                Need(N(row,"bEnb")==1&&N(row,"CrPr")==100&&N(row,"PrLk")==-1&&
                    N(row,"bOvr") is 0 or 1&&N(row,"ICbP") is 0 or 1&&delay is >=0 and <=16384&&
                    reps is >=1 and <=64,"粒子生成方式");
                if(!parts.TryGetValue(target,out var part)&&!staged.TryGetValue(target,out part)){
                    Need(!rejected.Contains(target),"不支持的粒子");
                    try{part=ResidentParticle(target);staged.Add(target,part);}
                    catch(InvalidDataException){rejected.Add(target);throw;}
                }
                int spread=N(row,"bOvr")==0?part.LifeSpread:0;
                int life=N(row,"bOvr")==0?part.Lifetime+spread:N(row,"OvrV");
                Need(life is >=1 and <=65535&&offset<life&&(offset==0||life<=part.Lifetime),"粒子寿命");
                // StFr begins inside the source particle. OvrV is its end
                // age, so only the visible tail consumes a draw reservation.
                life-=offset;
                longest=Math.Max(longest,life);
                var parent=positionOnly?carrier! with{Initial=null}:initial||N(row,"ICbP")==1?carrier:null;
                children.Add(new(part,delay,reps,life,mode==2,parent,spread,offset));
            }
            Need(children.Count!=0,"发射目标");
            // A cue may straddle a seam. Use enough exact periods that a cue
            // cannot overlap its own next occurrence in the compiled ring.
            var schedule=new List<FxBurst>();
            int range=period*((longest+period-1)/period);
            Need(range<=65535,"重复长度");
            int calls=0;
            for(int t=0;t<range;){
                int phase=t%period;
                float next=interval.Value(phase),copies=count.Value(phase);
                Need(++calls<=8192&&next is >=1 and <=65535&&next==(int)next&&phase+(int)next<=period&&
                    copies is >=0 and <=64&&copies==(int)copies,"发射间隔或次数");
                foreach(var child in children){
                    int first=launch.Start+t+child.Delay,n=child.Count*(int)copies;
                    Need(schedule.Count+n<=4096,"每组发射数量");
                    for(int i=0;i<n;i++){
                        int seed=unchecked((launch.Source.At+schedule.Count+1)*73856093);
                        schedule.Add(new(first%range,first,child.Life,seed,child.Follow,child.Part,child.Carrier,child.LifeSpread,child.StartFrame));
                    }
                }
                t+=(int)next;
            }
            Need(schedule.Count>0,"空发射器");
            return new(range,schedule.ToArray(),initial);
        }
    }
}
