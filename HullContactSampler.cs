using System;
using System.Collections.Generic;
using Jakaria.Utils;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game.Entity;
using VRageMath;

namespace WaterVisuals
{
    // Main-thread, bounded sampling of the actual occupied grid cells at the moving waterline. No bounding-box
    // rectangle is emitted as a hull. Exterior rays stop at the first occupied cell, including rotated/pitched grids.
    internal sealed class HullContactSampler
    {
        private readonly List<MyEntity> found = new List<MyEntity>();
        private readonly List<MyCubeGrid> grids = new List<MyCubeGrid>();
        private readonly List<SurfaceSnapshot> surfaces = new List<SurfaceSnapshot>();
        private readonly List<long> contacts = new List<long>();
        private readonly Dictionary<long, SurfaceSnapshot> previous = new Dictionary<long, SurfaceSnapshot>();
        private readonly HullEffects effects;
        private readonly Config config;
        private int sequence;
        private readonly Vector3D[] contour = new Vector3D[40];
        private readonly Vector3[] outwardRays = new Vector3[40];
        private readonly bool[] hasContact = new bool[40];
        internal int ContactCount, CellQueries;
        internal HullContactSampler(HullEffects effects, Config config) { this.effects = effects; this.config = config; }

        internal void Update(SurfaceMailbox mailbox)
        {
            contacts.Clear(); ContactCount = CellQueries = 0;
            if (!config.HullEffects || !effects.ReadyNow || MyAPIGateway.Session == null || MyAPIGateway.Session.Camera == null)
            { previous.Clear(); effects.BeginContacts(); return; }
            Vector3D camera = MyAPIGateway.Session.Camera.Position;
            mailbox.Read(surfaces);
            found.Clear(); grids.Clear();
            var search = new BoundingSphereD(camera, config.HullEffectRange);
            MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref search, found);
            foreach (var entity in found)
            {
                var grid = entity as MyCubeGrid;
                if (grid == null || grid.IsPreview || grid.Closed || grid.MarkedForClose || grid.Physics == null
                    || grid.BlocksCount == 0 || (grid.Render != null && grid.Render.Transparency != 0)) continue;
                grids.Add(grid);
            }
            grids.Sort((a,b) => Vector3D.DistanceSquared(a.PositionComp.WorldVolume.Center,camera)
                .CompareTo(Vector3D.DistanceSquared(b.PositionComp.WorldVolume.Center,camera)));
            int budget = config.MaxEffectGrids;
            foreach (var grid in grids)
            {
                if (budget <= 0) break;
                foreach (var surface in surfaces)
                {
                    if (!surface.Replacing || !mailbox.Owns(surface.Id)) continue;
                    var sphere = grid.PositionComp.WorldVolume;
                    double depth = Vector3D.Distance(sphere.Center, surface.World.Translation) - surface.Surface.X;
                    if (Math.Abs(depth) > sphere.Radius + Math.Abs(surface.Waves.X) + Math.Abs(surface.Surface.Z) + grid.GridSize) continue;
                    budget--;
                    int hits = Sample(grid, surface, camera);
                    if (hits > 0) { contacts.Add(grid.EntityId); ContactCount += hits; }
                    break;
                }
            }
            sequence++;
            effects.CommitContacts(contacts);
            previous.Clear(); foreach (var surface in surfaces) previous[surface.Id] = surface;
            found.Clear(); grids.Clear();
        }

        internal void Clear() { contacts.Clear(); previous.Clear(); surfaces.Clear(); found.Clear(); grids.Clear(); sequence = 0; }

