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

        // Unity's editor Mono evaluates the original dot-minus-limit expression
        // with wide intermediates. Match its single rounding point in Burst.
        // Rounding the dot first can change which side of a bound is active.
        private float Residual(float a, float b, float c) =>
            (float)((double)Coeff.x * a + (double)Coeff.y * b + (double)Coeff.z * c - Limit);

        internal float Residual(float[] u) => Residual(u[A], u[B], u[C]);
        internal unsafe float Residual(float* u) => Residual(u[A], u[B], u[C]);
        internal unsafe float Project(float* u) =>
            (float)((double)Coeff.x * u[A] + (double)Coeff.y * u[B] + (double)Coeff.z * u[C]);
    }

    [BurstCompile]
    internal sealed class SurfaceContact
    {
        internal ContactDeformation Profile;
        internal ContactSurface Body;
        internal ContactPlane[] Planes = Array.Empty<ContactPlane>();
        internal readonly Dictionary<int, float> Depth = new Dictionary<int, float>();

        internal int ReusedFaces, ReusedPlanes;

        // Both triangles contribute to a contact. Keep the second set of
        // barycentric coordinates only for explicitly requested repairs.
        internal struct Crossing
        {
            internal ContactPlane Lower, Upper;
        }

        private Crossing[] crossings;

        internal static Crossing[] InitialCrossings(ContactSurface lower, ContactSurface upper, float gap, float reach)
        {
            if (!lower.G.HasSurface || !upper.G.HasSurface)
                return Array.Empty<Crossing>();
            var result = new SurfaceContact();
            var shell = new GarmentFit(upper);
            shell.Field.WithQuery(query => result.Collect(lower, shell, null, false, query, lower.G.P, gap, reach,
                                                         upperWeld: upper.G.Rep));
            return result.crossings;
        }

        internal static SurfaceContact Find(ContactSurface body, GarmentFit shell, ContactDeformation c, bool refine,
                                            ContactProjection reference = null)
        {
            var result = new SurfaceContact { Profile = c, Body = body };
            if (body.G.HasSurface && shell.Field != null)
                shell.Field.WithQuery(query => result.Collect(body, shell, c, refine, query, body.G.P,
                                                               reference: reference));
            return result;
        }

        // One side is stationary throughout a settle or release loop. Each face
        // depends only on its three welded corners, the frozen surface and the
        // immutable query parameters. Reuse empty intervals as well as hits.
        internal sealed class Recheck
        {
            private readonly ContactProjection projection;
            private readonly float gap, reach;
            private readonly Vector3[] pull;
            private Vector3[] initial;

            internal Recheck(ContactSurface moving, GarmentFit stationary, float gap, float reach,
                             Vector3[] pull = null)
            {
                projection = new ContactProjection(moving, stationary, null, false);
                this.gap = gap;
                this.reach = reach;
                this.pull = pull;
            }

            // The caller retains the first position buffer and writes subsequent
            // passes to scratch storage. A single snapshot serves all opponents.
            internal ContactPlane[] Sample(Vector3[] positions)
            {
                var field = projection.Shell.Field;
                if (field == null)
                    return Array.Empty<ContactPlane>();
                var result = new SurfaceContact();
                initial ??= positions;
                field.WithQuery(query => result.Collect(projection.Body, projection.Shell, null, false, query,
                                                       positions, gap, reach, pull, projection, initial: initial));
                return result.Planes;
            }
        }

        // Pin one validated snapshot for the entire synchronous parallel query.
        // Each range has a private append buffer or disjoint entries in the depth map.
        private unsafe void Collect(ContactSurface body, GarmentFit shell, ContactDeformation c, bool refine,
                                    SurfaceNormalField.Query query, Vector3[] current, float gap = 0, float reach = 0,
                                    Vector3[] pull = null, ContactProjection reference = null, int[] upperWeld = null,
                                    Vector3[] initial = null)
        {
            var g = body.G;
            int size = g.ContactTriangles.Length / 3;
            bool record = reference != null && reference.Rows == null;
            if (record && (reference.Body != body || reference.Shell != shell || reference.Profile != c ||
                           (reference.Depth != null) != refine))
                throw new InvalidOperationException("Inconsistent contact projection source.");
            byte[] changed = null;
            SurfaceNormalField.Box affected = default;
            bool replay = !record && reference != null &&
                          (initial != null || reference.Match(body, shell, c, refine, out changed, out affected));
            var depth = refine ? record ? reference.Depth : new float[size] : null;
            var ranges = new ScanRange[SurfaceWork.Count(size)];
            try
            {
                fixed (int* indices = g.ContactTriangles, weld = g.Rep, outside = shell.Faces)
                fixed (int* otherWeld = upperWeld)
                fixed (byte* dirty = changed)
                fixed (Vector3* first = initial)
                fixed (int* offsets = reference?.Offsets)
                fixed (ContactPlane* prior = reference?.Rows)
                fixed (float* originalDepth = reference?.Depth)
                fixed (Vector3* p = current, n = g.N, dir = body.Direction, fit = shell.Fitted, od = shell.Direction,
                       dv = pull ?? shell.Delta)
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
                        if (record)
                            ranges[i].counts = offsets;
                        if (replay)
                        {
                            ranges[i].dirty = dirty;
                            ranges[i].initial = first;
                            ranges[i].affected = affected;
                            ranges[i].priorDepth = originalDepth;
                            ranges[i].prior = prior;
                            ranges[i].offsets = offsets;
                        }
                        if (c == null)
                            ranges[i].ConfigureLayer(gap, reach, pull != null);
                        else
                            ranges[i].Configure(c, shell.Weight);
                        if (upperWeld != null)
                        {
                            ranges[i].upperRep = otherWeld;
                            ranges[i].crossings = new UnsafeList<Crossing>(64, Allocator.Persistent);
                        }
                        else if (!refine)
                            ranges[i].planes = new UnsafeList<ContactPlane>(Math.Max(64, size / ranges.Length),
                                                                            Allocator.Persistent);
                    }
                    SurfaceWork.For(size, (index, start, end) => Evaluate(ref ranges[index], start * 3, end * 3));
                }

                foreach (var range in ranges)
                {
                    ReusedFaces += range.reusedFaces;
                    ReusedPlanes += range.reusedPlanes;
                }
                if (refine)
                {
                    if (record)
                        reference.Complete(Planes);
                    for (int i = 0; i < size; i++)
                        if (depth[i] > 0)
                            Depth.Add(i, depth[i]);
                    return;
                }
                if (upperWeld != null)
                {
                    int length = 0;
                    foreach (var range in ranges)
                        length = checked(length + range.crossings.Length);
                    crossings = new Crossing[length];
                    int index = 0;
                    foreach (var range in ranges)
                    {
                        int count = range.crossings.Length;
                        new ReadOnlySpan<Crossing>(range.crossings.Ptr, count).CopyTo(crossings.AsSpan(index));
                        index += count;
                    }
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
                if (record)
                    reference.Complete(Planes);
            }
            finally
            {
                for (int i = 0; i < ranges.Length; i++)
                {
                    if (ranges[i].planes.IsCreated)
                        ranges[i].planes.Dispose();
                    if (ranges[i].crossings.IsCreated)
                        ranges[i].crossings.Dispose();
                }
            }
        }

        [BurstCompile(FloatMode = FloatMode.Strict)]
        private static void Evaluate(ref ScanRange range, int start, int end) => range.Scan(start, end);

        private unsafe struct ScanRange
        {
            internal SurfaceNormalField.Query query;
            internal UnsafeList<ContactPlane> planes;
            internal UnsafeList<Crossing> crossings;
            internal int* upperRep;
            internal ContactPlane* prior;
            internal float* priorDepth;
            internal int* counts, offsets;
            internal byte* dirty;
            internal SurfaceNormalField.Box affected;
            internal int reusedFaces, reusedPlanes;
            internal int* faces, rep, outer;
            internal Vector3* positions, normals, direction, fitted, outwardDirection, delta, initial;
            internal float* pressure, softness, innerPressure, pin, depths;
            private int resolve;
            private float clearance, reach, recovery, capture, expansion, garmentWeight;
            private int a, b, k, face, layer;
            private Vector3 normal, cosines;

            internal void ConfigureLayer(float gap, float distance, bool releasePull)
            {
                clearance = gap;
                reach = distance;
                resolve = releasePull ? 3 : 2;
            }

            internal void Configure(ContactDeformation c, float weight)
            {
                garmentWeight = weight;
                clearance = Mathf.Max(0, c.ClearanceMm) * .001f;
                reach = Mathf.Max(.0001f, c.MaximumIndentMm * .001f);
                recovery = Mathf.Max(.0001f, c.MaximumBulgeMm * .001f);
                if (c.InnerOffsetMm > 0)
                {
                    expansion = .001f * c.InnerOffsetMm * weight;
                    capture = Mathf.Max(.0001f, c.CaptureMm * .001f);
                    recovery = Mathf.Max(recovery, capture);
                }
                resolve = c.ResolvePenetration ? 1 : 0;
            }

            private void Replay(int id)
            {
                if (depths != null)
                    depths[id] = priorDepth[id];
                else
                {
                    int first = offsets[id], count = offsets[id + 1] - first;
                    if (count != 0)
                        planes.AddRange(prior + first, count);
                    reusedPlanes += count;
                }
                reusedFaces++;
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
                    if (initial != null && positions[a].Equals(initial[a]) && positions[b].Equals(initial[b]) &&
                        positions[k].Equals(initial[k]))
                    {
                        Replay(face / 3);
                        continue;
                    }
                    // A zero pull cannot have a positive inward component
                    // anywhere on this triangle, even at an edge crossing.
                    if (resolve == 3 && delta[a].Equals(Vector3.zero) && delta[b].Equals(Vector3.zero) &&
                        delta[k].Equals(Vector3.zero))
                        continue;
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
                    var axes = resolve == 3 ? normals : direction;
                    cosines = new Vector3(Vector3.Dot(normal, axes[a]), Vector3.Dot(normal, axes[b]),
                                          Vector3.Dot(normal, axes[k]));
                    if (resolve == 3)
                        normal = -normal;
                    if (Mathf.Min(cosines.x, Mathf.Min(cosines.y, cosines.z)) < .05f)
                        continue;
                    // An accepted point is a barycentric point of this face plus z * normal.
                    // Bound only this prism instead of expanding by reach in all three axes.
                    var below = -reach * normal;
                    var above = (recovery + clearance) * normal;
                    var bounds = new SurfaceNormalField.Box(faceBox.Min + Vector3.Min(below, above) - epsilon,
                                                            faceBox.Max + Vector3.Max(below, above) + epsilon);
                    if (dirty != null && dirty[faces[face]] == 0 && dirty[faces[face + 1]] == 0 &&
                        dirty[faces[face + 2]] == 0 && !affected.Intersects(bounds))
                    {
                        Replay(face / 3);
                        continue;
                    }
                    int node = 0, item = 0, stop = 0;
                    var dx = Vector3.Cross(y, cross) / size;
                    var dy = Vector3.Cross(cross, x) / size;
                    while (query.Next(bounds, ref node, ref item, ref stop, out int f))
                    {
                        layer = 3 * f;
                        int ia = outer[layer], ib = outer[layer + 1], ic = outer[layer + 2];
                        var outward = outwardDirection[ia] + outwardDirection[ib] + outwardDirection[ic];
                        if (resolve == 2 && Vector3.Dot(normal, outward) < .35f * outward.magnitude)
                            continue;
                        if (resolve != 3 && outward.sqrMagnitude > 1e-8f && Vector3.Dot(normal, outward) < 0)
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
                if (resolve >= 2)
                {
                    if (upperRep != null)
                    {
                        // A positive gap smaller than the requested clearance
                        // is not an initial intersection. Include edge hits,
                        // even when neither face contains an opposing vertex.
                        if (p.z >= -1e-6f)
                            return;
                        int i = upperRep[outer[layer]], j = upperRep[outer[layer + 1]], l = upperRep[outer[layer + 2]];
                        var coeff = new Vector3(Vector3.Dot(normal, outwardDirection[i]) * blend.x,
                                                Vector3.Dot(normal, outwardDirection[j]) * blend.y,
                                                Vector3.Dot(normal, outwardDirection[l]) * blend.z);
                        if (Mathf.Min(coeff.x, Mathf.Min(coeff.y, coeff.z)) < -1e-5f)
                            return;
                        crossings.Add(new Crossing
                        {
                            Lower = new ContactPlane(a, b, k, Vector3.Scale(cosines, bary), limit, 0),
                            Upper = new ContactPlane(i, j, l, Vector3.Max(coeff, Vector3.zero), 0, 0)
                        });
                        return;
                    }
                    // A narrow positive gap or a face moving away from the
                    // lining is not a reason to relax the garment fit.
                    if (resolve == 3 && (p.z >= -1e-6f ||
                        Vector3.Dot(normal, delta[a] * bary.x + delta[b] * bary.y + delta[k] * bary.z) <= 1e-6f))
                        return;
                    if (limit < -1e-6f)
                        Append(limit, bary, 0);
                    return;
                }
                float lift = 0;
                // Only the fitted garment can press in. A pinned or taut span must not
                // indent the body at the position it would have reached without tension.
                if (garmentWeight < 1 || (resolve == 0 && limit < 0))
                {
                    var move = delta[outer[layer]] * blend.x + delta[outer[layer + 1]] * blend.y +
                               delta[outer[layer + 2]] * blend.z;
                    float travel = Vector3.Dot(move, normal);
                    // The fitted garment has already moved by its weighted delta.
                    // Fade only the original gap error, never the travel twice.
                    // Leave spare room available to other garments and recovery.
                    if (garmentWeight < 1)
                    {
                        float request = travel + garmentWeight * (limit - travel);
                        if (request < 0 || limit < 0)
                            limit = request;
                    }
                    if (resolve == 0 && limit < 0)
                        limit = Mathf.Max(limit, Mathf.Min(0, travel));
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
                Append(limit, bary, lift);
            }

            private void Append(float limit, Vector3 bary, float lift)
            {
                planes.Add(new ContactPlane(a, b, k, Vector3.Scale(cosines, bary), limit, lift));
                if (counts != null)
                    counts[1 + face / 3]++;
            }
        }
    }
}
