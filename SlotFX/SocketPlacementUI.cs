using Dalamud.Bindings.ImGui;
using SlotFX.Core;
using SlotFX.Game;
using SlotFX.Wardrobe;

namespace SlotFX;

public sealed partial class Plugin
{
    private string SocketText(string cn,string tw,string en)=>english?en:Traditional?tw:cn;
    private string PlacementTitle=>SocketText("位置与大小","位置與大小","Position and size");
    private string SocketTitle=>SocketText("微调挂点","微調掛點","Adjust socket");
    private readonly record struct TargetOption(int Id,string Name);
    private string AnchorName(Project work){
        string bone=work.Spec.Stand?.Bone??"n_root";
        string name=bone switch{
            "n_buki_l"=>SocketText("左手持握","左手持握","Left grip"),
            "n_buki_r"=>SocketText("右手持握","右手持握","Right grip"),
            "j_te_l"=>SocketText("左手","左手","Left hand"),
            "j_te_r"=>SocketText("右手","右手","Right hand"),
            "n_throw"=>SocketText("投掷","投擲","Throw"),
            "j_sebo_c"=>SocketText("胸部","胸部","Chest"),
            _=>SocketText("整件","整件","Whole work")
        };
        return name+" · "+bone;
    }
    private List<TargetOption> WorkTargets(Project work,bool whole,LocalEffect? sampled=null){
        var options=new List<TargetOption>();
        if(whole)options.Add(new(0,AnchorName(work)));
        for(int i=0;i<work.Layers.Length;i++){
            var layer=work.Layers[i];
            if(!SocketSpace.Adjustable(layer)||sampled!=null&&!layer.Info.Attached&&sampled.Portable?.Supports(layer)!=true)continue;
            string type=layer.Info.Attached?SocketText("直挂","直掛","Joint")+" "+layer.Info.AttachmentId:
                layer.Info.NativeMotion?SocketText("轨迹","軌跡","Path"):SocketText("挂点","掛點","Point");
            string name=layer.Info.Target.StartsWith("model/",StringComparison.Ordinal)?layer.Info.Target[6..]:layer.Info.Target;
            if(!work.FromPen)name=layer.Info.Name;
            options.Add(new(i+1,$"{i+1:D2} · {type} · {name}"));
        }
        return options;
    }
    private int PickTarget(List<TargetOption> options){
        if(options.Count==1){
            RackTitle(options[0].Name);
            return options[0].Id;
        }
        var storage=ImGui.GetStateStorage();
        var key=ImGui.GetID("###socketSelection");
        int id=storage.GetInt(key,options[0].Id);
        var selected=options.FindIndex(o=>o.Id==id);
        if(selected<0){selected=0;id=options[0].Id;}
        float width=ImGui.GetContentRegionAvail().X,em=ImGui.GetFontSize();
        ImGui.SetNextItemWidth(-1);
        string name=options[selected].Name;
        if(ImGui.BeginCombo("###socketChoice",Fit(name,Math.Max(em,width-ImGui.GetFrameHeight()-em)))){
            try{
                foreach(var option in options){
                    if(ImGui.Selectable(Fit(option.Name,Math.Max(em,ImGui.GetContentRegionAvail().X-em))+"###target"+option.Id,id==option.Id)){
                        storage.SetInt(key,option.Id);id=option.Id;
                    }
                    if(id==option.Id)ImGui.SetItemDefaultFocus();
                    Tip(option.Name);
                }
            }finally{ImGui.EndCombo();}
        }else Tip(name);
        return id;
    }
    private bool PlacementSliders(SocketAdjustment value,out SocketAdjustment next,out bool dragging){
        bool active=false;
        float em=ImGui.GetFontSize(),gap=ImGui.GetStyle().ItemSpacing.X,button=ImGui.GetFrameHeight();
        float width=ImGui.GetContentRegionAvail().X;
        bool buttons=width>=8*em+2*(button+gap);
        float Slide(string id,string label,float original,float min,float max,float step){
            float v=original;
            ImGui.PushID(id);
            try{
                if(buttons){
                    if(ImGui.Button("-###dec",new(button,0)))v-=step;
                    ImGui.SameLine();
                }
                ImGui.SetNextItemWidth(buttons?width-2*(button+gap):-1);
                ImGui.SliderFloat("###value",ref v,min,max,label+"  %.3f");
                active|=ImGui.IsItemActive();
                Tip(SocketText("沿挂点局部轴调节。Ctrl + 单击可输入数值。","沿掛點局部軸調節。Ctrl + 點選可輸入數值。",
                    "Uses the socket’s local axes. Ctrl + click to enter a value."));
                if(buttons){
                    ImGui.SameLine();
                    if(ImGui.Button("+###inc",new(button,0)))v+=step;
                }
                return float.IsFinite(v)?Math.Clamp(v,min,max):original;
            }finally{ImGui.PopID();}
        }
        ImGui.PushID(value.Target);
        // The zero tick is behind the white number on every XYZ axis.
        ImGui.PushStyleColor(ImGuiCol.SliderGrab,OmniaReborn.Brand.Primary);
        ImGui.PushStyleColor(ImGuiCol.SliderGrabActive,OmniaReborn.Brand.Pressed);
        try{
            float size=Slide("scale",T("大小","Scale"),value.Size,.05f,5,.01f);
            float x=Slide("x","X",value.X,-5,5,.005f);
            float y=Slide("y","Y",value.Y,-5,5,.005f);
            float z=Slide("z","Z",value.Z,-5,5,.005f);
            dragging=active;
            next=ImGui.Button(SocketText("复位所选","重設所選","Reset selected")+"###resetSocket",new(-1,0))
                ?new(value.Target):new(value.Target,size,x,y,z);
            return value!=next;
        }finally{ImGui.PopStyleColor(2);ImGui.PopID();}
    }
    private void NativeLimit(uint mask){
        string ids=string.Join(", ",Enumerable.Range(0,12).Where(i=>(mask&(1u<<i))!=0).Select(i=>(i+1).ToString("D2")));
        Line(SocketText($"原生播放层 {ids}。实时挂点可跟随位置，原生粒子大小与内置轨迹保持原样。",
            $"原生播放層 {ids}。即時掛點可跟隨位置，原生粒子大小與內建軌跡保持原樣。",
            $"Native layers {ids}. Live points can move. Native particle sizes and baked paths stay unchanged."));
    }
    private void CompactLight(int edge){
        if(edge==0)return;
        Line(SocketText($"为同步挂点，光效采用原贴图中不超过 {edge} 像素的层级。",
            $"為同步掛點，光效採用原貼圖中不超過 {edge} 像素的層級。",
            $"To follow the socket, VFX use existing texture levels up to {edge} px."));
    }
    private bool BeginSocketPopup(string title){
        if(Accent(title+"###place",new(-1,0)))ImGui.OpenPopup("###socketPanel");
        float em=ImGui.GetFontSize();
        var display=ImGui.GetIO().DisplaySize;
        float width=Math.Min(em*20,Math.Max(160,display.X-32));
        ImGui.SetNextWindowSizeConstraints(new(width,0),new(width,Math.Max(150,display.Y-36)));
        if(display.X<38*em||display.Y<26*em)
            ImGui.SetNextWindowPos(display*.5f,ImGuiCond.Always,new(.5f,.5f));
        return ImGui.BeginPopup("###socketPanel");
    }
    private void PopupHeading(string title){
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(title);
        float right=ImGui.GetCursorPosX()+ImGui.GetContentRegionAvail().X-4*ImGui.GetFontSize();
        if(right>ImGui.GetItemRectSize().X+ImGui.GetStyle().ItemSpacing.X)ImGui.SameLine(right);
        if(ImGui.Button(T("完成","Done")+"###finishPlacement",new(-1,0)))ImGui.CloseCurrentPopup();
    }
    private void PenPlacement(PenEntry entry,Project work,PenSettings settings){
        settings.NormalizePlacement();
        LocalPlacement(work,ref settings.Size,ref settings.X,ref settings.Y,ref settings.Z,ref settings.Sockets,entry.Placement);
    }
    private void LocalPlacement(Project work,ref float size,ref float x,ref float y,ref float z,
        ref SocketAdjustment[]? sockets,PenSocketPlayback? sampler){
        if(!SocketSpace.HasSockets(work)){Transform(ref size,ref x,ref y,ref z);return;}
        ImGui.PushID(work.Spec.Id);
        try{
            int id=PickTarget(WorkTargets(work,true));
            var initial=id==0?new(0,size,x,y,z):SocketAdjustment.Find(sockets,id)??new SocketAdjustment(id);
            if(PlacementSliders(initial,out var next,out _)){
                if(id==0)(size,x,y,z)=(next.Size,next.X,next.Y,next.Z);
                else sockets=SocketAdjustment.Set(sockets,next);
                Changed();
            }
            if(sampler is {} state){
                if(state.Retry>0&&!state.Done||state.Done&&(state.Active&~state.Supported)!=0)NativeLimit(state.Active&~state.Supported);
                else if(!state.Uploaded)Line(SocketText("正在准备挂点光效…","正在準備掛點光效…","Preparing local VFX…"));
                else if(state.Lights is {} lights)CompactLight(lights.MaxColorEdge);
            }
        }finally{ImGui.PopID();}
    }
    private bool RackSockets(LoadedPiece entry,EffectInstance values,ref bool dragging){
        if(entry.Effect is not {} work||!SocketSpace.HasSockets(work.Project))return false;
        if(SocketSpace.Prop(work.Project))RackTitle(AnchorName(work.Project));
        var options=WorkTargets(work.Project,false,work);
        if(options.Count==0)return false;
        ImGui.PushID(values.Id.ToString("N"));
        try{
            if(!BeginSocketPopup(SocketTitle))return false;
            try{
                PopupHeading(SocketTitle);
                int id=PickTarget(options);
                var original=SocketAdjustment.Find(values.Sockets,id)??new SocketAdjustment(id);
                bool edited=PlacementSliders(original,out var next,out bool active);
                dragging|=active;
                if(edited)values.Sockets=SocketAdjustment.Set(values.Sockets,next);
                return edited;
            }finally{ImGui.EndPopup();}
        }finally{ImGui.PopID();}
    }
    private bool TrialPlacement(OutfitPiece selection){
        var item=room.Worn.FirstOrDefault(x=>selection.Matches(x.Piece));
        if(item==null)return false;
        var options=new List<TargetOption>();
        if(item.Effect is {} work&&SocketSpace.HasSockets(work.Project))
            options=WorkTargets(work.Project,true,config.StandaloneWardrobe?work:null);
        else if(item.Model?.Light is {} gear){
            bool weapon=item.Key.Slot.IsWeapon();
            foreach(var socket in gear.Cues.Select(c=>c.Socket).Where(s=>s.Adjustable(weapon)).DistinctBy(s=>s.Eid)){
                string name=socket.Bone??Slots[(int)item.Key.Slot];
                options.Add(new(socket.Eid,socket.Eid==0?name:$"{name} · EID {socket.Eid}"));
            }
        }
        if(options.Count==0)return false;
        ImGui.PushID(item.Piece.Source+"/"+item.Piece.Key);
        try{
            if(!BeginSocketPopup(PlacementTitle))return true;
            try{
                PopupHeading(PlacementTitle);
                int id=PickTarget(options);
                bool loading=room.Loading;
                if(loading)ImGui.BeginDisabled();
                try{
                    var current=SocketAdjustment.Find(item.Piece.Sockets,id)??new SocketAdjustment(id);
                    if(PlacementSliders(current,out var next,out bool dragging)&&room.TuneTrial(item,next))
                        selection.Sockets=item.Piece.Sockets?.ToArray();
                    if(!loading&&!dragging)room.PrepareTrial(item);
                }finally{if(loading)ImGui.EndDisabled();}
                if(room.Loading)Line(SocketText("正在准备挂点光效…","正在準備掛點光效…","Preparing local VFX…"));
                else if(room.TrialNativeOnly(item) is >0 and var native)NativeLimit(native);
                else if(item.Effect?.Portable is {} lights)CompactLight(lights.MaxColorEdge);
                Line(SocketText("保存套装可保留调节。","儲存套裝可保留調整。","Save the outfit to keep these settings."));
            }finally{ImGui.EndPopup();}
            return true;
        }finally{ImGui.PopID();}
    }
}
