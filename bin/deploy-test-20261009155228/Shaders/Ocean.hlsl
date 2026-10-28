#include <Frame.hlsli>
#include <Lighting/Fog.hlsli>
#include <Shadows/Csm.hlsli>
#include "Noise.hlsli"

// Matches OceanConstants exactly. Frame b0 is the engine's current render camera,
// including exposure, projection, weather fog and sunlight, rather than a stale mod camera.
cbuffer Ocean : register(b7)
{
    float4 OriginRadius;
    float4 UpAngle;
    float4 AxisALog;
    float4 AxisBTime;
    float4 WorldX;
    float4 WorldY;
    float4 WorldZ;
    float4 Waves;
    float4 Tide;
    float4 Appearance;
    float4 Optics;
    float4 Absorption;
    float4 Mesh;
    float4 PatternOrigin;
    float4 Look; // scattering strength, tint saturation, shoreline depth, reserved
};
Texture2D<float4> SceneColor : register(t20);
Texture2D<float> SceneDepth : register(t21);
TextureCube<float4> EnvironmentProbe : register(t22);
Texture3D<float4> SurfaceNoise : register(t23);
SamplerState OceanSampler : register(s12);
SamplerState DetailSampler : register(s13);

float3 ToWorld(float3 p) { return WorldX.xyz*p.x + WorldY.xyz*p.y + WorldZ.xyz*p.z; }

struct OceanVertex
{
    float4 position : SV_Position;
    float3 relative : TEXCOORD0;
    float3 local : TEXCOORD1;
    float3 normal : TEXCOORD2;
    float3 radial : TEXCOORD3;
    float crest : TEXCOORD4;
    float3 pattern : TEXCOORD5;
};

OceanVertex OceanVS(uint id : SV_VertexID)
{
    uint width = (uint)Mesh.y + 1;
    float ring = (id / width) / Mesh.x;
    float theta = Mesh.z * (exp(AxisALog.w * ring)-1) / OriginRadius.w;
    uint sector = id % width;
    float phi = sector == (uint)Mesh.y ? 0 : sector / Mesh.y * 6.28318530718;
    float st,ct,sp,cp;
    sincos(theta,st,ct); sincos(phi,sp,cp);
    float3 tangent = AxisALog.xyz*cp + AxisBTime.xyz*sp;
    float3 radial = UpAngle.xyz*ct + tangent*st;
    float3 local = radial*OriginRadius.w;
    float4 noise = WaterNoise((local+AxisBTime.w)*Waves.y);
    float height = noise.x*Waves.x + dot(radial,Tide.xyz)*Tide.w;
    float3 grad = noise.yzw*(Waves.x*Waves.y) + Tide.xyz*(Tide.w/OriginRadius.w);
    grad -= radial*dot(grad,radial);
    // Stable near the origin: cos(theta)-1 loses sub-metre precision on a planet.
    float sinHalf = sin(theta*0.5);
    float3 delta = (UpAngle.xyz*(-2*sinHalf*sinHalf)+tangent*st)*OriginRadius.w + radial*height;
    OceanVertex output;
    output.relative = OriginRadius.xyz+ToWorld(delta);
    output.position = mul(float4(output.relative,1),frame_.Environment.view_projection_matrix);
    output.local = local;
    output.normal = ToWorld(normalize(radial-grad));
    output.radial = ToWorld(radial);
    output.crest = noise.x;
    // All pattern periods divide 256 m. Keep fine detail precise on large planets,
    // and continuous when the camera-centered mesh moves across a period boundary.
    output.pattern = PatternOrigin.xyz + delta;
    return output;
}

float4 SampleDetail(float3 p, float frequency, float3 drift, float3 dx, float3 dy)
{
    // Integer drift vectors make the animation continuous across the 4096-second wrap.
    return SurfaceNoise.SampleGrad(DetailSampler,p*frequency+drift*(Mesh.w/4096),dx*frequency,dy*frequency)*float4(2,2,2,1);
}

float SceneDistance(float2 uv)
{
    // Interpolating reversed depth across a rock/sky edge invents a false shallow-water band.
    int2 pixel = clamp((int2)(uv*frame_.Screen.resolution),int2(0,0),(int2)frame_.Screen.resolution-1);
    float raw = SceneDepth.Load(int3(pixel,0));
    return min(1000000,abs(linearize_depth(raw,frame_.Environment.projection_matrix)));
}

