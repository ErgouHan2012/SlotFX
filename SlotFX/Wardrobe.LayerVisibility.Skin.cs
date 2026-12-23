using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.STD;
using SlotFX.Game;

namespace SlotFX.Wardrobe;

internal sealed unsafe partial class LayerVisibility
{
    // The current SDK exposes Model.Materials but not the runtime MDL mesh
    // table. For the single fingerprinted image only, mirror the actual read
    // at 0x282822..0x28288F. It takes ushort(index), uses the pointer at
    // resource+0xE8 and computes index * (1+8) * 4 for a 36-byte MDL mesh.
    // Its ushort at +8 is the material index. The offline client test also
    // verifies these reads and the caller. Never scan or infer a new layout.
    [StructLayout(LayoutKind.Explicit,Size=672)]
    internal struct MeshSource
    {
        [FieldOffset(0xE8)] public MeshEntry* Table;
    }
    [StructLayout(LayoutKind.Explicit,Size=36)]
    internal struct MeshEntry
    {
        [FieldOffset(8)] public ushort MaterialIndex;
    }
    private static void InspectMeshLayout(){
        ClientCompatibility.Layout<MeshSource>(672,("Table",232,typeof(MeshEntry*)));
        ClientCompatibility.Layout<MeshEntry>(36,("MaterialIndex",8,typeof(ushort)));
        ClientCompatibility.Layout<Material>(88,("MaterialResourceHandle",16,typeof(MaterialResourceHandle*)));
        ClientCompatibility.Layout<MaterialResourceHandle>(264,("ShaderPackageResourceHandle",200,typeof(ShaderPackageResourceHandle*)),
            ("FileName",72,typeof(StdString)));
        ClientCompatibility.Layout<ShaderPackageResourceHandle>(192,("FileName",72,typeof(StdString)));
        ClientCompatibility.Layout<StdString>(32,("BufferPtr",0,typeof(byte*)),("Length",16,typeof(ulong)),("Capacity",24,typeof(ulong)));
        ClientCompatibility.Method<StdString>("AsSpan",typeof(Span<byte>));
    }

    internal enum MeshKind { Unknown,Skin,Equipment }
    // Only the mesh currently being submitted is read, with the same index,
    // model, resource and lifetime as the original function. The drawing
    // callback never stores resource, material, name or texture pointers.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static MeshKind Kind(nint parameters,nint resource,uint index){
        if(index>ushort.MaxValue||parameters==0||resource==0)return MeshKind.Unknown;
        var model=((ModelRenderer.OnRenderModelParams*)parameters)->Model;
        if(model==null||(nint)model->ModelResourceHandle!=resource||model->Materials==null||
            model->MaterialCount is <=0 or >256)return MeshKind.Unknown;
        var table=((MeshSource*)resource)->Table;
        if(table==null||!ContainsMesh(model->ModelResourceHandle->ModelData,index,model->MaterialCount))return MeshKind.Unknown;
        ushort slot=table[index].MaterialIndex;
        if(slot>=model->MaterialCount)return MeshKind.Unknown;
        var material=model->Materials[slot];
        if(material==null||material->MaterialResourceHandle==null)return MeshKind.Unknown;
        var handle=material->MaterialResourceHandle;
        var shader=handle->ShaderPackageResourceHandle;
        if(shader==null)return MeshKind.Unknown;
        return Classify(Name(&shader->FileName),Name(&handle->FileName));
    }
    // Mirror ModelDrawInit's header lookup. The SDK's ModelData starts
    // at the MDL string table, where +4 stores the byte count. Require
    // both the current mesh and the exact number of material pointers.
    internal static bool ContainsMesh(byte* data,uint index,int materials){
        if(data==null||materials is <1 or >256)return false;
        uint length=Unsafe.ReadUnaligned<uint>(data+4);
        if(length>(1<<20))return false;
        byte* header=data+8+length;
        ushort meshes=Unsafe.ReadUnaligned<ushort>(header+4);
        return meshes is >0 and <=512&&index<meshes&&Unsafe.ReadUnaligned<ushort>(header+10)==materials;
    }
    private static ReadOnlySpan<byte> Name(StdString* file){
        if(file->Length is 0 or >2048||file->Capacity<file->Length||file->Capacity is <15 or >65535||
            file->Capacity>15&&file->BufferPtr==null)return default;
        return file->AsSpan();
    }
    private static ReadOnlySpan<byte> FilePart(ReadOnlySpan<byte> path){
        int slash=path.LastIndexOfAny((byte)'/',(byte)'\\',(byte)'|');
        return path[(slash+1)..];
    }
    internal static MeshKind Classify(ReadOnlySpan<byte> shaderPath,ReadOnlySpan<byte> materialPath){
        var name=FilePart(shaderPath);
        var material=FilePart(materialPath);
        if(Ascii.EqualsIgnoreCase(name,"skin.shpk"u8)||
            material.Length>=13&&Ascii.EqualsIgnoreCase(material[..4],"mt_c"u8)&&(material[8]|32)=='b')
            return MeshKind.Skin;
        if(material.Length<6||!Ascii.EqualsIgnoreCase(material[^5..],".mtrl"u8))return MeshKind.Unknown;
        // Unknown or custom shaders are kept. A wearable without a skin mesh
        // cannot safely replace every mesh in the underlying body model.
        if(Ascii.EqualsIgnoreCase(name,"character.shpk"u8)||Ascii.EqualsIgnoreCase(name,"characterlegacy.shpk"u8)||
            Ascii.EqualsIgnoreCase(name,"characterglass.shpk"u8)||Ascii.EqualsIgnoreCase(name,"charactertransparency.shpk"u8)||
            Ascii.EqualsIgnoreCase(name,"characterstockings.shpk"u8)||Ascii.EqualsIgnoreCase(name,"characterscroll.shpk"u8))
            return MeshKind.Equipment;
        return MeshKind.Unknown;
    }
}
