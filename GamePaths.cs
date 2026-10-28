using System;
using System.IO;

namespace WaterVisuals
{
    internal static class GamePaths
    {
        internal static string FindShaders(string contentRoot, string shaderBase, string gameAssembly)
        {
            foreach (string root in new[] { shaderBase, contentRoot })
            {
                if (string.IsNullOrEmpty(root)) continue;
                string candidate = Path.Combine(root, "Shaders");
                if (File.Exists(Path.Combine(candidate, "Frame.hlsli"))) return candidate;
            }
            string adjacent = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(gameAssembly), "..", "Content", "Shaders"));
            if (File.Exists(Path.Combine(adjacent, "Frame.hlsli"))) return adjacent;
            throw new DirectoryNotFoundException("Cannot find Space Engineers shader headers. Content root: "
                + contentRoot + "; shader base: " + shaderBase + "; assembly fallback: " + adjacent);
        }
    }
}
