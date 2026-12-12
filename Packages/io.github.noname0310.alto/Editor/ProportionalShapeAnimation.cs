using System;
using System.Collections.Generic;
using System.IO;
using Noname.AvatarTools.Analysis;
using nadena.dev.ndmf.animator;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    // A group stores sum(defaultWeight[i] / 100 * delta[i]). Each live writer
    // must consequently produce the same curve 100 * weight[i] / defaultWeight[i].
    // Binding presence is part of the proof: an absent WD Off binding holds its
    // previous value; it is not a zero curve or a restore-to-default curve.
    internal sealed class ProportionalShapeAnimation
    {
        internal readonly Dictionary<(VirtualClip Clip, string Path), NormalizedShapeCurve> Curves = new();
        internal bool ZeroOnly = true;
        internal bool RescalesNonzeroOutput;

        internal static bool TryCreate(ShapeInput shape, bool allowAnimationRounding,
            out ProportionalShapeAnimation animation, out string reason)
        {
            animation = new ProportionalShapeAnimation(); reason = null;
            foreach (var use in shape.Uses)
            {
                bool zero = AnimationUsage.IsConstantZero(use.Curve);
                if (!zero)
                {
                    if (shape.Weight == 0)
                    { reason = "a zero default has no nonzero proportional animation basis."; return false; }
                    if (shape.Weight != 100 && !allowAnimationRounding)
                    { reason = "rescaling animated weights requires animation-output numerical permission."; return false; }
                    // An unnormalized Direct tree can multiply a restored weight
                    // beyond its basis. Clamping 100*f is not equivalent to
                    // clamping basis*f. Zero-only inputs retain their old proof.
                    if (use.UnnormalizedDirect)
                    { reason = "a nonzero writer can be amplified by an unnormalized Direct Blend Tree."; return false; }
                    if (use.Binding.isDiscreteCurve)
                    { reason = "a discrete animation binding cannot be rescaled as a continuous weight."; return false; }
                }
                if (!NormalizedShapeCurve.TryCreate(use.Curve, zero ? 1 : 100d / shape.Weight,
                        out var curve))
                { reason = "the normalized curve cannot be proven finite and inside 0..100."; return false; }
                var location = (use.Clip, use.Binding.path);
                if (animation.Curves.ContainsKey(location))
                { reason = "multiple bindings resolve to the same clip and renderer path."; return false; }
                animation.Curves.Add(location, curve);
                animation.ZeroOnly &= zero;
                animation.RescalesNonzeroOutput |= !zero && shape.Weight != 100;
            }
            return true;
        }

        internal void WriteSignature(BinaryWriter writer, IReadOnlyList<CurveUse> orderedUses)
        {
            writer.Write(orderedUses.Count);
            foreach (var use in orderedUses)
            {
                writer.Write(use.ClipId); writer.Write(use.Binding.path);
                Curves[(use.Clip, use.Binding.path)].WriteSignature(writer);
            }
        }
    }

    internal sealed class NormalizedShapeCurve
    {
        private readonly Keyframe[] keys;
        private readonly WrapMode preWrapMode, postWrapMode;
        private readonly bool constant;
        private readonly float value;

        private NormalizedShapeCurve(float value) { constant = true; this.value = value; }

        private NormalizedShapeCurve(Keyframe[] keys, WrapMode preWrapMode, WrapMode postWrapMode)
        { this.keys = keys; this.preWrapMode = preWrapMode; this.postWrapMode = postWrapMode; }

        internal static bool TryCreate(AnimationCurve source, double scale, out NormalizedShapeCurve result)
        {
            result = null;
            if (source == null || source.length == 0 || double.IsInfinity(scale) || double.IsNaN(scale) || scale <= 0) return false;
            if (MotionAnalysis.Constant(source, out float constant, preserveZeroSign: false))
            {
                if (!Scale(constant, scale, out float normalized) || normalized < 0 || normalized > 100) return false;
                result = new NormalizedShapeCurve(normalized);
                return true;
            }

            var keys = source.keys;
            for (int i = 0; i < keys.Length; i++)
            {
                var key = keys[i];
                if (!MotionAnalysis.Finite(key.time) || i > 0 && key.time <= keys[i - 1].time ||
                    !Scale(key.value, scale, out float normalized) || normalized < 0 || normalized > 100 ||
                    !Tangent(key.inTangent, scale, out float inTangent) ||
                    !Tangent(key.outTangent, scale, out float outTangent) ||
                    !Weight(key.inWeight) || !Weight(key.outWeight) ||
                    (key.weightedMode & ~WeightedMode.Both) != 0) return false;
                key.value = normalized; key.inTangent = inTangent; key.outTangent = outTangent;
                keys[i] = key;
            }
            for (int i = 1; i < keys.Length; i++)
            {
                var a = keys[i - 1]; var b = keys[i];
                if (float.IsInfinity(a.outTangent) || float.IsInfinity(b.inTangent)) continue;
                // Hermite curves are cubic Beziers; weighted tangents change the
                // handle lengths. Their convex hull bounds the entire segment,
                // including values between keys. Sampling is not a range proof.
                // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Keyframe-weightedMode.html
                double dt = (double)b.time - a.time;
                double handleA = a.value + a.outTangent * dt *
                    ((a.weightedMode & WeightedMode.Out) != 0 ? a.outWeight : 1d / 3);
                double handleB = b.value - b.inTangent * dt *
                    ((b.weightedMode & WeightedMode.In) != 0 ? b.inWeight : 1d / 3);
                if (handleA < 0 || handleA > 100 || handleB < 0 || handleB > 100) return false;
            }
            result = new NormalizedShapeCurve(keys, source.preWrapMode, source.postWrapMode);
            return true;
        }

        private static bool Weight(float value) => MotionAnalysis.Finite(value) && value >= 0 && value <= 1;

        private static bool Scale(float value, double scale, out float output)
        {
            output = (float)(value * scale);
            if (output == 0) output = 0; // BlendShape numerical permission includes signed zero.
            return MotionAnalysis.Finite(value) && MotionAnalysis.Finite(output) &&
                   NumericalEquivalence.AcceptsError(value, Math.Abs(output / scale - value));
        }

        private static bool Tangent(float value, double scale, out float output)
        {
            if (float.IsInfinity(value)) { output = value; return true; }
            return Scale(value, scale, out output);
        }

        internal void WriteSignature(BinaryWriter writer)
        {
            writer.Write(constant);
            if (constant) { writer.Write(value); return; }
            writer.Write((int)preWrapMode); writer.Write((int)postWrapMode);
            writer.Write(keys.Length);
            foreach (var key in keys)
            {
                writer.Write(key.time); writer.Write(key.value);
                writer.Write(key.inTangent); writer.Write(key.outTangent);
                writer.Write((int)key.weightedMode); writer.Write(key.inWeight); writer.Write(key.outWeight);
            }
        }

        internal AnimationCurve CreateCurve(float first, float last)
        {
            if (!constant) return new AnimationCurve(keys)
                { preWrapMode = preWrapMode, postWrapMode = postWrapMode };
            return new AnimationCurve(first == last ? new[] { new Keyframe(first, value) } :
                new[] { new Keyframe(first, value), new Keyframe(last, value) })
                { preWrapMode = WrapMode.ClampForever, postWrapMode = WrapMode.ClampForever };
        }
    }
}
