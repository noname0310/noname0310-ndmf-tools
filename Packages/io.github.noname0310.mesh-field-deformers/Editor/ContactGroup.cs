using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    // A body has one topology and one scalar displacement per vertex. Keep the
    // authored fit and response profiles separate even when they share that solve.
    internal sealed class ContactGroup
    {
        internal readonly List<ContactDeformation> Members = new();
        internal readonly Dictionary<SMR, ContactDeformation> Owners = new();
        // Dependent outputs never contribute contact surfaces or visibility switches.
        internal readonly Dictionary<SMR, SMR> FollowerSources = new();
        internal readonly HashSet<SMR> Inner;
        internal ContactDeformation First => Members[0];
        internal int Budget, Levels;

        internal static IEnumerable<SMR> ActiveOuters(ContactDeformation c) =>
            c.OuterMeshes.Where(r => r != null && c.GetOuterWeight(r) > 0);

        internal static IEnumerable<SMR> PressingLayers(ContactDeformation c) =>
            c.AdditionalLayers.Where(l => l != null && l.ApplyPressure)
             .SelectMany(l => l.Meshes.Where(r => r != null && l.PressureWeightFor(r) > 0));

        internal static IEnumerable<(SMR source, SMR target)> Followers(ContactDeformation c)
        {
            foreach (var entry in c.InnerMeshSettings)
                if (entry?.Renderer != null && entry.SurfaceFollowers?.Count > 0 && c.InnerMeshes.Contains(entry.Renderer))
                    foreach (var target in entry.SurfaceFollowers)
                        if (target != null)
                            yield return (entry.Renderer, target);
            foreach (var layer in c.AdditionalLayers)
                if (layer != null)
                    foreach (var entry in layer.MeshSettings)
                        if (entry?.Renderer != null && entry.SurfaceFollowers?.Count > 0 && layer.Meshes.Contains(entry.Renderer))
                            foreach (var target in entry.SurfaceFollowers)
                                if (target != null)
                                    yield return (entry.Renderer, target);
            foreach (var entry in c.OuterMeshWeights)
                if (entry?.Renderer != null && entry.SurfaceFollowers?.Count > 0 &&
                    c.OuterMeshes.Contains(entry.Renderer) && c.GetOuterWeight(entry.Renderer) > 0)
                    foreach (var target in entry.SurfaceFollowers)
                        if (target != null)
                            yield return (entry.Renderer, target);
        }

        internal static string FollowerConflict(ContactDeformation c)
        {
            Dictionary<SMR, SMR> linked = null;
            foreach (var (source, target) in Followers(c))
            {
                if (c.AllInnerMeshes().Contains(target) || ActiveOuters(c).Contains(target))
                    return $"'{target.name}' cannot be both a surface follower and a contact surface.";
                linked ??= new Dictionary<SMR, SMR>();
                if (linked.TryGetValue(target, out var other) && other != source)
                    return $"'{target.name}' must follow only one surface. Choose '{other.name}' or '{source.name}'.";
                linked[target] = source;
            }
            return null;
        }

        // Keep inactive animated renderers available to build-time analysis.
        // During preview NDMF combines renderer and hierarchy visibility on
        // the proxy, including changes made by earlier preview filters.
        internal static SMR ResolveSurface(SMR source, Transform root, Dictionary<SMR, SMR> proxies)
        {
            if (source == null || !source.transform.IsChildOf(root))
                return null;
            if (proxies == null)
                return NormalFieldOffsetPlugin.IsEditorOnly(source.transform) ? null : source;
            return proxies.TryGetValue(source, out var proxy) && proxy != null && proxy.enabled ? proxy : null;
        }

        internal ContactGroup(ContactDeformation c)
        {
            Inner = new HashSet<SMR>(c.AllInnerMeshes().Where(r => r != null));
            Add(c);
        }

        private void Add(ContactDeformation c)
        {
            Members.Add(c);
            foreach (var r in ActiveOuters(c))
                Owners[r] = c;
            foreach (var (source, target) in Followers(c))
                FollowerSources[target] = source;
            if (c.AdaptiveTessellation && c.AdditionalTriangles > 0)
            {
                Budget = Mathf.Max(Budget, c.AdditionalTriangles);
                Levels = Mathf.Max(Levels, Mathf.Clamp(c.SubdivisionLevels, 1, 3));
            }
        }

        internal bool Touches(SMR r) => r != null &&
            (Inner.Contains(r) || Owners.ContainsKey(r) || FollowerSources.ContainsKey(r));

        private bool SameLayers(ContactDeformation c)
        {
            if (First.AdditionalLayers.Count != c.AdditionalLayers.Count)
                return false;
            if (c.AdditionalLayers.Count == 0)
                return true;
            if (First.SyncVisibility != c.SyncVisibility || First.RelaxPhysBoneTrim != c.RelaxPhysBoneTrim ||
                First.ProtectAnimatedClearance != c.ProtectAnimatedClearance ||
                Inner.Any(r => First.GetSoftnessScale(r) != c.GetSoftnessScale(r)))
                return false;
            for (int i = 0; i < c.AdditionalLayers.Count; i++)
            {
                var a = First.AdditionalLayers[i];
                var b = c.AdditionalLayers[i];
                if (a == null || b == null || a.GapMm != b.GapMm || a.ApplyPressure != b.ApplyPressure ||
                    !new HashSet<SMR>(a.Meshes).SetEquals(b.Meshes) ||
                    a.Meshes.Any(r => a.PressureWeightFor(r) != b.PressureWeightFor(r) ||
                                      a.AttachmentFor(r) != b.AttachmentFor(r) ||
                                      a.FixesInitialPenetration(r) != b.FixesInitialPenetration(r)))
                    return false;
            }
            return true;
        }

        private bool CanShare(ContactDeformation c)
        {
            foreach (var (source, target) in Followers(c))
                if (Touches(target) && (!FollowerSources.TryGetValue(target, out var existing) || existing != source))
                    return false;
            // A different displacement axis or a different sampling policy needs
            // a separate solve. A shell must have exactly one fit in a solve.
            return Inner.Count > 0 && Inner.SetEquals(c.AllInnerMeshes().Where(r => r != null)) && SameLayers(c) &&
                   !ActiveOuters(c).Any(Touches) && !Inner.Overlaps(Owners.Keys) &&
                   First.BoneAxisBlend == c.BoneAxisBlend &&
                   First.IgnoreCollapsedInnerFaces == c.IgnoreCollapsedInnerFaces &&
                   First.AdaptSkinWeights == c.AdaptSkinWeights &&
                   First.FollowAnimatedShapes == c.FollowAnimatedShapes &&
                   (!c.FollowAnimatedShapes || First.ShapeSamples == c.ShapeSamples) &&
                   Owners.Count + ActiveOuters(c).Distinct().Count() <= 30;
        }

        internal static List<ContactGroup> Collect(IEnumerable<ContactDeformation> inputs, bool preview = false)
        {
            var result = new List<ContactGroup>();
            foreach (var c in inputs)
            {
                if (c == null || !c.enabled || (!preview && NormalFieldOffsetPlugin.IsEditorOnly(c.transform)) ||
                    (!ActiveOuters(c).Any() && !PressingLayers(c).Any()))
                    continue;
                ContactGroup match = null;
                // Never move a fit across a component which reads or writes one of
                // its surfaces (e.g. lining -> coat, then coat -> straps).
                for (int i = result.Count - 1; i >= 0; i--)
                {
                    var previous = result[i];
                    if (!c.AllInnerMeshes().Any(previous.Touches) && !ActiveOuters(c).Any(previous.Touches) &&
                        !Followers(c).Any(pair => previous.Touches(pair.target)))
                        continue;
                    if (previous.CanShare(c))
                        match = previous;
                    break;
                }
                if (match == null)
                    result.Add(new ContactGroup(c));
                else
                    match.Add(c);
            }
            return result;
        }
    }
}
