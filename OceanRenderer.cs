using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using VRage.Utils;
using VRageMath;
using Buffer = SharpDX.Direct3D11.Buffer;
using V4 = VRageMath.Vector4;
using V3 = VRageMath.Vector3;
using Device = SharpDX.Direct3D11.Device;

namespace WaterVisuals
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct OceanConstants
    {
        internal V4 OriginRadius, UpAngle, AxisALog, AxisBTime;
        internal V4 WorldX, WorldY, WorldZ;
        internal V4 Waves, Tide, Appearance, Optics, Absorption, Mesh;
        internal V4 PatternOrigin, Look;
        internal V4 Sealed;
        internal V4 AtmosphereParams; // x: haze start distance (m), y: ramp length (m)
        internal V4 HullOrigin, HullA, HullB;
    }

    internal struct AtmosphereBinding
    {
        internal SharpDX.Direct3D11.Buffer Constants;
        internal ShaderResourceView DensityLut;
        internal int Steps;
        internal Vector3D PlanetCenter;
        internal bool Valid { get { return Constants != null && DensityLut != null && Steps > 0; } }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SealedGridGpu
    {
        internal V4 Row0, Row1, Row2;
        internal int MinX, MinY, MinZ, WordOffset;
        internal int SizeX, SizeY, SizeZ, Reserved;
    }

    internal sealed class OceanRenderer : IDisposable
    {
        private readonly Config config;
        private readonly byte[] vertexCode, pixelCode, pixelEarlyCode;
        private Device device;
        private IntPtr devicePointer;
        private VertexShader vertex;
        private PixelShader pixel;
        private Buffer constants, indices;
        private RasterizerState rasterizer;
        private DepthStencilState depth;

        // Early pass: distant water drawn before the engine's atmosphere and cloud passes, into the lit scene, writing
        // depth through a private copy of the scene depth that is copied back afterwards.
        private PixelShader pixelEarly;
        private DepthStencilState depthWrite;
        private RasterizerState rasterizerBiased;
        private BlendState premultiplied;
        private Texture2D farDepth;
        private DepthStencilView farDepthDsv;
        internal bool EarlyPassFailed;
        internal long EarlyDraws;
        private volatile bool rasterizerDirty;

        // Called on the game thread after the configuration file was re-read; the render thread picks the changes up
        internal void OnConfigChanged()
        {
            rasterizerDirty = true;
            EarlyPassFailed = false;
        }
        private SamplerState sampler;
        private SamplerState detailSampler;
        private Texture3D detail;
        private ShaderResourceView detailView;
        private Texture2D sceneCopy;
        private ShaderResourceView sceneView;
        private int indexCount;
        internal long Draws;
        internal bool Failed;
        internal HullEffectRenderer Hull;

        private void PrepareHull(object rc, Vector3D camera, List<SurfaceSnapshot> snapshots)
        {
            if (Hull == null || Hull.Failed) return;
            try { using (var scope = new PipelineScope(rc)) Hull.Prepare(device, EngineBindings.Context(rc), camera, snapshots); }
            catch (Exception e) { Hull.Fail(); MyLog.Default.WriteLineAndConsole("[WaterVisuals] hull field failed; original contact effects restored: " + e); }
        }

        private Buffer sealedHeaders, sealedWords;
        private ShaderResourceView sealedHeadersView, sealedWordsView;
        private int sealedHeaderCapacity, sealedWordCapacity;
        private readonly SealedGridGpu[] headerScratch = new SealedGridGpu[SealedMailbox.MaxGrids];
        private readonly List<ulong[]> uploadedBits = new List<ulong[]>();
        private readonly List<int> uploadedWords = new List<int>();
        internal long SealedUploads;
        internal int SealedGridsBound;

        private int atmosphereSteps = -1;
        private long atmosphereQualityReadFrame = -600;
        internal bool AtmosphereFailed;
        internal bool AtmosphereBoundLastDraw;

        private int AtmosphereSteps()
        {
            if (Draws - atmosphereQualityReadFrame >= 60 || atmosphereSteps < 0)
            {
                atmosphereQualityReadFrame = Draws;
                int quality = EngineBindings.AtmosphereQuality;
                atmosphereSteps = quality <= 0 ? 0 : (quality == 1 ? 2 : 4);
            }
            return atmosphereSteps;
        }

        internal OceanRenderer(Config config, byte[] vertexCode, byte[] pixelCode, byte[] pixelEarlyCode = null)
        { this.config = config; this.vertexCode = vertexCode; this.pixelCode = pixelCode; this.pixelEarlyCode = pixelEarlyCode; }

        // True while distant water is taken by the early pass, so the transparent pass must leave it out
        internal bool EarlySplitActive { get { return config.EarlyWaterPass && !EarlyPassFailed && pixelEarlyCode != null; } }

        internal static int[] MakeIndices(int rings, int sectors)
        {
            var values = new int[rings * sectors * 6];
            int cursor = 0;
            for (int y = 0; y < rings; y++)
                for (int x = 0; x < sectors; x++)
                {
                    int a = y * (sectors + 1) + x, b = a + sectors + 1;
                    values[cursor++] = a; values[cursor++] = b; values[cursor++] = a + 1;
                    values[cursor++] = a + 1; values[cursor++] = b; values[cursor++] = b + 1;
                }
            return values;
        }

        internal void EnsureResources(Device current)
        {
            if (current == null) throw new InvalidOperationException("No render device");
            if (devicePointer == current.NativePointer && vertex != null) return;
            Dispose();
            device = current;
            devicePointer = current.NativePointer;
            vertex = new VertexShader(device, vertexCode);
            pixel = new PixelShader(device, pixelCode);
            constants = new Buffer(device, Marshal.SizeOf(typeof(OceanConstants)), ResourceUsage.Dynamic,
                BindFlags.ConstantBuffer, CpuAccessFlags.Write, ResourceOptionFlags.None, 0);
            var topology = MakeIndices(config.RadialSegments, config.AngularSegments);
            indexCount = topology.Length;
            indices = Buffer.Create(device, BindFlags.IndexBuffer, topology, 0, ResourceUsage.Immutable);
            rasterizer = new RasterizerState(device, new RasterizerStateDescription {
                CullMode = CullMode.None, FillMode = FillMode.Solid, IsDepthClipEnabled = true });
            depth = new DepthStencilState(device, new DepthStencilStateDescription {
                IsDepthEnabled = true, DepthWriteMask = DepthWriteMask.Zero,
                DepthComparison = Comparison.GreaterEqual, IsStencilEnabled = false });
            sampler = new SamplerState(device, new SamplerStateDescription {
                Filter = Filter.MinMagMipLinear, AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp,
                MaximumLod = float.MaxValue, ComparisonFunction = Comparison.Never });
            detailSampler = new SamplerState(device, new SamplerStateDescription {
                Filter = Filter.MinMagMipLinear, AddressU = TextureAddressMode.Wrap,
                AddressV = TextureAddressMode.Wrap, AddressW = TextureAddressMode.Wrap,
                MaximumLod = float.MaxValue, ComparisonFunction = Comparison.Never });
            detail = DetailVolume.Create(device);
            detailView = new ShaderResourceView(device, detail);
            if (pixelEarlyCode != null)
            {
                pixelEarly = new PixelShader(device, pixelEarlyCode);
                depthWrite = new DepthStencilState(device, new DepthStencilStateDescription {
                    IsDepthEnabled = true, DepthWriteMask = DepthWriteMask.All,
                    DepthComparison = Comparison.GreaterEqual, IsStencilEnabled = false });
                // Pushed slightly farther (reversed depth, float units scale with the depth value) so surface effects the
                // mod still draws on the water in the transparent pass are not rejected by the water's own depth.
                rasterizerBiased = new RasterizerState(device, new RasterizerStateDescription {
                    CullMode = CullMode.None, FillMode = FillMode.Solid, IsDepthClipEnabled = true,
                    DepthBias = config.EarlyWaterDepthBias, DepthBiasClamp = 0, SlopeScaledDepthBias = 0 });
                var blend = new BlendStateDescription();
                blend.RenderTarget[0] = new RenderTargetBlendDescription {
                    IsBlendEnabled = true, RenderTargetWriteMask = ColorWriteMaskFlags.All,
                    BlendOperation = BlendOperation.Add, AlphaBlendOperation = BlendOperation.Add,
                    SourceBlend = BlendOption.One, DestinationBlend = BlendOption.InverseSourceAlpha,
                    SourceAlphaBlend = BlendOption.One, DestinationAlphaBlend = BlendOption.InverseSourceAlpha };
                premultiplied = new BlendState(device, blend);
            }
        }

        private static Format DepthViewFormat(Format resource)
        {
            switch (resource)
            {
                case Format.R32G8X24_Typeless: case Format.D32_Float_S8X24_UInt: return Format.D32_Float_S8X24_UInt;
                case Format.R24G8_Typeless: case Format.D24_UNorm_S8_UInt: return Format.D24_UNorm_S8_UInt;
                case Format.R32_Typeless: case Format.D32_Float: return Format.D32_Float;
                case Format.R16_Typeless: case Format.D16_UNorm: return Format.D16_UNorm;
                default: throw new NotSupportedException("Scene depth format " + resource);
            }
        }

        private void EnsureFarDepth(Texture2D source)
        {
            var description = source.Description;
            if (description.SampleDescription.Count != 1) throw new NotSupportedException("MSAA scene depth");
            if (farDepth != null && farDepth.Description.Width == description.Width
                && farDepth.Description.Height == description.Height && farDepth.Description.Format == description.Format) return;
            if (farDepthDsv != null) farDepthDsv.Dispose();
            if (farDepth != null) farDepth.Dispose();
            farDepthDsv = null; farDepth = null;
            description.Usage = ResourceUsage.Default;
            description.BindFlags = BindFlags.DepthStencil;
            description.CpuAccessFlags = CpuAccessFlags.None;
            description.OptionFlags = ResourceOptionFlags.None;
            description.MipLevels = 1;
            description.ArraySize = 1;
            farDepth = new Texture2D(device, description);
            farDepthDsv = new DepthStencilView(device, farDepth, new DepthStencilViewDescription {
                Format = DepthViewFormat(description.Format), Dimension = DepthStencilViewDimension.Texture2D });
        }

        // Distant water before the engine's atmosphere and clouds. Runs from the MyAtmosphereRenderer.RenderGBuffer prefix,
        // inside the engine's transparent stage on its (possibly deferred) context.
        internal void RenderEarly(object rc, List<SurfaceSnapshot> snapshots, List<SealedGridSnapshot> sealedMasks)
        {
            if (Failed || !EarlySplitActive || snapshots.Count == 0) return;
            if (!EngineBindings.Supported) return;
            bool any = false;
            foreach (var item in snapshots) any |= item.Replacing;
            if (!any) return;
            EnsureResources(EngineBindings.Device);
            var context = EngineBindings.Context(rc);
            var scene = EngineBindings.SceneColor;
            var sceneRtv = EngineBindings.SceneColorRtv;
            var depthTexture = EngineBindings.DepthTexture;
            var sceneDepth = EngineBindings.DepthSrv;
            var probe = EngineBindings.Probe;
            var camera = EngineBindings.Camera;
            var shadowMap = config.ReceiveShadows ? EngineBindings.ShadowMap : null;
            var shadowConstants = config.ReceiveShadows ? EngineBindings.ShadowConstants : null;
            if (scene == null || sceneRtv == null || depthTexture == null || probe == null || !camera.IsValid()) return;
            PrepareHull(rc, camera, snapshots);
            using (var scope = new PipelineScope(rc))
            {
                if (config.EarlyWaterDepthCopy)
                    DrawEarlyNative(device, context, scene, sceneRtv, depthTexture, probe, camera, snapshots, shadowMap, shadowConstants, null, sealedMasks);
                else
                {
                    var depthDsv = EngineBindings.DepthDsv;
                    if (depthDsv == null) return;
                    DepthReadsReleased += EngineBindings.ReleaseDepthReads(rc, context);
                    DrawEarlyNative(device, context, scene, sceneRtv, depthTexture, probe, camera, snapshots, shadowMap, shadowConstants, null, sealedMasks, null, depthDsv);
                }
            }
        }

        internal long DepthReadsReleased;

        // directDepth: write the given depth view (the engine's own) and skip every copy. Null: work on a private copy of
        // depthTexture and copy it back. The early-pass shader treats its water as deep and opaque, so it reads neither
        // the scene colour nor the scene depth.
        internal void DrawEarlyNative(Device renderDevice, DeviceContext context, Texture2D scene, RenderTargetView sceneRtv,
            Texture2D depthTexture, ShaderResourceView environment, Vector3D camera, List<SurfaceSnapshot> snapshots,
            ShaderResourceView shadowMap = null, Buffer shadowConstants = null, float? animationTime = null,
            List<SealedGridSnapshot> sealedGrids = null, float? splitOverride = null, DepthStencilView directDepth = null)
        {
            EnsureResources(renderDevice);
            if (pixelEarly == null) throw new InvalidOperationException("The early-pass shader was not compiled");
            if (rasterizerDirty)
            {
                rasterizerDirty = false;
                if (rasterizerBiased != null) rasterizerBiased.Dispose();
                rasterizerBiased = new RasterizerState(device, new RasterizerStateDescription {
                    CullMode = CullMode.None, FillMode = FillMode.Solid, IsDepthClipEnabled = true,
                    DepthBias = config.EarlyWaterDepthBias, DepthBiasClamp = 0, SlopeScaledDepthBias = 0 });
            }
            int sealedCount = PrepareSealed(context, camera, sealedGrids);
            // Deep water reads no scene colour or depth; drop any earlier binding of them before the depth is bound for writing
            context.PixelShader.SetShaderResource(20, null);
            context.PixelShader.SetShaderResource(21, null);
            if (directDepth == null)
            {
                EnsureFarDepth(depthTexture);
                context.OutputMerger.SetTargets((DepthStencilView)null, (RenderTargetView)null);
                context.CopyResource(depthTexture, farDepth);
                context.OutputMerger.SetTargets(farDepthDsv, sceneRtv);
            }
            else
                context.OutputMerger.SetTargets(directDepth, sceneRtv);
            var size = scene.Description;
            context.Rasterizer.SetViewport(0, 0, size.Width, size.Height, 0, 1);
            context.InputAssembler.InputLayout = null;
            context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            context.InputAssembler.SetIndexBuffer(indices, Format.R32_UInt, 0);
            context.VertexShader.Set(vertex);
            context.PixelShader.Set(pixelEarly);
            context.GeometryShader.Set(null);
            context.VertexShader.SetConstantBuffer(7, constants);
            context.PixelShader.SetConstantBuffer(7, constants);
            context.PixelShader.SetShaderResource(22, environment);
            context.PixelShader.SetShaderResource(23, detailView);
            if (shadowMap != null && shadowConstants != null)
            {
                context.PixelShader.SetShaderResource(16, shadowMap);
                context.PixelShader.SetConstantBuffer(4, shadowConstants);
            }
            context.PixelShader.SetSampler(12, sampler);
            context.PixelShader.SetSampler(13, detailSampler);
            context.Rasterizer.State = rasterizerBiased;
            context.OutputMerger.SetDepthStencilState(depthWrite);
            context.OutputMerger.SetBlendState(premultiplied, null, -1);
            float split = splitOverride ?? config.EarlyWaterDistance;
            foreach (var snapshot in snapshots)
            {
                if (!snapshot.Replacing) continue;
                OceanConstants data = MakeConstants(snapshot, camera, config);
                if (Hull != null) Hull.Bind(context, snapshot.Id, camera, ref data);
                if (animationTime.HasValue) data.Mesh.W = animationTime.Value;
                data.WorldX.W = shadowMap != null && shadowConstants != null ? 1 : 0;
                // The engine's atmosphere pass hazes this water itself; no in-shader scattering here
                data.Sealed = new V4(sealedCount, 0, 0, 0);
                data.AtmosphereParams = new V4(config.AtmosphereStart, config.AtmosphereRamp, split, 2);
                var mapped = context.MapSubresource(constants, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                try { Utilities.Write(mapped.DataPointer, ref data); }
                finally { context.UnmapSubresource(constants, 0); }
                context.DrawIndexed(indexCount, 0, 0);
                EarlyDraws++;
            }
            context.OutputMerger.SetTargets((DepthStencilView)null, (RenderTargetView)null);
            if (directDepth == null) context.CopyResource(farDepth, depthTexture);
        }

        private void CopyScene(DeviceContext context, Texture2D source)
        {
            var description = source.Description;
            if (description.SampleDescription.Count != 1) throw new NotSupportedException("MSAA scene color");
            if (sceneCopy == null || sceneCopy.Description.Width != description.Width
                || sceneCopy.Description.Height != description.Height || sceneCopy.Description.Format != description.Format)
            {
                if (sceneView != null) sceneView.Dispose();
                if (sceneCopy != null) sceneCopy.Dispose();
                sceneView = null; sceneCopy = null;
                description.Usage = ResourceUsage.Default;
                description.BindFlags = BindFlags.ShaderResource;
                description.CpuAccessFlags = CpuAccessFlags.None;
                description.OptionFlags = ResourceOptionFlags.None;
                sceneCopy = new Texture2D(device, description);
                sceneView = new ShaderResourceView(device, sceneCopy);
            }
            context.CopyResource(source, sceneCopy);
        }

        private void EnsureSealedBuffers(int headerCount, int words, out bool wordsRecreated)
        {
            wordsRecreated = false;
            if (sealedHeaders == null || sealedHeaderCapacity < headerCount)
            {
                if (sealedHeadersView != null) sealedHeadersView.Dispose();
                if (sealedHeaders != null) sealedHeaders.Dispose();
                sealedHeaderCapacity = Math.Max(8, headerCount);
                int stride = Marshal.SizeOf(typeof(SealedGridGpu));
                sealedHeaders = new Buffer(device, new BufferDescription(sealedHeaderCapacity * stride, ResourceUsage.Dynamic,
                    BindFlags.ShaderResource, CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, stride));
                sealedHeadersView = new ShaderResourceView(device, sealedHeaders, new ShaderResourceViewDescription {
                    Format = Format.Unknown, Dimension = ShaderResourceViewDimension.ExtendedBuffer,
                    BufferEx = new ShaderResourceViewDescription.ExtendedBufferResource { FirstElement = 0, ElementCount = sealedHeaderCapacity } });
            }
            if (sealedWords == null || sealedWordCapacity < words)
            {
                if (sealedWordsView != null) sealedWordsView.Dispose();
                if (sealedWords != null) sealedWords.Dispose();
                int capacity = 1024;
                while (capacity < words) capacity *= 2;
                sealedWordCapacity = capacity;
                sealedWords = new Buffer(device, new BufferDescription(capacity * 4, ResourceUsage.Dynamic,
                    BindFlags.ShaderResource, CpuAccessFlags.Write, ResourceOptionFlags.BufferAllowRawViews, 0));
                sealedWordsView = new ShaderResourceView(device, sealedWords, new ShaderResourceViewDescription {
                    Format = Format.R32_Typeless, Dimension = ShaderResourceViewDimension.ExtendedBuffer,
                    BufferEx = new ShaderResourceViewDescription.ExtendedBufferResource { FirstElement = 0, ElementCount = capacity,
                        Flags = ShaderResourceViewExtendedBufferFlags.Raw } });
                wordsRecreated = true;
            }
        }

        internal int PrepareSealed(DeviceContext context, Vector3D camera, List<SealedGridSnapshot> sealedGrids)
        {
            int count = sealedGrids == null ? 0 : Math.Min(sealedGrids.Count, SealedMailbox.MaxGrids);
            long totalWords = 0;
            for (int i = 0; i < count; i++)
            {
                var s = sealedGrids[i];
                long words = 2L * s.Words;
                if (totalWords + words > SealedMailbox.MaxWords * 2) { count = i; break; }
                MatrixD m = s.WorldToLocal;
                Vector3D t = Vector3D.Transform(camera, m);
                double inv = 1.0 / s.GridSize;
                headerScratch[i] = new SealedGridGpu {
                    Row0 = new V4((float)(m.M11 * inv), (float)(m.M21 * inv), (float)(m.M31 * inv), (float)(t.X * inv)),
                    Row1 = new V4((float)(m.M12 * inv), (float)(m.M22 * inv), (float)(m.M32 * inv), (float)(t.Y * inv)),
                    Row2 = new V4((float)(m.M13 * inv), (float)(m.M23 * inv), (float)(m.M33 * inv), (float)(t.Z * inv)),
                    MinX = s.Min.X, MinY = s.Min.Y, MinZ = s.Min.Z, WordOffset = (int)totalWords,
                    SizeX = s.Size.X, SizeY = s.Size.Y, SizeZ = s.Size.Z, Reserved = 0 };
                totalWords += words;
            }
            SealedGridsBound = count;
            if (count == 0)
            {
                context.PixelShader.SetShaderResource(24, sealedHeadersView);
                context.PixelShader.SetShaderResource(25, sealedWordsView);
                return 0;
            }
            bool wordsRecreated;
            EnsureSealedBuffers(count, (int)totalWords, out wordsRecreated);
            var mapped = context.MapSubresource(sealedHeaders, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try { Utilities.Write(mapped.DataPointer, headerScratch, 0, count); }
            finally { context.UnmapSubresource(sealedHeaders, 0); }
            bool same = !wordsRecreated && uploadedBits.Count == count;
            for (int i = 0; same && i < count; i++)
                same = ReferenceEquals(uploadedBits[i], sealedGrids[i].Bits) && uploadedWords[i] == sealedGrids[i].Words;
            if (!same)
            {
                mapped = context.MapSubresource(sealedWords, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                try
                {
                    IntPtr cursor = mapped.DataPointer;
                    for (int i = 0; i < count; i++)
                        cursor = Utilities.Write(cursor, sealedGrids[i].Bits, 0, sealedGrids[i].Words);
                }
                finally { context.UnmapSubresource(sealedWords, 0); }
                uploadedBits.Clear(); uploadedWords.Clear();
                for (int i = 0; i < count; i++) { uploadedBits.Add(sealedGrids[i].Bits); uploadedWords.Add(sealedGrids[i].Words); }
                SealedUploads++;
            }
            context.PixelShader.SetShaderResource(24, sealedHeadersView);
            context.PixelShader.SetShaderResource(25, sealedWordsView);
            return count;
        }

        internal void Render(object rc, object depthResource, List<SurfaceSnapshot> snapshots, SurfaceMailbox mailbox, List<SealedGridSnapshot> sealedMasks = null)
        {
            if (Failed || snapshots.Count == 0) return;
            if (!EngineBindings.Supported) { mailbox.Suspend(); return; }
            EnsureResources(EngineBindings.Device);
            var context = EngineBindings.Context(rc);
            var scene = EngineBindings.SceneColor;
            var sceneDepth = EngineBindings.Get<ShaderResourceView>(depthResource, "Srv");
            var probe = EngineBindings.Probe;
            var camera = EngineBindings.Camera;
            var shadowMap = config.ReceiveShadows ? EngineBindings.ShadowMap : null;
            var shadowConstants = config.ReceiveShadows ? EngineBindings.ShadowConstants : null;
            if (scene == null || sceneDepth == null || probe == null || !camera.IsValid())
            { mailbox.Suspend(); return; }
            PrepareHull(rc, camera, snapshots);
            bool any = false;
            foreach (var item in snapshots) any |= item.Replacing;
            var atmosphere = default(AtmosphereBinding);
            string atmosphereReason = config.AtmosphereOnWater ? "ok" : "AtmosphereOnWater is false in WaterVisuals.cfg";
            if (AtmosphereFailed) atmosphereReason = "binding failed earlier, see the exception above";
            if (config.AtmosphereOnWater && !AtmosphereFailed)
            {
                try { atmosphere = EngineBindings.NearestAtmosphere(camera, AtmosphereSteps()); atmosphereReason = EngineBindings.LastAtmosphereReason; }
                catch (Exception exception)
                {
                    AtmosphereFailed = true;
                    MyLog.Default.WriteLineAndConsole("[WaterVisuals] atmosphere binding unavailable; water drawn without atmospheric scattering: " + exception);
                }
            }
            using (var scope = new PipelineScope(rc))
            {
                if (!any) CopyScene(context, scene);
                else DrawNative(device, context, scene, sceneDepth, probe, camera, snapshots, shadowMap, shadowConstants, null, sealedMasks, atmosphere);
            }
            mailbox.Ready();
            if (Hull != null) Hull.Acknowledge();
            if (any) ReportAtmosphere(atmosphere, atmosphereReason, snapshots);
        }

        // One log line whenever the atmosphere state of the water changes (applied or not, and why), so an in-game
        // report can be checked against the log instead of guessed at.
        private string atmosphereState;
        private void ReportAtmosphere(AtmosphereBinding atmosphere, string reason, List<SurfaceSnapshot> snapshots)
        {
            double nearest = double.MaxValue, cameraHeight = double.NaN;
            foreach (var snapshot in snapshots)
            {
                if (!snapshot.Replacing) continue;
                cameraHeight = snapshot.Surface.W;
                if (atmosphere.Valid) nearest = Math.Min(nearest, (snapshot.World.Translation - atmosphere.PlanetCenter).Length());
            }
            string state = !atmosphere.Valid ? "atmosphere not applied to the water: " + reason
                : AtmosphereBoundLastDraw ? "atmosphere applied to the water: " + atmosphere.Steps + " integration steps, haze from "
                    + config.AtmosphereStart + " m ramping over " + config.AtmosphereRamp + " m"
                : "atmosphere bound but the nearest atmosphere is " + nearest.ToString("F0") + " m from the water body's planet centre; not applied";
            if (state == atmosphereState) return;
            atmosphereState = state;
            MyLog.Default.WriteLineAndConsole("[WaterVisuals] " + state + " (camera " + cameraHeight.ToString("F0") + " m above the surface)");
        }

        internal void DrawNative(Device renderDevice, DeviceContext context, Texture2D scene,
            ShaderResourceView sceneDepth, ShaderResourceView environment, Vector3D camera, List<SurfaceSnapshot> snapshots,
            ShaderResourceView shadowMap = null, Buffer shadowConstants = null, float? animationTime = null,
            List<SealedGridSnapshot> sealedGrids = null, AtmosphereBinding atmosphere = default(AtmosphereBinding), float? splitOverride = null)
        {
                EnsureResources(renderDevice);
                CopyScene(context, scene);
                int sealedCount = PrepareSealed(context, camera, sealedGrids);
                AtmosphereBoundLastDraw = false;
                if (atmosphere.Valid)
                {
                    context.PixelShader.SetConstantBuffer(1, atmosphere.Constants);
                    context.PixelShader.SetShaderResource(5, atmosphere.DensityLut);
                }
                context.InputAssembler.InputLayout = null;
                context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
                context.InputAssembler.SetIndexBuffer(indices, Format.R32_UInt, 0);
                context.VertexShader.Set(vertex);
                context.PixelShader.Set(pixel);
                context.GeometryShader.Set(null);
                context.VertexShader.SetConstantBuffer(7, constants);
                context.PixelShader.SetConstantBuffer(7, constants);
                context.PixelShader.SetShaderResource(20, sceneView);
                context.PixelShader.SetShaderResource(21, sceneDepth);
                context.PixelShader.SetShaderResource(22, environment);
                context.PixelShader.SetShaderResource(23, detailView);
                if (shadowMap != null && shadowConstants != null)
                {
                    context.PixelShader.SetShaderResource(16, shadowMap);
                    context.PixelShader.SetConstantBuffer(4, shadowConstants);
                }
                context.PixelShader.SetSampler(12, sampler);
                context.PixelShader.SetSampler(13, detailSampler);
                context.Rasterizer.State = rasterizer;
                context.OutputMerger.SetDepthStencilState(depth);
                foreach (var snapshot in snapshots)
                {
                    if (!snapshot.Replacing) continue;
                    OceanConstants data = MakeConstants(snapshot, camera, config);
                    if (Hull != null) Hull.Bind(context, snapshot.Id, camera, ref data);
                    if (animationTime.HasValue) data.Mesh.W = animationTime.Value;
                    data.WorldX.W = shadowMap != null && shadowConstants != null ? 1 : 0;
                    bool hazed = atmosphere.Valid && (snapshot.World.Translation - atmosphere.PlanetCenter).Length() < 5000;
                    AtmosphereBoundLastDraw |= hazed;
                    data.Sealed = new V4(sealedCount, hazed ? 1 : 0, atmosphere.Steps, 0);
                    bool splitActive = splitOverride.HasValue || EarlySplitActive;
                    data.AtmosphereParams = new V4(config.AtmosphereStart, config.AtmosphereRamp, splitOverride ?? config.EarlyWaterDistance, splitActive ? 1 : 0);
                    var mapped = context.MapSubresource(constants, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                    try { Utilities.Write(mapped.DataPointer, ref data); }
                    finally { context.UnmapSubresource(constants, 0); }
                    context.DrawIndexed(indexCount, 0, 0);
                    Draws++;
                }
                if (Hull != null) Hull.DrawSpray(context, camera, snapshots, sceneDepth, environment, shadowMap, shadowConstants);
        }

        internal static OceanConstants MakeConstants(SurfaceSnapshot s, Vector3D camera, Config c)
        {
            var inv = MatrixD.Invert(s.World);
            Vector3D localCamera = Vector3D.Transform(camera, inv);
            double length = localCamera.Length();
            Vector3D up = length > 1 ? localCamera / length : Vector3D.Up;
            Vector3D a = Vector3D.CalculatePerpendicularVector(up), b = Vector3D.Cross(up, a);
            double radius = s.Surface.X;
            double angle = Math.Acos(Math.Min(1, radius / Math.Max(length, radius)))
                + Math.Max(2000 / radius, Math.Sqrt(2 * (Math.Abs(s.Waves.X) + Math.Abs(s.Surface.Z) + 4) / radius));
            angle = Math.Min(Math.PI, angle);
            Vector3D origin = Vector3D.Transform(up * radius, s.World) - camera;
            Vector3D localOrigin = up * radius;
            return new OceanConstants {
                OriginRadius = new V4((V3)origin, (float)radius),
                UpAngle = new V4((V3)up, (float)angle),
                AxisALog = new V4((V3)a, (float)Math.Log(1 + radius * angle / 16)),
                AxisBTime = new V4((V3)b, (float)s.Surface.Y),
                WorldX = new V4((V3)s.World.Right, 0), WorldY = new V4((V3)s.World.Up, 0),
                WorldZ = new V4((V3)s.World.Backward, 0), Waves = s.Waves,
                Tide = new V4((V3)s.Tide, (float)s.Surface.Z), Appearance = s.Appearance,
                Optics = new V4(c.DetailStrength, c.Roughness, c.RefractionPixels, c.FoamStrength),
                Absorption = new V4(c.AbsorptionRed, c.AbsorptionGreen, c.AbsorptionBlue, s.Surface.W < 0 ? 1 : 0),
                Mesh = new V4(c.RadialSegments, c.AngularSegments, 16, (float)(SurfaceMailbox.Now / (double)System.Diagnostics.Stopwatch.Frequency % 4096)),
                PatternOrigin = new V4((float)(localOrigin.X % 256), (float)(localOrigin.Y % 256), (float)(localOrigin.Z % 256), c.ShorelineWidth),
                Look = new V4(c.ScatteringStrength, c.TintSaturation, c.ShorelineDepth, c.ParticleExtinction)
            };
        }

        public void Dispose()
        {
            if (Hull != null) Hull.Dispose();
            if (sceneView != null) sceneView.Dispose();
            if (sceneCopy != null) sceneCopy.Dispose();
            if (vertex != null) vertex.Dispose();
            if (pixel != null) pixel.Dispose();
            if (constants != null) constants.Dispose();
            if (indices != null) indices.Dispose();
            if (rasterizer != null) rasterizer.Dispose();
            if (depth != null) depth.Dispose();
            if (sampler != null) sampler.Dispose();
            if (detailView != null) detailView.Dispose();
            if (detail != null) detail.Dispose();
            if (detailSampler != null) detailSampler.Dispose();
            if (pixelEarly != null) pixelEarly.Dispose();
            if (depthWrite != null) depthWrite.Dispose();
            if (rasterizerBiased != null) rasterizerBiased.Dispose();
            if (premultiplied != null) premultiplied.Dispose();
            if (farDepthDsv != null) farDepthDsv.Dispose();
            if (farDepth != null) farDepth.Dispose();
            pixelEarly = null; depthWrite = null; rasterizerBiased = null; premultiplied = null; farDepthDsv = null; farDepth = null;
            if (sealedHeadersView != null) sealedHeadersView.Dispose();
            if (sealedHeaders != null) sealedHeaders.Dispose();
            if (sealedWordsView != null) sealedWordsView.Dispose();
            if (sealedWords != null) sealedWords.Dispose();
            sceneView = null; sceneCopy = null; vertex = null; pixel = null;
            constants = null; indices = null; rasterizer = null; depth = null; sampler = null;
            detailView = null; detail = null; detailSampler = null;
            sealedHeadersView = null; sealedHeaders = null; sealedWordsView = null; sealedWords = null;
            sealedHeaderCapacity = 0; sealedWordCapacity = 0; uploadedBits.Clear(); uploadedWords.Clear(); SealedGridsBound = 0;
            devicePointer = IntPtr.Zero; device = null;
        }
    }
}
