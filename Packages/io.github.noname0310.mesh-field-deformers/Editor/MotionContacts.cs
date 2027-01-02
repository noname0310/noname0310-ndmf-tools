using System.Collections.Generic;
using UnityEngine;
using Stencil = Noname.AvatarTools.Editor.MotionClearance.Stencil;

namespace Noname.AvatarTools.Editor
{
    internal sealed partial class ContactWeightField
    {
        private readonly MotionJoints motion;
        private readonly bool canRelease;
        private readonly bool preventFolds;
        private readonly Vector3[] pullDirection;

        // All profiles share a skin. Fit it once, in stack order, using only
        // gates which can coexist. Do not enumerate new toggle permutations.
        private void Protect(List<ContactWeightField> stack, ContactAnimation animation,
                             Dictionary<(ContactWeightField, int), Support> cache,
                             Dictionary<(MotionJoints, ContactSkin), MotionJoints.Field> donors)
        {
            if (layer == 0 || motion == null || motion.Count == 0 || skin == null) return;
            var field = new MotionJoints.Field(motion, skin, graph.Count);
            if (field.Rows.Length == 0) return;
            var checks = new MotionContacts(this, field);
            int initial = gate | animation.Compatible(gate, animation.InitialMask);
            var masks = new List<int> { initial };
            if (gate != initial) masks.Add(gate);
            foreach (var key in terms.Keys)
                if (key.Item1 == output && (key.Item2 & gate) == gate && !masks.Contains(key.Item2) &&
                    animation.Compatible(gate, key.Item2) == key.Item2)
                    masks.Add(key.Item2);

            foreach (var lower in stack)
            {
                if (lower.layer >= layer) break;
                if (!lower.graph.HasSurface || !masks.Exists(mask => (mask & lower.gate) == lower.gate)) continue;
                checks.AddOriginal(lower.graph);
                if (lower.skin == null) continue;
                if (!donors.TryGetValue((motion, lower.skin), out var donor))
                    donors.Add((motion, lower.skin), donor = new MotionJoints.Field(motion, lower.skin, lower.graph.Count));
                if (!field.Overlaps(donor)) continue;
                var seen = new HashSet<(Support, Support)>();
                foreach (int mask in masks)
                {
                    if ((lower.gate & mask) != lower.gate) continue;
                    var low = lower.At(mask, cache);
                    if (low.Field == null) continue;
                    var high = At(mask, cache);
                    if (!seen.Add((high, low))) continue;
                    var support = new ContactSupport(low.Field, low.Points, low.Faces,
                        boneField.Sample(lower.graph, lower.output.Original),
                        boneField.Weights(lower.graph, lower.output.Original));
                    checks.Scan(high, lower.graph, donor, support);
                }
            }
            checks.Apply();
            skin.Scatter(graph.Rep);
            // A surface can be a garment here and the next garment's support.
            // Its next tree must include its released pull.
            if (output.Release == null) return;
            var stale = new List<int>();
            foreach (var key in cache.Keys)
                if (key.Item1 == this) stale.Add(key.Item2);
            foreach (int key in stale) cache.Remove((this, key));
        }

        private sealed class MotionContacts
        {
            private readonly ContactWeightField target;
            private readonly SurfaceGraph g;
            private readonly MotionJoints.Field upper;
            private readonly MotionClearance constraints = new();
            private readonly bool[] writable;
            private readonly float[] limits;
            private readonly Load[] loads;
            private readonly int[] active;
            private readonly List<SurfaceGraph> originals = new();
            private readonly List<(Support shell, ContactSupport support)> surfaces = new();
            private int count;

            internal void AddOriginal(SurfaceGraph graph) => originals.Add(graph);

            private struct Load
            {
                internal float Original, Fitted;
                internal Vector3 Change;
                internal bool Active;
            }

            internal MotionContacts(ContactWeightField target, MotionJoints.Field field)
            {
                this.target = target;
                upper = field;
                g = target.graph;
                limits = new float[g.Count];
                writable = new bool[g.Count];
                loads = new Load[target.motion.Count];
                active = new int[loads.Length];
                for (int i = 0; i < g.Count; i++)
                {
                    if (g.Rep[i] != i || target.pins[i] >= 1) continue;
                    writable[i] = target.skin.CanRetain(i);
                    if (target.canRelease) limits[i] = 1 - Mathf.Clamp01(target.pins[i]);
                }
            }

            private readonly List<Stencil> samples = new();
            private SupportPoint?[] hits;

