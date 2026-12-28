using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    internal sealed class GarmentFit
    {
        internal readonly ContactSurface PreviewSurface, Movable;
        internal readonly int[] Faces;
        internal readonly Vector3[] Direction;
        internal readonly Vector3[] Delta, Fitted;
        internal readonly float[] Pressure;
        internal readonly ContactBranch[] Branches;
        internal readonly int[] SharedForks;
        internal readonly SurfaceNormalField Field;
        internal readonly int Group;
        internal readonly int Layer;
        internal readonly bool Reused;
        internal readonly float LayerGapMm, InnerTargetMm;
        internal readonly float Weight;

        // One baseline per garment/profile within a synchronous batch. This
        // never owns a preview or crosses a change of the garment topology.
        // Test the actual fit inputs after sampling *all* supporting layers.
        internal sealed class Reference
        {
            internal readonly ContactSurface Source;
            private readonly ContactDeformation profile;
            private GarmentFit result;
            private float[] edge, gap, valid, target;

            internal Reference(ContactSurface source, ContactDeformation profile)
            {
                Source = source;
                this.profile = profile;
            }

            internal bool Owns(ContactSurface surface, ContactDeformation settings) =>
                profile == settings && surface.G == Source.G && surface.Pin == Source.Pin &&
                surface.Pressure == Source.Pressure && surface.Pull == Source.Pull;

            private static bool Same<T>(T[] a, T[] b) where T : struct =>
                MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(b.AsSpan()));

            internal GarmentFit Match(ContactSurface surface, float[] distance, float[] validity, float[] offset)
            {
                if (result == null || !Same(gap, distance) || !Same(valid, validity) ||
                    !Same(target, offset) || !Same(result.Direction, surface.Direction) || !Same(edge, surface.Edge))
                    return null;
                return result;
            }

            internal void Store(ContactSurface surface, float[] distance, float[] validity, float[] offset,
                                GarmentFit fit)
            {
                if (result != null) return;
                edge = surface.Edge;
                gap = distance;
                valid = validity;
                target = offset;
                result = fit;
            }
        }

        // Refit the same contact faces and material weights after relaxing a pull.
        internal GarmentFit(GarmentFit original, Vector3[] motion)
        {
            var g = original.Movable.G;
            Faces = original.Faces;
            Direction = original.Direction;
            Weight = original.Weight;
            Pressure = original.Pressure;
            Branches = original.Branches;
            SharedForks = original.SharedForks;
            Delta = motion;
            Fitted = new Vector3[motion.Length];
            for (int i = 0; i < motion.Length; i++)
                Fitted[i] = g.P[i] + motion[i];
            if (SurfaceNormalField.HasSurface(Fitted, Faces))
                Field = original.Field.Refit(Fitted, g.N, Faces);
        }

        internal GarmentFit(ContactSurface source)
        {
            // Initial crossings are measured on the authored pose. The fit
            // enters the constraint only after identifying a real crossing.
            var original = source.G.Unfitted ?? source.G;
            Faces = original.ContactTriangles;
            Direction = source.Direction;
            Fitted = original.P;
            Delta = source.G.FitDelta;
            Weight = 1;
            Field = original.Field;
        }

        // A temporary collision surface during a coupled solve. It never
        // emits a garment correction or changes the authored topology.
        internal GarmentFit(ContactSurface surface, Vector3[] points, SurfaceNormalField previous)
        {
            Faces = surface.G.ContactTriangles;
            Direction = surface.Direction;
            Fitted = points;
            Weight = 1;
            if (SurfaceNormalField.HasSurface(points, Faces))
                Field = previous.Refit(points, surface.G.N, Faces);
        }

        internal GarmentFit(ContactSurface s, ContactSurface[] inside, ContactDeformation c, int group,
                            SurfaceNormalField previous = null, List<ContactEdge> selected = null)
            : this(s, inside, c, group, previous, selected, null, null)
        {
        }

        internal GarmentFit(ContactSurface s, ContactSurface[] inside, ContactDeformation c, int group,
                            SurfaceNormalField previous, List<ContactEdge> selected, ContactDragPreview drag,
                            SurfaceOutput o, Reference reference = null)
        {
            if (c.Visualization != ContactPreview.Deformed || c.AdaptSkinWeights || o?.DrivesFollowers == true)
                PreviewSurface = s;
            Layer = c.LayerOf(s.Original);
            if (Layer > 0)
                LayerGapMm = c.GetFitGapMm(s.Original);
            Faces = Layer == 0 ? s.G.Faces : s.G.ContactTriangles;
            Direction = s.Direction;
            Group = group;
            Weight = c.GetPressureWeight(s.Original);
            var g = s.G;
            int n = g.Count;
            Pressure = s.Pressure;
            Branches = s.Branches != null ? new ContactBranch[n] : null;
            var offsetTarget = new float[n];
            var influence = drag != null ? new float[n] : null;
            var gap = new float[n];
            var valid = new float[n];
            float radius = Mathf.Max(.0001f, c.CaptureMm * .001f);
            InnerTargetMm = LayerPressure.InnerTarget(c, Layer, c.InnerOffsetMm);
            float requestedOffset = InnerTargetMm * .001f;
            // Construct each tree on the main thread before parallel read-only queries.
            bool hasBody = false;
            List<SurfaceNormalField> followers = null;
            var supports = new ContactSupport[inside.Length];
            for (int j = 0; j < inside.Length; j++)
            {
                supports[j] = new ContactSupport(inside[j]);
                hasBody |= supports[j].Field != null;
                if (inside[j].IsIntermediate && c.GetPressureWeight(inside[j].Original) <= 0 &&
                    supports[j].Field != null)
                    (followers ??= new List<SurfaceNormalField>()).Add(supports[j].Field);
            }
            if (!hasBody || !g.HasSurface)
            {
                Fitted = new Vector3[n];
                Delta = new Vector3[n];
                return;
            }
            var load = c.AdditionalLayers.Count > 0 && c.PullOuterMeshIn && (requestedOffset < 0 || drag != null)
                           ? new LayerPressure(inside, c, n)
                           : null;
            SurfaceWork.For(
                n, (_, start, end) =>
                   {
                       for (int i = start; i < end; i++)
                       {
                           if (g.Rep[i] != i)
                               continue;
                           float nearest = radius;
                           int hit = -1, triangle = -1;
                           Vector3 weights = default;
                           // Keep a passive lining on the same folded sheet as its
                           // support. An independent rebind here can unzip the pair.
                           bool follow = false;
                           if (followers != null)
                               foreach (var field in followers)
                                   if (field.Sample(g.P[i], radius, out Vector3 _, out float _))
                                   {
                                       follow = true;
                                       break;
                                   }
                           var request = follow ? new SupportRequest(SupportUse.Fit, g.N[i], default, default, false)
                               : new SupportRequest(SupportUse.Fit, g.N[i], s.Branches?[i] ?? default,
                                                    s.Weights?[i] ?? default, c.ResolvePenetration);
                           for (int j = 0; j < inside.Length; j++)
                           {
                               if (nearest <= 0)
                                   break;
                               if (!supports[j].Find(g.P[i], nearest, request, out var contact))
                                   continue;
                               nearest = contact.Distance;
                               hit = j;
                               triangle = contact.Face;
                               weights = contact.Bary;
                               s.Direction[i] = contact.Normal;
                               gap[i] = contact.Height;
                               valid[i] = Mathf.SmoothStep(1, 0, Mathf.InverseLerp(.75f * radius, radius, nearest));
                           }
                           if (hit < 0)
                               continue;
                           load?.Sample(i, inside, hit, triangle, weights, s.Direction[i], radius);
                           var support = inside[hit];
                           if (Branches != null)
                               Branches[i] = s.Branches[i].SupportedBy(support, triangle, weights);
                           float weight = support.G.Interpolate(support.Softness, triangle, weights) *
                                          support.G.Interpolate(support.Pressure, triangle, weights) *
                                          (1 - support.G.Interpolate(support.Pin, triangle, weights));
                           offsetTarget[i] = requestedOffset * weight;
                           if (influence != null)
                               influence[i] = weight;
                       }
                   });
            g.Scatter(s.Direction);
            if (Branches != null) g.Scatter(Branches);
            SharedForks = ContactBranch.SharedForks(Branches);
            if (c.EdgePressure)
                EdgeInfluence.Apply(s, new EdgeProfile(c.HemWidthMm, c.EdgeFalloffMm, c.EdgeProfile,
                                                       c.BoundarySelection, selected ?? c.SelectedLoops));
            else
                Array.Clear(s.Edge, 0, n);
            for (int i = 0; i < n; i++)
            {
                if (g.Rep[i] != i)
                    continue;
                float target = offsetTarget[i] * s.Pressure[i];
                // Both surfaces share one signed shift. Hem pressure can deepen an
                // indentation but must never amplify outward expansion.
                float hem = Mathf.Lerp(1, Mathf.Max(0, c.EdgeCompression), s.Edge[i]);
                float indent = load != null ? load.Indent(i, -requestedOffset * s.Pressure[i] * hem) : -target * hem;
                offsetTarget[i] = requestedOffset < 0
                                      ? -Mathf.Min(.001f * Mathf.Max(.1f, c.MaximumIndentMm), indent)
                                      : target * valid[i];
            }
            // The deformation solver and foldover guard are deterministic
            // functions of this garment, configuration and projected constraints.
            // Layer releases, skinning and the final shading still use this pose.
            if (reference != null && (drag != null || !reference.Owns(s, c)))
                reference = null;
            var same = reference?.Match(s, gap, valid, offsetTarget);
            if (same == null)
            {
                Delta = new Vector3[n];
                GarmentArap fit = null;
                if (c.PullOuterMeshIn)
                {
                    fit = new GarmentArap(s, c, gap, valid, Delta, offsetTarget, drag != null);
                    if (s.TrimLinks != null)
                        GarmentTrim.Follow(s, c, valid, gap, offsetTarget, Delta);
                    if (c.PreventFoldovers)
                        SurfaceOrientation.Limit(g, Delta);
                }
                // LayerCoupling still enforces the authored gap and the mesh's response to higher layers.
                float fitScale = Layer == 0 ? Weight : Weight * Mathf.Min(1, c.GetSoftnessScale(s.Original));
                if (fitScale < 1)
                    for (int i = 0; i < n; i++)
                        Delta[i] *= fitScale;
                drag?.Garment(c, o, s, gap, valid, influence, offsetTarget, fit, load, Delta);
                g.Scatter(Delta);
                Fitted = new Vector3[n];
                for (int i = 0; i < n; i++)
                    Fitted[i] = g.P[i] + Delta[i];
            }
            else
            {
                Reused = true;
                Direction = same.Direction;
                Delta = same.Delta;
                Fitted = same.Fitted;
            }
            // Intermediate fits are already part of the joint displacement
            // solve. Only independent outer meshes need a separate release.
            if (Layer == 0 && c.AdditionalLayers.Count != 0 && c.PullOuterMeshIn && c.ResolvePenetration &&
                Array.Exists(Delta, d => d.sqrMagnitude > 1e-12f))
                Movable = s;
            // Reuse the tree only when a refit would retain its traversal order.
            if (same != null && previous != null && previous.SameTraversal(same.Field))
                Field = same.Field;
            else if (SurfaceNormalField.HasSurface(Fitted, Faces))
                Field = previous?.Refit(Fitted, g.N, Faces) ?? new SurfaceNormalField(Fitted, g.N, Faces);
            reference?.Store(s, gap, valid, offsetTarget, this);
        }
    }
}
