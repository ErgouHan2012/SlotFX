using SlotFX.Core;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace SlotFX.Render;

internal sealed unsafe class GpuModel:IDisposable
{
    private readonly Owned resources=new();
    internal readonly nint[] Vertices, Indices, Tables, Weaves;
    internal GpuModel(ID3D11Device* device,Rig rig)
    {
        Vertices=new nint[rig.Geometry.Length];Indices=new nint[rig.Geometry.Length];
        Tables=new nint[rig.Geometry.Length];Weaves=new nint[rig.Geometry.Length];
        try{
            Dictionary<GearSurface,nint>? tables=null;
            Dictionary<GearSurface,nint>? weaves=null;
            for(int i=0;i<rig.Geometry.Length;i++){
                Vertices[i]=Build(device,rig.Geometry[i].Vertices,D3D11_BIND_VERTEX_BUFFER);
                Indices[i]=Build(device,rig.Geometry[i].Triangles,D3D11_BIND_INDEX_BUFFER);
                if(rig.Geometry[i].Surface.Gear is {} gear){
                    if(gear.Table.Length!=GearSurface.Rows*GearSurface.RowSize)throw new InvalidDataException("装备色表长度异常");
                    tables??=new(ReferenceEqualityComparer.Instance);
                    if(!tables.TryGetValue(gear,out var buffer))
                        tables.Add(gear,buffer=Build(device,gear.Table,D3D11_BIND_CONSTANT_BUFFER));
                    Tables[i]=buffer;
                    if(gear.Weave is {Length:GearSurface.Rows*2} detail){
                        weaves??=new(ReferenceEqualityComparer.Instance);
                        if(!weaves.TryGetValue(gear,out var extra))
                            weaves.Add(gear,extra=Build(device,detail,D3D11_BIND_CONSTANT_BUFFER));
                        Weaves[i]=extra;
                    }
                }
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

// All geometry and postprocessing target private textures. Only the final
// composite is submitted to the scene, before native UI draw commands.
internal sealed unsafe class Renderer:IDisposable
{
    private readonly Pipeline pipe;
    private readonly FabricViews fabric=new();
    internal bool FabricReady=>fabric.Available;
    internal bool HasReflection {get;private set;}
    internal bool PrepareFabric(FabricAtlas? atlas){
        if(!disposed)fabric.Prepare(pipe.Device,atlas);
        return fabric.Available;
    }
    private readonly Dictionary<Rig,GpuModel> models=new(ReferenceEqualityComparer.Instance);
    private readonly Matrix4x4[] palette=new Matrix4x4[Rig.MaxJoints];
    private Targets? targets;
    private SurfaceDepth? surface;
    internal string? SurfaceError {get;private set;}
    private ScenePresenter? presenter;
    private bool disposed;
    internal Renderer(nint device)=>pipe=new Pipeline((ID3D11Device*)device);
    internal Vector3? SceneLight {get;set;}
    internal int ResidentModels=>models.Count;
    internal void Prune(IReadOnlySet<Rig> visible){
        foreach(var key in models.Keys.Where(r=>!visible.Contains(r)).ToArray()){
            models.Remove(key,out var gpu);
            gpu!.Dispose();
        }
        if(visible.Count==0){
            targets?.Dispose();targets=null;
            surface?.Dispose();surface=null;SurfaceError=null;
        }
    }
    internal nint OutputTexture => targets==null?0:(nint)targets.Result;
    internal static bool Reversed(in Matrix4x4 m)
    {
        var a=new Vector3(m.M13,m.M23,m.M33);var b=new Vector3(m.M14,m.M24,m.M34);
        if(b.LengthSquared()<1e-12f)return !m.IsIdentity&&Vector3.Dot(Vector3.Cross(
            new(m.M11,m.M21,m.M31),new(m.M12,m.M22,m.M32)),a)>0;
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
    // RBDT 8 turns around world Y, including under a rolled camera. A
    // top-down view has no preferred yaw, so use the camera's horizontal right.
    internal static Matrix4x4 FacingY(in Matrix4x4 screen,in Vector4 eye,in Matrix4x4 world){
        var front=eye.W!=0?new Vector3(eye.X-world.M41,0,eye.Z-world.M43):new Vector3(screen.M31,0,screen.M33);
        if(front.LengthSquared()<1e-10f)front=new(-screen.M13,0,screen.M11);
        front=front.LengthSquared()<1e-10f?Vector3.UnitZ:Vector3.Normalize(front);
        var result=world*new Matrix4x4(front.Z,0,-front.X,0,0,1,0,0,front.X,0,front.Z,0,0,0,0,1);
        result.Translation=world.Translation;
        return result;
    }
    internal int RenderedClothing {get;private set;}
    internal int RenderedSkin {get;private set;}
    internal nint Draw(IReadOnlyList<MeshFrame> frames,Matrix4x4 camera,uint width,uint height,
        nint depth,Func<Rig,int,nint>? texture=null,(nint Cube,int Levels) environment=default,Vector2 depthSize=default)
        =>Build(frames,camera,width,height,depth,texture,environment,depthSize,false,false,out _);

    internal SceneBatch? Record(IReadOnlyList<MeshFrame> frames,Matrix4x4 camera,uint width,uint height,
        nint depth,Func<Rig,int,nint>? texture=null,(nint Cube,int Levels) environment=default,Vector2 depthSize=default,
        bool captureSurface=false){
        Build(frames,camera,width,height,depth,texture,environment,depthSize,true,captureSurface,out var batch);
        return batch;
    }
    private nint Build(IReadOnlyList<MeshFrame> frames,Matrix4x4 camera,uint width,uint height,
        nint depth,Func<Rig,int,nint>? texture,(nint Cube,int Levels) environment,Vector2 depthSize,bool queued,
        bool captureSurface,out SceneBatch? batch)
    {
        batch=null;
        RenderedClothing=RenderedSkin=0;
        int missingClothing=0;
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
        // Prepare every optional object before touching the deferred context.
        // An unsupported format or failed allocation leaves colour rendering intact.
        if(surface!=null&&(!captureSurface||surface.Width!=width||surface.Height!=height)){
            surface.Dispose();surface=null;
        }
        if(!captureSurface)SurfaceError=null;
        else if(surface==null&&SurfaceError==null){
            try{surface=new SurfaceDepth(pipe,width,height);}
            catch(Exception e){SurfaceError=e.GetBaseException().Message;}
        }
        var ctx=pipe.Deferred;
        var rt=targets.ColorTarget;
        bool reverse=Reversed(camera);
        D3D11_VIEWPORT vp=new(){Width=width,Height=height,MaxDepth=1};
        ctx->RSSetViewports(1,&vp);
        float* clear=stackalloc float[4]{0,0,0,0};
        ctx->ClearRenderTargetView(rt,clear);
        ctx->ClearDepthStencilView(targets.Depth,1,reverse?0f:1f,0);
        if(surface!=null)surface.BindOpaque(ctx,targets,reverse);
        else{
            ctx->OMSetRenderTargets(1,&rt,targets.Depth);
            ctx->OMSetBlendState(pipe.Blend,null,uint.MaxValue);
            ctx->PSSetShader(pipe.Ps,null,0);
        }
        ctx->OMSetDepthStencilState(reverse?pipe.Reverse:pipe.Forward,0);
        ctx->IASetInputLayout(pipe.Layout);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(pipe.Vs,null,0);
        var sm=pipe.Sampler;ctx->PSSetSamplers(0,1,&sm);
        var detailSampler=pipe.FinishSampler;ctx->PSSetSamplers(2,1,&detailSampler);
        var border=pipe.Clamp;ctx->PSSetSamplers(1,1,&border);
        var scene=pipe.Scene;var pose=pipe.Palette;
        ctx->VSSetConstantBuffers(0,1,&scene);ctx->VSSetConstantBuffers(1,1,&pose);
        ctx->PSSetConstantBuffers(0,1,&scene);
        var depthSrv=(ID3D11ShaderResourceView*)depth;
        ctx->PSSetShaderResources(1,1,&depthSrv);
        var worldMap=(ID3D11ShaderResourceView*)environment.Cube;
        ctx->PSSetShaderResources(11,1,&worldMap);
        float probeLevels=0;
        if(worldMap!=null){
            D3D11_SHADER_RESOURCE_VIEW_DESC view;
            worldMap->GetDesc(&view);
            probeLevels=Math.Clamp(environment.Levels,0,16);
            // A negative count identifies the unconverted BC7 envl encoding.
            // Float and sRGB views already supply linear colour values.
            if(view.Format==DXGI_FORMAT_BC7_UNORM)probeLevels=-probeLevels;
        }
        HasReflection=probeLevels!=0;
        fabric.Bind(ctx);
        uint stride=(uint)sizeof(Vertex),offset=0;
        // Snapshot this frame's depth extent in the recorded commands. The game
        // can resize its active scene while reusing the same D3D texture.
        var constants=new DrawConstants{Camera=camera, Depth=new(depth==0?0:1,reverse?1:0,1f/width,1f/height),
            DepthRect=new(depthSize,width,height)};
        float* white=stackalloc float[4]{1,1,1,1};
        ID3D11RenderTargetView** translucent=stackalloc ID3D11RenderTargetView*[3]{targets.SumTarget,targets.RevealTarget,targets.LightTarget};
        var basis=BillboardBasis(camera);
        // One inverse for billboards, soft particles and the floor. Preparing
        // all coefficients together makes the result independent of draw order.
        bool invertible=Matrix4x4.Invert(camera,out var inverseViewProjection);
        var depthDirection=invertible?Vector4.Transform(Vector4.UnitZ,inverseViewProjection):Vector4.Zero;
        Vector4 depthW=invertible?new(inverseViewProjection.M14,inverseViewProjection.M24,
            inverseViewProjection.M34,inverseViewProjection.M44):Vector4.Zero;
        var eye=Math.Abs(depthDirection.W)>1e-7f?depthDirection/depthDirection.W:Vector4.Zero;
        float softScale=0;
        var incoming=SceneLight is {} sun&&sun.LengthSquared() is >.0001f and <1000?Vector3.Normalize(sun):
            Vector3.Normalize(new Vector3(-.42f,.79f,.51f));
        var towardsEye=eye.W==0?new Vector4(basis.M31,basis.M32,basis.M33,0):eye;
        ID3D11ShaderResourceView** finishViews=stackalloc ID3D11ShaderResourceView*[4];
        ID3D11ShaderResourceView** extra=stackalloc ID3D11ShaderResourceView*[5];
        for(int pass=0;pass<(blend?2:1);pass++){
            if(pass==1){
                ctx->ClearRenderTargetView(targets.SumTarget,clear);
                ctx->ClearRenderTargetView(targets.RevealTarget,white);
                if(luminous)ctx->ClearRenderTargetView(targets.LightTarget,clear);
                if(surface!=null)surface.BindTransparent(ctx,targets,reverse,luminous);
                else{
                    ctx->OMSetRenderTargets(luminous?3u:2u,translucent,targets.Depth);
                    ctx->OMSetBlendState(pipe.Accumulate,null,uint.MaxValue);
                    ctx->PSSetShader(pipe.TransparentPs,null,0);
                }
                ctx->OMSetDepthStencilState(reverse?pipe.TestReverse:pipe.TestForward,0);
            }
            for(int i=0;i<frames.Count;i++){
                var f=frames[i];
                if(!f.Pose.Valid||!FxMath.Safe(f.World)||!float.IsFinite(f.Opacity)||f.Opacity<=0){
                    missingClothing|=f.Clothing;continue;
                }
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
                        constants.World=!d.Billboard?d.World:d.Upright?FacingY(basis,eye,d.World):Facing(basis,eye,d.World);
                        constants.Tint=d.Tint;
                        constants.LightCutoff=d.UvAngles;
                        constants.Modes=new Vector4(0,1,d.MirrorAxes,d.Additive?4:3);
                        constants.Uv0=d.Uv0;constants.Uv1=d.Uv1;constants.Uv2=d.Uv2;constants.Uv3=d.Uv3;
                        constants.Finish=default;
                        constants.Fx=new(m.Modes,d.Distortion,0,0);
                        if(m.SoftRange>0&&depth!=0){
                            // At fixed screen x/y the inverse projection's third row gives
                            // the change in homogeneous world position for one unit of NDC Z.
                            var delta=depthDirection;
                            if(softScale==0){
                                // Perspective: compare clip W. Orthographic: compare NDC Z.
                                softScale=delta.W!=0?new Vector3(camera.M14,camera.M24,camera.M34).Length():
                                    1/(delta.Length()*MathF.Abs(camera.M44));
                            }
                            if(softScale>0&&float.IsFinite(softScale)&&float.IsFinite(delta.W)){
                                constants.Fx.Z=softScale*m.SoftRange;
                                constants.Fx.W=delta.W;
                            }
                        }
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
                    // Character materials often enable transparency for a
                    // single strap but leave the coat and buckles solid.
                    // Solid texels must own depth before weighted blending.
                    bool split=m.Alpha==AlphaMode.Blend&&m.Gear is {} garment&&
                        (garment.Maps&GearMaps.Glass)==0;
                    if(!split&&(pass==1)!=(m.Alpha==AlphaMode.Blend))continue;
                    var image=m.Image<0?0:texture?.Invoke(f.Rig,m.Image)??0;
                    if(m.Image>=0&&image==0){missingClothing|=f.Clothing;continue;}
                    if(part.Skin>=0 && part.Skin!=paletteId){
                        f.Pose.Palettes[part.Skin].CopyTo(palette,0);
                        fixed(Matrix4x4* p=palette)ctx->UpdateSubresource((ID3D11Resource*)pose,0,null,p,0,0);
                        paletteId=part.Skin;
                    }
                    constants.World=part.Skin<0?f.Pose.Global[part.Node]*f.World:f.World;
                    constants.Tint=m.Tint;constants.LightCutoff=new Vector4(m.Light,m.Cutoff);
                    constants.Tint.W*=float.IsFinite(f.Opacity)?Math.Clamp(f.Opacity,0,1):0;
                    constants.Modes=new Vector4(part.Skin>=0?1:0,image==0?0:1,m.Unlit?0:1,(int)m.Alpha);
                    if(m.FloorDecal){
                        constants.Modes.X=-1;
                        constants.Fx=default;
                        // A change in projected depth at this pixel changes
                        // homogeneous world position by inverse VP row 3.
                        var delta=depthDirection;
                        var up=new Vector3(f.World.M31,f.World.M32,f.World.M33);
                        var plane=new Vector4(up,-Vector3.Dot(up,f.World.Translation));
                        if(delta!=Vector4.Zero&&float.IsFinite(delta.LengthSquared())){
                            constants.Fx=new(Vector4.Dot(plane,delta),delta.W,.045f,0);
                            constants.Uv3=depthW;
                        }
                    }else if(m.Scroll is {} scroll){
                        var emissive=(ID3D11ShaderResourceView*)(texture?.Invoke(f.Rig,scroll.Image)??0);
                        if(emissive==null){missingClothing|=f.Clothing;continue;}
                        ctx->PSSetShaderResources(4,1,&emissive);
                        constants.Modes.Y=2;
                        constants.Uv0=scroll.Sample(f.Seconds);
                    }else if(m.Gear is {} gear){
                        if(texture==null&&(gear.Maps&(GearMaps.Normal|GearMaps.Mask|GearMaps.Index|GearMaps.Specular|GearMaps.Scroll))!=0){
                            missingClothing|=f.Clothing;continue;
                        }
                        extra[0]=gear.Normal<0?null:(ID3D11ShaderResourceView*)texture!(f.Rig,gear.Normal);
                        extra[1]=gear.Mask<0?null:(ID3D11ShaderResourceView*)texture!(f.Rig,gear.Mask);
                        extra[2]=gear.Index<0?null:(ID3D11ShaderResourceView*)texture!(f.Rig,gear.Index);
                        extra[3]=gear.Specular<0?null:(ID3D11ShaderResourceView*)texture!(f.Rig,gear.Specular);
                        extra[4]=gear.Flow<0?null:(ID3D11ShaderResourceView*)texture!(f.Rig,gear.Flow);
                        if(gear.Normal>=0&&extra[0]==null||gear.Mask>=0&&extra[1]==null||gear.Index>=0&&extra[2]==null||
                           gear.Specular>=0&&extra[3]==null||gear.Flow>=0&&extra[4]==null){
                            missingClothing|=f.Clothing;continue;
                        }
                        var table=(ID3D11Buffer*)model.Tables[part.Geometry];
                        ctx->PSSetConstantBuffers(2,1,&table);
                        ctx->PSSetShaderResources(4,3,extra);
                        ctx->PSSetShaderResources(9,2,extra+3);
                        constants.Modes.Y=3;
                        constants.Uv0=towardsEye;
                        constants.Uv1=new(incoming,probeLevels);
                        double time=double.IsFinite(f.Seconds)?f.Seconds:0;
                        constants.Uv2=GearSurface.Sample(gear.ScrollA,time);
                        constants.Uv3=GearSurface.Sample(gear.ScrollB,time);
                        // The body shader has no scrolling texture stages.
                        if((gear.Maps&GearMaps.BodySkin)!=0){
                            constants.Uv2.W=f.MuscleTone is >=0 and <=1?f.MuscleTone:1;
                            if((gear.Maps&GearMaps.BodyHair)!=0&&f.HairColor is {} hair&&float.IsFinite(hair.LengthSquared())){
                                var highlights=f.HighlightColor is {} secondary&&float.IsFinite(secondary.LengthSquared())?secondary:hair;
                                constants.Uv2=new(Vector3.Clamp(hair,Vector3.Zero,new(16)),constants.Uv2.W);
                                constants.Uv3=new(Vector3.Clamp(highlights,Vector3.Zero,new(16)),1);
                            }
                        }
                        var maps=gear.Maps;
                        if(!fabric.Available)maps&=~GearMaps.FabricDetail;
                        if(model.Weaves[part.Geometry]==0)maps&=~(GearMaps.FabricDetail|GearMaps.ViewBlend);
                        if((maps&(GearMaps.FabricDetail|GearMaps.ViewBlend))!=0){
                            var weave=(ID3D11Buffer*)model.Weaves[part.Geometry];
                            ctx->PSSetConstantBuffers(3,1,&weave);
                        }
                        constants.Fx=new((int)maps,gear.NormalScale,gear.Addresses,split?(pass==0?1:-1):0);
                        var skin=f.SkinColor is {} rgb&&float.IsFinite(rgb.LengthSquared())?
                            Vector3.Clamp(rgb,Vector3.Zero,new(8)):new Vector3(.68f,.445f,.35f);
                        constants.LightCutoff=new((gear.Maps&GearMaps.StandardCloth)!=0?gear.OpacityProfile:skin,m.Cutoff);
                    }
                    constants.Finish=default;
                    if(m.Gear==null&&!m.FloorDecal){
                        if(m.Finish.Valid){
                            bool ready=true;
                            if(m.Maps.Any){
                                for(int channel=0;channel<4;channel++){
                                    int id=m.Maps.At(channel);
                                    finishViews[channel]=id==0?null:(ID3D11ShaderResourceView*)(texture?.Invoke(f.Rig,id-1)??0);
                                    if(id!=0&&finishViews[channel]==null)ready=false;
                                }
                                if(ready)ctx->PSSetShaderResources(14,4,finishViews);
                            }
                            // While optional maps upload, keep drawing the base and any B1/B2.
                            if(ready){
                                constants.Uv3=towardsEye;
                                int code=(byte)m.Finish.Mode+16*m.Maps.ShaderFlags;
                                constants.Fx=new(incoming,code);
                                constants.Finish=m.Finish.Parameters(f.Seconds);
                            }
                        }
                        if(m.Sweep.Valid){
                            constants.Modes.Z+=5;
                            (constants.Uv1,constants.Uv2)=m.Sweep.Parameters(f.Seconds);
                        }else if(m.Rim.Valid){
                            constants.Modes.Z+=3;
                            constants.Uv1=m.Rim.Parameters(f.Seconds);
                            constants.Uv2=towardsEye;
                        }
                    }
                    ctx->UpdateSubresource((ID3D11Resource*)scene,0,null,&constants,0,0);
                    var pixels=(ID3D11ShaderResourceView*)image;
                    ctx->PSSetShaderResources(0,1,&pixels);
                    ctx->RSSetState(m.DoubleSided?pipe.FillBoth:pipe.FillFront);
                    var vb=(ID3D11Buffer*)model.Vertices[part.Geometry];
                    ctx->IASetVertexBuffers(0,1,&vb,&stride,&offset);
                    ctx->IASetIndexBuffer((ID3D11Buffer*)model.Indices[part.Geometry],DXGI_FORMAT_R32_UINT,0);
                    ctx->DrawIndexed((uint)g.Triangles.Length,0,0);
                    if(f.Clothing!=0&&g.Triangles.Length!=0){
                        RenderedClothing|=f.Clothing;
                        if(m.Gear is {} surface&&(surface.Maps&GearMaps.Skin)!=0)RenderedSkin|=f.Clothing;
                    }
                }
            }
        }
        worldMap=null;
        ctx->PSSetShaderResources(11,1,&worldMap);
        RenderedClothing&=~missingClothing;
        RenderedSkin&=RenderedClothing;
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
        try{
            if(queued){
                presenter??=new ScenePresenter(pipe);
                batch=presenter.Retain(list,targets.Image,width,height,surface==null?null:surface.View,reverse);
            }else if(presenter!=null)presenter.DrawImmediate(list);
            else pipe.Main->ExecuteCommandList(list,true);
        }finally{list->Release();}
        return (nint)targets.Image;
    }
    public void Dispose(){
        if(disposed)return;disposed=true;
        presenter?.Dispose();presenter=null;
        foreach(var gpu in models.Values)gpu.Dispose();
        models.Clear();targets?.Dispose();surface?.Dispose();fabric.Dispose();pipe.Dispose();
    }
}
