using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using VRageMath;

namespace WaterVisuals.Tests
{
    // Stock Water Mod support: the draw-list ownership logic, and the reflection bindings against the real stock scripts
    // (compiled by build.ps1 into bin/StockWaterMod.dll from the installed Workshop copy).
    internal static class StockModTests
    {
        private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

        internal static void Run(string root)
        {
            OwnershipTests();
            string stock = Path.Combine(root, "bin", "StockWaterMod.dll");
            if (!File.Exists(stock))
            {
                Console.WriteLine("SKIP stock Water Mod bindings: bin\\StockWaterMod.dll was not built (stock mod not installed)");
                return;
            }
            BindingTests(Assembly.LoadFrom(stock));
            string smartWater = Path.Combine(root, "bin", "SmartWaterMod.dll");
            if (!File.Exists(smartWater))
            {
                Console.WriteLine("SKIP SmartWater dispatch: bin\\SmartWaterMod.dll was not built (published fork not installed)");
                return;
            }
            // The published fork must keep using its bridge (its internals have diverged from stock, so it is never bound)
            var fork = Assembly.LoadFrom(smartWater);
            Check(StockModBindings.HasBridge(fork), "the SmartWater scripts are recognised by their renderer bridge");
            Console.WriteLine("PASS bridge-or-stock dispatch: stock 3.23 driven directly, the published SmartWater scripts keep their bridge");
        }

        // Mimics the stock render session: a private field-like event the mod adds each water's Draw to
        private sealed class FakeRenderSession
        {
            private event Action _drawAction;
            internal void Add(FakeRender render) { _drawAction += render.Draw; }
            internal void Remove(FakeRender render) { _drawAction -= render.Draw; }
            internal void Draw() { var draw = _drawAction; if (draw != null) draw(); }
        }

        private sealed class FakeRender
        {
            internal int Draws;
            public void Draw() { Draws++; }
        }

        private static void OwnershipTests()
        {
            var session = new FakeRenderSession();
            var field = typeof(FakeRenderSession).GetField("_drawAction", BindingFlags.NonPublic | BindingFlags.Instance);
            Check(field != null && field.FieldType == typeof(Action), "field-like event backing field");
            var renders = new[] { new FakeRender(), new FakeRender(), new FakeRender() };
            foreach (var render in renders) session.Add(render);
            var keys = new[] { new object(), new object(), new object() };
            // The adapter binds its own delegates; they must compare equal to the ones the mod created
            var drawMethod = typeof(FakeRender).GetMethod("Draw");
            var draws = renders.Select(r => (Action)Delegate.CreateDelegate(typeof(Action), r, drawMethod)).ToArray();
            var ownership = new SurfaceOwnership(() => (Action)field.GetValue(session), value => field.SetValue(session, value));
            var forgotten = new List<long>();
            Action<bool, bool, bool> frame = (a, b, c) =>
            {
                ownership.Begin();
                ownership.Set(keys[0], 1, draws[0], a);
                ownership.Set(keys[1], 2, draws[1], b);
                if (keys[2] != null) ownership.Set(keys[2], 3, draws[2], c);
                ownership.End(forgotten.Add);
            };
            Func<int[]> counts = () => renders.Select(r => r.Draws).ToArray();
            Func<int> listed = () => { var list = (Action)field.GetValue(session); return list == null ? 0 : list.GetInvocationList().Length; };

            frame(true, true, false);
            session.Draw();
            Check(counts().SequenceEqual(new[] { 0, 0, 1 }), "owned surfaces are not drawn by the mod");
            Check(ownership.SuppressedCount == 2 && listed() == 1, "two draws taken out of the list");

            frame(false, true, false);
            session.Draw();
            session.Draw();
            Check(counts().SequenceEqual(new[] { 2, 0, 3 }), "a released surface is drawn by the mod again, exactly once per frame");

            // The mod re-adds a draw the plugin owns (re-initialisation): the next frame takes it out again
            session.Add(renders[1]);
            frame(false, true, false);
            session.Draw();
            Check(counts().SequenceEqual(new[] { 3, 0, 4 }) && listed() == 2, "a re-added owned draw is removed again");

            // The mod removes a water (its draw goes with it); the adapter only forgets it
            session.Remove(renders[2]);
            keys[2] = null;
            frame(false, true, false);
            session.Draw();
            Check(forgotten.SequenceEqual(new long[] { 3 }), "a removed water is withdrawn once");
            Check(counts().SequenceEqual(new[] { 4, 0, 4 }) && listed() == 1, "a removed water is not restored");

            // Release: every owned draw whose water still exists goes back, once
            ownership.ReleaseAll(key => true);
            session.Draw();
            Check(counts().SequenceEqual(new[] { 5, 1, 4 }) && listed() == 2, "release hands owned surfaces back exactly once");
            ownership.ReleaseAll(key => true);
            Check(listed() == 2, "a second release changes nothing");
            Console.WriteLine("PASS stock Water Mod draw ownership: take over, hand back, re-add, removal and release");
        }

