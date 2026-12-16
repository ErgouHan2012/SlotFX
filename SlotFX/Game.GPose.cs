using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using SlotFX.Core;
using GameObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace SlotFX.Game;

internal enum PlaybackScene { World, GPose, Cutscene }

// The game can set one or more event conditions during GPose. These signals
// must come from the same framework tick for playback and for diagnostics.
internal readonly record struct SceneSignals(bool GPose,bool Event35,bool Movie58,bool Movie78,bool Host)
{
    internal bool Cutscene=>Event35||Movie58||Movie78||Host;
    internal PlaybackScene Mode=>GPose?PlaybackScene.GPose:Cutscene?PlaybackScene.Cutscene:PlaybackScene.World;
}

// Client slots can be allocated in party order. A slot identifies a copy,
// never a player. Resolve every candidate to its current world character.
internal sealed class GPoseActors(IDalamudPluginInterface pi,IObjectTable objects)
{
    internal const int First=200, End=440;
    internal enum Match { Mapped, Entity, HomeWorld, Missing, Unavailable, Stale, Invalid, Ambiguous }
    internal enum Result { Pending, Selected, Duplicate, NotPaired, Distance, Hidden, NoCollection, Collection }
    internal readonly record struct Link(IGameObject Copy,IPlayerCharacter Source,int Depth,bool Fallback);
    private readonly record struct Trace(int Index,int Parent,int Owner,Match How,Result Outcome);
    private readonly List<Trace> traces=[];
    private readonly List<Link> links=[];
    private readonly HashSet<ushort> occupied=[];
    private readonly HashSet<ushort> observed=[];
    private ICallGateSubscriber<int,int>? parent;
    private bool ipcUnavailable;
    internal IReadOnlyList<Link> Links=>links;
    internal int Peers=>observed.Count;
    internal bool LocalFallback {get;private set;}
    internal bool HasOriginal {get;private set;}
    internal bool HasCandidates=>traces.Count!=0;
    internal void Reset(){
        links.Clear();traces.Clear();occupied.Clear();observed.Clear();parent=null;
        ipcUnavailable=LocalFallback=HasOriginal=false;
    }
    internal void FinishFrame()=>links.Clear();
    private int Lookup(int index){
        if(ipcUnavailable)return -2;
        try{
            parent??=pi.GetIpcSubscriber<int,int>("Penumbra.GetCutsceneParentIndex");
            return parent.InvokeFunc(index);
        }catch(Exception){parent=null;ipcUnavailable=true;return -2;}
    }
    internal static bool Subject(IGameObject obj)=>obj.ObjectIndex is >=First and <End &&
        obj.Address!=0&&obj.IsValid()&&obj.ObjectKind is ObjectKind.Pc or ObjectKind.BattleNpc or ObjectKind.EventNpc or ObjectKind.Cutscene;
    private bool Present(IGameObject actor)=>actor.Address!=0&&actor.IsValid()&&actor.ObjectIndex<objects.Length&&
        objects.GetObjectAddress(actor.ObjectIndex)==actor.Address;

