using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Noname.AvatarTools.Analysis;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    // Each channel is a piecewise linear function of its own weight. In the
    // shared animation domain u, channel i is evaluated at u * basis[i]/100.
    // The sum is therefore linear between consecutive projected breakpoints.
    internal static class PiecewiseShapeMerge
    {
        private const int MaxFrames = 256;
        private const int MaxTemporaryRows = 1 << 20;

        private static bool NeedsFrames(ShapeGroup group)
        {
            if (group.ExactCopy) return false;
            foreach (var input in group.Inputs)
                if (input.RequiresPiecewiseEvaluation && (input.Weight != 0 || group.Animation.FullDeltaFromZero)) return true;
            return false;
        }

        // The legacy zero-default proof intentionally groups only identical
        // raw tracks. A multi-frame join can additionally use a shared peak
        // as its basis when rescaling is permitted. Keep the original groups
        // intact if the larger join fails validation or has a higher cost.
        internal static IEnumerable<ShapeGroup> Resolve(Mesh mesh, ICollection<ShapeGroup> source,
            bool normalizePeaks, Func<ShapeInput, ProportionalShapeAnimation, string> signature)
        {
            if (!source.Any(NeedsFrames)) return source;
            var accepted = new List<ShapeGroup>();
            var consumed = new HashSet<ShapeGroup>();
            var workspace = new ShapeDelta(mesh.vertexCount);
            using var probe = new SparseShapeFrame.StorageProbe();
            if (normalizePeaks && source.Any(g => g.Animation.FullDeltaFromZero && NeedsFrames(g)))
            {
                var scaled = new Dictionary<string, List<(ShapeGroup Group, ProportionalShapeAnimation Animation)>>();
                foreach (var raw in source)
                {
                    if (!raw.Animation.FullDeltaFromZero || raw.ExactCopy) continue;
                    var input = raw.Inputs[0];
                    float peak = 0;
                    foreach (var use in input.Uses)
                        foreach (var sample in use.Curve.keys) peak = Mathf.Max(peak, sample.value);
                    if (peak <= 0 || peak > 100 ||
                        !ProportionalShapeAnimation.TryCreate(input, true, out var normalized, out _, peak)) continue;
                    var key = signature(input, normalized);
                    if (!scaled.TryGetValue(key, out var list)) scaled.Add(key, list = new());
                    list.Add((raw, normalized));
                }
                foreach (var matches in scaled.Values)
                {
                    if (matches.Count < 2 || !matches.Any(m => NeedsFrames(m.Group))) continue;
                    var joined = new ShapeGroup { Animation = matches[0].Animation };
                    var bases = new Dictionary<int, float>();
                    foreach (var match in matches)
                    {
                        joined.Inputs.AddRange(match.Group.Inputs);
                        foreach (var input in match.Group.Inputs)
                            bases[input.Index] = match.Animation.Basis;
                    }
                    if (!TryBuild(mesh, joined, bases, workspace, probe)) continue;
                    foreach (var match in matches)
                    {
                        consumed.Add(match.Group);
                        if (match.Animation.RescalesNonzeroOutput)
                            foreach (var input in match.Group.Inputs)
                                input.ConsumedNumericalPermission |= NumericalOptimization.AnimationOutputs;
                    }
                    accepted.Add(joined);
                }
            }
            foreach (var group in source)
            {
                if (consumed.Contains(group)) continue;
                if (!NeedsFrames(group) ||
                    group.Inputs.Count >= 2 && TryBuild(mesh, group, null, workspace, probe))
                {
                    accepted.Add(group);
                    continue;
                }
                // A costly or unsupported multiframe channel must not prevent
                // a previously valid merge of the other, linear channels.
                group.Inputs.RemoveAll(s => s.RequiresPiecewiseEvaluation);
                if (group.Inputs.Count != 0) accepted.Add(group);
            }
            return accepted;
        }

        // With identical raw weights and identical frame positions Unity applies the
        // same coefficients to every input, even beyond the last frame. Keep that
        // frame grid intact: adding a synthetic frame at 100 changes extrapolation.
        private static bool HasSharedShortFrameGrid(Mesh mesh, ShapeGroup group)
        {
            int first = group.Inputs[0].Index;
            int count = mesh.GetBlendShapeFrameCount(first);
            if (count == 0 || count > MaxFrames || mesh.GetBlendShapeFrameWeight(first, count - 1) >= 100) return false;
            for (int i = 1; i < group.Inputs.Count; i++)
            {
                int index = group.Inputs[i].Index;
                if (mesh.GetBlendShapeFrameCount(index) != count) return false;
                for (int f = 0; f < count; f++)
                    if (mesh.GetBlendShapeFrameWeight(index, f) != mesh.GetBlendShapeFrameWeight(first, f)) return false;
            }
            return true;
        }

        private static bool TryBuild(Mesh mesh, ShapeGroup group, Dictionary<int, float> bases, ShapeDelta buffer,
            SparseShapeFrame.StorageProbe probe)
        {
            if (!mesh.isReadable || group.Inputs.Count > MaxFrames) return false;
            bool preserveGrid = bases == null && group.Animation.FullDeltaFromZero && HasSharedShortFrameGrid(mesh, group);
            var knots = new SortedSet<float>();
            if (!preserveGrid) knots.Add(100);
            var inputs = new List<(float Basis, SparseShapeFrame[] Frames)>();
            var linear = new Dictionary<float, List<(SparseShapeFrame Frame, float Scale)>>();
            int originalRows = 0, originalFrames = 0;
            double[] cutoffError = null;
            foreach (var input in group.Inputs)
            {
                if (input.Uses.Any(u => u.UnnormalizedDirect || u.AmplifiesRetainedValue ||
                    u.Binding.isDiscreteCurve)) return false;
                float basis = bases != null ? bases[input.Index] :
                    group.Animation.FullDeltaFromZero ? 100 : input.Weight;
                if (!(basis > 0 && basis <= 100)) return false;
                int length = mesh.GetBlendShapeFrameCount(input.Index);
                if (length == 0 || length > MaxFrames - originalFrames) return false;
                // Clamp each source independently before adding its contribution.
                // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/PlayerSettings-legacyClampBlendShapeWeights.html
                if (!preserveGrid && basis > mesh.GetBlendShapeFrameWeight(input.Index, length - 1) &&
                    !PlayerSettings.legacyClampBlendShapeWeights) return false;
                originalFrames += length;
                var frames = new SparseShapeFrame[length];
                for (int f = 0; f < length; f++)
                {
                    float weight = mesh.GetBlendShapeFrameWeight(input.Index, f);
                    if (!AnimationUsage.Finite(weight) || weight <= (f == 0 ? 0 : frames[f - 1].Weight)) return false;
                    if (preserveGrid) knots.Add(weight);
                    else if (weight < basis)
                    {
                        double projected = 100d * weight / basis;
                        float knot = (float)projected;
                        if (!(knot > 0 && knot < 100)) return false;
                        // A sub-ULP shift in weight can move a significant
                        // distance along a very short interpolation interval.
                        double left = f == 0 ? 0 : frames[f - 1].Weight;
                        double right = f + 1 == length ? basis : Math.Min(basis, mesh.GetBlendShapeFrameWeight(input.Index, f + 1));
                        double span = Math.Min(weight - left, right - weight);
                        if (span <= 0 || Math.Abs((double)knot * basis / 100 - weight) >
                            span * NumericalEquivalence.RelativeTolerance) return false;
                        knots.Add(knot);
                    }
                    buffer.Read(mesh, input.Index, f);
                    if (f == 0 && basis < 100 && !BoundCutoffError(buffer, weight, basis, ref cutoffError))
                        return false;
                    var frame = SparseShapeFrame.Capture(weight, buffer, MaxTemporaryRows - originalRows);
                    if (frame == null) return false;
                    originalRows += frame.Count;
                    frames[f] = frame;
                }
                inputs.Add((basis, frames));
                if (length == 1 && frames[0].Weight == 100)
                {
                    // Before this extension, the linear inputs sharing a raw
                    // waveform were already one frame. Compare against that
                    // result, not the sum of all authored linear buffers.
                    float key = bases == null ? 100 : basis;
                    if (!linear.TryGetValue(key, out var batch)) linear.Add(key, batch = new());
                    batch.Add((frames[0], group.Animation.FullDeltaFromZero ? 1 : input.Weight / 100));
                }
            }

            foreach (var batch in linear.Values)
            {
                if (batch.Count < 2) continue;
                buffer.Clear();
                foreach (var member in batch)
                {
                    originalRows -= member.Frame.Count;
                    member.Frame.AddTo(buffer, member.Scale);
                }
                for (int v = 0; v < buffer.Vertices.Length; v++)
                    if (buffer.Affects(v)) originalRows++;
                originalFrames -= batch.Count - 1;
            }
            if (knots.Count > originalFrames) return false;
            // A projected knot and its neighbours must remain distinguishable
            // at single precision, including when scaling the animation back.
            var output = new List<SparseShapeFrame>(knots.Count);
            int budget = originalRows;
            float previous = 0;
            foreach (float knot in knots)
            {
                if (knot - previous < 1e-4f) return false;
                previous = knot;
                buffer.Clear();
                foreach (var input in inputs)
                    if (!Accumulate(input.Frames, knot, input.Basis, buffer)) return false;
                var frame = SparseShapeFrame.Capture(knot, buffer, budget);
                if (frame == null || !probe.Preserves(frame, buffer)) return false;
                budget -= frame.Count;
                output.Add(frame);
            }
            group.Piecewise = output.ToArray();
            return true;
        }

        // A rescaled source can still be below Unity's activation threshold
        // while the combined channel is already active. Within its first
        // segment the missing delta is bounded by threshold / firstWeight.
        // Charge overlapping channels together, but allow disjoint edits.
        private static bool BoundCutoffError(ShapeDelta first, float firstWeight, float basis, ref double[] error)
        {
            double cutoff = Math.Min(SparseShapeFrame.InactiveWeight, basis);
            if (firstWeight <= cutoff) return false;
            double fraction = cutoff / firstWeight;
            error ??= new double[first.Vertices.Length];
            for (int i = 0; i < error.Length; i++)
            {
                if (!first.Affects(i)) continue;
                double largest = Math.Max(Squared(first.Vertices[i]),
                    Math.Max(Squared(first.Normals[i]), Squared(first.Tangents[i])));
                error[i] += fraction * Math.Sqrt(largest);
                if (error[i] > NumericalEquivalence.RelativeTolerance) return false;
            }
            return true;

            static double Squared(Vector3 v) => (double)v.x * v.x + (double)v.y * v.y + (double)v.z * v.z;
        }

        private static bool Accumulate(SparseShapeFrame[] frames, float knot, float basis, ShapeDelta buffer)
        {
            double w = Math.Min((double)knot * basis / 100, frames[frames.Length - 1].Weight);
            int right = 0;
            while (right < frames.Length - 1 && w > frames[right].Weight) right++;
            var end = frames[right];
            float start = right == 0 ? 0 : frames[right - 1].Weight;
            double t = (w - start) / (end.Weight - start);
            if (!(t >= 0 && t <= 1)) return false;
            if (right > 0 && t < 1) frames[right - 1].AddTo(buffer, (float)(1 - t));
            end.AddTo(buffer, (float)t);
            return true;
        }
    }
}
