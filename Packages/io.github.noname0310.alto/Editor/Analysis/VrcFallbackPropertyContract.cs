using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Analysis
{
    // Public SDK/client fallback contract, not an artist/shader compatibility list.
    // https://creators.vrchat.com/avatars/shader-fallback-system/ (checked 2026-10-26).
    // AAO 1.9.20 RemoveUnusedMaterialProperties also preserves fallback properties;
    // this implementation queries the actual fallback shader declarations instead.
    internal sealed class VrcFallbackPropertyContract
    {
        // VRChat checks these exact names before its case-sensitive name-token
        // fallback. A unique generated name cannot retain that exact-name
        // contract, even when editable source happens to use a built-in name.
        // https://creators.vrchat.com/avatars/shader-fallback-system/ (2026-11-25)
        private static readonly HashSet<string> ExactSafetyFallbackNames = new(StringComparer.Ordinal)
        {
            "Standard", "Standard (Specular setup)", "Effects/Rim", "Effects/GlowAdditiveSimple",
            "Legacy Shaders/Bumped Diffuse", "Legacy Shaders/Bumped Specular", "Legacy Shaders/Decal",
            "Legacy Shaders/Diffuse", "Legacy Shaders/Diffuse Detail", "Legacy Shaders/Diffuse Fast",
            "Legacy Shaders/Lightmapped/Diffuse", "Legacy Shaders/Lightmapped/Specular", "Legacy Shaders/Lightmapped/VertexLit",
            "Legacy Shaders/Parallax Diffuse", "Legacy Shaders/Parallax Specular",
            "Legacy Shaders/Reflective/Bumped Diffuse", "Legacy Shaders/Reflective/Bumped Specular",
            "Legacy Shaders/Reflective/Bumped Unlit", "Legacy Shaders/Reflective/Bumped VertexLit",
            "Legacy Shaders/Reflective/Diffuse", "Legacy Shaders/Reflective/Parallax Diffuse",
            "Legacy Shaders/Reflective/Parallax Specular", "Legacy Shaders/Reflective/Specular", "Legacy Shaders/Reflective/VertexLit",
            "Legacy Shaders/Self-Illum/Bumped Diffuse", "Legacy Shaders/Self-Illum/Bumped Specular",
            "Legacy Shaders/Self-Illum/Diffuse", "Legacy Shaders/Self-Illum/Parallax Diffuse",
            "Legacy Shaders/Self-Illum/Parallax Specular", "Legacy Shaders/Self-Illum/Specular", "Legacy Shaders/Self-Illum/VertexLit",
            "Legacy Shaders/Specular", "Legacy Shaders/Transparent/Bumped Diffuse", "Legacy Shaders/Transparent/Bumped Specular",
            "Legacy Shaders/Transparent/Cutout/Bumped Diffuse", "Legacy Shaders/Transparent/Cutout/Bumped Specular",
            "Legacy Shaders/Transparent/Cutout/Diffuse", "Legacy Shaders/Transparent/Cutout/Soft Edge Unlit",
            "Legacy Shaders/Transparent/Cutout/Specular", "Legacy Shaders/Transparent/Cutout/VertexLit",
            "Legacy Shaders/Transparent/Diffuse", "Legacy Shaders/Transparent/Parallax Diffuse",
            "Legacy Shaders/Transparent/Parallax Specular", "Legacy Shaders/Transparent/Specular", "Legacy Shaders/Transparent/VertexLit",
            "Legacy Shaders/VertexLit", "MatCap/Vertex/Textured Lit", "Mobile/Bumped Diffuse", "Mobile/Bumped Specular",
            "Mobile/Bumped Specular (1 Directional Light)", "Mobile/Diffuse", "Mobile/Unlit (Supports Lightmap)",
            "Mobile/Particles/Additive", "Mobile/Particles/Alpha Blended", "Mobile/Particles/Multiply", "Mobile/Particles/VertexLit Blended",
            "Particles/~Additive-Multiply", "Particles/Additive", "Particles/Additive (Soft)", "Particles/Alpha Blended",
            "Particles/Alpha Blended Premultiply", "Particles/Anim Alpha Blended", "Particles/Multiply", "Particles/Multiply (Double)",
            "Particles/VertexLit Blended", "Sprites/Default", "Sprites/Diffuse", "Toon/Lit", "Toon/Lit (Double)",
            "Toon/Lit Cutout", "Toon/Lit Cutout (Double)", "Toon/Lit Outline", "UI/Default", "Unlit/FailShader", "VRChat/UI/Default"
        };

        private static readonly string[] LegacyFeatures =
        {
            "Unlit", "VertexLit", "Toon", "Outline", "Transparent", "Fade", "Cutout", "Particle", "Sprite", "MatCap"
        };

        internal static bool ExactName(Shader shader) => shader == null || ExactSafetyFallbackNames.Contains(shader.name);

        internal static string KeywordLayout(Shader shader) => string.Join(";", shader.keywordSpace.keywords
            .OrderBy(k => k.name, StringComparer.Ordinal).Select(k => k.name + ":" + k.type + ":" + k.isOverridable + ":" + k.isDynamic));

        // The legacy path does case-sensitive substring checks. New Toon
        // Standard fallbacks also copy matching keyword states, including
        // dynamic branches. A replacement must preserve both interfaces.
        // https://creators.vrchat.com/avatars/shader-fallback-system/
        internal static bool SameNameContract(Shader original, Shader changed)
        {
            if (original == changed) return true;
            if (original == null || changed == null || ExactName(original) || ExactName(changed)) return false;
            foreach (string word in LegacyFeatures)
                if (original.name.Contains(word) != changed.name.Contains(word)) return false;
            return true;
        }

        internal static string Tag(Material m) => m.GetTag("VRCFallback", false, "");

        internal static bool SameSelection(Material a, Material b)
        {
            if (a == null || b == null || a.shader == null || b.shader == null || Tag(a) != Tag(b) ||
                !SameNameContract(a.shader, b.shader)) return false;
            if (a.shader != b.shader && KeywordLayout(a.shader) != KeywordLayout(b.shader)) return false;
            if (!a.shaderKeywords.OrderBy(k => k, StringComparer.Ordinal)
                    .SequenceEqual(b.shaderKeywords.OrderBy(k => k, StringComparer.Ordinal))) return false;
            return a.HasProperty("_Ramp") == b.HasProperty("_Ramp") &&
                a.HasProperty("_ALPHATEST_ON") == b.HasProperty("_ALPHATEST_ON") &&
                a.HasProperty("_ALPHABLEND_ON") == b.HasProperty("_ALPHABLEND_ON");
        }

        internal static bool MayUseVertexAlpha(Material material)
        {
            string tag = Tag(material);
            if (tag == "Hidden") return false;
            string mode = tag.Length == 0 ? material.shader.name : tag;
            return mode.Contains("Particle") || mode.Contains("Sprite") || mode.Contains("VertexLit");
        }

        private readonly Dictionary<string, HashSet<string>> declarations = new(StringComparer.Ordinal);

        private HashSet<string> Properties(string shaderName)
        {
            if (declarations.TryGetValue(shaderName, out var cached)) return cached;
            var shader = Shader.Find(shaderName);
            if (shader == null) return declarations[shaderName] = null;
            var result = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < shader.GetPropertyCount(); i++) result.Add(shader.GetPropertyName(i));
            return declarations[shaderName] = result;
        }

        // Material.color and mainTexture resolve the first property carrying
        // each attribute. Later decorations do not add more primary inputs.
        // Standard fallback names are checked independently by MayUse.
        // https://github.com/Unity-Technologies/UnityCsReference/blob/2022.3/Runtime/Export/Shaders/Material.bindings.cs
        internal static bool PrimaryAttribute(Shader shader, int index)
        {
            var flags = shader.GetPropertyFlags(index) &
                (ShaderPropertyFlags.MainTexture | ShaderPropertyFlags.MainColor);
            if (flags == 0) return false;
            for (int i = 0; i < index; ++i)
            {
                flags &= ~shader.GetPropertyFlags(i);
                if (flags == 0) return false;
            }
            return true;
        }

        // A failed shader lookup never authorizes approximating an unknown
        // property. The public albedo, alpha and selection contract stays common.
        internal bool Secondary(string property)
        {
            if (string.IsNullOrEmpty(property) || property == "_Color" || property == "_Cutoff" ||
                property == "_MainTex" || property.StartsWith("_MainTex_", StringComparison.Ordinal) ||
                property.StartsWith("_ALPHA", StringComparison.Ordinal)) return false;
            return Properties("Standard")?.Contains(property) == true ||
                   Properties("Standard (Specular setup)")?.Contains(property) == true;
        }

        internal bool MayUse(Material material, string property)
        {
            if (material == null || string.IsNullOrEmpty(property)) return true;
            if (property == "_Ramp" || property == "_MatCap" || property == "_ALPHABLEND_ON" ||
                property == "_ALPHATEST_ON") return true;
            bool Has(string shaderName)
            {
                var names = Properties(shaderName);
                if (names == null || names.Contains(property)) return true;
                foreach (var suffix in new[] { "_ST", "_TexelSize" })
                    if (property.EndsWith(suffix, StringComparison.Ordinal) && names.Contains(property.Substring(0, property.Length - suffix.Length))) return true;
                return false;
            }
            // Standard parameters can be copied even when the source shader lacks them.
            if (Has("Standard") || Has("Standard (Specular setup)")) return true;
            string tag = material.GetTag("VRCFallback", false, "");
            if (tag == "toonstandard") return Has("VRChat/Mobile/Toon Standard");
            if (tag == "toonstandardoutline") return Has("VRChat/Mobile/Toon Standard (Outline)");
            return false;
        }
    }
}
