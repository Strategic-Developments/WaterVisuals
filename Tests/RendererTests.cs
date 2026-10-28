using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using VRageMath;
using Buffer = SharpDX.Direct3D11.Buffer;
using V4 = VRageMath.Vector4;

namespace WaterVisuals.Tests
{
    internal static class RendererTests
    {
        private static void Check(bool condition,string message)
        { if (!condition) throw new Exception(message); }

        internal static void Run(string game,string root)
        {
            ConfigTests(root); MailboxTests(); GeometryTests(); DetailTests(); StockModTests.Run(root); HullEffectsTests.Run(root);
            var content=Path.GetFullPath(Path.Combine(game,"..","Content"));
            var cachedGame=Path.Combine(root,"bin","FakePulsar","Legacy","Preloader","Sandbox.Game.dll");
            Check(GamePaths.FindShaders(content,content,cachedGame)==Path.Combine(content,"Shaders"),
                "Pulsar cached assemblies must use the engine content path");
            Check(GamePaths.FindShaders(null,null,Path.Combine(game,"Sandbox.Game.dll"))==Path.Combine(content,"Shaders"),
                "stock game shader fallback");
            Console.WriteLine("PASS shader discovery with Pulsar Preloader assembly paths");
            EngineBindings.Validate();
            var harmony = new Harmony("WaterVisuals.OfflineValidation");
            try
            {
                harmony.Patch(EngineBindings.Method("VRageRender.MyBillboardRenderer","RenderStandard"),
                    postfix:new HarmonyMethod(typeof(WaterVisualsPlugin).GetMethod("RenderPostfix",BindingFlags.Static|BindingFlags.NonPublic)));
                var release=new HarmonyMethod(typeof(WaterVisualsPlugin).GetMethod("ReleaseGraphics",BindingFlags.Static|BindingFlags.NonPublic));
                foreach(string name in new[] {"OnDeviceEnd","OnDeviceReset","OnSessionEnd"})
                    harmony.Patch(EngineBindings.Method("VRageRender.MyTransparentRendering",name),prefix:release);
                harmony.Patch(EngineBindings.Method("VRageRender.MyAtmosphereRenderer","RenderGBuffer"),
                    prefix:new HarmonyMethod(typeof(WaterVisualsPlugin).GetMethod("EarlyPrefix",BindingFlags.Static|BindingFlags.NonPublic)));
                Check(WaterVisualsPlugin.StockDrawHook!=null,"MySession.DrawSync present");
                harmony.Patch(WaterVisualsPlugin.StockDrawHook,
                    prefix:new HarmonyMethod(typeof(WaterVisualsPlugin).GetMethod("DrawSyncPrefix",BindingFlags.Static|BindingFlags.NonPublic)));
                Console.WriteLine("PASS render, early-pass, stock-mod draw and all three lifecycle Harmony hooks against the installed game");
            }
            finally { harmony.UnpatchAll("WaterVisuals.OfflineValidation"); }
            string shaders=Path.Combine(root,"Shaders"), gameShaders=Path.GetFullPath(Path.Combine(game,"..","Content","Shaders"));
            var vs=ShaderCompiler.Compile(shaders,gameShaders,"Ocean.hlsl","OceanVS","vs_5_0");
            var ps=ShaderCompiler.Compile(shaders,gameShaders,"Ocean.hlsl","OceanPS","ps_5_0");
            var psEarly=ShaderCompiler.Compile(shaders,gameShaders,"Ocean.hlsl","OceanPS","ps_5_0",new SharpDX.Direct3D.ShaderMacro("WATER_EARLY_PASS","1"));
            Console.WriteLine("PASS ocean shaders: VS "+vs.Length+" bytes; PS "+ps.Length+" bytes; early-pass PS "+psEarly.Length+" bytes");
            using(var reflection=new SharpDX.D3DCompiler.ShaderReflection(ps))
                Console.WriteLine("Pixel shader static instructions: "+reflection.Description.InstructionCount+", temporary registers: "+reflection.Description.TempRegisterCount);
            using(var device=new Device(DriverType.Warp,DeviceCreationFlags.None,FeatureLevel.Level_11_0))
            {
                using(var vertex=new VertexShader(device,vs))
                using(var pixel=new PixelShader(device,ps))
                using(var early=new PixelShader(device,psEarly)) { }
                ScopeTest(device);
                OffscreenTests.HullTests(device,vs,ps,root,gameShaders);
                GpuNoiseTests(device,shaders,root,gameShaders);
                OffscreenTests.Run(device,vs,ps,root);
                OffscreenTests.SealedTests(device,vs,ps,root);
                OffscreenTests.AtmosphereTests(device,vs,ps,root,gameShaders);
                OffscreenTests.EarlyPassTests(device,vs,ps,psEarly,root);
                using(var deferred=new DeviceContext(device)) OffscreenTests.Run(device,vs,ps,root,deferred);
                OffscreenTests.Run(device,vs,ps,root,null,true);
                OffscreenTests.Run(device,vs,ps,root,null,true,true);
                var foam=ShaderCompiler.Compile(shaders,gameShaders,"Ocean.hlsl","OceanPS","ps_5_0",
                    new SharpDX.Direct3D.ShaderMacro("WATER_TEST_FOAM","1"));
                OffscreenTests.Run(device,vs,foam,root,null,true,false,true);
                OffscreenTests.Run(device,vs,foam,root,null,true,true,true);
                OffscreenTests.Run(device,vs,foam,root,null,true,true,true,false);
                var body=ShaderCompiler.Compile(shaders,gameShaders,"Ocean.hlsl","OceanPS","ps_5_0",
                    new SharpDX.Direct3D.ShaderMacro("WATER_TEST_BODY_COLOR","1"));
                OffscreenTests.Run(device,vs,body,root,bodyDiagnostic:true);
                OffscreenTests.Run(device,vs,body,root,bodyDiagnostic:true,lightScale:32);
                OffscreenTests.Run(device,vs,body,root,bodyDiagnostic:true,lightScale:32,scatteringStrength:0);
                var stability=ShaderCompiler.Compile(shaders,gameShaders,"Ocean.hlsl","OceanPS","ps_5_0",
                    new SharpDX.Direct3D.ShaderMacro("WATER_TEST_STABILITY","1"));
                OffscreenTests.StabilityTests(device,vs,ps,stability,root);
            }
            Console.WriteLine("All offline renderer validations passed. These are not in-game performance measurements.");
        }

