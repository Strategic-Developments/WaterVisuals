using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Plugins;
using VRage.FileSystem;
using VRage.Utils;
using VRageMath;

namespace WaterVisuals
{
    public sealed class WaterVisualsPlugin : IPlugin
    {
        private const string HarmonyId = "WaterMod.WaterVisuals.V1";
        private static WaterVisualsPlugin instance;
        private readonly object renderGate = new object();
        private readonly List<SurfaceSnapshot> renderSurfaces = new List<SurfaceSnapshot>(8);
        private readonly List<SealedGridSnapshot> renderSealed = new List<SealedGridSnapshot>(SealedMailbox.MaxGrids);
        private Harmony harmony;
        private SurfaceMailbox mailbox;
        private SealedMailbox sealedMailbox;
        private OceanRenderer renderer;
        private Action<Func<long, MatrixD, Vector4D, Vector4, Vector4, Vector3D, bool>> register;
        private Action<Action<long, MatrixD, Vector3I, Vector3I, float, ulong[]>, Action> registerSealed;
        private bool handlerRegistered, disposed;
        private bool reportedMissingBridge, reportedActive, reportedMissingSealed;
        private int tick;
        private Config config;
        private string configPath;
        private DateTime configStamp;
        // Stock Water Mod support (no renderer bridge): the plugin drives the surfaces itself from the game's draw
        private StockWaterAdapter stock;
        private StockSealedCompartments stockSealed;
        private bool stockFailed, drawHookActive;
        private HullEffects hullEffects;
        private HullContactSampler hullSampler;
        private HullContactHooks hullHooks;
        private int hullFrame = -1;
        private bool reportedHull;

        public void Init(object gameInstance)
        {
            instance = this;
            try
            {
                var directory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                configPath = Path.Combine(directory, "WaterVisuals.cfg");
                config = Config.Load(configPath);
                configStamp = File.GetLastWriteTimeUtc(configPath);
                if (!config.Enabled) { Log("disabled in configuration"); return; }
                EngineBindings.Validate();
                string gameShaders = GamePaths.FindShaders(MyFileSystem.IsInitialized ? MyFileSystem.ContentPath : null,
                    MyFileSystem.IsInitialized ? MyFileSystem.ShadersBasePath : null, typeof(MySession).Assembly.Location);
                var vs = ShaderCompiler.Compile(Path.Combine(directory, "Shaders"), gameShaders, "Ocean.hlsl", "OceanVS", "vs_5_0");
                var ps = ShaderCompiler.Compile(Path.Combine(directory, "Shaders"), gameShaders, "Ocean.hlsl", "OceanPS", "ps_5_0");
                var psEarly = ShaderCompiler.Compile(Path.Combine(directory, "Shaders"), gameShaders, "Ocean.hlsl", "OceanPS", "ps_5_0",
                    new SharpDX.Direct3D.ShaderMacro("WATER_EARLY_PASS", "1"));
                mailbox = new SurfaceMailbox(config.MaxWaterBodies);
                sealedMailbox = new SealedMailbox();
                renderer = new OceanRenderer(config, vs, ps, psEarly);
                try
                {
                    hullEffects = new HullEffects();
                    var hullShaders = HullShaders.Compile(Path.Combine(directory, "Shaders"), gameShaders);
                    renderer.Hull = new HullEffectRenderer(config, hullEffects, hullShaders);
                    hullSampler = new HullContactSampler(hullEffects, config);
                }
                catch (Exception e) { Log("hull renderer unavailable; original contact effects retained: " + e); hullEffects = null; }
                harmony = new Harmony(HarmonyId);
                // Distant water goes in before the atmosphere and cloud passes (with depth); the rest in the transparent pass
                harmony.Patch(EngineBindings.Method("VRageRender.MyAtmosphereRenderer", "RenderGBuffer"),
                    prefix: new HarmonyMethod(typeof(WaterVisualsPlugin), nameof(EarlyPrefix)));
                harmony.Patch(EngineBindings.Method("VRageRender.MyBillboardRenderer", "RenderStandard"),
                    postfix: new HarmonyMethod(typeof(WaterVisualsPlugin), nameof(RenderPostfix)));
                harmony.Patch(EngineBindings.Method("VRageRender.MyTransparentRendering", "OnDeviceEnd"),
                    prefix: new HarmonyMethod(typeof(WaterVisualsPlugin), nameof(ReleaseGraphics)));
                harmony.Patch(EngineBindings.Method("VRageRender.MyTransparentRendering", "OnDeviceReset"),
                    prefix: new HarmonyMethod(typeof(WaterVisualsPlugin), nameof(ReleaseGraphics)));
                harmony.Patch(EngineBindings.Method("VRageRender.MyTransparentRendering", "OnSessionEnd"),
                    prefix: new HarmonyMethod(typeof(WaterVisualsPlugin), nameof(ReleaseGraphics)));
                // Mod session components draw from MySession.DrawSync on the main thread; the stock Water Mod's surfaces
                // are taken over right before it runs. Without this hook only the SmartWater bridge works.
                try
                {
                    harmony.Patch(StockDrawHook, prefix: new HarmonyMethod(typeof(WaterVisualsPlugin), nameof(DrawSyncPrefix)));
                    drawHookActive = true;
                }
                catch (Exception exception) { Log("stock Water Mod support unavailable, draw hook failed: " + exception.Message); }
                MySession.OnUnloading += Unload;
                Log("initialized v" + Assembly.GetExecutingAssembly().GetName().Version + "; awaiting the Water Mod (SmartWater bridge or stock 3.23); "
                    + config.RadialSegments + " x " + config.AngularSegments + " cells; " + config.Describe() + "; "
                    + (Environment.Version.Major>=10 ? "CoreCLR .NET " : "CLR ") + Environment.Version
                    + "; Harmony " + typeof(Harmony).Assembly.GetName().Version);
            }
            catch (Exception exception)
            {
                if (harmony != null) harmony.UnpatchAll(HarmonyId);
                Log("initialization failed; original water retained: " + exception);
                renderer = null;
            }
        }

