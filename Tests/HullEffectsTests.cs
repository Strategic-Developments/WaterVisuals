using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using VRageMath;

namespace WaterVisuals.Tests
{
    internal static class HullEffectsTests
    {
        private static void Check(bool b, string message) { if (!b) throw new Exception(message); }
        internal static void Run(string root)
        {
            Check(Marshal.SizeOf(typeof(HullParticleGpu)) == 80 && Marshal.SizeOf(typeof(HullConstants)) == 64, "hull GPU layout");
            var effects = new HullEffects();
            effects.Own(3); Check(!effects.Owns(3), "grid must retain original effects before GPU acknowledgement");
            effects.Ready(); Check(effects.Owns(3), "sampled grid ownership after GPU acknowledgement");
            Check(!effects.Owns(4), "unsampled grid must retain original effects");
            effects.BeginContacts(); Check(!effects.Owns(3), "missing hull must be withdrawn");
            effects.Own(3); effects.Withdraw(); Check(!effects.Owns(3), "failure must restore default effects");
            var origin = new Vector3D(1e9, -2e9, 3e9);
            var p = new HullParticle { Water=7,Grid=3,Position=origin+Vector3D.Right*12.25,Up=Vector3.Up,Along=Vector3.Forward,
                Length=2,Width=1,Life=3,Energy=1,Kind=0 };
            Check(effects.Add(p), "valid world-space parcel");
            var output = new HullParticleGpu[HullEffects.Capacity];
            Check(effects.Read(7,origin,450,false,output)==1 && output[0].PositionAge.X==12.25f, "camera-relative precision at billion metre coordinates");
            Check(effects.Read(8,origin,450,false,output)==0, "water body isolation");
            Check(effects.Read(7,origin,450,true,output)==0, "surface and airborne pools separated");
            p.Width=float.NaN; Check(!effects.Add(p), "invalid parcels rejected"); p.Width=1;
            for(int i=0;i<HullEffects.Capacity+20;i++) effects.Add(p);
            Check(effects.Read(7,origin,450,false,output)==HullEffects.Capacity, "bounded history under burst load");
            for(int i=0;i<31;i++) effects.Advance(.1f);
            Check(effects.Read(7,origin,450,false,output)==0, "expired trails removed");
            effects.Emit(7,3,origin,Vector3.Up,Vector3.Forward,Vector3.Forward*25,2,9.81f,42);
            Check(effects.Read(7,origin,450,true,output)>0, "bow motion emits spray");
            effects.Clear(); effects.Emit(7,3,origin,Vector3.Up,Vector3.Forward,Vector3.Zero,2,9.81f,42);
            Check(effects.Read(7,origin,450,true,output)==0, "idle hull emits no spray");
            effects.Clear(); Check(effects.Time==0 && effects.Read(7,origin,450,false,output)==0, "world unload clears history and time");
            Console.WriteLine("PASS hull ownership, fallback, world-space history, large coordinates, invalid data, budgets, lifetime and motion-driven spray");
            var water = new SurfaceSnapshot { Id=1, World=MatrixD.Identity, Surface=new Vector4D(60000,100,0,3), Waves=new Vector4(0,3,1,1) };
            var center = new Vector3D(0,60000,0);
            var hullWorld = MatrixD.CreateRotationY(.7)*MatrixD.CreateRotationZ(.2); hullWorld.Translation=center;
            var hullInv = MatrixD.Invert(hullWorld);
            var box = new BoundingBoxD(new Vector3D(-4,-3,-12),new Vector3D(4,3,12));
            Func<Vector3D,bool> occupied=point=>box.Contains(Vector3D.Transform(point,hullInv))==ContainmentType.Contains;
            for(int ray=0;ray<40;ray++)
            {
                double angle=ray*Math.PI*2/40;var direction=new Vector3((float)Math.Cos(angle),0,(float)Math.Sin(angle));
                Vector3D contact;float distance;int queries;
                Check(HullContactSampler.FindContact(center,direction,20,1,water,MatrixD.Identity,occupied,out contact,out distance,out queries),"rotated hull waterline found");
                Check(!occupied(contact) && Math.Abs(contact.Length()-60000)<1e-5 && queries<=27,"contact lies just outside occupied cells on water surface within budget");
                Check(occupied(HullContactSampler.Project(contact-direction*.2f,water,MatrixD.Identity)),"contact rim remains attached to actual hull");
            }
            Console.WriteLine("PASS actual contact search on a rotated/pitched hull: surface following, exterior boundary refinement and bounded cell queries");
            // On a long straight flank, the waterline normal is perpendicular to that flank, even far from midships.
            var flank = HullContactSampler.ContourNormal(center+new Vector3D(4,0,-10),center+new Vector3D(4,0,-6),
                Vector3.Up,Vector3.Normalize(new Vector3(4,0,-8)));
            Check(Vector3.Dot(flank,Vector3.Right)>.999f,"long hull flank must not emit bow spray from a radial normal");
            var reverse = HullContactSampler.ContourNormal(center+new Vector3D(4,0,-6),center+new Vector3D(4,0,-10),Vector3.Up,Vector3.Right);
            Check(Vector3.Dot(reverse,Vector3.Right)>.999f,"contour winding must keep the normal outside the hull");
            Check(HullContactSampler.ContourNormal(center,center,Vector3.Up,Vector3.Right)==Vector3.Right,"degenerate contour fallback");
            effects.Emit(1,3,center,Vector3.Up,flank,Vector3.Forward*18,2,9.81f,42);
            Check(effects.Read(1,center,450,true,output)==0,"parallel hull flank must not launch bow spray");
            Console.WriteLine("PASS measured contour normals, reversed winding, degenerate contacts and flank spray rejection");
            foreach(string name in new[] {"StockWaterMod.dll","SmartWaterMod.dll"})
            {
                string path=Path.Combine(root,"bin",name);
                Check(File.Exists(path), "Required hull binding fixture missing: "+name);
                using(var hooks=new HullContactHooks(Assembly.LoadFrom(path),effects))
                    Check(hooks.ScopeCount==1, "exact grid producer binding for "+name);
                Console.WriteLine("PASS actual grid callback, wake/splash constructors and GPU splash interception against "+name);
            }
        }
    }
}
