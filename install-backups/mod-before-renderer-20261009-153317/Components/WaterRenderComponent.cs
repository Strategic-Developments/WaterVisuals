using Jakaria.SessionComponents;
using Jakaria.Utils;
using Sandbox.Game.Components;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;
using VRageRender;
using static Jakaria.Components.WaterRenderComponent;

namespace Jakaria.Components
{
    /// <summary>
    /// Component that handles rendering for <see cref="WaterComponent"/>
    /// </summary>
    public class WaterRenderComponent : MyEntityComponentBase
    {
        public const int MIN_DEPTH = 4;

        /// <summary>
        /// A collapsed subtree is kept alive for this many LOD passes before its chunks and billboards are released.
        /// Re-splitting a cached subtree costs nothing; rebuilding it allocates every chunk and billboard again.
        /// </summary>
        private const int CACHED_CHILDREN_MAX_PASSES = 48;

        /// <summary>
        /// Squared camera movement (in meters) that triggers a LOD pass
        /// </summary>
        private const double LOD_REBUILD_DISTANCE_SQUARED = 15;

        public Vector3D LocalCameraPosition;
        public double DistanceToHorizon;
        public double CameraAltitude;

        private RenderFace[] _renderFaces = new RenderFace[6];

        private Vector3D _lastLODBuildPositionLocal;
        private WaveModifier _modifier = WaveModifier.Default;

        /// <summary>
        /// Values that are identical for every chunk in a frame, computed once in <see cref="Draw"/>
        /// </summary>
        private FrameConstants _frame;

        public WaterComponent Water;

        private WaterRenderSessionComponent _renderSessionComponent;
        private WaterSettingsComponent _settingsComponent;

        private readonly Action<RenderFace> _drawFaceAction;

        public override string ComponentTypeDebugString => nameof(WaterRenderComponent);

        public WaterRenderComponent()
        {
            _drawFaceAction = DrawFace;
        }

        public override void OnAddedToContainer()
        {
            base.OnAddedToContainer();

            _renderSessionComponent = Session.Instance.Get<WaterRenderSessionComponent>();
            _settingsComponent = Session.Instance.Get<WaterSettingsComponent>();

            Water = Entity.Components.Get<WaterComponent>();

            RebuildLOD();
        }

        public static void GetLeafs(RenderFace.RenderChunk chunk, List<RenderFace.RenderChunk> leafs)
        {
            if (chunk.Children == null)
            {
                leafs.Add(chunk);
                return;
            }

            foreach (var child in chunk.Children)
            {
                GetLeafs(child, leafs);
            }
        }

        /// <summary>
        /// Calculates the maximum possible number of leafs for a given depth in a quadtree
        /// </summary>
        private static int GetMaxPossibleLeafs(int depth)
        {
            int sum = 1;

            for (int i = 0; i < depth; i++)
            {
                sum *= 4;
            }

            return sum;
        }

        /// <summary>
        /// Updates the level of detail for the water surface
        /// </summary>
        public void UpdateLOD()
        {
            _frame.SplitFactor = 3.0 + (_settingsComponent.Settings.Quality * 2.0);

            foreach (var face in _renderFaces)
            {
                face.UpdateLOD();
            }
        }

        /// <summary>
        /// Completely rebuilds render surface from scratch
        /// </summary>
        public void RebuildLOD()
        {
            _lastLODBuildPositionLocal = Vector3D.MaxValue;
            for (int i = 0; i < _renderFaces.Length; i++)
            {
                _renderFaces[i] = new RenderFace(this, Base6Directions.Directions[i]);
            }
        }

        /// <summary>
        /// Integer-exponent fast path for the per-chunk specular/fresnel powers
        /// </summary>
        private static float FastPow(float value, float exponent)
        {
            if (exponent == 1f)
                return value;
            if (exponent == 2f)
                return value * value;
            if (exponent == 4f)
            {
                value *= value;
                return value * value;
            }
            if (exponent == 8f)
            {
                value *= value;
                value *= value;
                return value * value;
            }

            return (float)Math.Pow(value, exponent);
        }

