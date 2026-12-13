using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    internal static class ContactFaces
    {
        private const float MinimumAreaRatio = .2f;

        // Compare the two shapes before skinning. Moving a joint, rotating the
        // renderer or scaling the avatar must not change the classification.
        internal static int[] Select(SkinnedMeshRenderer renderer, Vector3[] rest, int[] triangles,
                                     out List<int> skipped)
        {
            skipped = null;
            var mesh = renderer.sharedMesh;
            if (mesh.blendShapeCount == 0)
                return triangles;

            var weights = new float[mesh.blendShapeCount];
            for (int i = 0; i < weights.Length; i++)
                weights[i] = renderer.GetBlendShapeWeight(i);
            var restNormals = mesh.normals;
            var points = rest;
            var normals = restNormals;
            var tangents = Array.Empty<Vector4>();
            SkinnedSurface.ApplyShapePose(mesh, weights, ref points, ref normals, ref tangents);
            if (ReferenceEquals(rest, points))
                return triangles;

            for (int i = 0; i < triangles.Length; i += 3)
            {
                int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                var before = Vector3.Cross(rest[b] - rest[a], rest[c] - rest[a]);
                var after = Vector3.Cross(points[b] - points[a], points[c] - points[a]);
                if (after.sqrMagnitude < before.sqrMagnitude * (MinimumAreaRatio * MinimumAreaRatio) ||
                    Reversed(a, b, c, before, after))
                    (skipped ??= new List<int>()).Add(i);
            }
            if (skipped == null)
                return triangles;

            // Preserve source order and keep face IDs dense for field queries.
            var selected = new int[triangles.Length - 3 * skipped.Count];
            int start = 0, written = 0;
            foreach (int offset in skipped)
            {
                if (start < offset)
                    Array.Copy(triangles, start, selected, written, offset - start);
                written += offset - start;
                start = offset + 3;
            }
            if (start < triangles.Length)
                Array.Copy(triangles, start, selected, written, triangles.Length - start);
            return selected;

            bool Reversed(int a, int b, int c, Vector3 before, Vector3 after)
            {
                if (Vector3.Dot(before, after) >= 0)
                    return false;
                // The authored normals may rotate with a legitimate shape.
                // Require a winding change relative to them when available.
                if (restNormals.Length != rest.Length)
                    return true;
                float initial = Vector3.Dot(before, restNormals[a] + restNormals[b] + restNormals[c]);
                float current = Vector3.Dot(after, normals[a] + normals[b] + normals[c]);
                return initial == 0 || current == 0 || (initial < 0) != (current < 0);
            }
        }
    }
}
