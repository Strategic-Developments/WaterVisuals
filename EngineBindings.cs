using System;
using System.Collections.Generic;
using System.Reflection;
using SharpDX.Direct3D11;
using VRageMath;

namespace WaterVisuals
{
    internal static class EngineBindings
    {
        internal static readonly Assembly Render = Assembly.Load("VRage.Render11");
        private static readonly Dictionary<Tuple<Type, string>, MemberInfo> members = new Dictionary<Tuple<Type, string>, MemberInfo>();
        internal static Type Type(string name) { return Render.GetType(name, true); }
        internal static MethodInfo Method(string type, string name)
        {
            var method = Type(type).GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (method == null) throw new MissingMethodException(type, name);
            return method;
        }

        internal static object Get(object instance, string name)
        {
            if (instance == null) return null;
            var type = instance as Type ?? instance.GetType();
            var key = Tuple.Create(type, name);
            MemberInfo member;
            lock (members)
            {
                if (!members.TryGetValue(key, out member))
                {
                    for (Type current = type; current != null && member == null; current = current.BaseType)
                    {
                        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                        member = (MemberInfo)current.GetField(name, flags) ?? current.GetProperty(name, flags);
                    }
                    if (member == null) throw new MissingMemberException(type.FullName, name);
                    members.Add(key, member);
                }
            }
            object target = instance is Type ? null : instance;
            var field = member as FieldInfo;
            return field != null ? field.GetValue(target) : ((PropertyInfo)member).GetValue(target, null);
        }

        internal static T Get<T>(object instance, string name) { return (T)Get(instance, name); }
        internal static Device Device { get { return Get<Device>(Type("VRageRender.MyRender11"), "DeviceInstance"); } }
        internal static DeviceContext Context(object rc) { return Get<DeviceContext>(rc, "DeviceContext"); }
        internal static Vector3D Camera
        {
            get { return Get<Vector3D>(Get(Get(Type("VRageRender.MyRender11"), "Environment"), "Matrices"), "CameraPosition"); }
        }
        internal static Texture2D SceneColor
        {
            get { return (Texture2D)Get(Get(Get(Type("VRage.Render11.Resources.MyGBuffer"), "Main"), "LBuffer"), "Resource"); }
        }
        internal static RenderTargetView SceneColorRtv
        {
            get { return Get<RenderTargetView>(Get(Get(Type("VRage.Render11.Resources.MyGBuffer"), "Main"), "LBuffer"), "Rtv"); }
        }
        // Without MSAA the resolved depth is the main depth itself, the one the atmosphere, clouds and later transparents test against
        private static object ResolvedDepth
        {
            get { return Get(Get(Type("VRage.Render11.Resources.MyGBuffer"), "Main"), "ResolvedDepthStencil"); }
        }
        internal static Texture2D DepthTexture { get { return Get(ResolvedDepth, "Resource") as Texture2D; } }
        internal static ShaderResourceView DepthSrv { get { return Get<ShaderResourceView>(Get(ResolvedDepth, "SrvDepth"), "Srv"); } }
        internal static ShaderResourceView StencilSrv
        {
            get { object stencil = Get(ResolvedDepth, "SrvStencil"); return stencil == null ? null : Get<ShaderResourceView>(stencil, "Srv"); }
        }
        internal static DepthStencilView DepthDsv { get { return Get<DepthStencilView>(Get(ResolvedDepth, "Dsv"), "Dsv"); } }

        // Before the scene depth is bound for writing, release every cached read of it: D3D would silently drop those
        // bindings, and the engine's shadow state would then skip rebinding them later. Clearing the cache entries too
        // makes the engine's next SetSrv rebind. Returns how many bindings were released.
        internal static int ReleaseDepthReads(object rc, DeviceContext context)
        {
            return ReleaseDepthReads(rc, context, DepthSrv, StencilSrv);
        }

        internal static int ReleaseDepthReads(object rc, DeviceContext context, ShaderResourceView depth, ShaderResourceView stencil)
        {
            int released = 0;
            var stages = new[] { "m_vertexShaderStage", "m_geometryShaderStage", "m_pixelShaderStage", "m_computeShaderStage" };
            var native = new CommonShaderStage[] { context.VertexShader, context.GeometryShader, context.PixelShader, context.ComputeShader };
            for (int s = 0; s < stages.Length; s++)
            {
                var cache = Get<ShaderResourceView[]>(Get(rc, stages[s]), "m_srvs");
                for (int i = 0; i < cache.Length; i++)
                {
                    var view = cache[i];
                    if (view == null) continue;
                    if (view != depth && view != stencil && (depth == null || view.NativePointer != depth.NativePointer)
                        && (stencil == null || view.NativePointer != stencil.NativePointer)) continue;
                    native[s].SetShaderResource(i, null);
                    cache[i] = null;
                    released++;
                }
            }
            return released;
        }
        internal static ShaderResourceView Probe
        {
            get { return Get<ShaderResourceView>(Get(Get(Type("VRage.Render11.Common.MyManagers"), "EnvironmentProbe"), "CloseCubemapFinal"), "Srv"); }
        }
        internal static object Cascades
        {
            get { return Get(Get(Type("VRage.Render11.Common.MyManagers"), "Shadows"), "ShadowCascades"); }
        }
        internal static ShaderResourceView ShadowMap
        {
            get { return Get<ShaderResourceView>(Get(Cascades, "CascadeShadowmapArray"), "Srv"); }
        }
        internal static SharpDX.Direct3D11.Buffer ShadowConstants
        {
            get { return Get<SharpDX.Direct3D11.Buffer>(Get(Cascades, "CascadeConstantBuffer"), "Buffer"); }
        }
        internal static bool AtmosphereEnabled
        {
            get
            {
                return Get<bool>(Type("VRageRender.MyAtmosphereRenderer"), "Enabled")
                    && Get<bool>(Get(Type("VRageRender.MyRender11"), "DebugOverrides"), "Atmosphere");
            }
        }

