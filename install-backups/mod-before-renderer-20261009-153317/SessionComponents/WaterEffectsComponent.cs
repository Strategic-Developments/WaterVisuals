using Jakaria.Components;
using Jakaria.Utils;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Utils;
using VRageMath;

namespace Jakaria.SessionComponents
{
    /// <summary>
    /// Component that simulates effects like birds, splashes, etc.
    /// </summary>
    public class WaterEffectsComponent : SessionComponentBase
    {
        /// <summary>
        /// Hard cap on live surface splashes; a large ship slamming into the water can request hundreds in one tick
        /// </summary>
        public const int MAX_SURFACE_SPLASHES = 128;

        public List<Splash> SurfaceSplashes = new List<Splash>(MAX_SURFACE_SPLASHES);
        public List<AnimatedPointBillboard> Bubbles = new List<AnimatedPointBillboard>();
        public AnimatedPointBillboard[] AmbientBubbles = new AnimatedPointBillboard[128];
        public List<SimulatedSplash> SimulatedSplashes = new List<SimulatedSplash>();

        private WaterRenderSessionComponent _renderComponent;

        private void OnWaterChanged(WaterComponent water)
        {
            if (water == null || water.Settings.Material.DrawBubbles)
            {
                lock (Bubbles)
                {
                    foreach (var bubble in Bubbles)
                    {
                        if (bubble != null && bubble.InScene && bubble.Billboard != null)
                            MyTransparentGeometry.RemovePersistentBillboard(bubble.Billboard);
                    }

                    Bubbles.Clear();
                }
            }

            if (water == null || water.Settings.Material.DrawSplashes)
            {
                lock (SurfaceSplashes)
                {
                    foreach (var splash in SurfaceSplashes)
                    {
                        if (splash != null && splash.Billboard != null)
                            MyTransparentGeometry.RemovePersistentBillboard(splash.Billboard);
                    }

                    SurfaceSplashes.Clear();
                }

                lock (SimulatedSplashes)
                {
                    foreach (var splash in SimulatedSplashes)
                    {
                        if (splash != null && splash.InScene && splash.Billboard != null)
                            MyTransparentGeometry.RemovePersistentBillboard(splash.Billboard);
                    }

                    SimulatedSplashes.Clear();
                }
            }
        }

