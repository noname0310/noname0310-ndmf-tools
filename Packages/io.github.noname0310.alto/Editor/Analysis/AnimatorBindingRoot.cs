using System;
using System.Collections.Generic;
using System.Reflection;
using Noname.AvatarTools.BlendShapeOptimization;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Analysis
{
    // Unity may bind ordinary curves below the Animator when its Avatar matches a
    // nested skeleton. The empty-path Animator binding still belongs to the owner.
    // Behavior reference: https://github.com/anatawa12/AvatarOptimizer/pull/1832
    // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Animator-avatarRoot.html
    internal readonly struct AnimatorBindingRoot : IEquatable<AnimatorBindingRoot>
    {
        internal readonly Animator Animator;
        internal readonly Transform Root;

        private AnimatorBindingRoot(Animator animator, Transform root)
        { Animator = animator; Root = root; }

        internal static AnimatorBindingRoot For(GameObject avatar, object owner)
        {
            var animator = owner is Animator component ? component : avatar.GetComponent<Animator>();
            return new AnimatorBindingRoot(animator, Current(animator) ?? avatar.transform);
        }

        internal static Transform Current(Animator animator)
        {
            if (animator == null) return null;
            if (animator.avatar == null) return animator.transform;
            var root = animator.avatarRoot;
            return root != null ? root : animator.transform;
        }

        internal Transform ForBinding(EditorCurveBinding binding) =>
            Animator != null && binding.type == typeof(Animator) && string.IsNullOrEmpty(binding.path)
                ? Animator.transform : Root;

        internal List<Transform> Resolve(Transform avatar, EditorCurveBinding binding,
            IReadOnlyDictionary<string, string> paths) => ResolvePath(avatar, ForBinding(binding), binding.path, paths);

        internal static List<Transform> ResolvePath(Transform avatar, Transform root, string path,
            IReadOnlyDictionary<string, string> paths)
        {
            if (root == null) return new List<Transform>();
            if (root == avatar || paths == null || string.IsNullOrEmpty(path))
                return AnimationUsage.ResolveHierarchy(avatar, root, path, paths);

            // NDMF's path map is avatar-relative; a child Animator's clip is not.
            // Use the root's original aliases, including ancestors moved earlier
            // in this epoch. Never interpret the relative path as an avatar path.
            string current = AnimationUtility.CalculateTransformPath(root, avatar);
            List<Transform> targets = null;
            foreach (var pair in paths)
            {
                if (pair.Value != current) continue;
                string absolute = Join(pair.Key, path);
                if (!paths.ContainsKey(absolute)) continue;
                targets ??= new List<Transform>();
                foreach (var target in AnimationUsage.ResolveHierarchy(avatar, avatar, absolute, paths))
                    if (!targets.Contains(target)) targets.Add(target);
            }
            return targets ?? AnimationUsage.ResolveHierarchy(avatar, root, path, null);
        }

        internal static string Join(string root, string path) => string.IsNullOrEmpty(root) ? path :
            string.IsNullOrEmpty(path) ? root : root + "/" + path;

        public bool Equals(AnimatorBindingRoot other) => Animator == other.Animator && Root == other.Root;
        public override bool Equals(object obj) => obj is AnimatorBindingRoot other && Equals(other);
        public override int GetHashCode() => (Animator != null ? Animator.GetInstanceID() : 0) * 397 ^
            (Root != null ? Root.GetInstanceID() : 0);

        private static readonly MethodInfo RebindWithoutDefaults = typeof(Animator).GetMethod("Rebind",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(bool) }, null);

        // Only called on the build clone at an animation-service boundary. Reading
        // avatarRoot inside a hot query is cheap; rebinding on every query is not.
        internal static Dictionary<Animator, Transform> Capture(GameObject avatar)
        {
            var result = new Dictionary<Animator, Transform>();
            foreach (var animator in avatar.GetComponentsInChildren<Animator>(true))
            {
                if (animator.avatar != null) Refresh(animator);
                result.Add(animator, Current(animator));
            }
            return result;
        }

        internal static Transform Refresh(Animator animator)
        {
            if (animator == null) return null;
            if (animator.avatar == null) return animator.transform;
            if (RebindWithoutDefaults == null)
                throw new InvalidOperationException("Cannot refresh the Animator binding root without writing animated defaults.");
            var inactive = new List<GameObject>();
            for (var node = animator.transform; node != null; node = node.parent)
                if (!node.gameObject.activeSelf) inactive.Add(node.gameObject);
            try
            {
                for (int i = inactive.Count - 1; i >= 0; i--) inactive[i].SetActive(true);
                RebindWithoutDefaults.Invoke(animator, new object[] { false });
                return Current(animator);
            }
            finally
            {
                foreach (var node in inactive) if (node != null) node.SetActive(false);
            }
        }
    }
}
