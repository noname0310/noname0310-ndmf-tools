using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using Resource = Noname.AvatarTools.Materials.MaterialRowBindings.Resource;

namespace Noname.AvatarTools.Materials
{
    /// <summary>
    /// Stage physical images independently of material grouping. ALTO redirects
    /// every reader of an image, including materials used only by swap clips.
    /// Neither the mesh nor any vertex or fragment input signature is changed.
    /// </summary>
    public sealed class MaterialTexturePacking
    {
        private sealed class Pack
        {
            internal Texture2D[] Images;
            internal Texture2D Output;
            internal Texture2D[] Fallbacks;
            internal long Savings;
            internal MaterialSampleEncoding Decoder;
        }

        private readonly struct Binding
        {
            internal readonly Pack Pack;
            internal readonly string Name;
            internal readonly int Index;
            internal readonly bool Alias;

            internal Binding(Pack pack, string name, int index, bool alias)
            {
                Pack = pack;
                Name = name;
                Index = index;
                Alias = alias;
            }
        }

        private readonly AvatarMaterialAnalysis view;
        private readonly IList<string> messages;
        private readonly Dictionary<Texture2D,List<MaterialTextureUse>> uses;
        private readonly MaterialOutputProcessor processor;
        private readonly HashSet<Texture2D> reserved = new();
        private readonly Dictionary<Texture2D,ImagePlan> eligibility = new();
        private readonly HashSet<(Material Material, string Name)> aliases = new();
        private readonly List<Pack> packs = new();

        private MaterialTexturePacking(AvatarMaterialAnalysis view, MaterialOutputProcessor processor, IList<string> messages)
        {
            this.view = view;
            this.messages = messages;
            this.processor = processor;
            uses = view.Textures().Where(u => u.Texture is Texture2D)
                .GroupBy(u => (Texture2D)u.Texture).ToDictionary(g => g.Key, g => g.ToList());
        }

        public void Report(string message)
        {
            _ = view.Inputs;
            if (!string.IsNullOrEmpty(message)) messages?.Add(message);
        }

        /// <summary>False if any original reader requires this physical texture.</summary>
        public bool CanPack(Texture2D source) => ReclaimableBytes(source) > 0;

        /// <summary>
        /// Bytes available for a replacement, after reserving any native
        /// fallback image. A zero budget vetoes packing for all consumers.
        /// </summary>
        public long ReclaimableBytes(Texture2D source)
        {
            _ = view.Inputs;
            if (source == null || reserved.Contains(source)) return 0;
            if (!eligibility.TryGetValue(source, out var value))
                eligibility.Add(source, value = Analyze(source));
            return value.Bytes;
        }

        private readonly struct ImagePlan
        {
            internal readonly int FirstMip;
            internal readonly long Bytes;
            internal ImagePlan(Texture2D source, int firstMip)
            {
                FirstMip = firstMip;
                int count = firstMip == 0 ? source.mipmapCount : firstMip;
                Bytes = 0;
                for (int mip = 0; mip < count; mip++) Bytes += TexturePayload.MipBytes(source, mip);
            }
        }

        private ImagePlan Analyze(Texture2D source)
        {
            if (!uses.TryGetValue(source, out var readers) || source.GetType() != typeof(Texture2D) ||
                view.HasExternalReader(source) || processor.Retain(source) ||
                source.vtOnly || source.activeMipmapLimit != 0 ||
                source.streamingMipmaps && source.loadedMipmapLevel != 0 || !string.IsNullOrEmpty(source.mipmapLimitGroup))
                return default;
            int firstMip = 0;
            List<MaterialTextureUse> unknown = null;
            foreach (var use in readers)
            {
                var material = use.Material;
                string name = use.Property;
                if (view.IsProtected(material) || view.MayChangeTexture(material, name) ||
                    view.MayControlRenderState(material, name) || VrcFallbackPropertyContract.ExactName(material.shader))
                    return default;
                bool fallback = view.MayUseForFallback(material, name);
                if (fallback)
                {
                    int level = processor.TextureViewFallbackMip(use);
                    if (level <= 0 || level >= source.mipmapCount ||
                        !TexturePayload.Supported(source, readStreaming: true) || !TexturePayload.CanonicalFormat(source))
                        return default;
                    firstMip = firstMip == 0 ? level : Math.Min(firstMip, level);
                }
                if (view.Sampling(material, name) == TextureSampling.Unknown)
                {
                    if (fallback) return default;
                    (unknown ??= new List<MaterialTextureUse>()).Add(use);
                }
                var program = view.Inputs.DrawSource(material.shader, MaterialMergeStrategy.MinimizeMaterialSlots);
                if (program.Issue != null || program.Text.Contains(MaterialRowBindings.Prefix)) return default;
                foreach (var renderer in view.Consumers(material))
                {
                    var writers = view.Inputs.Inputs(renderer);
                    if (renderer.HasPropertyBlock() || writers.Unknown ||
                        writers.Properties.Any(p => p.StartsWith(MaterialRowBindings.Prefix, StringComparison.Ordinal))) return default;
                }
            }
            if (unknown != null)
            {
                if (firstMip == 0 || !AllAliasesUnused(unknown, readers)) return default;
                foreach (var alias in unknown) aliases.Add((alias.Material, alias.Property));
            }
            try { return new ImagePlan(source, firstMip); }
            catch (OverflowException) { return default; }
        }