        private static double SafeOffset(double value)
        {
            return double.IsNaN(value) || double.IsInfinity(value) ? 0 : value;
        }

        public void Draw()
        {
            if (!Water.InScene)
                return;

            _modifier = _renderSessionComponent.CameraWaveModifier;
            LocalCameraPosition = Vector3D.Transform(_renderSessionComponent.CameraPosition, ref Water.WorldMatrixInv);
            CameraAltitude = Water.GetDepthLocal(ref LocalCameraPosition, ref _modifier);
            DistanceToHorizon = CameraAltitude < 0 ? 250 : Math.Max(Math.Sqrt((Math.Pow(Math.Max(CameraAltitude, 25) + Water.Radius, 2)) - (Water.Radius * Water.Radius)), 500);

            if (double.IsPositiveInfinity(CameraAltitude) || double.IsNegativeInfinity(CameraAltitude))
            {
                Vector3 local = (Vector3)LocalCameraPosition;
                CameraAltitude = Vector3D.Distance(Water.Planet.GetClosestSurfacePointLocal(ref local), LocalCameraPosition);
            }

            if (Vector3D.DistanceSquared(LocalCameraPosition, _lastLODBuildPositionLocal) >= LOD_REBUILD_DISTANCE_SQUARED)
            {
                UpdateLOD();
                _lastLODBuildPositionLocal = LocalCameraPosition;
            }

            //Everything below used to be recomputed for every single chunk, every frame
            Configs.PlanetConfig planetConfig = Water.PlanetConfig;
            WaterSettings settings = Water.Settings;

            _frame.HorizonDistanceSquared = DistanceToHorizon * DistanceToHorizon;
            _frame.FoamMaxRadius = 256.0 * _settingsComponent.Settings.Quality;
            _frame.ScaleOffset = SafeOffset(Math.Min(Math.Pow(CameraAltitude / 2000, planetConfig.DistantRadiusScaler), Water.Radius * planetConfig.DistantRadiusOffset));
            _frame.SoftnessOffset = (float)SafeOffset(Math.Min(Math.Pow(CameraAltitude / 2000, planetConfig.DistantSoftnessScaler), Water.Radius * planetConfig.DistantSoftnessOffset) * planetConfig.DistantSoftnessMultiplier);
            _frame.DrawBottom = CameraAltitude > 0 && CameraAltitude < 5000;
            _frame.CameraUnderwater = CameraAltitude < 0;
            _frame.CameraPosition = _renderSessionComponent.CameraPosition;
            _frame.SunDirection = _renderSessionComponent.SunDirection;
            _frame.Lit = settings.Lit;
            _frame.Transparent = settings.Transparent;
            _frame.DrawFoam = CameraAltitude > 0 && settings.EnableFoam;
            _frame.FlatWaves = settings.WaveHeight == 0;
            _frame.ColorIntensity = planetConfig.ColorIntensity;
            _frame.AmbientColorIntensity = planetConfig.AmbientColorIntensity;
            _frame.Specularity = planetConfig.Specularity;
            _frame.SpecularIntensity = planetConfig.SpecularIntensity;
            _frame.Fresnel = settings.Material.Fresnel;
            _frame.Reflectivity = settings.Material.Reflectivity;
            _frame.Texture = settings.Texture;
            _frame.FoamNoiseOffset = Water.WaveTimer;
            _frame.FoamNoiseScale = settings.WaveScale;

            MyAPIGateway.Parallel.ForEach(_renderFaces, _drawFaceAction);
        }

        private static void DrawFace(RenderFace face)
        {
            face.Draw();
        }

