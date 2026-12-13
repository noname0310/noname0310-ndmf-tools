using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Editor
{
    // The cut set is shared by all evaluated poses. Each side of a UV seam gets its
    // own midpoint. Each incident triangle consumes one unit of the triangle budget.
    internal sealed class AdaptiveSubdivision
    {
        private readonly SurfaceGraph graph;
        internal SurfaceGraph Source => graph;
        private readonly Dictionary<long, float> scores = new Dictionary<long, float>(SurfaceGraph.EdgeHash.Instance);
        private readonly List<SubdivisionVertex> midpoints = new List<SubdivisionVertex>();
        private QuadSubdivision quads;
        internal HashSet<long> PreviousQuads;
        internal readonly HashSet<long> ChildQuads = new HashSet<long>(SurfaceGraph.EdgeHash.Instance);
        private readonly Dictionary<long, int> generated = new Dictionary<long, int>(SurfaceGraph.EdgeHash.Instance);

        internal AdaptiveSubdivision(SurfaceGraph g)
        {
            graph = g;
        }

        // Complete a strip across a single transition patch. Do not cascade into
        // untouched patches. Every extra edge must still pass the ordinary removal,
        // influence, level and budget checks. A short diagonal is never required
        // for detecting a pair, but is needed as a center for a four-way cut.
        private void PlanPatches()
        {
            if (quads != null || scores.Count == 0)
                return;
            quads = new QuadSubdivision(graph, scores, PreviousQuads);
            var requests = new Dictionary<long, float>(SurfaceGraph.EdgeHash.Instance);
            float Length(long e) => (graph.P[SurfaceGraph.A(e)] - graph.P[SurfaceGraph.B(e)]).sqrMagnitude;
            bool Pair(long u, long v)
            {
                if (!scores.TryGetValue(u, out float su))
                {
                    if (!scores.TryGetValue(v, out su))
                        return false;
                    (u, v) = (v, u);
                }
                else if (scores.ContainsKey(v))
                    return true;
                if (Length(v) < .49f * Length(u))
                    return false;
                requests[v] = requests.TryGetValue(v, out float prior) ? Mathf.Max(prior, .55f * su) : .55f * su;
                return true;
            }
            foreach (var entry in quads.ByFace)
            {
                var p = entry.Value;
                if (entry.Key != p.First)
                    continue;
                bool x = Pair(p.AB, p.CD);
                bool y = Pair(p.BC, p.DA);
                if (x && y && !scores.ContainsKey(p.AC))
                    requests[p.AC] = .5f * (Score(p.AB, p.CD) + Score(p.BC, p.DA));
            }
            float Score(long u, long v) => scores.TryGetValue(u, out float w) ? w : scores[v];
            foreach (var pair in requests)
                scores[pair.Key] = pair.Value;
        }

        internal void Defer(bool[] mask)
        {
            if (mask == null || scores.Count == 0)
                return;
            PlanPatches();
            if (mask.Length != graph.Count)
            {
                scores.Clear();
                return;
            }
            for (int f = 0; f < graph.Faces.Length; f += 3)
            {
                int a = graph.Faces[f], b = graph.Faces[f + 1], c = graph.Faces[f + 2];
                if (!mask[a] && !mask[b] && !mask[c])
                    continue;
                scores.Remove(SurfaceGraph.Key(graph.Rep[a], graph.Rep[b]));
                scores.Remove(SurfaceGraph.Key(graph.Rep[b], graph.Rep[c]));
                scores.Remove(SurfaceGraph.Key(graph.Rep[c], graph.Rep[a]));
            }
        }

        internal void SelectContact(ContactSurface surface, SurfaceContact[] contacts, ContactDeformation c,
                                    int level)
        {
            ContactRefinement.Select(this, surface, contacts, c, level);
        }

        internal void Select(SurfaceGraph pose, IEnumerable<int> faces, float length)
        {
            foreach (int f in faces)
                for (int j = 0; j < 3; j++)
                    SelectEdge(pose, pose.Faces[3 * f + j], pose.Faces[3 * f + (j + 1) % 3], length, 1);
        }

        private readonly HashSet<long> further = new HashSet<long>(SurfaceGraph.EdgeHash.Instance);

        internal void SelectEdge(SurfaceGraph pose, int u, int v, float length, float priority)
        {
            float d = (pose.P[u] - pose.P[v]).sqrMagnitude;
            if (d <= length * length)
                return;
            long key = SurfaceGraph.Key(graph.Rep[u], graph.Rep[v]);
            float score = d * priority * priority;
            if (!scores.TryGetValue(key, out float old) || score > old)
                scores[key] = score;
            if (d > 4 * length * length)
                further.Add(key);
        }

        private readonly struct Option
        {
            internal readonly int Owner, Cost;
            internal readonly long Edge;
            internal readonly float Benefit;
            internal readonly bool Future;
            internal readonly long[] Group;
            internal Option(int owner, long edge, int cost, float benefit, bool future, long[] group = null)
            {
                Owner = owner;
                Edge = edge;
                Cost = cost;
                Benefit = benefit;
                Future = future;
                Group = group;
            }
        }

        internal Mesh Build(ref int remaining, SkinnedMeshRenderer original = null,
                            HashSet<Vector3> firstLevel = null, nadena.dev.ndmf.preview.ComputeContext preview = null)
        {
            return BuildAll(new[] { this }, new[] { original ?? graph.Renderer }, new[] { firstLevel }, preview,
                            false, ref remaining)[0];
        }

        // Rank edges across all renderers. Reserve capacity for two half-length
        // children when their estimated error still exceeds other current candidates.
        // Reservations only affect scheduling. Charge the budget for accepted cuts.
        internal static Mesh[] BuildAll(AdaptiveSubdivision[] split, SkinnedMeshRenderer[] sources,
                                        HashSet<Vector3>[] previous, nadena.dev.ndmf.preview.ComputeContext preview,
                                        bool anotherLevel, ref int remaining)
        {
            int count = split.Length;
            var output = new Mesh[count];
            var choices = new List<Option>();
            var chosen = new HashSet<long>[count];
            var check = new bool[count];
            for (int i = 0; i < count; i++)
            {
                var a = split[i];
                chosen[i] = new HashSet<long>(SurfaceGraph.EdgeHash.Instance);
                if (a.scores.Count == 0)
                    continue;
                a.PlanPatches();
                if (anotherLevel && previous[i] != null)
                {
                    var positions = a.graph.Mesh.vertices;
                    foreach (var pair in a.scores)
                    {
                        long edge = pair.Key;
                        if ((previous[i].Contains(positions[SurfaceGraph.A(edge)]) ||
                             previous[i].Contains(positions[SurfaceGraph.B(edge)])) &&
                            a.graph.Edges.TryGetValue(edge, out int cost))
                            choices.Add(new Option(-1, edge, cost, pair.Value / cost, true));
                    }
                }
                check[i] = SubdivisionConstraints.Filter(a.graph, sources[i], a.scores, previous[i], preview);
                if (a.scores.Count == 0)
                    continue;
                foreach (var entry in a.quads.ByFace)
                {
                    var p = entry.Value;
                    if (entry.Key != p.First)
                        continue;
                    bool x = a.scores.ContainsKey(p.AB) && a.scores.ContainsKey(p.CD);
                    bool y = a.scores.ContainsKey(p.BC) && a.scores.ContainsKey(p.DA);
                    // The center takes the place of the old diagonal cut. A strip
                    // with short sides only needs the opposite pair along its length.
                    if (x && y && a.scores.ContainsKey(p.AC))
                        Bundle(1.12f, p.AC, p.AB, p.BC, p.CD, p.DA);
                    if (x)
                        Bundle(1.04f, p.AB, p.CD);
                    if (y)
                        Bundle(1.04f, p.BC, p.DA);
                }
                void Bundle(float bias, params long[] keys)
                {
                    float sum = 0;
                    int cost = 0;
                    foreach (long key in keys)
                    {
                        sum += a.scores[key];
                        cost += a.graph.Edges[key];
                    }
                    choices.Add(new Option(i, keys[0], cost, sum * bias / cost, false, keys));
                }
                foreach (var pair in a.scores)
                {
                    if (!a.graph.Edges.TryGetValue(pair.Key, out int cost))
                        continue;
                    float benefit = pair.Value / cost;
                    if (!a.quads.Diagonals.Contains(pair.Key))
                        choices.Add(new Option(i, pair.Key, cost, benefit, false));
                    if (anotherLevel && a.further.Contains(pair.Key))
                        choices.Add(new Option(i, pair.Key, 2 * cost, benefit * .25f, true));
                }
            }
            choices.Sort((x, y) =>
                         {
                             int cmp = y.Benefit.CompareTo(x.Benefit);
                             if (cmp == 0)
                                 cmp = x.Future.CompareTo(y.Future);
                             if (cmp == 0)
                                 cmp = x.Edge.CompareTo(y.Edge);
                             if (cmp == 0)
                                 cmp = x.Owner.CompareTo(y.Owner);
                             return cmp;
                         });
            while (true)
            {
                int available = remaining, spent = 0;
                foreach (var set in chosen)
                    set.Clear();
                foreach (var item in choices)
                {
                    if (item.Group != null)
                    {
                        var owner = split[item.Owner];
                        var cuts = chosen[item.Owner];
                        int cost = 0;
                        foreach (long key in item.Group)
                        {
                            if (!owner.scores.ContainsKey(key))
                            {
                                cost = -1;
                                break;
                            }
                            if (!cuts.Contains(key))
                                cost += owner.graph.Edges[key];
                        }
                        if (cost <= 0 || cost > available)
                            continue;
                        foreach (long key in item.Group)
                            cuts.Add(key);
                        available -= cost;
                        spent += cost;
                        continue;
                    }
                    if (item.Cost > available)
                        continue;
                    if (item.Future)
                    {
                        if (item.Owner < 0 || chosen[item.Owner].Contains(item.Edge))
                            available -= item.Cost;
                        continue;
                    }
                    if (!split[item.Owner].scores.ContainsKey(item.Edge))
                        continue;
                    if (!chosen[item.Owner].Add(item.Edge))
                        continue;
                    available -= item.Cost;
                    spent += item.Cost;
                }
                bool accepted = false;
                try
                {
                    bool retry = false;
                    for (int i = 0; i < count; i++)
                    {
                        if (chosen[i].Count == 0)
                            continue;
                        var a = split[i];
                        a.midpoints.Clear();
                        a.generated.Clear();
                        a.ChildQuads.Clear();
                        output[i] = a.CreateMesh(chosen[i]);
                        // Opposing endpoint deltas can cancel at a new midpoint.
                        // Return rejected cuts to the common pool and redistribute.
                        if (check[i] && SubdivisionConstraints.RejectNewCuts(a.graph, sources[i], output[i],
                                                                             a.midpoints, a.scores))
                            retry = true;
                    }
                    if (retry)
                        continue;
                    remaining -= spent;
                    accepted = true;
                    return output;
                }
                finally
                {
                    if (!accepted)
                        for (int i = 0; i < count; i++)
                        {
                            if (output[i] != null)
                                UnityEngine.Object.DestroyImmediate(output[i]);
                            output[i] = null;
                        }
                }
            }
        }

        private Mesh CreateMesh(HashSet<long> chosen)
        {
            var src = graph.Mesh;
            int Mid(int a, int b, int c = -1, int d = -1)
            {
                if (!chosen.Contains(SurfaceGraph.Key(graph.Rep[a], graph.Rep[b])))
                    return -1;
                long key = SurfaceGraph.Key(a, b);
                if (generated.TryGetValue(key, out int index))
                    return index;
                index = graph.Count + midpoints.Count;
                generated.Add(key, index);
                midpoints.Add(new SubdivisionVertex(a, b, c, d));
                return index;
            }
            var triangles = new List<int>[src.subMeshCount];
            int faceStart = 0;
            for (int s = 0; s < src.subMeshCount; s++)
            {
                var t = src.GetTriangles(s);
                var output = triangles[s] = new List<int>(t.Length);
                void Face(int a, int b, int c)
                {
                    output.Add(a);
                    output.Add(b);
                    output.Add(c);
                }
                void Two(int a, int b, int c, int ab, int bc)
                {
                    Face(ab, b, bc);
                    if ((graph.P[a] - (graph.P[b] + graph.P[c]) * .5f).sqrMagnitude <
                        (graph.P[c] - (graph.P[a] + graph.P[b]) * .5f).sqrMagnitude)
                    {
                        Face(a, ab, bc);
                        Face(a, bc, c);
                    }
                    else
                    {
                        Face(a, ab, c);
                        Face(ab, bc, c);
                    }
                }
                void Quad(int a, int b, int c, int d)
                {
                    ChildQuads.Add(SurfaceGraph.Key(a, c));
                    Face(a, b, c);
                    Face(a, c, d);
                }
                bool Patch(QuadSubdivision.Patch p, int face)
                {
                    bool full = chosen.Contains(p.AC);
                    bool x = chosen.Contains(p.AB), y = chosen.Contains(p.BC);
                    if (!full && (x == y || x != chosen.Contains(p.CD) || y != chosen.Contains(p.DA)))
                        return false;
                    if (face == p.Second)
                        return true;
                    int a = p.A, b = p.B, c = p.C, d = p.D;
                    int ab = Mid(a, b), bc = Mid(b, c), cd = Mid(c, d), da = Mid(d, a);
                    if (full)
                    {
                        int center = Mid(a, c, b, d);
                        Quad(a, ab, center, da);
                        Quad(ab, b, bc, center);
                        Quad(center, bc, c, cd);
                        Quad(da, center, cd, d);
                    }
                    else if (x)
                    {
                        Quad(a, ab, cd, d);
                        Quad(ab, b, c, cd);
                    }
                    else
                    {
                        Quad(a, b, bc, da);
                        Quad(da, bc, c, d);
                    }
                    return true;
                }
                for (int i = 0; i < t.Length; i += 3)
                {
                    int face = faceStart + i / 3;
                    if (quads.ByFace.TryGetValue(face, out var patch) && Patch(patch, face))
                        continue;
                    int a = t[i], b = t[i + 1], c = t[i + 2];
                    if (graph.Rep[a] == graph.Rep[b] || graph.Rep[b] == graph.Rep[c] || graph.Rep[c] == graph.Rep[a])
                    {
                        Face(a, b, c);
                        continue;
                    }
                    int x = Mid(a, b), y = Mid(b, c), z = Mid(c, a);
                    if (x >= 0 && y >= 0 && z >= 0)
                    {
                        Face(a, x, z);
                        Face(x, b, y);
                        Face(z, y, c);
                        Face(x, y, z);
                    }
                    else if (x >= 0 && y >= 0)
                        Two(a, b, c, x, y);
                    else if (y >= 0 && z >= 0)
                        Two(b, c, a, y, z);
                    else if (z >= 0 && x >= 0)
                        Two(c, a, b, z, x);
                    else if (x >= 0)
                    {
                        Face(a, x, c);
                        Face(x, b, c);
                    }
                    else if (y >= 0)
                    {
                        Face(b, y, a);
                        Face(y, c, a);
                    }
                    else if (z >= 0)
                    {
                        Face(c, z, b);
                        Face(z, a, b);
                    }
                    else
                        Face(a, b, c);
                }
                faceStart += t.Length / 3;
            }
            var m = new Mesh { name = src.name + " (Contact subdivision)",
                               indexFormat =
                                   graph.Count + midpoints.Count > 65535 ? IndexFormat.UInt32 : src.indexFormat };
            try
            {
                m.vertices = Extend(src.vertices, (a, b) => (a + b) * .5f);
                CopyShading(src, m);
                if (src.HasVertexAttribute(VertexAttribute.Color))
                {
                    if (src.GetVertexAttributeFormat(VertexAttribute.Color) == VertexAttributeFormat.UNorm8)
                    {
                        var colors = src.colors32;
                        int cursor = colors.Length;
                        Array.Resize(ref colors, cursor + midpoints.Count);
                        foreach (var v in midpoints)
                        {
                            Color sum = (Color)colors[v.A] + (Color)colors[v.B];
                            colors[cursor++] =
                                v.C < 0 ? sum * .5f : (sum + (Color)colors[v.C] + (Color)colors[v.D]) * .25f;
                        }
                        m.colors32 = colors;
                    }
                    else
                        m.colors = Extend(src.colors, (a, b) => (a + b) * .5f);
                }
                for (int i = 0; i < 8; i++)
                {
                    var attr = VertexAttribute.TexCoord0 + i;
                    if (!src.HasVertexAttribute(attr))
                        continue;
                    var data = new List<Vector4>();
                    src.GetUVs(i, data);
                    foreach (var v in midpoints)
                    {
                        var mid = (data[v.A] + data[v.B]) * .5f;
                        data.Add(v.C < 0 ? mid : mid * .5f + (data[v.C] + data[v.D]) * .25f);
                    }
                    switch (src.GetVertexAttributeDimension(attr))
                    {
                    case 2:
                        m.SetUVs(i, data.ConvertAll(v => (Vector2)v));
                        break;
                    case 3:
                        m.SetUVs(i, data.ConvertAll(v => (Vector3)v));
                        break;
                    case 4:
                        m.SetUVs(i, data);
                        break;
                    default:
                        throw new InvalidOperationException("Unsupported UV dimension for contact subdivision.");
                    }
                }
                m.bindposes = src.bindposes;
                CopyWeights(src, m);
                m.subMeshCount = src.subMeshCount;
                for (int s = 0; s < src.subMeshCount; s++)
                    m.SetTriangles(triangles[s], s, false);
                var dv = new Vector3[src.vertexCount];
                var dn = new Vector3[dv.Length];
                var dt = new Vector3[dv.Length];
                // Unity copies a frame on insertion. Reuse its expanded arrays
                // across frames instead of reallocating three per BlendShape.
                int capacity = src.blendShapeCount > 0 ? m.vertexCount : 0;
                var positions = new Vector3[capacity];
                var normals = new Vector3[capacity];
                var tangents = new Vector3[capacity];
                Vector3[] Frame(Vector3[] input, Vector3[] output)
                {
                    Array.Copy(input, output, input.Length);
                    int cursor = input.Length;
                    foreach (var v in midpoints)
                    {
                        var sum = (input[v.A] + input[v.B]) * .5f;
                        output[cursor++] = v.C < 0 ? sum : (sum + (input[v.C] + input[v.D]) * .5f) * .5f;
                    }
                    return output;
                }
                for (int s = 0; s < src.blendShapeCount; s++)
                    for (int f = 0; f < src.GetBlendShapeFrameCount(s); f++)
                    {
                        src.GetBlendShapeFrameVertices(s, f, dv, dn, dt);
                        m.AddBlendShapeFrame(src.GetBlendShapeName(s), src.GetBlendShapeFrameWeight(s, f),
                                             Frame(dv, positions), Frame(dn, normals), Frame(dt, tangents));
                    }
                m.bounds = src.bounds;
                return m;
            }
            catch
            {
                UnityEngine.Object.DestroyImmediate(m);
                throw;
            }
        }

        private void CopyShading(Mesh src, Mesh dst)
        {
            var normals = src.normals;
            var tangents = src.tangents;
            bool hasN = normals.Length > 0, hasT = tangents.Length > 0;
            if (!hasN && !hasT)
                return;
            int cursor = src.vertexCount;
            if (hasN)
                Array.Resize(ref normals, cursor + midpoints.Count);
            if (hasT)
                Array.Resize(ref tangents, cursor + midpoints.Count);
            // Average all four corners before normalizing a quad center. Keep the
            // original frame untouched and orthogonalize only new tangents.
            foreach (var v in midpoints)
            {
                Vector3 n = Vector3.zero;
                if (hasN)
                {
                    n = normals[v.A] + normals[v.B];
                    if (v.C >= 0)
                        n += normals[v.C] + normals[v.D];
                    n = n.sqrMagnitude > 1e-12f ? n.normalized : normals[v.A].normalized;
                    normals[cursor] = n;
                }
                if (hasT)
                {
                    var sum = tangents[v.A] + tangents[v.B];
                    if (v.C >= 0)
                        sum += tangents[v.C] + tangents[v.D];
                    var t = (Vector3)sum;
                    t -= n * Vector3.Dot(n, t);
                    if (t.sqrMagnitude < 1e-10f)
                    {
                        t = tangents[v.A];
                        t -= n * Vector3.Dot(n, t);
                        if (t.sqrMagnitude < 1e-10f)
                            t = Vector3.Cross(n, Mathf.Abs(n.x) > .9f ? Vector3.up : Vector3.right);
                    }
                    t.Normalize();
                    float sign = sum.w == 0 ? tangents[v.A].w : sum.w;
                    tangents[cursor] = new Vector4(t.x, t.y, t.z, sign < 0 ? -1 : 1);
                }
                cursor++;
            }
            if (hasN)
                dst.normals = normals;
            if (hasT)
                dst.tangents = tangents;
        }

        private T[] Extend<T>(T[] data, Func<T, T, T> interpolate)
        {
            int cursor = data.Length;
            Array.Resize(ref data, cursor + midpoints.Count);
            foreach (var v in midpoints)
                data[cursor++] = v.Sample(data, interpolate);
            return data;
        }

        private void CopyWeights(Mesh src, Mesh dst)
        {
            var counts = src.GetBonesPerVertex();
            var weights = src.GetAllBoneWeights();
            if (weights.Length == 0)
                return;
            var start = new int[counts.Length + 1];
            using var countStorage = new NativeArray<byte>(dst.vertexCount, Allocator.Temp);
            var newCounts = countStorage;
            for (int i = 0; i < counts.Length; i++)
            {
                newCounts[i] = counts[i];
                start[i + 1] = start[i] + counts[i];
            }
            var data = new List<BoneWeight1>(weights.ToArray());
            var sum = new Dictionary<int, float>();
            var merged = new List<BoneWeight1>();
            void Add(int i, float factor)
            {
                for (int k = start[i]; k < start[i + 1]; k++)
                {
                    var w = weights[k];
                    sum.TryGetValue(w.boneIndex, out float old);
                    sum[w.boneIndex] = old + factor * w.weight;
                }
            }
            int next = counts.Length;
            foreach (var v in midpoints)
            {
                sum.Clear();
                merged.Clear();
                float factor = v.C < 0 ? .5f : .25f;
                Add(v.A, factor);
                Add(v.B, factor);
                if (v.C >= 0)
                {
                    Add(v.C, factor);
                    Add(v.D, factor);
                }
                foreach (var kv in sum)
                    merged.Add(new BoneWeight1 { boneIndex = kv.Key, weight = kv.Value });
                merged.Sort((u, v) => u.weight == v.weight ? u.boneIndex.CompareTo(v.boneIndex)
                                                           : v.weight.CompareTo(u.weight));
                if (merged.Count > 255)
                    throw new InvalidOperationException(
                        "A subdivided vertex exceeds Unity's 255 bone influence limit.");
                newCounts[next++] = (byte)merged.Count;
                data.AddRange(merged);
            }
            using var newWeights = new NativeArray<BoneWeight1>(data.ToArray(), Allocator.Temp);
            dst.SetBoneWeights(newCounts, newWeights);
        }
    }
}
