using Dalamud.Bindings.ImGui;
using SlotFX.Footprints;

namespace SlotFX;

public sealed partial class Plugin
{
    private bool footTab,libraryTab;
    private double retryIndex;
    private string footFilter="";
    private string? footQuery;
    private int[] footRows=[];
    private void SelectFoot(FootSource? source){
        string key=source?.Key??"";
        if(key==config.Footprint&&source==null)return;
        feet.Reset();
        if(source!=null)StartWearing();
        config.Footprint=key;
        saved=false;saveAt=clock.Elapsed.TotalSeconds+.35;
    }
    private string FootStatus(){
        if(room.Scanning)return T("正在读取模组…","Scanning mods…");
        if(config.Footprint.Length==0)return T("未穿戴脚印","No footprints selected");
        if(!config.Enabled)return T("已暂停，打开 SlotFX 后继续","Paused · enable SlotFX to resume");
        if(graphicsFailed)return T("绘制已暂停","Rendering paused");
        if(!FootDetector.Available)return T("当前客户端无法读取落脚点","Foot tracking unavailable on this client");
        return feet.State switch{
            FootState.Index=>T("等待读取模组","Waiting for the library"),
            FootState.Missing=>T("找不到已选脚印，请刷新模组","Selected footprints are missing. Refresh the library."),
            FootState.Reading=>T("正在核对左右脚资源…","Checking both feet…"),
            FootState.Invalid=>T("脚印资源不完整或校验失败","Incomplete or invalid footprint files"),
            FootState.Upload=>T("正在加载脚印贴图…","Preparing footprint textures…"),
            FootState.Mapping=>T("请在本人的 Penumbra 收藏集启用此脚印","Enable this mod in your Penumbra collection."),
            FootState.Backend when config.StandaloneWardrobe&&feet.NeedsPlayer=>T("这款光效暂不支持独立播放","These effects require Penumbra."),
            FootState.Backend=>T("等待光效播放或可用层数","Waiting for VFX or free layers"),
            FootState.Ready=>T("已穿戴，走动时留下脚印","Equipped · walk to leave footprints"),
            FootState.Fault=>T("脚印暂时无法播放，详情见卫月日志","Unable to play. See the Dalamud log."),
            _=>T("等待地面角色","Waiting for your character")
        };
    }
    private void DrawFootprints(float em){
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###footSearch",T("搜索脚印或作者","Search footprints or author"),ref footFilter,140);
        string query=footFilter.Trim();
        var active=room.Index.FindFootprint(config.Footprint);
        var all=room.Index.Footprints;
        if(footQuery!=query){
            footRows=query.Length==0?[]:Enumerable.Range(0,all.Length).Where(i=>
                all[i].Name.Contains(query,StringComparison.OrdinalIgnoreCase)||
                all[i].Mod.Author.Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
            footQuery=query;
        }
        bool filter=query.Length!=0;
        int count=filter?footRows.Length:all.Length;
        float h=ImGui.GetContentRegionAvail().Y;
        Pane("###footList",new(0,Math.Max(6*em,h-5.6f*em)),()=>{
            if(all.Length==0&&!room.Scanning)Line(T("在「模组来源」导入脚印 PMP，或在 Penumbra 安装后点「刷新模组」。",
                "Import a footprint PMP under Mod source, or install it in Penumbra and refresh."));
            if(count==0)return;
            // Let ImGui measure the actual row spacing and include keyboard
            // navigation targets. Retain the unfiltered item ID on every row.
            var clipper=new ImGuiListClipper();
            clipper.Begin(count);
            try{
                while(clipper.Step())for(int row=clipper.DisplayStart;row<clipper.DisplayEnd;row++){
                    int i=filter?footRows[row]:row;
                    var entry=all[i];
                    bool equipped=entry.Key==config.Footprint;
                    string name=entry.Name;
                    string label=(equipped?T("[已穿] ","[On] "):"")+name;
                    if(ImGui.Selectable(Fit(label,ImGui.GetContentRegionAvail().X-2*em)+"###foot"+i,equipped,
                        ImGuiSelectableFlags.None,new(0,ImGui.GetFrameHeight())))SelectFoot(equipped?null:entry);
                    if(ImGui.IsItemHovered())Tip(name+" · "+entry.Mod.Author+"\n"+entry.Id);
                }
            }finally{clipper.End();}
        });
        if(active!=null)ImGui.TextUnformatted(Fit(active.Name,ImGui.GetContentRegionAvail().X-em));
        Line(FootStatus());
        if(feet.Issue is {} problem)Tip(problem);
    }
}
