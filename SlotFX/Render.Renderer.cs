using SlotFX.Core;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace SlotFX.Render;

internal sealed unsafe class GpuModel:IDisposable
{
    private readonly Owned resources=new();
    internal readonly nint[] Vertices, Indices;
    internal GpuModel(ID3D11Device* device,Rig rig)
    {
        Vertices=new nint[rig.Geometry.Length];Indices=new nint[rig.Geometry.Length];
        try{
            for(int i=0;i<rig.Geometry.Length;i++){
                Vertices[i]=Build(device,rig.Geometry[i].Vertices,D3D11_BIND_VERTEX_BUFFER);
                Indices[i]=Build(device,rig.Geometry[i].Triangles,D3D11_BIND_INDEX_BUFFER);
            }
        }catch{Dispose();throw;}
    }
    private nint Build<T>(ID3D11Device* device,T[] array,D3D11_BIND_FLAG bind) where T:unmanaged
    {
        var d=new D3D11_BUFFER_DESC {ByteWidth=checked((uint)(array.Length*sizeof(T))),BindFlags=(uint)bind,Usage=D3D11_USAGE.D3D11_USAGE_IMMUTABLE};
        fixed(T* p=array){
            var data=new D3D11_SUBRESOURCE_DATA{pSysMem=p};ID3D11Buffer* buffer=null;
            return (nint)resources.Add(device->CreateBuffer(&d,&data,&buffer),buffer);
        }
    }
    public void Dispose()=>resources.Dispose();
}

