// A single, fixed shader. Packages supply meshes and sampled transforms only.
cbuffer Scene : register(b0)
{
    row_major float4x4 world;
    row_major float4x4 viewProjection;
    float4 tint;
    float4 glowAndCutoff;
    float4 flags;           // skin, color texture, shading (0 unlit / 1 lit / 2 scales), alpha mode
    float4 depthInfo;       // has depth, reverse-Z, inverse render width, inverse height
    float4 uv0, uv1, uv2, uv3;     // UV scale and scroll
    float4 fxInfo;          // stage flags, distortion strength, reserved
    float4 depthRect;       // active scene extent (zero = whole SRV), output extent
    float4 finishColor, finishOptics, finishPattern, finishMask;
};
cbuffer Pose : register(b1) { row_major float4x4 palette[512]; };
// Immutable per-material row table. Only independent MDL draws use b2.
cbuffer Gear : register(b2) { float4 gearTable[128]; };
cbuffer Weave : register(b3) { float4 weaveTable[64]; };
Texture2D<float4> paint : register(t0);
Texture2D<float> sceneDepth : register(t1);
SamplerState linearRepeat : register(s0);
SamplerState finishSampler : register(s2);
SamplerState linearClamp : register(s1);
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
    float4 binormal : BINORMAL;
};
struct Interpolated {
    float4 p : SV_POSITION;
    float3 n : NORMAL;
    float2 uv : TEXCOORD0;
    float2 scrollUV : TEXCOORD1;
    float4 color : COLOR;
    float4 binormal : TEXCOORD2;
    float3 toEye : TEXCOORD3;
    float4 authored : TEXCOORD5;
    float clipW : TEXCOORD4;
};
// A non-uniform scale requires the inverse transpose. Use a cofactor
// matrix and determinant sign since the final normal is normalized.
float3 FinishNormal(float3 n,float3x3 m) {
    float3 u=cross(m[1],m[2]),v=cross(m[2],m[0]),w=cross(m[0],m[1]);
    float3 q=n.x*u+n.y*v+n.z*w;
    float det=dot(m[0],u);
    return abs(det)>1e-14?q*sign(det)*rsqrt(max(1e-22,dot(q,q))):mul(n,m);
}
Interpolated VertexMain(Mesh v) {
    float4 p = float4(v.p, 1);
    float3 n = v.n;
    // Unskinned four-state AVFX meshes store three extra position targets in
    // otherwise unused vertex channels. Only this material repurposes uv3.
    if (flags.w>=3 && flags.x==0 && ((uint)fxInfo.x&2097152u)!=0) {
        float f=clamp(uv3.x,0.0,3.0);
        p.xyz=f<1?lerp(v.p,v.n,f):f<2?lerp(v.n,v.weights.xyz,f-1):lerp(v.weights.xyz,v.rest.xyz,f-2);
        n=float3(0,1,0);
    }
    float3 b = any(v.binormal!=0)?v.binormal.xyz*2-1:0;
    if (flags.x > 0.5) {
        float4x4 skin = palette[v.joints.x]*v.weights.x + palette[v.joints.y]*v.weights.y +
                        palette[v.joints.z]*v.weights.z + palette[v.joints.w]*v.weights.w;
        if (any(v.rest>0)) skin += palette[v.more.x]*v.rest.x + palette[v.more.y]*v.rest.y +
                                  palette[v.more.z]*v.rest.z + palette[v.more.w]*v.rest.w;
        p = mul(p, skin);
        n = finishColor.w>0?FinishNormal(n,(float3x3)skin):mul(n,(float3x3)skin);
        b = mul(b, (float3x3)skin);
    }
    Interpolated o;
    float4 pos=mul(p,world);
    o.p = mul(pos,viewProjection);
    o.clipW=o.p.w;
    float4 eyeVector=flags.z>=3 ? uv2 : uv0;
    o.toEye=eyeVector.xyz-pos.xyz*eyeVector.w;
    if(finishColor.w>0)o.toEye=uv3.xyz-pos.xyz;
    o.authored=v.color;
    o.binormal=float4(mul(b,(float3x3)world),v.binormal.w*2-1);
    o.n = finishColor.w>0?FinishNormal(n,(float3x3)world):mul(n,(float3x3)world);
    o.uv = v.uv;
    o.scrollUV = v.scrollUV;
    o.color = v.color*tint;
    // Character shaders linearize vertex colours before interpolation.
    if(flags.y==3 && (((uint)fxInfo.x & (131072u|262144u))!=0))
        o.color.rgb=v.color.rgb*v.color.rgb*tint.rgb;
    return o;
}
// AVFX models carry centred UVs. Texture stages use the original scale,
// scroll, multiply/add and two-channel distortion curves. No position
// key or per-effect orbital path enters this shader.
Texture2D<float4> mask2 : register(t4);
Texture2D<float4> mask3 : register(t5);
Texture2D<float4> distortion : register(t6);
Texture2D<float4> gearSpec : register(t9);
Texture2D<float4> gearFlow : register(t10);
TextureCube<float4> worldMap : register(t11);
Texture2DArray<float4> fabricNormal : register(t12);
Texture2DArray<float4> fabricOrb : register(t13);
float2 EffectUv(Texture2D<float4> tex,float2 at,float4 stage,uint bits,uint slot,float2 offset) {
    float2 uv=at*stage.xy;
    if ((bits&4194304u)!=0) {
        float s,c;
        sincos(glowAndCutoff[slot],s,c);
        uv=float2(uv.x*c-uv.y*s,uv.x*s+uv.y*c);
    }
    uv+=stage.zw+0.5;
    bool clampV=(bits&(16u<<slot))!=0;
    // Older bone materials clamp V before distortion. Preserve that path.
    if ((bits&524288u)==0) {
        if (clampV) uv.y=clamp(uv.y,0.001,0.999);
        return uv+offset;
    }
    uv+=offset;
    bool clampU=(bits&(4096u<<slot))!=0;
    if ((bits&4194304u)!=0) {
        uint mirror=(uint)flags.z;
        // The texture is still bound to the normal repeat sampler. At the
        // fold, stop at the edge pixel instead of filtering from the far side.
        if ((mirror&(1u<<slot))!=0) {uv.x=1-abs(frac(uv.x*0.5)*2-1);clampU=true;}
        if ((mirror&(16u<<slot))!=0) {uv.y=1-abs(frac(uv.y*0.5)*2-1);clampV=true;}
    }
    if (clampU||clampV) {
        uint w,h;
        tex.GetDimensions(w,h);
        float2 border=0.5/float2(w,h);
        if (clampU) uv.x=clamp(uv.x,border.x,1-border.x);
        if (clampV) uv.y=clamp(uv.y,border.y,1-border.y);
    }
    return uv;
}
float4 EffectColor(Interpolated v, float sceneZ, out float3 excess) {
    uint bits=(uint)fxInfo.x;
    uint targets=(bits>>16)&7u;
    if (targets==0) targets=5u;
    float2 offset=0;
    bool fourthColor=(bits&8388608u)!=0;
    if ((bits&8)!=0&&!fourthColor) {
        float2 uv=EffectUv(distortion,v.uv,uv3,bits,3,0);
        float2 displacement;
        if ((bits&1048576u)==0) displacement=distortion.Sample(linearRepeat,uv).rg;
        else {
            // The BGRA upload carries packed R16G16F data. Decode texels
            // before filtering, as interpolating the half bits is invalid.
            uint w,h;
            distortion.GetDimensions(w,h);
            int2 size=int2(w,h);
            float2 texel=frac(uv)*size-0.5;
            int2 origin=int2(floor(texel));
            float2 f=frac(texel);
            float2 pair[4];
            [unroll] for(int i=0;i<4;i++) {
                int2 at=(origin+int2(i&1,i>>1)+size)%size;
                uint4 rgba=uint4(distortion.Load(int3(at,0))*255+0.5);
                pair[i]=f16tof32(uint2(rgba.b|(rgba.g<<8),rgba.r|(rgba.a<<8)));
            }
            displacement=lerp(lerp(pair[0],pair[1],f.x),lerp(pair[2],pair[3],f.x),f.y);
        }
        offset=(displacement*2-1)*fxInfo.y;
    }
    float4 col=paint.Sample(linearRepeat,EffectUv(paint,v.uv,uv0,bits,0,(targets&1u)!=0?offset:0));
    if ((bits&2)!=0) {
        float4 x=mask2.Sample(linearRepeat,EffectUv(mask2,v.uv,uv1,bits,1,(targets&2u)!=0?offset:0));
        col.rgb=(bits&512)!=0 ? col.rgb+x.rgb : col.rgb*x.rgb;
        col.a*=x.a;
    }
    if ((bits&4)!=0) {
        float4 x=mask3.Sample(linearRepeat,EffectUv(mask3,v.uv,uv2,bits,2,(targets&4u)!=0?offset:0));
        col.rgb=(bits&1024)!=0 ? col.rgb+x.rgb : col.rgb*x.rgb;
        col.a*=x.a;
    }
    if (fourthColor) {
        float4 x=distortion.Sample(linearRepeat,EffectUv(distortion,v.uv,uv3,bits,3,0));
        col.rgb=(bits&2048)!=0 ? col.rgb+x.rgb : col.rgb*x.rgb;
        col.a*=x.a;
    }
    // ATEX is uploaded as BGRA UNORM. Low-valued colour masks are linear
    // multipliers. Gamma-decoding their product first crushes rims to black.
    float3 linearColor=max(v.color.rgb,0)*max(col.rgb,0);
    float a=saturate(v.color.a*col.a);
    if (fxInfo.z>0 && depthInfo.x>0.5) {
        float dz=sceneZ-v.p.z;
        // Inverse VP row 3 maps depth changes at this exact pixel to
        // changes in reciprocal clip W, for either depth direction.
        float invW=rcp(v.clipW);
        float dw=dz*fxInfo.w;
        float gap=fxInfo.w==0 ? abs(dz) : abs(dw)/max(abs(invW*(invW+dw)),1e-15);
        a*=saturate(gap/fxInfo.z);
    }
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
// MDL texture address modes occupy one nibble per sampler. Mirroring
// applies independently to each axis, including negative and tiled UVs.
float GearAxis(float uv,uint mode,float texel){
    if(mode==0)return uv;
    if(mode==1)uv=1.0-abs(frac(uv*.5)*2-1);
    return clamp(uv,.5*texel,1-.5*texel);
}
float2 GearUV(Texture2D<float4> plane,float2 uv,uint addresses,uint slot){
    uint bits=(addresses>>(slot*4))&15;
    if(bits==0)return uv;
    uint w,h;
    plane.GetDimensions(w,h);
    return float2(GearAxis(uv.x,bits&3,1.0/max(w,1)),GearAxis(uv.y,bits>>2,1.0/max(h,1)));
}
// Compute gradients on the continuous UVs before applying mirror/clamp,
// clipping and branching on a colours-table ID. All of those introduce
// artificial discontinuities that would otherwise select very blurry levels.
float4 GearSample(Texture2D<float4> plane,float2 uv,float2 dx,float2 dy,uint addresses,uint slot){
    uint bits=(addresses>>(slot*4))&15;
    float2 at=GearUV(plane,uv,addresses,slot);
    if((bits&3)!=0&&(bits&12)!=0)return plane.SampleGrad(linearClamp,at,dx,dy);
    return plane.SampleGrad(linearRepeat,at,dx,dy);
}
float4 GearId(Texture2D<float4> plane,float2 at){
    uint w,h;
    plane.GetDimensions(w,h);
    uint2 px=min((uint2)(frac(at)*float2(w,h)),uint2(w-1,h-1));
    return plane.Load(int3(px,0));
}
float3 GearUnit(float3 p){
    return p*rsqrt(max(dot(p,p),1e-9));
}
float3 ClothFlow(float2 uv,float selector,uint modes){
    float4 params=selector>=1.5?uv3:uv2;
    float2 at=GearUV(gearFlow,uv*params.xy+params.zw,modes,5);
    float3 sample=gearFlow.SampleLevel(linearRepeat,at,0).rgb;
    return sample*sample;
}
struct WeaveSample {float3 n;float4 orb;};
float2 WeaveTransform(float4 matrixRows,float2 coord){
    return float2(dot(matrixRows.xy,coord),dot(matrixRows.zw,coord));
}
WeaveSample FabricDetail(uint at,float2 uv,float2 dx,float2 dy,bool legacyGloss){
    WeaveSample detail;
    detail.n=float3(0,0,1);
    detail.orb=float4(1,.5,1,1);
    float4 st=weaveTable[at+1];
    if(st.x<=0||st.y==0)return detail;
    float4 transform=weaveTable[at];
    float3 coord=float3(WeaveTransform(transform,uv),st.x);
    float2 du=WeaveTransform(transform,dx)*st.z;
    float2 dv=WeaveTransform(transform,dy)*st.z;
    float2 raw=fabricNormal.SampleGrad(linearRepeat,coord,du,dv).rg*2-1;
    float3 tangent=GearUnit(float3(raw*st.y,sqrt(max(4e-6,1-dot(raw,raw)))));
    float4 axes=transform*rsqrt(max(transform.xyxy*transform.xyxy+transform.zwzw*transform.zwzw,1e-12));
    // Legacy cloth uses its UV matrix only for lookup, without a second
    // rotation of the tile normal.
    detail.n=legacyGloss?tangent:float3(WeaveTransform(axes,tangent.xy),tangent.z);
    float4 orb=fabricOrb.SampleGrad(linearRepeat,coord,du,dv);
    detail.orb=lerp(detail.orb,orb,saturate(st.y));
    return detail;
}
float4 GearColor(Interpolated v,bool front){
    uint bits=(uint)fxInfo.x, modes=(uint)fxInfo.z;
    bool legacy=(bits&64)!=0, skin=(bits&(128u|131072u))!=0, hair=(bits&2048)!=0;
    bool body=(bits&131072u)!=0, standard=(bits&262144u)!=0;
    bool legacyGloss=(bits&4194304u)!=0;
    float2 dx=ddx(v.uv),dy=ddy(v.uv);
    float2 scrollDx=ddx(v.scrollUV),scrollDy=ddy(v.scrollUV);
    float4 albedoMap=1;
    if((bits&1)!=0)albedoMap=GearSample(paint,v.uv,dx,dy,modes,0);
    float4 norm=float4(.5,.5,1,0);
    if((bits&2)!=0)norm=GearSample(mask2,v.uv,dx,dy,modes,1);
    // Character diffuse and catchlight textures use RGB only. The normal
    // blue channel and vertex alpha carry the garment's actual opacity.
    float coverage=standard||legacy||(body&&flags.w<.5)?1:albedoMap.a;
    if((bits&16384)!=0)coverage*=hair?norm.a:norm.b;
    coverage*=skin?tint.a:standard?lerp(v.color.a,tint.a,glowAndCutoff.x):v.color.a;
    float4 info=float4(1,legacyGloss?1:.5,1,1);
    if((bits&4)!=0)info=GearSample(mask3,v.uv,dx,dy,modes,2);
    uint pair=0;
    float weight=1;
    if((bits&8)!=0){
        float2 at=GearUV(distortion,v.uv,modes,3);
        // Red is categorical. Filtering it across a boundary would select
        // arbitrary unrelated rows; only the blend within a pair is smooth.
        float id=GearId(distortion,at).r;
        pair=(uint)round(saturate(id)*15);
        weight=distortion.SampleLevel(linearRepeat,at,0).g;
    }else if((bits&8192)!=0){
        float legacyId=GearId(mask2,GearUV(mask2,v.uv,modes,1)).a;
        pair=(uint)round(saturate(legacyId)*15);
    }
    uint i=min(pair,15u)*8;
    float3 view=GearUnit(v.toEye),light=uv1.xyz;
    float3 n=GearUnit(v.n);
    float3 b=GearUnit(v.binormal.xyz-n*dot(v.binormal.xyz,n));
    float3 t=cross(b,n)*(v.binormal.w<0?-1:1);
    bool basis=dot(v.binormal.xyz,v.binormal.xyz)>.001;
    float2 raw=norm.rg*2-1;
    float baseZ=sqrt(max(4e-6,1-dot(raw,raw)));
    if((bits&2097152u)!=0){
        float exponent=weaveTable[pair*4+1].w;
        if(exponent>0){
            // A row pair may vary with the view direction. Use the original
            // normal, before applying the two rows' own woven detail.
            float3 source=basis?GearUnit((t*raw.x+b*raw.y)*fxInfo.y+n*baseZ):n;
            float facing=saturate(abs(dot(source,view)));
            weight=lerp(weight,1,pow(1-facing,exponent));
        }
    }
    float4 dye=lerp(gearTable[i+4],gearTable[i],weight);
    float4 spec=lerp(gearTable[i+5],gearTable[i+1],weight);
    float4 glow=lerp(gearTable[i+6],gearTable[i+2],weight);
    float4 cloth=lerp(gearTable[i+7],gearTable[i+3],weight);
    if((bits&(32|512))==(32|512)){
        // This shader selects both scrolls by row pair, even when only one
        // row is visible. Index green blends the base glow, not the selectors.
        float selectorA=gearTable[i+2].w,selectorB=gearTable[i+6].w;
        float3 flow=1;
        if(selectorA>=.5)flow=ClothFlow(v.scrollUV,selectorA,modes)*gearTable[i+3].x;
        if(selectorB>=.5){
            float3 second=ClothFlow(v.scrollUV,selectorB,modes);
            float gain=gearTable[i+7].x;
            flow=gain>=0?flow+second*gain:flow*lerp(1,second,-gain);
        }
        glow.rgb*=max(flow,0);
    }else if((bits&32)!=0&&glow.w>.5){
        float4 params=glow.w>1.5?uv3:uv2;
        float4 flow=GearSample(gearFlow,v.scrollUV*params.xy+params.zw,scrollDx*params.xy,scrollDy*params.xy,modes,5);
        glow.rgb*=flow.rgb*flow.rgb;
    }
    float3 texel=saturate(albedoMap.rgb);
    float3 color=(body||standard?texel*texel:pow(texel,2.2))*dye.rgb;
    float3 specMap=1;
    if((bits&16)!=0)specMap=pow(saturate(GearSample(gearSpec,v.uv,dx,dy,modes,4).rgb),2.2);
    float scale=fxInfo.y;
    float power=info.r*cloth.y;
    float smooth=info.g;
    if(skin){
        // On skin the blue channel controls the character's skin tint.
        // Red vertex data is the muscle mask, not a diffuse multiplier.
        float3 undercoat=1;
        // Body hair has its own shader key. Normal A controls hair coverage,
        // mask A selects primary/highlight, and skin tint takes precedence.
        if((bits&524288u)!=0&&uv3.w>.5)
            undercoat=lerp(1,lerp(uv2.rgb,uv3.rgb,(bits&4)!=0?info.a:0),norm.a);
        color*=lerp(undercoat,glowAndCutoff.rgb,norm.b);
        if(body){
            scale=lerp(1,uv2.w,saturate(v.color.r));
            power*=v.color.b;
        }else scale*=lerp(.65,1,saturate(v.color.r));
    }else if(standard){
        // RGB mode is literal. In mask mode G controls diffuse, B specular.
        if(legacyGloss&&(bits&65536)!=0){
            // With separate base and RGB specular textures there is no
            // additional luminance multiplier from mask red.
            power=cloth.y;
            specMap=info.rgb*info.rgb;
        }else{
            power*=info.r;
            if(legacyGloss)specMap=info.g*info.g;
        }
        if((bits&256)!=0)color*=v.color.rgb;
        else { color*=v.color.g; power*=v.color.b; }
        if(legacy && (bits&1)==0)color*=info.b*info.b;
    }else if((bits&256)!=0)color*=v.color.rgb;
    else if((bits&4096)!=0){
        color*=legacy?v.color.r:v.color.b;
        power*=legacy?v.color.b:v.color.r;
        smooth*=v.color.g;
    }
    if((bits&32768)!=0)power=0;
    if(!legacyGloss&&(bits&65536)!=0)specMap=1;
    float rough=clamp(legacy?1-smooth*cloth.x:(dye.w+smooth-.5),.14,1);
    if(legacyGloss)rough=clamp(exp2(-cloth.x/15),.14,1);
    if(standard&&!legacy){
        float delta=2*dye.w-1;
        rough=clamp(smooth+delta*(delta<0?smooth:1-smooth),.14,1);
    }
    bool woven=(bits&1048576u)!=0;
    float3 detailNormal=float3(0,0,1);
    if(woven){
        WeaveSample first=FabricDetail(pair*4,v.uv,dx,dy,legacyGloss);
        WeaveSample second=FabricDetail(pair*4+2,v.uv,dx,dy,legacyGloss);
        float4 tile=lerp(second.orb,first.orb,weight);
        detailNormal=GearUnit(lerp(second.n,first.n,weight));
        color*=tile.b;
        power*=tile.a;
        if(!legacyGloss)rough=clamp(lerp(rough,tile.g<=.5?rough*rough:sqrt(rough),abs(tile.g*2-1)),.14,1);
    }
    float metal=spec.w;
    float ao=(legacy||skin)?1:lerp(.2,1,info.b);
    if(((bits&2)!=0||woven)&&basis){
        float2 xy=legacyGloss?raw:raw*scale;
        // Muscle tone and cloth strength change the tangent slope after Z.
        float nz=(body||standard)?baseZ:sqrt(saturate(1-dot(xy,xy)));
        float3 mapped=float3(xy,nz);
        if(woven&&legacyGloss){
            float3 surface=GearUnit(mapped);
            mapped=surface+detailNormal*(1-abs(surface));
        }else if(woven){
            // Reorient the fabric normal around the garment's own bump map.
            float3 p=GearUnit(mapped)+float3(0,0,1);
            float3 q=detailNormal*float3(-1,-1,1);
            mapped=p*dot(p,q)/max(p.z,1e-5)-q;
        }
        n=GearUnit(t*mapped.x+b*mapped.y+n*mapped.z);
    }
    if(!front)n=-n;
    if(standard&&flags.w>1.5){
        if(coverage<1&&glowAndCutoff.z>0){
            float angle=1-saturate(abs(dot(n,view)));
            float boost=pow(max(angle,1e-7),glowAndCutoff.y)*glowAndCutoff.z;
            coverage=saturate(coverage+boost*saturate(coverage/.3));
        }
        if(glowAndCutoff.w>0)coverage=saturate(coverage/glowAndCutoff.w);
    }
    if(flags.w<1.5)clip(coverage-glowAndCutoff.w);
    if(fxInfo.w>0)clip(coverage-.998);
    if(fxInfo.w<0&&coverage>=.998)discard;
    float alpha=flags.w>1.5&&fxInfo.w<=0?saturate(coverage):1;
    clip(alpha-.001);
    float3 halfDir=GearUnit(view+light);
    float nl=saturate(dot(n,light)),nv=max(.02,saturate(dot(n,view)));
    float nh=saturate(dot(n,halfDir)),vh=saturate(dot(view,halfDir));
    float wrapped=skin?saturate((dot(n,light)+.25)/1.25):nl;
    // GGX distribution and Schlick visibility for a moving view and sun.
    // The independent renderer has no access to the native shadow atlas.
    float a2=max(.0004,rough*rough*rough*rough);
    float d=nh*nh*(a2-1)+1;
    float D=a2/max(3.14159265*d*d,.000001);
    float k=(rough+1)*(rough+1)*.125;
    float V=.25/(lerp(nl,1,k)*lerp(nv,1,k));
    float3 f0=lerp(.04*spec.rgb*specMap,saturate(color),metal);
    float3 fresnel=f0+(1-f0)*pow(1-vh,5);
    float3 direct=D*V*nl*fresnel*power;
    float3 sky=lerp(float3(.29,.27,.28),float3(.56,.61,.71),n.y*.5+.5);
    float3 indirect=sky*ao;
    float3 diffuse=color*(indirect+float3(.72,.68,.61)*wrapped);
    float3 reflection=reflect(-view,n);
    float3 env=lerp(float3(.13,.115,.12),float3(.57,.61,.68),reflection.y*.5+.5);
    if(uv1.w!=0 && dot(reflection,reflection)>.00001){
        float last=abs(uv1.w)-1;
        float blur=legacyGloss?8/(cloth.x+9):rough;
        float lod=uv1.w<0?min(last,6*blur*(2-blur)):last*rough;
        float4 sample=worldMap.SampleLevel(linearClamp,reflection,lod);
        // The native envl BC7 texture stores square-root RGB and coverage.
        // Decode after interpolation, then combine it with fallback ambient.
        // A zero-alpha texel retains the sky. A black opaque one stays black.
        if(uv1.w<0)env=lerp(env,sample.rgb*sample.rgb/(sample.a+.0001),sample.a);
        else if(all(isfinite(sample.rgb))&&any(sample.rgb>0))env=saturate(sample.rgb);
    }
    float edge=pow(1-nv,4);
    float3 reflected=env*(f0+(1-f0)*edge*(1-rough))*ao*power;
    float3 sheen=lerp(float3(1,1,1),saturate(color),cloth.w)*cloth.z*edge;
    float3 rgb=diffuse*(1-.58*metal)+reflected+direct+sheen+glow.rgb;
    if((bits&1024)!=0)alpha=saturate(alpha*(.68+.32*edge));
    float3 outColor=pow(saturate(rgb),1.0/2.2);
    return float4(outColor*alpha,alpha);
}
// Dynamic resolution renders into the upper-left active region of a texture
// allocated for the maximum resolution. Sample the same pixel centre for
// hard occlusion, soft particles and print grounding. Preserve full-resolution
// NDC coordinates for reconstructing world-space distances.
float ReadSceneDepth(float2 position) {
    uint2 size=uint2(depthRect.xy);
    if (any(size==0u)) {
        uint w,h;
        sceneDepth.GetDimensions(w,h);
        size=uint2(w,h);
    }
    uint2 target=uint2(depthRect.zw);
    uint2 at=uint2(position);
    // Exact floor((p+.5)*size/target), including downscaling at boundaries
    // such as 1920 -> 1280. The D3D11 extent limit keeps products in uint.
    [branch] if (any(size!=target)) at=((2u*at+1u)*size)/(2u*target);
    return sceneDepth.Load(int3(min(at,size-1u),0));
}
// Explicit UV0 inputs. No host textures and no changes to the paint sample.
Texture2D<float4> finishSpecular : register(t14);
Texture2D<float4> finishTint : register(t15);
Texture2D<float4> finishMetalRough : register(t16);
Texture2D<float4> finishNormalMap : register(t17);
// A footprint can become unbounded at a chart pole. Keep coverage
// local on the mask instead of averaging unrelated islands together. The
// colour, normal and roughness channels use the full anisotropic pyramid.
float FinishFootprint(float2 uv) {
    float2 dx=ddx(uv),dy=ddy(uv);
    return min(1,.125*rsqrt(max(1e-12,max(dot(dx,dx),dot(dy,dy)))));
}
float FinishCoverage(float2 uv) {
    float scale=FinishFootprint(uv);
    return finishSpecular.SampleGrad(finishSampler,uv,ddx(uv)*scale,ddy(uv)*scale).a;
}
float2 FinishMetalSample(float2 uv,bool metalMask) {
    float scale=metalMask?FinishFootprint(uv):1;
    return finishMetalRough.SampleGrad(finishSampler,uv,ddx(uv)*scale,ddy(uv)*scale).gb;
}
// Artist-authored surface. Use the same linear working space and the same
// UV0 sample as the paint. The result only affects model colour.
float3 FinishUnit(float3 x) { return x*rsqrt(max(1e-22,dot(x,x))); }
float FinishFifth(float x) { float y=x*x;return y*y*x; }
float FinishGate(float3 baseColor,float4 tex,float4 vertex) {
    uint channel=(uint)abs(finishMask.x);
    if(channel==0)return 1;
    float3 rgb=pow(saturate(baseColor),1.0/2.2);
    float value=dot(rgb,float3(.2126,.7152,.0722));
    if(channel>=2&&channel<=5)value=tex[channel-2];
    if(channel>=6&&channel<=9)value=vertex[channel-6];
    if(channel==10)value=saturate(.5+rgb.b-rgb.r);
    if(channel==11)value=saturate(.5+rgb.r-rgb.b);
    if(channel==12)value=max(rgb.r,max(rgb.g,rgb.b))-min(rgb.r,min(rgb.g,rgb.b));
    float feather=.5*finishMask.z;
    float a=smoothstep(finishMask.y-feather,finishMask.y+feather,value);
    return finishMask.x<0?1-a:a;
}
// GGX distribution and height-correlated Smith visibility. Integrate a
// small finite light source and the pixel normal variance into the widths.
float FinishGGX(float3 n,float3 t,float3 b,float3 l,float3 v,float3 h,float2 width) {
    float nv=max(.015,dot(n,v)),nl=saturate(dot(n,l)),nh=saturate(dot(n,h));
    float2 slope=float2(dot(h,t),dot(h,b))/width;
    float d=dot(slope,slope)+nh*nh;
    float2 sv=float2(dot(t,v),dot(b,v))*width;
    float2 sl=float2(dot(t,l),dot(b,l))*width;
    float vis=.5/max(.0001,nl*sqrt(nv*nv+dot(sv,sv))+nv*sqrt(nl*nl+dot(sl,sl)));
    return nl*vis/(3.14159265*width.x*width.y*max(d*d,.0001));
}
float FinishCoat(float3 n,float3 l,float3 v,float3 h,float a) {
    float nh=saturate(dot(n,h)),nl=saturate(dot(n,l)),nv=max(.025,dot(n,v));
    float d=1+nh*nh*(a*a-1);
    float g=nl/(nl*(1-a)+a);
    return a*a*g/(12.56637*d*d*(nv*(1-a)+a));
}
// The fill is a continuous, world-fixed approximation to two studio soft
// lights and a sky gradient. It never reads a host colour target or clock.
float FinishStudio(float3 r,float rough) {
    float soft=rough*rough;
    float key=saturate(dot(r,float3(.778,.574,-.255)));
    float strip=saturate(dot(r,float3(-.832,.046,-.553)));
    return .065+.26*saturate(r.y*.72+.33)
        +.98*exp2((key-1)*24/(.39+3*soft))
        +.68*exp2((strip-1)*42/(.55+2*soft));
}
float2 FinishSeed(int2 cell) {
    uint seed=asuint(cell.x)*0x9E3779B9u+asuint(cell.y)*0x85EBCA6Bu+0xC2B2AE35u;
    seed=(seed^(seed>>16))*0x7FEB352Du;
    seed=(seed^(seed>>15))*0x846CA68Bu;
    seed^=seed>>16;
    return float2(seed&65535u,seed>>16)/65536;
}
float FinishStars(float2 grid,float footprint,float angle,float rough,float amount,float phase) {
    float2 seed=FinishSeed((int2)floor(grid));
    float2 p=frac(grid)-.5-(seed-.5)*.42;
    float sn,cs;sincos(angle+(seed.x-.5)*.8,sn,cs);
    p=abs(float2(cs*p.x-sn*p.y,sn*p.x+cs*p.y));
    float pulse=.5+.5*cos(6.28318531*(phase+seed.y));
    pulse=.08+.92*pulse*pulse*pulse*pulse;
    float radius=(.027+.068*rough)*(.55+.6*seed.x);
    float area=radius*radius+.15*footprint*footprint;
    float core=exp2(-dot(p,p)/area)*radius*radius/area;
    float span=.11+.14*pulse;
    float beam=exp2(-min(p.x,p.y)/(.009+.02*rough+.18*footprint));
    float rays=beam*(1-smoothstep(0,span,max(p.x,p.y)));
    float selected=smoothstep(.985-amount,.999-amount,frac(seed.x*7.31+seed.y*5.7));
    return (core*4+rays*1.8)*pulse*selected*(1-smoothstep(.08,.43,footprint));
}
float3 FinishSurface(Interpolated v,float3 normal,float3 baseColor,float4 tex,float3 radiance) {
    float3 view=FinishUnit(uv3.w==0?uv3.xyz:v.toEye);
    if(dot(normal,view)<0)normal=-normal;
    float gate=FinishGate(baseColor,tex,v.authored);
    float3 l=fxInfo.xyz,h=FinishUnit(l+view);
    uint code=(uint)abs(fxInfo.w);
    int mode=(int)(code&15u);
    float rough=finishOptics.x,character=finishOptics.y,coat=finishOptics.z,fill=finishOptics.w;
    float gain=finishColor.a;
    float3 dye=finishColor.rgb;
    [branch] if((code&16u)!=0)gate*=FinishCoverage(v.uv);
    [branch] if((code&32u)!=0) {
        float3 tintSample=finishTint.Sample(finishSampler,v.uv).rgb;
        dye*=lerp(tintSample/12.92,pow(saturate((tintSample+.055)/1.055),2.4),step(.04045,tintSample));
    }
    [branch] if((code&64u)!=0) {
        bool metalMask=(code&256u)!=0;
        float2 mr=FinishMetalSample(v.uv,metalMask);
        rough=max(.04,rough*mr.x);
        if(metalMask)gate*=mr.y;
        else if(mode==1)character*=mr.y;
    }

    // Reconstruct the UV frame after skinning. Preserve handedness when an
    // island is mirrored. A collapsed triangle gets no procedural texture.
    float2 dx=ddx(v.uv),dy=ddy(v.uv);
    float3 px=-ddx(v.toEye),py=-ddy(v.toEye);
    float det=dx.x*dy.y-dx.y*dy.x;
    float3 along=(px*dy.y-py*dx.y)*sign(det);
    float3 across=(py*dx.x-px*dy.x)*sign(det);
    along-=normal*dot(along,normal);
    bool mapped=abs(det)>1e-6*length(dx)*length(dy)&&dot(along,along)>1e-20;
    float3 axis=abs(normal.y)<.98?float3(0,1,0):float3(1,0,0);
    float3 t=FinishUnit(mapped?along:cross(axis,normal));
    float3 b=cross(normal,t);
    if(mapped&&dot(b,across)<0)b=-b;
    float sn,cs;sincos(finishPattern.w,sn,cs);
    float3 u=t*cs+b*sn;
    float2 grid=v.uv*finishPattern.z;
    float footprint=max(length(dx),length(dy))*finishPattern.z;
    float resolved=1-smoothstep(.11,.48,footprint);
    float2 slope=0;
    uint detail=(uint)finishPattern.x;
    [branch] if(detail==1) {
        // Symmetric UV taps keep ridges attached to the painting instead of
        // a 2x2 pixel derivative quad. Explicit gradients preserve the mip.
        uint tw,th;paint.GetDimensions(tw,th);
        float2 pitch=max(.108/finishPattern.z,1/max(float2(tw,th),1));
        float2 du=float2(pitch.x,0),dv=float2(0,pitch.y);
        float3 deltaU=paint.SampleGrad(linearRepeat,v.uv+du,dx,dy).rgb-paint.SampleGrad(linearRepeat,v.uv-du,dx,dy).rgb;
        float3 deltaV=paint.SampleGrad(linearRepeat,v.uv+dv,dx,dy).rgb-paint.SampleGrad(linearRepeat,v.uv-dv,dx,dy).rgb;
        float3 luma=float3(.2126,.7152,.0722);
        float2 g=float2(dot(deltaU,luma),dot(deltaV,luma))/(2*pitch*finishPattern.z);
        slope=-g*rsqrt(1+dot(g,g))*.68;
    } else if(detail>1) {
        float2 uv=float2(cs*grid.x+sn*grid.y,cs*grid.y-sn*grid.x);
        float2 wave=uv*6.28318531;
        float2 bumps;
        if(detail==2) {
            float fine=sin(wave.y*2.71+sin(wave.x*.14))*(1-smoothstep(.055,.18,footprint));
            bumps=float2(0,.19*sin(wave.y+sin(wave.y*.19))+.12*fine);
        } else if(detail==3) {
            float2 c=cos(wave);
            bumps=sin(wave)*(.15+.12*c.yx);
        } else {
            float2 shift=.49*sin(wave.yx*.31);
            bumps=.35*sin(wave+shift)*cos(wave.yx*.5+shift.yx);
        }
        slope=float2(cs*bumps.x-sn*bumps.y,sn*bumps.x+cs*bumps.y)*resolved;
    }
    float3 relief=normal+(t*slope.x+b*slope.y)*(mapped?finishPattern.y:0);
    [branch] if((code&128u)!=0) {
        float3 local=finishNormalMap.Sample(finishSampler,v.uv).rgb*2-1;
        relief=normal*max(local.z,.045)+t*local.x+b*local.y+(relief-normal);
    }
    if(code>=16&&!mapped)gate=0;
    float3 n=FinishUnit(relief);
    float3 tangent=FinishUnit(u-n*dot(n,u)),bitangent=cross(n,tangent);
    float nv=saturate(dot(n,view)),nl=saturate(dot(n,l)),nh=saturate(dot(n,h));
    float fresnel=FinishFifth(1-saturate(dot(h,view)));
    float grazing=FinishFifth(1-nv);
    float3 reflection=reflect(-view,n);
    float environment=fill*FinishStudio(reflection,rough);
    float3 ndx=ddx(n),ndy=ddy(n);
    float variance=min(.065,.22*(dot(ndx,ndx)+dot(ndy,ndy)));
    float a=max(.048,rough*rough);
    float stretch=(mode==2||mode==3)&&mapped?1+3.5*character:1;
    float2 width=float2(a*stretch,a/stretch);
    width=clamp(sqrt(width*width+.0018+variance),.042,1);
    float spec=FinishGGX(n,tangent,bitangent,l,view,h,width);
    float3 energy=0,body=radiance;
    float coatWidth=sqrt(.0032+.048*rough*rough+min(variance,.01));
    float top=FinishCoat(normal,l,view,h,coatWidth);
    [branch] if(mode==1) {
        // Dielectric to coloured metal. The base reflection is taken from
        // the paint, leaving the artist highlight tint separately editable.
        float3 f0=lerp(.052,lerp(.22,1,saturate(baseColor)),character);
        float3 f=lerp(f0,1,fresnel);
        energy=dye*(f*spec*1.85+environment*lerp(f0,1,grazing));
    } else if(mode==2) {
        float3 metal=lerp(.48,1,saturate(baseColor));
        float brushed=exp2(-abs(dot(reflection,tangent))*7/(.45+rough));
        energy=dye*metal*(spec*(.74+.36*fresnel)+environment*(.68+.95*brushed+.54*grazing));
    } else if(mode==3) {
        // Charlie sheen for fibres plus an elongated, softer thread highlight.
        float inv=1/max(.11,rough*rough);
        float fuzz=(2+inv)*pow(max(1e-5,1-nh*nh),.5*inv)*.159155;
        float horizon=pow(1-nv,2.2);
        float thread=pow(saturate(1-abs(dot(h,tangent))),7+30*character);
        energy=dye*(.22*spec+.64*fuzz*nl+.38*thread*nl+
            environment*(.35+1.45*horizon)+(.08+.22*character)*horizon*(.34+.66*nl));
    } else if(mode==4) {
        // The clear outer interface uses the undisturbed interpolated normal.
        float beneath=FinishCoat(n,l,view,h,.32+.47*rough);
        energy=dye*((.32+.72*character)*beneath+environment*(.29+.7*character));
        energy+=lerp(dye,1,.55)*(.17+.72*fresnel)*top*(.55+.7*character);
    } else if(mode==5) {
        // Three-wavelength interference. Vary optical thickness with angle
        // inside the film and a small normal-incidence layer separation.
        float cosT=sqrt(.45+.55*nv*nv);
        float path=(320+1650*character)*cosT;
        float3 spectrum=.5+.5*cos(6.28318531*path/float3(650,530,445)+float3(.2,1.1,2.2));
        float3 iridescence=lerp(.055,1,spectrum*spectrum);
        energy=dye*iridescence*((.09+.38*fresnel)*spec+
            (.16+.32*(1-nv))*(.35+.65*nl)+environment*(.62+grazing));
    } else if(mode==6) {
        // Soft band boundaries with a pixel-width lower bound.
        float lambert=dot(n,l)*.5+.5;
        float steps=2+floor(4.999*character);
        float band=lambert*(steps-1)+.5;
        float aa=clamp(fwidth(band)+.23*rough,.015,.495);
        float ramp=(floor(band)+smoothstep(1-aa,1+aa,frac(band))-1+smoothstep(-aa,aa,frac(band)))/(steps-1);
        body=lerp(radiance,radiance*(.22+.42*fill+.67*saturate(ramp)),saturate(gain));
        float edge=.994-.057*rough;
        float blur=max(.0018,fwidth(nh)+.009*rough);
        energy=dye*(.52*smoothstep(edge-blur,edge+blur,nh)*nl+.042*saturate(ramp));
    } else if(mode==7) {
        float spark=FinishStars(grid,footprint,finishPattern.w,rough,character,finishMask.w);
        energy=dye*(spark*(.62+.38*nv)+.052*spec+environment*(.14+.50*grazing));
        if(!mapped)gate=0;
    } else {
        // Wrapped diffuse, tinted backscatter, and a narrow polished front.
        float wrap=.15+character*.84;
        float scatter=saturate((dot(n,l)+wrap)/(1+wrap));
        float transmitted=pow(saturate(dot(-l,view)),2.5)*(1-nl);
        body=lerp(radiance,radiance*(.64+.37*scatter+.1*fill),saturate(gain));
        energy=dye*((.085+.12*character)*scatter+.28*character*transmitted+
            environment*(.29+.58*grazing)+.078*spec+.105*(1-nv)*character);
    }
    energy+=coat*((.12+.62*fresnel)*top+fill*.26*FinishFifth(1-saturate(dot(normal,view))));
    // Roll off sharp metallic peaks before the 8-bit target saturates.
    // Preserve the ordinary low-energy slope and all original emissive data.
    float3 signal=gain*max(0,energy);
    float3 high=max(0,signal-1);
    signal=min(signal,1)+high/(1+.44*high);
    float3 weight=1-exp2(-1.442695*signal);
    float3 result=body+weight*(1-saturate(body));
    if(dot(view,view)<.5||dot(normal,normal)<.5)return radiance;
    return lerp(radiance,result,gate);
}
float4 Shade(Interpolated v, bool front, out float3 excess) {
    excess=0;
    float z=0;
    if (depthInfo.x>0.5) {
        z=ReadSceneDepth(v.p.xy);
        // Compare in the same projected coordinates as the game's camera.
        clip((depthInfo.y>0.5 ? v.p.z-z : z-v.p.z)+0.000015);
        // Only ground prints use this branch. Cull the part hanging over a
        // stair or ledge, measuring the gap along the actual hit normal.
        if (flags.x < -0.5 && fxInfo.z>0) {
            float dz=z-v.p.z;
            float4 sceneNdc=float4(2*v.p.x*depthInfo.z-1,1-2*v.p.y*depthInfo.w,z,1);
            float homogeneousW=dot(sceneNdc,uv3);
            clip(fxInfo.z*abs(homogeneousW)-abs(dz*fxInfo.x));
        }
    }
    if(flags.w>2.5) return EffectColor(v,z,excess);
    if(flags.y>2.5) return GearColor(v,front);
    float4 base = v.color;
    float4 texel=1;
    if (flags.y>0.5) {
        if (flags.x < -0.5) {
            texel=paint.Sample(linearClamp,v.uv);
            texel.rgb=saturate(texel.rgb/max(1e-6,texel.a));
        } else texel=paint.Sample(linearRepeat,v.uv);
        base *= float4(pow(saturate(texel.rgb),2.2),texel.a);
    }
    if (flags.w>0.5 && flags.w<1.5) clip(base.a-glowAndCutoff.w);
    float a = flags.w>1.5 ? saturate(base.a) : 1.0;
    clip(a - 0.001);
    float3 n = v.n * rsqrt(max(dot(v.n,v.n),0.00000001));
    if(!front) n = -n;
    float key = saturate(dot(n,normalize(float3(-.42,.79,.51))));
    float rim = saturate(dot(n,normalize(float3(.45,.35,-.82))));
    // 3/4 add a rim, 5/6 add a sweep. Keep the original unlit/lit bit.
    float lighting=flags.z>=5?flags.z-5:(flags.z>=3?flags.z-3:flags.z);
    float3 light = lerp(float3(1,1,1), float3(.55,.59,.68) + float3(.59,.55,.46)*key + float3(.05,.16,.21)*rim, lighting);
    float3 radiance=base.rgb*light+glowAndCutoff.rgb;
    if (flags.y>1.5) {
        // CharacterScroll samples the authored UV2 and colour-table emission.
        float3 flow=mask2.Sample(linearRepeat,v.scrollUV*uv0.xy+uv0.zw).rgb;
        radiance=base.rgb*light*.34 + glowAndCutoff.rgb*pow(saturate(flow),2.2);
    }
    [branch] if(finishColor.w>0)radiance=FinishSurface(v,n,base.rgb,texel,radiance);
    // Fixed author material. Alpha, cutoff and the depth decision above
    // stay on their ordinary path. Avoid a full white rim on saturated texels.
    [branch] if (flags.z>=5) {
        // Project UV0, not the animated scroll UV. Differentiate before wrapping
        // so a band straddling the seam has the same profile on both sides.
        float2 dx=ddx(v.uv),dy=ddy(v.uv);
        float area=abs(dx.x*dy.y-dx.y*dy.x);
        float travel=dot(v.uv,uv2.xy);
        float footprint=fwidth(travel);
        float distanceUV=abs(frac(travel-uv2.z+.5)-.5);
        float radius=max(uv1.w,footprint*.5);
        float band=(1-smoothstep(0,radius,distanceUV))*(uv1.w/radius);
        // Fade unresolved repeats to their mean. A collapsed UV face must
        // never flash as one solid patch, even inside an otherwise valid run.
        band=lerp(band,uv1.w,smoothstep(.35,1,footprint));
        if (area>1e-6*length(dx)*length(dy)) {
            float3 weight=1-exp2(-1.442695*max(uv1.rgb,0)*band);
            radiance+=weight*(1-saturate(radiance));
        }
    } else if (flags.z>=3) {
        float3 toEye=(finishColor.w>0&&uv3.w==0)?uv3.xyz:v.toEye;
        float len2=dot(toEye,toEye);
        float3 ray=toEye*rsqrt(max(len2,1e-10));
        float incidence=abs(dot(n,ray));
        float edge=pow(saturate(1-incidence),uv1.w);
        float3 weight=1-exp2(-1.442695*max(uv1.rgb,0)*edge);
        if (len2>1e-10 && dot(n,n)>.5) radiance+=weight*(1-saturate(radiance));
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
// The optional MRT follows the *same* texture sampling, alpha tests, game
// depth clip and opaque DSV test as the visible fragment. Alpha-blended
// surfaces reduce by nearest projected Z, independent of OIT draw order.
// Rejected depth is the identity of MIN (forward) or MAX (reversed).
float SurfaceZ(Interpolated v, float alpha) {
    float farZ=depthInfo.y>.5?0:1;
    if (flags.w>2.5 || flags.x<-.5) return farZ; // particles and prints
    bool hair=flags.y>2.5 && ((uint)fxInfo.x & (2048u|524288u))!=0;
    // Keep broad translucent shells. A hair card needs at least half
    // coverage before it may pull a distant background into focus.
    if (!(alpha>=(hair?.5:1.0/16.0))) return farZ;
    return v.p.z;
}
struct SurfaceSolid {
    float4 colour : SV_Target0;
    float z : SV_Target1;
};
SurfaceSolid OpaqueSurfacePS(Interpolated v, bool front : SV_IsFrontFace) {
    SurfaceSolid o;
    o.colour=PixelMain(v,front);
    o.z=SurfaceZ(v,o.colour.a);
    return o;
}
struct SurfaceOIT {
    float4 sum : SV_Target0;
    float reveal : SV_Target1;
    float z : SV_Target2;
};
SurfaceOIT TransparentSurfacePS(Interpolated v, bool front : SV_IsFrontFace) {
    Translucency lit=TransparentPS(v,front);
    SurfaceOIT o;
    o.sum=lit.sum;
    o.reveal=lit.reveal;
    o.z=SurfaceZ(v,lit.reveal);
    return o;
}
struct SurfaceLight {
    float4 sum : SV_Target0;
    float reveal : SV_Target1;
    float3 light : SV_Target2;
    float z : SV_Target3;
};
SurfaceLight LuminousSurfacePS(Interpolated v, bool front : SV_IsFrontFace) {
    Translucency lit=TransparentPS(v,front);
    SurfaceLight o;
    o.sum=lit.sum;
    o.reveal=lit.reveal;
    o.light=lit.light;
    o.z=SurfaceZ(v,lit.reveal);
    return o;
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
// The private composite is already straight-alpha and display encoded.
float4 PresentPS(float4 v : SV_POSITION) : SV_Target {
    return paint.Load(int3(v.xy,0));
}
float4 PresentSrgbPS(float4 v : SV_POSITION) : SV_Target {
    float4 c=paint.Load(int3(v.xy,0));
    float3 converted=lerp(c.rgb/12.92,pow((c.rgb+.055)/1.055,2.4),step(.04045,c.rgb));
    return float4(converted,c.a);
}