        public override void UpdateAfterSimulation()
        {
            if (!MyAPIGateway.Utilities.IsDedicated && MyAPIGateway.Session != null && MyAPIGateway.Session.Player != null && MyAPIGateway.Session.Camera != null)
            {
                if (_renderComponent.ClosestPlanet != null)
                {
                    _renderComponent.CameraGravityDirection = Vector3.Normalize(_renderComponent.ClosestPlanet.PositionComp.GetPosition() - _renderComponent.CameraPosition);

                    WaterComponent water = _renderComponent.ClosestWater;

                    if (water != null)
                    {
                        UpdateSurfaceSplashes(water);

                        lock (SimulatedSplashes)
                        {
                            for (int i = SimulatedSplashes.Count - 1; i >= 0; i--)
                            {
                                SimulatedSplash splash = SimulatedSplashes[i];
                                if (splash == null || splash.MarkedForClose)
                                {
                                    if (splash != null && splash.InScene && splash.Billboard != null)
                                        MyTransparentGeometry.RemovePersistentBillboard(splash.Billboard);

                                    SimulatedSplashes.RemoveAtFast(i);
                                    continue;
                                }
                                else
                                {
                                    splash.Simulate();
                                }
                            }
                        }

                        if (water.Settings.Material.DrawBubbles)
                        {
                            lock (Bubbles)
                            {
                                for (int i = Bubbles.Count - 1; i >= 0; i--)
                                {
                                    AnimatedPointBillboard Bubble = Bubbles[i];
                                    if (Bubble == null || Bubble.MarkedForClose)
                                    {
                                        if (Bubble != null && Bubble.InScene && Bubble.Billboard != null)
                                            MyTransparentGeometry.RemovePersistentBillboard(Bubble.Billboard);

                                        Bubbles.RemoveAtFast(i);
                                        continue;
                                    }
                                    else
                                    {
                                        Bubble.Simulate();
                                    }
                                }
                            }

                            UpdateAmbientBubbles();
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Ages the surface ripples and keeps their quads on the (moving) fluid surface. This positioning was lost in an earlier
        /// refactor, which left every ripple as an invisible degenerate quad while still paying for its persistent billboard.
        /// </summary>
        private void UpdateSurfaceSplashes(WaterComponent water)
        {
            lock (SurfaceSplashes)
            {
                if (SurfaceSplashes.Count == 0)
                    return;

                Vector3D axisA;
                Vector3D axisB;
                Vector4 color = _renderComponent.WhiteColor * water.PlanetConfig.ColorIntensity;

                for (int i = SurfaceSplashes.Count - 1; i >= 0; i--)
                {
                    Splash splash = SurfaceSplashes[i];
                    if (splash == null || splash.Life > splash.MaxLife)
                    {
                        if (splash != null && splash.Billboard != null)
                            MyTransparentGeometry.RemovePersistentBillboard(splash.Billboard);

                        SurfaceSplashes.RemoveAtFast(i);
                        continue;
                    }

                    splash.Life++;

                    if (splash.Billboard == null)
                        continue;

                    float lifeRatio = (float)splash.Life / splash.MaxLife;
                    float size = splash.Radius * lifeRatio;
                    axisA = _renderComponent.GravityAxisA * size;
                    axisB = _renderComponent.GravityAxisB * size;

                    splash.Billboard.Position0 = water.GetClosestSurfacePointGlobal(splash.Position - axisA - axisB, ref _renderComponent.CameraWaveModifier);
                    splash.Billboard.Position1 = water.GetClosestSurfacePointGlobal(splash.Position - axisA + axisB, ref _renderComponent.CameraWaveModifier);
                    splash.Billboard.Position2 = water.GetClosestSurfacePointGlobal(splash.Position + axisA + axisB, ref _renderComponent.CameraWaveModifier);
                    splash.Billboard.Position3 = water.GetClosestSurfacePointGlobal(splash.Position + axisA - axisB, ref _renderComponent.CameraWaveModifier);
                    splash.Billboard.Color = color * (1f - lifeRatio);
                }
            }
        }

        /// <summary>
        /// Keeps the cloud of ambient bubbles around an underwater camera topped up
        /// </summary>
        private void UpdateAmbientBubbles()
        {
            if (!_renderComponent.CameraUnderwater)
                return;

            lock (AmbientBubbles)
            {
                //The grid lookup is a pruning-structure query; do it at most once per tick instead of once per expired bubble
                bool gridLookedUp = false;
                IMyCubeGrid grid = null;

                for (int i = 0; i < AmbientBubbles.Length; i++)
                {
                    AnimatedPointBillboard Bubble = AmbientBubbles[i];
                    if (Bubble == null || Bubble.MarkedForClose)
                    {
                        if (Bubble != null && Bubble.InScene && Bubble.Billboard != null)
                            MyTransparentGeometry.RemovePersistentBillboard(Bubble.Billboard);

                        if (!gridLookedUp)
                        {
                            gridLookedUp = true;
                            grid = WaterUtils.GetApproximateGrid(_renderComponent.CameraPosition);
                        }

                        if (grid != null)
                        {
                            for (int j = 0; j < 10; j++)
                            {
                                Vector3D randomPosition = _renderComponent.CameraPosition + (MyUtils.GetRandomVector3Normalized() * MyUtils.GetRandomFloat(5, 40));
                                Vector3I localPosition = grid.WorldToGridInteger(randomPosition);
                                if (grid.GetCubeBlock(localPosition) == null && !grid.IsRoomAtPositionAirtight(localPosition))
                                {
                                    var bubble = AmbientBubbles[i] = new AnimatedPointBillboard(randomPosition, -_renderComponent.CameraGravityDirection, 0.05f, MyUtils.GetRandomInt(150, 250), 0, WaterData.BubbleMaterial);
                                    bubble.Billboard.Color *= _renderComponent.WhiteColor;
                                    break;
                                }
                            }
                        }
                        else
                        {
                            var bubble = AmbientBubbles[i] = new AnimatedPointBillboard(_renderComponent.CameraPosition + (MyUtils.GetRandomVector3Normalized() * MyUtils.GetRandomFloat(5, 40)), -_renderComponent.CameraGravityDirection, 0.05f, MyUtils.GetRandomInt(150, 250), 0, WaterData.BubbleMaterial);
                            bubble.Billboard.Color *= _renderComponent.WhiteColor;
                        }
                    }
                    else
                    {
                        Bubble.Simulate();
                    }
                }
            }
        }

        /// <summary>
        /// Creates a bubble (for underwater only)
        /// </summary>
        public void CreateBubble(ref Vector3D position, float radius)
        {
            if (_renderComponent.ClosestWater == null || !_renderComponent.ClosestWater.Settings.Material.DrawBubbles)
                return;

            lock (Bubbles)
                Bubbles.Add(new AnimatedPointBillboard(position, -_renderComponent.CameraGravityDirection, radius, MyUtils.GetRandomInt(250, 500), MyUtils.GetRandomFloat(0, 360), WaterData.BubblesMaterial));
        }

        public void CreateSplash(Vector3D Position, float Radius, bool Audible)
        {
            if (_renderComponent.ClosestWater == null || !_renderComponent.ClosestWater.Settings.Material.DrawSplashes)
                return;

            lock (SurfaceSplashes)
            {
                if (SurfaceSplashes.Count >= MAX_SURFACE_SPLASHES)
                    return;

                SurfaceSplashes.Add(new Splash(Position, Radius, Audible ? 1 : 0));
            }
        }

        public void CreatePhysicsSplash(Vector3D Position, Vector3D Velocity, float Radius, float Variation, int Count = 1)
        {
            lock (SimulatedSplashes)
            {
                for (int i = 0; i < Count; i++)
                {
                    Vector3 randomHemisphere = MyUtils.GetRandomVector3HemisphereNormalized(Vector3.Normalize(Velocity)) * 20;
                    float rand = MyUtils.GetRandomFloat(-1, 1);
                    SimulatedSplashes.Add(new SimulatedSplash(Position + (randomHemisphere / 2), (Velocity + randomHemisphere * (rand * Variation)) / 3, Radius + rand + 1, _renderComponent.ClosestWater));
                }
            }
        }

        private void MyExplosions_OnExplosion(ref MyExplosionInfo explosionInfo)
        {
            if (!MyAPIGateway.Utilities.IsDedicated && _renderComponent.ClosestWater != null)
            {
                float explosionRadius = (float)explosionInfo.ExplosionSphere.Radius;
                Vector3D explosionPosition = explosionInfo.ExplosionSphere.Center;

                float explosionDepth = (float)_renderComponent.ClosestWater.GetDepthGlobal(ref explosionPosition, ref WaveModifier.Default);

                if (explosionDepth - explosionRadius <= 0)
                {
                    explosionInfo.Direction = -_renderComponent.CameraGravityDirection;
                    explosionInfo.CreateParticleEffect = false;

                    if (explosionDepth <= 0 && _renderComponent.CameraUnderwater)
                    {
                        if (explosionInfo.ExplosionType == MyExplosionTypeEnum.GRID_DEFORMATION ||
                            explosionInfo.ExplosionType == MyExplosionTypeEnum.GRID_DESTRUCTION ||
                            explosionInfo.ExplosionType == MyExplosionTypeEnum.MISSILE_EXPLOSION ||
                            explosionInfo.ExplosionType == MyExplosionTypeEnum.CUSTOM)
                        {
                            MatrixD matrix = MatrixD.CreateWorld(explosionPosition, _renderComponent.GravityAxisA, _renderComponent.CameraGravityDirection);
                            MyParticleEffect effect;
                            if (MyParticlesManager.TryCreateParticleEffect("UnderwaterBreak", ref matrix, ref explosionPosition, 0, out effect))
                            {
                                effect.Autodelete = true;
                            }
                        }

                        if (explosionInfo.ExplosionType == MyExplosionTypeEnum.CUSTOM)
                        {
                            if (explosionInfo.CustomSound != null)
                            {
                                string SoundName = explosionInfo.CustomSound.ToString();
                                if (SoundName == "RealPoofExplosionCat1" || SoundName == "ArcPoofExplosionCat1")
                                    explosionInfo.CustomSound = WaterData.UnderwaterPoofSound;
                            }
                        }
                        else
                        {
                            explosionInfo.CustomSound = WaterData.UnderwaterExplosionSound;
                            explosionInfo.ExplosionType = MyExplosionTypeEnum.CUSTOM;
                        }
                    }
                    else
                    {
                        Vector3D surfacePosition = _renderComponent.ClosestWater.GetClosestSurfacePointGlobal(ref explosionPosition, ref WaveModifier.Default);
                        explosionInfo.ExplosionType = MyExplosionTypeEnum.CUSTOM;
                        MatrixD matrix = MatrixD.CreateWorld(surfacePosition, _renderComponent.GravityAxisA, _renderComponent.CameraGravityDirection);
                        MyParticleEffect effect;
                        if (MyParticlesManager.TryCreateParticleEffect("WaterBlast", ref matrix, ref surfacePosition, 0, out effect))
                        {
                            effect.UserScale = explosionRadius / 23f;
                            effect.UserColorIntensityMultiplier = _renderComponent.ClosestWater.PlanetConfig.ColorIntensity;
                        }

                        explosionInfo.CustomSound = WaterData.SurfaceExplosionSound;
                    }
                }
            }
        }

        public override void LoadData()
        {
            _renderComponent = Session.Instance.Get<WaterRenderSessionComponent>();

            MyExplosions.OnExplosion += MyExplosions_OnExplosion;
            _renderComponent.OnWaterChanged += OnWaterChanged;
        }

        public override void UnloadData()
        {
            MyExplosions.OnExplosion -= MyExplosions_OnExplosion;
            _renderComponent.OnWaterChanged -= OnWaterChanged;
        }
    }
}
