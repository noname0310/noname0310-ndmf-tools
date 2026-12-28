using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    internal enum SupportUse { Fit, Layer, Transfer, Skin }

    // A sampled lower surface. All skin labels are in the *querying* profile's
    // namespace. The structure contains no calls into Unity on worker threads.
    internal readonly struct ContactSupport
    {
        internal readonly SurfaceNormalField Field;
        internal readonly Vector3[] Points;
        internal readonly int[] Faces;
        internal readonly ContactBranch[] Branches;
        internal readonly ContactWeights[] Weights;

        internal ContactSupport(ContactSurface s) :
            this(s.G.Field, s.G.P, s.G.ContactTriangles, s.Branches, s.Weights) { }

        internal ContactSupport(SurfaceNormalField field, Vector3[] points, int[] faces,
                                ContactBranch[] branches, ContactWeights[] weights)
        {
            Field = field;
            Points = points;
            Faces = faces;
            Branches = branches;
            Weights = weights;
        }

        internal bool Find(Vector3 p, float radius, in SupportRequest request, out SupportPoint hit)
        {
            hit = default;
            if (Field == null || !(radius > 0) ||
                !Field.Closest(p, radius, out int face, out var bary, out var normal, out float distance))
                return false;
            int j = face * 3;
            var first = new SupportPoint(face, bary, normal, distance,
                Vector3.Dot(normal, p - (Points[Faces[j]] * bary.x + Points[Faces[j+1]] * bary.y + Points[Faces[j+2]] * bary.z)));
            float score = Score(request, first, out bool conflict);
            bool folded = request.CheckFolds && Field.NearFold(face);
            bool buried = folded && Buried(first);
            // A different rig can intentionally cover a joint. Only change that
            // correspondence when another geometrically plausible sheet exists.
            if (conflict && request.Use == SupportUse.Fit && !buried && first.Admissible(request))
                score = distance + .001f;
            if (buried) score = float.PositiveInfinity;
            hit = first;
            if (score <= distance) return true;
            if (!folded && !conflict && (!float.IsFinite(score) || Weights == null))
                return false;
            // Keep a local search local. A better matching finger on the far
            // side of a gap must not pull a free edge onto it.
            float reach = Mathf.Min(radius, Mathf.Min(distance + .002f, score));
            Field.Alternatives(this, p, reach, request, ref score, ref hit);
            if (float.IsFinite(score)) return true;
            // The original geometric anchor still carries cloth tension when
            // there is no exposed replacement within reach. Only retain it for
            // fitting. Skin donors and attachment links need a valid surface.
            return buried && request.Use == SupportUse.Fit && first.Admissible(request);
        }

        internal bool Buried(in SupportPoint h)
        {
            int j = h.Face * 3;
            var a = Points[Faces[j]];
            var b = Points[Faces[j+1]];
            var c = Points[Faces[j+2]];
            var q = a * h.Bary.x + b * h.Bary.y + c * h.Bary.z;
            var n = Vector3.Cross(b - a, c - a);
            if (n.sqrMagnitude < 1e-20f) return false;
            var offset = n * (.0001f / Mathf.Sqrt(n.sqrMagnitude));
            if (Vector3.Dot(n, h.Normal) < 0) offset = -offset;
            return Field.Enclosed(q + offset) && Field.Enclosed(q - offset);
        }

        internal float Score(in SupportRequest r, in SupportPoint h, out bool conflict)
        {
            int j = h.Face * 3;
            int a = Faces[j], b = Faces[j+1], c = Faces[j+2];
            conflict = r.Branch.Weight >= ContactBranch.Strong && Branches != null &&
                r.Branch.Conflicts(ContactBranch.Sample(Branches[a], Branches[b], Branches[c], h.Bary));
            if (conflict || !h.Admissible(r)) return float.PositiveInfinity;
            if (Weights == null || r.Weights.Mass < .5f) return h.Distance;
            float difference = r.Weights.Difference(Weights[a], Weights[b], Weights[c], h.Bary);
            return h.Distance + Mathf.Max(0, difference - .15f) * .0015f;
        }
    }

    internal readonly struct SupportRequest
    {
        internal readonly SupportUse Use;
        internal readonly Vector3 Direction;
        internal readonly ContactBranch Branch;
        internal readonly ContactWeights Weights;
        internal readonly bool CheckFolds;
        internal SupportRequest(SupportUse use, Vector3 direction, ContactBranch branch,
                                ContactWeights weights, bool checkFolds)
        {
            Use = use;
            Direction = direction;
            Branch = branch;
            Weights = weights;
            CheckFolds = checkFolds;
        }

        internal static SupportRequest FromLayer(ContactSurface source, int face, Vector3 bary,
                                                 Vector3 normal, bool resolve)
        {
            var triangles = source.G.ContactTriangles;
            int k = 3 * face;
            int a = triangles[k], b = triangles[k + 1], c = triangles[k + 2];
            var arms = source.Branches;
            var branch = arms == null ? default : ContactBranch.Sample(arms[a], arms[b], arms[c], bary);
            var w = source.Weights;
            ContactWeights sample = default;
            if (w != null)
            {
                sample.Blend(w[a], bary.x);
                sample.Blend(w[b], bary.y);
                sample.Blend(w[c], bary.z);
            }
            return new SupportRequest(SupportUse.Transfer, normal, branch, sample, resolve);
        }
    }

    internal readonly struct SupportPoint
    {
        internal readonly int Face;
        internal readonly Vector3 Bary, Normal;
        internal readonly float Distance, Height;
        internal SupportPoint(int face, Vector3 bary, Vector3 normal, float distance, float height)
        {
            Face = face;
            Bary = bary;
            Normal = normal;
            Distance = distance;
            Height = height;
        }

        internal bool Admissible(in SupportRequest request)
        {
            if (request.Use == SupportUse.Layer || request.Use == SupportUse.Transfer)
                return Vector3.Dot(Normal, request.Direction) >= .35f &&
                       (Distance <= .001f ||
                        (request.Use == SupportUse.Layer ? Mathf.Abs(Height) : Height) >= Distance * .5f);
            if (request.Use == SupportUse.Skin)
                return Height >= -.0001f && (Distance < .0001f || Height > Distance * .2f);
            return Distance <= .001f || Mathf.Abs(Height) >= Distance * .32f;
        }
    }

    internal sealed partial class SurfaceNormalField
    {
        internal void Alternatives(in ContactSupport support, Vector3 p, float reach, in SupportRequest request,
                                   ref float best, ref SupportPoint hit)
        {
            for (int k = 0; k < nodeCount;)
            {
                ref readonly var node = ref nodes[k];
                if (node.Bounds.DistanceSq(p) > reach * reach) { k = node.End; continue; }
                k++;
                for (int j = node.Start; j < node.Start + node.Count; j++)
                {
                    ref readonly var f = ref triangles[j];
                    if (f.Id == hit.Face || f.Bounds.DistanceSq(p) > reach * reach) continue;
                    Vector3 a = positions[f.A], b = positions[f.B], c = positions[f.C];
                    var bary = ClosestBarycentric(p,a,b,c);
                    var offset = p - (a * bary.x + b * bary.y + c * bary.z);
                    if (offset.sqrMagnitude > reach * reach) continue;
                    var n = normals[f.A] * bary.x + normals[f.B] * bary.y + normals[f.C] * bary.z;
                    n.Normalize();
                    if (n.sqrMagnitude < .5f) continue;
                    var candidate = new SupportPoint(f.Id, bary, n, offset.magnitude, Vector3.Dot(offset,n));
                    float cost = support.Score(request, candidate, out _);
                    if (!(cost < best) && !(cost == best && float.IsFinite(cost) && f.Id < hit.Face)) continue;
                    if (request.CheckFolds && NearFold(f.Id) && support.Buried(candidate)) continue;
                    best = cost;
                    hit = candidate;
                    reach = Mathf.Min(reach,cost);
                }
            }
        }
    }
}
