using System;
using System.Collections.Generic;
using UnityEngine;
using Unity.Burst;

namespace Noname.AvatarTools.Editor
{
    // Displacements are evaluated on a welded graph, in world units. Preserve local
    // rotations instead of projecting every fold onto its closest body triangle.
    // https://diglib.eg.org/handle/10.2312/SGP.SGP07.109-116
    [BurstCompile]
    internal sealed class GarmentArap
    {
        private readonly struct Link
        {
            internal readonly int Other;
            internal readonly Vector3 Rest;
            internal readonly float Weight, Scale;

            internal Link(int j, Vector3 e, float w, float scale)
            {
                Other = j;
                Rest = e;
                Weight = w;
                Scale = scale;
            }
        }

        // Use a coarse lower envelope of body clearance as a shared fit target.
        // Samples on top of a fold get the motion of the supporting layer. No UV,
        // vertex order or mesh-island naming conventions are required.
        private sealed class Envelope
        {
            private readonly struct Sample
            {
                internal readonly Vector3 Normal;
                internal readonly float Gap;
                internal Sample(Vector3 normal, float gap)
                {
                    Normal = normal;
                    Gap = gap;
                }
            }

            private readonly float size;
            private readonly Vector3 origin;
            private readonly Dictionary<Vector3Int, Sample> cells = new Dictionary<Vector3Int, Sample>();

            internal Envelope(float size, Vector3 origin)
            {
                this.size = size;
                this.origin = origin;
            }

            internal float SampleGap(Vector3 position, Vector3 normal, float slack, bool write)
            {
                var p = (position - origin) / size;
                var cell = Vector3Int.FloorToInt(p);
                p -= (Vector3)cell;
                float lower = 0;
                for (int corner = 0; corner < 8; corner++)
                {
                    int x = corner & 1, y = (corner >> 1) & 1, z = corner >> 2;
                    var key = cell + new Vector3Int(x, y, z);
                    float dx = p.x - x, dy = p.y - y, dz = p.z - z;
                    float d2 = dx * dx + dy * dy + dz * dz;
                    bool present = cells.TryGetValue(key, out var value);
                    if (write)
                    {
                        float gap = slack + size * .08f * d2;
                        if (!present || gap < value.Gap)
                            cells[key] = new Sample(normal, gap);
                    }
                    else
                    {
                        float w = (1 - Mathf.Abs(dx)) * (1 - Mathf.Abs(dy)) * (1 - Mathf.Abs(dz));
                        lower +=
                            w * (present && Vector3.Dot(normal, value.Normal) > .55f ? Mathf.Min(slack, value.Gap)
                                                                                     : slack);
                    }
                }
                return lower;
            }
        }

        private readonly int[] start;
        private readonly Vector3[] rhs;
        private readonly Link[] links;
        private readonly Vector3[] target, delta, normal;
        private readonly Quaternion[] rotations;
        private readonly float[] slack, cap, diagonal, inertia;
        private readonly float[] draftPull;
        internal float TargetPull(int i) => draftPull?[i] ?? target[i].magnitude;
        private readonly float[] taut;
        internal float TautPull(int i) => taut?[i] ?? 0;
        internal static float Tautness(float value)
        {
            float t = Mathf.Clamp01(value);
            return t * t;
        }
        private readonly float bend;
        private readonly int[] active;

