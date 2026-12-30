using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    internal sealed partial class ContactWeightField
    {
        // Bound the loss of motion, then shrink every proposed transfer
        // by the same amount. Weak isolated contacts at the edge of a fold
        // should not create a new hinge. These are absolute skin weights.
        private const float MaxTransferFraction = .8f;
        private const float TransferReserve = .1f;
        private int[] anchors;
        private float[] span, supportMass, movingMass, limited;

        private static void Stabilize(List<ContactWeightField> stack, ContactAnimation animation,
                                      Dictionary<(ContactWeightField, int), Support> cache)
        {
            // Fitting can add or remove a shared influence. Determine all
            // anchors on the fitted rows before changing any of them. Using
            // an already stabilized donor would compound the correction.
            if (!stack.Exists(s => s.load > 0)) return;
            FindSpans(stack, animation, cache);
            foreach (var target in stack)
            {
                if (target.span == null) continue;
                for (int i = 0; i < target.graph.Count; i++)
                {
                    // Soft thresholding is monotone and non-expansive.
                    // It preserves the barycentric upper bounds below.
                    float transfer = target.span[i] - TransferReserve;
                    if (transfer > 0 && target.graph.Rep[i] == i)
                        target.skin.Stabilize(i, target.anchors[i], transfer / target.movingMass[i]);
                }
                target.skin.Scatter(target.graph.Rep);
            }
        }

        // A single set of weights must work across all garment switches. Use
        // the same compatible setup configurations as the donor search. Take
        // the strongest local request once, including on passive linings.
        private static void FindSpans(List<ContactWeightField> stack, ContactAnimation animation,
                                      Dictionary<(ContactWeightField, int), Support> cache)
        {
            var masks = new HashSet<int>();
            foreach (var high in stack)
            {
                if (high.load <= 0 || high.skin == null) continue;
                int mask = high.gate | animation.Compatible(high.gate, animation.InitialMask);
                if (!masks.Add(mask)) continue;
                foreach (var low in stack)
                {
                    if (low.layer != 0 || low.skin == null || low.capture <= 0 || low.weights == null ||
                        (mask & low.gate) != low.gate) continue;
                    var basePose = low.At(mask, cache);
                    if (basePose.Field == null) continue;
                    low.PrepareAnchors(low.boneField);
                    float radius = low.capture * (4f / 3);
                    var risk = basePose.Risk ??= basePose.Field.SkinClearance(low.graph, low.weights,
                                                                             low.branches, low.anchors, radius);
                    var distances = low.SpanDistances(basePose, risk, radius, stack, mask, cache);
                    if (distances == null) continue;
                    foreach (var other in stack)
                    {
                        if (other.layer == 0 || other.skin == null || other.capture <= 0 ||
                            (mask & other.gate) != other.gate) continue;
                        other.PrepareAnchors(low.boneField);
                        other.FollowSpan(other.At(mask, cache).Points, basePose, low.anchors, distances, radius);
                    }
                }
            }
            CoupleTransfers(stack, masks, cache);
        }

        // Work in units of bone weight, not in units of falloff. Equal
        // percentages on two different skins need not move by equal amounts.
        private void ProposeTransfers()
        {
            for (int i = 0; i < span.Length; i++)
            {
                float mixed = Mathf.Min(supportMass[i], movingMass[i]);
                // A trace influence should not turn a rigid region into a
                // joint. Give the most authority to genuinely mixed regions.
                float confidence = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(.1f, .4f, mixed));
                span[i] = MaxTransferFraction * movingMass[i] * confidence * Mathf.Clamp01(span[i]) * (1 - pins[i]);
            }
            graph.Scatter(span);
        }

        private readonly struct ContactLimit
        {
            private readonly ContactWeightField source, other;
            private readonly int vertex, a, b, c;
            private readonly Vector3 at;
            private readonly float allowance, proximity;

            internal ContactLimit(ContactWeightField source, int vertex, ContactWeightField other,
                                  Support surface, int face, Vector3 bary, float proximity)
            {
                this.source = source;
                this.vertex = vertex;
                this.other = other;
                this.proximity = proximity;
                int k = 3 * face;
                a = other.graph.Rep[surface.Faces[k]];
                b = other.graph.Rep[surface.Faces[k + 1]];
                c = other.graph.Rep[surface.Faces[k + 2]];
                int label = source.anchors[vertex];
                at = new Vector3(other.anchors[a] == label ? bary.x : 0,
                                 other.anchors[b] == label ? bary.y : 0,
                                 other.anchors[c] == label ? bary.z : 0);
                // Only reduce the excess relative movement
                // on one side. Do not let a fitted pair swap which side
                // moves farther. Unmatched corners cannot promise to follow.
                float movement = other.movingMass[a] * at.x + other.movingMass[b] * at.y +
                                 other.movingMass[c] * at.z;
                allowance = MaxTransferFraction * Mathf.Max(0, source.movingMass[vertex] * (at.x + at.y + at.z) - movement);
            }

            internal bool Apply()
            {
                float bound = allowance + other.span[a] * at.x + other.span[b] * at.y + other.span[c] * at.z;
                float current = source.span[vertex];
                if (bound >= current) return false;
                source.limited[vertex] = Mathf.Min(source.limited[vertex], Mathf.Lerp(current, bound, proximity));
                return true;
            }
        }

        private void AddLimits(Vector3[] points, ContactWeightField other, Support surface, List<ContactLimit> limits)
        {
            if (surface.Field == null) return;
            float reach = Mathf.Min(capture, other.capture) * .5f;
            for (int i = 0; i < span.Length; i++)
            {
                if (span[i] <= TransferReserve || graph.Rep[i] != i ||
                    !surface.Field.Closest(points[i], reach, out int face, out var at, out _, out float d)) continue;
                float proximity = Mathf.SmoothStep(1, 0, Mathf.InverseLerp(.5f * reach, reach, d));
                limits.Add(new ContactLimit(this, i, other, surface, face, at, proximity));
            }
        }

        private static void CoupleTransfers(List<ContactWeightField> stack, HashSet<int> masks,
                                            Dictionary<(ContactWeightField, int), Support> cache)
        {
            foreach (var field in stack)
                if (field.span != null)
                    field.ProposeTransfers();

            // Query both ways. A large triangle can cover several moving
            // vertices of a finer mesh even if all its corners fit exactly.
            var limits = new List<ContactLimit>();
            var seen = new HashSet<(Support, Support)>();
            foreach (int mask in masks)
            foreach (var lower in stack)
            {
                if (lower.span == null || (mask & lower.gate) != lower.gate) continue;
                foreach (var upper in stack)
                {
                    if (upper.span == null || upper.layer <= lower.layer || (mask & upper.gate) != upper.gate)
                        continue;
                    var a = lower.At(mask, cache);
                    var b = upper.At(mask, cache);
                    if (!seen.Add((a, b))) continue;
                    lower.AddLimits(a.Points, upper, b, limits);
                    upper.AddLimits(b.Points, lower, a, limits);
                }
            }
            if (limits.Count == 0) return;
            // Jacobi sweeps avoid making the answer depend on renderer or
            // triangle order. Limits can only reduce a proposed transfer.
            for (int pass = 0; pass < 3; pass++)
            {
                foreach (var field in stack)
                    if (field.span != null)
                        Array.Copy(field.span, field.limited ??= new float[field.span.Length], field.span.Length);
                bool changed = false;
                foreach (var limit in limits) changed |= limit.Apply();
                if (!changed) break;
                foreach (var field in stack)
                    if (field.span != null)
                        (field.span, field.limited) = (field.limited, field.span);
            }
        }

        // Start with negative distances to propagate stronger requests farther
        // along the receiver. Dijkstra stops at zero, including across seams.
        private float[] SpanDistances(Support basePose, float[] risk, float radius,
                                      List<ContactWeightField> stack, int mask,
                                      Dictionary<(ContactWeightField, int), Support> cache)
        {
            var seeds = new List<int>();
            var depth = new float[graph.Count];
            foreach (var source in stack)
            {
                if (source.load <= 0 || source.skin == null || (mask & source.gate) != source.gate) continue;
                var pose = source.At(mask, cache);
                if (pose.Field == null) continue;
                for (int i = 0; i < risk.Length; i++)
                {
                    if (risk[i] <= 0 || pins[i] >= 1 ||
                        !pose.Field.Closest(basePose.Points[i], source.capture, out int f, out var b,
                                            out _, out float d)) continue;
                    int k = 3 * f;
                    var faces = pose.Faces;
                    var weight = source.pressure;
                    float pressureAtContact = weight[faces[k]] * b.x + weight[faces[k + 1]] * b.y +
                                              weight[faces[k + 2]] * b.z;
                    float falloff = Mathf.SmoothStep(1, 0, Mathf.InverseLerp(.25f * source.capture, source.capture, d));
                    float value = -radius * risk[i] * falloff * pressureAtContact * source.load * softness[i] *
                                  pressure[i] * (1 - pins[i]);
                    if (!(value < depth[i])) continue;
                    if (depth[i] == 0) seeds.Add(i);
                    depth[i] = value;
                }
            }
            if (seeds.Count == 0) return null;
            var distances = graph.Distances(seeds, 0, out var origin, depth);
            span ??= new float[graph.Count];
            for (int i = 0; i < distances.Length; i++)
            {
                if (origin[i] < 0 || anchors[i] != anchors[origin[i]] || pins[i] >= 1)
                {
                    distances[i] = 0;
                    continue;
                }
                // An adjacent soft patch cannot override a rigid region.
                distances[i] = Mathf.Max(distances[i], -radius * softness[i] * pressure[i]);
                span[i] = Mathf.Max(span[i], -distances[i] / radius);
            }
            return distances;
        }

        private void FollowSpan(Vector3[] points, Support basePose, int[] baseLabels,
                                float[] distances, float radius)
        {
            span ??= new float[graph.Count];
            SurfaceWork.For(points.Length, (worker, start, end) =>
            {
                for (int i = start; i < end; i++)
                {
                    int label = anchors[i];
                    if (label == 0 || graph.Rep[i] != i || pins[i] >= 1 ||
                        !basePose.Field.Closest(points[i], radius, out int f, out var bary,
                                                out _, out float separation))
                        continue;
                    float sample = 0, envelope = 0;
                    for (int k = f * 3; k < f * 3 + 3; k++)
                    {
                        int v = basePose.Faces[k];
                        if (distances[v] >= 0 || label != baseLabels[v]) continue;
                        float depthAtCorner = -distances[v];
                        sample += depthAtCorner * bary[k - f * 3];
                        envelope = Mathf.Max(envelope, depthAtCorner -
                                                       (points[i] - basePose.Points[v]).magnitude);
                    }
                    // A close lining follows the interpolated response at
                    // the contact point. A free span fades into tension.
                    float blend = Mathf.SmoothStep(1, 0, Mathf.InverseLerp(gap + .0015f, radius, separation));
                    float value = Mathf.Lerp(envelope, sample, blend) / radius;
                    // Pressure sets how much a garment pushes, not
                    // how closely a passive lining follows the skin.
                    span[i] = Mathf.Max(span[i], value);
                }
            });
        }

        private void PrepareAnchors(ContactBoneField rig)
        {
            if (anchors != null) return;
            skin.PrepareAnchors(rig);
            anchors = new int[graph.Count];
            supportMass = new float[graph.Count];
            movingMass = new float[graph.Count];
            for (int i = 0; i < anchors.Length; i++)
                anchors[i] = skin.Anchor(i, out supportMass[i], out movingMass[i]);
        }
    }
}
