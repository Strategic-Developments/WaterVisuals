using System;
using System.IO;
using SharpDX;
using SharpDX.Direct3D11;
using VRageMath;
using Device=SharpDX.Direct3D11.Device;
using Matrix=VRageMath.Matrix;
using V3=VRageMath.Vector3;
using V4=VRageMath.Vector4;

namespace WaterVisuals.Tests
{
    internal static partial class OffscreenTests
    {
        internal static void HullBenchmark(Device device,byte[] vertex,byte[] pixel,HullShaders shaders,string root)
        {
            int oldWidth=Width,oldHeight=Height;Width=1920;Height=1080;
            try
            {
                var view=new StabilityView { Camera=new Vector3D(0,60028,65),Perspective=true,Diagnostic=false,Benchmark=true };
                var state=new HullEffects();
                Console.WriteLine("Empty interaction history (ocean baseline):");
                Run(device,vertex,pixel,root,stability:view,hullEffects:state,hullShaders:shaders);
                for(int step=0;step<60;step++)
                {
                    for(int grid=0;grid<4;grid++)for(int ray=0;ray<40;ray++)
                    {
                        double angle=ray*Math.PI*2/40;
                        var radial=new V3((float)Math.Cos(angle),0,(float)Math.Sin(angle));
                        var outward=V3.Normalize(new V3(radial.X/4,0,radial.Z/12));
                        float spacing=(float)(Math.PI*2/40)*new V3(radial.Z*4,0,radial.X*12).Length();
                        state.Emit(1,grid,new Vector3D((grid-1.5)*30+radial.X*4,60000,72-step*1.8+radial.Z*12),
                            V3.Up,outward,new V3(0,0,-18),spacing,9.81f,step*257+ray*71+grid*137);
                    }
                    state.Advance(.1f);
                }
                var scratch=new HullParticleGpu[HullEffects.Capacity];
                Console.WriteLine("Four moving hulls, "+state.Read(1,new Vector3D(0,60000,0),450,false,scratch)+" surface parcels and "
                    +state.Read(1,view.Camera,450,true,scratch)+" spray parcels:");
                Run(device,vertex,pixel,root,stability:view,hullEffects:state,hullShaders:shaders);
            }
            finally { Width=oldWidth;Height=oldHeight; }
        }