        internal GarmentArap(ContactSurface surface, ContactDeformation c, float[] gaps, float[] valid,
                             Vector3[] result, float[] offset = null, bool draft = false)
        {
            var g = surface.G;
            int n = g.Count;
            delta = result;
            normal = surface.Direction;
            target = new Vector3[n];
            rhs = new Vector3[n];
            cap = new float[n];
            slack = new float[n];
            float capture = Mathf.Max(0, c.MaximumPullMm) * .001f;
            float strength = Mathf.Clamp01(c.FitStrength);
            if (strength <= 0 || capture <= 0 || n == 0)
                return;
            float radius = Mathf.Max(0, c.DetailScaleMm) * .001f;
            var envelope = radius > 1e-6f ? new Envelope(radius, g.P[0]) : null;
            float clearance = Mathf.Max(0, c.GetFitGapMm(surface.Original)) * .001f;
            for (int i = 0; i < n; i++)
            {
                if (g.Rep[i] != i || valid[i] <= 0)
                    continue;
                // The outer endpoint is one clearance above the requested inner surface.
                slack[i] = Mathf.Max(0, gaps[i] - (clearance + (offset?[i] ?? 0)));
                envelope?.SampleGap(g.P[i] - gaps[i] * normal[i], normal[i], slack[i], true);
            }
            var movable = new List<int>();
            var stiffness = new float[n];
            // The same response is sampled by the exact solve and the slider.
            // Keep the slack of the supporting envelope, not the height of each
            // individual fold or each vertex around the cross section of a cord.
            var envelopeSlack = c.Tension > 0 || draft ? new float[n] : null;
            float largest = 0;
            for (int i = 0; i < n; i++)
            {
                if (g.Rep[i] != i)
                    continue;
                float edge = surface.Edge[i];
                stiffness[i] = Mathf.Clamp01(Mathf.Lerp(c.ShapePreservation, c.EdgeShapePreservation, edge));
                if (slack[i] <= 0 || valid[i] <= 0 || g.Neighbors[i].Count == 0)
                    continue;

                float fit = c.EdgePressure ? Mathf.Lerp(c.InteriorFit, c.EdgeFit, edge) : 1;
                float freedom =
                    strength * valid[i] * surface.FitPull(i) * (1 - Mathf.Clamp01(surface.Pin[i]));
                if (freedom <= 0 || fit <= 0)
                    continue;
                float distance =
                    envelope?.SampleGap(g.P[i] - gaps[i] * normal[i], normal[i], slack[i], false) ?? slack[i];
                // Preserve unsupported spans across concavities even when an edge is
                // longer than the support radius. Two opposing supports define a chord.
                if (radius > 0 && distance > .0005f)
                    distance = LimitSpan(g, i, distance, valid);
                float amount = Mathf.Min(capture, distance * fit) * freedom;
                if (envelopeSlack != null)
                    envelopeSlack[i] = distance;
                largest = Mathf.Max(largest, amount);
                cap[i] = capture * freedom;
                target[i] = -normal[i] * amount;
                movable.Add(i);
            }
            if (largest < 1e-7f)
                return;
            active = movable.ToArray();
            rotations = new Quaternion[n];
            start = new int[n + 1];
            diagonal = new float[n];
            inertia = new float[n];
            bend = Mathf.Clamp01(c.BendingResistance);
            float tension = .04f * Mathf.Clamp01(c.Tension);
            var edges = new List<Link>(active.Length * 6);
            for (int i = 0; i < n; i++)
            {
                rotations[i] = Quaternion.identity;
                float total = 1;
                if (cap[i] > 0)
                    foreach (int j in g.Neighbors[i])
                    {
                        var e = g.P[i] - g.P[j];
                        float sq = e.sqrMagnitude;
                        if (sq < 1e-16f)
                            continue;
                        float stiffnessEdge = .5f * (stiffness[i] + stiffness[j]);
                        float w = stiffnessEdge * stiffnessEdge * Mathf.Clamp(.000064f / sq, .25f, 32f);
                        if (w <= 0)
                            continue;
                        float tensionWeight = Mathf.Min(1, (target[i].magnitude + target[j].magnitude) / .004f);
                        edges.Add(new Link(j, e, w, 1 - tension * tensionWeight));
                        total += w;
                        inertia[i] += w * sq;
                    }
                start[i + 1] = edges.Count;
                diagonal[i] = 1 / total;
                delta[i] = target[i];
            }
            links = edges.ToArray();
            if (envelopeSlack != null)
                taut = Straighten(gaps, valid, envelopeSlack, capture);
            float force = Tautness(c.Tension);
            if (draft)
            {
                draftPull = envelopeSlack;
                foreach (int i in active)
                    draftPull[i] = target[i].magnitude;
            }
            if (force > 0)
                foreach (int i in active)
                {
                    target[i] -= normal[i] * (force * taut[i]);
                    delta[i] = target[i];
                }
            Fit();
        }

