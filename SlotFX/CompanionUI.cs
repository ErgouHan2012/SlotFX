using Dalamud.Bindings.ImGui;
using SlotFX.Wardrobe;

namespace SlotFX;

public sealed partial class Plugin
{
    private Task<LinkSuggestion[]>? matching;
    private CancellationTokenSource? matchStop;
    private string materialQuery="";
    private string[]? lastNeeded;
    private void CloseCompanions(){
        matchStop?.Cancel();matchStop?.Dispose();matchStop=null;
        matching=null;materialQuery="";lastNeeded=null;
    }
    private void MatchCompanions(OutfitPiece piece,string[] missing,string[]? known,string[]? sockets){
        CloseCompanions();
        lastNeeded=missing;
        var index=room.Index;
        string id=piece.Source;
        bool keepOwn=piece.Materials.Any(m=>m.Source==id);
        matchStop=CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        var token=matchStop.Token;
        matching=Task.Run(()=>LinkSuggestion.Find(index,id,missing,token,known,keepOwn,sockets),token);
        _=matching.ContinueWith(t=>_=t.Exception,CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    }

    private bool CompanionPicker(OutfitPiece piece,float em){
        var worn=room.Worn.FirstOrDefault(w=>piece.Same(w.Piece));
        var missing=worn?.Model?.MissingPaths??Array.Empty<string>();
        string title=T("配套模组","Companion mods");
        if(piece.Materials.Count!=0)title+="  "+piece.Materials.Count;
        bool changed=false;
        if(ImGui.SmallButton(title+"###addMaterial")){
            MatchCompanions(piece,missing,worn?.Model?.MaterialInputs,worn?.Model?.SocketInputs);
            ImGui.OpenPopup("###materialSource");
        }
        Tip(T("为这件装备补充材质、贴图或前置骨骼。","Supply materials, textures or missing skeletons for this piece."));
        if((missing.Length>0||piece.Repairs.Count!=0)&&inspecting is {Mod.Original:null} part){
            ImGui.SameLine();
            changed|=RepairPicker(part,piece,worn?.Model,em);
        }else if(missing.Length>0){
            ImGui.SameLine();
            ImGui.TextDisabled(T("缺少文件","Missing files"));
            Tip(string.Join("\n",missing.Take(12)));
        }
        var bounds=Vector2.Min(new Vector2(29*em,20*em),ImGui.GetIO().DisplaySize-new Vector2(32));
        ImGui.SetNextWindowSize(Vector2.Max(bounds,new Vector2(280,200)),ImGuiCond.Always);
        if(!ImGui.BeginPopup("###materialSource")){
            if(matching!=null)CloseCompanions();
            return changed;
        }
        try{
            if(lastNeeded!=null&&lastNeeded!=missing&&!lastNeeded.AsSpan().SequenceEqual(missing)){
                string search=materialQuery;
                MatchCompanions(piece,missing,worn?.Model?.MaterialInputs,worn?.Model?.SocketInputs);
                materialQuery=search;
            }
            ImGui.TextUnformatted(T("配套模组","Companion mods")+"  "+piece.Materials.Count+" / "+MaterialLink.Limit);
            ImGui.SameLine(ImGui.GetCursorPosX()+ImGui.GetContentRegionAvail().X-5*em);
            if(ImGui.SmallButton(T("完成","Done")+"###doneMaterial"))ImGui.CloseCurrentPopup();
            if(matching is not {IsCompletedSuccessfully:true} job){
                Line(matching?.IsFaulted==true?T("读取失败，请刷新模组","Refresh your mod list."):T("正在匹配文件…","Looking for matching files…"));
                return changed;
            }
            var list=job.Result;
            if(piece.Materials.Count>0){
                float h=Math.Min(bounds.Y*.46f,Math.Max(7.8f*em,piece.Materials.Count*3.6f*em));
                Pane("###linkedMods",new(0,h),()=>{
                    for(int i=0;i<piece.Materials.Count;i++){
                        var pick=piece.Materials[i];
                        var offer=list.FirstOrDefault(l=>l.Mod.Id==pick.Source);
                        var mod=offer?.Mod;
                        if(ImGui.SmallButton("×###unlink"+i)){
                            piece.Materials.RemoveAt(i);changed=true;break;
                        }
                        Tip(T("取下配套模组","Unlink this mod"));
                        ImGui.SameLine();
                        if(mod==null){ImGui.TextDisabled(T("缺失，点击 × 移除","Missing. Use × to unlink."));continue;}
                        bool own=mod.Id==piece.Source;
                        string label=Fit(own?T("本模组的其他选项","Other options from this mod"):mod.Name,ImGui.GetContentRegionAvail().X-2*em);
                        bool open=false;
                        if(pick.Options.Count==0)ImGui.TextUnformatted(label);
                        else open=ImGui.TreeNode(label+"###link"+i);
                        Tip(mod.Name);
                        if(!own&&offer!.HasTextures){
                            changed|=ImGui.Checkbox(T("优先用此包的材质和贴图","Use this mod’s materials first")+"###prefer"+i,ref pick.Prefer);
                            Tip(T("只替换这件装备引用的文件，后添加的优先。","Only replaces files used by this piece. Last added wins."));
                        }
                        if(!open)continue;
                        try{
                            foreach(var g in mod.Groups)if(pick.Options.TryGetValue(g.Id,out var selected))
                                changed|=LinkOptions(g,selected,em);
                        }finally{ImGui.TreePop();}
                    }
                });
            }
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("###companionSearch",T("搜索配套模组或作者","Search mod or creator"),ref materialQuery,140);
            string q=materialQuery.Trim();
            if(piece.Materials.Count>=MaterialLink.Limit){
                Line(T("已达上限，请先取下一项。","Unlink a mod to add another."));
                return changed;
            }
            Pane("###matchList",Vector2.Zero,()=>{
                int displayed=0;
                for(int i=0;i<list.Length;i++){
                    var next=list[i];var mod=next.Mod;
                    if(q.Length!=0&&!mod.Name.Contains(q,StringComparison.OrdinalIgnoreCase)&&!mod.Author.Contains(q,StringComparison.OrdinalIgnoreCase))continue;
                    if(piece.Materials.Any(m=>m.Source==mod.Id))continue;
                    var label=mod.Id==piece.Source?T($"用本模组的其他选项补 {next.Count} 个文件",$"Use other options in this mod for {next.Count} missing files"):
                        next.Count>0?T($"[补 {next.Count}] ",$"[{next.Count} missing] ")+mod.Name:
                        next.ExactBone?T("[匹配骨骼] ","[Matching skeleton] ")+mod.Name:
                        next.Skeleton&&!next.HasTextures?T("[骨骼] ","[Skeleton] ")+mod.Name:
                        next.Overlap>0?T($"[同路径 {next.Overlap}] ",$"[{next.Overlap} shared] ")+mod.Name:mod.Name;
                    if(ImGui.Selectable(Fit(label,ImGui.GetContentRegionAvail().X-em)+"###addLink"+i,false)){
                        var want=next.Count>0?missing:worn?.Model?.MaterialInputs??[];
                        piece.Materials.Add(next.Select(want,worn?.Model?.SocketInputs));materialQuery="";changed=true;break;
                    }
                    Tip(mod.Name+" · "+mod.Author);
                    if(++displayed>=80){ImGui.TextDisabled(T("输入名称可缩小范围","Type a name to narrow the list."));break;}
                }
                if(displayed==0&&!changed)Line(T("未找到可用模组","No matching mods."));
            },false);
        }finally{ImGui.EndPopup();}
        return changed;
    }
    private bool LinkOptions(ModGroup group,List<string> selected,float em){
        bool changed=false;
        string value=string.Join(" · ",group.Options.Where(o=>selected.Contains(o.Id)).Select(o=>o.Name));
        if(value.Length==0)value=T("无","None");
        var label=group.Name+" · "+value;
        ImGui.SetNextItemWidth(-1);
        float width=Math.Max(em*4,ImGui.GetContentRegionAvail().X-2.5f*em);
        var shortLabel=Fit(group.Name,Math.Clamp(width-ImGui.CalcTextSize(value).X-1.6f*em,width*.5f,width*.75f))+" · "+value;
        if(!ImGui.BeginCombo("###linkOptions"+group.Id,Fit(shortLabel,width))){
            Tip(label);return false;
        }
        try{
            foreach(var option in group.Options){
                bool on=selected.Contains(option.Id);
                var name=Fit(option.Name,ImGui.GetContentRegionAvail().X-2.7f*em)+"###choice"+option.Id;
                if(group.Multi){
                    if(ImGui.Checkbox(name,ref on)){
                        if(on)selected.Add(option.Id);else selected.Remove(option.Id);
                        changed=true;
                    }
                }else if(ImGui.Selectable(name,on)){selected.Clear();selected.Add(option.Id);changed=true;}
                Tip(option.Name);
            }
        }finally{ImGui.EndCombo();}
        return changed;
    }
}