        private static void ConfigTests(string root)
        {
            var c=new Config { RadialSegments=int.MaxValue,AngularSegments=-1,AbsorptionRed=float.NaN,RefractionPixels=float.PositiveInfinity,
                ShorelineWidth=float.NaN,ParticleExtinction=-1,SealedRange=-5,HullEffectRange=float.PositiveInfinity,MaxEffectGrids=int.MaxValue };
            c.Validate();
            Check(c.RadialSegments==256 && c.AngularSegments==64 && c.AbsorptionRed==.16f && c.RefractionPixels==10,"configuration bounds");
            Check(c.ShorelineWidth==2.4f && c.ParticleExtinction==0,"shoreline and particle bounds");
            Check(c.SealedCompartments && c.SealedRange==50,"stock-mod sealed compartment bounds");
            Check(c.HullEffects && c.HullEffectRange==450 && c.MaxEffectGrids==8,"hull effect budget bounds");
            string path=Path.Combine(root,"bin","config-runtime-test-"+Guid.NewGuid().ToString("N")+".xml");
            try
            {
                var created=Config.Load(path);
                Check(created.Enabled && File.Exists(path),"first-run configuration serialization");
                File.WriteAllText(path,"<Config><DetailStrength>0.21</DetailStrength><TintSaturation>0.3</TintSaturation></Config>");
                var migrated=Config.Load(path);
                Check(migrated.DetailStrength==.21f && migrated.TintSaturation==.3f && migrated.ShorelineWidth==2.4f
                    && migrated.SealedCompartments && migrated.SealedRange==500 && migrated.EarlyWaterPass
                    && migrated.HullEffects && migrated.MaxEffectGrids==4 && migrated.WakeStrength==1 && migrated.SprayStrength==1,
                    "legacy configuration must retain settings and supply missing defaults on both runtimes");
            }
            finally { if(File.Exists(path)) File.Delete(path); }
            Console.WriteLine("PASS configuration validation, XML serialization and previous-version settings");
        }

