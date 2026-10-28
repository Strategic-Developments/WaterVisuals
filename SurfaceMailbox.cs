using System;
using System.Collections.Generic;
using System.Diagnostics;
using VRageMath;

namespace WaterVisuals
{
    internal struct SurfaceSnapshot
    {
        internal long Id, Stamp;
        internal MatrixD World;
        internal Vector4D Surface;
        internal Vector4 Waves, Appearance;
        internal Vector3D Tide;
        internal bool Replacing;
    }

    internal sealed class SurfaceMailbox
    {
        internal const double LeaseSeconds = 0.5;
        private readonly object gate = new object();
        private readonly Dictionary<long, SurfaceSnapshot> surfaces = new Dictionary<long, SurfaceSnapshot>();
        private readonly List<long> expired = new List<long>();
        private readonly int capacity;
        private bool ready;
        private long heartbeat;

        internal SurfaceMailbox(int capacity) { this.capacity = capacity; }
        internal static long Now { get { return Stopwatch.GetTimestamp(); } }
        internal static bool Fresh(long stamp, long now) { return stamp != 0 && now >= stamp && (now - stamp) / (double)Stopwatch.Frequency < LeaseSeconds; }

        internal bool Submit(long id, MatrixD world, Vector4D surface, Vector4 waves, Vector4 appearance, Vector3D tide)
        {
            if (!Finite(surface.X) || surface.X < 100 || !Finite(surface.Y) || !Finite(surface.Z) || !Finite(surface.W)
                || !Finite(waves.X) || !Finite(waves.Y) || !Finite(waves.Z) || !Finite(waves.W)
                || Math.Abs(waves.X) > 1000 || Math.Abs(waves.Y) > 1000 || !world.IsValid()
                || Math.Abs(world.Determinant()) < 1e-10 || !tide.IsValid()
                || !Finite(appearance.X) || !Finite(appearance.Y) || !Finite(appearance.Z) || !Finite(appearance.W))
            {
                lock (gate) surfaces.Remove(id);
                return false;
            }
            lock (gate)
            {
                long now = Now;
                Prune(now);
                if (!surfaces.ContainsKey(id) && surfaces.Count >= capacity) return false;
                bool replace = ready && Fresh(heartbeat, now);
                surfaces[id] = new SurfaceSnapshot { Id = id, Stamp = now, World = world, Surface = surface,
                    Waves = waves, Appearance = appearance, Tide = tide, Replacing = replace };
                return replace;
            }
        }

        internal void Read(List<SurfaceSnapshot> result)
        {
            lock (gate)
            {
                Prune(Now);
                result.Clear();
                foreach (var pair in surfaces) result.Add(pair.Value);
            }
        }

        internal void Ready() { lock (gate) { ready = true; heartbeat = Now; } }
        internal bool Owns(long id)
        {
            lock (gate)
            {
                SurfaceSnapshot s;
                return ready && Fresh(heartbeat, Now) && surfaces.TryGetValue(id, out s) && s.Replacing && Fresh(s.Stamp, Now);
            }
        }
        internal void Suspend() { lock (gate) { ready = false; heartbeat = 0; } }
        internal void Clear() { lock (gate) { surfaces.Clear(); ready = false; heartbeat = 0; } }
        private static bool Finite(double v) { return !double.IsNaN(v) && !double.IsInfinity(v); }
        private void Prune(long now)
        {
            expired.Clear();
            foreach (var pair in surfaces) if (!Fresh(pair.Value.Stamp, now)) expired.Add(pair.Key);
            foreach (long id in expired) surfaces.Remove(id);
        }
    }
}