        private int Sample(MyCubeGrid grid, SurfaceSnapshot water, Vector3D camera)
        {
            Vector3D center = grid.PositionComp.WorldVolume.Center;
            Vector3 up = (Vector3)Vector3D.Normalize(center - water.World.Translation);
            Vector3 a = (Vector3)grid.WorldMatrix.Forward;
            a -= up * Vector3.Dot(a, up);
            if (a.LengthSquared() < .01f) a = Vector3.CalculatePerpendicularVector(up);
            a.Normalize();
            Vector3 b = Vector3.Cross(up, a);
            float radius = (float)grid.PositionComp.WorldVolume.Radius + grid.GridSize;
            // Extremely large grids would exceed the field/search budget. Keep the original effects for these.
            if (radius > 240) return 0;
            int hits = 0;
            const int rays = 40;
            float step = Math.Max(grid.GridSize * .65f, radius / 128);
            MatrixD inverseWater = MatrixD.Invert(water.World);
            float gravity;
            Vector3 grav = MyAPIGateway.Physics.CalculateNaturalGravityAt(center, out gravity);
            gravity = grav.Length();
            Func<Vector3D, bool> occupied = at => grid.CubeExists(grid.WorldToGridInteger(at));
            Array.Clear(hasContact, 0, hasContact.Length);
            for (int ray = 0; ray < rays; ray++)
            {
                float angle = (float)(ray * Math.PI * 2 / rays);
                Vector3 outward = a * (float)Math.Cos(angle) + b * (float)Math.Sin(angle);
                Vector3D at; float distance; int queries;
                if (FindContact(center, outward, radius, step, water, inverseWater, occupied, out at, out distance, out queries))
                {
                    CellQueries += queries;
                    if (Vector3D.DistanceSquared(at, camera) > config.HullEffectRange * config.HullEffectRange) continue;
                    contour[ray] = at; outwardRays[ray] = outward; hasContact[ray] = true;
                }
                else CellQueries += queries;
            }
            // Use the measured waterline contour for normals and emitter spacing. Radial directions from the grid
            // centre over-emphasise bow/stern cells on long hulls and give their wakes the same triangular outline.
            for (int ray = 0; ray < rays; ray++)
            {
                if (!hasContact[ray]) continue;
                Vector3D at = contour[ray];
                Vector3 outward = outwardRays[ray];
                float spacing = .8f * grid.GridSize;
                int before = (ray+rays-1)%rays, after = (ray+1)%rays;
                if (hasContact[before] && hasContact[after])
                {
                    outward = ContourNormal(contour[before], contour[after], up, outward);
                    spacing = (float)(Vector3D.Distance(at,contour[before])+Vector3D.Distance(at,contour[after]))*.5f;
                }
                Vector3 velocity;
                grid.Physics.GetVelocityAtPointLocal(ref at, out velocity);
                SurfaceSnapshot old;
                if (previous.TryGetValue(water.Id, out old))
                {
                    // Relative motion includes wave impacts on an anchored hull.
                    Vector3D oldSurface = Project(at, old, MatrixD.Invert(old.World));
                    velocity -= up * MathHelper.Clamp((float)Vector3D.Dot(at - oldSurface, up) * 10, -20, 20);
                }
                effects.Emit(water.Id, grid.EntityId, at, up, outward, velocity, MathHelper.Clamp(spacing,.6f,7), gravity,
                    unchecked((int)grid.EntityId * 31 + ray * 131 + sequence * 137), radius*2);
                hits++;
            }
            return hits;
        }

        internal static Vector3 ContourNormal(Vector3D before, Vector3D after, Vector3 up, Vector3 fallback)
        {
            Vector3 normal = Vector3.Cross((Vector3)(after-before), up);
            if (normal.LengthSquared() < .0001f) return fallback;
            normal.Normalize();
            return Vector3.Dot(normal, fallback) < 0 ? -normal : normal;
        }

        internal static bool FindContact(Vector3D center, Vector3 outward, float radius, float step, SurfaceSnapshot water,
            MatrixD inverse, Func<Vector3D, bool> occupied, out Vector3D position, out float distance, out int queries)
        {
            queries = 0; position = Vector3D.Zero; distance = 0;
            for (float d = radius; d >= 0; d -= step)
            {
                Vector3D point = Project(center + (Vector3D)outward * d, water, inverse); queries++;
                if (!occupied(point)) continue;
                float inside = d, outside = d + step;
                // Refine the cell boundary so wash touches the hull instead of leaving a grid-sized gap.
                for (int i = 0; i < 5; i++)
                {
                    float mid = (inside + outside) * .5f; queries++;
                    if (occupied(Project(center + (Vector3D)outward * mid, water, inverse))) inside = mid; else outside = mid;
                }
                distance = outside;
                position = Project(center + (Vector3D)outward * (outside + .10f), water, inverse);
                return true;
            }
            return false;
        }

        internal static Vector3D Project(Vector3D point, SurfaceSnapshot water, MatrixD inverse)
        {
            Vector3D normal = Vector3D.Normalize(Vector3D.Transform(point, inverse));
            double height = FastNoiseLite.GetNoise((normal * water.Surface.X + water.Surface.Y) * water.Waves.Y) * water.Waves.X
                + Vector3D.Dot(normal, water.Tide) * water.Surface.Z;
            return Vector3D.Transform(normal * (water.Surface.X + height), water.World);
        }
    }
}