        public void Update()
        {
            if (renderer == null || disposed || MyAPIGateway.Utilities == null || MyAPIGateway.Session == null) return;
            if (MyAPIGateway.Utilities.IsDedicated) return;
            if (!handlerRegistered)
            {
                MyAPIGateway.Utilities.RegisterMessageHandler(50271, OnApi);
                handlerRegistered = true;
                tick = 0;
            }
            if (register == null && stock == null && !stockFailed && tick % 120 == 0)
            {
                // SmartWater answers this request with its bridge. The stock mod publishes its API once at world start
                // and never answers, so it is also looked for directly among the session's components.
                MyAPIGateway.Utilities.SendModMessage(50272, null);
                if (register == null && stock == null) FindStockMod();
            }
            if (tick % 120 == 60) ReloadConfigIfChanged();
            if (hullHooks != null && hullEffects != null && MySession.Static != null)
            {
                int frame = MySession.Static.GameplayFrameCounter;
                if (frame != hullFrame)
                {
                    hullEffects.Advance(hullFrame < 0 ? 0 : Math.Max(0, frame - hullFrame) / 60f);
                    hullFrame = frame;
                    if (frame % 6 == 0)
                    {
                        try
                        {
                            hullSampler.Update(mailbox);
                            if (!reportedHull && hullSampler.ContactCount > 0)
                            { reportedHull = true; Log("GPU hull effects active: continuous waterline foam, spreading wakes and ballistic spray; original grid visuals bypassed for sampled hulls"); }
                        }
                        catch (Exception e)
                        {
                            hullEffects.Withdraw(); hullHooks.Dispose(); hullHooks = null;
                            Log("hull sampling failed; original contact effects restored: " + e);
                        }
                    }
                }
            }
            tick++;
        }

        private void ConnectHull(Assembly assembly)
        {
            if (hullEffects == null || hullHooks != null || assembly == null) return;
            try
            {
                hullHooks = new HullContactHooks(assembly, hullEffects);
                Log("grid contact hooks connected (" + hullHooks.ScopeCount + " producer); awaiting GPU readiness and hull samples");
            }
            catch (Exception e) { hullEffects.Withdraw(); Log("grid contact hooks unsupported; original effects retained: " + e); }
        }

        private void FindStockMod()
        {
            var session = MySession.Static;
            var water = session == null ? null : session.GetComponentByTypeName("Jakaria.Session");
            if (water == null) return;
            var assembly = water.GetType().Assembly;
            if (StockModBindings.HasBridge(assembly)) return; // SmartWater scripts: the bridge handshake connects them
            ConnectStock(assembly);
        }

        internal static MethodInfo StockDrawHook
        {
            get { return typeof(MySession).GetMethod("DrawSync", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null); }
        }

