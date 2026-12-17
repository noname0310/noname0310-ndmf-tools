using System.Collections.Generic;
using static Noname.AvatarTools.Tenor.TextureRuleMatch;
using static Noname.AvatarTools.Tenor.TextureRuleAction;

namespace Noname.AvatarTools.Tenor
{
    // Vetoes only. Nothing here authorizes a resize. Surface hints belong
    // to the removable assets selected on each optimizer.
    internal static class BuiltInTextureRules
    {
        internal static IEnumerable<TextureInputRule> All()
        {
            foreach (var term in new[]
            {
                "vat", "vertex", "vertices", "position", "rest pose", "bind pose", "skinning",
                "bone", "displacement", "deformation", "deform", "motion vector", "depth",
                "data", "buffer", "index", "indices", "lookup", "lut", "palette", "dither",
                "flipbook", "distance field", "sdf", "animation", "lightmap", "shadow map"
            })
            {
                yield return new TextureInputRule(PropertyWords, term, Preserve);
                yield return new TextureInputRule(TextureWords, term, Preserve);
            }
            foreach (var term in new[] { "rest", "height", "parallax", "coordinates", "vector field" })
                yield return new TextureInputRule(PropertyWords, term, Preserve);
        }
    }
}
