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
    float4 PatternOrigin; // local periodic origin, horizontal shoreline width
    float4 Look; // scattering strength, tint saturation, shoreline depth, particle extinction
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
    float eta = underwater ? 1.333 : 1.0/1.333;
    float transmittedSin2 = eta*eta*(1-ndv*ndv);
    if (transmittedSin2>=1) return 1;
    float ct = sqrt(1-transmittedSin2);
    float rs = (eta*ndv-ct)/max(eta*ndv+ct,1e-5);
    float rp = (ndv-eta*ct)/max(ndv+eta*ct,1e-5);
    return 0.5*(rs*rs+rp*rp);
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
    float F = FresnelWater(saturate(dot(V,H)),false);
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

    // Reconstruct the visible terrain tangent plane. Vertical depth alone collapses
    // foam to a hairline against a cliff. This is the distance along the water plane
    // to its intersection with terrain, independent of terrain slope and camera pitch.
    float3 bottom = input.relative*(min(sceneZ,waterZ+500)/max(waterZ,0.01));
    float3 bottomDx = ddx(bottom), bottomDy = ddy(bottom);
    float3 bottomCross = cross(bottomDx,bottomDy);
    float normalLength2 = dot(bottomCross,bottomCross);
    float3 bottomNormal = bottomCross*rsqrt(max(normalLength2,1e-12));
    float bottomSlope = sqrt(saturate(1-pow(dot(bottomNormal,normalize(input.radial)),2)));
    float shoreDistance = abs(dot(bottomNormal,bottom-input.relative))/max(bottomSlope,0.025);
    // Reject sky silhouettes/depth discontinuities instead of projecting their
    // invented plane into an ocean-sized white patch. Flat seabeds use depth only.
    float bottomFootprint = max(length(ddx(input.relative)),length(ddy(input.relative)))
        *max(sceneZ/max(waterZ,0.01),1);
    float planeValid = hasBottom*smoothstep(0.06,0.18,bottomSlope)
        *(normalLength2>1e-12 ? 1 : 0)
        *(max(length(bottomDx),length(bottomDy))<max(0.2,bottomFootprint*12) ? 1 : 0)
        *(sceneZ-waterZ<450 ? 1 : 0);
    float contactDistance = lerp(bedDepth,min(bedDepth,shoreDistance),planeValid);
    float contact = underwater ? 1 : lerp(1,smoothstep(0,0.035,contactDistance),hasBottom);
    detail *= underwater ? 1 : lerp(0.55,1,smoothstep(0,Look.z,bedDepth));
    float3 N = normalize(input.normal-ToWorld(detail));
    if (dot(N,V)<0) N=-N;
    float ndv = saturate(dot(N,V));
    float3 normalView = mul(N,(float3x3)frame_.Environment.view_matrix);
    float2 refractUV = saturate(uv + normalView.xy * float2(1,-1)*Optics.z/frame_.Screen.resolution
        * saturate(thickness*0.5)*(1-ndv*0.5));
    // Do not pull a foreground hull, shoreline, or hand into the water image.
    float refractedZ = SceneDistance(refractUV);
    float refractionConfidence = saturate(1-abs(refractedZ-sceneZ)/max(0.5,(sceneZ-waterZ)*0.4));
    if (refractedZ<waterZ+0.05) refractionConfidence=0;
    refractUV=lerp(uv,refractUV,refractionConfidence);
    float3 background = SceneColor.SampleLevel(OceanSampler,uv,0).rgb;
    float3 refracted = SceneColor.SampleLevel(OceanSampler,refractUV,0).rgb;
    float F = FresnelWater(ndv,underwater);
    float3 reflectedDir = -reflect(V,N); reflectedDir.x=-reflectedDir.x;
    uint size, sizeY, levels;
    EnvironmentProbe.GetDimensions(0,size,sizeY,levels);
    float footprint = max(length(patternDx),length(patternDy));
    // Preserve unresolved normal variance as highlight width instead of sparkling/striping.
    float3 normalDx = ddx(N), normalDy = ddy(N);
    float normalVariance = 0.25*max(dot(normalDx,normalDx),dot(normalDy,normalDy));
    float baseRoughness2 = Optics.y*Optics.y+saturate(footprint*0.3)*Optics.x*Optics.x*0.35;
    float roughness = clamp(pow(baseRoughness2*baseRoughness2+min(normalVariance*0.2,0.04),0.25),0.045,0.6);
    float maxMip = max((float)levels-1,0);
    float3 reflection = EnvironmentProbe.SampleLevel(OceanSampler,reflectedDir,
        clamp(roughness*roughness*maxMip+frame_.Light.SkipIBLevels,0,maxMip)).rgb;
    float3 ambientDirection = normalize(input.radial); ambientDirection.x=-ambientDirection.x;
    float3 ambient = EnvironmentProbe.SampleLevel(OceanSampler,ambientDirection,maxMip).rgb;
    float3 L = normalize(-frame_.Light.directionalLightVec);
    float shadow = 1;
    [branch] if (WorldX.w>0.5) shadow = CalculateShadow(input.relative,1);
    float sun = saturate(dot(input.radial,L))*shadow;
    // Neutral extinction softens bright submerged rock without adding a new body
    // color. Keep all light return inside the established tint/scattering controls.
    float3 attenuation = Absorption.rgb+Look.w;
    float3 extinction = exp(-attenuation*(underwater ? 0 : thickness));
    float3 transmitted = extinction*(1-F);
    if (Appearance.w<0.5) transmitted=0;
    // FogColor is a display tint, not a luminous water albedo. Linearize it and use a
    // low scattering coefficient so depth reads as water instead of opaque cyan paint.
    float3 tint = pow(saturate(Appearance.rgb),2.2);
    tint = lerp(dot(tint,float3(.2126,.7152,.0722)).xxx,tint,Look.y);
    float3 diffuseLight = frame_.Light.directionalLightColor*(sun/3.14159265)+ambient*0.35;
    float3 scatter = tint*Look.x*(1-extinction)*(1-F)*diffuseLight;
