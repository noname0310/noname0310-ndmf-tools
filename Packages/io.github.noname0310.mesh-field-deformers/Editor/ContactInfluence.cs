using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // A shared solve still has local material properties. Partition the surface by
    // distance along the mesh, normalized by each garment's recovery radius. At
    // overlapping contacts use the stronger indentation before any expansion.
    // Only the soft response is partitioned. All hard constraints stay in the QP.
    internal sealed class ContactInfluence
    {
        internal readonly SurfaceContact[] Owner;
        internal readonly float[] Distance;
        internal readonly int[] Nearest;

        internal ContactInfluence(SurfaceGraph g, IReadOnlyList<SurfaceContact> sources)
        {
            Owner = new SurfaceContact[g.Count];
            Distance = new float[g.Count];
            Nearest = new int[g.Count];
            System.Array.Fill(Nearest, -1);
            System.Array.Fill(Distance, float.PositiveInfinity);
            var priority = new float[g.Count];
            var ranks = new float[g.Count];
            System.Array.Fill(ranks, float.PositiveInfinity);
            foreach (var s in sources)
            {
                foreach (var p in s.Planes)
                {
                    if (p.Limit >= 0 && p.Lift <= 0)
                        continue;
                    // Negative scores denote indentation. Among lifts prefer the largest.
                    float force = p.Limit < 0 ? p.Limit : p.Lift;
                    Mark(p.A, force, s);
                    Mark(p.B, force, s);
                    Mark(p.C, force, s);
                }
            }
            void Mark(int v, float force, SurfaceContact source)
            {
                float current = priority[v];
                if (current < 0 ? force >= current : force >= 0 && force <= current)
                    return;
                priority[v] = force;
                Owner[v] = source;
            }

            var patches = new Dictionary<ContactDeformation, List<int>>();
            for (int i = 0; i < g.Count; i++)
            {
                if (Owner[i] == null)
                    continue;
                var key = Owner[i].Profile;
                if (!patches.TryGetValue(key, out var starts))
                    patches.Add(key, starts = new List<int>());
                starts.Add(i);
                ranks[i] = 0;
                Distance[i] = 0;
                Nearest[i] = i;
            }
            foreach (var patch in patches)
            {
                float range = Mathf.Max(.0001f, patch.Key.InfluenceMm * .001f);
                var d = g.Distances(patch.Value, range, out var origin);
                for (int i = 0; i < g.Count; i++)
                {
                    if (origin[i] < 0 || d[i] >= range)
                        continue;
                    float rank = d[i] / range;
                    if (rank >= ranks[i])
                        continue;
                    ranks[i] = rank;
                    Owner[i] = Owner[origin[i]];
                    Distance[i] = d[i];
                    Nearest[i] = origin[i];
                }
            }
        }
    }
}
