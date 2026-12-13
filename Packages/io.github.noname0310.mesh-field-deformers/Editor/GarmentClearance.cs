using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // The first fit is a pressure target. After pins, folds and layer coupling
    // have constrained the lining, relax the part of the fit it cannot accept.
    // This pass never increases the original pull or moves a stationary vertex.
    internal static class GarmentClearance
    {
        internal static Vector3[] Release(GarmentFit garment, GarmentFit[] settled, ContactDeformation profile)
        {
            var surface = garment.Movable;
            if (surface == null || garment.Field == null || settled == null)
                return null;
            var graph = surface.G;
            float reach = Mathf.Min(profile.MaximumPullMm, profile.CaptureMm) * .001f;
            if (reach <= 0)
                return null;
            float gap = Mathf.Max(0, profile.ClearanceMm) * .001f * garment.Weight;
            float[] length = null, release = null, step = null;
            Vector3[] motion = null;
            var points = garment.Fitted;
            var checks = new SurfaceContact.Recheck[settled.Length];
            for (int pass = 0; pass < 3; pass++)
            {
                bool changed = false;
                if (step != null)
                    Array.Clear(step, 0, step.Length);
                for (int j = 0; j < settled.Length; j++)
                {
                    var lining = settled[j];
                    if (lining?.Field == null)
                        continue;
                    checks[j] ??= new SurfaceContact.Recheck(surface, lining, gap, reach, garment.Delta);
                    var rows = checks[j].Sample(points);
                    if (rows.Length == 0)
                        continue;
                    if (length == null)
                    {
                        length = Array.ConvertAll(garment.Delta, d => d.magnitude);
                        release = new float[graph.Count];
                        step = new float[graph.Count];
                    }
                    foreach (var p in rows)
                    {
                        float residual = -p.Limit - p.Coeff.x * step[p.A] - p.Coeff.y * step[p.B] - p.Coeff.z * step[p.C];
                        if (residual <= 1e-6f)
                            continue;
                        float a = release[p.A] + step[p.A] < length[p.A] ? p.Coeff.x : 0;
                        float b = release[p.B] + step[p.B] < length[p.B] ? p.Coeff.y : 0;
                        float c = release[p.C] + step[p.C] < length[p.C] ? p.Coeff.z : 0;
                        float norm = a * a + b * b + c * c;
                        if (norm < 1e-6f)
                            continue;
                        // Bound the step when a contact barely touches a mobile corner.
                        float amount = residual / Mathf.Max(.08f, norm);
                        step[p.A] = Mathf.Min(length[p.A] - release[p.A], step[p.A] + amount * a);
                        step[p.B] = Mathf.Min(length[p.B] - release[p.B], step[p.B] + amount * b);
                        step[p.C] = Mathf.Min(length[p.C] - release[p.C], step[p.C] + amount * c);
                        changed = true;
                    }
                }
                if (!changed)
                    break;
                if (motion == null)
                {
                    motion = new Vector3[graph.Count];
                    points = new Vector3[graph.Count];
                }
                for (int i = 0; i < length.Length; i++)
                    release[i] += Mathf.Min(.003f, step[i]);
                // Ease out over adjacent edges in world units. The only allowed
                // segment is from the fitted vertex back to its authored pose.
                for (int round = 0; round < 4; round++)
                {
                    Array.Copy(release, step, release.Length);
                    for (int i = 0; i < length.Length; i++)
                    {
                        if (graph.Rep[i] != i || release[i] >= length[i])
                            continue;
                        foreach (int j in graph.Neighbors[i])
                        {
                            if (step[j] <= release[i])
                                continue;
                            float limit = step[j] - .25f * (graph.P[j] - graph.P[i]).magnitude;
                            release[i] = Mathf.Clamp(limit, release[i], length[i]);
                        }
                    }
                }
                for (int i = 0; i < motion.Length; i++)
                {
                    int j = graph.Rep[i];
                    motion[i] = length[j] > 0 ? garment.Delta[i] * (1 - release[j] / length[j]) : Vector3.zero;
                }
                if (profile.PreventFoldovers)
                {
                    var scale = SurfaceOrientation.Limit(graph, motion);
                    if (scale != null)
                        for (int i = 0; i < motion.Length; i++)
                            release[i] = length[i] - (length[i] - release[i]) * scale[i];
                }
                for (int i = 0; i < motion.Length; i++)
                    points[i] = graph.P[i] + motion[i];
            }
            return motion;
        }

        // A warning about the initial pressure target can be obsolete after release.
        // Replace only the affected rows in the per-mask list, never in the pose cache.
        internal static void UpdateWarnings(GarmentFit shell, Vector3[] motion, int index, ContactSolution[] results,
                                            List<SurfaceContact>[] contacts, SurfaceContact[][] cache)
        {
            GarmentFit revised = null;
            for (int i = 0; i < results.Length; i++)
            {
                if (results[i] == null || results[i].MaxError <= .00025f)
                    continue;
                var original = cache[i][index];
                int row = contacts[i].IndexOf(original);
                if (row < 0)
                    continue;
                revised ??= new GarmentFit(shell, motion);
                contacts[i][row] = SurfaceContact.Find(original.Body, revised, original.Profile, false);
                results[i].Measure(contacts[i]);
            }
        }
    }
}
