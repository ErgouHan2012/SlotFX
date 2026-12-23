using SlotFX.Core;

namespace SlotFX.Wardrobe;

// Only library keys, verified work identities and user settings are saved.
// Actor identity, native handles, playback clocks and files stay in memory.
[Serializable]
public sealed class EffectInstance
{
    public Guid Id;
    public string Work="",Fingerprint="",Layers="";
    // Zero is the authored primary, including v1 templates without this field.
    // The pinned entry fingerprint covers the ordered pose texture references.
    public int Motion;
    // Independent of the four legacy preview ordinals. Only a verified
    // embedded library can restore a manual override. Never save play time.
    public int EmoteMotion;
    [NonSerialized] internal uint EmoteReplay;
    public bool Visible=true,Lights=true,MoreLights;
    public float Size=1,X,Y,Z,Pitch,Yaw,Roll;
    public SocketAdjustment[]? Sockets;

    internal static EffectInstance Create()=>new(){Id=Guid.NewGuid()};
    internal EffectInstance Copy(){
        var result=(EffectInstance)MemberwiseClone();
        result.Sockets=Sockets?.ToArray();
        return result;
    }
    internal bool Same(EffectInstance other)=>Id==other.Id&&Work==other.Work&&Fingerprint==other.Fingerprint&&Layers==other.Layers
        &&Motion==other.Motion&&EmoteMotion==other.EmoteMotion&&EmoteReplay==other.EmoteReplay
        &&Visible==other.Visible&&Lights==other.Lights&&MoreLights==other.MoreLights&&Size==other.Size&&X==other.X&&Y==other.Y&&Z==other.Z
        &&Pitch==other.Pitch&&Yaw==other.Yaw&&Roll==other.Roll&&SocketAdjustment.Same(Sockets,other.Sockets);
    private static bool Digest(string value)=>value is {Length:64}&&value.AsSpan().IndexOfAnyExcept("0123456789abcdef")<0;
    internal bool Pinned=>Work is {Length:24}&&Work.StartsWith("pen.",StringComparison.Ordinal)&&
        Work.AsSpan(4).IndexOfAnyExcept("0123456789abcdef")<0&&Digest(Fingerprint)&&Digest(Layers);
    internal bool Sane=>Id!=Guid.Empty&&(Work==""&&Fingerprint==""&&Layers==""&&Motion==0||Pinned&&Motion is >=0 and <=3)
        &&(EmoteMotion==0||Pinned&&Motion==0&&EmoteMotion is >0 and <=EmoteSet.MaxTracks)
        &&Size is >=.05f and <=5&&X is >=-5 and <=5&&Y is >=-5 and <=5&&Z is >=-5 and <=5
        &&Pitch is >=-180 and <=180&&Yaw is >=-180 and <=180&&Roll is >=-180 and <=180
        &&SocketAdjustment.Valid(Sockets);
    internal void Bind(LocalEffect effect){
        var value=effect.Project;
        if(!Sane||Pinned&&(Work!=value.Spec.Id||Fingerprint!=value.Fingerprint||Layers!=effect.LayerFingerprint))
            throw new InvalidDataException("作品版本已变更，请重新添加");
        if(!effect.HasMotion(Motion,EmoteMotion))throw new InvalidDataException("作品中没有可用的对应动作");
        Work=value.Spec.Id;Fingerprint=value.Fingerprint;Layers=effect.LayerFingerprint;
        if(!Pinned)throw new InvalidDataException("无法核对作品版本");
    }
    internal void Reset(){Size=1;X=Y=Z=Pitch=Yaw=Roll=0;Sockets=null;}
    internal Matrix4x4 Transform {
        get{
            const float rad=MathF.PI/180;
            return Matrix4x4.CreateScale(Size)*Matrix4x4.CreateFromYawPitchRoll(Yaw*rad,Pitch*rad,Roll*rad)*
                Matrix4x4.CreateTranslation(X,Y,Z);
        }
    }
}

[Serializable]
public sealed class EffectTemplate
{
    internal const int MaxSaved=100;
    public int Version=1;
    public Guid Id;
    public string Name="";
    public bool Single;
    public List<OutfitPiece> Pieces=[];

    internal bool Sane=>Version==1&&Id!=Guid.Empty&&!string.IsNullOrWhiteSpace(Name)&&Name.Length<=80
        &&!Name.Any(char.IsControl)&&Pieces is {Count:>0}&&(!Single||Pieces.Count==1)
        &&Pieces.All(x=>x!=null&&x.Sane&&x.Manual is {Pinned:true})
        &&Pieces.DistinctBy(x=>x.Manual!.Id).Count()==Pieces.Count;
    internal static EffectTemplate Capture(string name,IEnumerable<LoadedPiece> rack,Guid single=default,Guid replace=default){
        var result=new EffectTemplate{Name=name.Trim(),Single=single!=Guid.Empty,Id=replace==Guid.Empty?Guid.NewGuid():replace};
        foreach(var item in rack){
            if(item.Effect==null||item.Piece.Manual is not {} stamp||result.Single&&stamp.Id!=single)continue;
            result.Pieces.Add(item.Piece.Copy());
        }
        if(!result.Sane)throw new InvalidDataException("请先添加特效并填写有效名称");
        return result;
    }
    // Reapply a style to its own entry, or to the selected copy of that work.
    // Applying a group always restores its original independent identifiers.
    internal OutfitPiece[] Restore(IReadOnlyList<OutfitPiece> current,Guid target=default){
        if(!Sane)throw new InvalidDataException("特效模板已失效");
        if(!Single)return Pieces.Select(p=>p.Copy()).ToArray();
        var style=Pieces[0].Copy();
        var list=current.Select(x=>x.Copy()).ToList();
        int index=target==Guid.Empty?-1:list.FindIndex(x=>x.Manual!.Id==target&&x.Same(style));
        if(index<0)index=list.FindIndex(x=>x.Manual!.Id==style.Manual!.Id);
        if(index<0)list.Add(style);
        else{
            style.Manual!.Id=list[index].Manual!.Id;
            list[index]=style;
        }
        return list.ToArray();
    }
}
