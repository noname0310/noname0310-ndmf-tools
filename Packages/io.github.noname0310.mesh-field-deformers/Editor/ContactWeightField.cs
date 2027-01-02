using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Skin weights are shared by every clip. Use the setup fit once per
    // renderer. A garment hidden at startup is sampled with its own gate on
    // and conflicting setup gates off, without mixing mutually exclusive outfits.
    internal sealed partial class ContactWeightField
    {
        private readonly SurfaceOutput output;
        private readonly SurfaceGraph graph;
        private readonly ContactSkin skin;
        private readonly ContactBoneField boneField;
        private readonly ContactBranch[] branches;
        private readonly ContactWeights[] weights;
        private readonly float[] pins;
        private readonly float[] pressure, softness;
        private readonly float capture, load;
        private readonly float bridgeReach;
        private readonly int layer, gate;
        private readonly float gap;
        private readonly Dictionary<(SurfaceOutput, int), Vector3[]> terms;

        internal ContactWeightField(SurfaceOutput output, ContactSurface surface, int layer, int gate, float gapMm,
                                    Dictionary<(SurfaceOutput, int), Vector3[]> terms, float[] sharedPins = null,
                                    ContactBoneField boneField = null, ContactDeformation profile = null,
                                    MotionJoints motion = null)
        {
            this.output = output;
            this.layer = layer;
            this.gate = gate;
            this.terms = terms;
            gap = Mathf.Max(0, gapMm) * .001f;
            graph = surface.G.Unfitted ?? surface.G;
            this.boneField = boneField;
            branches = boneField?.Sample(graph, output.Original);
            weights = boneField?.Weights(graph, output.Original);
            pins = sharedPins ?? surface.Pin;
            pressure = surface.Pressure;
            softness = surface.Softness;
            if (motion != null && motion.Count != 0 && layer > 0 && profile.GetPressureWeight(output.Original) > 0)
            {
                this.motion = motion;
                pullDirection = surface.G.FitDirection ?? surface.Direction;
                canRelease = profile.PullOuterMeshIn && profile.FitStrength > 0 && profile.MaximumPullMm > 0;
                preventFolds = profile.PreventFoldovers;
            }
            if (profile != null && boneField != null && profile.StabilizeNarrowGaps &&
                profile.FilterContactByBoneWeights && profile.AdaptSkinWeights)
            {
                bridgeReach = Mathf.Max(0, profile.InfluenceMm) * .001f;
                capture = Mathf.Clamp(profile.CaptureMm, 0, 15) * .001f;
                if (layer > 0) load = profile.GetPressureWeight(output.Original);
            }
            if (graph.HasSurface)
                skin = ContactSkin.Read(output, boneField);
        }

        private Vector3[] Positions(int mask)
        {
            var result = (Vector3[])graph.P.Clone();
            foreach (var pair in terms)
                if (pair.Key.Item1 == output && (mask & pair.Key.Item2) == pair.Key.Item2)
                    for (int i = 0; i < result.Length; i++)
                        result[i] += pair.Value[i];
            if (output.Release != null)
            {
                for (int i = 0; i < result.Length; i++) result[i] -= graph.P[i];
                result = output.Release.Apply(result);
                for (int i = 0; i < result.Length; i++) result[i] += graph.P[i];
            }
            return result;
        }

        private sealed class Support
        {
            internal readonly Vector3[] Points;
            internal readonly int[] Faces;
            internal readonly SurfaceNormalField Field;
            internal readonly ContactSkin Source;
            internal float[] Risk;

            internal Support(ContactWeightField lower, int mask)
            {
                Source = lower.skin;
                Faces = lower.graph.ContactTriangles;
                Points = lower.Positions(mask);
                if (SurfaceNormalField.HasSurface(Points, Faces))
                    Field = new SurfaceNormalField(Points, lower.graph.N, Faces);
            }
        }

        internal static void Solve(List<ContactWeightField> stack, ContactAnimation animation)
        {
            // Read lower layers only after all their seam copies have been updated.
            // Cache a tree per lower renderer for each distinct visibility request.
            // Stable for equal layers, including coincident panels.
            for (int i = 1; i < stack.Count; i++)
            {
                int j = i;
                var item = stack[j];
                while (j > 0 && stack[j - 1].layer > item.layer)
                {
                    stack[j] = stack[j - 1];
                    j--;
                }
                stack[j] = item;
            }
            var cache = new Dictionary<(ContactWeightField, int), Support>();
            foreach (var target in stack)
            {
                if (target.skin == null)
                    continue;
                int mask = target.gate | animation.Compatible(target.gate, animation.InitialMask);
                var supports = new List<(ContactSupport, ContactSkin.Map)>();
                foreach (var lower in stack)
                {
                    if (lower.layer >= target.layer)
                        break;
                    if (lower.skin == null || (mask & lower.gate) != lower.gate)
                        continue;
                    var support = lower.At(mask, cache);
                    if (support.Field != null)
                        // Branch labels are local to one profile. Sample both
                        // surfaces in the receiving profile's label space.
                        supports.Add((new ContactSupport(support.Field, support.Points, support.Faces,
                                          target.boneField?.Sample(lower.graph, lower.output.Original),
                                          target.boneField?.Weights(lower.graph, lower.output.Original)),
                                      new ContactSkin.Map(target.skin, support.Source)));
                }
                target.Solve(target.Positions(mask), supports);
                target.skin.Scatter(target.graph.Rep);
                target.output.Skin = target.skin;
            }
            Stabilize(stack, animation, cache);
            // Once a layer becomes a donor its weights no longer change.
            // Multiple overlying garments can reuse its flattened joint rows.
            var donors = new Dictionary<(MotionJoints, ContactSkin), MotionJoints.Field>();
            foreach (var target in stack)
                target.Protect(stack, animation, cache, donors);
        }

        private int SupportMask(int mask)
        {
            int key = 0;
            foreach (var term in terms.Keys)
                if (term.Item1 == output && (mask & term.Item2) == term.Item2)
                    key |= term.Item2;
            return key;
        }

        private Support At(int mask, Dictionary<(ContactWeightField, int), Support> cache)
        {
            int key = SupportMask(mask);
            if (!cache.TryGetValue((this, key), out var support))
                cache.Add((this, key), support = new Support(this, key));
            return support;
        }

        // Project the tangential part of a displacement onto the original
        // one-ring. A normal indentation should not slide the skin along it.
        // Restricting this query to incident faces avoids jumping across folds.
        private void Slide(Vector3[] fitted, float[] bridges)
        {
            var triangles = graph.ContactTriangles;
            var best = new float[graph.Count];
            var samples = new (int face, Vector3 bary)[graph.Count];
            var tangent = new Vector3[graph.Count];
            for (int i = 0; i < graph.Count; i++)
            {
                if (i != graph.Rep[i] || pins[i] >= 1)
                    continue;
                var delta = fitted[i] - graph.P[i];
                var slide = Vector3.ProjectOnPlane(delta, graph.N[i]);
                if (slide.sqrMagnitude <= 1e-10f || slide.sqrMagnitude < .01f * delta.sqrMagnitude)
                    continue;
                best[i] = slide.sqrMagnitude;
                tangent[i] = graph.P[i] + slide;
            }
            for (int t = 0; t < triangles.Length; t += 3)
            {
                var a = graph.P[triangles[t]];
                var b = graph.P[triangles[t + 1]];
                var c = graph.P[triangles[t + 2]];
                for (int corner = 0; corner < 3; corner++)
                {
                    int v = graph.Rep[triangles[t + corner]];
                    if (best[v] <= 0)
                        continue;
                    var bary = SurfaceNormalField.ClosestBarycentric(tangent[v], a, b, c);
                    float error = (a * bary.x + b * bary.y + c * bary.z - tangent[v]).sqrMagnitude;
                    if (!(error < best[v]))
                        continue;
                    samples[v] = (t / 3, bary);
                    best[v] = error;
                }
            }
            var self = new ContactSkin.Map(skin, skin);
            var scratch = new ContactSkin.Scratch();
            for (int i = 0; i < samples.Length; i++)
                if (samples[i].bary.sqrMagnitude > 0)
                    skin.Fit(i, self, triangles, samples[i].face, samples[i].bary, 1 - pins[i], scratch,
                             bridges?[i] ?? 0);
        }

        // A two-arm blend on a tight lining may simply be the joint itself.
        // Require an unsupported span on the same connected panel before
        // protecting that split as the cloth approaches a single support.
        private float[] Bridges(Vector3[] fitted, List<(ContactSupport, ContactSkin.Map)> supports,
                                float near, float far)
        {
            if (bridgeReach <= 0 || supports.Count == 0) return null;
            List<int> free = null;
            float[] freedom = null;
            for (int i = 0; i < fitted.Length; i++)
            {
                if (graph.Rep[i] != i || pins[i] >= 1 || !skin.SpansFork(i)) continue;
                float nearest = far;
                foreach (var (support, _) in supports)
                    if (support.Field.Closest(fitted[i], nearest, out _, out _, out _, out float d))
                    {
                        nearest = d;
                        if (nearest <= near) break;
                    }
                // A nearby free edge is not evidence against a tight fit at
                // this point. Fade over the donor's own transfer interval.
                if (nearest <= near) continue;
                freedom ??= new float[fitted.Length];
                freedom[i] = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(near, far, nearest));
                if (nearest >= far) (free ??= new List<int>()).Add(i);
            }
            if (free == null) return null;
            var distances = graph.Distances(free, bridgeReach, out _);
            for (int i = 0; i < distances.Length; i++)
                distances[i] = freedom[i] * Mathf.SmoothStep(1, 0, distances[i] / bridgeReach);
            return distances;
        }

        private void Solve(Vector3[] fitted, List<(ContactSupport, ContactSkin.Map)> supports)
        {
            // A short falloff outside the intended clearance avoids a sharp
            // boundary between a tight panel and freely hanging trim.
            float near = gap + .0015f;
            float far = near + .003f;
            var bridges = Bridges(fitted, supports, near, far);
            Slide(fitted, bridges);
            if (supports.Count == 0)
                return;
            SurfaceWork.For(graph.Count, (_, begin, end) =>
            {
                var scratch = new ContactSkin.Scratch();
                for (int i = begin; i < end; i++)
                {
                    if (graph.Rep[i] != i || pins[i] >= 1 || graph.Area[i] <= 0)
                        continue;
                    float nearest = far;
                    int index = -1, face = -1;
                    Vector3 bary = default;
                    float strength = 0;
                    var request = new SupportRequest(SupportUse.Skin, graph.N[i],
                        branches?[i] ?? default, weights?[i] ?? default, true);
                    for (int j = 0; j < supports.Count; j++)
                    {
                        var s = supports[j].Item1;
                        if (!s.Find(fitted[i], nearest, request, out var hit))
                            continue;
                        float facing = Vector3.Dot(hit.Normal, graph.N[i]);
                        float distance = hit.Distance;
                        // Do not extend an edge value across a missing panel.
                        float coverage = distance < .0001f ? 1 : hit.Height / distance;
                        float alignment = Mathf.InverseLerp(.25f, .75f, facing);
                        // The inside of a closed strip faces the body. Normal
                        // agreement is only a fallback where no shared skin
                        // establishes a tight, well-supported correspondence.
                        if (alignment < 1 && coverage > .5f && distance < far &&
                            weights != null && s.Weights != null)
                        {
                            int f = hit.Face * 3;
                            ref readonly var a = ref s.Weights[s.Faces[f]];
                            ref readonly var b = ref s.Weights[s.Faces[f + 1]];
                            ref readonly var c = ref s.Weights[s.Faces[f + 2]];
                            var at = hit.Bary;
                            float common = Mathf.Min(weights[i].Mass, a.Mass * at.x + b.Mass * at.y + c.Mass * at.z)
                                           - weights[i].Difference(a,b,c,at);
                            alignment = Mathf.Max(alignment, Mathf.SmoothStep(0, 1, Mathf.InverseLerp(.55f, .8f, common)));
                        }
                        float factor = alignment * Mathf.InverseLerp(.2f, .8f, coverage);
                        if (!(factor > 0))
                            continue;
                        index = j;
                        face = hit.Face;
                        bary = hit.Bary;
                        nearest = distance;
                        strength = factor * Mathf.SmoothStep(1, 0, Mathf.InverseLerp(near, far, distance));
                    }
                    if (index < 0)
                        continue;
                    var (support, map) = supports[index];
                    skin.Fit(i, map, support.Faces, face, bary, strength * (1 - pins[i]), scratch, bridges?[i] ?? 0);
                }
            });
        }
    }
}
