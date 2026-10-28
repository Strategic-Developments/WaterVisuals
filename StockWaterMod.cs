using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRageMath;

namespace WaterVisuals
{
    internal sealed class IdentityComparer : IEqualityComparer<object>
    {
        internal static readonly IdentityComparer Instance = new IdentityComparer();
        bool IEqualityComparer<object>.Equals(object a, object b) { return ReferenceEquals(a, b); }
        int IEqualityComparer<object>.GetHashCode(object value) { return RuntimeHelpers.GetHashCode(value); }
    }

    // Reflection bindings into the stock Water Mod (Jakaria, Workshop 2200451495, 3.23), which has no renderer bridge.
    // The mod's scripts are compiled into a fresh assembly on every world load; that assembly is found through the
    // delegates of the mod's own API dictionary, and every member used below is checked once, up front, so a different
    // mod version fails with one clear message instead of misbehaving. Per-frame reads go through compiled accessors.
    internal sealed class StockModBindings
    {
        internal readonly Assembly Assembly;
        internal readonly string Version;
        internal readonly Type SessionType, ModComponentType, RenderSessionType, RenderComponentType;
        internal readonly Type WaterType, SettingsType, ModifierType, UtilsType;
        internal readonly FieldInfo SessionInstance, SessionComponents, DrawAction;
        internal readonly MethodInfo RenderDraw, DepthMethod, ModifierMethod;
        internal readonly Func<object, IEnumerable> Waters;
        internal readonly Func<object, MyPlanet> Planet;
        internal readonly Func<object, object> Settings;
        internal readonly Func<object, MatrixD> WorldMatrix;
        internal readonly Func<object, double> Radius, WaveTimer;
        internal readonly Func<object, Vector3D> TideDirection;
        internal readonly Func<object, bool> InScene;
        internal readonly Func<object, float> WaveHeight, WaveScale, TideHeight;
        internal readonly Func<object, bool> EnableFoam, Lit, Transparent, Volumetric;
        internal readonly Func<object, Vector3> FogColor;
        internal readonly Func<object, string> MaterialId;
        // (HeightMultiplier, ScaleMultiplier) of the weather at a world position
        internal readonly Func<Vector3D, Vector2> WaveModifierAt;
        // water, world position, height multiplier, scale multiplier -> signed depth (negative below the surface)
        internal readonly Func<object, Vector3D, float, float, double> DepthAt;

        // The Water Mod assembly behind an API dictionary, or null when the delegates come from somewhere else
        internal static Assembly FindAssembly(IDictionary<string, Delegate> api)
        {
            if (api == null) return null;
            foreach (var method in api.Values)
            {
                if (method == null || method.Method == null || method.Method.DeclaringType == null) continue;
                var assembly = method.Method.DeclaringType.Assembly;
                if (assembly.GetType("Jakaria.Session", false) != null) return assembly;
            }
            return null;
        }

        internal static StockModBindings Resolve(Assembly assembly) { return new StockModBindings(assembly); }

        // The SmartWater scripts carry a renderer bridge and connect through the mod API instead
        internal static bool HasBridge(Assembly assembly)
        {
            var render = assembly.GetType("Jakaria.SessionComponents.WaterRenderSessionComponent", false);
            return render != null && render.GetField("SurfaceRenderer", BindingFlags.Public | BindingFlags.Instance) != null;
        }

