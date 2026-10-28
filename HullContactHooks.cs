using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Sandbox.Game.Entities;
using VRage.Game;
using VRageRender;

namespace WaterVisuals
{
    // Scope only the grid's effect-producing methods, including the stock mod's parallel block callback. Physics,
    // bubbles, character splashes and public splash APIs outside that scope keep their original behaviour. Constructors
    // still run (and play their normal sounds); only their visual registration is withdrawn. Never skip grid physics.
    internal sealed class HullContactHooks : IDisposable
    {
        private const string Id = "WaterMod.WaterVisuals.HullV1";
        private static HullContactHooks current;
        [ThreadStatic] private static bool replacing;
        private readonly HullEffects effects;
        private readonly Harmony harmony = new Harmony(Id);
        private readonly Dictionary<MethodBase, FieldInfo[]> paths = new Dictionary<MethodBase, FieldInfo[]>();
        private readonly FieldInfo splashBillboard, sprayBillboard, sprayInScene;
        internal int ScopeCount { get { return paths.Count; } }

        internal HullContactHooks(Assembly assembly, HullEffects effects)
        {
            this.effects = effects;
            var grid = assembly.GetType("Jakaria.Components.WaterPhysicsComponentGrid", true);
            var animated = assembly.GetType("Jakaria.AnimatedBillboard", true);
            var splash = assembly.GetType("Jakaria.Splash", true);
            var spray = assembly.GetType("Jakaria.SimulatedSplash", true);
            RequiredField(animated, "Billboard");
            splashBillboard = RequiredField(splash, "Billboard");
            sprayBillboard = RequiredField(spray, "Billboard");
            sprayInScene = RequiredField(spray, "InScene");
            var wakeConstructor = animated.GetConstructors().Single(c => c.GetParameters().Length == 10);
            var splashConstructor = splash.GetConstructors().Single();
            var sprayConstructor = spray.GetConstructors().Single();
            var replay = grid.GetMethod("ReplayEvents", BindingFlags.NonPublic | BindingFlags.Instance);
            if (replay != null) paths.Add(replay, new[] { RequiredField(grid, "Grid") });
            else
            {
                // Stock 3.23 creates its effects inside a compiler-generated callback used by Parallel.ForEach.
                // Discover by the actual effect constructors rather than relying on unstable generated method names.
                foreach (var type in Types(grid))
                    foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (method.GetMethodBody() == null) continue;
                        var il = PatchProcessor.GetOriginalInstructions(method);
                        if (!il.Any(i => Equals(i.operand, wakeConstructor))) continue;
                        FieldInfo outer = type == grid ? null : type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                            .SingleOrDefault(f => f.FieldType == grid);
                        if (type != grid && outer == null) throw new MissingFieldException("Cannot bind stock grid callback owner");
                        paths.Add(method, outer == null ? new[] { RequiredField(grid, "Grid") } : new[] { outer, RequiredField(grid, "Grid") });
                    }
                if (paths.Count != 1) throw new MissingMethodException("Expected one stock grid effect callback, found " + paths.Count);
            }
            var particle = typeof(MyParticlesManager).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == "TryCreateParticleEffect" && m.GetParameters().Length == 5 && m.GetParameters()[0].ParameterType == typeof(string));
            try
            {
                current = this;
                foreach (var method in paths.Keys) harmony.Patch(method, prefix: Hook(nameof(Begin)), finalizer: Hook(nameof(End)));
                harmony.Patch(wakeConstructor, prefix: Hook(nameof(WakePrefix)));
                harmony.Patch(splashConstructor, postfix: Hook(nameof(SplashPostfix)));
                harmony.Patch(sprayConstructor, postfix: Hook(nameof(SprayPostfix)));
                harmony.Patch(particle, prefix: Hook(nameof(ParticlePrefix)));
            }
            catch { Dispose(); throw; }
        }
        private static IEnumerable<Type> Types(Type root)
        {
            yield return root;
            foreach (var type in root.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
                foreach (var child in Types(type)) yield return child;
        }
        private static FieldInfo RequiredField(Type type, string name)
        {
            var field = AccessTools.Field(type, name);
            if (field == null) throw new MissingFieldException(type.FullName, name);
            return field;
        }
        private static HarmonyMethod Hook(string name) { return new HarmonyMethod(typeof(HullContactHooks), name); }
        private static void Begin(object __instance, MethodBase __originalMethod, out bool __state)
        {
            __state = replacing; replacing = false;
            var self = current;
            if (self == null) return;
            try
            {
                object value = __instance;
                foreach (var field in self.paths[__originalMethod]) { if (value == null) return; value = field.GetValue(value); }
                var grid = value as MyCubeGrid;
                replacing = grid != null && self.effects.Owns(grid.EntityId);
            }
            catch { self.effects.Withdraw(); } // visual interception must never break the mod's simulation
        }
        private static Exception End(Exception __exception, bool __state) { replacing = __state; return __exception; }
        private static void WakePrefix(ref bool __7) { if (replacing) __7 = false; }
        private static void SplashPostfix(object __instance)
        {
            var self = current;
            if (!replacing || self == null) return;
            try
            {
                var value = self.splashBillboard.GetValue(__instance) as MyBillboard;
                if (value != null) MyTransparentGeometry.RemovePersistentBillboard(value);
            }
            catch { self.effects.Withdraw(); }
        }
        private static void SprayPostfix(object __instance)
        {
            var self = current;
            if (!replacing || self == null) return;
            try
            {
                var value = self.sprayBillboard.GetValue(__instance) as MyBillboard;
                if (value != null) MyTransparentGeometry.RemovePersistentBillboard(value);
                self.sprayInScene.SetValue(__instance, false);
            }
            catch { self.effects.Withdraw(); }
        }
        private static bool ParticlePrefix(string __0, ref bool __result)
        {
            if (!replacing || __0 != "WaterSplashSmall") return true;
            __result = false; return false;
        }
        public void Dispose()
        {
            effects.Withdraw();
            harmony.UnpatchAll(Id);
            if (ReferenceEquals(current, this)) current = null;
        }
    }
}