        // A stretched membrane tends towards a chord between supports. Solve for
        // extra inward travel on the welded graph. Curvature is measured on the
        // supporting surface; the remaining height is the fitted lower envelope.
        // This keeps a tubular cross section from shrinking towards its own axis.
        private float[] Straighten(float[] gaps, float[] valid, float[] envelope, float capture)
        {
            const float span = .024f;
            var rows = new TensionRow[target.Length];
            var weights = new float[links.Length];
            var motion = new float[target.Length];
            foreach (int i in active)
            {
                float pull = TargetPull(i);
                float freedom = cap[i] / capture;
                // Tension may take up slack, but it cannot override the authored
                // edge/interior fit or flatten raised detail into the support.
                float fitted = Mathf.Min(envelope[i], pull / Mathf.Max(freedom, 1e-6f));
                float available = Mathf.Min(cap[i], fitted) - pull;
                rows[i] = new TensionRow
                {
                    Min = -pull, Max = Mathf.Max(0, available) * Mathf.Min(freedom, pull * 500),
                    Height = gaps[i] - slack[i] + envelope[i] - pull
                };
            }
            foreach (int i in active)
            {
                ref var row = ref rows[i];
                float diagonal = 0;
                for (int k = start[i]; k < start[i + 1]; k++)
                {
                    ref readonly var link = ref links[k];
                    int j = link.Other;
                    float cosine = Vector3.Dot(normal[i], normal[j]);
                    if (valid[j] <= 0 || cosine <= .55f)
                        continue;
                    var edge = link.Rest - normal[i] * gaps[i] + normal[j] * gaps[j];
                    float sq = edge.sqrMagnitude;
                    if (sq < 1e-14f)
                        continue;
                    // Very short projected edges mostly connect layers of detail.
                    float w = valid[j] * Mathf.InverseLerp(.55f, 1, cosine) * sq / (sq + .000009f);
                    float height = cap[j] > 0 ? rows[j].Height : gaps[j];
                    float sag = .5f * Vector3.Dot(edge, normal[i] - normal[j]);
                    sag += ChordCorrection(i, j, edge, sag, gaps, valid);
                    row.Rhs += w * (sag + row.Height - height);
                    diagonal += w * (1 + sq / (span * span));
                    weights[k] = w;
                }
                row.Inverse = diagonal > 1e-6f ? 1 / diagonal : 0;
            }
            ProjectTension(rows, weights, motion);
            return motion;
        }

        // Smoothed or painted normals can hide a hollow. Compare opposite
        // supports in the tangent plane so a constant slope cancels out.
        // With only one side supported retain the curvature estimate.
        private float ChordCorrection(int i, int j, Vector3 edge, float sag, float[] gaps, float[] valid)
        {
            var n = normal[i];
            float height = Vector3.Dot(edge, n);
            var x = edge - height * n;
            float xx = x.sqrMagnitude;
            if (xx < 1e-10f)
                return 0;
            float correction = 0, best = .64f;
            for (int k = start[i]; k < start[i + 1]; k++)
            {
                ref readonly var link = ref links[k];
                int other = link.Other;
                if (other == j || valid[other] <= 0 || Vector3.Dot(n, normal[other]) <= .55f)
                    continue;
                var opposite = link.Rest - n * gaps[i] + normal[other] * gaps[other];
                float h = Vector3.Dot(n, opposite);
                var y = opposite - h * n;
                float dot = Vector3.Dot(x, y), yy = y.sqrMagnitude;
                if (dot >= 0 || yy < 1e-10f || dot * dot <= best * xx * yy)
                    continue;
                best = dot * dot / (xx * yy);
                float otherSag = .5f * Vector3.Dot(opposite, n - normal[other]);
                float t = Mathf.Clamp01((xx - dot) / (xx + yy - 2 * dot));
                correction = Mathf.Lerp(height - sag, h - otherSag, t) *
                             Mathf.InverseLerp(.64f, 1, best) * valid[other];
            }
            return correction;
        }