            private void PrepareSamples()
            {
                // A change of normals or bone weights can occur in the middle
                // of an edge. Include edge midpoints and face interiors in the
                // moving patch, even if none of its corners are in contact.
                var faces = g.ContactTriangles;
                for (int i = 0; i < g.Count; i++)
                {
                    if (g.Rep[i] != i || g.Area[i] <= 0 || !upper.Moving(i)) continue;
                    samples.Add(new Stencil(i, i, i, Vector3.right));
                }
                for (int i = 0; i < faces.Length; i += 3)
                {
                    int a = g.Rep[faces[i]], b = g.Rep[faces[i + 1]], c = g.Rep[faces[i + 2]];
                    if (!upper.Moving(a) && !upper.Moving(b) && !upper.Moving(c)) continue;
                    if (a == b || a == c || b == c) continue;
                    samples.Add(new Stencil(a, b, c, Vector3.one / 3));
                    Edge(a, b);
                    Edge(b, c);
                    Edge(c, a);
                }

                void Edge(int a, int b)
                {
                    if (a > b && g.Edges.TryGetValue(SurfaceGraph.Key(a, b), out var n) && n > 1) return;
                    if (upper.Moving(a) || upper.Moving(b)) samples.Add(new Stencil(a, b, b, new Vector3(.5f, .5f, 0)));
                }
            }

            internal void Scan(Support shell, SurfaceGraph lower, MotionJoints.Field donor, ContactSupport support)
            {
                if (shell.Field == null) return;
                if (target.canRelease) surfaces.Add((shell, support));
                var fitted = shell.Points;
                if (samples.Count == 0) PrepareSamples();
                var faces = g.ContactTriangles;
                int size = samples.Count + lower.Count;
                // The two nearest-surface queries only read the snapshots.
                // Stage a bounded window of their results, then accumulate
                // in the original order so worker scheduling cannot alter
                // the contact constraints, corner limits or weight solve.
                const int window = 16384;
                if (hits == null || hits.Length < Mathf.Min(size, window))
                    hits = new SupportPoint?[Mathf.Min(size, window)];
                for (int offset = 0; offset < size; offset += window)
                {
                    int length = Mathf.Min(window, size - offset);
                    SurfaceWork.For(length, (_, begin, end) =>
                    {
                        for (int j = begin; j < end; j++)
                        {
                            int i = offset + j;
                            hits[j] = i < samples.Count ? Sample(samples[i]) : Reverse(i - samples.Count);
                        }
                    });
                    for (int j = 0; j < length; j++)
                    {
                        if (!(hits[j] is SupportPoint hit)) continue;
                        int i = offset + j;
                        int k = hit.Face * 3;
                        if (i < samples.Count)
                        {
                            var low = new Stencil(support.Faces[k], support.Faces[k+1], support.Faces[k+2], hit.Bary);
                            Pair(samples[i], low, hit.Normal, hit.Height);
                        }
                        else
                        {
                            int v = i - samples.Count;
                            var high = new Stencil(g.Rep[faces[k]], g.Rep[faces[k+1]], g.Rep[faces[k+2]], hit.Bary);
                            Pair(high, new Stencil(v, v, v, Vector3.right), hit.Normal, hit.Height);
                        }
                    }
                }

                // The lower surface can carry a much finer weight field than
                // the garment. Project its moving vertices back into the actual
                // garment triangle as well. Compare along the supporting normal
                // rather than a possibly inverted lining normal.
                SupportPoint? Reverse(int v)
                {
                    if (!donor.Moving(v) || lower.Rep[v] != v || lower.Area[v] <= 0) return null;
                    var q = support.Points[v];
                    if (!shell.Field.Closest(q, MotionClearance.ContactRadius, out int tri, out var bary,
                                             out var normal, out float distance)) return null;
                    int k = tri * 3;
                    int a = g.Rep[faces[k]], b = g.Rep[faces[k + 1]], c = g.Rep[faces[k + 2]];
                    if (!upper.Moving(a) && !upper.Moving(b) && !upper.Moving(c)) return null;
                    if (target.branches != null && support.Branches != null &&
                        support.Branches[v].Conflicts(ContactBranch.Sample(target.branches[a], target.branches[b],
                                                                           target.branches[c], bary))) return null;
                    var n = lower.N[v];
                    if (Mathf.Abs(Vector3.Dot(normal, n)) < .35f) return null;
                    var high = new Stencil(a, b, c, bary);
                    float height = Vector3.Dot(high.Point(fitted) - q, n);
                    if (height < -.0001f || (distance > .00025f && height < .5f * distance)) return null;
                    return new SupportPoint(tri, bary, n, distance, height);
                }

                SupportPoint? Sample(Stencil face)
                {
                    int a = face.A, b = face.B, c = face.C;
                    Vector3 p = face.Point(fitted);
                    var branch = target.branches;
                    var w = target.weights;
                    ContactWeights mix = default;
                    if (w != null)
                    {
                        mix.Blend(w[a], face.Bary.x);
                        mix.Blend(w[b], face.Bary.y);
                        mix.Blend(w[c], face.Bary.z);
                    }
                    var request = new SupportRequest(SupportUse.Layer, face.Point(g.N).normalized,
                        branch == null ? default : ContactBranch.Sample(branch[a], branch[b], branch[c], face.Bary),
                        mix, true);
                    if (!support.Find(p, MotionClearance.ContactRadius, request, out var hit)) return null;
                    // Outside an open boundary, the closest point is on the
                    // edge of a different panel. Do not use its weight field.
                    if (hit.Distance > .00025f && Mathf.Abs(hit.Height) < hit.Distance * .45f) return null;
                    return hit;
                }

                void Pair(Stencil face, Stencil low, Vector3 normal, float height)
                {
                    int a = face.A, b = face.B, c = face.C;
                    Vector3 p = face.Point(fitted);
                    float oldGap = Vector3.Dot(face.Point(g.P) - low.Point(lower.P), normal);
                    // A motion away from a pre-existing intersection is an
                    // escape, not an inward fit, even if the cloth has a
                    // reversed lining or a sharp change in its normal.
                    if (oldGap < -.0001f && oldGap < height)
                    {
                        limits[a] = limits[b] = limits[c] = 0;
                        writable[a] = writable[b] = writable[c] = false;
                        return;
                    }
                    Gather(upper, a, face.Bary.x, 0);
                    Gather(upper, b, face.Bary.y, 1);
                    Gather(upper, c, face.Bary.z, 2);
                    Gather(donor, low.A, -low.Bary.x, -1);
                    Gather(donor, low.B, -low.Bary.y, -1);
                    Gather(donor, low.C, -low.Bary.z, -1);
                    int first = constraints.Begin;
                    for (int k = 0; k < count; k++)
                    {
                        int id = active[k];
                        var row = loads[id];
                        loads[id] = default;
                        if (!donor.Present[id] || !upper.Present[id]) continue;
                        float travel = target.motion[id].Travel(p, normal);
                        constraints.Add(new MotionClearance.Term(row.Original * travel, row.Fitted * travel,
                                                                row.Change * travel));
                    }
                    count = 0;
                    if (first == constraints.Begin) return;
                    var gain = Vector3.Scale(face.Bary, new Vector3(Inward(a), Inward(b), Inward(c)));
                    constraints.Constrain(face, first, gain, height, oldGap);

                    float Inward(int v)
                    {
                        var d = g.P[v] - fitted[v];
                        var length = d.magnitude;
                        if (length < 1e-7f) return 0;
                        return Mathf.Max(0, Vector3.Dot(d, normal)) *
                               Mathf.Min(1, MotionClearance.MaxRelease / length);
                    }
                }
            }

