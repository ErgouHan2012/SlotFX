using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using SlotFX.Game;
using SlotFX.Wardrobe;

namespace SlotFX;

public sealed partial class Plugin
{
    private sealed class EffectsWindow(Plugin plugin):Window("SlotFX · 特效栏###slotfxEffects",ImGuiWindowFlags.NoCollapse)
    {
        public override void PreDraw(){
            plugin.UpdateLanguage();
            WindowName=plugin.ProductTitle(plugin.T("SlotFX · 特效栏","SlotFX · Effects"),"slotfxEffects");
            var display=ImGui.GetIO().DisplaySize;
            float em=ImGui.GetFontSize();
            var max=Vector2.Max(new(280,200),display-new Vector2(16,32));
            ImGui.SetNextWindowSizeConstraints(Vector2.Min(new(35*em,23*em),max),max);
            var initial=Vector2.Min(new(44*em,30*em),max);
            if(initial.X+60>display.X||initial.Y+60>display.Y)
                ImGui.SetNextWindowPos(Vector2.Max(new(8,8),(display-initial)*.5f),ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowSize(initial,ImGuiCond.FirstUseEver);
        }
        public override void Draw()=>plugin.DrawEffects();
    }

    private enum RackTab { Current,Library,Templates }
    private RackTab rackTab;
    private Guid rackFocus,templateFocus,deleteTemplate,rackEditing;
    private ModIndex? rackIndex;
    private ModPart[] rackLibrary=[];
    private string rackQuery="",rackName="",rackToast="";
    private double rackUntil;
    private ModPart? rackPart;
    private OutfitPiece? rackChoice;
    private bool rackDragging;

