#include <Frame.hlsli>
#include <Lighting/Fog.hlsli>
#include <Shadows/Csm.hlsli>
#include <Math/Color.hlsli>
#define discard return float4(0,0,0,1)
#define clip(x) if ((x) < 0) return float4(0,0,0,1)
#include <Transparent/Atmosphere/AtmosphereCommon.hlsli>
#undef clip
#undef discard
#include "Noise.hlsli"
#include "HullLighting.hlsli"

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
    float4 Look;
    float4 Sealed; // x: sealed grids bound, y: atmosphere bound, z: atmosphere integration steps
    float4 AtmosphereParams; // x: distance (m) where water starts receiving haze, y: ramp length (m); engine: 1000, 1000
    float4 HullOrigin;
    float4 HullA;
    float4 HullB;
};
Texture2D<float4> SceneColor : register(t20);
Texture2D<float> SceneDepth : register(t21);
TextureCube<float4> EnvironmentProbe : register(t22);
Texture3D<float4> SurfaceNoise : register(t23);
struct SealedGrid
{
    float4 Row0, Row1, Row2;
    int4 Min;
    int4 Size;
};
StructuredBuffer<SealedGrid> SealedGrids : register(t24);
ByteAddressBuffer SealedBits : register(t25);
Texture2D<float4> HullField : register(t26);
Texture2D<float4> HullFlow : register(t27);
SamplerState OceanSampler : register(s12);
SamplerState DetailSampler : register(s13);

bool InSealedCell(float3 relative)
{
    uint count = (uint)Sealed.x;
    float4 p = float4(relative, 1);
    [loop] for (uint i = 0; i < count; i++)
    {
        SealedGrid g = SealedGrids[i];
        float3 local = float3(dot(g.Row0, p), dot(g.Row1, p), dot(g.Row2, p));
        int3 cell = (int3)floor(local + 0.5) - g.Min.xyz;
        if (any(cell < 0) || any(cell >= g.Size.xyz)) continue;
        uint index = (uint)((cell.x * g.Size.y + cell.y) * g.Size.z + cell.z);
        uint word = SealedBits.Load((g.Min.w + (int)(index >> 5)) * 4);
        if (word & (1u << (index & 31))) return true;
    }
    return false;
}

float3 ToWorld(float3 p) { return WorldX.xyz*p.x + WorldY.xyz*p.y + WorldZ.xyz*p.z; }
float3 ToLocal(float3 p) { return float3(dot(WorldX.xyz,p),dot(WorldY.xyz,p),dot(WorldZ.xyz,p)); }

struct OceanVertex
{
    float4 position : SV_Position;
    float3 relative : TEXCOORD0;
    float3 surfaceDelta : TEXCOORD1;
    float height : TEXCOORD2;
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
    float radialSpacing = (OriginRadius.w*theta+Mesh.z)*(exp(AxisALog.w/Mesh.x)-1);
    float angularSpacing = OriginRadius.w*abs(st)*(6.28318530718/Mesh.y);
    float waveSpacing = max(radialSpacing,angularSpacing)*abs(Waves.y)*0.01;
    float geometryWave = 1-smoothstep(0.08,0.3,waveSpacing);
    float height = noise.x*Waves.x*geometryWave + dot(radial,Tide.xyz)*Tide.w;
    float sinHalf = sin(theta*0.5);
    float3 delta = (UpAngle.xyz*(-2*sinHalf*sinHalf)+tangent*st)*OriginRadius.w;
    OceanVertex output;
    output.relative = OriginRadius.xyz+ToWorld(delta+radial*height);
    output.position = mul(float4(output.relative,1),frame_.Environment.view_projection_matrix);
    output.surfaceDelta = delta;
    output.height = height;
    return output;
}

float4 SampleDetail(float3 p, float frequency, float3 drift, float3 dx, float3 dy)
{
    return SurfaceNoise.SampleGrad(DetailSampler,p*frequency+drift*(Mesh.w/4096),dx*frequency,dy*frequency)*float4(2,2,2,1);
}

