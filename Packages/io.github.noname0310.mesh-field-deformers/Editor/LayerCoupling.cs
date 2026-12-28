using System;
using System.Collections.Generic;
using Unity.Burst;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Each vertex has one scalar displacement along its own surface direction.
    // An attachment couples one vertex to three on another renderer. No shared
    // indices, UV layout, bind poses or matching subdivision levels are needed.
    [BurstCompile]
    internal sealed class LayerCoupling
    {
        // Snapshot renderer-specific choices on the main thread. The solve
        // only reads numerical data, including when running off the editor thread.
        private readonly float[] gaps;
        private readonly bool[] repair;
        private readonly float indent, bulge;
        private readonly bool preventFoldovers;
        private readonly bool resolve;
        private bool initialized;
        private readonly ContactSurface[] surfaces;
        private readonly int[] level, gate, start;
        private readonly int layerMask;
        private readonly Dictionary<int, Link[]> attachments = new();
        private readonly List<(int low, int high, SurfaceContact.Crossing[] hits)> repairs = new();
        private float[] relief, fringe;
        private readonly float[] x, lower, upper, mobility;
        private readonly float[] attachment;
        private float[] multipliers = Array.Empty<float>();
        private readonly Bounds[] bounds;
        private readonly float capture;
        internal GarmentFit[] Settled { get; private set; }

        internal LayerCoupling(ContactDeformation settings, ContactSurface[] surfaces, int[] level, int[] gate)
        {
            indent = Mathf.Max(.1f, settings.MaximumIndentMm) * .001f;
            bulge = Mathf.Max(0, settings.MaximumBulgeMm) * .001f;
            preventFoldovers = settings.PreventFoldovers;
            resolve = settings.ResolvePenetration;
            gaps = new float[settings.AdditionalLayers.Count];
            for (int i = 0; i < gaps.Length; i++)
                gaps[i] = settings.AdditionalLayers[i]?.GapMm ?? 0;
            repair = new bool[surfaces.Length];
            this.surfaces = surfaces;
            this.level = level;
            this.gate = gate;
            capture = Mathf.Max(.0001f, settings.CaptureMm * .001f);
            int n = surfaces.Length;
            start = new int[n + 1];
            attachment = new float[n];
            bounds = new Bounds[n];
            for (int i = 0; i < n; i++)
            {
                var g = surfaces[i].G;
                if (level[i] > 0)
                {
                    var layer = settings.AdditionalLayers[level[i] - 1];
                    attachment[i] = layer.AttachmentFor(surfaces[i].Original);
                    repair[i] = layer.FixesInitialPenetration(surfaces[i].Original);
                }
                start[i + 1] = checked(start[i] + g.Count);
                layerMask |= gate[i];
            }
            x = new float[start[n]];
            lower = new float[x.Length];
            upper = new float[x.Length];
            mobility = new float[x.Length];
        }

        private void PrepareSurfaces()
        {
            int n = surfaces.Length;
            for (int i = 0; i < n; i++)
            {
                var g = surfaces[i].G;
                if (!g.HasSurface)
                    continue;
                var b = new Bounds(g.P[0], Vector3.zero);
                for (int j = 1; j < g.Count; j++)
                    b.Encapsulate(g.P[j]);
                b.Expand(2 * capture);
                bounds[i] = b;
                _ = g.Field;
            }
            // One coupling instance belongs to a sampled pose. Reuse its
            // initial triangle pairs across masks, never across body shapes.
            for (int layer = 1; layer <= gaps.Length; layer++)
                for (int i = 0; i < n; i++)
                {
                    if (level[i] != layer || !repair[i])
                        continue;
                    for (int j = 0; j < n; j++)
                    {
                        if (level[j] != layer - 1 || !bounds[i].Intersects(bounds[j]))
                            continue;
                        var hits = SurfaceContact.InitialCrossings(surfaces[j], surfaces[i], Gap(i), capture);
                        if (hits.Length != 0)
                            repairs.Add((j, i, hits));
                    }
                }
        }

        private bool Enabled(int i, int mask) => (gate[i] & mask) == gate[i] && surfaces[i].G.HasSurface;
        private float Gap(int i) => Mathf.Max(0, gaps[level[i] - 1]) * .001f;

        private float Follow(int i, int vertex) =>
            attachment[i] * (surfaces[i].TrimSupport?[vertex] ?? 1);

        private struct Link
        {
            internal int A, B, C, D;
            internal Vector3 Blend;
            internal float Normal, Limit, Compliance;
        }

        private Link[] Bind(int mask)
        {
            mask &= layerMask;
            if (attachments.TryGetValue(mask, out var existing))
                return existing;
            var rows = new List<Link>();
            var candidates = new List<int>();
            for (int i = 0; i < surfaces.Length; i++)
            {
                if (level[i] == 0 || !Enabled(i, mask))
                    continue;
                candidates.Clear();
                for (int j = 0; j < surfaces.Length; j++)
                    if (level[j] < level[i] && Enabled(j, mask) && bounds[i].Intersects(bounds[j]))
                        candidates.Add(j);
                if (candidates.Count == 0)
                    continue;
                candidates.Sort((a, b) => level[a] != level[b] ? level[b].CompareTo(level[a]) : a.CompareTo(b));
                var high = surfaces[i];
                var g = high.G;
                var block = new Link[g.Count];
                float gap = Gap(i);
                SurfaceWork.For(g.Count, (_, first, end) =>
                {
                    for (int v = first; v < end; v++)
                    {
                        if (g.Rep[v] != v || g.Neighbors[v].Count == 0)
                            continue;
                        // Relax only the spring that follows the lower surface.
                        // The unilateral gap constraint is still hard.
                        float strength = Follow(i, v);
                        float compliance = strength <= 0 ? -1 : .025f + 2 * (1 - strength) / strength;
                        int best = -1;
                        float range = capture;
                        var request = g.FitDelta == null
                            ? new SupportRequest(SupportUse.Layer, high.Direction[v], default, default, false)
                            : new SupportRequest(SupportUse.Layer, high.Direction[v], high.Branches?[v] ?? default,
                                                 high.Weights?[v] ?? default, resolve);
                        foreach (int j in candidates)
                        {
                            if (range <= 0 || level[j] < best)
                                break;
                            var low = surfaces[j];
                            var l = low.G;
                            if (!new ContactSupport(low).Find(g.P[v], range, request, out var contact))
                                continue;
                            int f = contact.Face;
                            var b = contact.Bary;
                            var normal = contact.Normal;
                            float dot = Vector3.Dot(normal, high.Direction[v]);
                            float offset = contact.Height;
                            int a = l.Rep[l.ContactTriangles[3 * f]];
                            int p = l.Rep[l.ContactTriangles[3 * f + 1]];
                            int q = l.Rep[l.ContactTriangles[3 * f + 2]];
                            var blend = new Vector3(Vector3.Dot(normal, low.Direction[a]) * b.x,
                                                    Vector3.Dot(normal, low.Direction[p]) * b.y,
                                                    Vector3.Dot(normal, low.Direction[q]) * b.z);
                            if (Mathf.Min(blend.x, Mathf.Min(blend.y, blend.z)) < -.00001f)
                                continue;
                            best = level[j];
                            range = contact.Distance;
                            block[v] = new Link { A = start[j] + a, B = start[j] + p, C = start[j] + q,
                                                  D = start[i] + v, Blend = blend, Normal = dot,
                                                  Limit = offset - gap, Compliance = compliance };
                        }
                    }
                });
                foreach (var row in block)
                    if (row.Normal > 0)
                        rows.Add(row);
            }
            return attachments[mask] = rows.ToArray();
        }

        // Project the independent pressure/strain solutions into one joint
        // displacement space. The interval above each vertex conservatively
        // reserves slack in every active outer contact, including shared ones.
        internal unsafe float Solve(int mask, ContactSolution[] results, List<SurfaceContact>[] contacts, bool checkPull)
        {
            Settled = null;
            // With the last lining hidden the bare solve is already final.
            // Do not build the attachment graph or reserve clearance for it.
            int top = 0;
            for (int i = 0; i < surfaces.Length; i++)
                if (level[i] > top && Enabled(i, mask))
                    top = level[i];
            if (top == 0)
                return 0;

            if (!initialized)
            {
                PrepareSurfaces();
                initialized = true;
            }
            var rows = Bind(mask);
            for (int i = 0; i < surfaces.Length; i++)
            {
                if (!Enabled(i, mask))
                    continue;
                var s = surfaces[i];
                var u = results[i].Displacement;
                int offset = start[i];
                for (int v = 0; v < u.Length; v++)
                {
                    int k = offset + v;
                    float freedom = (1 - Mathf.Clamp01(s.Pin[v])) * s.Flexibility;
                    x[k] = u[v];
                    mobility[k] = freedom * Mathf.Lerp(.15f, 1, s.Softness[v]);
                    lower[k] = Mathf.Min(u[v], s.InwardBound(v, indent * freedom));
                    upper[k] = Mathf.Max(u[v], bulge * freedom);
                    // A fitted layer can release its own pull against a rigid
                    // support, even with the outward bulge budget set to zero.
                    if (s.G.FitDelta != null)
                        upper[k] = Mathf.Max(upper[k], -Vector3.Dot(s.G.FitDelta[v], s.Direction[v]));
                }
                fixed (float* values = u, bounds = upper)
                foreach (var set in contacts[i])
                    fixed (ContactPlane* rowsForSurface = set.Planes)
                        ReserveClearance(rowsForSurface, set.Planes.Length, values, bounds + offset);
            }
            if (rows.Length != 0)
            {
                if (multipliers.Length < rows.Length)
                    multipliers = new float[rows.Length];
                else
                    Array.Clear(multipliers, 0, rows.Length);
                fixed (float* v = x, mass = mobility, lo = lower, hi = upper, dual = multipliers)
                fixed (Link* links = rows)
                    Project(v, mass, lo, hi, links, dual, rows.Length);
            }

            foreach (var repair in repairs)
            {
                if (!Enabled(repair.low, mask) || !Enabled(repair.high, mask))
                    continue;
                // A thin lining can reach its inversion limit well before
                // the requested indentation. Use its feasible displacement
                // when deciding how much space is needed above it.
                if (preventFoldovers)
                {
                    int i = repair.low;
                    var u = results[i].Displacement;
                    Array.Copy(x, start[i], u, 0, u.Length);
                    ApplyMotion(i, results[i]);
                    Array.Copy(u, 0, x, start[i], u.Length);
                }
                RelaxInitialCrossings(repair.low, repair.high, repair.hits);
            }

            // Refit only after all surfaces have moved. A vertex attachment
            // alone cannot see crossed edges or a face spanning a curved patch.
            float residual = Settle(mask, results, top, checkPull);
            for (int i = 0; i < results.Length; i++)
                results[i]?.Measure(contacts[i]);
            return residual;
        }

        // Store one dominant support for each covered lower vertex. A slider
        // drag can then transfer motion in descending layer order with no BVH,
        // no retained pose snapshots and no per-iteration allocations.
        internal sealed class Draft
        {
            private struct Binding
            {
                internal int Source, Vertex;
                internal float Strength, Follow, Slack, Min, Max;
            }

            private readonly Binding[][] map;
            private readonly int[] level;
            private readonly float[] gaps;

            internal Draft(LayerCoupling solve, ContactSolution[] current)
            {
                level = solve.level;
                map = new Binding[level.Length][];
                gaps = solve.gaps;
                foreach (var link in solve.Bind(0))
                {
                    int i = Array.BinarySearch(solve.start, link.D);
                    if (i < 0)
                        i = ~i - 1;
                    Insert(link.A, link.Blend.x);
                    Insert(link.B, link.Blend.y);
                    Insert(link.C, link.Blend.z);

                    void Insert(int k, float influence)
                    {
                        if (influence <= 0)
                            return;
                        int j = Array.BinarySearch(solve.start, k);
                        if (j < 0)
                            j = ~j - 1;
                        int v = k - solve.start[j];
                        var s = solve.surfaces[j];
                        if (s.Pin[v] >= 1)
                            return;
                        map[j] ??= new Binding[s.G.Count];
                        ref var old = ref map[j][v];
                        if (old.Strength >= influence)
                            return;
                        float d = current[j].Displacement[v];
                        float freedom = (1 - s.Pin[v]) * s.Flexibility;
                        old = new Binding
                        {
                            Source = i, Vertex = link.D - solve.start[i], Strength = influence,
                            Follow = freedom * solve.Follow(i, link.D - solve.start[i]),
                            Slack = link.Limit, Min = solve.lower[k] - d, Max = solve.upper[k] - d
                        };
                    }
                }
            }

            internal void Apply(float[][] motion, float[] draft)
            {
                if (motion.Length != map.Length)
                    return;
                for (int i = map.Length - 1; i >= 0; i--)
                {
                    if (map[i] == null)
                        continue;
                    for (int v = 0; v < motion[i].Length; v++)
                    {
                        ref readonly var p = ref map[i][v];
                        if (p.Strength == 0)
                            continue;
                        int gap = level[p.Source] - 1;
                        float shift = motion[p.Source][p.Vertex];
                        float change = draft != null && gap < draft.Length ? (draft[gap] - gaps[gap]) * .001f : 0;
                        float current = motion[i][v];
                        float bound = shift - change + Mathf.Max(0, p.Slack);
                        float target = Mathf.Lerp(current, shift, p.Follow);
                        if (change < 0 && p.Slack <= 0)
                            target -= change * .5f;
                        motion[i][v] = Mathf.Clamp(Mathf.Min(target, bound), p.Min, Mathf.Max(p.Max, current));
                    }
                }
            }
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe void ReserveClearance(ContactPlane* planes, int count, float* u, float* limit)
        {
            for (int i = 0; i < count; i++)
            {
                ref readonly var p = ref planes[i];
                float sum = (float)((double)p.Coeff.x + p.Coeff.y + p.Coeff.z);
                if (sum < 1e-6f) continue;
                float room = Mathf.Max(0, -p.Residual(u)) / sum;
                if (p.Coeff.x > 0) limit[p.A] = Mathf.Min(limit[p.A], u[p.A] + room);
                if (p.Coeff.y > 0) limit[p.B] = Mathf.Min(limit[p.B], u[p.B] + room);
                if (p.Coeff.z > 0) limit[p.C] = Mathf.Min(limit[p.C], u[p.C] + room);
            }
        }

        // Project the residual after the ordinary joint solve. Outward relief
        // uses the opposite sign in the same bounded solver as inward pressure.
        // The subsequent top-down refit checks higher layers and foldovers.
        private void RelaxInitialCrossings(int low, int high, SurfaceContact.Crossing[] hits)
        {
            var g = surfaces[high].G;
            if (relief == null || relief.Length != g.Count)
            {
                relief = new float[g.Count];
                fringe = new float[g.Count];
            }
            else
                Array.Clear(relief, 0, relief.Length);
            int off = start[high];
            var travel = new Travel(off, x, upper);
            bool changed = false;
            foreach (ref readonly var hit in hits.AsSpan())
            {
                ref readonly var lo = ref hit.Lower;
                ref readonly var hi = ref hit.Upper;
                float miss = Projected(lo, start[low]) - Projected(hi, off) - lo.Limit;
                if (miss <= 1e-6f)
                    continue;
                var row = new ContactPlane(hi.A, hi.B, hi.C, hi.Coeff, -miss, 0);
                Correct(row, relief, travel);
                changed = true;
            }
            if (!changed)
                return;
            Spread(g, relief, fringe, travel);
            Spread(g, fringe, relief, travel);
            for (int i = 0; i < g.Count; i++)
                x[off + i] -= relief[i];

            float Projected(in ContactPlane p, int offset) =>
                p.Coeff.x * x[offset + p.A] + p.Coeff.y * x[offset + p.B] + p.Coeff.z * x[offset + p.C];
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe void Project(float* v, float* mass, float* lo, float* hi, Link* links,
                                           float* dual, int count)
        {
            for (int pass = 0; pass < 20; pass++)
            {
                float peak = 0;
                for (int n = 0; n < count; n++)
                {
                    int k = (pass & 1) == 0 ? n : count - 1 - n;
                    ref readonly var p = ref links[k];
                    int a = p.A, b = p.B, c = p.C, d = p.D;
                    float u = p.Blend.x, w = p.Blend.y, t = p.Blend.z, h = p.Normal;
                    float sep = u * v[a] + w * v[b] + t * v[c] - h * v[d];
                    bool gap = sep > p.Limit;
                    if (!gap && p.Compliance < 0)
                        continue;
                    float alpha = gap ? 0 : p.Compliance;
                    float err = sep - (gap ? p.Limit : Mathf.Min(0, p.Limit)) - alpha * dual[k];
                    float ma = v[a] <= lo[a] && err > 0 || v[a] >= hi[a] && err < 0 ? 0 : mass[a];
                    float mb = v[b] <= lo[b] && err > 0 || v[b] >= hi[b] && err < 0 ? 0 : mass[b];
                    float mc = v[c] <= lo[c] && err > 0 || v[c] >= hi[c] && err < 0 ? 0 : mass[c];
                    float md = v[d] >= hi[d] && err > 0 || v[d] <= lo[d] && err < 0 ? 0 : mass[d];
                    float den = ma*u*u + mb*w*w + mc*t*t + md*h*h + alpha;
                    if (den < 1e-9f)
                        continue;
                    float step = err / den;
                    if (!gap)
                        dual[k] += step;
                    v[a] = Mathf.Clamp(v[a] - step * ma * u, lo[a], hi[a]);
                    v[b] = Mathf.Clamp(v[b] - step * mb * w, lo[b], hi[b]);
                    v[c] = Mathf.Clamp(v[c] - step * mc * t, lo[c], hi[c]);
                    v[d] = Mathf.Clamp(v[d] + step * md * h, lo[d], hi[d]);
                    peak = Mathf.Max(peak, Mathf.Abs(err));
                }
                if (peak < 1e-6f)
                    break;
            }
        }

        private void ApplyMotion(int index, ContactSolution result)
        {
            var surface = surfaces[index];
            var g = surface.G;
            var u = result.Displacement;
            var delta = result.Delta;
            if (preventFoldovers)
                SurfaceOrientation.ProjectRepair(g, surface.Direction, u);
            for (int v = 0; v < g.Count; v++)
                delta[v] = surface.Direction[g.Rep[v]] * u[g.Rep[v]];
            if (preventFoldovers)
            {
                var scale = SurfaceOrientation.Limit(g.Unfitted ?? g, delta, g.FitDelta);
                if (scale != null)
                    for (int v = 0; v < g.Count; v++)
                        u[v] *= scale[v];
            }
            if (g.FitDelta != null)
                for (int v = 0; v < g.Count; v++)
                    delta[v] += g.FitDelta[v];
            g.Scatter(u);
        }

        private float Settle(int mask, ContactSolution[] results, int top, bool checkPull)
        {
            float residual = 0;
            var covers = new GarmentFit[surfaces.Length];
            for (int layer = top; layer >= 0; layer--)
            {
                for (int i = 0; i < surfaces.Length; i++)
                {
                    if (level[i] != layer || !Enabled(i, mask))
                        continue;
                    var surface = surfaces[i];
                    var g = surface.G;
                    var result = results[i];
                    var delta = result.Delta;
                    var positions = new Vector3[g.Count];
                    var u = result.Displacement;
                    int offset = start[i];
                    Array.Copy(x, offset, u, 0, u.Length);
                    var travel = new Travel(offset, lower, u, local: true);
                    float[] changes = null, band = null;
                    var scratch = new List<ContactPlane[]>();
                    var checks = new SurfaceContact.Recheck[covers.Length];
                    for (int pass = 0; ; pass++)
                    {
                        // The projections share the first buffer as an immutable
                        // reference. Only subsequent passes reuse writable storage.
                        if (pass == 1)
                            positions = new Vector3[g.Count];
                        ApplyMotion(i, result);
                        var initial = (g.Unfitted ?? g).P;
                        for (int v = 0; v < g.Count; v++)
                            positions[v] = initial[v] + delta[v];
                        scratch.Clear();
                        float miss = 0;
                        for (int j = 0; j < covers.Length; j++)
                        {
                            if (level[j] <= layer || covers[j] == null || !bounds[i].Intersects(bounds[j]))
                                continue;
                            checks[j] ??= new SurfaceContact.Recheck(surface, covers[j], Gap(j),
                                Mathf.Min(capture, Mathf.Max(.003f, 3 * Gap(j))));
                            var rows = checks[j].Sample(positions);
                            if (rows.Length == 0)
                                continue;
                            scratch.Add(rows);
                            foreach (var row in rows)
                                miss = Mathf.Max(miss, -row.Limit);
                        }
                        if (miss < .00001f || pass >= 4)
                        {
                            residual = Mathf.Max(residual, miss);
                            break;
                        }
                        // All coefficients on the lower side are nonnegative.
                        // A final inward projection cannot undo an outer constraint.
                        changes ??= new float[g.Count];
                        Array.Clear(changes, 0, changes.Length);
                        foreach (var block in scratch)
                            foreach (var p in block)
                                Correct(p, changes, travel);
                        // A hard correction at one corner of a thin triangle
                        // can invert it. Limit the slope by extending only
                        // the inward correction, respecting all travel limits.
                        band ??= new float[g.Count];
                        Spread(g, changes, band, travel);
                        Spread(g, band, changes, travel);
                        bool moved = false;
                        for (int v = 0; v < g.Count; v++)
                        {
                            moved |= changes[v] < -1e-8f;
                            u[v] += changes[v];
                        }
                        if (!moved)
                        {
                            residual = Mathf.Max(residual, miss);
                            break;
                        }
                    }
                    if (layer > 0 || checkPull)
                        covers[i] = new GarmentFit(surface, positions, g.Field);
                }
            }
            if (checkPull)
                Settled = covers;
            return residual;
        }

        // Signed lower bound on the step. The inward solve works on a
        // single surface, the outward solve on the global displacement array.
        private readonly struct Travel
        {
            internal readonly int Offset;
            private readonly int other;
            private readonly float[] left, right;

            internal Travel(int offset, float[] left, float[] right, bool local = false)
            {
                Offset = offset;
                this.left = left;
                this.right = right;
                other = local ? 0 : offset;
            }

            internal float Limit(int i) => left[Offset + i] - right[other + i];
        }

        private void Spread(SurfaceGraph g, float[] src, float[] dst, in Travel travel)
        {
            Array.Copy(src, dst, src.Length);
            for (int i = 0; i < src.Length; i++)
            {
                if (src[i] >= -.000001f || g.Rep[i] != i)
                    continue;
                foreach (int j in g.Neighbors[i])
                {
                    if (dst[j] <= src[i] || mobility[travel.Offset + j] <= 0)
                        continue;
                    float limit = Mathf.Max(travel.Limit(j),
                                            src[i] + .18f * (g.P[i] - g.P[j]).magnitude);
                    dst[j] = Mathf.Min(dst[j], limit);
                }
            }
        }

        private void Correct(in ContactPlane p, float[] change, in Travel travel)
        {
            int a = p.A, b = p.B, c = p.C;
            int off = travel.Offset;
            float l = p.Coeff.x, m = p.Coeff.y, n = p.Coeff.z;
            for (int pass = 0; pass < 3; pass++)
            {
                float err = p.Residual(change);
                if (err < 1e-7f)
                    break;
                float la = travel.Limit(a), lb = travel.Limit(b), lc = travel.Limit(c);
                float ma = change[a] > la ? mobility[off+a] * l : 0;
                float mb = change[b] > lb ? mobility[off+b] * m : 0;
                float mc = change[c] > lc ? mobility[off+c] * n : 0;
                float den = ma*l + mb*m + mc*n;
                if (den < 1e-9f)
                    break;
                // Do not let the last mobile corner spend its entire
                // travel on a tiny coefficient after another corner pins.
                float h = Mathf.Min(err / den, .0015f / Mathf.Max(ma, Mathf.Max(mb, mc)));
                change[a] = Mathf.Max(la, change[a] - h * ma);
                change[b] = Mathf.Max(lb, change[b] - h * mb);
                change[c] = Mathf.Max(lc, change[c] - h * mc);
            }
        }
    }
}
