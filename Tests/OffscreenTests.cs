using System;
using System.Collections.Generic;
using System.IO;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using VRageMath;
using Buffer = SharpDX.Direct3D11.Buffer;
using Device = SharpDX.Direct3D11.Device;
using Matrix = VRageMath.Matrix;

namespace WaterVisuals.Tests
{
    internal static partial class OffscreenTests
    {
        private static int Width=512,Height=288;

        internal sealed class StabilityView
        {
            internal Vector3D Camera;
            internal float Span=1000;
            internal int Rings=128,Sectors=256;
            internal bool Diagnostic=true;
            internal bool Perspective;
            internal bool Benchmark;
            internal string Preview;
            internal float Sunlight=1,EnvironmentLight=1,SceneLight=1,AmbientFactor=1;
        }

        internal static void SealedTests(Device device,byte[] vertex,byte[] pixel,string root)
        {
            float[] baseline=Run(device,vertex,pixel,root,aboveOnly:true);
            var box=new SealedGridSnapshot { GridId=1,WorldToLocal=MatrixD.CreateTranslation(new Vector3D(0,-60000,90)),
                Min=new Vector3I(-8,-4,-12),Size=new Vector3I(16,8,24),GridSize=2.5f };
            box.Bits=new ulong[box.Words];
            for(int x=0;x<16;x++) for(int y=0;y<8;y++) for(int z=0;z<24;z++)
            {
                int cellX=x+box.Min.X;
                if(cellX>=-2 && cellX<=1) continue;
                int index=(x*8+y)*24+z;
                box.Bits[index>>6]|=1UL<<(index&63);
            }
            float[] masked=Run(device,vertex,pixel,root,sealedGrids:new List<SealedGridSnapshot> { box },aboveOnly:true);
            var camera=new Vector3D(0,60003,0);
            var view=Matrix.CreateLookAt(Vector3.Zero,new Vector3(0,-.08f,-1),Vector3.Up);
            var proj=Matrix.CreatePerspectiveFieldOfView(1.05f,Width/(float)Height,.01f,100000);
            Func<Vector3D,Vector2> project=world=>
            {
                var clip=Vector4.Transform(new Vector4((Vector3)(world-camera),1),view*proj);
                return new Vector2((clip.X/clip.W*.5f+.5f)*Width,(1-(clip.Y/clip.W*.5f+.5f))*Height);
            };
            float minX=float.MaxValue,minY=float.MaxValue,maxX=float.MinValue,maxY=float.MinValue;
            foreach(double x in new[] {-20.0,20.0}) foreach(double y in new[] {59990.0,60010.0}) foreach(double z in new[] {-120.0,-60.0})
            {
                var p=project(new Vector3D(x,y,z));
                minX=Math.Min(minX,p.X);maxX=Math.Max(maxX,p.X);minY=Math.Min(minY,p.Y);maxY=Math.Max(maxY,p.Y);
            }
            int removed=0,added=0,changedOutside=0;
            for(int i=0;i<Width*Height;i++)
            {
                int px=i%Width,py=i/Width;
                bool inRect=px>=minX-1 && px<=maxX+1 && py>=minY-1 && py<=maxY+1;
                bool before=baseline[i*4+3]>0,after=masked[i*4+3]>0;
                if(before && !after) { if(inRect) removed++; else changedOutside++; }
                if(!before && after) added++;
                if(!inRect) for(int c=0;c<4;c++) if(baseline[i*4+c]!=masked[i*4+c]) { changedOutside++; break; }
            }
            Func<double,bool> drawnAt=x=>
            {
                var p=project(new Vector3D(x,59999.9,-90));
                int index=(int)p.X+(int)p.Y*Width;
                return masked[index*4+3]>0;
            };
            if(removed<300) throw new Exception("Sealed hull did not remove the surface over it: "+removed+" pixels");
            if(added!=0 || changedOutside!=0) throw new Exception("Sealed mask changed pixels outside the hull: "+changedOutside+" changed, "+added+" added");
            if(!drawnAt(0)) throw new Exception("Water missing inside the open well of the sealed hull");
            if(drawnAt(12) || drawnAt(-12)) throw new Exception("Water drawn inside the sealed hull");
            Console.WriteLine("PASS sealed-compartment mask on the GPU surface: "+removed+" pixels removed over the hull, the open well keeps water, nothing changed elsewhere");
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct AtmosphereFixture
        {
            public Vector3 PlanetCentre; public float AtmosphereRadius;
            public Vector3 BetaRayleigh; public float GroundRadius;
            public Vector3 BetaMie; public float MieG;
            public Vector2 HeightScale; public float PlanetScale, AtmosphereScale;
            public float Intensity, FogIntensity, Desaturation, FogMultiplier;
            public Matrix WorldViewProj;
        }

        internal static void AtmosphereTests(Device device,byte[] vertex,byte[] pixel,string root,string gameShaders)
        {
            const float planetRadius=60000,atmosphereRadius=66000,earth=6360000f;
            const double altitude=300;
            var fixture=new AtmosphereFixture {
                PlanetCentre=new Vector3(0,-(float)(planetRadius+altitude),0),
                AtmosphereRadius=earth*(atmosphereRadius/planetRadius),
                BetaRayleigh=new Vector3(5.8e-6f/20,1.35e-5f/7.5f,3.31e-5f/10),
                GroundRadius=earth*1.01f,
                BetaMie=new Vector3(2e-5f/50),
                MieG=0.9998f,
                HeightScale=new Vector2(8000*10,1200*50),
                PlanetScale=planetRadius/earth,
                AtmosphereScale=(atmosphereRadius-planetRadius)/(planetRadius*0.5f),
                Intensity=6,FogIntensity=1,Desaturation=0,FogMultiplier=0,
                WorldViewProj=Matrix.Identity };
            if(System.Runtime.InteropServices.Marshal.SizeOf(typeof(AtmosphereFixture))!=144) throw new Exception("atmosphere fixture layout");
            var ctx=device.ImmediateContext;
            using(var constants=Buffer.Create(device,BindFlags.ConstantBuffer,ref fixture))
            using(var lut=new Texture2D(device,new Texture2DDescription { Width=512,Height=128,MipLevels=1,ArraySize=1,Format=Format.R32G32_Float,
                SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Default,BindFlags=BindFlags.ShaderResource|BindFlags.UnorderedAccess }))
            using(var lutUav=new UnorderedAccessView(device,lut))
            using(var lutSrv=new ShaderResourceView(device,lut))
            using(var linear=new SamplerState(device,new SamplerStateDescription { Filter=Filter.MinMagMipLinear,AddressU=TextureAddressMode.Clamp,
                AddressV=TextureAddressMode.Clamp,AddressW=TextureAddressMode.Clamp,MaximumLod=float.MaxValue }))
            {
                string atmosphereShaders=Path.Combine(gameShaders,"Transparent","Atmosphere");
                byte[] precompute=ShaderCompiler.Compile(atmosphereShaders,gameShaders,"AtmospherePrecompute.hlsl","__compute_shader","cs_5_0");
                using(var compute=new ComputeShader(device,precompute))
                {
                    ctx.ComputeShader.Set(compute);ctx.ComputeShader.SetConstantBuffer(1,constants);ctx.ComputeShader.SetUnorderedAccessView(0,lutUav);
                    ctx.Dispatch(64,16,1);
                    ctx.ComputeShader.SetUnorderedAccessView(0,null);ctx.ComputeShader.SetConstantBuffer(1,null);ctx.ComputeShader.Set(null);
                }
                ctx.PixelShader.SetSampler(2,linear);
                float[] plain=Run(device,vertex,pixel,root,aboveOnly:true,cameraAltitude:altitude,openView:true);
                var binding=new AtmosphereBinding { Constants=constants,DensityLut=lutSrv,Steps=4,PlanetCenter=Vector3D.Zero };
                float[] hazed=Run(device,vertex,pixel,root,aboveOnly:true,atmosphere:binding,cameraAltitude:altitude,openView:true);
                ctx.PixelShader.SetSampler(2,null);
                var camera=new Vector3D(0,planetRadius+altitude,0);
                var view=Matrix.CreateLookAt(Vector3.Zero,new Vector3(0,-.08f,-1),Vector3.Up);
                var proj=Matrix.CreatePerspectiveFieldOfView(1.05f,Width/(float)Height,.01f,100000);
                Func<double,int> rowAt=distance=>
                {
                    var world=new Vector3D(0,Math.Sqrt(planetRadius*planetRadius-distance*distance),-distance);
                    var clip=Vector4.Transform(new Vector4((Vector3)(world-camera),1),view*proj);
                    return (int)((1-(clip.Y/clip.W*.5f+.5f))*Height);
                };
                int nearRow=rowAt(950)+12,farRow=rowAt(1100);
                int changedNear=0,brighterFar=0,darkerFar=0;double gain=0;
                for(int i=0;i<Width*Height;i++)
                {
                    int row=i/Width;
                    for(int c=0;c<3;c++)
                    {
                        float d=hazed[i*4+c]-plain[i*4+c];
                        if(float.IsNaN(d) || float.IsInfinity(d)) throw new Exception("Nonfinite hazed water output");
                        if(row>=nearRow) { if(d!=0) changedNear++; continue; }
                        if(row>farRow) continue;
                        if(d<-1e-5f) darkerFar++;
                        if(d>1e-4f) { brighterFar++; gain+=d; }
                    }
                }
                if(changedNear!=0) throw new Exception("Atmosphere changed water inside the first kilometre: "+changedNear+" channels");
                if(darkerFar!=0) throw new Exception("Atmosphere darkened distant water: "+darkerFar+" channels");
                if(brighterFar<1000) throw new Exception("Atmosphere did not brighten distant water: "+brighterFar+" channels");
                Console.WriteLine("PASS atmospheric scattering on the water: "+brighterFar+" distant channels brightened (mean +"+(gain/brighterFar).ToString("F4")+"), near water and everything below 1 km untouched");
            }
        }

        // The early pass draws distant water straight into the lit scene with depth, before the engine's atmosphere and
        // clouds. Checked here: every pixel it colours also writes depth (and only those), its coverage matches the
        // transparent-pass draw of the same view, and splitting at 1 km leaves no gap and no overlap between the passes.
        internal static void EarlyPassTests(Device device,byte[] vertex,byte[] pixel,byte[] pixelEarly,string root)
        {
            const double altitude=300;
            float[] fullColors=Run(device,vertex,pixel,root,aboveOnly:true,cameraAltitude:altitude,openView:true);
            float[] nearColors=Run(device,vertex,pixel,root,aboveOnly:true,cameraAltitude:altitude,openView:true,earlySplit:1000);
            var config=new Config { RadialSegments=64,AngularSegments=128 };
            var ctx=device.ImmediateContext;
            float[] allColors=null,allDepth=null,farColors=null,farDepth=null;
            using(var ocean=new OceanRenderer(config,vertex,pixel,pixelEarly))
            using(var scene=ColorTexture(device,Width,Height))
            using(var sceneRtv=new RenderTargetView(device,scene))
            using(var depth=new Texture2D(device,new Texture2DDescription { Width=Width,Height=Height,MipLevels=1,ArraySize=1,
                Format=Format.R32_Typeless,SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Default,
                BindFlags=BindFlags.DepthStencil|BindFlags.ShaderResource }))
            using(var depthWrite=new DepthStencilView(device,depth,new DepthStencilViewDescription { Format=Format.D32_Float,Dimension=DepthStencilViewDimension.Texture2D }))
            using(var depthSrv=new ShaderResourceView(device,depth,new ShaderResourceViewDescription { Format=Format.R32_Float,Dimension=SharpDX.Direct3D.ShaderResourceViewDimension.Texture2D,
                Texture2D=new ShaderResourceViewDescription.Texture2DResource { MipLevels=1 } }))
            using(var cube=new Texture2D(device,new Texture2DDescription { Width=128,Height=128,MipLevels=8,ArraySize=6,Format=Format.R32G32B32A32_Float,
                SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Default,BindFlags=BindFlags.ShaderResource|BindFlags.RenderTarget,
                OptionFlags=ResourceOptionFlags.TextureCube|ResourceOptionFlags.GenerateMipMaps }))
            using(var cubeSrv=new ShaderResourceView(device,cube))
            using(var frame=MakeFrame(device,vertex))
            {
                for(int face=0;face<6;face++)
                    using(var view=new RenderTargetView(device,cube,new RenderTargetViewDescription { Format=Format.R32G32B32A32_Float,
                        Dimension=RenderTargetViewDimension.Texture2DArray,Texture2DArray=new RenderTargetViewDescription.Texture2DArrayResource { FirstArraySlice=face,ArraySize=1,MipSlice=0 } }))
                        ctx.ClearRenderTargetView(view,new RawColor4(.15f,.28f,.48f,1));
                ctx.GenerateMips(cubeSrv);
                ctx.VertexShader.SetConstantBuffer(0,frame);
                ctx.PixelShader.SetConstantBuffer(0,frame);
                var camera=new Vector3D(0,60000+altitude,0);
                var snapshots=new List<SurfaceSnapshot> { new SurfaceSnapshot {
                    Id=1,World=MatrixD.Identity,Surface=new Vector4D(60000,1234,2,altitude),Waves=new Vector4(1,3,1,1),
                    Tide=Vector3D.UnitZ,Appearance=new Vector4(.05f,.18f,.25f,1),Replacing=true } };
                // Both depth modes: the private copy and the direct write into the fixture's own depth view
                foreach(bool direct in new[] {false,true})
                foreach(float split in new[] {0f,1000f})
                {
                    ctx.ClearRenderTargetView(sceneRtv,new RawColor4(.05f,.16f,.2f,1));
                    ctx.ClearDepthStencilView(depthWrite,DepthStencilClearFlags.Depth,0,0);
                    ocean.DrawEarlyNative(device,ctx,scene,sceneRtv,depth,cubeSrv,camera,snapshots,null,null,17,null,split,direct ? depthWrite : null);
                    float[] colors=ReadTexture(device,scene),depths=ReadDepth(device,depth);
                    if(direct)
                    {
                        // The direct write must give exactly what the copy path gave
                        float[] reference=split==0 ? allDepth : farDepth;
                        for(int i=0;i<reference.Length;i++) if((reference[i]>0)!=(depths[i]>0)) throw new Exception("Direct and copied depth writes differ at pixel "+i);
                        continue;
                    }
                    if(split==0) { allColors=colors;allDepth=depths; }
                    else { farColors=colors;farDepth=depths; }
                }
                ctx.ClearState();
            }
            float[] background={.05f,.16f,.2f};
            Func<float[],int,bool> coloured=(colors,i)=>Math.Abs(colors[i*4]-background[0])>1e-5f || Math.Abs(colors[i*4+1]-background[1])>1e-5f || Math.Abs(colors[i*4+2]-background[2])>1e-5f;
            int drawnAll=0,depthMismatch=0,coverageMismatch=0,overlap=0,unionMismatch=0,drawnFar=0,drawnNear=0;
            for(int i=0;i<Width*Height;i++)
            {
                for(int c=0;c<4;c++) if(float.IsNaN(allColors[i*4+c]) || float.IsInfinity(allColors[i*4+c])) throw new Exception("Nonfinite early-pass output");
                bool all=coloured(allColors,i), wroteDepth=allDepth[i]>0, full=fullColors[i*4+3]>0;
                bool far=farDepth[i]>0, near=nearColors[i*4+3]>0;
                if(all) drawnAll++;
                if(all!=wroteDepth) depthMismatch++;
                if(all!=full) coverageMismatch++;
                if(far) drawnFar++;
                if(near) drawnNear++;
                if(far && near) overlap++;
                if((far || near)!=full) unionMismatch++;
            }
            double pixels=(double)Width*Height;
            if(drawnAll<pixels/8) throw new Exception("Early pass did not cover the expected view: "+drawnAll);
            if(depthMismatch/pixels>0.002) throw new Exception("Early-pass colour and depth coverage differ: "+depthMismatch+" pixels");
            if(coverageMismatch/pixels>0.005) throw new Exception("Early pass covers a different area than the transparent pass: "+coverageMismatch+" pixels");
            if(overlap!=0) throw new Exception("Near and far water passes overlap: "+overlap+" pixels");
            if(unionMismatch/pixels>0.002) throw new Exception("Near and far water passes leave gaps: "+unionMismatch+" pixels");
            if(drawnFar<1000 || drawnNear<1000) throw new Exception("Split did not place water in both passes: far "+drawnFar+", near "+drawnNear);
            Console.WriteLine("PASS early water pass: "+drawnAll+" pixels drawn with depth into the lit scene (coverage mismatch "+coverageMismatch+", depth mismatch "+depthMismatch+"); 1 km split: "+drawnFar+" far + "+drawnNear+" near, no overlap, "+unionMismatch+" gap pixels");
        }

        private static float[] ReadDepth(Device device,Texture2D texture)
        {
            var desc=texture.Description;desc.Usage=ResourceUsage.Staging;desc.BindFlags=BindFlags.None;desc.CpuAccessFlags=CpuAccessFlags.Read;
            using(var staging=new Texture2D(device,desc))
            {
                var context=device.ImmediateContext;context.CopyResource(texture,staging);
                var map=context.MapSubresource(staging,0,MapMode.Read,SharpDX.Direct3D11.MapFlags.None);
                var values=new float[Width*Height];
                try { for(int y=0;y<Height;y++) Utilities.Read(IntPtr.Add(map.DataPointer,y*map.RowPitch),values,y*Width,Width); }
                finally { context.UnmapSubresource(staging,0); }
                return values;
            }
        }

        internal static float[] Run(Device device,byte[] vertex,byte[] pixel,string root,DeviceContext deferredContext=null,bool shoreline=false,
            bool cliff=false,bool foamDiagnostic=false,bool foamEnabled=true,bool bodyDiagnostic=false,float lightScale=1,float scatteringStrength=.12f,
            StabilityView stability=null,List<SealedGridSnapshot> sealedGrids=null,bool aboveOnly=false,AtmosphereBinding atmosphere=default(AtmosphereBinding),double cameraAltitude=3,bool openView=false,
            float? earlySplit=null,HullEffects hullEffects=null,HullShaders hullShaders=null,bool hullOccluder=false)
        {
            var config=new Config { RadialSegments=64,AngularSegments=128,ScatteringStrength=scatteringStrength };
            if(stability!=null) { config.RadialSegments=stability.Rings;config.AngularSegments=stability.Sectors; }
            var context=deferredContext ?? device.ImmediateContext;
            using(var ocean=new OceanRenderer(config,vertex,pixel))
            using(var scene=ColorTexture(device,Width,Height))
            using(var sceneRtv=new RenderTargetView(device,scene))
            using(var accum=ColorTexture(device,Width,Height))
            using(var accumRtv=new RenderTargetView(device,accum))
            using(var cover=ColorTexture(device,Width,Height))
            using(var coverRtv=new RenderTargetView(device,cover))
            using(var depth=new Texture2D(device,new Texture2DDescription { Width=Width,Height=Height,MipLevels=1,ArraySize=1,
                Format=Format.R32_Typeless,SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Default,
                BindFlags=BindFlags.DepthStencil|BindFlags.ShaderResource }))
            using(var depthWrite=new DepthStencilView(device,depth,new DepthStencilViewDescription { Format=Format.D32_Float,Dimension=DepthStencilViewDimension.Texture2D }))
            using(var depthRead=new DepthStencilView(device,depth,new DepthStencilViewDescription { Format=Format.D32_Float,Dimension=DepthStencilViewDimension.Texture2D,Flags=DepthStencilViewFlags.ReadOnlyDepth }))
            using(var depthSrv=new ShaderResourceView(device,depth,new ShaderResourceViewDescription { Format=Format.R32_Float,Dimension=SharpDX.Direct3D.ShaderResourceViewDimension.Texture2D,
                Texture2D=new ShaderResourceViewDescription.Texture2DResource { MipLevels=1 } }))
            using(var cube=new Texture2D(device,new Texture2DDescription { Width=128,Height=128,MipLevels=8,ArraySize=6,Format=Format.R32G32B32A32_Float,
                SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Default,BindFlags=BindFlags.ShaderResource|BindFlags.RenderTarget,
                OptionFlags=ResourceOptionFlags.TextureCube|ResourceOptionFlags.GenerateMipMaps }))
            using(var cubeSrv=new ShaderResourceView(device,cube))
            using(var frame=MakeFrame(device,vertex))
            using(var blend=new BlendState(device,Blend()))
            {
                ocean.EnsureResources(device);
                if(hullEffects!=null) ocean.Hull=new HullEffectRenderer(config,hullEffects,hullShaders);
                for(int face=0;face<6;face++)
                    using(var view=new RenderTargetView(device,cube,new RenderTargetViewDescription { Format=Format.R32G32B32A32_Float,
                        Dimension=RenderTargetViewDimension.Texture2DArray,Texture2DArray=new RenderTargetViewDescription.Texture2DArrayResource { FirstArraySlice=face,ArraySize=1,MipSlice=0 } }))
                        context.ClearRenderTargetView(view,new RawColor4(.15f*(stability==null ? 1 : stability.EnvironmentLight),
                            .28f*(stability==null ? 1 : stability.EnvironmentLight),.48f*(stability==null ? 1 : stability.EnvironmentLight),1));
                float sceneLight=stability==null ? 1 : stability.SceneLight;
                context.ClearRenderTargetView(sceneRtv,new RawColor4(.05f*sceneLight,.16f*sceneLight,.2f*sceneLight,1));
                context.ClearDepthStencilView(depthWrite,DepthStencilClearFlags.Depth,openView ? 0 : .01f/100f,0);
                if(stability!=null)
                {
                    context.ClearDepthStencilView(depthWrite,DepthStencilClearFlags.Depth,0,0);
                    UpdateFrame(context,frame,vertex,false,stability:stability);
                    if(hullOccluder) FillHullFixture(context,scene,depth,stability);
                }
                if(shoreline)
                {
                    FillShoreFixture(context,scene,depth,cube,cliff);
                    UpdateFrame(context,frame,vertex,false,true,cliff);
                }
                context.GenerateMips(cubeSrv);
                if(bodyDiagnostic) UpdateFrame(context,frame,vertex,false,lightScale:lightScale);
                context.Rasterizer.SetViewport(0,0,Width,Height);
                context.VertexShader.SetConstantBuffer(0,frame);
                context.PixelShader.SetConstantBuffer(0,frame);
                context.OutputMerger.SetBlendState(blend);
                var snapshots=new List<SurfaceSnapshot> { new SurfaceSnapshot {
                    Id=1,World=MatrixD.Identity,Surface=new Vector4D(60000,1234,2,3),Waves=new Vector4(1,3,1,1),
                    Tide=Vector3D.UnitZ,Appearance=new Vector4(.05f,.18f,.25f,1),Replacing=true } };
                if(foamDiagnostic)
                {
                    var flat=snapshots[0]; flat.Waves=new Vector4(0,3,foamEnabled ? 1 : 0,1);
                    flat.Surface.Z=0;snapshots[0]=flat;
                }
                if(stability!=null)
                {
                    var waves=snapshots[0]; waves.Waves.X=5;waves.Surface.Z=0;
                    waves.Surface.W=stability.Camera.Length()-60000;snapshots[0]=waves;
                    if(hullEffects!=null) { waves.Waves.X=.4f;snapshots[0]=waves; }
                }
                float[] previousColors=null;
                int drawIndex=0;
                foreach(bool underwater in aboveOnly || bodyDiagnostic || stability!=null ? new[] {false} : shoreline ? new[] {false,false} : new[] {false,true})
                {
                    context.ClearRenderTargetView(accumRtv,new RawColor4(0,0,0,0));
                    context.ClearRenderTargetView(coverRtv,new RawColor4(1,1,1,1));
                    context.OutputMerger.SetTargets(depthRead,accumRtv,coverRtv);
                    var surface=snapshots[0];surface.Surface.W=underwater ? -1 : 3;snapshots[0]=surface;
                    if(underwater) UpdateFrame(context,frame,vertex,true);
                    var camera=stability!=null ? stability.Camera : new Vector3D(0,underwater ? 59999 : cliff ? 60012 : 60000+cameraAltitude,0);
                    Action draw=()=> {
                        if(ocean.Hull!=null)
                        {
                            ocean.Hull.Prepare(device,context,camera,snapshots);
                            context.OutputMerger.SetTargets(depthRead,accumRtv,coverRtv);
                            context.OutputMerger.SetBlendState(blend);
                            context.Rasterizer.SetViewport(0,0,Width,Height);
                        }
                        ocean.DrawNative(device,context,scene,depthSrv,cubeSrv,camera,snapshots,null,null,17+drawIndex*2,sealedGrids,atmosphere,earlySplit);
                    };
                    draw();
                    if(stability!=null && stability.Benchmark)
                    {
                        Action frameDraw=()=> {
                            context.ClearRenderTargetView(accumRtv,new RawColor4(0,0,0,0));
                            context.ClearRenderTargetView(coverRtv,new RawColor4(1,1,1,1));
                            context.PixelShader.SetShaderResource(20,null);
                            draw();
                        };
                        MeasureGpu(context,frameDraw);
                    }
                    context.OutputMerger.SetTargets((DepthStencilView)null,new RenderTargetView[0]);
                    context.PixelShader.SetShaderResources(20,new ShaderResourceView[6]);
                    if(deferredContext!=null)
                        using(var commands=context.FinishCommandList(true)) device.ImmediateContext.ExecuteCommandList(commands,false);
                    float[] colors=ReadTexture(device,accum),coverage=ReadTexture(device,cover);
                    int drawn=0;
                    for(int i=0;i<Width*Height;i++)
                    {
                        for(int c=0;c<4;c++)
                            if(float.IsNaN(colors[i*4+c]) || float.IsInfinity(colors[i*4+c])) throw new Exception("Nonfinite water output");
                        if(stability!=null && stability.Diagnostic ? colors[i*4+1]>.5f : colors[i*4+3]>0) drawn++;
                        if(coverage[i*4]<0 || coverage[i*4]>1.0001) throw new Exception("Invalid transparency coverage");
                    }
                    if(drawn<Width*Height/8) throw new Exception("Water pass did not cover the expected view: "+drawn);
                    if(foamDiagnostic)
                    {
                        CheckFoam(colors,cliff,foamEnabled);
                        if(foamEnabled) SaveFoamPreview(Path.Combine(root,"bin","foam-mask-"+(cliff ? "cliff" : "shore")+"-"+drawIndex+".png"),colors);
                    }
                    if(bodyDiagnostic) CheckBodyColor(colors,lightScale,scatteringStrength);
                    if(stability!=null && stability.Preview!=null)
                    {
                        if(stability.Diagnostic) SaveCrestPreview(Path.Combine(root,"bin",stability.Preview),colors);
                        else SavePreview(Path.Combine(root,"bin",stability.Preview),colors,coverage,hullOccluder ? ReadTexture(device,scene) : null);
                    }
                    if(stability==null && !underwater && !foamDiagnostic && !bodyDiagnostic) SavePreview(Path.Combine(root,"bin",atmosphere.Valid ? "offscreen-atmosphere.png" : sealedGrids!=null ? "offscreen-sealed.png" : shoreline ? "offscreen-"+(cliff ? "cliff" : "shore")+"-"+drawIndex+".png" : "offscreen-water.png"),colors,coverage,
                        shoreline ? ReadTexture(device,scene) : null);
                    if(shoreline && previousColors!=null && (!foamDiagnostic || foamEnabled))
                    {
                        double motion=0; for(int i=0;i<colors.Length;i++) motion+=Math.Abs(colors[i]-previousColors[i]);
                        if(motion/colors.Length<.00001) throw new Exception("Water detail did not animate");
                        Console.WriteLine("PASS moving ripples and foam in synthetic shoreline fixture");
                    }
                    previousColors=colors;drawIndex++;
                    Console.WriteLine("PASS actual D3D11 "+(deferredContext!=null ? "deferred" : "immediate")+" water draw, "+(underwater ? "underwater" : "above water")+": "+drawn+" finite shaded pixels");
                }
                context.ClearState();
                return previousColors;
            }
        }

        internal static void Benchmark(Device device,byte[] vertex,byte[] pixel,string root)
        {
            int oldWidth=Width,oldHeight=Height;
            try
            {
                Width=1920;Height=1080;
                Run(device,vertex,pixel,root,stability:new StabilityView { Camera=new Vector3D(0,60030,0),
                    Perspective=true,Diagnostic=false,Benchmark=true });
            }
            finally { Width=oldWidth;Height=oldHeight; }
        }

        private static void MeasureGpu(DeviceContext context,Action draw)
        {
            Console.WriteLine("Synthetic 1080p GPU water pass including scene copy and target clears: "+
                TimeGpu(context,draw).ToString("F3")+" ms (64 draws; not in-game frame time)");
        }

        private static double TimeGpu(DeviceContext context,Action draw)
        {
            for(int i=0;i<8;i++) draw();
            using(var disjoint=new Query(context.Device,new QueryDescription { Type=QueryType.TimestampDisjoint }))
            using(var start=new Query(context.Device,new QueryDescription { Type=QueryType.Timestamp }))
            using(var end=new Query(context.Device,new QueryDescription { Type=QueryType.Timestamp }))
            {
                context.Begin(disjoint);context.End(start);
                const int count=64;
                for(int i=0;i<count;i++) draw();
                context.End(end);context.End(disjoint);context.Flush();
                var timer=System.Diagnostics.Stopwatch.StartNew();
                while(!context.IsDataAvailable(disjoint))
                {
                    if(timer.Elapsed.TotalSeconds>10) throw new Exception("GPU timing query timed out");
                    System.Threading.Thread.Sleep(1);
                }
                var timing=context.GetData<QueryDataTimestampDisjoint>(disjoint);
                if(timing.Disjoint) throw new Exception("GPU clocks changed during benchmark; timing invalid");
                long first=context.GetData<long>(start),last=context.GetData<long>(end);
                return (last-first)*1000.0/timing.Frequency/count;
            }
        }

        // GPU cost of each water path at 1080p with engine-like targets (16-bit HDR colour, 32-bit depth with stencil):
        // the transparent pass alone, the early pass with its depth copies, the early pass writing depth directly, and
        // the 1 km split for both. Clears and the scene copy are included, the engine's own passes are not.
        internal static void BenchmarkPasses(Device device,byte[] vertex,byte[] pixel,byte[] pixelEarly,string root)
        {
            int oldWidth=Width,oldHeight=Height;
            Width=1920;Height=1080;
            try
            {
                var config=new Config { RadialSegments=128,AngularSegments=256 };
                var ctx=device.ImmediateContext;
                using(var ocean=new OceanRenderer(config,vertex,pixel,pixelEarly))
                using(var scene=new Texture2D(device,new Texture2DDescription { Width=Width,Height=Height,MipLevels=1,ArraySize=1,Format=Format.R16G16B16A16_Float,
                    SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Default,BindFlags=BindFlags.RenderTarget|BindFlags.ShaderResource }))
                using(var sceneRtv=new RenderTargetView(device,scene))
                using(var accum=ColorTexture(device,Width,Height))
                using(var accumRtv=new RenderTargetView(device,accum))
                using(var cover=ColorTexture(device,Width,Height))
                using(var coverRtv=new RenderTargetView(device,cover))
                using(var depth=new Texture2D(device,new Texture2DDescription { Width=Width,Height=Height,MipLevels=1,ArraySize=1,
                    Format=Format.R32G8X24_Typeless,SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Default,
                    BindFlags=BindFlags.DepthStencil|BindFlags.ShaderResource }))
                using(var depthWrite=new DepthStencilView(device,depth,new DepthStencilViewDescription { Format=Format.D32_Float_S8X24_UInt,Dimension=DepthStencilViewDimension.Texture2D }))
                using(var depthRead=new DepthStencilView(device,depth,new DepthStencilViewDescription { Format=Format.D32_Float_S8X24_UInt,Dimension=DepthStencilViewDimension.Texture2D,
                    Flags=DepthStencilViewFlags.ReadOnlyDepth|DepthStencilViewFlags.ReadOnlyStencil }))
                using(var depthSrv=new ShaderResourceView(device,depth,new ShaderResourceViewDescription { Format=Format.R32_Float_X8X24_Typeless,
                    Dimension=SharpDX.Direct3D.ShaderResourceViewDimension.Texture2D,Texture2D=new ShaderResourceViewDescription.Texture2DResource { MipLevels=1 } }))
                using(var cube=new Texture2D(device,new Texture2DDescription { Width=128,Height=128,MipLevels=8,ArraySize=6,Format=Format.R32G32B32A32_Float,
                    SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Default,BindFlags=BindFlags.ShaderResource|BindFlags.RenderTarget,
                    OptionFlags=ResourceOptionFlags.TextureCube|ResourceOptionFlags.GenerateMipMaps }))
                using(var cubeSrv=new ShaderResourceView(device,cube))
                using(var frame=MakeFrame(device,vertex))
                using(var blend=new BlendState(device,Blend()))
                {
                    for(int face=0;face<6;face++)
                        using(var view=new RenderTargetView(device,cube,new RenderTargetViewDescription { Format=Format.R32G32B32A32_Float,
                            Dimension=RenderTargetViewDimension.Texture2DArray,Texture2DArray=new RenderTargetViewDescription.Texture2DArrayResource { FirstArraySlice=face,ArraySize=1,MipSlice=0 } }))
                            ctx.ClearRenderTargetView(view,new RawColor4(.15f,.28f,.48f,1));
                    ctx.GenerateMips(cubeSrv);
                    ctx.VertexShader.SetConstantBuffer(0,frame);
                    ctx.PixelShader.SetConstantBuffer(0,frame);
                    const double altitude=300;
                    var camera=new Vector3D(0,60000+altitude,0);
                    var snapshots=new List<SurfaceSnapshot> { new SurfaceSnapshot {
                        Id=1,World=MatrixD.Identity,Surface=new Vector4D(60000,1234,2,altitude),Waves=new Vector4(1,3,1,1),
                        Tide=Vector3D.UnitZ,Appearance=new Vector4(.05f,.18f,.25f,1),Replacing=true } };
                    Action clear=()=>
                    {
                        ctx.ClearRenderTargetView(sceneRtv,new RawColor4(.05f,.16f,.2f,1));
                        ctx.ClearDepthStencilView(depthWrite,DepthStencilClearFlags.Depth|DepthStencilClearFlags.Stencil,0,0);
                        ctx.ClearRenderTargetView(accumRtv,new RawColor4(0,0,0,0));
                        ctx.ClearRenderTargetView(coverRtv,new RawColor4(1,1,1,1));
                        ctx.Rasterizer.SetViewport(0,0,Width,Height);
                    };
                    Action<float?> transparent=split=>
                    {
                        ctx.OutputMerger.SetTargets(depthRead,accumRtv,coverRtv);
                        ctx.OutputMerger.SetBlendState(blend);
                        ocean.DrawNative(device,ctx,scene,depthSrv,cubeSrv,camera,snapshots,null,null,17,null,default(AtmosphereBinding),split);
                        ctx.OutputMerger.SetTargets((DepthStencilView)null,new RenderTargetView[0]);
                        ctx.PixelShader.SetShaderResource(21,null);
                    };
                    Action<float,bool> early=(split,direct)=>
                        ocean.DrawEarlyNative(device,ctx,scene,sceneRtv,depth,cubeSrv,camera,snapshots,null,null,17,null,split,direct ? depthWrite : null);
                    var results=new List<KeyValuePair<string,double>>();
                    Action<string,Action> time=(name,draw)=>results.Add(new KeyValuePair<string,double>(name,TimeGpu(ctx,()=>{ clear(); draw(); })));
                    time("clears only",()=>{ });
                    time("transparent pass, all water (0.6.x)",()=>transparent(null));
                    time("early pass, all water, depth copies",()=>early(0,false));
                    time("early pass, all water, direct depth",()=>early(0,true));
                    time("1 km split, depth copies (0.7.0)",()=>{ early(1000,false);transparent(1000); });
                    time("1 km split, direct depth",()=>{ early(1000,true);transparent(1000); });
                    double clears=results[0].Value;
                    Console.WriteLine("Synthetic 1080p GPU cost per frame (64 draws, clears subtracted, not in-game frame time):");
                    foreach(var result in results) if(result.Key!="clears only")
                        Console.WriteLine("  "+result.Key.PadRight(44)+(result.Value-clears).ToString("F3")+" ms");
                    ctx.ClearState();
                }
            }
            finally { Width=oldWidth;Height=oldHeight; }
        }

        internal static void StabilityTests(Device device,byte[] vertex,byte[] pixel,byte[] diagnostic,string root)
        {
            foreach(float span in new[] {1000f,6000f})
            {
                var view=new StabilityView { Camera=new Vector3D(251,60000+span*.5,13),Span=span,
                    Preview="stability-crests-"+span+".png" };
                float[] start=Run(device,vertex,diagnostic,root,stability:view);
                view.Camera.X+=span/Width*10;view.Preview=null;
                float[] moved=Run(device,vertex,diagnostic,root,stability:view);
                CompareStability(start,moved,10,"camera translation, "+span+" m view");
                view.Camera.X-=span/Width*10;view.Rings=64;view.Sectors=128;
                float[] coarse=Run(device,vertex,diagnostic,root,stability:view);
                CompareStability(start,coarse,0,"mesh density, "+span+" m view");
                view.Rings=128;view.Sectors=256;view.Diagnostic=false;view.Preview="stability-water-"+span+".png";
                Run(device,vertex,pixel,root,stability:view);
            }
            foreach(float altitude in new[] {30f,200f,2000f})
            {
                var view=new StabilityView { Camera=new Vector3D(0,60000+altitude,0),Perspective=true,
                    Preview="stability-angled-crests-"+altitude+".png" };
                float[] start=Run(device,vertex,diagnostic,root,stability:view);
                view.Rings=64;view.Sectors=128;view.Preview=null;
                float[] coarse=Run(device,vertex,diagnostic,root,stability:view);
                CompareStability(start,coarse,0,"distant angled mesh density, altitude "+altitude,altitude);
                view.Rings=128;view.Sectors=256;view.Diagnostic=false;view.Preview="stability-angled-water-"+altitude+".png";
                Run(device,vertex,pixel,root,stability:view);
            }
        }

        private static void CompareStability(float[] first,float[] second,int shift,string name,float altitude=0)
        {
            double normalError=0,foamError=0,foamSum=0;int count=0;
            var inverse=Matrix.Invert(Matrix.CreateLookAt(Vector3.Zero,new Vector3(0,-.25f,-1),Vector3.Up));
            double tan=Math.Tan(1.05/2);
            for(int y=16;y<Height-16;y++) for(int x=16+shift;x<Width-16;x++)
            {
                if(altitude>0)
                {
                    var ray=Vector3D.TransformNormal(Vector3D.Normalize(new Vector3D(((x+.5)/Width*2-1)*tan*Width/Height,
                        (1-(y+.5)/Height*2)*tan,-1)),inverse);
                    double rayDot=ray.Y*(60000+altitude),offset=altitude*(120000+altitude),discriminant=rayDot*rayDot-offset;
                    if(rayDot>=0 || discriminant<1 || offset/(-rayDot+Math.Sqrt(discriminant))<350) continue;
                }
                int a=(y*Width+x)*4,b=(y*Width+x-shift)*4;
                if(first[a+1]<.5 || second[b+1]<.5) continue;
                double e=0;for(int c=0;c<3;c++) e+=Math.Pow(first[a+c]-second[b+c],2);
                normalError+=Math.Sqrt(e);foamError+=Math.Abs(first[a+3]-second[b+3]);foamSum+=first[a+3];count++;
            }
            normalError/=Math.Max(count,1);foamError/=Math.Max(count,1);
            Console.WriteLine("Stability "+name+": normal error "+normalError.ToString("F6")+", foam error "+foamError.ToString("F6")+", mean foam "+(foamSum/Math.Max(count,1)).ToString("F6"));
            if(count<(altitude>0 ? 1000 : Width*Height/2)) throw new Exception("Stability fixture did not cover enough water");
            if(normalError>.004 || foamError>.0015) throw new Exception("Camera/grid changed the frozen water field: "+name);
            if(foamSum/count<.0001) throw new Exception("High-wave stability fixture did not exercise crest foam");
            Console.WriteLine("PASS stable high-wave normals and foam: "+name);
        }

        private static void SaveCrestPreview(string path,float[] values)
        {
            var foam=new float[values.Length];
            for(int i=0;i<Width*Height;i++) foam[i*4]=Math.Min(1,values[i*4+3]*8);
            SaveFoamPreview(path,foam);
        }

        private static void CheckBodyColor(float[] colors,float lightScale,float strength)
        {
            double budget=Math.Pow(.25,2.2)*strength*(1.2*lightScale/Math.PI+.48*.35);
            float peak=0;
            for(int i=0;i<Width*Height;i++) for(int channel=0;channel<3;channel++)
                peak=Math.Max(peak,colors[i*4+channel]);
            if(peak>budget+0.00001) throw new Exception("Body color exceeds the established scattering budget: "+peak+" > "+budget);
            if(strength>0 && peak<0.00001) throw new Exception("Body-color diagnostic did not exercise scattering");
            Console.WriteLine("PASS body color at "+lightScale+"x sunlight, scattering "+strength+": peak "+peak.ToString("F6")+", budget "+budget.ToString("F6"));
        }

        private static void SaveFoamPreview(string path,float[] values)
        {
            using(var bitmap=new System.Drawing.Bitmap(Width,Height))
            {
                for(int i=0;i<Width*Height;i++)
                {
                    int density=(int)(Math.Max(0,Math.Min(1,values[i*4]))*255);
                    bitmap.SetPixel(i%Width,i/Width,System.Drawing.Color.FromArgb(density,density,density));
                }
                bitmap.Save(path,System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        private static void CheckFoam(float[] colors,bool cliff,bool enabled)
        {
            int band=0,deep=0,rim=0; double bandSum=0,rimSum=0;
            for(int i=0;i<Width*Height;i++)
            {
                if(colors[i*4+3]<.5f) continue;
                float foam=colors[i*4],distance=colors[i*4+1],depth=colors[i*4+2];
                if(!enabled && foam>0.00001f) throw new Exception("Disabled foam still rendered");
                if(distance>.35f && distance<1.2f && depth>.035f) { band++;bandSum+=foam; }
                if(distance>.06f && distance<.3f && depth>.025f) { rim++;rimSum+=foam; }
                if(distance>3 && depth>6)
                {
                    deep++;
                    if(foam>.001f) throw new Exception("Shore foam leaked into deep open water: "+foam+", distance "+distance+", depth "+depth+", pixel "+(i%Width)+","+(i/Width));
                }
            }
            if(band<40 || rim<10 || deep<100) throw new Exception("Foam fixture did not exercise contact and deep water: "+band+"/"+rim+"/"+deep);
            if(enabled && (bandSum/band<.15 || rimSum/rim<.5))
                throw new Exception("Insufficient visible shoreline foam: band "+bandSum/band+", rim "+rimSum/rim);
            Console.WriteLine("PASS "+(cliff ? "steep rock" : "sloping beach")+" foam "+(enabled ? "coverage" : "disabled")+
                ": band "+(bandSum/band).ToString("F3")+", rim "+(rimSum/rim).ToString("F3")+", "+deep+" deep pixels clear");
        }

        private static Texture2D ColorTexture(Device d,int w,int h)
        { return new Texture2D(d,new Texture2DDescription { Width=w,Height=h,MipLevels=1,ArraySize=1,Format=Format.R32G32B32A32_Float,
            SampleDescription=new SampleDescription(1,0),Usage=ResourceUsage.Default,BindFlags=BindFlags.RenderTarget|BindFlags.ShaderResource }); }

        private static BlendStateDescription Blend()
        {
            var d=new BlendStateDescription { IndependentBlendEnable=true };
            for(int i=0;i<2;i++) d.RenderTarget[i]=new RenderTargetBlendDescription { IsBlendEnabled=true,RenderTargetWriteMask=ColorWriteMaskFlags.All,
                BlendOperation=BlendOperation.Add,AlphaBlendOperation=BlendOperation.Add,SourceBlend=i==0 ? BlendOption.One : BlendOption.Zero,
                SourceAlphaBlend=i==0 ? BlendOption.One : BlendOption.Zero,DestinationBlend=i==0 ? BlendOption.One : BlendOption.InverseSourceColor,
                DestinationAlphaBlend=i==0 ? BlendOption.One : BlendOption.InverseSourceAlpha };
            return d;
        }

        private static Buffer MakeFrame(Device device,byte[] code)
        {
            using(var reflection=new ShaderReflection(code))
            {
                var buffer=new Buffer(device,reflection.GetConstantBuffer("Frame").Description.Size,ResourceUsage.Default,BindFlags.ConstantBuffer,CpuAccessFlags.None,ResourceOptionFlags.None,0);
                UpdateFrame(device.ImmediateContext,buffer,code,false);
                return buffer;
            }
        }

        private static void UpdateFrame(DeviceContext context,Buffer buffer,byte[] code,bool underwater,bool shoreline=false,bool cliff=false,float lightScale=1,
            StabilityView stability=null)
        {
            using(var reflection=new ShaderReflection(code))
            using(var stream=new DataStream(buffer.Description.SizeInBytes,true,true))
            {
                stream.WriteRange(new byte[buffer.Description.SizeInBytes]);
                var type=reflection.GetConstantBuffer("Frame").GetVariable("frame_").GetVariableType();
                var view=Matrix.CreateLookAt(Vector3.Zero,new Vector3(0,underwater ? .35f : cliff ? -.7f : shoreline ? -.35f : -.08f,-1),Vector3.Up);
                var proj=Matrix.CreatePerspectiveFieldOfView(1.05f,Width/(float)Height,.01f,100000);
                proj.M33=0;proj.M43=.01f;
                if(stability!=null)
                {
                    if(stability.Perspective) view=Matrix.CreateLookAt(Vector3.Zero,new Vector3(0,-.25f,-1),Vector3.Up);
                    else
                    {
                        view=Matrix.CreateLookAt(Vector3.Zero,Vector3.Down,Vector3.Forward);
                        proj=Matrix.CreateOrthographic(stability.Span,stability.Span*Height/Width,100000,.01f);
                    }
                }
                PutMatrix(stream,type,"view_matrix",view);PutMatrix(stream,type,"projection_matrix",proj);
                PutMatrix(stream,type,"view_projection_matrix",view*proj);PutMatrix(stream,type,"inv_view_matrix",Matrix.Invert(view));
                PutMatrix(stream,type,"inv_proj_matrix",Matrix.Invert(proj));PutMatrix(stream,type,"inv_view_proj_matrix",Matrix.Invert(view*proj));
                Put(stream,type,"Screen","resolution",new Vector2(Width,Height));
                Put(stream,type,"Light","directionalLightVec",Vector3.Normalize(new Vector3(.3f,-.7f,.4f)));
                float sunScale=stability==null ? 1 : stability.Sunlight;
                Put(stream,type,"Light","directionalLightColor",new Vector3(1.2f,1.1f,1)*lightScale*sunScale);
                Put(stream,type,"Light","directionalLightSpecularColor",new Vector3(1.2f,1.1f,1)*sunScale);
                Put(stream,type,"Light","ambientDiffuseFactor",stability==null ? 1f : stability.AmbientFactor);
                Put(stream,type,"Light","directionalLightSpecularFactor",1f);
                stream.Position=0;context.UpdateSubresource(new DataBox(stream.DataPointer,0,0),buffer,0);
            }
        }

        private static void PutMatrix(DataStream stream,ShaderReflectionType type,string name,Matrix value)
        { Put(stream,type,"Environment",name,Matrix.Transpose(value)); }
        private static void Put<T>(DataStream stream,ShaderReflectionType root,string parent,string name,T value) where T:struct
        {
            var group=root.GetMemberType(parent);var member=group.GetMemberType(name);
            stream.Position=group.Description.Offset+member.Description.Offset;stream.Write(value);
        }

        private static float[] ReadTexture(Device device,Texture2D texture)
        {
            var desc=texture.Description;desc.Usage=ResourceUsage.Staging;desc.BindFlags=BindFlags.None;desc.CpuAccessFlags=CpuAccessFlags.Read;
            using(var staging=new Texture2D(device,desc))
            {
                var context=device.ImmediateContext;context.CopyResource(texture,staging);
                var map=context.MapSubresource(staging,0,MapMode.Read,SharpDX.Direct3D11.MapFlags.None);
                var values=new float[Width*Height*4];
                try { for(int y=0;y<Height;y++) Utilities.Read(IntPtr.Add(map.DataPointer,y*map.RowPitch),values,y*Width*4,Width*4); }
                finally { context.UnmapSubresource(staging,0); }
                return values;
            }
        }

        private static void FillShoreFixture(DeviceContext context,Texture2D scene,Texture2D depth,Texture2D cube,bool cliff)
        {
            var view=Matrix.CreateLookAt(Vector3.Zero,new Vector3(0,cliff ? -.7f : -.35f,-1),Vector3.Up);
            var inverse=Matrix.Invert(view);
            float tan=(float)Math.Tan(1.05f/2);
            var pixels=new Vector4[Width*Height];var distances=new float[pixels.Length];
            for(int y=0;y<Height;y++) for(int x=0;x<Width;x++)
            {
                var ray=Vector3.TransformNormal(Vector3.Normalize(new Vector3(((x+.5f)/Width*2-1)*tan*Width/Height,
                    (1-(y+.5f)/Height*2)*tan,-1)),inverse);
                float t=(cliff ? -27 : -6)/(ray.Y-(cliff ? 3 : .22f)*ray.X);
                Vector3 color=Sky(ray);
                if(t>0 && t<2000)
                {
                    Vector3 hit=ray*t;
                    float grain=.92f+.08f*(float)Math.Sin(hit.X*5+Math.Sin(hit.Z*3));
                    color=(cliff ? new Vector3(.5f,.48f,.44f) : new Vector3(.4f,.34f,.24f))*grain;
                    var normal=Vector3.Normalize(new Vector3(cliff ? -3 : -.22f,1,0));
                    float sunlight=Math.Max(0,Vector3.Dot(normal,Vector3.Normalize(new Vector3(-.3f,.7f,-.4f))));
                    color*=new Vector3(1.2f,1.1f,1)*(sunlight/(float)Math.PI)+new Vector3(.18f,.22f,.28f);
                    distances[x+y*Width]=.01f/-Vector3.Transform(hit,view).Z;
                }
                pixels[x+y*Width]=new Vector4(color,1);
            }
            Upload(context,scene,0,pixels,Width*16,Width*Height*16);
            Upload(context,depth,0,distances,Width*4,Width*Height*4);
            int size=cube.Description.Width;
            for(int face=0;face<6;face++)
            {
                var colors=new Vector4[size*size];
                for(int y=0;y<size;y++) for(int x=0;x<size;x++)
                {
                    float u=(x+.5f)/size*2-1,v=(y+.5f)/size*2-1;
                    Vector3 d=face==0 ? new Vector3(1,-v,-u) : face==1 ? new Vector3(-1,-v,u)
                        : face==2 ? new Vector3(u,1,v) : face==3 ? new Vector3(u,-1,-v)
                        : face==4 ? new Vector3(u,-v,1) : new Vector3(-u,-v,-1);
                    d.X=-d.X; colors[x+y*size]=new Vector4(Sky(Vector3.Normalize(d)),1);
                }
                Upload(context,cube,face*cube.Description.MipLevels,colors,size*16,size*size*16);
            }
        }

        private static Vector3 Sky(Vector3 d)
        {
            float altitude=Math.Max(0,d.Y);
            var color=Vector3.Lerp(new Vector3(.43f,.49f,.51f),new Vector3(.12f,.23f,.4f),(float)Math.Sqrt(altitude));
            float cloud=(float)Math.Pow(Math.Max(0,.5+.5*Math.Sin(d.X*17+d.Z*11+Math.Sin(d.Z*23)*.8)),5);
            cloud*=Math.Min(1,altitude*8);
            return Vector3.Lerp(color,new Vector3(.8f,.82f,.8f),cloud*.8f);
        }

        private static void Upload<T>(DeviceContext context,SharpDX.Direct3D11.Resource target,int subresource,T[] values,int rowPitch,int slicePitch) where T:struct
        {
            using(var stream=new DataStream(slicePitch,true,true))
            { stream.WriteRange(values);context.UpdateSubresource(new DataBox(stream.DataPointer,rowPitch,slicePitch),target,subresource); }
        }

        private static void SavePreview(string path,float[] accum,float[] coverage,float[] scene)
        {
            using(var bitmap=new System.Drawing.Bitmap(Width,Height))
            {
                float[] background={.05f,.16f,.2f};
                for(int i=0;i<Width*Height;i++)
                {
                    var rgb=new int[3];
                    for(int c=0;c<3;c++)
                    {
                        float reveal=coverage[i*4];
                        float back=scene!=null ? scene[i*4+c] : background[c];
                        float color=accum[i*4+c]/Math.Max(.001f,accum[i*4+3])*(1-reveal)+back*reveal;
                        rgb[c]=(int)(Math.Pow(Math.Max(0,color)/(1+Math.Max(0,color)),1/2.2)*255);
                    }
                    bitmap.SetPixel(i%Width,i/Width,System.Drawing.Color.FromArgb(rgb[0],rgb[1],rgb[2]));
                }
                bitmap.Save(path,System.Drawing.Imaging.ImageFormat.Png);
            }
        }
    }
}
