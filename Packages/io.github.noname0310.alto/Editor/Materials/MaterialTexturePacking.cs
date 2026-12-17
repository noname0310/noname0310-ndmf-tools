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
            internal MaterialSampleEncoding Decoder;
        }

        private readonly struct Binding
        {
            internal readonly Pack Pack;
            internal readonly string Name;
            internal readonly int Index;

            internal Binding(Pack pack, string name, int index)
            {
                Pack = pack;
                Name = name;
                Index = index;
            }
        }

        private readonly AvatarMaterialAnalysis view;
        private readonly IList<string> messages;
        private readonly Dictionary<Texture2D,List<MaterialTextureUse>> uses;
        private readonly MaterialOutputProcessor processor;
        private readonly HashSet<Texture2D> reserved = new();
        private readonly Dictionary<Texture2D,bool> eligibility = new();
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
        public bool CanPack(Texture2D source)
        {
            _ = view.Inputs;
            if (source == null || reserved.Contains(source)) return false;
            if (!eligibility.TryGetValue(source, out var value))
                eligibility.Add(source, value = CanRedirect(source));
            return value;
        }

        private bool CanRedirect(Texture2D source)
        {
            if (!uses.TryGetValue(source, out var readers) || source.GetType() != typeof(Texture2D) ||
                view.HasExternalReader(source) || processor.Retain(source) ||
                source.vtOnly || source.activeMipmapLimit != 0 ||
                source.streamingMipmaps && source.loadedMipmapLevel != 0 || !string.IsNullOrEmpty(source.mipmapLimitGroup))
                return false;
            foreach (var use in readers)
            {
                var material = use.Material;
                string name = use.Property;
                if (view.IsProtected(material) || view.MayChangeTexture(material, name) ||
                    view.MayControlRenderState(material, name) || view.MayUseForFallback(material, name) ||
                    view.Sampling(material, name) == TextureSampling.Unknown ||
                    VrcFallbackPropertyContract.ExactName(material.shader)) return false;
                var program = view.Inputs.DrawSource(material.shader, MaterialMergeStrategy.MinimizeMaterialSlots);
                if (program.Issue != null || program.Text.Contains(MaterialRowBindings.Prefix)) return false;
                foreach (var renderer in view.Consumers(material))
                {
                    var writers = view.Inputs.Inputs(renderer);
                    if (renderer.HasPropertyBlock() || writers.Unknown ||
                        writers.Properties.Any(p => p.StartsWith(MaterialRowBindings.Prefix, StringComparison.Ordinal))) return false;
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
                for (int i = 0; i < routes.Count; i++)
                {
                    var route = routes[i];
                    var item = bindings[i];
                    if (!copy.HasProperty(route.PackedName) || !copy.HasProperty(route.ViewIndex))
                        throw new InvalidOperationException("missing generated texture binding");
                    copy.SetFloat(route.ViewIndex, item.Index);
                    copy.SetTexture(route.PackedName, item.Pack.Output);
                    copy.SetTexture(route.Name, null);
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
            long Savings(Pack pack) => pack.Images.Sum(t => (long)TexturePayload.Bytes(t)) - TexturePayload.Bytes(pack.Output);
            var selected = new List<Binding>(bindings.Count);
            foreach (var group in bindings.GroupBy(b => b.Pack).OrderByDescending(g => Savings(g.Key)))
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
                    list.Add(new Binding(pack, read.Property, i));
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
