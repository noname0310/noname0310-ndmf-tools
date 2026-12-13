using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Convert predicted compression to a spatially varying subdivision target. Keep
    // the distance on the welded surface, so a nearby limb cannot inherit this rim.
    internal static class ContactRefinement
    {
        internal static void Select(AdaptiveSubdivision split, ContactSurface surface, SurfaceContact[] contacts,
                                    ContactDeformation c, int level)
        {
            var g = surface.G;
            var faces = g.ContactTriangles;
            int count = faces.Length / 3;
            float[] depth = null;
            foreach (var contact in contacts)
                foreach (var pair in contact.Depth)
                {
                    depth ??= new float[count];
                    depth[pair.Key] = Mathf.Max(depth[pair.Key], pair.Value);
                }
            if (depth == null)
                return;
            float width = Mathf.Max(0, c.RefinementWidthMm) * .001f;
            var low = new float[g.Count];
            var peak = new float[g.Count];
            var mean = new float[g.Count];
            var incident = new int[g.Count];
            System.Array.Fill(low, float.PositiveInfinity);
            for (int j = 0; j < faces.Length; j += 3)
            {
                int a = g.Rep[faces[j]], b = g.Rep[faces[j + 1]], d = g.Rep[faces[j + 2]];
                if (a == b || b == d || d == a)
                    continue;
                float h = depth[j / 3];
                for (int k = 0; k < 3; k++)
                {
                    int i = g.Rep[faces[j + k]];
                    low[i] = Mathf.Min(low[i], h);
                    peak[i] = Mathf.Max(peak[i], h);
                    mean[i] += h;
                    incident[i]++;
                }
            }
            var seeds = new List<int>();
            for (int i = 0; i < peak.Length; i++)
            {
                if (incident[i] > 0)
                    mean[i] /= incident[i];
                if (peak[i] > 0 && (low[i] == 0 || peak[i] - low[i] > .00045f))
                    seeds.Add(i);
            }
            float[] dist = width > 0 && seeds.Count != 0 ? g.Distances(seeds, width, out _) : null;
            int levels = Mathf.Clamp(c.SubdivisionLevels, 1, 3);
            float target = Mathf.Max(.0005f, c.TargetEdgeMm * .001f);
            var demand = new float[g.Count];
            for (int f = 0; f < count; f++)
            {
                int a = g.Rep[faces[f * 3]], b = g.Rep[faces[f * 3 + 1]], d = g.Rep[faces[f * 3 + 2]];
                if (a == b || a == d || b == d)
                    continue;
                float rim = 0;
                float h = depth[f];
                if (dist != null)
                {
                    float distance =
                        (Mathf.Min(dist[a], width) + Mathf.Min(dist[b], width) + Mathf.Min(dist[d], width)) / 3;
                    if (distance < width)
                        rim = 1 - distance / width;
                }
                if (h <= 0)
                    continue;
                float mobility =
                    (surface.Softness[a] * (1 - surface.Pin[a]) + surface.Softness[b] * (1 - surface.Pin[b]) +
                     surface.Softness[d] * (1 - surface.Pin[d])) /
                    3;
                // Depth already includes pressure masks, joint protection and any
                // geometric penetration. Deep intersections still need resolution on
                // an otherwise rigid part. Only pins make a triangle immovable.
                if (surface.Pin[a] >= 1 && surface.Pin[b] >= 1 && surface.Pin[d] >= 1)
                    continue;
                float need = Mathf.Max(Mathf.Clamp01(h / .0015f),
                                       Mathf.Sqrt(Mathf.Clamp01(h / .0006f) * Mathf.Clamp01(mobility)));
                float focus = dist == null ? 1 : rim;
                float pressure = need * (.22f + .78f * focus);
                demand[a] = Mathf.Max(demand[a], pressure);
                demand[b] = Mathf.Max(demand[b], pressure);
                demand[d] = Mathf.Max(demand[d], pressure);
            }
            g.Grade(demand, width);
            for (int f = 0; f < count; f++)
            {
                // Average demand at the edge, not the face. Adjacent triangles
                // now agree at transitions. A one-level drop doubles edge length.
                int a = g.Rep[faces[f * 3]], b = g.Rep[faces[f * 3 + 1]], d = g.Rep[faces[f * 3 + 2]];
                if (a == b || a == d || b == d || (depth[f] <= 0 && width <= 0) ||
                    (surface.Pin[a] >= 1 && surface.Pin[b] >= 1 && surface.Pin[d] >= 1))
                    continue;
                // Estimate how much a midpoint can improve the sampled indentation.
                // Favor edges crossing a pressure gradient over edges along the rim.
                for (int k = 0; k < 3; k++)
                {
                    int u = faces[3 * f + k], v = faces[3 * f + (k + 1) % 3];
                    float density = .5f * (demand[g.Rep[u]] + demand[g.Rep[v]]);
                    if (density <= 0 || density < (float)level / levels * .82f)
                        continue;
                    float length = target * Mathf.Pow(2, (1 - density) * 1.6f);
                    float x = mean[g.Rep[u]], y = mean[g.Rep[v]];
                    float miss = Mathf.Abs(depth[f] - .5f * (x + y));
                    float gradient = Mathf.Abs(x - y);
                    float error = Mathf.Clamp01((miss + .65f * gradient) / .001f);
                    float priority = .15f + density * (.7f + 1.8f * error);
                    split.SelectEdge(g, u, v, length, priority);
                }
            }
        }
    }
}
