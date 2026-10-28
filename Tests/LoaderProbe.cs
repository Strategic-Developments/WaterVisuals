using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;

namespace WaterVisuals.Tests
{
    internal static class LoaderProbe
    {
        internal static void Run(string libraries, string localRoot, string expectedDll)
        {
            ResolveEventHandler resolve = (sender, args) => {
                string file = Path.Combine(libraries, new AssemblyName(args.Name).Name + ".dll");
                return File.Exists(file) ? Assembly.LoadFrom(file) : null;
            };
            AppDomain.CurrentDomain.AssemblyResolve += resolve;
            try
            {
                var assembly = Assembly.LoadFrom(Path.Combine(libraries, "Pulsar.Shared.dll"));
                string runtime=(string)assembly.GetType("Pulsar.Shared.Tools",true).GetProperty("Runtime").GetValue(null,null);
                string expectedRuntime=Environment.Version.Major>=10 ? "CoreCLR" : "CLR";
                if(runtime!=expectedRuntime) throw new Exception("Loaded the wrong Pulsar runtime: "+runtime+" expected "+expectedRuntime);
                var listType = assembly.GetType("Pulsar.Shared.PluginList", true);
                var list = FormatterServices.GetUninitializedObject(listType);
                const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                listType.GetField("LocalPluginDir", hidden).SetValue(list, localRoot);
                var files = (IEnumerable<string>)listType.GetMethod("EnumerateLocalPlugins", hidden).Invoke(list, null);
                if (!files.Any(file => string.Equals(Path.GetFullPath(file), Path.GetFullPath(expectedDll), StringComparison.OrdinalIgnoreCase)))
                    throw new Exception("Installed Pulsar did not discover " + expectedDll);
                var localType = assembly.GetType("Pulsar.Shared.Data.LocalPlugin", true);
                var plugin = Activator.CreateInstance(localType, expectedDll, localRoot);
                string id = (string)localType.GetProperty("Id").GetValue(plugin, null);
                if (id != "WaterMod.WaterVisuals.Local.V1") throw new Exception("Plugin metadata was not read: " + id);
                bool supported = (bool)localType.GetMethod("IsSupportedEnvironment").Invoke(plugin, null);
                if (!supported) throw new Exception("Installed Pulsar "+runtime+" loader rejects this runtime/platform");
                var loaded = (Assembly)localType.GetMethod("GetAssembly").Invoke(plugin, null);
                if (loaded == null || loaded.GetType("WaterVisuals.WaterVisualsPlugin") == null)
                    throw new Exception("Loader could not load the renderer assembly");
                if(!typeof(VRage.Plugins.IPlugin).IsAssignableFrom(loaded.GetType("WaterVisuals.WaterVisualsPlugin")))
                    throw new Exception("Plugin does not implement the loaded game's IPlugin interface");
                Console.WriteLine("PASS installed Pulsar discovery, metadata, "+runtime+" compatibility and assembly loading: " + id);
                Console.WriteLine("Loaded " + expectedDll + " version " + loaded.GetName().Version);
            }
            finally { AppDomain.CurrentDomain.AssemblyResolve -= resolve; }
        }
    }
}