        internal static void HullTests(Device device,byte[] vertex,byte[] pixel,string root,string gameShaders)
        {
            var shaders=HullShaders.Compile(Path.Combine(root,"Shaders"),gameShaders);
            Console.WriteLine("PASS field and spray HLSL compilation (four entry points)");
            HullFieldTest(device,shaders);
            int oldWidth=Width,oldHeight=Height;Width=1024;Height=576;
            var effects=new HullEffects();
            var view=new StabilityView { Camera=new Vector3D(0,60080,0),Span=220,Diagnostic=false };
            float[] baseline=Run(device,vertex,pixel,root,stability:view,hullEffects:effects,hullShaders:shaders,hullOccluder:true);
            // Six seconds of a 24 m hull moving at 18 m/s. The same emitters used by the game create this fixture.
            for(int step=0;step<60;step++)
            {
                for(int ray=0;ray<24;ray++)
                {
                    double angle=ray*Math.PI*2/24;
                    var radial=new V3((float)Math.Cos(angle),0,(float)Math.Sin(angle));
                    var outward=V3.Normalize(new V3(radial.X/3.5f,0,radial.Z/12));
                    float spacing=(float)(Math.PI*2/24)*new V3(radial.Z*3.5f,0,radial.X*12).Length();
                    var position=new Vector3D(radial.X*3.5,60000,72-step*1.8+radial.Z*12);
                    effects.Emit(1,99,position,V3.Up,outward,new V3(0,0,-18),spacing,9.81f,step*257+ray*71);
                }
                effects.Advance(.1f);
            }
            view.Preview="hull-wake-overhead.png";
            float[] wake=Run(device,vertex,pixel,root,stability:view,hullEffects:effects,hullShaders:shaders,hullOccluder:true);
            double delta=0;int changed=0;
            for(int i=0;i<wake.Length;i++) { double d=Math.Abs(wake[i]-baseline[i]);delta+=d;if(d>.0001) changed++; }
            if(changed<500 || delta<1) throw new Exception("Hull effects did not reach the actual ocean shader: "+changed+", "+delta);
            HullLowLightTests(device,vertex,pixel,root,gameShaders,shaders,effects);
            using(var deferred=new DeviceContext(device))
            {
                view.Preview=null;
                float[] replay=Run(device,vertex,pixel,root,deferredContext:deferred,stability:view,hullEffects:effects,hullShaders:shaders,hullOccluder:true);
                double error=0;for(int i=0;i<wake.Length;i++)error=Math.Max(error,Math.Abs(wake[i]-replay[i]));
                if(error>.0001)throw new Exception("Deferred hull rendering differs from immediate context: "+error);
            }
            view.Preview="hull-wake-perspective.png";view.Camera=new Vector3D(0,60028,65);view.Perspective=true;
            var fresh=Run(device,vertex,pixel,root,stability:view,hullEffects:effects,hullShaders:shaders,hullOccluder:true);
            for(int i=0;i<15;i++)effects.Advance(.1f);
            view.Preview="hull-wake-after-1.5s.png";
            var older=Run(device,vertex,pixel,root,stability:view,hullEffects:effects,hullShaders:shaders,hullOccluder:true);
            double animated=0;for(int i=0;i<fresh.Length;i++)animated+=Math.Abs(fresh[i]-older[i]);
            if(animated<10)throw new Exception("Hull wake did not evolve after emission stopped");
            view.Preview="hull-contact-close.png";view.Camera=new Vector3D(12,60008,-10);
            Run(device,vertex,pixel,root,stability:view,hullEffects:effects,hullShaders:shaders,hullOccluder:true);
            for(int i=0;i<200;i++)effects.Advance(.1f);
            view.Preview=null;view.Camera=new Vector3D(0,60080,0);view.Perspective=false;
            float[] expired=Run(device,vertex,pixel,root,stability:view,hullEffects:effects,hullShaders:shaders,hullOccluder:true);
            for(int i=0;i<baseline.Length;i++)if(Math.Abs(expired[i]-baseline[i])>.0001)throw new Exception("Expired wake left permanent foam");
            // Isolate airborne spray. An identical parcel inside opaque geometry must contribute no pixels.
            view.Perspective=true;view.Camera=new Vector3D(0,60015,0);
            var empty=new HullEffects();
            var noSpray=Run(device,vertex,pixel,root,stability:view,hullEffects:empty,hullShaders:shaders,hullOccluder:true);
            var drop=new HullParticle { Water=1,Grid=99,Position=new Vector3D(0,60000,-35),Kind=3,Up=V3.Up,Along=V3.Forward,
                Drift=V3.Up,Life=2,Width=1,Length=1,Energy=1 };
            empty.Add(drop);empty.Advance(.1f);
            var hidden=Run(device,vertex,pixel,root,stability:view,hullEffects:empty,hullShaders:shaders,hullOccluder:true);
            for(int i=0;i<hidden.Length;i++)if(Math.Abs(hidden[i]-noSpray[i])>.0001)throw new Exception("Spray leaked through opaque hull depth");
            drop.Position=new Vector3D(8,60003,-30);empty.Add(drop);empty.Advance(.1f);
            var visible=Run(device,vertex,pixel,root,stability:view,hullEffects:empty,hullShaders:shaders,hullOccluder:true);
            int sprayPixels=0;for(int i=0;i<visible.Length;i++)if(Math.Abs(visible[i]-hidden[i])>.0001)sprayPixels++;
            if(sprayPixels<30)throw new Exception("Airborne spray pass did not render");
            Width=oldWidth;Height=oldHeight;
            Console.WriteLine("PASS integrated hull field and spray: "+changed+" changed channels; identical immediate/deferred results; animation after emission stops, history expiry, device recreation; "+sprayPixels+" spray channels with zero opaque-hull leaks");
        }

