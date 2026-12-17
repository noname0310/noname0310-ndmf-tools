using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.BlendShapeOptimization;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Materials
{
    internal static partial class SharedShaderConstants
    {
        // A proposed draw is the final consumer of its private row shader.
        // Reuse the renderer writer proof, but intersect only those materials
        // which will actually reach that draw. No asset or global replacement.
        internal sealed class DrawInputs
        {
            private readonly Func<Renderer, bool> allowed;
            private readonly InputCollection inputs;
            private readonly ConstantDemand demand = new() { All = true };
            private readonly Dictionary<(Renderer, Material), Dictionary<string, float>> values = new();

            internal DrawInputs(AvatarAnimationIndex index, Func<Renderer, bool> allowed)
            {
                inputs = new InputCollection(index, null);
                this.allowed = allowed;
            }

            internal Dictionary<string, float> Common(MaterialOutputInputs request, Renderer renderer,
                MaterialDrawContract contract)
            {
                var writers = request.Inputs(renderer);
                if (writers.Unknown || !allowed(renderer) || contract.Rows.Count < 2) return null;
                var metadata = request.Shaders.GetPrograms(contract.First.shader);
                if (!metadata.ShaderLabStatesComplete || metadata.Uncertain != null) return null;

                Dictionary<string, float> result = null;
                foreach (var row in contract.Rows)
                {
                    if (!values.TryGetValue((renderer, row), out var current))
                        values.Add((renderer, row), current = inputs.Read(renderer, row, demand, out _));
                    if (result == null)
                    {
                        result = new Dictionary<string, float>(current, StringComparer.Ordinal);
                        foreach (var entry in contract.Fields) result.Remove(entry.Name);
                        foreach (var property in writers.Properties) result.Remove(property);
                        foreach (var property in metadata.ShaderLabStateIdentifiers) result.Remove(property);
                    }
                    else
                    {
                        foreach (var name in result.Keys.ToArray())
                            if (!current.TryGetValue(name, out float value) ||
                                BitConverter.SingleToInt32Bits(result[name]) != BitConverter.SingleToInt32Bits(value))
                                result.Remove(name);
                    }
                    if (result.Count == 0) return null;
                }
                return result;
            }
        }
    }

    internal static partial class SharedShaderConstantSource
    {
        internal static Shader DrawInput(Shader original, MaterialProgramSource source,
            IReadOnlyDictionary<string, float> constants, MaterialOutputInputs inputs)
        {
            if (constants == null || constants.Count == 0 || !SupportedTarget(inputs.Target) ||
                VrcFallbackPropertyContract.ExactName(original)) return null;

            // UsePass and shared includes have already been resolved. Derive
            // a fresh content identity from the linked code, never from the
            // name assigned to a previous avatar-wide specialization.
            string label = ShaderBuildSource.OriginalLabel(original);
            if (string.IsNullOrEmpty(label) || label.IndexOfAny(new[] { '"', '\\', '\r', '\n' }) >= 0) return null;
            string text = source.Text;
            string inspected = string.Join("\n", source.Programs.Select(p => p.Body).Distinct(StringComparer.Ordinal));
            FoldDeclarations(inputs.Shaders, constants, inspected,
                source.Programs.Select(p => (p.Offset, p.Length, p.Prefix, p.Body, p.Suffix)),
                ref text, out var count, out var remaining);
            if (count == 0) return null;
            var name = source.Layout.Name;
            text = text.Remove(name.Offset, name.Length).Insert(name.Offset, "\"" + label + "\"");
            string key = ContentHash.Text(text + "\n" + inputs.Target + "\n" + Application.unityVersion);
            text = text.Remove(name.Offset, label.Length + 2).Insert(name.Offset,
                "\"Hidden/ALTO/DrawInput/" + key.Substring(0, 24) + "/" + label + "\"");

            Shader candidate = null;
            try
            {
                candidate = Import(original, text, null);
                if (candidate == null || ShaderUtil.ShaderHasError(candidate) || KeywordContract(original) != KeywordContract(candidate))
                    return null;
                ShaderBuildSource.Register(candidate, text, source.Path, remaining, constantSource: original);
                var complete = candidate;
                candidate = null;
                return complete;
            }
            finally { if (candidate != null) UnityEngine.Object.DestroyImmediate(candidate); }
        }
    }
}
