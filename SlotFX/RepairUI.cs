using Dalamud.Bindings.ImGui;
using SlotFX.Wardrobe;

namespace SlotFX;

public sealed partial class Plugin
{
    private CancellationTokenSource? repairStop;
    private Task<RepairCandidate[]>? repairJob;
    private string repairTarget="",repairSearch="";
    private void CloseRepair(){
        repairStop?.Cancel();repairStop?.Dispose();repairStop=null;
        repairJob=null;
        repairTarget=repairSearch="";
    }
    private void ReadRepairChoices(LocalMod mod,string target){
        CloseRepair();
        repairTarget=target;
        repairStop=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        var ct=repairStop.Token;
        repairJob=Task.Run(()=>MaterialRepair.Candidates(mod,target,ct),ct);
        _=repairJob.ContinueWith(t=>_=t.Exception,CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    }
    private bool RepairPicker(ModPart part,OutfitPiece piece,EquipmentModel? model,float em){
        string[] missing=model?.MissingPaths??[];
        var title=missing.Length>0?T("补文件","Link files"):T("已补文件","Linked files");
        if(ImGui.SmallButton(title+"###repairFiles")){
            CloseRepair();
            ImGui.OpenPopup("###repairPicker");
        }
        Tip(T("从这个模组里手动选一份材质或贴图，只对这件装备生效。","Pick a material or texture inside this mod, just for this piece."));
        var bounds=Vector2.Min(new Vector2(32*em,20*em),ImGui.GetIO().DisplaySize-new Vector2(32));
        ImGui.SetNextWindowSize(Vector2.Max(bounds,new Vector2(290,190)),ImGuiCond.Always);
        if(!ImGui.BeginPopup("###repairPicker")){
            if(repairJob!=null)CloseRepair();
            return false;
        }
        bool changed=false;
        try{
            if(repairJob==null){
                ImGui.TextUnformatted(T("选择要补的文件","Choose a missing file"));
                ImGui.SameLine(ImGui.GetCursorPosX()+ImGui.GetContentRegionAvail().X-5*em);
                if(ImGui.SmallButton(T("完成","Done")+"###doneRepair"))ImGui.CloseCurrentPopup();
                Pane("###targets",Vector2.Zero,()=>{
                    for(int i=0;i<piece.Repairs.Count;i++){
                        var link=piece.Repairs[i];
                        var name=model?.UsedRepairs?.GetValueOrDefault(link.TargetId);
                        if(ImGui.SmallButton("×###undoRepair"+i)){
                            piece.Repairs.RemoveAt(i);changed=true;return;
                        }
                        Tip(T("撤销补文件","Remove this link"));
                        ImGui.SameLine();
                        var label=name==null?T("本次未用到的文件","Unused link"):Path.GetFileName(name);
                        if(name==null)ImGui.TextDisabled(label+"  "+(i+1));
                        else{
                            if(ImGui.SmallButton(Fit(label,ImGui.GetContentRegionAvail().X-2*em)+"###editRepair"+i)){
                                ReadRepairChoices(part.Mod,name);return;
                            }
                            Tip(name);
                        }
                    }
                    if(missing.Length==0)return;
                    if(piece.Repairs.Count>=MaterialRepair.Limit){
                        Line(T("已达上限，先移除一项。","Remove a link to add another."));return;
                    }
                    if(piece.Repairs.Count!=0)Divider();
                    for(int i=0;i<missing.Length;i++){
                        var target=missing[i];
                        var label=Path.GetFileName(target);
                        if(ImGui.SmallButton(Fit(label,ImGui.GetContentRegionAvail().X-2*em)+"###fix"+i)){
                            ReadRepairChoices(part.Mod,target);return;
                        }
                        Tip(target);
                    }
                },false);
                return changed;
            }
            if(ImGui.SmallButton(T("返回","Back")+"###repairBack")){CloseRepair();return false;}
            ImGui.SameLine();
            ImGui.TextUnformatted(Fit(Path.GetFileName(repairTarget),ImGui.GetContentRegionAvail().X-em));
            Tip(repairTarget);
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("###fileFilter",T("在本模组内搜索文件或选项","Search files or options in this mod"),ref repairSearch,140);
            if(repairJob is not {IsCompletedSuccessfully:true} task){
                Line(repairJob?.IsFaulted==true?T("读取失败，刷新模组后重试","Refresh your mods and try again."):
                    T("正在查找文件…","Looking for files…"));
                return false;
            }
            string q=repairSearch.Trim();
            Pane("###repairFilesList",Vector2.Zero,()=>{
                int shown=0;
                for(int i=0;i<task.Result.Length;i++){
                    var c=task.Result[i];
                    if(q.Length>0&&!c.Label.Contains(q,StringComparison.OrdinalIgnoreCase)&&!c.Detail.Contains(q,StringComparison.OrdinalIgnoreCase))continue;
                    var prior=piece.Repairs.FindIndex(x=>x.TargetId==c.Pick.TargetId);
                    if(ImGui.Selectable(Fit(c.Label,ImGui.GetContentRegionAvail().X-em)+"###pickRepair"+i,
                        prior>=0&&piece.Repairs[prior].Matches(c.Pick))){
                        if(prior>=0)piece.Repairs[prior]=c.Pick.Copy();
                        else if(piece.Repairs.Count<MaterialRepair.Limit)piece.Repairs.Add(c.Pick.Copy());
                        changed=true;ImGui.CloseCurrentPopup();return;
                    }
                    Tip(c.Detail);
                    if(++shown>=100){ImGui.TextDisabled(T("输入关键词继续查找","Type to narrow the list."));break;}
                }
                if(shown==0)Line(T("没找到同类型文件","No matching files of this type."));
            },false);
        }finally{ImGui.EndPopup();}
        return changed;
    }
}
