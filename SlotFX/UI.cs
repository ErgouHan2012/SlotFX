using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX;

public sealed partial class Plugin
{
    private static readonly string[] SlotsZh=["头部","身体","手部","腿部","脚部","耳饰","项链","手镯","右戒","左戒","主手","副手","站姿","面部配饰"];
    private static readonly string[] SlotsEn=["Head","Body","Hands","Legs","Feet","Ears","Neck","Wrists","Right ring","Left ring","Main hand","Off hand","Idle pose","Facewear"];
    private string[] Slots=>english?SlotsEn:SlotsZh;
    private readonly CommandInfo commandInfo;
    private bool english,advanced;
    private int selected,slot=5;
    private double copiedUntil;
    private string T(string zh,string en)=>english?en:zh;
    private void UpdateLanguage(){
        english=config.InEnglish(pi.UiLanguage);
        commandInfo.HelpMessage=T("装备特效设置。on 开启，off 停止，restart 重播，more 更多设置。",
            "Equipment effects. Use on, off, restart or more for additional settings.");
    }
    private void LanguageButton(){
        if(!ImGui.Button(english?"中文###language":"English###language",new Vector2(ImGui.GetFontSize()*5.4f,0)))return;
        config.Language=english?"zh":"en";
        UpdateLanguage();
        // Language is presentation-only. Do not remount, replay, or disarm an effect.
        saved=false;saveAt=clock.Elapsed.TotalSeconds+.4;
    }
    private static void Line(string text){
        ImGui.PushTextWrapPos(0);
        try{ImGui.TextUnformatted(text);}
        finally{ImGui.PopTextWrapPos();}
    }
    private static void Divider(){
        ImGui.Spacing();ImGui.Separator();ImGui.Spacing();
    }
    private void Flag(string text,ref bool value,bool resources=false){
        if(ImGui.Checkbox(text,ref value))Changed(resources);
    }
    private void Adjust(string text,ref float value,float min,float max){
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X*.54f);
        if(ImGui.SliderFloat(text,ref value,min,max))Changed();
    }
    private static void Section(string name,Action body){
        if(!ImGui.TreeNode(name))return;
        try{body();}finally{ImGui.TreePop();}
    }
    private string BriefStatus(){
        if(!config.Enabled)return T("已停用","Off");
        if(!Scene.CanReadScene)return T("需要更新插件","Update required");
        if(mode==PlaybackScene.Cutscene&&activity=="过场期间已暂停")
            return T("过场中已隐藏","Hidden in cutscenes");
        if(mode==PlaybackScene.GPose&&activity.StartsWith("GPose",StringComparison.Ordinal)){
            if(playback.Running.Count!=0&&!graphicsFailed)return T("合影中","GPose");
            if(localState!=Scene.Status.Ready)return T("等待合影角色","Waiting for GPose");
            if(config.PenSelf&&pen.Connected&&!pen.LocalPoseResolved)return T("等待收藏集","Waiting for collection");
        }
        if(localState!=Scene.Status.Ready)return T("已暂停","Paused");
        if(graphicsFailed)return T("模型已暂停","Models paused");
        if(playback.Running.Count!=0)return T("正在播放","Playing");
        if((config.PenSelf||config.PenRemote)&&!pen.Connected)return T("等待 Penumbra","Waiting for Penumbra");
        return T("等待装备或站姿","Ready");
    }
    private sealed class SettingsWindow(Plugin plugin) : Window("SlotFX###SlotFXMain",
        ImGuiWindowFlags.NoCollapse|ImGuiWindowFlags.AlwaysAutoResize|ImGuiWindowFlags.NoResize)
    {
        public override void PreDraw(){
            // Font size already includes the user's scale. Preserve position between pages.
            float em=ImGui.GetFontSize();
            ImGui.SetNextWindowSize(new Vector2((plugin.advanced?27f:19.5f)*em,0),ImGuiCond.Always);
            if(plugin.advanced){
                float limit=Math.Clamp(ImGui.GetIO().DisplaySize.Y*.81f,10*em,31*em);
                ImGui.SetNextWindowSizeConstraints(Vector2.Zero,new Vector2(float.MaxValue,limit));
            }
        }
        public override void Draw(){
            if(plugin.config.Language==""&&plugin.english!=plugin.config.InEnglish(plugin.pi.UiLanguage))
                plugin.UpdateLanguage();
            OmniaReborn.Brand.Title(string.Empty,plugin.english);
            if(plugin.advanced)plugin.MorePage(ImGui.GetFontSize());
            else plugin.PlayerPage(ImGui.GetFontSize());
        }
    }
    private void PlayerPage(float em){
        float right=ImGui.GetCursorPosX()+ImGui.GetContentRegionAvail().X-5.4f*em;
        if(ImGui.Checkbox(T("启用 SlotFX###enabled","Enable SlotFX###enabled"),ref config.Enabled))SetEnabled(config.Enabled);
        ImGui.SameLine(right);LanguageButton();
        Divider();
        Flag(T("显示自己的特效###self","Show my effects###self"),ref config.PenSelf);
        bool sync=config.SyncVfx;
        if(ImGui.Checkbox(T("同步 VFX (Lightless / Mare / PS)###sync","Sync VFX (Lightless / Mare / PS)###sync"),ref sync)){
            config.SyncVfx=sync;Changed();
        }
        if(ImGui.Checkbox(T("内置 VFX 播放###builtin","Use built-in VFX player###builtin"),ref config.PenBuiltin)){
            refreshPen=true;Changed();
        }
        Flag(T("过场动画中隐藏特效###hideCutscenes","Hide effects in cutscenes###hideCutscenes"),ref config.HideInCutscenes);
        Divider();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(BriefStatus());
        ImGui.SameLine(right);
        if(ImGui.Button(T("更多###more","More###more"),new Vector2(5.4f*em,0)))advanced=true;
    }
    private void MorePage(float em){
        float right=ImGui.GetCursorPosX()+ImGui.GetContentRegionAvail().X-5.4f*em;
        if(ImGui.Button(T("返回","Back")+"###back"))advanced=false;
        ImGui.SameLine();
        if(ImGui.Button(T("重播","Replay")))restart=true;
        ImGui.SameLine();
        if(ImGui.Button(T("刷新","Refresh"))){refreshPen=true;remount=dirty=true;resetDevice=true;if(config.LegacyFolders)Scan();}
        ImGui.SameLine(right);LanguageButton();
        Divider();
        Section(T("显示选项","Display")+"###display",DisplayOptions);
        Section(T("我的作品","My mods")+"###mods",MyMods);
        Section(T("当前外观","Current appearance")+"###appearance",Look);
        Section(T("旧版作品","Legacy mods")+"###legacy",LegacyPage);
        Divider();
        if(ImGui.Button((clock.Elapsed.TotalSeconds<copiedUntil?T("已复制","Copied"):T("复制诊断","Copy diagnostics"))+"###copy")){
            ImGui.SetClipboardText(Diagnostics());copiedUntil=clock.Elapsed.TotalSeconds+2;
        }
        if(config.Language!=""){
            ImGui.SameLine();
            if(ImGui.Button(T("跟随卫月语言","Use Dalamud language"))){
                config.Language="";UpdateLanguage();saved=false;saveAt=clock.Elapsed.TotalSeconds+.4;
            }
        }
    }
    private void DisplayOptions(){
        Flag(T("本人的附加光效","My extra VFX"),ref config.PenLights);
        if(config.SyncVfx)Flag(T("自动同步我的作品","Auto-sync my mods"),ref config.PenAutoSync);
        Flag(T("站姿道具","Idle props"),ref config.PenStanding);
        Flag(T("按场景遮挡模型","Use scene depth"),ref config.UseDepth);
        Flag(T("配对玩家的模型","Paired models"),ref config.PenRemote);
        if(config.PenRemote){
            Flag(T("配对玩家的附加光效","Paired VFX"),ref config.PenRemoteLights);
            Adjust(T("显示距离","View distance"),ref config.Range,3,60);
        }
        if(ImGui.SliderInt(T("作品上限","Max mods"),ref config.MaxInstances,1,16))Changed();
        if(ImGui.SliderInt(T("光效层数上限","Max VFX layers"),ref config.MaxLayers,1,40))Changed();
        Section(T("播放时间","Timing")+"###timing",()=>{
            Flag(T("普通作品共同起播","Sync regular loops"),ref config.PenClock);
            Flag(T("常驻作品共同起播","Sync persistent loops"),ref config.PenMotionClock);
            Adjust(T("旧轨迹延后帧数","Legacy delay (frames)"),ref config.PenMotionDelay,-15,15);
        });
    }
    private void Look(){
        if(localState!=Scene.Status.Ready){Line(T("等待角色","Waiting for character"));return;}
        for(int i=0;i<selfGear.Length;i++)if(((Slot)i).IsGear()&&selfGear[i].Id!=0)Line($"{Slots[i]}    {selfGear[i]}");
        if(pen.LastStand.Valid)Line($"{Slots[(int)Slot.Standing]}    {pen.LastStand.Number:D2}");
    }
    private string BindingLabel(Binding b)=>$"{Slots[(int)b.Slot]}  {b.Model}{(b.Body==0?"":$"/{b.Body}")}/{b.Variant?.ToString()??"*"}";
    private Project? Pick(){
        var list=catalog.Projects;
        if(list.Length==0){Line(loading==null?T("没有旧版作品","No legacy mods"):T("正在读取…","Loading…"));return null;}
        selected=Math.Clamp(selected,0,list.Length-1);
        var p=list[selected];
        if(ImGui.BeginCombo(T("作品","Mod"),p.Spec.Name+"   /   v"+p.Spec.Version)){
            try{
                for(int i=0;i<list.Length;i++){
                    var v=list[i].Spec;
                    if(ImGui.Selectable($"{v.Name}   ·   {v.Id}",i==selected)){selected=i;slot=v.Equipment.Slot.IsGear()?(int)v.Equipment.Slot:(int)Slot.Ears;}
                }
            }finally{ImGui.EndCombo();}
        }
        return list[selected];
    }
    private void LegacyPage(){
        if(ImGui.Checkbox(T("读取本地作品目录","Load local mod folders"),ref config.LegacyFolders)){Changed(true);Scan();}
        if(!config.LegacyFolders)return;
        if(ImGui.Button(T("复制目录","Copy folder")))ImGui.SetClipboardText(Path.Combine(root,"Works"));
        ImGui.SameLine();
        if(ImGui.Button(T("重读作品","Reload mods")))Scan();
        var p=Pick();if(p==null)return;
        var w=config.For(p);
        Line(BindingLabel(w.GetBinding(p)));
        if(!w.Trusted(p)){
            Line(w.Approved==""?T("尚未信任","Not trusted"):T("作品已更改","Mod changed"));
            Line(p.DirectoryName+"  "+p.Fingerprint[..16]);
            if(p.Rig!=null&&ImGui.Button(T("信任并试播模型","Trust and preview model"))){
                w.Approve(p);w.Self=true;SetEnabled(true);
            }
            if(ImGui.Button(T("信任此作品","Trust this mod"))){w.Approve(p);Changed(true);}
            return;
        }
        Flag(T("本人穿戴时显示","Show when equipped"),ref w.Self,true);
        ImGui.SameLine();
        if(ImGui.Button(T("撤销信任","Revoke trust"))){w.Approved="";w.Self=w.ShareView=false;Changed(true);return;}
        if(p.Rig!=null){
            Flag(T("显示模型","Show model"),ref w.Mesh);
            if(p.Rig.Clips.Length>1){
                var chosen=w.PlaybackClip(p)??p.Clip;
                string ClipName(Clip c){
                    int index=Array.IndexOf(p.Rig.Clips,c);
                    var clean=new string(c.Name.Take(64).Where(x=>!char.IsControl(x)).ToArray()).Replace("##","＃＃");
                    return $"{index+1}. {clean}"+(ReferenceEquals(c,p.Clip)?T("  ·  默认","  ·  Default"):"");
                }
                if(ImGui.BeginCombo(T("片段","Clip"),chosen==null?T("默认","Default"):ClipName(chosen))){
                    try{
                        for(int i=0;i<p.Rig.Clips.Length;i++){
                            var clip=p.Rig.Clips[i];
                            if(clip.Duration>p.Seconds+1.01/p.Spec.Fps)continue;
                            if(ImGui.Selectable(ClipName(clip),ReferenceEquals(chosen,clip))){
                                w.Motion=ReferenceEquals(clip,p.Clip)?-1:i;Changed();
                            }
                        }
                    }finally{ImGui.EndCombo();}
                }
            }
        }
        Flag(T("共同起播","Sync loops"),ref w.Shared);
        if(p.Layers.Length>0){
            Flag(T("启用光效","Enable VFX"),ref w.Lights,true);
            Section(T("分层","Layers")+"###legacyLayers",()=>LayerControls(p.Layers.Select(l=>l.Info.Name).ToArray(),ref w.Mute));
        }
        Section(T("本地绑定","Local trigger")+"###binding",()=>GearPage(p,w));
        Section(T("旧版配对","Legacy pairing")+"###pairing",()=>{
            Flag(T("允许模型动画","Allow animated models"),ref config.ReceiveMesh,true);
            Flag(T("允许额外光效","Allow extra VFX"),ref config.ReceiveVfx,true);
            Adjust(T("显示距离","View distance"),ref config.Range,3,60);
            if(p.Spec.MareSignal==null){Line(T("仅限本机","Local only"));return;}
            Flag(T("配对玩家显示该作品","Show on paired players"),ref w.ShareView,true);
            Line(BindingLabel(p.Spec.Equipment));
        });
    }
    private void GearPage(Project p,WorkSettings w){
        Line(T("作者绑定  ","Original  ")+BindingLabel(p.Spec.Equipment));
        if(localState==Scene.Status.Ready){
            if(ImGui.BeginCombo(T("槽位","Slot"),Slots[slot]+"    "+selfGear[slot])){
                try{for(int i=0;i<SlotRules.Count;i++)
                    if(((Slot)i).IsGear()&&ImGui.Selectable(Slots[i]+"    "+selfGear[i],i==slot))slot=i;
                }finally{ImGui.EndCombo();}
            }
            var g=selfGear[slot];
            if(g.Id!=0){
                if(ImGui.Button(T("绑定此外观","Bind appearance"))){w.Bind((Slot)slot,g);w.Self=true;SetEnabled(true);}
                ImGui.SameLine();
                if(ImGui.Button(T("复制绑定","Copy binding"))){
                    string name=JsonNamingPolicy.CamelCase.ConvertName(((Slot)slot).ToString());
                    var body=g.Body>0?$", \"body\": {g.Body}":"";
                    ImGui.SetClipboardText($"\"equipment\": {{ \"slot\": \"{name}\", \"model\": {g.Id}{body}, \"variant\": {g.Variant} }}");
                }
            }
        }
        if(ImGui.Button(T("恢复作者绑定","Restore trigger"))){w.OverrideSlot=-1;Changed();}
        Transform(ref w.Size,ref w.X,ref w.Y,ref w.Z);
    }
}
