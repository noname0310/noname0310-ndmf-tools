using System.Collections.Generic;
using nadena.dev.ndmf;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;
#if MFD_MA
using nadena.dev.modular_avatar.core;
#endif

namespace Noname.AvatarTools.Editor
{
    // A section toggle can split an existing skin slot into a visible and a
    // switchable copy. Track the palette across the generator boundary, even
    // when subdivision is off. Never fold an authored joint just because its
    // current pose coincides with its parent.
    internal sealed class ContactSkinBindings
    {
        private readonly Dictionary<SMR, Transform[]> original = new();
        private readonly Dictionary<SMR, Transform[]> resolved = new();
        private readonly Dictionary<Transform, Transform> correspondences = new();

        internal void CaptureRig(Transform root, ContactDeformation[] profiles)
        {
            ContactBoneMap map = null;
            var seen = new HashSet<SMR>();
            foreach (var c in profiles)
            {
                if (!c.enabled || !c.FilterContactByBoneWeights ||
                    NormalFieldOffsetPlugin.IsEditorOnly(c.transform)) continue;
                foreach (var r in c.AllInnerMeshes()) Record(r);
                foreach (var r in c.OuterMeshes) Record(r);
            }

            void Record(SMR r)
            {
                if (r == null || !seen.Add(r) || !r.transform.IsChildOf(root)) return;
                map ??= new ContactBoneMap(root, null);
                foreach (var bone in r.bones)
                {
                    if (bone == null || !bone.IsChildOf(root)) continue;
                    var target = map.Resolve(bone);
                    if (target != null && target != bone && target.IsChildOf(root))
                        correspondences[bone] = target;
                }
            }
        }

        internal Transform Correspondence(Transform bone) =>
            bone != null && correspondences.TryGetValue(bone, out var target) && target != null &&
            target.root == bone.root ? target : null;

        internal void Capture(ContactGroup group)
        {
            foreach (var r in group.Inner) Remember(r);
            foreach (var r in group.Owners.Keys) Remember(r);
            foreach (var r in group.FollowerSources.Keys) Remember(r);

            void Remember(SMR r)
            {
                if (r != null && r.sharedMesh != null && !original.ContainsKey(r))
                    original.Add(r, r.bones);
            }
        }

        // Only use a generated slot for sampling if it duplicates the original
        // bind pose and follows that exact joint through neutral transforms.
        // The original slot can be unused after the split.
        internal Transform[] Aliases(SMR r)
        {
            if (!original.TryGetValue(r, out var before)) return null;
            if (resolved.TryGetValue(r, out var result)) return result;
            var mesh = r.sharedMesh;
            if (mesh != null && mesh.bindposeCount > before.Length)
            {
                var bones = r.bones;
                if (bones.Length == mesh.bindposeCount)
                {
                    var bind = mesh.bindposes;
                    var sources = new Dictionary<Transform, int>();
                    for (int i = 0; i < before.Length; i++)
                        if (before[i] != null && before[i] == bones[i] && !sources.TryAdd(before[i], i) &&
                            sources[before[i]] >= 0 && !bind[i].Equals(bind[sources[before[i]]]))
                            sources[before[i]] = -1;
                    for (int i = before.Length; i < bones.Length; i++)
                    {
                        var t = bones[i];
                        if (t == null || sources.ContainsKey(t)) continue;
                        while (t != null && t.parent != null &&
                               t.localPosition.Equals(Vector3.zero) && t.localRotation.Equals(Quaternion.identity) &&
                               (t.localScale.Equals(Vector3.one) ||
                                t == bones[i] && SkinnedSurface.VisiblePose.Resolve(r, t) == t.parent))
                        {
                            t = t.parent;
                            if (!sources.TryGetValue(t, out int slot)) continue;
                            if (slot >= 0 && bind[i].Equals(bind[slot]))
                                (result ??= new Transform[bones.Length])[i] = t;
                            break;
                        }
                    }
                }
            }
            return resolved[r] = result;
        }
    }

    // Build-local data only. A filter can compact or duplicate vertices between passes.
    // Track rest-space positions rather than assuming the old indices still exist.
    internal sealed class ContactTopology
    {
        internal int Added;
        internal readonly List<ContactEdge> Loops;

        internal ContactTopology(ContactGroup group, Transform root, Dictionary<SMR, SMR> proxies = null)
            : this(group.First, root, proxies)
        {
            for (int i = 1; i < group.Members.Count; i++)
            {
                var loops = new ContactTopology(group.Members[i], root, proxies).Loops;
                if (loops != null)
                    (Loops ??= new List<ContactEdge>()).AddRange(loops);
            }
        }
        private readonly Dictionary<SMR, HashSet<Vector3>> firstLevel = new Dictionary<SMR, HashSet<Vector3>>();