        // WaterVisuals.cfg is re-read when its timestamp changes, so the runtime settings can be compared live
        private void ReloadConfigIfChanged()
        {
            try
            {
                if (configPath == null || !File.Exists(configPath)) return;
                var stamp = File.GetLastWriteTimeUtc(configPath);
                if (stamp == configStamp) return;
                configStamp = stamp;
                config.CopyRuntimeFrom(Config.Load(configPath));
                renderer.OnConfigChanged();
                Log("configuration reloaded: " + config.Describe());
            }
            catch (Exception exception) { Log("configuration reload failed; previous settings kept: " + exception.Message); }
        }

        private void OnApi(object payload)
        {
            if (disposed || register != null || stock != null) return;
            var methods = payload as Dictionary<string, Delegate>;
            Delegate method;
            if (methods == null) return;
            if (!methods.TryGetValue("RegisterSurfaceRendererV1", out method))
            {
                ConnectStock(StockModBindings.FindAssembly(methods));
                return;
            }
            var candidate = method as Action<Func<long, MatrixD, Vector4D, Vector4, Vector4, Vector3D, bool>>;
            if (candidate == null) return;
            candidate(Submit);
            register = candidate;
            ConnectHull(StockModBindings.FindAssembly(methods));
            Log("connected to Water Mod; replacement will activate after render-thread acknowledgement");

            Delegate sealedMethod;
            var sealedCandidate = methods.TryGetValue("RegisterSealedMaskSinkV1", out sealedMethod)
                ? sealedMethod as Action<Action<long, MatrixD, Vector3I, Vector3I, float, ulong[]>, Action> : null;
            if (sealedCandidate != null)
            {
                sealedCandidate(AddSealed, CommitSealed);
                registerSealed = sealedCandidate;
                Log("sealed-compartment masks connected");
            }
            else if (!reportedMissingSealed)
            {
                reportedMissingSealed = true;
                Log("Water Mod scripts do not provide sealed-compartment masks; the GPU surface will pass through hulls");
            }
        }

        // A Water Mod without the SmartWater bridge: the stock 3.23 scripts are driven directly through reflection
        private void ConnectStock(Assembly assembly)
        {
            if (stockFailed || stock != null || register != null) return;
            if (!drawHookActive)
            {
                stockFailed = true;
                Log("Water Mod without the renderer bridge found, but the draw hook is unavailable; original water retained");
                return;
            }
            string message;
            bool permanent;
            var adapter = StockWaterAdapter.TryCreate(assembly, Submit, out message, out permanent);
            if (adapter == null)
            {
                // Transient (the mod still loading): the next API reply retries
                if (permanent) stockFailed = true;
                if (permanent || !reportedMissingBridge)
                    Log("Water Mod API found without the SmartWater renderer bridge, but " + message
                        + (permanent ? "; original water retained" : "; retrying"));
                reportedMissingBridge = true;
                return;
            }
            stock = adapter;
            ConnectHull(assembly);
            if (config.SealedCompartments) stockSealed = new StockSealedCompartments(Log);
            Log("connected to the stock " + message + " (no renderer bridge): the plugin drives its water surfaces directly"
                + (stockSealed != null ? " and computes sealed compartments itself within " + config.SealedRange + " m" : "")
                + "; replacement will activate after render-thread acknowledgement");
        }

        // Runs on the main thread right before mod session components draw, so the stock mod sees this frame's ownership
        private static void DrawSyncPrefix()
        {
            var self = instance;
            if (self == null || self.disposed || self.stock == null) return;
            try
            {
                if (!self.stock.BeforeDraw())
                {
                    self.DropStock(null);
                    return;
                }
                if (self.config.SealedCompartments)
                {
                    if (self.stock.HasCamera)
                    {
                        if (self.stockSealed == null) self.stockSealed = new StockSealedCompartments(Log);
                        self.stockSealed.Update(self.stock.Camera, self.stock.Bodies, self.config.SealedRange, self.sealedMailbox);
                    }
                }
                else if (self.stockSealed != null)
                {
                    self.stockSealed.Dispose();
                    self.stockSealed = null;
                    self.sealedMailbox.Commit();
                }
            }
            catch (Exception exception)
            {
                self.stockFailed = true;
                self.DropStock("stock Water Mod adapter failed; original water restored: " + exception);
            }
        }

