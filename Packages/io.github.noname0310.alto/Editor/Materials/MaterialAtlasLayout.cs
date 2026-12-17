using System;
using nadena.dev.ndmf;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.MaterialAtlas;
using Noname.AvatarTools.Meshes;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Materials
{
    /// <summary>A surviving material slot just before the final UV0 atlas operation.</summary>
    public readonly struct MaterialAtlasSurface
    {
        public Renderer Renderer { get; }
        public Mesh Mesh { get; }
        public int SubMesh { get; }
        public Material Material { get; }
        public Rect UvDomain { get; }
        /// <summary>The live input property, including any prior shader conversion.</summary>
        public string TextureProperty { get; }

        /// <summary>Per-layout activation hint. Zero indicates that the signal is unknown.</summary>
        public int ActivationGroup { get; }

        internal MaterialAtlasSurface(AtlasRendererPlan plan, int slot, int activationGroup = 0,
            string textureProperty = "_MainTex")
        {
            Renderer = plan.Renderer;
            ActivationGroup = activationGroup;
            TextureProperty = textureProperty;
            Mesh = plan.Mesh;
            SubMesh = slot;
            Material = plan.Materials[slot];
            UvDomain = plan.UvDomain;
        }
    }

    /// <summary>
    /// Optional single-channel atlas backend. Map a referenced UV0 vertex
    /// into normalized page coordinates. Return a fresh, streamed page in
    /// the requested color space or null to use standard atlas generation.
    /// ALTO validates and publishes the entire layout as one transaction.
    /// </summary>
    public abstract class MaterialAtlasRaster
    {
        public virtual string Details => null;

        /// <summary>
        /// Set this for a dedicated sheet whose sampler addresses the entire
        /// page. Tiled mappings can return finite coordinates outside [0,1].
        /// </summary>
        public virtual bool AllowsTiledUVs => false;
        public abstract Vector2 Map(Renderer renderer, int slot, int vertex, Vector2 uv);
        public abstract Texture2D CreateImage(BuildTarget target);
    }

    /// <summary>
    /// Physical page for part of an optional atlas. Every material belongs
    /// to exactly one page. Scale is relative to the authored texture.
    /// </summary>
    public sealed class MaterialAtlasPage
    {
        public int Size { get; }
        public int Padding { get; }
        public IReadOnlyDictionary<Material, float> Resolutions { get; }

        public MaterialAtlasRaster Raster { get; }

        public MaterialAtlasPage(int size, int padding, IReadOnlyDictionary<Material, float> resolutions)
            : this(size, padding, resolutions, null) { }

        public MaterialAtlasPage(int size, int padding, IReadOnlyDictionary<Material, float> resolutions,
            MaterialAtlasRaster raster)
        {
            Raster = raster;
            Size = size;
            Padding = padding;
            Resolutions = resolutions ?? throw new ArgumentNullException(nameof(resolutions));
        }
    }

    /// <summary>One group of surviving surfaces with a share of the total page budget.</summary>
    public readonly struct MaterialAtlasLayoutRequest
    {
        public MaterialAtlasGroup Group { get; }
        public bool IsAuthored { get; }
        public int MaximumPages { get; }
        public BuildTarget Target { get; }
        public IReadOnlyList<MaterialAtlasSurface> Surfaces { get; }

        internal MaterialAtlasLayoutRequest(MaterialAtlasGroup group, bool authored, int maximumPages,
            BuildTarget target, IReadOnlyList<MaterialAtlasSurface> surfaces)
        {
            Group = MaterialAtlasRecipe.CopyGroup(group);
            IsAuthored = authored;
            MaximumPages = maximumPages;
            Target = target;
            Surfaces = surfaces;
        }
    }

    internal static class MaterialAtlasLayout
    {
        internal static bool TryApply(BuildContext context, MaterialAtlasState state, IList<string> messages,
            AvatarAnimationIndex animations)
        {
            var owner = state.LayoutOwner;
            if (owner == null || state.Plans.Count == 0) return false;
            var recipe = state.Recipe;
            bool authored = state.DelegatedOwner != null;
            var sources = recipe.MergeGroups.ToArray();
            var inputs = sources.Select(_ => new List<MaterialAtlasSurface>()).ToArray();
            var activation = new RendererActivationGroups(animations);
            foreach (var plan in state.Plans)
                for (int i = 0; i < plan.Groups.Length; i++)
                {
                    int index = plan.Groups[i];
                    if (index < 0) continue;
                    var channel = state.Mapping(plan.Materials[i], sources[index].TextureMappings[0]);
                    inputs[index].Add(new MaterialAtlasSurface(plan, i, activation.Group(plan.Renderer),
                        channel.SourceProperty));
                }
            int active = inputs.Count(g => g.Count != 0);
            if (active == 0) return false;
            int limit = Math.Max(1, owner.MaximumAtlasPages);
            if (active > limit)
                messages.Add("The atlas page limit is " + limit + " but " + active +
                    " distinct material groups require at least one page each.");
            int available = Math.Max(limit, active);
            var target = context.GetState<OptimizationBuildEnvironment>().Target;
            var groups = new List<MaterialAtlasGroup>();
            var rasters = new List<MaterialAtlasRaster>();
            var layout = new Dictionary<(int, Material), int>();

            // Reserve one page for each other nonempty group. Group order is
            // authored, so allocations and tie breaks are stable across builds.
            for (int index = 0; index < sources.Length; index++)
            {
                if (inputs[index].Count == 0) continue;
                var source = sources[index];
                var remaining = inputs[index].Select(i => i.Material).ToHashSet();
                int budget = Math.Min(remaining.Count, available - (--active));
                var pages = owner.LayoutAtlas(new MaterialAtlasLayoutRequest(source, authored, budget,
                    target, inputs[index].AsReadOnly()));
                if (pages == null || authored && pages.Any(p => p?.Raster == null))
                {
                    messages.Add("Using standard atlas generation for the original groups because " +
                        source.Name + " has no compatible raster layout.");
                    return false;
                }
                if (pages.Count == 0 || pages.Count > budget)
                    throw new InvalidOperationException("Invalid number of material atlas pages.");
                available -= pages.Count;
                int pageIndex = 0;
                foreach (var page in pages)
                {
                    if (page == null || page.Size > source.AtlasSize || page.Resolutions.Count == 0 ||
                        authored && (page.Size != source.AtlasSize || page.Padding != source.PaddingPixels))
                        throw new InvalidOperationException("Invalid atlas page size or empty page.");
                    var group = new MaterialAtlasGroup
                    {
                        Name = pages.Count == 1 ? source.Name : source.Name + " " + (++pageIndex),
                        MaterialSelection = AtlasMaterialSelectionMode.SelectedMaterials,
                        ReferenceMaterial = source.ReferenceMaterial, TextureMappings = source.TextureMappings,
                        Compression = source.Compression, GenerateMipMaps = source.GenerateMipMaps,
                        AtlasSize = page.Size, PaddingPixels = page.Padding
                    };
                    foreach (var entry in page.Resolutions)
                    {
                        if (entry.Key == null || !remaining.Remove(entry.Key))
                            throw new InvalidOperationException("Atlas page references an unknown or repeated material.");
                        layout.Add((index, entry.Key), groups.Count);
                        group.Materials.Add(entry.Key);
                        if (!(entry.Value > 0 && entry.Value <= 1))
                            throw new InvalidOperationException("Invalid atlas input resolution.");
                        // Resolution priorities only affect the fallback backend.
                        // A direct raster may use a still smaller authored mip.
                        float priority = page.Raster == null ? entry.Value : Mathf.Max(.125f,entry.Value);
                        if (priority != 1f)
                            group.ResolutionPriorities.Add(new AtlasResolutionPriority
                            { Material = entry.Key, ResolutionScale = priority });
                    }
                    groups.Add(group);
                    rasters.Add(page.Raster);
                }
                if (remaining.Count != 0)
                    throw new InvalidOperationException("Atlas page layout omitted one or more materials.");
            }

            MaterialAtlasPass.ValidateGroups(groups);
            var originals = state.Plans.Select(p => p.Groups).ToArray();
            foreach (var plan in state.Plans)
                plan.Groups = plan.Groups.Select((g, slot) => g < 0 ? g : layout[(g, plan.Materials[slot])]).ToArray();
            recipe.MergeGroups.Clear();
            recipe.MergeGroups.AddRange(groups);
            if (rasters.All(p => p != null))
            {
                state.Rasters = rasters.ToArray();
                if (AtlasRasterExecution.TryApply(context, state, messages))
                {
                    messages.Add("Selected " + groups.Count + " atlas pages for " +
                        inputs.Sum(g => g.Count) + " surviving material slots.");
                    return true;
                }
                state.Rasters = null;
            }
            // The default backend can still use a partitioned implicit request.
            // An explicit fallback must see exactly the original recipe, never
            // any of the proposed page indices or per-material resolutions.
            if (authored)
            {
                recipe.MergeGroups.Clear();
                recipe.MergeGroups.AddRange(sources);
                for (int i = 0; i < originals.Length; i++) state.Plans[i].Groups = originals[i];
            }
            return false;
        }
    }
}
