using System;
using System.Collections.Generic;
using UnityEngine;
using nadena.dev.ndmf.preview;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Editor
{
    internal readonly struct OffsetRequest
    {
        internal readonly SkinnedMeshRenderer Clothing, Body;
        internal readonly float Offset, MaxDistance;

        internal readonly NormalFieldOffset Options;
        internal readonly ComputeContext Preview;
        internal bool HasEffect =>
            Offset != 0 || (Options != null && Options.OffsetEdges && Options.ExtraEdgeOffset != 0);

        internal OffsetRequest(SkinnedMeshRenderer clothing, SkinnedMeshRenderer body, float offset, float maxDistance,
                               NormalFieldOffset options = null, ComputeContext preview = null)
        {
            Clothing = clothing;
            Body = body;
            Offset = offset;
            MaxDistance = maxDistance;
            Options = options;
            Preview = preview;
        }
    }

    internal sealed class OffsetResult : IDisposable
    {
        internal SkinnedMeshRenderer Renderer;
        internal Mesh Source, Mesh;
        internal Bounds LocalBounds;
        internal int MovedVertices;

        internal void Apply()
        {
            Renderer.sharedMesh = Mesh;
            Renderer.localBounds = LocalBounds;
        }

        public void Dispose()
        {
            if (Mesh != null)
                Object.DestroyImmediate(Mesh);
        }
    }

    // The closest point search is independent of the amount of offset,
    // edge profile and masks. Keep the samples immutable across preview nodes.
    internal sealed class OffsetSamples
    {
        internal readonly Vector3[] Normals;
        internal readonly float[] Distances;
        internal readonly float MaxDistance;

        internal OffsetSamples(SurfaceNormalField field, Vector3[] points, float maxDistance)
        {
            MaxDistance = maxDistance;
            var normals = Normals = new Vector3[points.Length];
            var distances = Distances = new float[points.Length];
            SurfaceWork.For(points.Length, (_, start, end) =>
            {
                for (int i = start; i < end; i++)
                    if (!field.Sample(points[i], maxDistance, out normals[i], out distances[i]))
                        distances[i] = -1;
            });
        }
    }

    internal static class NormalFieldProcessor
    {
        internal static string Validate(OffsetRequest request)
        {
            if (request.Clothing == null || request.Clothing.sharedMesh == null)
                return "Add Normal Field Offset to the clothing's Skinned Mesh Renderer with a mesh assigned.";
            if (request.Body == null || request.Body.sharedMesh == null)
                return "Assign the avatar's body Skinned Mesh Renderer to Target Body.";
            if (request.Body == request.Clothing)
                return "Target Body must be a different renderer from the clothing.";
            if (!SurfaceNormalField.Finite(request.Offset) || !SurfaceNormalField.Finite(request.MaxDistance) ||
                request.MaxDistance < 0)
                return "Offset must be finite, and Max Distance must be finite and non-negative.";
            if (request.Options != null && request.Options.OffsetEdges &&
                !SurfaceNormalField.Finite(request.Options.ExtraEdgeOffset))
                return "Edge offset must be finite.";
            return null;
        }

        /// <summary>Generate everything before assigning meshes, so body fields never depend on component
        /// order.</summary>
        internal static List<OffsetResult> Generate(IReadOnlyList<OffsetRequest> requests)
        {
            var fields = new Dictionary<SkinnedMeshRenderer, SurfaceNormalField>();
            var outputs = new List<OffsetResult>();
            try
            {
                foreach (var request in requests)
                {
                    var error = Validate(request);
                    if (error != null)
                        throw new InvalidOperationException("Normal Field Offset: " + error);
                    if (!request.HasEffect || fields.ContainsKey(request.Body))
                        continue;
                    fields.Add(request.Body, CreateField(request.Body));
                }
                foreach (var request in requests)
                {
                    if (!request.HasEffect || fields[request.Body] == null)
                        continue;
                    var plan = new OffsetPlan(request, null);
                    plan.Query.Sample(fields[request.Body]);
                    outputs.Add(Finish(plan));
                }
                return outputs;
            }
            catch
            {
                foreach (var output in outputs)
                    output.Dispose();
                throw;
            }
        }

        internal static SurfaceNormalField CreateField(SkinnedMeshRenderer body) =>
            CaptureField(body)?.Invoke();

        // Read Unity objects on the editor thread. The returned builder
        // closes over managed arrays only and may be run by a worker.
        internal static Func<SurfaceNormalField> CaptureField(SkinnedMeshRenderer body)
        {
            BakeWorld(body, out var positions, out var normals);
            var indices = new List<int>();
            var mesh = body.sharedMesh;
            for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
                if (mesh.GetTopology(submesh) == MeshTopology.Triangles)
                    indices.AddRange(mesh.GetTriangles(submesh));
            var triangles = indices.ToArray();
            if (!SurfaceNormalField.HasSurface(positions, triangles))
                return null;
            return () => new SurfaceNormalField(positions, normals, triangles);
        }

        internal static void BakeWorld(SkinnedMeshRenderer renderer, out Vector3[] positions,
                                       out Vector3[] normals) => SkinnedSurface.BakeWorld(renderer, out positions,
                                                                                          out normals);

        // Only this portion of a plan is handed to a background worker.
        internal sealed class Query
        {
            private readonly Vector3[] points;
            private readonly float limit;
            internal OffsetSamples Samples { get; private set; }

            internal Query(Vector3[] points, float limit, OffsetSamples previous)
            {
                this.points = points;
                this.limit = limit;
                Samples = previous;
            }

            internal void Sample(SurfaceNormalField field) =>
                Samples ??= new OffsetSamples(field, points, limit);
        }

        internal sealed class OffsetPlan
        {
            internal readonly OffsetRequest Request;
            internal readonly Query Query;
            internal readonly Vector3[] ClothingNormals;
            internal readonly ContactSurface Controls;

            internal OffsetPlan(OffsetRequest request, OffsetSamples previous)
            {
                Request = request;
                var renderer = request.Clothing;
                var options = request.Options;
                if (previous != null && (previous.MaxDistance != request.MaxDistance ||
                                         previous.Normals.Length != renderer.sharedMesh.vertexCount))
                    previous = null;

                Vector3[] points = null;
                if (options != null && (options.OffsetEdges || options.Masks.Count > 0 ||
                                        options.LimitToBones.Count > 0 || options.ProtectBones.Count > 0))
                {
                    var graph = new SurfaceGraph(renderer);
                    points = graph.P;
                    ClothingNormals = graph.N;
                    Controls = new ContactSurface(graph, options.GetComponent<SkinnedMeshRenderer>(), null, null,
                                                  false, request.Preview, options.Masks);
                    var weights = ContactRig.Influence(graph, options.LimitToBones, options.ProtectBones,
                                                       Controls.Original);
                    for (int i = 0; i < graph.Count; i++)
                        Controls.Pull[i] *= weights[i];
                }
                else if (previous == null || (options != null && options.ClothingNormalBlend > 0))
                    BakeWorld(renderer, out points, out ClothingNormals);

                Query = new Query(points, request.MaxDistance, previous);
            }
        }

        internal static OffsetResult Finish(OffsetPlan plan)
        {
            var request = plan.Request;
            var renderer = request.Clothing;
            var source = renderer.sharedMesh;
            var vertices = source.vertices;
            var options = request.Options;
            var controls = plan.Controls;
            var clothingNormals = plan.ClothingNormals;
            var samples = plan.Query.Samples;
            var normals = samples.Normals;
            var distances = samples.Distances;
            var deltas = new Vector3[vertices.Length];
            if (controls != null && options.OffsetEdges)
            {
                for (int i = 0; i < normals.Length; i++)
                    if (distances[i] >= 0)
                        controls.Direction[i] = normals[i];
                EdgeInfluence.Apply(controls,
                                    new EdgeProfile(options.HemWidthMm, options.EdgeFalloffMm, options.EdgeProfile,
                                                    options.BoundarySelection, options.SelectedLoops));
            }
            int moved = 0;
            for (int i = 0; i < vertices.Length; i++)
            {
                float distance = distances[i];
                if (distance < 0)
                    continue;
                var normal = normals[i];
                float strength =
                    request.MaxDistance > 0
                        ? 1f - Mathf.SmoothStep(
                                   0, 1, Mathf.InverseLerp(request.MaxDistance * 0.8f, request.MaxDistance, distance))
                        : 1f;
                float amount = request.Offset;
                if (options != null)
                {
                    if (options.CustomDistanceFalloff && request.MaxDistance > 0)
                        strength = Mathf.Clamp01(
                            options.DistanceProfile.Evaluate(Mathf.Clamp01(distance / request.MaxDistance)));
                    if (controls != null)
                    {
                        int r = controls.G.Rep[i];
                        strength *= controls.Pull[r] * (1 - controls.Pin[r]);
                        if (options.OffsetEdges)
                            amount += options.ExtraEdgeOffset * controls.Edge[r];
                    }
                    if (options.ClothingNormalBlend > 0)
                    {
                        var dir = controls == null ? clothingNormals[i] : clothingNormals[controls.G.Rep[i]];
                        if (Vector3.Dot(dir, normal) < 0)
                            dir = -dir;
                        normal = Vector3.Lerp(normal, dir, options.ClothingNormalBlend).normalized;
                    }
                }
                if (strength == 0 || amount == 0)
                    continue;
                deltas[i] = normal * (amount * strength);
                moved++;
            }
            var inverseSkinning = SkinnedSurface.InverseSkinning(renderer, deltas);
            for (int i = 0; i < vertices.Length; i++)
            {
                if (deltas[i].Equals(Vector3.zero))
                    continue;
                var displacement = inverseSkinning[i].MultiplyVector(deltas[i]);
                if (!SurfaceNormalField.Finite(displacement))
                    throw new InvalidOperationException(
                        $"Normal Field Offset: invalid skinning at vertex {i} of '{renderer.name}'.");
                vertices[i] += displacement;
            }

            // Clone preserves all submeshes, UV sets, authored normals/tangents, blendshape frames,
            // bindposes and variable-count bone weights. Only base positions change; shape deltas stay relative.
            var output = Object.Instantiate(source);
            try
            {
                output.name = source.name + " (Normal Field Offset)";
                output.vertices = vertices;
                output.RecalculateBounds();
                var meshBounds = output.bounds;
                meshBounds.Encapsulate(source.bounds);
                output.bounds = meshBounds;

                // SMR bounds use the root bone's space. Keep existing animation bounds and expand them.
                var boundsSpace = renderer.rootBone != null ? renderer.rootBone : renderer.transform;
                var inverse = boundsSpace.worldToLocalMatrix;
                var expansion =
                    new Vector3(new Vector3(inverse.m00, inverse.m01, inverse.m02).magnitude,
                                new Vector3(inverse.m10, inverse.m11, inverse.m12).magnitude,
                                new Vector3(inverse.m20, inverse.m21, inverse.m22).magnitude) *
                    (2 * (Mathf.Abs(request.Offset) +
                          (options != null && options.OffsetEdges ? Mathf.Abs(options.ExtraEdgeOffset) : 0)));
                var bounds = renderer.localBounds;
                bounds.Expand(expansion);
                return new OffsetResult { Renderer = renderer, Source = source, Mesh = output, LocalBounds = bounds,
                                          MovedVertices = moved };
            }
            catch
            {
                Object.DestroyImmediate(output);
                throw;
            }
        }
    }
}
