using Dalamud.Bindings.ImGui;
using SlotFX.Wardrobe;
using Stain=Lumina.Excel.Sheets.Stain;

namespace SlotFX;

public sealed partial class Plugin
{
    private (ushort Id,string Name,uint Color)[]? dyes;
    private (ushort Id,string Name,uint Color)[] ReadDyes(){
        try{
            return gameData.GetExcelSheet<Stain>()
                .Where(row=>row.RowId is >0 and <=255&&row.Shade!=0)
                .Select(row=>((ushort)row.RowId,row.Name.ToString(),row.Color))
                .Where(d=>!string.IsNullOrWhiteSpace(d.Item2)).OrderBy(d=>d.Item1).ToArray();
        }catch(Exception){return [];}
    }
    private bool Dyes(OutfitPiece piece,float em){
        bool changed=false;
        string label=T("染色","Dyes");
        if(piece.Stain1!=0||piece.Stain2!=0)label+=$"   {piece.Stain1} / {piece.Stain2}";
        if(!ImGui.TreeNode(label+"###itemDyes"))return false;
        try{
            dyes??=ReadDyes();
            if(dyes.Length==0){
                Line(T("游戏染色表未就绪","The dye sheet is not ready."));
                if(ImGui.SmallButton(T("重试","Retry")+"###dyeRetry"))dyes=null;
                return false;
            }
            bool Channel(int i,ref ushort selected){
                var all=dyes;
                var normal=T("原色","Original");
                string caption=normal;
                if(selected!=0){
                    caption="#"+selected;
                    foreach(var item in all)if(item.Id==selected){caption=item.Name;break;}
                }
                float width=ImGui.GetContentRegionAvail().X;
                bool picked=selected!=0;
                float size=ImGui.GetFrameHeight();
                float w=picked?Math.Max(3*em,width-size-ImGui.GetStyle().ItemSpacing.X):width;
                ImGui.SetNextItemWidth(w);
                bool open=ImGui.BeginCombo("###channel"+i,Fit(i+"  ·  "+caption,Math.Max(3*em,w-2.4f*em)));
                bool edited=false;
                if(open)try{
                    if(ImGui.Selectable(normal+"###original",selected==0)){selected=0;edited=true;}
                    foreach(var (id,name,color) in all){
                        var rgba=new Vector4(((color>>16)&255)/255f,((color>>8)&255)/255f,(color&255)/255f,1);
                        ImGui.ColorButton("###dyeColor"+id,rgba,ImGuiColorEditFlags.NoTooltip|ImGuiColorEditFlags.NoDragDrop,new(em,em));
                        ImGui.SameLine();
                        if(ImGui.Selectable(Fit(name,Math.Max(4*em,width-3*em))+"###dye"+id,selected==id)){selected=id;edited=true;}
                        if(selected==id)ImGui.SetItemDefaultFocus();
                    }
                }finally{ImGui.EndCombo();}
                if(picked){
                    ImGui.SameLine();
                    if(ImGui.Button("×###resetDye"+i,new(size,size))){selected=0;edited=true;}
                    Tip(T("恢复原色","Reset dye"));
                }
                return edited;
            }
            changed|=Channel(1,ref piece.Stain1);
            if(inspecting?.Mod.Original is not {Dyes:1})changed|=Channel(2,ref piece.Stain2);
            Tip(T("仅对有染色数据的材质生效。","Only dyeable materials respond."));
        }finally{ImGui.TreePop();}
        return changed;
    }
}
