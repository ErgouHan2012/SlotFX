// A single, fixed shader. Packages supply meshes and sampled transforms only.
cbuffer Scene : register(b0)
{
    row_major float4x4 world;
    row_major float4x4 viewProjection;
    float4 tint;
    float4 glowAndCutoff;
    float4 flags;           // skin, color texture, shading, alpha mode
    float4 depthInfo;       // has depth, reverse-Z, inverse render width, inverse height
    float4 uv0, uv1, uv2, uv3;     // UV scale and scroll
    float4 fxInfo;          // stage flags, distortion strength, reserved
};
cbuffer Pose : register(b1) { row_major float4x4 palette[512]; };
Texture2D<float4> paint : register(t0);
Texture2D<float> sceneDepth : register(t1);
SamplerState linearRepeat : register(s0);
struct Mesh {
    float3 p : POSITION;
    float3 n : NORMAL;
    float2 uv : TEXCOORD0;
    float2 scrollUV : TEXCOORD1;
    float4 color : COLOR;
    uint4 joints : BLENDINDICES0;
    uint4 more : BLENDINDICES1;
    float4 weights : BLENDWEIGHT0;
    float4 rest : BLENDWEIGHT1;
};
struct Interpolated {
    float4 p : SV_POSITION;
    float3 n : NORMAL;
    float2 uv : TEXCOORD0;
    float2 scrollUV : TEXCOORD1;
    float4 color : COLOR;
};
Interpolated VertexMain(Mesh v) {
    float4 p = float4(v.p, 1);
    float3 n = v.n;
    if (flags.x > 0.5) {
        float4x4 skin = palette[v.joints.x]*v.weights.x + palette[v.joints.y]*v.weights.y +
                        palette[v.joints.z]*v.weights.z + palette[v.joints.w]*v.weights.w;
        if (any(v.rest>0)) skin += palette[v.more.x]*v.rest.x + palette[v.more.y]*v.rest.y +
                                  palette[v.more.z]*v.rest.z + palette[v.more.w]*v.rest.w;
        p = mul(p, skin);
        n = mul(n, (float3x3)skin);
    }
    Interpolated o;
    o.p = mul(mul(p,world),viewProjection);
    o.n = mul(n,(float3x3)world);
    o.uv = v.uv;
    o.scrollUV = v.scrollUV;
    o.color = v.color*tint;
    return o;
}
// AVFX models carry centred UVs. Texture stages use the original scale,
// scroll, multiply/add and two-channel distortion curves. No position
// key or per-effect orbital path enters this shader.
Texture2D<float4> mask2 : register(t4);
Texture2D<float4> mask3 : register(t5);
Texture2D<float4> distortion : register(t6);
float2 EffectUv(float2 at, float4 stage, uint clampV) {
    float2 uv=at*stage.xy + stage.zw + 0.5;
    if (clampV!=0) uv.y=clamp(uv.y,0.001,0.999);
    return uv;
}
float4 EffectColor(Interpolated v, out float3 excess) {
    uint bits=(uint)fxInfo.x;
    float2 offset=0;
    if ((bits&8)!=0) {
        float2 uv=EffectUv(v.uv,uv3,bits&128);
        offset=(distortion.Sample(linearRepeat,uv).rg*2-1)*fxInfo.y;
    }
    float4 col=paint.Sample(linearRepeat,EffectUv(v.uv,uv0,bits&16)+offset);
    if ((bits&2)!=0) {
        float4 x=mask2.Sample(linearRepeat,EffectUv(v.uv,uv1,bits&32));
        col.rgb=(bits&512)!=0 ? col.rgb+x.rgb : col.rgb*x.rgb;
        col.a*=x.a;
    }
    if ((bits&4)!=0) {
        float4 x=mask3.Sample(linearRepeat,EffectUv(v.uv,uv2,bits&64)+offset);
        col.rgb=(bits&1024)!=0 ? col.rgb+x.rgb : col.rgb*x.rgb;
        col.a*=x.a;
    }
    // ATEX is uploaded as BGRA UNORM. Low-valued colour masks are linear
    // multipliers. Gamma-decoding their product first crushes rims to black.
    float3 linearColor=max(v.color.rgb,0)*max(col.rgb,0);
    float a=saturate(v.color.a*col.a);
    // The ImGui output is SDR with straight alpha. Fold emissive coverage
    // into the translucent pass so black additive texels stay invisible.
    float energy=max(linearColor.r,max(linearColor.g,linearColor.b));
    // Keep the part above diffuse white in linear light. Discarding it
    // here erased the bright rim in materials with a low-valued mask.
    float peak=min(12.0,max(0.0,energy-1.0)*a);
    excess=linearColor*(peak/max(energy,0.00001));
    if (flags.w>3.5) {
        a=saturate(a*energy);
        linearColor/=max(energy,0.00001);
    } else if (max(tint.r,max(tint.g,tint.b))>1.0) {
        // An emissive mask can have an opaque alpha channel and a black
        // background. Do not deposit opaque black into the UI's reveal pass.
        a*=saturate(energy);
        linearColor/=max(1.0,energy);
    }
    clip(a-0.0005);
    return float4(pow(saturate(linearColor),1.0/2.2)*a,a);
}
float4 Shade(Interpolated v, bool front, out float3 excess) {
    excess=0;
    if (depthInfo.x>0.5) {
        uint w,h;
        sceneDepth.GetDimensions(w,h);
        uint2 at = min((uint2)(v.p.xy*depthInfo.zw*float2(w,h)),uint2(w-1,h-1));
        float z = sceneDepth.Load(int3(at,0));
        // Compare in the same projected coordinates as the game's camera.
        clip((depthInfo.y>0.5 ? v.p.z-z : z-v.p.z)+0.000015);
    }
    if(flags.w>2.5) return EffectColor(v,excess);
    float4 base = v.color;
    if (flags.y>0.5) {
        float4 texel = paint.Sample(linearRepeat,v.uv);
        base *= float4(pow(saturate(texel.rgb),2.2),texel.a);
    }
    if (flags.w>0.5 && flags.w<1.5) clip(base.a-glowAndCutoff.w);
    float a = flags.w>1.5 ? saturate(base.a) : 1.0;
    clip(a - 0.001);
    float3 n = v.n * rsqrt(max(dot(v.n,v.n),0.00000001));
    if(!front) n = -n;
    float key = saturate(dot(n,normalize(float3(-.42,.79,.51))));
    float rim = saturate(dot(n,normalize(float3(.45,.35,-.82))));
    float3 light = lerp(float3(1,1,1), float3(.55,.59,.68) + float3(.59,.55,.46)*key + float3(.05,.16,.21)*rim, flags.z);
    float3 radiance=base.rgb*light+glowAndCutoff.rgb;
    if (flags.y>1.5) {
        // CharacterScroll samples the authored UV2 and colour-table emission.
        float3 flow=mask2.Sample(linearRepeat,v.scrollUV*uv0.xy+uv0.zw).rgb;
        radiance=base.rgb*light*.34 + glowAndCutoff.rgb*pow(saturate(flow),2.2);
    }
    float3 outColor=pow(saturate(radiance),1.0/2.2);
    return float4(outColor*a,a);
}
float4 PixelMain(Interpolated v, bool front : SV_IsFrontFace) : SV_Target { float3 unused; return Shade(v,front,unused); }
// Weighted blended order-independent transparency. Translucent fragments depth-test
// against opaque objects and the scene, while leaving each other visible.
struct Translucency {
    float4 sum : SV_Target0;
    float reveal : SV_Target1;
    float3 light : SV_Target2;
};
Translucency TransparentPS(Interpolated v, bool front : SV_IsFrontFace) {
    float3 emission;
    float4 c=Shade(v,front,emission);
    float w=(0.03 + 3.0*c.a*c.a) * clamp(2.0*v.p.w,0.25,4.0);
    Translucency result;
    result.sum=c*w;
    result.reveal=c.a;
    result.light=emission;
    return result;
}
Texture2D<float4> accumulated : register(t2);
Texture2D<float> transmittance : register(t3);
float4 CompositePS(float4 v : SV_POSITION) : SV_Target {
    int3 p=int3(v.xy,0);
    float4 base=paint.Load(p);
    float4 sum=accumulated.Load(p);
    float reveal=transmittance.Load(p);
    float a=(1.0-reveal)+base.a*reveal;
    float3 color=(1.0-reveal)*sum.rgb/max(sum.a,0.00001)+base.rgb*reveal;
    return float4(color/max(a,0.00001),a);
}
Texture2D<float3> lights : register(t7);
Texture2D<float3> reduced : register(t8);
SamplerState linearClamp : register(s1);
float3 ReducePS(float4 v : SV_POSITION) : SV_Target {
    uint w,h; lights.GetDimensions(w,h);
    float2 pixel=1.0/float2(w,h);
    float2 uv=v.xy*4.0*pixel;
    float2 d=pixel*float2(1,-1);
    return 0.25*(lights.SampleLevel(linearClamp,uv-pixel,0)+lights.SampleLevel(linearClamp,uv+pixel,0)
        +lights.SampleLevel(linearClamp,uv+d,0)+lights.SampleLevel(linearClamp,uv-d,0));
}
// A symmetric 9-point Gaussian packed into five bilinear samples per
// axis. Both passes run at quarter resolution to keep full-screen cost low.
float3 SoftGlow(float2 p,float2 axis) {
    uint w,h; reduced.GetDimensions(w,h);
    float2 uv=p/float2(w,h), stepUV=axis/float2(w,h);
    float2 d1=1.384615*stepUV,d2=3.230769*stepUV;
    return .227027*reduced.SampleLevel(linearClamp,uv,0)
        +.316216*(reduced.SampleLevel(linearClamp,uv+d1,0)+reduced.SampleLevel(linearClamp,uv-d1,0))
        +.070270*(reduced.SampleLevel(linearClamp,uv+d2,0)+reduced.SampleLevel(linearClamp,uv-d2,0));
}
float3 BlurXPS(float4 v : SV_POSITION) : SV_Target {return SoftGlow(v.xy,float2(1,0));}
float3 BlurYPS(float4 v : SV_POSITION) : SV_Target {return SoftGlow(v.xy,float2(0,1));}
float4 LightPS(float4 v : SV_POSITION) : SV_Target {
    float4 base=CompositePS(v);
    uint w,h; reduced.GetDimensions(w,h);
    float3 blur=reduced.SampleLevel(linearClamp,v.xy*0.25/float2(w,h),0);
    float3 core=lights.Load(int3(v.xy,0));
    float3 added=1-exp(-0.50*core-0.19*blur);
    float alpha=base.a+(1-base.a)*max(added.r,max(added.g,added.b));
    return float4(saturate((base.rgb*base.a+added)/max(alpha,0.00001)),alpha);
}
float4 BlitVS(uint vertex : SV_VertexID) : SV_POSITION {
    return float4(vertex==1 ? 3 : -1,vertex==2 ? -3 : 1,0,1);
}
float4 BlitPS(float4 v : SV_POSITION) : SV_Target {
    float4 c=paint.Load(int3(v.xy,0));
    return float4(c.rgb/max(c.a,0.00001), c.a);
}
