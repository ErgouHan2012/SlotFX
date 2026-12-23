using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using SlotFX.Core;
using SlotFX.Game;
using SlotFX.Wardrobe;

namespace SlotFX;

public sealed partial class Plugin
{
    private sealed class FittingWindow(Plugin plugin):Window("SlotFX · 试衣间###slotfxWardrobe",ImGuiWindowFlags.NoCollapse)
    {
        public override void PreDraw(){
            plugin.UpdateLanguage();
            WindowName=plugin.ProductTitle(plugin.ImportText("SlotFX · 试衣间","SlotFX · 試衣間","SlotFX · Dressing room"),"slotfxWardrobe");
            float em=ImGui.GetFontSize();
            var display=ImGui.GetIO().DisplaySize;
            var max=Vector2.Max(new(420,320),display-new Vector2(16,32));
            ImGui.SetNextWindowSizeConstraints(Vector2.Min(new(37*em,25*em),max),max);
            var initial=Vector2.Min(new(49*em,31*em),max);
            if(initial.X+60>display.X||initial.Y+60>display.Y)
                ImGui.SetNextWindowPos(Vector2.Max(new(8,8),(display-initial)*.5f),ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowSize(initial,ImGuiCond.FirstUseEver);
        }
        public override void Draw()=>plugin.DrawWardrobe();
    }

    private bool outfitsTab;
    private string filter="",setName="",toast="";
    private double toastUntil;
    private int partSlot=-1,kind,selectedSet=-1;
    private string confirmAction="";
    private Outfit? confirmSet;
    private ModPart? inspecting;
    private OutfitPiece? editPiece,editOrigin;
    private PieceMenu? pieceMenu;
    private Task<PieceMenu>? readingMenu;
    private CancellationTokenSource? menuStop;
    private bool otherOptions;
    private ModIndex? shownIndex;
    private ModPart[] visibleParts=[];
    private bool refilter=true,scrollTop;

