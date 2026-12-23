using System.Collections;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using SlotFX.Core;

namespace SlotFX.Game;

// Both players share the same actor-aware lifetime contract.
internal interface IAvfxPlayer
{
    bool Online{get;}
    void Detach();
    IEffect Spawn(EffectLayer layer,ActorId actor,Vector3 position);
}
// Optional compatibility adapter for an already loaded VFXEditor.
internal sealed class EditorAdapter : IAvfxPlayer
{
    internal static readonly Version Expected=new(1,9,4,6);
    private readonly FieldInfo table, address;
    private readonly ConstructorInfo actor,point,item;
    private readonly MethodInfo position,remove;
    private readonly object ground,other;
    private IDictionary Registry=>(IDictionary)(table.GetValue(null)??throw new InvalidOperationException("VFXEditor 光效表尚未就绪"));
    public bool Online {get;private set;}=true;
    public void Detach()=>Online=false;
    internal EditorAdapter(Assembly assembly)
    {
        var name=assembly.GetName();
        if(name.Name!="VFXEditor"||name.Version!=Expected)throw new NotSupportedException("需要 VFXEditor "+Expected);
        Type Get(string n)=>assembly.GetType("VfxEditor."+n,true)!;
        var parent=Get("Structs.Vfx.BaseVfx");
        var spawn=Get("Spawn.VfxSpawn");
        var type=Get("Spawn.SpawnType");
        var meta=Get("Spawn.VfxSpawnItem");
        table=spawn.GetField("Vfxs")??throw new MissingFieldException("Vfxs");
        if(!table.IsStatic||table.FieldType!=typeof(Dictionary<,>).MakeGenericType(parent,meta))
            throw new InvalidDataException("VFXEditor 光效表版本不符");
        address=parent.GetField("Vfx")??throw new MissingFieldException("Vfx");
        if(!address.FieldType.IsPointer)throw new InvalidDataException("无法识别光效实例");
        actor=Get("Structs.Vfx.ActorVfx").GetConstructor([typeof(nint),typeof(nint),typeof(string)])??throw new MissingMethodException("ActorVfx");
        point=Get("Structs.Vfx.StaticVfx").GetConstructor([typeof(string),typeof(Vector3),typeof(float)])??throw new MissingMethodException("StaticVfx");
        item=meta.GetConstructor([typeof(string),type,typeof(bool)])??throw new MissingMethodException("VfxSpawnItem");
        ground=Enum.Parse(type,"Ground");other=Enum.Parse(type,"Target");
        position=parent.GetMethod("UpdatePosition",[typeof(Vector3)])??throw new MissingMethodException("UpdatePosition");
        remove=parent.GetMethod("Remove",Type.EmptyTypes)??throw new MissingMethodException("Remove");
    }

    public IEffect Spawn(EffectLayer l,ActorId owner,Vector3 at)=>SpawnBound(l,owner,at,false);
    internal unsafe IEffect SpawnBound(EffectLayer l,ActorId owner,Vector3 at,bool actorCollection){
        if(!Online)throw new InvalidOperationException("VFXEditor 不可用");
        var registry=Registry;
        // A static spawn has no owner and would read the default collection. Keep the actor
        // association for Penumbra resources and drive the position of point layers afterwards.
        bool moving=l.Info.NeedsWorldPosition&&!actorCollection;
        var record=item.Invoke([l.GamePath,moving?ground:other,false]);
        var fx=moving?point.Invoke([l.GamePath,at,0f]):actor.Invoke([owner.Address,owner.Address,l.GamePath]);
        var ptr=address.GetValue(fx);
        if(ptr==null||Pointer.Unbox(ptr)==null)throw new InvalidOperationException("游戏未创建光效，请检查 AVFX 路径");
        try{
            // The editor also prunes this public table when the game removes an effect before us.
            registry.Add(fx,record);
            return new Live(this,fx);
        }catch{
            registry.Remove(fx);remove.Invoke(fx,null);throw;
        }
    }
    private sealed class Live:IEffect
    {
        private readonly EditorAdapter editor;
        private object? fx;
        private readonly Action<Vector3> move;
        internal Live(EditorAdapter e,object instance){
            editor=e;fx=instance;move=editor.position.CreateDelegate<Action<Vector3>>(instance);
        }
        public bool Alive=>fx!=null && editor.Online && editor.Registry.Contains(fx);
        public void Position(Vector3 v){if(Alive)move(v);}
        public void Dispose(){
            var v=fx;fx=null;
            if(v==null||!editor.Online)return;
            var registry=editor.Registry;
            if(!registry.Contains(v))return;
            // Detach just our managed object before invoking the editor's normal removal path.
            registry.Remove(v);
            editor.remove.Invoke(v,null);
        }
    }
}

