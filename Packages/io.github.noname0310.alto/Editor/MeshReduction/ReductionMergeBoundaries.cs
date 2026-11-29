using System.Collections.Generic;

namespace Noname.AvatarTools.MeshReduction
{
    internal static class ReductionMergeBoundaries
    {
        // The foreign optimizer exposes renderer-level replacement mappings, not
        // per-triangle provenance. Leave the largest homogeneous class mergeable
        // and retain the other inputs individually until reduction has completed.
        // Choosing a class rather than guarding every out-of-scope renderer also
        // avoids disabling unrelated optimization for a small selected subtree.
        internal static bool[] Select(IReadOnlyList<ReductionInput> inputs)
        {
            var boundaries = new bool[inputs.Count];
            var policies = new (int Kind, double Weight)[inputs.Count];
            var counts = new Dictionary<(int Kind, double Weight), int>();
            for (int i = 0; i < inputs.Count; i++)
            {
                var input = inputs[i];
                bool reducible = input.InScope && input.Selected && !input.Preserved;
                // A sum of minima does not guarantee each source's minimum after
                // merging: simplification could spend all triangles in one region.
                if (reducible && input.Minimum > 0) { boundaries[i] = true; continue; }
                var policy = !input.InScope ? (0, 0d) : !reducible ? (1, 0d) : (2, input.Weight);
                policies[i] = policy;
                counts.TryGetValue(policy, out int count);
                counts[policy] = count + 1;
            }
            (int Kind, double Weight) mergeable = default;
            int largest = 0;
            // Stable tie-breaking follows input order, independent of dictionary enumeration.
            for (int i = 0; i < inputs.Count; i++)
                if (!boundaries[i] && counts[policies[i]] > largest)
                { mergeable = policies[i]; largest = counts[mergeable]; }
            for (int i = 0; i < inputs.Count; i++)
                if (!boundaries[i]) boundaries[i] = policies[i] != mergeable;
            return boundaries;
        }
    }
}
