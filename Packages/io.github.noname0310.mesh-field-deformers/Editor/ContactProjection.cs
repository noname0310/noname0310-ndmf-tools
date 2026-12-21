using System;
using UnityEngine;
using Box = Noname.AvatarTools.Editor.SurfaceNormalField.Box;

namespace Noname.AvatarTools.Editor
{
    // One projection at the rest pose, scoped to a single topology level and
    // surface pair. Rows contain the barycentric coefficients, limits and lift.
    // Re-evaluate the full prism when either side can affect the intersection.
    internal sealed class ContactProjection
    {
        internal readonly ContactSurface Body;
        internal readonly GarmentFit Shell;
        internal readonly ContactDeformation Profile;
        internal readonly int[] Offsets;
        internal readonly float[] Depth;
        internal ContactPlane[] Rows;

        internal ContactProjection(ContactSurface body, GarmentFit shell, ContactDeformation profile, bool refine)
        {
            Body = body;
            Shell = shell;
            Profile = profile;
            int count = body.G.ContactTriangles.Length / 3;
            if (refine)
                Depth = new float[count];
            else
                Offsets = new int[count + 1];
        }

        internal void Complete(ContactPlane[] planes)
        {
            Rows = planes;
            if (Offsets == null)
                return;
            for (int i = 1; i < Offsets.Length; i++)
                Offsets[i] = checked(Offsets[i] + Offsets[i - 1]);
        }

        internal bool Match(ContactSurface body, GarmentFit shell, ContactDeformation profile, bool refine,
                            out byte[] changed, out Box affected)
        {
            changed = null;
            affected = default;
            var old = Body.G;
            var g = body.G;
            if (Rows == null || (Depth != null) != refine || Profile != profile ||
                !Shell.SharedForks.AsSpan().SequenceEqual(shell.SharedForks) ||
                Body.Branches != body.Branches || (Shell.Branches == null) != (shell.Branches == null) ||
                Body.IsIntermediate != body.IsIntermediate || Shell.Weight != shell.Weight ||
                (old.FitDirection == null) != (g.FitDirection == null) ||
                !shell.Field.SameTraversal(Shell.Field) || !g.Rep.AsSpan().SequenceEqual(old.Rep) ||
                !g.ContactTriangles.AsSpan().SequenceEqual(old.ContactTriangles))
                return false;

            changed = new byte[g.Count];
            if (Body != body)
                for (int i = 0; i < g.Count; i++)
                {
                    int v = g.Rep[i];
                    if (!g.P[v].Equals(old.P[v]) || !g.N[v].Equals(old.N[v]) ||
                        (shell.SharedForks != null && v != i &&
                         (!g.P[i].Equals(old.P[i]) || !g.N[i].Equals(old.N[i]))) ||
                        (g.FitDirection != null && !g.FitDirection[v].Equals(old.FitDirection[v])) ||
                        !body.Direction[v].Equals(Body.Direction[v]) || body.Pin[i] != Body.Pin[i] ||
                        body.Pressure[i] != Body.Pressure[i] || body.Softness[i] != Body.Softness[i])
                        changed[i] = 1;
                }

            // Both bounds matter: an old contact may leave or a previously
            // unrelated face may enter. Include the whole incident triangle,
            // not just its changed corner. Refit preserves BVH traversal order.
            affected = new Box(Vector3.positiveInfinity, Vector3.negativeInfinity);
            // A moving body triangle can enter a segment tested from a
            // different face. Include both its old and its new bounds.
            if (shell.SharedForks != null && old != g)
            {
                var tris = g.ContactTriangles;
                for (int t = 0; t < tris.Length; t += 3)
                {
                    int i = tris[t], j = tris[t + 1], k = tris[t + 2];
                    if ((changed[i] | changed[j] | changed[k]) == 0) continue;
                    affected = affected.Union(new Box(old.P[i], old.P[j], old.P[k]))
                                       .Union(new Box(g.P[i], g.P[j], g.P[k]));
                }
            }
            if (shell.Branches == Shell.Branches && shell.Fitted == Shell.Fitted && shell.Delta == Shell.Delta &&
                shell.Direction == Shell.Direction && shell.Pressure == Shell.Pressure)
                return true;
            var f = shell.Faces;
            // Moving a competing garment support can change a query one
            // search radius beyond the triangle's own bounds.
            var margin = shell.SharedForks == null ? Vector3.zero :
                Vector3.one * Mathf.Max(.0001f, profile.MaximumIndentMm * .001f);
            bool Moved(int v) => (shell.Branches != null && !shell.Branches[v].Same(Shell.Branches[v])) ||
                                  !shell.Fitted[v].Equals(Shell.Fitted[v]) ||
                                  !shell.Delta[v].Equals(Shell.Delta[v]) ||
                                  !shell.Direction[v].Equals(Shell.Direction[v]) ||
                                  shell.Pressure[v] != Shell.Pressure[v];
            for (int t = 0; t < f.Length; t += 3)
            {
                int a = f[t], b = f[t + 1], c = f[t + 2];
                if (!Moved(a) && !Moved(b) && !Moved(c))
                    continue;
                var moved = new Box(Shell.Fitted[a], Shell.Fitted[b], Shell.Fitted[c])
                    .Union(new Box(shell.Fitted[a], shell.Fitted[b], shell.Fitted[c]));
                affected = affected.Union(new Box(moved.Min - margin, moved.Max + margin));
            }
            return true;
        }
    }
}