internal sealed class Vfx(IDalamudPluginInterface pi,IDataManager data,IObjectTable table,Action<string> report,Func<IAvfxPlayer>? connect=null):ILayerPlayer,IDisposable
{
    private const string Tag="SlotFX.GameResources";
    private const int Priority=8106;
    private readonly Dictionary<string,string> mounts=new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Project> valid=new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string,string> digests=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Project,string> denied=new(ReferenceEqualityComparer.Instance);
    private IAvfxPlayer? editor;
    private bool installed;
    internal string Status {get;private set;}="未请求光效";
    internal bool Penumbra {get;private set;}
    internal string StatusOf(Project p)=>denied.GetValueOrDefault(p,Status);
    internal bool Ready(Project p)=>valid.Contains(p)&&editor is { Online:true };
    private ICallGateSubscriber<string,int,string>? gamePath;
    private ICallGateSubscriber<string,string>? defaultPath,playerPath;
    internal string GamePath(string path,int idx)=>(gamePath??=pi.GetIpcSubscriber<string,int,string>("Penumbra.ResolveGameObjectPath")).InvokeFunc(path,idx);
    internal string DefaultPath(string path)=>(defaultPath??=pi.GetIpcSubscriber<string,string>("Penumbra.ResolveDefaultPath")).InvokeFunc(path);
    internal string PlayerPath(string path)=>(playerPath??=pi.GetIpcSubscriber<string,string>("Penumbra.ResolvePlayerPath")).InvokeFunc(path);