#ifdef WATER_TEST_BODY_COLOR
    accum=float4(scatter,1);
    coverage=0;
    return;
#endif
    float3 radiance = reflection*F + (underwater ? 0 : scatter);
    if (Waves.w>0.5 && !underwater) radiance += SunGlint(N,V,L,roughness)*shadow;

    // Independent shallow wash and horizontal rock contact, expressed in metres.
    // A dense broken rim feeds a softer swash and residual lace; the outer band
    // advances/recedes without switching the entire shoreline on and off together.
    float wash = 0.5+0.5*sin(Mesh.w*(652*6.28318530718/4096)+swell.w*5+ripple.w*2);
    float reach = Look.z*(0.3+0.55*wash);
    float shallowWash = hasBottom*(1-smoothstep(reach,reach+Look.z*0.45,bedDepth));
    float rockReach = PatternOrigin.w*(0.55+0.45*wash);
    float rockWash = planeValid*(1-smoothstep(rockReach*0.55,rockReach,shoreDistance))
        *(1-smoothstep(6,12,bedDepth));
    float shore = max(shallowWash,rockWash);
    float crest = smoothstep(0.08,0.3,abs(Waves.x*Waves.y)*0.01)*smoothstep(0.3,0.65,input.crest);
    float foam = 0;
    [branch] if (!underwater && Waves.z>0.5 && shore+crest>0.002)
    {
        float4 cells = SampleDetail(input.pattern,2,float3(121,47,-88),patternDx,patternDy);
        float patches = smoothstep(-0.32,0.3,ripple.w+swell.w*0.45+capillary.w*0.4);
        float rim = max(hasBottom*(1-smoothstep(0.04,0.24,bedDepth)),
            planeValid*(1-smoothstep(0.08,0.4,shoreDistance))*(1-smoothstep(6,12,bedDepth)));
        // Fade subpixel holes into their average density, retaining foam in distant
        // views instead of aliasing it into a checkerboard or erasing it with mips.
        float resolvedPores = 1-smoothstep(0.025,0.13,footprint);
        float lace = 1-smoothstep(0.04,0.21,abs(cells.w+capillary.w*0.3));
        float pores = lerp(0.72,lerp(0.25,1,lace),resolvedPores);
        float mass = rim*(1.4+patches*0.65)+shore*(0.18+patches*1.1)+crest*patches*0.75;
        foam = (1-exp(-mass*Optics.w*2.2))*lerp(pores,0.95,rim*0.65);
    }
#ifdef WATER_TEST_STABILITY
    accum=float4(N,foam);
    coverage=1;
    return;
#endif
    float3 foamColor = float3(0.86,0.88,0.85)*(frame_.Light.directionalLightColor*sun/3.14159265+ambient*0.7);
#ifdef WATER_TEST_FOAM
    accum=float4(foam*contact,shoreDistance,bedDepth,1);
    coverage=0;
    return;
#endif
    radiance = lerp(radiance,foamColor,foam);
    transmitted *= 1-foam;
    // Fade the optical layer into submerged terrain over centimetres instead of a hard cutout.
    radiance *= contact;
    transmitted = lerp(1,transmitted,contact);

    // Premultiplied contribution to the engine's weighted OIT. Leave scalar transmission to
    // the OIT resolve and include only chromatic absorption/refraction differences here.
    float scalarTransmission = min(transmitted.r,min(transmitted.g,transmitted.b));
    // Limit the scalar part to what the refracted image can actually contribute.
    // Clamping negative RGB after composition otherwise leaves bright edge halos.
    float3 refractedTransmission = transmitted*refracted;
    float3 availableTransmission = (refractedTransmission+0.00001)/(background+0.00001);
    scalarTransmission = min(scalarTransmission,min(availableTransmission.r,min(availableTransmission.g,availableTransmission.b)));
    float alpha = max(0.001,1-scalarTransmission);
    scalarTransmission=1-alpha;
    float3 color = Fog(radiance/alpha,waterDistance)*alpha
        + max(refractedTransmission-scalarTransmission*background,0);
    float linearZ = -waterZ;
    float weight = clamp(pow(abs((1+(linearZ+3)/200)*alpha),32),0.01,1);
    // The engine resolve divides by max(accum.a, 1e-3); honor that floor at contact.
    weight=max(weight,0.001/alpha);
    accum = float4(color,alpha)*weight;
    coverage = alpha;
}

