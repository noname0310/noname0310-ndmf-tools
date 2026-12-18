using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // A one-way attachment in common posed space. Bind once after refinement.
    // An ornament can have an underside, seams and disconnected parts, so the
    // target normals and UVs do not participate in the closest point query.
    internal sealed class SurfaceBinding
    {
        private readonly struct Link
        {
            internal readonly int Face;
            internal readonly Vector3 Bary, Offset;

            internal Link(int face, Vector3 bary, Vector3 offset) =>
                (Face, Bary, Offset) = (face, bary, offset);
        }

        private readonly struct Frame
        {
            private readonly Vector3 x, y, z;

            private Frame(Vector3 x, Vector3 z)
            {
                this.x = x;
                this.z = z;
                y = Vector3.Cross(z, x);
            }

            internal static bool TryCreate(Vector3 ab, Vector3 ac, out Frame result, out float area)
            {
                var normal = Vector3.Cross(ab, ac);
                float length = ab.sqrMagnitude, square = normal.sqrMagnitude;
                area = Mathf.Sqrt(square);
                if (!(length > 1e-20f && square > 1e-20f && square > length * ac.sqrMagnitude * 1e-10f))
                {
                    result = default;
                    return false;
                }
                result = new Frame(ab / Mathf.Sqrt(length), normal / area);
                return true;
            }

            internal Vector3 Local(Vector3 p) =>
                new Vector3(Vector3.Dot(p, x), Vector3.Dot(p, y), Vector3.Dot(p, z));

            internal Vector3 World(Vector3 p) => x * p.x + y * p.y + z * p.z;
        }

        // Store the change from identity. Stationary faces contribute exact zero.
        private struct Rotation
        {
            private Vector3 x, y, z;

            internal Rotation(in Frame from, in Frame to)
            {
                x = to.World(from.Local(Vector3.right)) - Vector3.right;
                y = to.World(from.Local(Vector3.up)) - Vector3.up;
                z = to.World(from.Local(Vector3.forward)) - Vector3.forward;
            }

            internal void Add(in Rotation r, float weight)
            {
                x += weight * r.x;
                y += weight * r.y;
                z += weight * r.z;
            }

            internal Vector3 Change(Vector3 v) => x * v.x + y * v.y + z * v.z;
        }

        private readonly struct Support
        {
            internal readonly int Start;
            internal readonly Frame Rest;
            internal readonly float Area;

            internal Support(int start, Frame rest, float area) =>
                (Start, Rest, Area) = (start, rest, area);
        }

        private readonly int[] faces, slots;
        private readonly Vector3[] rest;
        private readonly Link[] links;
        private readonly Support[] ring;
        private readonly float[] inverseArea;
        private readonly Rotation[] solved;
        private Rotation[] sampled;

        internal SurfaceBinding(SurfaceNormalField field, Vector3[] points, int[] faces, Vector3[] target,
                                int[] representatives = null)
        {
            this.faces = faces;
            rest = points;
            links = new Link[target.Length];
            SurfaceWork.For(target.Length, (worker, first, end) =>
            {
                for (int i = first; i < end; i++)
                {
                    // Closest can return false solely because an interpolated
                    // shading normal is undefined. Only the anchor matters here.
                    field.Closest(target[i], 0, out int face, out var bary, out _, out _);
                    if (face < 0)
                    {
                        links[i] = new Link(-1, default, default);
                        continue;
                    }
                    int j = face * 3;
                    var a = points[faces[j]];
                    var ab = points[faces[j + 1]] - a;
                    var ac = points[faces[j + 2]] - a;
                    links[i] = new Link(face, bary, target[i] - a - ab * bary.y - ac * bary.z);
                }
            });

            // Adjacent target vertices can project onto opposite sides of a
            // source edge. A single face rotation per link would crease or flip
            // raised details there. Share the incident rotations at each corner,
            // including UV seam copies, then interpolate across the triangle.
            slots = new int[points.Length];
            int count = 1; // Zero marks a corner outside the affected one-ring.
            foreach (ref readonly var link in links.AsSpan())
                if (link.Face >= 0)
                    for (int k = 0; k < 3; k++)
                    {
                        int v = faces[3 * link.Face + k];
                        int key = representatives?[v] ?? v;
                        if (slots[key] == 0)
                            slots[key] = count++;
                    }
            if (representatives != null)
                for (int v = 0; v < slots.Length; v++)
                    slots[v] = slots[representatives[v]];
            solved = new Rotation[count];
            inverseArea = new float[count];
            var supports = new List<Support>(2 * count);
            for (int j = 0; j < faces.Length; j += 3)
            {
                int a = faces[j], b = faces[j + 1], c = faces[j + 2];
                if ((slots[a] | slots[b] | slots[c]) == 0 ||
                    !Frame.TryCreate(points[b] - points[a], points[c] - points[a], out var frame, out float area))
                    continue;
                supports.Add(new Support(j, frame, area));
                inverseArea[slots[a]] += area;
                inverseArea[slots[b]] += area;
                inverseArea[slots[c]] += area;
            }
            ring = supports.ToArray();
            for (int i = 1; i < count; i++)
                if (inverseArea[i] > 0)
                    inverseArea[i] = 1 / inverseArea[i];
        }

        private void Rotations(Vector3[] posed, Vector3[] motion, Rotation[] field)
        {
            Array.Clear(field, 0, field.Length);
            foreach (ref readonly var support in ring.AsSpan())
            {
                int j = support.Start, a = faces[j], b = faces[j + 1], c = faces[j + 2];
                var ab = posed[b] - posed[a];
                var ac = posed[c] - posed[a];
                if (motion != null)
                {
                    var du = motion[b] - motion[a];
                    var dv = motion[c] - motion[a];
                    if (posed == rest && du.Equals(Vector3.zero) && dv.Equals(Vector3.zero))
                        continue;
                    ab += du;
                    ac += dv;
                }
                // A collapsed face still transports its anchor, but has no
                // rotation. Leave its share of the average at identity.
                if (!Frame.TryCreate(ab, ac, out var next, out _))
                    continue;
                var rotation = new Rotation(support.Rest, next);
                for (int k = 0; k < 3; k++)
                {
                    int slot = slots[faces[j + k]];
                    if (slot != 0)
                        field[slot].Add(rotation, support.Area * inverseArea[slot]);
                }
            }
        }

        private static Vector3 Offset(Rotation[] field, int a, int b, int c, in Link link)
        {
            var v = link.Offset;
            var change = field[a].Change(v) * link.Bary.x + field[b].Change(v) * link.Bary.y +
                         field[c].Change(v) * link.Bary.z;
            if (change.Equals(Vector3.zero))
                return v;
            // Blending rotations can shrink a vector. Restore its authored length.
            var moved = v + change;
            float length = moved.sqrMagnitude;
            return length > 1e-20f ? moved * Mathf.Sqrt(v.sqrMagnitude / length) : v;
        }

        // Transfer only contact motion. Existing shape sync already supplies
        // the movement from the binding pose to the current animated pose.
        internal void Transfer(Vector3[] posed, Vector3[] motion, Vector3[] result)
        {
            var before = posed == rest ? null : (sampled ??= new Rotation[solved.Length]);
            if (before != null)
                Rotations(posed, null, before);
            Rotations(posed, motion, solved);
            SurfaceWork.For(links.Length, (worker, first, end) =>
            {
                for (int i = first; i < end; i++)
                {
                    ref readonly var link = ref links[i];
                    if (link.Face < 0)
                    {
                        result[i] = Vector3.zero;
                        continue;
                    }
                    int j = link.Face * 3, a = faces[j], b = faces[j + 1], c = faces[j + 2];
                    var u = motion[a];
                    var shift = u + (motion[b] - u) * link.Bary.y + (motion[c] - u) * link.Bary.z;
                    int x = slots[a], y = slots[b], z = slots[c];
                    var previous = before == null ? link.Offset : Offset(before, x, y, z, link);
                    result[i] = shift + (Offset(solved, x, y, z, link) - previous);
                }
            });
        }

        internal void FitSkin(ContactSkin skin, ContactSkin donor)
        {
            var map = new ContactSkin.Map(skin, donor);
            SurfaceWork.For(links.Length, (_, first, end) =>
            {
                var scratch = new ContactSkin.Scratch();
                for (int i = first; i < end; i++)
                    if (links[i].Face >= 0)
                        skin.Fit(i, map, faces, links[i].Face, links[i].Bary, 1, scratch);
            });
        }
    }
}
