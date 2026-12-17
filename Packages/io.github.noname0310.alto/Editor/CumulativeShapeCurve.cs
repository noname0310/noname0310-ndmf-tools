using System;
using System.Collections.Generic;
using Noname.AvatarTools.Analysis;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    // Proof and construction use the same piecewise polynomial. Testing the
    // union of key times alone misses crossings between keys. A weighted key
    // has a non-linear time parameter, so it is outside this proof.
    internal sealed class CumulativeShapeCurve
    {
        private readonly Keyframe[] keys;
        private readonly WrapMode pre, post;
        internal double EndValue => keys[keys.Length - 1].value;
        internal double Area { get; }

        private CumulativeShapeCurve(AnimationCurve source, Keyframe[] keys, double area)
        {
            this.keys = keys;
            pre = source.preWrapMode;
            post = source.postWrapMode;
            Area = area;
        }

        private static bool Cyclic(WrapMode mode) => mode == WrapMode.Loop || mode == WrapMode.PingPong;

        internal static CumulativeShapeCurve Create(AnimationCurve curve)
        {
            if (curve == null || curve.length == 0) return null;
            var keys = curve.keys;
            double area = 0;
            for (int i = 0; i < keys.Length; i++)
            {
                var key = keys[i];
                if (key.weightedMode != WeightedMode.None || !AnimationUsage.Finite(key.time) ||
                    !(key.value >= 0 && key.value <= 100) || float.IsNaN(key.inTangent) ||
                    float.IsNaN(key.outTangent)) return null;
                if (i == 0) { area = (double)key.time * key.value; continue; }
                double width = (double)key.time - keys[i - 1].time;
                if (width <= 0) return null;
                var span = new Span(keys[i - 1], key);
                if (!InRange(span.Start, span.InSlope, span.End, span.OutSlope, width)) return null;
                area += width * ((span.Start + span.End) * .5 + width * (span.InSlope - span.OutSlope) / 12);
            }
            // Sort first by terminal value. Ties use the integral with the
            // constant tail removed so different last key times are comparable.
            var last = keys[keys.Length - 1];
            return new CumulativeShapeCurve(curve, keys, area - (double)last.time * last.value);
        }

        private readonly struct Span
        {
            internal readonly double Start, End, InSlope, OutSlope, Next;

            internal Span(Keyframe a, Keyframe b)
            {
                Start = a.value;
                Next = b.value;
                bool step = float.IsInfinity(a.outTangent) || float.IsInfinity(b.inTangent);
                End = step ? a.value : b.value;
                InSlope = step ? 0 : a.outTangent;
                OutSlope = step ? 0 : b.inTangent;
            }

            internal Span(double value)
            {
                Start = End = Next = value;
                InSlope = OutSlope = 0;
            }

            private Span(double start, double end, double incoming, double outgoing, double next)
            {
                Start = start;
                End = end;
                InSlope = incoming;
                OutSlope = outgoing;
                Next = next;
            }

            internal Span Restrict(double a, double b, double start, double end)
            {
                if (a == start && b == end) return this;
                var left = At((start - a) / (b - a), b - a);
                var right = At((end - a) / (b - a), b - a);
                return new Span(left.Value, right.Value, left.Slope, right.Slope, b == end ? Next : right.Value);
            }

            private (double Value, double Slope) At(double t, double width)
            {
                if (t == 0) return (Start, InSlope);
                if (t == 1) return (End, OutSlope);
                double a = InSlope * width, b = OutSlope * width;
                double c = 3 * (End - Start) - 2 * a - b;
                double d = 2 * (Start - End) + a + b;
                return (Start + t * (a + t * (c + t * d)), (a + t * (2 * c + 3 * d * t)) / width);
            }
        }

        private Span At(ref int i, float start, float end)
        {
            if (start < keys[0].time) return new Span(keys[0].value);
            while (i + 1 < keys.Length && keys[i + 1].time <= start) i++;
            if (i + 1 == keys.Length) return new Span(keys[i].value);
            var left = keys[i]; var right = keys[i + 1];
            return new Span(left, right).Restrict(left.time, right.time, start, end);
        }

        private static bool InRange(double start, double leftSlope, double end, double rightSlope, double dt)
        {
            // The four Bernstein coefficients bound the complete Hermite segment.
            double left = start + dt * leftSlope / 3;
            double right = end - dt * rightSlope / 3;
            return start >= 0 && start <= 100 && end >= 0 && end <= 100 &&
                   left >= 0 && left <= 100 && right >= 0 && right <= 100;
        }

        internal bool Subtract(CumulativeShapeCurve next, out AnimationCurve result, ref bool saving, ref bool distinct)
        {
            result = null;
            if ((Cyclic(pre) || Cyclic(post) || Cyclic(next.pre) || Cyclic(next.post)) &&
                (pre != next.pre || post != next.post || keys[0].time != next.keys[0].time ||
                keys[keys.Length - 1].time != next.keys[next.keys.Length - 1].time)) return false;
            var times = new SortedSet<float>();
            foreach (var k in keys) times.Add(k.time);
            foreach (var k in next.keys) times.Add(k.time);
            var output = new Keyframe[times.Count];
            int index = 0, a = 0, b = 0;
            double first = (double)keys[0].value - next.keys[0].value;
            if (first < 0) return false;
            output[0] = new Keyframe(times.Min, (float)first);
            if (times.Count == 1)
            {
                saving |= first == 0 && keys[0].value != 0;
                distinct |= first != 0;
            }
            foreach (float time in times)
            {
                if (time == times.Min) continue;
                var key = output[index];
                var x = At(ref a, key.time, time);
                var y = next.At(ref b, key.time, time);
                double start = x.Start - y.Start, end = x.End - y.End, after = x.Next - y.Next;
                double incoming = x.InSlope - y.InSlope, outgoing = x.OutSlope - y.OutSlope;
                double dt = (double)time - key.time;
                if (!(after >= 0 && after <= 100) || !InRange(start, incoming, end, outgoing, dt)) return false;
                var right = new Keyframe(time, (float)after);
                bool flat = start == end && incoming == 0 && outgoing == 0;
                if (after != end)
                {
                    // One Unity key cannot end a moving cubic and jump at the
                    // same instant. Only a genuine hold can encode a step.
                    if (!flat) return false;
                    key.outTangent = right.inTangent = float.PositiveInfinity;
                }
                else
                {
                    key.outTangent = (float)incoming;
                    right.inTangent = (float)outgoing;
                    if (!InRange(key.value, key.outTangent, right.value, right.inTangent, dt) ||
                        !NumericalEquivalence.AcceptsError(key.value, Math.Abs(key.value - start) +
                            Math.Abs(key.outTangent - incoming) * dt / 3) ||
                        !NumericalEquivalence.AcceptsError(right.value, Math.Abs(right.value - end) +
                            Math.Abs(right.inTangent - outgoing) * dt / 3)) return false;
                }
                saving |= flat && start == 0 && (x.Start > 0 || x.End > 0 || x.InSlope != 0 || x.OutSlope != 0);
                distinct |= !flat || start != 0 || after != 0;
                output[index++] = key;
                output[index] = right;
            }
            result = new AnimationCurve(output) { preWrapMode = pre, postWrapMode = post };
            return true;
        }
    }
}
