using System;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // Learn the residual of an RGB transform from an existing streamed texture.
    // The optional hidden layer is four rectified projections with thresholds
    // at empirical quantiles. The output remains a single hardware sample.
    internal sealed class ColorModel
    {
        internal const double Ridge = 1e-7;
        internal static double PerceptualWeight(double minimum) => 1 / (.001 + minimum);

        internal readonly Vector4[] Columns = new Vector4[9];
        internal readonly Vector4 Direction, Knots;
        internal readonly bool Nonlinear;
        internal readonly double TrainingError;

        private ColorModel(Vector4[] input, Vector4[] expected, bool nonlinear, bool perceptual, float peakLimit)
        {
            Nonlinear = nonlinear;
            int n = nonlinear ? 9 : 5;
            var matrix = new double[n, n + 3];
            var sums = new double[n * (n + 3)];
            var x = new double[n];
            if (nonlinear)
            {
                // Largest variance axis of this image. Retain the affine branch
                // so hue and saturation can vary independently of this axis.
                var mean = Vector4.zero;
                foreach (var p in input)
                {
                    mean.x += p.x;
                    mean.y += p.y;
                    mean.z += p.z;
                }
                mean /= input.Length;
                var axis = Vector4.zero;
                var largest = 0f;
                foreach (var p in input)
                {
                    var d = p - mean;
                    d.w = 0;
                    if (d.sqrMagnitude <= largest) continue;
                    largest = d.sqrMagnitude;
                    axis = d.normalized;
                }
                for (int i = 0; i < 5; i++)
                {
                    Vector4 sum = Vector4.zero;
                    foreach (var p in input)
                    {
                        float r = p.x - mean.x, g = p.y - mean.y, b = p.z - mean.z;
                        float dot = r * axis.x + g * axis.y + b * axis.z;
                        sum.x += r * dot;
                        sum.y += g * dot;
                        sum.z += b * dot;
                    }
                    axis = sum.normalized;
                }
                Direction = axis;
                var sorted = new float[input.Length];
                for (int i = 0; i < input.Length; i++) sorted[i] = Vector4.Dot(input[i], axis);
                Array.Sort(sorted);
                Knots = new Vector4(sorted[sorted.Length / 5], sorted[sorted.Length * 2 / 5],
                    sorted[sorted.Length * 3 / 5], sorted[sorted.Length * 4 / 5]);
            }
            x[0] = 1;
            for (int t = 0; t < input.Length; t++)
            {
                var p = input[t];
                var q = expected[t];
                if (p.w != q.w)
                {
                    TrainingError = double.PositiveInfinity;
                    return;
                }
                x[1] = p.x; x[2] = p.y; x[3] = p.z; x[4] = p.w;
                if (nonlinear)
                {
                    float dot = Vector4.Dot(p, Direction);
                    x[5] = Math.Max(0, dot - Knots.x);
                    x[6] = Math.Max(0, dot - Knots.y);
                    x[7] = Math.Max(0, dot - Knots.z);
                    x[8] = Math.Max(0, dot - Knots.w);
                }
                // Verification measures the largest error in sqrt(linear RGB).
                // Its squared derivative grows like 1/x in dark fabric. Use a
                // shared weight for all three outputs and cap it near black.
                double weight = perceptual ? PerceptualWeight(Math.Min(q.x, Math.Min(q.y, q.z))) : 1;
                for (int i = 0, offset = 0; i < n; i++, offset += n + 3)
                {
                    double scaled = x[i] * weight;
                    for (int j = i; j < n; j++) sums[offset + j] += scaled * x[j];
                    sums[offset + n] += scaled * q.x;
                    sums[offset + n + 1] += scaled * q.y;
                    sums[offset + n + 2] += scaled * q.z;
                }
            }

            // The ridge makes constant channels and duplicated knots safe.
            Buffer.BlockCopy(sums, 0, matrix, 0, sizeof(double) * sums.Length);
            for (int i = 1; i < n; i++)
            {
                for (int j = 0; j < i; j++) matrix[i, j] = matrix[j, i];
                matrix[i, i] += Ridge * input.Length;
            }
            if (!Solve(matrix, n, n + 3))
            {
                TrainingError = double.PositiveInfinity;
                return;
            }
            for (int i = 0; i < n; i++)
            {
                var value = new Vector4(0, 0, 0, i == 4 ? 1 : 0);
                for (int j = 0; j < 3; j++) value[j] = (float)matrix[i, n + j];
                if (!SurfaceEncoding.Finite(value) || value.sqrMagnitude > 128)
                {
                    TrainingError = double.PositiveInfinity;
                    return;
                }
                Columns[i] = value;
            }
            double total = 0;
            for (int i = 0; i < input.Length; i++)
            {
                var color = Decode(input[i]);
                var target = expected[i];
                float r = color.x - target.x, g = color.y - target.y, b = color.z - target.z;
                // A single bad training point also occurs in the full-grid GPU
                // comparison. Only use this as a rejection test, with room for
                // rounding differences between managed and shader arithmetic.
                if (ExceedsPeak(r, color.x, target.x, peakLimit) ||
                    ExceedsPeak(g, color.y, target.y, peakLimit) ||
                    ExceedsPeak(b, color.z, target.z, peakLimit))
                {
                    TrainingError = double.PositiveInfinity;
                    return;
                }
                total += r * r + g * g + b * b;
            }
            TrainingError = Math.Sqrt(total / (3 * input.Length));
        }

        private static bool ExceedsPeak(float difference, float color, float target, float limit) =>
            Math.Abs(difference) > limit * limit && Math.Abs(Math.Sqrt(color) - Math.Sqrt(target)) > limit;

        // Ridge-regularized normal equations. Each right-hand side is an
        // observable color component. Singular and non-finite fits must fail.
        internal static bool Solve(double[,] matrix, int n, int width)
        {
            for (int i = 0; i < n; i++)
            {
                double scale = matrix[i, i];
                if (!(scale > 1e-12) || double.IsInfinity(scale)) return false;
                for (int j = i; j < width; j++) matrix[i, j] /= scale;
                for (int j = 0; j < n; j++)
                {
                    if (i == j) continue;
                    double c = matrix[j, i];
                    for (int k = i; k < width; k++) matrix[j, k] -= matrix[i, k] * c;
                }
            }
            return true;
        }

        private ColorModel() { }

        internal static ColorModel FromRows(Vector4 red, Vector4 green, Vector4 blue)
        {
            var model = new ColorModel();
            for (int i = 0; i < 4; i++)
            {
                var column = new Vector4(red[i], green[i], blue[i], 0);
                if (!SurfaceEncoding.Finite(column) || column.sqrMagnitude > 128) return null;
                // Regression rows use (R, G, B, bias). The emitted shader
                // keeps its bias before its four input-channel coefficients.
                model.Columns[i == 3 ? 0 : i + 1] = column;
            }
            model.Columns[4].w = 1;
            return model;
        }

        internal static ColorModel Fit(Vector4[] input, Vector4[] expected, bool nonlinear,
            bool perceptual = false, float peakLimit = float.PositiveInfinity)
        {
            if (input.Length == 0 || input.Length != expected.Length) return null;
            var model = new ColorModel(input, expected, nonlinear, perceptual, peakLimit);
            return double.IsNaN(model.TrainingError) || double.IsInfinity(model.TrainingError) ? null : model;
        }

        internal Vector4 Decode(Vector4 v)
        {
            var p = Columns[0];
            Add(ref p, v.x, Columns[1]);
            Add(ref p, v.y, Columns[2]);
            Add(ref p, v.z, Columns[3]);
            Add(ref p, v.w, Columns[4]);
            if (Nonlinear)
            {
                var projection = Vector4.Dot(v, Direction);
                Add(ref p, Math.Max(0, projection - Knots.x), Columns[5]);
                Add(ref p, Math.Max(0, projection - Knots.y), Columns[6]);
                Add(ref p, Math.Max(0, projection - Knots.z), Columns[7]);
                Add(ref p, Math.Max(0, projection - Knots.w), Columns[8]);
            }
            return new Vector4(Mathf.Clamp01(p.x), Mathf.Clamp01(p.y), Mathf.Clamp01(p.z), v.w);
        }

        private static void Add(ref Vector4 color, float weight, in Vector4 column)
        {
            color.x += column.x * weight;
            color.y += column.y * weight;
            color.z += column.z * weight;
        }

        private static string Number(float x) =>
            x.ToString("0.00000000E+00", CultureInfo.InvariantCulture);
        private static string Vec3(Vector4 v) =>
            "float3(" + Number(v.x) + "," + Number(v.y) + "," + Number(v.z) + ")";

        internal string Expression()
        {
            var expr = new StringBuilder("float4(saturate(").Append(Vec3(Columns[0]));
            for (int i = 0; i < 4; i++)
                expr.Append("+v.").Append("xyzw"[i]).Append("*").Append(Vec3(Columns[i + 1]));
            if (Nonlinear)
                for (int i = 0; i < 4; i++)
                    expr.Append("+max(0.0,dot(v.xyz,").Append(Vec3(Direction)).Append(")-(")
                        .Append(Number(Knots[i])).Append("))*").Append(Vec3(Columns[i + 5]));
            return expr.Append("),v.w)").ToString();
        }
    }
}
