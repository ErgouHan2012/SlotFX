using SlotFX.Core;

namespace SlotFX.Wardrobe;

internal sealed partial class DressingRoom
{
    private sealed class LocalPlayback(LocalEffect work,OutfitPiece piece,Action<string> report)
    {
        internal LocalEffect Work=work;
        internal readonly LocalAnimation Player=new(work,report);
        internal OutfitPiece Piece=piece;
        internal bool Playing,Lights;
        internal bool Matches(LoadedPiece next)=>Piece.Manual?.Id==next.Piece.Manual?.Id&&
            (ReferenceEquals(next.Effect,Work)||next.Effect is {} effect&&
                (Piece.Manual!=null||Piece.Matches(next.Piece)&&ReferenceEquals(Work.Mounts,effect.Mounts))&&
                ReferenceEquals(Work.Project,effect.Project)&&ReferenceEquals(Work.Bones,effect.Bones));
        internal void Adopt(LoadedPiece next){
            if(!ReferenceEquals(Work,next.Effect)){
                Player.ReplaceSampling(next.Effect!);
                Work=next.Effect!;
            }
            Piece=next.Piece;
        }
    }

    internal IReadOnlyList<LoadedPiece> Rack=>current?.ManualItems??Array.Empty<LoadedPiece>();
    internal int RackIndexOf(Instance instance){
        foreach(var a in animations){
            if(a.Piece.Manual==null||!a.Player.Owns(instance))continue;
            for(int i=0;i<Rack.Count;i++)if(ReferenceEquals(Rack[i].Piece,a.Piece))return i;
        }
        return -1;
    }
    internal OutfitPiece[] ManualSelection=>AllSelected.Where(p=>p.Manual!=null).ToArray();
    // Remember provenance with the undo snapshot only. A removed private
    // package may no longer be in the index when undo is invoked.
    private sealed record RackUndo(OutfitPiece[] Pieces,Dictionary<string,string> Imports);
    private RackUndo? previousManual;
    internal bool CanRestore=>previousManual!=null;
    private OutfitPiece[] Snapshot()=>Rack.Select(x=>x.Piece.Copy()).ToArray();
    private void SaveManual(){
        var snapshot=Snapshot();
        var imports=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var p in snapshot)
            if(loadedFrom?.Find(p)?.Mod is {} mod&&PrivateImport(mod))imports.TryAdd(mod.Id,mod.Folder);
        previousManual=new(snapshot,imports);
    }
    private void RememberManual(LoadedPiece[] next){
        if(Rack.Count==next.Length&&Rack.Zip(next).All(t=>t.First.Piece.Matches(t.Second.Piece)&&
            t.First.Piece.Manual!.Same(t.Second.Piece.Manual!)))return;
        SaveManual();
    }

    internal void SetRack(IEnumerable<OutfitPiece> selection){
        var items=selection.ToArray();
        if(items.Any(x=>x.Manual==null||!x.Sane)){Error="特效栏包含无效项目";return;}
        QueueAll(Selection.Concat(items),requestedBody);
        if(clear&&requested==null&&Rack.Count!=0)SaveManual();
    }
    internal void UndoRack(){
        if(previousManual!=null&&!Loading)SetRack(previousManual.Pieces);
    }
    internal Guid AddEffect(OutfitPiece value){
        var next=value.Copy();
        next.Manual=EffectInstance.Create();
        next.Sockets=null;
        var current=ManualSelection;
        next.Manual.MoreLights=current.Length>0&&current.All(x=>x.Manual!.MoreLights);
        SetRack(current.Append(next));
        return next.Manual.Id;
    }
    internal void PreferCoverage(bool active){
        if(Loading||Rack.Count==0||Rack.All(p=>p.Piece.Manual!.MoreLights==active))return;
        // A single transaction keeps copies sharing one program. Never fit
        // a mixed intermediate state at the expense of the visible scene.
        var items=Snapshot();
        foreach(var piece in items)piece.Manual!.MoreLights=active;
        SetRack(items);
    }
    internal Guid DuplicateEffect(Guid id){
        var items=ManualSelection;
        if(items.FirstOrDefault(p=>p.Manual!.Id==id) is not {} source)return Guid.Empty;
        var copy=source.Copy();copy.Manual!.Id=Guid.NewGuid();
        SetRack(items.Append(copy));
        return copy.Manual.Id;
    }
    internal void EditEffect(Guid id,OutfitPiece value){
        var items=ManualSelection;
        int at=Array.FindIndex(items,p=>p.Manual!.Id==id);
        if(at<0||!items[at].Same(value))return;
        var updated=value.Copy();
        updated.Sockets=null;
        var controls=items[at].Manual!.Copy();
        if(!items[at].Matches(updated))controls.Sockets=null;
        // Only an explicit edit may bind a new combination of model/effects.
        if(controls.Motion==0&&controls.EmoteMotion==0||!items[at].Matches(updated)){
            controls.Work=controls.Fingerprint=controls.Layers="";
            controls.Motion=controls.EmoteMotion=0;
            controls.EmoteReplay=0;
        }
        updated.Manual=controls;
        items[at]=updated;
        SetRack(items);
    }
    internal void RemoveEffect(Guid id)=>SetRack(ManualSelection.Where(p=>p.Manual!.Id!=id));
    internal void ApplyTemplate(EffectTemplate template,Guid target=default){
        if(!template.Sane){Error="特效模板已失效";return;}
        SetRack(template.Restore(ManualSelection,target));
    }
    // A slider edits only this instance on the update/UI lock. It must
    // never restart an async decode or change the sampled animation epoch.
    internal bool Tune(EffectInstance next,bool remember=true){
        if(Loading||!next.Sane||!next.Pinned)return false;
        if(Rack.FirstOrDefault(x=>x.Piece.Manual!.Id==next.Id) is not {} item)return false;
        var old=item.Piece.Manual!;
        if(old.Work!=next.Work||old.Fingerprint!=next.Fingerprint||old.Layers!=next.Layers||
            old.MoreLights!=next.MoreLights||old.Same(next)||item.Effect?.HasMotion(next.Motion,next.EmoteMotion)!=true)return false;
        if(remember)SaveManual();
        item.Piece.Manual=next.Copy();
        Error=null;
        return true;
    }

    internal int ReservedWorks {get;private set;}
    internal int ReservedLayers {get;private set;}
    internal int ReservedTriangles {get;private set;}
    internal int Limited {get;private set;}
    private void ResetReservation(){
        ReservedWorks=ReservedLayers=ReservedTriangles=Limited=0;
        foreach(var a in animations)a.Playing=a.Lights=false;
    }
    private void ReserveEffects(OutfitLoad set){
        // An already committed set can outlive a reduction of the display
        // limits. Pause excess entries without destroying the user's list.
        ReservedLayers=config.PenLights?poses.Lights:0;
        foreach(var item in set.Items){
            if(item.Effect is not {} work||item.Piece.Manual is {Visible:false})continue;
            var project=work.Project;
            var lights=config.PenLights&&item.Piece.Manual is not {Lights:false};
            int layers=lights?project.Layers.Length:0;
            int triangles=item.Rig.TriangleCount;
            if(!config.UnlimitedEffects&&(ReservedWorks>=config.MaxInstances||ReservedLayers+layers>config.MaxLayers||
                set.ManualItems.Length>0&&ReservedTriangles+triangles>Playback.TriangleBudget)){Limited++;continue;}
            foreach(var a in animations){
                if(!a.Matches(item))continue;
                a.Playing=true;a.Lights=lights;
                ReservedWorks++;ReservedLayers+=layers;
                ReservedTriangles=(int)Math.Min(int.MaxValue,(long)ReservedTriangles+triangles);
                pen.ReserveLocal(project);
                slots|=1<<(int)item.Key.Slot;
                break;
            }
        }
    }
}
