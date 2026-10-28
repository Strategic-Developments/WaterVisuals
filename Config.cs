using System;
using System.IO;
using System.Xml.Serialization;

namespace WaterVisuals
{
    public sealed class Config
    {
        public bool Enabled = true;
        public int RadialSegments = 128;
        public int AngularSegments = 256;
        public float DetailStrength = 0.16f;
        public float Roughness = 0.13f;
        public float RefractionPixels = 10f;
        public float AbsorptionRed = 0.16f;
        public float AbsorptionGreen = 0.045f;
        public float AbsorptionBlue = 0.022f;
        public float FoamStrength = 0.65f;
        public float ScatteringStrength = 0.12f;
        public float TintSaturation = 0.45f;
        public float ShorelineDepth = 1.25f;
        public float ShorelineWidth = 2.4f;
        public float ParticleExtinction = 0.035f;
        public bool ReceiveShadows = true;
        public bool AtmosphereOnWater = true;
        // The engine hazes ground from 1 km out, ramping to full over the next kilometre. These move that window for the
        // water only; the scattering amount itself stays the engine's.
        public float AtmosphereStart = 1000f;
        public float AtmosphereRamp = 1000f;
        // Water farther than EarlyWaterDistance is drawn before the engine's atmosphere and cloud passes and writes depth,
        // so the engine draws haze and clouds over it as over land. Nearer water stays in the transparent pass. 0 = all water.
        public bool EarlyWaterPass = true;
        public float EarlyWaterDistance = 1000f;
        public int EarlyWaterDepthBias = -10000;
        // false: the early pass writes the engine's depth buffer directly (no copies). true: it works on a private copy
        // of the depth and copies it back, which costs two full-screen depth copies per frame but never binds the engine's
        // depth for writing.
        public bool EarlyWaterDepthCopy = false;
        // Stock Water Mod only (the SmartWater scripts send their own masks): the plugin finds the enclosed cells of grids
        // within SealedRange metres of the camera whose hulls cross the waterline and keeps the GPU surface out of them
        public bool SealedCompartments = true;
        public float SealedRange = 500f;
        public int MaxWaterBodies = 4;
        public bool HullEffects = true;
        public float HullEffectRange = 450f;
        public int MaxEffectGrids = 4;
        public float WakeStrength = 1f;
        public float SprayStrength = 1f;

        public void Validate()
        {
            RadialSegments = Math.Max(32, Math.Min(256, RadialSegments));
            AngularSegments = Math.Max(64, Math.Min(512, AngularSegments));
            MaxWaterBodies = Math.Max(1, Math.Min(8, MaxWaterBodies));
            MaxEffectGrids = Math.Max(1, Math.Min(8, MaxEffectGrids));
            HullEffectRange = Clamp(HullEffectRange, 50, 450, 450);
            WakeStrength = Clamp(WakeStrength, .1f, 2, 1);
            SprayStrength = Clamp(SprayStrength, .1f, 2, 1);
            AtmosphereStart = Clamp(AtmosphereStart, 0, 5000, 1000);
            AtmosphereRamp = Clamp(AtmosphereRamp, 50, 10000, 1000);
            EarlyWaterDistance = Clamp(EarlyWaterDistance, 0, 20000, 1000);
            EarlyWaterDepthBias = Math.Max(-1000000, Math.Min(0, EarlyWaterDepthBias));
            SealedRange = Clamp(SealedRange, 50, 2000, 500);
            DetailStrength = Clamp(DetailStrength, 0, 0.6f, 0.16f);
            Roughness = Clamp(Roughness, 0.045f, 0.6f, 0.13f);
            RefractionPixels = Clamp(RefractionPixels, 0, 32, 10);
            AbsorptionRed = Clamp(AbsorptionRed, 0.001f, 2, 0.16f);
            AbsorptionGreen = Clamp(AbsorptionGreen, 0.001f, 2, 0.045f);
            AbsorptionBlue = Clamp(AbsorptionBlue, 0.001f, 2, 0.022f);
            FoamStrength = Clamp(FoamStrength, 0, 2, 0.65f);
            ScatteringStrength = Clamp(ScatteringStrength, 0, 1, 0.12f);
            TintSaturation = Clamp(TintSaturation, 0, 1, 0.45f);
            ShorelineDepth = Clamp(ShorelineDepth, 0.1f, 5, 1.25f);
            ShorelineWidth = Clamp(ShorelineWidth, 0.25f, 8, 2.4f);
            ParticleExtinction = Clamp(ParticleExtinction, 0, 0.25f, 0.035f);
        }

        // Settings that can change while the game runs (the file is re-read when it changes). Mesh density, body
        // count and shader-level choices still need a restart.
        public void CopyRuntimeFrom(Config other)
        {
            DetailStrength = other.DetailStrength; Roughness = other.Roughness; RefractionPixels = other.RefractionPixels;
            AbsorptionRed = other.AbsorptionRed; AbsorptionGreen = other.AbsorptionGreen; AbsorptionBlue = other.AbsorptionBlue;
            FoamStrength = other.FoamStrength; ScatteringStrength = other.ScatteringStrength; TintSaturation = other.TintSaturation;
            ShorelineDepth = other.ShorelineDepth; ShorelineWidth = other.ShorelineWidth; ParticleExtinction = other.ParticleExtinction;
            ReceiveShadows = other.ReceiveShadows; AtmosphereOnWater = other.AtmosphereOnWater;
            AtmosphereStart = other.AtmosphereStart; AtmosphereRamp = other.AtmosphereRamp;
            EarlyWaterPass = other.EarlyWaterPass; EarlyWaterDistance = other.EarlyWaterDistance;
            EarlyWaterDepthBias = other.EarlyWaterDepthBias; EarlyWaterDepthCopy = other.EarlyWaterDepthCopy;
            SealedCompartments = other.SealedCompartments; SealedRange = other.SealedRange;
            HullEffects = other.HullEffects; HullEffectRange = other.HullEffectRange; MaxEffectGrids = other.MaxEffectGrids;
            WakeStrength = other.WakeStrength; SprayStrength = other.SprayStrength;
        }

        public string Describe()
        {
            return "early water pass " + (EarlyWaterPass ? "from " + EarlyWaterDistance + " m, " + (EarlyWaterDepthCopy ? "copied" : "direct") + " depth, bias " + EarlyWaterDepthBias : "off")
                + "; transparent-pass atmosphere " + (AtmosphereOnWater ? "from " + AtmosphereStart + " m over " + AtmosphereRamp + " m" : "off")
                + "; shadows " + ReceiveShadows
                + "; hull effects " + (HullEffects ? "within " + HullEffectRange + " m, up to " + MaxEffectGrids + " grids" : "off")
                + "; stock-mod sealed compartments " + (SealedCompartments ? "within " + SealedRange + " m" : "off");
        }

        private static float Clamp(float value, float min, float max, float fallback)
        {
            return float.IsNaN(value) || float.IsInfinity(value) ? fallback : Math.Max(min, Math.Min(max, value));
        }

        public static Config Load(string path)
        {
            Config result;
            var serializer = new XmlSerializer(typeof(Config));
            if (File.Exists(path))
                using (var reader = File.OpenRead(path)) result = (Config)serializer.Deserialize(reader);
            else
            {
                result = new Config();
                using (var writer = File.Create(path)) serializer.Serialize(writer, result);
            }
            result.Validate();
            return result;
        }
    }
}
