using Dalamud.Bindings.ImGui;
using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX;

public sealed partial class Plugin
{
    private void EmoteStatus(PenEntry entry,PenMesh mesh){
        var key=new InstanceId(entry.Actor,entry.Slot,mesh.Work.Spec.Id);
        if(!entry.Self||!playback.Running.TryGetValue(key,out var live)||live.Emotes is not {} player||
            !ReferenceEquals(live.Choice.Project,mesh.Work))return;
        var signal=live.Sample.Emote;
        var title=mesh.Labels.EmoteClips?[player.Track]??T("片段 ","Clip ")+(player.Track+1);
        string at=english?"Frame":Traditional?"影格":"帧";
        string row=signal.Emote==0?"":T("  ·  表情 ","  ·  Emote ")+signal.Emote+
            (signal.Line==0?"":" / "+signal.Line);
        Line($"{title}  ·  {at} {(int)Math.Floor(player.Frame+1e-7)}{row}");
    }
    private bool EmotePicker(EmoteSet set,string[]? titles,ref int selected,ref uint replay){
        string Text(string zh,string tw,string en)=>english?en:Traditional?tw:zh;
        string Label(int value){
            if(value==0)return Text("自动跟随表情","自動跟隨表情","Follow emotes");
            string title=titles!=null&&titles.Length==set.Tracks.Length?titles[value-1]:
                value==1?Text("待机","待機","Idle"):Text("片段","片段","Clip")+" "+value;
            return $"{value}. {title}";
        }
        int old=selected;
        if((uint)selected>set.Tracks.Length)selected=0;
        float em=ImGui.GetFontSize(),gap=ImGui.GetStyle().ItemSpacing.X;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(Text("动作","動作","Motion"));
        ImGui.SameLine();
        float width=Math.Max(4*em,ImGui.GetContentRegionAvail().X-gap-5*em);
        ImGui.SetNextItemWidth(width);
        string label=Label(selected);
        if(ImGui.BeginCombo("###emoteMotion",Fit(label,width-ImGui.GetFrameHeight()-em),ImGuiComboFlags.HeightLarge)){
            try{
                for(int i=0;i<=set.Tracks.Length;i++){
                    string option=Label(i);
                    if(ImGui.Selectable(Fit(option,ImGui.GetContentRegionAvail().X)+"###emoteTrack"+i,i==selected))selected=i;
                    if(i==selected)ImGui.SetItemDefaultFocus();
                    Tip(option);
                }
            }finally{ImGui.EndCombo();}
        }else Tip(label+"\n"+Text("手动选择会暂停这件作品的自动跟随。","手動選擇會暫停這件作品的自動跟隨。",
                                     "Selecting a clip pauses automatic tracking for this copy."));
        ImGui.SameLine();
        bool clicked;
        ImGui.BeginDisabled(selected==0);
        try{clicked=ImGui.Button(Text("重播","重播","Replay")+"###emoteReplay",new(5*em,0));}
        finally{ImGui.EndDisabled();}
        if(clicked)replay++;
        if(selected!=0){
            string back=Text("已手选 · 恢复自动跟随","已手選 · 恢復自動跟隨","Manual · Resume auto");
            if(ImGui.Button(back+"###emoteAuto",new(-1,0)))selected=0;
            Tip(Text("手选片段播完后仍会暂停自动跟随。","手選片段播完後仍會暫停自動跟隨。",
                "Automatic tracking stays paused when a manual clip ends."));
        }
        if(selected==0&&!ActorEmotes.HasLines&&!ActorEmotes.HasController)
            Line(Text("当前结构库无法读取表情，可手动选段。","目前結構庫無法讀取表情，可手動選段。",
                "Emote detection is unavailable. Choose a clip manually."));
        return clicked||old!=selected;
    }
}
