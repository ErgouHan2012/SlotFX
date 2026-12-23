using SlotFX.Core;
using System.Text.RegularExpressions;

namespace SlotFX.Game;

// Only the Penumbra player uses this interface. No game address or function is read from a work.
internal interface IActorApi:IDisposable
{
    bool Online {get;}
    event Action<nint>? Removed;
    nint Create(string path,nint owner);
    bool IsActorEffect(nint effect);
    void Move(nint effect,Vector3 position);
    void Release(nint effect);
}

// Game removal can precede our equipment update. A lease, not a pointer alone, owns a layer.
// Creation, motion and explicit release are serialized on the framework thread. The removal
// callback can also run on another thread and only invalidates ownership.
internal sealed class ActorEffects:IAvfxPlayer
{
    private readonly IActorApi api;
    private readonly object gate=new();
    private readonly Dictionary<nint,Lease> owned=new();
    private readonly HashSet<nint> early=new();
    private volatile bool closed;
    private bool opening,unexpectedType;
    private static readonly Regex Allowed=new(
        @"\Avfx/common/eff/slotfx(?:2[a-f0-9]{20}l(?:0[0-9]|1[01])|3s12m000[1-6]|3s(?:0[0-9]|13)m(?!0000)[0-9]{4}|3s1[01]m(?!0000)[0-9]{4}b(?!0000)[0-9]{4})\.avfx\z",
        RegexOptions.CultureInvariant);
    internal ActorEffects(IActorApi api){
        this.api=api;
        api.Removed+=Forget;
    }
    private const int Capacity=41;
    private bool unlimited;
    internal bool Unlimited {set{lock(gate)unlimited=value;}}
    private bool AtCapacity=>!unlimited&&owned.Count>=Capacity;
    internal bool Full {get{lock(gate)return AtCapacity;}}
    public bool Online=>!closed&&api.Online;
    private void Forget(nint effect){
        lock(gate){
            owned.Remove(effect);
            if(opening)early.Add(effect);
        }
    }
    private sealed class Lease(ActorEffects host,nint effect):IEffect
    {
        internal readonly nint Address=effect;
        public bool Alive=>host.Alive(this);
        public void Position(Vector3 position)=>host.Move(this,position);
        public void Dispose()=>host.Close(this);
    }
    private bool Owns(Lease lease)=>owned.TryGetValue(lease.Address,out var current)&&ReferenceEquals(current,lease);
    private bool Alive(Lease lease){
        lock(gate)return Online&&Owns(lease);
    }
    private static bool Safe(Vector3 p)=>p.LengthSquared()<=1e10f; // Also rejects NaN and infinity.
    private void Move(Lease lease,Vector3 position){
        lock(gate){
            if(!Online||!Owns(lease))return;
            if(!Safe(position))throw new InvalidOperationException("光效挂点坐标异常");
            if(!api.IsActorEffect(lease.Address)){
                owned.Remove(lease.Address);
                throw new InvalidOperationException("光效已变更，已停止定位");
            }
            api.Move(lease.Address,position);
        }
    }
    private void Close(Lease lease){
        lock(gate){
            if(!Owns(lease))return;
            owned.Remove(lease.Address);
            // The destructor can synchronously notify us again. Drop ownership first.
            if(api.Online&&api.IsActorEffect(lease.Address))api.Release(lease.Address);
        }
    }
    public IEffect Spawn(EffectLayer layer,ActorId actor,Vector3 position){
        if(actor.Address==0||!Safe(position)||layer.GamePath.Length>64||(!Allowed.IsMatch(layer.GamePath)&&
            !(layer.Info.NeedsWorldPosition&&Footprints.FootprintFormat.TryRoot(layer.GamePath,out var root)
               &&root.Layer==Footprints.StepLayer.Effect)))
            throw new InvalidOperationException("仅允许当前装备的 SlotFX 角色光效");
        lock(gate){
            if(unexpectedType)throw new InvalidOperationException("角色光效类型不匹配，当前会话已暂停创建");
            if(!Online||opening||AtCapacity)throw new InvalidOperationException("内置光效未就绪或超过预算");
            opening=true;
        }
        try{
            var effect=api.Create(layer.GamePath,actor.Address);
            lock(gate){
                if(closed||effect==0||early.Contains(effect)||owned.ContainsKey(effect))
                    throw new InvalidOperationException("未取得有效的角色光效，请检查游戏版本和作品");
                if(!api.IsActorEffect(effect)){
                    unexpectedType=true;
                    throw new InvalidOperationException("光效类型与已核对的游戏版本不同，已暂停创建");
                }
                var lease=new Lease(this,effect);
                owned.Add(effect,lease);
                return lease;
            }
        }finally{
            lock(gate){opening=false;early.Clear();}
        }
    }
    public void Detach(){
        Lease[] current;
        lock(gate){
            if(closed)return;
            closed=true;current=owned.Values.ToArray();
        }
        try{
            foreach(var lease in current){
                try{Close(lease);}catch(Exception){/* Never retry a partially released object. */}
            }
        }finally{
            api.Removed-=Forget;
            api.Dispose();
        }
    }
}
