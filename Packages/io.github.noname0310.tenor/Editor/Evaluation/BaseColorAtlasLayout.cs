using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    internal static partial class BaseColorAtlasLayout
    {
        private sealed class Source
        {
            internal readonly HashSet<Material> Materials = new();
            internal readonly List<MaterialAtlasSurface> Surfaces = new();
            internal readonly HashSet<int> Activations = new();
            internal readonly Dictionary<(Vector2 Scale, Vector2 Offset, Rect Domain), HashSet<Rect>> Charts = new();
            internal Texture2D Image;
            internal AtlasPages.Sampling Sampling;
            internal int TargetLevel;
            internal TextureRegions Regions;
            internal double UvArea;
            internal AtlasSurfaceDemand Projection;
            internal double SampledPixels { get; private set; }
            internal int SurfaceLevel => Projection.StartLevel(SampledPixels,TargetLevel);
            internal float Resolution => 1f / (1 << TargetLevel);
            internal float Detail = 1f;
            private readonly Dictionary<int,TextureError> errors = new();

            // Only compare complete candidate layouts at the authored texel
            // density. Share these samples with the preferred mip search.
            private TextureError ErrorAt(TextureMetrics metrics, int level)
            {
                if (level == 0) return default;
                if (errors.TryGetValue(level,out var error)) return error;
                var meaning = Image.isDataSRGB ? TextureMeaning.Color : TextureMeaning.Data;
                return errors[level] = metrics.Error(Image,Image,meaning,0,level,AlphaThresholds.All,regions:Regions);
            }

            internal double Distortion(TextureMetrics metrics, int level)
            {
                if (Image == null || level == 0) return 0;
                if (Regions == null || metrics == null) return double.NaN;
                var e = ErrorAt(metrics,level);
                double area = Projection.Importance(SampledPixels,level);
                // With a continuous cutoff, Coverage counts *any* alpha
                // change. For a uniformly distributed cutoff the chance of
                // a classification change is |delta alpha|. Cauchy-Schwarz
                // bounds its mean by RMS(alpha) * sqrt(affected fraction).
                double crossing = e.Alpha * Math.Sqrt(e.Coverage);
                return area * (e.Rms*e.Rms + e.Alpha*e.Alpha + .25*crossing);
            }

            internal void Measure(TextureMetrics metrics, TextureQualitySettings quality)
            {
                if (Image != null) SampledPixels = UvArea * Image.width * Image.height;
                if (Regions == null || metrics == null) return;
                try
                {
                    var meaning = Image.isDataSRGB ? TextureMeaning.Color : TextureMeaning.Data;
                    var features = metrics.Features(Image, meaning, regions: Regions);
                    Detail = features.Complexity;
                    var profile = new SurfaceProfile(SurfaceRole.Color, true, declaredColor:true).Classify(features);
                    // The reference shader replaces all other features. Its
                    // alpha test may be animated even if the sources are opaque.
                    // Compare against the selected level in place, with the
                    // same surface tests and preset pricing as native mips.
                    int maximum = profile.Limit(Image, quality, features);
                    long bytes = TextureSelection.Size(Image);
                    double best = 1d;
                    for (int level = maximum; level > 0; level--)
                    {
                        float risk = 0;
                        SurfaceProfile.OmittedLevels omitted = default;
                        for (int m = 0; m < level; m++)
                        {
                            var error = m == 0 ? ErrorAt(metrics,level) :
                                metrics.Error(Image, Image, meaning, m, level, AlphaThresholds.All, regions: Regions);
                            if (omitted.Reject(profile, quality, m, error.Outliers, error.Rms, error.LostBoundary))
                            { risk = float.PositiveInfinity; break; }
                            float step = Mathf.Min(error.Risk(quality,meaning),
                                profile.Risk(quality,meaning,error,AlphaThresholds.All,m));
                            // Unlike a native mip copy, the final page will
                            // undergo block compression. Reserve detail now
                            // instead of spending the entire surface budget.
                            float rms = TextureError.RmsTolerance(meaning) * TextureError.ErrorScale(quality);
                            risk = Mathf.Max(risk,Mathf.Max(step,error.Rms / rms));
                            if (!(risk <= 1)) break;
                        }
                        var cost = new EncodingCost(TextureSelection.Size(Image, Image.graphicsFormat, level), risk, 1f);
                        double rank = cost.ImageScore(bytes, quality);
                        if (!(rank < best)) continue;
                        best = rank;
                        TargetLevel = level;
                    }
                }
                catch (Exception e) when (TextureSelection.Recoverable(e)) { TargetLevel = 0; Detail = 1f; }
            }

            internal Vector2Int[] Rectangles(int maximum)
            {
                var areas = new List<Vector2Int>();
                foreach (var entry in Charts)
                {
                    var (scale, offset, domain) = entry.Key;
                    int Pixels(int source, float span)
                    {
                        float size = Mathf.Clamp(source * Mathf.Max(.01f, span) * Resolution, 4, maximum);
                        return Mathf.NextPowerOfTwo(Mathf.CeilToInt(size));
                    }
                    int w = Image == null ? 4 : Pixels(Image.width, Mathf.Abs(scale.x) * domain.width);
                    int h = Image == null ? 4 : Pixels(Image.height, Mathf.Abs(scale.y) * domain.height);
                    if (Image != null && domain.Equals(new Rect(0,0,1,1)) &&
                        scale.Equals(Vector2.one) && offset.Equals(Vector2.zero) && Resolution == 1)
                    {
                        w = Image.width; h = Image.height;
                    }
                    foreach (var rect in entry.Value)
                    {
                        int x = Math.Max(1, Mathf.CeilToInt(w * rect.width / domain.width));
                        int y = Math.Max(1, Mathf.CeilToInt(h * rect.height / domain.height));
                        areas.Add(new Vector2Int(x,y));
                    }
                }
                return areas.Count > 0 ? areas.ToArray() : new[] { Vector2Int.one };
            }
        }

        internal static IReadOnlyList<MaterialAtlasPage> Plan(IReadOnlyList<MaterialAtlasSurface> surfaces,
            TextureQualitySettings quality, int maximumPages, BuildTarget target, int fixedPadding)
        {
            var meshes = new Dictionary<Mesh,SurfaceCharts>();
            var sources = new List<Source>();
            var images = new Dictionary<Texture2D,Source>();
            // An empty submesh may be retained to preserve a material slot
            // number. It needs a page assignment but contributes no pixels.
            var empty = new HashSet<Material>();
            Source solid = null;
            using var metrics = TextureMetrics.Create();
            foreach (var surface in surfaces)
            {
                var m = surface.Material;
                if (m == null || surface.Mesh == null || surface.UvDomain.width <= 0 || surface.UvDomain.height <= 0) return null;
                if (surface.SubMesh >= 0 && surface.SubMesh < surface.Mesh.subMeshCount &&
                    surface.Mesh.GetIndexCount(surface.SubMesh) == 0)
                {
                    empty.Add(m);
                    continue;
                }
                var image = m.HasTexture(surface.TextureProperty) ? m.GetTexture(surface.TextureProperty) as Texture2D : null;
                Source source;
                if (image == null)
                {
                    if (solid == null) sources.Add(solid = new Source());
                    source = solid;
                }
                else if (!images.TryGetValue(image, out source))
                {
                    source = new Source
                    {
                        Image = image,
                        Sampling = new AtlasPages.Sampling(image),
                        Regions = metrics != null && TextureSelection.Supported(image) ? new TextureRegions(image) : null
                    };
                    images.Add(image, source);
                    sources.Add(source);
                }
                source.Materials.Add(m);
                source.Surfaces.Add(surface);
                source.Activations.Add(surface.ActivationGroup);
                var key = (Scale: image == null ? Vector2.one : m.GetTextureScale(surface.TextureProperty),
                    Offset: image == null ? Vector2.zero : m.GetTextureOffset(surface.TextureProperty), surface.UvDomain);
                if (!source.Charts.TryGetValue(key, out var charts)) source.Charts.Add(key, charts = new HashSet<Rect>());
                if (!meshes.TryGetValue(surface.Mesh, out var uv)) meshes.Add(surface.Mesh, uv = new SurfaceCharts(surface.Mesh));
                var visible = uv.Get(surface.SubMesh, out double area);
                source.UvArea += area * Math.Abs((double)key.Scale.x * key.Scale.y);
                if (source.Regions != null)
                {
                    if (visible.Length == 0) source.Regions.Add(surface.UvDomain,key.Scale,key.Offset);
                    else uv.AddRegions(surface.SubMesh,source.Regions,key.Scale,key.Offset);
                }
                // A missing chart is not evidence of a one-texel surface.
                if (visible.Length == 0) charts.Add(surface.UvDomain);
                else foreach (var rect in visible) charts.Add(rect);
            }
            if (sources.Count == 0) return null;
            if (empty.Count != 0)
            {
                foreach (var source in sources) empty.ExceptWith(source.Materials);
                sources[0].Materials.UnionWith(empty);
            }
            // Quality is shared by every surviving use of the image. Measure
            // only after the final indexed UV charts have been collected.
            foreach (var source in sources) source.Measure(metrics,quality);
            int limit = (int)quality.MaximumAtlasSize;
            int count = Math.Min(sources.Count, maximumPages);
            var exact = PixelPages(sources, meshes, quality, limit, count, fixedPadding, metrics, target);
            if (exact != null || fixedPadding > 0) return exact;
            // No readable mip layout, unsupported editor device, or even
            // minimum tiles cannot fit. The backend can resample continuously.
            var units = sources.Select((s,id) => new AtlasPages.Unit(id, s.Rectangles(limit), s.Detail, new TextureActivity(s.Activations)));
            var bins = AtlasPages.Select(units, Math.Min(128,limit), limit, count, quality);
            var pages = new List<MaterialAtlasPage>();
            foreach (var page in bins)
            {
                var resolutions = new Dictionary<Material,float>();
                foreach (var unit in page.Units)
                {
                    var source = sources[unit.Id];
                    foreach (var material in source.Materials) resolutions.Add(material, Mathf.Max(.125f,source.Resolution));
                }
                pages.Add(new MaterialAtlasPage(page.Size, page.Padding, resolutions));
            }
            return pages;
        }
    }
}
