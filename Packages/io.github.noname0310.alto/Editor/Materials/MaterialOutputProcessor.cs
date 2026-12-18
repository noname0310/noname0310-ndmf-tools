using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.MaterialAtlas;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    /// <summary>
    /// Register during Resolving after the ALTO settings have been captured. Registration
    /// belongs to this BuildContext and never persists into another avatar or platform.
    /// SDK and manual builds call the processor after mesh reduction and texture sharing.
    /// </summary>
    public abstract class MaterialOutputProcessor
    {
        public static bool Register(BuildContext context, ALTOOptimizationComponent component,
            MaterialOutputProcessor processor)
        {
            if (processor == null) throw new ArgumentNullException(nameof(processor));
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (component == null || !component.enabled || !OptimizationBuildScope.Applies(component, context)) return false;
            var state = context.GetState<MaterialOptimizationState>();
            if (state.Processor != null)
                throw new InvalidOperationException("Only one final material encoder can own a build. Select one active component per platform.");
            var scope = OptimizationBuildScope.Capture(component, context.AvatarRootObject);
            MaterialAtlasPass.RequestDefault(context, component, scope, processor);
            state.Scope ??= scope;
            state.ProcessorScope = scope;
            state.Processor = processor;
            return true;
        }

        /// <summary>
        /// Supply an optional final UV0 atlas for this build target. An authored
        /// atlas supplies its own conversion and selection rules. A default is evaluated
        /// on surviving renderers, after avatar generators and before encoding.
        /// Return null to retain the original material topology.
        /// </summary>
        public virtual MaterialAtlasGroup CreateDefaultAtlas(BuildTarget target) => null;

        /// <summary>
        /// Optionally expose the reference shader to earlier generators so they
        /// retain its inputs. The final triangle set still determines UV layout.
        /// This setting has no effect on an explicit ALTO atlas.
        /// </summary>
        public virtual AtlasMaterialConversionTiming DefaultAtlasMaterialConversion =>
            AtlasMaterialConversionTiming.AfterGenerators;

        /// <summary>
        /// Allow the default atlas to take over an existing UV0 atlas only if
        /// every consumer is in scope and every input is eligible.
        /// </summary>
        public virtual bool ReplaceCoveredAtlases => false;

        /// <summary>
        /// Request the surviving triangle set after mesh reduction. The atlas
        /// remains pending while geometry settles, so selected slots cannot
        /// merge into an unrelated renderer before the layout is captured.
        /// Also applies to authored groups that opt into the same layout provider.
        /// </summary>
        public virtual bool LayoutAfterMeshReduction => false;

        /// <summary>Maximum pages across compatible groups. Distinct authored outputs cannot share a page.</summary>
        public virtual int MaximumAtlasPages => int.MaxValue;

        /// <summary>
        /// Opt into laying out an authored group. The request is a copy. Return
        /// false to leave conversion, layout and encoding to the standard backend.
        /// </summary>
        public virtual bool SupportsAuthoredAtlas(MaterialAtlasGroup group) => false;

        /// <summary>
        /// Partition one group of surviving surfaces. A delegated layout must
        /// supply a raster for every page. Returning null keeps the original recipe.
        /// </summary>
        public virtual IReadOnlyList<MaterialAtlasPage> LayoutAtlas(MaterialAtlasLayoutRequest request) =>
            request.IsAuthored ? null : LayoutDefaultAtlas(request.Surfaces);

        /// <summary>
        /// Optionally partition the default request into physical pages after
        /// geometry and animation checks. Return null to keep the original
        /// group. Explicitly authored atlases never call this method.
        /// </summary>
        public virtual IReadOnlyList<MaterialAtlasPage> LayoutDefaultAtlas(
            IReadOnlyList<MaterialAtlasSurface> surfaces) => null;

        /// <summary>
        /// Decide whether to keep the original image and UVs for a default
        /// atlas page with a single identity-mapped input. The reference
        /// material still applies. ALTO keeps renderer-wide UVs consistent.
        /// </summary>
        public virtual bool PreferOriginalAtlasTexture(Texture2D source, Texture2D atlas, BuildTarget target) => false;

        // Final atlas images have already been filtered, compressed and saved.
        // Never spend a second error budget on any of their channels.
        private readonly HashSet<Texture2D> atlasOutputs = new();
        internal void RecordAtlasOutput(Texture2D texture) => atlasOutputs.Add(texture);
        internal bool Retain(Texture2D texture) => atlasOutputs.Contains(texture) || PreserveTexture(texture);

        /// <summary>Keep an authored texture intact through storage optimization and encoding.</summary>
        public virtual bool PreserveTexture(Texture2D texture) => false;

        /// <summary>
        /// Check that a lossless storage change keeps any metadata needed by
        /// the encoder. Called for each reference before compacting or sharing
        /// an image. A veto from any consumer keeps the current representation.
        /// Both textures are borrowed and must remain unchanged.
        /// </summary>
        public virtual bool AllowsTextureStorageChange(MaterialTextureUse input, Texture2D replacement) => true;

        /// <summary>Called once. The immutable view expires before material packing resumes.</summary>
        public virtual void OptimizeTextures(AvatarMaterialAnalysis analysis, MaterialTextureReplacements changes) { }

        /// <summary>Request one final texture pass after compatible draws have converged.</summary>
        public virtual bool UsesTextureViews => false;

        /// <summary>
        /// Opt into retaining a smaller native image for a public fallback
        /// binding when an independent shader view reads the packed image.
        /// Return the first original mip to retain. Zero keeps the original
        /// and vetoes packing. All fallback readers must opt in. ALTO retains
        /// the most detailed request and counts its bytes once per image.
        /// This never changes UVs, scale, offset, or material ordering.
        /// </summary>
        public virtual int TextureViewFallbackMip(MaterialTextureUse input) => 0;

        /// <summary>
        /// Share images across independent material slots. Each source has
        /// one index for every reader, independent of shader and renderer.
        /// ALTO verifies the program rewrites before publishing a group.
        /// </summary>
        public virtual void PackTextures(AvatarMaterialAnalysis analysis, MaterialTexturePacking packing) { }

        /// <summary>
        /// Finalize shared layouts after successful shader and geometry validation. No
        /// source assets may be changed. Resources are registered by each encoding
        /// that uses them so they survive exactly when at least one draw commits.
        /// </summary>
        public virtual void PrepareDraws(IReadOnlyList<MaterialDrawEncoding> encodings) { }

        /// <summary>Optional layout customization for a group of independently validated draw inputs.</summary>
        public virtual MaterialDrawEncoder GetDrawEncoder(AvatarMaterialAnalysis analysis, Renderer renderer) => null;
    }

    /// <summary>Stages whole-image replacements. Ownership of accepted new images passes to the build.</summary>
    public sealed partial class MaterialTextureReplacements
    {
        private readonly Dictionary<Texture2D, Texture2D> images = new();
        private readonly HashSet<Texture2D> retained = new();
        private readonly HashSet<Texture2D> acquired = new();
        private readonly MaterialOutputProcessor processor;
        private readonly AvatarMaterialAnalysis view;
        private readonly IList<string> messages;
        private readonly Dictionary<Texture2D, List<MaterialTextureUse>> uses;
        internal MaterialTextureReplacements(AvatarMaterialAnalysis view, IList<string> messages,
            MaterialOutputProcessor processor = null)
        {
            this.view = view; this.messages = messages; this.processor = processor;
            uses = view.Textures().Where(u => u.Texture is Texture2D)
                .GroupBy(u => (Texture2D)u.Texture).ToDictionary(g => g.Key, g => g.ToList());
        }

        public void Report(string message)
        {
            _ = view.Inputs;
            if (!string.IsNullOrEmpty(message)) messages?.Add(message);
        }

        public bool CanReplace(Texture2D source)
        {
            if (source == null || images.ContainsKey(source) || retained.Contains(source)) return false;
            return Mutable(source);
        }

        private bool Mutable(Texture2D source)
        {
            if (view.HasExternalReader(source) || !uses.TryGetValue(source, out var consumers) ||
                processor?.Retain(source) == true) return false;
            foreach (var use in consumers)
                if (view.MayChangeTexture(use.Material, use.Property) || view.MayControlRenderState(use.Material, use.Property)) return false;
            return true;
        }

        public bool TryReplace(Texture2D source, Texture2D result) =>
            result != null && !uses.ContainsKey(result) && TryReplaceAll(new[] { source }, result);

        /// <summary>
        /// Stage an entire set of images or none. The destination may be a new
        /// texture or a texture already used by this avatar. Existing assets
        /// are borrowed and can never be overwritten, saved or destroyed here.
        /// The caller proves image and channel equivalence for every reader.
        /// </summary>
        public bool TryReplaceAll(IReadOnlyList<Texture2D> sources, Texture2D result)
        {
            _ = view.Inputs;
            if (sources == null || sources.Count == 0 || result == null || images.ContainsKey(result) ||
                result.GetType() != typeof(Texture2D)) return false;
            if (dedicated.Contains(result)) return false;
            bool borrow = uses.ContainsKey(result);
            if (borrow ? !Mutable(result) : EditorUtility.IsPersistent(result) || view.HasExternalReader(result)) return false;
            // Snapshot before mutating the plan, even for a lazy list owned
            // by a processor. Never stage a cycle or a transitive replacement.
            var unique = new HashSet<Texture2D>();
            for (int i = 0; i < sources.Count; i++)
            {
                Texture2D source = sources[i];
                if (source == result) continue;
                if (!CanReplace(source) || source.GetType() != typeof(Texture2D) ||
                    !TexturePayload.SameSampling(source, result) || source.isDataSRGB != result.isDataSRGB ||
                    source.ignoreMipmapLimit != result.ignoreMipmapLimit ||
                    source.streamingMipmaps && (!result.streamingMipmaps ||
                        source.streamingMipmapsPriority != result.streamingMipmapsPriority)) return false;
                unique.Add(source);
            }
            if (unique.Count == 0) return false;
            foreach (var texture in unique) images.Add(texture, result);
            if (borrow) retained.Add(result);
            else acquired.Add(result);
            return true;
        }

        internal static OptimizationChanges Apply(MaterialOutputProcessor processor, MaterialOutputInputs inputs,
            Action<Object> save, IList<string> messages)
        {
            var view = new AvatarMaterialAnalysis(inputs);
            var changes = new MaterialTextureReplacements(view, messages, processor);
            var copies = new Dictionary<Material, Material>();
            var owned = new HashSet<Object>();
            bool transferred = false;
            try
            {
                processor.OptimizeTextures(view, changes);
                if (changes.images.Count == 0) return default;
                foreach (var pair in changes.images)
                foreach (var use in changes.uses[pair.Key])
                {
                    if (!copies.TryGetValue(use.Material, out var copy))
                    {
                        copy = Object.Instantiate(use.Material);
                        owned.Add(copy);
                        copy.name = use.Material.name;
                        copies.Add(use.Material, copy);
                    }
                    copy.SetTexture(use.Property, pair.Value);
                }
                var owners = new HashSet<Object>();
                foreach (var texture in changes.acquired) owned.Add(texture);
                transferred = true;
                foreach (var texture in changes.acquired)
                {
                    save(texture);
                    owned.Remove(texture);
                }
                foreach (var pair in copies)
                {
                    save(pair.Value);
                    owned.Remove(pair.Value);
                    ObjectRegistry.RegisterReplacedObject(pair.Key, pair.Value);
                }
                bool animationChanged = inputs.Uses.Replace(inputs.Avatar, copies, inputs.References, inputs.Facts, o => owners.Add(o));
                return new OptimizationChanges(copies.Count, AnalysisDomain.Materials |
                    (animationChanged ? AnalysisDomain.Animation : AnalysisDomain.None), owners);
            }
            catch
            {
                if (!transferred) foreach (var item in changes.acquired) owned.Add(item);
                throw;
            }
            finally
            {
                view.Close();
                foreach (var obj in owned) if (obj != null && !EditorUtility.IsPersistent(obj)) Object.DestroyImmediate(obj);
            }
        }
    }
}
