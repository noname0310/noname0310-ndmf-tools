using nadena.dev.ndmf;
using UnityEngine;

namespace Noname.AvatarTools
{
    [AddComponentMenu("Noname/ALTO Optimization Platform Filter")]
    [DisallowMultipleComponent]
    public sealed class ALTOOptimizationPlatformFilter : MonoBehaviour, INDMFEditorOnly
    {
        [Tooltip("Limit ALTO settings and compatible extensions on this object and its descendants to the selected platforms. Nested filters intersect. Avatar objects are retained.")]
        public OptimizationPlatforms ApplyOnPlatforms = OptimizationPlatforms.Android;

        /// <summary>Intersect the enabled filters between a setting and its avatar, inclusive.</summary>
        public static OptimizationPlatforms PlatformsFor(Transform setting, Transform avatar) =>
            PlatformsFor(setting, avatar, out _);

        public static OptimizationPlatforms PlatformsFor(Transform setting, Transform avatar, out bool filtered)
        {
            var platforms = OptimizationPlatforms.All;
            filtered = false;
            for (var current = setting; current != null; current = current.parent)
            {
                if (current.TryGetComponent<ALTOOptimizationPlatformFilter>(out var filter) && filter.enabled)
                {
                    platforms &= filter.ApplyOnPlatforms;
                    filtered = true;
                }
                if (current == avatar) break;
            }
            return platforms;
        }
    }
}
