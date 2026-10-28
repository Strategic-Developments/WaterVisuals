#include <Frame.hlsli>
#include <Lighting/Fog.hlsli>
#include <Shadows/Csm.hlsli>

// One bounded world-space history feeds both the surface interaction field and airborne spray.
struct Parcel { float4 PositionAge, AlongLength, UpWidth, DriftLife, Properties; };
StructuredBuffer<Parcel> Parcels : register(t26);
Texture2D<float> HullDepth : register(t21);
TextureCube<float4> HullEnvironment : register(t22);
SamplerState HullSampler : register(s12);
cbuffer Hull : register(b6)
{
    float4 FieldOriginSpan; // camera-relative world origin and metres across the square field
    float4 FieldA;
    float4 FieldB;
    float4 HullOptions; // wake strength, spray strength, shadows available, unused
};

float2 Corner(uint vertex)
{
    uint i = vertex == 3 ? 0 : vertex == 4 ? 2 : vertex == 5 ? 3 : vertex;
    return float2(i == 1 || i == 2 ? 1 : -1, i >= 2 ? 1 : -1);
}
float Hash(float2 v) { return frac(sin(dot(v,float2(127.1,311.7)))*43758.5453); }
float Noise(float2 p)
{
    float2 cell=floor(p),f=frac(p); f=f*f*(3-2*f);
    return lerp(lerp(Hash(cell),Hash(cell+float2(1,0)),f.x),lerp(Hash(cell+float2(0,1)),Hash(cell+1),f.x),f.y);
}
float Turbulence(float2 p)
{
    return Noise(p)*.55+Noise(p*2.07+11)*.28+Noise(p*4.13-7)*.17;
}
struct FieldVertex
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    nointerpolation float4 life : TEXCOORD1;
    nointerpolation float4 shape : TEXCOORD2;
    nointerpolation float2 slope : TEXCOORD3;
};
FieldVertex FieldVS(uint vertex : SV_VertexID,uint instance : SV_InstanceID)
{
    Parcel p=Parcels[instance]; float age=p.PositionAge.w,kind=p.Properties.x;
    float2 uv=Corner(vertex);
    float3 along=p.AlongLength.xyz,side=normalize(cross(p.UpWidth.xyz,along));
    float growth=kind>1.5 ? 1+age*2.2 : 1+age*.24;
    float length=p.AlongLength.w*(1+age*.15),width=p.UpWidth.w*growth;
    if(kind>1.5) length=width;
    float3 relative=p.PositionAge.xyz+p.DriftLife.xyz*age+along*uv.x*length+side*uv.y*width;
    float2 plane=float2(dot(relative,FieldA.xyz),dot(relative,FieldB.xyz));
    FieldVertex o;
    o.position=float4(plane*2/FieldOriginSpan.w,0,1); o.uv=uv;
    o.life=float4(age,p.DriftLife.w,p.Properties.y,p.Properties.z);
    o.shape=float4(kind,length,width,growth);
    o.slope=float2(dot(side,FieldA.xyz),dot(side,FieldB.xyz));
    return o;
}
float4 FieldPS(FieldVertex i) : SV_Target0
{
    float age=i.life.x,progress=saturate(age/i.life.y);
    float fade=smoothstep(0,.12,age+.03)*pow(1-progress,1.5)*i.life.z*HullOptions.x;
    float2 p=i.uv*float2(i.shape.y,i.shape.z);
    float2 flow=p*.65+float2(i.life.w,age*.24);
    float fold=Turbulence(flow+float2(Noise(flow*.7+age*.12),Noise(flow*.8-age*.1))*1.4);
    float edge=exp(-dot(i.uv*float2(1.6,1.8),i.uv*float2(1.6,1.8))*1.5)
        *(1-smoothstep(.72,1,max(abs(i.uv.x),abs(i.uv.y))));
    float mass=edge*(.15+smoothstep(.29,.72,fold)*1.6)*fade;
    float height=0,slope=0;
    if(i.shape.x>.5 && i.shape.x<1.5)
    {
        // Dispersing flank wave: a smooth ridge with a following trough and broken aerated crest.
        float y=i.uv.y*3;
        height=cos(y*3)*exp(-y*y)*edge*.36*fade;
        slope=(-3*sin(y*3)-2*y*cos(y*3))*exp(-y*y)*edge*.36*fade*3/i.shape.z;
        mass*=smoothstep(.35,.72,fold)*.4;
    }
    else if(i.shape.x>1.5)
    {
        float r=length(i.uv);
        float ring=exp(-pow((r-.65)*10,2));
        mass=ring*(.2+fold)*fade*.75*(1-smoothstep(.85,1,r));
    }
    return float4(i.slope*slope,mass,height);
}