        private static void MailboxTests()
        {
            var m=new SurfaceMailbox(1);
            var world=VRageMath.MatrixD.Identity;
            var s=new Vector4D(60000,1234,2,10);
            var w=new V4(1,3,1,1);
            Check(!m.Submit(1,world,s,w,V4.One,Vector3D.Up),"surface must retain fallback before GPU acknowledgement");
            m.Ready();
            Check(m.Submit(1,world,s,w,V4.One,Vector3D.Up),"activation after GPU acknowledgement");
            Check(!m.Submit(2,world,s,w,V4.One,Vector3D.Up),"body budget must preserve fallback");
            m.Suspend();
            Check(!m.Submit(1,world,s,w,V4.One,Vector3D.Up),"fallback on failure");
            Check(!SurfaceMailbox.Fresh(1,1+Stopwatch.Frequency),"expired ownership lease");
            var list=new List<SurfaceSnapshot>();
            Check(!m.Submit(1,world,Vector4D.Zero,w,V4.One,Vector3D.Up),"withdrawal returns fallback");
            m.Read(list); Check(list.Count==0,"withdrawal must immediately forget a body");
            m.Ready(); m.Submit(1,world,s,w,V4.One,Vector3D.Up);
            var invalidWorld=world;invalidWorld.M11=double.NaN;
            Check(!m.Submit(1,invalidWorld,s,w,V4.One,Vector3D.Up),"nonfinite matrix must retain fallback");
            m.Read(list); Check(list.Count==0,"invalid snapshot must revoke stale ownership");
            m.Clear();m.Read(list);
            Check(list.Count==0,"world unload must clear snapshots");
            Console.WriteLine("PASS ownership handshake, capacity, expiry and unload");

            var sealedBox=new SealedMailbox();
            var sealedList=new List<SealedGridSnapshot>();
            var bits=new ulong[((16*8*24)+63)/64];
            Check(sealedBox.Add(1,MatrixD.Identity,new Vector3I(-8,-4,-12),new Vector3I(16,8,24),2.5f,bits),"valid sealed grid accepted");
            Check(!sealedBox.Add(2,MatrixD.Identity,Vector3I.Zero,new Vector3I(16,8,0),2.5f,bits),"empty sealed extents rejected");
            Check(!sealedBox.Add(3,MatrixD.Identity,Vector3I.Zero,new Vector3I(64,64,64),2.5f,bits),"bit array shorter than the volume rejected");
            Check(!sealedBox.Add(4,MatrixD.Identity,Vector3I.Zero,new Vector3I(2,2,2),0,bits),"zero cell size rejected");
            Check(!sealedBox.Add(5,invalidWorld,Vector3I.Zero,new Vector3I(2,2,2),2.5f,bits),"nonfinite grid matrix rejected");
            sealedBox.Read(sealedList); Check(sealedList.Count==0,"sealed grids invisible before commit");
            sealedBox.Commit(); sealedBox.Read(sealedList); Check(sealedList.Count==1 && ReferenceEquals(sealedList[0].Bits,bits),"committed sealed grid shared by reference");
            sealedBox.Commit(); sealedBox.Read(sealedList); Check(sealedList.Count==0,"a commit without adds withdraws the masks");
            sealedBox.Add(1,MatrixD.Identity,new Vector3I(-8,-4,-12),new Vector3I(16,8,24),2.5f,bits); sealedBox.Commit();
            sealedBox.Clear(); sealedBox.Read(sealedList); Check(sealedList.Count==0,"unload clears sealed grids");
            Console.WriteLine("PASS sealed-compartment mailbox validation, commit and withdrawal");
        }

