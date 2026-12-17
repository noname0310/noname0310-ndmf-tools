using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Materials;
using Noname.AvatarTools.ObjectOptimization;
using Noname.AvatarTools.ParameterPolicy;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.MaterialAtlas
{
    internal sealed class MaterialAtlasState
    {
        internal ALTOMaterialAtlas Settings;
        internal MaterialAtlasRecipe CapturedRecipe;
        internal MaterialAtlasRecipe Recipe => CapturedRecipe ?? (Settings != null ? new MaterialAtlasRecipe(Settings) : null);
        internal bool Pending, Completed;
        internal Action<UnityEngine.Object> SaveAsset;
        internal OptimizationBuildScope Scope;
        internal readonly HashSet<ObjectReference> Targets = new();
        internal readonly List<bool> InputSelection = new();
        internal readonly Dictionary<ObjectReference, bool> MappedSelection = new();
        internal readonly List<AtlasRendererPlan> Plans = new();
        internal readonly AtlasInputLiveness Liveness = new();
        internal readonly Stopwatch Watch = new();
        internal bool Prepared;
        internal EarlyMaterialConversion Early;
        internal bool Deferred;
        internal MaterialOutputProcessor DefaultOwner;
        internal MaterialOutputProcessor DelegatedOwner;
        internal MaterialOutputProcessor LayoutOwner => DefaultOwner ?? DelegatedOwner;
        internal MaterialAtlasRaster[] Rasters;
        internal bool Rasterized;
        internal bool ProtectedInput(Material material)
        {
            if (DefaultOwner == null || material == null || material.shader == null) return false;
            foreach (int id in material.GetTexturePropertyNameIDs())
                if (material.GetTexture(id) is Texture2D image && DefaultOwner.PreserveTexture(image))
                    return true;
            return false;
        }
        internal readonly HashSet<ObjectReference> PreservedMaterials = new(), RequiredRenderers = new();
        internal readonly HashSet<Renderer> UnconvertedRenderers = new();
        internal readonly Dictionary<ObjectReference, int> ChainedMaterialGroups = new();
        internal bool Preserved(Material material) => material != null && PreservedMaterials.Contains(ObjectRegistry.GetReference(material));
        internal int Group(Material material) => Preserved(material) || ProtectedInput(material) ? -1 : Early?.Find(material)?.Group ??
            (material != null && ChainedMaterialGroups.TryGetValue(ObjectRegistry.GetReference(material), out int group) ? group : MaterialAtlasPass.SelectGroup(material, Recipe.MergeGroups));
        internal Material Original(Material material) => Early?.Find(material)?.Source ?? material;
        internal bool Converted(Renderer renderer) => renderer.sharedMaterials.Any(m => Early?.Find(m) != null);
        internal AtlasTextureMapping Mapping(Material material, AtlasTextureMapping mapping) => Early?.Find(material) == null ? mapping : new AtlasTextureMapping
        {
            SourceProperty = mapping.DestinationProperty, DestinationProperty = mapping.DestinationProperty,
            MissingTextureColor = mapping.MissingTextureColor, Linear = mapping.Linear
        };
    }

    // The recipe outlives authoring markers and SDK callbacks that strip them.
    // Unity object references remain build-local; mutable lists are snapshotted.
    internal sealed class MaterialAtlasRecipe
    {
        internal readonly AtlasMaterialConversionTiming MaterialConversion;
        internal readonly ExistingAtlasPolicy ExistingAtlases;
        internal readonly RendererSelectionMode TargetSelection;
        internal readonly UnsupportedAtlasInput UnsupportedInputs;
        internal readonly List<MaterialAtlasGroup> MergeGroups;
        internal MaterialAtlasRecipe(ALTOMaterialAtlas source)
        {
            MaterialConversion = source.MaterialConversion; ExistingAtlases = source.ExistingAtlases;
            TargetSelection = source.TargetSelection; UnsupportedInputs = source.UnsupportedInputs;
            MergeGroups = source.MergeGroups.Select(CopyGroup).ToList();
        }

        internal static MaterialAtlasGroup CopyGroup(MaterialAtlasGroup g) => new MaterialAtlasGroup
            {
                Name = g.Name, MaterialSelection = g.MaterialSelection, Materials = new(g.Materials ?? new()),
                ReferenceMaterial = g.ReferenceMaterial, AtlasSize = g.AtlasSize, PaddingPixels = g.PaddingPixels,
                Compression = g.Compression, GenerateMipMaps = g.GenerateMipMaps,
                TextureMappings = g.TextureMappings.Select(m => new AtlasTextureMapping
                { SourceProperty = m.SourceProperty, DestinationProperty = m.DestinationProperty,
                    MissingTextureColor = m.MissingTextureColor, Linear = m.Linear }).ToList(),
                ResolutionPriorities = (g.ResolutionPriorities ?? new()).Select(p => new AtlasResolutionPriority
                { Material = p.Material, ResolutionScale = p.ResolutionScale }).ToList()
            };
    }

    internal sealed class AtlasRendererPlan
    {
        internal Renderer Renderer;
        internal Mesh Mesh;
        internal Material[] Materials;
        internal int[] Groups;
        internal Rect UvDomain;
    }

    internal static class MaterialAtlasBackend
    {
        internal static Action<BuildContext, MaterialAtlasState> ResolveExisting, Capture, Prepare, Finish;
        internal static Action<BuildContext, MaterialAtlasState> Execute;
        internal static Func<BuildContext, Renderer, string> ValidateRenderer;
        internal static Func<Material, AtlasTextureMapping, string> ValidateTexture;
        internal static Action<BuildContext, SkinnedMeshRenderer> PreserveOriginalUv;
    }

    internal static class MaterialAtlasPass
    {
        internal static void RegisterEarlyCopies(BuildContext context)
        {
            var state = context.GetState<MaterialAtlasState>();
            state.Early?.RegisterCopies(context.AvatarRootObject);
            // Check before object simplification can collect renderers whose source
            // shaders were discarded by an earlier generator. An empty final atlas
            // must not look like a successful Preserve/Chain conversion in that case.
            foreach (var renderer in state.UnconvertedRenderers)
            {
                if (renderer == null || renderer.sharedMaterials.Any(m => m != null)) continue;
                var mesh = MeshReduction.MeshReductionPass.MeshOf(renderer);
                if (mesh == null || !Enumerable.Range(0, mesh.subMeshCount).Any(s => mesh.GetIndexCount(s) > 0)) continue;
                throw new InvalidOperationException("Existing atlas input materials disappeared before packing on " +
                    AnimationUtility.CalculateTransformPath(renderer.transform, context.AvatarRootTransform) + ". " +
                    "Preserve/Chain cannot recover materials discarded by earlier generators. Use Replace Fully Covered with Before Generators conversion, or adjust the earlier generator.");
            }
        }

        internal static void Capture(BuildContext context)
        {
            var all = context.AvatarRootObject.GetComponentsInChildren<ALTOMaterialAtlas>(true);
            var enabled = all.Where(c => OptimizationBuildScope.Applies(c, context)).ToArray();
            if (enabled.Length > 1) throw new InvalidOperationException("Use one enabled ALTO Material Atlas per avatar and platform.");
            foreach (var inactive in all.Except(enabled)) UnityEngine.Object.DestroyImmediate(inactive);
            if (enabled.Length == 0) return;
            Initialize(context, enabled[0], OptimizationBuildScope.Capture(enabled[0], context.AvatarRootObject));
        }

        // Extensions opt into the same pending operation as an authored atlas.
        // Keep a build-only marker until renderer remapping has been captured.
        // Authored conversion, material selection and output settings always
        // survive. A processor may only take over the final layout and encoding.
        internal static void RequestDefault(BuildContext context, ALTOOptimizationComponent owner,
            OptimizationBuildScope scope, MaterialOutputProcessor processor)
        {
            var state = context.GetState<MaterialAtlasState>();
            if (state.Completed) return;
            if (state.Pending || state.CapturedRecipe != null)
            {
                // A single UV0 transaction must cover every selected group.
                // A chained atlas already belongs to an external execution plan.
                if (!state.Pending || state.Deferred || state.CapturedRecipe == null || state.LayoutOwner != null)
                    return;
                bool covered = scope.Contains(state.Scope.Root) ||
                    state.Recipe.TargetSelection == RendererSelectionMode.SelectedRenderers &&
                    state.Settings != null && state.Settings.TargetRenderers != null &&
                    state.Settings.TargetRenderers.All(r => r != null && scope.Contains(r.transform));
                if (covered && state.Recipe.MergeGroups.All(g => processor.SupportsAuthoredAtlas(MaterialAtlasRecipe.CopyGroup(g))))
                {
                    state.DelegatedOwner = processor;
                    context.GetState<OptimizationBuildReport>().Messages.Add(
                        "Delegated authored atlas layout to " + processor.GetType().Name + ".");
                }
                return;
            }
            var group = processor.CreateDefaultAtlas(context.GetState<OptimizationBuildEnvironment>().Target);
            if (group == null) return;
            if (context.AvatarRootObject.GetComponentInChildren<ALTOMaterialAtlas>(true) != null)
                throw new InvalidOperationException("Register the material processor after ALTO captures the avatar's atlas settings.");

            var settings = owner.gameObject.AddComponent<ALTOMaterialAtlas>();
            settings.ScopeRoot = scope.Root;
            // The extension has already passed every platform filter. This
            // marker exists for this build only and has no independent policy.
            settings.ApplyOnPlatforms = OptimizationBuildScope.Platform(context.GetState<OptimizationBuildEnvironment>().Target);
            settings.MaterialConversion = processor.DefaultAtlasMaterialConversion;
            settings.ExistingAtlases = processor.ReplaceCoveredAtlases
                ? ExistingAtlasPolicy.ReplaceFullyCovered : ExistingAtlasPolicy.Preserve;
            settings.MergeGroups = new List<MaterialAtlasGroup> { group };
            state.DefaultOwner = processor;
            Initialize(context, settings, scope);
        }

        private static void Initialize(BuildContext context, ALTOMaterialAtlas settings, OptimizationBuildScope scope)
        {
            if (MaterialAtlasBackend.Capture == null)
                throw new InvalidOperationException("ALTO Material Atlas requires the supported TexTransTool integration (1.0.2).");
            var state = context.GetState<MaterialAtlasState>();
            state.Settings = settings;
            state.Scope = scope;
            ValidateGroups(state.Settings.MergeGroups);
            if (!Enum.IsDefined(typeof(AtlasMaterialConversionTiming), state.Settings.MaterialConversion))
                throw new InvalidOperationException("Choose a valid material conversion timing.");
            if (!Enum.IsDefined(typeof(ExistingAtlasPolicy), state.Settings.ExistingAtlases))
                throw new InvalidOperationException("Choose a valid Existing Atlases policy.");
            if (!Enum.IsDefined(typeof(RendererSelectionMode), state.Settings.TargetSelection))
                throw new InvalidOperationException("Choose a valid atlas Target Selection mode.");
            foreach (var renderer in state.Settings.TargetSelection == RendererSelectionMode.SelectedRenderers ? state.Settings.TargetRenderers ?? new() : new())
            {
                if (renderer == null || !(renderer is MeshRenderer || renderer is SkinnedMeshRenderer))
                    throw new InvalidOperationException("Atlas targets must reference existing MeshRenderers or SkinnedMeshRenderers.");
                if (!state.Scope.Contains(renderer.transform)) throw new InvalidOperationException("Atlas target is outside Scope Root: " + renderer.name);
                state.Targets.Add(ObjectRegistry.GetReference(renderer));
            }
            context.GetState<OptimizationBuildReport>().Initialize(context.AvatarRootObject,
                context.GetState<OptimizationBuildEnvironment>().Target.ToString());
            state.CapturedRecipe = new MaterialAtlasRecipe(state.Settings);
            MaterialAtlasBackend.ResolveExisting?.Invoke(context, state);
            if (!state.Deferred && state.Settings.MaterialConversion == AtlasMaterialConversionTiming.BeforeGenerators)
                state.Early = EarlyMaterialConversion.Apply(context, state);
            state.Pending = true;
        }

        internal static IEnumerable<Renderer> SelectRenderers(GameObject avatar, MaterialAtlasState state) =>
            avatar.GetComponentsInChildren<Renderer>(true).Where(r => (r is MeshRenderer || r is SkinnedMeshRenderer) &&
                !BlendShapeOptimization.ALTOPlugin.IsEditorOnly(r.transform) && Selected(state, r));

        private static bool Selected(MaterialAtlasState state, Renderer renderer)
        {
            var reference = ObjectRegistry.GetReference(renderer);
            return state.MappedSelection.TryGetValue(reference, out bool selected) ? selected :
                state.Scope.Contains(renderer.transform) && (state.Recipe.TargetSelection == RendererSelectionMode.AllRenderersInScope ||
                    state.Targets.Contains(reference));
        }

        internal static void CaptureInputs(BuildContext context)
        {
            var state = context.GetState<MaterialAtlasState>();
            if (!state.Pending || state.Settings == null) return;
            state.Settings.BuildInputRenderers = context.AvatarRootObject.GetComponentsInChildren<Renderer>(true);
            foreach (var renderer in state.Settings.BuildInputRenderers) state.InputSelection.Add(Selected(state, renderer));
        }

        internal static void CaptureMappedInputs(BuildContext context)
        {
            var state = context.GetState<MaterialAtlasState>();
            if (!state.Pending || state.Settings == null) return;
            var inputs = state.Settings.BuildInputRenderers;
            if (inputs.Length != state.InputSelection.Count) throw new InvalidOperationException("Atlas renderer input mapping is incomplete.");
            for (int i = 0; i < inputs.Length; i++)
            {
                if (inputs[i] == null) continue;
                var reference = ObjectRegistry.GetReference(inputs[i]);
                state.MappedSelection[reference] = (!state.MappedSelection.TryGetValue(reference, out bool previous) || previous) && state.InputSelection[i];
            }
            UnityEngine.Object.DestroyImmediate(state.Settings);
        }

        internal static void ValidateGroups(IReadOnlyList<MaterialAtlasGroup> groups)
        {
            if (groups == null || groups.Count == 0) throw new InvalidOperationException("Add at least one material atlas group.");
            if (groups.Count(g => g != null && g.MaterialSelection == AtlasMaterialSelectionMode.AllUnassignedMaterials) > 1)
                throw new InvalidOperationException("Only one atlas group may select all remaining materials.");
            foreach (var group in groups)
            {
                if (group == null || group.ReferenceMaterial == null || group.ReferenceMaterial.shader == null)
                    throw new InvalidOperationException("Each atlas group requires a Reference Material.");
                if (!Enum.IsDefined(typeof(AtlasMaterialSelectionMode), group.MaterialSelection))
                    throw new InvalidOperationException("Choose a valid atlas Material Selection mode.");
                if (group.MaterialSelection == AtlasMaterialSelectionMode.SelectedMaterials && (group.Materials ?? new()).Any(m => m == null))
                    throw new InvalidOperationException("Selected Materials entries must reference existing materials.");
                if (group.AtlasSize < 32 || group.AtlasSize > 8192 || !Mathf.IsPowerOfTwo(group.AtlasSize))
                    throw new InvalidOperationException("Atlas Size must be a power of two from 32 to 8192.");
                if (group.PaddingPixels < 1 || group.PaddingPixels > group.AtlasSize * 0.05f)
                    throw new InvalidOperationException("Atlas padding must be at least one pixel and at most 5% of Atlas Size.");
                if (group.TextureMappings == null || group.TextureMappings.Count == 0 || group.TextureMappings.Count > 8)
                    throw new InvalidOperationException("Each atlas group supports one to eight texture mappings.");
                var destinations = new HashSet<string>(StringComparer.Ordinal);
                foreach (var mapping in group.TextureMappings)
                {
                    if (mapping == null || string.IsNullOrWhiteSpace(mapping.SourceProperty) ||
                        string.IsNullOrWhiteSpace(mapping.DestinationProperty) ||
                        !destinations.Add(mapping.DestinationProperty) || !group.ReferenceMaterial.HasTexture(mapping.DestinationProperty))
                        throw new InvalidOperationException("Atlas texture mappings require unique texture properties present on the Reference Material.");
                    var shader = group.ReferenceMaterial.shader;
                    int property = shader.FindPropertyIndex(mapping.DestinationProperty);
                    if (property < 0 || shader.GetPropertyTextureDimension(property) != UnityEngine.Rendering.TextureDimension.Tex2D)
                        throw new InvalidOperationException("Atlas destinations must be 2D texture properties on the Reference Material.");
                    if (Enumerable.Range(0, 4).Any(c => !MotionAnalysis.Finite(mapping.MissingTextureColor[c]) ||
                        mapping.MissingTextureColor[c] < 0 || mapping.MissingTextureColor[c] > 1))
                        throw new InvalidOperationException("Missing texture colors must have finite channels from zero to one.");
                }
                foreach (var priority in group.ResolutionPriorities ?? new())
                    if (priority == null || priority.Material == null || !MotionAnalysis.Finite(priority.ResolutionScale) ||
                        priority.ResolutionScale < 0.125f || priority.ResolutionScale > 1)
                        throw new InvalidOperationException("Atlas resolution priorities require a material and a scale from 0.125 to 1.");
            }
        }

        internal static int SelectGroup(Material material, IReadOnlyList<MaterialAtlasGroup> groups)
        {
            int selected = -1, fallback = -1;
            for (int i = 0; i < groups.Count; i++)
            {
                var materials = groups[i].Materials;
                if (groups[i].MaterialSelection == AtlasMaterialSelectionMode.AllUnassignedMaterials) { fallback = i; continue; }
                if (materials == null || !materials.Any(m => MaterialSlotPlan.SameMaterial(material, m))) continue;
                if (selected != -1) throw new InvalidOperationException("A material matches multiple atlas groups: " + material.name);
                selected = i;
            }
            return material == null ? -1 : selected != -1 ? selected : fallback;
        }

        internal static void Prepare(BuildContext context)
        {
            if (context.GetState<MaterialAtlasState>().Deferred) return;
            PrepareInputs(context);
        }

        private static void PrepareInputs(BuildContext context)
        {
            var state = context.GetState<MaterialAtlasState>();
            if (state.Recipe == null) return;
            using var lease = OptimizationSession.Acquire(context);
            PrepareInputs(context, lease.Services.ControllerContext.Controllers
                .Where(e => !(e.Key is UnityEngine.Object owner) || owner != null).ToDictionary(e => e.Key, e => e.Value),
                lease.Services.ObjectPathRemapper.GetVirtualToRealPathMap());
        }

        private static void PrepareInputs(BuildContext context, IDictionary<object, VirtualAnimatorController> controllers,
            IReadOnlyDictionary<string, string> paths)
        {
            var state = context.GetState<MaterialAtlasState>();
            if (state.Recipe == null || state.Prepared) return;
            state.Watch.Start();
            var avatar = context.AvatarRootObject;
            var report = context.GetState<OptimizationBuildReport>();
            state.Early?.DeferredConsumers.Validate(avatar, controllers.Values);
            var policy = ParameterPolicyPass.Resolve(context, controllers);
            if (policy.Uncertain) throw new InvalidOperationException("Material conversion requires verified parameter preservation mappings.");
            var hazards = AtlasAnimationSafety.Find(avatar, controllers, policy.Preserved,
                paths, state.Recipe.MergeGroups, state.Original, state.Group);
            var renderers = SelectRenderers(avatar, state).Where(r => BuildPlatformFilters.Includes(r.transform, context)).ToArray();
            var objects = context.GetState<ObjectOptimizationState>();
            if (objects.Scope != null && objects.RemoveUnusedObjects)
                renderers = state.Liveness.Select(renderers, objects,
                    AvatarAnimationIndex.Create(avatar, controllers, paths, policy.Preserved),
                    context.GetState<OptimizationAnalysis>().Shaders, report.Messages);
            state.Early?.ValidateSurvivingInputs(renderers, state.Liveness.IsOmitted);
            foreach (var renderer in renderers)
            {
                if (!(renderer is SkinnedMeshRenderer) && !(renderer is MeshRenderer)) continue;
                var materials = renderer.sharedMaterials;
                var groups = materials.Select(state.Group).ToArray();
                if (groups.All(g => g < 0)) continue;
                // An excluded slot can share vertices with the selected slots.
                // Preserve the entire renderer's UVs for an implicit atlas.
                if (state.DefaultOwner != null && groups.Any(g => g < 0)) continue;
                var mesh = renderer is SkinnedMeshRenderer skin ? skin.sharedMesh : renderer.TryGetComponent<MeshFilter>(out var filter) ? filter.sharedMesh : null;
                string reason = mesh == null ? "no mesh" : renderer.GetComponent<Cloth>() != null ? "Cloth owns this mesh" :
                    hazards.TryGetValue(renderer, out var hazard) ? hazard : MaterialAtlasBackend.ValidateRenderer?.Invoke(context, renderer);
                Rect domain = default;
                if (reason == null) reason = ValidateMesh(mesh, groups, out domain, state.LayoutOwner?.LayoutAfterMeshReduction == true);
                // Validate before requesting a layout. Otherwise a rejected
                // material could reserve an entire page or set its resolution.
                if (reason == null && state.LayoutOwner != null && MaterialAtlasBackend.ValidateTexture != null)
                    for (int slot = 0; slot < groups.Length && reason == null; slot++)
                    {
                        if (groups[slot] < 0) continue;
                        foreach (var mapping in state.Recipe.MergeGroups[groups[slot]].TextureMappings)
                            if ((reason = MaterialAtlasBackend.ValidateTexture(materials[slot],
                                    state.Mapping(materials[slot], mapping))) != null) break;
                    }
                if (reason != null)
                {
                    var message = "Atlas retained " + AnimationUtility.CalculateTransformPath(renderer.transform, avatar.transform) + ": " + reason;
                    if (state.Recipe.UnsupportedInputs == UnsupportedAtlasInput.Error || state.Converted(renderer) ||
                        state.RequiredRenderers.Contains(ObjectRegistry.GetReference(renderer))) throw new InvalidOperationException(message);
                    report.Messages.Add(message); continue;
                }
                state.Plans.Add(new AtlasRendererPlan { Renderer = renderer, Mesh = mesh, Materials = materials, Groups = groups, UvDomain = domain });
            }
            var animationInputs = state.Early != null || state.LayoutOwner != null
                ? AvatarAnimationIndex.Create(avatar, controllers, paths, policy.Preserved) : null;
            state.Early?.BakeInputs(context, state.Plans.Select(p => p.Renderer), animationInputs, state.SaveAsset);
            if (state.LayoutOwner != null)
            {
                if (MaterialAtlasLayout.TryApply(context, state, report.Messages, animationInputs))
                {
                    state.Rasterized = state.Prepared = true;
                    return;
                }
                MaterialAtlasBackend.Capture(context, state);
            }
            MaterialAtlasBackend.Prepare(context, state);
            state.Prepared = true;
            report.Messages.Add("Prepared texture atlas inputs for " + state.Plans.Count + " renderers; source properties other than mapped textures follow the Reference Material.");
        }

        internal static void ConvertAfterGenerators(BuildContext context)
        {
            var state = context.GetState<MaterialAtlasState>();
            // Default atlases that did not opt into early conversion must wait
            // for final validation before changing any retained renderer.
            if (!state.Pending || state.Early != null || state.DefaultOwner != null) return;
            state.Early = EarlyMaterialConversion.Apply(context, state);
        }

        internal static bool ApplyFinal(BuildContext context, IDictionary<object, VirtualAnimatorController> controllers,
            IReadOnlyDictionary<string, string> paths, Action<UnityEngine.Object> save)
        {
            var state = context.GetState<MaterialAtlasState>();
            if (!state.Pending) return false;
            if (!state.Deferred && MaterialAtlasBackend.Execute == null)
                throw new InvalidOperationException("The installed TexTransTool integration cannot execute final atlas packing.");
            state.SaveAsset = save;
            using var measurement = OptimizationMeasurement.Begin(context.GetState<OptimizationBuildReport>(), "final geometry", "material atlas");
            try
            {
                RegisterEarlyCopies(context);
                if (state.LayoutOwner == null) MaterialAtlasBackend.Capture(context, state);
                PrepareInputs(context, controllers, paths);
                if (!state.Rasterized)
                {
                    if (!state.Deferred) MaterialAtlasBackend.Execute(context, state);
                    MaterialAtlasBackend.Finish(context, state);
                }
                ValidateOmittedInputs(context, controllers, paths, ParameterPolicyPass.Resolve(context, controllers).Preserved);
                state.Pending = false; state.Completed = true;
                measurement?.Complete();
                return true;
            }
            finally
            {
                state.Rasters = null;
                state.Watch.Stop();
                if (state.Settings != null) UnityEngine.Object.DestroyImmediate(state.Settings);
                context.GetState<OptimizationAnalysis>().Invalidate(AnalysisDomain.Meshes | AnalysisDomain.Materials | AnalysisDomain.Hierarchy);
                context.GetState<OptimizationBuildReport>().Messages.Add("Final material atlasing " +
                    (state.Completed ? "completed" : "failed") + " in " + state.Watch.ElapsedMilliseconds + " ms.");
            }
        }

        // Both SDK and manual builds reach this boundary after live outputs
        // have settled. Reacquire paths after each rewrite. In particular,
        // never cache UV islands from a mesh that is about to be reduced.
        internal static void FinishGeometry(BuildContext context, IDictionary<object, VirtualAnimatorController> controllers,
            Func<IReadOnlyDictionary<string, string>> paths, Action<UnityEngine.Object> save, Action settle)
        {
            var atlas = context.GetState<MaterialAtlasState>();
            bool layoutLast = atlas.Pending && atlas.LayoutOwner?.LayoutAfterMeshReduction == true;
            void Atlas()
            {
                if (atlas.Pending && ApplyFinal(context, controllers, paths?.Invoke(), save)) settle();
            }
            if (!layoutLast) Atlas();
            if (context.GetState<MeshReduction.MeshReductionState>().Pending)
            {
                using (var reduction = OptimizationMeasurement.Begin(context.GetState<OptimizationBuildReport>(),
                           "final geometry", "mesh reduction"))
                {
                    MeshReduction.MeshReductionPass.ApplyFinal(context, controllers, paths?.Invoke(), save);
                    reduction?.Complete();
                }
                settle();
            }
            if (layoutLast) Atlas();
        }

        internal static void FinishManualBuild(BuildContext context)
        {
            if (AvatarOutputSdkFinalizer.HasSession(context) || !context.GetState<MaterialAtlasState>().Pending) return;
            GeneratedOutputFilterPass.Apply(context);
            OptimizationFixedPoint.Apply(context, includeMeshes: true);
            using var lease = OptimizationSession.Acquire(context);
            var services = lease.Services;
            FinishGeometry(context, services.ControllerContext.Controllers,
                () => services.ObjectPathRemapper.GetVirtualToRealPathMap(), context.AssetSaver.SaveAsset,
                () => OptimizationFixedPoint.Apply(context, includeMeshes: true));
            AvatarBuildAnalysis.PublishReport(context);
        }

        internal static string ValidateMesh(Mesh mesh, int[] groups, out Rect domain, bool referencedOnly = false)
        {
            domain = new Rect(0, 0, 1, 1);
            if (!mesh.isReadable)
            {
                var source = ObjectRegistry.GetReference(mesh)?.Object as Mesh ?? mesh;
                string path = AssetDatabase.GetAssetPath(source);
                string action = !string.IsNullOrEmpty(path) && AssetImporter.GetAtPath(path) is ModelImporter
                    ? "Select '" + path + "' in the Project window, open the Model tab, enable Read/Write, and click Apply."
                    : "Enable Read/Write in the source model's Model import settings and click Apply. " +
                      "For a generated mesh, ensure the generating tool keeps its mesh data readable until optimization finishes.";
                return "mesh '" + mesh.name + "' has Read/Write disabled, so ALTO cannot read its vertex and UV data. " + action;
            }
            var uv = mesh.uv;
            if (uv.Length != mesh.vertexCount || uv.Length == 0) return "a complete UV0 channel is required";
            if (mesh.subMeshCount != groups.Length) return "material slots must match submeshes; remove overlay passes first";
            if (Enumerable.Range(0, mesh.subMeshCount).Any(s => mesh.GetTopology(s) != MeshTopology.Triangles)) return "non-triangle topology";
            var low = Vector2.zero;
            var high = Vector2.one;
            bool Include(Vector2 value)
            {
                if (!MotionAnalysis.Finite(value.x) || !MotionAnalysis.Finite(value.y)) return false;
                low = Vector2.Min(low,value);
                high = Vector2.Max(high,value);
                return true;
            }
            if (referencedOnly)
            {
                // Vertex buffers can intentionally retain unused vertices for
                // index-dependent shaders. Only surviving triangles set the
                // domain of an output layout requested after mesh reduction.
                var indices = new List<int>();
                bool any = false;
                for (int slot = 0; slot < mesh.subMeshCount; slot++)
                {
                    mesh.GetIndices(indices,slot,true);
                    foreach (int index in indices)
                    {
                        if ((uint)index >= uv.Length || !Include(uv[index])) return "invalid vertex index or UV coordinate";
                        any = true;
                    }
                }
                if (!any) return "no triangles remain";
            }
            else foreach (var value in uv) if (!Include(value)) return "non-finite UV coordinates";
            domain = Rect.MinMaxRect(Mathf.Floor(low.x),Mathf.Floor(low.y),Mathf.Ceil(high.x),Mathf.Ceil(high.y));
            if (domain.width > 64 || domain.height > 64) return "UV span exceeds 64 tiles";
            if (domain != new Rect(0, 0, 1, 1) && groups.Any(g => g < 0))
                return "normalizing tiled UVs would affect unselected material slots";
            return null;
        }

        internal static void ValidateOmittedInputs(BuildContext context)
        {
            if (!context.GetState<MaterialAtlasState>().Liveness.HasSurvivingInputs) return;
            using var lease = OptimizationSession.Acquire(context);
            var controllers = lease.Services.ControllerContext.Controllers
                .Where(e => !(e.Key is UnityEngine.Object owner) || owner != null).ToDictionary(e => e.Key, e => e.Value);
            var policy = ParameterPolicyPass.Resolve(context, controllers);
            if (policy.Uncertain) throw new InvalidOperationException("Cannot validate omitted atlas inputs: parameter preservation mappings became uncertain.");
            ValidateOmittedInputs(context, controllers, lease.Services.ObjectPathRemapper.GetVirtualToRealPathMap(), policy.Preserved);
        }

        internal static void ValidateOmittedInputs(BuildContext context, IDictionary<object, VirtualAnimatorController> controllers,
            IReadOnlyDictionary<string, string> paths, IEnumerable<string> preserved)
        {
            var liveness = context.GetState<MaterialAtlasState>().Liveness;
            if (!liveness.HasSurvivingInputs) return;
            liveness.Validate(context.GetState<ObjectOptimizationState>(),
                AvatarAnimationIndex.Create(context.AvatarRootObject, controllers, paths, preserved),
                context.GetState<OptimizationAnalysis>().Shaders);
        }
    }
}
