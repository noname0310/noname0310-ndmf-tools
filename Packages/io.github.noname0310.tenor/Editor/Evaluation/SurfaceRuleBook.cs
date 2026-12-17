using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    [Flags]
    internal enum SurfaceHint { None = 0, Preserve = 1, Color = 2, Normal = 4, Mask = 8, BlendWeight = 16 }

    // A build owns its rules and its name cache. A shader family cannot
    // register a global exception or change another avatar's decisions.
    internal sealed class SurfaceRuleBook
    {
        private readonly Index global = new();
        private readonly List<(string[] signature, Index index)> scoped = new();
        private readonly Dictionary<Shader, Index[]> applicable = new();

        internal SurfaceRuleBook(IEnumerable<TENORTextureRules> sources = null)
        {
            foreach (var rule in BuiltInTextureRules.All()) global.Add(rule);
            if (sources == null) return;
            var added = new HashSet<TENORTextureRules>();
            foreach (var source in sources)
            {
                if (source == null || !added.Add(source) || source.Rules == null || source.Rules.Count == 0)
                    continue;
                var index = global;
                if (source.RequiredProperties != null && source.RequiredProperties.Count > 0)
                {
                    // A partially edited signature cannot broaden the scope of a preset.
                    if (source.RequiredProperties.Any(string.IsNullOrWhiteSpace)) continue;
                    index = new Index();
                    if (source.UV0Groups != null)
                        foreach (var group in source.UV0Groups) index.Add(group);
                    scoped.Add((source.RequiredProperties.Select(p => p.Trim()).Distinct(StringComparer.Ordinal).ToArray(), index));
                }
                foreach (var rule in source.Rules) index.Add(rule);
            }
        }

        internal SurfaceHint Match(Shader shader, string property, string texture)
        {
            var result = global.Match(property, texture);
            if (shader == null || scoped.Count == 0) return result;
            if (!applicable.TryGetValue(shader, out var indices))
            {
                var matches = new List<Index>();
                foreach (var (signature, index) in scoped)
                {
                    bool present = true;
                    foreach (var name in signature)
                    {
                        if (shader.FindPropertyIndex(name) >= 0) continue;
                        present = false;
                        break;
                    }
                    if (present) matches.Add(index);
                }
                applicable.Add(shader, indices = matches.ToArray());
            }
            foreach (var index in indices) result |= index.Match(property, texture);
            return result;
        }

        // This hint belongs to an exact slot on a particular shader family.
        // Every matching declaration must agree on the scaling operation.
        internal bool TryGetNormalScale(Shader shader, string property, string texture, out string scale)
        {
            scale = null;
            if (shader == null || string.IsNullOrEmpty(property) ||
                Match(shader,property,texture) != SurfaceHint.Normal ||
                global.Match(property,texture) != SurfaceHint.None ||
                !applicable.TryGetValue(shader,out var indices)) return false;
            foreach (var index in indices)
            {
                if (index.Match(property,texture) == SurfaceHint.None) continue;
                if (!index.NormalScales.TryGetValue(property,out var name) || string.IsNullOrEmpty(name) ||
                    scale != null && scale != name) return false;
                scale = name;
            }
            return scale != null;
        }

        internal readonly struct Projection
        {
            internal readonly string Tiling;
            internal readonly string[] RequireZero;
            internal bool Valid => RequireZero != null;

            internal Projection(string tiling, string[] guards)
            {
                Tiling = tiling;
                RequireZero = guards;
            }

            internal bool Same(Projection other) => Valid && other.Valid &&
                Tiling == other.Tiling && RequireZero.SequenceEqual(other.RequireZero);
        }

        // All matching size hints must agree. A positive size hint on its
        // own cannot classify a texture or remove a safety veto.
        internal bool TryGetProjection(Shader shader, string property, string texture, out Projection result)
        {
            result = default;
            if (shader == null || string.IsNullOrEmpty(property)) return false;
            var hint = Match(shader,property,texture);
            if (hint != SurfaceHint.Color && hint != SurfaceHint.Normal &&
                hint != SurfaceHint.Mask && hint != SurfaceHint.BlendWeight) return false;
            if (!applicable.TryGetValue(shader,out var indices)) return false;
            bool found = false;
            foreach (var index in indices)
            {
                if (!index.Projections.TryGetValue(property,out var mapping)) continue;
                // Do not borrow a different author's role rule to complete
                // an incomplete mapping. Each contributing preset must match
                // this texture on its own, including its shader signature.
                if (!mapping.Valid || index.Match(property, texture) != hint ||
                    found && !result.Same(mapping)) return false;
                result = mapping;
                found = true;
            }
            return found;
        }

        private sealed class Index
        {
            private readonly Dictionary<string, SurfaceHint> names = new(StringComparer.Ordinal);
            private readonly Terms properties = new(), endings = new(), textures = new();
            private readonly Dictionary<string, SurfaceHint> propertyCache = new(StringComparer.Ordinal);
            private readonly Dictionary<string, SurfaceHint> textureCache = new(StringComparer.Ordinal);

            internal readonly Dictionary<string, string> NormalScales = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, Projection> Projections = new(StringComparer.Ordinal);

            internal void Add(TextureUV0Group group)
            {
                if (group?.Slots == null || group.Slots.Count == 0) return;
                bool valid = group.RequireZero != null && !group.RequireZero.Any(string.IsNullOrWhiteSpace);
                var guards = valid ? group.RequireZero.Select(p => p.Trim()).Distinct(StringComparer.Ordinal)
                    .OrderBy(p => p,StringComparer.Ordinal).ToArray() : null;
                var projection = new Projection(group.SharedTiling?.Trim() ?? "",guards);
                foreach (var slot in group.Slots)
                {
                    if (string.IsNullOrWhiteSpace(slot)) continue;
                    var key = slot.Trim();
                    Projections[key] = Projections.TryGetValue(key,out var old) && !old.Same(projection)
                        ? default : projection;
                }
            }

            internal void Add(TextureInputRule rule)
            {
                if (string.IsNullOrWhiteSpace(rule.Pattern)) return;
                string term = rule.Pattern.Trim();
                SurfaceHint hint = rule.Action switch
                {
                    TextureRuleAction.Color => SurfaceHint.Color,
                    TextureRuleAction.Normal => SurfaceHint.Normal,
                    TextureRuleAction.Mask => SurfaceHint.Mask,
                    TextureRuleAction.BlendWeight => SurfaceHint.BlendWeight,
                    _ => SurfaceHint.Preserve
                };
                switch (rule.Match)
                {
                    case TextureRuleMatch.PropertyName:
                        names.TryGetValue(term, out var old);
                        names[term] = old | hint;
                        if (hint == SurfaceHint.Normal)
                        {
                            string scale = rule.NormalScale?.Trim() ?? "";
                            NormalScales[term] = NormalScales.TryGetValue(term,out var prior) && prior != scale
                                ? "" : scale;
                        }
                        break;
                    case TextureRuleMatch.PropertyWords: properties.Add(term, hint); break;
                    case TextureRuleMatch.PropertyEnding: endings.Add(term, hint, true); break;
                    case TextureRuleMatch.TextureWords: textures.Add(term, hint); break;
                }
            }

            internal SurfaceHint Match(string property, string texture)
            {
                SurfaceHint input = default, image = default;
                if (!string.IsNullOrEmpty(property) && !propertyCache.TryGetValue(property, out input))
                {
                    names.TryGetValue(property, out input);
                    if (properties.HasTerms || endings.HasTerms)
                    {
                        var words = Split(property);
                        input |= properties.Match(words, words.Count);
                        input |= endings.Match(words, Ending(words), true);
                    }
                    propertyCache.Add(property, input);
                }
                if (textures.HasTerms && !string.IsNullOrEmpty(texture) && !textureCache.TryGetValue(texture, out image))
                {
                    var words = Split(texture);
                    image = textures.Match(words, words.Count);
                    textureCache.Add(texture, image);
                }
                return input | image;
            }
        }

        // Match complete words. For example, "VAT" in "VATPosition" is a
        // word, but the same three letters in "Private" carry no evidence.
        private static List<string> Split(string name)
        {
            var words = new List<string>(4);
            int start = 0;
            for (int i = 0; i <= name.Length; i++)
            {
                bool separator = i == name.Length || !char.IsLetterOrDigit(name[i]);
                if (!separator)
                {
                    if (i == start) continue;
                    char current = name[i], previous = name[i - 1];
                    bool number = char.IsDigit(current) != char.IsDigit(previous);
                    bool initial = char.IsUpper(current) && (char.IsLower(previous) ||
                        i + 1 < name.Length && char.IsLower(name[i + 1]));
                    if (!number && !initial) continue;
                }
                if (i > start) words.Add(name.Substring(start, i - start).ToLowerInvariant());
                start = separator ? i + 1 : i;
            }
            return words;
        }

        private static int Ending(List<string> words)
        {
            int n = words.Count;
            while (n > 1)
            {
                string last = words[n - 1];
                if (last == "tex" || last == "texture" || last == "map" || char.IsDigit(last[0])) n--;
                else if (n > 2 && (last == "st" || last == "nd" || last == "rd" || last == "th") &&
                    char.IsDigit(words[n - 2][0])) n -= 2;
                else break;
            }
            return n;
        }

        private sealed class Terms
        {
            private readonly Dictionary<string,SurfaceHint> entries = new(StringComparer.Ordinal);
            private int longest;
            internal bool HasTerms => longest != 0;

            internal void Add(string phrase, SurfaceHint hint, bool ending = false)
            {
                var words = Split(phrase);
                string term = string.Concat(words.Take(ending ? Ending(words) : words.Count));
                if (term.Length == 0) return;
                entries.TryGetValue(term, out var old);
                entries[term] = old | hint;
                longest = Math.Max(term.Length, longest);
            }

            internal SurfaceHint Match(List<string> words, int count, bool ending = false)
            {
                SurfaceHint hints = 0;
                for (int end = count - 1; end >= 0; end--)
                {
                    string term = words[end];
                    for (int begin = end; term.Length <= longest; )
                    {
                        if (entries.TryGetValue(term, out var hint)) hints |= hint;
                        if (begin == 0) break;
                        term = words[--begin] + term;
                    }
                    if (ending) break;
                }
                return hints;
            }
        }
    }
}