        private static void GeometryTests()
        {
            var config=new Config();
            int[] mesh=OceanRenderer.MakeIndices(config.RadialSegments,config.AngularSegments);
            int vertices=(config.RadialSegments+1)*(config.AngularSegments+1);
            Check(mesh.Length==config.RadialSegments*config.AngularSegments*6,"fixed mesh budget");
            foreach(int i in mesh) Check(i>=0 && i<vertices,"mesh index in range");
            Check(Marshal.SizeOf(typeof(OceanConstants))==20*16,"C#/HLSL constant buffer layout");
            Check(Marshal.SizeOf(typeof(SealedGridGpu))==80,"C#/HLSL sealed grid layout");
            var world=MatrixD.CreateRotationY(.83);world.Translation=new Vector3D(1e9,-2e9,3e9);
            var camera=Vector3D.Transform(new Vector3D(0,60002,0),world);
            var s=new SurfaceSnapshot { World=world,Surface=new Vector4D(60000,1,2,2),Waves=new V4(1,3,1,1),Tide=Vector3D.UnitZ };
            OceanConstants k=OceanRenderer.MakeConstants(s,camera,config);
            double originLength=Math.Sqrt(k.OriginRadius.X*k.OriginRadius.X+k.OriginRadius.Y*k.OriginRadius.Y+k.OriginRadius.Z*k.OriginRadius.Z);
            Check(Math.Abs(originLength-2)<.001,"camera-relative precision at billion-metre world offset");
            Check(Math.Abs(k.PatternOrigin.X)<256 && Math.Abs(k.PatternOrigin.Y)<256 && Math.Abs(k.PatternOrigin.Z)<256,
                "fine surface coordinates must remain small on a large planet");
            Console.WriteLine("PASS fixed topology, shader layout and large-world coordinates ("+vertices+" vertices, "+mesh.Length/3+" triangles)");
        }

        private static void DetailTests()
        {
            var random=new Random(637);
            for(int i=0;i<100;i++)
            {
                float x=(float)(random.NextDouble()*16-8),y=(float)(random.NextDouble()*16-8),z=(float)(random.NextDouble()*16-8);
                V4 a=DetailVolume.Evaluate(x,y,z),b=DetailVolume.Evaluate(x+8,y-8,z+16);
                Check((a-b).Length()<.00005,"detail field must tile without a seam");
                float dx=(DetailVolume.Evaluate(x+.001f,y,z).W-DetailVolume.Evaluate(x-.001f,y,z).W)/.002f;
                Check(Math.Abs(dx-a.X)<.002,"detail normals must follow the noise gradient");
            }
            Console.WriteLine("PASS seamless surface detail and analytic normals");
        }

