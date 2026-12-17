using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    internal static class ContentHash
    {
        internal static string Text(string value) => Compute(w => w.Write(value));

        internal static string Compute(Action<BinaryWriter> write)
        {
            using var hash = SHA256.Create();
            using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            using (var buffered = new BufferedStream(stream, 64 * 1024))
            using (var writer = new BinaryWriter(buffered, Encoding.UTF8, true))
            {
                write(writer);
                writer.Flush();
                buffered.Flush();
                stream.FlushFinalBlock();
            }
            return BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
        }
    }

    internal sealed class ShapeDelta
    {
        internal readonly Vector3[] Vertices, Normals, Tangents;
        internal ShapeDelta(int count)
        {
            Vertices = new Vector3[count]; Normals = new Vector3[count]; Tangents = new Vector3[count];
        }
        internal void Read(Mesh mesh, int shape, int frame)
            => mesh.GetBlendShapeFrameVertices(shape, frame, Vertices, Normals, Tangents);
        internal bool Affects(int i) => Nonzero(Vertices[i]) || Nonzero(Normals[i]) || Nonzero(Tangents[i]);
        private static bool Nonzero(Vector3 v) => v.x != 0 || v.y != 0 || v.z != 0;
        internal void Clear()
        {
            Array.Clear(Vertices, 0, Vertices.Length);
            Array.Clear(Normals, 0, Normals.Length);
            Array.Clear(Tangents, 0, Tangents.Length);
        }

        internal void Add(ShapeDelta other, float weight)
        {
            if (weight == 0) return;
            for (int i = 0; i < Vertices.Length; i++)
            {
                Vertices[i] += other.Vertices[i] * weight;
                Normals[i] += other.Normals[i] * weight;
                Tangents[i] += other.Tangents[i] * weight;
            }
        }
    }

    internal sealed class DeformationRecipe
    {
        internal ShapeDelta Frozen;
        internal ShapeDelta[] Groups;
    }

    internal static class MeshOptimization
    {
        internal static DeformationRecipe CreateRecipe(OptimizationPlan plan, Func<ShapeGroup, bool> removeIneffectiveGroup = null)
        {
            var result = new DeformationRecipe { Frozen = new ShapeDelta(plan.Source.vertexCount),
                Groups = plan.Groups.Select(g => g.ExactCopy || g.Piecewise != null ? null : new ShapeDelta(plan.Source.vertexCount)).ToArray() };
            var buffer = new ShapeDelta(plan.Source.vertexCount);
            // The activity cutoff applies to an actual renderer weight. Keep
            // continuous samples for assembly knots, which can themselves be
            // below the cutoff and still influence interpolation above it.
            foreach (var shape in plan.Frozen)
                if (Math.Abs(shape.Weight) > SparseShapeFrame.InactiveWeight)
                    AddAtWeight(plan.Source, shape.Index, shape.Weight, result.Frozen, buffer);
            for (int i = 0; i < plan.Groups.Count; i++)
            {
                if (plan.Groups[i].ExactCopy || plan.Groups[i].Piecewise != null) continue;
                foreach (var shape in plan.Groups[i].Inputs)
                    AddAtWeight(plan.Source, shape.Index, plan.Groups[i].Animation.FullDeltaFromZero ? 100 : shape.Weight,
                        result.Groups[i], buffer);
            }
            if (plan.Effects != null)
            {
                // Groups whose weighted deltas cancel have no output. Feed
                // their removed bindings into the same downstream
                // dependency analysis as ineffective source shapes.
                var retained = new List<ShapeDelta>();
                int index = 0;
                foreach (var group in plan.Groups.ToArray())
                {
                    var delta = result.Groups[index++];
                    if (group.ExactCopy || removeIneffectiveGroup?.Invoke(group) == false ||
                        (group.Piecewise != null ? group.Piecewise.Any(frame => frame.HasEffect(plan.Effects, buffer))
                            : plan.Effects.HasEffect(delta))) retained.Add(delta);
                    else
                    {
                        plan.Ineffective.AddRange(group.Inputs);
                        plan.Groups.Remove(group);
                    }
                }
                result.Groups = retained.ToArray();
            }
            return result;
        }

        internal static void AddAtWeight(Mesh mesh, int shape, float weight, ShapeDelta destination, ShapeDelta buffer)
        {
            if (weight == 0) return;
            int count = mesh.GetBlendShapeFrameCount(shape);
            // Unity has an implicit zero frame when no explicit frame exists at zero.
            var frames = new List<(float weight, int index)> { (0, -1) };
            for (int i = 0; i < count; i++)
            {
                float frameWeight = mesh.GetBlendShapeFrameWeight(shape, i);
                if (frameWeight == 0) frames.RemoveAll(x => x.index == -1);
                frames.Add((frameWeight, i));
            }
            frames.Sort((a, b) => a.weight.CompareTo(b.weight));
            if (frames.Count < 2) throw new InvalidOperationException("A blendshape has no usable frame range.");
            // Legacy clamping uses the channel's own extrema, including its
            // implicit zero. Match the player both in static baking and when
            // interpolating a missing frame during mesh assembly.
            // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/PlayerSettings-legacyClampBlendShapeWeights.html
            float min = frames[0].weight, max = frames[frames.Count - 1].weight;
            if ((weight < min || weight > max) && UnityEditor.PlayerSettings.legacyClampBlendShapeWeights)
            {
                weight = Mathf.Clamp(weight, min, max);
                if (weight == 0) return;
            }
            // Without clamping, Unity drops the preceding frame above the last frame,
            // but still uses its weight as the lower end of the extrapolation range.
            // This differs from extrapolating the final interpolation segment.
            if (weight > frames[frames.Count - 1].weight)
            {
                var last = frames[frames.Count - 1]; var previous = frames[frames.Count - 2];
                buffer.Read(mesh, shape, last.index);
                destination.Add(buffer, (weight - previous.weight) / (last.weight - previous.weight));
                return;
            }
            int right = 1;
            while (right < frames.Count - 1 && weight > frames[right].weight) right++;
            var a = frames[right - 1]; var b = frames[right];
            float t = (weight - a.weight) / (b.weight - a.weight);
            if (a.index >= 0) { buffer.Read(mesh, shape, a.index); destination.Add(buffer, 1 - t); }
            if (b.index >= 0) { buffer.Read(mesh, shape, b.index); destination.Add(buffer, t); }
        }

        internal static Mesh Generate(OptimizationPlan plan, DeformationRecipe recipe)
        {
            var mesh = UnityEngine.Object.Instantiate(plan.Source);
            mesh.name = plan.Source.name + " (BlendShapes Optimized)";
            try
            {
                // Removing zero-weight/ineffective channels needs no base-vertex
                // arithmetic. Preserve the clone's exact buffer layout and bits,
                // including signed zero and packed native attributes.
                Vector3[] vertices = null;
                if (plan.Frozen.Any(shape => shape.Weight != 0))
                {
                    vertices = mesh.vertices; var normals = mesh.normals; var tangents = mesh.tangents;
                    for (int i = 0; i < vertices.Length; i++)
                    {
                        vertices[i] += recipe.Frozen.Vertices[i];
                        if (normals.Length == vertices.Length) normals[i] += recipe.Frozen.Normals[i];
                        if (tangents.Length == vertices.Length)
                        {
                            var delta = recipe.Frozen.Tangents[i];
                            tangents[i] += new Vector4(delta.x, delta.y, delta.z, 0);
                        }
                    }
                    mesh.vertices = vertices;
                    if (normals.Length != 0) mesh.normals = normals;
                    if (tangents.Length != 0) mesh.tangents = tangents;
                }
                // Rebuild the actual frame buffers: removing only serialized channel records leaves dead vertex data.
                mesh.ClearBlendShapes();
                var removed = new HashSet<int>(plan.Removed.Select(s => s.Index));
                var buffer = new ShapeDelta(mesh.vertexCount);
                var poses = plan.Poses.Where(p => p.Frame != null).ToDictionary(p => p.Name, p => p.Frame);
                void WriteGroup(int index)
                {
                    var group = plan.Groups[index];
                    if (poses.TryGetValue(group.Name, out var pose))
                    {
                        pose.WriteTo(mesh, group.Name, buffer);
                        return;
                    }
                    if (group.Piecewise != null)
                    {
                        foreach (var frame in group.Piecewise) frame.WriteTo(mesh, group.Name, buffer);
                        return;
                    }
                    var delta = recipe.Groups[index];
                    mesh.AddBlendShapeFrame(group.Name, 100, delta.Vertices, delta.Normals, delta.Tangents);
                }
                var replacements = new Dictionary<int, int>();
                for (int i = 0; i < plan.Groups.Count; i++)
                    if (plan.Groups[i].SourceSlot >= 0) replacements.Add(plan.Groups[i].SourceSlot, i);
                var union = plan.OrderedSources == null ? null : new ShapeDelta(mesh.vertexCount);
                for (int slot = 0; slot < plan.Source.blendShapeCount; slot++)
                {
                    int shape = plan.OrderedSources?[slot] ?? slot;
                    if (replacements.TryGetValue(shape, out int index))
                    {
                        var group = plan.Groups[index];
                        if (!group.ExactCopy)
                        {
                            WriteGroup(index);
                            continue;
                        }
                        union.Read(plan.Source, shape, 0);
                        foreach (var input in group.Inputs)
                        {
                            if (input.Index == shape) continue;
                            buffer.Read(plan.Source, input.Index, 0);
                            for (int v = 0; v < buffer.Vertices.Length; v++)
                            {
                                if (!buffer.Affects(v)) continue;
                                union.Vertices[v] = buffer.Vertices[v];
                                union.Normals[v] = buffer.Normals[v];
                                union.Tangents[v] = buffer.Tangents[v];
                            }
                        }
                        mesh.AddBlendShapeFrame(group.Name, 100, union.Vertices, union.Normals, union.Tangents);
                    }
                    if (removed.Contains(shape)) continue;
                    if (poses.TryGetValue(plan.Source.GetBlendShapeName(shape), out var replacement))
                    {
                        replacement.WriteTo(mesh, plan.Source.GetBlendShapeName(shape), buffer);
                        continue;
                    }
                    for (int frame = 0; frame < plan.Source.GetBlendShapeFrameCount(shape); frame++)
                    {
                        buffer.Read(plan.Source, shape, frame);
                        mesh.AddBlendShapeFrame(plan.Source.GetBlendShapeName(shape),
                            plan.Source.GetBlendShapeFrameWeight(shape, frame), buffer.Vertices, buffer.Normals, buffer.Tangents);
                    }
                }
                for (int i = 0; i < plan.Groups.Count; i++)
                {
                    if (plan.Groups[i].SourceSlot >= 0) continue;
                    WriteGroup(i);
                }
                if (vertices != null)
                {
                    var bounds = plan.Source.bounds;
                    foreach (var vertex in vertices) bounds.Encapsulate(vertex);
                    mesh.bounds = bounds;
                }
                return mesh;
            }
            catch { UnityEngine.Object.DestroyImmediate(mesh); throw; }
        }

        internal static void Apply(OptimizationPlan plan, Mesh output)
        {
            var defaults = new Dictionary<string, float>(StringComparer.Ordinal);
            for (int i = 0; i < plan.Source.blendShapeCount; i++)
                defaults[plan.Source.GetBlendShapeName(i)] = plan.Renderer.GetBlendShapeWeight(i);
            foreach (var group in plan.Groups) defaults[group.Name] = group.DefaultWeight;
            foreach (var pose in plan.Poses) defaults[pose.Name] = pose.DefaultWeight;
            var bounds = plan.Renderer.localBounds;
            plan.Renderer.sharedMesh = output;
            // Assigning a rewritten mesh must not change the fixed AABB used by
            // visibility-dependent Animator evaluation. Dynamic bounds remain
            // engine-owned; callers separately protect their deformed inputs.
            if (!plan.Renderer.updateWhenOffscreen &&
                (!plan.Renderer.localBounds.center.Equals(bounds.center) ||
                 !plan.Renderer.localBounds.extents.Equals(bounds.extents)))
                plan.Renderer.localBounds = bounds;
            for (int i = 0; i < output.blendShapeCount; i++)
                plan.Renderer.SetBlendShapeWeight(i, defaults[output.GetBlendShapeName(i)]);
        }
    }
}
