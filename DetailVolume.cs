using System;
using System.Collections.Generic;
using SharpDX;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;
using V3 = VRageMath.Vector3;
using V4 = VRageMath.Vector4;

namespace WaterVisuals
{
    internal static class DetailVolume
    {
        internal const int Size = 64, Period = 8;
        private static readonly V3[] gradients = MakeGradients();
        private static readonly Lazy<uint[][]> mips = new Lazy<uint[][]>(BuildMips);

        private static uint Hash(uint x)
        {
            unchecked { x ^= x >> 16; x *= 0x7feb352d; x ^= x >> 15; x *= 0x846ca68b; return x ^ (x >> 16); }
        }

        private static V3[] MakeGradients()
        {
            var result = new V3[Period * Period * Period];
            for (uint i = 0; i < result.Length; i++)
            {
                uint h = Hash(i + 1979);
                var g = new V3((h & 1023) / 511.5f - 1, ((h >> 10) & 1023) / 511.5f - 1,
                    ((h >> 20) & 1023) / 511.5f - 1);
                result[i] = V3.Normalize(g);
            }
            return result;
        }

        internal static V4 Evaluate(float x, float y, float z)
        {
            int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y), iz = (int)Math.Floor(z);
            var f = new V3(x - ix, y - iy, z - iz);
            var u = f * f * f * (f * (f * 6 - new V3(15)) + new V3(10));
            var du = 30 * f * f * (f - V3.One) * (f - V3.One);
            V4 sum = V4.Zero;
            for (int cz = 0; cz < 2; cz++) for (int cy = 0; cy < 2; cy++) for (int cx = 0; cx < 2; cx++)
            {
                var g = gradients[((ix + cx) & 7) + (((iy + cy) & 7) + ((iz + cz) & 7) * Period) * Period];
                float value = V3.Dot(g, f - new V3(cx, cy, cz));
                var w = new V3(cx == 0 ? 1 - u.X : u.X, cy == 0 ? 1 - u.Y : u.Y, cz == 0 ? 1 - u.Z : u.Z);
                var dw = du * new V3(cx * 2 - 1, cy * 2 - 1, cz * 2 - 1);
                float weight = w.X * w.Y * w.Z;
                var slope = g * weight + value * dw * new V3(w.Y * w.Z, w.X * w.Z, w.X * w.Y);
                sum += new V4(slope, value * weight);
            }
            return sum;
        }

        private static uint Pack(float value)
        { return unchecked((byte)(sbyte)Math.Round(Math.Max(-1,Math.Min(1,value))*127)); }

        private static uint[][] BuildMips()
        {
            var levels = new List<uint[]>();
            int dimension = Size;
            var current = new V4[dimension * dimension * dimension];
            for (int z = 0; z < dimension; z++) for (int y = 0; y < dimension; y++) for (int x = 0; x < dimension; x++)
                current[x + (y + z * dimension) * dimension] = Evaluate((x + .5f) * Period / Size,
                    (y + .5f) * Period / Size, (z + .5f) * Period / Size);
            while (true)
            {
                var packed = new uint[current.Length];
                for (int i = 0; i < current.Length; i++)
                {
                    packed[i] = Pack(current[i].X*.5f) | (Pack(current[i].Y*.5f)<<8)
                        | (Pack(current[i].Z*.5f)<<16) | (Pack(current[i].W)<<24);
                }
                levels.Add(packed);
                if (dimension == 1) return levels.ToArray();
                int nextSize = dimension / 2;
                var next = new V4[nextSize * nextSize * nextSize];
                for (int z = 0; z < nextSize; z++) for (int y = 0; y < nextSize; y++) for (int x = 0; x < nextSize; x++)
                {
                    V4 sum = V4.Zero;
                    for (int dz = 0; dz < 2; dz++) for (int dy = 0; dy < 2; dy++) for (int dx = 0; dx < 2; dx++)
                        sum += current[x * 2 + dx + (y * 2 + dy + (z * 2 + dz) * dimension) * dimension];
                    next[x + (y + z * nextSize) * nextSize] = sum * .125f;
                }
                current = next; dimension = nextSize;
            }
        }

        internal static Texture3D Create(Device device)
        {
            var data = mips.Value;
            var streams = new DataStream[data.Length];
            var boxes = new DataBox[data.Length];
            try
            {
                for (int level = 0; level < data.Length; level++)
                {
                    int dimension = Size >> level;
                    streams[level] = new DataStream(data[level].Length * 4, true, true);
                    streams[level].WriteRange(data[level]);
                    boxes[level] = new DataBox(streams[level].DataPointer, dimension * 4, dimension * dimension * 4);
                }
                return new Texture3D(device, new Texture3DDescription {
                    Width = Size, Height = Size, Depth = Size, MipLevels = data.Length,
                    Format = Format.R8G8B8A8_SNorm, Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource
                }, boxes);
            }
            finally { foreach (var stream in streams) if (stream != null) stream.Dispose(); }
        }
    }
}
