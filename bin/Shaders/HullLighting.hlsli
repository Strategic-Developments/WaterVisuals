#ifndef WATER_HULL_LIGHTING
#define WATER_HULL_LIGHTING

// Keep thin foam films and mist legible in dim, linear scene light. This is a bounded artistic contrast lift,
// not emission or a minimum brightness: zero incident light still produces zero light, and its hue is preserved.
// Ordinary daylight is unchanged. Coverage and wave reflection remain independent of this adjustment.
float3 HullDiffuseLight(float3 incident)
{
    incident=max(incident,0);
#ifdef WATER_TEST_UNLIFTED_HULL
    return incident;
#else
    float luminance=dot(incident,float3(.2126,.7152,.0722));
    // This curve is monotonic in incident luminance: dimming the scene never brightens the foam.
    float dim=saturate(1-luminance/.16);
    return incident*(1+dim*dim*1.4);
#endif
}

#endif
