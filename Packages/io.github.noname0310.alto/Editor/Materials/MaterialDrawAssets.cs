using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    // Publish shared shaders only after a successful draw commits.
    internal sealed class MaterialDrawAssets : IDisposable
    {
        private readonly Dictionary<(Shader, string, string, bool), Shader> shaders = new();
        private readonly HashSet<Object> owned = new();

        // Fallback layouts may change sampler routing or table storage while
        // keeping exactly the same input. Remember only the last successful
        // import in this synchronous planning pass. Every output layout still
        // receives its own generated-source and variant checks.
        private (Shader Original, MaterialProgramSource Source, Dictionary<string, float> Values,
            Shader Imported, MaterialProgramSource Program) previous;

        internal static bool SameInputs(IReadOnlyDictionary<string, float> previous,
            IReadOnlyDictionary<string, float> current)
        {
            if (previous == null || current == null || previous.Count != current.Count) return false;
            foreach (var entry in current)
                if (!previous.TryGetValue(entry.Key, out var value) ||
                    BitConverter.SingleToInt32Bits(entry.Value) != BitConverter.SingleToInt32Bits(value)) return false;
            return true;
        }

        // The compiler needs a real input shader for its pass and variant
        // inventory. This intermediate is never serialized with the avatar.
        internal Shader Input(Shader original, MaterialProgramSource source, MaterialOutputInputs inputs,
            Renderer renderer, MaterialDrawContract contract, out MaterialProgramSource program)
        {
            program = null;
            var values = inputs.DrawConstants?.Common(inputs, renderer, contract);
            if (values == null) return null;
            if (previous.Original == original && previous.Source == source && previous.Imported != null &&
                SameInputs(previous.Values, values))
            {
                program = previous.Program;
                return previous.Imported;
            }
            var shader = SharedShaderConstantSource.DrawInput(original, source, values, inputs);
            if (shader == null) return null;
            owned.Add(shader);
            program = new MaterialProgramSource(shader, source.Linked);
            if (program.Issue == null) previous = (original, source, values, shader, program);
            return shader;
        }

        internal Shader Compile(Shader original, string source, MaterialOutputInputs inputs, MaterialRowShader.LinkedProof proof, bool instanced,
            Func<ISet<string>, bool> preferDefaults = null)
        {
            var key = (original, source, proof?.ValidationContext, instanced);
            if (shaders.TryGetValue(key, out var result)) return result;
            result = SharedShaderConstantSource.ImportRows(original, source, inputs.Shaders, inputs.Target, proof,
                inputs.ValidationScope.ForMaterial(instanced), preferDefaults);
            if (result == null) return null; // Plan a different layout. Do not cache a partial proof.
            owned.Add(result);
            return shaders[key] = result;
        }

        internal void Save(Object asset, Action<Object> save)
        {
            if (owned.Remove(asset)) save(asset);
        }

        public void Dispose()
        {
            foreach (var asset in owned) if (asset != null) Object.DestroyImmediate(asset);
            owned.Clear();
        }
    }
}
