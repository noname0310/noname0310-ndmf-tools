using System;
using UnityEngine;
using Object = UnityEngine.Object;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    // A short-lived transaction on a build clone or preview proxy. Geometry and poses
    // are evaluated before writing any correction to the mesh.
    internal sealed class SurfaceOutput
    {
        internal readonly SMR Original, Renderer;
        internal readonly Mesh Source;
        internal Mesh Result, Draft;
        internal bool Heatmap;
        internal Bounds Bounds;
        private readonly Bounds initialBounds;
        private readonly float[] weights;
        private Matrix4x4[] inverse;
        private ContactShading shading;
        internal float ShadingRadius;
        internal Vector3[] ShadingMetric;
        private float maxOffset;

        internal SurfaceOutput(SMR original, SMR renderer)
        {
            Original = original;
            Renderer = renderer;
            Source = renderer.sharedMesh;
            initialBounds = Bounds = renderer.localBounds;
            weights = new float[Source.blendShapeCount];
            for (int i = 0; i < weights.Length; i++)
                weights[i] = renderer.GetBlendShapeWeight(i);
        }

        internal void Bind(SMR target, Mesh mesh)
        {
            target.sharedMesh = mesh;
            for (int i = 0; i < weights.Length; i++)
                target.SetBlendShapeWeight(i, weights[i]);
        }

        internal void Replace(Mesh next)
        {
            if (next == null)
                return;
            var old = Result;
            Result = next;
            Bind(Renderer, next);
            inverse = null;
            shading = null;
            if (old != null)
                Object.DestroyImmediate(old);
        }

        internal void Restore()
        {
            Bind(Renderer, Source);
            Renderer.localBounds = initialBounds;
            Dispose();
        }

        internal void ApplyPose(Mesh mesh, ref Vector3[] p, ref Vector3[] n, ref Vector4[] t) =>
            SkinnedSurface.ApplyShapePose(mesh, weights, ref p, ref n, ref t);

        internal void LocalizeAxes(Vector3[] axis)
        {
            try
            {
                inverse = SkinnedSurface.InverseSkinning(Renderer, axis, inverse);
            }
            catch (InvalidOperationException)
            {
                // An unused singular bone must not invalidate an otherwise valid
                // exact pose. Keep this draft stationary when it cannot be inverted.
                Array.Clear(axis, 0, axis.Length);
                return;
            }
            for (int i = 0; i < axis.Length; i++)
                axis[i] = inverse[i].MultiplyVector(axis[i]);
        }

        internal void Dispose()
        {
            if (Result != null)
                Object.DestroyImmediate(Result);
            Result = null;
        }

        internal void EnsureCopy()
        {
            if (Result != null)
                return;
            var mesh = Object.Instantiate(Source);
            mesh.name = Source.name + " (Contact)";
            Replace(mesh);
        }

        internal bool Write(Vector3[] world, string key)
        {
            float peak = 0;
            for (int i = 0; i < world.Length; i++)
                peak = Mathf.Max(peak, world[i].sqrMagnitude);
            if (peak < 1e-14f)
                return false;
            if (!SurfaceNormalField.Finite(peak))
                throw new InvalidOperationException("Invalid contact displacement on " + Original.name);
            // A first write may replace the renderer mesh and restore its initial weights.
            // Capture the active driver sample first and ignore generated corrective shapes.
            var pose = new float[weights.Length];
            for (int i = 0; i < pose.Length; i++)
                pose[i] = Renderer.GetBlendShapeWeight(i);
            EnsureCopy();
            inverse = SkinnedSurface.InverseSkinning(Renderer, world, inverse);
            var vertices = Result.vertices;
            var normals = Result.normals;
            var tangents = Result.tangents;
            var delta = new Vector3[world.Length];
            var dn = new Vector3[delta.Length];
            var dt = new Vector3[delta.Length];
            for (int i = 0; i < delta.Length; i++)
            {
                if (world[i].Equals(Vector3.zero))
                    continue;
                delta[i] = inverse[i].MultiplyVector(world[i]);
                if (!SurfaceNormalField.Finite(delta[i]))
                    throw new InvalidOperationException("Invalid inverse skinning on " + Original.name);
            }
            if (normals.Length != 0 || tangents.Length != 0)
            {
                shading ??= new ContactShading(Result, vertices, normals, ShadingMetric);
                var points = vertices;
                var shadingNormals = normals;
                var shadingTangents = tangents;
                SkinnedSurface.ApplyShapePose(Result, pose, ref points, ref shadingNormals, ref shadingTangents);
                shading.Rotate(points, delta, shadingNormals, shadingTangents, dn, dt, ShadingRadius);
            }
            if (key == null)
            {
                for (int i = 0; i < delta.Length; i++)
                    if (!delta[i].Equals(Vector3.zero))
                        vertices[i] += delta[i];
                Result.vertices = vertices;
                for (int i = 0; i < normals.Length; i++)
                    if (!dn[i].Equals(Vector3.zero))
                        normals[i] += dn[i];
                for (int i = 0; i < tangents.Length; i++)
                    if (!dt[i].Equals(Vector3.zero))
                        tangents[i] += (Vector4)dt[i];
                if (normals.Length > 0)
                    Result.normals = normals;
                if (tangents.Length > 0)
                    Result.tangents = tangents;
            }
            else
                Result.AddBlendShapeFrame(key, 100, delta, dn, dt);
            maxOffset += Mathf.Sqrt(peak);
            return true;
        }

        internal void Finish()
        {
            if (Result == null)
                return;
            Result.RecalculateBounds();
            var bounds = Result.bounds;
            bounds.Encapsulate(Source.bounds);
            Result.bounds = bounds;
            var m = (Renderer.rootBone != null ? Renderer.rootBone : Renderer.transform).worldToLocalMatrix;
            var pad = new Vector3(((Vector3)m.GetRow(0)).magnitude, ((Vector3)m.GetRow(1)).magnitude,
                                  ((Vector3)m.GetRow(2)).magnitude);
            Bounds = initialBounds;
            Bounds.Expand(2 * maxOffset * pad);
            Renderer.localBounds = Bounds;
        }
    }
}
