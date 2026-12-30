using Unity.Burst;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Estimate how likely a gap is to close. A close pair of points alone
    // is insufficient: the surfaces must face each other, have a shared
    // anchor, and respond differently to motion around that anchor.
    internal sealed partial class SurfaceNormalField
    {
        internal unsafe float[] SkinClearance(SurfaceGraph g, ContactWeights[] weights,
                                              ContactBranch[] branches, int[] anchors, float radius)
        {
            var risk = new float[g.Count];
            fixed (Node* tree = nodes)
            fixed (Triangle* faces = triangles)
            fixed (Vector3* p = positions, n = normals)
            fixed (int* rep = g.Rep, anchor = anchors)
            fixed (ContactWeights* w = weights)
            fixed (ContactBranch* b = branches)
            fixed (float* result = risk)
            {
                var inputs = new ClearanceInputs
                {
                    Tree = tree, Size = nodeCount, Faces = faces, Points = p, Normals = n,
                    Rep = rep, Weights = w, Branches = b, Radius = radius, Risk = result, Anchor = anchor
                };
                SurfaceWork.For(g.Count, (_, start, end) => MeasureClearance(in inputs, start, end));
            }
            return risk;
        }

        private unsafe struct ClearanceInputs
        {
            internal Node* Tree;
            internal Triangle* Faces;
            internal Vector3* Points, Normals;
            internal int* Rep, Anchor;
            internal ContactWeights* Weights;
            internal ContactBranch* Branches;
            internal float* Risk;
            internal int Size;
            internal float Radius;
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe void MeasureClearance(in ClearanceInputs x, int begin, int end)
        {
            var p = x.Points;
            var n = x.Normals;
            var w = x.Weights;
            float r = x.Radius;
            for (int i = begin; i < end; i++)
            {
                int anchor = x.Anchor[i];
                if (anchor == 0 || i != x.Rep[i] || w[i].Mass < .5f) continue;
                float risk = 0;
                for (int k = 0; k < x.Size;)
                {
                    ref readonly var node = ref x.Tree[k];
                    if (node.Bounds.DistanceSq(p[i]) > r * r) { k = node.End; continue; }
                    k++;
                    for (int j = node.Start; j < node.Start + node.Count; j++)
                    {
                        ref readonly var face = ref x.Faces[j];
                        int a = face.A, b = face.B, c = face.C;
                        if (x.Rep[a] == i || x.Rep[b] == i || x.Rep[c] == i ||
                            face.Bounds.DistanceSq(p[i]) > r * r) continue;
                        if (Vector3.Dot(n[i], n[a]) >= -.05f && Vector3.Dot(n[i], n[b]) >= -.05f &&
                            Vector3.Dot(n[i], n[c]) >= -.05f) continue;
                        var at = ClosestBarycentric(p[i], p[a], p[b], p[c]);
                        var delta = (p[a] - p[i]) * at.x + (p[b] - p[i]) * at.y + (p[c] - p[i]) * at.z;
                        if (delta.sqrMagnitude >= r * r) continue;
                        var other = n[a] * at.x + n[b] * at.y + n[c] * at.z;
                        // Ignore opposite sides of a closed solid, unrelated
                        // branches and the two sides of a rigidly moving fold.
                        float cosine = -Vector3.Dot(n[i], other);
                        float height = Mathf.Min(Vector3.Dot(n[i], delta), -Vector3.Dot(other, delta));
                        if (cosine <= .05f || height <= 0) continue;
                        if (x.Branches != null && x.Branches[i].Conflicts(ContactBranch.Sample(
                                x.Branches[a], x.Branches[b], x.Branches[c], at))) continue;
                        float diff = w[i].Difference(w[a], w[b], w[c], at);
                        float shared = w[a].At(anchor) * at.x + w[b].At(anchor) * at.y + w[c].At(anchor) * at.z;
                        if (diff <= .08f || shared <= 0) continue;
                        float dist = delta.magnitude;
                        float amount = Mathf.SmoothStep(0, 1, (diff - .08f) / .28f) *
                                       Mathf.SmoothStep(0, 1, Mathf.Min(w[i].At(anchor), shared) / .2f) *
                                       Mathf.SmoothStep(0, 1, (cosine - .05f) / .46f) *
                                       Mathf.SmoothStep(0, 1, height / Mathf.Max(.0001f, .25f * dist)) *
                                       Mathf.SmoothStep(1, 0, Mathf.InverseLerp(.5f * r, r, dist));
                        risk = Mathf.Max(risk, amount);
                    }
                }
                x.Risk[i] = Mathf.SmoothStep(0, 1, risk / .7f);
            }
        }
    }
}