// All writes target private textures. The immediate context executes one deferred list, restoring state.
internal sealed unsafe class Renderer:IDisposable
{
    private readonly Pipeline pipe;
    private readonly Dictionary<Rig,GpuModel> models=new(ReferenceEqualityComparer.Instance);
    private readonly Matrix4x4[] palette=new Matrix4x4[Rig.MaxJoints];
    private Targets? targets;
    private bool disposed;
    internal Renderer(nint device)=>pipe=new Pipeline((ID3D11Device*)device);
    internal int ResidentModels=>models.Count;
    internal void Prune(IReadOnlySet<Rig> visible){
        foreach(var key in models.Keys.Where(r=>!visible.Contains(r)).ToArray()){
            models.Remove(key,out var gpu);
            gpu!.Dispose();
        }
        if(visible.Count==0){
            targets?.Dispose();targets=null;
        }
    }
    internal nint OutputTexture => targets==null?0:(nint)targets.Result;
    internal static bool Reversed(in Matrix4x4 m)
    {
        var a=new Vector3(m.M13,m.M23,m.M33);var b=new Vector3(m.M14,m.M24,m.M34);
        return Vector3.Dot(a,b)<.5f*b.LengthSquared();
    }
    internal static Matrix4x4 BillboardBasis(in Matrix4x4 camera){
        var right=new Vector3(camera.M11,camera.M21,camera.M31);
        var up=new Vector3(camera.M12,camera.M22,camera.M32);
        var front=Vector3.Cross(right,up);
        if(front.LengthSquared()<1e-12f)return Matrix4x4.Identity;
        front=Vector3.Normalize(front);right=Vector3.Normalize(right);up=Vector3.Cross(front,right);
        return new(right.X,right.Y,right.Z,0,up.X,up.Y,up.Z,0,front.X,front.Y,front.Z,0,0,0,0,1);
    }
    internal static Vector4 CameraOrigin(in Matrix4x4 camera){
        if(!Matrix4x4.Invert(camera,out var inverse))return default;
        // The eye projects to (0,0,z,0). Orthographic projections have no
        // finite eye position, and fall back to parallel screen billboards.
        var p=Vector4.Transform(Vector4.UnitZ,inverse);
        return Math.Abs(p.W)>1e-7f?p/p.W:default;
    }
    internal static Matrix4x4 Facing(in Matrix4x4 screen,in Vector4 eye,in Matrix4x4 world){
        var basis=screen;
        if(eye.W!=0){
            var front=new Vector3(eye.X,eye.Y,eye.Z)-world.Translation;
            var right=Vector3.Cross(new Vector3(screen.M21,screen.M22,screen.M23),front);
            if(right.LengthSquared()>1e-10f){
                front=Vector3.Normalize(front);right=Vector3.Normalize(right);
                var up=Vector3.Cross(front,right);
                basis=new(right.X,right.Y,right.Z,0,up.X,up.Y,up.Z,0,front.X,front.Y,front.Z,0,0,0,0,1);
            }
        }
        var result=world*basis;
        result.Translation=world.Translation;
        return result;
    }
    internal nint Draw(IReadOnlyList<MeshFrame> frames,Matrix4x4 camera,uint width,uint height,
        nint depth,Func<Rig,int,nint>? texture=null)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(width<2||height<2||frames.Count==0||!FxMath.Safe(camera))return 0;
        bool blend=false,luminous=false;
        for(int i=0;i<frames.Count;i++){
            blend|=frames[i].Rig.HasBlending;
            luminous|=frames[i].Particles is {Count:>0};
        }
        if(targets==null || targets.Width!=width || targets.Height!=height || blend && targets.Sum==null || luminous && targets.Light==null){
            targets?.Dispose();targets=null;
            targets=new Targets(pipe.Device,width,height,blend,luminous);
        }
        var ctx=pipe.Deferred;
        var rt=targets.ColorTarget;
        bool reverse=Reversed(camera);
        D3D11_VIEWPORT vp=new(){Width=width,Height=height,MaxDepth=1};
        ctx->RSSetViewports(1,&vp);
        float* clear=stackalloc float[4]{0,0,0,0};
        ctx->ClearRenderTargetView(rt,clear);
        ctx->ClearDepthStencilView(targets.Depth,1,reverse?0f:1f,0);
        ctx->OMSetRenderTargets(1,&rt,targets.Depth);
        ctx->OMSetDepthStencilState(reverse?pipe.Reverse:pipe.Forward,0);
        ctx->OMSetBlendState(pipe.Blend,null,uint.MaxValue);
        ctx->IASetInputLayout(pipe.Layout);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(pipe.Vs,null,0);ctx->PSSetShader(pipe.Ps,null,0);
        var sm=pipe.Sampler;ctx->PSSetSamplers(0,1,&sm);
        var scene=pipe.Scene;var pose=pipe.Palette;
        ctx->VSSetConstantBuffers(0,1,&scene);ctx->VSSetConstantBuffers(1,1,&pose);
        ctx->PSSetConstantBuffers(0,1,&scene);
        var depthSrv=(ID3D11ShaderResourceView*)depth;
        ctx->PSSetShaderResources(1,1,&depthSrv);
        uint stride=(uint)sizeof(Vertex),offset=0;
        var constants=new DrawConstants{Camera=camera, Depth=new Vector4(depth==0?0:1,reverse?1:0,1f/width,1f/height)};
        float* white=stackalloc float[4]{1,1,1,1};
        ID3D11RenderTargetView** translucent=stackalloc ID3D11RenderTargetView*[3]{targets.SumTarget,targets.RevealTarget,targets.LightTarget};
        var basis=BillboardBasis(camera);var eye=CameraOrigin(camera);
        ID3D11ShaderResourceView** extra=stackalloc ID3D11ShaderResourceView*[3];
        for(int pass=0;pass<(blend?2:1);pass++){
            if(pass==1){
                ctx->ClearRenderTargetView(targets.SumTarget,clear);
                ctx->ClearRenderTargetView(targets.RevealTarget,white);
                if(luminous)ctx->ClearRenderTargetView(targets.LightTarget,clear);
                ctx->OMSetRenderTargets(luminous?3u:2u,translucent,targets.Depth);
                ctx->OMSetDepthStencilState(reverse?pipe.TestReverse:pipe.TestForward,0);
                ctx->OMSetBlendState(pipe.Accumulate,null,uint.MaxValue);
                ctx->PSSetShader(pipe.TransparentPs,null,0);
            }
            for(int i=0;i<frames.Count;i++){
                var f=frames[i];
                if(!f.Pose.Valid||!FxMath.Safe(f.World))continue;
                if(!models.TryGetValue(f.Rig,out var model)){
                    model=new GpuModel(pipe.Device,f.Rig);
                    models.Add(f.Rig,model);
                }
                if(f.Particles is {} particles){
                    if(pass!=1||texture==null)continue;
                    ctx->RSSetState(pipe.FillBoth);
                    for(int n=0;n<particles.Count;n++){
                        var d=particles[n];var m=d.Material;
                        var baseMap=(ID3D11ShaderResourceView*)texture(f.Rig,m.Base);
                        extra[0]=m.Second<0?null:(ID3D11ShaderResourceView*)texture(f.Rig,m.Second);
                        extra[1]=m.Third<0?null:(ID3D11ShaderResourceView*)texture(f.Rig,m.Third);
                        extra[2]=m.Distort<0?null:(ID3D11ShaderResourceView*)texture(f.Rig,m.Distort);
                        if(baseMap==null||m.Second>=0&&extra[0]==null||m.Third>=0&&extra[1]==null||m.Distort>=0&&extra[2]==null)continue;
                        constants.World=d.Billboard?Facing(basis,eye,d.World):d.World;
                        constants.Tint=d.Tint;
                        constants.Modes=new Vector4(0,1,0,d.Additive?4:3);
                        constants.Uv0=d.Uv0;constants.Uv1=d.Uv1;constants.Uv2=d.Uv2;constants.Uv3=d.Uv3;
                        constants.Fx=new(m.Modes,d.Distortion,0,0);
                        ctx->UpdateSubresource((ID3D11Resource*)scene,0,null,&constants,0,0);
                        ctx->PSSetShaderResources(0,1,&baseMap);
                        ctx->PSSetShaderResources(4,3,extra);
                        var vb=(ID3D11Buffer*)model.Vertices[d.Geometry];
                        ctx->IASetVertexBuffers(0,1,&vb,&stride,&offset);
                        ctx->IASetIndexBuffer((ID3D11Buffer*)model.Indices[d.Geometry],DXGI_FORMAT_R32_UINT,0);
                        ctx->DrawIndexed((uint)f.Rig.Geometry[d.Geometry].Triangles.Length,0,0);
                    }
                    continue;
                }
                int paletteId=-1;
                foreach(var part in f.Rig.Parts){
                    var g=f.Rig.Geometry[part.Geometry];var m=g.Surface;
                    if((pass==1)!=(m.Alpha==AlphaMode.Blend))continue;
                    var image=m.Image<0?0:texture?.Invoke(f.Rig,m.Image)??0;
                    if(m.Image>=0&&image==0)continue;
                    if(part.Skin>=0 && part.Skin!=paletteId){
                        f.Pose.Palettes[part.Skin].CopyTo(palette,0);
                        fixed(Matrix4x4* p=palette)ctx->UpdateSubresource((ID3D11Resource*)pose,0,null,p,0,0);
                        paletteId=part.Skin;
                    }
                    constants.World=part.Skin<0?f.Pose.Global[part.Node]*f.World:f.World;
                    constants.Tint=m.Tint;constants.LightCutoff=new Vector4(m.Light,m.Cutoff);
                    constants.Modes=new Vector4(part.Skin>=0?1:0,image==0?0:1,m.Unlit?0:1,(int)m.Alpha);
                    if(m.Scroll is {} scroll){
                        var emissive=(ID3D11ShaderResourceView*)(texture?.Invoke(f.Rig,scroll.Image)??0);
                        if(emissive==null)continue;
                        ctx->PSSetShaderResources(4,1,&emissive);
                        constants.Modes.Y=2;
                        constants.Uv0=scroll.Sample(f.Seconds);
                    }
                    ctx->UpdateSubresource((ID3D11Resource*)scene,0,null,&constants,0,0);
                    var pixels=(ID3D11ShaderResourceView*)image;
                    ctx->PSSetShaderResources(0,1,&pixels);
                    ctx->RSSetState(m.DoubleSided?pipe.FillBoth:pipe.FillFront);
                    var vb=(ID3D11Buffer*)model.Vertices[part.Geometry];
                    ctx->IASetVertexBuffers(0,1,&vb,&stride,&offset);
                    ctx->IASetIndexBuffer((ID3D11Buffer*)model.Indices[part.Geometry],DXGI_FORMAT_R32_UINT,0);
                    ctx->DrawIndexed((uint)g.Triangles.Length,0,0);
                }
            }
        }
        // Convert premultiplied material blending to the straight alpha sampled by the UI.
        var output=targets.Output;
        ctx->OMSetBlendState(null,null,uint.MaxValue);
        ctx->RSSetState(pipe.FillBoth);
        ctx->IASetInputLayout(null);
        ctx->VSSetShader(pipe.BlitVs,null,0);
        if(luminous){
            // Four bilinear samples reduce each 4x4 tile, retaining bright
            // subpixel fragments without sampling any game colour surface.
            var small=targets.GlowTarget;
            ctx->OMSetRenderTargets(1,&small,null);
            D3D11_VIEWPORT reduced=new(){Width=(width+3)/4,Height=(height+3)/4,MaxDepth=1};
            ctx->RSSetViewports(1,&reduced);
            var edge=pipe.Clamp;ctx->PSSetSamplers(1,1,&edge);
            var light=targets.Light;ctx->PSSetShaderResources(7,1,&light);
            ctx->PSSetShader(pipe.ReducePs,null,0);
            ctx->Draw(3,0);
            var tmp=targets.BlurTarget;
            var a=targets.Glow;var b=targets.Blur;
            ctx->OMSetRenderTargets(1,&tmp,null);
            ctx->PSSetShaderResources(8,1,&a);
            ctx->PSSetShader(pipe.BlurXPs,null,0);ctx->Draw(3,0);
            ID3D11ShaderResourceView* reset=null;
            ctx->PSSetShaderResources(8,1,&reset);
            ctx->OMSetRenderTargets(1,&small,null);
            ctx->PSSetShaderResources(8,1,&b);
            ctx->PSSetShader(pipe.BlurYPs,null,0);ctx->Draw(3,0);
            ctx->RSSetViewports(1,&vp);
        }
        ctx->OMSetRenderTargets(1,&output,null);
        if(luminous){var glow=targets.Glow;ctx->PSSetShaderResources(8,1,&glow);}
        ctx->PSSetShader(luminous?pipe.LightPs:blend?pipe.CompositePs:pipe.BlitPs,null,0);
        if(blend){
            ID3D11ShaderResourceView** layers=stackalloc ID3D11ShaderResourceView*[2]{targets.Sum,targets.Reveal};
            ctx->PSSetShaderResources(2,2,layers);
        }
        ID3D11ShaderResourceView* src=targets.Source;
        ctx->PSSetShaderResources(0,1,&src);
        ctx->Draw(3,0);
        ID3D11CommandList* list=null;
        Owned.Check(ctx->FinishCommandList(false,&list));
        try{pipe.Main->ExecuteCommandList(list,true);}finally{list->Release();}
        return (nint)targets.Image;
    }
    public void Dispose(){
        if(disposed)return;disposed=true;
        foreach(var gpu in models.Values)gpu.Dispose();
        models.Clear();targets?.Dispose();pipe.Dispose();
    }
}