        private void DropStock(string reason)
        {
            if (stock != null)
            {
                try { stock.Dispose(); }
                catch (Exception exception) { Log("restoring the stock Water Mod surfaces failed: " + exception.Message); }
                stock = null;
            }
            if (stockSealed != null) { stockSealed.Dispose(); stockSealed = null; }
            if (sealedMailbox != null) sealedMailbox.Commit();
            if (reason != null) Log(reason);
        }

        private void AddSealed(long gridId, MatrixD worldToLocal, Vector3I min, Vector3I size, float gridSize, ulong[] bits)
        {
            if (disposed || sealedMailbox == null) return;
            sealedMailbox.Add(gridId, worldToLocal, min, size, gridSize, bits);
        }

        private void CommitSealed()
        {
            if (disposed || sealedMailbox == null) return;
            sealedMailbox.Commit();
        }

        private bool Submit(long id, MatrixD world, Vector4D surface, Vector4 waves, Vector4 appearance, Vector3D tide)
        {
            if (disposed || renderer == null || renderer.Failed) return false;
            bool active = mailbox.Submit(id, world, surface, waves, appearance, tide);
            if (active && !reportedActive)
            {
                reportedActive = true;
                Log("GPU surface active; original ocean billboards are now bypassed.");
            }
            return active;
        }

        private static void EarlyPrefix(object __0)
        {
            var self = instance;
            if (self == null || self.disposed || self.renderer == null || self.renderer.EarlyPassFailed) return;
            lock (self.renderGate)
            {
                if (self.disposed) return;
                try
                {
                    self.mailbox.Read(self.renderSurfaces);
                    self.sealedMailbox.Read(self.renderSealed);
                    self.renderer.RenderEarly(__0, self.renderSurfaces, self.renderSealed);
                }
                catch (Exception exception)
                {
                    // The transparent pass takes all the water from here on
                    self.renderer.EarlyPassFailed = true;
                    Log("early water pass failed; all water drawn in the transparent pass (atmosphere and clouds stay behind it): " + exception);
                }
            }
        }

        private static void RenderPostfix(object __0, object __1)
        {
            var self = instance;
            if (self == null || self.disposed || self.renderer == null) return;
            lock (self.renderGate)
            {
                if (self.disposed) return;
                try
                {
                    self.mailbox.Read(self.renderSurfaces);
                    self.sealedMailbox.Read(self.renderSealed);
                    self.renderer.Render(__0, __1, self.renderSurfaces, self.mailbox, self.renderSealed);
                }
                catch (Exception exception)
                {
                    self.mailbox.Suspend();
                    if (self.hullEffects != null) self.hullEffects.Withdraw();
                    if (!self.renderer.Failed) Log("render failure; original water restored on next mod draw: " + exception);
                    self.renderer.Failed = true;
                }
            }
        }

        private static void ReleaseGraphics()
        {
            var self = instance;
            if (self == null || self.renderer == null) return;
            lock (self.renderGate) { self.mailbox.Suspend(); self.renderer.Dispose(); }
        }

        private void Unload()
        {
            if (hullHooks != null) { hullHooks.Dispose(); hullHooks = null; }
            if (hullEffects != null) hullEffects.Clear();
            if (hullSampler != null) hullSampler.Clear();
            hullFrame = -1; reportedHull = false;
            DropStock(null);
            stockFailed = false;
            lock (renderGate) { if (mailbox != null) mailbox.Clear(); if (sealedMailbox != null) sealedMailbox.Clear(); }
            if (registerSealed != null)
            {
                try { registerSealed(null, null); } catch (Exception exception) { Log("sealed-mask disconnect: " + exception.Message); }
                registerSealed = null;
            }
            if (register != null)
            {
                try { register(null); } catch (Exception exception) { Log("disconnect: " + exception.Message); }
                register = null;
            }
            reportedMissingSealed = false;
            if (handlerRegistered && MyAPIGateway.Utilities != null)
                MyAPIGateway.Utilities.UnregisterMessageHandler(50271, OnApi);
            handlerRegistered = false;
            reportedMissingBridge = false;
            reportedActive = false;
        }

        public void Dispose()
        {
            disposed = true;
            MySession.OnUnloading -= Unload;
            Unload();
            if (harmony != null) harmony.UnpatchAll(HarmonyId);
            lock (renderGate) { if (renderer != null) renderer.Dispose(); }
            if (instance == this) instance = null;
        }

        private static void Log(string message) { MyLog.Default.WriteLineAndConsole("[WaterVisuals] " + message); }
    }
}
