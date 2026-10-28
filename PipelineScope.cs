using System;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace WaterVisuals
{
    // Deferred D3D11 contexts do not support state queries, so the engine's own shadow copy of the pipeline state is read
    // and every native binding touched by a water draw is put back in Dispose. The cache itself is never altered.
    internal sealed class PipelineScope : IDisposable
    {
        private readonly DeviceContext context;
        private readonly VertexShader vs;
        private readonly PixelShader ps;
        private readonly GeometryShader gs;
        private readonly InputLayout layout;
        private readonly PrimitiveTopology topology;
        private readonly RasterizerState rasterizer;
        private readonly DepthStencilState depth;
        private readonly int stencil;
        private readonly Buffer indexBuffer;
        private readonly Format indexFormat;
        private readonly int indexOffset;
        private readonly Buffer vertexConstants, pixelConstants;
        private readonly Buffer shadowConstants, atmosphereConstants;
        private readonly ShaderResourceView shadowMap, densityLut;
        private readonly ShaderResourceView[] resources = new ShaderResourceView[8];
        private readonly ShaderResourceView hullVertices;
        private readonly Buffer hullVertexConstants, hullPixelConstants;
        private readonly SamplerState sampler, detailSampler;
        private readonly BlendState blend;
        private readonly RenderTargetView[] targets;
        private readonly DepthStencilView depthTarget;
        private readonly RawViewportF viewport;

        internal PipelineScope(object rc)
        {
            context = EngineBindings.Context(rc);
            var vertex = EngineBindings.Get(rc, "m_vertexShaderStage");
            var pixel = EngineBindings.Get(rc, "m_pixelShaderStage");
            var geometry = EngineBindings.Get(rc, "m_geometryShaderStage");
            var state = EngineBindings.Get(rc, "m_state");
            vs = EngineBindings.Get<VertexShader>(vertex, "m_vertexShader");
            ps = EngineBindings.Get<PixelShader>(pixel, "m_pixelShader");
            gs = EngineBindings.Get<GeometryShader>(geometry, "m_geometryShader");
            layout = EngineBindings.Get<InputLayout>(state, "m_inputLayout");
            topology = EngineBindings.Get<PrimitiveTopology>(state, "m_primitiveTopology");
            rasterizer = EngineBindings.Get<RasterizerState>(state, "m_rasterizerState");
            depth = EngineBindings.Get<DepthStencilState>(state, "m_depthStencilState");
            stencil = EngineBindings.Get<int>(state, "m_stencilRef");
            var index = EngineBindings.Get(state, "m_indexBufferRef");
            indexBuffer = index == null ? null : EngineBindings.Get<Buffer>(index, "Buffer");
            indexFormat = (Format)Convert.ToInt32(EngineBindings.Get(state, "m_indexBufferFormat"));
            indexOffset = EngineBindings.Get<int>(state, "m_indexBufferOffset");
            vertexConstants = Constants(vertex, 7);
            pixelConstants = Constants(pixel, 7);
            hullVertexConstants = Constants(vertex, 6);
            hullPixelConstants = Constants(pixel, 6);
            hullVertices = EngineBindings.Get<ShaderResourceView[]>(vertex, "m_srvs")[26];
            shadowConstants = Constants(pixel, 4);
            atmosphereConstants = Constants(pixel, 1);
            var srvs = EngineBindings.Get<ShaderResourceView[]>(pixel, "m_srvs");
            shadowMap = srvs[16];
            densityLut = srvs[5];
            Array.Copy(srvs, 20, resources, 0, resources.Length);
            sampler = EngineBindings.Get<SamplerState[]>(pixel, "m_samplers")[12];
            detailSampler = EngineBindings.Get<SamplerState[]>(pixel, "m_samplers")[13];
            blend = EngineBindings.Get<BlendState>(state, "m_blendState");
            var cachedTargets = EngineBindings.Get<RenderTargetView[]>(state, "m_rtvs");
            int targetCount = Math.Max(0, Math.Min(EngineBindings.Get<int>(state, "m_rtvsCount"), cachedTargets.Length));
            targets = new RenderTargetView[targetCount];
            Array.Copy(cachedTargets, targets, targetCount);
            depthTarget = EngineBindings.Get<DepthStencilView>(state, "m_dsv");
            viewport = EngineBindings.Get<RawViewportF>(state, "m_viewport");
        }

        private static Buffer Constants(object stage, int slot)
        {
            var buffer = ((Array)EngineBindings.Get(stage, "m_constantBuffers")).GetValue(slot);
            return buffer == null ? null : EngineBindings.Get<Buffer>(buffer, "Buffer");
        }

        public void Dispose()
        {
            context.PixelShader.SetShaderResources(20, resources);
            context.VertexShader.SetShaderResource(26, hullVertices);
            context.VertexShader.SetConstantBuffer(6, hullVertexConstants);
            context.PixelShader.SetConstantBuffer(6, hullPixelConstants);
            context.PixelShader.SetShaderResource(16, shadowMap);
            context.PixelShader.SetShaderResource(5, densityLut);
            context.PixelShader.SetConstantBuffer(1, atmosphereConstants);
            context.PixelShader.SetSampler(12, sampler);
            context.PixelShader.SetSampler(13, detailSampler);
            context.VertexShader.SetConstantBuffer(7, vertexConstants);
            context.PixelShader.SetConstantBuffer(7, pixelConstants);
            context.PixelShader.SetConstantBuffer(4, shadowConstants);
            context.VertexShader.Set(vs);
            context.PixelShader.Set(ps);
            context.GeometryShader.Set(gs);
            context.InputAssembler.InputLayout = layout;
            context.InputAssembler.PrimitiveTopology = topology;
            context.InputAssembler.SetIndexBuffer(indexBuffer, indexFormat, indexOffset);
            context.Rasterizer.State = rasterizer;
            context.OutputMerger.SetDepthStencilState(depth, stencil);
            context.OutputMerger.SetBlendState(blend, null, -1);
            context.OutputMerger.SetTargets(depthTarget, targets);
            if (viewport.Width > 0 && viewport.Height > 0)
                context.Rasterizer.SetViewport(viewport.X, viewport.Y, viewport.Width, viewport.Height, viewport.MinDepth, viewport.MaxDepth);
        }
    }
}
