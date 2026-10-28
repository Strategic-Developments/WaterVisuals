using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using VRageMath;

namespace WaterVisuals
{
    internal struct HullParticle
    {
        internal long Water, Grid;
        internal Vector3D Position;
        internal Vector3 Up, Along, Drift;
        internal float Born, Life, Length, Width, Energy, Seed, Gravity;
        internal int Kind; // 0: turbulent foam, 1: outward wave, 2: impact ring, 3: spray
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HullParticleGpu
    {
        internal Vector4 PositionAge, AlongLength, UpWidth, DriftLife, Properties;
    }

    // Simulation-thread producer / render-thread consumer. Bounded history is in world space: trails do not follow
    // the ship or the camera. Simulation time freezes on pause and is discarded on world unload.
    internal sealed class HullEffects
    {
        internal const int Capacity = 16384;
        private readonly object gate = new object();
        private readonly HullParticle[] particles = new HullParticle[Capacity];
        private readonly Dictionary<long, long> owned = new Dictionary<long, long>();
        private int cursor;
        private float time;
        private long heartbeat;
        internal float Time { get { lock (gate) return time; } }
        internal void Advance(float dt) { lock (gate) time += Math.Max(0, Math.Min(dt, .1f)); }
        internal void Ready() { lock (gate) heartbeat = SurfaceMailbox.Now; }
        internal bool ReadyNow { get { lock (gate) return SurfaceMailbox.Fresh(heartbeat, SurfaceMailbox.Now); } }
        internal void Own(long grid) { lock (gate) owned[grid] = SurfaceMailbox.Now; }
        internal bool Owns(long grid)
        {
            lock (gate)
            {
                long stamp;
                return SurfaceMailbox.Fresh(heartbeat, SurfaceMailbox.Now) && owned.TryGetValue(grid, out stamp)
                    && SurfaceMailbox.Fresh(stamp, SurfaceMailbox.Now);
            }
        }
        internal void Withdraw() { lock (gate) { owned.Clear(); heartbeat = 0; } }
        internal void BeginContacts() { lock (gate) owned.Clear(); }
        internal void CommitContacts(List<long> grids)
        {
            lock (gate)
            {
                owned.Clear(); long now = SurfaceMailbox.Now;
                foreach (long grid in grids) owned[grid] = now;
            }
        }
        internal void Clear() { lock (gate) { Array.Clear(particles, 0, particles.Length); cursor = 0; time = 0; owned.Clear(); heartbeat = 0; } }
        internal bool Add(HullParticle p)
        {
            if (!p.Position.IsValid() || !p.Up.IsValid() || !p.Along.IsValid() || !p.Drift.IsValid()
                || !Finite(p.Length) || !Finite(p.Width) || !Finite(p.Life) || !Finite(p.Energy)
                || !Finite(p.Seed) || !Finite(p.Gravity) || p.Length <= 0 || p.Width <= 0 || p.Life <= 0) return false;
            p.Length = Math.Min(40, p.Length); p.Width = Math.Min(20, p.Width); p.Life = Math.Min(20, p.Life);
            p.Energy = MathHelper.Clamp(p.Energy, 0, 2);
            lock (gate) { p.Born = time; particles[cursor] = p; cursor = (cursor + 1) % Capacity; }
            return true;
        }
        private static bool Finite(float v) { return !float.IsNaN(v) && !float.IsInfinity(v); }
        internal int Read(long water, Vector3D origin, float range, bool spray, HullParticleGpu[] output)
        {
            lock (gate)
            {
                int count = 0;
                foreach (var p in particles)
                {
                    float age = time - p.Born;
                    if (p.Life <= 0 || age < 0 || age >= p.Life || p.Water != water || (p.Kind == 3) != spray) continue;
                    Vector3D relative = p.Position - origin;
                    if (relative.LengthSquared() > (range + 80) * (range + 80)) continue;
                    output[count++] = new HullParticleGpu {
                        PositionAge = new Vector4((Vector3)relative, age), AlongLength = new Vector4(p.Along, p.Length),
                        UpWidth = new Vector4(p.Up, p.Width), DriftLife = new Vector4(p.Drift, p.Life),
                        Properties = new Vector4(p.Kind, p.Energy, p.Seed, p.Gravity) };
                    if (count == output.Length) break;
                }
                return count;
            }
        }

