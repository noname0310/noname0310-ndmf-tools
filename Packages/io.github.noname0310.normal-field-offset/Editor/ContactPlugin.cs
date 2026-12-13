using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using nadena.dev.ndmf.preview;
using UnityEngine;
using Object = UnityEngine.Object;
using SMR = UnityEngine.SkinnedMeshRenderer;

[assembly:ExportsPlugin(typeof(Noname.AvatarTools.Editor.ContactPlugin))]
namespace Noname.AvatarTools.Editor
{
    [RunsOnAllPlatforms]
    public sealed class ContactPlugin : Plugin<ContactPlugin>
    {
        public override string QualifiedName => "noname.mesh-field-deformers.contact";
        public override string DisplayName => "Mesh Field Deformers";

        protected override void Configure()
        {
            InPhase(BuildPhase.Transforming)
                .AfterPlugin("noname.normal-field-offset")
                .AfterPlugin("nadena.dev.modular-avatar")
                .WithRequiredExtension(typeof(AnimatorServicesContext),
                                       s => s.Run("Fit clothing and solve surface contact", Apply)
                                                .PreviewingWith(new ContactPreviewFilter()));
        }

        internal static void Apply(BuildContext context)
        {
            int serial = 0;
            var inputs = context.AvatarRootObject.GetComponentsInChildren<ContactDeformation>(true);
            foreach (var group in ContactGroup.Collect(inputs))
            {
                var c = group.First;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var batch = new ContactBatch(group, context.AvatarRootTransform, serial++,
                                             context.Extension<AnimatorServicesContext>());
                context.GetState<ContactPreparation>().Plans.TryGetValue(c, out batch.Prepared);
                batch.Run();
                ContactPreparation.Commit(context, batch);
                Debug.Log(
                    $"[Mesh Field Deformers] {c.name}, {group.Members.Count} profiles, {batch.Poses} poses, {batch.Shapes} corrective shapes, {batch.TrianglesAdded} extra triangles, {batch.MaxResidual*1000:F3} mm max contact residual, {watch.ElapsedMilliseconds} ms.",
                    c);
            }
            foreach (var c in inputs)
            {
                Object.DestroyImmediate(c);
            }
        }
    }

    internal sealed class ContactPreviewFilter : IRenderFilter
    {
        private static readonly TogglablePreviewNode Toggle =
            TogglablePreviewNode.Create(() => "Contact Deformation", "noname.contact-deformation/preview", true);
        private static readonly TogglablePreviewNode VertexTextures = TogglablePreviewNode.Create(
            () => "Contact Deformation · Vertex data textures", "noname.contact-deformation/vertex-textures");
        public bool StrictRenderGroup => true;
        public bool IsEnabled(ComputeContext context) => context.Observe(Toggle.IsEnabled);

        public IEnumerable<TogglablePreviewNode> GetPreviewControlNodes()
        {
            yield return Toggle;
            yield return VertexTextures;
        }

        private static void Observe(ComputeContext ctx, Transform t, HashSet<Transform> visited)
        {
            if (t == null || visited.Contains(t))
                return;
            foreach (var ancestor in ctx.ObservePath(t))
            {
                if (!visited.Add(ancestor))
                    break;
                ctx.Observe(ancestor, a => a.localToWorldMatrix);
                ctx.Observe(ancestor.gameObject, o => (o.activeSelf, o.tag));
            }
        }

        private static void ObserveTags(ComputeContext context, Transform t, HashSet<Transform> seen)
        {
            if (t == null || seen.Contains(t))
                return;
            foreach (var ancestor in context.ObservePath(t))
            {
                if (!seen.Add(ancestor))
                    break;
                context.Observe(ancestor.gameObject, o => o.tag);
            }
        }

        public ImmutableList<RenderGroup> GetTargetGroups(ComputeContext context)
        {
            var groups = ImmutableList.CreateBuilder<RenderGroup>();
            var seen = new HashSet<Transform>();
            foreach (var root in context.GetAvatarRoots())
            {
                var inputs = new HashSet<Renderer>();
                var active = new List<ContactDeformation>();
                foreach (var c in context.GetComponentsInChildren<ContactDeformation>(root, true))
                {
                    // Slider edits affect the solve, but not the renderer group.
                    ObserveTags(context, c.transform, seen);
                    if (!context.Observe(c, x => x.enabled) || NormalFieldOffsetPlugin.IsEditorOnly(c.transform))
                        continue;
                    var inner = context.Observe(c, x => x.InnerMeshes.ToArray(), (a, b) => a.SequenceEqual(b));
                    var outer = context.Observe(c, x => x.OuterMeshes.ToArray(), (a, b) => a.SequenceEqual(b));
                    foreach (var r in inner.Concat(outer))
                        if (r != null)
                            ObserveTags(context, r.transform, seen);
                    bool Valid(SMR r) => r != null && r.transform.IsChildOf(root.transform) &&
                                         !NormalFieldOffsetPlugin.IsEditorOnly(r.transform);
                    if (!inner.Any(Valid) || !outer.Any(Valid) || inner.Where(Valid).Intersect(outer).Any())
                        continue;
                    active.Add(c);
                    foreach (var r in inner.Concat(outer).Where(Valid))
                        inputs.Add(r);
                }
                if (active.Count > 0)
                    groups.Add(RenderGroup.For(inputs).WithData(active.ToArray(), (a, b) => a.SequenceEqual(b)));
            }
            return groups.ToImmutable();
        }