        private static void ScopeTest(Device device)
        {
            var type=EngineBindings.Type("VRage.Render11.RenderContext.MyRenderContext");
            var rc=Activator.CreateInstance(type,true);
            type.GetField("m_deviceContext",BindingFlags.Instance|BindingFlags.NonPublic).SetValue(rc,device.ImmediateContext.QueryInterface<DeviceContext1>());
            var state=EngineBindings.Get(rc,"m_state");
            state.GetType().GetField("m_primitiveTopology",BindingFlags.Instance|BindingFlags.NonPublic).SetValue(state,PrimitiveTopology.LineList);
            device.ImmediateContext.InputAssembler.PrimitiveTopology=PrimitiveTopology.LineList;
            var blendDescription=new BlendStateDescription();
            blendDescription.RenderTarget[0]=new RenderTargetBlendDescription { IsBlendEnabled=true,RenderTargetWriteMask=ColorWriteMaskFlags.All,
                BlendOperation=BlendOperation.Add,AlphaBlendOperation=BlendOperation.Add,SourceBlend=BlendOption.SourceAlpha,DestinationBlend=BlendOption.InverseSourceAlpha,
                SourceAlphaBlend=BlendOption.One,DestinationAlphaBlend=BlendOption.Zero };
            using(var texture=DetailVolume.Create(device))
            using(var resource=new ShaderResourceView(device,texture))
            using(var sampler=new SamplerState(device,new SamplerStateDescription { Filter=Filter.MinMagMipLinear,
                AddressU=TextureAddressMode.Wrap,AddressV=TextureAddressMode.Wrap,AddressW=TextureAddressMode.Wrap,MaximumLod=float.MaxValue }))
            using(var targetTexture=new Texture2D(device,new Texture2DDescription { Width=16,Height=16,MipLevels=1,ArraySize=1,Format=SharpDX.DXGI.Format.R8G8B8A8_UNorm,
                SampleDescription=new SharpDX.DXGI.SampleDescription(1,0),Usage=ResourceUsage.Default,BindFlags=BindFlags.RenderTarget }))
            using(var target=new RenderTargetView(device,targetTexture))
            using(var blendState=new BlendState(device,blendDescription))
            {
                var pixel=EngineBindings.Get(rc,"m_pixelShaderStage");
                var vertexStage=EngineBindings.Get(rc,"m_vertexShaderStage");
                EngineBindings.Get<ShaderResourceView[]>(pixel,"m_srvs")[26]=resource;
                EngineBindings.Get<ShaderResourceView[]>(pixel,"m_srvs")[27]=resource;
                EngineBindings.Get<ShaderResourceView[]>(vertexStage,"m_srvs")[26]=resource;
                device.ImmediateContext.PixelShader.SetShaderResource(26,resource);
                device.ImmediateContext.PixelShader.SetShaderResource(27,resource);
                device.ImmediateContext.VertexShader.SetShaderResource(26,resource);
                EngineBindings.Get<ShaderResourceView[]>(pixel,"m_srvs")[23]=resource;
                EngineBindings.Get<SamplerState[]>(pixel,"m_samplers")[13]=sampler;
                device.ImmediateContext.PixelShader.SetShaderResource(23,resource);
                device.ImmediateContext.PixelShader.SetSampler(13,sampler);
                // Targets, blend state and viewport, which the early water pass changes, are read from the same cache
                var stateType=state.GetType();
                const BindingFlags instance=BindingFlags.Instance|BindingFlags.NonPublic;
                ((RenderTargetView[])stateType.GetField("m_rtvs",instance).GetValue(state))[0]=target;
                stateType.GetField("m_rtvsCount",instance).SetValue(state,1);
                stateType.GetField("m_blendState",instance).SetValue(state,blendState);
                stateType.GetField("m_viewport",instance).SetValue(state,new SharpDX.Mathematics.Interop.RawViewportF { X=0,Y=0,Width=16,Height=16,MinDepth=0,MaxDepth=1 });
                device.ImmediateContext.OutputMerger.SetTargets((DepthStencilView)null,target);
                device.ImmediateContext.OutputMerger.SetBlendState(blendState);
                device.ImmediateContext.Rasterizer.SetViewport(0,0,16,16,0,1);
                using(var scope=new PipelineScope(rc))
                {
                    device.ImmediateContext.InputAssembler.PrimitiveTopology=PrimitiveTopology.TriangleList;
                    device.ImmediateContext.PixelShader.SetShaderResource(23,null);
                    device.ImmediateContext.PixelShader.SetShaderResource(26,null);
                    device.ImmediateContext.PixelShader.SetShaderResource(27,null);
                    device.ImmediateContext.VertexShader.SetShaderResource(26,null);
                    device.ImmediateContext.PixelShader.SetSampler(13,null);
                    device.ImmediateContext.OutputMerger.SetTargets((DepthStencilView)null,(RenderTargetView)null);
                    device.ImmediateContext.OutputMerger.SetBlendState(null);
                    device.ImmediateContext.Rasterizer.SetViewport(0,0,4,4,0,1);
                }
                Check(device.ImmediateContext.InputAssembler.PrimitiveTopology==PrimitiveTopology.LineList,"native pipeline state restoration");
                using(var restored=device.ImmediateContext.PixelShader.GetShaderResources(26,1)[0])
                    Check(restored.NativePointer==resource.NativePointer,"hull field slot restoration");
                using(var restored=device.ImmediateContext.PixelShader.GetShaderResources(27,1)[0])
                    Check(restored.NativePointer==resource.NativePointer,"hull flow slot restoration");
                using(var restored=device.ImmediateContext.VertexShader.GetShaderResources(26,1)[0])
                    Check(restored.NativePointer==resource.NativePointer,"hull instance slot restoration");
                using(var restored=device.ImmediateContext.PixelShader.GetShaderResources(23,1)[0])
                    Check(restored.NativePointer==resource.NativePointer,"detail texture slot restoration");
                using(var restored=device.ImmediateContext.PixelShader.GetSamplers(13,1)[0])
                    Check(restored.NativePointer==sampler.NativePointer,"detail sampler restoration");
                var restoredTargets=device.ImmediateContext.OutputMerger.GetRenderTargets(1);
                try { Check(restoredTargets[0]!=null && restoredTargets[0].NativePointer==target.NativePointer,"render target restoration"); }
                finally { foreach(var view in restoredTargets) if(view!=null) view.Dispose(); }
                SharpDX.Mathematics.Interop.RawColor4 factor;int mask;
                using(var restoredBlend=device.ImmediateContext.OutputMerger.GetBlendState(out factor,out mask))
                    Check(restoredBlend!=null && restoredBlend.NativePointer==blendState.NativePointer,"blend state restoration");
                var viewports=device.ImmediateContext.Rasterizer.GetViewports<SharpDX.Mathematics.Interop.RawViewportF>();
                Check(viewports.Length>0 && viewports[0].Width==16 && viewports[0].Height==16,"viewport restoration");
                // Cached depth reads are released natively and in the cache before the early pass writes depth
                EngineBindings.Get<ShaderResourceView[]>(pixel,"m_srvs")[26]=null;
                EngineBindings.Get<ShaderResourceView[]>(pixel,"m_srvs")[27]=null;
                EngineBindings.Get<ShaderResourceView[]>(vertexStage,"m_srvs")[26]=null;
                device.ImmediateContext.PixelShader.SetShaderResource(26,null);
                device.ImmediateContext.PixelShader.SetShaderResource(27,null);
                device.ImmediateContext.VertexShader.SetShaderResource(26,null);
                var compute=EngineBindings.Get(rc,"m_computeShaderStage");
                EngineBindings.Get<ShaderResourceView[]>(pixel,"m_srvs")[23]=null;
                EngineBindings.Get<ShaderResourceView[]>(pixel,"m_srvs")[1]=resource;
                EngineBindings.Get<ShaderResourceView[]>(compute,"m_srvs")[0]=resource;
                device.ImmediateContext.PixelShader.SetShaderResource(1,resource);
                device.ImmediateContext.ComputeShader.SetShaderResource(0,resource);
                Check(EngineBindings.ReleaseDepthReads(rc,device.ImmediateContext,resource,null)==2,"two cached depth reads released");
                Check(EngineBindings.Get<ShaderResourceView[]>(pixel,"m_srvs")[1]==null && EngineBindings.Get<ShaderResourceView[]>(compute,"m_srvs")[0]==null,"depth read cache cleared");
                Check(device.ImmediateContext.PixelShader.GetShaderResources(1,1)[0]==null && device.ImmediateContext.ComputeShader.GetShaderResources(0,1)[0]==null,"depth reads unbound natively");
                Check(EngineBindings.ReleaseDepthReads(rc,device.ImmediateContext,resource,null)==0,"nothing left to release");
                device.ImmediateContext.ClearState();
            }
            EngineBindings.Context(rc).Dispose();
            Console.WriteLine("PASS native state restoration from engine shadow state");
        }

