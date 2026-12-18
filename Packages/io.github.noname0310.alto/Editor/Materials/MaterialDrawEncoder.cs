using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Noname.AvatarTools.Materials
{
    /// <summary>
    /// A build-only adapter can give the draw an alternate public material interface.
    /// Original shader reads are still sourced independently from the original rows.
    /// This never relaxes pipeline state, animation, or generated shader checks.
    /// </summary>
    public abstract class MaterialDrawEncoder
    {
        /// <summary>
        /// Permit a common secondary safety appearance. The selected shader,
        /// primary image, color, cutout, live shader inputs and animation
        /// writers still require their usual proofs. Opt-in for adapters.
        /// </summary>
        public virtual bool AllowSecondaryFallbackChanges => false;

        /// <summary>Reserve a static property for encoding. Called during candidate selection.</summary>
        public abstract bool CanEncode(Material material, string property);

        /// <summary>
        /// Reserve shared textures when an alternate representation also
        /// changes the meaning of their coordinates. ALTO checks each name
        /// against the same restrictions as an input that differs per row.
        /// </summary>
        public virtual IEnumerable<string> AdditionalTextures(IReadOnlyList<Material> materials,
            IReadOnlyList<string> encodedInputs) => Array.Empty<string>();

        /// <summary>Consider a representation for one immutable sampled input. Null keeps the default choice.</summary>
        public virtual MaterialSampleEncoding SelectSampling(MaterialSampler sampler) => null;

        /// <summary>
        /// When one image cannot represent the entire material group, offer
        /// a subset for a single packed read. Null entries are implicit shader
        /// defaults. Leave those and all unselected images on native bindings.
        /// Called only when independent samples are permitted.
        /// </summary>
        public virtual MaterialSampleSubset SelectSamplingSubset(MaterialSampler sampler) => null;

        /// <summary>
        /// Select disjoint texture pages for one property. Unclaimed images
        /// retain native bindings. Each page has its own logical index table.
        /// </summary>
        public virtual IReadOnlyList<MaterialSampleSubset> SelectSamplingSubsets(MaterialSampler sampler)
        {
            var selection = SelectSamplingSubset(sampler);
            return selection == null ? Array.Empty<MaterialSampleSubset>() : new[] { selection };
        }

        /// <summary>Prepare a reversible plan. Returning null declines this group.</summary>
        public abstract MaterialDrawEncoding Prepare(MaterialDrawRequest request);
    }

    public sealed class MaterialDrawRequest
    {
        public Renderer Renderer { get; }
        public Mesh Mesh { get; }
        public IReadOnlyList<Material> Materials { get; }
        public IReadOnlyList<int> Slots { get; }
        public IReadOnlyList<int> Rows { get; }
        public IReadOnlyList<string> EncodedInputs { get; }
        public MaterialMergeStrategy Strategy { get; }
        public bool CanReplaceVertexRgb { get; }

        internal MaterialDrawRequest(Renderer renderer, Mesh mesh, Material[] original, List<int> slots,
            MaterialDrawContract contract, MaterialMergeStrategy strategy, bool canReplaceVertexRgb)
        {
            Renderer = renderer;
            Mesh = mesh;
            Strategy = strategy;
            CanReplaceVertexRgb = canReplaceVertexRgb;
            Materials = contract.Rows.AsReadOnly();
            Slots = slots.AsReadOnly();
            Rows = Array.AsReadOnly(slots.Select(s => contract.Rows.IndexOf(original[s])).ToArray());
            EncodedInputs = Array.AsReadOnly(contract.Encoded.OrderBy(n => n, StringComparer.Ordinal).ToArray());
        }
    }

    /// <summary>
    /// Only the generated output is writable. Geometry is split at row boundaries.
    /// No source asset may be edited. Allocation should be deferred until Apply.
    /// </summary>
    public abstract class MaterialDrawEncoding : IDisposable
    {
        public virtual bool RemapPrimaryUv => false;
        public virtual bool ReplaceVertexRgb => false;
        public virtual Vector2 MapUv(int row, Vector2 original) => original;
        public virtual Color VertexColor(int row) => Color.white;
        public virtual string AdditionalToggle => null;
        public abstract void Apply(Material output, Action<UnityEngine.Object> save);
        public virtual void Dispose() { }
    }
}
