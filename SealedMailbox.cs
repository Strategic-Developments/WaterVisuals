using System;
using System.Collections.Generic;
using VRageMath;

namespace WaterVisuals
{
    internal struct SealedGridSnapshot
    {
        internal long GridId;
        internal MatrixD WorldToLocal;
        internal Vector3I Min, Size;
        internal float GridSize;
        internal ulong[] Bits;

        internal int Cells { get { return Size.X * Size.Y * Size.Z; } }
        internal int Words { get { return (Cells + 63) >> 6; } }
    }

    internal sealed class SealedMailbox
    {
        internal const int MaxGrids = 16;
        internal const long MaxWords = 2000000;
        private readonly object gate = new object();
        private List<SealedGridSnapshot> pending = new List<SealedGridSnapshot>(MaxGrids);
        private List<SealedGridSnapshot> published = new List<SealedGridSnapshot>(MaxGrids);
        private long pendingWords;
        private long stamp;
        internal int Rejected;

        internal bool Add(long gridId, MatrixD worldToLocal, Vector3I min, Vector3I size, float gridSize, ulong[] bits)
        {
            if (bits == null || size.X <= 0 || size.Y <= 0 || size.Z <= 0 || !(gridSize > 0) || float.IsInfinity(gridSize)
                || !worldToLocal.IsValid() || Math.Abs(worldToLocal.Determinant()) < 1e-12)
            { Rejected++; return false; }
            long cells = (long)size.X * size.Y * size.Z;
            long words = (cells + 63) >> 6;
            if (cells > int.MaxValue || words > bits.Length) { Rejected++; return false; }
            lock (gate)
            {
                if (pending.Count >= MaxGrids || pendingWords + words > MaxWords) { Rejected++; return false; }
                pending.Add(new SealedGridSnapshot { GridId = gridId, WorldToLocal = worldToLocal, Min = min, Size = size,
                    GridSize = gridSize, Bits = bits });
                pendingWords += words;
                return true;
            }
        }

        internal void Commit()
        {
            lock (gate)
            {
                var swap = published;
                published = pending;
                pending = swap;
                pending.Clear();
                pendingWords = 0;
                stamp = SurfaceMailbox.Now;
            }
        }

        internal void Read(List<SealedGridSnapshot> result)
        {
            lock (gate)
            {
                result.Clear();
                if (SurfaceMailbox.Fresh(stamp, SurfaceMailbox.Now)) result.AddRange(published);
            }
        }

        internal void Clear()
        {
            lock (gate) { pending.Clear(); published.Clear(); pendingWords = 0; stamp = 0; }
        }
    }
}
