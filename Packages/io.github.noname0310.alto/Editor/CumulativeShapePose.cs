using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    // For cumulative channels D[i] with w[i] >= w[i + 1], store complete
    // poses P[i] = sum(D[0..i]) and drive P[i] with w[i] - w[i + 1].
    // Unlike selecting one in-between frame by a single progress value,
    // this linear change of basis also commutes with a blend of distant poses.
    internal sealed class CumulativeShapePose
    {
        private readonly ShapeInput input;
        private readonly ShapeGroup group;
        private readonly CurveUse[] writers;
        private readonly CumulativeShapeCurve[] curves;
        private readonly float weight;
        private readonly double tail, area;
        private AnimationCurve[] differences;
        private float newWeight;
        internal SparseShapeFrame Frame { get; private set; }
        internal string Name => group != null ? group.Name : input.Name;
        internal float DefaultWeight => differences == null ? weight : newWeight;

        private CumulativeShapePose(ShapeInput input, ShapeGroup group, CurveUse[] writers, CumulativeShapeCurve[] curves)
        {
            this.input = input;
            this.group = group;
            this.writers = writers;
            this.curves = curves;
            weight = group?.DefaultWeight ?? input.Weight;
            tail = weight + curves.Sum(c => c.EndValue);
            area = curves.Sum(c => c.Area);
        }

        private static int Compare(CumulativeShapePose a, CumulativeShapePose b)
        {
            // Only a proposal order. Every adjacent pair must pass the
            // polynomial proof, including every writer and the default.
            int comparison = b.tail.CompareTo(a.tail);
            if (comparison == 0) comparison = b.area.CompareTo(a.area);
            return comparison != 0 ? comparison : a.input.Index.CompareTo(b.input.Index);
        }

        private sealed class WriterSet : IEqualityComparer<CurveUse[]>
        {
            internal static readonly WriterSet Instance = new();

            public int GetHashCode(CurveUse[] uses)
            {
                int hash = uses.Length;
                foreach (var use in uses)
                    hash = unchecked((hash * 397 ^ use.ClipId) * 397 ^ use.Binding.path.GetHashCode());
                return hash;
            }

            public bool Equals(CurveUse[] first, CurveUse[] second)
            {
                if (first.Length != second.Length) return false;
                for (int i = 0; i < first.Length; i++)
                {
                    var a = first[i]; var b = second[i];
                    if (a.Clip != b.Clip || a.Binding.path != b.Binding.path ||
                        !a.DefaultContexts.SetEquals(b.DefaultContexts)) return false;
                }
                return true;
            }
        }

        internal static void Plan(OptimizationPlan plan, List<ShapeInput> inputs)
        {
            if (inputs.Count < 2) return;
            using var cost = AnalysisCost.Measure("Cumulative BlendShape poses");
            var merged = new HashSet<int>();
            var eligible = new HashSet<ShapeInput>(inputs);
            var buckets = new Dictionary<CurveUse[], List<CumulativeShapePose>>(WriterSet.Instance);
            foreach (var group in plan.Groups)
            {
                foreach (var input in group.Inputs) merged.Add(input.Index);
                if (!group.ExactCopy && group.Piecewise == null && !group.Animation.ZeroOnly &&
                    group.Inputs.All(eligible.Contains)) Offer(group.Inputs[0], group);
            }
            foreach (var input in inputs)
                if (!merged.Contains(input.Index)) Offer(input, null);

            using var probe = new SparseShapeFrame.StorageProbe();
            ShapeDelta running = null, delta = null, buffer = null;
            foreach (var bucket in buckets.Values)
            {
                if (bucket.Count < 2) continue;
                bucket.Sort(Compare);
                int first = 0;
                for (int i = 1; i <= bucket.Count; i++)
                {
                    if (i < bucket.Count && bucket[i - 1].TryLink(bucket[i])) continue;
                    if (i - first >= 2)
                    {
                        int n = plan.Source.vertexCount;
                        running ??= new ShapeDelta(n);
                        delta ??= new ShapeDelta(n);
                        buffer ??= new ShapeDelta(n);
                        PrepareFrames(plan, bucket, first, i, running, delta, buffer, probe);
                    }
                    first = i;
                }
            }

            void Offer(ShapeInput input, ShapeGroup group)
            {
                var writers = input.Uses.OrderBy(u => u.ClipId).ThenBy(u => u.Binding.path, StringComparer.Ordinal).ToArray();
                var curves = new CumulativeShapeCurve[writers.Length];
                for (int i = 0; i < writers.Length; i++)
                {
                    var use = writers[i];
                    if (i > 0 && writers[i - 1].Clip == use.Clip && writers[i - 1].Binding.path == use.Binding.path) return;
                    var curve = use.Curve;
                    if (group != null)
                    {
                        // The proportional pass writes the normalized curve,
                        // including a constant spanning the union of key times.
                        float from = float.PositiveInfinity, to = float.NegativeInfinity;
                        foreach (var member in group.Inputs)
                        foreach (var w in member.Uses)
                        {
                            if (w.Clip != use.Clip || w.Binding.path != use.Binding.path) continue;
                            from = Mathf.Min(from, w.Curve[0].time);
                            to = Mathf.Max(to, w.Curve[w.Curve.length - 1].time);
                        }
                        curve = group.Animation.Curves[(use.Clip, use.Binding.path)].CreateCurve(from, to);
                    }
                    curves[i] = CumulativeShapeCurve.Create(curve);
                    if (curves[i] == null) return;
                }
                if (!buckets.TryGetValue(writers, out var list)) buckets.Add(writers, list = new());
                list.Add(new CumulativeShapePose(input, group, writers, curves));
            }
        }

        internal static bool Eligible(ShapeInput shape) =>
            !shape.RequiresPiecewiseEvaluation &&
            shape.Uses.Count > 0 && shape.IgnoredUses.Count == 0 && shape.UnreachableUses.Count == 0 &&
            !shape.Uses.Any(u => u.ReadOnly || u.Additive || u.AmplifiesRetainedValue || u.UnnormalizedDirect ||
                u.Binding.isDiscreteCurve || u.Curve == null || u.Curve.length == 0);

        private bool TryLink(CumulativeShapePose next)
        {
            if (weight < next.weight) return false;
            bool saving = false, distinct = false;
            var result = new AnimationCurve[curves.Length];
            for (int i = 0; i < curves.Length; i++)
                if (!curves[i].Subtract(next.curves[i], out result[i], ref saving, ref distinct)) return false;
            // Require a real common non-zero interval to disappear. Merely
            // having similar curves or an ordered sequence of states is not a win.
            if (!saving || !distinct) return false;
            newWeight = weight - next.weight;
            differences = result;
            return true;
        }

        private void ReadDelta(Mesh source, ShapeDelta delta, ShapeDelta buffer)
        {
            if (group == null) { delta.Read(source, input.Index, 0); return; }
            delta.Clear();
            foreach (var member in group.Inputs)
            {
                buffer.Read(source, member.Index, 0);
                delta.Add(buffer, group.Animation.FullDeltaFromZero ? 1 : member.Weight / 100);
            }
        }

        private static bool AmplifiesTinyWeights(ShapeDelta accumulated)
        {
            // Unity can ignore a nonzero BlendShape weight of 0.0001 or
            // less. A difference between two large, nearly equal weights
            // can fall into that range. Bound the new contribution before
            // subtracting the next channel, retaining the original terminal
            // weight at the boundary instead of clipping small weights.
            const double tinyFraction = SparseShapeFrame.InactiveWeight / 100;
            double limit = NumericalEquivalence.RelativeTolerance / tinyFraction;
            double squared = limit * limit;
            for (int i = 0; i < accumulated.Vertices.Length; i++)
                if (accumulated.Vertices[i].sqrMagnitude > squared ||
                    accumulated.Normals[i].sqrMagnitude > squared || accumulated.Tangents[i].sqrMagnitude > squared)
                    return true;
            return false;
        }

        private static void PrepareFrames(OptimizationPlan plan, List<CumulativeShapePose> poses, int first, int end,
            ShapeDelta running, ShapeDelta delta, ShapeDelta buffer, SparseShapeFrame.StorageProbe probe)
        {
            // Count the same sparse rows as the GPU blend shape buffer,
            // including rows with only normals or tangents. A chain of
            // disjoint edits can otherwise turn linear storage into quadratic.
            const int rowLimit = 1 << 20;
            int before = 0, after = 0;
            running.Clear();
            for (int i = first; i < end; i++)
            {
                var channel = poses[i];
                channel.ReadDelta(plan.Source, delta, buffer);
                int active = 0;
                for (int v = 0; v < delta.Vertices.Length; v++) if (delta.Affects(v)) active++;
                bool valid = active != 0 && active <= rowLimit - before &&
                    (plan.Effects == null || plan.Effects.HasEffect(delta));
                before += active;
                running.Add(delta, 1);
                var frame = valid ? SparseShapeFrame.Capture(100, running, rowLimit - after) : null;
                valid &= frame != null && frame.Count != 0 && (i == first || probe.Preserves(frame, running));
                if (valid)
                {
                    after += frame.Count;
                    if (i != first) channel.Frame = frame;
                    if (i + 1 < end && !AmplifiesTinyWeights(running)) continue;
                    channel.differences = null;
                    if (i > first && after * 10 <= before * 11)
                        for (int j = first; j <= i; j++) plan.Poses.Add(poses[j]);
                }
                first = i + 1;
                before = after = 0;
                running.Clear();
            }
        }

        internal void Rewrite()
        {
            if (differences == null) return;
            for (int i = 0; i < writers.Length; i++)
            {
                var binding = writers[i].Binding;
                binding.propertyName = "blendShape." + Name;
                writers[i].Clip.SetFloatCurve(binding, differences[i]);
            }
        }
    }
}