float SceneDistance(float2 uv)
{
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

// Periodic cellular bubble films. Frequencies 4 and 12 both retain continuity when PatternOrigin wraps by 256 m.
float2 FoamCellHash(float2 cell)
{
    cell=cell-floor(cell/1024)*1024;
    return frac(sin(float2(dot(cell,float2(127.1,311.7)),dot(cell,float2(269.5,183.3))))*43758.5453);
}
float3 FoamCells(float2 p)
{
    float2 cell=floor(p),part=frac(p),nearest=0;
    float first=10,second=10;
    [unroll] for(int y=-1;y<=1;y++) [unroll] for(int x=-1;x<=1;x++)
    {
        float2 offset=float2(x,y);
        float2 delta=offset+.16+.68*FoamCellHash(cell+offset)-part;
        float d=dot(delta,delta);
        if(d<first) { second=first;first=d;nearest=delta; } else second=min(second,d);
    }
    return float3(sqrt(second)-sqrt(first),nearest);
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

// Two entry points share this body. The transparent-pass version writes the engine's weighted-transparency targets.
// The early-pass version (WATER_EARLY_PASS) writes premultiplied colour straight into the lit scene, with depth, before
// the engine's atmosphere and cloud passes, so those draw over the water exactly as they do over land.
// AtmosphereParams.z splits the water by view depth between the two passes; .w is 0 (no split), 1 (transparent pass,
// nearer water only) or 2 (early pass, farther water only).
#ifdef WATER_EARLY_PASS
// Beyond the split the water is deep and opaque: no scene depth or scene colour is read, so the pass needs no copies
#define WATER_DEEP 1
void OceanPS(OceanVertex input, out float4 accum : SV_Target0)
{
    float4 coverage = 0;
#else
void OceanPS(OceanVertex input, out float4 accum : SV_Target0, out float4 coverage : SV_Target1)
{
#endif
    float3 V = normalize(-input.relative);
    bool underwater = Absorption.w>0.5;
    float3 geometricRadial = ToWorld(normalize(UpAngle.xyz+input.surfaceDelta/OriginRadius.w));
    if (!underwater) clip(dot(geometricRadial,V)+0.002);
    float waterZ = abs(mul(float4(input.relative,1),frame_.Environment.view_matrix).z);
#ifdef WATER_EARLY_PASS
    if (waterZ<AtmosphereParams.z) discard;
#else
    if (AtmosphereParams.w>0.5 && waterZ>=AtmosphereParams.z) discard;
#endif
    [branch] if (Sealed.x>0.5 && InSealedCell(input.relative)) discard;
    float3 delta = input.surfaceDelta;
    if (frame_.Environment.projection_matrix[3][3]==0)
    {
        float3 cameraDelta = -ToLocal(OriginRadius.xyz);
        float3 ray = ToLocal(-V);
        float b = dot(UpAngle.xyz*OriginRadius.w+cameraDelta,ray);
        float c = dot(cameraDelta,cameraDelta)+2*OriginRadius.w*dot(UpAngle.xyz,cameraDelta)
            -input.height*(2*OriginRadius.w+input.height);
        float discriminant = b*b-c;
        float root = sqrt(max(0,discriminant));
        float distance = c<0 ? -b+root : c/max(-b+root,0.0001);
        if (discriminant>=0 && (b<0 || c<0)) delta = cameraDelta+ray*distance;
    }
    float3 radialLocal = normalize(UpAngle.xyz+delta/OriginRadius.w);
    float radiusError = (2*OriginRadius.w*dot(UpAngle.xyz,delta)+dot(delta,delta))
        /(length(UpAngle.xyz*OriginRadius.w+delta)+OriginRadius.w);
    delta -= radialLocal*radiusError;
    float3 radial = ToWorld(radialLocal);
    float3 pattern = PatternOrigin.xyz+delta;
    float3 local = UpAngle.xyz*OriginRadius.w+delta;
    float3 patternDx = ddx(pattern), patternDy = ddy(pattern);
    float footprint = max(length(patternDx),length(patternDy));
    float resolvedWave = 1-smoothstep(0.12,0.65,footprint*abs(Waves.y)*0.01);
    float4 wave = 0;
    [branch] if (abs(Waves.x)>0.0001 && resolvedWave>0)
        wave = WaterNoise((local+AxisBTime.w)*Waves.y);
    float3 macroGradient = wave.yzw*(Waves.x*Waves.y*resolvedWave)+Tide.xyz*(Tide.w/OriginRadius.w);
    macroGradient -= radialLocal*dot(radialLocal,macroGradient);
    float4 swell = SampleDetail(pattern,1.0/64,float3(93,23,-64),patternDx,patternDy);
    float4 ripple = SampleDetail(pattern,3.0/64,float3(-147,51,96),patternDx,patternDy);
    float4 capillary = SampleDetail(pattern,1.0/8,float3(231,-82,173),patternDx,patternDy);
    float3 detail = (swell.xyz*0.7+ripple.xyz*0.42+capillary.xyz*0.18)*Optics.x;
    detail -= radialLocal*dot(radialLocal,detail);
    float waterDistance = length(input.relative);
    float2 uv = input.position.xy/frame_.Screen.resolution;
#ifdef WATER_DEEP
    float sceneZ = 1000000;
#else
    float sceneZ = SceneDistance(uv);
#endif
    float rayThickness = max(0,(sceneZ-waterZ)*waterDistance/max(waterZ,0.01));
    float thickness = min(rayThickness,250);
    float bedDepth = rayThickness*saturate(dot(radial,V));
    float hasBottom = sceneZ<999999 ? 1 : 0;

    float3 bottom = input.relative*(min(sceneZ,waterZ+500)/max(waterZ,0.01));
    float3 bottomDx = ddx(bottom), bottomDy = ddy(bottom);
    float3 bottomCross = cross(bottomDx,bottomDy);
    float normalLength2 = dot(bottomCross,bottomCross);
    float3 bottomNormal = bottomCross*rsqrt(max(normalLength2,1e-12));
    float bottomSlope = sqrt(saturate(1-pow(dot(bottomNormal,radial),2)));
    float shoreDistance = abs(dot(bottomNormal,bottom-input.relative))/max(bottomSlope,0.025);
    float bottomFootprint = max(length(ddx(input.relative)),length(ddy(input.relative)))
        *max(sceneZ/max(waterZ,0.01),1);
    float planeValid = hasBottom*smoothstep(0.06,0.18,bottomSlope)
        *(normalLength2>1e-12 ? 1 : 0)
        *(max(length(bottomDx),length(bottomDy))<max(0.2,bottomFootprint*12) ? 1 : 0)
        *(sceneZ-waterZ<450 ? 1 : 0);
    float contactDistance = lerp(bedDepth,min(bedDepth,shoreDistance),planeValid);
    float contact = underwater ? 1 : lerp(1,smoothstep(0,0.035,contactDistance),hasBottom);
    detail *= underwater ? 1 : lerp(0.55,1,smoothstep(0,Look.z,bedDepth));
    float4 hull = 0;
    float4 hullFlow = 0;
    float foamAge = 0;
    [branch] if (HullA.w > .5 && !underwater)
    {
        float3 relative = input.relative - HullOrigin.xyz;
        float2 fieldUV = float2(dot(relative,HullA.xyz),-dot(relative,HullB.xyz))*HullOrigin.w+.5;
        if (all(fieldUV>0) && all(fieldUV<1))
        {
            hull = HullField.SampleLevel(OceanSampler,fieldUV,0);
            hullFlow = HullFlow.SampleLevel(OceanSampler,fieldUV,0)/max(hull.z,.001);
            foamAge = clamp(hull.w/max(hull.z,.001),0,20);
        }
        float3 gradientWorld = HullA.xyz*hull.x+HullB.xyz*hull.y;
        detail += ToLocal(gradientWorld);
    }
    float3 N = ToWorld(normalize(radialLocal-macroGradient-detail));
    if (dot(N,V)<0) N=-N;
    float ndv = saturate(dot(N,V));
    float3 normalView = mul(N,(float3x3)frame_.Environment.view_matrix);
#ifdef WATER_DEEP
    float3 background = 0, refracted = 0;
#else
    float2 refractUV = saturate(uv + normalView.xy * float2(1,-1)*Optics.z/frame_.Screen.resolution
        * saturate(thickness*0.5)*(1-ndv*0.5));
    float refractedZ = SceneDistance(refractUV);
    float refractionConfidence = saturate(1-abs(refractedZ-sceneZ)/max(0.5,(sceneZ-waterZ)*0.4));
    if (refractedZ<waterZ+0.05) refractionConfidence=0;
    refractUV=lerp(uv,refractUV,refractionConfidence);
    float3 background = SceneColor.SampleLevel(OceanSampler,uv,0).rgb;
    float3 refracted = SceneColor.SampleLevel(OceanSampler,refractUV,0).rgb;
#endif
    float F = FresnelWater(ndv,underwater);
    float3 reflectedDir = -reflect(V,N); reflectedDir.x=-reflectedDir.x;
    uint size, sizeY, levels;
    EnvironmentProbe.GetDimensions(0,size,sizeY,levels);
    float3 normalDx = ddx(N), normalDy = ddy(N);
    float normalVariance = 0.25*max(dot(normalDx,normalDx),dot(normalDy,normalDy));
    float lostWaveVariance = (1-resolvedWave*resolvedWave)*pow(Waves.x*Waves.y*0.01,2)*0.35;
    float baseRoughness2 = Optics.y*Optics.y+saturate(footprint*0.3)*Optics.x*Optics.x*0.35+lostWaveVariance
        +saturate(hull.z)*.025;
    float roughness = clamp(pow(baseRoughness2*baseRoughness2+min(normalVariance*0.2,0.04),0.25),0.045,0.6);
    float maxMip = max((float)levels-1,0);
    float3 reflection = EnvironmentProbe.SampleLevel(OceanSampler,reflectedDir,
        clamp(roughness*roughness*maxMip+frame_.Light.SkipIBLevels,0,maxMip)).rgb;
    float3 ambientDirection = radial; ambientDirection.x=-ambientDirection.x;
    float3 ambient = EnvironmentProbe.SampleLevel(OceanSampler,ambientDirection,maxMip).rgb;
    float3 L = normalize(-frame_.Light.directionalLightVec);
    float shadow = 1;
    [branch] if (WorldX.w>0.5) shadow = CalculateShadow(input.relative,1);
    float sun = saturate(dot(radial,L))*shadow;
    float3 attenuation = Absorption.rgb+Look.w;
    float3 extinction = exp(-attenuation*(underwater ? 0 : thickness));
    float3 transmitted = extinction*(1-F);
    if (Appearance.w<0.5) transmitted=0;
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

    float wash = 0.5+0.5*sin(Mesh.w*(652*6.28318530718/4096)+swell.w*5+ripple.w*2);
    float reach = Look.z*(0.3+0.55*wash);
    float shallowWash = hasBottom*(1-smoothstep(reach,reach+Look.z*0.45,bedDepth));
    float rockReach = PatternOrigin.w*(0.55+0.45*wash);
    float rockWash = planeValid*(1-smoothstep(rockReach*0.55,rockReach,shoreDistance))
        *(1-smoothstep(6,12,bedDepth));
    float shore = max(shallowWash,rockWash);
    float crest = smoothstep(0.08,0.3,abs(Waves.x*Waves.y)*0.01)
        *lerp(0.018,smoothstep(0.3,0.65,wave.x),resolvedWave);
    float foam = 0;
    float wakeFoam = 0;
    float wetFoam = exp(-foamAge*.32);
    float3 foamNormal = radial;
    float bubbleRelief = 0;
    float3 flowWorld=HullA.xyz*hullFlow.x+HullB.xyz*hullFlow.y;
    flowWorld*=min(1,4/max(length(flowWorld),.001));
    float3 along=ToLocal(HullA.xyz*hullFlow.z+HullB.xyz*hullFlow.w);
    along*=rsqrt(max(dot(along,along),.001));
    float3 foamPattern=pattern-ToLocal(flowWorld)*(foamAge*.55);
    float3 foamDx=ddx(foamPattern),foamDy=ddy(foamPattern);
    [branch] if (!underwater && ((Waves.z>0.5 && shore+crest>0.002) || hull.z>0.002))
    {
        float4 cells = SampleDetail(pattern,2,float3(121,47,-88),patternDx,patternDy);
        float patches = smoothstep(-0.32,0.3,ripple.w+swell.w*0.45+capillary.w*0.4);
        float rim = max(hasBottom*(1-smoothstep(0.04,0.24,bedDepth)),
            planeValid*(1-smoothstep(0.08,0.4,shoreDistance))*(1-smoothstep(6,12,bedDepth)));
        float resolvedPores = 1-smoothstep(0.025,0.13,footprint);
        float lace = 1-smoothstep(0.04,0.21,abs(cells.w+capillary.w*0.3));
        float pores = lerp(0.72,lerp(0.25,1,lace),resolvedPores);
        float mass = Waves.z>.5 ? rim*(1.4+patches*0.65)+shore*(0.18+patches*1.1)+crest*patches*0.75 : 0;
        foam = (1-exp(-mass*Optics.w*2.2))*lerp(pores,0.95,rim*0.65);
        [branch] if (hull.z>.002)
        {
            // Planet-anchored, seamless texture coordinates with bounded local advection. No rotating world origin
            // or unrelated global foam scrolling; neighbouring parcels blend their age and velocity continuously.
            // The noise volume contains eight cells per repeat: these are 8 m rafts with 2 m broken filaments.
            // Both frequencies also preserve the 256 m floating-origin wrap.
            float4 broad=SampleDetail(foamPattern,1.0/64,0,foamDx,foamDy);
            float4 filaments=SampleDetail(foamPattern+along*(broad.w*1.2),1.0/16,0,foamDx,foamDy);
            float4 stretched=SampleDetail(foamPattern+along*1.4,1.0/16,0,foamDx,foamDy);
            float braid=filaments.w*.65+stretched.w*.35+broad.w*.5;
            float rafts=smoothstep(-.22,.27,braid);
            // Young churn has tight bubbles; older foam drains into larger, thin-edged cells with open water gaps.
            float3 normalAxes=abs(radialLocal);
            float3 planeA=normalAxes.y>=max(normalAxes.x,normalAxes.z) ? float3(1,0,0)
                : normalAxes.x>=normalAxes.z ? float3(0,1,0) : float3(1,0,0);
            float3 planeB=normalAxes.z>max(normalAxes.x,normalAxes.y) ? float3(0,1,0) : float3(0,0,1);
            float2 cellsUV=float2(dot(foamPattern,planeA),dot(foamPattern,planeB));
            float resolved=1-smoothstep(.015,.10,max(length(foamDx),length(foamDy)));
            float3 bubbles=0;
            float walls=.6;
            [branch] if(resolved>.001)
            {
                float3 largeCells=FoamCells(cellsUV*4),smallCells=FoamCells(cellsUV*12);
                bubbles=lerp(largeCells,smallCells,wetFoam*.75);
                walls=1-smoothstep(.025,.13,bubbles.x);
            }
            float cellular=lerp(.62,lerp(.12,.98,walls),resolved);
            float raftMass=hull.z*(.035+pow(rafts,1.6)*2.0);
            wakeFoam=(1-exp(-raftMass*1.7))*lerp(cellular,.9,wetFoam*.3);
            foam=1-(1-foam)*(1-wakeFoam);
            float3 bubbleSlope=planeA*bubbles.y+planeB*bubbles.z;
            bubbleSlope-=radialLocal*dot(radialLocal,bubbleSlope);
            foamNormal=ToWorld(normalize(radialLocal-bubbleSlope*.12*resolved));
            bubbleRelief=lerp(.96,1.04,walls);
        }
    }
#ifdef WATER_TEST_STABILITY
    accum=float4(N,foam);
    coverage=1;
    return;
#endif
    float3 foamColor = float3(0.86,0.88,0.85)*(frame_.Light.directionalLightColor*sun/3.14159265+ambient*0.7);
    [branch] if(wakeFoam>.001)
    {
        float foamSun=saturate(dot(foamNormal,L))*shadow;
        float3 foamIncident=frame_.Light.directionalLightColor*foamSun/3.14159265
            +ambient*(.72*max(0,frame_.Light.ambientDiffuseFactor));
        float3 litFoam=float3(.91,.94,.91)*HullDiffuseLight(foamIncident)*bubbleRelief;
        litFoam+=SunGlint(foamNormal,V,L,lerp(.55,.28,wetFoam))*shadow*wetFoam*.18;
        foamColor=lerp(foamColor,litFoam,saturate(wakeFoam/max(foam,.001)));
        // Pale subsurface aeration under fresh churn, bounded by the same scene light as the rest of the water.
        radiance+=float3(.15,.23,.22)*diffuseLight*(1-exp(-hull.z*.32))*wetFoam*(1-foam);
    }
#ifdef WATER_TEST_FOAM
    accum=float4(foam*contact,shoreDistance,bedDepth,1);
    coverage=0;
    return;
#endif
    radiance = lerp(radiance,foamColor,foam);
    transmitted *= 1-foam;
    radiance *= contact;
    transmitted = lerp(1,transmitted,contact);

    float scalarTransmission = min(transmitted.r,min(transmitted.g,transmitted.b));
    float3 refractedTransmission = transmitted*refracted;
    float3 availableTransmission = (refractedTransmission+0.00001)/(background+0.00001);
    scalarTransmission = min(scalarTransmission,min(availableTransmission.r,min(availableTransmission.g,availableTransmission.b)));
    float alpha = max(0.001,1-scalarTransmission);
#ifdef WATER_DEEP
    alpha = 1;
#endif
    scalarTransmission=1-alpha;
    float3 color = Fog(radiance/alpha,waterDistance)*alpha
        + max(refractedTransmission-scalarTransmission*background,0);
    [branch] if (Sealed.y>0.5 && !underwater)
    {
        // The engine's integral hazes ground from 1 km out and ramps to full over the next kilometre. Only its clip and
        // ramp read the depth argument, so remapping it moves that window for water without touching the scattering.
        float atmosphereDepth = 1000+(waterZ-AtmosphereParams.x)*(1000/max(AtmosphereParams.y,1));
        color += ComputeAtmosphere(V,input.relative,frame_.Light.directionalLightVec,atmosphereDepth,input.position.z,(int)Sealed.z).rgb*alpha;
    }
#ifdef WATER_EARLY_PASS
    // Premultiplied over the lit scene (ONE, INV_SRC_ALPHA): what the transparency resolve gives a single layer
    accum = float4(color,alpha);
#else
    float linearZ = -waterZ;
    float weight = clamp(pow(abs((1+(linearZ+3)/200)*alpha),32),0.01,1);
    weight=max(weight,0.001/alpha);
    accum = float4(color,alpha)*weight;
    coverage = alpha;
#endif
}
