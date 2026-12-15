using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using nadena.dev.ndmf.preview;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;
using OffsetPlan = Noname.AvatarTools.Editor.NormalFieldProcessor.OffsetPlan;

namespace Noname.AvatarTools.Editor
{
    internal sealed class NormalFieldOffsetPreview : IRenderFilter
    {
        private static readonly TogglablePreviewNode EnableNode = TogglablePreviewNode.Create(
            () => "Normal Field Offset", "noname.normal-field-offset/preview", true);

        // The body can be hidden and still be required to calculate a visible garment's field.
        public bool StrictRenderGroup => true;
        public bool IsEnabled(ComputeContext context) => context.Observe(EnableNode.IsEnabled);
        public IEnumerable<TogglablePreviewNode> GetPreviewControlNodes() { yield return EnableNode; }

        public ImmutableList<RenderGroup> GetTargetGroups(ComputeContext context)
        {
            var groups = ImmutableList.CreateBuilder<RenderGroup>();
            foreach (var root in context.GetAvatarRoots())
            {
                var components = new List<NormalFieldOffset>();
                var renderers = new HashSet<Renderer>();
                var allowed = new Dictionary<Transform, bool>();
                bool InAvatar(Transform transform)
                {
                    if (allowed.TryGetValue(transform, out bool known))
                        return known;
                    bool member = false;
                    foreach (var t in context.ObservePath(transform))
                    {
                        if (context.Observe(t.gameObject, o => o.CompareTag("EditorOnly")))
                            return allowed[transform] = false;
                        member |= t == root.transform;
                    }
                    return allowed[transform] = member;
                }

                foreach (var component in context.GetComponentsInChildren<NormalFieldOffset>(root, true))
                {
                    // Slider edits affect the output of one renderer, not the render group.
                    if (!context.Observe(component, c => c.enabled) || !InAvatar(component.transform))
                        continue;
                    var clothing = context.GetComponent<SMR>(component.gameObject);
                    var body = context.Observe(component, c => c.TargetBody);
                    if (clothing == null || body == null || body == clothing || !InAvatar(body.transform) ||
                        !context.Observe(clothing, r => r.sharedMesh != null) ||
                        !context.Observe(body, r => r.sharedMesh != null))
                        continue;
                    components.Add(component);
                    renderers.Add(clothing);
                    renderers.Add(body);
                }
                if (components.Count > 0)
                    groups.Add(RenderGroup.For(renderers).WithData(components.ToArray(), (a, b) => a.SequenceEqual(b)));
            }
            return groups.ToImmutable();
        }

        public Task<IRenderFilterNode> Instantiate(RenderGroup group, IEnumerable<(Renderer, Renderer)> proxyPairs,
                                                   ComputeContext context) =>
            Schedule(group.GetData<NormalFieldOffset[]>(), proxyPairs, context, null, RenderAspects.Everything);

        private static Task<IRenderFilterNode> Schedule(NormalFieldOffset[] settings,
            IEnumerable<(Renderer, Renderer)> pairs, ComputeContext context, Node previous, RenderAspects changes)
        {
            var proxies = pairs.ToDictionary(p => (SMR)p.Item1, p => (SMR)p.Item2);
            var node = new Node(settings);
            return context == ComputeContext.NullContext ? node.Create(proxies, context, previous, changes)
                : PreviewWork.Schedule(() => node.Create(proxies, context, previous, changes));
        }

        // One result can be displayed by multiple generations. Store neither
        // the setup proxy nor its temporary input mesh in a retained result.
        private sealed class Output : PreviewResource
        {
            internal readonly ComputeContext Controls;
            internal readonly OffsetSamples Samples;
            internal readonly Mesh Mesh;
            internal readonly Bounds Bounds;
            private readonly NormalFieldOffset component;
            private readonly float offset, extra, blend;
            private readonly bool edges, custom;

            internal Output(OffsetRequest request, OffsetResult result, OffsetSamples samples)
            {
                Controls = request.Preview;
                Samples = samples;
                Mesh = result.Mesh;
                Bounds = result.LocalBounds;
                component = request.Options;
                offset = request.Offset;
                extra = component.ExtraEdgeOffset;
                blend = component.ClothingNormalBlend;
                edges = component.OffsetEdges;
                custom = component.CustomDistanceFalloff;
            }

