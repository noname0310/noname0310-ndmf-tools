using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.MaterialAtlas
{
    // A pixel layout owns both sides of the transform. Passing these pages
    // through another island relocator would change their sampling phase.
    internal static class AtlasRasterExecution
    {
        private static Texture2D Identity(MaterialAtlasState state, int group)
        {
            var property = state.Recipe.MergeGroups[group].TextureMappings[0].SourceProperty;
            Texture2D original = null;
            foreach (var item in state.Plans)
            for (int i = 0; i < item.Groups.Length; i++)
            {
                if (item.Groups[i] != group || item.Mesh.GetIndexCount(i) == 0) continue;
                var m = item.Materials[i];
                if (!m.HasTexture(property) || !(m.GetTexture(property) is Texture2D t) ||
                    !m.GetTextureScale(property).Equals(Vector2.one) ||
                    !m.GetTextureOffset(property).Equals(Vector2.zero) ||
                    original != null && original != t) return null;
                original = t;
            }
            return original;
        }

        internal static bool TryApply(BuildContext context, MaterialAtlasState state, IList<string> messages)
        {
            var groups = state.Recipe.MergeGroups;
            if (state.Deferred || state.LayoutOwner == null || state.Rasters.Length != groups.Count ||
                groups.Any(g => g.TextureMappings.Count != 1)) return false;
            var target = context.GetState<OptimizationBuildEnvironment>().Target;
            var owned = new HashSet<Object>();
            var inputs = new HashSet<Texture>();
            foreach (var plan in state.Plans)
            foreach (var material in plan.Materials)
                if (material != null)
                    foreach (int id in material.GetTexturePropertyNameIDs()) inputs.Add(material.GetTexture(id));
            var pages = new Material[groups.Count];
            var reused = new bool[groups.Count];
            var mappings = new Dictionary<AtlasRendererPlan, AtlasMeshRemap.Plan>();
            var output = new Dictionary<AtlasRendererPlan, Mesh>();
            var save = state.SaveAsset ?? context.AssetSaver.SaveAsset;
            void Publish(Object value)
            {
                save(value);
                owned.Remove(value);
            }

            try
            {
                // A third-party encoder may decline the layout (e.g. unsupported
                // editor graphics device). Do not commit a partial set of pages.
                try
                {
                    for (int i = 0; i < groups.Count; i++)
                    {
                        var group = groups[i];
                        var channel = group.TextureMappings[0];
                        var image = state.Rasters[i].CreateImage(target);
                        if (image == null || EditorUtility.IsPersistent(image) || inputs.Contains(image) || !owned.Add(image))
                            throw new InvalidOperationException("expected a new atlas image");
                        if (image.width > group.AtlasSize || image.height > group.AtlasSize ||
                            image.isDataSRGB == channel.Linear || group.GenerateMipMaps &&
                            (image.mipmapCount <= 1 || !image.streamingMipmaps))
                            throw new InvalidOperationException("invalid page size, color space or mip streaming");
                        var source = state.DefaultOwner == null ? null : Identity(state, i);
                        if (source != null && state.DefaultOwner.PreferOriginalAtlasTexture(source, image, target))
                        {
                            reused[i] = true;
                            image = source;
                        }
                        var material = pages[i] = new Material(group.ReferenceMaterial) { name = group.Name + " (Atlased)" };
                        owned.Add(material);
                        material.SetTexture(channel.DestinationProperty, image);
                        material.SetTextureScale(channel.DestinationProperty, Vector2.one);
                        material.SetTextureOffset(channel.DestinationProperty, Vector2.zero);
                    }
                    // Resolve every renderer first. Even the last page can
                    // decline the layout without reserving UV channels in
                    // another plugin or modifying an earlier mesh.
                    foreach (var plan in state.Plans)
                    {
                        if (plan.Groups.All(g => g < 0 || reused[g])) continue;
                        var result = AtlasMeshRemap.Prepare(plan.Mesh, (slot, vertex, uv) =>
                        {
                            int id = plan.Groups[slot];
                            if (id < 0 || reused[id]) return uv;
                            var raster = state.Rasters[id];
                            var p = raster.Map(plan.Renderer, slot, vertex, uv);
                            bool valid = raster.AllowsTiledUVs
                                ? Math.Abs(p.x) <= float.MaxValue && Math.Abs(p.y) <= float.MaxValue
                                : p.x >= 0 && p.y >= 0 && p.x <= 1 && p.y <= 1;
                            if (!valid)
                                throw new InvalidOperationException("Invalid atlas coordinate for " + plan.Renderer.name);
                            return p;
                        });
                        if (result.Changed) mappings.Add(plan,result);
                    }
                }
                catch (Exception e) when (e is ArgumentException || e is InvalidOperationException ||
                                          e is NotSupportedException || e is UnityException || e is OverflowException)
                {
                    messages.Add("Using standard atlas generation because the pixel layout was unavailable. " + e.Message);
                    return false;
                }

                foreach (var plan in state.Plans)
                {
                    if (!mappings.TryGetValue(plan,out var mapping)) continue;
                    if (plan.Renderer is SkinnedMeshRenderer skin)
                        MaterialAtlasBackend.PreserveOriginalUv?.Invoke(context, skin);
                    var source = MeshReduction.MeshReductionPass.MeshOf(plan.Renderer);
                    var result = mapping.Create(source);
                    owned.Add(result);
                    output.Add(plan, result);
                }

                for (int i = 0; i < pages.Length; i++)
                {
                    var group = groups[i];
                    var image = (Texture2D)pages[i].GetTexture(group.TextureMappings[0].DestinationProperty);
                    if (!reused[i]) Publish(image);
                    state.LayoutOwner.RecordAtlasOutput(image);
                    Publish(pages[i]);
                    messages.Add((reused[i] ? "Kept the original texture for " : "Rasterized pixel layout for ") +
                        group.Name + " at " + image.width + "x" + image.height + " (" + image.format + ")." +
                        (!reused[i] && !string.IsNullOrEmpty(state.Rasters[i].Details) ? " " + state.Rasters[i].Details : ""));
                }
                foreach (var plan in state.Plans)
                {
                    if (output.TryGetValue(plan, out var mesh))
                    {
                        Publish(mesh);
                        var source = MeshReduction.MeshReductionPass.MeshOf(plan.Renderer);
                        ObjectRegistry.TryRegisterReplacedObject(ObjectRegistry.GetReference(source), mesh);
                        if (plan.Renderer is SkinnedMeshRenderer skinned)
                        {
                            context.GetState<BlendShapeOptimization.OptimizationState>().Provenance.RecordMeshRewrite(skinned, plan.Mesh, mesh);
                            skinned.sharedMesh = mesh;
                        }
                        else plan.Renderer.GetComponent<MeshFilter>().sharedMesh = mesh;
                    }
                    plan.Renderer.sharedMaterials = plan.Groups.Select((g, slot) => g < 0 ? plan.Materials[slot] : pages[g]).ToArray();
                }
                return true;
            }
            finally
            {
                foreach (var asset in owned)
                    if (asset != null && !EditorUtility.IsPersistent(asset)) Object.DestroyImmediate(asset);
            }
        }
    }
}
