using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace WaterVisuals.Tests
{
    internal static class Program
    {
        private static string game;
        private static string interimLibraries, preloader;
        private static int Main(string[] args)
        {
            bool interim = args[0] == "--interim" || args[0] == "--loader-interim";
            bool probe = args[0] == "--loader" || args[0] == "--loader-interim";
            bool preview = args[0] == "--preview";
            bool stability = args[0] == "--stability";
            bool benchmark = args[0] == "--benchmark";
            bool hullBenchmark = args[0] == "--hull-benchmark";
            game = probe || preview || stability || benchmark || hullBenchmark || interim ? args[1] : args[0];
            if(interim)
            {
                if(Environment.Version.Major<10) throw new Exception("Interim validation must run on .NET 10");
                interimLibraries=probe ? args[2] : Path.Combine(args[3],"Libraries","Interim");
                preloader=Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(interimLibraries)),"Legacy","Preloader");
            }
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            try
            {
                if(interim)
                {
                    var harmony=Assembly.LoadFrom(Path.Combine(interimLibraries,"0Harmony.dll"));
                    Console.WriteLine("Interim validation on .NET "+Environment.Version+"; Harmony "+harmony.GetName().Version);
                }
                if (probe) LoaderProbe.Run(args[2], args[3], args[4]);
                else if (preview) Preview(args[2], args[3]);
                else if (stability) Stability(args[2], args[3]);
                else if (benchmark) Benchmark(args[2], args[3]);
                else if (hullBenchmark) HullBenchmark(args[2], args[3]);
                else if (interim) Run(args[2]);
                else Run(args[1]);
                return 0;
            }
            catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
        }
        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            string name=new AssemblyName(args.Name).Name+".dll";
            foreach(string directory in new[] {interimLibraries,preloader,game})
            {
                if(string.IsNullOrEmpty(directory)) continue;
                string file=Path.Combine(directory,name);
                if(File.Exists(file)) return Assembly.LoadFrom(file);
            }
            return null;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Run(string root) { RendererTests.Run(game,root); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void HullBenchmark(string shaders,string output)
        {
            string headers=Path.GetFullPath(Path.Combine(game,"..","Content","Shaders"));
            var vs=ShaderCompiler.Compile(shaders,headers,"Ocean.hlsl","OceanVS","vs_5_0");
            var ps=ShaderCompiler.Compile(shaders,headers,"Ocean.hlsl","OceanPS","ps_5_0");
            var hull=HullShaders.Compile(shaders,headers);
            using(var device=new SharpDX.Direct3D11.Device(SharpDX.Direct3D.DriverType.Hardware,SharpDX.Direct3D11.DeviceCreationFlags.None,
                SharpDX.Direct3D.FeatureLevel.Level_11_0))
            {
                using(var dxgi=device.QueryInterface<SharpDX.DXGI.Device>())
                using(var adapter=dxgi.Adapter) Console.WriteLine("Synthetic hull benchmark GPU: "+adapter.Description.Description);
                OffscreenTests.HullBenchmark(device,vs,ps,hull,output);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Preview(string shaders,string output)
        {
            string headers=Path.GetFullPath(Path.Combine(game,"..","Content","Shaders"));
            byte[] vs=ShaderCompiler.Compile(shaders,headers,"Ocean.hlsl","OceanVS","vs_5_0");
            byte[] ps=ShaderCompiler.Compile(shaders,headers,"Ocean.hlsl","OceanPS","ps_5_0");
            Directory.CreateDirectory(Path.Combine(output,"bin"));
            using(var device=new SharpDX.Direct3D11.Device(SharpDX.Direct3D.DriverType.Warp,SharpDX.Direct3D11.DeviceCreationFlags.None,
                SharpDX.Direct3D.FeatureLevel.Level_11_0)) OffscreenTests.Run(device,vs,ps,output,null,true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Stability(string shaders,string output)
        {
            string headers=Path.GetFullPath(Path.Combine(game,"..","Content","Shaders"));
            byte[] vs=ShaderCompiler.Compile(shaders,headers,"Ocean.hlsl","OceanVS","vs_5_0");
            byte[] ps=ShaderCompiler.Compile(shaders,headers,"Ocean.hlsl","OceanPS","ps_5_0");
            byte[] diagnostic=ShaderCompiler.Compile(shaders,headers,"Ocean.hlsl","OceanPS","ps_5_0",
                new SharpDX.Direct3D.ShaderMacro("WATER_TEST_STABILITY","1"));
            Directory.CreateDirectory(Path.Combine(output,"bin"));
            using(var device=new SharpDX.Direct3D11.Device(SharpDX.Direct3D.DriverType.Warp,SharpDX.Direct3D11.DeviceCreationFlags.None,
                SharpDX.Direct3D.FeatureLevel.Level_11_0)) OffscreenTests.StabilityTests(device,vs,ps,diagnostic,output);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Benchmark(string shaders,string output)
        {
            string headers=Path.GetFullPath(Path.Combine(game,"..","Content","Shaders"));
            byte[] vs=ShaderCompiler.Compile(shaders,headers,"Ocean.hlsl","OceanVS","vs_5_0");
            byte[] ps=ShaderCompiler.Compile(shaders,headers,"Ocean.hlsl","OceanPS","ps_5_0");
            byte[] psEarly=ShaderCompiler.Compile(shaders,headers,"Ocean.hlsl","OceanPS","ps_5_0",new SharpDX.Direct3D.ShaderMacro("WATER_EARLY_PASS","1"));
            using(var device=new SharpDX.Direct3D11.Device(SharpDX.Direct3D.DriverType.Hardware,SharpDX.Direct3D11.DeviceCreationFlags.None,
                SharpDX.Direct3D.FeatureLevel.Level_11_0))
            {
                using(var dxgi=device.QueryInterface<SharpDX.DXGI.Device>())
                using(var adapter=dxgi.Adapter) Console.WriteLine("Synthetic benchmark GPU: "+adapter.Description.Description);
                OffscreenTests.Benchmark(device,vs,ps,output);
                OffscreenTests.BenchmarkPasses(device,vs,ps,psEarly,output);
            }
        }
    }
}
