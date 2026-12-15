using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // A loose decoration exerts little pressure but still moves with its
    // attachment. Keep these effects separate, especially on disconnected
    // folds whose nearest body normal differs from that of the supporting cloth.
    internal static class GarmentTrim
    {
        // World metres. Pressure returns close to the seam. Motion follows
        // farther along the fabric to avoid a kink where the pressure ends.
        private const float Seam = .004f, PressureSpan = .006f, FollowSpan = .018f;

        internal readonly struct Link
        {
            internal readonly int Vertex;
            private readonly int a, b, c;
            private readonly Vector3 bary;
            private readonly float amount;
            internal float Freedom(float free) => Mathf.Min(1, 4 * amount) * free;

            internal Link(int vertex, int a, int b, int c, Vector3 bary, float amount)
            {
                Vertex = vertex;
                this.a = a;
                this.b = b;
                this.c = c;
                this.bary = bary;
                this.amount = amount;
            }

            internal Vector3 Follow(Vector3[] motion, float free) =>
                Vector3.Lerp(motion[Vertex], motion[a] * bary.x + motion[b] * bary.y + motion[c] * bary.z,
                             amount * free);

            internal void FollowDraft(float[] shift, float free) =>
                shift[Vertex] = Mathf.Lerp(shift[Vertex], shift[a] * bary.x + shift[b] * bary.y + shift[c] * bary.z,
                                           amount * free);
        }

        internal static Link[] Bind(SurfaceGraph g, float[] support, bool outer)
        {
            var seeds = new List<int>();
            for (int i = 0; i < g.Count; i++)
            {
                if (g.Rep[i] != i || support[i] != 1)
                    continue;
                foreach (int j in g.Neighbors[i])
                    if (support[j] < 1)
                    {
                        seeds.Add(i);
                        break;
                    }
            }
            // Knots and frills can meet the middle of a triangle. Only rigid
            // faces of this renderer may serve as donors. No recipient ever
            // feeds another link, so the order of the vertices is immaterial.
            var rigid = new List<int>();
            var faces = g.ContactTriangles;
            for (int k = 0; k < faces.Length; k += 3)
            {
                int a = g.Rep[faces[k]], b = g.Rep[faces[k + 1]], c = g.Rep[faces[k + 2]];
                if (support[a] < 1 || support[b] < 1 || support[c] < 1)
                    continue;
                rigid.Add(a);
                rigid.Add(b);
                rigid.Add(c);
            }
            var triangles = rigid.ToArray();
            var field = SurfaceNormalField.HasSurface(g.P, triangles)
                            ? new SurfaceNormalField(g.P, g.N, triangles) : null;
            if (field == null && seeds.Count == 0)
                return null;

            int[] origin = null;
            var along = seeds.Count == 0 ? null : g.Distances(seeds, outer ? FollowSpan : PressureSpan, out origin);
            var cost = outer ? new float[g.Count] : null;
            var hits = outer ? new (int face, Vector3 bary, float loose)[g.Count] : null;
            float reach = outer ? FollowSpan + Seam : Seam;
            SurfaceWork.For(g.Count, (worker, start, end) =>
            {
                for (int i = start; i < end; i++)
                {
                    if (g.Rep[i] != i || support[i] == 1)
                        continue;
                    float t = along == null ? 1 : Mathf.Min(1, along[i] / PressureSpan);
                    float d = float.PositiveInfinity;
                    if (field != null && field.Closest(g.P[i], reach, out int f, out var bary, out _, out float distance))
                    {
                        d = distance;
                        t = Mathf.Min(t, d / Seam);
                        if (hits != null)
                        {
                            hits[i] = (f, bary, 1 - support[i]);
                            // A floating piece must actually reach the seam.
                            // Fade its initial influence before the cutoff.
                            cost[i] = Mathf.InverseLerp(.0015f, Seam, d) * FollowSpan;
                        }
                    }
                    // With only one row of rigid vertices there may be no
                    // rigid triangle. The nearest connected seam still moves.
                    if (outer && along != null && along[i] < d)
                    {
                        hits[i] = (-1, Vector3.right, 1 - support[i]);
                        cost[i] = FollowSpan;
                    }
                    support[i] = Mathf.SmoothStep(1, support[i], t);
                }
            });
            if (hits == null)
                return null;
            for (int i = 0; i < hits.Length; i++)
                if (hits[i].loose > 0 && cost[i] < FollowSpan)
                    seeds.Add(i);
            if (seeds.Count == 0)
                return null;
            var distanceToSeam = g.Distances(seeds, FollowSpan, out _, cost);
            var links = new List<Link>();
            for (int i = 0; i < hits.Length; i++)
            {
                var hit = hits[i];
                if (hit.loose == 0 || distanceToSeam[i] >= FollowSpan)
                    continue;
                float amount = Mathf.SmoothStep(hit.loose, 0, distanceToSeam[i] / FollowSpan);
                if (hit.face < 0)
                {
                    int v = origin[i];
                    links.Add(new Link(i, v, v, v, hit.bary, amount));
                }
                else
                {
                    int k = 3 * hit.face;
                    links.Add(new Link(i, triangles[k], triangles[k + 1], triangles[k + 2], hit.bary, amount));
                }
            }
            return links.Count == 0 ? null : links.ToArray();
        }

        internal static void Follow(ContactSurface surface, ContactDeformation settings, float[] valid,
                                    float[] gap, float[] offset, Vector3[] motion)
        {
            float clearance = Mathf.Max(0, settings.GetFitGapMm(surface.Original)) * .001f;
            float limit = Mathf.Max(0, settings.MaximumPullMm) * .001f * Mathf.Clamp01(settings.FitStrength);
            if (limit <= 0)
                return;
            var g = surface.G;
            var links = surface.TrimLinks;
            var targets = new Vector3[links.Length];
            var next = new Vector3[links.Length];
            for (int k = 0; k < links.Length; k++)
            {
                ref readonly var link = ref links[k];
                int i = link.Vertex;
                // The donor already accounts for body capture. Fading a second
                // time by the distance to the body pulls adjacent folds apart.
                float free = Free(i);
                targets[k] = motion[i] = Project(i, link.Follow(motion, free), free);
            }

            // The closest rigid face can jump between folds. Smooth the
            // transferred displacement along short edges of the trim, with
            // the fitted cloth as a fixed boundary. Jacobi updates keep the
            // result independent of vertex order.
            for (int pass = 0; pass < 6; pass++)
            {
                for (int k = 0; k < links.Length; k++)
                {
                    ref readonly var link = ref links[k];
                    int i = link.Vertex;
                    var sum = targets[k];
                    float weight = 1;
                    foreach (int j in g.Neighbors[i])
                    {
                        float w = Seam * Seam / Mathf.Max(1e-7f, (g.P[j] - g.P[i]).sqrMagnitude);
                        sum += motion[j] * w;
                        weight += w;
                    }
                    float free = Free(i);
                    var step = Vector3.Lerp(motion[i], sum / weight, .75f * link.Freedom(free));
                    next[k] = Project(i, step, free);
                }
                for (int k = 0; k < links.Length; k++)
                    motion[links[k].Vertex] = next[k];
            }

            float Free(int i) => Mathf.Clamp01(surface.Pull[i]) * (1 - Mathf.Clamp01(surface.Pin[i]));

            Vector3 Project(int i, Vector3 delta, float free)
            {
                delta = Vector3.ClampMagnitude(delta, limit * free);
                if (valid[i] <= 0)
                    return delta;
                var normal = surface.Direction[i];
                float available = Mathf.Max(0, gap[i] - clearance - offset[i]);
                float excess = -Vector3.Dot(delta, normal) - available;
                return excess > 0 ? delta + normal * excess : delta;
            }
        }
    }
}
