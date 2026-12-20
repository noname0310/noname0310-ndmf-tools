using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Analysis
{
    // Unity passes both built-in platform defines and the tier to the compiler.
    // Collapse only after ruling out every way the program can observe the tier.
    // https://github.com/Unity-Technologies/UnityCsReference/blob/2022.3/Editor/Mono/ShaderUtil.cs
    // https://docs.unity3d.com/2022.3/Documentation/Manual/graphics-tiers.html
    internal sealed class ShaderCompilerTiers
    {
        internal static readonly ShaderCompilerTiers Separate = new(ShaderMeshInputs.Tiers);
        internal readonly GraphicsTier[] Distinct;
        private readonly GraphicsTier[] representatives;

        private ShaderCompilerTiers(GraphicsTier[] representatives)
        {
            this.representatives = representatives;
            Distinct = representatives.Distinct().ToArray();
        }

        internal GraphicsTier Representative(GraphicsTier tier)
        {
            int index = Array.IndexOf(ShaderMeshInputs.Tiers, tier);
            return index < 0 ? tier : representatives[index];
        }

        internal static bool ReadsTier(ShaderPropertyUsage.Proof proof, ShaderPropertyUsage.Programs programs) =>
            programs.Uncertain != null || !programs.NativeDependenciesComplete || proof.UnknownTokens ||
            proof.MayExpandName("hardware_tier_variants") || proof.MayExpandName("UNITY_HARDWARE_TIER1") ||
            proof.MayExpandName("UNITY_HARDWARE_TIER2") || proof.MayExpandName("UNITY_HARDWARE_TIER3");

        internal static ShaderCompilerTiers Group(Func<GraphicsTier, BuiltinShaderDefine[]> defines)
        {
            var tiers = ShaderMeshInputs.Tiers;
            var signatures = new BuiltinShaderDefine[tiers.Length][];
            var map = new GraphicsTier[tiers.Length];
            for (int i = 0; i < tiers.Length; i++)
            {
                var flags = defines(tiers[i]);
                if (flags == null) return Separate;
                signatures[i] = flags.OrderBy(f => f).ToArray();
                map[i] = tiers[i];
                for (int j = 0; j < i; j++)
                    if (signatures[i].SequenceEqual(signatures[j])) { map[i] = map[j]; break; }
            }
            return new ShaderCompilerTiers(map);
        }
    }

    internal sealed partial class ShaderPropertyUsage
    {
        private readonly Dictionary<(Shader, BuildTarget), ShaderCompilerTiers> compilerTiers = new();

        internal ShaderCompilerTiers CompilerTiers(Shader shader, BuildTarget target)
        {
            if (shader == null || target != BuildTarget.StandaloneWindows64 && target != BuildTarget.StandaloneWindows)
                return ShaderCompilerTiers.Separate;
            if (compilerTiers.TryGetValue((shader, target), out var cached)) return cached;
            var tiers = ShaderCompilerTiers.Separate;
            try
            {
                if (!ShaderCompilerTiers.ReadsTier(Get(shader), GetPrograms(shader)) &&
                    !shader.keywordSpace.keywords.Any(k => k.name.StartsWith("UNITY_HARDWARE_TIER", StringComparison.Ordinal)))
                    tiers = ShaderCompilerTiers.Group(t => ShaderUtil.GetShaderPlatformKeywordsForBuildTarget(
                        ShaderCompilerPlatform.D3D, target, t));
            }
            catch (Exception)
            {
                // Tier sharing is optional. Incomplete metadata keeps the full sweep.
            }
            return compilerTiers[(shader, target)] = tiers;
        }
    }
}
