using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Meshes;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Materials
{
    // Render queues give a total order between queues, but not within
    // each queue. Only combine runs whose complete order is known for the
    // avatar. The policy permits interleaving with the world to change.
    internal sealed class MaterialQueueOrder
    {
        private readonly SortedDictionary<int, (Renderer Renderer, int Slot)> draws = new();
        private const int MaximumSpan = 2;

        // Use the named queue values as conservative boundaries. Unity's
        // actual sorting and camera depth split is GeometryLast + 1.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/built-in-rendering-order.html
        // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-CameraDepthTexture.html
        private static int Band(int queue)
        {
            if (queue < (int)RenderQueue.Background) return 0;
            if (queue < (int)RenderQueue.Geometry) return 1;
            if (queue < (int)RenderQueue.AlphaTest) return 2;
            if (queue <= (int)RenderQueue.GeometryLast) return 3;
            if (queue < (int)RenderQueue.Transparent) return 4;
            if (queue < (int)RenderQueue.Overlay) return 5;
            return 6;
        }

        internal static bool InRange(int first, int last) =>
            first >= 0 && last <= 5000 && last > first && last - first <= MaximumSpan && Band(first) == Band(last);

        internal MaterialQueueOrder(MaterialOutputInputs inputs, MeshOptimizationState meshes)
        {
            // Projectors can insert per-object passes without ordinary
            // renderer slots. Leave such a schedule untouched.
            if (inputs.Avatar.GetComponentInChildren<Projector>(true) != null) return;
            // Include inactive objects, out-of-scope renderers, overlay slots
            // and every possible swap. An occupied endpoint also matters:
            // another draw at the same queue can sort to either side.
            foreach (var renderer in inputs.Avatar.GetComponentsInChildren<Renderer>(true))
            {
                var materials = renderer.sharedMaterials;
                for (int slot = 0; slot < materials.Length; slot++)
                {
                    var material = materials[slot];
                    if (material == null) continue;
                    int queue = material.renderQueue;
                    if (draws.ContainsKey(queue)) draws[queue] = default;
                    else draws.Add(queue, (renderer, slot));
                }
                if (renderer is ParticleSystemRenderer particles && particles.trailMaterial != null)
                    draws[particles.trailMaterial.renderQueue] = default;
            }
            foreach (var use in inputs.Uses.Swaps)
                foreach (var key in use.ObjectKeys)
                    if (key.value is Material material) draws[material.renderQueue] = default;
            foreach (var material in inputs.Uses.BlockedMaterials.Keys)
                if (material != null) draws[material.renderQueue] = default;
            foreach (int queue in meshes.CombinedRenderQueues) draws[queue] = default;
        }

        internal IEnumerable<List<int>> Windows(Renderer renderer, bool[] reserved, bool reorder, bool allowSorting)
        {
            // The closed interval must be free of intervening draws. A
            // rejected three-way candidate can still yield a valid pair.
            var order = draws.ToArray();
            for (int start = 0; start + 1 < order.Length; start++)
            {
                int low = order[start].Key;
                if (!allowSorting && low > (int)RenderQueue.GeometryLast) break;
                if (order[start].Value.Renderer != renderer) continue;
                var slots = new List<int>(MaximumSpan + 1);
                for (int i = start; i < order.Length; i++)
                {
                    var (owner, slot) = order[i].Value;
                    if (owner != renderer || slot >= reserved.Length || reserved[slot] ||
                        i != start && !InRange(low, order[i].Key)) break;
                    slots.Add(slot);
                }
                for (int count = slots.Count; count >= 2; count--)
                {
                    var candidate = slots.GetRange(0, count);
                    if (!reorder && candidate.Max() - candidate.Min() + 1 != count) continue;
                    yield return candidate;
                    if (reserved[slots[0]]) break;
                }
            }
        }
    }
}
