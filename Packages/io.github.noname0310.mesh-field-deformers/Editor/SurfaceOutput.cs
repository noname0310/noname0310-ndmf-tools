using System;
using UnityEngine;
using Object = UnityEngine.Object;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    // Bounds the sum of omitted terms even if all their controls reach 100%
    // together. Measure distance in world space and direction deltas in mesh
    // space. A rejected frame must not spend any part of the budget.
    internal sealed class ContactCorrectionBudget
    {
        private const float DirectionLimit = .01745f;
        private Vector2[] spent;
        internal int Omitted { get; private set; }
        internal float MaxSpentMm { get; private set; }

        internal bool TryOmit(Vector3[] world, Vector3[] normals, Vector3[] tangents, float toleranceMm)
        {
            if (!(toleranceMm > 0) || !float.IsFinite(toleranceMm))
                return false;
            spent ??= new Vector2[world.Length];
            Vector2 Cost(int i) => new Vector2(world[i].magnitude * 1000,
                Mathf.Sqrt(Mathf.Max(normals[i].sqrMagnitude, tangents[i].sqrMagnitude)));
            for (int i = 0; i < world.Length; i++)
            {
                var total = spent[i] + Cost(i);
                if (!(total.x <= toleranceMm && total.y <= DirectionLimit))
                    return false;
            }
            for (int i = 0; i < world.Length; i++)
            {
                spent[i] += Cost(i);
                MaxSpentMm = Mathf.Max(MaxSpentMm, spent[i].x);
            }
            Omitted++;
            return true;
        }
    }

    // A short-lived transaction on a build clone or preview proxy. Geometry and poses
    // are evaluated before writing any correction to the mesh.
    internal sealed class SurfaceOutput
    {
        internal readonly SMR Original, Renderer;
        internal readonly Mesh Source;
        internal Transform[] HiddenPalette;
        internal Transform[] SkinAliases;
        internal ContactSkin Skin;
        internal PullRelease Release;
        internal bool DrivesFollowers;
        private Mesh retained;
        internal Mesh PreviewSource => retained != null ? retained : Source;
        internal Mesh Result, Draft;
        internal bool Heatmap;
        internal Bounds Bounds;
        private readonly Bounds initialBounds;
        private readonly float[] weights;
        private Mesh subdividedInput;
        private Matrix4x4[] inverse;
        private ContactShading shading;
        internal float ShadingRadius;
        internal Vector3[] ShadingMetric;
        private float maxOffset;
        internal readonly ContactCorrectionBudget CorrectionBudget = new();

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
            if (Renderer != null)
            {
                Bind(Renderer, Source);
                Renderer.localBounds = initialBounds;
            }
            Dispose();
        }

        internal void ApplyPose(Mesh mesh, ref Vector3[] p, ref Vector3[] n, ref Vector4[] t) =>
            SkinnedSurface.ApplyShapePose(mesh, weights, ref p, ref n, ref t);

        internal Matrix4x4[] DraftInverse(Vector3[] axis)
        {
            try
            {
                return inverse = SkinnedSurface.InverseSkinning(Renderer, axis, inverse);
            }
            catch (InvalidOperationException)
            {
                // An unused singular bone must not invalidate an otherwise valid
                // exact pose. Keep this draft stationary when it cannot be inverted.
                return null;
            }
        }

        internal void LocalizeAxes(Vector3[] axis)
        {
            if (DraftInverse(axis) == null)
            {
                Array.Clear(axis, 0, axis.Length);
                return;
            }
            for (int i = 0; i < axis.Length; i++)
                axis[i] = inverse[i].MultiplyVector(axis[i]);
        }

        // The upstream filter can destroy its private input as soon as the
        // old pipeline is retired. Drafts and vertex streams still need it.
        internal void RetainPreviewSource()
        {
            if (Source == Original.sharedMesh)
                return;
            retained = Object.Instantiate(Source);
            retained.hideFlags = HideFlags.HideAndDontSave;
        }

        internal void Dispose()
        {
            if (retained != null)
                Object.DestroyImmediate(retained);
            retained = null;
            if (Result != null)
                Object.DestroyImmediate(Result);
            Result = null;
            ReleaseInput();
        }

        private void ReleaseInput()
        {
            if (subdividedInput != null)
                Object.DestroyImmediate(subdividedInput);
            subdividedInput = null;
        }

        internal void EnsureCopy()
        {
            if (Result != null)
                return;
            var mesh = Object.Instantiate(Source);
            mesh.name = Source.name + " (Contact)";
            Replace(mesh);
        }

        // Corrections that share one output weight can be combined before
        // writing the mesh. Rotate shading per term first: normal rotation is
        // nonlinear even when the displacement itself is additive.
        internal sealed class Frame
        {
            internal readonly Vector3[] Positions, Normals, Tangents;

            internal Frame(Vector3[] positions, Vector3[] normals, Vector3[] tangents) =>
                (Positions, Normals, Tangents) = (positions, normals, tangents);

            internal void Add(Frame other)
            {
                for (int i = 0; i < Positions.Length; i++)
                {
                    Positions[i] += other.Positions[i];
                    Normals[i] += other.Normals[i];
                    Tangents[i] += other.Tangents[i];
                }
            }

            private bool Changed(int i) => !Positions[i].Equals(Vector3.zero) ||
                                           !Normals[i].Equals(Vector3.zero) || !Tangents[i].Equals(Vector3.zero);

            internal bool Empty()
            {
                for (int i = 0; i < Positions.Length; i++)
                    if (Changed(i))
                        return false;
                return true;
            }

            // Unity requires all frames of one shape to be appended consecutively.
            // Keep only affected vertices while the other masks are being solved.
            internal readonly struct Sample
            {
                private readonly Frame data;
                private readonly int[] indices;
                internal bool IsEmpty => data == null;

                internal Sample(Frame source)
                {
                    int n = 0;
                    for (int i = 0; i < source.Positions.Length; i++)
                        if (source.Changed(i))
                            n++;
                    indices = null;
                    data = n == 0 ? null : source;
                    if (n == 0 || n >= source.Positions.Length * .85f)
                        return;
                    data = Blank(n);
                    indices = new int[n];
                    for (int i = 0, j = 0; i < source.Positions.Length; i++)
                    {
                        if (!source.Changed(i))
                            continue;
                        indices[j] = i;
                        data.Positions[j] = source.Positions[i];
                        data.Normals[j] = source.Normals[i];
                        data.Tangents[j++] = source.Tangents[i];
                    }
                }

                internal Frame Expand(ref Frame scratch, int count)
                {
                    if (indices == null && data != null)
                        return data;
                    if (scratch == null || scratch.Positions.Length != count)
                        scratch = Blank(count);
                    else
                    {
                        Array.Clear(scratch.Positions, 0, count);
                        Array.Clear(scratch.Normals, 0, count);
                        Array.Clear(scratch.Tangents, 0, count);
                    }
                    if (indices != null)
                        for (int j = 0; j < indices.Length; j++)
                        {
                            int i = indices[j];
                            scratch.Positions[i] = data.Positions[j];
                            scratch.Normals[i] = data.Normals[j];
                            scratch.Tangents[i] = data.Tangents[j];
                        }
                    return scratch;
                }

                private static Frame Blank(int n) => new Frame(new Vector3[n], new Vector3[n], new Vector3[n]);
            }
        }

        internal bool Write(Vector3[] world, string key)
        {
            var frame = PrepareFrame(world, key != null);
            if (frame == null)
                return false;
            CommitFrame(frame, key);
            return true;
        }

        // All mask terms for a sampled pose use the same authored surface.
        // The batch discards this snapshot before restoring any driver weights.
        internal sealed class ShadingPose
        {
            internal Vector3[] Points, Normals;
            internal Vector4[] Tangents;
        }

        internal Frame PrepareFrame(Vector3[] world, bool defer, float toleranceMm = 0, ShadingPose sample = null)
        {
            float peak = 0;
            for (int i = 0; i < world.Length; i++)
                peak = Mathf.Max(peak, world[i].sqrMagnitude);
            if (peak < 1e-14f)
                return null;
            if (!SurfaceNormalField.Finite(peak))
                throw new InvalidOperationException("Invalid contact displacement on " + Original.name);
            // Never bind or append a corrective frame to the mesh still used by BakeMesh.
            // A rebind can change skinned positions within the current frame, even when
            // the new shape has zero weight. Keep the input stable across all samples.
            if (defer && (Result == null || Result == Renderer.sharedMesh))
            {
                var input = Renderer.sharedMesh;
                var copy = Object.Instantiate(input);
                copy.name = Result == null ? input.name + " (Contact)" : input.name;
                subdividedInput = Result;
                Result = copy;
            }
            sample ??= new ShadingPose();
            float[] pose = null;
            if (sample.Points == null)
            {
                // EnsureCopy can bind a replacement and reset the renderer.
                pose = new float[weights.Length];
                for (int i = 0; i < pose.Length; i++)
                    pose[i] = Renderer.GetBlendShapeWeight(i);
            }
            EnsureCopy();
            inverse = SkinnedSurface.InverseSkinning(Renderer, world, inverse);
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
            if (sample.Points == null)
            {
                sample.Points = Result.vertices;
                sample.Normals = Result.normals;
                sample.Tangents = Result.tangents;
                if (sample.Normals.Length != 0 || sample.Tangents.Length != 0)
                {
                    shading ??= new ContactShading(Result, sample.Points, sample.Normals, ShadingMetric);
                    SkinnedSurface.ApplyShapePose(Result, pose, ref sample.Points, ref sample.Normals, ref sample.Tangents);
                }
            }
            if (sample.Normals.Length != 0 || sample.Tangents.Length != 0)
                shading.Rotate(sample.Points, delta, sample.Normals, sample.Tangents, dn, dt, ShadingRadius);
            if (toleranceMm > 0 && peak <= toleranceMm * toleranceMm * 1e-6f &&
                CorrectionBudget.TryOmit(world, dn, dt, toleranceMm))
                return null;
            maxOffset += Mathf.Sqrt(peak);
            return new Frame(delta, dn, dt);
        }

        internal void CommitFrame(Frame frame, string key, float weight = 100)
        {
            var delta = frame.Positions;
            var dn = frame.Normals;
            var dt = frame.Tangents;
            if (key == null)
            {
                var vertices = Result.vertices;
                var normals = Result.normals;
                var tangents = Result.tangents;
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
                Result.AddBlendShapeFrame(key, weight, delta, dn, dt);
        }

        internal void Finish()
        {
            if (Result == null)
                return;
            if (Result != Renderer.sharedMesh)
                Bind(Renderer, Result);
            ReleaseInput();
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
