using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Near a self-intersection the nearest sheet can be inside another
    // sheet. In that case the signed gap and the two interpolated normals
    // cannot decide whether the garment is clear of the receiving volume.
    internal sealed class FoldClearance
    {
        private readonly int[] samples;
        private readonly float reach, gap, strength;
        private readonly Vector3[] garment;
        private readonly ContactBranch[] branches;
        private readonly SurfaceNormalField.InteriorSample[] hits;

        internal FoldClearance(ContactSurface surface, GarmentFit cover, float reach, float gap, float strength,
                               ContactBranch[] branches)
        {
            this.reach = reach;
            this.gap = gap;
            this.strength = Mathf.Clamp01(strength);
            this.branches = branches;
            garment = cover.Fitted;
            samples = cover.Field == null || strength <= 0 || reach <= 0 ? Array.Empty<int>() :
                      surface.G.Field.FoldSamples(cover, reach);
            hits = new SurfaceNormalField.InteriorSample[samples.Length];
        }

        // These records are tied to a single sampled pose. Only the active
        // loads enter a solve; moving intermediate layers are sampled again
        // after coupling each visibility combination.
        internal sealed class Pass
        {
            private readonly ContactSolveInputs inputs;
            private readonly FoldClearance[,] outer;
            private readonly SurfaceNormalField.FoldProbe[] probes;
            private readonly float[] allowed, gaps;
            private readonly float budget, reach;
            private readonly bool preventFoldovers;
            private readonly List<int> pressed = new();
            private readonly List<int> passive = new();
            internal bool Needed { get; private set; }

            internal Pass(ContactSolveInputs inputs)
            {
                this.inputs = inputs;
                var settings = inputs.Settings;
                var bodies = inputs.Bodies;
                int n = bodies.Length;
                preventFoldovers = settings.PreventFoldovers;
                budget = Mathf.Max(.0001f, settings.MaximumIndentMm * .001f);
                reach = Mathf.Min(budget, settings.CaptureMm * .001f);
                allowed = new float[n];
                gaps = new float[n];
                outer = new FoldClearance[n, inputs.Shells.Length];
                probes = new SurfaceNormalField.FoldProbe[n];
                if (!settings.ResolvePenetration && !Array.Exists(inputs.Profiles, p => p.ResolvePenetration))
                    return;
                bool folded = false;
                for (int i = 0; i < n; i++)
                {
                    var low = bodies[i];
                    if (!low.G.HasSurface) continue;
                    if (inputs.Layered && inputs.Levels[i] > 0)
                    {
                        var layer = settings.AdditionalLayers[inputs.Levels[i] - 1];
                        float pressure = layer.PressureWeightFor(low.Original);
                        if (settings.ResolvePenetration)
                            allowed[i] = layer.FixesInitialPenetration(low.Original) ? 1 : pressure;
                        gaps[i] = Mathf.Max(0, layer.GapMm) * .001f;
                        if (allowed[i] > 0) pressed.Add(i);
                        else if (pressure <= 0) passive.Add(i);
                        continue;
                    }

                    if (!low.G.Field.HasFolds) continue;
                    folded = true;
                    for (int j = 0; j < inputs.Shells.Length; j++)
                    {
                        var profile = inputs.Profiles[j];
                        var shell = inputs.Shells[j];
                        if (shell.Layer != 0 || !profile.ResolvePenetration || shell.Weight <= 0 ||
                            inputs.Projected[i][j].Planes.Length == 0) continue;
                        float radius = .001f * Mathf.Min(profile.CaptureMm, profile.MaximumIndentMm);
                        var load = new FoldClearance(low, shell, radius,
                            Mathf.Max(0, profile.ClearanceMm) * .001f, shell.Weight, shell.Branches);
                        if (load.samples.Length == 0) continue;
                        outer[i, j] = load;
                        Needed = true;
                    }
                }
                Needed |= folded && pressed.Count > 0;
            }

            internal void Apply(int mask, ContactSolution[] results, GarmentFit[] settled)
            {
                if (!Needed) return;
                var bodies = inputs.Bodies;

                // Intermediate layers already have constraints on both sides.
                // Use their actual settled poses as boundaries. If no garment
                // release is requested these snapshots have not been built yet.
                var covers = settled;
                foreach (int j in pressed)
                {
                    if (results[j] == null || covers?[j] != null) continue;
                    covers ??= new GarmentFit[bodies.Length];
                    covers[j] = new GarmentFit(bodies[j], Positions(j), bodies[j].G.Field);
                }

                // A passive follower must keep its original correspondence
                // with the surface. Lock only the covered region of that mesh.
                List<SurfaceNormalField> followers = null;
                foreach (int j in passive)
                    if (results[j] != null)
                        (followers ??= new List<SurfaceNormalField>()).Add(bodies[j].G.Field);

                for (int i = 0; i < bodies.Length; i++)
                {
                    if (results[i] == null || (inputs.Layered && inputs.Levels[i] != 0)) continue;
                    var low = bodies[i];
                    if (!low.G.HasSurface || !low.G.Field.HasFolds) continue;
                    List<FoldClearance> active = null;
                    for (int j = 0; j < inputs.Shells.Length; j++)
                        if (outer[i, j] != null && inputs.HasShell(j, mask))
                            (active ??= new List<FoldClearance>()).Add(outer[i, j]);
                    foreach (int j in pressed)
                    {
                        if (covers?[j] == null) continue;
                        var load = new FoldClearance(low, covers[j], reach, gaps[j], allowed[j], bodies[j].Branches);
                        if (load.samples.Length > 0)
                            (active ??= new List<FoldClearance>()).Add(load);
                    }
                    if (active == null) continue;
                    var points = Positions(i);
                    var probe = probes[i] ??= new SurfaceNormalField.FoldProbe(low.G.Field, low.G.ContactTriangles);
                    Settle(low, active, points, results[i], budget, preventFoldovers, followers, probe);
                    if (settled != null)
                        settled[i] = new GarmentFit(low, points, low.G.Field);
                }

                Vector3[] Positions(int i)
                {
                    var g = bodies[i].G;
                    var source = (g.Unfitted ?? g).P;
                    var points = new Vector3[g.Count];
                    for (int v = 0; v < points.Length; v++) points[v] = source[v] + results[i].Delta[v];
                    return points;
                }
            }
        }

        // The original projection has one degree of freedom per vertex. At
        // a crease these directions may oppose one another. Translate the
        // contact patch together, retaining the relative shape of the fold.
        private static void Settle(ContactSurface surface, List<FoldClearance> loads, Vector3[] positions,
                                    ContactSolution result, float budget, bool preventFoldovers,
                                    List<SurfaceNormalField> followers, SurfaceNormalField.FoldProbe probe)
        {
            var g = surface.G;
            var source = g.Unfitted ?? g;
            var delta = result.Delta;
            // Each fractional load has a fixed target relative to the first
            // pose. Reapplying the same fraction to the remaining distance
            // every iteration would silently turn a light load into a full one.
            var initial = loads.Exists(load => load.strength < 1) ? (Vector3[])positions.Clone() : null;
            var motion = new Vector3[g.Count];
            var blocked = followers != null ? new byte[g.Count] : null;
            bool Fixed(int i)
            {
                if (surface.Pin[i] >= 1) return true;
                if (blocked == null) return false;
                if (blocked[i] == 0)
                {
                    blocked[i] = 1;
                    foreach (var field in followers)
                        if (field.Sample(g.P[i], budget, out _, out _))
                        {
                            blocked[i] = 2;
                            break;
                        }
                }
                return blocked[i] == 2;
            }
            if (!SurfaceNormalField.HasSurface(positions, g.ContactTriangles)) return;
            float error = Measure(positions, motion);
            if (error < 1e-10f) return;
            var scratch = new Vector3[g.Count];
            var candidate = new Vector3[g.Count];
            var current = new Vector3[g.Count];
            var directions = new Vector3[g.Count];
            for (int pass = 0; pass < 5 && error > 1e-10f; pass++)
            {
                // A decreasing envelope along welded edges keeps disconnected
                // pieces independent and prevents a spike at a loaded corner.
                for (int k = 0; k < 6; k++)
                {
                    Array.Copy(motion, scratch, g.Count);
                    for (int i = 0; i < g.Count; i++)
                    {
                        float h = motion[i].magnitude;
                        if (h < 1e-6f || Fixed(i)) continue;
                        foreach (int j in g.Neighbors[i])
                        {
                            float next = h - .32f * (g.P[j] - g.P[i]).magnitude;
                            if (next > scratch[j].magnitude && !Fixed(j))
                                scratch[j] = motion[i] * (next / h);
                        }
                    }
                    (motion, scratch) = (scratch, motion);
                }
                for (int i = 0; i < g.Count; i++)
                {
                    if (g.Rep[i] != i || motion[i].sqrMagnitude < 1e-14f || Fixed(i)) continue;
                    var step = motion[i] * 2;
                    foreach (int j in g.Neighbors[i]) step += motion[j];
                    step /= g.Neighbors[i].Count + 2;
                    float freedom = (1 - surface.Pin[i]) * surface.Flexibility;
                    float limit = Mathf.Max(delta[i].magnitude, freedom * budget);
                    var target = delta[i] + step * freedom;
                    if (target.sqrMagnitude > limit * limit) target *= limit / target.magnitude;
                    directions[i] = target - delta[i];
                }
                g.Scatter(directions);
                if (preventFoldovers) SurfaceOrientation.Limit(source, directions, delta);
                for (int i = 0; i < g.Count; i++)
                {
                    candidate[i] = delta[i] + directions[i];
                    current[i] = source.P[i] + candidate[i];
                }
                Array.Clear(motion, 0, g.Count);
                Array.Clear(directions, 0, g.Count);
                float nextError = Measure(current, motion);
                if (!(nextError < error * .997f)) return;
                error = nextError;
                Array.Copy(candidate, delta, g.Count);
                Array.Copy(current, positions, g.Count);
            }

            float Measure(Vector3[] points, Vector3[] move)
            {
                probe.Refit(points);
                float total = 0;
                foreach (var load in loads)
                    total += load.Project(surface, points, probe, move, initial);
                return total;
            }
        }

        private float Project(ContactSurface surface, Vector3[] positions, SurfaceNormalField.FoldProbe probe,
                              Vector3[] move, Vector3[] initial)
        {
            var g = surface.G;
            var faces = g.ContactTriangles;
            float error = 0;
            int count = probe.Sample(samples, garment, reach, hits);
            for (int k = 0; k < count; k++)
            {
                ref readonly var hit = ref hits[k];
                int v = hit.Vertex;
                var p = garment[v];
                var b = hit.Bary;
                float distance = hit.Distance;
                int j = hit.Face * 3;
                int a = g.Rep[faces[j]], m = g.Rep[faces[j + 1]], c = g.Rep[faces[j + 2]];
                if (branches != null && surface.Branches != null)
                {
                    var bone = surface.Branches;
                    if (branches[v].Conflicts(ContactBranch.Sample(bone[a], bone[m], bone[c], b))) continue;
                }
                var q = positions[a] * b.x + positions[m] * b.y + positions[c] * b.z;
                var step = p - q;
                float depth = strength * (distance + gap + .00008f);
                if (strength < 1)
                {
                    var start = initial[a] * b.x + initial[m] * b.y + initial[c] * b.z;
                    depth -= (1 - strength) * Mathf.Max(0, Vector3.Dot(step, q - start) / distance);
                    if (depth <= 0) continue;
                }
                step *= depth / distance;
                error += step.sqrMagnitude;
                if (move[a].sqrMagnitude < step.sqrMagnitude) move[a] = step;
                if (move[m].sqrMagnitude < step.sqrMagnitude) move[m] = step;
                if (move[c].sqrMagnitude < step.sqrMagnitude) move[c] = step;
            }
            return error;
        }
    }
}