        /// <summary>
        /// Per-frame constants shared by every chunk
        /// </summary>
        private struct FrameConstants
        {
            public double SplitFactor;
            public double HorizonDistanceSquared;
            public double FoamMaxRadius;
            public double ScaleOffset;
            public float SoftnessOffset;
            public bool DrawBottom;
            public bool CameraUnderwater;
            public bool Lit;
            public bool Transparent;
            public bool DrawFoam;
            public bool FlatWaves;
            public Vector3D CameraPosition;
            public Vector3 SunDirection;
            public float ColorIntensity;
            public float AmbientColorIntensity;
            public float Specularity;
            public float SpecularIntensity;
            public float Fresnel;
            public float Reflectivity;
            public MyStringId Texture;
            public double FoamNoiseOffset;
            public double FoamNoiseScale;
        }

        public class RenderFace
        {
            private WaterRenderComponent _renderComponent;
            private Vector3D _direction;
            private Vector3D _perpendicularA;
            private Vector3D _perpendicularB;

            private List<RenderChunk> _maxDepthCache = new List<RenderChunk>();
            private List<RenderChunk> _minNodeCache = new List<RenderChunk>();

            public RenderChunk Chunk;
            public List<MyBillboard> BillboardCache = new List<MyBillboard>();

            public RenderFace(WaterRenderComponent renderComponent, Vector3 direction)
            {
                _renderComponent = renderComponent;
                _direction = direction;
                _perpendicularA = new Vector3D(_direction.Y, _direction.Z, _direction.X);
                _perpendicularB = _direction.Cross(_perpendicularA);

                _minNodeCache.EnsureCapacity(GetMaxPossibleLeafs(MIN_DEPTH));
                Chunk = new RenderChunk(_renderComponent, 0, _renderComponent.Water.Radius, this, _direction * _renderComponent.Water.Radius);

                GetLeafs(Chunk, _minNodeCache);
            }

            public void UpdateLOD()
            {
                _maxDepthCache.Clear();

                foreach (var chunk in _minNodeCache)
                {
                    chunk.UpdateLOD(_maxDepthCache);
                }
            }

            public void Draw()
            {
                BillboardCache.Clear();
                foreach (var chunk in _maxDepthCache)
                {
                    chunk.Draw();
                }

                if (BillboardCache.Count > 0)
                    MyTransparentGeometry.AddBillboards(BillboardCache, false);
            }

            public class RenderChunk
            {
                public RenderChunk[] Children;

                /// <summary>
                /// Children of this chunk from the last time it was split, kept so a camera moving back and forth does not reallocate the subtree
                /// </summary>
                private RenderChunk[] _cachedChildren;
                private int _collapsedPasses;

                private readonly int _depth;
                private readonly int _textureId;
                private readonly double _radius;
                private readonly Vector3D _localPosition;
                private readonly RenderFace _renderFace;

                //Normals only depend on the chunk's position on the cube face, so they are computed once instead of 5 times per frame
                private Vector3D _normal;
                private Vector3D _normal1;
                private Vector3D _normal2;
                private Vector3D _normal3;
                private Vector3D _normal4;

                private readonly WaterRenderComponent _renderComponent;

                private MyBillboard _topBillboard;
                private MyBillboard _bottomBillboard;
                private MyBillboard _seaFoamBillboard;

                public RenderChunk(WaterRenderComponent renderComponent, int depth, double radius, RenderFace renderFace, Vector3D localPosition)
                {
                    _renderComponent = renderComponent;
                    _depth = depth;
                    _radius = radius;
                    _renderFace = renderFace;
                    _localPosition = localPosition;

                    _normal = Vector3D.Normalize(localPosition);

                    Vector3D axisA = renderFace._perpendicularA * radius;
                    Vector3D axisB = renderFace._perpendicularB * radius;

                    _normal1 = Vector3D.Normalize(localPosition - axisA - axisB);
                    _normal2 = Vector3D.Normalize(localPosition + axisA + axisB);
                    _normal3 = Vector3D.Normalize(localPosition - axisA + axisB);
                    _normal4 = Vector3D.Normalize(localPosition + axisA - axisB);

                    _textureId = Math.Abs(((int)(localPosition.X + localPosition.Y + localPosition.Z) / 20) % 4);

                    if (_depth < MIN_DEPTH)
                    {
                        Split();
                    }
                }

