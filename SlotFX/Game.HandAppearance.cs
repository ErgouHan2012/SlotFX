using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Character=FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using DrawObjectData=FFXIVClientStructs.FFXIV.Client.Game.Character.DrawObjectData;
using SlotFX.Core;

namespace SlotFX.Game;

// Keep only value snapshots. A redraw may replace either hand without replacing
// the actor or its human draw object. Never cache a child pointer across frames.
internal enum HandSource { None, Drawn, NoObject, RecordOnly, Pending, Invalid }
internal readonly record struct HandAppearance(Gear Record, Gear Display, HandSource Source)
{
    internal Gear Effective=>Source switch {
        HandSource.Drawn=>Display,
        HandSource.NoObject or HandSource.RecordOnly=>Record,
        _=>default
    };
    internal bool Relevant=>Record.Id!=0||Display.Id!=0||Source is HandSource.Invalid or HandSource.Pending;
    private static string Label(Gear g)=>g.Id==0?"空":g.ToString();
    internal string Describe(string hand){
        var detail=Source switch {
            HandSource.Drawn=>$"按绘制外观 {Label(Display)} 匹配",
            HandSource.NoObject=>"暂无绘制对象，按装备记录匹配",
            HandSource.RecordOnly=>"外观结构不兼容，按装备记录匹配",
            HandSource.Pending=>"绘制对象尚未就绪，暂停匹配",
            HandSource.Invalid=>"绘制外观编号超出支持范围，暂停匹配",
            _=>"未读取"
        };
        return $"{hand} · {detail} · 装备记录 {Label(Record)}";
    }
}
internal readonly record struct HandReadings(HandAppearance Main,HandAppearance Off);

internal unsafe static partial class Scene
{
    private static Gear HandGear(ushort id,ushort part,ushort variant)
        =>variant<=byte.MaxValue&&Slot.MainHand.Valid(id,part)?new Gear(id,(byte)variant,part):default;

    // Only slots 0 and 1 belong to the player's hands. Entry 2 may be a
    // job-specific system model and must never be used for an empty hand.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static HandReadings ReadHands(nint address,Span<Gear> gear){
        var pair=((Character*)address)->DrawData.WeaponData;
        if(pair.Length<2)return default;
        var main=ReadHand(ref pair[0]);var off=ReadHand(ref pair[1]);
        gear[(int)Slot.MainHand]=main.Effective;
        gear[(int)Slot.OffHand]=off.Effective;
        return new(main,off);
    }

    private static HandAppearance ReadHand(ref DrawObjectData slot){
        var id=slot.ModelId;
        var record=HandGear(id.Id,id.Type,id.Variant);
        return Compatibility.CanReadHandAppearance?DrawnHand(ref slot,record)
            :new(record,default,HandSource.RecordOnly);
    }

    // This is the actor-specific per-hand draw object used by the local
    // appearance stack. ModelId can still be the original inventory model.
    // Keep the SDK-dependent fields in their own optional JIT boundary.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static HandAppearance DrawnHand(ref DrawObjectData slot,Gear record){
        var draw=slot.DrawData.DrawObject;
        if(draw==null)return new(record,default,HandSource.NoObject);
        if(draw->VirtualTable==null||draw->VirtualTable->GetObjectType==null||
            draw->GetObjectType()!=ObjectType.CharacterBase)
            return new(record,default,HandSource.Pending);
        var model=(CharacterBase*)draw;
        if(model->VirtualTable->GetModelType==null||model->GetModelType()!=CharacterBase.ModelType.Weapon)
            return new(record,default,HandSource.Pending);
        // Sheathing or hiding a weapon does not change its equipped appearance.
        // An explicit empty model, on the other hand, must not trigger the base item.
        var weapon=(Weapon*)model;
        var gear=HandGear(weapon->ModelSetId,weapon->SecondaryId,weapon->Variant);
        return new(record,gear,gear.Id!=0||weapon->ModelSetId==0?HandSource.Drawn:HandSource.Invalid);
    }
}
