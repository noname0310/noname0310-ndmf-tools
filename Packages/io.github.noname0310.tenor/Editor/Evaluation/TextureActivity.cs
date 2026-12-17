using System;
using System.Collections.Generic;
using System.Linq;

namespace Noname.AvatarTools.Tenor
{
    // Co-visibility is a preference. A page containing only one activation
    // group does not need high mips on behalf of an unrelated toggle.
    // The actual mip residency is controlled by Unity's streaming budget.
    internal readonly struct TextureActivity
    {
        private readonly int[] groups;
        internal int First => groups == null ? 0 : groups[0];

        internal TextureActivity(IEnumerable<int> signals)
        {
            groups = signals?.Distinct().OrderBy(id => id).ToArray();
            if (groups == null || groups.Length == 0 || groups[0] <= 0) groups = null;
        }

        // Jaccard distance handles a source shared by several outfits.
        // Missing information never invalidates an otherwise valid page.
        internal double Distance(TextureActivity other)
        {
            if (groups == null || other.groups == null) return 0;
            int i = 0, j = 0, same = 0;
            while (i < groups.Length && j < other.groups.Length)
            {
                int a = groups[i], b = other.groups[j];
                if (a == b) same++;
                if (a <= b) i++;
                if (a >= b) j++;
            }
            return 1d - (double)same / (groups.Length + other.groups.Length - same);
        }

        internal static double Separation<T>(IReadOnlyList<T> group, Func<T,TextureActivity> activity, Func<T,long> weight)
        {
            if (group.Count < 2) return 0;
            // Charge the fraction of high-detail data with unrelated demand.
            // Accumulate per-signal weights once, even for very large outfits.
            Dictionary<int,double> demand = null;
            double total = 0;
            for (int i = 0; i < group.Count; i++)
            {
                var item = group[i];
                var keys = activity(item).groups;
                if (keys == null) continue;
                long size = weight(item);
                if (size <= 0) continue;
                total += size;
                demand ??= new Dictionary<int, double>();
                foreach (var key in keys)
                {
                    demand.TryGetValue(key, out double previous);
                    demand[key] = previous + size;
                }
            }
            if (demand == null || demand.Count < 2) return 0;
            double peak = 0;
            foreach (double active in demand.Values) peak = Math.Max(active, peak);
            return 1d - peak / total;
        }
    }
}
