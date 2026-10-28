#include "Noise.hlsli"
StructuredBuffer<float4> Inputs : register(t0);
RWStructuredBuffer<float4> Outputs : register(u0);
[numthreads(64,1,1)]
void Main(uint3 id : SV_DispatchThreadID)
{
    uint count,stride; Inputs.GetDimensions(count,stride);
    if (id.x<count) Outputs[id.x]=WaterNoise(Inputs[id.x].xyz);
}
