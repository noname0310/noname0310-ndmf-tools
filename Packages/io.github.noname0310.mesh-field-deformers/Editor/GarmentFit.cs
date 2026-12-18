using System;
using System.Collections.Generic;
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
        internal readonly SurfaceNormalField Field;
        internal readonly int Group;
        internal readonly int Layer;
        internal readonly float LayerGapMm, InnerTargetMm;
        internal readonly float Weight;

        // Refit the same contact faces and material weights after relaxing a pull.
        internal GarmentFit(GarmentFit original, Vector3[] motion)
        {
            var g = original.Movable.G;
            Faces = original.Faces;
            Direction = original.Direction;
            Weight = original.Weight;
            Pressure = original.Pressure;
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
                            SurfaceOutput o)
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
            Delta = new Vector3[n];
            Fitted = new Vector3[n];
            Pressure = s.Pressure;
            var offsetTarget = new float[n];
            var influence = drag != null ? new float[n] : null;
            var gap = new float[n];
            var valid = new float[n];
            float radius = Mathf.Max(.0001f, c.CaptureMm * .001f);
            InnerTargetMm = LayerPressure.InnerTarget(c, Layer, c.InnerOffsetMm);
            float requestedOffset = InnerTargetMm * .001f;
            // Construct each tree on the main thread before parallel read-only queries.
            bool hasBody = false;
            foreach (var b in inside)
                hasBody |= b.G.Field != null;
            if (!hasBody || !g.HasSurface)
                return;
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
                           for (int j = 0; j < inside.Length; j++)
                           {
                               var b = inside[j];
                               if (nearest <= 0)
                                   break;
                               if (!b.G.HasSurface || !b.G.Field.Closest(g.P[i], nearest, out var face, out var bary,
                                                                         out var normal, out var distance))
                                   continue;
                               var offset = g.P[i] - b.G.Point(face, bary);
                               float d = Vector3.Dot(normal, offset);
                               // A nearest point on a distant silhouette is not a supporting surface.
                               if (distance > .001f && Mathf.Abs(d) < .32f * distance)
                                   continue;
                               nearest = distance;
                               hit = j;
                               triangle = face;
                               weights = bary;
                               s.Direction[i] = normal;
                               gap[i] = d;
                               valid[i] = Mathf.SmoothStep(1, 0, Mathf.InverseLerp(.75f * radius, radius, distance));
                           }
                           if (hit < 0)
                               continue;
                           load?.Sample(i, inside, hit, triangle, weights, s.Direction[i], radius);
                           var support = inside[hit];
                           float weight = support.G.Interpolate(support.Softness, triangle, weights) *
                                          support.G.Interpolate(support.Pressure, triangle, weights) *
                                          (1 - support.G.Interpolate(support.Pin, triangle, weights));
                           offsetTarget[i] = requestedOffset * weight;
                           if (influence != null)
                               influence[i] = weight;
                       }
                   });
            g.Scatter(s.Direction);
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
            GarmentArap fit = null;
            if (c.PullOuterMeshIn)
            {
                fit = new GarmentArap(s, c, gap, valid, Delta, offsetTarget, drag != null);
                if (s.TrimLinks != null)
                    GarmentTrim.Follow(s, c, valid, gap, offsetTarget, Delta);
                if (c.PreventFoldovers)
                    SurfaceOrientation.Limit(g, Delta);
            }
            // Apply the same weight to fit travel and the contact bounds. LayerCoupling
            // still enforces the authored gap and the mesh's response to higher layers.
            float fitScale = Layer == 0 ? Weight : Weight * Mathf.Min(1, c.GetSoftnessScale(s.Original));
            if (fitScale < 1)
                for (int i = 0; i < n; i++)
                    Delta[i] *= fitScale;
            drag?.Garment(c, o, s, gap, valid, influence, offsetTarget, fit, load, Delta);
            g.Scatter(Delta);
            for (int i = 0; i < n; i++)
                Fitted[i] = g.P[i] + Delta[i];
            // Intermediate fits are already part of the joint displacement
            // solve. Only independent outer meshes need a separate release.
            if (Layer == 0 && c.AdditionalLayers.Count != 0 && c.PullOuterMeshIn && c.ResolvePenetration &&
                Array.Exists(Delta, d => d.sqrMagnitude > 1e-12f))
                Movable = s;
            if (SurfaceNormalField.HasSurface(Fitted, Faces))
                Field = previous?.Refit(Fitted, g.N, Faces) ?? new SurfaceNormalField(Fitted, g.N, Faces);
        }
    }
}
