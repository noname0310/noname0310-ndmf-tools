using System;
using System.Collections.Generic;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    // A draw can have many rows of shader data, but only one fixed-function
    // state. Neither the mesh reordering nor the default-value policy may
    // relax this contract. A separate opt-in can lower immutable Cull
    // properties to a face test, after checking every affected pass.
    // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-RenderState.html
    internal sealed class MaterialDrawContract
    {
        internal readonly struct Field
        {
            internal readonly string Name;
            internal readonly ShaderPropertyType Type;
            internal readonly bool Gamma;
            internal readonly string TextureTransform;
            internal readonly bool Cube;
            internal bool Native => Type == ShaderPropertyType.Color || Gamma;
            internal bool Texture => Type == ShaderPropertyType.Texture;
            internal bool Scalar => Type == ShaderPropertyType.Float || Type == ShaderPropertyType.Range;
            internal Field(string name, ShaderPropertyType type, bool gamma = false, string textureTransform = null,
                bool cube = false)
            {
                Name = name; Type = type; Gamma = gamma; TextureTransform = textureTransform; Cube = cube;
            }

            // The implicit _ST uniform does not appear in GetPropertyCount.
            // Read the same four values Unity uploads for this material.
            // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-PropertiesInPrograms.html
            internal Vector4 Read(Material material)
            {
                if (TextureTransform != null)
                {
                    var scale = material.GetTextureScale(TextureTransform);
                    var offset = material.GetTextureOffset(TextureTransform);
                    return new Vector4(scale.x, scale.y, offset.x, offset.y);
                }
                return Scalar ? new Vector4(material.GetFloat(Name), 0, 0, 0)
                    : Type == ShaderPropertyType.Color ? (Vector4)material.GetColor(Name) : material.GetVector(Name);
            }
        }

        internal readonly Material First;
        internal readonly List<Material> Rows = new();
        internal readonly List<Field> Fields = new();
        private readonly HashSet<string> names = new(StringComparer.Ordinal);
        private readonly ShaderPropertyUsage sources;
        private readonly ISet<string> writers;
        private readonly VrcFallbackPropertyContract fallback;
        private readonly MaterialDrawEncoder encoder;
        private readonly Func<Field, Material, bool> sharesAnimatedValue;
        private readonly Func<MaterialCullState> culling;
        private readonly IReadOnlyList<string> ignoredTags;
        internal readonly HashSet<string> CullFields = new(StringComparer.Ordinal);
        internal readonly HashSet<string> VerifyAbsent = new(StringComparer.Ordinal);
        private readonly SortedSet<string> unresolved = new(StringComparer.Ordinal);
        private readonly HashSet<string> secondaryAbsence = new(StringComparer.Ordinal);
        internal readonly HashSet<string> IndependentReferences = new(StringComparer.Ordinal);
        internal bool NeedsLinkedProof => CullFields.Count != 0 || VerifyAbsent.Count != 0 ||
            IndependentReferences.Count != 0 || Fields.Exists(f => f.Cube);
        internal readonly HashSet<string> Encoded = new(StringComparer.Ordinal);
        internal string AdditionalToggle;

        internal MaterialDrawContract(Material first, ShaderPropertyUsage sources, ISet<string> writers,
            VrcFallbackPropertyContract fallback, MaterialDrawEncoder encoder = null,
            Func<Field, Material, bool> sharesAnimatedValue = null, Func<MaterialCullState> culling = null,
            IReadOnlyList<string> ignoredTags = null)
        {
            this.encoder = encoder;
            this.sharesAnimatedValue = sharesAnimatedValue;
            this.culling = culling;
            this.ignoredTags = ignoredTags ?? Array.Empty<string>();
            Rows.Add(First = first);
            this.sources = sources;
            this.writers = writers;
            this.fallback = fallback;
        }

        // GetFloat on a [Gamma] input performs a color-space round trip.
        // Even a single ULP of drift would change a threshold comparison.
        // Preserve the exact serialized scalar/color Unity originally uploads.
        private readonly Dictionary<(Material, bool), Dictionary<string, Vector4>> saved = new();

        internal Vector4 NativeValue(Field field, Material material)
        {
            if (!field.Native) throw new ArgumentException("Expected a native color-space input.");
            var key = (material, field.Scalar);
            if (!saved.TryGetValue(key, out var values))
            {
                using var serialized = new SerializedObject(material);
                var list = serialized.FindProperty("m_SavedProperties." + (field.Scalar ? "m_Floats" : "m_Colors"));
                if (list == null || !list.isArray) throw new InvalidOperationException("unavailable saved values");
                values = new Dictionary<string, Vector4>(StringComparer.Ordinal);
                for (int i = 0; i < list.arraySize; i++)
                {
                    var pair = list.GetArrayElementAtIndex(i);
                    string name = pair.FindPropertyRelative("first").stringValue;
                    var value = pair.FindPropertyRelative("second");
                    Vector4 raw = field.Scalar ? new Vector4(value.floatValue, 0, 0, 0) : (Vector4)value.colorValue;
                    if (!values.TryAdd(name, raw)) throw new InvalidOperationException("ambiguous saved values");
                }
                saved.Add(key, values);
            }
            if (!values.TryGetValue(field.Name, out var result) || !Finite(result))
                throw new InvalidOperationException("unavailable saved input " + field.Name);
            return result;
        }

        private static bool Same(Vector4 a, Vector4 b)
        {
            for (int i = 0; i < 4; i++)
                if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) return false;
            return true;
        }

        internal static bool Finite(Vector4 v)
        {
            for (int i = 0; i < 4; i++)
                if (float.IsInfinity(v[i]) || float.IsNaN(v[i])) return false;
            return true;
        }

        private static bool TextureInput(Material material, int index, string name)
        {
            var image = material.GetTexture(name);
            bool cube = material.shader.GetPropertyTextureDimension(index) == TextureDimension.Cube;
            if (image != null) return cube ? image is Cubemap : image is Texture2D;
            if (image is not null) return false;
            // A null material reference uses the ShaderLab default. Carry
            // it to each generated binding, including normal and mask maps.
            // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-Properties.html
            string value = material.shader.GetPropertyTextureDefaultName(index);
            return value is "white" or "black" or "gray" or "bump" or "red" || cube && value == "";
        }

        // Thry Shader Optimizer uses this override only to derive property
        // names when locking a supported shader. Some cloning tools add it
        // even to shaders with no lock drawer. Never ignore a suffix on a
        // shader that could use it, or any other tag.
        private static void AlignInactiveEditorMetadata(Material first, Material probe)
        {
            const string suffix = "thry_rename_suffix";
            string a = first.GetTag(suffix, false, "");
            string b = probe.GetTag(suffix, false, "");
            if (a == b) return;
            var shader = first.shader;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
                foreach (var attribute in shader.GetPropertyAttributes(i))
                    if (attribute.IndexOf("ThryShaderOptimizerLockButton", StringComparison.OrdinalIgnoreCase) >= 0) return;
            probe.SetOverrideTag(suffix, a);
        }

        private bool SimplifyFallback => encoder?.AllowSecondaryFallbackChanges == true;

        // The display shader still receives the actual row values. Secondary
        // numeric safety properties can keep the first row's public value.
        // Keep texture routing explicit so exclusions, UV remapping and
        // the safety atlas still apply, including to normal and detail maps.
        private bool NeedsEncoding(Field field, int index)
        {
            if (VrcFallbackPropertyContract.PrimaryAttribute(First.shader, index)) return true;
            return fallback.MayUse(First, field.Name) && (field.Texture || !SimplifyFallback ||
                field.Name == "_EmissionColor" || !fallback.Secondary(field.Name));
        }

        private bool EquivalentState(Material other, ShaderPropertyUsage.Programs programs)
        {
            if (SavedMaterialProperties.Equivalent(First, other, ignoredTags)) return true;
            // Fallback shaders can revive saved values that are absent from
            // the current Properties block. Approximating those must never
            // suppress an input of the regular program or a runtime writer.
            var proof = sources.Get(First.shader);
            var deferred = new HashSet<string>(StringComparer.Ordinal);
            var missing = new HashSet<string>(StringComparer.Ordinal);
            bool Secondary(string name, bool texture)
            {
                if (!SimplifyFallback || First.shader.FindPropertyIndex(name) >= 0 || !fallback.Secondary(name) ||
                    writers.Contains(name) || programs.ShaderLabStateIdentifiers.Contains(name)) return false;
                if (proof.MayUse(name)) deferred.Add(name);
                if (texture)
                {
                    // A shader may borrow only the sampler, transform or
                    // dimensions of a texture absent from its Properties block.
                    var family = UnusedMaterialResources.InputFamily(name, proof);
                    family.Add(name + "_ST");
                    if (family.Overlaps(writers) || family.Overlaps(programs.ShaderLabStateIdentifiers)) return false;
                    foreach (string input in family)
                        if (proof.MayUse(input)) deferred.Add(input);
                }
                return true;
            }
            bool MissingTexture(string name)
            {
                var shader = First.shader;
                int index = shader.FindPropertyIndex(name);
                if (index < 0 || shader.GetPropertyType(index) != ShaderPropertyType.Texture ||
                    shader.GetPropertyTextureDimension(index) is not (TextureDimension.Tex2D or TextureDimension.Tex3D or
                        TextureDimension.Cube or TextureDimension.Tex2DArray or TextureDimension.CubeArray) ||
                    (shader.GetPropertyFlags(index) & (ShaderPropertyFlags.PerRendererData | ShaderPropertyFlags.MainTexture)) != 0 ||
                    First.GetTexture(name) != null || other.GetTexture(name) != null ||
                    fallback.MayUse(First, name) || fallback.MayUse(other, name)) return false;
                var family = UnusedMaterialResources.InputFamily(name, proof);
                if (family.Overlaps(writers) || family.Overlaps(programs.ShaderLabStateIdentifiers)) return false;
                // Do not assume that a broken reference stays broken. Verify the
                // entire binding family is absent in every reachable program.
                missing.Add(name);
                return true;
            }
            if (!SavedMaterialProperties.EquivalentExcept(First, other, Secondary, MissingTexture, ignoredTags)) return false;
            secondaryAbsence.UnionWith(deferred);
            foreach (var name in missing)
            {
                unresolved.Add(name);
                deferred.UnionWith(UnusedMaterialResources.InputFamily(name, proof));
            }
            VerifyAbsent.UnionWith(deferred);
            return true;
        }

        private string TextureIssue(Material material, int index, string property)
        {
            var shader = First.shader;
            if (shader.GetPropertyTextureDimension(index) is not (TextureDimension.Tex2D or TextureDimension.Cube) ||
                !TextureInput(First, index, property) || !TextureInput(material, index, property))
                return "unsupported texture " + property;
            var family = UnusedMaterialResources.InputFamily(property, sources.Get(shader));
            if (family.Overlaps(writers) || family.Overlaps(sources.GetPrograms(shader).ShaderLabStateIdentifiers))
                return "mutable sampler or derived input " + property;
            return null;
        }

        internal bool IncludesCommonDefaults { get; private set; }

        private MaterialDrawContract CopyPrepared()
        {
            var copy = new MaterialDrawContract(First, sources, writers, fallback, encoder, sharesAnimatedValue, culling, ignoredTags)
            {
                prepared = true, IncludesCommonDefaults = IncludesCommonDefaults, AdditionalToggle = AdditionalToggle
            };
            for (int i = 1; i < Rows.Count; i++) copy.Rows.Add(Rows[i]);
            copy.Fields.AddRange(Fields);
            copy.names.UnionWith(names);
            copy.Encoded.UnionWith(Encoded);
            copy.CullFields.UnionWith(CullFields);
            copy.VerifyAbsent.UnionWith(VerifyAbsent);
            copy.secondaryAbsence.UnionWith(secondaryAbsence);
            copy.unresolved.UnionWith(unresolved);
            copy.IndependentReferences.UnionWith(IndependentReferences);
            return copy;
        }

        // A live sample prevents dropping a missing reference. Instead give
        // each original row its own texture property with the original default
        // and serialized reference. Never borrow an empty sampler from another
        // row or turn a stale reference into a known-null reference.
        internal MaterialDrawContract WithIndependentReferences(string observed)
        {
            if (unresolved.Count == 0 || IndependentReferences.Count != 0 || Rows.Count > 8 ||
                secondaryAbsence.Contains(observed) || !VerifyAbsent.Contains(observed)) return null;
            var shader = First.shader;
            var copy = CopyPrepared();
            copy.VerifyAbsent.Clear();
            copy.VerifyAbsent.UnionWith(secondaryAbsence);
            foreach (var name in unresolved)
            {
                int index = shader.FindPropertyIndex(name);
                // Keep the absence proof obligation for unsupported dimensions.
                if (index >= 0 && shader.GetPropertyTextureDimension(index) is not (TextureDimension.Tex2D or TextureDimension.Cube))
                {
                    copy.VerifyAbsent.UnionWith(UnusedMaterialResources.InputFamily(name, sources.Get(shader)));
                    continue;
                }
                if (index < 0 || !copy.names.Add(name) ||
                    name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("ALTO_", StringComparison.Ordinal) ||
                    (shader.GetPropertyFlags(index) & ShaderPropertyFlags.Gamma) != 0 ||
                    !PpLexer.IdentifierStart(name[0]) ||
                    Rows.Exists(m => m.GetTexture(name) is not null || TextureIssue(m, index, name) != null)) return null;
                foreach (char c in name) if (!PpLexer.IdentifierPart(c)) return null;
                for (int i = index + 1; i < shader.GetPropertyCount(); i++)
                    if (shader.GetPropertyName(i) == name) return null;
                copy.Fields.Add(new Field(name, ShaderPropertyType.Texture, cube: shader.GetPropertyTextureDimension(index) == TextureDimension.Cube));
                copy.IndependentReferences.Add(name);
            }
            return copy.VerifyAbsent.Contains(observed) || copy.IndependentReferences.Count == 0 ? null : copy;
        }

        // A program can run out of texture bindings even after sharing the
        // different row inputs. On actual compiler evidence, include unchanged
        // implicit defaults in the same sharing proof. The original contract
        // is never mutated: a failed retry must leave smaller groups intact.
        internal MaterialDrawContract WithCommonDefaults(ISet<string> active)
        {
            if (IncludesCommonDefaults || active == null || active.Count < 2) return null;
            var shader = First.shader;
            var candidates = new Dictionary<(string Default, bool Normal), List<string>>();
            const ShaderPropertyFlags blocked = ShaderPropertyFlags.PerRendererData | ShaderPropertyFlags.Gamma |
                ShaderPropertyFlags.MainTexture | ShaderPropertyFlags.MainColor;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                if (shader.GetPropertyType(i) != ShaderPropertyType.Texture ||
                    shader.GetPropertyTextureDimension(i) != TextureDimension.Tex2D || (shader.GetPropertyFlags(i) & blocked) != 0)
                    continue;
                var name = shader.GetPropertyName(i);
                if (string.IsNullOrEmpty(name) || names.Contains(name) || unresolved.Contains(name) ||
                    !active.Contains(name) || First.GetTexture(name) is not null ||
                    shader.FindPropertyIndex(name) != i || name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("ALTO_", StringComparison.Ordinal) || fallback.MayUse(First, name) ||
                    TextureIssue(First, i, name) != null || !PpLexer.IdentifierStart(name[0])) continue;
                bool valid = true;
                foreach (var ch in name)
                    if (!PpLexer.IdentifierPart(ch)) { valid = false; break; }
                if (!valid || Rows.Exists(m => m.GetTexture(name) is not null)) continue;
                var key = (shader.GetPropertyTextureDefaultName(i), (shader.GetPropertyFlags(i) & ShaderPropertyFlags.Normal) != 0);
                if (!candidates.TryGetValue(key, out var group)) candidates.Add(key, group = new List<string>());
                group.Add(name);
            }
            MaterialDrawContract copy = null;
            foreach (var group in candidates.Values)
            {
                if (group.Count < 2) continue;
                if (copy == null)
                {
                    copy = CopyPrepared();
                    copy.IncludesCommonDefaults = true;
                }
                foreach (string name in group)
                {
                    copy.names.Add(name);
                    copy.Fields.Add(new Field(name, ShaderPropertyType.Texture, false));
                }
            }
            return copy;
        }

        private bool prepared;
        internal void PrepareInputs()
        {
            if (prepared || encoder == null || Encoded.Count == 0) return;
            var shader = First.shader;
            var additions = new HashSet<string>(
                encoder.AdditionalTextures(Rows.AsReadOnly(), new List<string>(Encoded).AsReadOnly()),
                StringComparer.Ordinal);
            additions.ExceptWith(Encoded);
            var fields = new List<Field>();
            var flags = ShaderPropertyFlags.Gamma | ShaderPropertyFlags.PerRendererData;
            for (int i = 0; i < shader.GetPropertyCount() && additions.Count > 0; i++)
            {
                string name = shader.GetPropertyName(i);
                if (!additions.Contains(name)) continue;
                if (names.Contains(name) || shader.GetPropertyType(i) != ShaderPropertyType.Texture ||
                    shader.GetPropertyTextureDimension(i) != TextureDimension.Tex2D ||
                    (shader.GetPropertyFlags(i) & flags) != 0 || writers.Contains(name) ||
                    sources.GetPrograms(shader).ShaderLabStateIdentifiers.Contains(name) ||
                    name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("ALTO_", StringComparison.Ordinal))
                    throw new InvalidOperationException("ineligible shared property " + name);
                foreach (var row in Rows)
                    if (row.GetTexture(name) != First.GetTexture(name) || !encoder.CanEncode(row, name) ||
                        TextureIssue(row, i, name) != null)
                        throw new InvalidOperationException("unavailable shared input " + name);
                for (int j = i + 1; j < shader.GetPropertyCount(); j++)
                    if (shader.GetPropertyName(j) == name)
                        throw new InvalidOperationException("ambiguous shared texture " + name);
                additions.Remove(name);
                fields.Add(new Field(name, ShaderPropertyType.Texture, false));
            }
            if (additions.Count != 0) throw new InvalidOperationException("unknown shared input");
            foreach (var field in fields)
            {
                names.Add(field.Name); Fields.Add(field); Encoded.Add(field.Name);
            }
            prepared = true;
        }

        // Equality is checked after normalizing *only* independently proven
        // row fields on a disposable copy. This also compares render queue,
        // pass enables, serialized tags, keywords, GI flags, instancing,
        // texture transforms, hidden properties and unknown serialized data.
        internal bool TryAppend(Material next, out string issue, bool orderedQueues = false)
        {
            issue = null;
            if (Rows.Contains(next)) return true;
            if (First == null || next == null || First.shader == null || First.shader != next.shader ||
                First.parent != null || next.parent != null ||
                (orderedQueues ? !MaterialQueueOrder.InRange(First.renderQueue, next.renderQueue)
                    : First.renderQueue != next.renderQueue))
            { issue = "different shader, queue or inherited material"; return false; }
            if (!VrcFallbackPropertyContract.SameSelection(First, next))
            { issue = "different shader keywords or safety fallback"; return false; }
            var shader = First.shader;
            var programs = sources.GetPrograms(shader);
            if (programs.Uncertain != null || !programs.ShaderLabStatesComplete || programs.Passes.Count == 0)
            { issue = programs.Uncertain ?? "incomplete pass or fixed-function state"; return false; }
            // A ShaderLab inspector may repeat a display-only property. Never
            // route an ambiguous ID. Its full serialized value must survive
            // the equality check below.
            var properties = new HashSet<string>(StringComparer.Ordinal);
            var repeated = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0, count = shader.GetPropertyCount(); i < count; i++)
            {
                string property = shader.GetPropertyName(i);
                if (!properties.Add(property)) repeated.Add(property);
            }
            bool hidden = VrcFallbackPropertyContract.Tag(First) == "Hidden";
            var delta = new List<Field>();
            Material probe = null;
            try
            {
                for (int i = 0, count = shader.GetPropertyCount(); i < count; i++)
                {
                    string name = shader.GetPropertyName(i);
                    if (repeated.Contains(name)) continue;
                    var field = new Field(name, shader.GetPropertyType(i), (shader.GetPropertyFlags(i) & ShaderPropertyFlags.Gamma) != 0);
                    if (field.Texture)
                    {
                        // Route an immutable scale/offset together with its texture.
                        // A ShaderLab property shadowing _ST, or any writer of
                        // the transform family, defeats this substitution.
                        var transform = new Field(name + "_ST", ShaderPropertyType.Vector, textureTransform: name);
                        var st = transform.Read(First);
                        var other = transform.Read(next);
                        bool differs = !Same(st, other);
                        if (First.GetTexture(name) == next.GetTexture(name) && !differs) continue;
                        if (differs)
                        {
                            if (!Finite(st) || !Finite(other) || properties.Contains(transform.Name) ||
                                writers.Contains(transform.Name) || programs.ShaderLabStateIdentifiers.Contains(transform.Name) ||
                                !sources.Get(shader).MayExpandName(transform.Name))
                            { issue = "unresolved texture transform " + transform.Name; return false; }
                            if (!names.Contains(transform.Name)) delta.Add(transform);
                            probe ??= Object.Instantiate(next);
                            probe.SetTextureScale(name, First.GetTextureScale(name));
                            probe.SetTextureOffset(name, First.GetTextureOffset(name));
                        }
                        issue = TextureIssue(next, i, name);
                        if (issue != null) return false;
                        if (shader.GetPropertyTextureDimension(i) == TextureDimension.Cube)
                            field = new Field(name, field.Type, field.Gamma, cube: true);
                    }
                    else
                    {
                        if (!field.Scalar && field.Type != ShaderPropertyType.Color && field.Type != ShaderPropertyType.Vector)
                            continue; // Serialized equality still covers integers and future types.
                        var a = field.Read(First); var b = field.Read(next);
                        if (Same(a, b)) continue;
                        if (!Finite(a) || !Finite(b)) { issue = "non-finite property " + name; return false; }
                    }
                    if (programs.ShaderLabStateIdentifiers.Contains(name) &&
                        (!field.Scalar || field.Gamma || culling == null || !culling().CanRoute(name, First, next, writers)))
                    { issue = "fixed-function state " + name; return false; }
                    var forbidden = ShaderPropertyFlags.PerRendererData;
                    if (!field.Scalar) forbidden |= ShaderPropertyFlags.Gamma;
                    bool visible = !hidden && NeedsEncoding(field, i);
                    bool animated = writers.Contains(name);
                    bool share = animated && !field.Texture && !visible && sharesAnimatedValue?.Invoke(field, next) == true;
                    if ((shader.GetPropertyFlags(i) & forbidden) != 0 ||
                        animated && !share || name == ShaderVertexIdRewriter.OffsetProperty ||
                        name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("ALTO_", StringComparison.Ordinal))
                    { issue = "mutable or engine-owned input " + name; return false; }
                    // Hidden draws nothing when Safety blocks this shader.
                    // Keep primary fallback inputs common or explicitly encoded.
                    // https://creators.vrchat.com/avatars/shader-fallback-system/
                    if (visible && (field.Cube || encoder == null || !encoder.CanEncode(First, name) || !encoder.CanEncode(next, name)))
                    { issue = "VRChat fallback input " + name; return false; }
                    if (probe == null) probe = Object.Instantiate(next);
                    if (field.Texture) probe.SetTexture(name, First.GetTexture(name));
                    else if (field.Scalar) probe.SetFloat(name, field.Gamma ? NativeValue(field, First).x : First.GetFloat(name));
                    else if (field.Type == ShaderPropertyType.Color) probe.SetColor(name, NativeValue(field, First));
                    else probe.SetVector(name, First.GetVector(name));
                    if (!share && !names.Contains(name)) delta.Add(field);
                }
                if (orderedQueues)
                {
                    // Normalize only the comparison copy. Preserve the distinction
                    // between an inherited queue (-1) and an explicit override.
                    probe ??= Object.Instantiate(next);
                    using var source = new SerializedObject(First);
                    probe.renderQueue = source.FindProperty("m_CustomRenderQueue")?.intValue ?? First.renderQueue;
                }
                if (probe != null)
                {
                    AlignInactiveEditorMetadata(First, probe);
                    // EmissiveIsBlack is only a GI hint. Never conflate a
                    // material contributing baked or realtime light with one
                    // that has no GI contribution.
                    const MaterialGlobalIlluminationFlags hint = MaterialGlobalIlluminationFlags.EmissiveIsBlack;
                    if (SimplifyFallback && ((probe.globalIlluminationFlags | First.globalIlluminationFlags) & ~hint) == 0)
                        probe.globalIlluminationFlags = First.globalIlluminationFlags;
                }
                if (!EquivalentState(probe != null ? probe : next, programs))
                { issue = "different pass, keyword, tag, texture transform or other material state"; return false; }
                foreach (var field in delta)
                {
                    names.Add(field.Name); Fields.Add(field);
                    if (programs.ShaderLabStateIdentifiers.Contains(field.Name)) CullFields.Add(field.Name);
                    if (field.TextureTransform == null && !hidden && NeedsEncoding(field, shader.FindPropertyIndex(field.Name)))
                        Encoded.Add(field.Name);
                }
                Rows.Add(next);
                return true;
            }
            finally { if (probe != null) Object.DestroyImmediate(probe); }
        }
    }
}
