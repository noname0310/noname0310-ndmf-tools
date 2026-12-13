using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    internal static class ContactRegionGizmos
    {
        // Unity controls both the view toggle and each component's Gizmos menu entry.
        // An unselected owner can still have a selected center elsewhere on the rig.
        private const GizmoType Modes = GizmoType.Selected | GizmoType.NonSelected;

        [DrawGizmo(Modes)]
        private static void DrawContact(ContactDeformation owner, GizmoType mode) => Draw(owner.Masks, mode);

        [DrawGizmo(Modes)]
        private static void DrawOffset(NormalFieldOffset owner, GizmoType mode) => Draw(owner.Masks, mode);

        internal static bool Visible(ContactRegion m, bool ownerSelected, Transform selected) =>
            m != null && m.Shape != ContactRegionShape.Texture && m.Center != null &&
            (ownerSelected || m.Center == selected);

        private static void Draw(List<ContactRegion> masks, GizmoType mode)
        {
            if (masks == null || masks.Count == 0)
                return;
            bool ownerSelected = (mode & GizmoType.Selected) != 0;
            var selected = Selection.activeTransform;
            foreach (var mask in masks)
            {
                if (!Visible(mask, ownerSelected, selected))
                    continue;
                var volume = new ContactVolume(mask);
                var color = mask.Control == ContactControl.Pin ? new Color(1, .65f, .12f) : new Color(.1f, .9f, 1);
                var faint = new Color(color.r, color.g, color.b, .38f);
                bool feather = mask.FeatherMm > 0;
                var matrix = Gizmos.matrix;
                var previous = Gizmos.color;
                try
                {
                    Gizmos.matrix = mask.Center.localToWorldMatrix;
                    Gizmos.color = feather && mask.Invert ? faint : color;
                    DrawBoundary(volume, 0);
                    if (feather)
                    {
                        Gizmos.color = mask.Invert ? color : faint;
                        DrawBoundary(volume, volume.Feather);
                    }
                }
                finally
                {
                    Gizmos.color = previous;
                    Gizmos.matrix = matrix;
                }
            }
        }

        private static void DrawBoundary(ContactVolume volume, float padding)
        {
            if (volume.Shape == ContactRegionShape.Box)
            {
                var half = volume.HalfSize;
                if (padding == 0)
                {
                    Gizmos.DrawWireCube(Vector3.zero, half * 2);
                    return;
                }
                // Feather uses Euclidean distance to the nearest point on the
                // box. Its outside boundary therefore has rounded edges.
                for (int i = 0; i < 8; i++)
                {
                    var x = (i & 1) == 0 ? Vector3.right : Vector3.left;
                    var y = (i & 2) == 0 ? Vector3.up : Vector3.down;
                    var z = (i & 4) == 0 ? Vector3.forward : Vector3.back;
                    var p = Vector3.Scale(half, x + y + z);
                    Arc(p, x, y, padding, 1);
                    Arc(p, y, z, padding, 1);
                    Arc(p, z, x, padding, 1);
                    if (x.x > 0)
                        Edge(p, x * half.x, y * padding, z * padding);
                    if (y.y > 0)
                        Edge(p, y * half.y, z * padding, x * padding);
                    if (z.z > 0)
                        Edge(p, z * half.z, x * padding, y * padding);
                }
                return;
            }

            float radius = volume.HalfSize.x + padding;
            if (volume.HalfSegment == 0)
            {
                Gizmos.DrawWireSphere(Vector3.zero, radius);
                return;
            }
            var tip = Vector3.up * volume.HalfSegment;
            Arc(tip, Vector3.right, Vector3.forward, radius, 4);
            Arc(-tip, Vector3.right, Vector3.forward, radius, 4);
            CapsuleProfile(tip, Vector3.right, radius);
            CapsuleProfile(tip, Vector3.forward, radius);
        }

        private static void Edge(Vector3 p, Vector3 halfEdge, Vector3 a, Vector3 b)
        {
            var opposite = p - 2 * halfEdge;
            Gizmos.DrawLine(p + a, opposite + a);
            Gizmos.DrawLine(p + b, opposite + b);
        }

        private static void CapsuleProfile(Vector3 tip, Vector3 axis, float radius)
        {
            Arc(tip, axis, Vector3.up, radius, 2);
            Arc(-tip, axis, Vector3.down, radius, 2);
            Edge(tip, tip, axis * radius, -axis * radius);
        }

        private static void Arc(Vector3 center, Vector3 x, Vector3 y, float radius, int quarters)
        {
            const int steps = 12;
            Span<Vector3> points = stackalloc Vector3[steps * quarters + 1];
            for (int i = 0; i < points.Length; i++)
            {
                float angle = i * (Mathf.PI / (2 * steps));
                points[i] = center + radius * (x * Mathf.Cos(angle) + y * Mathf.Sin(angle));
            }
            Gizmos.DrawLineStrip(points, false);
        }
    }
}