            private void Gather(MotionJoints.Field field, int v, float factor, int column)
            {
                if (factor == 0) return;
                for (int j = field.Start[v]; j < field.Start[v + 1]; j++)
                {
                    var entry = field.Rows[j];
                    ref var row = ref loads[entry.Joint];
                    if (!row.Active)
                    {
                        active[count++] = entry.Joint;
                        row.Active = true;
                    }
                    row.Original += entry.Original * factor;
                    row.Fitted += entry.Fitted * factor;
                    if (column >= 0 && writable[v])
                        row.Change[column] += (entry.Original - entry.Fitted) * factor;
                }
            }

            // Near self-contact the closest fitted face may be on the far
            // side of a crease. Verify containment in the original shell as
            // well. Reverting either weights or displacement on an embedded
            // vertex could undo an earlier penetration repair.
            private bool Embedded(int i)
            {
                foreach (var original in originals)
                    if (original.Field.Enclosed(g.P[i])) return true;
                return false;
            }

            internal void Apply()
            {
                if (constraints.Count == 0) return;
                var retain = new float[g.Count];
                constraints.FitWeights(retain);
                for (int i = 0; i < retain.Length; i++)
                {
                    if (!writable[i] || (retain[i] > 0 && Embedded(i))) retain[i] = 0;
                    else if (retain[i] > 0) target.skin.Retain(i, retain[i]);
                }
                if (!target.canRelease) return;
                var release = new float[g.Count];
                constraints.Release(retain, limits, release);
                if (!System.Array.Exists(release, x => x > 0)) return;
                // Spread the lower bound, never average it away. Only welded
                // neighbours of this garment participate, respecting its pins.
                var next = new float[g.Count];
                for (int pass = 0; pass < 3; pass++)
                {
                    for (int i = 0; i < g.Count; i++)
                    {
                        if (limits[i] <= 0 || g.Neighbors[i].Count == 0) continue;
                        float average = 0, peak = 0;
                        foreach (int j in g.Neighbors[i])
                        {
                            average += release[j];
                            peak = Mathf.Max(peak, release[j]);
                        }
                        // Movement can slide a sample across its incident face.
                        // The first ring follows that footprint. Further rings
                        // only smooth the transition back to the fitted cloth.
                        float spread = pass == 0 ? .65f * peak : .85f * average / g.Neighbors[i].Count;
                        next[i] = Mathf.Clamp(spread, release[i], limits[i]);
                    }
                    (release, next) = (next, release);
                }
                foreach (var (shell, support) in surfaces)
                    LimitRelease(shell.Points, support, release);
                for (int i = 0; i < release.Length; i++)
                    if (release[i] > 0 && Embedded(i)) release[i] = 0;
                if (!System.Array.Exists(release, x => x > 0)) return;
                g.Scatter(release);
                target.output.Release = new PullRelease(g, target.pullDirection, release, target.preventFolds);
            }

