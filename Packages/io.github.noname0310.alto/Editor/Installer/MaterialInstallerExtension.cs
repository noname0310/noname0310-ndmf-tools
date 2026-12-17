using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Noname.AvatarTools.Installer
{
    /// <summary>
    /// Opt-in material processors installed alongside the common material component.
    /// Register once from an editor assembly. Loading a package never silently
    /// enables its extra processing or changes an existing avatar.
    /// </summary>
    public sealed class MaterialInstallerExtension
    {
        private static readonly SortedDictionary<string, MaterialInstallerExtension> Items = new(StringComparer.Ordinal);
        internal static IEnumerable<MaterialInstallerExtension> Available => Items.Values;
        internal readonly string Key, Label, Explanation;
        internal readonly OptimizationPlatforms Platforms;
        internal readonly Type ComponentType;
        private readonly Action<ALTOOptimizationComponent, ALTOTraceAndOptimizeMaterials> configure;
        private readonly Action<GameObject, OptimizationPlatforms, int?> installSeparately;
        internal readonly Func<ALTOOptimizationComponent, int?> ReadAtlasPages;

        private MaterialInstallerExtension(string key, string label, string explanation, Type component,
            OptimizationPlatforms platforms, Action<ALTOOptimizationComponent, ALTOTraceAndOptimizeMaterials> configure,
            Action<GameObject, OptimizationPlatforms, int?> installSeparately,
            Func<ALTOOptimizationComponent, int?> readAtlasPages)
        {
            Key = key;
            Label = label;
            Explanation = explanation;
            ComponentType = component;
            Platforms = platforms;
            this.configure = configure;
            this.installSeparately = installSeparately;
            ReadAtlasPages = readAtlasPages;
        }

        /// <summary>
        /// Use configure to add a component to the common material settings, or
        /// installSeparately to install an independent preset on the avatar.
        /// The latter receives the selected build targets and runs inside Undo.
        /// It must respect explicit atlas choices, including an omitted atlas.
        /// An atlas provider can use installWithAtlas instead. Its final argument
        /// is the page limit for the installer-created mobile group, or null
        /// when the installer does not request delegated layout. readAtlasPages
        /// reports the limit for a previously installed profile, if enabled.
        /// </summary>
        public static void Register<T>(string id, string label, string explanation, OptimizationPlatforms platforms,
            Action<T, ALTOTraceAndOptimizeMaterials> configure = null,
            Action<GameObject, OptimizationPlatforms> installSeparately = null,
            Action<GameObject, OptimizationPlatforms, int?> installWithAtlas = null,
            Func<T, int?> readAtlasPages = null) where T : ALTOOptimizationComponent
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(label) || typeof(T).IsAbstract ||
                configure != null && (installSeparately != null || installWithAtlas != null) ||
                installSeparately != null && installWithAtlas != null ||
                (readAtlasPages == null) != (installWithAtlas == null) || platforms == OptimizationPlatforms.None ||
                (platforms & ~OptimizationPlatforms.All) != 0 ||
                installSeparately == null && installWithAtlas == null && platforms != OptimizationPlatforms.All &&
                !typeof(ALTOPlatformOptimizationComponent).IsAssignableFrom(typeof(T)))
                throw new ArgumentException("Invalid material installer extension.");
            if (Items.TryGetValue(id, out var item) && item.ComponentType != typeof(T))
                throw new ArgumentException("A different material component already registered the same ID.");
            if (installSeparately != null)
                installWithAtlas = (avatar, targets, _) => installSeparately(avatar, targets);
            Items[id] = new MaterialInstallerExtension(id, label, explanation, typeof(T), platforms,
                (component, materials) => configure?.Invoke((T)component, materials), installWithAtlas,
                readAtlasPages == null ? null : component => readAtlasPages((T)component));
        }

        // A standalone processor can predate the ALTO installation. Preserve
        // its prefab instance and settings without blocking the rest of the setup.
        internal static bool Independent(Component component)
        {
            // A filter can live on the independent preset's parent. The
            // installer still checks all settings beneath the filter, so an
            // actual ALTO optimizer in a shared branch still prevents duplicates.
            foreach (var entry in Items.Values)
            {
                if (entry.installSeparately == null) continue;
                if (entry.ComponentType.IsInstanceOfType(component)) return true;
                if (component is ALTOOptimizationPlatformFilter &&
                    component.GetComponentInChildren(entry.ComponentType, true) != null) return true;
            }
            return false;
        }

        internal Component Existing(InstallerDraft draft) =>
            installSeparately != null && draft.Avatar != null
                ? draft.Avatar.GetComponentInChildren(ComponentType, true) : null;

        internal static bool Eligible(InstallerDraft draft, MaterialInstallerExtension extension) =>
            draft.IncludeCommon && (!draft.CommonMobileOnly || (extension.Platforms & ~OptimizationPlatforms.PC) != 0);

        internal static IEnumerable<MaterialInstallerExtension> Selected(InstallerDraft draft) =>
            Available.Where(item => Eligible(draft, item) && draft.AdditionalMaterials.Contains(item.Key) &&
                item.Existing(draft) == null);

        internal static bool RequestsLayout(InstallerDraft draft) =>
            draft.IncludeMobile && draft.CreateMaterialAtlas && draft.ExistingAtlases != ExistingAtlasPolicy.Chain;

        internal static MaterialInstallerExtension SelectedLayout(InstallerDraft draft) =>
            RequestsLayout(draft) ? Selected(draft).FirstOrDefault(item =>
                item.ReadAtlasPages != null && (item.Platforms & AvatarInstaller.Mobile) != 0) : null;

        // Run inside the installer's Undo transaction, after committing
        // the settings instance to the selected avatar's scene.
        internal static void InstallIndependent(InstallerDraft draft)
        {
            var layout = SelectedLayout(draft);
            foreach (var item in Selected(draft).ToArray())
                item.installSeparately?.Invoke(draft.Avatar.gameObject, item.Platforms &
                    (draft.CommonMobileOnly ? AvatarInstaller.Mobile : OptimizationPlatforms.All),
                    item == layout ? Math.Max(1, draft.MaximumAtlasPages) : (int?)null);
        }

        internal static void Install(InstallerDraft draft, ALTOTraceAndOptimizeMaterials materials)
        {
            foreach (var item in Selected(draft))
            {
                if (item.installSeparately != null) continue;
                var instance = (ALTOOptimizationComponent)materials.gameObject.AddComponent(item.ComponentType);
                if (instance == null) throw new InvalidOperationException("Could not add " + item.Label + ".");
                instance.ScopeRoot = materials.ScopeRoot;
                if (instance is ALTOPlatformOptimizationComponent policy) policy.ApplyOnPlatforms = item.Platforms;
                item.configure(instance, materials);
            }
        }
    }
}
