using System;
using System.IO;
using System.Collections.Generic;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.D3DCompiler;

namespace WaterVisuals
{
    internal sealed class ShaderIncludes : CallbackBase, Include
    {
        private readonly string local, game;
        private readonly Dictionary<Stream, string> paths = new Dictionary<Stream, string>();
        internal ShaderIncludes(string local, string game) { this.local = local; this.game = game; }
        public Stream Open(IncludeType type, string name, Stream parent)
        {
            string directory;
            if (parent == null || !paths.TryGetValue(parent, out directory)) directory = local;
            string path = Path.Combine(directory, name);
            if (!File.Exists(path)) path = Path.Combine(local, name);
            if (!File.Exists(path)) path = Path.Combine(game, name);
            var stream = File.OpenRead(path);
            paths.Add(stream, Path.GetDirectoryName(path));
            return stream;
        }
        public void Close(Stream stream) { paths.Remove(stream); stream.Dispose(); }
    }

    internal static class ShaderCompiler
    {
        internal static byte[] Compile(string directory, string gameShaders, string file, string entry, string profile, params ShaderMacro[] macros)
        {
            using (var includes = new ShaderIncludes(directory, gameShaders))
            using (var result = ShaderBytecode.Compile(File.ReadAllText(Path.Combine(directory, file)), entry, profile,
                ShaderFlags.OptimizationLevel3 | ShaderFlags.EnableStrictness, EffectFlags.None, macros, includes, file))
            {
                if (result.HasErrors) throw new InvalidOperationException(result.Message);
                return result.Bytecode.Data;
            }
        }
    }
}
