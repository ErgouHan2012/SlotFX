using System.Runtime.CompilerServices;
using SlotFX.Core;
using SlotFX.Game;
using Character=FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using VisibilityFlags=FFXIVClientStructs.FFXIV.Client.Game.Object.VisibilityFlags;

namespace SlotFX.Wardrobe;

// A static hand-held preview is optional. It does not animate a new weapon
// skeleton, borrow the other hand, move the character, or hide any real model.
// Attachment data is decoded once on the outfit worker, never during drawing.
internal sealed class UnarmedGrip
{
    internal const string WeaponTypes="chara/xls/weapontype/attach.wtd";
    private const string Root="chara/xls/attachoffset/c";
    private readonly Rig rig;
    private readonly Pose pose;
    private readonly int race;
    private readonly Slot hand;
    internal readonly Socket Anchor;
    internal readonly record struct Socket(string Type,string Bone,Matrix4x4 Local);
    private UnarmedGrip(Rig model,int body,Slot slot,Socket anchor){
        rig=model;race=body;hand=slot;Anchor=anchor;
        pose=new Pose(rig);pose.Evaluate(null,0);
    }
    internal static bool Asset(string path){
        if(path==WeaponTypes)return true;
        if(path.Length!=Root.Length+9||!path.StartsWith(Root,StringComparison.Ordinal)||
           !path.EndsWith("01.atch",StringComparison.Ordinal))return false;
        int a=path[Root.Length]-'0',b=path[Root.Length+1]-'0';
        return (uint)a<=9&&(uint)b<=9&&a*10+b is >=1 and <=18;
    }
    internal static UnarmedGrip? Prepare(PartKey key,int race,Rig rig,Func<string,byte[]?>? vanilla){
        if(vanilla==null||key.Effect||!key.Slot.IsWeapon()||!key.Slot.Valid(key.Model,key.Body)||
           race is <101 or >1801||race%100!=1||!Rigid(rig))return null;
        try{
            if(!TypeFor(vanilla(WeaponTypes),key.Model,out var type)||
               !Read(vanilla($"{Root}{race:D4}.atch"),type,key.Slot,out var socket))return null;
            var grip=new UnarmedGrip(rig,race,key.Slot,socket);
            return grip.pose.Valid?grip:null;
        }catch(Exception e)when(e is not OperationCanceledException and not OutOfMemoryException){
            // An optional or inaccessible attachment table must not disable
            // conventional rendering from a real weapon skeleton.
            return null;
        }
    }

    // Rigid MDLs are authored in the weapon's bind space (n_hara). Active
    // blade, page, bowstring and accessory weights need real animation data.
    // Ignore unused entries in the original MDL's bone table.
    internal static bool Rigid(Rig rig){
        if(rig.Clips.Length!=0||rig.Skins.Length!=1||rig.Geometry.Length==0||
           rig.Nodes.Length is <1 or >Rig.MaxJoints)return false;
        var skin=rig.Skins[0];
        if(skin.Joints.Length!=rig.Nodes.Length||skin.InverseBind.Length!=skin.Joints.Length)return false;
        Span<bool> rigid=stackalloc bool[rig.Nodes.Length];
        for(int i=0;i<rig.Nodes.Length;i++){
            var bone=rig.Nodes[i];
            if(bone.Parent!=-1||bone.Scale!=Vector3.One||bone.Translation!=Vector3.Zero||
               bone.Rotation!=Quaternion.Identity||bone.StaticMatrix!=null||
               skin.Joints[i]!=i||skin.InverseBind[i]!=Matrix4x4.Identity)return false;
            rigid[i]=bone.Name is "n_hara" or "n_root";
        }
        foreach(var mesh in rig.Geometry){
            if(mesh.Vertices.Length==0||!mesh.HasWeights)return false;
            foreach(ref readonly var v in mesh.Vertices.AsSpan()){
                float total=0;
                for(int i=0;i<8;i++){
                    float weight=i<4?v.Weights[i]:v.ExtraWeights[i-4];
                    if(weight==0)continue;
                    if(!float.IsFinite(weight)||weight<0)return false;
                    int joint=i<4?v.Joints.At(i):v.ExtraJoints.At(i-4);
                    if((uint)joint>=(uint)rigid.Length||!rigid[joint])return false;
                    total+=weight;
                }
                if(MathF.Abs(total-1)>.01f)return false;
            }
        }
        return true;
    }

