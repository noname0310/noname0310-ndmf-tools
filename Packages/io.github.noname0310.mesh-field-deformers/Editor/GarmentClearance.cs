using System;
using System.Collections.Generic;
using Unity.Burst;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // The first fit is a pressure target. After pins, folds and layer coupling
    // have constrained the lining, relax the part of the fit it cannot accept.
    // This pass never increases the original pull or moves a stationary vertex.
    [BurstCompile]
    internal static class GarmentClearance
    {
        internal readonly struct Limits
        {
            internal readonly float Reach, Gap;
            internal readonly bool PreventFoldovers;

            internal Limits(ContactDeformation profile)
            {
                Reach = Mathf.Min(profile.MaximumPullMm, profile.CaptureMm) * .001f;
                Gap = Mathf.Max(0, profile.ClearanceMm) * .001f;
                PreventFoldovers = profile.PreventFoldovers;
            }
        }

        internal static Vector3[] Release(GarmentFit garment, GarmentFit[] settled, int[] levels,
                                          Limits profile)
        {
            var surface = garment.Movable;
            if (surface == null || garment.Field == null || settled == null)
                return null;
            var graph = surface.G;
            float reach = profile.Reach;
            if (reach <= 0)
                return null;
            float gap = profile.Gap * garment.Weight;
            float[] length = null, release = null, step = null, multipliers = null;
            var sets = new ContactPlane[settled.Length][];
            Vector3[] motion = null;
            var points = garment.Fitted;
            var checks = new SurfaceContact.Recheck[settled.Length];
            // A partial lining must not change the fit of a bare part of the
            // same renderer. Mark its footprint on the fitted faces once per
            // active stack. Keep this mask stable across projection replays.
            var coverage = new byte[graph.ContactTriangles.Length / 3];
            for (int pass = 0; pass < 3; pass++)
            {
                int count = 0;
                for (int stage = 0; stage < 2; stage++)
                for (int j = 0; j < settled.Length; j++)
                {
                    bool baseLayer = levels[j] == 0;
                    if (baseLayer != (stage == 1))
                        continue;
                    var lining = settled[j];
                    if (lining?.Field == null)
                        continue;
                    checks[j] ??= new SurfaceContact.Recheck(surface, lining, gap, reach, garment.Delta);
                    sets[j] = checks[j].Sample(points, coverage, baseLayer);
                    count = checked(count + sets[j].Length);
                }
                if (count == 0)
                    break;
                if (length == null)
                {
                    length = Array.ConvertAll(garment.Delta, d => d.magnitude);
                    release = new float[graph.Count];
                    step = new float[graph.Count];
                }
                if (!Project(sets, count, length, release, step, ref multipliers))
                    break;
                if (motion == null)
                {
                    motion = new Vector3[graph.Count];
                    points = new Vector3[graph.Count];
                }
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

        // Minimize the squared distance returned to the authored pose. A
        // constraint spans three corners and a corner may have several contacts.
        // The dual variables allow a later contact to pay back excess movement
        // from an earlier one. The per-pass travel cap is part of the solve.
        private const float StepLimit = .003f;

        private static unsafe bool Project(ContactPlane[][] sets, int count, float[] length, float[] release,
                                           float[] step, ref float[] multipliers)
        {
            if (multipliers == null || multipliers.Length < count)
                multipliers = new float[count];
            else
                Array.Clear(multipliers, 0, count);
            Array.Clear(step, 0, step.Length);
            fixed (float* total = length, used = release, free = step, dual = multipliers)
            {
                for (int sweep = 0; sweep < 12; sweep++)
                {
                    float peak = 0;
                    int offset = 0;
                    foreach (var set in sets)
                    {
                        if (set == null || set.Length == 0)
                            continue;
                        fixed (ContactPlane* rows = set)
                            peak = Mathf.Max(peak, Sweep(rows, set.Length, total, used, free, dual + offset, sweep));
                        offset += set.Length;
                    }
                    if (peak < 1e-7f)
                        break;
                }
            }
            bool moved = false;
            for (int i = 0; i < release.Length; i++)
            {
                float add = Mathf.Clamp(step[i], 0, Mathf.Min(StepLimit, length[i] - release[i]));
                moved |= add > 1e-8f;
                release[i] += add;
            }
            return moved;
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe float Sweep(ContactPlane* rows, int count, float* length, float* release,
                                          float* step, float* dual, int sweep)
        {
            float peak = 0;
            for (int n = 0; n < count; n++)
            {
                int i = (sweep & 1) == 0 ? n : count - 1 - n;
                ref readonly var row = ref rows[i];
                int a = row.A, b = row.B, c = row.C;
                float x = row.Coeff.x, y = row.Coeff.y, z = row.Coeff.z;
                float u = Mathf.Min(StepLimit, length[a] - release[a]);
                float v = Mathf.Min(StepLimit, length[b] - release[b]);
                float w = Mathf.Min(StepLimit, length[c] - release[c]);
                // Mixed signs are possible at a fold. Releasing one corner
                // can consume clearance, but cannot extend another's pull.
                float feasible = Mathf.Max(0, x * u) + Mathf.Max(0, y * v) + Mathf.Max(0, z * w);
                float residual = Mathf.Min(-row.Limit, feasible) - x * Mathf.Clamp(step[a], 0, u)
                                 - y * Mathf.Clamp(step[b], 0, v) - z * Mathf.Clamp(step[c], 0, w);
                float change = Mathf.Max(-dual[i], residual / Mathf.Max(.08f, row.Coeff.sqrMagnitude));
                dual[i] += change;
                step[a] += x * change;
                step[b] += y * change;
                step[c] += z * change;
                peak = Mathf.Max(peak, Mathf.Abs(change));
            }
            return peak;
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
