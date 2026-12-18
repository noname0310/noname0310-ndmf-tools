using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Meshes;
using Noname.AvatarTools.ObjectOptimization;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Materials
{
    // One immutable observation of the *current* avatar. Never carry a renderer
    // set or an animation writer proof across a material/geometry rewrite.
    internal sealed class MaterialOutputInputs
    {
        internal readonly GameObject Avatar;
        internal readonly AvatarAnalysisSnapshot Facts;
        internal readonly AvatarAnimationIndex Index;
        internal readonly SerializedReferenceSnapshot References;
        internal readonly MaterialUseAnalysis Uses;
        internal readonly ShaderPropertyUsage Shaders;
        internal readonly VrcFallbackPropertyContract Fallbacks = new();
        internal readonly BuildTarget Target;
        internal readonly string Issue;
        private AvatarShaderVariants? validationScope;
        internal AvatarShaderVariants ValidationScope => validationScope ??= programs.SdkPreprocess
            ? AvatarShaderVariants.Capture(Target, Avatar, Index) : default(AvatarShaderVariants);
        internal SharedShaderConstants.DrawInputs DrawConstants;
        // Keep only immutable shader programs and their lexical read sets
        // across iterations of one synchronous final packing pass. A newly
        // generated shader always gets a fresh entry. Material values, mesh
        // state and writers still belong to the current observation.
        internal sealed class Programs
        {
            internal bool SdkPreprocess;
            internal readonly MaterialShaderSources Sources = new();
            internal readonly Dictionary<Shader, MaterialProgramSource> Direct = new(), Linked = new();
            internal readonly Dictionary<Shader, TextureSamplingAnalysis> Samples = new();
            internal readonly Dictionary<Shader, TextureDimensionReads> Dimensions = new();
        }
        private readonly Programs programs;
        private readonly Dictionary<Renderer, Writers> writers = new();

        internal MaterialOutputInputs(GameObject avatar, AvatarAnalysisSnapshot facts, ShaderPropertyUsage shaders,
            Func<Renderer, bool> eligible, Func<Material, bool> preserved, BuildTarget target,
            Programs programs = null)
        {
            this.programs = programs ?? new Programs();
            Avatar = avatar; Facts = facts; Shaders = shaders; Target = target;
            Index = facts.Index; References = facts.References;
            Issue = ObjectOptimizationSafety.UnsupportedRuntime(avatar) ?? Index.UnsafeReason;
            if (Issue != null) return;
            Uses = MaterialUseAnalysis.Collect(Index, eligible, preserved, References);
            Issue = Uses.Issue;
        }

        internal MaterialProgramSource Source(Shader shader)
        {
            if (!programs.Direct.TryGetValue(shader, out var source))
                programs.Direct.Add(shader, source = new MaterialProgramSource(shader, false, programs.Sources));
            return source;
        }

        internal MaterialProgramSource DrawSource(Shader shader, MaterialMergeStrategy strategy, bool requireLinked = false)
        {
            if (!requireLinked)
            {
                var source = Source(shader);
                if (source.Issue == null || strategy != MaterialMergeStrategy.MinimizeMaterialSlots) return source;
            }
            if (!programs.Linked.TryGetValue(shader, out var linked))
                programs.Linked.Add(shader, linked = new MaterialProgramSource(shader, true, programs.Sources));
            return linked;
        }

        internal bool Protected(Material material) => material == null || material.shader == null ||
            Uses.BlockedMaterials.ContainsKey(material) || Uses.DirectShaderReferences.Contains(material.shader);

        internal bool SupportsSurfaceStorage(Material material) =>
            material && material.shader && Issue == null && !Uses.DirectShaderReferences.Contains(material.shader) &&
            (!Uses.BlockedMaterials.ContainsKey(material) || Uses.RestrictedSurfaces.Contains(material));

        internal TextureSamplingAnalysis Samples(Shader shader)
        {
            if (!programs.Samples.TryGetValue(shader, out var info))
            {
                var source = DrawSource(shader, MaterialMergeStrategy.MinimizeMaterialSlots);
                programs.Samples.Add(shader, info = new TextureSamplingAnalysis(source, Shaders.Get(shader), shader));
            }
            return info;
        }

        internal bool DependsOnDimensions(Shader shader, string property) => TextureReads(shader).Contains(property);

        internal TextureDimensionReads TextureReads(Shader shader)
        {
            if (!programs.Dimensions.TryGetValue(shader, out var result))
                programs.Dimensions.Add(shader, result = new TextureDimensionReads(
                    DrawSource(shader, MaterialMergeStrategy.MinimizeMaterialSlots), Shaders, shader));
            return result;
        }

        internal sealed class Writers
        {
            internal readonly HashSet<string> Properties = new(StringComparer.Ordinal);
            internal readonly HashSet<string> External = new(StringComparer.Ordinal);
            internal readonly List<AvatarAnimationIndex.BindingUse> PropertyCurves = new();
            internal readonly List<AvatarAnimationIndex.BindingUse> Slots = new();
            internal bool Unknown, ChangesMesh;

            internal Dictionary<string, MeshAnimationSignal> Profile(string property)
            {
                var bindings = PropertyCurves.Where(u => MaterialAnimationInputs.PropertyName(u.Binding.propertyName) == property).ToArray();
                if (bindings.Length == 0 || bindings.Any(u => u.Curve == null || u.Immutable || u.Protected ||
                    u.Roots.Length != 1 || !u.Complete)) return null;
                return bindings.GroupBy(u => u.Binding.propertyName)
                    .ToDictionary(g => g.Key, g => new MeshAnimationSignal { Writers = g.ToArray() }, StringComparer.Ordinal);
            }
        }

        internal Writers Inputs(Renderer renderer)
        {
            if (writers.TryGetValue(renderer, out var result)) return result;
            writers.Add(renderer, result = new Writers());
            foreach (var use in Index.ForObject(renderer))
            {
                result.Unknown |= !use.Complete;
                string path = use.Binding.propertyName;
                if (path == "m_Mesh") result.ChangesMesh = true;
                if (path.StartsWith("m_Materials", StringComparison.Ordinal)) result.Slots.Add(use);
                if (!path.StartsWith("material.", StringComparison.Ordinal)) continue;
                string name = MaterialAnimationInputs.PropertyName(path);
                if (name == null) result.Unknown = true;
                else { result.Properties.Add(name); result.PropertyCurves.Add(use); }
            }
            foreach (var writer in ContactOutputs.Writers(Avatar, renderer, Index))
                result.External.UnionWith(ContactOutputs.Properties(writer));
            result.Properties.UnionWith(result.External);
            return result;
        }
    }
}
