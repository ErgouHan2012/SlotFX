using System.Globalization;
using Dalamud.Bindings.ImGui;
using SlotFX.Core;
using SlotFX.Game;

namespace SlotFX;

public sealed partial class Plugin
{
    private bool photoPage;
    private void PhotoButton(){
        if(ImGui.Button(T("拍照 · 定格与景深","Photo · Freeze & depth")+"###photo",new Vector2(-1,0)))photoPage=true;
    }
    private void OpenPhoto(){
        photoPage=true;
        settingsWindow.IsOpen=true;
    }
    private bool PhotoCommand(string argument){
        if(argument.Length==0)return false;
        var arg=argument.Split(' ',2,StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        if(arg.Length==0)return false;
        var op=arg[0].ToLowerInvariant();
        if(op is "photo" or "gpose" or "拍照" or "合影"){OpenPhoto();return true;}
        if(op is not ("freeze" or "pause" or "定格" or "play" or "resume" or "继续" or "frame" or "帧" or "time" or "时刻"))
            return false;
        if(mode!=PlaybackScene.GPose||!photo.Active||!config.Enabled){OpenPhoto();return true;}
        switch(op){
            case "play":case "resume":case "继续":photo.Hold(false);break;
            case "pause":photo.Hold(true);break;
            case "freeze":case "定格":photo.Hold(!photo.Held);break;
            case "frame":case "帧":
                if(arg.Length!=2||!int.TryParse(arg[1],NumberStyles.None,CultureInfo.InvariantCulture,out int f)||
                   photo.Selected is not {} clip||f>clip.Last){OpenPhoto();return true;}
                photo.Seek(f);break;
            default:
                if(arg.Length!=2||!double.TryParse(arg[1],NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out double s)||
                   !photo.SeekSeconds(s)){OpenPhoto();return true;}
                break;
        }
        // The next normal animation sample consumes the new time. Tearing
        // down the colour queue on every slider event would drop whole frames.
        return true;
    }
    private void PhotoPage(float em){
        float right=ImGui.GetCursorPosX()+ImGui.GetContentRegionAvail().X-5.4f*em;
        if(ImGui.Button(T("返回","Back")+"###photoBack"))photoPage=false;
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(T("拍照模式","GPose"));
        ImGui.SameLine(right);LanguageButton();
        Divider();
        if(!config.Enabled)Line(T("请先启用 SlotFX。","Enable SlotFX first."));
        else if(mode!=PlaybackScene.GPose)Line(T("进入集体动作模式后可定格本人的特效。","Enter GPose to freeze your effects."));
        else if(!photo.Active)Line(T("等待合影角色。","Waiting for your GPose character."));
        else{
            bool hold=photo.Held;
            if(ImGui.Checkbox(T("定格本人特效","Freeze my effects")+"###holdSfx",ref hold))photo.Hold(hold);
            if(photo.Selected is {} track)PhotoControls(track);
            else Line(T("等待可调节的 SlotFX 作品。","Waiting for a SlotFX animation."));
            if(photo.Native)Line(T("游戏或外部播放器接管的原生光效仍按原时间播放。","Native effects keep their own playback clock."));
        }
        Divider();
        if(ImGui.Checkbox(T("隐藏界面时在滤镜前合成","Before filters when HUD is hidden")+"###photoBlend",ref config.PhotoComposite)){
            DropOldScene();Changed();
        }
        if(ImGui.Checkbox(T("外部景深使用模型深度","Use model depth for external DOF")+"###photoDepth",ref config.FilterDepthV2)){
            DropOldScene();
            if(!config.FilterDepthV2)filterDepth.Stop();
            Changed();
        }
        if(config.FilterDepthV2){
            if(drawRoute==LayerRoute.Overlay||drawRoute==LayerRoute.Addon)
                Line(T("当前为兼容显示，外部景深暂不可用。","External DOF is unavailable on the fallback path."));
            else Line(filterDepth.Describe(english));
            if(hiddenMode&&!config.PhotoComposite)Line(T("隐藏界面取图需要打开合成。","Enable compositing for hidden HUD shots."));
            if(!config.UseDepth)Line(T("「按场景遮挡模型」已关闭，近景遮挡可能不正确。","Scene depth is off. Foreground occlusion may be incorrect."));
        }else Line(T("外部景深切断模型时，开启上方的模型深度选项。","Enable model depth if an external DOF effect blurs parts of your model."));
        if(layerTrace.HasHidden)Line(layerTrace.HiddenSummary(english));
        if(ImGui.Button((clock.Elapsed.TotalSeconds<copiedUntil?T("已复制","Copied"):T("复制诊断","Copy diagnostics"))+"###photoCopy")){
            ImGui.SetClipboardText(Diagnostics());copiedUntil=clock.Elapsed.TotalSeconds+2;
        }
    }
    private void PhotoControls(PhotoTimeline.Track track){
        string Label(PhotoTimeline.Track row){
            string name=row.Name;
            // Packed works often have only a wire ID in their Blueprint.
            // Prefer the local display label already decoded by the inventory.
            if(row.Key is Instance instance){
                var project=instance.Choice.Project;
                foreach(var e in pen.Entries)
                    if(e.Self&&e.Mesh is {} mesh&&ReferenceEquals(mesh.Work,project)){
                        name=mesh.Labels.Name;break;
                    }
                foreach(var piece in room.Worn)
                    if(piece.Effect is {} effect&&ReferenceEquals(effect.Project,project)){
                        name=piece.Piece.Title;break;
                    }
                if(name.StartsWith("pen.",StringComparison.Ordinal)||string.IsNullOrWhiteSpace(name))
                    name="SlotFX";
                int index=room.RackIndexOf(instance);
                if(index>=0)name=$"#{index+1} · {room.Rack[index].Piece.Title}";
                var b=instance.Choice.Binding;
                if((uint)b.Slot<Slots.Length)name=$"{Slots[(int)b.Slot]} {b.Model}  ·  {name}";
            }
            if(row.Length==0&&Enum.TryParse<Slot>(row.Name,out var slotId)&&(uint)slotId<Slots.Length)
                name=T("装备光效 · ","Gear VFX · ")+Slots[(int)slotId];
            if(name.Length>88)name=name[..(char.IsHighSurrogate(name[87])?87:88)]+"…";
            return name.Replace('#','＃').Replace('\r',' ').Replace('\n',' ');
        }
        if(photo.Items.Count>1){
            ImGui.SetNextItemWidth(-1);
            if(ImGui.BeginCombo("##photoWork",Label(track))){
                try{
                    int i=0;
                    foreach(var row in photo.Items){
                        if(ImGui.Selectable(Label(row)+"###photoItem"+i,ReferenceEquals(row,track))){
                            photo.Select(row);track=row;
                        }
                        i++;
                    }
                }finally{ImGui.EndCombo();}
            }
        }else Line(Label(track));
        string seconds=track.Seconds.ToString("0.000",CultureInfo.InvariantCulture);
        string range=track.Length>0?" / "+((double)track.Length/track.Rate).ToString("0.00",CultureInfo.InvariantCulture):"";
        Line(T($"{seconds}{range} 秒    第 {track.Frame} 帧 · {track.Rate} 帧/秒",
               $"{seconds}{range} s    Frame {track.Frame} · {track.Rate} fps"));
        int frame=track.Frame;
        ImGui.SetNextItemWidth(-1);
        if(ImGui.SliderInt("##photoFrame",ref frame,0,track.Last))photo.Seek(frame);
        float w=(ImGui.GetContentRegionAvail().X-2*ImGui.GetStyle().ItemSpacing.X)/3;
        if(ImGui.Button(T("上一帧","-1 frame")+"###prevFrame",new(w,0)))photo.Step(-1);
        ImGui.SameLine();
        if(ImGui.Button(T("回开头","Start")+"###firstFrame",new(w,0)))photo.Seek(0);
        ImGui.SameLine();
        if(ImGui.Button(T("下一帧","+1 frame")+"###nextFrame",new(w,0)))photo.Step(1);
        if(photo.Held){
            if(ImGui.Button(T("从此处继续","Resume here")+"###resumeSfx",new(-1,0)))photo.Hold(false);
        }else Line(T("拖动即定格。按住 Ctrl 点击滑条可输入帧号。","Drag to freeze. Ctrl-click to enter a frame."));
        if(photo.Items.Count>1)Line(T("定格作用于本人全部作品，选帧只调整选中的一件。","Freeze holds all your effects. Scrubbing changes the selected one."));
    }
}
