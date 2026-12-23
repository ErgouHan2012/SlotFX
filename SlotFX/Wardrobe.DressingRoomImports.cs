namespace SlotFX.Wardrobe;

internal sealed partial class DressingRoom
{
    private HashSet<string> disabledImports=new(StringComparer.Ordinal);
    private HashSet<string>? removedImports;
    private bool importSettingsChanged;
    // Tentative removal is a library filter only. It must never be saved as
    // a user preference when another setting is changed during a file operation.
    internal string? RemovingImport {get;set;}

    private bool PrivateImport(LocalMod? mod)=>mod is {Original:null}&&privateRoot.Length!=0&&
        string.Equals(Path.GetDirectoryName(mod.Folder),privateRoot,StringComparison.OrdinalIgnoreCase);
    internal int ImportMounts(string id)=>Rack.Count(x=>x.Piece.Source==id&&PrivateImport(loadedFrom?.Find(x.Piece)?.Mod));

    private void ObserveDisabledImports(){
        var hidden=config.DisabledImports.ToHashSet(StringComparer.Ordinal);
        if(RemovingImport!=null)hidden.Add(RemovingImport);
        if(disabledImports.SetEquals(hidden))return;
        disabledImports=hidden;
        importSettingsChanged=true;
        // Revocation does not depend on the next scan or upload succeeding.
        // This also runs when an older scan is still in flight.
        if(disabledImports.Count!=0)WithdrawImports(disabledImports);
    }

    private Task<ModIndex> ScanImports(string? directory){
        var disabled=disabledImports.ToArray();
        var known=new Dictionary<string,string>(StringComparer.Ordinal);
        if(previousManual!=null)foreach(var pair in previousManual.Imports)known.TryAdd(pair.Key,pair.Value);
        foreach(var mod in Index.Imports)known.TryAdd(mod.Id,mod.Folder);
        // A failed refresh can leave a good display from a previous index.
        // Watch only its live references, never every old deletion forever.
        if(current!=null&&loadedFrom!=null&&loadedFrom!=Index){
            var active=current.Items.SelectMany(x=>x.Piece.Materials.Select(m=>m.Source).Append(x.Piece.Source))
                .ToHashSet(StringComparer.Ordinal);
            foreach(var mod in loadedFrom.Imports)if(active.Contains(mod.Id))known.TryAdd(mod.Id,mod.Folder);
        }
        // This task alone writes the result. Poll only consumes it after
        // GetResult on that exact scan. Superseded scans never publish.
        var removed=removedImports=new HashSet<string>(StringComparer.Ordinal);
        return Task.Run(()=>{
            var next=IndependentLibrary.Profile(directory,privateRoot,disabled,lifetime);
            if(known.Count==0||!Directory.Exists(privateRoot))return next;
            foreach(var mod in next.Imports)known.Remove(mod.Id);
            foreach(var (id,path) in known){
                lifetime.ThrowIfCancellationRequested();
                // ModLibrary can skip locked or malformed metadata. Only a
                // missing package directory confirms removal from LocalMods.
                try{_=File.GetAttributes(path);}
                catch(Exception e)when(e is DirectoryNotFoundException or FileNotFoundException){removed.Add(id);}
                catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
            }
            return next;
        },lifetime);
    }

    private bool FinishImportScan(){
        bool edited=importSettingsChanged||removedImports is {Count:>0};
        if(removedImports is {Count:>0} removed)WithdrawImports(removed);
        removedImports=null;
        importSettingsChanged=false;
        return edited;
    }

    // An exact copy can have the same identifier AND leaf directory. The
    // projected index may temporarily expose the other copy after an IO error.
    // Only an explicit selection may switch a live work between libraries.
    private static (Guid,string,string) ImportInstance(OutfitPiece p)=>(p.Manual!.Id,p.Source,p.Key);
    private bool ChangesImportOrigin(OutfitLoad live,OutfitPiece[]? staged=null){
        if(loadedFrom==null||loadedFrom==Index)return false;
        bool Switched(LocalMod? a,LocalMod? b)=>a!=null&&b!=null&&PrivateImport(a)!=PrivateImport(b);
        var inherited=staged?.Where(p=>p.Manual!=null).Select(ImportInstance).ToHashSet();
        foreach(var item in live.Items){
            var piece=item.Piece;
            if(inherited!=null&&(piece.Manual==null||!inherited.Contains(ImportInstance(piece))))continue;
            if(Switched(loadedFrom.Find(piece)?.Mod,Index.Find(piece)?.Mod))return true;
            foreach(var link in piece.Materials)
                if(Switched(loadedFrom.Resources.FirstOrDefault(m=>m.Id==link.Source),
                            Index.Resources.FirstOrDefault(m=>m.Id==link.Source)))return true;
        }
        return false;
    }