        private struct TensionRow
        {
            internal float Min, Max, Height, Rhs, Inverse;
        }

        private unsafe void ProjectTension(TensionRow[] rows, float[] weights, float[] motion)
        {
            fixed (int* indices = active, ranges = start)
            fixed (Link* edges = links)
            fixed (TensionRow* limits = rows)
            fixed (float* w = weights, x = motion)
                ProjectTension(indices, active.Length, ranges, edges, limits, w, x);
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe void ProjectTension(int* indices, int count, int* ranges, Link* edges,
                                                  TensionRow* rows, float* weights, float* motion)
        {
            for (int pass = 0; pass < 20; pass++)
            {
                float change = 0;
                for (int v = 0; v < count; v++)
                {
                    int i = indices[(pass & 1) == 0 ? v : count - 1 - v];
                    ref readonly var row = ref rows[i];
                    float sum = row.Rhs;
                    for (int k = ranges[i]; k < ranges[i + 1]; k++)
                        sum += weights[k] * motion[edges[k].Other];
                    float x = Mathf.Clamp(sum * row.Inverse, row.Min, row.Max);
                    change = Mathf.Max(change, Mathf.Abs(x - motion[i]));
                    motion[i] = x;
                }
                if (change < .0000005f)
                    break;
            }
        }

        // Arrays belong to this fit. Execute immediately while the storage is pinned.
        private unsafe void Fit()
        {
            fixed (int* indices = active, ranges = start)
            fixed (Link* edge = links)
            fixed (Vector3* t = target, d = delta, n = normal, r = rhs)
            fixed (Quaternion* q = rotations)
            fixed (float* s = slack, c = cap, diag = diagonal, mass = inertia)
            {
                var solve = new Iteration { active = indices, count = active.Length,
                                            start = ranges,   links = edge,
                                            target = t,       delta = d,
                                            normal = n,       rhs = r,
                                            rotations = q,    slack = s,
                                            cap = c,          diagonal = diag,
                                            inertia = mass,   bend = bend };
                Iterate(ref solve);
            }
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe void Iterate(ref Iteration solve) => solve.Run();

        private float LimitSpan(SurfaceGraph g, int i, float d, float[] valid)
        {
            var ring = g.Neighbors[i];
            for (int a = 0; a < ring.Count; a++)
            {
                int j = ring[a];
                if (valid[j] <= 0 || slack[j] >= d || Vector3.Dot(normal[i], normal[j]) < .55f)
                    continue;
                var x = g.P[j] - g.P[i];
                for (int b = a + 1; b < ring.Count; b++)
                {
                    int k = ring[b];
                    if (valid[k] <= 0 || slack[k] >= d || Vector3.Dot(normal[i], normal[k]) < .55f)
                        continue;
                    var y = g.P[k] - g.P[i];
                    float dot = Vector3.Dot(x, y);
                    if (dot >= 0 || dot * dot < .64f * x.sqrMagnitude * y.sqrMagnitude)
                        continue;
                    var span = y - x;
                    float t = Mathf.Clamp01(-Vector3.Dot(x, span) / Mathf.Max(span.sqrMagnitude, 1e-14f));
                    float sag = Mathf.Max(0, -Vector3.Dot(x + t * span, normal[i]));
                    d = Mathf.Min(d, Mathf.Lerp(slack[j], slack[k], t) + sag);
                }
            }
            return d;
        }

        private unsafe struct Iteration
        {
            internal int* active, start;
            internal int count;
            internal Link* links;
            internal Vector3* target, delta, normal, rhs;
            internal Quaternion* rotations;
            internal float* slack, cap, diagonal, inertia;
            internal float bend;

            internal void Run()
            {
                // Alternating local rotation and global displacement solves. Symmetric
                // Gauss-Seidel sweeps allow hard pins and unilateral clearance constraints.
                for (int pass = 0; pass < 5; pass++)
                {
                    Local();
                    for (int sweep = 0; sweep < 6; sweep++)
                        if (Global((sweep & 1) != 0) < .0000005f * .0000005f)
                            break;
                }
            }
            // Polar rotation by torque iteration. Warm-start each local step with the
            // previous frame and couple adjacent frames to resist changes in bending.
            private void Local()
            {
                for (int v = 0; v < count; v++)
                {
                    int i = active[v];
                    Vector3 x = default, y = default, z = default;
                    for (int k = start[i]; k < start[i + 1]; k++)
                    {
                        ref readonly var a = ref links[k];
                        var deformed = (a.Rest + (delta[i] - delta[a.Other])) * (a.Weight * a.Scale);
                        x += deformed * a.Rest.x;
                        y += deformed * a.Rest.y;
                        z += deformed * a.Rest.z;
                        if (bend > 0)
                        {
                            float w = bend * bend * a.Weight * a.Rest.sqrMagnitude * .4f;
                            var neighbor = rotations[a.Other];
                            x += (neighbor * Vector3.right) * w;
                            y += (neighbor * Vector3.up) * w;
                            z += (neighbor * Vector3.forward) * w;
                        }
                    }
                    if (inertia[i] < 1e-16f)
                        continue;
                    var q = rotations[i];
                    for (int step = 0; step < 5; step++)
                    {
                        var a = q * Vector3.right;
                        var b = q * Vector3.up;
                        var d = q * Vector3.forward;
                        float trace = Vector3.Dot(a, x) + Vector3.Dot(b, y) + Vector3.Dot(d, z);
                        var omega = (Vector3.Cross(a, x) + Vector3.Cross(b, y) + Vector3.Cross(d, z)) /
                                    Mathf.Max(.1f * inertia[i], Mathf.Abs(trace));
                        if (omega.sqrMagnitude < 1e-10f)
                            break;
                        omega = Vector3.ClampMagnitude(omega, .5f) * .5f;
                        q = (new Quaternion(omega.x, omega.y, omega.z, 1) * q).normalized;
                    }
                    rotations[i] = q;
                }
                for (int v = 0; v < count; v++)
                {
                    int i = active[v];
                    var sum = target[i];
                    for (int k = start[i]; k < start[i + 1]; k++)
                    {
                        ref readonly var e = ref links[k];
                        var rotated = (rotations[i] * e.Rest + rotations[e.Other] * e.Rest) * (.5f * e.Scale);
                        sum += (rotated - e.Rest) * e.Weight;
                    }
                    rhs[i] = sum;
                }
            }

            private float Global(bool reverse)
            {
                float maxStep = 0;
                for (int v = 0; v < count; v++)
                {
                    int i = active[reverse ? count - 1 - v : v];
                    var sum = rhs[i];
                    for (int k = start[i]; k < start[i + 1]; k++)
                    {
                        ref readonly var link = ref links[k];
                        sum += delta[link.Other] * link.Weight;
                    }
                    var next = Vector3.ClampMagnitude(sum * diagonal[i], cap[i]);
                    float excess = -Vector3.Dot(next, normal[i]) - slack[i];
                    if (excess > 0)
                        next += normal[i] * excess;
                    maxStep = Mathf.Max(maxStep, (delta[i] - next).sqrMagnitude);
                    delta[i] = next;
                }
                return maxStep;
            }
        }
    }
}