    internal static string? EditorProblem(bool installed,bool loaded,Version? version){
        var required=EditorAdapter.Expected;
        if(!installed)return $"未检测到 VFXEditor，可选内置播放或启用 VFXEditor {required}";
        if(version!=required)return $"VFXEditor 版本不符，本机 {version?.ToString()??"未知"}，需要 {required}";
        return loaded?null:$"VFXEditor {required} 未启用，请在本机卫月启用";
    }
    private IAvfxPlayer Connect(){
        var plug=pi.InstalledPlugins.Where(p=>p.InternalName=="VFXEditor")
            .OrderByDescending(p=>p.IsLoaded).ThenByDescending(p=>p.Version==EditorAdapter.Expected).FirstOrDefault();
        if(EditorProblem(plug!=null,plug?.IsLoaded==true,plug?.Version) is string why)
            throw new InvalidOperationException(why);
        var candidates=AppDomain.CurrentDomain.GetAssemblies().Where(a=>!a.IsDynamic&&a.GetName().Name=="VFXEditor"
            && a.GetName().Version==EditorAdapter.Expected
            && a.GetType("VfxEditor.Plugin")?.GetProperty("ResourceLoader",BindingFlags.Public|BindingFlags.Static)?.GetValue(null)!=null).ToList();
        if(candidates.Count!=1)throw new InvalidOperationException("无法唯一识别 VFXEditor 实例，请检查插件版本或重启卫月");
        return new EditorAdapter(candidates[0]);
    }
    internal IAvfxPlayer PenEditor()=>connect==null?Connect():connect();
    internal bool PenEditorAlive()=>connect!=null||pi.InstalledPlugins.Any(p=>p.IsLoaded&&p.InternalName=="VFXEditor"&&p.Version==EditorAdapter.Expected);
    internal bool ActorPresent(ActorId id)=>table.GetObjectAddress(id.Index)==id.Address&&
        (!id.IsPose||table.GetObjectAddress(id.PoseSource.Index)==id.PoseSource.Address);
    internal bool Original(string path)=>data.FileExists(path);
    internal byte[]? OriginalLight(string path)=>path.StartsWith("vfx/",StringComparison.Ordinal)&&
        path.EndsWith(".atex",StringComparison.Ordinal)&&Wardrobe.LocalFiles.GamePath(path)?data.GetFile(path)?.Data:null;
    private void Stage(Project p){
        p.ConfirmResources();
        if(p.GameFiles.FirstOrDefault(f=>!data.FileExists(f)) is string missing)
            throw new FileNotFoundException("缺少游戏内资源 "+missing);
        if(!Penumbra&&p.Paths.Count>0)throw new InvalidOperationException("包内 AVFX 需要启用 Penumbra");
        foreach(var path in p.Paths.Keys){
            if(data.FileExists(path))throw new InvalidDataException("拒绝覆盖游戏原有资源 "+path);
            if(digests.TryGetValue(path,out var other)){
                if(other!=p.ResourceHashes[path])throw new InvalidOperationException("作品的内部资源路径冲突 "+path);
                continue;
            }
            if(!string.Equals(DefaultPath(path),path,StringComparison.OrdinalIgnoreCase)||!string.Equals(PlayerPath(path),path,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("资源路径已有其他模组使用 "+path);
        }
        foreach(var (path,file) in p.Paths){
            mounts.TryAdd(path,file);
            digests.TryAdd(path,p.ResourceHashes[path]);
        }
        valid.Add(p);
    }
    // Refresh on configuration changes, plugin loads or explicit retry. Never change a persistent collection.
    internal void Configure(IReadOnlyList<Choice> choices)
    {
        Revoke();
        try{
            if(!choices.Any(c=>c.Enabled&&c.ShowFx&&c.Project.Layers.Length!=0)){Penumbra=false;Status="光效未启用";return;}
            Penumbra=pi.InstalledPlugins.Any(p=>p.InternalName=="Penumbra"&&p.IsLoaded)
                && pi.GetIpcSubscriber<bool>("Penumbra.GetEnabledState").InvokeFunc();
            editor=connect==null?Connect():connect();
            foreach(var c in choices){
                var p=c.Project;
                if(!c.Enabled||!c.ShowFx||p.Layers.Length==0)continue;
                try{ Stage(p); }
                catch(Exception e){denied[p]=e.GetBaseException().Message;report(p.Spec.Name+" · "+denied[p]);}
            }
            if(valid.Count==0){Status="没有可用的光效，请检查作品页";return;}
            if(mounts.Count>0){
                var result=pi.GetIpcSubscriber<string,Dictionary<string,string>,string,int,int>("Penumbra.AddTemporaryModAll.V5")
                    .InvokeFunc(Tag,new Dictionary<string,string>(mounts),string.Empty,Priority);
                if(result!=0)throw new InvalidOperationException("Penumbra 拒绝映射，返回 "+result);
                installed=true;
                foreach(var (path,file) in mounts){
                    if(!SamePath(PlayerPath(path),file) || !SamePath(DefaultPath(path),file))
                        throw new InvalidOperationException("Penumbra 未解析新路径 "+path);
                }
            }
            Status=$"已就绪 · {valid.Count} 件作品 · {mounts.Count} 个临时资源"+(denied.Count==0?"":$" · {denied.Count} 件已跳过");
        }catch(Exception ex){
            Revoke();Status=ex.GetBaseException().Message;report(Status);
        }
    }
    private static bool SamePath(string a,string b)=>!string.IsNullOrWhiteSpace(a)&&Path.IsPathFullyQualified(a)&&
        string.Equals(Path.GetFullPath(a),Path.GetFullPath(b),StringComparison.OrdinalIgnoreCase);
    internal bool CheckAvailable()
    {
        if(editor==null)return true;
        if(!pi.InstalledPlugins.Any(p=>p.InternalName=="VFXEditor"&&p.IsLoaded&&p.Version==EditorAdapter.Expected)){
            editor.Detach();Status="VFXEditor 已卸载";return false;
        }
        if(installed){
            try{
                if(!pi.GetIpcSubscriber<bool>("Penumbra.GetEnabledState").InvokeFunc())return false;
                if(mounts.Count>0){
                    var sample=mounts.First();
                    if(!SamePath(PlayerPath(sample.Key),sample.Value))return false;
                }
            }
            catch(Exception){return false;}
        }
        return true;
    }
    internal void VerifyLayer(Project p,EffectLayer layer,ActorId owner)
    {
        if(!Ready(p)||table.GetObjectAddress(owner.Index)!=owner.Address)throw new InvalidOperationException("角色或光效宿主已失效");
        if(p.Paths.TryGetValue(layer.GamePath,out string? own)&&!p.Current(own))throw new InvalidOperationException("文件已更改，请重读作品");
        if(mounts.TryGetValue(layer.GamePath,out string? file) && !SamePath(GamePath(layer.GamePath,owner.Index),file))
            throw new InvalidOperationException("角色收藏集无法解析该 AVFX");
    }
    public IEffect Start(Project p,EffectLayer layer,ActorId owner,Vector3 position){
        VerifyLayer(p,layer,owner);
        return editor!.Spawn(layer,owner,position);
    }
    internal void Revoke(){
        editor?.Detach();editor=null;
        if(installed){
            try{
                int ec=pi.GetIpcSubscriber<string,int,int>("Penumbra.RemoveTemporaryModAll.V5").InvokeFunc(Tag,Priority);
                if(ec!=0 && ec!=1 && ec!=3)report("撤销临时资源时 Penumbra 返回 "+ec);
            }catch(Exception e){report("Penumbra 已离线，无法确认临时路径回收 "+e.GetBaseException().Message);}
            installed=false;
        }
        mounts.Clear();valid.Clear();denied.Clear();digests.Clear();Status="未挂载";
    }
    public void Dispose()=>Revoke();
}