        private StockModBindings(Assembly assembly)
        {
            Assembly = assembly;
            SessionType = TypeOf("Jakaria.Session");
            ModComponentType = TypeOf("Jakaria.SessionComponents.WaterModComponent");
            RenderSessionType = TypeOf("Jakaria.SessionComponents.WaterRenderSessionComponent");
            RenderComponentType = TypeOf("Jakaria.Components.WaterRenderComponent");
            WaterType = TypeOf("Jakaria.Components.WaterComponent");
            SettingsType = TypeOf("Jakaria.WaterSettings");
            ModifierType = TypeOf("Jakaria.WaveModifier");
            UtilsType = TypeOf("Jakaria.Utils.WaterUtils");
            var data = assembly.GetType("Jakaria.WaterData", false);
            var version = data == null ? null : data.GetField("Version", BindingFlags.Public | BindingFlags.Static);
            Version = version != null && version.IsLiteral ? version.GetRawConstantValue() as string ?? "unknown" : "unknown";

            SessionInstance = FieldOf(SessionType, "Instance", BindingFlags.Public | BindingFlags.Static, SessionType);
            SessionComponents = FieldOf(SessionType, "_sessionComponents", BindingFlags.NonPublic | BindingFlags.Instance, null);
            if (!typeof(IDictionary).IsAssignableFrom(SessionComponents.FieldType))
                throw Missing(SessionType, "_sessionComponents as a dictionary");
            // The render session keeps one Draw delegate per water body in this private multicast event
            DrawAction = FieldOf(RenderSessionType, "_drawAction", BindingFlags.NonPublic | BindingFlags.Instance, typeof(Action));
            RenderDraw = RenderComponentType.GetMethod("Draw", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (RenderDraw == null || RenderDraw.ReturnType != typeof(void)) throw Missing(RenderComponentType, "void Draw()");

            Waters = Getter<IEnumerable>(ModComponentType, "Waters");
            Planet = Getter<MyPlanet>(WaterType, "Planet");
            Settings = Getter<object>(WaterType, "Settings", SettingsType);
            WorldMatrix = Getter<MatrixD>(WaterType, "WorldMatrix");
            Radius = Getter<double>(WaterType, "Radius");
            WaveTimer = Getter<double>(WaterType, "WaveTimer");
            TideDirection = Getter<Vector3D>(WaterType, "TideDirection");
            InScene = Getter<bool>(WaterType, "InScene");
            WaveHeight = Getter<float>(SettingsType, "WaveHeight");
            WaveScale = Getter<float>(SettingsType, "WaveScale");
            TideHeight = Getter<float>(SettingsType, "TideHeight");
            EnableFoam = Getter<bool>(SettingsType, "EnableFoam");
            Lit = Getter<bool>(SettingsType, "Lit");
            Transparent = Getter<bool>(SettingsType, "Transparent");
            Volumetric = Getter<bool>(SettingsType, "Volumetric");
            FogColor = Getter<Vector3>(SettingsType, "FogColor");
            MaterialId = Getter<string>(SettingsType, "MaterialId");

            var height = FieldOf(ModifierType, "HeightMultiplier", BindingFlags.Public | BindingFlags.Instance, typeof(float));
            var scale = FieldOf(ModifierType, "ScaleMultiplier", BindingFlags.Public | BindingFlags.Instance, typeof(float));
            ModifierMethod = UtilsType.GetMethod("GetWaveModifier", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Vector3D) }, null);
            if (ModifierMethod == null || ModifierMethod.ReturnType != ModifierType)
                throw Missing(UtilsType, "WaveModifier GetWaveModifier(Vector3D)");
            DepthMethod = WaterType.GetMethod("GetDepthGlobal", BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(Vector3D).MakeByRefType(), ModifierType.MakeByRefType() }, null);
            if (DepthMethod == null || DepthMethod.ReturnType != typeof(double))
                throw Missing(WaterType, "double GetDepthGlobal(ref Vector3D, ref WaveModifier)");

            var position = Expression.Parameter(typeof(Vector3D), "position");
            var weather = Expression.Variable(ModifierType, "weather");
            WaveModifierAt = Expression.Lambda<Func<Vector3D, Vector2>>(Expression.Block(new[] { weather },
                Expression.Assign(weather, Expression.Call(ModifierMethod, position)),
                Expression.New(typeof(Vector2).GetConstructor(new[] { typeof(float), typeof(float) }),
                    Expression.Field(weather, height), Expression.Field(weather, scale))), position).Compile();

