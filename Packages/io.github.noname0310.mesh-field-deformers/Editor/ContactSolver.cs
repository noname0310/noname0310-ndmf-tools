using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Burst;

namespace Noname.AvatarTools.Editor
{
    // Detach the result from the solver's large constraint and smoothing buffers.
    // A layered solve mutates both arrays. Visibility variants may share the
    // pressure solve, but they must never share these working arrays.
    [BurstCompile]
    internal sealed class ContactSolution
    {
        internal readonly ContactInfluence Influence;
        internal readonly float[] Displacement;
        internal readonly Vector3[] Delta;
        internal readonly float UnavoidableError;
        internal float MaxError;

        internal ContactSolution(ContactSolver solved)
        {
            Influence = solved.Influence;
            Displacement = solved.Displacement;
            Delta = solved.Delta;
            UnavoidableError = solved.UnavoidableError;
            MaxError = solved.MaxError;
        }

        internal ContactSolution(ContactSolution original)
        {
            Influence = original.Influence;
            Displacement = (float[])original.Displacement.Clone();
            Delta = (Vector3[])original.Delta.Clone();
            UnavoidableError = original.UnavoidableError;
            MaxError = original.MaxError;
        }

        internal void Measure(List<SurfaceContact> contacts)
        {
            MaxError = Maximum(contacts, Displacement);
        }

        internal static unsafe float Maximum(IReadOnlyList<SurfaceContact> contacts, float[] displacement)
        {
            float maximum = 0;
            fixed (float* values = displacement)
            for (int i = 0; i < contacts.Count; i++)
            {
                var rows = contacts[i].Planes;
                fixed (ContactPlane* planes = rows)
                    maximum = Measure(planes, rows.Length, values, maximum);
            }
            return maximum;
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe float Measure(ContactPlane* planes, int count, float* values, float maximum)
        {
            for (int i = 0; i < count; i++)
                maximum = Mathf.Max(maximum, planes[i].Residual(values));
            return maximum;
        }
    }

    // One scalar normal displacement per welded vertex. Minimize a weighted displacement
    // error plus edge strain subject to unilateral contact and box constraints. Dual
    // coordinate descent keeps the per-constraint multipliers across sweeps.
    [BurstCompile]
    internal sealed class ContactSolver
    {
        private readonly ContactSurface body;
        private readonly ContactDeformation c;
        internal readonly ContactInfluence Influence;
        private ContactDeformation Profile(int i) => Influence?.Owner[i]?.Profile ?? c;
        private ContactSurface Surface(int i) => Influence?.Owner[i]?.Body ?? body;
        private readonly SurfaceGraph g;

        private readonly struct Spring
        {
            internal readonly int A, B;
            internal readonly float InverseStiffness, Mass;

            internal Spring(int a, int b, float inv, float[] mass)
            {
                A = a;
                B = b;
                InverseStiffness = inv;
                Mass = mass[a] + mass[b];
            }
        }

