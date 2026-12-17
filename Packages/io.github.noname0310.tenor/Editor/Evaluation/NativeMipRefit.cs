using System;
using Noname.AvatarTools.Materials;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    internal static class NativeMipRefit
    {
        // Validate the center and shifted samples, including phases
        // outside the endpoint search.
        private static readonly Vector2[] Phases =
        {
            new(.25f,.25f), new(-.25f,.25f), new(.25f,-.25f), new(-.25f,-.25f),
            new(0,.5f), new(.5f,0), new(.5f,.5f)
        };

        // Callers own the disposable proposal. Any failed comparison discards
        // it, and every smaller mip still goes through normal validation.
        internal static float Assess(TextureMetrics metrics, Texture2D source, Texture2D image, int skip,
            TextureQualitySettings quality, TextureMeaning meaning, TextureChannels channels,
            AlphaThresholds thresholds, SurfaceProfile profile)
        {
            try
            {
                bool fitted = profile.Role switch
                {
                    SurfaceRole.Mask => skip >= 1 && skip <= 2 && BlendWeightRefit.Fit(source,image,skip),
                    SurfaceRole.Color => skip == 1 && CutoutRefit.Fit(source,image,thresholds.Values.x),
                    _ => false
                };
                if (!fitted) return float.PositiveInfinity;
                var retained = metrics.Error(source,image,meaning,skip,0,thresholds,channels);
                float risk = retained.Risk(quality,meaning);
                if (!(risk <= 1)) return float.PositiveInfinity;
                SurfaceProfile.OmittedLevels omitted = default;
                for (int i = 0; i < skip; i++)
                {
                    for (int phase = -1; phase < Phases.Length; phase++)
                    {
                        var e = metrics.Error(source,image,meaning,i,0,thresholds,channels,
                            sampleOffset: phase < 0 ? Vector2.zero : Phases[phase]);
                        if (phase < 0 && omitted.Reject(profile, quality, i, e.Outliers, e.Rms, e.LostBoundary))
                            return float.PositiveInfinity;
                        float step = profile.Risk(quality,meaning,e,thresholds,i);
                        if (!(step <= 1)) return float.PositiveInfinity;
                        risk = Mathf.Max(risk,step);
                    }
                }
                return risk;
            }
            catch (Exception e) when (TextureSelection.Recoverable(e))
            {
                return float.PositiveInfinity;
            }
        }
    }
}