        // One exterior hull contact. Overlapping elongated parcels provide a continuous trail; lateral wave parcels
        // travel away from the hull, while foam retains only a small fraction of the hull velocity.
        internal void Emit(long water, long grid, Vector3D position, Vector3 up, Vector3 outward, Vector3 velocity,
            float spacing, float gravity, int seed, float hullLength = 24)
        {
            float vertical = Vector3.Dot(velocity, up);
            Vector3 tangent = velocity - up * vertical;
            float speed = tangent.Length();
            Vector3 along = speed > .15f ? tangent / speed : Vector3.Normalize(Vector3.Cross(outward, up));
            float leading = Math.Max(0, Vector3.Dot(along, outward));
            float trailing = Math.Max(0, -Vector3.Dot(along, outward));
            Vector3 side = Vector3.Cross(up, along);
            if (Vector3.Dot(side, outward) < 0) side = -side;
            float variation = Hash(seed * 17 + 29);
            float energy = MathHelper.Clamp(.035f + speed * .025f + Math.Abs(vertical) * .04f, .03f, 1.3f);
            var p = new HullParticle { Water = water, Grid = grid, Position = position, Up = up, Along = along,
                Length = Math.Max(spacing * .8f, speed * .15f), Width = Math.Max(.5f, spacing * .6f),
                Life = (4 + Math.Min(8, speed * .18f))*(.85f+variation*.3f),
                Energy = energy * (.065f+trailing*.13f+leading*.055f), Seed = (seed & 65535) * .0137f,
                Drift = tangent * .025f + outward * (.18f + speed * .045f) + side*(variation-.5f)*.45f, Gravity = gravity };
            Add(p);
            if (speed > 1.5f && (leading > .12f || trailing > .35f))
            {
                // Speed relative to hull length changes the opening of the wake envelope; small variation and the
                // parcel shader's dispersive phase prevent identical, ruler-straight stripes on both flanks.
                float speedScale = speed / (float)Math.Sqrt(Math.Max(.1f, gravity) * Math.Max(2, hullLength));
                float opening = MathHelper.Lerp(.37f,.20f,MathHelper.Clamp((speedScale-.6f)*.6f,0,1));
                opening *= .92f + variation*.16f;
                p.Kind = 1; p.Along = Vector3.Normalize(along - side * opening);
                p.Length = Math.Max(spacing, speed * .25f); p.Width = (.65f + speed * .018f)*(.8f+variation*.4f);
                p.Life = 3 + Math.Min(5, speed * .12f); p.Energy = energy * (.08f + leading * .3f);
                p.Drift = side * Math.Max(1, speed * opening);
                Add(p);
            }
            if (Math.Abs(vertical) > 1.5f)
            {
                p.Kind = 2; p.Length = p.Width = Math.Max(.6f, spacing * .5f);
                p.Life = 3; p.Drift = Vector3.Zero; p.Energy = Math.Min(1.4f, Math.Abs(vertical) * .12f); Add(p);
            }
            // Bow feathers and impact spray; never make mist at an idle hull.
            float impact = Math.Max(0, speed * leading - 4) + Math.Max(0, Math.Abs(vertical) - 1.5f) * 2;
            if (impact < .1f) return;
            int drops = Math.Min(6, 1 + (int)(impact * .15f));
            for (int i = 0; i < drops; i++)
            {
                float r = Hash(seed + i * 3571), q = Hash(seed * 37 + i * 127);
                p.Kind = 3; p.Position = position + (Vector3D)up * .12;
                p.Length = .08f + r * .22f; p.Width = .035f + r * .11f;
                if (i == drops - 1) { p.Length *= 2; p.Width *= 2.5f; }
                p.Life = .45f + q * .65f + Math.Min(.6f, impact * .018f);
                p.Drift = tangent * (.12f + r * .2f) + outward * (1 + impact * .09f)
                    + up * (1.2f + q * 2 + Math.Min(6, impact * .15f));
                p.Energy = .45f + r * .4f; p.Seed += i * 1.73f; Add(p);
            }
        }
        internal static float Hash(int n) { unchecked { uint x = (uint)n; x ^= x >> 16; x *= 0x7feb352d; x ^= x >> 15; return (x & 65535) / 65535f; } }
    }
}
