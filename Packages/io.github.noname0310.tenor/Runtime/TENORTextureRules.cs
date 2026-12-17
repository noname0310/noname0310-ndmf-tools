using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    public enum TextureRuleMatch
    {
        PropertyName = 0,
        PropertyWords = 1,
        PropertyEnding = 2,
        TextureWords = 3
    }

    public enum TextureRuleAction
    {
        Preserve = 0,
        Color = 1,
        Normal = 2,
        Mask = 3,
        BlendWeight = 4
    }

    [Serializable]
    public struct TextureInputRule
    {
        [Tooltip("Property Name is exact and case-sensitive. Words match complete words in a property or texture name. Property Ending ignores trailing numbers, Tex, Texture and Map.")]
        public TextureRuleMatch Match;

        [Tooltip("An exact shader property or a phrase such as 'Thread Pattern'. No wildcard or regular expression is used.")]
        public string Pattern;

        [Tooltip("Preserve wins across all references. Use Blend Weight only for continuous mixing. Use Mask for thresholds or mixed uses. Hints cannot override safety checks.")]
        public TextureRuleAction Action;

        [Tooltip("Optional exact float property for a tangent-space normal. Use only when it multiplies XY before reconstructing Z. Requires a shader signature and a Property Name match.")]
        public string NormalScale;

        public TextureInputRule(TextureRuleMatch match, string pattern, TextureRuleAction action)
        {
            Match = match;
            Pattern = pattern;
            Action = action;
            NormalScale = null;
        }
    }

    // Optional evidence for the quality model. Each slot samples UV0,
    // with its own tiling and optionally the tiling of another texture.
    [Serializable]
    public sealed class TextureUV0Group
    {
        [Tooltip("Exact texture property names. Include only surfaces sampled using mesh UV0. Other checks must still permit a resize.")]
        public List<string> Slots = new();

        [Tooltip("Optional texture or XY vector that scales the mesh UVs before the slot's own tiling. Missing or animated properties disable this estimate.")]
        public string SharedTiling;

        [Tooltip("Only use this group when every named numeric property is present and fixed at zero. Use this for UV selectors, projection modes and other overrides.")]
        public List<string> RequireZero = new();
    }

    [CreateAssetMenu(menuName = "TENOR/Texture Rules", fileName = "Texture Rules")]
    public sealed class TENORTextureRules : ScriptableObject
    {
        [Tooltip("Apply only to shaders declaring every property in this list. Names are exact and case-sensitive. Leave the list empty for all shaders. No shader asset is required.")]
        public List<string> RequiredProperties = new();

        [Tooltip("Rules from all matching presets are combined. Preserve wins. Conflicting hints for an uncertain read keep the image unchanged.")]
        public List<TextureInputRule> Rules = new();

        [Tooltip("Optional. Use mesh surface size to estimate which mips are visible. Requires a shader signature and a surface rule. Leave empty for screen-space, procedural or unknown coordinates.")]
        public List<TextureUV0Group> UV0Groups = new();
    }
}
