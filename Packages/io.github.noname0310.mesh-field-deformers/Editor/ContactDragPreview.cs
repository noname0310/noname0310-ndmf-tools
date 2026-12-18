using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Editor
{
    // A short-lived differential preview of the last exact solve. Never modify
    // that mesh. Mouse-up changes the serialized input and rebuilds the node.
    internal sealed class ContactDragPreview : IDisposable
    {
        private static readonly Dictionary<ContactDeformation, ContactDragPreview> Live = new();
        private readonly Dictionary<ContactDeformation, Values> defaults = new();
        private ContactDeformation owner;
        private readonly List<Patch> outer = new(), inner = new();
        private Values shown;
        internal LayerCoupling.Draft Stack;
        private float[][] motion;
        private bool active;
        private double expires;

        internal struct Values
        {
            internal float Inner, Gap, Fit, Tension, Recovery;
            internal SkinnedMeshRenderer Garment;
            internal float Weight;
            internal float[] LayerGaps;

            internal Values(ContactDeformation c)
            {
                Inner = c.InnerOffsetMm;
                Gap = c.ClearanceMm;
                Fit = c.FitStrength;
                Tension = c.Tension;
                Recovery = c.VolumeRecovery;
                LayerGaps = null;
                Garment = null;
                Weight = 1;
            }

            internal bool Matches(Values b) => Inner == b.Inner && Gap == b.Gap && Fit == b.Fit &&
                                               Tension == b.Tension && Recovery == b.Recovery &&
                                               Garment == b.Garment && Weight == b.Weight && LayerGaps == b.LayerGaps;
        }

        internal ContactDragPreview(ContactDeformation c)
        {
            defaults[c] = new Values(c);
        }

        internal ContactDragPreview(ContactGroup group)
        {
            foreach (var c in group.Members)
                defaults[c] = new Values(c);
        }

        internal void Register()
        {
            foreach (var member in defaults.Keys)
                Live[member] = this;
        }

        internal static void ShowWeight(ContactDeformation owner, SkinnedMeshRenderer renderer, float weight)
        {
            if (owner.GetPressureWeight(renderer) == weight)
                End(owner);
            else
                Show(owner, new Values(owner) { Garment = renderer, Weight = weight });
        }

        internal static void Show(ContactDeformation owner, Values value)
        {
            if (!Live.TryGetValue(owner, out var preview) || !float.IsFinite(value.Inner) ||
                !float.IsFinite(value.Gap) || !float.IsFinite(value.Fit) || !float.IsFinite(value.Tension) ||
                !float.IsFinite(value.Recovery) || !float.IsFinite(value.Weight))
                return;
            if (preview.active && (preview.owner != owner || preview.shown.Garment != value.Garment))
                End(preview.owner);
            preview.owner = owner;
            var rest = preview.defaults[owner];
            preview.CancelExpiry();
            if (preview.active && preview.shown.Matches(value))
                return;
            if (rest.Matches(value))
            {
                End(owner);
                return;
            }
            foreach (var patch in preview.outer)
                if (patch.Profile == owner && (value.Garment == null || patch.Renderer == value.Garment))
                    patch.Fit(rest, value);
            foreach (var patch in preview.inner)
            {
                patch.Press(owner, rest, value);
                if (patch.OwnFit?.Profile == owner && (value.Garment == null || patch.Renderer == value.Garment))
                    patch.IncludeFit();
            }
            if (preview.Stack != null)
            {
                if (preview.motion == null)
                {
                    preview.motion = new float[preview.inner.Count][];
                    for (int i = 0; i < preview.inner.Count; i++)
                        preview.motion[i] = preview.inner[i].Shift;
                }
                preview.Stack.Apply(preview.motion, value.LayerGaps);
            }
            foreach (var patch in preview.inner)
                patch.Draw();
            preview.active = true;
            preview.shown = value;
            SceneView.RepaintAll();
        }

        internal static void Release(ContactDeformation owner, bool commit)
        {
            if (!commit)
            {
                End(owner);
                return;
            }
            if (!Live.TryGetValue(owner, out var preview) || !preview.active || preview.owner != owner)
                return;
            // Keep the last frame until NDMF replaces the node. Restoring the
            // old solve at mouse-up causes a visible pop during the exact fit.
            // Expire even if the next node fails to instantiate.
            preview.CancelExpiry();
            preview.expires = EditorApplication.timeSinceStartup + 3;
            EditorApplication.update += preview.Expire;
        }

        private void CancelExpiry()
        {
            if (expires == 0)
                return;
            EditorApplication.update -= Expire;
            expires = 0;
        }

        private void Expire()
        {
            if (EditorApplication.timeSinceStartup < expires)
                return;
            CancelExpiry();
            if (owner != null && Live.TryGetValue(owner, out var current) && current == this)
                End(owner);
        }

        internal static void End(ContactDeformation owner)
        {
            if (owner == null || !Live.TryGetValue(owner, out var preview) || !preview.active || preview.owner != owner)
                return;
            preview.CancelExpiry();
            preview.active = false;
            foreach (var patch in preview.outer)
                patch.Hide();
            foreach (var patch in preview.inner)
                patch.Hide();
            SceneView.RepaintAll();
        }

        public void Dispose()
        {
            CancelExpiry();
            foreach (var member in defaults.Keys)
                if (Live.TryGetValue(member, out var current) && current == this)
                    Live.Remove(member);
            foreach (var patch in outer)
                patch.Dispose();
            foreach (var patch in inner)
                patch.Dispose();
        }

        // Coordinates are stored in millimeters in the Inspector and meters
        // in the fitted shell. Keep a response at zero pressure as well.
        private struct Pull
        {
            internal float Travel;
            internal float Gap, Offset, Freedom, Fit, Limit, Hem, Tension, Pressure, MaxIndent, StraightenRatio, Follow;

            internal float At(Values v, LayerPressure load, int i)
            {
                float offset = v.Inner * .001f * Offset;
                if (v.Inner < 0)
                {
                    float amount = load != null ? load.Indent(i, -v.Inner * .001f * Pressure * Hem) : -offset * Hem;
                    offset = -Mathf.Min(MaxIndent, amount);
                }
                float slack = Mathf.Max(0, Gap - v.Gap * .001f - offset);
                float pull = Mathf.Min(Limit, slack * Fit);
                // A drag can also remove all slack or turn the fit down to zero.
                // Scale the prepared chord correction with the current pull.
                float taut = pull * StraightenRatio * GarmentArap.Tautness(v.Tension);
                float contraction = Tension * v.Tension * Mathf.Min(1, pull * 500);
                return -Mathf.Clamp(pull + taut + contraction, 0, Limit) * Freedom * v.Fit;
            }
        }

        private struct Support
        {
            internal ContactDeformation Profile;
            internal float Indent, Bulge;
            internal Patch Garment;
            internal int A, B, C;
            internal Vector3 Bary;
            internal float Distance, Weight, Freedom, Recovery;
            internal float Motion => Garment.Shift[A] * Bary.x + Garment.Shift[B] * Bary.y + Garment.Shift[C] * Bary.z;

            internal float At(Values v, float shift)
            {
                float available = Distance + shift - Garment.Gap(v) * .001f * Garment.Weight;
                return Mathf.Min(available, Mathf.Max(0, Garment.InnerTarget(v) * .001f) * Weight * Garment.Weight);
            }
        }

        internal void Garment(ContactDeformation owner, SurfaceOutput o, ContactSurface s, float[] gap, float[] valid, float[] influence,
                              float[] target, GarmentArap fit, LayerPressure load, Vector3[] motion)
        {
            var g = s.G;
            var rest = defaults[owner];
            rest.Gap = owner.GetFitGapMm(s.Original);
            var pulls = new Pull[g.Count];
            for (int i = 0; i < pulls.Length; i++)
            {
                if (g.Rep[i] != i || !owner.PullOuterMeshIn)
                    continue;
                float follow = Mathf.Clamp01(s.Pull[i]) * (1 - Mathf.Clamp01(s.Pin[i]));
                pulls[i].Follow = follow;
                if (valid[i] <= 0)
                    continue;
                float edge = s.Edge[i];
                float curvature = 0;
                foreach (int j in g.Neighbors[i])
                    curvature += Vector3.Dot(s.Direction[i], g.P[i] - g.P[j]);
                float freedom = valid[i] * s.FitPull(i) * (1 - Mathf.Clamp01(s.Pin[i]));
                float amount = owner.EdgePressure ? Mathf.Lerp(owner.InteriorFit, owner.EdgeFit, edge) : 1;
                float gapAtRest = gap[i];
                // A raised detail follows the lower envelope, not its own distance
                // to the body. Recover the actual supporting gap from the ARAP goal.
                float scale = amount * freedom * rest.Fit;
                float solvedPull = fit?.TargetPull(i) ?? 0;
                if (fit != null && scale > 1e-6f && gapAtRest > target[i] + rest.Gap * .001f)
                    gapAtRest = Mathf.Min(gapAtRest, solvedPull / scale + target[i] + rest.Gap * .001f);
                pulls[i] = new Pull
                {
                    Gap = gapAtRest, Offset = influence[i] * s.Pressure[i],
                    Pressure = s.Pressure[i], MaxIndent = Mathf.Max(.1f, owner.MaximumIndentMm) * .001f,
                    Hem = Mathf.Lerp(1, Mathf.Max(0, owner.EdgeCompression), edge),
                    Limit = Mathf.Max(0, owner.MaximumPullMm) * .001f,
                    Fit = amount, Freedom = freedom,
                    Follow = follow,
                    StraightenRatio = solvedPull > 1e-7f ? fit.TautPull(i) / solvedPull : 0,
                    Tension = .04f * curvature / Mathf.Max(1, g.Neighbors[i].Count)
                };
            }
            // The final layer output also contains pressure from above and attachment.
            // Keep just this fit's travel for the weight drag, before the joint solve.
            if (owner.LayerOf(s.Original) > 0)
                for (int i = 0; i < pulls.Length; i++)
                    pulls[i].Travel = Vector3.Dot(motion[i], s.Direction[i]);
            outer.Add(new Patch(o, s, pulls, null, null, owner, load));
        }

        internal void Body(SurfaceOutput o, ContactSurface s, GarmentFit[] shells, SurfaceContact[] planes,
                           ContactSolution result)
        {
            if (shells.Length != outer.Count)
                return;
            var g = s.G;
            var displacement = result.Displacement;
            var captures = Array.ConvertAll(planes, x => Mathf.Max(.0001f, x.Profile.CaptureMm * .001f));
            var support = new Support[g.Count];
            int layer = planes.Length == 0 ? 0 : planes[0].Profile.LayerOf(s.Original);
            SurfaceWork.For(g.Count, (worker, start, end) =>
            {
                for (int i = start; i < end; i++)
                {
                    if (g.Rep[i] != i || g.Neighbors[i].Count == 0)
                        continue;
                    float best = float.PositiveInfinity;
                    var local = result.Influence?.Owner[i];
                    for (int j = 0; j < shells.Length; j++)
                    {
                        var shell = shells[j];
                        if (shell.Layer > 0 && shell.Layer <= layer)
                            continue;
                        var surface = planes[j].Body;
                        if (local != null && !ReferenceEquals(planes[j].Profile, local.Profile) ||
                            surface.Pin[i] >= 1 || shell.Field == null || best <= 0 ||
                            !shell.Field.Closest(g.P[i], Mathf.Min(best, captures[j]), out int face, out var bary, out _, out float distance))
                            continue;
                        int a = shell.Faces[face * 3], b = shell.Faces[face * 3 + 1], d = shell.Faces[face * 3 + 2];
                        var p = bary.x * shell.Fitted[a] + bary.y * shell.Fitted[b] + bary.z * shell.Fitted[d];
                        float gap = Vector3.Dot(p - g.P[i], s.Direction[i]);
                        if (Mathf.Abs(gap) < .35f * distance && distance > .001f)
                            continue;
                        var n = bary.x * shell.Direction[a] + bary.y * shell.Direction[b] + bary.z * shell.Direction[d];
                        if (Vector3.Dot(n, s.Direction[i]) <= 0)
                            continue;
                        best = distance;
                        support[i] = new Support
                        {
                            Profile = planes[j].Profile, Garment = outer[j], A = a, B = b, C = d, Bary = bary, Distance = gap,
                            Weight = surface.Softness[i] * surface.Pressure[i] * (1 - surface.Pin[i]),
                            Freedom = (1 - surface.Pin[i]) * surface.Flexibility
                        };
                    }
                }
            });
            var pressed = new List<int>();
            float width = 0;
            for (int i = 0; i < g.Count; i++)
            {
                if (g.Rep[i] != i || g.Neighbors[i].Count == 0)
                    continue;
                var local = result.Influence?.Owner[i] ?? (result.Influence == null && planes.Length > 0 ? planes[0] : null);
                ref var hit = ref support[i];
                if (local != null && hit.Profile == null)
                {
                    hit.Profile = local.Profile;
                    hit.Freedom = (1 - local.Body.Pin[i]) * local.Body.Flexibility;
                }
                if (hit.Profile == null)
                    continue;
                var p = hit.Profile;
                hit.Indent = Mathf.Max(.1f, p.MaximumIndentMm) * .001f;
                hit.Bulge = Mathf.Max(0, p.MaximumBulgeMm) * .001f;
                float recovery = defaults[p].Recovery;
                if (recovery > .001f)
                    hit.Recovery = Mathf.Max(0, displacement[i]) / recovery;
                else if (hit.Bulge > 0 && displacement[i] < -.00005f)
                {
                    pressed.Add(i);
                    width = Mathf.Max(width, Mathf.Max(.0001f, p.InfluenceMm * .001f));
                }
            }
            if (pressed.Count != 0)
            {
                var distance = g.Distances(pressed, width, out var nearest);
                for (int i = 0; i < g.Count; i++)
                {
                    var p = support[i].Profile;
                    if (p == null || nearest[i] < 0 || distance[i] <= 0 || support[nearest[i]].Profile != p)
                        continue;
                    float radius = Mathf.Max(.0001f, p.InfluenceMm * .001f);
                    if (distance[i] > radius)
                        continue;
                    var surface = result.Influence?.Owner[i]?.Body ?? s;
                    support[i].Recovery = -displacement[nearest[i]] * surface.Recovery[i] * surface.Softness[i] *
                                          Mathf.Clamp01(p.RecoveryProfile.Evaluate(distance[i] / radius));
                }
            }
            var patch = new Patch(o, s, null, support, displacement, null);
            if (layer > 0)
                patch.OwnFit = outer.Find(candidate => candidate.Renderer == o.Original);
            inner.Add(patch);
        }

        internal void Follow(SurfaceOutput source, SurfaceOutput target, SurfaceBinding binding,
                             Vector3[] pose, Vector3[] motion, Vector3[] moved)
        {
            // For a pressing lining only the receiver patch draws the combined motion.
            var patch = inner.Find(p => p.Renderer == source.Original) ?? outer.Find(p => p.Renderer == source.Original);
            patch?.Follow(target, binding, pose, motion, moved);
        }

        // Only the compact one-ring, contact samples and a local frame per
        // vertex survive the solve. The exact BVHs and QP rows can be freed.
        private sealed class Patch : DraftMesh
        {
            private readonly Pull[] pulls;
            private readonly LayerPressure load;
            private readonly GarmentTrim.Link[] trim;
            private readonly Support[] support;
            private readonly float[] displacement;
            internal readonly ContactDeformation Profile;
            internal SkinnedMeshRenderer Renderer => output.Original;
            internal readonly float Weight, InputWeight;
            private readonly int layer;
            private readonly float layerGap;
            internal Patch OwnFit;
            internal float Gap(Values v) => layer == 0 ? v.Gap :
                v.LayerGaps != null && v.LayerGaps.Length >= layer ? v.LayerGaps[layer - 1] : layerGap;
            internal float InnerTarget(Values v) => LayerPressure.InnerTarget(Profile, layer, v.Inner, v.LayerGaps);
            private readonly int[] rep, starts, links;
            private readonly float[] scratch;
            internal readonly float[] Shift;
            private readonly Vector3[] axis;
            private readonly Vector3[] worldAxis;
            private List<FollowerDraft> followers;
            private Vector3[] baseMotion, combined;

            internal Patch(SurfaceOutput o, ContactSurface s, Pull[] pulls, Support[] support,
                            float[] displacement, ContactDeformation c, LayerPressure load = null) : base(o)
            {
                this.pulls = pulls;
                this.load = load;
                trim = pulls == null ? null : s.TrimLinks;
                this.support = support;
                this.displacement = displacement;
                Profile = c;
                layer = c == null ? 0 : c.LayerOf(o.Original);
                layerGap = layer == 0 ? 0 : c.GetFitGapMm(o.Original);
                InputWeight = c != null ? c.GetPressureWeight(o.Original) : 1;
                Weight = layer > 0 ? InputWeight * Mathf.Min(1, c.GetSoftnessScale(o.Original)) : InputWeight;
                var g = s.G;
                int size = g.Count;
                rep = g.Rep;
                Shift = new float[size];
                scratch = new float[size];
                starts = new int[size + 1];
                var edges = new List<int>(6 * size);
                axis = new Vector3[size];
                for (int i = 0; i < size; i++)
                {
                    int r = rep[i];
                    if ((pulls != null ? pulls[r].Freedom : support[r].Freedom) > 0 ||
                        g.FitDelta != null && s.Pin[r] < 1 && s.Flexibility > 0)
                    {
                        axis[i] = s.Direction[r];
                        if (r == i)
                            edges.AddRange(g.Neighbors[i]);
                    }
                    starts[i + 1] = edges.Count;
                }
                links = edges.ToArray();
                if (trim != null)
                {
                    // Loose vertices can have zero direct pull yet receive a
                    // nonzero shift from the cloth during an interactive drag.
                    foreach (ref readonly var link in trim.AsSpan())
                    {
                        int i = link.Vertex;
                        if (pulls[i].Follow > 0)
                            axis[i] = link.Follow(s.Direction, pulls[i].Follow).normalized;
                    }
                    g.Scatter(axis);
                }
                if (o.DrivesFollowers)
                    worldAxis = (Vector3[])axis.Clone();
                o.LocalizeAxes(axis);
            }

            internal void Follow(SurfaceOutput target, SurfaceBinding binding, Vector3[] pose,
                                 Vector3[] motion, Vector3[] moved)
            {
                baseMotion = motion;
                followers ??= new List<FollowerDraft>();
                followers.Add(new FollowerDraft(target, binding, pose, moved));
            }

            private void DrawFollowers(float? factor = null)
            {
                if (followers == null)
                    return;
                combined ??= new Vector3[baseMotion.Length];
                for (int i = 0; i < combined.Length; i++)
                    combined[i] = factor.HasValue ? baseMotion[i] * (1 + factor.Value) :
                        baseMotion[i] + worldAxis[i] * Shift[i];
                foreach (var follower in followers)
                    follower.Draw(combined);
            }

            internal void Fit(Values rest, Values value)
            {
                if (value.Garment != null)
                {
                    if (layer > 0)
                    {
                        float scale = InputWeight > 0 ? value.Weight / InputWeight - 1 : 0;
                        for (int i = 0; i < Shift.Length; i++)
                            Shift[i] = pulls[rep[i]].Travel * scale;
                        return;
                    }
                    // The solved outer mesh already contains the ARAP deformation.
                    // Blend it directly, including tangential movement and folds.
                    if (output.Result == null || Weight <= 0)
                        return;
                    if (mesh == null)
                        Prepare();
                    source ??= output.PreviewSource.vertices;
                    float factor = value.Weight / Weight - 1;
                    for (int i = 0; i < v.Length; i++)
                    {
                        delta[i] = (positions[i] - source[i]) * factor;
                        v[i] = positions[i] + delta[i];
                    }
                    UpdateMesh();
                    DrawFollowers(factor);
                    return;
                }
                rest.Gap = Gap(rest);
                value.Gap = Gap(value);
                rest.Inner = InnerTarget(rest);
                value.Inner = InnerTarget(value);
                for (int i = 0; i < Shift.Length; i++)
                    Shift[i] = pulls[i].Freedom > 0 ? (pulls[i].At(value, load, i) - pulls[i].At(rest, load, i)) * Weight : 0;
                if (trim != null)
                    foreach (ref readonly var link in trim.AsSpan())
                        link.FollowDraft(Shift, pulls[link.Vertex].Follow);
                if (layer == 0)
                    Draw();
                else
                    for (int i = 0; i < Shift.Length; i++)
                        Shift[i] = Shift[rep[i]];
            }

            // A pressing lining is drawn once by its receiver patch. Its
            // own fit and pressure from above can describe the same travel.
            internal void IncludeFit()
            {
                for (int i = 0; i < Shift.Length; i++)
                {
                    float self = OwnFit.Shift[i], other = Shift[i];
                    Shift[i] = self * other <= 0 ? self + other :
                               Mathf.Abs(self) > Mathf.Abs(other) ? self : other;
                }
            }

            internal void Press(ContactDeformation owner, Values rest, Values value)
            {
                float volume = owner.LayerOf(Renderer) == 0 ? value.Recovery - rest.Recovery : 0;
                for (int i = 0; i < Shift.Length; i++)
                {
                    ref readonly var hit = ref support[i];
                    if (!ReferenceEquals(hit.Profile, owner))
                    {
                        Shift[i] = 0;
                        continue;
                    }
                    if (value.Garment != null)
                    {
                        // The nearest supporting garment estimates ownership during
                        // a drag. Mouse-up recomputes all overlapping constraints.
                        Shift[i] = hit.Garment != null && hit.Garment.Renderer == value.Garment && hit.Garment.InputWeight > 0
                                       ? displacement[i] * (value.Weight / hit.Garment.InputWeight - 1) : 0;
                        continue;
                    }
                    float change = hit.Recovery * volume;
                    if (hit.Garment != null)
                        change += hit.At(value, hit.Motion) - hit.At(rest, 0);
                    float max = Mathf.Max(hit.Bulge, Mathf.Max(0, value.Inner * .001f));
                    Shift[i] = change == 0 ? 0 : Mathf.Clamp(change * hit.Freedom, -hit.Indent * hit.Freedom - displacement[i],
                                           max * hit.Freedom - displacement[i]);
                }
            }

            internal void Draw()
            {
                int i0 = 0;
                while (i0 < Shift.Length && Shift[i0] == 0)
                    i0++;
                if (i0 == Shift.Length)
                {
                    Hide();
                    return;
                }
                // Interpolate the change from the last exact fit rather than
                // integrating between events. Reversing a drag cannot drift.
                for (int pass = 0; pass < 4; pass++)
                {
                    var src = (pass & 1) == 0 ? Shift : scratch;
                    var dst = (pass & 1) == 0 ? scratch : Shift;
                    for (int i = 0; i < src.Length; i++)
                    {
                        int count = starts[i + 1] - starts[i];
                        float sum = 0;
                        for (int k = starts[i]; k < starts[i + 1]; k++)
                            sum += src[links[k]];
                        dst[i] = count == 0 ? src[i] : .5f * (src[i] + sum / count);
                    }
                }
                if (mesh == null)
                    Prepare();
                for (int i = 0; i < v.Length; i++)
                {
                    Shift[i] = Shift[rep[i]];
                    delta[i] = axis[i] * Shift[i];
                    v[i] = positions[i] + delta[i];
                }
                UpdateMesh();
                DrawFollowers();
            }

            private Vector3[] source;

            internal override void Hide()
            {
                base.Hide();
                if (followers != null)
                    foreach (var follower in followers)
                        follower.Hide();
            }

            internal override void Dispose()
            {
                base.Dispose();
                if (followers != null)
                    foreach (var follower in followers)
                        follower.Dispose();
            }
        }

        private sealed class FollowerDraft : DraftMesh
        {
            private readonly SurfaceBinding binding;
            private readonly Vector3[] pose, moved;
            private readonly Matrix4x4[] inverse;

            internal FollowerDraft(SurfaceOutput target, SurfaceBinding binding, Vector3[] pose, Vector3[] moved)
                : base(target)
            {
                this.binding = binding;
                this.pose = pose;
                this.moved = moved;
                // A material-only refresh can retire the original proxy before
                // the next drag. Keep its inverse matrices with the geometry.
                var required = new Vector3[moved.Length];
                Array.Fill(required, Vector3.one);
                inverse = target.DraftInverse(required);
            }

            internal void Draw(Vector3[] motion)
            {
                if (inverse == null)
                    return;
                if (mesh == null)
                    Prepare();
                binding.Transfer(pose, motion, delta);
                for (int i = 0; i < v.Length; i++)
                {
                    delta[i] = inverse[i].MultiplyVector(delta[i] - moved[i]);
                    v[i] = positions[i] + delta[i];
                }
                UpdateMesh();
            }
        }

        private abstract class DraftMesh
        {
            protected readonly SurfaceOutput output;
            protected Mesh mesh;
            private ContactShading shading;
            protected Vector3[] positions, delta, v;
            private Vector3[] normals, points, posedNormals, dn, dt, n;
            private Vector4[] tangents, posedTangents, t;

            protected DraftMesh(SurfaceOutput output) => this.output = output;

            protected void UpdateMesh()
            {
                Array.Clear(dn, 0, dn.Length);
                Array.Clear(dt, 0, dt.Length);
                shading.Rotate(points, delta, posedNormals, posedTangents, dn, dt, output.ShadingRadius);
                for (int i = 0; i < n.Length; i++)
                    n[i] = normals[i] + dn[i];
                for (int i = 0; i < t.Length; i++)
                    t[i] = tangents[i] + (Vector4)dt[i];
                mesh.vertices = v;
                if (n.Length != 0)
                    mesh.normals = n;
                if (t.Length != 0)
                    mesh.tangents = t;
                output.Draft = mesh;
            }

            protected void Prepare()
            {
                mesh = Object.Instantiate(output.Result != null ? output.Result : output.PreviewSource);
                mesh.hideFlags = HideFlags.HideAndDontSave;
                mesh.MarkDynamic();
                positions = points = mesh.vertices;
                normals = posedNormals = mesh.normals;
                tangents = posedTangents = mesh.tangents;
                shading = new ContactShading(mesh, points, normals, output.ShadingMetric);
                output.ApplyPose(mesh, ref points, ref posedNormals, ref posedTangents);
                v = new Vector3[positions.Length];
                n = new Vector3[normals.Length];
                t = new Vector4[tangents.Length];
                delta = new Vector3[v.Length];
                dn = new Vector3[n.Length];
                dt = new Vector3[t.Length];
            }

            internal virtual void Hide() => output.Draft = null;

            internal virtual void Dispose()
            {
                Hide();
                if (mesh != null)
                    Object.DestroyImmediate(mesh);
            }
        }
    }
}
