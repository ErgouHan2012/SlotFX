using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

internal sealed record LoadedPiece(OutfitPiece Piece,PartKey Key,EquipmentModel? Model,LocalEffect? Effect)
{
    internal Rig Rig=>Model?.Rig??Effect!.Project.Rig!;
    internal IEnumerable<Rig> Rigs(){
        yield return Rig;
        if(Model is {LightOnly:false,Light:{} light})yield return light.Rig;
        if(Effect?.Bones is {} bones)yield return bones.Rig;
        if(Effect?.Portable is {} extra)foreach(var rig in extra.Rigs)yield return rig;
    }
}

internal sealed class OutfitLoad
{
    internal readonly LoadedPiece[] Items;
    internal readonly LoadedPiece[] OutfitItems,ManualItems;
    internal readonly Dictionary<string,PenFile> Mounts=new(StringComparer.Ordinal);
    internal readonly int Race;
    internal readonly int OrdinarySlots,EffectSlots,SkinSlots;
    internal readonly int Triangles,Layers;
    internal readonly long Bytes;
    internal readonly Rig[] Rigs;
    internal bool ReducingRack {get;private init;}
    internal bool Uploaded;
    internal bool Ready=>Uploaded&&UploadError==null;
    internal string? UploadError;
    internal OutfitLoad(LoadedPiece[] items,int race){
        Items=items;Race=race;
        OutfitItems=items.Where(x=>x.Piece.Manual==null).ToArray();
        ManualItems=items.Where(x=>x.Piece.Manual!=null).ToArray();
        Rigs=items.SelectMany(x=>x.Rigs()).Distinct<Rig>(ReferenceEqualityComparer.Instance).ToArray();
        var charged=new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach(var item in items){
            if(item.Effect is {} work){
                EffectSlots|=1<<(int)item.Key.Slot;
                Layers+=work.Project.Layers.Length;
                // The effects panel uses our sampled layers exclusively. It
                // never adds a native alias to the player's collection.
                if(item.Piece.Manual==null)foreach(var pair in work.Mounts)Mounts.TryAdd(pair.Key,pair.Value);
            }else{
                int bit=1<<(int)item.Key.Slot;
                OrdinarySlots|=bit;
                if(item.Model?.Light!=null)Layers++;
                if(item.Model?.LightOnly!=true&&item.Rig.Parts.Any(p=>item.Rig.Geometry[p.Geometry].Surface.Gear is {} g&&
                    (g.Maps&GearMaps.Skin)!=0))SkinSlots|=bit;
            }
            Triangles=(int)Math.Min(int.MaxValue,(long)Triangles+ModelTriangles(item)+(item.Model?.Light?.Triangles??0));
            Bytes+=Cost(item,charged,true);
        }
    }
    private static int ModelTriangles(LoadedPiece item)=>item.Model?.LightOnly==true?0:item.Rig.TriangleCount;
    private static long Cost(LoadedPiece item,HashSet<object> charged,bool includePortable){
        if(item.Effect is {} work){
            long bytes=charged.Add(work.Project)?work.Project.Size:0;
            if(work.Bones!=null&&charged.Add(work.Bones))bytes+=work.Bones.Bytes;
            if(includePortable&&work.Portable!=null)bytes+=work.Portable.Charge(charged);
            return bytes;
        }
        return (item.Model?.Light?.Bytes??0)+(item.Model?.LightOnly==true?0:
          item.Rig.Geometry.Sum(g=>g.Vertices.LongLength*Vertex.Stride+g.Triangles.LongLength*4)
            +(item.Rig.Pixels?.Sum(p=>(long)p.StoredBytes)??0));
    }

    // Keep full clothing meshes, original attachments and AVFX-only items.
    // Under pressure drop optional lights as units, never individual draws
    // from a particle's lifetime. Retrying a smaller outfit loads them again.
    private static void FitLights(List<LoadedPiece> items,long room,int remaining,int layers,int count,bool relax){
        if(relax)return;
        int draws=0,triangles=0;
        foreach(var entry in items){
            if(entry.Model is not {LightOnly:true,Light:{} v})continue;
            draws+=v.Peak;triangles+=v.Triangles;
        }
        if(draws>128||triangles>240000)throw new InvalidDataException("装备光效过多，请减少部件");
        for(int i=0;i<items.Count;i++){
            var item=items[i];
            if(item.Model is not {LightOnly:false,Light:{} v} model)continue;
            if(draws+v.Peak>128||triangles+v.Triangles>240000||room<v.Bytes||remaining<v.Triangles||layers<=0||count<=0){
                items[i]=item with{Model=model with{Light=null,LightIssue="套装过大，暂未加载装备光效",Trimmed=true}};
                continue;
            }
            draws+=v.Peak;triangles+=v.Triangles;room-=v.Bytes;remaining-=v.Triangles;layers--;count--;
        }
        PortableLight.Fit(items,room);
    }

