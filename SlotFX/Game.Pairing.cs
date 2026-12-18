using System.Security.Cryptography;
using Dalamud.Plugin;
using SlotFX.Core;

namespace SlotFX.Game;

internal static class Proof
{
    // The only accepted remote identifier is a known visual resource declared in an already installed local pack.
    internal static bool Allowed(bool handled, bool assigned, bool optedIn, bool sameGear,
                                 string? expected,string? seen,bool separateCollection)
        =>handled && assigned && optedIn && sameGear && separateCollection && expected is {Length:64} &&
          string.Equals(expected,seen,StringComparison.OrdinalIgnoreCase);
    internal static string? HashFile(string fullPath)
    {
        if(!Path.IsPathFullyQualified(fullPath)||fullPath.StartsWith(@"\\",StringComparison.Ordinal))return null;
        var info=new FileInfo(fullPath);
        if(!info.Exists||info.Length is <12 or >2*1024*1024||info.Attributes.HasFlag(FileAttributes.ReparsePoint))return null;
        using var stream=info.Open(FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(stream.Length is <12 or >2*1024*1024)return null;
        var b=new byte[stream.Length];
        stream.ReadExactly(b);
        if(!b.AsSpan(0,4).SequenceEqual("XFVA"u8)||BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4))!=b.Length-8)return null;
        return Convert.ToHexStringLower(SHA256.HashData(b));
    }
}

internal sealed class Pairing(IDalamudPluginInterface pi,Vfx vfx,Func<IEnumerable<nint>> playerAddresses)
{
    private readonly Dictionary<string,(long Size,long Stamp,string? Digest)> seen=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(ActorId,string),bool> verified=new();
    private readonly HashSet<nint> active=new(),players=new();
    private double nextScan;
    private string? service;
    internal string? Service=>service;
    internal int Handled=>active.Count;
    internal bool HasPeer(nint local)=>local!=0&&players.Count>(players.Contains(local)?1:0);
    internal int Verified=>verified.Count(k=>k.Value);
    internal string Status{get;private set;}="未启用双端显示";
    internal string LastReason{get;private set;}="";
    private string? Digest(string remote){
        if(string.IsNullOrEmpty(remote)||!Path.IsPathFullyQualified(remote)||remote.StartsWith(@"\\",StringComparison.Ordinal))return null;
        var f=new FileInfo(remote);
        if(!f.Exists)return null;
        var stamp=f.LastWriteTimeUtc.Ticks;
        if(!seen.TryGetValue(remote,out var hit)||hit.Size!=f.Length||hit.Stamp!=stamp)
            seen[remote]=hit=(f.Length,stamp,Proof.HashFile(remote));
        return hit.Digest;
    }
    internal string CheckSender(Project p,Gear gear){
        var s=p.Spec.MareSignal;
        if(s==null)return "这件作品仅适用于本机";
        if(!p.Spec.Equipment.Matches(gear))return "当前穿戴与作者绑定不符";
        try{
            if(!pi.GetIpcSubscriber<bool>("Penumbra.GetEnabledState").InvokeFunc())return "等待 Penumbra";
            var current=vfx.PlayerPath(s.GamePath);
            if(string.IsNullOrEmpty(current)||!Path.IsPathFullyQualified(current))return "未解析到本人配套光效，请核对收藏集";
            if(string.Equals(current,vfx.DefaultPath(s.GamePath),StringComparison.OrdinalIgnoreCase))
                return "配套光效也在默认收藏集生效，请改为仅本人启用";
            if(!string.Equals(Digest(current),s.Sha256,StringComparison.OrdinalIgnoreCase))return "本人配套光效的文件版本不匹配";
            return "本人装备和光效指纹匹配，仍需在观看端确认是否收到";
        }catch(Exception){return "本机光效检查暂不可用";}
    }
    internal void Reset()
    {
        nextScan=0;service=null;verified.Clear();active.Clear();players.Clear();seen.Clear();LastReason="";
        Status="未启用双端显示";
    }
    internal bool Poll(double now)
    {
        if(now<nextScan)return active.Count>0;
        nextScan=now+.5;
        active.Clear();players.Clear();verified.Clear();service=null;LastReason="";
        try{
            if(!pi.GetIpcSubscriber<bool>("Penumbra.GetEnabledState").InvokeFunc()){Status="等待 Penumbra";return false;}
            var loaded=pi.InstalledPlugins.Where(t=>t.IsLoaded).Select(t=>t.InternalName).ToHashSet();
            // Each provider may handle different actors. A plugin still starting
            // up must not prevent discovery through the other providers.
            bool found=false;
            void Collect(string internalName,string ipc){
                if(!loaded.Contains(internalName))return;
                found=true;
                List<nint>? list;
                try{list=pi.GetIpcSubscriber<List<nint>>(ipc+".GetHandledAddresses").InvokeFunc();}
                catch(Exception){return;}
                service=service==null?ipc:service+" / "+ipc;
                if(list!=null)foreach(var a in list)if(a!=0)active.Add(a);
            }
            Collect("LightlessSync","LightlessSync");
            Collect("MareSempiterne","PlayerSync");
            Collect("MareSynchronos","MareSynchronos");
            if(service==null){
                Status=found?"同步接口不可用，请核对同步插件版本":"等待 Lightless、PlayerSync 或 Mare";
                return false;
            }
            // IPC may also list a local actor or an object which has just left. Trigger
            // discovery only for addresses still present as players at this poll.
            if(active.Count!=0)foreach(var a in playerAddresses())if(active.Contains(a))players.Add(a);
            if(seen.Count>128)seen.Clear();
            Status=service+" · 已管理 "+active.Count+" 个对象";
            return active.Count!=0;
        }catch(Exception){Status="同步接口不可用，请核对同步插件版本";active.Clear();players.Clear();return false;}
    }
    internal bool HandledActor(nint address)=>active.Contains(address);
    internal bool Permit(Choice c,ActorId actor,Gear gear,bool optedIn)
    {
        var s=c.Project.Spec.MareSignal;
        if(s==null||!optedIn||!c.Enabled||!active.Contains(actor.Address)||c.Binding!=c.Project.Spec.Equipment)return false;
        if(!c.Binding.Matches(gear)){if(LastReason=="")LastReason="等待配对角色穿戴匹配的装备";return false;}
        var key=(actor,c.Project.Fingerprint);
        if(verified.TryGetValue(key,out bool existing))return existing;
        bool ok=false;
        try{
            var collection=pi.GetIpcSubscriber<int,(bool,bool,(Guid,string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(actor.Index);
            string remote=vfx.GamePath(s.GamePath,actor.Index);
            if(collection.Item1 && !string.IsNullOrEmpty(remote) && Path.IsPathFullyQualified(remote) && !remote.StartsWith(@"\\",StringComparison.Ordinal)){
                bool different=!string.Equals(remote,vfx.DefaultPath(s.GamePath),StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(remote,vfx.PlayerPath(s.GamePath),StringComparison.OrdinalIgnoreCase);
                if(different){
                    ok=Proof.Allowed(active.Contains(actor.Address),collection.Item1,optedIn,c.Binding.Matches(gear),s.Sha256,Digest(remote),different);
                    if(!ok)LastReason="装备已匹配，配套光效版本不符或资源尚未到达";
                }else LastReason="匹配到本机或默认收藏集路径，已忽略";
            }else LastReason="装备已匹配，等待角色收藏集解析配套光效";
        }catch(Exception e){Status="作品核对失败 "+e.GetBaseException().Message;}
        verified[key]=ok;
        return ok;
    }
}
