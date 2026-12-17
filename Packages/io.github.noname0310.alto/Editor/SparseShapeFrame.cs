using System;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    // Store only the affected rows while validating potential replacements.
    // Keeping every dense frame of a large skin alive can dwarf the final mesh.
    internal sealed class SparseShapeFrame
    {
        // Unity 2022.3 skips a channel with an absolute weight at or below
        // this value before evaluating its frame interpolation.
        internal const double InactiveWeight = 0.0001;

        private readonly struct Row
        {
            internal readonly int Index;
            internal readonly Vector3 Vertex, Normal, Tangent;
            internal Row(ShapeDelta delta, int vertex)
            {
                Index = vertex;
                Vertex = delta.Vertices[vertex];
                Normal = delta.Normals[vertex];
                Tangent = delta.Tangents[vertex];
            }
        }

        private readonly Row[] rows;
        internal readonly float Weight;
        internal int Count => rows.Length;

        private SparseShapeFrame(float weight, Row[] rows)
        {
            Weight = weight;
            this.rows = rows;
        }

        // AddBlendShapeFrame can silently omit a row whose three vectors
        // are all small. Interpolating a valid authored frame at a new knot
        // can create exactly these rows. Let the target Unity version decide
        // which rows survive rather than guessing its sparsity threshold.
        internal sealed class StorageProbe : IDisposable
        {
            private Mesh mesh;
            internal bool Preserves(SparseShapeFrame frame, ShapeDelta workspace)
            {
                if (frame.Count == 0) return true;
                if (mesh == null)
                    mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, vertices = new Vector3[workspace.Vertices.Length] };
                mesh.ClearBlendShapes();
                mesh.AddBlendShapeFrame("Probe", frame.Weight, workspace.Vertices, workspace.Normals, workspace.Tangents);
                workspace.Clear();
                workspace.Read(mesh, 0, 0);
                foreach (var row in frame.rows)
                {
                    if (!row.Vertex.Equals(workspace.Vertices[row.Index]) ||
                        !row.Normal.Equals(workspace.Normals[row.Index]) ||
                        !row.Tangent.Equals(workspace.Tangents[row.Index])) return false;
                }
                return true;
            }

            public void Dispose()
            {
                if (mesh != null) UnityEngine.Object.DestroyImmediate(mesh);
            }
        }

        internal static SparseShapeFrame Capture(float weight, ShapeDelta source, int budget)
        {
            int count = 0;
            for (int v = 0; v < source.Vertices.Length; v++)
            {
                if (!source.Affects(v)) continue;
                if (++count > budget || !Finite(source.Vertices[v]) || !Finite(source.Normals[v]) ||
                    !Finite(source.Tangents[v])) return null;
            }
            var rows = new Row[count];
            int index = 0;
            for (int v = 0; v < source.Vertices.Length; v++)
                if (source.Affects(v)) rows[index++] = new Row(source, v);
            return new SparseShapeFrame(weight, rows);
        }

        private static bool Finite(Vector3 value) => AnimationUsage.Finite(value.x) &&
            AnimationUsage.Finite(value.y) && AnimationUsage.Finite(value.z);

        internal void AddTo(ShapeDelta destination, float scale = 1)
        {
            if (scale == 0) return;
            foreach (var row in rows)
            {
                destination.Vertices[row.Index] += row.Vertex * scale;
                destination.Normals[row.Index] += row.Normal * scale;
                destination.Tangents[row.Index] += row.Tangent * scale;
            }
        }

        internal void WriteTo(Mesh mesh, string name, ShapeDelta buffer)
        {
            buffer.Clear();
            AddTo(buffer);
            mesh.AddBlendShapeFrame(name, Weight, buffer.Vertices, buffer.Normals, buffer.Tangents);
        }

        internal bool HasEffect(BlendShapeEffectAnalysis analysis, ShapeDelta buffer)
        {
            buffer.Clear();
            AddTo(buffer);
            return analysis.HasEffect(buffer);
        }
    }
}