        private readonly struct Row
        {
            internal readonly int A, B, C;
            internal readonly Vector3 Coeff, Response;
            internal readonly float Limit, Denominator;

            internal unsafe Row(in ContactPlane p, float* mass, float* lower)
            {
                A = p.A;
                B = p.B;
                C = p.C;
                // A clearance larger than the available travel is infeasible.
                // Solve the closest attainable bound and still report the real
                // residual against the requested plane after the solve.
                Limit = Mathf.Max(p.Limit, p.Project(lower));
                Coeff = p.Coeff;
                Response = new Vector3(mass[A] * Coeff.x, mass[B] * Coeff.y, mass[C] * Coeff.z);
                Denominator = (float)((double)Response.x * Coeff.x + (double)Response.y * Coeff.y +
                                      (double)Response.z * Coeff.z);
            }
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe int PrepareRows(ContactPlane* source, int count, float* mass, float* lower, Row* output)
        {
            // A fully fixed plane has zero response in both the pressure
            // sweep and the fairing pass. Keep its original row for residual
            // reporting, but do not revisit it on every numerical iteration.
            int used = 0;
            for (int i = 0; i < count; i++)
            {
                var row = new Row(source[i], mass, lower);
                if (row.Response.x == 0 && row.Response.y == 0 && row.Response.z == 0) continue;
                output[used++] = row;
            }
            return used;
        }

        private readonly Spring[] edges;
        private readonly Row[] rows;
        private readonly int rowCount;
        private readonly float[] mass, lo, hi, goal;
        private readonly int[] active;
        private readonly Laplacian[] curvature;
        private readonly struct Laplacian
        {
            internal readonly int Vertex, Start, End;
            internal readonly float Compliance, InverseDiagonal, Smoothing;

            internal Laplacian(int vertex, int start, int end, float compliance, float diagonal, float smoothing)
            {
                Smoothing = smoothing;
                Vertex = vertex;
                Start = start;
                End = end;
                Compliance = compliance;
                InverseDiagonal = 1 / (diagonal + compliance);
            }
        }
        private readonly struct Neighbor
        {
            internal readonly int vertex;
            internal readonly float weight;
            internal Neighbor(int index, float value)
            {
                vertex = index;
                weight = value;
            }
        }
        private readonly Neighbor[] stencil;
        internal readonly float[] Displacement;
        internal float MaxError { get; private set; }
        internal float UnavoidableError { get; private set; }
        internal readonly float[] SupportDistances;
        internal readonly Vector3[] Delta;
        internal float MovedVolume, RecoveredVolume;

        private readonly struct Pass
        {
            internal readonly IReadOnlyList<SurfaceContact> Sources;
            internal readonly List<int> Seeds;
            internal readonly bool[] Seeded;
            internal readonly int[] Closest;
            internal readonly bool Smooth, Limit;

            internal Pass(IReadOnlyList<SurfaceContact> sources, List<int> seeds, bool[] seeded, int[] closest,
                          bool smooth, bool limit)
            {
                Sources = sources;
                Seeds = seeds;
                Seeded = seeded;
                Closest = closest;
                Smooth = smooth;
                Limit = limit;
            }
        }

        internal ContactSolver(ContactSurface body, IReadOnlyList<SurfaceContact> sources, ContactDeformation c,
                               bool recoverVolume = true) : this(body, sources, c, recoverVolume, out var pass)
        {
            Execute(pass, default).GetAwaiter().GetResult();
        }

        internal static async ValueTask<ContactSolution> Pressure(ContactSurface body,
            IReadOnlyList<SurfaceContact> sources, ContactDeformation c, bool recoverVolume, PreviewWork work)
        {
            var solver = new ContactSolver(body, sources, c, recoverVolume, out var pass);
            await solver.Execute(pass, work);
            return new ContactSolution(solver);
        }

        // The numeric sweeps of distinct visibility masks own all their writes.
        // Preparation, AnimationCurve/Transform sampling and publication remain
        // on the editor thread. Both barriers complete before returning to Unity.
        internal sealed class Batch
        {
            private readonly List<(ContactSolver solver, Pass pass)> items = new();
            private bool recovery;

            internal ContactSolver Prepare(ContactSurface body, IReadOnlyList<SurfaceContact> sources,
                                           ContactDeformation settings, bool recover)
            {
                var solver = new ContactSolver(body, sources, settings, recover, out var pass);
                if (pass.Sources != null)
                {
                    recovery |= pass.Seeds != null;
                    items.Add((solver, pass));
                }
                return solver;
            }

            internal void Run()
            {
                if (items.Count == 0) return;
                if (items.Count == 1)
                {
                    var (solver, pass) = items[0];
                    solver.Execute(pass, default).GetAwaiter().GetResult();
                    return;
                }
                if (recovery)
                {
                    Parallel.For(0, items.Count, i =>
                    {
                        var (solver, pass) = items[i];
                        if (pass.Seeds != null) solver.Solve();
                    });
                    foreach (var (solver, pass) in items)
                        if (pass.Seeds != null)
                            solver.Recover(pass.Seeds, pass.Seeded, solver.SupportDistances, pass.Closest);
                }
                Parallel.For(0, items.Count, i =>
                {
                    var (solver, pass) = items[i];
                    solver.Finish(pass);
                });
            }
        }

        private unsafe ContactSolver(ContactSurface body, IReadOnlyList<SurfaceContact> sources, ContactDeformation c,
                                     bool recoverVolume, out Pass pass)
        {
            pass = default;
            this.body = body;
            this.c = c;
            g = body.G;
            int n = g.Count;
            mass = new float[n];
            lo = new float[n];
            hi = new float[n];
            goal = new float[n];
            Displacement = new float[n];
            Delta = new Vector3[n];
            // Keep first occurrence order. A vertex usually contributes many
            // consecutive rows but only one seed for geodesics and recovery.
            var seeds = new List<int>();
            var seeded = new bool[n];
            void Seed(int i)
            {
                if (seeded[i]) return;
                seeded[i] = true;
                seeds.Add(i);
            }
            int planeCount = 0;
            bool shared = false, recover = false, smoothEnabled = false, limit = false;
            foreach (var set in sources)
            {
                shared |= set.Profile != c;
                recover |= set.Profile.VolumeRecovery > 0 && set.Profile.MaximumBulgeMm > 0;
                smoothEnabled |= set.Profile.ContactSmoothing > 0;
                limit |= set.Profile.PreventFoldovers;
                planeCount = checked(planeCount + set.Planes.Length);
                foreach (var p in set.Planes)
                {
                    if (p.Limit >= 0 && p.Lift <= 0)
                        continue;
                    if (p.Lift > 0)
                    {
                        // A target is a preference. Every overlapping garment still
                        // supplies a hard upper bound in the same QP.
                        if (p.Coeff.x > 1e-6f)
                            goal[p.A] = Mathf.Max(goal[p.A], p.Lift);
                        if (p.Coeff.y > 1e-6f)
                            goal[p.B] = Mathf.Max(goal[p.B], p.Lift);
                        if (p.Coeff.z > 1e-6f)
                            goal[p.C] = Mathf.Max(goal[p.C], p.Lift);
                    }
                    Seed(p.A);
                    Seed(p.B);
                    Seed(p.C);
                }
            }
            if (seeds.Count == 0)
                return;
            float Range(int i) => Mathf.Max(.0001f, Profile(i).InfluenceMm * .001f);
            if (shared)
                Influence = new ContactInfluence(g, sources);
            int[] closest = Influence?.Nearest;
            float[] distance = Influence?.Distance ?? g.Distances(seeds, Range(0), out closest);
            SupportDistances = distance;
            var subset = new List<int>();
            for (int i = 0; i < n; i++)
            {
                float range = Range(i);
                var profile = Profile(i);
                var surface = Surface(i);
                if (i != g.Rep[i] || distance[i] >= range || surface.Pin[i] >= 1)
                {
                    goal[i] = 0;
                    continue;
                }
                subset.Add(i);
                float freedom = 1 - surface.Pin[i];
                float falloff = 1 - Mathf.SmoothStep(0, 1, Mathf.InverseLerp(.68f, 1, distance[i] / range));
                mass[i] = Mathf.Lerp(.15f, 1, surface.Softness[i]) * freedom * falloff /
                          Mathf.Clamp(g.Area[i] * 1e5f, .22f, 6);
                lo[i] = surface.InwardBound(i, Mathf.Max(.0001f, profile.MaximumIndentMm * .001f) *
                                               freedom * surface.Flexibility);
                goal[i] = Mathf.Min(goal[i], Mathf.Max(0, profile.InnerOffsetMm * .001f) *
                                                 surface.Softness[i] * surface.Pressure[i] * freedom);
                hi[i] = Mathf.Max(goal[i], Mathf.Max(0, profile.MaximumBulgeMm * .001f) * freedom * falloff *
                                            surface.Flexibility);
            }
            active = subset.ToArray();
            var springs = new List<Spring>(active.Length * 3);
            foreach (int i in active)
            {
                float strength = Mathf.Clamp01(Profile(i).ContactSmoothing);
                // Couple displacements more strongly on stiff cloth. Stay within
                // the existing geodesic support, including its cache footprint.
                float spread = 1 + 2 * (1 - Surface(i).Flexibility);
                float span = Range(i) * (.12f + .29f * strength) * spread;
                foreach (int j in g.Neighbors[i])
                {
                    if (i > j && mass[j] > 0)
                        continue;
                    float d = (g.P[i] - g.P[j]).magnitude;
                    float k = Mathf.Clamp(span / Mathf.Max(.0002f, d), .075f, (1.8f + strength) * spread);
                    springs.Add(new Spring(i, j, 1 / (k * k), mass));
                }
            }
            edges = springs.ToArray();
            // Penalize the Laplacian of displacement, leaving the original shape
            // intact. Solve these rows alongside contact and pins in both sweeps.
            if (smoothEnabled)
            {
                var entries = new List<Neighbor>(active.Length * 6);
                var smooth = new List<Laplacian>(active.Length);
                var angles = CornerWeights();
                foreach (int i in active)
                {
                    float strength = Mathf.Clamp01(Profile(i).ContactSmoothing);
                    if (strength == 0)
                        continue;
                    int start = entries.Count;
                    float total = 0;
                    float scale = 0;
                    for (int slot = 0; slot < g.Neighbors[i].Count; slot++)
                    {
                        int j = g.Neighbors[i][slot];
                        float inverseLength = 1 / Mathf.Max(.0002f, (g.P[i] - g.P[j]).magnitude);
                        scale += inverseLength;
                        float w = angles[i][slot] * inverseLength;
                        entries.Add(new Neighbor(j, w));
                        total += w;
                    }
                    if (total <= 0)
                        continue;
                    float diagonal = mass[i];
                    for (int k = start; k < entries.Count; k++)
                    {
                        int j = entries[k].vertex;
                        float w = entries[k].weight;
                        w /= total;
                        entries[k] = new Neighbor(j, w);
                        diagonal += mass[j] * w * w;
                    }
                    float stiffness = strength * Mathf.Clamp(Range(i) * scale / (entries.Count - start), 1, 8);
                    smooth.Add(new Laplacian(i, start, entries.Count, 1 / (stiffness * stiffness), diagonal, strength));
                }
                curvature = smooth.ToArray();
                stencil = entries.ToArray();
            }
            else
                curvature = Array.Empty<Laplacian>();
            rows = new Row[planeCount];
            int index = 0;
            fixed (Row* destination = rows)
            fixed (float* weights = mass, lower = lo)
            foreach (var set in sources)
            {
                fixed (ContactPlane* planes = set.Planes)
                    index += PrepareRows(planes, set.Planes.Length, weights, lower, destination + index);
            }
            rowCount = index;
            pass = new Pass(sources, recover && recoverVolume ? seeds : null, seeded, closest, smoothEnabled, limit);
        }

        // Solver order and stopping criteria are shared with builds. Only the
        // isolated numeric sweeps can run away from the editor thread. Recovery
        // samples the artist's AnimationCurve and optional direction transform.
        private async ValueTask Execute(Pass pass, PreviewWork work)
        {
            if (pass.Sources == null)
                return;
            bool background = work.Enabled && (rowCount >= 1024 || active.Length >= 1024);
            if (pass.Seeds != null)
            {
                if (background)
                {
                    await Task.Run(Solve);
                    work.CheckValidity();
                }
                else
                    Solve();
                Recover(pass.Seeds, pass.Seeded, SupportDistances, pass.Closest);
            }
            if (background)
            {
                await Task.Run(() => Finish(pass));
                work.CheckValidity();
            }
            else
                Finish(pass);
        }

        private void Finish(Pass pass)
        {
            Solve();
            if (pass.Smooth)
                Fair();
            if (pass.Limit)
            {
                SurfaceOrientation.ProjectRepair(g, body.Direction, Displacement);
                foreach (int i in active)
                    Delta[i] = body.Direction[i] * Displacement[i];
                var attenuation = SurfaceOrientation.Limit(g, Delta);
                if (attenuation != null)
                    foreach (int i in active)
                        Displacement[i] *= attenuation[i];
            }
            MaxError = ContactSolution.Maximum(pass.Sources, Displacement);
            // Nonnegative coefficients make the lower limits the best
            // attainable residual, including the corners pinned at zero.
            UnavoidableError = ContactSolution.Maximum(pass.Sources, lo);
            for (int i = 0; i < g.Count; i++)
            {
                Delta[i] = body.Direction[g.Rep[i]] * Displacement[g.Rep[i]];
                if (i != g.Rep[i])
                    continue;
                MovedVolume += Mathf.Max(0, -Displacement[i]) * g.Area[i];
                RecoveredVolume += Mathf.Max(0, Displacement[i]) * g.Area[i];
            }
            g.Scatter(Displacement);
        }

        // Mean value coordinates use the two angles flanking an edge. On a
        // planar one-ring they reproduce a linear ramp even when one side has
        // extra vertices. Equal or inverse-length weights alone bias the ramp
        // toward the finer side of an adaptive transition.
        private float[][] CornerWeights()
        {
            var weights = new float[g.Count][];
            foreach (int i in active)
                weights[i] = new float[g.Neighbors[i].Count];
            var faces = g.ContactTriangles;
            for (int f = 0; f < faces.Length; f += 3)
            {
                int a = g.Rep[faces[f]], b = g.Rep[faces[f + 1]], d = g.Rep[faces[f + 2]];
                if (a == b || b == d || a == d)
                    continue;
                Add(a, b, d);
                Add(b, d, a);
                Add(d, a, b);
            }
            return weights;

            void Add(int i, int j, int k)
            {
                if (weights[i] == null)
                    return;
                var u = g.P[j] - g.P[i];
                var v = g.P[k] - g.P[i];
                float den = Mathf.Sqrt(u.sqrMagnitude * v.sqrMagnitude) + Vector3.Dot(u, v);
                float tan = Mathf.Min(32, Vector3.Cross(u, v).magnitude / Mathf.Max(1e-14f, den));
                weights[i][g.Neighbors[i].IndexOf(j)] += tan;
                weights[i][g.Neighbors[i].IndexOf(k)] += tan;
            }
        }

        private unsafe void Solve()
        {
            var x = Displacement;
            Array.Copy(goal, x, x.Length);
            var strain = new float[edges.Length];
            var bend = new float[curvature.Length];
            var lambda = new float[rowCount];
            var bounds = new float[g.Count];
            // Pin only during this synchronous call. No native allocations or per-sweep
            // marshaling. Every index and count comes from this surface's rows.
            fixed (float* px = x, ps = strain, pb = bend, pl = lambda, pc = bounds, pm = mass, low = lo, high = hi)
            fixed (int* ids = active)
            fixed (Spring* springs = edges)
            fixed (Laplacian* laps = curvature)
            fixed (Neighbor* neighbors = stencil)
            fixed (Row* planes = rows)
            {
                var sweep = new Sweep { x = px,
                                        strain = ps,
                                        bend = pb,
                                        lambda = pl,
                                        bounds = pc,
                                        mass = pm,
                                        lo = low,
                                        hi = high,
                                        active = ids,
                                        activeCount = active.Length,
                                        edges = springs,
                                        edgeCount = edges.Length,
                                        curvature = laps,
                                        curvatureCount = curvature.Length,
                                        stencil = neighbors,
                                        rows = planes,
                                        rowCount = this.rowCount };
                Iterate(ref sweep);
            }
        }

        // Remove short-wavelength displacement spikes at changes of sampling
        // density. Smooth the displacement only, never the authored geometry.
        private unsafe void Fair()
        {
            var buffer = new float[g.Count];
            fixed (float* px = Displacement, scratch = buffer, low = lo, high = hi, m = mass)
            fixed (Laplacian* laps = curvature)
            fixed (Neighbor* neighbors = stencil)
            fixed (Row* planes = rows)
            {
                var sweep = new Sweep { x = px, lo = low, hi = high, mass = m,
                                        curvature = laps, curvatureCount = curvature.Length,
                                        stencil = neighbors, rows = planes, rowCount = this.rowCount };
                Relax(ref sweep, scratch);
            }
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe void Relax(ref Sweep sweep, float* scratch)
        {
            for (int pass = 0; pass < 3; pass++)
                sweep.Fair(scratch);
        }

        // An asynchronous first compile can switch backends between poses
        // in the same build, affecting both rounding and solve time.
        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe void Iterate(ref Sweep sweep) => sweep.Run();

        private unsafe struct Sweep
        {
            internal float* x, strain, bend, lambda, bounds, mass, lo, hi;
            internal int* active;
            internal Spring* edges;
            internal Laplacian* curvature;
            internal Neighbor* stencil;
            internal Row* rows;
            internal int activeCount, edgeCount, curvatureCount, rowCount;
            internal void Fair(float* scratch)
            {
                for (int k = 0; k < curvatureCount; k++)
                {
                    ref readonly var row = ref curvature[k];
                    float value = 0;
                    for (int j = row.Start; j < row.End; j++)
                        value += x[stencil[j].vertex] * stencil[j].weight;
                    int i = row.Vertex;
                    scratch[i] = Mathf.Clamp(x[i] + (value - x[i]) * (row.Smoothing * .85f), lo[i], hi[i]);
                }
                for (int k = 0; k < curvatureCount; k++)
                {
                    int i = curvature[k].Vertex;
                    x[i] = scratch[i];
                }
                // All contact coefficients are non-negative. Project violations
                // inward, redistributing past saturated vertices. A correction
                // cannot undo a constraint already satisfied in this sweep.
                for (int q = 0; q < rowCount; q++)
                {
                    ref readonly var p = ref rows[q];
                    int a = p.A, b = p.B, c = p.C;
                    float err = p.Coeff.x * x[a] + p.Coeff.y * x[b] + p.Coeff.z * x[c] - p.Limit;
                    if (err <= 1e-8f)
                        continue;
                    for (int step = 0; step < 3; step++)
                    {
                        float u = x[a] > lo[a] ? p.Response.x : 0;
                        float v = x[b] > lo[b] ? p.Response.y : 0;
                        float w = x[c] > lo[c] ? p.Response.z : 0;
                        float den = u * p.Coeff.x + v * p.Coeff.y + w * p.Coeff.z;
                        if (den < 1e-12f)
                            break;
                        float t = err / den;
                        x[a] = Mathf.Max(lo[a], x[a] - t * u);
                        x[b] = Mathf.Max(lo[b], x[b] - t * v);
                        x[c] = Mathf.Max(lo[c], x[c] - t * w);
                        err = p.Coeff.x * x[a] + p.Coeff.y * x[b] + p.Coeff.z * x[c] - p.Limit;
                        if (err <= 1e-8f)
                            break;
                    }
                }
            }

            internal void Run()
            {
                for (int pass = 0; pass < 56; pass++)
                {
                    float change = 0;
                    for (int z = 0; z < edgeCount; z++)
                    {
                        int e = (pass & 1) == 0 ? z : edgeCount - 1 - z;
                        ref readonly var edge = ref edges[e];
                        int i = edge.A, j = edge.B;
                        float t = (x[i] - x[j] - strain[e] * edge.InverseStiffness) /
                                  (mass[i] + mass[j] + edge.InverseStiffness);
                        x[i] -= mass[i] * t;
                        x[j] += mass[j] * t;
                        strain[e] += t;
                        float step = (t < 0 ? -t : t) * edge.Mass;
                        if (step > change)
                            change = step;
                    }
                    for (int z = 0; z < curvatureCount; z++)
                    {
                        int k = (pass & 1) == 0 ? z : curvatureCount - 1 - z;
                        ref readonly var row = ref curvature[k];
                        int v = row.Vertex;
                        float error = x[v] - bend[k] * row.Compliance;
                        for (int j = row.Start; j < row.End; j++)
                            error -= x[stencil[j].vertex] * stencil[j].weight;
                        float step = error * row.InverseDiagonal;
                        x[v] -= mass[v] * step;
                        bend[k] += step;
                        change = Mathf.Max(change, Mathf.Abs(step * mass[v]));
                        for (int j = row.Start; j < row.End; j++)
                        {
                            int neighbor = stencil[j].vertex;
                            float w = stencil[j].weight;
                            float response = mass[neighbor] * w * step;
                            x[neighbor] += response;
                            change = Mathf.Max(change, Mathf.Abs(response));
                        }
                    }
                    for (int q = 0; q < rowCount; q++)
                    {
                        ref readonly var p = ref rows[q];
                        float err = p.Coeff.x * x[p.A] + p.Coeff.y * x[p.B] + p.Coeff.z * x[p.C] - p.Limit;
                        if ((err <= 0 && lambda[q] == 0) || p.Denominator < 1e-9f)
                            continue;
                        float t = err / p.Denominator;
                        if (t < -lambda[q])
                            t = -lambda[q];
                        lambda[q] += t;
                        x[p.A] -= p.Response.x * t;
                        x[p.B] -= p.Response.y * t;
                        x[p.C] -= p.Response.z * t;
                        float step = (t < 0 ? -t : t) * p.Denominator;
                        if (step > change)
                            change = step;
                    }
                    for (int k = 0; k < activeCount; k++)
                    {
                        int i = active[k];
                        float before = x[i], v = before + bounds[i];
                        x[i] = v < lo[i] ? lo[i] : v > hi[i] ? hi[i] : v;
                        bounds[i] = v - x[i];
                        float step = before > x[i] ? before - x[i] : x[i] - before;
                        if (step > change)
                            change = step;
                    }
                    if (change < .000002f && pass >= 5)
                        break;
                }
            }
        }

        private void Recover(List<int> seeds, bool[] seeded, float[] dist, int[] nearest)
        {
            var patch = new int[g.Count];
            int count = 0;
            var queue = new Queue<int>();
            foreach (int v in seeds)
            {
                if (patch[v] != 0)
                    continue;
                queue.Enqueue(v);
                patch[v] = ++count;
                while (queue.Count > 0)
                {
                    int a = queue.Dequeue();
                    foreach (int j in g.Neighbors[a])
                        if (patch[j] == 0 && seeded[j] && Profile(a) == Profile(j))
                        {
                            patch[j] = count;
                            queue.Enqueue(j);
                        }
                }
            }
            var lost = new float[count + 1];
            var area = new float[count + 1];
            var center = new Vector3[count + 1];
            foreach (int i in active)
            {
                int id = patch[nearest[i]];
                float v = g.Area[i] * Mathf.Max(0, -Displacement[i]);
                lost[id] += v;
                center[id] += g.P[i] * v;
            }
            foreach (int i in active)
            {
                int id = patch[nearest[i]];
                if (lost[id] <= 0 || dist[i] <= 0)
                    continue;
                var c = Profile(i);
                var body = Surface(i);
                float range = Mathf.Max(.0001f, c.InfluenceMm * .001f);
                var w = Mathf.Clamp01(c.RecoveryProfile.Evaluate(dist[i] / range)) * body.Recovery[i] *
                        body.Softness[i] * (1 - body.Pin[i]);
                var from = (g.P[i] - center[id] / lost[id]).normalized;
                if (c.RecoveryMode == ContactRecovery.BoneAxis)
                    w *= Mathf.Abs(Vector3.Dot(from, body.Axis[i]));
                else if (c.RecoveryMode == ContactRecovery.Direction && c.Direction != null)
                    w *= 1 + c.DirectionBias * Vector3.Dot(from, c.Direction.forward);
                area[id] += w * g.Area[i];
                goal[i] = w;
            }
            foreach (int i in active)
            {
                if (dist[i] == 0)
                    continue;
                int id = patch[nearest[i]];
                goal[i] = area[id] > 0 ? Mathf.Min(hi[i], goal[i] * Profile(i).VolumeRecovery * lost[id] / area[id]) : 0;
            }
        }
    }
}