                private void Split()
                {
                    if (_cachedChildren != null)
                    {
                        Children = _cachedChildren;
                        _cachedChildren = null;
                        return;
                    }

                    double halfRadius = _radius / 2;
                    int detailPlusOne = _depth + 1;

                    Vector3D axisAPremultiplied = _renderFace._perpendicularA * halfRadius;
                    Vector3D axisBPremultiplied = _renderFace._perpendicularB * halfRadius;

                    Children = new RenderChunk[4]
                    {
                            new RenderChunk(_renderComponent, detailPlusOne, halfRadius, _renderFace, _localPosition + (-axisAPremultiplied + -axisBPremultiplied)),
                            new RenderChunk(_renderComponent, detailPlusOne, halfRadius, _renderFace, _localPosition + (-axisAPremultiplied + axisBPremultiplied)),
                            new RenderChunk(_renderComponent, detailPlusOne, halfRadius, _renderFace, _localPosition + (axisAPremultiplied + -axisBPremultiplied)),
                            new RenderChunk(_renderComponent, detailPlusOne, halfRadius, _renderFace, _localPosition + (axisAPremultiplied + axisBPremultiplied))
                    };
                }

                public void UpdateLOD(List<RenderChunk> chunks)
                {
                    bool shouldSplit = _radius > WaterData.MinWaterSplitRadius
                        && ((_normal * _renderComponent.Water.Radius) - _renderComponent.LocalCameraPosition).AbsMax() < _radius * _renderComponent._frame.SplitFactor;

                    if (shouldSplit)
                    {
                        if (Children == null)
                        {
                            Split();
                        }
                    }
                    else
                    {
                        if (Children != null)
                        {
                            _cachedChildren = Children;
                            Children = null;
                            _collapsedPasses = 0;
                        }
                        else if (_cachedChildren != null)
                        {
                            _collapsedPasses++;

                            if (_collapsedPasses > CACHED_CHILDREN_MAX_PASSES)
                                _cachedChildren = null;
                        }
                    }

                    if (Children == null)
                    {
                        chunks.Add(this);
                    }
                    else
                    {
                        foreach (var child in Children)
                        {
                            child.UpdateLOD(chunks);
                        }
                    }
                }

