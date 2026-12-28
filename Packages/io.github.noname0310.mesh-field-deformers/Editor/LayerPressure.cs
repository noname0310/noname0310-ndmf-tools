using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // One piecewise linear load/displacement curve per garment sample. A loose
    // lining bends until it seats on the next surface. Only the remaining load
    // reaches that support, so stacking thin shells does not multiply softness.
    // Attachment controls following (LayerCoupling), not normal force at contact.
    internal sealed class LayerPressure
    {
        // Match the shared handles in ContactRangeControl. The layer that
        // presses uses the lower endpoint of its own range. With pull off
        // there is just one expansion setting for all stationary garments.
        internal static float InnerTarget(ContactDeformation c, int layer, float fit, float[] gaps = null)
        {
            if (layer == 0 || !c.PullOuterMeshIn)
                return fit;
            for (int i = c.AdditionalLayers.Count - 1; i >= layer - 1; i--)
            {
                var row = c.AdditionalLayers[i];
                if (row == null || row.Meshes.Count == 0)
                    continue;
                fit -= Mathf.Max(0, gaps != null && i < gaps.Length ? gaps[i] : row.GapMm);
            }
            return fit;
        }

        private readonly struct Step
        {
            internal readonly float Softness, Transmission, Free;

            internal Step(ContactSurface surface, int face, Vector3 bary, float free)
            {
                var g = surface.G;
                Softness = Mathf.Clamp01(g.Interpolate(surface.Softness, face, bary));
                Transmission = Mathf.Clamp01(g.Interpolate(surface.Pressure, face, bary)) *
                               (1 - Mathf.Clamp01(g.Interpolate(surface.Pin, face, bary)));
                Free = free;
            }
        }

        private readonly int[] levels;
        private readonly bool resolve;
        private readonly bool[] active;
        private readonly float[] gaps;
        private readonly Step[][] path;
        private readonly float neutral;

        internal LayerPressure(ContactSurface[] surfaces, ContactDeformation settings, int count)
        {
            levels = new int[surfaces.Length];
            resolve = settings.ResolvePenetration;
            active = new bool[surfaces.Length];
            neutral = Mathf.Clamp01(settings.BaseSoftness);
            gaps = new float[surfaces.Length];
            int depth = 0;
            for (int i = 0; i < surfaces.Length; i++)
            {
                int level = levels[i] = settings.LayerOf(surfaces[i].Original);
                if (level == 0)
                    continue;
                active[i] = settings.GetPressureWeight(surfaces[i].Original) > 0;
                gaps[i] = Mathf.Max(0, settings.AdditionalLayers[level - 1].GapMm) * .001f;
                depth = Mathf.Max(depth, level);
            }
            path = new Step[Mathf.Min(depth + 1, surfaces.Length)][];
            for (int i = 0; i < path.Length; i++)
                path[i] = new Step[count];
        }

        // The field is already built on the main thread. Each worker owns a column.
        internal void Sample(int vertex, ContactSurface[] surfaces, int index, int face, Vector3 bary,
                             Vector3 normal, float radius)
        {
            for (int depth = 0; depth < path.Length; depth++)
            {
                var surface = surfaces[index];
                int next = -1, nextFace = -1;
                Vector3 nextBary = default, nextNormal = default;
                float free = float.PositiveInfinity;
                if (levels[index] != 0)
                {
                    var point = surface.G.Point(face, bary);
                    var request = active[index] ? SupportRequest.FromLayer(surface, face, bary, normal, resolve)
                        : new SupportRequest(SupportUse.Transfer, normal, default, default, false);
                    float nearest = radius;
                    for (int j = 0; j < surfaces.Length; j++)
                    {
                        if (levels[j] >= levels[index] || (next >= 0 && levels[j] < levels[next]))
                            continue;
                        var g = surfaces[j].G;
                        float reach = next >= 0 && levels[j] == levels[next] ? nearest : radius;
                        if (reach <= 0 || !g.HasSurface ||
                            !new ContactSupport(surfaces[j]).Find(point, reach, request, out var hit))
                            continue;
                        int f = hit.Face;
                        var b = hit.Bary;
                        var n = hit.Normal;
                        float distance = hit.Distance;
                        float cosine = Vector3.Dot(normal, n);
                        float height = hit.Height;
                        next = j;
                        nextFace = f;
                        nextBary = b;
                        nextNormal = n;
                        nearest = distance;
                        free = Mathf.Max(0, height - gaps[index]) / cosine;
                    }
                }
                path[depth][vertex] = new Step(surface, face, bary, free);
                if (next < 0)
                    break;
                index = next;
                face = nextFace;
                bary = nextBary;
                normal = nextNormal;
            }
        }

        internal float Indent(int vertex, float load)
        {
            float travel = 0, resistance = 0;
            foreach (var rows in path)
            {
                ref readonly var step = ref rows[vertex];
                load *= step.Transmission;
                if (load <= 0 || step.Softness <= 0)
                    return travel;
                // Once seated, the layers move together. Stiffer linings still
                // resist that common displacement. Add their excess stiffness
                // in parallel, with a neutral thin lining adding no resistance.
                float compliance = step.Softness / (1 + resistance * step.Softness);
                float displacement = load * compliance;
                if (displacement <= step.Free)
                    return travel + displacement;
                travel += step.Free;
                load -= step.Free / compliance;
                resistance += Mathf.Max(0, neutral / step.Softness - 1);
            }
            return travel;
        }
    }
}