    // WTD v1 stores increasing first-set IDs and their attachment types.
    // The table uses the last lower bound, not a job or weapon-name guess.
    internal static bool TypeFor(ReadOnlySpan<byte> data,ushort model,out uint type){
        type=0;
        if(data.Length is <12 or >65536||BinaryPrimitives.ReadUInt16LittleEndian(data)!=1)return false;
        int n=BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        if(n is <1 or >4096||data.Length<4+8*n)return false;
        uint previous=0;
        for(int i=0;i<n;i++){
            int offset=4+8*i;
            uint first=BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
            if(first<=previous||first>9999)return false;
            if(first<=model)type=BinaryPrimitives.ReadUInt32LittleEndian(data[(offset+4)..]);
            previous=first;
        }
        return type is >0 and <0x1000000;
    }
    internal static bool Read(ReadOnlySpan<byte> data,uint type,Slot slot,out Socket value){
        value=default;
        if(!slot.IsWeapon()||data.Length is <36 or >1048576||type is 0 or >=0x1000000)return false;
        int n=BinaryPrimitives.ReadUInt16LittleEndian(data);
        int states=BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        if(n is <1 or >256||states!=6)return false;
        int start=36+4*n,strings=start+32*n*states;
        if(strings>=data.Length)return false;
        int point=-1;
        for(int i=0;i<n;i++){
            if(BinaryPrimitives.ReadUInt32LittleEndian(data[(4+4*i)..])!=type)continue;
            if(point>=0)return false;
            point=i;
        }
        if(point<0)return false;
        Span<byte> tag=stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tag,type);
        string code=Encoding.ASCII.GetString(tag[1..]);
        bool off=slot==Slot.OffHand;
        bool accessory=(data[4+4*n+(point>>3)]&(1<<(point&7)))!=0;
        // ATCH state 0 is the normal grip. State 3 is the other hand.
        // Shields and the paired left blade have a left default. Spears
        // use the left hand natively even though the item is a main hand.
        string? bone=code switch{
            "sld" when accessory=>off?"n_buki_tate_l":"n_buki_tate_r",
            "2sp" when !accessory&&!off=>"n_buki_l",
            "bl2" when accessory&&off=>"n_buki_l",
            "swd" or "2ax" or "2st" or "stf" or "2sw" or "2kt" or "2rp" or "2gb" or "2gn" or
                "2km" or "clw" or "cls" or "chk" or "dgr" or "bld" when !accessory=>off?"n_buki_l":"n_buki_r",
            _=>null
        };
        if(bone==null)return false;
        int state=off==accessory?0:3;
        var entry=data.Slice(start+32*(point*states+state),32);
        int name=BinaryPrimitives.ReadInt32LittleEndian(entry);
        if(name<strings||name>data.Length-bone.Length-1||data[name+bone.Length]!=0||
           !Ascii.Equals(data.Slice(name,bone.Length),bone.AsSpan()))return false;
        static float F(ReadOnlySpan<byte> bytes,int at)=>BinaryPrimitives.ReadSingleLittleEndian(bytes[at..]);
        float scale=F(entry,4);
        var translation=new Vector3(F(entry,8),F(entry,12),F(entry,16));
        var rotation=new Vector3(F(entry,20),F(entry,24),F(entry,28));
        if(!float.IsFinite(scale+translation.LengthSquared()+rotation.LengthSquared())||
           scale is <.05f or >4f||translation.LengthSquared()>4||rotation.LengthSquared()>40)return false;
        // All supported grips use either no rotation or a single axis.
        // Refuse compound rotations until their order is independently known.
        if((rotation.X!=0?1:0)+(rotation.Y!=0?1:0)+(rotation.Z!=0?1:0)>1)return false;
        var local=Matrix4x4.CreateScale(scale)*Matrix4x4.CreateRotationX(rotation.X)*
            Matrix4x4.CreateRotationY(rotation.Y)*Matrix4x4.CreateRotationZ(rotation.Z)*
            Matrix4x4.CreateTranslation(translation);
        if(!FxMath.Safe(local))return false;
        value=new(code,bone,local);
        return true;
    }

    internal bool Frame(ActorId actor,BodyPose body,out MeshFrame frame,Vector3? skinColor=null,bool parentCleared=false){
        frame=default;
        if(!Scene.Compatibility.CanReadHandAppearance||actor.IsPose||actor.Index!=0||
           actor.GameId==0||actor.Address==0||actor.Draw==0||actor.Skeleton==0||
           race!=body.Race||!body.TryGrip(actor,Anchor.Bone,out var host)||!Empty(actor,hand,parentCleared))return false;
        var world=Anchor.Local*host;
        if(!FxMath.Safe(world))return false;
        frame=new(rig,pose,world,SkinColor:skinColor);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe bool Empty(ActorId actor,Slot hand,bool parentCleared){
        var owner=(Character*)actor.Address;
        var draw=owner->GameObject.DrawObject;
        if((nint)draw!=actor.Draw||!draw->IsVisible&&!parentCleared||(owner->GameObject.RenderFlags&VisibilityFlags.Model)!=0||
           (nint)((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human*)draw)->Skeleton!=actor.Skeleton)return false;
        var pair=owner->DrawData.WeaponData;
        if(pair.Length<2)return false;
        ref var current=ref pair[hand==Slot.MainHand?0:1];
        return current.DrawData.DrawObject==null&&current.ModelId.Id==0&&current.ModelId.Type==0&&current.ModelId.Variant==0;
    }
}

internal sealed partial class BodyPose
{
    // Only a real named joint on this freshly sampled primary body works.
    // Never borrow a similarly named attachment or the generic joint fallback.
    internal bool TryGrip(ActorId actor,string name,out Matrix4x4 world){
        world=default;
        return actor==owner&&sampleReady&&names.TryGetValue(name,out int index)&&TryBoneWorld(index,out world);
    }
}