    private void OpenEffects(){
        effectsWindow.IsOpen=true;
        rackTab=room.Rack.Count==0?RackTab.Library:RackTab.Current;
        if(room.Index==ModIndex.Empty)room.Scan();
        deleteTemplate=default;
    }
    private void RackMessage(string text){
        rackToast=text;rackUntil=clock.Elapsed.TotalSeconds+3;
    }
    private void DrawEffects(){
        OmniaReborn.Brand.Title("",english);
        LocalizeMark();
        float em=ImGui.GetFontSize();
        float width=ImGui.GetContentRegionAvail().X;
        bool narrow=width<31*em;
        if(!ReferenceEquals(rackIndex,room.Index)){rackIndex=room.Index;RackSearch();}
        if(!room.Loading&&!room.Rack.Any(x=>x.Piece.Manual!.Id==rackFocus))
            rackFocus=room.Rack.FirstOrDefault()?.Piece.Manual?.Id??Guid.Empty;
        if(!config.EffectTemplates.Any(x=>x.Id==templateFocus))templateFocus=config.EffectTemplates.FirstOrDefault()?.Id??Guid.Empty;
        void Tab(RackTab id,string text,float w){
            if(Accent(text+"###rackTab"+(int)id,new(w*em,0),id==rackTab)){
                rackTab=id;deleteTemplate=rackEditing=default;rackDragging=false;
            }
        }
        Tab(RackTab.Current,T("已添加 ","Active ")+room.Rack.Count,6.5f);
        ImGui.SameLine();
        Tab(RackTab.Library,T("作品库","Library"),5.7f);
        ImGui.SameLine();
        Tab(RackTab.Templates,T("模板 ","Saved ")+config.EffectTemplates.Count,6.4f);
        if(width>=31*em)ImGui.SameLine(ImGui.GetCursorPosX()+width-11.4f*em);
        if(ImGui.Button(T("刷新","Scan")+"###rackRefresh",new(4.1f*em,0)))room.Scan();
        ImGui.SameLine();
        if(ImGui.Button(ImportText("模组来源","模組來源","Mod source")+"###rackSource",new(-1,0))){
            OpenWardrobe();libraryTab=true;folderInput=room.LibraryDirectory;
        }
        Divider();
        float height=Math.Max(10*em,ImGui.GetContentRegionAvail().Y-ImGui.GetFrameHeightWithSpacing()-5);
        float left=narrow?Math.Clamp(height*.27f,4*em,8*em):height;
        Pane("###rackList",new(narrow?-1:width*.415f,left),()=>RackList(em));
        if(!narrow)ImGui.SameLine();
        Pane("###rackDetail",new(0,narrow?height-left-ImGui.GetStyle().ItemSpacing.Y:height),()=>{
            switch(rackTab){
                case RackTab.Current:RackDetail(em);break;
                case RackTab.Library:RackLibrary(em);break;
                case RackTab.Templates:RackTemplate(em);break;
            }
        });
        ImGui.Spacing();
        if(room.Loading){
            if(ImGui.Button(T("取消","Cancel")+"###rackCancel"))room.CancelChange();
            ImGui.SameLine();
        }else if(room.CanRestore){
            if(ImGui.Button(T("撤销 / 恢复","Undo / redo")+"###rackUndo"))room.UndoRack();
            ImGui.SameLine();
        }
        ImGui.AlignTextToFramePadding();
        string status=RackStatus();
        ImGui.TextUnformatted(Fit(status,ImGui.GetContentRegionAvail().X-.25f*em));
        Tip(status);
    }
    private string RackStatus(){
        if(room.Scanning)return T("正在读取作品库…","Scanning the library…");
        if(room.Error is {} error){
            string explanation=error.Contains("版本已变更")?"A work has changed. Add the new version again.":
                error.Contains("对应动作")?"The saved motion is unavailable.":
                error.Contains("补全光效超出总预算")?"More emitters would exceed the budget.":
                error.Contains("未找到")?"Missing work · "+error.Split('·').Last():EnglishIssue(error);
            return T(error+" · 未替换原组合",explanation+" Current selection kept.");
        }
        if(room.Loading)return WardrobeStatus();
        if(clock.Elapsed.TotalSeconds<rackUntil)return rackToast;
        if(room.Rack.Count>0&&(!config.Enabled||!config.PenSelf))return T("请启用 SlotFX 和「显示自己的特效」","Enable SlotFX and Show my effects.");
        if(room.Limited>0)return T($"受同屏上限限制，暂停了 {room.Limited} 件",$"{room.Limited} paused by display limits");
        if(room.Rack.Count>0&&room.MissingLight)return T("部分光效无法独立采样，已保留模型","Some layers cannot be sampled. Models kept.");
        if(room.Rack.Count>0&&localState!=Scene.Status.Ready)return T("等待角色","Waiting for your character");
        if(config.UnlimitedEffects)return T($"仅本机 · 手动作品 {room.ReservedWorks} 件 · 光效 {room.ReservedLayers} 层 · 已解除上限",
                 $"Local only · {room.ReservedWorks} manual works · {room.ReservedLayers} layers · no limits");
        return T($"仅本机 · 手动作品 {room.ReservedWorks}/{config.MaxInstances} · 光效 {room.ReservedLayers}/{config.MaxLayers} 层",
                 $"Local only · {room.ReservedWorks}/{config.MaxInstances} manual works · {room.ReservedLayers}/{config.MaxLayers} layers");
    }
    private void RackSearch(){
        var query=rackQuery.Trim();
        rackLibrary=room.Index.Parts.Where(p=>p.Key.Effect&&GameCatalog.Matches(p,query)).ToArray();
        SelectRackPart(rackLibrary.FirstOrDefault(p=>rackChoice!=null&&p.Mod.Id==rackChoice.Source&&p.Key.Id==rackChoice.Key)
            ??rackLibrary.FirstOrDefault());
    }
    private void SelectRackPart(ModPart? value){
        rackEditing=default;
        rackPart=value;
        rackChoice=value==null?null:room.Choose(value);
    }
    private void RackList(float em){
        if(rackTab==RackTab.Library){
            ImGui.SetNextItemWidth(-1);
            if(ImGui.InputTextWithHint("###rackQuery",T("名称、作者或编号","Name, author or ID"),ref rackQuery,120))RackSearch();
            if(rackLibrary.Length==0&&!room.Scanning){
                Line(T("没有匹配的 SlotFX 作品。可从「模组来源」导入 PMP。","No SlotFX works found. Import a PMP from Mod source."));
                return;
            }
        }
        int n=rackTab==RackTab.Current?room.Rack.Count:rackTab==RackTab.Library?rackLibrary.Length:config.EffectTemplates.Count;
        if(n==0&&rackTab!=RackTab.Library){
            Line(rackTab==RackTab.Current?T("从作品库添加第一件特效。","Add a work from the library."):
                T("在「已添加」中保存样式或整组。","Save a style or group from Active."));
            return;
        }
        Pane("###rackRows",Vector2.Zero,()=>{
            float h=ImGui.GetTextLineHeightWithSpacing()+.45f*em;
            float space=ImGui.GetStyle().ItemSpacing.Y;
            float w=ImGui.GetContentRegionAvail().X;
            int begin=Math.Clamp((int)(ImGui.GetScrollY()/h)-1,0,n);
            int end=Math.Min(n,begin+(int)(ImGui.GetWindowHeight()/h)+5);
            if(begin>0)ImGui.Dummy(new(1,begin*h-space));
            for(int i=begin;i<end;i++){
                string title;
                bool selected;
                if(rackTab==RackTab.Current){
                    var p=room.Rack[i].Piece;
                    title=(i+1)+"  "+(p.Manual!.Visible?"":T("已隐藏 · ","Off · "))+room.Index.Label(p,english);
                    selected=p.Manual.Id==rackFocus;
                }else if(rackTab==RackTab.Library){
                    title=room.Index.Label(rackLibrary[i],english);selected=ReferenceEquals(rackLibrary[i],rackPart);
                }else{
                    var saved=config.EffectTemplates[i];
                    title=(saved.Single?T("样式","Style"):T("整组","Group"))+"  "+saved.Name;selected=saved.Id==templateFocus;
                }
                if(ImGui.Selectable(Fit(title,w-em)+"###rackRow"+i,selected,ImGuiSelectableFlags.None,new(0,h-space))){
                    rackDragging=false;deleteTemplate=default;
                    if(rackTab==RackTab.Current)rackFocus=room.Rack[i].Piece.Manual!.Id;
                    else if(rackTab==RackTab.Library)SelectRackPart(rackLibrary[i]);
                    else templateFocus=config.EffectTemplates[i].Id;
                }
                Tip(title);
            }
            if(end<n)ImGui.Dummy(new(1,(n-end)*h-space));
        },false);
    }
    private void RackLibrary(float em){
        if(rackPart==null||rackChoice==null){
            Line(T("特效栏接受 SlotFX 作品。脚印和原版装备继续在试衣间选择。","Use SlotFX works here. Choose footprints and game gear in the dressing room."));
            return;
        }
        var part=rackPart;
        var choice=rackChoice;
        RackTitle(room.Index.Label(part,english));
        ImGui.TextDisabled(Slots[(int)part.Key.Slot]+"  "+part.Key.Number+"    ·    SlotFX");
        if(part.Mod.Author.Length!=0)RackTitle(part.Mod.Author);
        Divider();
        foreach(var group in part.Mod.Groups)
            if(group.Applies(part.Key))DrawOptionGroup(group,choice,em);
        if(rackEditing!=Guid.Empty&&room.Rack.Any(x=>x.Piece.Manual!.Id==rackEditing&&x.Piece.Same(choice))){
            if(Accent(T("应用到所选单件","Update selected copy")+"###rackEdit",new(-1,0))){
                room.EditEffect(rackEditing,choice);rackFocus=rackEditing;rackEditing=default;rackTab=RackTab.Current;
            }
        }else if(Accent(T("添加到特效栏","Add to effects")+"###rackAdd",new(-1,0))){
            StartWearing();rackFocus=room.AddEffect(choice);rackTab=RackTab.Current;
        }
        ImGui.Spacing();
        Line(T("无需穿戴对应装备。可以重复添加，分别调整。","No matching gear required. Add a work more than once to adjust each copy."));
        ImGui.Spacing();
        Line(T("本机只播放可采样的光效。手动添加的同一作品优先显示。","Only locally sampled layers play here. A ready copy takes priority over its equipped version."));
    }
    private void RackTitle(string name){
        ImGui.TextUnformatted(Fit(name,ImGui.GetContentRegionAvail().X-ImGui.GetFontSize()*.5f));Tip(name);
    }
    private bool RackMotion(LoadedPiece entry,EffectInstance values,float em){
        if(entry.Effect is not {} work)return false;
        if(entry.Rig.Emotes is {} set)return EmotePicker(set,work.MotionLabels,ref values.EmoteMotion,ref values.EmoteReplay);
        if(entry.Rig.Clips.Length<2)return false;
        string Text(string zh,string tw,string en)=>english?en:Traditional?tw:zh;
        if(!work.HasMotion(1)){
            Line(Text("挂点轨迹仅支持默认动作。","掛點軌跡僅支援預設動作。","Only the default motion has compatible VFX tracks."));
            return false;
        }
        string Label(int i){
            string name=i<work.MotionLabels.Length?work.MotionLabels[i]:"";
            if(name.Length==0||name==entry.Rig.Clips[i].Name)
                name=i==0?Text("默认循环","預設循環","Default loop"):Text("备选动作","備選動作","Alternate")+" "+i;
            return $"{i+1}. {name}";
        }
        int prior=values.Motion;
        var gap=ImGui.GetStyle().ItemSpacing.X;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Text("动作","動作","Motion"));
        ImGui.SameLine();
        float width=Math.Max(em*4,ImGui.GetContentRegionAvail().X-5*em-gap);
        ImGui.SetNextItemWidth(width);
        string preview=Label(prior);
        if(ImGui.BeginCombo("###rackMotion",Fit(preview,width-ImGui.GetFrameHeight()-em))){
            try{
                for(int i=0;i<entry.Rig.Clips.Length;i++){
                    if(!work.HasMotion(i))continue;
                    string name=Label(i);
                    if(ImGui.Selectable(Fit(name,ImGui.GetContentRegionAvail().X)+"###rackClip"+i,i==prior))values.Motion=i;
                    if(i==prior)ImGui.SetItemDefaultFocus();
                    Tip(name);
                }
            }finally{ImGui.EndCombo();}
        }else Tip(preview);
        ImGui.SameLine();
        if(ImGui.Button(Text("默认","預設","Default")+"###rackDefaultMotion",new(5*em,0)))values.Motion=0;
        Tip(Text("仅恢复这件作品的默认动作","僅恢復這件作品的預設動作","Restore the default motion for this copy only."));
        return values.Motion!=prior;
    }
    private void RackDetail(float em){
        var entry=room.Rack.FirstOrDefault(x=>x.Piece.Manual!.Id==rackFocus);
        if(entry==null){
            if(!room.Loading&&Accent(T("前往作品库","Open library")+"###rackBrowse",new(-1,0)))rackTab=RackTab.Library;
            if(room.Error is {} error)Line(T(error,EnglishIssue(error)));
            return;
        }
        var p=entry.Piece;
        var values=p.Manual!.Copy();
        var w=ImGui.GetContentRegionAvail().X;
        RackTitle(room.Index.Label(p,english));
        var disabled=room.Loading;
        if(disabled)ImGui.BeginDisabled();
        try{
            bool edit=ImGui.Checkbox(T("显示","Visible")+"###rackVisible",ref values.Visible);
            ImGui.SameLine();
            edit|=ImGui.Checkbox(T("光效","VFX")+"###rackLights",ref values.Lights);
            bool more=room.Rack.All(x=>x.Piece.Manual!.MoreLights);
            string label=T("整栏补全","Fill gaps");
            bool oneRow=ImGui.GetItemRectMax().X-ImGui.GetCursorScreenPos().X+
                ImGui.CalcTextSize(label).X+ImGui.GetFrameHeight()+ImGui.GetStyle().ItemInnerSpacing.X+
                2*ImGui.GetStyle().ItemSpacing.X+5*em<w;
            if(oneRow)ImGui.SameLine();
            if(ImGui.Checkbox(label+"###rackCoverage",ref more))room.PreferCoverage(more);
            Tip(T("仅影响本机特效栏。尝试使用原贴图的较小尺寸，补全更多发射器。载入完成后一同切换，可撤销。",
                "All local entries. Uses smaller levels from the original textures to fit more emitters. Switches after loading. Can be undone."));
            if(w>14*em)ImGui.SameLine(ImGui.GetCursorPosX()+w-5*em);
            if(ImGui.Button(T("复位","Reset")+"###rackReset",new(5*em,0))){values.Reset();edit=true;}
            bool motionChanged=RackMotion(entry,values,em);
            bool active=false;
            bool Slide(string name,string id,ref float value,float min,float max,string format){
                float old=value;
                ImGui.SetNextItemWidth(Math.Max(4*em,w-4.8f*em));
                bool changed=ImGui.SliderFloat(name+"###"+id,ref value,min,max,format);
                active|=ImGui.IsItemActive();
                if(changed)value=float.IsFinite(value)?Math.Clamp(value,min,max):old;
                return changed;
            }
            edit|=Slide(T("大小","Scale"),"rackScale",ref values.Size,.05f,5,"%.2f");
            edit|=Slide(T("左右","X"),"rackX",ref values.X,-5,5,"%.2f");
            edit|=Slide(T("上下","Y"),"rackY",ref values.Y,-5,5,"%.2f");
            edit|=Slide(T("前后","Z"),"rackZ",ref values.Z,-5,5,"%.2f");
            edit|=Slide(T("俯仰","Pitch"),"rackPitch",ref values.Pitch,-180,180,"%.1f°");
            edit|=Slide(T("朝向","Yaw"),"rackYaw",ref values.Yaw,-180,180,"%.1f°");
            edit|=Slide(T("翻滚","Roll"),"rackRoll",ref values.Roll,-180,180,"%.1f°");
            edit|=RackSockets(entry,values,ref active);
            if(edit||motionChanged)room.Tune(values,motionChanged||!rackDragging);
            rackDragging=active&&(edit||rackDragging);
            float third=(w-2*ImGui.GetStyle().ItemSpacing.X)/3;
            if(ImGui.Button(T("复制","Copy")+"###rackDuplicate",new(third,0)))rackFocus=room.DuplicateEffect(rackFocus);
            ImGui.SameLine();
            if(ImGui.Button(T("移除","Remove")+"###rackRemove",new(third,0)))room.RemoveEffect(rackFocus);
            ImGui.SameLine();
            if(ImGui.Button(T("清空栏","Clear all")+"###rackClear",new(-1,0)))room.SetRack([]);
            Tip(T("只清空特效栏，可用下方按钮恢复。","Only clears the effects panel. You can undo this."));
            Divider();
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("###rackName",T("模板名称","Template name"),ref rackName,80);
            if(Accent(T("保存单件样式","Save style")+"###saveStyle",new((w-ImGui.GetStyle().ItemSpacing.X)*.5f,0)))SaveRack(true);
            ImGui.SameLine();
            if(Accent(T("保存整组","Save group")+"###saveGroup",new(-1,0)))SaveRack(false);
            int rims=entry.Rig.RimMaterials;
            if(rims>0)Line(T(Traditional?$"作者邊緣光 · {rims} 組材質 · 跟隨合影選幀":$"作者边缘光 · {rims} 组材质 · 跟随合影选帧",
                $"Rim light · {rims} materials · follows photo frame"));
            int sweeps=entry.Rig.SweepMaterials;
            if(sweeps>0)Line(T(Traditional?$"作者流動掃光 · {sweeps} 組材質 · 跟隨合影選幀":$"作者流动扫光 · {sweeps} 组材质 · 跟随合影选帧",
                $"Sweep light · {sweeps} materials · follows photo frame"));
            if(entry.Effect?.Portable is {} light&&light.TotalEmitters>0)
                ImGui.TextDisabled(T($"独立采样 · {light.Emitters}/{light.TotalEmitters} 个发射器",$"Sampled · {light.Emitters}/{light.TotalEmitters} emitters"));
            if(entry.Effect is {Trimmed:true})Line(T("受总预算限制，部分光效已省略。","Some layers were omitted to fit the budget."));
            else if(entry.Effect?.Portable is {MaxColorEdge:>0} compact)
                ImGui.TextDisabled(T($"彩色贴图优先取 {compact.MaxColorEdge} 像素级别",$"Color mip target · {compact.MaxColorEdge} px"));
            else if(values.MoreLights)ImGui.TextDisabled(T("已保留原采样","Original sampling kept"));
            if(p.Options.Count>0&&room.Index.Find(p) is {} mod&&ImGui.Button(T("修改作品选项","Edit mod options")+"###rackOptions",new(-1,0))){
                rackQuery="";RackSearch();
                rackPart=mod;rackChoice=p.Copy();rackChoice.Manual=null;
                rackEditing=rackFocus;rackTab=RackTab.Library;
            }
        }finally{if(disabled)ImGui.EndDisabled();}
    }
    private void SaveRack(bool single,EffectTemplate? replace=null){
        if(room.Loading||room.Rack.Count==0){RackMessage(T("请等作品载入","Wait for the work to load."));return;}
        string name=(replace?.Name??rackName).Trim();
        if(string.IsNullOrEmpty(name)){RackMessage(T("请输入模板名称","Name your template."));return;}
        var list=config.EffectTemplates;
        if(replace==null&&list.Count>=EffectTemplate.MaxSaved){RackMessage(T("模板列表已满","Template list full."));return;}
        if(replace==null&&list.Any(x=>x.Single==single&&string.Equals(x.Name,name,StringComparison.OrdinalIgnoreCase))){
            RackMessage(T("已有同名模板，可在模板列表更新","Name in use. Update it under Saved."));return;
        }
        try{
            var savedSet=EffectTemplate.Capture(name,room.Rack,single?rackFocus:Guid.Empty,replace?.Id??Guid.Empty);
            if(!StoreRack(replace,savedSet))return;
            templateFocus=savedSet.Id;
            rackName="";deleteTemplate=default;
            RackMessage(T("已保存 · ","Saved · ")+name);
        }catch(InvalidDataException){RackMessage(T("请选中有效作品并检查名称","Select a work and check the name."));}
    }
    private bool StoreRack(EffectTemplate? old,EffectTemplate? next){
        var prior=config.EffectTemplates;
        int at=old==null?prior.Count:prior.IndexOf(old);
        if(at<0||old==null&&next==null||next is {Sane:false})return false;
        var staged=new List<EffectTemplate>(prior);
        if(old==null)staged.Add(next!);
        else if(next==null)staged.RemoveAt(at);
        else staged[at]=next;
        config.EffectTemplates=staged;
        saved=false;Save();
        if(saved)return true;
        config.EffectTemplates=prior;
        RackMessage(T("保存失败，已保留原模板","Save failed. Kept the previous templates."));
        return false;
    }
    private void RackTemplate(float em){
        if(config.EffectTemplates.FirstOrDefault(x=>x.Id==templateFocus) is not {} item){
            Line(T("保存的模板只在本机可见。","Saved templates are local to this device."));return;
        }
        RackTitle(item.Name);
        ImGui.TextDisabled(item.Single?T("单件样式","Single style"):T($"整组 · {item.Pieces.Count} 件",$"Group · {item.Pieces.Count} works"));
        Divider();
        foreach(var p in item.Pieces){
            string title=room.Index.Find(p)!=null?room.Index.Label(p,english):T("缺少 · ","Missing · ")+p.Title;
            RackTitle(title);
        }
        ImGui.Spacing();
        Line(item.Single?T("选中同一作品时会替换它的样式，否则恢复原条目。","Applies to the selected copy of the same work, or restores its saved entry."):
            T("整组载入成功后替换特效栏。保留试衣间和脚印。","Replaces the effects panel after loading. Keeps gear and footprints."));
        if(Accent(T("应用模板","Apply template")+"###rackApply",new(-1,0))){
            StartWearing();room.ApplyTemplate(item,rackFocus);deleteTemplate=default;
            rackTab=RackTab.Current;
        }
        float w=ImGui.GetContentRegionAvail().X;
        if(ImGui.Button(T("更新模板","Update")+"###rackUpdate",new((w-ImGui.GetStyle().ItemSpacing.X)*.5f,0)))SaveRack(item.Single,item);
        Tip(T("使用当前特效栏或当前选中的单件更新此模板。","Overwrite with your current group or selected work."));
        ImGui.SameLine();
        if(ImGui.Button((deleteTemplate==item.Id?T("确认删除","Confirm"):T("删除","Delete"))+"###rackDelete",new(-1,0))){
            if(deleteTemplate==item.Id){
                if(StoreRack(item,null))deleteTemplate=templateFocus=default;
            }else deleteTemplate=item.Id;
        }
    }
}
