using System.Collections.Generic;
using Unity.Burst;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Content at the boundary between projection and the numerical solve.
    // Names, gate numbers, clip bindings and skinning matrices are deliberately
    // absent: motion is in world space, before switch interactions or shading.
    internal sealed class ContactSolveKeys
    {
        private readonly ContactSolveInputs inputs;
        private Hash128 seed;
        private readonly Hash128[] inside, outside;
        private readonly Hash128[,] contacts;

        // Hash posed data and ordered constraints once, then compose the active subsets.
        internal ContactSolveKeys(ContactSolveInputs inputs)
        {
            this.inputs = inputs;
            var settings = inputs.Settings;
            var body = inputs.Bodies;
            var shells = inputs.Shells;
            bool layered = inputs.Layered;
            seed.Append(BurstCompiler.IsEnabled ? 1 : 0);
            seed.Append(layered ? 1 : 0);
            seed.Append(body.Length);
            seed.Append(shells.Length);
            inside = new Hash128[body.Length];
            outside = new Hash128[shells.Length];
            contacts = new Hash128[body.Length, shells.Length];

            var profilesById = new Dictionary<ContactDeformation, Hash128>();
            var samples = new Dictionary<ContactSurface, Hash128>();
            Hash128 Profile(ContactDeformation c)
            {
                if (!profilesById.TryGetValue(c, out var hash))
                {
                    // Two equal profiles can own distinct geodesic patches.
                    // Preserve the identity partition, never a Unity instance ID.
                    hash.Append(profilesById.Count);
                    AppendProfile(ref hash, c);
                    profilesById.Add(c, hash);
                }
                return hash;
            }

            Hash128 Sample(ContactSurface s)
            {
                if (!samples.TryGetValue(s, out var hash))
                {
                    var g = s.G;
                    Stream(ref hash, g.P);
                    if (g.Unfitted != null)
                    {
                        Stream(ref hash, g.Unfitted.P);
                        Stream(ref hash, g.FitDelta);
                        Stream(ref hash, g.FitDirection);
                    }
                    Stream(ref hash, g.N);
                    Stream(ref hash, g.Rep);
                    Stream(ref hash, g.ContactTriangles);
                    // Filtered faces still count at non-manifold joins when
                    // choosing a shared direction for a fold.
                    if (g.ContactTriangles != g.Faces)
                        Stream(ref hash, g.Faces);
                    Stream(ref hash, g.Area);
                    Stream(ref hash, s.Direction);
                    Stream(ref hash, s.Axis);
                    Stream(ref hash, s.Softness);
                    hash.Append(s.SoftnessScale);
                    Stream(ref hash, s.Pressure);
                    Stream(ref hash, s.Recovery);
                    Stream(ref hash, s.Pin);
                    if (s.IsInner)
                    {
                        g.Field?.AppendTraversal(ref hash);
                        Stream(ref hash, s.Branches);
                        Stream(ref hash, s.Weights);
                    }
                    samples.Add(s, hash);
                }
                return hash;
            }

            var main = Profile(settings);
            seed.Append(ref main);
            for (int i = 0; i < body.Length; i++)
            {
                var h = Sample(body[i]);
                if (layered)
                {
                    h.Append(inputs.Levels[i]);
                    if (inputs.Levels[i] > 0)
                    {
                        var layer = settings.AdditionalLayers[inputs.Levels[i] - 1];
                        h.Append(layer.GapMm);
                        h.Append(layer.PressureWeightFor(body[i].Original));
                        h.Append(layer.AttachmentFor(body[i].Original));
                        Stream(ref h, body[i].TrimSupport);
                        h.Append(layer.FixesInitialPenetration(body[i].Original) ? 1 : 0);
                    }
                }
                inside[i] = h;
            }
            for (int j = 0; j < outside.Length; j++)
            {
                var shell = shells[j];
                var h = Profile(inputs.Profiles[j]);
                bool release = layered && shell.Movable != null;
                h.Append(release ? 1 : 0);
                bool foldCheck = shell.Layer == 0 && inputs.Profiles[j].ResolvePenetration && shell.Weight > 0;
                h.Append(foldCheck ? 1 : 0);
                if (release || foldCheck)
                {
                    h.Append(shell.Weight);
                    Stream(ref h, shell.Faces);
                    Stream(ref h, shell.Fitted);
                    Stream(ref h, shell.Branches);
                }
                if (release)
                {
                    var moving = Sample(shell.Movable);
                    h.Append(ref moving);
                    Stream(ref h, shell.Delta);
                    Stream(ref h, shell.Pressure);
                    // Released garments reproject for the final residual check.
                    shell.Field?.AppendTraversal(ref h);
                }
                outside[j] = h;
                for (int i = 0; i < body.Length; i++)
                {
                    var set = inputs.Projected[i][j];
                    var source = Sample(set.Body);
                    if (release) Stream(ref source, set.Body.Branches);
                    Stream(ref source, set.Planes);
                    contacts[i, j] = source;
                }
            }
        }

        internal Hash128 ForMask(int mask)
        {
            var hash = seed;
            for (int j = 0; j < outside.Length; j++)
                if (inputs.HasShell(j, mask))
                {
                    hash.Append(j);
                    hash.Append(ref outside[j]);
                }
            hash.Append(-1);
            for (int i = 0; i < inside.Length; i++)
            {
                if (!inputs.HasBody(i, mask))
                    continue;
                hash.Append(i);
                hash.Append(ref inside[i]);
                for (int j = 0; j < outside.Length; j++)
                    if (inputs.HasShell(j, mask))
                        hash.Append(ref contacts[i, j]);
            }
            return hash;
        }

        private static void Stream<T>(ref Hash128 hash, T[] values) where T : unmanaged
        {
            hash.Append(values?.Length ?? -1);
            if (values != null && values.Length != 0)
                hash.Append(values);
        }

        // Earlier stages have already sampled masks, rig influences, fitting
        // and tessellation. Only settings still read by the solver belong here.
        private static void AppendProfile(ref Hash128 hash, ContactDeformation c)
        {
            hash.Append(c.InfluenceMm);
            hash.Append(c.InnerOffsetMm);
            hash.Append(c.ContactSmoothing);
            hash.Append(c.MaximumIndentMm);
            hash.Append(c.MaximumBulgeMm);
            hash.Append(c.ClearanceMm);
            hash.Append(c.CaptureMm);
            hash.Append(c.MaximumPullMm);
            hash.Append(c.PreventFoldovers ? 1 : 0);
            hash.Append(c.ResolvePenetration ? 1 : 0);
            hash.Append(c.VolumeRecovery);
            hash.Append((int)c.RecoveryMode);
            hash.Append(c.DirectionBias);
            var direction = c.Direction == null ? Vector3.zero : c.Direction.forward;
            hash.Append(ref direction);
            var curve = c.RecoveryProfile;
            hash.Append(curve == null ? -1 : (int)curve.preWrapMode);
            if (curve == null) return;
            hash.Append((int)curve.postWrapMode);
            Stream(ref hash, curve.keys);
        }
    }
}