    // Spend the existing texture allowance on detail, without competing with
    // selected light-only and SlotFX projects for their geometry / textures.
    internal static int TextureBudget(int ordinary,bool effects)=>
        Math.Clamp(OutfitTextures.Limit/Math.Max(1,ordinary),4<<20,(effects?64:128)<<20);

    internal static OutfitLoad Load(ModIndex index,IReadOnlyList<OutfitPiece> selected,int race,int maxEffects,int maxLayers,
        Func<string,byte[]?>? vanilla,Func<string,bool> original,CancellationToken token,OutfitLoad? previous=null,RaceMap? races=null,
        Func<string,PenFile?>? skin=null,LocalMod? bodySkeleton=null,bool socketPhysics=false){
        // Both effective limits are captured on the UI thread. Never read a
        // mutable profile while the worker is assembling this selection.
        bool unlimited=maxEffects==int.MaxValue&&maxLayers==int.MaxValue;
        if(selected.Any(p=>p==null||!p.Sane))
            throw new InvalidDataException("套装中有无效的部件");
        var wardrobe=selected.Where(p=>p.Manual==null).ToArray();
        var manual=selected.Where(p=>p.Manual!=null).ToArray();
        if(wardrobe.Length>Outfit.MaxPieces||
            wardrobe.DistinctBy(p=>(p.Source,p.Key)).Count()!=wardrobe.Length||
            manual.DistinctBy(p=>p.Manual!.Id).Count()!=manual.Length)
            throw new InvalidDataException("套装中有重复或无效的部件");
        if(manual.Length>0){
            var missing=manual.Where(p=>index.Find(p) is not {Key.Effect:true,LightOnly:false}).Select(p=>p.Title).ToArray();
            if(missing.Length>0)throw new InvalidDataException("未找到 SlotFX 作品 · "+string.Join("、",missing));
        }
        // Allow removing entries one at a time after switching limits back on.
        // Neither new work nor a changed source can take this path.
        bool reducing=previous!=null&&manual.Length<previous.ManualItems.Length&&
            wardrobe.Length==previous.OutfitItems.Length&&wardrobe.Zip(previous.OutfitItems).All(x=>x.First.Matches(x.Second.Piece))&&
            manual.All(p=>previous.ManualItems.Any(x=>p.Manual!.Id==x.Piece.Manual!.Id&&p.Matches(x.Piece)));
        if(!unlimited&&!reducing&&manual.Length>maxEffects)throw new InvalidDataException("超过特效上限，可在显示选项中调整");
        var upgraded=Build(index,selected,race,maxEffects,maxLayers,vanilla,original,token,previous,races,skin,bodySkeleton,socketPhysics,true,unlimited,reducing);
        // If extra detail on an exceptionally dense set would breach the
        // total, release that attempt and retry the original equal quotas.
        return upgraded??Build(index,selected,race,maxEffects,maxLayers,vanilla,original,token,previous,races,skin,bodySkeleton,socketPhysics,false,unlimited,reducing)!;
    }
    private static OutfitLoad? Build(ModIndex index,IReadOnlyList<OutfitPiece> selected,int race,int maxEffects,int maxLayers,
        Func<string,byte[]?>? vanilla,Func<string,bool> original,CancellationToken token,OutfitLoad? previous,RaceMap? races,
        Func<string,PenFile?>? skin,LocalMod? bodySkeleton,bool socketPhysics,bool redistribute,bool unlimited,bool reducing){
        token.ThrowIfCancellationRequested();
        var items=new List<LoadedPiece>();
        int count=0,layers=0,triangles=0,manualTriangles=0;
        long bytes=0;
        // Resolve every key before allocating GPU or touching a live appearance.
        var parts=selected.Select(index.Require).ToArray();
        var maps=parts.Zip(selected,(part,piece)=>part.Resolve(piece)).ToArray();
        var coverage=EquipmentPolicy.Coverage(maps.Where(f=>!f.LightOnly),vanilla);
        int ordinary=maps.Count(f=>!f.Key.Effect&&!f.LightOnly);
        var order=redistribute?OutfitTextures.Plan(maps,selected):null;
        var shared=new OutfitTextures(previous);
        // A transform-only application of an already fitted set has the
        // same quotas. Reusing its trimmed blocks avoids restarting a clock.
        bool unchanged=previous!=null&&selected.Count==previous.Items.Length&&selected.Zip(previous.Items)
            .All(t=>t.First.Manual?.Id==t.Second.Piece.Manual?.Id&&t.First.Manual?.MoreLights==t.Second.Piece.Manual?.MoreLights&&
                t.First.Matches(t.Second.Piece));
        bool hasManual=selected.Any(p=>p.Manual!=null);
        bool relax=unlimited||reducing;
        if(relax)maxEffects=maxLayers=int.MaxValue;
        var charged=new HashSet<object>(ReferenceEqualityComparer.Instance);
        int available=OutfitTextures.Limit;
        for(int it=0;it<maps.Length;it++){
            int i=order?[it]??it;
            var (part,selection,map)=(parts[i],selected[i],maps[i]);
            int textureBudget=order==null?TextureBudget(ordinary,ordinary<maps.Length):
                OutfitTextures.Allowance(available,ordinary-it);
            token.ThrowIfCancellationRequested();
            try{
                LoadedPiece? item=previous?.Items.FirstOrDefault(x=>(x.Effect?.Trimmed!=true||selection.Manual!=null)&&x.Model?.Trimmed!=true&&
                    (x.Piece.Manual==null)==(selection.Manual==null)&&x.Piece.Matches(selection)&&(part.Key.Effect||previous.Race==race)
                    &&(x.Model==null||x.Model.Coverage==coverage&&x.Model.QualityBudget>=textureBudget&&
                       (x.Model.LightOnly||x.Model.MotionEnabled==socketPhysics)&&
                       (x.Rig.Pixels?.Sum(p=>(long)p.StoredBytes)??0)<=textureBudget));
                if(selection.Manual!=null){
                    // A duplicated work shares immutable geometry and pixels,
                    // never its pose, playback cursor, transform or lifetime.
                    // Do not mutate a piece still referenced by the live set.
                    bool prefer=selection.Manual.MoreLights;
                    var work=items.FirstOrDefault(x=>x.Piece.Manual?.MoreLights==prefer&&x.Piece.Matches(selection))?.Effect;
                    if(work==null&&item?.Effect is {} previousWork&&previousWork.Fresh(token))work=previousWork;
                    work??=items.FirstOrDefault(x=>x.Piece.Manual!=null&&x.Piece.Matches(selection))?.Effect;
                    if(work==null)work=LocalEffect.Load(map,original,token,vanilla,items,prefer);
                    else if(work.MoreLights!=prefer||work.Trimmed&&!unchanged)
                        work=work.Resample(prefer,items,vanilla,token);
                    var copy=selection.Copy();
                    copy.Manual!.Bind(work);
                    item=new(copy,part.Key,null,work);
                }else if(item==null){
                    if(part.Key.Effect){
                        var work=LocalEffect.Load(map,original,token,vanilla);
                        item=new(selection.Copy(),part.Key,null,work);
                    }else{
                        map.ReadOriginalImc(vanilla);
                        var files=MaterialLink.Resolve(index,part.Key,selection,token,map);
                        if(selection.Repairs.Count!=0)map.Repair=MaterialRepair.Resolve(part.Mod,selection,token);
                        var model=EquipmentModel.Load(map,race,vanilla,token,races,skin,selection.Stain1,selection.Stain2,coverage,
                            textureBudget,files,bodySkeleton,socketPhysics);
                        // Only newly loaded arrays are writable here. A
                        // reused rig may still be drawn by the current frame.
                        if(!model.LightOnly)shared.Share(model.Rig.Pixels,token);
                        item=new(selection.Copy(),part.Key,model,null);
                    }
                }
                // Saved placements are instance data. A reused mesh/program
                // must not bring the previous outfit's socket edits along.
                if(selection.Manual==null&&!SocketAdjustment.Same(item.Piece.Sockets,selection.Sockets))
                    item=item with{Piece=selection.Copy()};
                if(item.Effect is {} effect){
                    count++;layers+=effect.Project.Layers.Length;
                    if(!relax&&hasManual&&(manualTriangles+=item.Rig.TriangleCount)>Playback.TriangleBudget)
                        throw new InvalidDataException("本机特效模型超过 40 万面，请减少作品");
                }
                if(item.Model?.LightOnly==true){count++;layers++;}
                if(count>maxEffects||layers>maxLayers)
                    throw new InvalidDataException("超过特效上限，可在显示选项中调整");
                long required=Cost(item,charged,false);
                // Standalone SlotFX projects retain their own validated asset
                // bounds. Ordinary outfit geometry still has its original budget.
                if(relax&&(item.Effect!=null||item.Model?.LightOnly==true))required=0;
                if(item.Model is {LightOnly:false,Light:{} opt})required-=opt.Bytes;
                if(order!=null){
                    available-=item.Rig.Pixels?.Sum(p=>p.StoredBytes)??0;
                    if(available<0||item.Model?.Light!=null||bytes+required>256L<<20)return null;
                }
                if((triangles+=(relax&&item.Effect!=null?0:ModelTriangles(item))+(!relax&&item.Model is {LightOnly:true,Light:{} only}?only.Triangles:0))>600000||(bytes+=required)>256L<<20)
                    throw new InvalidDataException("套装过大，请减少部件");
                items.Add(item);
                if(order==null)FitLights(items,(256L<<20)-bytes,600000-triangles,maxLayers-layers,maxEffects-count,relax);
            }catch(FileNotFoundException e){
                throw new InvalidDataException(selection.Title+" · 资源缺失 "+Path.GetFileName(e.FileName));
            }catch(DirectoryNotFoundException){
                throw new InvalidDataException(selection.Title+" · 文件夹缺失，请刷新");
            }catch(Exception e)when(e is not OperationCanceledException){
                throw new InvalidDataException(selection.Title+" · "+e.GetBaseException().Message);
            }
        }
        token.ThrowIfCancellationRequested();
        // Check the optional socket sampler after the original fit. Never
        // displace an accepted garment, light, or neighbouring work for it.
        if(vanilla!=null)for(int i=0;i<items.Count;i++){
            var item=items[i];
            if(item.Effect is not {} trial||!TrialSampling.NeedsChange(trial,item.Piece))continue;
            var next=TrialSampling.Prepare(trial,vanilla,token);
            items[i]=item with{Effect=next};
            charged.Clear();
            if(!relax&&items.Sum(x=>Cost(x,charged,true))>256L<<20)
                items[i]=item with{Effect=trial with{MoreLights=next.MoreLights}};
        }
        // A pure request to fill gaps should never silently drop an existing
        // light from the same verified set while fitting the shared budget.
        if(hasManual&&previous!=null&&items.Count==previous.Items.Length&&
            items.Where(x=>x.Piece.Manual!=null).All(x=>x.Piece.Manual!.MoreLights)&&
            previous.ManualItems.Any(x=>!x.Piece.Manual!.MoreLights)&&
            items.Zip(previous.Items).All(x=>x.First.Piece.Manual?.Id==x.Second.Piece.Manual?.Id&&
                x.First.Piece.Matches(x.Second.Piece))){
            foreach(var (next,before) in items.Zip(previous.Items)){
                if(next.Piece.Manual==null||before.Effect?.Portable is not {} old||
                    !ReferenceEquals(next.Effect?.Project,before.Effect.Project))continue;
                if(next.Effect!.Portable?.Includes(old)!=true)throw new InvalidDataException("补全光效超出总预算");
            }
        }
        if(order!=null){
            var result=new LoadedPiece[items.Count];
            for(int j=0;j<items.Count;j++)result[order[j]]=items[j];
            return new(result,race);
        }
        return new(items.ToArray(),race){ReducingRack=reducing};
    }
    internal bool Prepare(Textures images){
        if(Ready||UploadError!=null)return Ready;
        bool done=true;
        foreach(var rig in Rigs){
            done&=images.Prepare(rig);
            if(images.Failed(rig))UploadError="贴图上传失败";
        }
        return Uploaded=done;
    }
}
