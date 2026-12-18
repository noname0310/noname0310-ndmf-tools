using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Analysis
{
    // The avatar's ordinary renderer schedule, not explicit DrawRenderer calls.
    // Unknown/custom pipelines retain every pass. Shader/property discovery keeps
    // every source; this selection is only used by mesh-input analysis.
    internal static class ShaderPassSchedule
    {
        private static readonly HashSet<string> BuiltinModes = new(new[] {
            "", "Always", "ForwardBase", "ForwardAdd", "Deferred", "ShadowCaster", "MotionVectors",
            "Vertex", "VertexLM", "VertexLMRGBM", "PrepassBase", "PrepassFinal", "Meta" }, StringComparer.OrdinalIgnoreCase);

        internal static bool MayExecute(string lightMode, bool builtinPipeline) =>
            !builtinPipeline || lightMode == null || BuiltinModes.Contains(lightMode);

        internal static bool MayExecute(ShaderData.Pass pass)
        {
            if (GraphicsSettings.currentRenderPipeline != null) return true;
            try { return MayExecute(pass.FindTagValue(new ShaderTagId("LightMode")).name, true); }
            catch (Exception) { return true; }
        }

        // An override disables a LightMode, not an arbitrarily named Pass.
        // Keep unnamed passes and custom pipelines conservative. Take one
        // snapshot for both the proof and the cache key. A pass index alone
        // is not stable across independently resolved UsePass libraries.
        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Material.SetShaderPassEnabled.html
        internal static HashSet<ShaderData.Pass> DisabledPasses(ShaderPropertyUsage.Programs programs,
            Material material, out string signature)
        {
            signature = "";
            if (programs.Uncertain != null || GraphicsSettings.currentRenderPipeline != null) return null;
            try
            {
                var tag = new ShaderTagId("LightMode");
                HashSet<ShaderData.Pass> disabled = null;
                SortedSet<string> modes = null;
                foreach (var item in programs.Passes)
                {
                    string mode = item.Pass.FindTagValue(tag).name;
                    if (string.IsNullOrEmpty(mode) || material.GetShaderPassEnabled(mode)) continue;
                    (disabled ??= new()).Add(item.Pass);
                    (modes ??= new(StringComparer.Ordinal)).Add(mode);
                }
                if (modes == null) return null;
                var key = new StringBuilder("|disabled modes:");
                foreach (var mode in modes) key.Append(mode.Length).Append(':').Append(mode);
                signature = key.ToString();
                return disabled;
            }
            catch (Exception) { return null; }
        }
    }
}
