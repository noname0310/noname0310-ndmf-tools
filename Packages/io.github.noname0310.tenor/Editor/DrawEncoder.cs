using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Materials;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Tenor
{
    // Only the safety shader samples this image. During normal rendering all
    // sampled inputs and texture-coordinate transforms belong to their row.
    // https://creators.vrchat.com/avatars/shader-fallback-system/
    internal sealed class DrawEncoder : MaterialDrawEncoder
    {
        private readonly AvatarMaterialAnalysis view;
        private readonly Renderer renderer;
        private readonly SafetyAppearance mode;
        private readonly Func<Texture2D, bool> keep;
        private readonly TextureQualitySettings quality;
        private readonly bool lossy;
        private readonly ISet<Texture2D> noLossyPacking;
        public override bool AllowSecondaryFallbackChanges { get; }

        internal DrawEncoder(AvatarMaterialAnalysis view, Renderer renderer, SafetyAppearance mode,
            Func<Texture2D, bool> keep, TextureQualitySettings quality, bool lossy, ISet<Texture2D> noLossyPacking = null,
            bool simplifyFallback = true)
        {
            this.view = view;
            this.renderer = renderer;
            this.mode = mode;
            this.keep = keep;
            this.quality = quality;
            this.lossy = lossy;
            this.noLossyPacking = noLossyPacking;
            AllowSecondaryFallbackChanges = simplifyFallback && mode != SafetyAppearance.PreserveOriginal;
        }

        public override MaterialSampleEncoding SelectSampling(MaterialSampler input) =>
            SamplingPlanner.Select(view, renderer, input, keep, quality, lossy, noLossyPacking);

        public override IReadOnlyList<MaterialSampleSubset> SelectSamplingSubsets(MaterialSampler input) =>
            IndependentPacking.ForDraw(view, renderer, input, keep, quality, lossy, noLossyPacking);

        // Only documented fallback properties can be approximated. ShaderLab
        // state, animation writers and the original authored shader remain
        // under the same restrictions as in ALTO.
        // https://creators.vrchat.com/avatars/shader-fallback-system/
        internal static bool DetailMap(string property) =>
            property == "_BumpMap" || property == "_MetallicGlossMap" ||
            property == "_OcclusionMap" || property == "_EmissionMap" ||
            property == "_DetailAlbedoMap" || property == "_DetailNormalMap" ||
            property == "_DetailMask" || property == "_ParallaxMap";

        public override bool CanEncode(Material material, string property)
        {
            if (mode == SafetyAppearance.PreserveOriginal || view.IsProtected(material) ||
                !material.HasProperty(property) || view.MayControlRenderState(material,property) ||
                view.Input(renderer, property) != MaterialInputKind.Static) return false;
            int index = material.shader.FindPropertyIndex(property);
            if (index < 0) return false;
            var type = material.shader.GetPropertyType(index);
            if (type == ShaderPropertyType.Color) return property == "_Color" || property == "_EmissionColor";
            if (type == ShaderPropertyType.Float || type == ShaderPropertyType.Range)
                return property == "_Cutoff" || property == "_BumpScale" || property == "_Metallic" ||
                    property == "_OcclusionStrength" || property == "_Parallax" || property == "_DetailNormalMapScale";
            if (type != ShaderPropertyType.Texture || view.MayChangeTexture(material, property)) return false;
            var image = material.GetTexture(property);
            if (image != null && (image is not Texture2D texture || keep(texture))) return false;
            if (property != "_MainTex") return DetailMap(property);
            return (image != null || material.shader.GetPropertyTextureDefaultName(index) == "white") &&
                material.GetTextureScale(property).Equals(Vector2.one) &&
                material.GetTextureOffset(property).Equals(Vector2.zero);
        }

        public override IEnumerable<string> AdditionalTextures(IReadOnlyList<Material> materials,
            IReadOnlyList<string> inputs)
        {
            bool changeUv = inputs.Contains("_MainTex") || inputs.Contains("_Color") ||
                inputs.Contains("_Cutoff") && materials.Any(SurfaceEncoding.Cutout);
            if (!changeUv) yield break;
            yield return "_MainTex";
            // Even an identical detail map needs its old coordinates. Split
            // its public binding from the native sample before changing UV0.
            foreach (var slot in view.Textures())
                if (materials.Contains(slot.Material) && slot.Texture != null && DetailMap(slot.Property) &&
                    view.MayUseForFallback(slot.Material,slot.Property))
                    yield return slot.Property;
        }

        public override MaterialDrawEncoding Prepare(MaterialDrawRequest request)
        {
            bool map = request.EncodedInputs.Contains("_MainTex");
            if (request.EncodedInputs.Contains("_EmissionMap") && !request.EncodedInputs.Contains("_EmissionColor"))
                return null;
            if (map)
                foreach (var slot in view.Textures())
                    if (request.Materials.Contains(slot.Material) && slot.Property != "_Ramp" &&
                        slot.Property != "_MatCap" && slot.Texture != null &&
                        !request.EncodedInputs.Contains(slot.Property) &&
                        view.MayUseForFallback(slot.Material, slot.Property)) return null;
            return new SurfaceEncoding(request, mode, map);
        }
    }

    internal sealed class SurfaceEncoding : MaterialDrawEncoding
    {
        internal sealed class Tile
        {
            internal readonly Texture2D Image;
            internal readonly Color Tint;
            internal readonly bool PreserveAlpha;
            internal readonly float AlphaShift;
            internal Vector2 Min = new(float.PositiveInfinity, float.PositiveInfinity);
            internal Vector2 Max = new(float.NegativeInfinity, float.NegativeInfinity);
            internal Vector2 Origin, Scale;
            internal Color Color;

            internal Tile(Material material, bool tint, bool cutout = false)
            {
                Image = material.GetTexture("_MainTex") as Texture2D ?? Texture2D.whiteTexture;
                var value = tint ? material.GetColor("_Color") : Color.white;
                Tint = QualitySettings.activeColorSpace == ColorSpace.Linear ? value.linear : value;
                PreserveAlpha = ReadsAlpha(material);
                if (cutout)
                {
                    float cutoff = material.GetFloat("_Cutoff");
                    if (!(cutoff >= 0 && cutoff <= 1)) throw new InvalidOperationException("invalid alpha threshold");
                    AlphaShift = .5f - cutoff;
                }
                if (!Finite(Tint)) throw new InvalidOperationException("invalid fallback color");
            }

            internal Vector2 Map(Vector2 value) => Origin + Vector2.Scale(value - Min, Scale);
        }

        internal static bool Finite(Vector4 value)
        {
            for (int i = 0; i < 4; i++) if (float.IsNaN(value[i]) || float.IsInfinity(value[i])) return false;
            return true;
        }

        internal static bool Cutout(Material material) =>
            material.GetTag("VRCFallback",false,"").Contains("Cutout") ||
            material.GetTag("RenderType",false,"") == "TransparentCutout" ||
            material.IsKeywordEnabled("_ALPHATEST_ON");

        private static bool ReadsAlpha(Material material)
        {
            string tag = material.GetTag("VRCFallback", false, "");
            string mode = tag.Length == 0 ? material.shader.name : tag;
            string type = material.GetTag("RenderType", false, "");
            return mode.Contains("Cutout") || mode.Contains("Transparent") || mode.Contains("Fade") ||
                mode.Contains("Sprite") || mode.Contains("Particle") || type.Contains("Transparent") ||
                material.IsKeywordEnabled("_ALPHATEST_ON") || material.IsKeywordEnabled("_ALPHABLEND_ON") ||
                material.IsKeywordEnabled("_ALPHAPREMULTIPLY_ON") || material.renderQueue >= 2450;
        }

        private readonly bool bakeColor, addVertexTint, cutout;
        private readonly IReadOnlyList<string> inputs;
        internal readonly Tile[] Tiles;
        internal SafetyAtlas.Page Page;
        public override bool RemapPrimaryUv => Tiles.Length != 0 && !ReplaceVertexRgb;
        public override bool ReplaceVertexRgb { get; }
        public override string AdditionalToggle => addVertexTint ? "_VertexColor" : null;
        public override Vector2 MapUv(int row, Vector2 original) => Tiles[row].Map(original);
        public override Color VertexColor(int row) => Tiles[row].Color;

        internal SurfaceEncoding(MaterialDrawRequest request, SafetyAppearance mode, bool map)
        {
            inputs = request.EncodedInputs;
            bakeColor = inputs.Contains("_Color");
            cutout = inputs.Contains("_Cutoff") && request.Materials.Any(Cutout);
            if (cutout && (!map || !request.Materials.All(Cutout)))
                throw new InvalidOperationException("incompatible alpha test");
            Tiles = Array.Empty<Tile>();
            if (!map) return;
            var mesh = request.Mesh;
            Tiles = request.Materials.Select(m => new Tile(m, bakeColor, cutout)).ToArray();
            var first = request.Materials[0];
            string tag = first.GetTag("VRCFallback", false, "");
            if (mode == SafetyAppearance.ColorOnly && request.CanReplaceVertexRgb &&
                (tag == "toonstandard" || tag == "toonstandardoutline") && Tiles.All(t => !t.PreserveAlpha) &&
                (!first.HasProperty("_VertexColor") || first.GetFloat("_VertexColor") == 1))
            {
                string suffix = tag == "toonstandard" ? "" : " (Outline)";
                var target = Shader.Find("VRChat/Mobile/Toon Standard" + suffix);
                ReplaceVertexRgb = target != null && target.FindPropertyIndex("_VertexColor") >= 0;
                addVertexTint = ReplaceVertexRgb && !first.HasProperty("_VertexColor");
            }
            if (!mesh.HasVertexAttribute(VertexAttribute.TexCoord0) ||
                mesh.GetVertexAttributeFormat(VertexAttribute.TexCoord0) != VertexAttributeFormat.Float32 ||
                mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0) < 2)
                throw new InvalidOperationException("fallback needs explicit float UV0");
            var uv = mesh.uv;
            var indices = new List<int>();
            for (int i = 0; i < request.Slots.Count; i++)
            {
                var tile = Tiles[request.Rows[i]];
                mesh.GetIndices(indices, request.Slots[i]);
                foreach (int index in indices)
                {
                    var v = uv[index];
                    if (!Finite(v) || Math.Abs(v.x) > 65536 || Math.Abs(v.y) > 65536)
                        throw new InvalidOperationException("invalid fallback UV domain");
                    tile.Min = Vector2.Min(tile.Min, v);
                    tile.Max = Vector2.Max(tile.Max, v);
                }
            }
            foreach (var tile in Tiles)
            {
                // Bake whole repeat intervals, preserving triangles across a wrap.
                if (!Finite(tile.Min) || !Finite(tile.Max) || (tile.Max - tile.Min).sqrMagnitude > 1024)
                    throw new InvalidOperationException("unsupported fallback UV domain");
            }
        }

        public override void Apply(Material output, Action<UnityEngine.Object> save)
        {
            // Clear only properties whose native reads have been routed to
            // private bindings. Ordinary rendering still uses every original
            // texture, including the detailed normal and metallic maps.
            foreach (string name in inputs)
            {
                if (DrawEncoder.DetailMap(name)) output.SetTexture(name,null);
                else if (name == "_EmissionColor") output.SetColor(name,Color.black);
                else if (name == "_Cutoff") { if (cutout) output.SetFloat(name,.5f); }
                else if (name != "_MainTex" && name != "_Color") output.SetFloat(name,0);
            }
            if (Tiles.Length == 0) return;
            if (ReplaceVertexRgb)
            {
                output.SetFloat("_VertexColor", 1);
                output.SetTexture("_MainTex", Texture2D.whiteTexture);
            }
            else
            {
                if (Page?.Image == null) throw new InvalidOperationException("missing fallback atlas");
                save(Page.Image);
                Page.Registered = true;
                output.SetTexture("_MainTex", Page.Image);
            }
            if (bakeColor) output.SetColor("_Color", Color.white);
        }

        public override void Dispose() => Page?.Dispose();
    }
}