                public void Draw()
                {
                    WaterComponent water = _renderComponent.Water;

                    if (!water.InScene)
                        return;

                    if (Children != null)
                    {
                        foreach (var child in Children)
                        {
                            child.Draw();
                        }

                        return;
                    }

                    if (_radius > 8)
                    {
                        Vector3D localPosition = _normal * water.Radius;

                        if (Vector3D.DistanceSquared(localPosition, _renderComponent.LocalCameraPosition) > _renderComponent._frame.HorizonDistanceSquared)
                            return;
                    }

                    double depth1;
                    double depth2;
                    double depth3;
                    double depth4;

                    MyQuadD quad = new MyQuadD()
                    {
                        Point0 = Vector3D.Transform(water.GetClosestSurfacePointFromNormalLocal(ref _normal1, ref _renderComponent._modifier, out depth1), ref water.WorldMatrix),
                        Point1 = Vector3D.Transform(water.GetClosestSurfacePointFromNormalLocal(ref _normal3, ref _renderComponent._modifier, out depth2), ref water.WorldMatrix),
                        Point2 = Vector3D.Transform(water.GetClosestSurfacePointFromNormalLocal(ref _normal2, ref _renderComponent._modifier, out depth3), ref water.WorldMatrix),
                        Point3 = Vector3D.Transform(water.GetClosestSurfacePointFromNormalLocal(ref _normal4, ref _renderComponent._modifier, out depth4), ref water.WorldMatrix)
                    };

                    if (water.Settings.Volumetric)
                    {
                        int depths = 0;
                        double averageDepth = 0;
                        if (depth1 > 0)
                        {
                            averageDepth += Vector3D.DistanceSquared(water.WorldMatrix.Translation, quad.Point0);
                            depths++;
                        }

                        if (depth2 > 0)
                        {
                            averageDepth += Vector3D.DistanceSquared(water.WorldMatrix.Translation, quad.Point1);
                            depths++;
                        }
                        if (depth3 > 0)
                        {
                            averageDepth += Vector3D.DistanceSquared(water.WorldMatrix.Translation, quad.Point2);
                            depths++;
                        }
                        if (depth4 > 0)
                        {
                            averageDepth += Vector3D.DistanceSquared(water.WorldMatrix.Translation, quad.Point3);
                            depths++;
                        }
                        if (depths == 0)
                            return;

                        averageDepth = Math.Sqrt(averageDepth / depths);

                        if (depth1 == 0)
                            quad.Point0 = Vector3D.Transform(_normal1 * averageDepth, ref water.WorldMatrix);
                        if (depth2 == 0)
                            quad.Point1 = Vector3D.Transform(_normal3 * averageDepth, ref water.WorldMatrix);
                        if (depth3 == 0)
                            quad.Point2 = Vector3D.Transform(_normal2 * averageDepth, ref water.WorldMatrix);
                        if (depth4 == 0)
                            quad.Point3 = Vector3D.Transform(_normal4 * averageDepth, ref water.WorldMatrix);
                    }

                    Vector3 quadNormal;
                    if (_renderComponent._frame.FlatWaves)
                        quadNormal = (Vector3)Vector3D.TransformNormal(_normal1, ref water.WorldMatrix);
                    else
                        quadNormal = Vector3.Normalize((Vector3)Vector3D.Cross(quad.Point2 - quad.Point0, quad.Point1 - quad.Point0));

                    double scaleOffset = _renderComponent._frame.ScaleOffset;
                    if (scaleOffset != 0)
                    {
                        quad.Point0 += _normal1 * scaleOffset;
                        quad.Point1 += _normal3 * scaleOffset;
                        quad.Point2 += _normal2 * scaleOffset;
                        quad.Point3 += _normal4 * scaleOffset;
                    }

                    Vector3 sunDirection = _renderComponent._frame.SunDirection;
                    Vector3D cameraPosition = _renderComponent._frame.CameraPosition;

                    float sunDot = _renderComponent._frame.Lit ? Vector3.Dot(quadNormal, sunDirection) : 1;
                    float colorIntensity = _renderComponent._frame.Lit ? Math.Max(sunDot, _renderComponent._frame.AmbientColorIntensity) * _renderComponent._frame.ColorIntensity : _renderComponent._frame.ColorIntensity;

                    float specularity = 0;
                    if (sunDot > 0)
                    {
                        //The view vector is world space (camera to the quad); the previous code mixed a water-local camera position with world points
                        Vector3 halfVector = Vector3.Normalize(sunDirection + Vector3.Normalize((Vector3)(cameraPosition - ((quad.Point0 + quad.Point1) * 0.5))));
                        specularity = FastPow(Math.Max(Vector3.Dot(quadNormal, halfVector), 0), _renderComponent._frame.Specularity) * _renderComponent._frame.SpecularIntensity;
                    }

                    float fresnel = FastPow(Math.Max(1f - Math.Abs(Vector3.Dot(quadNormal, Vector3.Normalize((Vector3)(cameraPosition - quad.Point0)))), 0), _renderComponent._frame.Fresnel);
                    float reflectivity = _renderComponent._frame.Reflectivity * Math.Max(fresnel, 0.1f);

                    float softnessOffset = _renderComponent._frame.SoftnessOffset + WaterData.WaterVisibility * fresnel;

                    //Bottom Billboard
                    if (_renderComponent._frame.DrawBottom)
                    {
                        if (_bottomBillboard == null)
                        {
                            _bottomBillboard = new MyBillboard()
                            {
                                Material = _renderComponent._frame.Texture,
                                CustomViewProjection = -1,
                                UVSize = Vector2.One,
                                BlendType = WaterData.BlendType,
                            };
                        }

                        Vector3D seperator = _normal1 * WaterData.WaterVisibility;

                        _bottomBillboard.Material = _renderComponent._frame.Texture;
                        _bottomBillboard.Color = WaterData.WhiteColor;

                        _bottomBillboard.ColorIntensity = colorIntensity + specularity;
                        _bottomBillboard.Position0 = quad.Point0 - seperator;
                        _bottomBillboard.Position1 = quad.Point1 - seperator;
                        _bottomBillboard.Position2 = quad.Point2 - seperator;
                        _bottomBillboard.Position3 = quad.Point3 - seperator;
                        _bottomBillboard.SoftParticleDistanceScale = softnessOffset;
                        _bottomBillboard.Reflectivity = reflectivity;

                        _renderFace.BillboardCache.Add(_bottomBillboard);
                    }

                    //Top billboard
                    if (_topBillboard == null)
                    {
                        _topBillboard = new MyBillboard()
                        {
                            Material = _renderComponent._frame.Texture,
                            CustomViewProjection = -1,
                            UVSize = Vector2.One,
                            BlendType = WaterData.BlendType
                        };
                    }

                    _topBillboard.Material = _renderComponent._frame.Texture;
                    _topBillboard.SoftParticleDistanceScale = 0.5f + softnessOffset;
                    _topBillboard.Reflectivity = reflectivity;
                    if (_renderComponent._frame.CameraUnderwater)
                    {
                        _topBillboard.Color = WaterData.WaterUnderwaterColor;
                        _topBillboard.ColorIntensity = colorIntensity;
                    }
                    else
                    {
                        _topBillboard.ColorIntensity = colorIntensity + specularity;

                        if (_renderComponent._frame.Transparent)
                        {
                            _topBillboard.Color = Vector4.Lerp(WaterData.WaterShallowColor, WaterData.WhiteColor, fresnel);
                        }
                        else
                        {
                            _topBillboard.Color = WaterData.WhiteColor;
                        }
                    }

                    _topBillboard.Position0 = quad.Point0;
                    _topBillboard.Position1 = quad.Point1;
                    _topBillboard.Position2 = quad.Point2;
                    _topBillboard.Position3 = quad.Point3;

                    _renderFace.BillboardCache.Add(_topBillboard);

                    //Sea foam
                    if (_renderComponent._frame.DrawFoam && _radius < _renderComponent._frame.FoamMaxRadius)
                    {
                        Vector3D noisePosition = (quad.Point0 + _renderComponent._frame.FoamNoiseOffset) * _renderComponent._frame.FoamNoiseScale;

                        float intensity = (float)Math.Max(FastNoiseLite.GetNoise(noisePosition.X, noisePosition.Y, noisePosition.Z) / 0.25, 0);

                        if (_seaFoamBillboard == null)
                            _seaFoamBillboard = new MyBillboard()
                            {
                                Material = WaterData.FoamMaterial,
                                CustomViewProjection = -1,
                                UVSize = WaterData.FoamUVSize,
                                UVOffset = new Vector2(_textureId / 4f, 0),
                            };

                        _seaFoamBillboard.Position0 = quad.Point0;
                        _seaFoamBillboard.Position1 = quad.Point1;
                        _seaFoamBillboard.Position2 = quad.Point2;
                        _seaFoamBillboard.Position3 = quad.Point3;
                        _seaFoamBillboard.ColorIntensity = colorIntensity + specularity;

                        if (intensity > 0.2f)
                        {
                            _seaFoamBillboard.Color = WaterData.WhiteColor * intensity;
                            _seaFoamBillboard.UVOffset.Y = 0.0f;
                        }
                        else
                        {
                            _seaFoamBillboard.Color = WaterData.WhiteColor * (1f - intensity);
                            _seaFoamBillboard.UVOffset.Y = 0.5f;
                        }

                        _renderFace.BillboardCache.Add(_seaFoamBillboard);
                    }
                }
            }
        }
    }
}