        private static void GpuNoiseTests(Device device,string shaders,string root,string gameShaders)
        {
            var random=new Random(318);
            var input=new V4[512];
            for(int i=0;i<input.Length;i++) input[i]=new V4((float)(random.NextDouble()*360000-180000),
                (float)(random.NextDouble()*360000-180000),(float)(random.NextDouble()*360000-180000),0);
            input[0]=new V4(0,0,0,0);input[1]=new V4(-100,200,-300,0);
            byte[] code=ShaderCompiler.Compile(Path.Combine(root,"Tests"),shaders,"NoiseTests.hlsl","Main","cs_5_0");
            var desc=new BufferDescription(input.Length*16,ResourceUsage.Default,BindFlags.UnorderedAccess|BindFlags.ShaderResource,
                CpuAccessFlags.None,ResourceOptionFlags.BufferStructured,16);
            using(var compute=new ComputeShader(device,code))
            using(var source=Buffer.Create(device,BindFlags.ShaderResource,input,0,ResourceUsage.Default,CpuAccessFlags.None,ResourceOptionFlags.BufferStructured,16))
            using(var sourceView=new ShaderResourceView(device,source))
            using(var output=new Buffer(device,desc))
            using(var outputView=new UnorderedAccessView(device,output))
            using(var staging=new Buffer(device,new BufferDescription(input.Length*16,ResourceUsage.Staging,BindFlags.None,CpuAccessFlags.Read,ResourceOptionFlags.None,0)))
            {
                var ctx=device.ImmediateContext;
                ctx.ComputeShader.Set(compute);ctx.ComputeShader.SetShaderResource(0,sourceView);ctx.ComputeShader.SetUnorderedAccessView(0,outputView);
                ctx.Dispatch(input.Length/64,1,1);
                ctx.ComputeShader.SetUnorderedAccessView(0,null);ctx.ComputeShader.SetShaderResource(0,null);
                ctx.CopyResource(output,staging);
                var map=ctx.MapSubresource(staging,0,MapMode.Read,SharpDX.Direct3D11.MapFlags.None);
                var results=new V4[input.Length];
                try { Utilities.Read(map.DataPointer,results,0,results.Length); } finally { ctx.UnmapSubresource(staging,0); }
                double error=0,derivativeError=0;
                for(int i=0;i<input.Length;i++)
                {
                    var p=input[i];var value=results[i];
                    double expected=FastNoiseLite.GetNoise(p.X,p.Y,p.Z);
                    error=Math.Max(error,Math.Abs(value.X-expected));
                    double derivative=(FastNoiseLite.GetNoise(p.X+.25,p.Y,p.Z)-FastNoiseLite.GetNoise(p.X-.25,p.Y,p.Z))/.5;
                    derivativeError=Math.Max(derivativeError,Math.Abs(value.Y-derivative));
                    Check(!float.IsNaN(value.X) && !float.IsInfinity(value.X),"finite GPU wave height");
                }
                Check(error<.001,"GPU/CPU wave parity error: "+error);
                Check(derivativeError<.0001,"analytic wave derivative error: "+derivativeError);
                Console.WriteLine("PASS WARP GPU vs existing CPU wave sampler (512 samples): max error "+error.ToString("G5")+", derivative "+derivativeError.ToString("G5"));
            }
        }
    }
}