        private static void BindingTests(Assembly assembly)
        {
            var mod = StockModBindings.Resolve(assembly);
            Check(mod.Version == "3.23", "stock Water Mod version " + mod.Version);
            Check(!StockModBindings.HasBridge(assembly), "the stock scripts have no renderer bridge");
            Check(StockModBindings.FindAssembly(new Dictionary<string, Delegate> { ["x"] = new Action(() => { }) }) == null,
                "foreign API delegates are not taken for the Water Mod");

            // Real stock objects without their constructors (no game needed), set up like a live water body
            object settings = FormatterServices.GetUninitializedObject(mod.SettingsType);
            Set(settings, "WaveHeight", 1.5f); Set(settings, "WaveScale", 3f); Set(settings, "TideHeight", 2f);
            Set(settings, "EnableFoam", true); Set(settings, "Lit", true); Set(settings, "Transparent", true);
            Set(settings, "FogColor", new Vector3(.1f, .2f, .3f));
            Set(settings, "_material", "Water");
            object water = FormatterServices.GetUninitializedObject(mod.WaterType);
            var world = MatrixD.CreateTranslation(1e6, -2e6, 3e6);
            Set(water, "Settings", settings); Set(water, "Radius", 60000.0); Set(water, "WaveTimer", 1234.0);
            Set(water, "WorldMatrix", world); Set(water, "WorldMatrixInv", MatrixD.Invert(world));
            Set(water, "TideDirection", Vector3D.UnitX); Set(water, "InScene", true);
            Check(mod.Settings(water) == settings && mod.Radius(water) == 60000 && mod.WaveTimer(water) == 1234
                && mod.WorldMatrix(water) == world && mod.TideDirection(water) == Vector3D.UnitX && mod.InScene(water), "water accessors");
            Check(mod.WaveHeight(settings) == 1.5f && mod.WaveScale(settings) == 3f && mod.TideHeight(settings) == 2f
                && mod.EnableFoam(settings) && mod.Lit(settings) && mod.Transparent(settings) && !mod.Volumetric(settings)
                && mod.FogColor(settings) == new Vector3(.1f, .2f, .3f) && mod.MaterialId(settings) == "Water", "settings accessors");

            // The stock depth function itself, against the surface formula the GPU shader implements (with the CPU noise
            // the shader was validated against): this is what keeps the drawn waves on the stock mod's physics
            var random = new Random(91);
            double worst = 0;
            for (int i = 0; i < 64; i++)
            {
                var direction = Vector3D.Normalize(new Vector3D(random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1));
                var local = direction * (60000 + random.NextDouble() * 100 - 50);
                float heightMultiplier = (float)(0.5 + random.NextDouble());
                double stock = mod.DepthAt(water, Vector3D.Transform(local, world), heightMultiplier, 1f);
                double surface = 60000 + FastNoiseLite.GetNoise((direction * 60000 + 1234) * 3) * 1.5 * heightMultiplier
                    + Vector3D.Dot(direction, Vector3D.UnitX) * 2;
                worst = Math.Max(worst, Math.Abs(stock - (local.Length() - surface)));
            }
            Check(worst < 1e-5, "stock depth differs from the shader's surface formula by " + worst + " m");

            // Ownership on the real stock render-session field, with draws bound to real (constructor-less) render components
            object renderSession = FormatterServices.GetUninitializedObject(mod.RenderSessionType);
            var components = Enumerable.Range(0, 2).Select(i => FormatterServices.GetUninitializedObject(mod.RenderComponentType)).ToArray();
            var draws = components.Select(c => (Action)Delegate.CreateDelegate(typeof(Action), c, mod.RenderDraw)).ToArray();
            mod.DrawAction.SetValue(renderSession, Delegate.Combine(draws));
            var ownership = new SurfaceOwnership(() => (Action)mod.DrawAction.GetValue(renderSession), value => mod.DrawAction.SetValue(renderSession, value));
            ownership.Begin();
            ownership.Set(components[0], 1, draws[0], true);
            ownership.Set(components[1], 2, draws[1], false);
            ownership.End(null);
            var list = ((Action)mod.DrawAction.GetValue(renderSession)).GetInvocationList();
            Check(list.Length == 1 && list[0].Equals(draws[1]), "owned stock surface taken out of the real draw list");
            ownership.ReleaseAll(key => true);
            Check(((Action)mod.DrawAction.GetValue(renderSession)).GetInvocationList().Length == 2, "stock draw list restored");
            Console.WriteLine("PASS stock Water Mod " + mod.Version + " bindings against its compiled scripts: accessors, real depth function within "
                + worst.ToString("G3") + " m of the shader's surface, draw list ownership");
        }

        private static void Set(object target, string name, object value)
        {
            for (var type = target.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null) { field.SetValue(target, value); return; }
            }
            throw new MissingFieldException(target.GetType().FullName, name);
        }
    }
}
