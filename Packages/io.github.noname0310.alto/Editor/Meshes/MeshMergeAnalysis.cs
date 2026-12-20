using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.BlendShapeOptimization;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Meshes
{
    // Design reference: AAO 1.9.20 AutoMergeSkinnedMesh. Independently implemented
    // grouping using the shared animation/reference index; see CREDITS.md.
    internal sealed class MeshMergeCandidate
    {
        internal SkinnedMeshRenderer Renderer;
        internal GameObject Avatar;
        internal ShaderPropertyUsage Shaders;
        internal AvatarAnimationIndex Animations;
        internal readonly HashSet<Material> VertexIdMaterials = new();
        internal readonly Dictionary<Shader, ShaderVertexIdRewriter> VertexIdAdapters = new();
        internal string VertexIdAdapterIssue;
        internal bool VertexIdAdaptersPrepared { get; private set; }
        internal void PrepareVertexIdAdapters()
        {
            if (VertexIdAdaptersPrepared) return;
            VertexIdAdaptersPrepared = true;
            foreach (var shader in VertexIdMaterials.Select(m => m.shader).Distinct())
            {
                if (VertexIdAdapters.ContainsKey(shader)) continue;
                if ((Shaders ??= new ShaderPropertyUsage()).TryVertexIdAdapter(shader, out var adapter, out string issue))
                    VertexIdAdapters.Add(shader, adapter);
                else VertexIdAdapterIssue = issue;
            }
        }
        internal readonly List<ParticleMeshBinding> ParticleBindings = new();
        internal readonly Dictionary<AvatarAnimationIndex.BindingUse, int> MaterialSwaps = new();
        internal IEnumerable<Material> PossibleMaterials => Renderer.sharedMaterials.Concat(MaterialSwaps.Keys
            .SelectMany(u => u.ObjectKeys).Select(k => k.value).OfType<Material>()).Distinct();
        internal HashSet<int> IsolatedMaterialSlots => MaterialSwaps.Values.Concat(ParticleBindings.Select(b => b.MaterialSlot)).ToHashSet();
        internal readonly HashSet<VRCContactReceiver> MaterialContacts = new();
        internal bool NativeFaceInterface;
        internal readonly HashSet<string> NativeFaceShapes = new(StringComparer.Ordinal);
        internal bool Pinned;
        internal readonly HashSet<string> PinReasons = new(StringComparer.Ordinal);
        internal void Pin(string reason) { Pinned = true; PinReasons.Add(reason); }
        internal Bounds Bounds;
        internal string MaskCoverage;
        internal readonly List<MeshAnimationSignal> Visibility = new();
        internal readonly Dictionary<string, MeshAnimationSignal> Properties = new(StringComparer.Ordinal);
        internal MeshAnimationSignal UpdateWhenOffscreen;
        internal EditorCurveBinding? OffscreenGuard;
        internal AvatarAnimationIndex.BindingUse[] Bindings;
        internal readonly HashSet<string> ReservedShapeNames = new(StringComparer.Ordinal);
    }

    internal sealed class MeshAnimationSignal : IEquatable<MeshAnimationSignal>
    {
        internal bool Initial;
        internal string MaskCoverage;
        internal AvatarAnimationIndex.BindingUse[] Writers;
        internal Func<BooleanAnimationEquivalence.Profile> AnalyzeBoolean;
        private BooleanAnimationEquivalence.Profile booleanProfile;
        private bool booleanAnalyzed;
        private BooleanAnimationEquivalence.Profile BooleanProfile
        {
            get
            {
                if (!booleanAnalyzed) { booleanAnalyzed = true; booleanProfile = AnalyzeBoolean?.Invoke(); }
                return booleanProfile;
            }
        }
        internal bool SameVisibility(MeshAnimationSignal other) => Equals(other) || other != null &&
            Initial == other.Initial && MaskCoverage == other.MaskCoverage && BooleanProfile != null &&
            ReferenceEquals(BooleanProfile, other.BooleanProfile);
        internal bool SameWriter(AvatarAnimationIndex.BindingUse a, AvatarAnimationIndex.BindingUse b) =>
            a.Clip == b.Clip && a.Binding.isDiscreteCurve == b.Binding.isDiscreteCurve &&
            SameCurve(a.Curve, b.Curve);
        internal static bool SameCurve(AnimationCurve a, AnimationCurve b) => a != null && b != null &&
            a.preWrapMode == b.preWrapMode && a.postWrapMode == b.postWrapMode && a.keys.SequenceEqual(b.keys);
        public bool Equals(MeshAnimationSignal other) => other != null && Initial == other.Initial && MaskCoverage == other.MaskCoverage &&
            Writers.Length == other.Writers.Length && Writers.All(a => other.Writers.Any(b => SameWriter(a, b)));
        public override bool Equals(object obj) => obj is MeshAnimationSignal other && Equals(other);
        public override int GetHashCode() => Initial.GetHashCode();
    }

    internal static class MeshMergeAnalysis
    {
        internal const string UpdateWhenOffscreenProperty = "m_UpdateWhenOffscreen";

        internal static MeshMergeCandidate Inspect(SkinnedMeshRenderer renderer, GameObject avatar,
            AvatarAnimationIndex animations, AvatarDependencyGraph references, ShaderPropertyUsage shaders, out string reason,
            MeshMergePolicy policy = null, InvariantComponentSettings invariants = null)
        {
            bool makeRigid = renderer != null && policy?.ConvertsRigid(renderer) == true && RigidMeshConversion.Unweighted(renderer.sharedMesh);
            reason = makeRigid ? SkinnedMeshAssembler.ValidateGeometry(renderer, renderer.sharedMesh) : SkinnedMeshAssembler.Validate(renderer);
            if (reason != null) return null;
            var result = new MeshMergeCandidate { Renderer = renderer, Avatar = avatar, Shaders = shaders, Animations = animations, Bounds = StoredBounds(renderer),
                MaskCoverage = MaskCoverage(avatar, renderer.transform, animations, typeof(Renderer)) };
            result.MaterialContacts.UnionWith(ContactOutputs.Writers(avatar, renderer));
            var nativeFace = new NativeFaceTracking(avatar);
            result.NativeFaceInterface = nativeFace.Meshes.Contains(renderer);
            if (result.NativeFaceInterface)
            {
                result.NativeFaceShapes.UnionWith(nativeFace.ShapeNames());
                result.ReservedShapeNames.UnionWith(result.NativeFaceShapes.Where(n => renderer.sharedMesh.GetBlendShapeIndex(n) < 0));
            }
            string Unsupported()
            {
                if (ContactOutputs.Writers(avatar, renderer, animations).Any(c => !ContactOutputs.FixedMaterialConfiguration(c, animations)))
                    return "animated or unresolved Contact material target coverage";
                if (renderer.rootBone == null && policy?.AllowsCoordinates(renderer) != true) return "no explicit root bone";
                if (renderer.updateWhenOffscreen && policy?.ExpandBounds != true) return "per-frame bounds depend on the original skinned vertex set";
                if (renderer.HasPropertyBlock()) return "a material property block requires separate drawing";
                if (renderer.GetComponent<Cloth>() != null) return "cloth simulation owns this mesh";
                if (renderer.GetComponents<Component>().Any(c => c != null && c != renderer && Build.BuildFilterPass.Requires(c, renderer)))
                    return "a component requires this renderer";
                if (renderer.lightProbeUsage != LightProbeUsage.Off || renderer.reflectionProbeUsage != ReflectionProbeUsage.Off)
                    if (renderer.probeAnchor == null) return "implicit probe sampling depends on renderer bounds";
                if (renderer.lightProbeUsage == LightProbeUsage.UseProxyVolume && renderer.lightProbeProxyVolumeOverride == null)
                    return "implicit light probe proxy volume";
                if (renderer.lightmapIndex >= 0 || renderer.realtimeLightmapIndex >= 0) return "lightmapped renderer";
                if (references.ReferenceOwners.TryGetValue(renderer, out var readers))
                {
                    var supportedParticles = new HashSet<ParticleSystem>();
                    foreach (var particles in readers.OfType<ParticleSystem>())
                        if (ParticleMeshBinding.TryCapture(particles, renderer, animations, out var binding))
                        { result.ParticleBindings.Add(binding); supportedParticles.Add(particles); }
                    var unsupportedReaders = readers.Where(r => !(r is VRCAvatarDescriptor) && !(r is VRCContactReceiver) &&
                        (!(r is ParticleSystem particles) || !supportedParticles.Contains(particles))).ToArray();
                    if (unsupportedReaders.Length != 0) return "renderer readers: " + string.Join(", ",
                        unsupportedReaders.Select(r => r.GetType().Name + " on '" + r.name + "'"));
                    if (readers.OfType<VRCAvatarDescriptor>().Any(d => !result.NativeFaceInterface ||
                        d.VisemeSkinnedMesh == renderer || d.customEyeLookSettings.eyelidsSkinnedMesh == renderer)) result.Pin("Descriptor renderer reference");
                    foreach (var descriptor in readers.OfType<VRCAvatarDescriptor>())
                    {
                        if (descriptor.VisemeSkinnedMesh == renderer)
                            foreach (var name in (descriptor.VisemeBlendShapes ?? Array.Empty<string>()).Append(descriptor.MouthOpenBlendShapeName))
                                if (!string.IsNullOrEmpty(name) && renderer.sharedMesh.GetBlendShapeIndex(name) < 0) result.ReservedShapeNames.Add(name);
                        if (descriptor.customEyeLookSettings.eyelidsSkinnedMesh == renderer &&
                            (descriptor.customEyeLookSettings.eyelidsBlendshapes ?? Array.Empty<int>()).Any(i => i >= renderer.sharedMesh.blendShapeCount && i >= 0))
                            return "invalid Descriptor eyelid indices could become valid after appending morphs";
                    }
                }
                // External MMD clips address the original morph names. Keep this renderer
                // as the destination; two independent external interfaces do not merge.
                var mesh = renderer.sharedMesh;
                var externalNames = Enumerable.Range(0, mesh.blendShapeCount).Select(mesh.GetBlendShapeName).Where(MmdMorphNames.All.Contains).ToArray();
                if (externalNames.Length > 0) result.Pin("MMD names: " + string.Join(", ", externalNames.Take(5)));
                result.Bindings = animations.ForObject(renderer).ToArray();
                foreach (var use in result.Bindings)
                {
                    if (!use.Complete || use.Targets.Length != 1 || use.Objects().Count() != 1) return "ambiguous renderer animation binding";
                    bool shape = use.Binding.propertyName.StartsWith("blendShape.", StringComparison.Ordinal);
                    if (use.Immutable)
                    {
                        if (!shape) return "immutable renderer animation";
                        result.Pin("immutable animation: " + use.Clip.Name + " / " + use.Binding.propertyName);
                    }
                    if (use.Binding.isPPtrCurve)
                    {
                        if (!Build.MaterialFilterPass.TrySlot(use.Binding.propertyName, out int slot) || slot >= renderer.sharedMaterials.Length ||
                            use.ObjectKeys == null || use.ObjectKeys.Length == 0 || use.ObjectKeys.Any(k => !MotionAnalysis.Finite(k.time) || k.value != null && !(k.value is Material)))
                            return "unverified material-slot animation: " + use.Binding.propertyName;
                        result.MaterialSwaps.Add(use, slot);
                    }
                    if (!use.Binding.isPPtrCurve && !shape && use.Binding.propertyName != "m_Enabled" &&
                        use.Binding.propertyName != UpdateWhenOffscreenProperty &&
                        !use.Binding.propertyName.StartsWith("material.", StringComparison.Ordinal))
                    {
                        // Build tools may leave dummy bindings after consuming an output.
                        // Verify absence against both serialization and Unity's native
                        // binding lookup, without recognizing any tool-specific prefix.
                        using var serialized = new SerializedObject(renderer);
                        var localBinding = use.Binding; localBinding.path = "";
                        if (serialized.FindProperty(use.Binding.propertyName) != null ||
                            AnimationUtility.GetFloatValue(renderer.gameObject, localBinding, out _))
                            return "unsupported renderer animation: " + use.Binding.propertyName;
                    }
                    if (!use.Immutable && (use.Roots.Length != 1 || use.Roots[0] != avatar.transform))
                        return "renderer animation has a relative or shared controller root";
                    // Reserve missing names on the destination so appended morphs cannot
                    // activate a formerly dead track. A mutable source track can instead
                    // be removed when its renderer is merged. Mesh swaps and external
                    // renderer readers are rejected above; immutable clips still pin paths.
                    if (shape && mesh.GetBlendShapeIndex(use.Binding.propertyName.Substring("blendShape.".Length)) < 0)
                    {
                        result.ReservedShapeNames.Add(use.Binding.propertyName.Substring("blendShape.".Length));
                    }
                }
                string shaderIssue = ShaderIssue(result.PossibleMaterials, shaders, addSkinning: makeRigid,
                    allowCoordinateSpaceChanges: policy?.AllowsCoordinates(renderer) == true,
                    allowTransparentSortingChanges: policy?.AllowsTransparentSorting(renderer) == true, target: policy?.Target,
                    renderer: renderer, animations: animations,
                    allowShaderIndexChanges: policy?.AllowsShaderIndexChanges(renderer) == true,
                    preserveVertexIds: policy?.PreserveVertexIds == true, vertexIdMaterials: result.VertexIdMaterials);
                if (shaderIssue != null) return shaderIssue;
                var offscreenWriters = result.Bindings.Where(u => u.Binding.propertyName == UpdateWhenOffscreenProperty).ToArray();
                if (offscreenWriters.Any(u => u.Curve == null)) return "unverified offscreen-update animation";
                if (offscreenWriters.Length > 0)
                {
                    invariants ??= new InvariantComponentSettings(animations,
                        animations.Reachability, animations.ControllerEntries);
                    // Equality with the serialized setting permits a merge. A write
                    // forcing fixed bounds still has to survive on the merged skin:
                    // VRChat can enable dynamic bounds after the avatar is loaded.
                    if (invariants.IsConstantProperty(renderer, UpdateWhenOffscreenProperty))
                    {
                        if (renderer.updateWhenOffscreen)
                            offscreenWriters = Array.Empty<AvatarAnimationIndex.BindingUse>();
                        else if (offscreenWriters.All(w => MotionAnalysis.Constant(w.Curve, out float value) && value == 0))
                        {
                            result.OffscreenGuard = offscreenWriters[0].Binding;
                            offscreenWriters = Array.Empty<AvatarAnimationIndex.BindingUse>();
                        }
                        // A value proved only through weighting or reachability
                        // must keep its full writer signature.
                    }
                    else if (policy?.ExpandBounds != true)
                        return "animated per-frame bounds depend on the original skinned vertex set";
                }
                result.UpdateWhenOffscreen = new MeshAnimationSignal { Initial = renderer.updateWhenOffscreen, Writers = offscreenWriters };
                var visibilityIssue = CollectVisibility(result.Visibility, renderer, animations);
                if (visibilityIssue != null) return visibilityIssue;
                foreach (var group in result.Bindings.Where(u => u.Binding.propertyName.StartsWith("material.", StringComparison.Ordinal))
                    .GroupBy(u => u.Binding.propertyName))
                    result.Properties.Add(group.Key, new MeshAnimationSignal { Writers = group.ToArray() });
                return null;
            }
            reason = Unsupported();
            return reason == null ? result : null;
        }

        internal static string ShaderIssue(IEnumerable<Material> materials, ShaderPropertyUsage shaders, bool addSkinning = false,
            bool allowCoordinateSpaceChanges = false, bool allowTransparentSortingChanges = false, BuildTarget? target = null,
            Renderer renderer = null, AvatarAnimationIndex animations = null, bool allowShaderIndexChanges = false,
            bool preserveVertexIds = false, ISet<Material> vertexIdMaterials = null)
        {
            foreach (var material in materials.Distinct())
            {
                if (material == null || material.shader == null) return "missing material or shader";
                if (material.renderQueue > 2500 && !allowTransparentSortingChanges) return "transparent sorting requires separate renderers (Allow Transparent Sorting Changes is off)";
                if (!allowCoordinateSpaceChanges && !string.Equals(material.GetTag("DisableBatching", false, "False"), "False", StringComparison.OrdinalIgnoreCase))
                    return "shader disables batching";
                string issue = allowShaderIndexChanges ? null : shaders.MeshInputs.Issue(material, renderer, animations, addSkinning, target);
                if (issue != null && preserveVertexIds && !addSkinning && renderer is SkinnedMeshRenderer skinned &&
                    shaders.MeshInputs.Issue(material, renderer, animations, ShaderInputQuery.OtherMeshIndices, target) == null)
                {
                    if (Enumerable.Range(0, skinned.sharedMesh.subMeshCount).Any(s => skinned.sharedMesh.GetBaseVertex(s) != 0))
                        return "vertex-ID preservation requires a verified submesh base-vertex contract";
                    vertexIdMaterials?.Add(material); issue = null;
                }
                if (issue != null) return issue;
            }
            return null;
        }

        // Shared with the material planner. Ancestor visibility and the renderer
        // enabled track are the same conjunction regardless of mesh eligibility.
        internal static string CollectVisibility(List<MeshAnimationSignal> signals, Renderer renderer,
            AvatarAnimationIndex animations)
        {
            var avatar = animations.Avatar;
            for (var t = renderer.transform; t != null; t = t.parent)
            {
                var issue = AddVisibility(signals, t.gameObject, "m_IsActive", t.gameObject.activeSelf, avatar, animations);
                if (issue != null) return issue;
                if (t == avatar.transform)
                    return AddVisibility(signals, renderer, "m_Enabled", renderer.enabled, avatar, animations);
            }
            return "renderer outside avatar";
        }

        private static string AddVisibility(List<MeshAnimationSignal> signals, Object obj, string property, bool initial, GameObject avatar, AvatarAnimationIndex animations)
        {
            var writers = animations.ForObject(obj).Where(u => u.Binding.propertyName == property).ToArray();
            // A shared clip evaluated by independent Animator roots can carry the
            // same curve with different weights or states at each resolved target.
            if (writers.Any(u => !u.Complete || u.Targets.Length != 1 || u.Objects().Count() != 1 ||
                u.Immutable || u.Curve == null)) return "unverified activation animation";
            if (initial && writers.Length == 0) return null;
            var transform = obj is GameObject gameObject ? gameObject.transform : ((Component)obj).transform;
            var signal = new MeshAnimationSignal { Initial = initial, Writers = writers,
                AnalyzeBoolean = writers.Length == 0 ? null : () => animations.BooleanSignals.For(obj, property),
                MaskCoverage = writers.Length == 0 ? null : MaskCoverage(avatar, transform, animations,
                    obj is GameObject ? typeof(GameObject) : typeof(Renderer)) };
            if (!signals.Any(s => s.SameVisibility(signal))) signals.Add(signal);
            return null;
        }

        internal static bool Compatible(MeshMergeCandidate a, MeshMergeCandidate b, MeshMergePolicy policy = null)
            => Incompatibility(a, b, policy) == null;

        internal static string Incompatibility(MeshMergeCandidate a, MeshMergeCandidate b, MeshMergePolicy policy = null,
            bool compareMaterialAnimations = true, MeshMergePlanning planning = null)
        {
            var x = a.Renderer; var y = b.Renderer;
            if ((a.ParticleBindings.Count != 0 || b.ParticleBindings.Count != 0) &&
                (policy?.RendererFramesMatch(x, y) != true ||
                 Math.Sign(MeshMergePolicy.CoordinateRoot(x).localToWorldMatrix.determinant) != Math.Sign(MeshMergePolicy.CoordinateRoot(y).localToWorldMatrix.determinant)))
                return "particle surface readers require identical renderer frames and triangle winding";
            if (a.ParticleBindings.Count != 0 && b.ParticleBindings.Count != 0)
            {
                if (policy?.PreserveParticleRandomSequence == true)
                {
                    if (!policy.ExactCoordinatesMatch(x, y))
                        return "preserving particle random sequences requires independent root-bone frames";
                }
                else if (policy?.ParticleDistributionsMatch(x, y) != true)
                    return "particle emission distributions have unverified relative scale";
            }
            foreach (var contact in a.MaterialContacts.Union(b.MaterialContacts))
                if (a.MaterialContacts.Contains(contact) != b.MaterialContacts.Contains(contact) &&
                    (ContactOutputs.MaterialReads(contact, x, a.Shaders ?? new ShaderPropertyUsage(), a.Animations) ||
                     ContactOutputs.MaterialReads(contact, y, b.Shaders ?? new ShaderPropertyUsage(), b.Animations)))
                    return "different observable Material Contact writers";
            foreach (string name in a.NativeFaceShapes.Intersect(b.NativeFaceShapes))
            {
                int first = x.sharedMesh.GetBlendShapeIndex(name), second = y.sharedMesh.GetBlendShapeIndex(name);
                if (first < 0 || second < 0) continue;
                if (x.GetBlendShapeWeight(first) != y.GetBlendShapeWeight(second)) return "different native face morph defaults";
                var firstWriters = a.Bindings.Where(u => u.Binding.propertyName == "blendShape." + name).ToArray();
                var secondWriters = b.Bindings.Where(u => u.Binding.propertyName == "blendShape." + name).ToArray();
                if (firstWriters.Length != secondWriters.Length || firstWriters.Any(u => !secondWriters.Any(v =>
                    u.Clip == v.Clip && u.Binding.isDiscreteCurve == v.Binding.isDiscreteCurve && MeshAnimationSignal.SameCurve(u.Curve, v.Curve))))
                    return "independent Animator writers of a shared native face morph";
                foreach (var pair in new[] { (Mesh: x.sharedMesh, Shape: first), (Mesh: y.sharedMesh, Shape: second) })
                    if (pair.Mesh.GetBlendShapeFrameCount(pair.Shape) == 0 || Enumerable.Range(0, pair.Mesh.GetBlendShapeFrameCount(pair.Shape))
                        .Any(f => !MotionAnalysis.Finite(pair.Mesh.GetBlendShapeFrameWeight(pair.Shape, f)) || pair.Mesh.GetBlendShapeFrameWeight(pair.Shape, f) <= 0))
                        return "unsupported shared native face morph interpolation";
                if (FaceMorphExtrapolation(x.sharedMesh, first) != FaceMorphExtrapolation(y.sharedMesh, second))
                    return "different shared native face morph extrapolation ranges";
            }
            if (a.Pinned && b.Pinned) return "independent external morph interfaces";
            if (a.MaskCoverage != b.MaskCoverage) return "different Animator mask coverage";
            if (!SameVisibility(a, b)) return "different activation or enabled signals";
            if (!a.UpdateWhenOffscreen.Equals(b.UpdateWhenOffscreen)) return "different offscreen-update animation signals";
            if (a.OffscreenGuard is EditorCurveBinding firstGuard && b.OffscreenGuard is EditorCurveBinding secondGuard &&
                (firstGuard.type != secondGuard.type || firstGuard.isDiscreteCurve != secondGuard.isDiscreteCurve))
                return "different offscreen-update guard binding types";
            if (!(policy?.CoordinatesMatch(a, b) ?? MeshMergePolicy.CoordinateRoot(x) == MeshMergePolicy.CoordinateRoot(y)))
                return "different coordinate systems or independent animated scale signs";
            if (policy?.ExpandBounds != true && !a.Bounds.Equals(b.Bounds)) return "different bounds with expansion disabled";
            if (x.sharedMesh.HasVertexAttribute(VertexAttribute.Normal) != y.sharedMesh.HasVertexAttribute(VertexAttribute.Normal)) return "different normal attribute presence";
            if (x.gameObject.layer != y.gameObject.layer || x.renderingLayerMask != y.renderingLayerMask) return "different rendering layers";
            if (x.shadowCastingMode != y.shadowCastingMode || x.receiveShadows != y.receiveShadows || x.staticShadowCaster != y.staticShadowCaster)
                return "different shadow settings";
            if (x.lightProbeUsage != y.lightProbeUsage || x.reflectionProbeUsage != y.reflectionProbeUsage ||
                x.lightProbeUsage == LightProbeUsage.UseProxyVolume && x.lightProbeProxyVolumeOverride != y.lightProbeProxyVolumeOverride)
                return "different probe modes or proxy volumes";
            if (!(policy?.ProbeAnchorsMatch(x, y) ?? (x.probeAnchor == y.probeAnchor ||
                !MeshMergePolicy.UsesProbeAnchor(x) && !MeshMergePolicy.UsesProbeAnchor(y)))) return "different lighting anchors";
            if (x.allowOcclusionWhenDynamic != y.allowOcclusionWhenDynamic || x.updateWhenOffscreen != y.updateWhenOffscreen || x.forceRenderingOff != y.forceRenderingOff)
                return "different dynamic culling settings";
            if (x.quality != y.quality) return "different skinning quality";
            if (x.skinnedMotionVectors != y.skinnedMotionVectors || x.motionVectorGenerationMode != y.motionVectorGenerationMode) return "different motion-vector settings";
            if (x.sortingLayerID != y.sortingLayerID || x.sortingOrder != y.sortingOrder || x.rendererPriority != y.rendererPriority) return "different sorting settings";
            // Compatibility is a conjunction. A renderer-level incompatibility
            // already excludes the pair, without preparing unused shader adapters
            // or proving material-animation interference for that pair.
            if (a.VertexIdMaterials.Count != 0 && b.VertexIdMaterials.Count != 0)
            {
                a.PrepareVertexIdAdapters(); b.PrepareVertexIdAdapters();
                if (a.VertexIdAdapterIssue != null && b.VertexIdAdapterIssue != null)
                    return "multiple vertex-ID inputs require an unsupported shader source adapter";
            }
            if (compareMaterialAnimations)
            {
                string materialIssue = (planning?.Plan(new[] { a, b }) ?? MeshMaterialAnimationPlan.Create(new[] { a, b }, policy)).Issue;
                if (materialIssue != null) return materialIssue;
            }
            return null;
        }

        internal static bool HasMergeableMaterialSlots(IEnumerable<MeshMergeCandidate> group, bool reorder)
        {
            var seen = new HashSet<Material>(); Material previous = null;
            foreach (var candidate in group)
            {
                var isolated = candidate.IsolatedMaterialSlots;
                var materials = candidate.Renderer.sharedMaterials;
                for (int slot = 0; slot < materials.Length; slot++)
                {
                    var material = materials[slot];
                    if (isolated.Contains(slot) || material == null) { previous = null; continue; }
                    if (reorder ? !seen.Add(material) : previous == material) return true;
                    previous = material;
                }
            }
            return false;
        }

        internal static (float Previous, float Last) FaceMorphExtrapolation(Mesh mesh, int shape)
        {
            int count = mesh.GetBlendShapeFrameCount(shape);
            return (count > 1 ? mesh.GetBlendShapeFrameWeight(shape, count - 2) : 0,
                mesh.GetBlendShapeFrameWeight(shape, count - 1));
        }

        internal static bool SameVisibility(MeshMergeCandidate a, MeshMergeCandidate b, bool semantic = true) =>
            SameActivation(a.Visibility, b.Visibility, semantic);

        internal static bool SameActivation(List<MeshAnimationSignal> a, List<MeshAnimationSignal> b, bool semantic = true)
        {
            bool Matches(MeshAnimationSignal s, MeshAnimationSignal t) => semantic ? s.SameVisibility(t) : s.Equals(t);
            // Activation is a conjunction of ancestor and renderer signals. Check
            // both directions: the union of two conservative proof methods need
            // not discover every transitive equality between representatives.
            return a.All(s => b.Any(t => Matches(s, t))) && b.All(t => a.Any(s => Matches(s, t)));
        }

        internal static Bounds StoredBounds(SkinnedMeshRenderer renderer)
        {
            // With updateWhenOffscreen enabled, localBounds may return the current posed
            // bounds. Group by the serialized culling volume, not this frame's geometry.
            using var serialized = new SerializedObject(renderer);
            var property = serialized.FindProperty("m_AABB");
            return property != null && property.propertyType == SerializedPropertyType.Bounds ? property.boundsValue : renderer.localBounds;
        }

        internal static string MaskCoverage(GameObject avatar, Transform target, AvatarAnimationIndex animations, Type bindingType)
        {
            var profiles = new List<string>();
            foreach (var entry in animations.ControllerEntries)
            {
                // Transform-only controllers cannot filter renderer curves supplied by
                // another controller. Keep every mask within a relevant controller:
                // Write Defaults can affect bindings absent from the current layer.
                if (!animations.MayAnimateType(entry.Value, bindingType)) continue;
                var owner = AnimatorBindingRoot.For(avatar, entry.Key).Root;
                foreach (var mask in entry.Value.Layers.Select(l => l.AvatarMask).Where(m => m != null).Distinct())
                {
                    if (!target.IsChildOf(owner)) { profiles.Add("outside"); continue; }
                    Transform nearest = null; float weight = 0; bool ambiguous = false;
                    foreach (var element in mask.Elements)
                    {
                        var resolved = AnimationUsage.Resolve(avatar.transform, owner, element.Key, animations.Paths);
                        foreach (var ancestor in resolved.Where(target.IsChildOf))
                        {
                            ambiguous |= resolved.Count != 1;
                            if (nearest == null || ancestor.IsChildOf(nearest)) { nearest = ancestor; weight = element.Value; }
                        }
                    }
                    // Equal resolved weights in every layer have identical filtering,
                    // even when inherited from different ancestors. Ambiguous paths
                    // never make two different targets equivalent.
                    profiles.Add(ambiguous ? "ambiguous:" + target.GetInstanceID() : nearest == null ? "absent" :
                        weight.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            return string.Join(";", profiles);
        }

        internal static List<List<MeshMergeCandidate>> Group(IEnumerable<MeshMergeCandidate> candidates, bool mergeRenderers, MeshMergePolicy policy = null,
            MeshMergePlanning planning = null)
        {
            planning ??= new MeshMergePlanning(policy);
            var groups = new List<List<MeshMergeCandidate>>();
            // Pin the external interface first. Its morph names, indices and object remain.
            foreach (var candidate in candidates.OrderByDescending(c => c.Pinned))
            {
                // Property defaults belong to the retained renderer, not each
                // arbitrary pair of sources. Validate one complete output contract
                // after checking the pairwise structural/visibility constraints.
                var group = mergeRenderers ? groups.FirstOrDefault(g =>
                    g.All(c => planning.Incompatibility(c, candidate, materialAnimations: false) == null) &&
                    planning.Plan(g.Append(candidate).ToArray()).Issue == null) : null;
                if (group == null) groups.Add(group = new());
                group.Add(candidate);
            }
            return groups;
        }

        // SameActivation cannot match an empty set of signals with a
        // nonempty one. Track both sets conservatively. A pending static
        // merge cannot provide a destination for a toggled renderer, or
        // vice versa. Never use an initial on/off value as proof of this.
        internal struct PendingVisibility
        {
            private bool unconditional, conditional;

            internal void Record(MeshMergeCandidate member)
            {
                if (member.Visibility.Count == 0) unconditional = true;
                else conditional = true;
            }

            internal bool NeedsAnotherRound(MeshMergeCandidate member) =>
                member.Visibility.Count == 0 ? unconditional : conditional;
        }

        // A pinned destination may gain readers on the next assembly round
        // once its inputs share the destination's coordinate frame.
        internal static List<List<MeshMergeCandidate>> AlternativeDestinations(
            IEnumerable<List<MeshMergeCandidate>> partitions, MeshMergePolicy policy, MeshMergePlanning planning,
            PendingVisibility pending = default)
        {
            var groups = new List<List<MeshMergeCandidate>>();
            foreach (var group in partitions)
                if (group.Count == 1 && !pending.NeedsAnotherRound(group[0]) &&
                    !group[0].Pinned && policy.ReordersSlots(group[0].Renderer))
                    groups.Add(new List<MeshMergeCandidate>(group));
            for (int i = 0; i < groups.Count - 1; i++)
            {
                var first = groups[i];
                for (int j = i + 1; j < groups.Count; j++)
                {
                    var second = groups[j];
                    if (!first.All(a => second.All(b =>
                        planning.Incompatibility(a, b, materialAnimations: false) == null))) continue;

                    var members = first.Concat(second).ToArray();
                    var plan = planning.Plan(members);
                    // Changing the primary material can change type, implicit
                    // channels and defaults. Recheck the whole group, not
                    // just the pair that originally failed to merge.
                    for (int k = 1; k < members.Length && plan.DestinationDependent; k++)
                    {
                        var candidate = members[k];
                        Array.Copy(members, 0, members, 1, k);
                        members[0] = candidate;
                        plan = planning.Plan(members);
                        if (plan.Issue == null) break;
                        Array.Copy(members, 1, members, 0, k);
                        members[k] = candidate;
                    }
                    if (plan.Issue != null) continue;
                    first.Clear();
                    first.AddRange(members);
                    groups.RemoveAt(j--);
                }
            }
            groups.RemoveAll(group => group.Count == 1);
            return groups;
        }
    }
}
