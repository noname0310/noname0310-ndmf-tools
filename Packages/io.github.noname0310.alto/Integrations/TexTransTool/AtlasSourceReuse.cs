using System;
using System.Collections.Generic;
using nadena.dev.ndmf;
using Noname.AvatarTools.Build;
using UnityEngine;

namespace Noname.AvatarTools.MaterialAtlas
{
    // Decide after TexTransTool has chosen the actual page height and format.
    // A single renderer can connect several pages through a shared UV buffer.
    // Keep or replace that entire connected set together.
    internal static class AtlasSourceReuse
    {
        internal static void Resolve(BuildContext context, MaterialAtlasState state, TexTransAtlasState backend)
        {
            if (state.DefaultOwner == null) return;
            var groups = state.Recipe.MergeGroups;
            var target = context.GetState<OptimizationBuildEnvironment>().Target;
            var sources = new Texture2D[groups.Count];
            var outputs = new Texture2D[groups.Count];
            var eligible = new bool[groups.Count];
            for (int g = 0; g < groups.Count; g++)
                eligible[g] = groups[g].TextureMappings.Count == 1;

            foreach (var plan in state.Plans)
            {
                var actual = plan.Renderer.sharedMaterials;
                if (actual.Length != plan.Groups.Length)
                    throw new InvalidOperationException("TexTransTool changed the final atlas material-slot interface.");
                for (int slot = 0; slot < plan.Groups.Length; slot++)
                {
                    int g = plan.Groups[slot];
                    if (g < 0 || !eligible[g]) continue;
                    var original = plan.Materials[slot];
                    var mapping = groups[g].TextureMappings[0];
                    var input = original.HasTexture(mapping.SourceProperty)
                        ? original.GetTexture(mapping.SourceProperty) as Texture2D : null;
                    // The private TTT carrier uses _MainTex for channel zero.
                    var atlas = actual[slot].GetTexture("_MainTex") as Texture2D;
                    if (input == null || atlas == null || input.isDataSRGB != atlas.isDataSRGB ||
                        !plan.UvDomain.Equals(new Rect(0, 0, 1, 1)) ||
                        !original.GetTextureScale(mapping.SourceProperty).Equals(Vector2.one) ||
                        !original.GetTextureOffset(mapping.SourceProperty).Equals(Vector2.zero) ||
                        sources[g] != null && (sources[g] != input || outputs[g] != atlas))
                    {
                        eligible[g] = false;
                        continue;
                    }
                    sources[g] = input;
                    outputs[g] = atlas;
                }
            }
            for (int g = 0; g < groups.Count; g++)
                eligible[g] = eligible[g] && sources[g] != null &&
                    state.DefaultOwner.PreferOriginalAtlasTexture(sources[g], outputs[g], target);
            RequireWholeRenderers(state.Plans, eligible);
            for (int g = 0; g < groups.Count; g++)
            {
                if (!eligible[g]) continue;
                backend.Reused.Add(g, sources[g]);
                context.GetState<OptimizationBuildReport>().Messages.Add(
                    "Kept the original texture and UVs for " + groups[g].Name + ".");
            }
        }

        internal static void RequireWholeRenderers(IEnumerable<AtlasRendererPlan> plans, bool[] eligible)
        {
            var consumers = new List<int[]>[eligible.Length];
            foreach (var plan in plans)
                foreach (int group in plan.Groups)
                    if (group >= 0) (consumers[group] ??= new List<int[]>()).Add(plan.Groups);

            var pending = new Queue<int[]>();
            var scheduled = new HashSet<int[]>();
            foreach (var plan in plans)
                foreach (int group in plan.Groups)
                {
                    if (group >= 0 && eligible[group]) continue;
                    if (scheduled.Add(plan.Groups)) pending.Enqueue(plan.Groups);
                    break;
                }
            while (pending.Count != 0)
                foreach (int group in pending.Dequeue())
                {
                    if (group < 0 || !eligible[group]) continue;
                    eligible[group] = false;
                    foreach (var slots in consumers[group])
                        if (scheduled.Add(slots)) pending.Enqueue(slots);
                }
        }
    }
}
