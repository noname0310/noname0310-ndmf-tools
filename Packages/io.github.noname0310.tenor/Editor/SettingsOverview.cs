using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Build;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // Inspect existing components only. Constructing an NDMF BuildContext
    // for an inspector would modify the scene and run other plugins.
    internal sealed class SettingsOverview
    {
        internal readonly struct Row
        {
            internal readonly string Name, Pending;
            internal readonly ALTOMaterialAtlas Atlas;
            internal readonly int Owners, AtlasCount;

            internal Row(string name, ALTOMaterialAtlas atlas, int count, int owners, string pending)
            {
                Name = name;
                Atlas = atlas;
                AtlasCount = count;
                Owners = owners;
                Pending = pending;
            }

            internal bool SameChoices(Row other) => Atlas == other.Atlas && AtlasCount == other.AtlasCount &&
                Owners == other.Owners && Pending == other.Pending;
        }

        internal readonly List<Row> Rows = new();
        internal bool UsesDefault => Rows.Any(r => r.AtlasCount == 0);
        internal bool HasAtlas => Rows.Any(r => r.AtlasCount > 0);

        internal SettingsOverview(TENORTextureOptimizer setting)
        {
            var avatar = setting.FindDescriptor();
            var root = avatar != null ? avatar.transform : setting.transform.root;
            var profiles = root.GetComponentsInChildren<TENORTextureOptimizer>(true);
            var atlases = root.GetComponentsInChildren<ALTOMaterialAtlas>(true);
            Add(BuildTarget.StandaloneWindows64, "PC");
            Add(BuildTarget.Android, "Android");
            Add(BuildTarget.iOS, "iOS");

            void Add(BuildTarget platform, string label)
            {
                try
                {
                    if (!OptimizationSettingsPreview.Includes(setting, platform, out var warning)) return;
                    bool Applies(ALTOOptimizationComponent c)
                    {
                        bool active = OptimizationSettingsPreview.Includes(c, platform, out var pending);
                        if (active) warning ??= pending;
                        return active;
                    }

                    var selected = atlases.Where(Applies).ToArray();
                    int count = profiles.Count(p => (p.OptimizeTextures || p.ShareTextures ||
                        p.PackMaterialTextures || p.CreateBaseColorAtlas) && Applies(p));
                    var row = new Row(label, selected.FirstOrDefault(), selected.Length, count, warning);
                    if (Rows.Count != 0 && Rows[Rows.Count - 1].SameChoices(row))
                        Rows[Rows.Count - 1] = new Row(Rows[Rows.Count - 1].Name + " + " + label,
                            row.Atlas, row.AtlasCount, row.Owners, row.Pending);
                    else Rows.Add(row);
                }
                catch (InvalidOperationException e)
                {
                    Rows.Add(new Row(label, null, -1, 0, e.Message));
                }
            }
        }
    }
}
