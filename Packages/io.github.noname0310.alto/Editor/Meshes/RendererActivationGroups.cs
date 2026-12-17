using System.Collections.Generic;
using Noname.AvatarTools.Analysis;
using UnityEngine;

namespace Noname.AvatarTools.Meshes
{
    // IDs are local to one immutable consumer graph. They only influence
    // packing cost. Unknown inputs must never be interpreted as equivalent.
    internal sealed class RendererActivationGroups
    {
        private readonly AvatarAnimationIndex index;
        private readonly Dictionary<Renderer, int> ids = new();
        private readonly List<List<MeshAnimationSignal>> groups = new();

        internal RendererActivationGroups(AvatarAnimationIndex index) => this.index = index;

        internal int Group(Renderer renderer)
        {
            if (renderer == null || index == null || index.UnsafeReason != null) return 0;
            if (ids.TryGetValue(renderer, out int id)) return id;
            var signals = new List<MeshAnimationSignal>();
            if (MeshMergeAnalysis.CollectVisibility(signals, renderer, index) != null)
                return ids[renderer] = 0;
            for (int i = 0; i < groups.Count; i++)
                if (MeshMergeAnalysis.SameActivation(signals, groups[i]))
                    return ids[renderer] = i + 1;
            groups.Add(signals);
            return ids[renderer] = groups.Count;
        }
    }
}