        internal static int AtmosphereQuality
        {
            get { return Convert.ToInt32(Get(Get(Get(Type("VRageRender.MyRender11"), "Settings"), "User"), "AtmosphereShaderQuality")); }
        }

        private static MethodInfo nearestAtmosphere;

        // Why the last NearestAtmosphere call returned no binding ("ok" when it did)
        internal static string LastAtmosphereReason = "ok";

        internal static AtmosphereBinding NearestAtmosphere(Vector3D camera, int steps)
        {
            var result = default(AtmosphereBinding);
            LastAtmosphereReason = "ok";
            if (steps <= 0) { LastAtmosphereReason = "Atmosphere Shader Quality is Low; the engine draws no haze on the ground either"; return result; }
            if (!AtmosphereEnabled) { LastAtmosphereReason = "the renderer's atmosphere pass is disabled"; return result; }
            var type = Type("VRageRender.MyAtmosphereRenderer");
            if (nearestAtmosphere == null)
            {
                nearestAtmosphere = type.GetMethod("GetNearestAtmosphereId", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (nearestAtmosphere == null) throw new MissingMethodException(type.FullName, "GetNearestAtmosphereId");
            }
            object id = nearestAtmosphere.Invoke(null, new object[] { camera });
            if (id == null) { LastAtmosphereReason = "no planet atmosphere is registered with the renderer"; return result; }
            var atmospheres = (System.Collections.IDictionary)Get(type, "m_atmospheres");
            var luts = (System.Collections.IDictionary)Get(type, "AtmosphereLUT");
            if (atmospheres == null || luts == null || !atmospheres.Contains(id) || !luts.Contains(id))
            { LastAtmosphereReason = "the nearest atmosphere has no density table yet"; return result; }
            object lut = Get(luts[id], "TransmittanceLut");
            if (lut == null) { LastAtmosphereReason = "the nearest atmosphere's density table is not allocated"; return result; }
            result.PlanetCenter = Get<MatrixD>(atmospheres[id], "WorldMatrix").Translation;
            result.DensityLut = Get<ShaderResourceView>(lut, "Srv");
            result.Constants = Get<SharpDX.Direct3D11.Buffer>(Get(type, "m_cb"), "Buffer");
            result.Steps = steps;
            return result;
        }

        internal static bool Supported
        {
            get
            {
                return !Get<bool>(Type("VRageRender.MyStereoRender"), "Enable")
                    && Get<bool>(Get(Type("VRageRender.MyRender11"), "DebugOverrides"), "OIT")
                    && !Get<bool>(Type("VRageRender.MyRender11"), "MultisamplingEnabled");
            }
        }

        internal static void Validate()
        {
            Method("VRageRender.MyBillboardRenderer", "RenderStandard");
            Method("VRageRender.MyTransparentRendering", "OnDeviceEnd");
            Method("VRageRender.MyTransparentRendering", "OnDeviceReset");
            Method("VRageRender.MyTransparentRendering", "OnSessionEnd");
            Method("VRageRender.MyAtmosphereRenderer", "GetNearestAtmosphereId");
            Method("VRageRender.MyAtmosphereRenderer", "RenderGBuffer");
            var contextType = Type("VRage.Render11.RenderContext.MyRenderContext");
            var stateField = contextType.GetField("m_state", BindingFlags.Instance | BindingFlags.NonPublic);
            if (stateField == null) throw new MissingFieldException("MyRenderContext", "m_state");
            foreach (var name in new[] { "m_rtvs", "m_rtvsCount", "m_dsv", "m_blendState", "m_viewport" })
                if (stateField.FieldType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) == null)
                    throw new MissingFieldException(stateField.FieldType.Name, name);
            foreach (var name in new[] { "m_atmospheres", "AtmosphereLUT", "m_cb", "Enabled" })
                if (Type("VRageRender.MyAtmosphereRenderer").GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) == null)
                    throw new MissingFieldException("MyAtmosphereRenderer", name);
            foreach (var name in new[] { "m_vertexShaderStage", "m_pixelShaderStage", "m_geometryShaderStage", "m_state" })
                if (Type("VRage.Render11.RenderContext.MyRenderContext").GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) == null)
                    throw new MissingFieldException("MyRenderContext", name);
        }
    }
}
