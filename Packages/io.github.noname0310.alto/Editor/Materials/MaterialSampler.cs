using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Noname.AvatarTools.Materials
{
    /// <summary>
    /// One sampled property of a validated material group. Images are unique,
    /// in order of first use. A decoder receives an image index, never an
    /// assumed correspondence between the image index and a material slot.
    /// </summary>
    public sealed class MaterialSampler
    {
        public IReadOnlyList<Texture2D> Images { get; }
        public IReadOnlyList<Material> Materials { get; }
        public string Property { get; }
        public MaterialMergeStrategy Strategy { get; }
        public int TriangleCount { get; }
        public bool UsesQualityMipLimit { get; }
        public bool MacroExpansion { get; }
        internal MaterialSampler(Texture2D[] images, MaterialDrawContract group, string property,
            MaterialMergeStrategy strategy, int triangles, bool linked)
        {
            Images = Array.AsReadOnly(images);
            Materials = group.Rows.AsReadOnly();
            Property = property;
            Strategy = strategy;
            TriangleCount = triangles;
            UsesQualityMipLimit = images.Any(image => image != null && image.mipmapCount > 1 && !image.ignoreMipmapLimit);
            MacroExpansion = linked;
        }
    }

    /// <summary>
    /// Ordered source images for one packed binding within a larger draw.
    /// The decoder sees a zero-based index in this list, even for repeated
    /// material rows and when the original image order differs.
    /// </summary>
    public sealed class MaterialSampleSubset
    {
        public IReadOnlyList<Texture2D> Images { get; }
        public MaterialSampleEncoding Encoding { get; }

        public MaterialSampleSubset(IReadOnlyList<Texture2D> images, MaterialSampleEncoding encoding)
        {
            if (images == null) throw new ArgumentNullException(nameof(images));
            Encoding = encoding ?? throw new ArgumentNullException(nameof(encoding));
            Images = Array.AsReadOnly(images.ToArray());
        }
    }

    /// <summary>Local names for a shader decoder. They are unique within a pass.</summary>
    public readonly struct MaterialSampleSymbols
    {
        public string Prefix { get; }
        public string Image { get; }
        public string ImageIndex { get; }
        public string Sampler => "sampler" + Image;
        public MaterialSampleSymbols(string prefix, string image, string index)
        {
            Prefix = prefix;
            Image = image;
            ImageIndex = index;
        }
    }

    /// <summary>
    /// A package can encode one 2D resource and supply a decoder for a fixed
    /// set of read operations. The graph, shader variant validation and draw
    /// lifetime belong to ALTO. Decline an operation by omitting its method.
    /// Only generated assets can be returned. Ownership transfers to ALTO.
    /// </summary>
    public abstract class MaterialSampleEncoding
    {
        /// <summary>
        /// Create a new image after the group passes the layout checks.
        /// Returning null keeps the original binding strategy.
        /// </summary>
        public abstract Texture2D CreateImage();

        /// <summary>
        /// Require the sampler bound to the original property in every
        /// variant. Enable for coordinate transforms that assume a specific
        /// wrap mode, filter or level bias. Independent sampler calls then
        /// cause a retry with the unmodified sampling path.
        /// </summary>
        public virtual bool RequiresSourceSampler => false;

        /// <summary>
        /// HLSL member functions with the original Texture2D method signatures.
        /// Use only the supplied symbols and local variables. Missing methods
        /// fail verification and keep the draws independent.
        /// </summary>
        public abstract string EmitMethods(MaterialSampleSymbols names);
    }
}
