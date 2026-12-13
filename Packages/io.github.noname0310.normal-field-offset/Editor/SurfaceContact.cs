using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // For one inner face, each outer face is projected along the inner face normal.
    // The gap is affine on their projected intersection polygon. Its extrema are at
    // contained corners and edge crossings, including contacts that hit no vertex ray.
    internal readonly struct ContactPlane
    {
        internal readonly int A, B, C;
        internal readonly Vector3 Coeff;
        internal readonly float Limit, Lift;

        internal ContactPlane(int a, int b, int c, Vector3 coeff, float limit, float lift)
        {
            A = a;
            B = b;
            C = c;
            Coeff = coeff;
            Limit = limit;
            Lift = lift;
        }

        internal float Residual(float[] u) => Coeff.x * u[A] + Coeff.y * u[B] + Coeff.z * u[C] - Limit;
    }

    [BurstCompile]
    internal sealed class SurfaceContact
    {
        internal ContactDeformation Profile;
        internal ContactSurface Body;
        internal ContactPlane[] Planes = Array.Empty<ContactPlane>();
        internal readonly Dictionary<int, float> Depth = new Dictionary<int, float>();

        internal static SurfaceContact Find(ContactSurface body, GarmentFit shell, ContactDeformation c, bool refine)
        {
            var result = new SurfaceContact { Profile = c, Body = body };
            if (body.G.HasSurface && shell.Field != null)
                shell.Field.WithQuery(query => result.Collect(body, shell, c, refine, query));
            return result;
        }

        // Pin one validated snapshot for the entire synchronous parallel query.
        // Each range has a private append buffer or disjoint entries in the depth map.
        private unsafe void Collect(ContactSurface body, GarmentFit shell, ContactDeformation c, bool refine,
                                    SurfaceNormalField.Query query)
        {
            var g = body.G;
            int size = g.Faces.Length / 3;
            var depth = refine ? new float[size] : null;
            var ranges = new ScanRange[SurfaceWork.Count(size)];
            try
            {
                fixed (int* indices = g.Faces, weld = g.Rep, outside = shell.Faces)
                fixed (Vector3* p = g.P, n = g.N, dir = body.Direction, fit = shell.Fitted, od = shell.Direction,
                       dv = shell.Delta)
                fixed (float* weight = shell.Pressure, anchor = body.Pin,
                       soft = body.Softness, inner = body.Pressure, peak = depth)
                {
                    for (int i = 0; i < ranges.Length; i++)
                    {
                        ranges[i] = new ScanRange { query = query,   faces = indices,       rep = weld,
                                                    outer = outside, positions = p,         normals = n,
                                                    direction = dir, fitted = fit,          outwardDirection = od,
                                                    delta = dv,      pressure = weight,     pin = anchor,
                                                    softness = soft, innerPressure = inner, depths = peak };
                        ranges[i].Configure(c);
                        if (!refine)
                            ranges[i].planes = new UnsafeList<ContactPlane>(Math.Max(64, size / ranges.Length),
                                                                            Allocator.Persistent);
                    }
                    SurfaceWork.For(size, (index, start, end) => Evaluate(ref ranges[index], start * 3, end * 3));
                }

                if (refine)
                {
                    for (int i = 0; i < size; i++)
                        if (depth[i] > 0)
                            Depth.Add(i, depth[i]);
                    return;
                }
                // Preserve the serial order even with a varying worker count. The
                // dual solver visits these constraints in the original face order.
                int total = 0;
                foreach (var range in ranges)
                    total = checked(total + range.planes.Length);
                Planes = new ContactPlane[total];
                int offset = 0;
                foreach (var range in ranges)
                {
                    int count = range.planes.Length;
                    new ReadOnlySpan<ContactPlane>(range.planes.Ptr, count)
                        .CopyTo(new Span<ContactPlane>(Planes, offset, count));
                    offset += count;
                }
            }
            finally
            {
                for (int i = 0; i < ranges.Length; i++)
                    if (ranges[i].planes.IsCreated)
                        ranges[i].planes.Dispose();
            }
        }

        [BurstCompile(FloatMode = FloatMode.Strict)]
        private static void Evaluate(ref ScanRange range, int start, int end) => range.Scan(start, end);

        private unsafe struct ScanRange
        {
            internal SurfaceNormalField.Query query;
            internal UnsafeList<ContactPlane> planes;
            internal int* faces, rep, outer;
            internal Vector3* positions, normals, direction, fitted, outwardDirection, delta;
            internal float* pressure, softness, innerPressure, pin, depths;
            private int resolve;
            private float clearance, reach, recovery, capture, expansion;
            private int a, b, k, face, layer;
            private Vector3 normal, cosines;

            internal void Configure(ContactDeformation c)
            {
                clearance = Mathf.Max(0, c.ClearanceMm) * .001f;
                reach = Mathf.Max(.0001f, c.MaximumIndentMm * .001f);
                recovery = Mathf.Max(.0001f, c.MaximumBulgeMm * .001f);
                if (c.InnerOffsetMm > 0)
                {
                    expansion = .001f * c.InnerOffsetMm;
                    capture = Mathf.Max(.0001f, c.CaptureMm * .001f);
                    recovery = Mathf.Max(recovery, capture);
                }
                resolve = c.ResolvePenetration ? 1 : 0;
            }

            internal void Scan(int start, int end)
            {
                var root = query.Extent;
                var radius = Mathf.Max(reach, recovery + clearance) + .0001f;
                var margin = new Vector3(radius, radius, radius);
                var area = new SurfaceNormalField.Box(root.Min - margin, root.Max + margin);
                var epsilon = new Vector3(.0001f, .0001f, .0001f);
                for (face = start; face < end; face += 3)
                {
                    a = rep[faces[face]];
                    b = rep[faces[face + 1]];
                    k = rep[faces[face + 2]];
                    Vector3 p = positions[a], x = positions[b] - p, y = positions[k] - p;
                    var faceBox = new SurfaceNormalField.Box(p, positions[b], positions[k]);
                    if (!faceBox.Intersects(area))
                        continue;
                    var cross = Vector3.Cross(x, y);
                    float size = cross.sqrMagnitude;
                    if (size < 1e-20f)
                        continue;
                    normal = cross / Mathf.Sqrt(size);
                    if (Vector3.Dot(normal, normals[a] + normals[b] + normals[k]) < 0)
                        normal = -normal;
                    cosines = new Vector3(Vector3.Dot(normal, direction[a]), Vector3.Dot(normal, direction[b]),
                                          Vector3.Dot(normal, direction[k]));
                    if (Mathf.Min(cosines.x, Mathf.Min(cosines.y, cosines.z)) < .05f)
                        continue;
                    // An accepted point is a barycentric point of this face plus z * normal.
                    // Bound only this prism instead of expanding by reach in all three axes.
                    var below = -reach * normal;
                    var above = (recovery + clearance) * normal;
                    var bounds = new SurfaceNormalField.Box(faceBox.Min + Vector3.Min(below, above) - epsilon,
                                                            faceBox.Max + Vector3.Max(below, above) + epsilon);
                    int node = 0, item = 0, stop = 0;
                    var dx = Vector3.Cross(y, cross) / size;
                    var dy = Vector3.Cross(cross, x) / size;
                    while (query.Next(bounds, ref node, ref item, ref stop, out int f))
                    {
                        layer = 3 * f;
                        int ia = outer[layer], ib = outer[layer + 1], ic = outer[layer + 2];
                        var outward = outwardDirection[ia] + outwardDirection[ib] + outwardDirection[ic];
                        if (outward.sqrMagnitude > 1e-8f && Vector3.Dot(normal, outward) < 0)
                            continue;
                        var u = Project(fitted[ia] - p, dx, dy, normal);
                        var v = Project(fitted[ib] - p, dx, dy, normal);
                        var w = Project(fitted[ic] - p, dx, dy, normal);
                        if (Mathf.Min(u.z, Mathf.Min(v.z, w.z)) > clearance + recovery ||
                            Mathf.Max(u.z, Mathf.Max(v.z, w.z)) < -reach)
                            continue;
                        if (Mathf.Max(u.x, Mathf.Max(v.x, w.x)) < 0 || Mathf.Max(u.y, Mathf.Max(v.y, w.y)) < 0 ||
                            Mathf.Min(u.x + u.y, Mathf.Min(v.x + v.y, w.x + w.y)) > 1)
                            continue;
                        float det = Cross(v - u, w - u);
                        if (Mathf.Abs(det) < 1e-9f)
                            continue;
                        var weightX = new Vector3(1, 0, 0);
                        var weightY = new Vector3(0, 1, 0);
                        var weightZ = new Vector3(0, 0, 1);
                        Corner(u, weightX);
                        Corner(v, weightY);
                        Corner(w, weightZ);
                        Inner(Vector3.zero, u, v, w, det);
                        Inner(weightX, u, v, w, det);
                        Inner(weightY, u, v, w, det);
                        Edge(u, v, weightX, weightY);
                        Edge(v, w, weightY, weightZ);
                        Edge(w, u, weightZ, weightX);
                    }
                }
            }

            private static Vector3 Project(Vector3 v, Vector3 x, Vector3 y,
                                           Vector3 n) => new Vector3(Vector3.Dot(v, x), Vector3.Dot(v, y),
                                                                     Vector3.Dot(v, n));

            private static float Cross(Vector3 x, Vector3 y) => x.x * y.y - x.y * y.x;

            private void Corner(Vector3 uv, Vector3 blend)
            {
                if (uv.x >= -1e-5f && uv.y >= -1e-5f && uv.x + uv.y <= 1.00001f)
                    Add(uv, blend);
            }

            private void Inner(Vector3 p, Vector3 u, Vector3 v, Vector3 w, float det)
            {
                float tx = Cross(p - u, w - u) / det, ty = Cross(v - u, p - u) / det;
                if (tx < 0 || ty < 0 || tx + ty > 1)
                    return;
                p.z = u.z * (1 - tx - ty) + v.z * tx + w.z * ty;
                Add(p, new Vector3(1 - tx - ty, tx, ty));
            }

            private void Edge(Vector3 u, Vector3 v, Vector3 a0, Vector3 b0)
            {
                if (u.x * v.x < 0)
                    Cut(u, v, a0, b0, u.x / (u.x - v.x));
                if (u.y * v.y < 0)
                    Cut(u, v, a0, b0, u.y / (u.y - v.y));
                float q = 1 - u.x - u.y, r = 1 - v.x - v.y;
                if (q * r < 0)
                    Cut(u, v, a0, b0, q / (q - r));
            }

            private void Cut(Vector3 u, Vector3 v, Vector3 a0, Vector3 b0,
                             float t) => Corner(Vector3.LerpUnclamped(u, v, t), Vector3.LerpUnclamped(a0, b0, t));

            private float Interpolate(float* data, Vector3 bary) => data[faces[face]] * bary.x
                                                                    + data[faces[face + 1]] * bary.y
                                                                    + data[faces[face + 2]] * bary.z;

            private void Add(Vector3 p, Vector3 blend)
            {
                if (p.z < -reach || p.z > clearance + recovery)
                    return;
                var bary = new Vector3(Mathf.Max(0, 1 - p.x - p.y), Mathf.Max(0, p.x), Mathf.Max(0, p.y));
                float limit = p.z - clearance;
                float lift = 0;
                // Only the fitted garment can press in. A pinned or taut span must not
                // indent the body at the position it would have reached without tension.
                if (resolve == 0 && limit < 0)
                {
                    var move = delta[outer[layer]] * blend.x + delta[outer[layer + 1]] * blend.y +
                               delta[outer[layer + 2]] * blend.z;
                    limit = Mathf.Max(limit, Mathf.Min(0, Vector3.Dot(move, normal)));
                }
                if (limit > 0 && p.z <= capture)
                {
                    // A large garment triangle may cover the body even when every
                    // corner lies outside capture. Sample the actual overlap here.
                    float load = pressure[outer[layer]] * blend.x + pressure[outer[layer + 1]] * blend.y +
                                 pressure[outer[layer + 2]] * blend.z;
                    float weight =
                        Interpolate(softness, bary) * Interpolate(innerPressure, bary) * (1 - Interpolate(pin, bary));
                    float fade = Mathf.SmoothStep(1, 0, Mathf.InverseLerp(.75f * capture, capture, p.z));
                    lift = Mathf.Clamp(expansion * load * weight * fade, 0, limit);
                }
                if (depths != null)
                {
                    float depth = Mathf.Max(-limit, lift);
                    if (depth > 1e-6f)
                    {
                        int index = face / 3;
                        depths[index] = Mathf.Max(depths[index], depth);
                    }
                    return;
                }
                planes.Add(new ContactPlane(a, b, k, Vector3.Scale(cosines, bary), limit, lift));
            }
        }
    }
}