        private static void HullFieldTest(Device device,HullShaders shaders)
        {
            var effects=new HullEffects();
            var origin=new Vector3D(0,60000,0);
            effects.Add(new HullParticle { Water=1,Position=origin,Up=V3.Up,Along=V3.Forward,Drift=V3.Right*3,
                Length=8,Width=4,Life=5,Energy=1,Kind=0 });
            for(int i=0;i<5;i++)effects.Advance(.1f);
            var waters=new System.Collections.Generic.List<SurfaceSnapshot> {
                new SurfaceSnapshot { Id=1,World=MatrixD.Identity,Surface=new Vector4D(60000,0,0,8),Replacing=true } };
            var ctx=device.ImmediateContext;
            using(var renderer=new HullEffectRenderer(new Config(),effects,shaders))
            {
                renderer.Prepare(device,ctx,origin+V3.Up*8,waters);
                var ocean=new OceanConstants();renderer.Bind(ctx,1,origin+V3.Up*8,ref ocean);
                var field=ReadHullField(device,26);var flow=ReadHullField(device,27);
                int covered=0;
                for(int i=0;i<field.Length;i++)
                {
                    float mass=(float)field[i].Z;if(mass<.001f)continue;
                    covered++;
                    float age=(float)field[i].W/mass;
                    if(Math.Abs(age-.5f)>.003f)throw new Exception("Foam age was not accumulated with its mass");
                    var direction=new V3(ocean.HullA.X,ocean.HullA.Y,ocean.HullA.Z)*((float)flow[i].Z/mass)
                        +new V3(ocean.HullB.X,ocean.HullB.Y,ocean.HullB.Z)*((float)flow[i].W/mass);
                    if(V3.Dot(direction,V3.Forward)<.995f)throw new Exception("Foam flow direction did not survive the second render target");
                    if(Math.Abs((float)flow[i].X)+Math.Abs((float)flow[i].Y)<mass)throw new Exception("Foam drift field is empty");
                }
                if(covered<20)throw new Exception("Foam field test did not draw");
                ctx.ClearState();
            }
            Console.WriteLine("PASS GPU foam mass, age, drift and hull direction across both interaction targets");
        }