    // Use the actual package that supplied the old part. A title, equipment
    // key, fingerprint or newly visible external namesake cannot prove it.
    private bool Removed(OutfitPiece p,ModIndex? source,HashSet<string> withdrawn)=>
        p.Manual!=null&&withdrawn.Contains(p.Source)&&PrivateImport(source?.Find(p)?.Mod??loadedFrom?.Find(p)?.Mod);
    private bool Unlinked(MaterialLink m,ModIndex? source,HashSet<string> withdrawn)=>
        withdrawn.Contains(m.Source)&&PrivateImport(source?.Resources.FirstOrDefault(r=>r.Id==m.Source)??
            loadedFrom?.Resources.FirstOrDefault(r=>r.Id==m.Source));
    private bool Revoked(OutfitPiece piece,ModIndex? source,HashSet<string> withdrawn)=>
        Removed(piece,source,withdrawn)||piece.Materials.Any(m=>Unlinked(m,source,withdrawn));
    private static bool SameSelection(OutfitPiece a,OutfitPiece b)=>
        a.Matches(b)&&Core.SocketAdjustment.Same(a.Sockets,b.Sockets)&&
        (a.Manual==null?b.Manual==null:b.Manual!=null&&a.Manual.Same(b.Manual));

    private void WithdrawImports(HashSet<string> withdrawn){
        var visible=current?.Items.Where(x=>!Revoked(x.Piece,loadedFrom,withdrawn)).ToArray();
        if(previousManual is {} undo&&undo.Imports.Keys.Any(withdrawn.Contains)){
            var safe=undo.Pieces.Where(p=>!withdrawn.Contains(p.Source)||!undo.Imports.ContainsKey(p.Source)).ToArray();
            foreach(var id in withdrawn)undo.Imports.Remove(id);
            previousManual=safe.Length==0?null:new(safe,undo.Imports);
        }
        if(previousManual is {} history&&visible!=null){
            var rack=visible.Where(x=>x.Piece.Manual!=null).ToArray();
            if(rack.Length==history.Pieces.Length&&rack.Zip(history.Pieces).All(t=>SameSelection(t.First.Piece,t.Second)))
                previousManual=null;
        }

        // Never edit the list a worker is decoding. Cancel any stale upload
        // and stage a deep copy without the withdrawn companion links.
        var staged=requested;
        var index=staged==null?loadedFrom:Index;
        // QueueAll copies unchanged neighbours into a new selection. If a
        // refresh skipped a folder, those IDs still belong to the live rack,
        // not to an external copy newly visible under the same source key.
        var inherited=staged!=null&&loadedFrom!=Index
            ?Rack.Select(x=>ImportInstance(x.Piece)).ToHashSet():null;
        ModIndex? Origin(OutfitPiece p)=>p.Manual!=null&&inherited?.Contains(ImportInstance(p))==true
            ?loadedFrom:index;
        bool staleMaterials=current?.OutfitItems.Any(x=>Revoked(x.Piece,loadedFrom,withdrawn))==true;
        if(staged==null?staleMaterials:staged.Any(p=>Revoked(p,Origin(p),withdrawn))){
            var kept=AllSelected.Where(p=>!Removed(p,Origin(p),withdrawn)).Select(p=>p.Copy()).ToArray();
            foreach(var item in kept)item.Materials.RemoveAll(m=>Unlinked(m,index,withdrawn));
            // Dropping the only staged edit must not restart survivors.
            if(kept.Length==0||!staleMaterials&&visible?.Length==kept.Length&&
                (requestedBody??OutfitBody.Current(config)).Matches(WornBody)&&
                visible.Zip(kept).All(t=>SameSelection(t.First.Piece,t.Second)))Cancel();
            else QueueAll(kept,requestedBody);
        }

        if(current is not {} old||visible==null||visible.Length==old.Items.Length)return;
        // Make the fallback itself safe before any loader can fail. Reuse
        // the already uploaded survivors, including shared textures and poses.
        pen.ResetWardrobe();ResetReservation();poses.Reset();slots=0;mountIssue=false;
        if(visible.Length==0){
            Retire();current=null;loadedFrom=null;
            return;
        }
        var next=new OutfitLoad(visible,old.Race){Uploaded=old.Uploaded,UploadError=old.UploadError};
        RetireMissing(next);
        if(staleMaterials){
            clothing.RemoveAll(g=>!next.OutfitItems.Any(x=>ReferenceEquals(g.Model,x.Model)));
            ActiveOutfit=new object();
        }
        current=next;
    }
}
