using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using VRageMath;
using Buffer = SharpDX.Direct3D11.Buffer;
using Device = SharpDX.Direct3D11.Device;
using V4 = VRageMath.Vector4;
using V3 = VRageMath.Vector3;

namespace WaterVisuals
{
    internal sealed class HullShaders
    {
        internal byte[] FieldVS, FieldPS, SprayVS, SprayPS;
        internal static HullShaders Compile(string root, string game)
        {
            return new HullShaders {
                FieldVS = ShaderCompiler.Compile(root, game, "HullEffects.hlsl", "FieldVS", "vs_5_0"),
                FieldPS = ShaderCompiler.Compile(root, game, "HullEffects.hlsl", "FieldPS", "ps_5_0"),
                SprayVS = ShaderCompiler.Compile(root, game, "HullEffects.hlsl", "SprayVS", "vs_5_0"),
                SprayPS = ShaderCompiler.Compile(root, game, "HullEffects.hlsl", "SprayPS", "ps_5_0") };
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct HullConstants { internal V4 OriginSpan, A, B, Options; }

    internal sealed class HullEffectRenderer : IDisposable
    {
        internal const int Resolution = 1024;
        internal const float Span = 1024;
        private readonly HullEffects effects;
        private readonly Config config;
        private readonly HullShaders shaders;
        private Device device;
        private IntPtr pointer;
        private Buffer parcels, constants;
        private ShaderResourceView parcelView;
        private VertexShader fieldVS, sprayVS;
        private PixelShader fieldPS, sprayPS;
        private BlendState additive;
        private DepthStencilState noDepth, readDepth;
        private RasterizerState rasterizer;
        private SamplerState sampler;
        private readonly HullParticleGpu[] scratch = new HullParticleGpu[HullEffects.Capacity];
        private readonly Dictionary<long, Field> fields = new Dictionary<long, Field>();
        private readonly List<long> removed = new List<long>();
        internal bool Failed;
        internal long FieldDraws, SprayDraws;
        internal int LastFoamCount, LastSprayCount;
        private sealed class Field : IDisposable
        {
            internal Texture2D Texture;
            internal RenderTargetView Target;
            internal ShaderResourceView View;
            internal Texture2D FlowTexture;
            internal RenderTargetView FlowTarget;
            internal ShaderResourceView FlowView;
            internal Vector3D Origin;
            internal V3 A, B;
            internal bool Active;
            public void Dispose()
            {
                View.Dispose(); Target.Dispose(); Texture.Dispose();
                FlowView.Dispose(); FlowTarget.Dispose(); FlowTexture.Dispose();
            }
        }
        internal HullEffectRenderer(Config config, HullEffects effects, HullShaders shaders)
        { this.config = config; this.effects = effects; this.shaders = shaders; }
        private void Ensure(Device d)
        {
            if (pointer == d.NativePointer && parcels != null) return;
            Dispose(); device = d; pointer = d.NativePointer;
            int stride = Marshal.SizeOf(typeof(HullParticleGpu));
            parcels = new Buffer(d, new BufferDescription(HullEffects.Capacity * stride, ResourceUsage.Dynamic,
                BindFlags.ShaderResource, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, stride));
            parcelView = new ShaderResourceView(d, parcels);
            constants = new Buffer(d, Marshal.SizeOf(typeof(HullConstants)), ResourceUsage.Dynamic, BindFlags.ConstantBuffer,
                CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
            fieldVS = new VertexShader(d, shaders.FieldVS); fieldPS = new PixelShader(d, shaders.FieldPS);
            sprayVS = new VertexShader(d, shaders.SprayVS); sprayPS = new PixelShader(d, shaders.SprayPS);
            var blend = new BlendStateDescription();
            blend.RenderTarget[0] = new RenderTargetBlendDescription { IsBlendEnabled = true, SourceBlend = BlendOption.One,
                DestinationBlend = BlendOption.One, SourceAlphaBlend = BlendOption.One, DestinationAlphaBlend = BlendOption.One,
                BlendOperation = BlendOperation.Add, AlphaBlendOperation = BlendOperation.Add, RenderTargetWriteMask = ColorWriteMaskFlags.All };
            additive = new BlendState(d, blend);
            noDepth = new DepthStencilState(d, new DepthStencilStateDescription { IsDepthEnabled = false, IsStencilEnabled = false });
            readDepth = new DepthStencilState(d, new DepthStencilStateDescription { IsDepthEnabled = true, DepthWriteMask = DepthWriteMask.Zero,
                DepthComparison = Comparison.GreaterEqual, IsStencilEnabled = false });
            rasterizer = new RasterizerState(d, new RasterizerStateDescription { CullMode = CullMode.None, FillMode = FillMode.Solid, IsDepthClipEnabled = true });
            sampler = new SamplerState(d, new SamplerStateDescription { Filter = Filter.MinMagMipLinear, AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp, MaximumLod = float.MaxValue });
        }
        private void Upload(DeviceContext ctx, int count, HullConstants c)
        {
            var map = ctx.MapSubresource(parcels, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try { if (count > 0) Utilities.Write(map.DataPointer, scratch, 0, count); }
            finally { ctx.UnmapSubresource(parcels, 0); }
            map = ctx.MapSubresource(constants, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try { Utilities.Write(map.DataPointer, ref c); }
            finally { ctx.UnmapSubresource(constants, 0); }
            ctx.InputAssembler.InputLayout = null; ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            ctx.GeometryShader.Set(null); ctx.VertexShader.SetShaderResource(26, parcelView);
            ctx.VertexShader.SetConstantBuffer(6, constants); ctx.PixelShader.SetConstantBuffer(6, constants);
            ctx.Rasterizer.State = rasterizer;
        }
        // Caller restores pipeline state. This runs before either ocean pass, so the ocean's OIT composition, refraction,
        // sealed masks, sunlight shadows and atmosphere all shade the foam as part of the surface itself.
        internal void Prepare(Device d, DeviceContext ctx, Vector3D camera, List<SurfaceSnapshot> waters)
        {
            if (Failed || !config.HullEffects) { effects.Withdraw(); return; }
            Ensure(d);
            removed.Clear();
            foreach (var pair in fields)
                if (!waters.Exists(s => s.Id == pair.Key && s.Replacing)) removed.Add(pair.Key);
            foreach (long id in removed) { fields[id].Dispose(); fields.Remove(id); }
            LastFoamCount = 0;
            foreach (var water in waters)
            {
                if (!water.Replacing) continue;
                Field f;
                var up = Vector3D.Normalize(camera - water.World.Translation);
                var origin = water.World.Translation + up * water.Surface.X;
                int count = Vector3D.DistanceSquared(camera, origin) > (config.HullEffectRange + 80) * (config.HullEffectRange + 80)
                    ? 0 : effects.Read(water.Id, origin, config.HullEffectRange, false, scratch);
                LastFoamCount += count;
                if (count == 0)
                { if (fields.TryGetValue(water.Id, out f)) f.Active = false; continue; }
                if (!fields.TryGetValue(water.Id, out f))
                {
                    f = new Field();
                    f.Texture = new Texture2D(d, new Texture2DDescription { Width = Resolution, Height = Resolution, MipLevels = 1, ArraySize = 1,
                        Format = Format.R16G16B16A16_Float, SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource });
                    f.Target = new RenderTargetView(d, f.Texture); f.View = new ShaderResourceView(d, f.Texture);
                    f.FlowTexture = new Texture2D(d, f.Texture.Description);
                    f.FlowTarget = new RenderTargetView(d, f.FlowTexture); f.FlowView = new ShaderResourceView(d, f.FlowTexture);
                    fields.Add(water.Id, f);
                }
                f.Active = true;
                f.Origin = origin;
                f.A = (V3)Vector3D.CalculatePerpendicularVector(up); f.B = (V3)Vector3D.Cross(up, f.A);
                var c = new HullConstants { OriginSpan = new V4((V3)(f.Origin - camera), Span), A = new V4(f.A, 0), B = new V4(f.B, 0),
                    Options = new V4(config.WakeStrength, config.SprayStrength, 0, 0) };
                ctx.PixelShader.SetShaderResource(26, null);
                ctx.PixelShader.SetShaderResource(27, null);
                ctx.OutputMerger.SetTargets((DepthStencilView)null, f.Target, f.FlowTarget);
                ctx.ClearRenderTargetView(f.Target, new SharpDX.Mathematics.Interop.RawColor4(0, 0, 0, 0));
                ctx.ClearRenderTargetView(f.FlowTarget, new SharpDX.Mathematics.Interop.RawColor4(0, 0, 0, 0));
                ctx.Rasterizer.SetViewport(0, 0, Resolution, Resolution);
                Upload(ctx, count, c);
                ctx.VertexShader.Set(fieldVS); ctx.PixelShader.Set(fieldPS);
                ctx.OutputMerger.SetDepthStencilState(noDepth); ctx.OutputMerger.SetBlendState(additive, null, -1);
                if (count > 0) { ctx.DrawInstanced(6, count, 0, 0); FieldDraws++; }
            }
            ctx.OutputMerger.SetTargets((DepthStencilView)null, (RenderTargetView)null);
        }
        internal void Bind(DeviceContext ctx, long id, Vector3D camera, ref OceanConstants ocean)
        {
            Field f;
            if (!config.HullEffects || Failed || !fields.TryGetValue(id, out f) || !f.Active)
            { ocean.HullOrigin = ocean.HullA = ocean.HullB = V4.Zero; ctx.PixelShader.SetShaderResource(26, null); ctx.PixelShader.SetShaderResource(27, null); return; }
            ocean.HullOrigin = new V4((V3)(f.Origin - camera), 1 / Span);
            ocean.HullA = new V4(f.A, 1); ocean.HullB = new V4(f.B, 0);
            ctx.PixelShader.SetShaderResource(26, f.View);
            ctx.PixelShader.SetShaderResource(27, f.FlowView);
        }
        internal void DrawSpray(DeviceContext ctx, Vector3D camera, List<SurfaceSnapshot> waters,
            ShaderResourceView sceneDepth, ShaderResourceView environment, ShaderResourceView shadow, Buffer shadowConstants)
        {
            LastSprayCount = 0;
            if (!config.HullEffects || Failed || parcels == null) return;
            foreach (var water in waters)
            {
                if (!water.Replacing || water.Surface.W < -.5) continue;
                int count = effects.Read(water.Id, camera, config.HullEffectRange, true, scratch); LastSprayCount += count;
                if (count == 0) continue;
                var c = new HullConstants { Options = new V4(config.WakeStrength, config.SprayStrength, shadow != null && shadowConstants != null ? 1 : 0, 0) };
                Upload(ctx, count, c); ctx.VertexShader.Set(sprayVS); ctx.PixelShader.Set(sprayPS);
                ctx.PixelShader.SetShaderResource(21, sceneDepth); ctx.PixelShader.SetShaderResource(22, environment);
                ctx.PixelShader.SetSampler(12, sampler);
                if (shadow != null && shadowConstants != null) { ctx.PixelShader.SetShaderResource(16, shadow); ctx.PixelShader.SetConstantBuffer(4, shadowConstants); }
                ctx.OutputMerger.SetDepthStencilState(readDepth);
                ctx.DrawInstanced(6, count, 0, 0); SprayDraws++;
            }
        }
        internal void Acknowledge() { if (!Failed && config.HullEffects && parcels != null) effects.Ready(); }
        internal void Fail() { Failed = true; effects.Withdraw(); }
        public void Dispose()
        {
            effects.Withdraw();
            foreach (var field in fields.Values) field.Dispose(); fields.Clear();
            if (parcelView != null) parcelView.Dispose(); if (parcels != null) parcels.Dispose(); if (constants != null) constants.Dispose();
            if (fieldVS != null) fieldVS.Dispose(); if (fieldPS != null) fieldPS.Dispose(); if (sprayVS != null) sprayVS.Dispose(); if (sprayPS != null) sprayPS.Dispose();
            if (additive != null) additive.Dispose(); if (noDepth != null) noDepth.Dispose(); if (readDepth != null) readDepth.Dispose();
            if (rasterizer != null) rasterizer.Dispose(); if (sampler != null) sampler.Dispose();
            parcelView = null; parcels = constants = null; fieldVS = sprayVS = null; fieldPS = sprayPS = null;
            additive = null; noDepth = readDepth = null; rasterizer = null; sampler = null; device = null; pointer = IntPtr.Zero;
        }
    }
}
