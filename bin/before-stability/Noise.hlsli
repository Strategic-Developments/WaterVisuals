// Gradient table from the mod FastNoiseLite (MIT, Jordan Peck and contributors).
// The hash and amplitude intentionally match the CPU buoyancy sampler.
static const float3 WaterGradients[64] = {
    float3(0,1,1),
    float3(0,-1,1),
    float3(0,1,-1),
    float3(0,-1,-1),
    float3(1,0,1),
    float3(-1,0,1),
    float3(1,0,-1),
    float3(-1,0,-1),
    float3(1,1,0),
    float3(-1,1,0),
    float3(1,-1,0),
    float3(-1,-1,0),
    float3(0,1,1),
    float3(0,-1,1),
    float3(0,1,-1),
    float3(0,-1,-1),
    float3(1,0,1),
    float3(-1,0,1),
    float3(1,0,-1),
    float3(-1,0,-1),
    float3(1,1,0),
    float3(-1,1,0),
    float3(1,-1,0),
    float3(-1,-1,0),
    float3(0,1,1),
    float3(0,-1,1),
    float3(0,1,-1),
    float3(0,-1,-1),
    float3(1,0,1),
    float3(-1,0,1),
    float3(1,0,-1),
    float3(-1,0,-1),
    float3(1,1,0),
    float3(-1,1,0),
    float3(1,-1,0),
    float3(-1,-1,0),
    float3(0,1,1),
    float3(0,-1,1),
    float3(0,1,-1),
    float3(0,-1,-1),
    float3(1,0,1),
    float3(-1,0,1),
    float3(1,0,-1),
    float3(-1,0,-1),
    float3(1,1,0),
    float3(-1,1,0),
    float3(1,-1,0),
    float3(-1,-1,0),
    float3(0,1,1),
    float3(0,-1,1),
    float3(0,1,-1),
    float3(0,-1,-1),
    float3(1,0,1),
    float3(-1,0,1),
    float3(1,0,-1),
    float3(-1,0,-1),
    float3(1,1,0),
    float3(-1,1,0),
    float3(1,-1,0),
    float3(-1,-1,0),
    float3(1,1,0),
    float3(0,-1,1),
    float3(-1,1,0),
    float3(0,-1,-1),
};

float3 WaterGradient(int3 cell)
{
    int hash = ((cell.x * 501125321) ^ (cell.y * 1136930381) ^ (cell.z * 1720413743)) * 0x27d4eb2d;
    hash ^= hash >> 15;
    return WaterGradients[(hash & 252) >> 2];
}

// x = value, yzw = analytic derivative with respect to p (before the internal 0.01 scale).
float4 WaterNoise(float3 p)
{
    p *= 0.01;
    int3 baseCell = (int3)floor(p);
    float3 f = p - baseCell;
    float3 u = f*f*f*(f*(f*6-15)+10);
    float3 du = 30*f*f*(f-1)*(f-1);
    float4 result = 0;
    [unroll] for (int z=0; z<2; z++)
    [unroll] for (int y=0; y<2; y++)
    [unroll] for (int x=0; x<2; x++)
    {
        int3 corner = int3(x,y,z);
        float3 g = WaterGradient(baseCell + corner);
        float v = dot(g, f-corner);
        float3 w = lerp(1-u,u,corner);
        float3 dw = du * (corner*2-1);
        float weight = w.x*w.y*w.z;
        result.x += v*weight;
        result.yzw += g*weight + v*dw*float3(w.y*w.z,w.x*w.z,w.x*w.y);
    }
    return result * float4(0.9649214148521423,0.009649214148521423,0.009649214148521423,0.009649214148521423);
}