            var water = Expression.Parameter(typeof(object), "water");
            var at = Expression.Parameter(typeof(Vector3D), "at");
            var heightMultiplier = Expression.Parameter(typeof(float), "heightMultiplier");
            var scaleMultiplier = Expression.Parameter(typeof(float), "scaleMultiplier");
            var point = Expression.Variable(typeof(Vector3D), "point");
            var waves = Expression.Variable(ModifierType, "waves");
            DepthAt = Expression.Lambda<Func<object, Vector3D, float, float, double>>(Expression.Block(new[] { point, waves },
                Expression.Assign(point, at),
                Expression.Assign(waves, Expression.MemberInit(Expression.New(ModifierType),
                    Expression.Bind(height, heightMultiplier), Expression.Bind(scale, scaleMultiplier))),
                Expression.Call(Expression.Convert(water, WaterType), DepthMethod, point, waves)),
                water, at, heightMultiplier, scaleMultiplier).Compile();
        }

        private Type TypeOf(string name)
        {
            var type = Assembly.GetType(name, false);
            if (type == null) throw new TypeLoadException("type " + name + " not found");
            return type;
        }

        private static FieldInfo FieldOf(Type type, string name, BindingFlags flags, Type expected)
        {
            var field = type.GetField(name, flags);
            if (field == null || (expected != null && field.FieldType != expected))
                throw Missing(type, name + (expected != null ? " of type " + expected.Name : ""));
            return field;
        }

        private static Func<object, T> Getter<T>(Type type, string name, Type expected = null)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            MemberInfo member = type.GetField(name, flags);
            if (member == null) member = type.GetProperty(name, flags);
            Type memberType = member is FieldInfo ? ((FieldInfo)member).FieldType : member is PropertyInfo ? ((PropertyInfo)member).PropertyType : null;
            if (memberType == null || !typeof(T).IsAssignableFrom(memberType) || (expected != null && memberType != expected))
                throw Missing(type, name + " of type " + (expected ?? typeof(T)).Name);
            var instance = Expression.Parameter(typeof(object), "instance");
            Expression access = Expression.MakeMemberAccess(Expression.Convert(instance, type), member);
            if (memberType != typeof(T)) access = Expression.Convert(access, typeof(T));
            return Expression.Lambda<Func<object, T>>(access, instance).Compile();
        }

        private static MissingMemberException Missing(Type type, string member)
        {
            return new MissingMemberException(type.FullName + "." + member + " not found");
        }
    }

    // Keeps a mod's per-water Draw delegates out of its multicast draw list exactly while the plugin draws that water,
    // and puts them back when it stops. All calls happen on the game's main thread, around the mod's own Draw.
    internal sealed class SurfaceOwnership
    {
        private sealed class Entry
        {
            internal Action Draw;
            internal long Id;
            internal bool Suppressed;
            internal int Seen;
        }

        private readonly Func<Action> read;
        private readonly Action<Action> write;
        private readonly Dictionary<object, Entry> entries = new Dictionary<object, Entry>(IdentityComparer.Instance);
        private readonly List<object> gone = new List<object>();
        private Action pending, lastWritten;
        private bool dirty, started;
        private int frame;

        internal SurfaceOwnership(Func<Action> read, Action<Action> write) { this.read = read; this.write = write; }

        internal bool Contains(object key) { return entries.ContainsKey(key); }

        internal int SuppressedCount
        {
            get { int count = 0; foreach (var entry in entries.Values) if (entry.Suppressed) count++; return count; }
        }

        internal void Begin()
        {
            frame++;
            pending = read();
            dirty = false;
            // Someone rewrote the list since our last write (a water re-added, the mod re-initialised): make sure none
            // of the draws we own came back, or that water would be drawn twice
            if (started && !ReferenceEquals(pending, lastWritten))
                foreach (var entry in entries.Values)
                    if (entry.Suppressed) RemoveFromPending(entry.Draw);
            started = true;
        }

        // key identifies one water body (the mod's component); draw is only used the first time a key is seen
        internal void Set(object key, long id, Action draw, bool owned)
        {
            Entry entry;
            if (!entries.TryGetValue(key, out entry))
            {
                entry = new Entry { Draw = draw, Id = id };
                entries.Add(key, entry);
            }
            entry.Seen = frame;
            if (owned == entry.Suppressed) return;
            if (owned) RemoveFromPending(entry.Draw);
            else if (!Present(pending, entry.Draw)) { pending = (Action)Delegate.Combine(pending, entry.Draw); dirty = true; }
            entry.Suppressed = owned;
        }

        // Waters not set this frame are gone: the mod removed their draw itself, so they are only forgotten
        internal void End(Action<long> forgotten)
        {
            gone.Clear();
            foreach (var pair in entries) if (pair.Value.Seen != frame) gone.Add(pair.Key);
            foreach (var key in gone)
            {
                long id = entries[key].Id;
                entries.Remove(key);
                if (forgotten != null) forgotten(id);
            }
            if (dirty) write(pending);
            lastWritten = pending;
        }

        // Gives every suppressed draw whose water still exists back to the mod, once
        internal void ReleaseAll(Func<object, bool> stillPresent)
        {
            pending = read();
            dirty = false;
            foreach (var pair in entries)
            {
                var entry = pair.Value;
                if (!entry.Suppressed) continue;
                entry.Suppressed = false;
                if ((stillPresent == null || stillPresent(pair.Key)) && !Present(pending, entry.Draw))
                {
                    pending = (Action)Delegate.Combine(pending, entry.Draw);
                    dirty = true;
                }
            }
            if (dirty) write(pending);
            entries.Clear();
            started = false;
            lastWritten = null;
        }

        private void RemoveFromPending(Action draw)
        {
            var result = (Action)Delegate.Remove(pending, draw);
            if (!ReferenceEquals(result, pending)) { pending = result; dirty = true; }
        }

        private static bool Present(Action list, Action draw)
        {
            if (list == null) return false;
            foreach (var item in list.GetInvocationList()) if (item.Equals(draw)) return true;
            return false;
        }
    }

    // What the stock sealed-compartment provider needs to know about each water body this frame
    internal struct StockWaterBody
    {
        internal MyPlanet Planet;
        internal Vector3D Center;
        internal double Radius;
        internal double Slack; // highest wave plus tide above the calm radius, metres
    }

    // Drives the GPU surface for the stock Water Mod: every frame, just before the mod draws, it submits each water body
    // to the renderer (the same values the SmartWater bridge sends) and takes that body's billboard draw out of the mod
    // while the plugin owns it. Water the plugin does not draw (lava, volumetric, over the body limit, renderer not
    // ready or failed) keeps the mod's own surface.
    internal sealed class StockWaterAdapter
    {
        private readonly StockModBindings mod;
        private readonly object session, modComponent, renderSession;
        private readonly SurfaceOwnership ownership;
        private readonly Func<long, MatrixD, Vector4D, Vector4, Vector4, Vector3D, bool> submit;
        private readonly Action<long> withdraw;
        private readonly HashSet<object> present = new HashSet<object>(IdentityComparer.Instance);
        private bool disposed;
        internal readonly List<StockWaterBody> Bodies = new List<StockWaterBody>(4);
        internal Vector3D Camera;
        internal bool HasCamera;
        internal string Version { get { return mod.Version; } }
        internal int Owned { get { return ownership.SuppressedCount; } }

        private StockWaterAdapter(StockModBindings mod, object session, object modComponent, object renderSession,
            Func<long, MatrixD, Vector4D, Vector4, Vector4, Vector3D, bool> submit)
        {
            this.mod = mod;
            this.session = session;
            this.modComponent = modComponent;
            this.renderSession = renderSession;
            this.submit = submit;
            withdraw = id => submit(id, MatrixD.Identity, Vector4D.Zero, Vector4.Zero, Vector4.Zero, Vector3D.Zero);
            ownership = new SurfaceOwnership(() => (Action)mod.DrawAction.GetValue(renderSession),
                value => mod.DrawAction.SetValue(renderSession, value));
        }

        // permanent: the mod's internals do not match, retrying this session is pointless
        internal static StockWaterAdapter TryCreate(Assembly assembly,
            Func<long, MatrixD, Vector4D, Vector4, Vector4, Vector3D, bool> submit, out string message, out bool permanent)
        {
            permanent = true;
            if (assembly == null) { message = "its API does not come from a Water Mod assembly"; return null; }
            StockModBindings mod;
            try { mod = StockModBindings.Resolve(assembly); }
            catch (Exception exception) { message = "its internals differ from the supported stock 3.23 (" + exception.Message + ")"; return null; }
            permanent = false;
            object session = mod.SessionInstance.GetValue(null);
            if (session == null) { message = "its session is not running yet"; return null; }
            object modComponent = null, renderSession = null;
            foreach (object component in ((IDictionary)mod.SessionComponents.GetValue(session)).Values)
            {
                if (component == null) continue;
                var type = component.GetType();
                if (type == mod.ModComponentType) modComponent = component;
                else if (type == mod.RenderSessionType) renderSession = component;
            }
            if (modComponent == null || renderSession == null) { message = "it has no client render components yet"; return null; }
            message = "Water Mod " + mod.Version;
            return new StockWaterAdapter(mod, session, modComponent, renderSession, submit);
        }

        // Returns false when the mod's session was replaced underneath (world reload): the adapter is then dead
        internal bool BeforeDraw()
        {
            if (disposed) return true;
            if (!ReferenceEquals(mod.SessionInstance.GetValue(null), session)) return false;
            var camera = MyAPIGateway.Session == null ? null : MyAPIGateway.Session.Camera;
            if (camera == null) { HasCamera = false; return true; }
            Camera = camera.WorldMatrix.Translation;
            HasCamera = true;
            Vector2 weather = mod.WaveModifierAt(Camera);
            Bodies.Clear();
            ownership.Begin();
            foreach (object water in mod.Waters(modComponent))
            {
                if (water == null) continue;
                MyPlanet planet = mod.Planet(water);
                object settings = mod.Settings(water);
                if (planet == null || settings == null) continue;
                long id = planet.EntityId;
                MatrixD world = mod.WorldMatrix(water);
                double radius = mod.Radius(water);
                float waveHeight = mod.WaveHeight(settings), tideHeight = mod.TideHeight(settings);
                Bodies.Add(new StockWaterBody { Planet = planet, Center = world.Translation, Radius = radius,
                    Slack = Math.Abs(waveHeight) * Math.Max(1f, weather.X) + Math.Abs(tideHeight) });
                bool owned = false;
                if (mod.InScene(water) && !mod.Volumetric(settings) && mod.MaterialId(settings) == "Water")
                {
                    double depth = mod.DepthAt(water, Camera, weather.X, weather.Y);
                    if (double.IsNaN(depth) || double.IsInfinity(depth)) depth = (Camera - world.Translation).Length() - radius;
                    owned = submit(id, world, new Vector4D(radius, mod.WaveTimer(water), tideHeight, depth),
                        new Vector4(waveHeight * weather.X, mod.WaveScale(settings), mod.EnableFoam(settings) ? 1 : 0, mod.Lit(settings) ? 1 : 0),
                        new Vector4(mod.FogColor(settings), mod.Transparent(settings) ? 1 : 0), mod.TideDirection(water));
                }
                else withdraw(id);
                Action draw = null;
                if (!ownership.Contains(water))
                {
                    draw = DrawOf(planet);
                    // No render component (yet): the mod draws nothing for this water, so there is nothing to take over
                    if (draw == null) continue;
                }
                ownership.Set(water, id, draw, owned);
            }
            ownership.End(withdraw);
            return true;
        }

        private Action DrawOf(MyPlanet planet)
        {
            var components = planet.Components;
            if (components == null) return null;
            MyComponentBase component;
            if (!components.TryGet(mod.RenderComponentType, out component) || component == null || component.GetType() != mod.RenderComponentType)
            {
                component = null;
                foreach (var candidate in components)
                    if (candidate != null && candidate.GetType() == mod.RenderComponentType) { component = candidate; break; }
            }
            return component == null ? null : (Action)Delegate.CreateDelegate(typeof(Action), component, mod.RenderDraw);
        }

        // Hands every surface the plugin took back to the mod. Only when the mod's session is the one we started on.
        internal void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (!ReferenceEquals(mod.SessionInstance.GetValue(null), session)) return;
            present.Clear();
            foreach (object water in mod.Waters(modComponent)) if (water != null) present.Add(water);
            ownership.ReleaseAll(present.Contains);
            present.Clear();
        }
    }
}
