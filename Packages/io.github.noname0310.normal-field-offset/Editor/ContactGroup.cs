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
        internal readonly HashSet<SMR> Inner;
        internal ContactDeformation First => Members[0];
        internal int Budget, Levels;

        internal ContactGroup(ContactDeformation c)
        {
            Inner = new HashSet<SMR>(c.InnerMeshes.Where(r => r != null));
            Add(c);
        }

        private void Add(ContactDeformation c)
        {
            Members.Add(c);
            foreach (var r in c.OuterMeshes)
                if (r != null)
                    Owners[r] = c;
            if (c.AdaptiveTessellation && c.AdditionalTriangles > 0)
            {
                Budget = Mathf.Max(Budget, c.AdditionalTriangles);
                Levels = Mathf.Max(Levels, Mathf.Clamp(c.SubdivisionLevels, 1, 3));
            }
        }

        internal bool Touches(SMR r) => r != null && (Inner.Contains(r) || Owners.ContainsKey(r));

        private bool CanShare(ContactDeformation c)
        {
            // A different displacement axis or a different sampling policy needs
            // a separate solve. A shell must have exactly one fit in a solve.
            return Inner.Count > 0 && Inner.SetEquals(c.InnerMeshes.Where(r => r != null)) &&
                   !c.OuterMeshes.Any(Touches) && !Inner.Overlaps(Owners.Keys) &&
                   First.BoneAxisBlend == c.BoneAxisBlend &&
                   First.FollowAnimatedShapes == c.FollowAnimatedShapes &&
                   (!c.FollowAnimatedShapes || First.ShapeSamples == c.ShapeSamples) &&
                   Owners.Count + c.OuterMeshes.Count <= 30;
        }

        internal static List<ContactGroup> Collect(IEnumerable<ContactDeformation> inputs)
        {
            var result = new List<ContactGroup>();
            foreach (var c in inputs)
            {
                if (c == null || !c.enabled || NormalFieldOffsetPlugin.IsEditorOnly(c.transform))
                    continue;
                ContactGroup match = null;
                // Never move a fit across a component which reads or writes one of
                // its surfaces (e.g. lining -> coat, then coat -> straps).
                for (int i = result.Count - 1; i >= 0; i--)
                {
                    var previous = result[i];
                    if (!c.InnerMeshes.Any(previous.Touches) && !c.OuterMeshes.Any(previous.Touches))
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
