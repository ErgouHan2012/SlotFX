using Dalamud.Configuration;
using SlotFX.Core;

namespace SlotFX;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    internal const int CurrentVersion=3;
    public int Version { get; set; } = CurrentVersion;
    public string Language="";
    public bool Enabled;
    public bool PenSelf=true, PenLights=true, PenRemote=true, PenRemoteLights=true;
    public bool PenClock=true, LegacyFolders;
    public bool PenBuiltin=true;
    public bool HideInCutscenes=true;
    // One switch on the player page. Advanced users may still select models only.
    internal bool SyncVfx {
        get=>PenRemote && PenRemoteLights;
        set=>PenRemote=PenRemoteLights=value;
    }
    internal bool InEnglish(string? hostLanguage){
        if(Language is "zh" or "en")return Language=="en";
        if(string.IsNullOrWhiteSpace(hostLanguage))return false;
        return !hostLanguage.StartsWith("zh",StringComparison.OrdinalIgnoreCase)
            && !string.Equals(hostLanguage,"cn",StringComparison.OrdinalIgnoreCase);
    }
    public bool PenStanding=true;
    // Continuous socket effects use a separate clock so an existing PenClock=true
    // installation gets immediate, grouped starts without changing older works.
    public bool PenMotionClock;
    public float PenMotionDelay=6;
    // Older profiles inherit paired discovery. Per-equip actions live only on PenEntry.
    public bool PenAutoSync=true;
    public Dictionary<string,PenSettings> PenWorks=new();
    public bool UseDepth = true;
    public bool PhotoComposite = true;
    // Do not inherit the old bridge opt-in or enable it on a downgrade.
    // A new explicit opt-in is saved separately for the fixed native ABI.
    public bool FilterDepthV2;
    // Explicit opt-in. Keep both slider values for immediate restoration.
    public bool UnlimitedEffects;
    public bool ReceiveMesh, ReceiveVfx;
    public float Range = 25;
    public int MaxInstances = 8, MaxLayers = 20;
    internal int WorkLimit=>UnlimitedEffects?int.MaxValue:MaxInstances;
    internal int LayerLimit=>UnlimitedEffects?int.MaxValue:MaxLayers;
    public Dictionary<string,WorkSettings> Works = new();
    public List<Wardrobe.Outfit> Outfits = [];
    public List<Wardrobe.EffectTemplate> EffectTemplates=[];
    public string Footprint="";
    public string ModDirectory="";
    public string WardrobeSkin="";
    public string WardrobeSkeleton="";
    public Wardrobe.MaterialLink? WardrobePalette;
    public bool StandaloneWardrobe;
    public bool StandaloneConfigured;
    public string StandaloneFolder="";
    public List<string> DisabledImports=[];
    public bool PreviewEmptyHands;
    public bool WardrobeMotion;
    internal void Sanitize(){
        if(Version<2){
            // Pre-0.2.2 profiles may still reference the retired native entry format.
            PenLights=PenRemoteLights=false;
        }else if(Version==2&&!Enabled&&PenSelf&&!PenLights&&!PenRemote&&!PenRemoteLights&&!PenBuiltin
                 &&!LegacyFolders&&PenWorks is not {Count:>0}){
            // An unused profile saved with the 0.3.7 defaults. Keep existing setups intact.
            SyncVfx=PenLights=PenBuiltin=true;
        }
        if(Version<CurrentVersion)Version=CurrentVersion;
        if(Language is not ("zh" or "en"))Language="";
        if(Footprint is not {Length:<=348})Footprint="";
        if(ModDirectory is not {Length:<=1024})ModDirectory="";
        if(WardrobeSkin is not {Length:<=300})WardrobeSkin="";
        if(WardrobeSkeleton is not {Length:<=300})WardrobeSkeleton="";
        if(WardrobePalette is not {Sane:true,Prefer:false}||WardrobePalette.Source!=WardrobeSkin)WardrobePalette=null;
        if(StandaloneFolder is not {Length:<=1024})StandaloneFolder="";
        DisabledImports=(DisabledImports??[]).Where(k=>k is {Length:>0 and <=300}).Distinct(StringComparer.Ordinal).Take(4096).ToList();
        PenMotionDelay=float.IsFinite(PenMotionDelay)?Math.Clamp(PenMotionDelay,-15,15):6;
        Range = float.IsFinite(Range)?Math.Clamp(Range,3,60):25;
        MaxInstances = Math.Clamp(MaxInstances,1,16);
        MaxLayers = Math.Clamp(MaxLayers,1,40);
        Works??=new();PenWorks??=new();
        foreach(var w in PenWorks.Values)w?.NormalizePlacement();
        Outfits=(Outfits??[]).Where(p=>p!=null&&p.Sane).Take(Wardrobe.Outfit.MaxSaved).ToList();
        EffectTemplates=(EffectTemplates??[]).Where(t=>t!=null&&t.Sane).DistinctBy(t=>t.Id)
            .Take(Wardrobe.EffectTemplate.MaxSaved).ToList();
    }
    internal PenSettings ForPen(Project p){
        if(!PenWorks.TryGetValue(p.Spec.Id,out var w)||w==null)PenWorks[p.Spec.Id]=w=new();
        return w;
    }
    internal WorkSettings For(Project p){
        if(!Works.TryGetValue(p.Spec.Id,out var w)||w==null){
            Works[p.Spec.Id]=w=new WorkSettings();
            w.Shared=p.Spec.Phase==Phase.Shared;
        }
        w.Normalize();
        return w;
    }
}

