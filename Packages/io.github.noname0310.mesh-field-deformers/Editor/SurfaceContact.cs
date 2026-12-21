using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // For one inner face, each outer face is projected along a common axis.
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
        internal const float MinAlignment = .05f;
        internal const float FoldThreshold = .8f;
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
            var start = (lower.G.Unfitted ?? lower.G).P;
            shell.Field.WithQuery(query => result.Collect(lower, shell, null, false, query, start, gap, reach,
                                                         upperWeld: upper.G.Rep));
            return result.crossings;
        }

        internal static SurfaceContact Find(ContactSurface body, GarmentFit shell, ContactDeformation c, bool refine,
                                            ContactProjection reference = null)
        {
            var result = new SurfaceContact { Profile = c, Body = body };
            if (!body.G.HasSurface || shell.Field == null)
                return result;
            void Project(SurfaceNormalField.Query receiver) =>
                shell.Field.WithQuery(query => result.Collect(body, shell, c, refine, query, body.G.P,
                                                               reference: reference, receiver: receiver));
            if (c != null && c.FilterContactByBoneWeights && body.Branches != null && shell.SharedForks != null)
                body.G.Field.WithQuery(Project);
            else
                Project(default);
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
            internal ContactPlane[] Sample(Vector3[] positions, byte[] coverage = null, bool baseLayer = false)
            {
                var field = projection.Shell.Field;
                if (field == null)
                    return Array.Empty<ContactPlane>();
                if (coverage != null && coverage.Length != projection.Offsets.Length - 1)
                    throw new ArgumentException("Coverage must have one entry per moving triangle.", nameof(coverage));
                var result = new SurfaceContact();
                initial ??= positions;
                field.WithQuery(query => result.Collect(projection.Body, projection.Shell, null, false, query,
                                                       positions, gap, reach, pull, projection, initial: initial,
                                                       coverage: coverage, baseLayer: baseLayer));
                return result.Planes;
            }
        }

        // Pin one validated snapshot for the entire synchronous parallel query.
        // Each range has a private append buffer or disjoint entries in the depth map.
        private unsafe void Collect(ContactSurface body, GarmentFit shell, ContactDeformation c, bool refine,
                                    SurfaceNormalField.Query query, Vector3[] current, float gap = 0, float reach = 0,
                                    Vector3[] pull = null, ContactProjection reference = null, int[] upperWeld = null,
                                    Vector3[] initial = null, byte[] coverage = null, bool baseLayer = false,
                                    SurfaceNormalField.Query receiver = default)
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
                // Layer repairs and pull release measure geometric intersections.
                // Only ordinary projection and its refinement hints use rig evidence.
                fixed (ContactBranch* below = c != null && c.FilterContactByBoneWeights ? body.Branches : null,
                       above = shell.Branches)
                fixed (int* forks = shell.SharedForks)
                fixed (int* otherWeld = upperWeld)
                fixed (byte* dirty = changed)
                fixed (byte* covered = coverage)
                fixed (Vector3* first = initial)
                fixed (Vector3* fitDirection = g.FitDirection)
                fixed (Vector3* lowerFit = upperWeld == null ? null : g.FitDelta)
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
                        ranges[i].innerBranches = below;
                        ranges[i].outerBranches = above;
                        ranges[i].receiver = receiver;
                        ranges[i].sharedForks = forks;
                        ranges[i].forkCount = shell.SharedForks?.Length ?? 0;
                        ranges[i].fitDirection = fitDirection;
                        ranges[i].foldThreshold = body.IsIntermediate ? FoldThreshold : 0;
                        if (record)
                            ranges[i].counts = offsets;
                        if (baseLayer)
                            ranges[i].requireCoverage = covered;
                        else if (record)
                            ranges[i].markCoverage = covered;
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
                            ranges[i].Configure(c, shell.Weight, shell.Layer == 0 ? c.ClearanceMm : shell.LayerGapMm,
                                                shell.Layer == 0 ? c.InnerOffsetMm : shell.InnerTargetMm);
                        if (upperWeld != null)
                        {
                            ranges[i].upperRep = otherWeld;
                            ranges[i].lowerFit = lowerFit;
                            ranges[i].crossings = new UnsafeList<Crossing>(64, Allocator.Persistent);
                        }
                        else if (!refine)
                            ranges[i].planes = new UnsafeList<ContactPlane>(Math.Max(64, size / ranges.Length),
                                                                            Allocator.Persistent);
                    }
                    // Resolve one backend before dispatching ranges. Even with strict math,
                    // managed and Burst rounding can pick different sides of a contact plane.
                    var scan = BurstCompiler.IsEnabled ? ScanEntry.Run : null;
                    SurfaceWork.For(size, (index, start, end) =>
                    {
                        if (scan == null)
                            ranges[index].Scan(start * 3, end * 3);
                        else
                            fixed (ScanRange* range = &ranges[index])
                                scan(range, start * 3, end * 3);
                    });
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

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private unsafe delegate void ScanWorker(ScanRange* range, int start, int end);

        // Direct calls can run managed code during the first editor compilation.
        // Resolve the explicit pointer lazily so unused deformers have no JIT cost.
        // https://docs.unity3d.com/Packages/com.unity.burst@1.8/manual/csharp-function-pointers.html
        private static unsafe class ScanEntry
        {
            internal static readonly ScanWorker Run = BurstCompiler.CompileFunctionPointer<ScanWorker>(Evaluate).Invoke;
        }

        [AOT.MonoPInvokeCallback(typeof(ScanWorker))]
        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true, DisableDirectCall = true)]
        private static unsafe void Evaluate(ScanRange* range, int start, int end) => range->Scan(start, end);

        private unsafe struct ScanRange
        {
            internal SurfaceNormalField.Query query;
            internal UnsafeList<ContactPlane> planes;
            internal UnsafeList<Crossing> crossings;
            internal int* upperRep;
            internal ContactPlane* prior;
            internal float* priorDepth;
            internal int* counts, offsets;
            internal byte* dirty, markCoverage, requireCoverage;
            internal SurfaceNormalField.Box affected;
            internal int reusedFaces, reusedPlanes;
            internal int* faces, rep, outer;
            internal Vector3* positions, normals, direction, fitted, outwardDirection, delta, initial, lowerFit;
            internal float* pressure, softness, innerPressure, pin, depths;
            internal float foldThreshold;
            internal Vector3* fitDirection;
            internal ContactBranch* innerBranches, outerBranches;
            internal SurfaceNormalField.Query receiver;
            internal int* sharedForks;
            internal int forkCount;
            private bool checkBranches;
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

            internal void Configure(ContactDeformation c, float weight, float gapMm, float innerMm)
            {
                garmentWeight = weight;
                clearance = Mathf.Max(0, gapMm) * .001f;
                reach = Mathf.Max(.0001f, c.MaximumIndentMm * .001f);
                recovery = Mathf.Max(.0001f, c.MaximumBulgeMm * .001f);
                if (innerMm > 0)
                {
                    expansion = .001f * innerMm * weight;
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
                // Reuse a single pair of clip buffers per worker. Four half-space
                // cuts need seven convex corners. Even with roundoff the number
                // of endpoints and sign changes is bounded by 3 -> 4 -> 6 -> 9 -> 13.
                Vector3* polygon = stackalloc Vector3[13];
                Vector3* scratch = stackalloc Vector3[9];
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
                    Vector3 p = positions[a], x = positions[b] - p, y = positions[k] - p;
                    var faceBox = new SurfaceNormalField.Box(p, positions[b], positions[k]);
                    if (!faceBox.Intersects(area))
                        continue;
                    var cross = Vector3.Cross(x, y);
                    float size = cross.sqrMagnitude;
                    if (size < 1e-20f)
                        continue;
                    if (resolve == 3)
                    {
                        ScanPull(faceBox, p, positions[b], positions[k], polygon, scratch);
                        continue;
                    }
                    normal = cross / Mathf.Sqrt(size);
                    if (Vector3.Dot(normal, normals[a] + normals[b] + normals[k]) < 0)
                        normal = -normal;
                    cosines = new Vector3(Vector3.Dot(normal, direction[a]), Vector3.Dot(normal, direction[b]),
                                          Vector3.Dot(normal, direction[k]));
                    float alignment = Mathf.Min(cosines.x, Mathf.Min(cosines.y, cosines.z));
                    if (alignment < MinAlignment)
                        continue;
                    // A folded lining can already be steep before settling.
                    // As the triangle turns away from its connected support,
                    // turn the search prism toward the allowed motion. Otherwise
                    // the side of a hem can reach far across the next panel.
                    // Settling always uses the original directions of motion.
                    var heightAxis = normal;
                    var axis = cross;
                    float divisor = size;
                    bool settling = resolve == 2 && upperRep == null;
                    if (settling || alignment < foldThreshold)
                    {
                        var support = (direction[a] + direction[b] + direction[k]).normalized;
                        normal = settling ? support :
                            Vector3.Lerp(normal, support, (foldThreshold - alignment) / .2f).normalized;
                        // Reciprocal basis of (x, y, normal) for oblique rays.
                        axis = normal;
                        divisor = Vector3.Dot(normal, cross);
                        if (Mathf.Abs(divisor) < MinAlignment * Mathf.Sqrt(size))
                            continue;
                        heightAxis = cross / divisor;
                        cosines = new Vector3(Vector3.Dot(normal, direction[a]), Vector3.Dot(normal, direction[b]),
                                              Vector3.Dot(normal, direction[k]));
                        if (Mathf.Min(cosines.x, Mathf.Min(cosines.y, cosines.z)) < MinAlignment)
                            continue;
                    }
                    // A return facing into the underlying support sees cloth
                    // above it as a deep penetration. Require agreement at all
                    // corners. Missing support has a zero direction, so a free
                    // edge or an ambiguous wrap still gets a contact test.
                    if (fitDirection != null && Vector3.Dot(normal, fitDirection[a]) < -.25f &&
                        Vector3.Dot(normal, fitDirection[b]) < -.25f && Vector3.Dot(normal, fitDirection[k]) < -.25f)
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
                    var dx = Vector3.Cross(y, axis) / divisor;
                    var dy = Vector3.Cross(axis, x) / divisor;
                    while (query.Next(bounds, ref node, ref item, ref stop, out int f))
                    {
                        layer = 3 * f;
                        int ia = outer[layer], ib = outer[layer + 1], ic = outer[layer + 2];
                        var outward = outwardDirection[ia] + outwardDirection[ib] + outwardDirection[ic];
                        if (resolve == 2 && Vector3.Dot(normal, outward) < .35f * outward.magnitude)
                            continue;
                        if (outward.sqrMagnitude > 1e-8f && Vector3.Dot(normal, outward) < 0)
                            continue;
                        var u = Project(fitted[ia] - p, dx, dy, heightAxis);
                        var v = Project(fitted[ib] - p, dx, dy, heightAxis);
                        var w = Project(fitted[ic] - p, dx, dy, heightAxis);
                        if (Mathf.Min(u.z, Mathf.Min(v.z, w.z)) > clearance + recovery ||
                            Mathf.Max(u.z, Mathf.Max(v.z, w.z)) < -reach)
                            continue;
                        if (Mathf.Max(u.x, Mathf.Max(v.x, w.x)) < 0 || Mathf.Max(u.y, Mathf.Max(v.y, w.y)) < 0 ||
                            Mathf.Min(u.x + u.y, Mathf.Min(v.x + v.y, w.x + w.y)) > 1)
                            continue;
                        float det = Cross(v - u, w - u);
                        if (Mathf.Abs(det) < 1e-9f)
                            continue;
                        // A triangle wholly behind the receiving plane can be
                        // the far side of a neighbouring limb. Keep every pair
                        // that intersects the plane or lies within the gap.
                        checkBranches = innerBranches != null && outerBranches != null &&
                                        Mathf.Max(u.z, Mathf.Max(v.z, w.z)) < -Mathf.Max(1e-6f, clearance);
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

            // The support defines the outside. A cord's side normal can point
            // into the lining while every point of the cord is still outside.
            // Keep the BVH and replay indexed by moving face, but project the
            // garment into each settled triangle's frame for this query.
            private void ScanPull(SurfaceNormalField.Box faceBox, Vector3 p, Vector3 q, Vector3 r,
                                  Vector3* polygon, Vector3* scratch)
            {
                if (requireCoverage != null && requireCoverage[face / 3] == 0)
                    return;
                var lengths = new Vector3(delta[a].magnitude, delta[b].magnitude, delta[k].magnitude);
                if (lengths.sqrMagnitude < 1e-12f)
                    return;
                var margin = Vector3.one * (reach + .0001f);
                var box = new SurfaceNormalField.Box(faceBox.Min - margin, faceBox.Max + margin);
                int node = 0, item = 0, stop = 0;
                while (query.Next(box, ref node, ref item, ref stop, out int f))
                {
                    int i = outer[3 * f], j = outer[3 * f + 1], l = outer[3 * f + 2];
                    var origin = fitted[i];
                    var x = fitted[j] - origin;
                    var y = fitted[l] - origin;
                    var cross = Vector3.Cross(x, y);
                    float size = cross.sqrMagnitude;
                    if (size < 1e-20f)
                        continue;
                    normal = cross / Mathf.Sqrt(size);
                    if (Vector3.Dot(normal, outwardDirection[i] + outwardDirection[j] + outwardDirection[l]) < 0)
                        normal = -normal;
                    var travel = new Vector3(-Vector3.Dot(normal, delta[a]), -Vector3.Dot(normal, delta[b]),
                                             -Vector3.Dot(normal, delta[k]));
                    if (Mathf.Max(travel.x, Mathf.Max(travel.y, travel.z)) <= 1e-6f)
                        continue;
                    var v0 = p - origin;
                    var v1 = q - origin;
                    var v2 = r - origin;
                    var height = ProjectCorners(v0, v1, v2, normal);
                    bool cover = markCoverage != null && markCoverage[face / 3] == 0;
                    if (Mathf.Min(height.x, Mathf.Min(height.y, height.z)) > (cover ? reach : 0) ||
                        Mathf.Max(height.x, Mathf.Max(height.y, height.z)) < -reach)
                        continue;

                    // Clip the moving triangle in its own barycentric coordinates.
                    // No inverse of the projected garment is needed, even for an
                    // edge-on hem. Cutting at the back of the search prism keeps
                    // crossings whose original corners are all out of range.
                    var u = ProjectCorners(v0, v1, v2, Vector3.Cross(y, cross) / size);
                    var v = ProjectCorners(v0, v1, v2, Vector3.Cross(cross, x) / size);
                    var w = Vector3.one - u - v;
                    if (Outside(u) || Outside(v) || Outside(w))
                        continue;
                    polygon[0] = Vector3.right;
                    polygon[1] = Vector3.up;
                    polygon[2] = Vector3.forward;
                    int count = Clip(polygon, 3, scratch, u);
                    count = Clip(scratch, count, polygon, v);
                    count = Clip(polygon, count, scratch, w);
                    count = Clip(scratch, count, polygon, height + Vector3.one * reach);
                    if (count == 0)
                        continue;

                    // The extrema of an affine height over the overlap occur at
                    // its corners. Accept a real crossing or a face pulled fully
                    // through the support, not an unrelated fold behind it.
                    var authored = initial == null ? height + travel :
                        ProjectCorners(initial[a] - origin, initial[b] - origin, initial[k] - origin, normal) + travel;
                    float low = float.PositiveInfinity, high = float.NegativeInfinity;
                    for (int t = 0; t < count; t++)
                    {
                        float h = Vector3.Dot(height, polygon[t]);
                        low = Mathf.Min(low, h);
                        high = Mathf.Max(high, Mathf.Max(h, Vector3.Dot(authored, polygon[t])));
                    }
                    if (high < -1e-6f || low > reach)
                        continue;
                    if (cover)
                        markCoverage[face / 3] = 1;
                    if (low >= -1e-6f)
                        continue;

                    // A unit of release travels back along the actual fit,
                    // which need not coincide with either mesh's normal.
                    cosines = new Vector3(lengths.x > 0 ? travel.x / lengths.x : 0,
                                          lengths.y > 0 ? travel.y / lengths.y : 0,
                                          lengths.z > 0 ? travel.z / lengths.z : 0);
                    for (int t = 0; t < count; t++)
                    {
                        var bary = polygon[t];
                        float h = Vector3.Dot(height, bary);
                        if (h < -1e-6f && Vector3.Dot(travel, bary) > 1e-6f)
                            Append(h - clearance, bary, 0);
                    }
                }
            }

            private static Vector3 ProjectCorners(Vector3 a, Vector3 b, Vector3 c, Vector3 axis) =>
                new Vector3(Vector3.Dot(a, axis), Vector3.Dot(b, axis), Vector3.Dot(c, axis));

            private static bool Outside(Vector3 distances) =>
                distances.x < 0 && distances.y < 0 && distances.z < 0;

            // Clip to dot(halfSpace, barycentric) >= 0, retaining boundary
            // vertices exactly once. Each cut adds at most one convex corner.
            private static int Clip(Vector3* input, int count, Vector3* output, Vector3 halfSpace)
            {
                if (count == 0)
                    return 0;
                int written = 0;
                var last = input[count - 1];
                float d = Vector3.Dot(halfSpace, last);
                for (int i = 0; i < count; i++)
                {
                    var next = input[i];
                    float e = Vector3.Dot(halfSpace, next);
                    if ((d < 0 && e > 0) || (d > 0 && e < 0))
                        output[written++] = Vector3.LerpUnclamped(last, next, d / (d - e));
                    if (e >= 0)
                        output[written++] = next;
                    last = next;
                    d = e;
                }
                return written;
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

            // A pressure projection runs inward from the receiving skin.
            // If it exits that skin before reaching the garment, it crosses
            // free space between limbs. Test the open segment only, so a
            // garment touching or crossing the receiver keeps its contact.
            private bool ExitsSkin(Vector3 bary, float depth, ContactBranch branch)
            {
                var start = positions[a] * bary.x + positions[b] * bary.y + positions[k] * bary.z;
                var ray = -normal;
                var end = start + ray * depth;
                const float epsilon = 1e-5f;
                var pad = Vector3.one * epsilon;
                var box = new SurfaceNormalField.Box(Vector3.Min(start, end) - pad, Vector3.Max(start, end) + pad);
                int node = 0, item = 0, stop = 0;
                while (receiver.Next(box, ref node, ref item, ref stop, out int f))
                {
                    int i = faces[3 * f], j = faces[3 * f + 1], l = faces[3 * f + 2];
                    var x = positions[j] - positions[i];
                    var y = positions[l] - positions[i];
                    var axis = Vector3.Cross(x, y);
                    if (Vector3.Dot(axis, normals[i] + normals[j] + normals[l]) < 0) axis = -axis;
                    if (Vector3.Dot(axis, ray) <= .01f * axis.magnitude) continue;
                    var h = Vector3.Cross(ray, y);
                    float det = Vector3.Dot(x, h);
                    if (Mathf.Abs(det) < 1e-14f) continue;
                    var offset = start - positions[i];
                    float u = Vector3.Dot(offset, h) / det;
                    if (u < -1e-5f || u > 1.00001f) continue;
                    var t = Vector3.Cross(offset, x);
                    float v = Vector3.Dot(ray, t) / det;
                    if (v < -1e-5f || u + v > 1.00001f) continue;
                    float distance = Vector3.Dot(y, t) / det;
                    if (distance > epsilon && distance < depth - epsilon)
                        return HasNearbyAlternative(end, branch);
                }
                return false;
            }

            // Paired sleeves or socks can share one renderer even when the
            // two arms of a fork are far apart. Require a locally competing
            // garment support within this projection's physical search range.
            private bool HasNearbyAlternative(Vector3 point, ContactBranch branch)
            {
                var margin = Vector3.one * reach;
                var box = new SurfaceNormalField.Box(point - margin, point + margin);
                int node = 0, item = 0, stop = 0;
                while (query.Next(box, ref node, ref item, ref stop, out int f))
                    for (int v = 3 * f; v < 3 * f + 3; v++)
                    {
                        int index = outer[v];
                        var other = outerBranches[index];
                        if (other.Fork == branch.Fork && other.Arm != branch.Arm &&
                            other.Weight >= ContactBranch.Strong &&
                            (fitted[index] - point).sqrMagnitude <= reach * reach)
                            return true;
                    }
                return false;
            }

            private void Add(Vector3 p, Vector3 blend)
            {
                if (p.z < -reach || p.z > clearance + recovery)
                    return;
                var bary = new Vector3(Mathf.Max(0, 1 - p.x - p.y), Mathf.Max(0, p.x), Mathf.Max(0, p.y));
                if (checkBranches)
                {
                    var lower = ContactBranch.Sample(innerBranches[a], innerBranches[b], innerBranches[k], bary);
                    if (lower.Weight >= ContactBranch.Strong && lower.Conflicts(ContactBranch.Sample(
                            outerBranches[outer[layer]], outerBranches[outer[layer + 1]],
                            outerBranches[outer[layer + 2]], blend)))
                        return;
                    if (lower.Weight > .5f && lower.Fork < forkCount && sharedForks[lower.Fork] < 0 &&
                        (outerBranches[outer[layer]].Fork == lower.Fork ||
                         outerBranches[outer[layer + 1]].Fork == lower.Fork ||
                         outerBranches[outer[layer + 2]].Fork == lower.Fork) && ExitsSkin(bary, -p.z, lower))
                        return;
                }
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
                        // The coupling variables measure motion relative to
                        // the fitted pose. Account for both prior offsets once.
                        if (lowerFit != null)
                            limit -= Vector3.Dot(normal, lowerFit[a] * bary.x + lowerFit[b] * bary.y + lowerFit[k] * bary.z);
                        if (delta != null)
                            limit += Vector3.Dot(normal, delta[i] * blend.x + delta[j] * blend.y + delta[l] * blend.z);
                        crossings.Add(new Crossing
                        {
                            Lower = new ContactPlane(a, b, k, Vector3.Scale(cosines, bary), limit, 0),
                            Upper = new ContactPlane(i, j, l, Vector3.Max(coeff, Vector3.zero), 0, 0)
                        });
                        return;
                    }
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