struct SprayVertex
{
    float4 position : SV_Position;
    float3 relative : TEXCOORD0;
    float2 uv : TEXCOORD1;
    nointerpolation float4 life : TEXCOORD2;
    nointerpolation float3 up : TEXCOORD3;
};
SprayVertex SprayVS(uint vertex : SV_VertexID,uint instance : SV_InstanceID)
{
    Parcel p=Parcels[instance]; float age=p.PositionAge.w;
    float3 up=p.UpWidth.xyz;
    float drag=(1-exp(-age*1.1))/1.1;
    float3 relative=p.PositionAge.xyz+p.DriftLife.xyz*drag-up*(.5*p.Properties.w*age*age);
    float height=dot(relative-p.PositionAge.xyz,up);
    float3 view=normalize(-relative);
    float3 right=abs(dot(view,up))>.98 ? frame_.Environment.inv_view_matrix[0].xyz : normalize(cross(view,up));
    float3 vertical=normalize(cross(right,view));
    float2 uv=Corner(vertex);
    float width=p.UpWidth.w*(1+age*2.5),length=p.AlongLength.w*(1+age*3.5);
    // Slightly stretched droplets become diffuse mist as they age; never use giant opaque splash cards.
    relative+=right*uv.x*width+vertical*uv.y*length;
    SprayVertex o; o.relative=relative;
    o.position=mul(float4(relative,1),frame_.Environment.view_projection_matrix);
    o.uv=uv; o.life=float4(age,p.DriftLife.w,p.Properties.y,height); o.up=up; return o;
}
void SprayPS(SprayVertex i,out float4 accum : SV_Target0,out float4 coverage : SV_Target1)
{
    clip(i.life.w+.1);
    float progress=saturate(i.life.x/i.life.y);
    float circle=dot(i.uv,i.uv); clip(1-circle);
    float waterZ=abs(mul(float4(i.relative,1),frame_.Environment.view_matrix).z);
    int2 pixel=(int2)i.position.xy;
    float sceneZ=min(1000000,abs(linearize_depth(HullDepth.Load(int3(pixel,0)),frame_.Environment.projection_matrix)));
    float soft=saturate((sceneZ-waterZ)/.35);
    float alpha=pow(saturate(1-circle),1.6)*pow(1-progress,1.3)*smoothstep(0,.06,i.life.x+.015)
        *i.life.z*soft*HullOptions.y*.72;
    clip(alpha-.002);
    float3 V=normalize(-i.relative),L=normalize(-frame_.Light.directionalLightVec);
    float3 sky=i.up;sky.x=-sky.x;
    float3 ambient=HullEnvironment.SampleLevel(HullSampler,sky,6).rgb;
    float shadow=HullOptions.z>.5 ? CalculateShadow(i.relative,1) : 1;
    float forward=pow(saturate(dot(-L,V)),8)*.6;
    float3 light=ambient*.65+frame_.Light.directionalLightColor*(.25+forward)*shadow;
    float bead=pow(saturate(1-length(i.uv-float2(-.25,.3))*2),8)*(1-progress)*2;
    float3 color=Fog(light*(float3(.88,.94,1)+bead),length(i.relative))*alpha;
    float weight=clamp(pow(abs((1+(-waterZ+3)/200)*alpha),32),.01,1);
    weight=max(weight,.001/max(alpha,.001));
    accum=float4(color,alpha)*weight; coverage=alpha;
}