            // The observation covers curves, regions, bone masks and interactive
            // mask painting. Also check scalar edits made before a dirty event.
            internal bool Matches(NormalFieldOffset c) =>
                Mesh != null && !Controls.IsInvalidated && c == component && offset == c.Offset &&
                Samples.MaxDistance == c.MaxDistance && extra == c.ExtraEdgeOffset && blend == c.ClothingNormalBlend &&
                edges == c.OffsetEdges && custom == c.CustomDistanceFalloff;

            protected override void Destroy() => UnityEngine.Object.DestroyImmediate(Mesh);
        }

        // Batch all garments sharing a body in one trip to the worker. Returning
        // through NDMF after each individual search adds a frame per renderer.
        private sealed class FieldBatch
        {
            private readonly Func<SurfaceNormalField> build;
            private readonly SurfaceNormalField existing;
            internal readonly List<NormalFieldProcessor.Query> Queries = new();
            internal bool Empty => build == null && existing == null;

            internal FieldBatch(SurfaceNormalField field) => existing = field;
            internal FieldBatch(SMR target) => build = NormalFieldProcessor.CaptureField(target);

            internal SurfaceNormalField Sample()
            {
                var field = existing ?? build();
                foreach (var query in Queries)
                    query.Sample(field);
                return field;
            }
        }

        private sealed class Node : IRenderFilterNode
        {
            private readonly NormalFieldOffset[] settings;
            private readonly Dictionary<SMR, SurfaceNormalField> fields = new();
            private readonly Dictionary<SMR, (SMR body, Output output)> outputs = new();
            // A zero offset or a collapsed field has no Output to hold its
            // observation. Keep listening so the first effective edit wakes it.
            private readonly List<ComputeContext> inactive = new();
            private PreviewInputs inputs;

            internal Node(NormalFieldOffset[] settings) => this.settings = settings;
            public RenderAspects WhatChanged { get; private set; }

            public Task<IRenderFilterNode> Refresh(IEnumerable<(Renderer, Renderer)> pairs, ComputeContext context,
                                                   RenderAspects updatedAspects) =>
                Schedule(settings, pairs, context, this, updatedAspects);