    private IPlayerCharacter? TraceOwner(IGameObject copy,int first,out int depth){
        // Only follow live client copies to a live world player. A dangling,
        // conflicting or cyclic link must not fall through to identity matching.
        depth=0;int i=first;
        Span<int> seen=stackalloc int[8];
        seen[0]=copy.ObjectIndex;
        while(depth<seen.Length){
            depth++;
            if(i<0||i>=objects.Length||i>=End||seen[..depth].Contains(i))return null;
            if(i<First){
                if(objects[i] is not IPlayerCharacter source||source.ObjectIndex!=i||
                   !Present(source)||source.Address==copy.Address)return null;
                return source;
            }
            if(depth==seen.Length||objects[i] is not {} link||link.ObjectIndex!=i||
               !Subject(link)||!Present(link))return null;
            seen[depth]=i;
            i=Lookup(i);
        }
        return null;
    }
    private static Match MatchLocal(IGameObject copy,IPlayerCharacter me){
        // Never infer remote permissions. For local fallback use explicit
        // player identity, not position in the table or display name alone.
        if(copy is not IPlayerCharacter pc||copy.Address==me.Address)return Match.Missing;
        uint entity=pc.EntityId;
        if(entity is not (0 or 0xE0000000 or uint.MaxValue)&&entity==me.EntityId)return Match.Entity;
        uint world=pc.HomeWorld.RowId;
        if(world is 0 or >=65535||me.HomeWorld.RowId!=world)return Match.Missing;
        string? name=me.Name?.TextValue;
        return !string.IsNullOrWhiteSpace(name)&&string.Equals(name,pc.Name?.TextValue,StringComparison.Ordinal)
            ?Match.HomeWorld:Match.Missing;
    }
    internal void Scan(IPlayerCharacter? player,bool story){
        links.Clear();traces.Clear();occupied.Clear();observed.Clear();
        ipcUnavailable=LocalFallback=false;
        HasOriginal=player!=null&&player.ObjectIndex==0&&Present(player);
        if(!HasOriginal)return;
        int fallback=-1;
        bool mapped=false;
        IGameObject? possible=null;
        foreach(var copy in objects.ClientObjects){
            if(!Subject(copy))continue;
            int slot=copy.ObjectIndex;
            if(!Present(copy)||copy.Address==player!.Address){
                traces.Add(new(slot,-1,-1,Match.Stale,Result.Pending));continue;
            }
            int first=Lookup(slot);
            if(first>=0){
                var source=TraceOwner(copy,first,out int depth);
                if(source==null||source.ObjectIndex==0&&source.Address!=player.Address){
                    traces.Add(new(slot,first,-1,Match.Invalid,Result.Pending));continue;
                }
                mapped|=source.ObjectIndex==0;
                links.Add(new(copy,source,depth,false));
                traces.Add(new(slot,first,source.ObjectIndex,Match.Mapped,Result.Pending));
                continue;
            }
            Match how=Match.Missing;
            if(!story){
                try{how=MatchLocal(copy,player);}
                catch(Exception){how=Match.Unavailable;}
            }
            if(how is Match.Entity or Match.HomeWorld){
                if(fallback==-1){fallback=traces.Count;possible=copy;}
                else{
                    if(fallback>=0)traces[fallback]=traces[fallback] with{How=Match.Ambiguous};
                    fallback=-2;how=Match.Ambiguous;
                }
            }else if(first==-2)how=Match.Unavailable;
            traces.Add(new(slot,first,-1,how,Result.Pending));
        }
        if(fallback>=0){
            if(!mapped){
                links.Add(new(possible!,player!,1,true));
                traces[fallback]=traces[fallback] with{Owner=0};
            }else traces[fallback]=traces[fallback] with{How=Match.Ambiguous};
        }
        // Prefer direct copies over duplicates made from another copy.
        if(links.Count>1)links.Sort(static (a,b)=>a.Depth!=b.Depth?a.Depth.CompareTo(b.Depth):
            a.Copy.ObjectIndex.CompareTo(b.Copy.ObjectIndex));
    }
    internal void ChooseLocal(Link link){
        LocalFallback=link.Fallback;
        Mark(link.Copy.ObjectIndex,Result.Selected);
    }
    internal void Mark(ushort index,Result outcome){
        for(int i=0;i<traces.Count;i++){
            if(traces[i].Index!=index)continue;
            traces[i]=traces[i] with{Outcome=outcome};return;
        }
    }
    internal bool Claimed(ushort index)=>occupied.Contains(index);
    internal void Observe(ushort index)=>observed.Add(index);
    internal void Claim(ushort index){observed.Add(index);occupied.Add(index);}
    // Stored diagnostic data contains only slot numbers and status codes.
    internal string Describe(bool en){
        if(!HasOriginal)return en?"world player unavailable":"普通场景角色不可用";
        if(!HasCandidates)return en?"no character copies":"尚未发现分身";
        var list=new List<string>();
        foreach(var t in traces){
            if(list.Count==12){list.Add("…");break;}
            var target=t.Owner>=0?t.Owner.ToString():"?";
            if(t.Parent>=0&&t.Parent!=t.Owner)target=t.Parent+"→"+target;
            string how=t.How switch {
                Match.Mapped=>t.Owner==0?(en?"self":"本人"):(en?"player":"其他玩家"),
                Match.Entity=>en?"self ID":"本人编号",
                Match.HomeWorld=>en?"self world":"本人同服同名",
                Match.Unavailable=>en?"IPC unavailable":"映射接口不可用",
                Match.Stale=>en?"stale":"对象已更换",
                Match.Invalid=>en?"invalid owner":"来源无效",
                Match.Ambiguous=>en?"ambiguous":"重复候选",
                _=>en?"unmapped":"没有映射"
            };
            string state=t.Outcome switch {
                Result.Duplicate=>en?" duplicate":" 重复",
                Result.NotPaired=>en?" unpaired":" 未配对",
                Result.Distance=>en?" far":" 超出距离",
                Result.Hidden=>en?" not ready":" 未就绪",
                Result.NoCollection=>en?" collection pending":" 等待收藏集",
                Result.Collection=>en?" ready":" 已确认",
                _=>""
            };
            list.Add($"{t.Index}→{target} {how}{state}");
        }
        return string.Join(" · ",list);
    }
}

internal unsafe static partial class Scene
{
    // The world character may be hidden while posing. Only its identity and
    // draw token are used for authorization, never its equipment or transform.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static Status ReadPose(IGameObject copy,IPlayerCharacter source,uint zone,Span<Gear> gear,
        out ActorId id,out Matrix4x4 anchor,out HandReadings hands,bool story=false)
    {
        gear.Clear();id=default;anchor=default;hands=default;
        if(!CanReadScene)return Status.IncompatibleLayout;
        if(!GPoseActors.Subject(copy)||!source.IsValid()||source.Address==0||
           source.Address==copy.Address||source.ObjectIndex>=GPoseActors.First)return Status.Inactive;
        var status=ReadCore(copy,zone,gear,out id,out anchor);
        if(status!=Status.Ready)return status;
        id=id with {PoseSource=new(source.GameObjectId,source.ObjectIndex,source.Address,
            (nint)((GameObject*)source.Address)->DrawObject,story)};
        if(gear.Length>(int)Slot.OffHand&&Compatibility.CanReadHands&&copy is ICharacter)
            hands=ReadHands(id.Address,gear);
        return Status.Ready;
    }
}