            // A release toward one sheet can push the cloth into another, or
            // reverse a successful collision correction on a neighbouring
            // triangle. Check the proposed move against the closest physical
            // face, even if its weights could not act as a donor.
            private void LimitRelease(Vector3[] fitted, ContactSupport support, float[] release)
            {
                var faces = g.ContactTriangles;
                for (int k = 0; k < faces.Length; k += 3)
                {
                    int a = g.Rep[faces[k]], b = g.Rep[faces[k+1]], c = g.Rep[faces[k+2]];
                    if (release[a] <= 0 && release[b] <= 0 && release[c] <= 0) continue;
                    Check(new Stencil(a, b, c, Vector3.one / 3));
                    Edge(a, b);
                    Edge(b, c);
                    Edge(c, a);
                }
                for (int i = 0; i < g.Count; i++)
                    if (release[i] > 0) Check(new Stencil(i, i, i, Vector3.right));

                void Edge(int a, int b)
                {
                    if (release[a] <= 0 && release[b] <= 0) return;
                    if (a > b && g.Edges.TryGetValue(SurfaceGraph.Key(a, b), out var n) && n > 1) return;
                    Check(new Stencil(a, b, b, new Vector3(.5f, .5f, 0)));
                }

                void Check(Stencil face)
                {
                    Vector3 p = face.Point(fitted);
                    if (!support.Field.Closest(p, MotionClearance.ContactRadius, out int tri, out var w,
                                               out var n, out _)) return;
                    int j = tri * 3;
                    var low = new Stencil(support.Faces[j], support.Faces[j+1], support.Faces[j+2], w);
                    Vector3 offset = p - low.Point(support.Points);
                    float height = Vector3.Dot(offset, n);
                    if (offset.sqrMagnitude > 1e-10f)
                        n = height >= 0 ? offset.normalized : -offset.normalized;
                    Guard(face.A);
                    Guard(face.B);
                    Guard(face.C);
                    void Guard(int v)
                    {
                        if (release[v] <= 0) return;
                        var move = g.P[v] - fitted[v];
                        if (Vector3.Dot(move, n) < 0) release[v] = 0;
                    }
                }
            }
        }
    }

    // The same response is evaluated before decomposing each pose into
    // visibility terms. In particular, hidden and mutually exclusive garments
    // contribute no extra displacement to the body.
    internal sealed class PullRelease
    {
        private readonly SurfaceGraph graph;
        private readonly Vector3[] direction;
        private readonly float[] release;
        private readonly bool preventFolds;

        internal PullRelease(SurfaceGraph graph, Vector3[] direction, float[] release, bool preventFolds)
        {
            this.graph = graph;
            this.direction = direction;
            this.release = release;
            this.preventFolds = preventFolds;
        }

        internal Vector3[] Apply(Vector3[] motion)
        {
            Vector3[] result = null;
            for (int i = 0; i < motion.Length; i++)
            {
                if (!(release[i] > 0) || Vector3.Dot(motion[i], direction[i]) >= 0) continue;
                float length = motion[i].magnitude;
                if (!(length > 1e-7f)) continue;
                result ??= new Vector3[motion.Length];
                result[i] = -motion[i] * (release[i] * Mathf.Min(1, MotionClearance.MaxRelease / length));
            }
            if (result == null) return motion;
            if (preventFolds) SurfaceOrientation.Limit(graph, result, motion);
            for (int i = 0; i < motion.Length; i++) result[i] += motion[i];
            return result;
        }
    }
}
