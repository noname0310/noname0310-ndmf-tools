using System;
using System.Collections.Generic;
using System.IO;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Materials
{
    internal sealed class MaterialDrawLimitException : InvalidOperationException
    {
        internal MaterialDrawLimitException(string message, int maximumRows = 0) : base(message) =>
            MaximumRows = maximumRows;
        internal int MaximumRows { get; }
        internal ISet<string> ActiveBindings { get; set; }
    }

    // Unity 2022.3 D3D11 can successfully import and compile a fragment
    // program with >64 bound textures, yet render its error shader. This
    // check is independent of the API limit of 16 hardware samplers.
    // https://learn.microsoft.com/en-us/windows/win32/direct3d11/overviews-direct3d-11-resources-limits
    // Count the bindings in Unity's compiled artifact. A ShaderLab property
    // can be inactive, and a global can have no property declaration at all.
    internal sealed class MaterialTextureBudget
    {
        private const int MaximumTextures = 64;
        // Only approve ranges tested across vertex and fragment programs.
        // Unity's success flag alone is insufficient for large vertex tables.
        private const int MaximumNonFragmentTextures = 16;
        private readonly Dictionary<(int, int, GraphicsTier, ShaderType), int> peaks = new();
        private readonly Dictionary<(int, int, GraphicsTier), int> totals = new();
        private readonly Dictionary<(int, int, GraphicsTier), HashSet<string>> active = new();

        private const string LayoutKind = AnalysisCacheContracts.MaterialBindingLayout;
        private readonly ContentFactCache cache;
        private readonly string layoutKey;

        // Only Unity's successfully compiled resource layouts are facts.
        // A partial sweep can disprove a fit, but cannot certify a program.
        // Reapply the current per-stage and combined limits on every read.
        internal MaterialTextureBudget(ContentFactCache cache = null, string programKey = null)
        {
            if (cache == null || programKey == null) return;
            this.cache = cache;
            layoutKey = cache.Key(LayoutKind, programKey);
            if (!cache.TryRead(LayoutKind, layoutKey, ReadLayout, out var layout)) return;
            var check = new MaterialTextureBudget();
            try
            {
                foreach (var peak in layout.Stages)
                    check.Observe(layout.Subshader, layout.Pass, layout.Tier, peak.Stage, peak.Count);
            }
            catch (MaterialDrawLimitException limit)
            {
                limit.ActiveBindings = layout.Names;
                throw;
            }
        }

        private static (int Subshader, int Pass, GraphicsTier Tier, (ShaderType Stage, int Count)[] Stages,
            HashSet<string> Names) ReadLayout(BinaryReader reader)
        {
            int subshader = reader.ReadInt32(), pass = reader.ReadInt32();
            var tier = (GraphicsTier)reader.ReadInt32();
            var stages = new (ShaderType, int)[ContentFactCache.Count(reader, 16)];
            for (int i = 0; i < stages.Length; i++)
                stages[i] = ((ShaderType)reader.ReadInt32(), ContentFactCache.Count(reader, 4096));
            var names = new HashSet<string>(StringComparer.Ordinal);
            int count = ContentFactCache.Count(reader, 4096);
            for (int i = 0; i < count; i++) names.Add(reader.ReadString());
            return (subshader, pass, tier, stages, names);
        }

        private void SaveLayout(int subshader, int pass, GraphicsTier tier, ShaderType stage, int count, ISet<string> names)
        {
            if (layoutKey == null || names.Count > 4096) return;
            cache.Store(LayoutKind, layoutKey, writer =>
            {
                writer.Write(subshader); writer.Write(pass); writer.Write((int)tier);
                bool Include((int, int, GraphicsTier, ShaderType) key) =>
                    key.Item1 == subshader && key.Item2 == pass && key.Item3 == tier && key.Item4 != stage;
                int size = 1;
                foreach (var key in peaks.Keys) if (Include(key)) size++;
                writer.Write(size);
                foreach (var entry in peaks)
                {
                    if (!Include(entry.Key)) continue;
                    writer.Write((int)entry.Key.Item4); writer.Write(entry.Value);
                }
                writer.Write((int)stage); writer.Write(count);
                writer.Write(names.Count);
                foreach (string name in names) writer.Write(name ?? "");
            });
        }

        // A resource limit is a safety check, not an optimization heuristic.
        // Use actual bindings from one pass and tier at a time to plan sharing,
        // even when stripping makes the original layout fit the hard limit.
        // The hint never accepts a shader or replaces full variant validation.
        private const string ProbeKind = AnalysisCacheContracts.MaterialBindingProbe;

        internal static bool PreferCachedDefaults(ContentFactCache cache, string programKey,
            Func<ISet<string>, bool> prefer)
        {
            if (prefer == null || cache == null || programKey == null) return false;
            return cache.TryRead(ProbeKind, cache.Key(ProbeKind, programKey), reader =>
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                int count = ContentFactCache.Count(reader, 4096);
                for (int i = 0; i < count; i++) names.Add(reader.ReadString());
                return names;
            }, out var bindings) && prefer(bindings);
        }

        internal bool PreferObservedDefaults(string programKey, Func<ISet<string>, bool> prefer)
        {
            if (prefer == null) return false;
            var order = new List<(int, int, GraphicsTier)>();
            foreach (var pass in active.Keys) if (totals.ContainsKey(pass)) order.Add(pass);
            order.Sort((a, b) =>
            {
                int result = totals[b].CompareTo(totals[a]);
                return result != 0 ? result : a.CompareTo(b);
            });
            foreach (var pass in order)
            {
                var bindings = active[pass];
                if (bindings.Count < 2 || !prefer(bindings)) continue;
                if (cache != null && programKey != null && bindings.Count <= 4096)
                {
                    cache.Store(ProbeKind, cache.Key(ProbeKind, programKey), writer =>
                    {
                        writer.Write(bindings.Count);
                        foreach (string name in bindings) writer.Write(name ?? "");
                    });
                }
                return true;
            }
            return false;
        }

        internal void Observe(int subshader, int pass, GraphicsTier tier, ShaderType stage,
            ShaderData.VariantCompileInfo program, MaterialStageValidation certificate = null, bool probe = false)
        {
            int count = program.TextureBindings?.Length ?? 0;
            if (count == 0) return;
            var bindings = new string[count];
            for (int i = 0; i < count; i++) bindings[i] = program.TextureBindings[i].Name;
            ObserveBindings(subshader, pass, tier, stage, count, bindings, program.Success);
            if (program.Success) certificate?.Record(tier, count, bindings, probe);
        }

        internal void ObserveBindings(int subshader, int pass, GraphicsTier tier, ShaderType stage, int count,
            string[] bindings, bool success)
        {
            var key = (subshader, pass, tier);
            if (!active.TryGetValue(key, out var names))
                active.Add(key, names = new HashSet<string>(StringComparer.Ordinal));
            foreach (string name in bindings) names.Add(name);
            try { Observe(subshader, pass, tier, stage, count); }
            catch (MaterialDrawLimitException limit)
            {
                // This overload receives a successful Unity compilation.
                // Never store a failed compile or an incomplete positive proof.
                if (success) SaveLayout(subshader, pass, tier, stage, count, names);
                limit.ActiveBindings = names;
                throw;
            }
        }

        internal void Observe(int subshader, int pass, GraphicsTier tier, ShaderType stage, int count)
        {
            // Stage-local keywords can vary independently. Use the largest
            // layout per stage in this pass and tier. Never add alternative
            // variants, different passes, or different tiers together.
            var key = (subshader, pass, tier, stage);
            peaks.TryGetValue(key, out int old);
            if (count <= old) return;
            var group = (subshader,pass,tier);
            totals.TryGetValue(group, out int total);
            int limit = stage == ShaderType.Fragment ? MaximumTextures : MaximumNonFragmentTextures;
            if (count > limit || total - old > MaximumTextures - count)
                throw new MaterialDrawLimitException($"texture binding budget exceeded in subshader {subshader}, pass {pass}, {tier} " +
                    $"({stage} {count}/{limit}, combined {total - old + count}/{MaximumTextures})");
            totals[group] = total - old + count;
            peaks[key] = count;
        }
    }
}