        private static void HullLowLightTests(Device device,byte[] vertex,byte[] pixel,string root,string game,HullShaders shaders,HullEffects effects)
        {
            string local=Path.Combine(root,"Shaders");
            var macro=new SharpDX.Direct3D.ShaderMacro("WATER_TEST_UNLIFTED_HULL","1");
            var referencePixel=ShaderCompiler.Compile(local,game,"Ocean.hlsl","OceanPS","ps_5_0",macro);
            var referenceHull=new HullShaders { FieldVS=shaders.FieldVS,FieldPS=shaders.FieldPS,SprayVS=shaders.SprayVS,
                SprayPS=ShaderCompiler.Compile(local,game,"HullEffects.hlsl","SprayPS","ps_5_0",macro) };
            var view=new StabilityView { Camera=new Vector3D(0,60028,65),Perspective=true,Diagnostic=false };
            var empty=new HullEffects();
            foreach(string lighting in new[] {"daylight","dusk","ambient-only","dark"})
            {
                float scale=lighting=="daylight" ? 1 : lighting=="dark" ? 0 : .035f;
                view.Sunlight=lighting=="ambient-only" ? 0 : scale;
                view.EnvironmentLight=view.SceneLight=scale;
                view.Preview=null;
                var baseline=Run(device,vertex,pixel,root,stability:view,hullEffects:empty,hullShaders:shaders,hullOccluder:true);
                view.Preview=lighting=="dusk" ? "hull-wake-dusk-before.png" : null;
                var before=Run(device,vertex,referencePixel,root,stability:view,hullEffects:effects,hullShaders:referenceHull,hullOccluder:true);
                view.Preview=lighting=="dusk" ? "hull-wake-dusk-after.png" : null;
                var after=Run(device,vertex,pixel,root,stability:view,hullEffects:effects,hullShaders:shaders,hullOccluder:true);
                double contrast=0,gain=0;float maxDifference=0,peak=0;
                for(int i=0;i<after.Length;i+=4)
                {
                    if(Math.Abs(after[i+3]-before[i+3])>1e-6)throw new Exception("Low-light adjustment changed effect coverage");
                    float oldL=HullLuminance(before,i),newL=HullLuminance(after,i),background=HullLuminance(baseline,i);
                    if(oldL>background+.00001f) { contrast+=oldL-background;gain+=newL-oldL; }
                    for(int c=0;c<3;c++)
                    {
                        maxDifference=Math.Max(maxDifference,Math.Abs(after[i+c]-before[i+c]));
                        peak=Math.Max(peak,Math.Abs(after[i+c]));
                        if(after[i+c]>before[i+c]*2.405f+.00001f)throw new Exception("Low-light lift exceeded its bounded radiance budget");
                    }
                }
                if(lighting=="daylight" && maxDifference>.00001)throw new Exception("Low-light lift altered normal daylight");
                if(lighting=="dark" && peak>.000001)throw new Exception("Hull effects emit light in a completely unlit scene");
                if(lighting=="dusk" || lighting=="ambient-only")
                {
                    if(contrast<.01 || gain/contrast<.5)throw new Exception("Dim hull contrast did not improve enough: "+lighting+", "+gain/contrast);
                    Console.WriteLine("PASS "+lighting+" hull contrast: +"+(gain/contrast*100).ToString("F1")+"%, unchanged coverage and bounded lighting");
                }
                if(lighting=="daylight")Console.WriteLine("PASS low-light adjustment leaves daylight unchanged");
                if(lighting=="dark")Console.WriteLine("PASS completely dark water, foam and spray remain non-emissive");
                if(lighting=="ambient-only")
                {
                    view.AmbientFactor=0;view.Preview=null;
                    var noAmbient=Run(device,vertex,pixel,root,stability:view,hullEffects:effects,hullShaders:shaders,hullOccluder:true);
                    view.AmbientFactor=1;
                    double response=0;
                    for(int i=0;i<after.Length;i+=4)response+=Math.Max(0,HullLuminance(after,i)-HullLuminance(noAmbient,i));
                    if(response<.1)throw new Exception("Hull effects ignored the engine's ambient diffuse factor");
                    Console.WriteLine("PASS hull foam and spray respond to the engine ambient lighting control");
                }
            }
        }

        private static float HullLuminance(float[] pixels,int index)
        {
            return (pixels[index]*.2126f+pixels[index+1]*.7152f+pixels[index+2]*.0722f)/Math.Max(.001f,pixels[index+3]);
        }

        private static V4[] ReadHullField(Device device,int slot)
        {
            var ctx=device.ImmediateContext;
            using(var view=ctx.PixelShader.GetShaderResources(slot,1)[0])
            using(var texture=view.ResourceAs<Texture2D>())
            {
                var desc=texture.Description;desc.BindFlags=BindFlags.None;desc.Usage=ResourceUsage.Staging;desc.CpuAccessFlags=CpuAccessFlags.Read;
                using(var staging=new Texture2D(device,desc))
                {
                    ctx.CopyResource(texture,staging);
                    var map=ctx.MapSubresource(staging,0,MapMode.Read,SharpDX.Direct3D11.MapFlags.None);
                    try
                    {
                        var data=new V4[desc.Width*desc.Height];var row=new ushort[desc.Width*4];
                        for(int y=0;y<desc.Height;y++)
                        {
                            Utilities.Read(IntPtr.Add(map.DataPointer,y*map.RowPitch),row,0,row.Length);
                            for(int x=0;x<desc.Width;x++)data[y*desc.Width+x]=new V4(DecodeHalf(row[x*4]),DecodeHalf(row[x*4+1]),DecodeHalf(row[x*4+2]),DecodeHalf(row[x*4+3]));
                        }
                        return data;
                    }
                    finally { ctx.UnmapSubresource(staging,0); }
                }
            }
        }