        internal ContactTopology(ContactDeformation c, Transform root, Dictionary<SMR, SMR> proxies = null)
        {
            if (!c.EdgePressure || c.BoundarySelection != ContactEdgeMode.SelectedLoops)
                return;
            Loops = new List<ContactEdge>();
            var seen = new HashSet<SMR>();
            foreach (var pick in c.SelectedLoops)
            {
                var r = pick?.Renderer;
                var surface = ContactGroup.ResolveSurface(r, root, proxies);
                int layer = c.LayerOf(r);
                bool active = layer > 0 ? c.AdditionalLayers[layer - 1].PressureWeightFor(r) > 0 :
                                         c.OuterMeshes.Contains(r) && c.GetOuterWeight(r) > 0;
                if (surface == null || !active || !seen.Add(r) ||
                    r.sharedMesh == null || r.sharedMesh.vertexCount == 0)
                    continue;
                var g = new SurfaceGraph(r);
                var selected = EdgeInfluence.Resolve(g, r, c.SelectedLoops);
                var vertices = g.Mesh.vertices;
                // MA's preview cutter retains the original vertices and rewrites only indices.
                // An earlier offset may already have changed the proxy positions.
                if (surface != r && surface.sharedMesh != null && surface.sharedMesh.vertexCount == vertices.Length)
                    vertices = surface.sharedMesh.vertices;
                int hash = EdgeInfluence.Topology(g.Count, g.Faces);
                foreach (var loop in EdgeInfluence.BoundaryLoops(g))
                    if (loop.Exists(selected.Contains))
                        foreach (int v in loop)
                            Loops.Add(new ContactEdge { Renderer = r, Vertex = v, Topology = hash,
                                                        LocalPoint = vertices[v] });
            }
        }

        internal void Record(SMR renderer, int start, Mesh mesh)
        {
            var positions = mesh.vertices;
            var added = new HashSet<Vector3>();
            for (int i = start; i < positions.Length; i++)
                added.Add(positions[i]);
            firstLevel[renderer] = added;
        }

        internal HashSet<Vector3> FirstLevel(SMR renderer) => firstLevel.TryGetValue(renderer, out var positions)
                                                                  ? positions
                                                                  : null;

        // A cutter must see the original primitive when it tests its corners. Defer just
        // the selected faces until the real cut (or the visibility bones) is available.
        private readonly Dictionary<SMR, bool[]> deferred = new Dictionary<SMR, bool[]>();
        internal bool[] Deferred(SMR renderer) => deferred.TryGetValue(renderer, out var mask) ? mask : null;

        internal void CaptureCuts(Transform root, ContactDeformation c)
        {
#if MFD_MA
            var inputs = new HashSet<SMR>(c.AllInnerMeshes());
            SMR Target(GameObject go)
            {
                if (go == null || !go.TryGetComponent<SMR>(out var r) || !inputs.Contains(r) ||
                    !r.transform.IsChildOf(root) || r.sharedMesh == null)
                    return null;
                return r;
            }
            foreach (var cutter in root.GetComponentsInChildren<ModularAvatarMeshCutter>(true))
            {
                var r = Target(cutter.Object?.Get(cutter));
                // Mesh Cutter can use arbitrary combinations of selectors. Let MA resolve
                // them once, then spend this input's budget on the surviving topology.
                if (r != null)
                    deferred[r] = System.Array.Empty<bool>();
            }
            foreach (var changer in root.GetComponentsInChildren<ModularAvatarShapeChanger>(true))
            {
                if (changer.Shapes == null)
                    continue;
                foreach (var shape in changer.Shapes)
                {
                    if (shape == null || shape.ChangeType != ShapeChangeType.Delete ||
                        string.IsNullOrEmpty(shape.ShapeName))
                        continue;
                    var r = Target(shape.Object?.Get(changer));
                    if (r == null)
                        continue;
                    var mesh = r.sharedMesh;
                    int index = mesh.GetBlendShapeIndex(shape.ShapeName);
                    if (index < 0)
                        continue;
                    if (!deferred.TryGetValue(r, out var mask))
                        deferred[r] = mask = new bool[mesh.vertexCount];
                    if (mask.Length == 0)
                        continue;
                    var delta = new Vector3[mesh.vertexCount];
                    float threshold = changer.Threshold * changer.Threshold;
                    for (int frame = 0; frame < mesh.GetBlendShapeFrameCount(index); frame++)
                    {
                        mesh.GetBlendShapeFrameVertices(index, frame, delta, null, null);
                        for (int v = 0; v < delta.Length; v++)
                            mask[v] |= delta[v].sqrMagnitude > threshold;
                    }
                }
            }
#endif
        }
    }

    internal sealed class ContactPreparation
    {
        internal readonly ContactSkinBindings Bindings = new();
        internal readonly Dictionary<ContactDeformation, ContactTopology> Plans =
            new Dictionary<ContactDeformation, ContactTopology>();

        internal static void Apply(BuildContext context)
        {
            var root = context.AvatarRootTransform;
            foreach (var group in ContactGroup.Collect(root.GetComponentsInChildren<ContactDeformation>(true)))
            {
                context.GetState<ContactPreparation>().Bindings.Capture(group);
                var plan = new ContactTopology(group, root);
                var plans = context.GetState<ContactPreparation>().Plans;
                foreach (var member in group.Members)
                    plans[member] = plan;
                if (group.Budget <= 0)
                    continue;
                // Split the setup pose before per-primitive visibility bones are generated.
                // The post-MA stage can spend the remaining budget on animated contacts.
                plan.CaptureCuts(root, group.First);
                var batch = new ContactBatch(group, root, 0);
                batch.Prepare(plan);
                Commit(context, batch);
            }
        }

        internal static void Commit(BuildContext context, ContactBatch batch)
        {
            foreach (var o in batch.Outputs)
            {
                if (o.Result == null)
                    continue;
                ObjectRegistry.RegisterReplacedObject(o.Source, o.Result);
                context.AssetSaver.SaveAsset(o.Result);
            }
        }
    }
}
