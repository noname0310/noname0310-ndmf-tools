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
        internal readonly Vector4[] Columns = new Vector4[9];
        internal readonly Vector4 Direction, Knots;
        internal readonly bool Nonlinear;
        internal readonly double TrainingError;

        private ColorModel(Vector4[] input, Vector4[] expected, bool nonlinear)
        {
            Nonlinear = nonlinear;
            int n = nonlinear ? 9 : 5;
            var matrix = new double[n, n + 3];
            var x = new double[n];
            if (nonlinear)
            {
                // Largest variance axis of this image. Retain the affine branch
                // so hue and saturation can vary independently of this axis.
                var mean = Vector4.zero;
                foreach (var p in input) mean += p;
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
                        var d = p - mean;
                        d.w = 0;
                        sum += d * Vector4.Dot(d, axis);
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
                    for (int i = 0; i < 4; i++) x[i + 5] = Math.Max(0, dot - Knots[i]);
                }
                for (int i = 0; i < n; i++)
                {
                    for (int j = 0; j < n; j++) matrix[i, j] += x[i] * x[j];
                    for (int j = 0; j < 3; j++) matrix[i, n + j] += x[i] * q[j];
                }
            }

            // The ridge makes constant channels and duplicated knots safe.
            for (int i = 1; i < n; i++) matrix[i, i] += 1e-7 * input.Length;
            for (int i = 0; i < n; i++)
            {
                double scale = matrix[i, i];
                if (!(scale > 1e-12))
                {
                    TrainingError = double.PositiveInfinity;
                    return;
                }
                for (int j = i; j < n + 3; j++) matrix[i, j] /= scale;
                for (int j = 0; j < n; j++)
                {
                    if (i == j) continue;
                    double c = matrix[j, i];
                    for (int k = i; k < n + 3; k++) matrix[j, k] -= matrix[i, k] * c;
                }
            }
            for (int i = 0; i < n; i++)
            {
                var value = new Vector4(0,0,0,i == 4 ? 1 : 0);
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
                var delta = Decode(input[i]) - expected[i];
                total += delta.sqrMagnitude;
            }
            TrainingError = Math.Sqrt(total / (3 * input.Length));
        }

        internal static ColorModel Fit(Vector4[] input, Vector4[] expected, bool nonlinear)
        {
            if (input.Length == 0 || input.Length != expected.Length) return null;
            var model = new ColorModel(input, expected, nonlinear);
            return double.IsNaN(model.TrainingError) || double.IsInfinity(model.TrainingError) ? null : model;
        }

        internal Vector4 Decode(Vector4 v)
        {
            var p = Columns[0];
            for (int i = 0; i < 4; i++) p += v[i] * Columns[i + 1];
            if (Nonlinear)
            {
                var projection = Vector4.Dot(v, Direction);
                for (int i = 0; i < 4; i++) p += Math.Max(0, projection - Knots[i]) * Columns[i + 5];
            }
            for (int i = 0; i < 4; i++) p[i] = Mathf.Clamp01(p[i]);
            return p;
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