        private static float DecodeHalf(ushort h)
        {
            int exponent=(h>>10)&31,mantissa=h&1023;
            if(exponent==31)throw new Exception("Non-finite hull field value");
            return (h>=32768 ? -1 : 1)*(float)(exponent==0 ? mantissa*Math.Pow(2,-24) : (1+mantissa/1024.0)*Math.Pow(2,exponent-15));
        }

        // An opaque 24 m test hull for contact/depth checks. This is a synthetic fixture, not a game screenshot.
        private static void FillHullFixture(DeviceContext ctx,Texture2D scene,Texture2D depth,StabilityView fixture)
        {
            var view=Matrix.CreateLookAt(V3.Zero,fixture.Perspective ? new V3(0,-.25f,-1) : V3.Down,fixture.Perspective ? V3.Up : V3.Forward);
            var proj=fixture.Perspective ? Matrix.CreatePerspectiveFieldOfView(1.05f,Width/(float)Height,.01f,100000)
                : Matrix.CreateOrthographic(fixture.Span,fixture.Span*Height/Width,100000,.01f);
            if(fixture.Perspective) { proj.M33=0;proj.M43=.01f; }
            var inverse=Matrix.Invert(view);
            var colors=new V4[Width*Height];var depths=new float[colors.Length];
            for(int y=0;y<Height;y++)for(int x=0;x<Width;x++)
            {
                float u=((x+.5f)/Width*2-1),v=(1-(y+.5f)/Height*2);
                Vector3D origin=fixture.Camera;
                V3 ray;
                if(fixture.Perspective)
                {
                    float tan=(float)Math.Tan(1.05/2);
                    ray=V3.TransformNormal(V3.Normalize(new V3(u*tan*Width/Height,v*tan,-1)),inverse);
                }
                else { origin+=(Vector3D)V3.TransformNormal(new V3(u*fixture.Span*.5f,v*fixture.Span*Height/Width*.5f,0),inverse);ray=V3.Down; }
                // Waterline hull with tapered bow, deck and a raised cabin, all represented by real scene depth.
                double best=double.MaxValue;V3 hitColor=new V3(.05f,.16f,.2f);
                for(int part=0;part<2;part++)
                {
                    var box=part==0 ? new BoundingBoxD(new Vector3D(-3.5,59998,-48),new Vector3D(3.5,60002,-24))
                        : new BoundingBoxD(new Vector3D(-2,60002,-38),new Vector3D(2,60005,-31));
                    double? hit=box.Intersects(new RayD(origin,ray));
                    if(!hit.HasValue || hit.Value<0 || hit.Value>=best)continue;
                    var at=origin+(Vector3D)ray*hit.Value;
                    if(part==0 && at.Z<-42 && Math.Abs(at.X)>(at.Z+48)/6*3.5)continue;
                    best=hit.Value;hitColor=part==0 ? new V3(.25f,.28f,.29f) : new V3(.42f,.45f,.46f);
                    if(part==0 && (Math.Abs(at.X)>3 || at.Z>-25))hitColor=new V3(.65f,.65f,.60f);
                }
                int index=x+y*Width;colors[index]=new V4(hitColor*fixture.SceneLight,1);
                if(best<double.MaxValue)
                {
                    var clip=V4.Transform(new V4((V3)(origin+(Vector3D)ray*best-fixture.Camera),1),view*proj);
                    depths[index]=clip.Z/clip.W;
                }
            }
            Upload(ctx,scene,0,colors,Width*16,Width*Height*16);Upload(ctx,depth,0,depths,Width*4,Width*Height*4);
        }
    }
}
