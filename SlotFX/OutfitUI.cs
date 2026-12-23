using Dalamud.Bindings.ImGui;
using SlotFX.Core;
using SlotFX.Wardrobe;

namespace SlotFX;

public sealed partial class Plugin
{
    private void PartDetails(float em){
        float width=ImGui.GetContentRegionAvail().X;
        float h=Math.Max(6*em,ImGui.GetContentRegionAvail().Y*.53f);
        if(inspecting is {} item&&editPiece is {} choice){
            string type=item.Mod.Original is {} source?(item.Key.Slot==Slot.Facewear?T("面饰 ID ","Glasses ID "):"ID ")+source.ItemId:
                item.Key.Effect?"SlotFX":item.LightOnly?T("装备光效","Gear VFX"):T("装备","Gear");
            bool taken=room.Selection.Any(choice.Same);
            ImGui.TextUnformatted(Fit(GameCatalog.Name(item,english),width-em));
            Tip(item.Mod.Name+"\n"+item.Mod.Author+"\n"+Path.GetFileName(item.Mod.Folder));
            ImGui.TextDisabled($"{Slots[(int)item.Key.Slot]}  {item.Key.Number}   ·   {type}");
            Pane("###pieceOptions",new(0,Math.Max(2.4f*em,h-5.15f*em)),()=>ModChoices(item,choice,em),false);
            if(Accent((taken?T("重新应用","Reapply"):T("穿戴","Wear"))+"###wearNow",new(taken?width*.58f:-1,0))){
                StartWearing();room.Change(choice);
            }
            if(taken){
                Tip(T("更改选项会自动试穿。","Changes are applied as you pick them."));
                ImGui.SameLine();
                if(ImGui.Button(T("取下","Remove")+"###remove",new(-1,0)))room.Change(choice,true);
            }
        }else{
            Pane("###pickHint",new(0,h),()=>{
                Line(T("从左侧选择一件装备或特效。","Choose gear or a SlotFX piece on the left."));
                ImGui.Spacing();
                Line(T("再选同一部位的另一件，就能叠穿。","Wear another piece in the same slot to layer it."));
            },false);
        }
        Divider();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(T("已穿戴  ","Wearing  ")+room.Worn.Count);
        ImGui.SameLine(ImGui.GetCursorPosX()+width-7.6f*em);
        if(ImGui.Button(T("保存套装","Save outfit")+"###goSave",new(7.6f*em,0)))SwitchPanel(true);
        Pane("###worn",Vector2.Zero,()=>{
            int i=0;
            foreach(var loaded in room.Worn){
                var p=loaded.Piece;
                string name=Slots[(int)loaded.Key.Slot]+"  "+room.Index.Label(p,english);
                if(ImGui.SmallButton("×###takeOff"+i))room.Change(p,true);
                Tip(T("取下","Remove"));
                ImGui.SameLine();
                if(ImGui.Selectable(Fit(name,ImGui.GetContentRegionAvail().X-em)+"###worn"+i,editPiece?.Same(p)==true)
                    &&room.Index.Find(p) is {} source)FocusPart(source);
                Tip(name);i++;
            }
        },false);
    }
    private bool DrawOptionGroup(ModGroup group,OutfitPiece choice,float em){
        bool changed=false;
        if(!choice.Options.TryGetValue(group.Id,out var selected))return false;
        var names=group.Options.Where(o=>selected.Contains(o.Id)).Select(o=>o.Name);
        string joined=string.Join("、",names);
        if(joined.Length==0)joined=T("未选择","None");
        string text=group.Name+"  ·  "+joined;
        float available=Math.Max(1,ImGui.GetContentRegionAvail().X-2.3f*em);
        float labelWidth=Math.Clamp(available-ImGui.CalcTextSize(joined).X-2*em,available*.54f,available*.76f);
        string preview=Fit(group.Name,Math.Max(2.2f*em,labelWidth))+"  ·  "+joined;
        ImGui.SetNextItemWidth(-1);
        bool opened=ImGui.BeginCombo("###group"+group.Id,Fit(preview,available));
        if(!opened)Tip(text);
        if(opened){
            try{
                int k=0;
                foreach(var option in group.Options){
                    bool on=selected.Contains(option.Id);
                    string title=Fit(option.Name,Math.Max(8*em,ImGui.GetContentRegionAvail().X-3*em))+"###opt"+k++;
                    if(group.Multi){
                        if(ImGui.Checkbox(title,ref on)){
                            if(on)selected.Add(option.Id);else selected.Remove(option.Id);
                            changed=true;
                        }
                    }else if(ImGui.Selectable(title,on)){selected.Clear();selected.Add(option.Id);changed=true;}
                    Tip(option.Name);
                }
            }finally{ImGui.EndCombo();}
        }
        return changed;
    }
    private void ModChoices(ModPart item,OutfitPiece choice,float em){
        if(readingMenu is {IsCompleted:true} menuTask){
            if(menuTask.IsCompletedSuccessfully)pieceMenu=menuTask.Result;
            readingMenu=null;menuStop?.Dispose();menuStop=null;
        }
        if(pieceMenu is not {} menu)return;
        bool changed=false;
        bool colors=menu.Variants.Length>1||choice.Variant!=0;
        if(colors){
            string Title(int n){
                if(n==0)return T($"作者设定  ·  材质 {menu.Preferred}",$"Mod default  ·  Material {menu.Preferred}");
                var set=menu.Variants.FirstOrDefault(s=>s.Contains(n));
                return set is {Length:>1}?T($"材质 {n}（{set.Length} 个编号相同）",$"Material {n} ({set.Length} identical sets)"):
                    T($"材质 {n}",$"Material {n}");
            }
            var ids=menu.Choices(choice.Variant);
            changed=DropDown("###material",Title(choice.Variant),-1,ids.Select(n=>(n,Title(n))),ref choice.Variant);
            if(!changed)Tip(T("作者设定会跟随模组选项。","Mod default follows the selected mod options."));
        }
        void Group(ModGroup group)=>changed|=DrawOptionGroup(group,choice,em);
        foreach(var group in menu.Main)Group(group);
        if(!item.Key.Effect&&!item.LightOnly){
            if(item.Key.Slot.IsWeapon()){
                if(ImGui.Checkbox(T("空手时预览武器","Preview in an empty hand")+"###unarmedGrip",ref config.PreviewEmptyHands)){
                    saved=false;saveAt=clock.Elapsed.TotalSeconds+.35;
                }
                Tip(T("只适用于有手持挂点的静态武器。","For rigid weapons with a verified hand attachment."));
            }
            if(item.Mod.Original is not {Dyes:0})changed|=Dyes(choice,em);
            changed|=CompanionPicker(choice,em);
        }
        if(menu.Other.Length>0){
            if(ImGui.SmallButton((otherOptions?T("收起其他选项","Hide other options"):T("其他选项","Other options"))+"###expandOptions"))
                otherOptions=!otherOptions;
            if(otherOptions)foreach(var group in menu.Other)Group(group);
        }
        if(changed){
            RefreshMaterials(item,choice);
            if(room.Selection.FirstOrDefault(choice.Same) is {} old&&!old.Matches(choice)){
                // A different set of redirected layers can reuse the same
                // slot number with entirely different attachment targets.
                if(!old.SameOptions(choice))choice.Sockets=null;
                room.Change(choice);
            }
        }
        bool adjustable=TrialPlacement(choice);
        if(!adjustable&&(item.Key.Effect||item.LightOnly)&&!colors&&menu.Main.Length==0&&menu.Other.Length==0)ImGui.TextDisabled(T("默认款","Default"));
    }
    private void SaveTo(Outfit? replace){
        var name=(replace?.Name??setName).Trim();
        if(name.Length==0){Message(T("请输入套装名称","Name your outfit"));return;}
        if(room.Loading||room.Worn.Count==0){Message(T("请先穿戴部件","Wear a piece first"));return;}
        if(replace==null&&config.Outfits.Count>=Outfit.MaxSaved){Message(T("套装已满","Outfit list is full"));return;}
        if(replace==null&&config.Outfits.Any(o=>string.Equals(o.Name,name,StringComparison.OrdinalIgnoreCase))){
            Message(T("同名套装已存在，可选中后更新","Name in use. Select it to update."));return;
        }
        var outfit=new Outfit{Name=name,Pieces=room.Worn.Select(x=>x.Piece.Copy()).ToList(),Body=room.WornBody?.Copy()};
        if(!outfit.Sane){Message(T("名称过长或部件无效","Invalid name or selection"));return;}
        if(!StoreOutfit(replace,outfit))return;
        setName="";confirmSet=null;confirmAction="";
        try{
            portraits.SetDirectory(pi.GetPluginConfigDirectory());
            if(replace!=null)portraits.Drop(replace);
            portraits.Make(outfit,room.Worn.ToArray(),cancel.Token);
        }catch(Exception){ /* The outfit is saved even on systems without previews. */ }
        Message(T("已保存  ","Saved  ")+name);
    }
    private bool StoreOutfit(Outfit? old,Outfit? next){
        var sets=config.Outfits;
        int index=old==null?sets.Count:sets.IndexOf(old);
        if(index<0||old==null&&next==null)return false;
        if(old==null)sets.Add(next!);
        else if(next==null)sets.RemoveAt(index);
        else sets[index]=next;
        saved=false;Save();
        if(!saved){
            // The normal settings retry must never publish a preset operation
            // that we told the player had failed. Keep the original thumbnail.
            if(old==null)sets.RemoveAt(index);
            else if(next==null)sets.Insert(index,old);
            else sets[index]=old;
            Message(T("保存失败，请查看卫月日志","Save failed. Check the Dalamud log."));
            return false;
        }
        selectedSet=next==null?Math.Max(0,index-1):index;
        return true;
    }
    private void SavedOutfits(float em){
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X-5.5f*em);
        bool submit=ImGui.InputTextWithHint("###setName",T("新套装名称","New outfit name"),ref setName,96,ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if(Accent(T("保存","Save")+"###saveSet",new(-1,0))||submit)SaveTo(null);
        Divider();
        if(!config.Outfits.Any(AvailableSet)){
            Line(T("穿好后输入名称，点「保存」。","Wear your pieces, enter a name and click Save."));
            return;
        }
        Pane("###sets",Vector2.Zero,()=>{
            for(int i=0;i<config.Outfits.Count;i++){
                var set=config.Outfits[i];
                if(!AvailableSet(set))continue;
                if(ImGui.SmallButton(T("应用","Apply")+"###apply"+i)){selectedSet=i;ApplyOutfit(set);}
                ImGui.SameLine();
                if(ImGui.Selectable(Fit(set.Name,ImGui.GetContentRegionAvail().X-em)+"###select"+i,selectedSet==i)){
                    selectedSet=i;confirmSet=null;confirmAction="";
                }
                Tip(set.Name);
            }
        },false);
    }
    private bool AvailableSet(Outfit outfit)=>PlayerCatalog.Available(outfit,room.Index);
    private void ApplyOutfit(Outfit outfit){
        if(!AvailableSet(outfit))return;
        confirmAction="";confirmSet=null;toast="";
        StartWearing();
        room.Apply(outfit.Pieces,outfit.Body);
    }
    private void OutfitDetail(float em){
        if((uint)selectedSet>=config.Outfits.Count||!AvailableSet(config.Outfits[selectedSet])){
            ImGui.TextUnformatted(T("当前穿戴  ","Wearing  ")+room.Worn.Count);
            Divider();
            foreach(var item in room.Worn)Line(Slots[(int)item.Key.Slot]+"  "+room.Index.Label(item.Piece,english));
            return;
        }
        var set=config.Outfits[selectedSet];
        float w=ImGui.GetContentRegionAvail().X;
        ImGui.TextUnformatted(Fit(set.Name,w-em));Tip(set.Name);
        ImGui.Spacing();
        if(Accent(T("应用","Apply")+"###wearSet",new(w*.27f,0)))ApplyOutfit(set);
        ImGui.SameLine();
        if(ImGui.Button(T("替换为当前","Overwrite")+"###replaceSet",new(w*.39f,0))){confirmSet=set;confirmAction="replace";}
        ImGui.SameLine();
        if(ImGui.Button(T("删除","Delete")+"###deleteSet",new(-1,0))){confirmSet=set;confirmAction="delete";}
        if(ReferenceEquals(confirmSet,set)){
            bool remove=confirmAction=="delete";
            Line(remove?T("删除这套搭配？","Delete this outfit?"):T("用当前穿戴替换这套搭配？","Replace this outfit with what you're wearing?"));
            if(ImGui.Button(T("确认","Confirm")+"###confirm")){
                if(remove){
                    if(StoreOutfit(set,null))portraits.Drop(set);
                }else SaveTo(set);
                confirmSet=null;return;
            }
            ImGui.SameLine();
            if(ImGui.Button(T("取消","Cancel")+"###backToSet"))confirmSet=null;
        }
        Divider();
        Pane("###setParts",Vector2.Zero,()=>{
            if(portraits.Pending(set))ImGui.TextDisabled(T("正在生成预览…","Rendering preview…"));
            else if(set.Preview is {Length:32})DrawPreview(set,em);
            foreach(var piece in set.Pieces){
                var source=room.Index.Find(piece);
                string slot=source!=null?Slots[(int)source.Key.Slot]:room.Scanning?"…":
                    piece.Source.StartsWith(GameCatalog.Prefix,StringComparison.Ordinal)&&!room.HasCatalog?T("原版","Game"):T("缺失","Missing");
                Line(slot+"  "+room.Index.Label(piece,english));
                ImGui.Spacing();
            }
        },false);
    }
    private void DrawPreview(Outfit set,float em){
        try{
            portraits.SetDirectory(pi.GetPluginConfigDirectory());
            if(portraits.FileName(set) is not {} path)return;
            var image=textures.GetFromFile(path).GetWrapOrDefault();
            if(image==null)return;
            float available=ImGui.GetContentRegionAvail().X;
            float w=Math.Min(available,em*15);
            ImGui.SetCursorPosX(ImGui.GetCursorPosX()+(available-w)*.5f);
            ImGui.Image(new ImTextureID((ulong)image.Handle.Handle),new Vector2(w,w*Portraits.Height/Portraits.Width));
            Divider();
        }catch(Exception){ /* Missing or unsupported thumbnail: keep the list functional. */ }
    }
}
