using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.BlendShapeOptimization;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Meshes;
using Noname.AvatarTools.ObjectOptimization;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    internal static class MaterialDrawOptimization
    {
        private static readonly ShaderInputQuery DrawIds = new(new ShaderInputQuery.Semantic("SV_PrimitiveID"),
            new ShaderInputQuery.Semantic("SV_InstanceID"));
        private static readonly ShaderInputQuery OriginalColors = new(new ShaderInputQuery.Semantic("COLOR", 0));

        private static readonly ShaderInputQuery ColorAlpha = new(8, new ShaderInputQuery.Semantic("COLOR", 0));

        private sealed class Pending : IDisposable
        {
            internal readonly MaterialRowMesh.Group Group = new();
            internal MaterialRowBindings Data;
            internal MaterialDrawAssets Pool;
            internal Shader Shader;
            internal string Detail;
            internal int RetainedQueue = -1;
            internal readonly HashSet<Object> Generated = new();
            internal void Save(Action<Object> save)
            {
                if (Group.OriginalMaterial) return;
                Data.Save(save); Pool.Save(Shader, save);
                foreach (var asset in Generated) save(asset);
                save(Group.Material); Group.Material = null;
            }
            public void Dispose()
            {
                if (!Group.OriginalMaterial && Group.Material != null) Object.DestroyImmediate(Group.Material);
                Group.Encoding?.Dispose();
                Data?.Dispose();
            }
        }

        private sealed class Result : IDisposable
        {
            internal readonly List<Pending> Pending = new();
            internal readonly MaterialSlotRelocation Relocation = new();
            internal Renderer Renderer;
            internal Mesh Source, Mesh;
            internal MaterialRowMesh Layout;
            internal Material[] Materials;
            internal int Extra, Saved;
            internal void Commit(Action<Object> save, BlendShapeProvenance shapes, IList<string> log)
            {
                foreach (var pending in Pending) pending.Save(save);
                save(Mesh);
                if (Renderer is SkinnedMeshRenderer skinned)
                {
                    shapes?.RecordMeshRewrite(skinned, Source, Mesh);
                    skinned.sharedMesh = Mesh;
                }
                else Renderer.GetComponent<MeshFilter>().sharedMesh = Mesh;
                Mesh = null;
                Renderer.sharedMaterials = Materials;
                log?.Add($"Material draws on {Renderer.name}: removed {Saved} slots, added {Extra} vertices. " +
                    string.Join(" / ", Pending.Select(p => p.Detail)));
            }
            public void Dispose()
            {
                foreach (var pending in Pending) pending.Dispose();
                if (Mesh != null) Object.DestroyImmediate(Mesh);
            }
        }

        internal static OptimizationChanges Apply(MaterialOutputInputs inputs, MaterialMergeStrategy strategy,
            MeshOptimizationState meshes, BlendShapeProvenance shapes, Action<Object> save, IList<string> diagnostics,
            MaterialOutputProcessor processor = null, OptimizationBuildScope processorScope = null)
        {
            if (inputs.Issue != null || !SharedShaderConstantSource.SupportedTarget(inputs.Target)) return default;
            var avatar = inputs.Avatar;
            var candidates = avatar.GetComponentsInChildren<Renderer>(true).Where(renderer =>
                (renderer is MeshRenderer || renderer is SkinnedMeshRenderer) && renderer.sharedMaterials.Length > 1 &&
                !renderer.HasPropertyBlock() && (meshes == null || (!meshes.Preserved.Contains(ObjectRegistry.GetReference(renderer)) &&
                !MeshOptimizationPass.InputProtected(meshes, renderer, out _) &&
                (meshes.Scope == null || meshes.Scope.Contains(renderer.transform))))).ToArray();
            if (candidates.Length == 0) return default;
            var references = AvatarDependencyGraph.Create(avatar, inputs.Index, new ObjectOptimizationState
                { Scope = new OptimizationBuildScope { Root = avatar.transform } }, false, inputs.Shaders, inputs.References);
            if (references.UnsafeReason != null) return default;
            using var pool = new MaterialDrawAssets();
            var pending = new List<Result>();
            var saved = new HashSet<Object>();
            void SaveOnce(Object obj)
            {
                if (saved.Contains(obj)) return;
                save(obj);
                saved.Add(obj);
            }
            var view = new AvatarMaterialAnalysis(inputs);
            MaterialQueueOrder queueOrder = null;
            var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
            void Retain(string reason)
            {
                if (reason == null) return;
                reasons.TryGetValue(reason, out int old); reasons[reason] = old + 1;
            }
            try
            {
                foreach (var renderer in candidates)
                {
                    if (renderer.isPartOfStaticBatch || renderer.lightmapIndex >= 0 || renderer.realtimeLightmapIndex >= 0 ||
                        renderer.GetComponent<Cloth>() != null || renderer is MeshRenderer rigid && rigid.additionalVertexStreams != null)
                    { Retain("external geometry stream"); continue; }
                    var writers = inputs.Inputs(renderer);
                    if (writers.Unknown || writers.ChangesMesh ||
                        writers.Properties.Any(p => p.StartsWith(MaterialRowBindings.Prefix, StringComparison.Ordinal)))
                    { Retain("animated or indeterminate slot layout"); continue; }
                    var mesh = MeshReduction.MeshReductionPass.MeshOf(renderer);
                    if (mesh == null || !mesh.isReadable || mesh.vertexCount == 0 ||
                        mesh.subMeshCount < 2 || mesh.subMeshCount > renderer.sharedMaterials.Length || mesh.subMeshCount > 256 ||
                        Enumerable.Range(0, mesh.subMeshCount).Any(i => mesh.GetBaseVertex(i) != 0 ||
                            mesh.GetTopology(i) != MeshTopology.Triangles || mesh.GetIndexCount(i) == 0))
                    { Retain("unsupported mesh or missing material slots"); continue; }
                    if (renderer is MeshRenderer && inputs.Index.ForObject(renderer.GetComponent<MeshFilter>()).Any())
                    { Retain("animated mesh filter"); continue; }
                    var original = renderer.sharedMaterials;
                    bool reorder = meshes != null && meshes.Enabled &&
                        (meshes.PermissionsFor(renderer) & MeshOptimizationPermissions.MaterialSlotReordering) != 0;
                    var result = new Result { Renderer = renderer, Source = mesh }; pending.Add(result);
                    try
                    {
                        string issue = result.Relocation.Capture(inputs, references, renderer, writers, mesh, original);
                        if (issue != null) { Retain(issue); continue; }
                        var encoder = processorScope?.Contains(renderer.transform) != false
                            ? processor?.GetDrawEncoder(view, renderer) : null;
                        var permissions = meshes?.Enabled == true ? meshes.PermissionsFor(renderer) : default;
                        bool externalOrder = (permissions & MeshOptimizationPermissions.ExternalRenderQueueChanges) != 0;
                        if (externalOrder) queueOrder ??= new MaterialQueueOrder(inputs, meshes);
                        Plan(inputs, strategy, renderer, writers, mesh, original, result, reorder, Retain, pool, view, encoder,
                            permissions, externalOrder ? queueOrder : null);
                        if (result.Pending.Count == 0) continue;
                        var layout = new MaterialRowMesh(mesh, original, result.Pending.Select(p => p.Group).ToArray());
                        if (!result.Relocation.Prepare(layout, mesh.subMeshCount, original.Length))
                        { Retain("conflicting material-slot animation"); continue; }
                        if (layout.ExtraVertices > 0 && (strategy != MaterialMergeStrategy.MinimizeMaterialSlots &&
                            (layout.ChangesIndexWidth || layout.ExtraVertices > Math.Max(16, mesh.vertexCount / 20)) ||
                            result.Pending.SelectMany(p => p.Group.Slots).Any(slot =>
                                inputs.Shaders.MeshInputs.Issue(original[slot], renderer, inputs.Index, ShaderInputQuery.VertexId, inputs.Target) != null)))
                        { Retain("vertex identity or split cost"); continue; }
                        result.Layout = layout;
                    }
                    catch (Exception e) when (Recoverable(e)) { Retain(e.Message); }
                }
                var plans = pending.Where(r => r.Layout != null).ToArray();
                var encodings = plans.SelectMany(r => r.Pending).Select(p => p.Group.Encoding)
                    .Where(encoding => encoding != null).ToArray();
                bool ready = true;
                if (encodings.Length > 0)
                {
                    try { processor.PrepareDraws(Array.AsReadOnly(encodings)); }
                    catch (Exception e) when (Recoverable(e)) { ready = false; Retain(e.Message); }
                }
                foreach (var result in plans)
                {
                    if (!ready && result.Pending.Any(p => p.Group.Encoding != null)) continue;
                    var layout = result.Layout;
                    var original = result.Renderer.sharedMaterials;
                    try
                    {
                        result.Mesh = layout.Build();
                        foreach (var draw in result.Pending)
                        {
                            if (draw.Group.Encoding == null) continue;
                            var material = draw.Group.Material;
                            int queue = material.renderQueue;
                            draw.Group.Encoding.Apply(material, asset =>
                            {
                                if (asset == null || EditorUtility.IsPersistent(asset))
                                    throw new InvalidOperationException("encoder returned a null or persistent resource");
                                draw.Generated.Add(asset);
                            });
                            if (material.shader != draw.Shader || material.renderQueue != queue ||
                                !VrcFallbackPropertyContract.SameSelection(original[draw.Group.Slots[0]], material))
                                throw new InvalidOperationException("encoded material changed shader selection");
                        }
                        result.Materials = layout.Groups.Select(g => g.Material).Concat(original.Skip(result.Source.subMeshCount)).ToArray();
                        result.Saved = original.Length - result.Materials.Length;
                        result.Extra = layout.ExtraVertices;
                    }
                    catch (Exception e) when (Recoverable(e)) { Retain(e.Message); }
                }
                if (reasons.Count > 0) diagnostics?.Add("Material draws retained: " +
                    string.Join(", ", reasons.OrderByDescending(r => r.Value).Take(12).Select(r => r.Key + " (" + r.Value + ")")));
                var owners = new HashSet<Object>(); int removed = 0;
                bool animated = false;
                foreach (var result in pending)
                {
                    if (result.Mesh == null || result.Saved <= 0) continue;
                    result.Commit(SaveOnce, shapes, diagnostics); removed += result.Saved;
                    foreach (var draw in result.Pending)
                    {
                        if (draw.RetainedQueue < 0) continue;
                        // The retained queue becomes a barrier for the rest
                        // of this build, even if a later pass clones its material.
                        meshes.CombinedRenderQueues.Add(draw.RetainedQueue);
                    }
                    result.Relocation.Apply(result.Renderer, owners);
                    animated |= result.Relocation.ChangesAnimation;
                    owners.Add(result.Renderer);
                    if (result.Renderer is MeshRenderer) owners.Add(result.Renderer.GetComponent<MeshFilter>());
                }
                return removed == 0 ? default : new OptimizationChanges(removed, AnalysisDomain.Meshes |
                    AnalysisDomain.Materials | AnalysisDomain.ShaderSources | (animated ? AnalysisDomain.Animation : AnalysisDomain.None),
                    owners, preservesParameterFlow: true);
            }
            finally
            {
                view.Close();
                foreach (var result in pending)
                {
                    foreach (var draw in result.Pending)
                        foreach (var asset in draw.Generated)
                            if (asset != null && !saved.Contains(asset) && !EditorUtility.IsPersistent(asset))
                                Object.DestroyImmediate(asset);
                    result.Dispose();
                }
            }
        }

        private static bool Recoverable(Exception e) => e is PpException || e is InvalidOperationException || e is ArgumentException ||
            e is NotSupportedException || e is System.IO.IOException || e is UnityException || e is OverflowException;

        private static void Plan(MaterialOutputInputs inputs, MaterialMergeStrategy strategy, Renderer renderer,
            MaterialOutputInputs.Writers writers, Mesh mesh, Material[] original,
            Result result, bool reorder, Action<string> retain, MaterialDrawAssets pool,
            AvatarMaterialAnalysis view, MaterialDrawEncoder encoder, MeshOptimizationPermissions permissions,
            MaterialQueueOrder queueOrder)
        {
            // Unity renders surplus materials over the last submesh. Keep
            // that entire tail in place, including its original vertex IDs.
            // https://docs.unity3d.com/2022.3/Documentation/Manual/class-MeshRenderer.html
            int limit = original.Length > mesh.subMeshCount ? mesh.subMeshCount - 1 : mesh.subMeshCount;
            var reserved = new bool[limit];
            for (int i = 0; i < limit; i++) reserved[i] = result.Relocation.Isolated.Contains(i) || inputs.Protected(original[i]);
            Color[] colors = null;
            bool repeatedPasses = (permissions & MeshOptimizationPermissions.RepeatedPassReordering) != 0;
            bool allowDefaults = (permissions & MeshOptimizationPermissions.AnimatedMaterialDefaultChanges) != 0;
            bool allowSorting = (permissions & MeshOptimizationPermissions.TransparentSortingChanges) != 0;
            bool hasColors = mesh.HasVertexAttribute(VertexAttribute.Color);
            bool? defaultObserved = null;
            bool MissingColorsRead() => defaultObserved ??= original.Concat(result.Relocation.SwapMaterials)
                .Distinct().Any(m => m == null || inputs.Shaders.MeshInputs.Issue(m, renderer, inputs.Index, OriginalColors, inputs.Target) != null);
            int? extra = null;
            int ExtraStream()
            {
                if (extra.HasValue) return extra.Value;
                // A new stream changes the missing attribute value on EVERY slot.
                // Query untouched and animated materials, not just the proposed rows.
                var materials = original.Concat(result.Relocation.SwapMaterials).Distinct().ToArray();
                for (int channel = 7; channel >= 1; channel--)
                {
                    if (mesh.HasVertexAttribute(VertexAttribute.TexCoord0 + channel)) continue;
                    var input = new ShaderInputQuery(new ShaderInputQuery.Semantic("TEXCOORD", (uint)channel));
                    if (materials.Any(m => m == null || inputs.Shaders.MeshInputs.Issue(m, renderer, inputs.Index, input, inputs.Target) != null)) continue;
                    extra = channel;
                    return channel;
                }
                extra = 0;
                return 0;
            }
            bool CanShare(Material first, MaterialDrawContract.Field field, Material other)
            {
                // All slots on this renderer observe the same property block.
                // The original shader still reads the dynamic uniform. Only an
                // overridden initial value may differ between the material rows.
                // Capture isolates every swapped slot, and Prepare verifies its
                // new index before commit. Only a swap at slot zero can change
                // the renderer-wide animation default read from sharedMaterial.
                if (field.Native || result.Relocation.ChangesPrimaryMaterial || writers.External.Contains(field.Name)) return false;
                var profile = writers.Profile(field.Name);
                if (profile == null || profile.Count == 0) return false;
                if (view.Input(renderer, field.Name) == MaterialInputKind.FullyDriven) return true;
                if (!allowDefaults) return false;
                string prefix = "material." + field.Name;
                if (field.Scalar) return profile.ContainsKey(prefix);
                var a = field.Read(first); var b = field.Read(other);
                for (int c = 0; c < 4; c++)
                    if (BitConverter.SingleToInt32Bits(a[c]) != BitConverter.SingleToInt32Bits(b[c]) &&
                        !profile.ContainsKey(prefix + "." + "xyzw"[c])) return false;
                return true;
            }
            bool exceeded = false;
            bool TryDraw(MaterialDrawContract contract, List<int> slots, bool useSampler, out bool retry,
                bool orderedQueues = false, bool shareBindings = true, bool compactDefaults = true,
                bool preferDefaults = true)
            {
                retry = useSampler && contract.Fields.Any(field => field.Texture);
                var first = contract.First;
                var source = inputs.DrawSource(first.shader, strategy);
                // Interleaving with external objects is the only queue-specific
                // relaxation. A multipass color draw cannot reproduce A0,A1,B0,B1
                // by sorting triangles in each pass, even with slot reordering.
                string unsupported = Eligibility(inputs, contract, renderer, source, reorder, repeatedPasses, orderedQueues);
                if (unsupported != null) { retain(unsupported); return false; }
                int lastQueue = orderedQueues ? original[slots[slots.Count - 1]].renderQueue : -1;
                string queueNote = orderedQueues ? $"queues {first.renderQueue}-{lastQueue} at {first.renderQueue}, " : "";
                if (orderedQueues && contract.Fields.Count == 0)
                {
                    // No shader change or vertex selector is needed. Unlike
                    // a rewritten linked shader, the unmodified source still
                    // needs its own draw ID check.
                    if (contract.Rows.Any(m => inputs.Shaders.MeshInputs.Issue(m, renderer, inputs.Index, DrawIds, inputs.Target) != null))
                        return false;
                    retry = false;
                    var originalDraw = new Pending { Detail = queueNote + "original material", RetainedQueue = first.renderQueue };
                    originalDraw.Group.OriginalMaterial = true;
                    originalDraw.Group.Material = first;
                    foreach (int slot in slots)
                    {
                        originalDraw.Group.Add(slot, -1);
                        reserved[slot] = true;
                    }
                    result.Pending.Add(originalDraw);
                    return true;
                }
                MaterialDrawContract alternative = null;
                var pending = new Pending { Pool = pool, RetainedQueue = orderedQueues ? first.renderQueue : -1 };
                bool TrySharedLayout(bool required, out bool retrySampler)
                {
                    pending?.Dispose();
                    pending = null;
                    if (TryDraw(alternative, slots, useSampler, out _, orderedQueues, true, false))
                    {
                        retrySampler = false;
                        return true;
                    }
                    // If a probe picked an unsuitable layout, keep the full
                    // overflow recovery path. A later variant may need other
                    // bindings. Never retry the same speculative layout.
                    return TryDraw(contract, slots, useSampler, out retrySampler, orderedQueues, shareBindings,
                        compactDefaults: !required, preferDefaults: false);
                }
                try
                {
                    contract.PrepareInputs();
                    int triangles = slots.Sum(slot => (int)mesh.GetIndexCount(slot) / 3);
                    pending.Data = new MaterialRowBindings(contract, strategy, triangles, source.Linked, useSampler ? encoder : null, source,
                        shareBindings && strategy == MaterialMergeStrategy.MinimizeMaterialSlots);
                    retry = pending.Data.HasDecoder;
                    if (strategy == MaterialMergeStrategy.PrioritizePerformance &&
                        (pending.Data.NumericColumns > 0 && !pending.Data.PassValues || pending.Data.Lookup ||
                         pending.Data.NumericColumns > 0 && pending.Data.Count > 8))
                    { retain("additional per-pixel work or varying pressure"); return false; }
                    var group = pending.Group;
                    if (contract.Encoded.Count > 0)
                    {
                        bool rgb = !source.Linked && !source.Programs.Any(MaterialRowShader.DeclaresColor) &&
                            MaterialRowMesh.CanWrite(mesh) && (hasColors || !MissingColorsRead());
                        group.Encoding = encoder.Prepare(new MaterialDrawRequest(renderer, mesh, original, slots, contract, strategy, rgb));
                        if (group.Encoding == null) { retain("material encoder declined group"); return false; }
                        if (group.Encoding.ReplaceVertexRgb && !rgb)
                            throw new InvalidOperationException("observable vertex colors");
                        var toggle = group.Encoding.AdditionalToggle;
                        if (toggle != null && (!System.Text.RegularExpressions.Regex.IsMatch(toggle, @"^_[A-Za-z0-9_]+$") ||
                            first.HasProperty(toggle) || writers.Properties.Contains(toggle) ||
                            source.Programs.Any(p => p.Identifiers.Contains(toggle) || p.Directives.Contains(toggle)) ||
                            source.Text.Contains("[" + toggle + "]")))
                            throw new InvalidOperationException("unsafe additional material property");
                        contract.AdditionalToggle = toggle;
                    }
                    var carrier = default(MaterialRowShader.Carrier);
                    bool redirect = group.Encoding?.RemapPrimaryUv == true;
                    bool separate = !MaterialRowMesh.CanWrite(mesh) || VrcFallbackPropertyContract.MayUseVertexAlpha(first);
                    if (redirect)
                    {
                        if (!separate && hasColors && group.Encoding.ReplaceVertexRgb == false &&
                            !first.HasProperty("_VertexColor") && !VrcFallbackPropertyContract.Tag(first).Contains("ToonStandard"))
                            carrier = MaterialRowMesh.TryColorUv(mesh, colors ??= mesh.colors, slots, original, contract.Rows,
                                strategy == MaterialMergeStrategy.MinimizeMaterialSlots);
                        separate = !carrier.ColorUv;
                    }
                    else if (!separate && !hasColors)
                    {
                        separate = MissingColorsRead();
                        if (!separate) carrier = new MaterialRowShader.Carrier(1);
                    }
                    else if (!separate && (source.Linked || source.Programs.Any(MaterialRowShader.DeclaresColor)))
                    {
                        carrier = MaterialRowMesh.CarrierFor(mesh, colors ??= mesh.colors, slots, original, contract.Rows);
                        if (!carrier.Restore)
                        {
                            separate = contract.Rows.Any(m => inputs.Shaders.MeshInputs.Issue(m, renderer, inputs.Index, ColorAlpha, inputs.Target) != null);
                            if (!separate) carrier = new MaterialRowShader.Carrier(1);
                        }
                    }
                    if (separate)
                    {
                        group.Stream = ExtraStream();
                        if (group.Stream == 0) { retain("no unobserved vertex stream"); return false; }
                        carrier = new MaterialRowShader.Carrier(group.Stream, redirect);
                    }
                    group.Carrier = carrier;
                    pending.Data.StageImages();
                    Shader CompileRows(Shader input, MaterialProgramSource program)
                    {
                        bool canShare = compactDefaults && shareBindings && program.Linked &&
                            strategy == MaterialMergeStrategy.MinimizeMaterialSlots;
                        bool PreferDefaults(ISet<string> active) => (alternative = contract.WithCommonDefaults(active)) != null;
                        Shader Compile()
                        {
                            string text = MaterialRowShader.Generate(program, contract, pending.Data, carrier);
                            var proof = program.Linked ? new MaterialRowShader.LinkedProof(contract, pending.Data, program, carrier) : null;
                            return pool.Compile(input, text, inputs, proof, contract.Rows.Any(m => m.enableInstancing),
                                canShare && preferDefaults ? PreferDefaults : null);
                        }
                        try { return Compile(); }
                        catch (MaterialDrawLimitException limit)
                        {
                            // Prefer sharing proven immutable inputs immediately.
                            // Compiling all table layouts first is expensive on a
                            // cold cache and can only save one texture binding.
                            if (canShare && PreferDefaults(limit.ActiveBindings)) throw;
                            if (strategy != MaterialMergeStrategy.MinimizeMaterialSlots || !pending.Data.TryInlineTable()) throw;
                            try { return Compile(); }
                            catch (Exception failure) when (Recoverable(failure)) { pending.Data.RestoreLookup(); }
                            // Preserve the proven limit and normal group splitting
                            // if the more compact representation fails validation.
                            throw;
                        }
                    }
                    if (inputs.DrawConstants != null)
                    {
                        try
                        {
                            var input = pool.Input(first.shader, source, inputs, renderer, contract, out var specialized);
                            if (input != null) pending.Shader = CompileRows(input, specialized);
                        }
                        catch (Exception e) when (alternative == null && Recoverable(e))
                        {
                            // A failed constant proof does not veto the independent draw proof.
                        }
                    }
                    if (pending.Shader == null && alternative == null) pending.Shader = CompileRows(first.shader, source);
                    if (alternative != null) return TrySharedLayout(false, out retry);
                    var combined = pending.Group.Material = Object.Instantiate(first);
                    combined.name = first.name + " (ALTO " + contract.Rows.Count + " rows)";
                    combined.shader = pending.Shader;
                    using (var originalMaterial = new SerializedObject(first))
                        combined.renderQueue = originalMaterial.FindProperty("m_CustomRenderQueue")?.intValue ?? first.renderQueue;
                    combined.shaderKeywords = first.shaderKeywords;
                    pending.Data.Bind(combined);
                    if (combined.renderQueue != first.renderQueue || combined.passCount != first.passCount ||
                        !VrcFallbackPropertyContract.SameSelection(first, combined))
                        throw new InvalidOperationException("generated draw state changed");
                    foreach (int slot in slots)
                    {
                        pending.Group.Add(slot, contract.Rows.IndexOf(original[slot]));
                        reserved[slot] = true;
                    }
                    pending.Detail = queueNote + $"{contract.Rows.Count} rows, {pending.Data.NumericColumns} value columns, " +
                        $"{pending.Data.Textures.Count} texture inputs (" +
                        $"{pending.Data.Textures.Values.Count(t => t.HasDecoder)} encoded), {pending.Data.TableKind}, " +
                        (pending.Data.PassValues ? "vertex-selected values" : "flat row index");
                    result.Pending.Add(pending);
                    pending = null;
                    return true;
                }
                catch (MaterialDrawLimitException e)
                {
                    if (alternative != null) return TrySharedLayout(true, out retry);
                    exceeded = true;
                    retain(e.Message);
                }
                catch (Exception e) when (Recoverable(e))
                {
                    // Different aliases and macro lifetimes can require the
                    // original declarations. Retry without physical sharing
                    // before considering smaller or unencoded groups.
                    if (shareBindings && !contract.IncludesCommonDefaults && pending?.Data?.SharesBindings == true)
                    {
                        pending.Dispose();
                        pending = null;
                        return TryDraw(contract, slots, useSampler, out retry, orderedQueues, false);
                    }
                    retain(e.Message);
                }
                finally { pending?.Dispose(); }
                return false;
            }

            (MaterialDrawContract, List<int>) Collect(int i, MaterialDrawEncoder provider, int maximumRows = 256)
            {
                var first = original[i];
                var contract = new MaterialDrawContract(first, inputs.Shaders, writers.Properties, inputs.Fallbacks, provider,
                    (field, next) => CanShare(first, field, next));
                var slots = new List<int> { i };
                for (int j = i + 1; j < limit && contract.Rows.Count < maximumRows; j++)
                {
                    if (reserved[j])
                    {
                        if (!reorder) break;
                        continue;
                    }
                    if (!contract.TryAppend(original[j], out string reason))
                    {
                        if (first.shader == original[j].shader) retain(reason);
                        if (!reorder) break;
                        continue;
                    }
                    slots.Add(j);
                }
                return (contract, slots);
            }

            for (int i = 0; i < limit - 1; i++)
            {
                if (reserved[i]) continue;
                var first = original[i];
                if (first.enableInstancing || first.renderQueue > 2500 && !allowSorting || VrcFallbackPropertyContract.ExactName(first.shader) ||
                    first.GetTag("DisableBatching", true, "False") != "False") continue;
                int maximum = 256;
                while (maximum >= 2)
                {
                    var (contract, slots) = Collect(i, encoder, maximum);
                    if (contract.Fields.Count == 0) break; // The ordinary slot pass handles exact duplicates.
                    exceeded = false;
                    if (TryDraw(contract, slots, encoder != null, out bool retry)) break;
                    // Keep the alternate surface representation while discarding
                    // a failed texture decoder. A failed proposal owns no slots.
                    if (retry && TryDraw(contract, slots, false, out _)) break;
                    if (contract.Encoded.Count != 0)
                    {
                        var (strict, subset) = Collect(i, null, maximum);
                        if (strict.Fields.Count != 0 && TryDraw(strict, subset, false, out _)) break;
                    }
                    if (!exceeded || contract.Rows.Count <= 2) break;
                    // Retry the first half with a new contract. The outer scan
                    // visits all remaining slots, including the second half.
                    // Do not split ordered queue windows without re-proving them.
                    maximum = (contract.Rows.Count + 1) / 2;
                }
            }

            // Keep existing same-queue groups first. Never use the optimizer's
            // slot order as a proxy for the order of separate render queues.
            if (queueOrder == null) return;
            foreach (var slots in queueOrder.Windows(renderer, reserved, reorder, allowSorting))
            {
                var first = original[slots[0]];
                if (first.enableInstancing || VrcFallbackPropertyContract.ExactName(first.shader) ||
                    first.GetTag("DisableBatching", true, "False") != "False") continue;
                if (slots.Any(slot => original[slot].shader != first.shader)) continue;
                var contract = new MaterialDrawContract(first, inputs.Shaders, writers.Properties, inputs.Fallbacks, encoder);
                bool accepted = true;
                for (int i = 1; i < slots.Count; i++)
                {
                    if (contract.TryAppend(original[slots[i]], out string reason, orderedQueues: true)) continue;
                    retain(reason);
                    accepted = false;
                    break;
                }
                if (!accepted) continue;
                if (!TryDraw(contract, slots, encoder != null, out bool retry, true) && retry)
                    TryDraw(contract, slots, false, out _, true);
            }
        }

        // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-PassTags.html
        internal static bool IndependentPhases(ShaderPropertyUsage.Programs all, int programs, bool reorder = false, bool repeatedPasses = false) =>
            CheckPhases(all, all.Passes.Select(p => p.Pass), programs, reorder, repeatedPasses);

        private static bool CheckPhases(ShaderPropertyUsage.Programs all, IEnumerable<ShaderData.Pass> passes,
            int programs, bool reorder, bool repeatedPasses, bool orderedQueues = false)
        {
            if (programs <= 0 || all.ShaderLabIdentifiers.Any(s =>
                string.Equals(s, "GrabPass", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "SetTexture", StringComparison.OrdinalIgnoreCase))) return false;
            if (programs > 1 && GraphicsSettings.currentRenderPipeline != null) return false;
            var phases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int count = 0;
            foreach (var pass in passes)
            {
                if (pass.IsGrabPass || ++count > programs) return false;
                if (programs == 1 && !orderedQueues) continue;
                string mode = pass.FindTagValue(new ShaderTagId("LightMode")).name ?? "";
                switch (mode.ToUpperInvariant())
                {
                    case "": case "ALWAYS": case "FORWARDBASE":
                        mode = "Color"; break;
                    case "SHADOWCASTER": case "META": case "MOTIONVECTORS":
                        break;
                    // Grouping changes A0,A1,B0,B1 into A0,B0,A1,B1.
                    // Require explicit permission even for adjacent slots.
                    // A distinct auxiliary pass can be tagged Never.
                    case "FORWARDADD": case "NEVER":
                        if (!reorder || orderedQueues) return false;
                        break;
                    default: return false;
                }
                // An additional color pass (e.g. an outline) changes
                // A0,A1,B0,B1 to A0,B0,A1,B1 even with adjacent slots.
                // The opt-in applies only to the recognized phases above.
                if (!phases.Add(mode) && (orderedQueues || !(reorder && repeatedPasses))) return false;
            }
            return count == programs;
        }

        private static string Eligibility(MaterialOutputInputs inputs, MaterialDrawContract plan, Renderer renderer,
            MaterialProgramSource program, bool reorder, bool repeatedPasses, bool orderedQueues)
        {
            if (program.Issue != null) return program.Issue;
            var shader = plan.First.shader;
            var all = inputs.Shaders.GetPrograms(shader);
            const string ordering = "unverified per-object pass ordering";
            if (program.Linked)
            {
                // The dependency closure can contain additional passes that
                // are never executed by this shader. Check Unity's selected
                // passes in draw order, as certified by MaterialPassSource.
                var sub = ShaderUtil.GetShaderData(shader).GetSerializedSubshader(0);
                if (!CheckPhases(all, Enumerable.Range(0, sub.PassCount).Select(sub.GetPass), program.Programs.Count, reorder, repeatedPasses, orderedQueues))
                    return ordering;
                // LinkedProof checks the actual expanded primitive semantics
                // in every stage. This renderer does not use GPU instancing.
                return null;
            }
            if (!CheckPhases(all, all.Passes.Select(p => p.Pass), program.Programs.Count, reorder, repeatedPasses, orderedQueues))
                return ordering;
            foreach (var material in plan.Rows)
            {
                string issue = inputs.Shaders.MeshInputs.Issue(material, renderer, inputs.Index, DrawIds, inputs.Target);
                if (issue != null) return "draw-dependent shader input: " + issue;
            }
            return null;
        }
    }
}
