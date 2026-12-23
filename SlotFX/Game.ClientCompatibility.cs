using System.Reflection;
using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using GameObject=FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using VisibilityFlags=FFXIVClientStructs.FFXIV.Client.Game.Object.VisibilityFlags;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Container.String;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;
using MathFx=FFXIVClientStructs.FFXIV.Common.Math;
using SceneObject=FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using Texture=FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace SlotFX.Game;

// Inspect only the SDK loaded by this host. Build labels are useful in diagnostics but
// are neither a safety guarantee nor part of the Penumbra/Mare data contract.
// Keep distinct JIT boundaries so losing an optional member cannot disable the reader.
internal sealed unsafe record ClientCompatibility(string Version,string? SceneError,string? HandError,
    string? CameraError,string? DepthError,string? AvfxError,string? StandError=null,string? HandAppearanceError=null,
    string? FacewearError=null)
{
    internal bool CanRead=>SceneError==null;
    internal bool CanReadStand=>CanRead&&StandError==null;
    internal bool CanReadFacewear=>CanRead&&FacewearError==null;
    internal bool CanReadHands=>CanRead&&HandError==null;
    internal bool CanReadHandAppearance=>CanReadHands&&HandAppearanceError==null;
    internal bool CanReadCamera=>CanRead&&CameraError==null;
    internal bool CanReadDepth=>CanReadCamera&&DepthError==null;
    internal bool CanPlayNative=>CanRead&&AvfxError==null;
    internal bool Complete=>CanReadHandAppearance&&CanReadStand&&CanReadFacewear&&CanReadDepth&&CanPlayNative;
    internal string Summary=>!CanRead?$"结构库 {Version} · 本机角色读取已暂停 · {SceneError}":
        $"结构库 {Version} · 本机装备和根骨布局通过"+
        (HandError==null?" · 主副手通过":" · 主副手已关闭 "+HandError)+
        (!CanReadHands?"":HandAppearanceError==null?" · 手持外观通过":" · 仅按主副手装备记录匹配 "+HandAppearanceError)+
        (StandError==null?" · 站姿通过":" · 站姿已关闭 "+StandError)+
        (FacewearError==null?" · 面部配饰通过":" · 面部配饰已关闭 "+FacewearError)+
        (CameraError==null?"":" · 模型绘制已暂停 "+CameraError)+
        (DepthError==null||CameraError!=null?"":" · 深度已关闭 "+DepthError)+
        (AvfxError==null?"":" · 内置光效已关闭 "+AvfxError);

    internal static ClientCompatibility Inspect(){
        string version="未知";
        try{version=HostLabel();}catch(Exception){ /* An optional version resource may be absent. */ }
        if(!OperatingSystem.IsWindows()||RuntimeInformation.ProcessArchitecture!=Architecture.X64)
            return new(version,"需要 Windows x64",null,null,null,null);
        return new(version,Check(SceneLayout),Check(HandLayout),Check(CameraLayout),Check(DepthLayout),
            Check(EffectLayout),Check(StandLayout),Check(HandAppearanceLayout),Check(FacewearLayout));
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string HostLabel(){
        var sdk=typeof(Human).Assembly;
        var assembly=sdk.GetName().Version?.ToString();
        var file=sdk.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
        if(string.IsNullOrWhiteSpace(file))return assembly??"未知";
        return assembly==null||file==assembly?file:$"{file}（程序集 {assembly}）";
    }
    private static string? Check(Action inspect){
        try{inspect();return null;}
        catch(InvalidDataException ex){return ex.Message;}
        catch(Exception ex){return $"无法核对 {inspect.Method.Name}（{ex.GetType().Name}）";}
    }

    private const BindingFlags Instance=BindingFlags.DeclaredOnly|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
    private static FieldInfo Field(Type type,string name,int offset){
        var field=type.GetField(name,Instance);
        if(field==null)throw new InvalidDataException($"{type.Name}.{name} 缺失");
        int actual=type.IsExplicitLayout?field.GetCustomAttribute<FieldOffsetAttribute>()?.Value??-1:
            type.IsLayoutSequential?Marshal.OffsetOf(type,name).ToInt32():-1;
        if(actual!=offset)throw new InvalidDataException($"{type.Name}.{name} 偏移 {actual}，预期 {offset}");
        return field;
    }
    internal static void Layout<T>(int size,params (string Name,int Offset,Type Type)[] members) where T:unmanaged{
        var type=typeof(T);
        if(RuntimeHelpers.IsReferenceOrContainsReferences<T>()||size>0&&Unsafe.SizeOf<T>()!=size)
            throw new InvalidDataException($"{type.Name} 大小或类型不匹配（{Unsafe.SizeOf<T>()}，预期 {size}）");
        foreach(var (name,offset,expected) in members){
            var field=Field(type,name,offset);
            if(!field.IsPublic||field.FieldType!=expected)
                throw new InvalidDataException($"{type.Name}.{name} 类型或可见性不匹配");
        }
    }
    internal static void Inline<T,E>(string name,int offset,int length) where T:unmanaged where E:unmanaged{
        var array=Field(typeof(T),name,offset).FieldType;
        if(!array.IsValueType||array.GetCustomAttribute<InlineArrayAttribute>()?.Length!=length||
            array.GetFields(Instance) is not [var first]||first.FieldType!=typeof(E))
            throw new InvalidDataException($"{typeof(T).Name}.{name} 数组不匹配");
    }
    internal static void Method<T>(string name,Type result,bool isStatic=false,params Type[] parameters){
        var flags=BindingFlags.Public|BindingFlags.DeclaredOnly|(isStatic?BindingFlags.Static:BindingFlags.Instance);
        if(!typeof(T).GetMethods(flags).Any(m=>m.Name==name&&!m.IsGenericMethod&&m.ReturnType==result&&
            m.GetParameters().Select(p=>p.ParameterType).SequenceEqual(parameters)))
            throw new InvalidDataException($"{typeof(T).Name}.{name} 接口不匹配");
    }
    internal static void Constant<T>(string name,object value) where T:Enum{
        var field=typeof(T).GetField(name,BindingFlags.Public|BindingFlags.Static);
        if(field is not {IsLiteral:true}||!value.Equals(field.GetRawConstantValue()))
            throw new InvalidDataException($"{typeof(T).Name}.{name} 枚举不匹配");
    }
    private static void SceneLayout(){
        Layout<GameObject>(416,("DrawObject",256,typeof(DrawObject*)),("RenderFlags",280,typeof(VisibilityFlags)));
        Constant<VisibilityFlags>("Model",2UL);
        Layout<DrawObject>(144,("VirtualTable",0,typeof(DrawObject.DrawObjectVirtualTable*)),("Flags",136,typeof(byte)));
        Layout<DrawObject.DrawObjectVirtualTable>(0,("GetObjectType",16,typeof(delegate* unmanaged<DrawObject*,ObjectType>)));
        Method<DrawObject>("get_IsVisible",typeof(bool));
        Method<DrawObject>("GetObjectType",typeof(ObjectType));
        Constant<ObjectType>("CharacterBase",3);
        Layout<CharacterBase>(2592,("VirtualTable",0,typeof(CharacterBase.CharacterBaseVirtualTable*)),("DrawObject",0,typeof(DrawObject)));
        Layout<CharacterBase.CharacterBaseVirtualTable>(0,("GetModelType",400,typeof(delegate* unmanaged<CharacterBase*,CharacterBase.ModelType>)));
        Method<CharacterBase>("GetModelType",typeof(CharacterBase.ModelType));
        Constant<CharacterBase.ModelType>("Human",(byte)1);
        Layout<Human>(3280,("CharacterBase",0,typeof(CharacterBase)),("Skeleton",160,typeof(Skeleton*)));
        Inline<Human,EquipmentModelId>("_equipmentModels",2624,10);
        Method<Human>("get_EquipmentModels",typeof(Span<EquipmentModelId>));
        Layout<EquipmentModelId>(8,("Id",0,typeof(ushort)),("Variant",2,typeof(byte)));
        Layout<Skeleton>(256,("Transform",32,typeof(Transform)),("PartialSkeletonCount",80,typeof(ushort)),
            ("PartialSkeletons",104,typeof(PartialSkeleton*)));
        Layout<Transform>(48,("Position",0,typeof(MathFx.Vector3)),("Rotation",16,typeof(MathFx.Quaternion)),("Scale",32,typeof(MathFx.Vector3)));
        Layout<PartialSkeleton>(560);
        Inline<PartialSkeleton,ulong>("_havokPoses",328,4);
        Method<PartialSkeleton>("get_HavokPoses",typeof(Span<ulong>));
        Method<PartialSkeleton>("GetHavokPose",typeof(hkaPose*),false,typeof(int));
        Layout<hkaPose>(80,("Skeleton",0,typeof(hkaSkeleton*)),("LocalPose",8,typeof(hkArray<hkQsTransformf>)),
            ("ModelPose",24,typeof(hkArray<hkQsTransformf>)),("ModelInSync",56,typeof(byte)),("LocalInSync",57,typeof(byte)));
        Layout<hkaSkeleton>(136,("Bones",40,typeof(hkArray<hkaBone>)));
        Layout<hkArray<hkaBone>>(16,("Data",0,typeof(hkaBone*)),("Length",8,typeof(int)));
        Layout<hkArray<hkQsTransformf>>(16,("Data",0,typeof(hkQsTransformf*)),("Length",8,typeof(int)));
        Layout<hkaBone>(16,("Name",0,typeof(hkStringPtr)));
        Layout<hkStringPtr>(8,("StringAndFlag",0,typeof(byte*)));
        Method<hkStringPtr>("get_String",typeof(string));
        Layout<hkQsTransformf>(48,("Translation",0,typeof(hkVector4f)),("Rotation",16,typeof(hkQuaternionf)),("Scale",32,typeof(hkVector4f)));
        Vector3Layout<MathFx.Vector3>();
        QuaternionLayout<MathFx.Quaternion>();
        Vector3Layout<hkVector4f>();
        QuaternionLayout<hkQuaternionf>();
        Method<MathFx.Vector3>("op_Implicit",typeof(Vector3),true,typeof(MathFx.Vector3));
        Method<MathFx.Quaternion>("op_Implicit",typeof(Quaternion),true,typeof(MathFx.Quaternion));
    }
    private static void Vector3Layout<T>() where T:unmanaged=>
        Layout<T>(16,("X",0,typeof(float)),("Y",4,typeof(float)),("Z",8,typeof(float)));
    private static void QuaternionLayout<T>() where T:unmanaged{
        Vector3Layout<T>();
        Layout<T>(16,("W",12,typeof(float)));
    }
    private static void FacewearLayout(){
        // SceneLayout already checks the EquipmentModelId fields used here.
        Inline<Human,EquipmentModelId>("_glassesModels",2704,2);
        Method<Human>("get_GlassesModels",typeof(Span<EquipmentModelId>));
    }
    private static void HandLayout(){
        Layout<Character>(9072,("GameObject",0,typeof(GameObject)),("DrawData",1784,typeof(DrawDataContainer)));
        Layout<DrawDataContainer>(616);
        Inline<DrawDataContainer,DrawObjectData>("_weaponData",16,3);
        Method<DrawDataContainer>("get_WeaponData",typeof(Span<DrawObjectData>));
        Layout<DrawObjectData>(112,("ModelId",0,typeof(WeaponModelId)));
        Layout<WeaponModelId>(8,("Id",0,typeof(ushort)),("Type",2,typeof(ushort)),("Variant",4,typeof(ushort)));
    }
    private static void HandAppearanceLayout(){
        Layout<DrawObjectData>(112,("DrawData",16,typeof(DrawData)));
        Layout<DrawData>(72,("DrawObject",8,typeof(DrawObject*)));
        Constant<CharacterBase.ModelType>("Weapon",(byte)4);
        Layout<Weapon>(2656,("CharacterBase",0,typeof(CharacterBase)),("ModelSetId",2592,typeof(ushort)),
            ("SecondaryId",2594,typeof(ushort)),("Variant",2596,typeof(ushort)));
    }
    private static void StandLayout(){
        Layout<Character>(9072,("GameObject",0,typeof(GameObject)),("Timeline",2608,typeof(TimelineContainer)));
        Layout<TimelineContainer>(848,("TimelineSequencer",16,typeof(ActionTimelineSequencer)));
        Layout<ActionTimelineSequencer>(496);
        Inline<ActionTimelineSequencer,ushort>("_timelineIds",224,14);
        Method<ActionTimelineSequencer>("get_TimelineIds",typeof(Span<ushort>));
        Layout<Human>(3280,("RaceSexId",2720,typeof(ushort)));
        Layout<hkaSkeleton>(136,("ParentIndices",24,typeof(hkArray<short>)));
        Layout<hkArray<short>>(16,("Data",0,typeof(short*)),("Length",8,typeof(int)));
    }
    internal static string? InspectClothing()=>Check(ClothingLayout);
    internal static string? InspectHeldModel()=>Check(HeldModelLayout);
    private static void HeldModelLayout(){
        Layout<Weapon>(2656,("Skeleton",160,typeof(Skeleton*)));
    }
    private static void ClothingLayout(){
        Layout<Human>(3280,("RaceSexId",2720,typeof(ushort)));
        Layout<hkaSkeleton>(136,("ParentIndices",24,typeof(hkArray<short>)),("ReferencePose",56,typeof(hkArray<hkQsTransformf>)));
        Layout<hkArray<short>>(16,("Data",0,typeof(short*)),("Length",8,typeof(int)));
    }
    private static void CameraLayout(){
        Layout<Control>(30448,("ViewProjectionMatrix",30384,typeof(MathFx.Matrix4x4)));
        Method<Control>("Instance",typeof(Control*),true);
        Layout<MathFx.Matrix4x4>(64,Enumerable.Range(0,16).Select(i=>($"M{1+i/4}{1+i%4}",4*i,typeof(float))).ToArray());
        Method<MathFx.Matrix4x4>("op_Implicit",typeof(Matrix4x4),true,typeof(MathFx.Matrix4x4));
    }
    private static void DepthLayout(){
        Layout<RenderTargetManager>(1856,("DepthStencil",112,typeof(Texture*)));
        Method<RenderTargetManager>("Instance",typeof(RenderTargetManager*),true);
        Layout<Texture>(200,("D3D11ShaderResourceView",112,typeof(void*)));
        if(!SceneDepthReader.Available)throw new InvalidOperationException("场景深度尺寸字段不可用");
    }
    private static void EffectLayout(){
        Layout<VfxObject>(912,("VirtualTable",0,typeof(VfxObject.VfxObjectVirtualTable*)),("Position",80,typeof(MathFx.Vector3)));
        Layout<VfxObject.VfxObjectVirtualTable>(0,("Dtor",0,typeof(delegate* unmanaged<VfxObject*,byte,SceneObject*>)));
        Method<VfxObject>("Dtor",typeof(SceneObject*),false,typeof(byte));
        Method<MathFx.Vector3>("op_Implicit",typeof(MathFx.Vector3),true,typeof(Vector3));
    }
}
