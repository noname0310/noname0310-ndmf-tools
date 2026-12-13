using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Broad phase for the extra dependencies introduced by lining layers.
    // The base is shared globally, but pressure on it acts within a local patch.
    // A permanently present garment can transmit pressure between two switches.
    internal sealed class ContactFootprints
    {
        private readonly List<(int bit, Bounds region)> regions = new();
        private bool unknown;

        internal void Add(int bit, Bounds region)
        {
            if (!SurfaceNormalField.Finite(region.min) || !SurfaceNormalField.Finite(region.max))
                unknown = true;
            else
                regions.Add((bit, region));
        }

        internal void Connect(int[] flags, int[] neighbors)
        {
            var seen = new bool[regions.Count];
            var pending = new Queue<int>();
            int found = 0;
            foreach (var node in regions)
                found |= node.bit;
            int missing = 0;
            foreach (int flag in flags)
                missing |= flag & ~found;
            for (int i = 0; i < flags.Length; i++)
            {
                int origin = flags[i];
                int linked = missing;
                if (unknown || (origin & missing) != 0)
                    linked = ~0;
                else
                {
                    System.Array.Clear(seen, 0, seen.Length);
                    for (int j = 0; j < regions.Count; j++)
                        if (regions[j].bit == origin)
                        {
                            seen[j] = true;
                            pending.Enqueue(j);
                        }
                    while (pending.Count > 0)
                    {
                        var area = regions[pending.Dequeue()].region;
                        for (int j = 0; j < regions.Count; j++)
                        {
                            if (seen[j] || !area.Intersects(regions[j].region))
                                continue;
                            seen[j] = true;
                            int bit = regions[j].bit;
                            // A gated bridge only links its neighbors when it
                            // participates in the combination being evaluated.
                            if (bit == 0)
                                pending.Enqueue(j);
                            else
                                linked |= bit;
                        }
                    }
                }
                for (int j = 0; j < flags.Length; j++)
                    if (j != i && (flags[j] & linked) != 0)
                    {
                        neighbors[i] |= flags[j];
                        neighbors[j] |= origin;
                    }
            }
        }

        internal static void AddLayerEdges(int[] flags, int[] neighbors, int[] layers, int[] gates,
                                            ContactSurface[] surfaces, GarmentFit[] shells,
                                            SurfaceContact[][] contacts, ContactDeformation[] profiles,
                                            ContactDeformation settings)
        {
            // A movable shell can also carry pressure between two outer
            // switches when every intervening lining happens to be hidden.
            if (settings.AdditionalLayers.Count == 0)
                return;

            float reach = .1f, distance = .1f, travel = .1f, gap = 0;
            void Include(ContactDeformation p)
            {
                reach = Mathf.Max(reach, p.InfluenceMm);
                distance = Mathf.Max(distance, p.CaptureMm, p.ClearanceMm);
                travel = Mathf.Max(travel, p.MaximumIndentMm, p.MaximumBulgeMm,
                                   p.MaximumPullMm, Mathf.Abs(p.InnerOffsetMm));
            }
            Include(settings);
            foreach (var profile in profiles)
                Include(profile);
            foreach (var layer in settings.AdditionalLayers)
                if (layer != null)
                    gap = Mathf.Max(gap, layer.GapMm);
            float expand = 2 * .001f * (reach + distance + travel + gap);
            var map = new ContactFootprints();
            for (int i = 0; i < surfaces.Length; i++)
                if (layers[i] > 0 && surfaces[i].G.Count > 0)
                {
                    var region = Enclose(surfaces[i].G.P);
                    region.Expand(expand);
                    map.Add(gates[i], region);
                }
            for (int j = 0; j < shells.Length; j++)
            {
                var shell = shells[j];
                if (shell.Fitted.Length == 0)
                    continue;
                var region = Enclose(shell.Fitted);
                if (shell.Movable != null)
                    region.Encapsulate(Enclose(shell.Movable.G.P));
                // A large triangle can carry contact far from the hit point.
                for (int i = 0; i < surfaces.Length; i++)
                {
                    var p = surfaces[i].G.P;
                    foreach (var row in contacts[i][j].Planes)
                    {
                        region.Encapsulate(p[row.A]);
                        region.Encapsulate(p[row.B]);
                        region.Encapsulate(p[row.C]);
                    }
                }
                region.Expand(expand);
                map.Add(shell.Group, region);
            }
            map.Connect(flags, neighbors);
        }

        private static Bounds Enclose(Vector3[] points)
        {
            var b = new Bounds(points[0], Vector3.zero);
            for (int i = 1; i < points.Length; i++)
                b.Encapsulate(points[i]);
            return b;
        }
    }
}