float FresnelWater(float ndv, bool underwater)
{
    if (underwater && 1.333*1.333*(1-ndv*ndv)>1) return 1;
    return 0.02037 + (1-0.02037)*pow(1-ndv,5);
}

float3 SunGlint(float3 N,float3 V,float3 L,float roughness)
{
    float3 halfVector = L+V;
    float3 H = halfVector*rsqrt(max(dot(halfVector,halfVector),1e-8));
    float nl = saturate(dot(N,L)), nv = max(0.03,saturate(dot(N,V))), nh = saturate(dot(N,H));
    float a2 = pow(roughness,4);
    float denominator = nh*nh*(a2-1)+1;
    float D = a2 / max(3.14159265*denominator*denominator,1e-6);
    float Gv = 2*nv/(nv+sqrt(a2+(1-a2)*nv*nv));
    float Gl = 2*nl/max(nl+sqrt(a2+(1-a2)*nl*nl),1e-5);
    float G = Gv*Gl;
    float F = 0.02037+0.97963*pow(1-saturate(dot(V,H)),5);
    return min(30,D*G*F/(4*nv))*frame_.Light.directionalLightSpecularColor*frame_.Light.directionalLightSpecularFactor;
}

void OceanPS(OceanVertex input, out float4 accum : SV_Target0, out float4 coverage : SV_Target1)
{
    float3 V = normalize(-input.relative);
    bool underwater = Absorption.w>0.5;
    // Reject the far side of the spherical cap above water, without hiding its underside below water.
    if (!underwater) clip(dot(input.radial,V)+0.002);
    float3 radialLocal = normalize(input.local);
    float3 patternDx = ddx(input.pattern), patternDy = ddy(input.pattern);
    float4 swell = SampleDetail(input.pattern,1.0/64,float3(93,23,-64),patternDx,patternDy);
    float4 ripple = SampleDetail(input.pattern,3.0/64,float3(-147,51,96),patternDx,patternDy);
    float4 capillary = SampleDetail(input.pattern,1.0/8,float3(231,-82,173),patternDx,patternDy);
    float3 detail = (swell.xyz*0.7+ripple.xyz*0.42+capillary.xyz*0.18)*Optics.x;
    detail -= radialLocal*dot(radialLocal,detail);
    float waterDistance = length(input.relative);
    float waterZ = abs(mul(float4(input.relative,1),frame_.Environment.view_matrix).z);
    float2 uv = input.position.xy/frame_.Screen.resolution;
    float sceneZ = SceneDistance(uv);
    float rayThickness = max(0,(sceneZ-waterZ)*waterDistance/max(waterZ,0.01));
    float thickness = min(rayThickness,250);
    // Measure shallow water along the surface normal, not the camera ray. In particular,
    // do not clamp rayThickness before this: distant deep water must not turn into shore foam.
    float bedDepth = rayThickness*saturate(dot(normalize(input.radial),V));
    float hasBottom = sceneZ<999999 ? 1 : 0;
    float contact = underwater ? 1 : lerp(1,smoothstep(0,0.075,bedDepth),hasBottom);
    detail *= underwater ? 1 : lerp(0.55,1,smoothstep(0,Look.z,bedDepth));
    float3 N = normalize(input.normal-ToWorld(detail));
    if (dot(N,V)<0) N=-N;
    float ndv = saturate(dot(N,V));
    float3 normalView = mul(N,(float3x3)frame_.Environment.view_matrix);
    float2 refractUV = saturate(uv + normalView.xy * float2(1,-1)*Optics.z/frame_.Screen.resolution
        * saturate(thickness*0.5)*(1-ndv*0.5));
    // Do not pull a foreground hull, shoreline, or hand into the water image.
    if (SceneDistance(refractUV)<waterZ+0.05) refractUV=uv;
    float3 background = SceneColor.SampleLevel(OceanSampler,uv,0).rgb;
    float3 refracted = SceneColor.SampleLevel(OceanSampler,refractUV,0).rgb;
    float F = FresnelWater(ndv,underwater);
    float3 reflectedDir = -reflect(V,N); reflectedDir.x=-reflectedDir.x;
    uint size, sizeY, levels;
    EnvironmentProbe.GetDimensions(0,size,sizeY,levels);
    float footprint = max(length(patternDx),length(patternDy));
    // Preserve unresolved normal variance as highlight width instead of sparkling/striping.
    float roughness = clamp(sqrt(Optics.y*Optics.y+saturate(footprint*0.3)*Optics.x*Optics.x*0.35),0.045,0.6);
    float maxMip = max((float)levels-1,0);
    float3 reflection = EnvironmentProbe.SampleLevel(OceanSampler,reflectedDir,
        clamp(roughness*roughness*maxMip+frame_.Light.SkipIBLevels,0,maxMip)).rgb;
    float3 ambientDirection = normalize(input.radial); ambientDirection.x=-ambientDirection.x;
    float3 ambient = EnvironmentProbe.SampleLevel(OceanSampler,ambientDirection,maxMip).rgb;
    float3 L = normalize(-frame_.Light.directionalLightVec);
    float shadow = 1;
    [branch] if (WorldX.w>0.5) shadow = CalculateShadow(input.relative,1);
    float sun = saturate(dot(input.radial,L))*shadow;
    float3 extinction = exp(-Absorption.rgb*(underwater ? 0 : thickness));
    float3 transmitted = extinction*(1-F);
    if (Appearance.w<0.5) transmitted=0;
    // FogColor is a display tint, not a luminous water albedo. Linearize it and use a
    // low scattering coefficient so depth reads as water instead of opaque cyan paint.
    float3 tint = pow(saturate(Appearance.rgb),2.2);
    tint = lerp(dot(tint,float3(.2126,.7152,.0722)).xxx,tint,Look.y);
    float3 diffuseLight = frame_.Light.directionalLightColor*(sun/3.14159265)+ambient*0.35;
    float3 scatter = tint*(1-extinction)*(1-F)*diffuseLight*Look.x;
    float3 radiance = reflection*F + (underwater ? 0 : scatter);
    if (Waves.w>0.5 && !underwater) radiance += SunGlint(N,V,L,roughness)*shadow;

    // Broad irregular swash, then fine porous breakup. Calm open water should not carry
    // painted white islands: only shallow contact and genuinely steep crests generate foam.
    float wash = 0.5+0.5*sin(Mesh.w*(652*6.28318530718/4096)+swell.w*4+ripple.w);
    float reach = Look.z*(0.22+0.5*wash);
    float shore = hasBottom*(1-smoothstep(reach,reach+Look.z*0.4,bedDepth));
    float crest = smoothstep(0.08,0.3,abs(Waves.x*Waves.y)*0.01)*smoothstep(0.3,0.65,input.crest);
    float foam = 0;
    [branch] if (!underwater && Waves.z>0.5 && shore+crest>0.002)
    {
        float4 cells = SampleDetail(input.pattern,2,float3(121,47,-88),patternDx,patternDy);
        float patches = smoothstep(-0.25,0.32,swell.w*0.7+ripple.w+capillary.w*0.35);
        float pores = lerp(0.32,1,smoothstep(-0.18,0.18,cells.w));
        float edge = (1-smoothstep(0.025,0.16,bedDepth))*hasBottom;
        foam = saturate((shore*patches*1.6+edge*0.28+crest*patches)*Optics.w)*pores;
    }
    float3 foamColor = float3(0.82,0.84,0.81)*(frame_.Light.directionalLightColor*sun*0.5+ambient*0.55);
    radiance = lerp(radiance,foamColor,foam);
    transmitted *= 1-foam;
    // Fade the optical layer into submerged terrain over centimetres instead of a hard cutout.
    radiance *= contact;
    transmitted = lerp(1,transmitted,contact);

    // Premultiplied contribution to the engine's weighted OIT. Leave scalar transmission to
    // the OIT resolve and include only chromatic absorption/refraction differences here.
    float scalarTransmission = min(transmitted.r,min(transmitted.g,transmitted.b));
    float alpha = max(0.0001,1-scalarTransmission);
    float3 color = Fog(radiance/max(alpha,0.0001),waterDistance)*alpha
        + (transmitted-scalarTransmission)*background + transmitted*(refracted-background);
    color = max(color,0);
    float linearZ = -waterZ;
    float weight = clamp(pow(abs((1+(linearZ+3)/200)*alpha),32),0.01,1);
    accum = float4(color,alpha)*weight;
    coverage = alpha;
}
