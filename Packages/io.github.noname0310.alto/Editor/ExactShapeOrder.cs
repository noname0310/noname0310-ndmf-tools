using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Meshes;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    // A native consumer can observe any vertex, including unused ones. Merging
    // identical writers is exact only if each affected vertex gets the original
    // frame data in the same accumulation order. No reweighting or summation.
    internal static class ExactShapeOrder
    {
        internal static void Resolve(OptimizationPlan plan)
        {
            if (!plan.Groups.Any(g => g.ExactCopy)) return;
            plan.Groups.RemoveAll(g => g.ExactCopy && !SameWriters(g));
            if (!plan.Groups.Any(g => g.ExactCopy)) return;

            var mesh = plan.Source;
            int count = mesh.blendShapeCount;
            var edges = Dependencies(mesh);
            var representative = Enumerable.Range(0, count).ToArray();
            var order = new int[count];
            var degrees = new int[count];
            var next = new List<int>[count];
            for (int i = 0; i < count; i++) next[i] = new List<int>();

            // Contract the candidate channels into one output. Any common
            // affected vertex yields a self edge or a cycle. Two disjoint
            // groups can also conflict if their per-vertex order is reversed.
            foreach (var group in plan.Groups.ToArray())
            {
                if (!group.ExactCopy) continue;
                foreach (var input in group.Inputs) representative[input.Index] = group.SourceSlot;
                if (Sort()) continue;
                foreach (var input in group.Inputs) representative[input.Index] = input.Index;
                plan.Groups.Remove(group);
            }
            if (!plan.Groups.Any(g => g.ExactCopy)) return;
            Sort(stable: true);
            plan.OrderedSources = order;

            bool Sort(bool stable = false)
            {
                Array.Clear(degrees, 0, count);
                for (int i = 0; i < count; i++) next[i].Clear();
                foreach (var (before, after) in edges)
                {
                    int a = representative[before], b = representative[after];
                    if (a == b) return false;
                    next[a].Add(b);
                    degrees[b]++;
                }
                int used = 0, roots = 0;
                var ready = stable ? new SortedSet<int>() : null;
                for (int i = 0; i < count; i++)
                {
                    if (representative[i] != i) continue;
                    roots++;
                    if (degrees[i] == 0) Enqueue(i);
                }
                for (int i = 0; i < roots; i++)
                {
                    if (stable && ready.Count > 0)
                    {
                        order[used++] = ready.Min;
                        ready.Remove(order[i]);
                    }
                    if (i == used) return false;
                    foreach (int target in next[order[i]])
                        if (--degrees[target] == 0) Enqueue(target);
                }
                // Add non-representatives at the end. The writer skips all
                // removed channels, including these.
                for (int i = 0; i < count; i++)
                    if (representative[i] != i) order[used++] = i;
                return true;

                void Enqueue(int index)
                {
                    if (stable) ready.Add(index);
                    else order[used++] = index;
                }
            }
        }

        private static bool SameWriters(ShapeGroup group)
        {
            // Normalized signatures intentionally disregard key times on
            // constant tracks. For an exact copy keep the original keys too.
            var first = group.Inputs[0];
            var curves = first.Uses.ToDictionary(u => (u.Clip, u.Binding.path), u => u.Curve);
            foreach (var input in group.Inputs)
            {
                if (input.Weight != first.Weight || input.Uses.Count != curves.Count) return false;
                foreach (var use in input.Uses)
                    if (!curves.TryGetValue((use.Clip, use.Binding.path), out var original) ||
                        !MeshAnimationSignal.SameCurve(use.Curve, original)) return false;
            }
            return true;
        }

        private static List<(int, int)> Dependencies(Mesh mesh)
        {
            var edges = new List<(int, int)>();
            var buffer = new ShapeDelta(mesh.vertexCount);
            var previous = new int[mesh.vertexCount];
            var linked = new int[mesh.blendShapeCount + 1];
            for (int shape = 0; shape < mesh.blendShapeCount; shape++)
            {
                int frames = mesh.GetBlendShapeFrameCount(shape);
                for (int frame = 0; frame < frames; frame++)
                {
                    buffer.Read(mesh, shape, frame);
                    for (int v = 0; v < previous.Length; v++)
                    {
                        if (!buffer.Affects(v)) continue;
                        int prior = previous[v];
                        if (prior == shape + 1) continue;
                        if (prior != 0 && linked[prior] != shape + 1)
                        {
                            linked[prior] = shape + 1;
                            edges.Add((prior - 1, shape));
                        }
                        previous[v] = shape + 1;
                    }
                }
            }
            return edges;
        }
    }
}