    private void OpenWardrobe(){
        fittingWindow.IsOpen=true;
        libraryTab=footTab=outfitsTab=false;
        if(room.Index==ModIndex.Empty)room.Scan();
    }
    private void Message(string value){
        toast=value;toastUntil=clock.Elapsed.TotalSeconds+3;
    }
    private void SwitchPanel(bool outfits){
        footTab=false;libraryTab=false;
        outfitsTab=outfits;confirmAction="";confirmSet=null;
        if(outfits&&((uint)selectedSet>=config.Outfits.Count||!AvailableSet(config.Outfits[selectedSet])))
            selectedSet=config.Outfits.FindIndex(AvailableSet);
    }
    private static bool Accent(string label,Vector2 size,bool on=true){
        if(!on)return ImGui.Button(label,size);
        ImGui.PushStyleColor(ImGuiCol.Button,OmniaReborn.Brand.Primary);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered,OmniaReborn.Brand.Hover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive,OmniaReborn.Brand.Pressed);
        try{return ImGui.Button(label,size);}finally{ImGui.PopStyleColor(3);}
    }
    private static string Fit(string label,float width){
        label=label.Replace("##","＃＃",StringComparison.Ordinal).Replace('%','％');
        if(ImGui.CalcTextSize(label).X<=width)return label;
        float available=width-ImGui.CalcTextSize("…").X;
        int lo=0,hi=label.Length;
        while(lo<hi){
            int n=(lo+hi+1)/2;
            if(ImGui.CalcTextSize(label[..n]).X<=available)lo=n;else hi=n-1;
        }
        if(lo>0&&char.IsHighSurrogate(label[lo-1]))lo--;
        return label[..lo]+"…";
    }
    private static void Tip(string text){
        if(!ImGui.IsItemHovered())return;
        ImGui.BeginTooltip();
        try{ImGui.PushTextWrapPos(ImGui.GetFontSize()*25);try{ImGui.TextUnformatted(text);}finally{ImGui.PopTextWrapPos();}}
        finally{ImGui.EndTooltip();}
    }
    private static void Pane(string id,Vector2 size,Action draw,bool border=true){
        bool visible=ImGui.BeginChild(id,size,border);
        try{if(visible)draw();}finally{ImGui.EndChild();}
    }
    private void StartWearing(){
        if(!config.Enabled)SetEnabled(true);
    }
    private void DrawWardrobe(){
        OmniaReborn.Brand.Title("",english);
        LocalizeMark();
        float em=ImGui.GetFontSize();
        if(!ReferenceEquals(room.Index,shownIndex)){
            shownIndex=room.Index;refilter=true;footQuery=null;footRows=[];
            if(editPiece!=null){
                if(shownIndex.Find(editPiece) is {} changed)FocusPart(changed);
                else{inspecting=null;editPiece=editOrigin=null;CloseMenu();}
            }
        }
        float right=ImGui.GetCursorPosX()+ImGui.GetContentRegionAvail().X;
        if(Accent(ImportText("试穿","試穿","Try on")+"###try",new(5*em,0),!outfitsTab&&!footTab&&!libraryTab))SwitchPanel(false);
        ImGui.SameLine();
        if(Accent(ImportText("套装","套裝","Outfits")+"  "+config.Outfits.Count(AvailableSet)+"###outfits",new(7*em,0),outfitsTab&&!footTab&&!libraryTab))SwitchPanel(true);
        ImGui.SameLine();
        if(Accent(ImportText("特效脚印","特效腳印","Footprints")+"###footprints",new(6.6f*em,0),footTab&&!libraryTab)){
            footTab=true;libraryTab=false;footFilter="";
        }
        if(right>=36.8f*em)ImGui.SameLine(right-16.5f*em);
        else if(right>=32*em)ImGui.SameLine();
        if(ImGui.Button(ImportText("刷新模组","重新整理","Refresh")+"###refreshMods",new((right<36.8f*em?5.5f:7)*em,0)))room.Scan();
        ImGui.SameLine();
        if(ImGui.Button((footTab?T("关闭脚印","Remove prints"):T("卸下穿搭","Clear outfit"))+"###clearOutfit",new(-1,0))){
            if(footTab)SelectFoot(null);else room.ClearOutfit();
            toast="";
        }
        ImGui.Spacing();
        if(libraryTab){
            DrawModFolders(em);return;
        }
        if(!footTab){
            ImGui.Checkbox(T("覆盖所选部位的原外观","Hide original gear in selected slots")+"###overrideSlots",ref room.Override);
            Tip(T("只隐藏试穿部位，其他装备保持原样。","Only hide gear in the slots you are trying on."));
        }else{
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(T("特效脚印","Footprints")+"  "+room.Index.Footprints.Length);
        }
        if(right>=30*em||!english)ImGui.SameLine(right-7.5f*em);
        if(ImGui.Button(ImportText("模组来源","模組來源","Mod source")+"###source",new(-1,0))){
            folderInput=room.LibraryDirectory;
            footTab=false;libraryTab=true;
        }
        Divider();
        if(footTab){DrawFootprints(em);return;}
        float height=Math.Max(13*em,ImGui.GetContentRegionAvail().Y-ImGui.GetFrameHeightWithSpacing()-8);
        float width=ImGui.GetContentRegionAvail().X;
        Pane("###library",new(width*.49f,height),()=>{if(outfitsTab)SavedOutfits(em);else ModPicker(em);});
        ImGui.SameLine();
        Pane("###details",new(0,height),()=>{if(outfitsTab)OutfitDetail(em);else PartDetails(em);});
        ImGui.Spacing();
        if(room.Loading){
            if(ImGui.SmallButton(T("取消","Cancel")+"###cancelTry"))room.CancelChange();
            ImGui.SameLine();
        }
        string status=WardrobeStatus();
        ImGui.TextUnformatted(Fit(status,ImGui.GetContentRegionAvail().X-em));
        Tip(status);
    }
    private string WardrobeStatus(){
        if(room.Scanning)return T("正在读取模组…","Scanning mods…");
        if(room.Error is {} error){
            if(error.Contains("AVFX")||error.Contains("可播放的装备光效"))
                return T("这组选项暂不支持独立播放，请换个选项","These effects can’t play independently. Try another option.");
            if(error.Contains("套装需要的皮肤或骨架"))return T(error,"This outfit requires a skin or skeleton missing from your library.");
            return T(error,EnglishIssue(error));
        }
        if(room.WaitingPose)return room.Worn.Any(x=>x.Key.Slot.IsWeapon()&&!x.Key.Effect)
            ?T("等待对应主手或副手武器显示","Waiting for the matching hand's weapon to be visible")
            :T("等待角色骨骼","Waiting for your skeleton");
        if(room.Loading)return localState!=Scene.Status.Ready?T("等待角色","Waiting for your character"):T("正在加载套装…","Loading outfit…");
        if(!config.Enabled&&room.Worn.Count>0)return T("SlotFX 已关闭","SlotFX is off");
        if(room.HasFrames&&!SceneReady)return graphicsFailed?T("绘制已暂停，已保留原外观","Rendering paused. Base appearance retained."):
            T($"等待游戏画面 · 已保留原外观 · {sceneQueue.State}/{sceneQueue.Last}",$"Waiting for the game scene · original outfit retained · {sceneQueue.State}/{sceneQueue.Last}");
        if(room.Worn.Any(x=>x.Effect!=null)&&!config.PenSelf)return T("请开启「显示自己的特效」","Enable Show my effects to see SlotFX pieces.");
        if(!config.PenLights&&room.Worn.Any(x=>x.Model?.LightOnly==true))return T("请开启「本人的附加光效」","Enable My extra VFX to see effect-only pieces.");
        if(toast!=""&&clock.Elapsed.TotalSeconds<toastUntil)return toast;
        if(room.MissingMaterials>0)return T("缺少材质，选中装备后可补文件或添加配套模组","Missing materials. Select the piece to link files or companion mods.");
        if(room.MissingLight)return config.StandaloneWardrobe||room.Worn.Any(w=>w.Model?.LightIssue!=null)?
            T("部分光效暂不支持独立播放","Some effects are unavailable in standalone playback."):
            T("模型已载入，部分光效未就绪","Models loaded. Some VFX are unavailable.");
        if(mode!=PlaybackScene.World&&!verifiedLocalPose&&room.Override)return T("当前场景保留原外观","Original gear retained in this scene.");
        if(room.Override&&room.OriginalSlots!=0&&visibility.Slots==0)return visibility.State(english);
        if(room.Worn.Count!=0)return T($"已穿戴 {room.Worn.Count} 件  ·  光效 {room.Layers} 层",$"Wearing {room.Worn.Count}  ·  {room.Layers} VFX layers");
        return T($"可选 {visibleParts.Length} 件 · 可叠穿同一部位",$"{visibleParts.Length} pieces · You can wear several in the same slot.");
    }
    private static string EnglishIssue(string message){
        if(message.Contains("Penumbra"))return "Enable Penumbra and check its mod directory.";
        if(message.Contains("找不到"))return "A saved piece is missing. Refresh or reselect the mod.";
        if(message.Contains("隐藏"))return "All meshes are hidden. Select parts in the mod options.";
        if(message.Contains("体型"))return "This mod has no model for your character.";
        if(message.Contains("超过")||message.Contains("过大"))return "Outfit exceeds a limit. Try fewer pieces.";
        if(message.Contains("选项"))return "Check your mod options and try again.";
        return "Could not load the outfit. Check the mod files or see the Dalamud log.";
    }
    private bool DropDown(string label,string preview,float width,IEnumerable<(int Id,string Name)> values,ref int pick){
        ImGui.SetNextItemWidth(width);
        if(!ImGui.BeginCombo(label,preview))return false;
        bool changed=false;
        try{
            foreach(var (id,name) in values)
                if(ImGui.Selectable(name+"###choice"+id,pick==id)){pick=id;changed=true;}
        }finally{ImGui.EndCombo();}
        return changed;
    }
    private void RefreshParts(){
        string q=filter.Trim();
        visibleParts=room.Index.Parts.Where(p=>(partSlot<0||(int)p.Key.Slot==partSlot)
            &&(kind==3?p.Mod.Original!=null:p.Mod.Original==null&&(kind switch{
                2=>p.Key.Effect,4=>p.LightOnly,_=>p.Key.Effect||p.LightOnly}))
            &&GameCatalog.Matches(p,q)).ToArray();
        refilter=false;scrollTop=true;
    }
    private void FocusPart(ModPart part){
        if(!PlayerCatalog.Available(part))return;
        inspecting=part;editOrigin=room.Selection.FirstOrDefault(x=>x.Source==part.Mod.Id&&x.Key==part.Key.Id);
        editPiece=editOrigin?.Copy()??room.Choose(part);
        CloseMenu();
        RefreshMaterials(part,editPiece);
        toast="";
    }
    private void CloseMenu(){
        CloseCompanions();
        CloseRepair();
        menuStop?.Cancel();menuStop?.Dispose();menuStop=null;
        readingMenu=null;pieceMenu=null;otherOptions=false;
    }
    private void RefreshMaterials(ModPart part,OutfitPiece piece){
        menuStop?.Cancel();menuStop?.Dispose();menuStop=null;readingMenu=null;
        pieceMenu??=PieceMenu.Basic(part,[],1);
        if(part.Key.Effect||part.LightOnly)return;
        try{
            var automatic=piece.Copy();automatic.Variant=0;
            var map=part.Resolve(automatic);
            var ids=map.Variants();
            if(piece.Variant!=0&&!ids.Contains(piece.Variant))piece.Variant=0;
            if(pieceMenu.Variants.Length==0)pieceMenu=PieceMenu.Basic(part,ids,map.Material);
            if(ids.Length<2&&pieceMenu.Main.Length+pieceMenu.Other.Length<2)return;
            menuStop=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            readingMenu=room.InspectOptions(part,piece,menuStop.Token);
        }catch(InvalidDataException){ /* Wear reports missing mod options. */ }
    }
    private void ModPicker(float em){
        ImGui.SetNextItemWidth(-1);
        string search=kind==3?T("搜索装备、物品 ID 或模型编号","Search gear, item ID or model ID"):
            T("搜索模组、作者或模型编号","Search mod, author or model ID");
        if(ImGui.InputTextWithHint("###modSearch",search,ref filter,160))refilter=true;
        float width=ImGui.GetContentRegionAvail().X;
        var all=T("全部部位","All slots");
        refilter|=DropDown("###part",partSlot<0?all:Slots[partSlot],width*.5f,Enumerable.Range(0,SlotRules.Count)
            .Where(i=>((Slot)i).IsGear()||i==(int)Slot.Standing&&room.Index.Parts.Any(p=>p.Key.Slot==Slot.Standing))
            .Select(i=>(i,Slots[i])).Prepend((-1,all)),ref partSlot);
        ImGui.SameLine();
        (int Id,string Name)[] types=[(0,T("全部特效","All effects")),(2,"SlotFX"),(4,T("纯光效","VFX only")),(3,T("原版装备","Game gear"))];
        if(DropDown("###type",types.First(t=>t.Id==kind).Name,-1,types,ref kind)){
            refilter=true;
            if(kind==3)room.LoadCatalog();
        }
        if(refilter)RefreshParts();
        var worn=room.Selection;
        // A preset may change the same piece without changing its mod index.
        // Refresh only when its selected instance changes, keeping unsaved
        // edits on an unworn piece and open menus on unrelated edits intact.
        if(editPiece is {} edit&&inspecting is {} part){
            var active=worn.FirstOrDefault(edit.Same);
            if(!ReferenceEquals(active,editOrigin)){
                editOrigin=active;
                if(active!=null&&(!active.Matches(edit)||!SocketAdjustment.Same(active.Sockets,edit.Sockets)))FocusPart(part);
            }
        }
        Pane("###partList",Vector2.Zero,()=>{
            if(scrollTop){ImGui.SetScrollY(0);scrollTop=false;}
            if(visibleParts.Length==0){
                if(!room.Scanning)Line(T("没有匹配的部件","No pieces found"));
                return;
            }
            // Large libraries are virtualized. Only visible labels are measured.
            float h=ImGui.GetTextLineHeightWithSpacing()+.35f*em;
            float gap=ImGui.GetStyle().ItemSpacing.Y;
            int first=Math.Clamp((int)(ImGui.GetScrollY()/h)-1,0,visibleParts.Length);
            int end=Math.Min(first+(int)(ImGui.GetWindowHeight()/h)+5,visibleParts.Length);
            if(first>0)ImGui.Dummy(new(1,first*h-gap));
            for(int i=first;i<end;i++){
                var entry=visibleParts[i];
                bool chosen=worn.Any(p=>p.Source==entry.Mod.Id&&p.Key==entry.Key.Id);
                var slotName=Slots[(int)entry.Key.Slot];
                string title=room.Index.Label(entry,english);
                string label=(chosen?T("[已穿] ","[On] "):"")+(entry.Key.Effect||entry.LightOnly?"FX  ":"")+slotName+"  "+title;
                if(ImGui.Selectable(Fit(label,ImGui.GetContentRegionAvail().X-em)+"###item"+i,entry==inspecting,
                    ImGuiSelectableFlags.None,new Vector2(0,h-gap)))FocusPart(entry);
                Tip(title+"\n"+slotName+"  "+entry.Key.Number+"  ·  "+entry.Mod.Author+"\n"+
                    (entry.Mod.Original is {} src?"ID "+src.ItemId:Path.GetFileName(entry.Mod.Folder)));
            }
            if(end<visibleParts.Length)ImGui.Dummy(new(1,(visibleParts.Length-end)*h-gap));
        },false);
    }
}