        // Importers can mirror an albedo texture into other public properties.
        // Unknown sampling is never sufficient to drop a reader. Require an
        // opted-in fallback on this material and the ordinary full resource
        // proof for each alias, including derived inputs and sampler names.
        private bool AllAliasesUnused(List<MaterialTextureUse> unknown, List<MaterialTextureUse> readers)
        {
            var inputs = view.Inputs;
            foreach (var group in unknown.GroupBy(u => u.Material))
            {
                var m = group.Key;
                if (!readers.Any(u => u.Material == m && view.MayUseForFallback(m, u.Property)) ||
                    inputs.Uses.DirectShaderReferences.Contains(m.shader)) return false;
                var changing = new HashSet<string>(StringComparer.Ordinal);
                var source = inputs.Shaders.Get(m.shader);
                foreach (var resource in UnusedMaterialResources.Textures(m))
                    changing.UnionWith(UnusedMaterialResources.InputFamily(resource.Property, source));
                foreach (var use in group)
                {
                    var alias = new UnusedMaterialResources.TextureReference(use.Property, use.Texture);
                    if (UnusedMaterialResources.RetentionReason(m, alias, inputs.Uses.Materials[m], inputs.Index,
                            inputs.Shaders, inputs.Fallbacks, inputs.Target, changing) != null) return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Reserve one repacked texture or a group. The decoder receives its zero-based image
        /// index in each reader. A successful reservation is provisional until
        /// all affected shader variants have been validated. The output must be
        /// a fresh 2D texture with the same sampler and streaming priority.
        /// </summary>
        public bool TryPack(IReadOnlyList<Texture2D> images, MaterialSampleEncoding decoder)
        {
            _ = view.Inputs;
            if (decoder == null || images == null || images.Count < 1 || images.Count > 256) return false;
            var list = images.ToArray();
            if (list.Distinct().Count() != list.Length) return false;
            foreach (var image in list)
                if (!CanPack(image) || !TexturePayload.SameSampling(list[0], image) ||
                    (list[0].mipmapCount > 1) != (image.mipmapCount > 1)) return false;
            packs.Add(new Pack { Images = list, Decoder = decoder });
            reserved.UnionWith(list);
            return true;
        }

        private static bool Recoverable(Exception e) => e is InvalidOperationException || e is ArgumentException ||
            e is PpException || e is NotSupportedException || e is UnityException || e is System.IO.IOException || e is OverflowException;

        private static void CheckOutput(Pack pack)
        {
            Texture2D result = pack.Output;
            if (result == null || result.GetType() != typeof(Texture2D) || result.vtOnly || result.activeMipmapLimit != 0 ||
                !string.IsNullOrEmpty(result.mipmapLimitGroup) || result.mipmapCount > 1 && !result.streamingMipmaps)
                throw new InvalidOperationException("unsupported packed texture");
            foreach (var image in pack.Images)
                if (!TexturePayload.SameSampling(image, result) || image.ignoreMipmapLimit != result.ignoreMipmapLimit ||
                    (image.mipmapCount > 1) != (result.mipmapCount > 1) ||
                    image.streamingMipmaps && image.streamingMipmapsPriority != result.streamingMipmapsPriority)
                    throw new InvalidOperationException("incompatible packed texture sampler or mip policy");
        }

        private void PrepareFallbacks(Pack pack, HashSet<Object> owned)
        {
            int size = TexturePayload.Bytes(pack.Output);
            pack.Savings = pack.Images.Sum(s => eligibility[s].Bytes) - size;
            if (!pack.Images.Any(s => eligibility[s].FirstMip > 0)) return;
            if (size <= 0 || pack.Savings <= 0)
                throw new InvalidOperationException("packed image and safety fallbacks would not save memory");

            // Copy native blocks once per source, even across renderers,
            // draw calls, texture aliases and materials in swap clips.
            pack.Fallbacks = new Texture2D[pack.Images.Length];
            for (int i = 0; i < pack.Images.Length; i++)
            {
                var source = pack.Images[i];
                int level = eligibility[source].FirstMip;
                if (level == 0) continue;
                var chain = TextureMipChain.Read(source);
                if (chain == null) throw new InvalidOperationException("missing native fallback mip data");
                var small = chain.CopyFrom(level);
                owned.Add(small);
                if (!TextureMipChain.EnableStreaming(small, source.streamingMipmapsPriority) ||
                    TexturePayload.Bytes(small) != chain.RemainingBytes(level) ||
                    !TexturePayload.SameSampling(source, small))
                    throw new InvalidOperationException("incompatible safety fallback image");
                small.name = source.name + " (fallback)";
                pack.Fallbacks[i] = small;
            }
        }

        // A material can read several proposals, each through multiple
        // properties. Validate the whole generated program, not each property
        // in isolation. No original material is modified during this search.
        private Material Prepare(Material original, List<Binding> bindings, MaterialDrawAssets pool, HashSet<Object> owned)
        {
            try
            {
                bindings = bindings.OrderBy(item => item.Name, StringComparer.Ordinal).ToList();
                var routes = new List<Resource>(bindings.Count);
                foreach (var item in bindings)
                {
                    if (item.Alias) continue;
                    var route = new Resource
                    {
                        Name = item.Name, Images = item.Pack.Images,
                        SeparateFirst = true, Decoder = item.Pack.Decoder
                    };
                    route.CollectIndependentInputs(original.shader);
                    route.ImageIndex = "((uint)" + route.ViewIndex + ")";
                    routes.Add(route);
                }
                var source = view.Inputs.DrawSource(original.shader, MaterialMergeStrategy.MinimizeMaterialSlots);
                string text = MaterialRowShader.TextureViews(source, routes);
                var proof = new MaterialRowShader.LinkedProof(source, routes);
                var shader = pool.Compile(original.shader, text, view.Inputs, proof, original.enableInstancing);
                var copy = Object.Instantiate(original);
                owned.Add(copy);
                copy.name = original.name + " (shared textures)";
                copy.shader = shader;
                using (var serialized = new SerializedObject(original))
                    copy.renderQueue = serialized.FindProperty("m_CustomRenderQueue")?.intValue ?? original.renderQueue;
                copy.shaderKeywords = original.shaderKeywords;
                int next = 0;
                foreach (var item in bindings)
                {
                    var small = item.Pack.Fallbacks?[item.Index];
                    if (!item.Alias)
                    {
                        var route = routes[next++];
                        if (!copy.HasProperty(route.PackedName) || !copy.HasProperty(route.ViewIndex))
                            throw new InvalidOperationException("missing generated texture binding");
                        copy.SetFloat(route.ViewIndex, item.Index);
                        copy.SetTexture(route.PackedName, item.Pack.Output);
                    }
                    copy.SetTexture(item.Name, small);
                    if (small != null && (copy.GetTexture(item.Name) != small ||
                        !copy.GetTextureScale(item.Name).Equals(original.GetTextureScale(item.Name)) ||
                        !copy.GetTextureOffset(item.Name).Equals(original.GetTextureOffset(item.Name))))
                        throw new InvalidOperationException("fallback binding or transform changed");
                }
                if (copy.renderQueue != original.renderQueue || copy.passCount != original.passCount ||
                    !VrcFallbackPropertyContract.SameSelection(original, copy))
                    throw new InvalidOperationException("texture decoder changed the draw state");
                return copy;
            }
            catch (Exception e) when (Recoverable(e))
            {
                Report("Texture view combination declined on " + original.name + ". " + e.Message);
                return null;
            }
        }

        // Try the joint rewrite first. Only a rejected combination incurs
        // retries. Keep complete packs in descending order of storage saved,
        // with one attempt per pack instead of enumerating every subset.
        private void Isolate(Material original, List<Binding> bindings, MaterialDrawAssets pool,
            HashSet<Object> owned, HashSet<Pack> rejected)
        {
            var selected = new List<Binding>(bindings.Count);
            foreach (var group in bindings.GroupBy(b => b.Pack).OrderByDescending(g => g.Key.Savings))
            {
                int start = selected.Count;
                selected.AddRange(group);
                // The full set already failed. A successful subset still has
                // to pass every other reader before it can be published.
                if (selected.Count < bindings.Count && Prepare(original, selected, pool, owned) != null) continue;
                rejected.Add(group.Key);
                selected.RemoveRange(start, selected.Count - start);
            }
        }

        private void Stage(MaterialDrawAssets pool, Dictionary<Material,Material> copies, HashSet<Object> owned)
        {
            var active = new List<Pack>();
            foreach (var pack in packs)
            {
                try
                {
                    var output = pack.Decoder.CreateImage();
                    if (output == null || EditorUtility.IsPersistent(output) || uses.ContainsKey(output) ||
                        view.HasExternalReader(output) || !owned.Add(output))
                        throw new InvalidOperationException("a decoder must return a new texture");
                    pack.Output = output;
                    CheckOutput(pack);
                    PrepareFallbacks(pack, owned);
                    active.Add(pack);
                }
                catch (Exception e) when (Recoverable(e)) { Report("Texture view retained its inputs. " + e.Message); }
            }
            while (active.Count != 0)
            {
                var byMaterial = new Dictionary<Material,List<Binding>>();
                foreach (var pack in active)
                for (int i = 0; i < pack.Images.Length; i++)
                foreach (var read in uses[pack.Images[i]])
                {
                    if (!byMaterial.TryGetValue(read.Material, out var list))
                        byMaterial.Add(read.Material, list = new List<Binding>());
                    list.Add(new Binding(pack, read.Property, i, aliases.Contains((read.Material, read.Property))));
                }
                var rejected = new HashSet<Pack>();
                foreach (var pair in byMaterial.OrderBy(item => item.Value.Count))
                {
                    if (pair.Value.Any(item => rejected.Contains(item.Pack))) continue;
                    var copy = Prepare(pair.Key, pair.Value, pool, owned);
                    if (copy != null) copies.Add(pair.Key, copy);
                    else Isolate(pair.Key, pair.Value, pool, owned, rejected);
                }
                if (rejected.Count == 0) break;
                active.RemoveAll(rejected.Contains);
                copies.Clear();
            }
            packs.Clear();
            packs.AddRange(active);
        }

        internal static OptimizationChanges Apply(MaterialOutputProcessor processor, MaterialOutputInputs inputs,
            Action<Object> save, IList<string> messages)
        {
            if (inputs.Issue != null || !SharedShaderConstantSource.SupportedTarget(inputs.Target)) return default;
            var view = new AvatarMaterialAnalysis(inputs);
            var copies = new Dictionary<Material,Material>();
            var owned = new HashSet<Object>();
            using var pool = new MaterialDrawAssets();
            try
            {
                var plan = new MaterialTexturePacking(view, processor, messages);
                processor.PackTextures(view, plan);
                plan.Stage(pool, copies, owned);
                if (copies.Count == 0) return default;
                foreach (var pack in plan.packs)
                {
                    save(pack.Output);
                    owned.Remove(pack.Output);
                    if (pack.Fallbacks != null)
                        foreach (var fallback in pack.Fallbacks)
                            if (fallback != null)
                            {
                                save(fallback);
                                owned.Remove(fallback);
                            }
                    plan.Report("Shared " + pack.Images.Length + " images in " + pack.Output.name + ".");
                }
                foreach (var pair in copies)
                {
                    pool.Save(pair.Value.shader, save);
                    save(pair.Value);
                    owned.Remove(pair.Value);
                    ObjectRegistry.RegisterReplacedObject(pair.Key, pair.Value);
                }
                var owners = new HashSet<Object>();
                bool animation = inputs.Uses.Replace(inputs.Avatar, copies, inputs.References, inputs.Facts, o => owners.Add(o));
                return new OptimizationChanges(copies.Count, AnalysisDomain.Materials | AnalysisDomain.ShaderSources |
                    (animation ? AnalysisDomain.Animation : AnalysisDomain.None), owners);
            }
            finally
            {
                view.Close();
                foreach (var asset in owned) if (asset != null && !EditorUtility.IsPersistent(asset)) Object.DestroyImmediate(asset);
            }
        }
    }
}
