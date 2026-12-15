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
                    $"[Mesh Field Deformers] {c.name}, {group.Members.Count} profiles, {batch.Poses} poses, {batch.Shapes} corrective shapes, {batch.TrianglesAdded} extra triangles, {batch.CachedMasks} cached solves, {batch.MaxResidual*1000:F3} mm max contact residual, {watch.ElapsedMilliseconds} ms.",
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
                ctx.Observe(ancestor, a => a.localToWorldMatrix, ContactPreviewInputs.SamePose);
                ctx.Observe(ancestor.gameObject, o => (o.activeSelf, o.tag));
            }
        }

        public ImmutableList<RenderGroup> GetTargetGroups(ComputeContext context)
        {
            var groups = ImmutableList.CreateBuilder<RenderGroup>();
            foreach (var root in context.GetAvatarRoots())
            {
                var inputs = new HashSet<Renderer>();
                var active = new List<ContactDeformation>();
                foreach (var c in context.GetComponentsInChildren<ContactDeformation>(root, true))
                {
                    // Weight edits only change group membership when crossing zero.
                    if (!context.Observe(c, x => x.enabled))
                        continue;
                    var inner = context.Observe(c, x => x.AllInnerMeshes().ToArray(), (a, b) => a.SequenceEqual(b));
                    var outer = context.Observe(c, x => ContactGroup.ActiveOuters(x).ToArray(),
                                                (a, b) => a.SequenceEqual(b));
                    // Request the full group before inspecting enabled on the proxies.
                    // An earlier filter can enable a renderer disabled on the original.
                    bool InAvatar(SMR r) => r != null && context.ObservePath(r.transform).Contains(root.transform);
                    var ins = inner.Where(InAvatar).ToArray();
                    var outs = outer.Where(InAvatar).ToArray();
                    bool hasPressure = outs.Length != 0 ||
                        context.Observe(c, x => ContactGroup.PressingLayers(x).ToArray(),
                                       (a, b) => a.SequenceEqual(b)).Any(InAvatar);
                    if (ins.Length == 0 || !hasPressure || ins.Intersect(outs).Any())
                        continue;
                    active.Add(c);
                    inputs.UnionWith(ins);
                    inputs.UnionWith(outs);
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
            return context == ComputeContext.NullContext ? Create(group, map, context)
                : ContactPreviewWork.Schedule(() => Create(group, map, context));
        }

        private static async Task<IRenderFilterNode> Create(RenderGroup group, Dictionary<SMR, SMR> map,
                                                           ComputeContext generation)
        {
            var context = new ComputeContext("Contact Deformation geometry");
            using var work = await ContactPreviewWork.Enter(context);
            var settings = group.GetData<ContactDeformation[]>();
            // A group can disappear while another avatar is using the slot.
            if (settings.Any(c => c == null) || map.Any(p => p.Key == null || p.Value == null))
            {
                context.Invalidate();
                return new Node(new Geometry(context, new Dictionary<SMR, SMR>()), generation);
            }
            var geometry = new Geometry(context, map);
            var node = new Node(geometry, generation);
            try
            {
                var transforms = new HashSet<Transform>();
                foreach (var r in map.Keys)
                {
                    context.Observe(r, x => x.sharedMesh);
                    context.Observe(r, x => x.bones, (a, b) => a.SequenceEqual(b));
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
                var batches = ContactGroup.Collect(settings, preview: true);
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
                        batch.Drag = geometry.CreateDrag(shared);
                    await batch.RunCore(work);
                    foreach (var o in batch.Outputs)
                        if (o.Result != null || batch.Drag != null)
                            geometry.Track(o, o.Heatmap);
                }
                if (work.Enabled)
                    work.CheckValidity();
                node.PrepareTextures(map, generation);
                geometry.Register();
                return node;
            }
            catch (OperationCanceledException) when (context.IsInvalidated)
            {
                // Discard incomplete output. The dependency invalidation already
                // belongs to the generation and requests a fresh node.
                geometry.Rollback();
                return node;
            }
            catch
            {
                node.Dispose();
                throw;
            }
        }

        // A setup proxy is only valid for its own pipeline. Keep the computed
        // meshes and draft response alive while either generation is displayed.
        private sealed class Geometry
        {
            internal readonly ComputeContext Context;
            internal readonly ContactPreviewInputs Inputs;
            internal int Owners;
            internal readonly List<SurfaceOutput> Outputs = new();
            internal readonly Dictionary<Renderer, (SurfaceOutput result, Material[] materials)> Applied = new();
            internal Material Display;
            private readonly List<ContactDragPreview> drafts = new();

            internal ContactDragPreview CreateDrag(ContactGroup group)
            {
                var drag = new ContactDragPreview(group);
                drafts.Add(drag);
                return drag;
            }

            internal void Track(SurfaceOutput o, bool debug)
            {
                Outputs.Add(o);
                Material[] mats = null;
                if (debug)
                {
                    var shader = Shader.Find("Hidden/Mesh Field Deformers/Heatmap");
                    if (Display == null && shader != null)
                        Display = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                    if (Display != null)
                        mats = Enumerable.Repeat(Display, o.Result.subMeshCount).ToArray();
                }
                Applied[o.Original] = (o, mats);
            }

            internal Geometry(ComputeContext context, Dictionary<SMR, SMR> map)
            {
                Context = context;
                Inputs = new ContactPreviewInputs(map);
            }

            internal void Rollback()
            {
                for (int i = Outputs.Count - 1; i >= 0; i--)
                    Outputs[i].Restore();
                Outputs.Clear();
                Applied.Clear();
            }

            internal void Register()
            {
                foreach (var output in Outputs)
                    output.RetainPreviewSource();
                foreach (var draft in drafts)
                    draft.Register();
            }

            internal void Release()
            {
                if (--Owners != 0)
                    return;
                foreach (var drag in drafts)
                    drag.Dispose();
                foreach (var output in Outputs)
                    output.Dispose();
                if (Display != null)
                    Object.DestroyImmediate(Display);
            }
        }

        private sealed class Node : IRenderFilterNode
        {
            private readonly Geometry geometry;
            private readonly ContactVertexTextures vertexTextures = new();

            internal Node(Geometry geometry, ComputeContext context)
            {
                this.geometry = geometry;
                geometry.Owners++;
                geometry.Context.Invalidates(context);
            }

            internal void PrepareTextures(Dictionary<SMR, SMR> proxies, ComputeContext context)
            {
                if (context.Observe(VertexTextures.IsEnabled))
                    vertexTextures.Prepare(geometry.Outputs, proxies, context);
            }

            public RenderAspects WhatChanged => RenderAspects.Mesh |
                (geometry.Display == null && !vertexTextures.Any ? 0 : RenderAspects.Material);

            public Task<IRenderFilterNode> Refresh(IEnumerable<(Renderer, Renderer)> pairs, ComputeContext context,
                                                   RenderAspects changes)
            {
                if (geometry.Context.IsInvalidated)
                    return Task.FromResult<IRenderFilterNode>(null);
                var map = pairs.ToDictionary(k => (SMR)k.Item1, v => (SMR)v.Item2);
                if (!geometry.Inputs.Matches(map, changes))
                    return Task.FromResult<IRenderFilterNode>(null);

                // Remap against this generation's material instances. Neither a
                // material swap nor a texture edit requires another contact solve.
                var next = new Node(geometry, context);
                try
                {
                    next.PrepareTextures(map, context);
                    return Task.FromResult<IRenderFilterNode>(next);
                }
                catch
                {
                    next.Dispose();
                    throw;
                }
            }

            public void OnFrame(Renderer original, Renderer proxy)
            {
                if (!geometry.Applied.TryGetValue(original, out var data))
                    return;
                var r = (SMR)proxy;
                r.sharedMesh = data.result.Draft != null ? data.result.Draft :
                               data.result.Result != null ? data.result.Result : data.result.PreviewSource;
                r.localBounds = data.result.Bounds;
                if (data.materials != null)
                    r.sharedMaterials = data.materials;
                else
                    vertexTextures.Apply(original, proxy);
            }

            public void Dispose()
            {
                vertexTextures.Dispose();
                geometry.Release();
            }
        }
    }
}