[Serializable]
public sealed class PenSettings
{
    public bool Model=true,Active=true;
    public int Clip;
    public int EmoteMotion;
    [NonSerialized] internal uint EmoteReplay;
    public uint Mute;
    public float Size=1,X,Y,Z;
    public SocketAdjustment[]? Sockets;
    internal void NormalizePlacement(){
        Size=float.IsFinite(Size)?Math.Clamp(Size,.05f,5):1;
        X=Axis(X);Y=Axis(Y);Z=Axis(Z);
        if(!SocketAdjustment.Valid(Sockets))Sockets=null;
        static float Axis(float f)=>float.IsFinite(f)?Math.Clamp(f,-5,5):0;
    }
    internal Choice Select(Project p,bool shared,bool lights,uint ready){
        static float Limit(float f,float min,float max,float fallback)=>float.IsFinite(f)?Math.Clamp(f,min,max):fallback;
        var rig=p.Rig!;
        return new Choice(p,p.Spec.Equipment,Active,Model,lights,shared,Mute|~ready,Limit(Size,.05f,5,1),
            new Vector3(Limit(X,-5,5,0),Limit(Y,-5,5,0),Limit(Z,-5,5,0)),
            Clip>0 && Clip<rig.Clips.Length?rig.Clips[Clip]:null){
                EmoteMotion=rig.Emotes!=null&&(uint)EmoteMotion<=rig.Emotes.Tracks.Length?EmoteMotion:0,
                EmoteReplay=EmoteReplay,Sockets=Sockets
            };
    }
}

[Serializable]
public sealed class WorkSettings
{
    public string Approved="";
    public int Motion=-1;
    public bool Self, Mesh=true, Lights, ShareView, Shared;
    public int OverrideSlot=-1;
    public ushort Model;
    public byte Variant;
    public ushort Body;
    public uint Mute;
    public float Size=1, X,Y,Z;
    public SocketAdjustment[]? Sockets;
    internal void Normalize(){
        if(!SocketAdjustment.Valid(Sockets))Sockets=null;
        if(!((Slot)OverrideSlot).IsGear()||!((Slot)OverrideSlot).Valid(Model,Body))OverrideSlot=-1;
        Size=Cap(Size,.05f,5f,1f);
        X=Cap(X,-5,5,0);Y=Cap(Y,-5,5,0);Z=Cap(Z,-5,5,0);
        static float Cap(float v,float min,float max,float fallback)=>float.IsFinite(v)?Math.Clamp(v,min,max):fallback;
    }
    internal Binding GetBinding(Project p)=>OverrideSlot<0?p.Spec.Equipment:new Binding((Slot)OverrideSlot,Model,Variant,Body);
    internal bool Trusted(Project p)=>Approved==p.Fingerprint;
    internal Clip? PlaybackClip(Project p){
        if(p.Rig==null||(uint)Motion>=p.Rig.Clips.Length)return null;
        var clip=p.Rig.Clips[Motion];
        return clip.Duration<=p.Seconds+1.01/p.Spec.Fps?clip:null;
    }
    internal Choice Select(Project p,Configuration cfg,bool remote){
        bool active=Trusted(p)&&(remote?ShareView&&p.Spec.MareSignal!=null&&(cfg.ReceiveMesh||cfg.ReceiveVfx):Self);
        var binding=remote?p.Spec.Equipment:GetBinding(p);
        return new Choice(p,binding,active,Mesh&&(!remote||cfg.ReceiveMesh),Lights&&(!remote||cfg.ReceiveVfx),
            Shared,Mute,remote?1:Size,remote?Vector3.Zero:new Vector3(X,Y,Z),remote?null:PlaybackClip(p)){
                Sockets=remote?null:Sockets
            };
    }
    internal void Bind(Slot slot,Gear gear){
        if(!slot.IsGear()||!slot.Valid(gear.Id,gear.Body))return;
        OverrideSlot=(int)slot;Model=gear.Id;Variant=gear.Variant;Body=gear.Body;
    }
    internal void ResetTransform(){Size=1;X=Y=Z=0;Sockets=null;}
    internal void Approve(Project p){
        if(!Trusted(p)){
            Self=ShareView=Lights=false;Mesh=true;OverrideSlot=Motion=-1;Mute=0;ResetTransform();
            Shared=p.Spec.Phase==Phase.Shared;
        }
        Approved=p.Fingerprint;
    }
}
