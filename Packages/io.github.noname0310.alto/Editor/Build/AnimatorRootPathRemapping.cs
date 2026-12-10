using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Build
{
    // NDMF remaps paths in avatar space. Rebase only affected clips/masks around
    // that boundary; keep controller ownership, layer metadata and SMB handling
    // entirely in NDMF. Ordinary avatar-root controllers retain the existing path.
    internal sealed class AnimatorRootPathRemapping
    {
        private readonly GameObject avatar;
        private readonly Dictionary<Animator, Transform> captured;
        private readonly Dictionary<Transform, string> prefixes = new();

        internal AnimatorRootPathRemapping(GameObject avatar)
        {
            this.avatar = avatar;
            captured = AnimatorBindingRoot.Capture(avatar);
            foreach (var root in captured.Values)
                if (root != null && root.IsChildOf(avatar.transform) && !prefixes.ContainsKey(root))
                    prefixes.Add(root, AnimationUtility.CalculateTransformPath(root, avatar.transform));
        }

        private sealed class Rebase
        {
            internal VirtualNode Node;
            internal readonly Dictionary<string, string> Before = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, string> After = new(StringComparer.Ordinal);
        }

        internal void Commit(AnimatorServicesContext services, Action flushAvatarPaths)
        {
            var entries = services.ControllerContext.Controllers;
            if (!entries.Keys.Any(key => AnimatorBindingRoot.For(avatar, key).Root != avatar.transform))
            { flushAvatarPaths(); return; }

            var map = services.ObjectPathRemapper.GetVirtualToRealPathMap();
            string Global(string path) => map.TryGetValue(path, out var moved) ? moved : path;
            var nodeRules = new Dictionary<VirtualNode, Dictionary<string, string>>();
            var rebases = new Dictionary<VirtualNode, Rebase>();
            foreach (var entry in entries)
            {
                var root = AnimatorBindingRoot.For(avatar, entry.Key).Root;
                if (root == null || !root.IsChildOf(avatar.transform))
                    throw new InvalidOperationException("An Animator binding root left the avatar during optimization.");
                bool relative = root != avatar.transform;
                string original = prefixes.TryGetValue(root, out var prefix) ? prefix :
                    services.ObjectPathRemapper.GetVirtualPathForObject(root);
                string current = AnimationUtility.CalculateTransformPath(root, avatar.transform);
                string Relative(string path)
                {
                    if (!relative) return Global(path);
                    string absolute = AnimatorBindingRoot.Join(original, path);
                    if (!map.TryGetValue(absolute, out var moved)) return path;
                    if (moved == null) return null;
                    if (moved == current) return "";
                    if (moved.StartsWith(current + "/", StringComparison.Ordinal)) return moved.Substring(current.Length + 1);
                    throw new InvalidOperationException("An animated object moved outside its Animator binding root: " + absolute);
                }

                foreach (var node in entry.Value.AllReachableNodes().Concat(entry.Value.Layers
                    .Select(layer => layer.AvatarMask).Where(mask => mask != null)))
                {
                    IEnumerable<string> paths;
                    if (node is VirtualClip clip && !clip.IsMarkerClip)
                        paths = clip.GetFloatCurveBindings().Concat(clip.GetObjectCurveBindings())
                            .Where(b => !(b.type == typeof(Animator) && string.IsNullOrEmpty(b.path))).Select(b => b.path).Distinct();
                    else if (node is VirtualAvatarMask mask) paths = mask.Elements.Keys;
                    else continue;
                    var rules = paths.ToDictionary(path => path, Relative, StringComparer.Ordinal);
                    if (nodeRules.TryGetValue(node, out var previous))
                    {
                        // NDMF clones source motions per owner. Explicit virtual-node
                        // sharing is valid only if all owners require the same rewrite.
                        if (rules.Any(pair => !previous.TryGetValue(pair.Key, out var value) || pair.Value != value))
                            throw new InvalidOperationException("A shared virtual animation requires different binding-root relocations.");
                        continue;
                    }
                    nodeRules.Add(node, rules);
                    if (!relative || rules.All(pair => pair.Value == Global(pair.Key))) continue;
                    var rebase = new Rebase { Node = node };
                    foreach (var pair in rules)
                    {
                        string absolute = AnimatorBindingRoot.Join(original, pair.Key);
                        rebase.Before.Add(pair.Key, absolute);
                        string remapped = Global(absolute);
                        if (remapped != null) rebase.After[remapped] = pair.Value;
                    }
                    rebases.Add(node, rebase);
                }
            }
            // Validate every owner before mutating shared nodes. SDK behaviour paths
            // remain avatar-relative and are remapped exactly once by NDMF itself.
            foreach (var rebase in rebases.Values) Rewrite(rebase.Node, rebase.Before);
            flushAvatarPaths();
            foreach (var rebase in rebases.Values) Rewrite(rebase.Node, rebase.After);
        }

        private static void Rewrite(VirtualNode node, Dictionary<string, string> rules)
        {
            string Path(string path) => rules.TryGetValue(path, out var moved) ? moved : path;
            if (node is VirtualClip clip) clip.EditPaths(Path);
            else if (node is VirtualAvatarMask mask)
            {
                var elements = new Dictionary<string, float>(StringComparer.Ordinal);
                foreach (var pair in mask.Elements)
                {
                    string path = Path(pair.Key);
                    if (path != null) elements[path] = pair.Value;
                }
                mask.Elements = elements.ToImmutableDictionary();
            }
        }

        internal void Validate()
        {
            foreach (var pair in captured)
            {
                if (pair.Key == null || pair.Key.avatar == null) continue;
                if (pair.Value != null && AnimatorBindingRoot.Refresh(pair.Key) == pair.Value) continue;
                throw new InvalidOperationException("Optimization changed the Animator animation binding root: " + pair.Key.name);
            }
        }
    }
}
