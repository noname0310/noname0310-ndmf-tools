using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Cache the uncoupled rest solution of each active surface/mask. A mask
    // covers its own geodesic patch, not an avatar-wide pose. Reuse requires
    // identical equations through its one-ring boundary. Re-run layer coupling
    // and shading on the actual pose even on a hit.
    internal sealed class ContactPressureCache
    {
        private sealed class Patch
        {
            internal SurfaceContact[] Contacts;
            internal ContactSolution Rest;
            internal bool[] Support;
        }

        private readonly Dictionary<(int surface, int mask), Patch> patches = new();
        // Keep working storage bounded for many independent switches.
        private long remaining = 32 * 1024 * 1024;
        internal int Hits { get; private set; }

        internal ContactSolution Solve(int surface, int mask, bool rest, ContactSurface body,
                                       List<SurfaceContact> contacts, ContactDeformation profile, bool recover)
        {
            return Reuse(surface, mask, rest, body, contacts, profile) ??
                Publish(surface, mask, rest, contacts, new ContactSolver(body, contacts, profile, recover));
        }

        internal ContactSolution Reuse(int surface, int mask, bool rest, ContactSurface body,
                                       List<SurfaceContact> contacts, ContactDeformation profile)
        {
            if (!rest && patches.TryGetValue((surface, mask), out var previous) && Same(previous, body, contacts, profile))
            {
                Hits++;
                return new ContactSolution(previous.Rest);
            }
            return null;
        }

        internal ContactSolution Publish(int surface, int mask, bool rest, List<SurfaceContact> contacts, ContactSolver solved)
        {
            var key = (surface, mask);
            var result = new ContactSolution(solved);
            long size = 17L * solved.Delta.Length + 8L * contacts.Count;
            // Shared profiles can select a different owner at each vertex.
            // Those solutions carry references to the current posed inputs.
            if (rest && solved.SupportDistances != null && solved.Influence == null && size <= remaining &&
                !patches.ContainsKey(key))
            {
                var support = new bool[solved.Delta.Length];
                for (int i = 0; i < support.Length; i++)
                    support[i] = float.IsFinite(solved.SupportDistances[i]);
                patches.Add(key, new Patch { Contacts = contacts.ToArray(), Support = support,
                                             Rest = new ContactSolution(result) });
                remaining -= size;
            }
            return result;
        }

        private static bool Same(Patch patch, ContactSurface body, List<SurfaceContact> contacts,
                                 ContactDeformation profile)
        {
            if (patch.Contacts.Length != contacts.Count || patch.Contacts[0].Profile != profile)
                return false;
            var before = patch.Contacts[0].Body;
            var a = before.G;
            var b = body.G;
            if (a != b && (!a.Rep.AsSpan().SequenceEqual(b.Rep) ||
                           !a.ContactTriangles.AsSpan().SequenceEqual(b.ContactTriangles)))
                return false;
            for (int k = 0; k < contacts.Count; k++)
                if (contacts[k].Profile != profile || contacts[k].Body != body ||
                    !SameRows(patch.Contacts[k].Planes, contacts[k].Planes, patch.Support))
                    return false;
            if (before == body) return true;
            if (before.SoftnessScale != body.SoftnessScale) return false;
            if ((a.FitDelta == null) != (b.FitDelta == null)) return false;
            for (int i = 0; i < b.Count; i++)
            {
                if (!patch.Support[i] || i != b.Rep[i]) continue;
                if (a.FitDelta != null && !a.FitDelta[i].Equals(b.FitDelta[i])) return false;
                if (!a.P[i].Equals(b.P[i]) || !before.Direction[i].Equals(body.Direction[i]) ||
                    !before.Axis[i].Equals(body.Axis[i]) || a.Area[i] != b.Area[i] ||
                    before.Pin[i] != body.Pin[i] || before.Softness[i] != body.Softness[i] ||
                    before.Pressure[i] != body.Pressure[i] || before.Recovery[i] != body.Recovery[i])
                    return false;
                // Every path entering or leaving the support crosses a tested
                // edge. The same corners also determine curvature and folding.
                foreach (int j in b.Neighbors[i])
                    if (!a.P[j].Equals(b.P[j])) return false;
            }
            return true;
        }

        private static bool SameRows(ContactPlane[] a, ContactPlane[] b, bool[] support)
        {
            // A new indentation/lift seeds a new patch even outside the old
            // domain. A positive bound on three pinned zeros cannot affect it.
            bool Irrelevant(in ContactPlane r) => r.Limit >= 0 && r.Lift <= 0 &&
                !support[r.A] && !support[r.B] && !support[r.C];
            int i = 0, j = 0;
            while (true)
            {
                while (i < a.Length && Irrelevant(a[i])) i++;
                while (j < b.Length && Irrelevant(b[j])) j++;
                if (i == a.Length || j == b.Length) return i == a.Length && j == b.Length;
                ref readonly var x = ref a[i++];
                ref readonly var y = ref b[j++];
                if (x.A != y.A || x.B != y.B || x.C != y.C || x.Limit != y.Limit ||
                    x.Lift != y.Lift || !x.Coeff.Equals(y.Coeff)) return false;
            }
        }
    }
}