            internal async Task<IRenderFilterNode> Create(Dictionary<SMR, SMR> map, ComputeContext context,
                                                         Node previous, RenderAspects changes)
            {
                try
                {
                    bool MissingInputs() => settings.Any(c => c == null) || map.Any(p => p.Key == null || p.Value == null);
                    if (MissingInputs())
                    {
                        context.Invalidate();
                        return this;
                    }

                    // Rebinding already computed meshes should not wait behind
                    // an unrelated avatar's pending contact solve.
                    inputs = new PreviewInputs(map, PreviewInputs.Sampling.AllRenderers, previous?.inputs, changes, context);
                    var pending = Plan(map, context, previous);
                    if (pending != null)
                    {
                        using var work = await PreviewWork.Enter(context);
                        if (work.Enabled)
                        {
                            if (MissingInputs())
                                context.Invalidate();
                            work.CheckValidity();
                        }
                        await Fit(pending, work);
                        if (work.Enabled)
                            work.CheckValidity();
                    }
                    if (previous != null && previous.outputs.Count != outputs.Count)
                        WhatChanged = RenderAspects.Mesh;

                    // A garment may also supply the field for another garment.
                    // Publish only when every request has read its original proxy.
                    foreach (var pair in outputs)
                        map[pair.Key].sharedMesh = pair.Value.output.Mesh;
                    return this;
                }
                catch (OperationCanceledException) when (context.IsInvalidated)
                {
                    Dispose();
                    return this;
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            private readonly struct Pending
            {
                internal readonly SMR Original, Body;
                internal readonly OffsetRequest Request;
                internal readonly OffsetSamples Samples;

                internal Pending(SMR original, SMR body, OffsetRequest request, OffsetSamples samples)
                {
                    Original = original;
                    Body = body;
                    Request = request;
                    Samples = samples;
                }
            }

            private List<Pending> Plan(Dictionary<SMR, SMR> map, ComputeContext context, Node previous)
            {
                List<Pending> pending = null;
                foreach (var c in settings)
                {
                    var original = c.GetComponent<SMR>();
                    var body = c.TargetBody;
                    if (!c.enabled || body == null || original == null || !map.TryGetValue(original, out var garment) ||
                        !map.TryGetValue(body, out var target))
                        continue;

                    Output prior = null;
                    if (inputs.Reuses(body, previous?.inputs))
                    {
                        if (previous.fields.TryGetValue(body, out var field))
                            fields[body] = field;
                        if (inputs.Reuses(original, previous.inputs) &&
                            previous.outputs.TryGetValue(original, out var entry) && entry.body == body)
                            prior = entry.output;
                    }
                    if (prior != null && prior.Matches(c))
                    {
                        prior.Controls.Invalidates(context);
                        Add(original, body, prior);
                        continue;
                    }

                    var controls = new ComputeContext("Normal Field Offset controls");
                    controls.Invalidates(context);
                    controls.Observe(c);
                    var request = new OffsetRequest(garment, target, c.Offset, c.MaxDistance, c, controls);
                    if (!request.HasEffect || NormalFieldProcessor.Validate(request) != null)
                    {
                        inactive.Add(controls);
                        continue;
                    }
                    if (c.Masks.Count != 0)
                        new PreviewObservations(controls).Masks(c.Masks);
                    // Reparenting can change IncludeChildren even at an identical world pose.
                    if (c.LimitToBones.Count != 0 || c.ProtectBones.Count != 0)
                        foreach (var bone in original.bones)
                            if (bone != null)
                                controls.ObservePath(bone);

                    (pending ??= new List<Pending>()).Add(new Pending(original, body, request, prior?.Samples));
                }
                return pending;
            }

            private async ValueTask Fit(List<Pending> pending, PreviewWork work)
            {
                var batches = new Dictionary<SMR, FieldBatch>();
                var plans = new List<(SMR original, SMR body, OffsetPlan plan)>(pending.Count);
                foreach (var item in pending)
                {
                    if (!batches.TryGetValue(item.Body, out var batch))
                    {
                        batch = fields.TryGetValue(item.Body, out var existing)
                            ? new FieldBatch(existing) : new FieldBatch(item.Request.Body);
                        batches.Add(item.Body, batch);
                    }
                    if (batch.Empty)
                    {
                        fields[item.Body] = null;
                        inactive.Add(item.Request.Preview);
                        continue;
                    }
                    var plan = new OffsetPlan(item.Request, item.Samples);
                    if (plan.Query.Samples == null)
                        batch.Queries.Add(plan.Query);
                    plans.Add((item.Original, item.Body, plan));
                    await work.Checkpoint();
                }
                foreach (var (body, batch) in batches)
                    if (batch.Queries.Count != 0)
                        fields[body] = await work.Run(batch.Sample);

                foreach (var (original, body, plan) in plans)
                {
                    await work.Checkpoint();
                    var result = NormalFieldProcessor.Finish(plan);
                    Add(original, body, new Output(plan.Request, result, plan.Query.Samples));
                    WhatChanged = RenderAspects.Mesh;
                }
            }

            private void Add(SMR original, SMR body, Output output)
            {
                outputs.Add(original, (body, output));
                output.Retain();
            }

            public void OnFrame(Renderer original, Renderer proxy)
            {
                if (original is SMR source && proxy is SMR renderer && outputs.TryGetValue(source, out var entry) &&
                    entry.output.Mesh != null)
                {
                    renderer.sharedMesh = entry.output.Mesh;
                    renderer.localBounds = entry.output.Bounds;
                }
            }

            public void Dispose()
            {
                foreach (var entry in outputs.Values)
                    entry.output.Release();
                outputs.Clear();
                fields.Clear();
                inactive.Clear();
                inputs = null;
            }
        }
    }
}
