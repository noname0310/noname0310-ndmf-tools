using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // A common inward step along convergent normals can collapse a small
    // triangle even under uniform pressure. Adjust only the displacement
    // axes in those patches. Positions and shading normals stay untouched.
    internal sealed class ContactFoldDirections
    {
        private readonly ContactSolveInputs inputs;
        private readonly List<(int shell, int a, int b, int c, float depth)>[] folds;
        private readonly int relevant;
        private int previousMask;
        private ContactSolveInputs previous;

        internal ContactFoldDirections(ContactSolveInputs inputs)
        {
            this.inputs = inputs;
            for (int i = 0; i < inputs.Bodies.Length; i++)
            for (int j = 0; j < inputs.Shells.Length; j++)
            {
                var contact = inputs.Projected[i][j];
                if (contact.Planes.Length == 0 || !contact.Profile.PreventFoldovers)
                    continue;
                var s = contact.Body;
                var g = s.G;
                var d = s.Direction;
                var rows = contact.Planes;
                float max = Mathf.Max(.0001f, contact.Profile.MaximumIndentMm * .001f) * s.Flexibility;
                float radius = Mathf.Max(.0001f, contact.Profile.InfluenceMm * .001f);
                for (int k = 0; k < rows.Length;)
                {
                    // Many projected intersections can load one face. Test
                    // its largest feasible common step just once.
                    int a = rows[k].A, b = rows[k].B, c = rows[k].C;
                    float depth = 0;
                    do
                    {
                        ref readonly var row = ref rows[k++];
                        if (row.Limit < 0)
                        {
                            var q = row.Coeff;
                            depth = Mathf.Min(depth, row.Limit / Mathf.Max(SurfaceContact.MinAlignment, q.x + q.y + q.z));
                        }
                    } while (k < rows.Length && rows[k].A == a && rows[k].B == b && rows[k].C == c);
                    if (depth >= 0 || s.Pin[a] >= 1 || s.Pin[b] >= 1 || s.Pin[c] >= 1)
                        continue;
                    depth = Mathf.Max(depth, s.InwardBound(a, max * (1 - s.Pin[a])));
                    depth = Mathf.Max(depth, s.InwardBound(b, max * (1 - s.Pin[b])));
                    depth = Mathf.Max(depth, s.InwardBound(c, max * (1 - s.Pin[c])));
                    if (depth >= 0 || !AtRisk(g, a, b, c, depth * (d[b] - d[a]), depth * (d[c] - d[a])))
                        continue;
                    if (Vector3.Dot(d[a], d[b]) < .7f || Vector3.Dot(d[b], d[c]) < .7f ||
                        Vector3.Dot(d[c], d[a]) < .7f || g.Edges[SurfaceGraph.Key(a, b)] > 2 ||
                        g.Edges[SurfaceGraph.Key(a, c)] > 2 || g.Edges[SurfaceGraph.Key(b, c)] > 2)
                        continue;
                    folds ??= new List<(int, int, int, int, float)>[inputs.Bodies.Length];
                    folds[i] ??= new();
                    // Stay inside the switch-interaction footprint of this profile.
                    folds[i].Add((j, a, b, c, Mathf.Max(depth, -radius)));
                    relevant |= inputs.Shells[j].Group;
                    if (inputs.Layered)
                        relevant |= inputs.Gates[i];
                }
            }
        }

        private static bool AtRisk(SurfaceGraph g, int a, int b, int c, Vector3 ab, Vector3 ac)
        {
            var p = g.P;
            if (!SurfaceOrientation.Safe(p[b] - p[a], p[c] - p[a], ab, ac))
                return true;
            if (g.FitDelta == null)
                return false;
            // A pressing lining also blends from its original, unfitted pose.
            p = g.Unfitted.P;
            var fit = g.FitDelta;
            return !SurfaceOrientation.Safe(p[b] - p[a], p[c] - p[a],
                                            ab + (fit[b] - fit[a]), ac + (fit[c] - fit[a]));
        }

        internal ContactSolveInputs ForMask(int mask)
        {
            if (folds == null)
                return inputs;
            mask &= relevant;
            if (previous != null && previousMask == mask)
                return previous;
            ContactSurface[] bodies = null;
            SurfaceContact[][] contacts = null;
            for (int i = 0; i < folds.Length; i++)
            {
                if (folds[i] == null || !inputs.HasBody(i, mask))
                    continue;
                var body = inputs.Bodies[i];
                var axes = Resolve(body, i, mask);
                if (axes == null)
                    continue;
                bodies ??= (ContactSurface[])inputs.Bodies.Clone();
                contacts ??= (SurfaceContact[][])inputs.Projected.Clone();
                bodies[i] = body.WithDirections(axes);
                var sets = contacts[i] = new SurfaceContact[inputs.Shells.Length];
                var profiles = new Dictionary<ContactSurface, ContactSurface> { [body] = bodies[i] };
                for (int j = 0; j < sets.Length; j++)
                {
                    var source = inputs.Projected[i][j];
                    if (!profiles.TryGetValue(source.Body, out var surface))
                        profiles.Add(source.Body, surface = source.Body.WithDirections(axes));
                    sets[j] = Rebase(source, surface);
                }
            }
            previousMask = mask;
            return previous = bodies == null ? inputs : new ContactSolveInputs(inputs.Settings, bodies,
                inputs.Shells, inputs.Profiles, contacts, inputs.Levels, inputs.Gates);
        }

        private Vector3[] Resolve(ContactSurface body, int index, int mask)
        {
            var g = body.G;
            var d = body.Direction;
            int[] parents = null;
            List<int> patch = null;
            float[] reach = null;
            foreach (var (shell, a, b, c, depth) in folds[index])
            {
                if (!inputs.HasShell(shell, mask))
                    continue;
                parents ??= new int[g.Count];
                patch ??= new List<int>();
                reach ??= new float[g.Count];
                Join(a, b);
                Join(a, c);
                reach[a] = Mathf.Min(reach[a], depth);
                reach[b] = Mathf.Min(reach[b], depth);
                reach[c] = Mathf.Min(reach[c], depth);
            }
            if (patch == null)
                return null;

            var sum = new Vector3[g.Count];
            foreach (int v in patch)
                sum[Root(v)] += d[v];
            // An abrupt change at a patch boundary just moves the fold one
            // ring out. Taper along the surface over the predicted travel.
            var distance = g.Distances(patch, 0, out var origin, reach);
            var result = (Vector3[])d.Clone();
            for (int v = 0; v < g.Count; v++)
            {
                int seed = origin[v];
                if (seed < 0 || g.Rep[v] != v || body.Pin[v] >= 1)
                    continue;
                var axis = sum[Root(seed)].normalized;
                float facing = Mathf.InverseLerp(.75f, .9f, Vector3.Dot(axis, d[v]));
                float weight = Mathf.SmoothStep(0, 1, distance[v] / reach[seed]) * facing;
                if (weight > 0)
                    result[v] = Vector3.Lerp(d[v], axis, weight).normalized;
            }
            KeepProjectionAxes(body, result);
            g.Scatter(result);
            return result;

            // Zero means unseen, negative means root with negative set size,
            // positive means a one-based parent index.
            int Root(int v)
            {
                if (parents[v] == 0)
                {
                    patch.Add(v);
                    parents[v] = -1;
                }
                while (parents[v] > 0)
                    v = parents[v] - 1;
                return v;
            }

            void Join(int a, int b)
            {
                a = Root(a);
                b = Root(b);
                if (a == b)
                    return;
                if (parents[a] > parents[b])
                    (a, b) = (b, a);
                parents[a] += parents[b];
                parents[b] = a + 1;
            }
        }

        // Oblique contact prisms depend on the direction field. Don't turn
        // their corners or make a normal prism oblique. Their original
        // scalar guard still applies, including the full blend interval.
        private static void KeepProjectionAxes(ContactSurface body, Vector3[] axes)
        {
            var g = body.G;
            var d = body.Direction;
            var t = g.ContactTriangles;
            float threshold = body.IsIntermediate ? SurfaceContact.FoldThreshold : SurfaceContact.MinAlignment;
            for (int i = 0; i < t.Length; i += 3)
            {
                int a = g.Rep[t[i]], b = g.Rep[t[i + 1]], c = g.Rep[t[i + 2]];
                if (d[a].Equals(axes[a]) && d[b].Equals(axes[b]) && d[c].Equals(axes[c]))
                    continue;
                var n = Vector3.Cross(g.P[b] - g.P[a], g.P[c] - g.P[a]);
                if (n.sqrMagnitude < 1e-20f)
                    continue;
                if (Vector3.Dot(n, g.N[a] + g.N[b] + g.N[c]) < 0)
                    n = -n;
                float limit = n.magnitude * threshold;
                if (Vector3.Dot(n, d[a]) <= limit || Vector3.Dot(n, d[b]) <= limit || Vector3.Dot(n, d[c]) <= limit ||
                    Vector3.Dot(n, axes[a]) <= limit || Vector3.Dot(n, axes[b]) <= limit || Vector3.Dot(n, axes[c]) <= limit)
                {
                    axes[a] = d[a];
                    axes[b] = d[b];
                    axes[c] = d[c];
                }
            }
        }

        // Each coefficient is barycentric weight times dot(plane, axis).
        // The contact polygon and signed distance are unchanged, so reuse
        // the samples without a second BVH query or mutating the pose cache.
        private static SurfaceContact Rebase(SurfaceContact contact, ContactSurface surface)
        {
            var g = surface.G;
            var from = contact.Body.Direction;
            var to = surface.Direction;
            var rows = contact.Planes;
            ContactPlane[] adjusted = null;
            for (int i = 0; i < rows.Length;)
            {
                int first = i;
                int a = rows[i].A, b = rows[i].B, c = rows[i].C;
                do { i++; } while (i < rows.Length && rows[i].A == a && rows[i].B == b && rows[i].C == c);
                if (from[a].Equals(to[a]) && from[b].Equals(to[b]) && from[c].Equals(to[c]))
                    continue;
                adjusted ??= (ContactPlane[])rows.Clone();
                var n = Vector3.Cross(g.P[b] - g.P[a], g.P[c] - g.P[a]);
                float Ratio(int v) => Vector3.Dot(n, to[v]) / Vector3.Dot(n, from[v]);
                var scale = new Vector3(Ratio(a), Ratio(b), Ratio(c));
                for (int j = first; j < i; j++)
                {
                    ref readonly var row = ref rows[j];
                    adjusted[j] = new ContactPlane(a, b, c, Vector3.Scale(row.Coeff, scale), row.Limit, row.Lift);
                }
            }
            return new SurfaceContact { Body = surface, Profile = contact.Profile, Planes = adjusted ?? rows };
        }
    }
}