        public Task<IRenderFilterNode> Instantiate(RenderGroup group, IEnumerable<(Renderer, Renderer)> proxyPairs,
                                                   ComputeContext context)
        {
            var map = proxyPairs.ToDictionary(k => (SMR)k.Item1, v => (SMR)v.Item2);
            var node = new Node();
            try
            {
                var transforms = new HashSet<Transform>();
                foreach (var r in map.Keys)
                {
                    context.Observe(r);
                    if (r.sharedMesh != null)
                        context.Observe(r.sharedMesh);
                    transforms.Add(r.transform);
                    foreach (var bone in r.bones)
                        if (bone != null)
                            transforms.Add(bone);
                }
                var visited = new HashSet<Transform>();
                foreach (var t in transforms)
                    Observe(context, t, visited);
                var settings = group.GetData<ContactDeformation[]>();
                foreach (var c in settings)
                {
                    context.Observe(c);
                    Observe(context, c.Direction, visited);
                    foreach (var mask in c.Masks)
                    {
                        if (mask == null)
                            continue;
                        Observe(context, mask.Center, visited);
                        if (mask.Mask != null)
                            context.Observe(mask.Mask);
                    }
                }
                var batches = ContactGroup.Collect(settings);
                foreach (var shared in batches)
                {
                    var root = context.GetAvatarRoot(shared.First.gameObject);
                    if (root == null)
                        continue;
                    var animator = context.GetComponent<Animator>(root);
                    if (animator != null)
                        context.Observe(animator);
                    var batch = new ContactBatch(shared, root.transform, 0, null, map, context);
                    // A downstream contact solve on the same renderer would invalidate
                    // a frozen response. Only stage independent preview groups.
                    if (shared.Members.All(x => x.Visualization == ContactPreview.Deformed) &&
                        batches.All(other => other == shared || !batch.Outputs.Any(o => other.Touches(o.Original))))
                        batch.Drag = node.CreateDrag(shared);
                    batch.Run();
                    batch.Drag?.Register();
                    foreach (var o in batch.Outputs)
                        if (o.Result != null || batch.Drag != null)
                            node.Track(o, o.Heatmap);
                }
                if (context.Observe(VertexTextures.IsEnabled))
                    node.PrepareTextures(context);
                return Task.FromResult<IRenderFilterNode>(node);
            }
            catch
            {
                node.Dispose();
                throw;
            }
        }

        private sealed class Node : IRenderFilterNode
        {
            private readonly List<SurfaceOutput> owned = new List<SurfaceOutput>();
            private readonly Dictionary<Renderer, (SurfaceOutput result, Material[] materials)> applied =
                new Dictionary<Renderer, (SurfaceOutput, Material[])>();
            private Material display;
            private readonly ContactVertexTextures vertexTextures = new();
            internal void PrepareTextures(ComputeContext context) => vertexTextures.Prepare(owned, context);
            private readonly List<ContactDragPreview> drafts = new();

            internal ContactDragPreview CreateDrag(ContactGroup group)
            {
                var drag = new ContactDragPreview(group);
                drafts.Add(drag);
                return drag;
            }

            internal void Track(SurfaceOutput o, bool debug)
            {
                owned.Add(o);
                Material[] mats = null;
                if (debug)
                {
                    var shader = Shader.Find("Hidden/Mesh Field Deformers/Heatmap");
                    if (display == null && shader != null)
                        display = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                    if (display != null)
                        mats = Enumerable.Repeat(display, o.Result.subMeshCount).ToArray();
                }
                applied[o.Original] = (o, mats);
            }

            public RenderAspects WhatChanged => RenderAspects.Mesh | (display == null && !vertexTextures.Any ? 0 : RenderAspects.Material);
            public Task<IRenderFilterNode> Refresh(IEnumerable<(Renderer, Renderer)> pairs, ComputeContext context,
                                                   RenderAspects changes) => Task.FromResult<IRenderFilterNode>(null);

            public void OnFrame(Renderer original, Renderer proxy)
            {
                if (!applied.TryGetValue(original, out var data))
                    return;
                var r = (SMR)proxy;
                r.sharedMesh = data.result.Draft != null ? data.result.Draft :
                               data.result.Result != null ? data.result.Result : data.result.Source;
                r.localBounds = data.result.Bounds;
                if (data.materials != null)
                    r.sharedMaterials = data.materials;
                else
                    vertexTextures.Apply(original, proxy);
            }

            public void Dispose()
            {
                vertexTextures.Dispose();
                foreach (var drag in drafts)
                    drag.Dispose();
                foreach (var output in owned)
                    output.Dispose();
                if (display != null)
                    Object.DestroyImmediate(display);
            }
        }
    }
}
