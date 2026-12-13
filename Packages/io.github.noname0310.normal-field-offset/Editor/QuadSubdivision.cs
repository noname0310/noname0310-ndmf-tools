using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // A cut is identified by its original edge even when the diagonal is
    // replaced by a four-corner sample. Removal checks can then veto that cut.
    internal readonly struct SubdivisionVertex
    {
        internal readonly int A, B, C, D;
        internal SubdivisionVertex(int a, int b, int c = -1, int d = -1)
        {
            A = a;
            B = b;
            C = c;
            D = d;
        }

        internal T Sample<T>(T[] values, Func<T, T, T> average)
        {
            var first = average(values[A], values[B]);
            return C < 0 ? first : average(first, average(values[C], values[D]));
        }
    }

    // Recover mutually preferred triangle pairs in a submesh. Shared positions
    // alone are insufficient: the diagonal must have the same two vertex IDs.
    internal sealed class QuadSubdivision
    {
        internal readonly struct Patch
        {
            internal readonly int A, B, C, D, First, Second;
            internal readonly long AC, AB, BC, CD, DA;

            internal Patch(SurfaceGraph g, int a, int b, int c, int d, int first, int second)
            {
                A = a;
                B = b;
                C = c;
                D = d;
                First = first;
                Second = second;
                long Key(int u, int v) => SurfaceGraph.Key(g.Rep[u], g.Rep[v]);
                AC = Key(a, c);
                AB = Key(a, b);
                BC = Key(b, c);
                CD = Key(c, d);
                DA = Key(d, a);
            }
        }

        private struct Match
        {
            internal int Other;
            internal float Score, RunnerUp;
            internal void Consider(int other, float score)
            {
                if (score > Score)
                {
                    RunnerUp = Score;
                    Score = score;
                    Other = other;
                }
                else
                    RunnerUp = Mathf.Max(RunnerUp, score);
            }
            internal bool Clear => Score > .1f && Score - RunnerUp > .04f;
        }

        internal readonly Dictionary<int, Patch> ByFace = new Dictionary<int, Patch>();
        internal readonly HashSet<long> Diagonals = new HashSet<long>(SurfaceGraph.EdgeHash.Instance);

        internal QuadSubdivision(SurfaceGraph g, Dictionary<long, float> scores, HashSet<long> known = null)
        {
            // A target length selects cuts, not diagonals. Compare every possible
            // pairing in the incident faces, even if only one side needs a split.
            var nearby = new bool[g.Count];
            foreach (long edge in scores.Keys)
                nearby[SurfaceGraph.A(edge)] = nearby[SurfaceGraph.B(edge)] = true;
            var triangles = g.Faces;
            var matches = new Match[triangles.Length / 3];
            var previous = new Dictionary<long, int>(SurfaceGraph.EdgeHash.Instance);
            var candidates = new List<Patch>();
            int begin = 0;
            for (int s = 0; s < g.Mesh.subMeshCount; s++)
            {
                previous.Clear();
                int end = begin + (int)g.Mesh.GetIndexCount(s);
                for (int f = begin; f < end; f += 3)
                {
                    for (int k = 0; k < 3; k++)
                    {
                        int a = triangles[f + k], c = triangles[f + (k + 1) % 3], d = triangles[f + (k + 2) % 3];
                        long diagonal = SurfaceGraph.Key(g.Rep[a], g.Rep[c]);
                        if ((!nearby[g.Rep[a]] && !nearby[g.Rep[c]]) ||
                            !g.Edges.TryGetValue(diagonal, out int incidents) ||
                            incidents != 2)
                            continue;
                        long key = SurfaceGraph.Key(a, c);
                        if (!previous.TryGetValue(key, out int edge))
                        {
                            previous.Add(key, f + k);
                            continue;
                        }
                        int first = edge - edge % 3;
                        if (first == f || triangles[edge] != c || triangles[first + (edge + 1) % 3] != a)
                            continue;
                        int b = triangles[first + (edge + 2) % 3];
                        if (g.Rep[b] == g.Rep[d])
                            continue;
                        float quality = Quality(g.P[a], g.P[b], g.P[c], g.P[d]);
                        // Child patches came from a verified four-corner split. Keep
                        // their provenance instead of guessing a new diagonal per level.
                        if (quality > 0 && known != null && known.Contains(key))
                            quality += 2;
                        if (quality <= 0)
                            continue;
                        int p = first / 3, q = f / 3;
                        matches[p].Consider(q, quality);
                        matches[q].Consider(p, quality);
                        candidates.Add(new Patch(g, a, b, c, d, p, q));
                    }
                }
                begin = end;
            }
            if (candidates.Count == 0)
                return;

            var counts = g.Mesh.GetBonesPerVertex();
            var weights = g.Mesh.GetAllBoneWeights();
            var starts = new int[counts.Length + 1];
            for (int i = 0; i < counts.Length; i++)
                starts[i + 1] = starts[i] + counts[i];
            int limit = SkinnedSurface.InfluenceLimit(g.Renderer);
            var bones = new HashSet<int>();
            void Collect(int v)
            {
                for (int i = starts[v]; i < starts[v + 1]; i++)
                    bones.Add(weights[i].boneIndex);
            }
            foreach (var patch in candidates)
            {
                var first = matches[patch.First];
                var second = matches[patch.Second];
                if (!first.Clear || !second.Clear || first.Other != patch.Second || second.Other != patch.First)
                    continue;
                if (weights.Length != 0)
                {
                    bones.Clear();
                    Collect(patch.A);
                    Collect(patch.B);
                    Collect(patch.C);
                    Collect(patch.D);
                    if (bones.Count > limit)
                        continue;
                }
                ByFace.Add(patch.First, patch);
                ByFace.Add(patch.Second, patch);
                Diagonals.Add(patch.AC);
            }
        }

        // Favor rectangular, nearly planar, convex patches. Use dimensionless
        // measures so long narrow quads can be split in just their long direction.
        private static float Quality(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            var u = b - a;
            var v = c - b;
            var w = d - c;
            var x = a - d;
            var n0 = Vector3.Cross(u, v);
            var n1 = Vector3.Cross(w, x);
            float den = Mathf.Sqrt(n0.sqrMagnitude * n1.sqrMagnitude);
            if (den < 1e-20f)
                return 0;
            float flat = Vector3.Dot(n0, n1) / den;
            if (flat < .82f)
                return 0;
            var axis = n0 + n1;
            if (Vector3.Dot(axis, Vector3.Cross(v, w)) <= 0 || Vector3.Dot(axis, Vector3.Cross(x, u)) <= 0)
                return 0;
            float lu = u.sqrMagnitude, lv = v.sqrMagnitude, lw = w.sqrMagnitude, lx = x.sqrMagnitude;
            float min = Mathf.Min(Mathf.Min(lu, lv), Mathf.Min(lw, lx));
            if (min < 1e-14f)
                return 0;
            float skew = (u + w).sqrMagnitude / min;
            if (skew > .64f)
                return 0;
            u /= Mathf.Sqrt(lu);
            v /= Mathf.Sqrt(lv);
            w /= Mathf.Sqrt(lw);
            x /= Mathf.Sqrt(lx);
            float angle = Mathf.Max(Mathf.Max(Mathf.Abs(Vector3.Dot(u, v)), Mathf.Abs(Vector3.Dot(v, w))),
                                    Mathf.Max(Mathf.Abs(Vector3.Dot(w, x)), Mathf.Abs(Vector3.Dot(x, u))));
            if (angle > .84f)
                return 0;
            return 1 - .72f * angle - .35f * skew - (1 - flat);
        }
    }
}
