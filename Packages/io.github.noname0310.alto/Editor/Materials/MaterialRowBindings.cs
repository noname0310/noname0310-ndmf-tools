using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    // A single draw has one set of uniforms. Its triangle-local row selects
    // immutable shader values, never render state or a different keyword set.
    internal sealed class MaterialRowBindings : IDisposable
    {
        internal const string Prefix = "ALTO_Row_";
        internal const string Selector = Prefix + "Id";
        internal const string Table = Prefix + "Table";
        internal sealed class Resource
        {
            internal string Name;
            internal bool RouteTexelSize;
            internal bool Cube;
            internal bool RouteHdr;
            internal string HlslType => Cube ? "TextureCube" : "Texture2D";
            internal bool Routes(string input) =>
                RouteTexelSize && input == Name + "_TexelSize" || RouteHdr && input == Name + "_HDR";
            private string derivedPrefix, transform;
            private readonly HashSet<string> authored = new(StringComparer.Ordinal);
            internal IEnumerable<string> CompanionProperties => authored.OrderBy(n => n, StringComparer.Ordinal);
            internal void CollectIndependentInputs(Shader shader)
            {
                derivedPrefix = Name + "_";
                transform = Name + "_ST";
                for (int i = 0; i < shader.GetPropertyCount(); i++)
                {
                    string input = shader.GetPropertyName(i);
                    if (input.Length <= Name.Length || !input.StartsWith(Name, StringComparison.Ordinal) || input == transform ||
                        shader.GetPropertyType(i) == ShaderPropertyType.Texture) continue;
                    switch (input.Substring(Name.Length))
                    {
                        case "_TexelSize": case "_HDR": case "_MipInfo": case "_StreamingMipmaps": continue;
                    }
                    // A separate ShaderLab input is accounted for by the
                    // property contract. The prefix alone does not make it
                    // a Unity-provided texture parameter.
                    authored.Add(input);
                }
            }
            internal bool Derived(string symbol) => symbol.StartsWith(derivedPrefix, StringComparison.Ordinal) &&
                symbol != transform && !authored.Contains(symbol);
            internal Texture[] Images;
            internal IReadOnlyList<Material> IndependentReferences;
            internal string ImageIndex;
            private uint packedIndices;
            internal void MapDrawImages(Texture[] rows) => ImageIndex = Index(rows, Images, out packedIndices);

            internal string SamplerForRow(int row, int count)
            {
                if (HasDecoder || count > 8 || (uint)row >= count)
                    throw new InvalidOperationException("unsupported sampler row");
                int index = Images.Length == count ? row : (int)(packedIndices >> (row * 3) & 7u);
                return Sampler(index);
            }
            // For a small table, all row-to-image indices fit in one
            // literal. Two rows using the same image must not consume two
            // bindings or introduce two identical fragment samples.
            private static string Index(Texture[] rows, Texture[] images, out uint indices)
            {
                indices = 0;
                if (images.Length == rows.Length) return Selector;
                if (images.Length == 1) return "0u";
                if (rows.Length > 8) throw new MaterialDrawLimitException("texture index table exceeds eight rows", 8);
                for (int i = 0; i < rows.Length; i++)
                {
                    int slot = System.Array.IndexOf(images, rows[i]);
                    if (slot < 0) throw new InvalidOperationException("missing source image");
                    indices |= (uint)slot << (i * 3);
                }
                return "((0x" + indices.ToString("X", CultureInfo.InvariantCulture) + "u >> (" + Selector + " * 3u)) & 7u)";
            }
            internal bool SeparateFirst, HasDefault;
            internal MaterialSampleEncoding Decoder;
            internal Texture Packed;
            // Physical selection is per property. Logical selection is per
            // page, including a safe index on rows that sample another page.
            private Resource[] pages;
            private string suffix = "";
            internal bool SingleRead => Decoder != null;
            internal bool HasDecoder => SingleRead || pages != null;
            internal bool Encoded(int row) => Page(row) != null;
            internal Resource Page(int row) => SingleRead ? this : pages?[row];
            internal IEnumerable<Resource> Encodings
            {
                get
                {
                    if (SingleRead) yield return this;
                    if (pages != null)
                        foreach (var page in pages)
                            if (page != null) yield return page;
                }
            }
            internal bool NeedsSampler => Encodings.Any(p => p.Decoder.RequiresSourceSampler);

            internal void PackSubsets(Texture2D[] rows, IReadOnlyList<MaterialSampleSubset> selections)
            {
                if (selections == null || selections.Count == 0) return;
                if (HasDecoder || rows.Length > 8 || selections.Count > Images.Length / 2)
                    throw new InvalidOperationException("invalid texture page count");
                var physical = (Texture2D[])rows.Clone();
                var used = new HashSet<Texture2D>();
                var choices = new List<Resource>();
                foreach (var selection in selections)
                {
                    var inputs = selection?.Images.ToArray();
                    if (inputs == null || inputs.Length < 2 || inputs.Length >= Images.Length ||
                        inputs.Any(t => t == null || !Images.Contains(t) || !used.Add(t) ||
                            !TexturePayload.SameSampling(t, inputs[0]) || (t.mipmapCount > 1) != (inputs[0].mipmapCount > 1)))
                        throw new InvalidOperationException("invalid or overlapping partial texture layout");
                    var logical = new Texture2D[rows.Length];
                    for (int i = 0; i < rows.Length; i++)
                    {
                        bool match = inputs.Contains(rows[i]);
                        if (match) physical[i] = inputs[0];
                        logical[i] = match ? rows[i] : inputs[0];
                    }
                    choices.Add(new Resource
                    {
                        Name = Name, Images = inputs, Decoder = selection.Encoding, ImageIndex = Index(logical, inputs, out _),
                        suffix = choices.Count == 0 ? "" : "_Page" + choices.Count.ToString(CultureInfo.InvariantCulture)
                    });
                }
                Images = physical.Distinct().ToArray();
                ImageIndex = Index(physical, Images, out _);
                pages = new Resource[Images.Length];
                foreach (var page in choices) pages[Array.IndexOf(Images, page.Images[0])] = page;
                SeparateFirst = true;
            }
            internal string ViewIndex => Prefix + Name + "_View";
            internal string PackedName => Prefix + Name + "_Data" + suffix;
            internal string Reader => Prefix + Name + "_Reader" + suffix;
            internal string SharedSampler => Sampler(0);
            internal bool InvariantDefault => HasDefault && Images.Length == 1 && Shared(0);
            internal bool SameSampler => InvariantDefault || !Cube && !HasDefault && Images.All(t =>
                TexturePayload.SameSampling(Images[0], t) && (t.mipmapCount > 1) == (Images[0].mipmapCount > 1));
            // Unity pairs a separate HLSL SamplerState with its named texture.
            // A D3D11 stage has only 16 such slots. Reuse the sampler within
            // one property while keeping the images and coordinates distinct.
            // Snapshot on the editor thread. The proof can run on workers.
            // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-SamplerStates.html
            // https://learn.microsoft.com/en-us/windows/win32/direct3d11/overviews-direct3d-11-resources-limits
            private int[] samplerOwners;
            // Logical names remain distinct for token-pasted UV transforms.
            // Physical names are shared only by equal generated Texture2D
            // bindings, never by the artist's original ShaderLab properties.
            private string[] shared;
            internal void Share(int index, string texture)
            {
                shared ??= new string[Images.Length];
                shared[index] = texture;
            }
            internal bool Shared(int index) => shared?[index] != null;
            internal string Physical(int index) => shared?[index] ?? Binding(index);
            internal void CaptureSamplers()
            {
                if (Cube || SingleRead || Images.Length < 2) return;
                samplerOwners = new int[Images.Length];
                for (int i = 0; i < Images.Length; i++)
                {
                    samplerOwners[i] = i;
                    var image = (Texture2D)Images[i];
                    // The implicit ShaderLab default has no known sampler.
                    if (image == null || Encoded(i)) continue;
                    for (int j = 0; j < i; j++)
                    {
                        var other = (Texture2D)Images[j];
                        if (samplerOwners[j] != j || other == null || Encoded(j) ||
                            !TexturePayload.SameSampling(image, other) ||
                            (image.mipmapCount > 1) != (other.mipmapCount > 1) ||
                            image.ignoreMipmapLimit != other.ignoreMipmapLimit ||
                            image.mipmapLimitGroup != other.mipmapLimitGroup ||
                            image.streamingMipmaps != other.streamingMipmaps ||
                            image.streamingMipmapsPriority != other.streamingMipmapsPriority) continue;
                        samplerOwners[i] = j;
                        break;
                    }
                }
            }

            internal bool OwnsSampler(int index) => samplerOwners == null || samplerOwners[index] == index;
            internal string Sampler(int index) => "sampler" + (Encoded(index) ? Page(index).PackedName : Physical(samplerOwners?[index] ?? index));
            internal int FirstNewBinding => SeparateFirst ? 0 : 1;
            internal string Binding(int i) => Encoded(i) ? Page(i).Reader :
                i == 0 && !SeparateFirst ? Name : Prefix + Name + "_" + i;
        }

        private readonly MaterialDrawContract contract;
        internal readonly Dictionary<string, Resource> Textures = new(StringComparer.Ordinal);
        private readonly List<Vector4[]> numbers = new();
        private readonly Dictionary<string, (int Column, int Component)> offsets = new(StringComparer.Ordinal);
        private int scalars = 0, scalarColumn;
        private readonly List<MaterialDrawContract.Field> uniforms = new();
        private const int NativeBindingLimit = 128;
        private readonly Dictionary<string, int[]> uniformOwners;
        internal bool CompactUniforms => uniformOwners != null;

        // Share only within a single field. Distinct Color, HDR, Gamma and
        // typed scalar declarations have independent Unity upload semantics.
        // Keep the usual shader layout and cache keys when it already fits.
        private Dictionary<string, int[]> CompactNativeRows()
        {
            var owners = new Dictionary<string, int[]>(StringComparer.Ordinal);
            var seen = new Dictionary<(int, int, int, int), int>();
            int bindingsUsed = 0;
            foreach (var field in uniforms)
            {
                seen.Clear();
                var indices = new int[Count];
                for (int row = 0; row < Count; row++)
                {
                    var value = UniformValue(field, row);
                    var key = (BitConverter.SingleToInt32Bits(value.x), BitConverter.SingleToInt32Bits(value.y),
                        BitConverter.SingleToInt32Bits(value.z), BitConverter.SingleToInt32Bits(value.w));
                    if (!seen.TryGetValue(key, out int owner))
                    {
                        if (++bindingsUsed > NativeBindingLimit)
                            throw new MaterialDrawLimitException("row binding budget exceeded");
                        seen.Add(key, owner = row);
                    }
                    indices[row] = owner;
                }
                owners.Add(field.Name, indices);
            }
            return owners;
        }

        private Vector4 UniformValue(MaterialDrawContract.Field field, int row) =>
            field.Native ? contract.NativeValue(field, contract.Rows[row]) : field.Read(contract.Rows[row]);

        private int UniformRow(string name, int row) => uniformOwners == null ? row : uniformOwners[name][row];
        private readonly Dictionary<string, string> types = new(StringComparer.Ordinal);

        // ShaderLab Int and Integer have different backing types. Retain
        // Unity's upload path and each expanded HLSL declaration independently.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-Properties.html
        internal string InputType(MaterialDrawContract.Field field) =>
            types.TryGetValue(field.Name, out var type) ? type : field.Scalar ? "float" : "float4";

        private void FindTypes(MaterialProgramSource source, MaterialDrawContract.Field field)
        {
            if (source == null || !source.Linked || !field.Scalar) return;
            foreach (var program in source.Programs)
            {
                if (!program.Identifiers.Contains(field.Name)) continue;
                for (int i = 1; i + 1 < program.Tokens.Length; i++)
                {
                    if (program.At(i) != field.Name || program.At(i + 1) != ";") continue;
                    var type = program.At(i - 1);
                    if (program.Definitions.Contains(type))
                    {
                        var candidates = program.Macros.Where(m => m.Name == type && m.Parameters == null &&
                            m.Tokens.Length == 1).Select(m => m.Tokens[0].Text).Distinct().Take(2).ToArray();
                        if (candidates.Length != 1) continue;
                        type = candidates[0];
                    }
                    if (type != "int" && type != "uint" && type != "bool") continue;
                    if (types.TryGetValue(field.Name, out var old) && old != type)
                        throw new InvalidOperationException("conflicting scalar declarations " + field.Name);
                    types[field.Name] = type;
                }
            }
        }
        private readonly HashSet<Object> owned = new();
        private readonly List<(string Name, Texture Texture)> bindings = new();
        internal readonly int Count;
        // Indexed immediate-constant buffers can be lowered to many selects
        // on some GPUs. Only a literal two-way select or a very small vertex
        // table is used. Larger tables use a single, row-major point load.
        internal bool HasDecoder => Textures.Values.Any(t => t.HasDecoder);
        private bool inlineTable;
        internal bool Lookup => !inlineTable && numbers.Count > 0 && Count > 2 && (!PassValues || Count > 8);

        // One lookup in both vertex and pixel stages consumes two entries
        // in the combined texture budget. Keep the normal fast path unless
        // native compilation actually exceeded the binding limit.
        internal bool TryInlineTable()
        {
            if (!Lookup || Count > 4 || Count * numbers.Count > 32 || bindings.Count != 0) return false;
            Properties.Length = tableOffset;
            inlineTable = true;
            return true;
        }
        internal void RestoreLookup()
        {
            if (!inlineTable) return;
            inlineTable = false;
            Property(Table, "2D", "\"black\" {}");
        }
        private readonly int tableOffset;
        internal bool SharesBindings { get; private set; }
        internal readonly bool PassValues;
        internal int VaryingWidth => NumericColumns != 1 ? 4 : scalars > 0 ? scalars :
            uniforms.Count == 1 && uniforms[0].Scalar ? 1 : 4;
        internal string VaryingType => VaryingWidth == 1 ? "float" : "float" + VaryingWidth;
        internal int NumericColumns => numbers.Count + uniforms.Count;
        internal string TableKind => Lookup ? "point load" : Count == 2 ? "two-way select" : "row-major constants";
        internal readonly StringBuilder Properties = new();
        private static string ColorName(string name, int i) => Prefix + name + "_Color" + i;

        internal MaterialRowBindings(MaterialDrawContract plan, MaterialMergeStrategy strategy, int triangles = 0,
            bool linked = false, MaterialDrawEncoder encoder = null, MaterialProgramSource source = null,
            bool shareBindings = false)
        {
            contract = plan;
            Count = contract.Rows.Count;
            if (Count < 2 || Count > 256) throw new InvalidOperationException("unsupported material row count");
            foreach (var field in plan.Fields)
            {
                FindTypes(source, field);
                if (field.Texture)
                {
                    bool independent = plan.IndependentReferences.Contains(field.Name);
                    if (field.Cube && (!linked || source?.Linked != true))
                        throw new InvalidOperationException("cubemaps require linked programs");
                    // Keep the native type of each image array. The optional
                    // encoding API and sampler sharing operate on 2D rows only.
                    (Texture[], Texture[]) Inputs<T>() where T : Texture
                    {
                        var rows = plan.Rows.Select(m => (T)m.GetTexture(field.Name)).ToArray();
                        return (rows, independent ? rows : rows.Distinct().ToArray());
                    }
                    var (originals, images) = field.Cube ? Inputs<Cubemap>() : Inputs<Texture2D>();
                    bool hasDefault = images.Any(t => t == null);
                    // Preserve Unity's live texel size for each physical image.
                    // An atlas or decoder can have different dimensions even
                    // when the visible sample is equivalent.
                    bool Implicit(string suffix)
                    {
                        string property = field.Name + suffix;
                        if (!linked || source?.Linked != true ||
                            !source.Programs.Any(p => p.Identifiers.Contains(property) || p.Directives.Contains(property))) return false;
                        if (plan.First.shader.FindPropertyIndex(property) >= 0)
                            throw new InvalidOperationException("authored texture metadata " + property);
                        return true;
                    }
                    bool routeSize = Implicit("_TexelSize");
                    bool routeHdr = field.Cube && Implicit("_HDR");
                    // Streamed images must remain ordinary Texture2D assets.
                    // Independent images can still share hardware sampling state.
                    var request = encoder == null || independent || field.Cube ? null :
                        new MaterialSampler((Texture2D[])images, plan, field.Name, strategy, triangles, linked);
                    var custom = hasDefault || routeSize || request == null ? null : encoder.SelectSampling(request);
                    if (images.Length > 1 && custom == null && strategy != MaterialMergeStrategy.MinimizeMaterialSlots)
                        throw new InvalidOperationException("different texture layouts or sampling states require independent bindings");
                    if (images.Length > 1 && custom == null && Count > 8)
                        throw new MaterialDrawLimitException("independent image selection exceeds eight rows", 8);
                    var resource = new Resource { Name = field.Name, Images = images, Decoder = custom, RouteTexelSize = routeSize,
                        Cube = field.Cube, RouteHdr = routeHdr,
                        IndependentReferences = independent ? plan.Rows : null,
                        HasDefault = hasDefault, SeparateFirst = linked || plan.Encoded.Contains(field.Name) };
                    resource.MapDrawImages(originals);
                    if (!routeSize && custom == null && request != null && images.Length >= 3)
                    {
                        resource.PackSubsets((Texture2D[])originals, encoder.SelectSamplingSubsets(request));
                    }
                    resource.CollectIndependentInputs(plan.First.shader);
                    resource.CaptureSamplers();
                    Textures.Add(field.Name, resource);
                }
                else if (field.Native || types.ContainsKey(field.Name))
                {
                    // Keep Unity's native Color upload/conversion (including
                    // negative HDR values) instead of approximating gamma math.
                    uniforms.Add(field);
                }
                else Pack(field);
            }
            if (numbers.Count > 128 || Textures.Count * Count > 1024 || uniforms.Count > NativeBindingLimit)
                throw new MaterialDrawLimitException("row binding budget exceeded");
            if (uniforms.Count * Count > NativeBindingLimit)
            {
                if (strategy != MaterialMergeStrategy.MinimizeMaterialSlots)
                    throw new MaterialDrawLimitException("row binding budget exceeded");
                uniformOwners = CompactNativeRows();
            }
            DeclareProperties(plan.First.shader, linked && shareBindings, source);
            // Projection is unknown at build time. In the absence of any
            // texture selector, up to three scalar lanes are a cheap, narrow
            // varying. For a full vector, 256x256 pixels / 24 pixels per
            // triangle gives a conservative crossover near 2700 triangles.
            // Do not assume this estimates actual runtime coverage.
            PassValues = !linked && Textures.Count == 0 && NumericColumns == 1 && (VaryingWidth <= 3 || triangles <= 2700);
            tableOffset = Properties.Length;
            if (Lookup) Property(Table, "2D", "\"black\" {}");
        }

        private void DeclareProperties(Shader shader, bool share, MaterialProgramSource source)
        {
            // Equal Texture2D references have the same hardware sampling and
            // streaming state. An implicit default is identified by the exact
            // ShaderLab declaration we emit, including the normal-map flag.
            var owners = new Dictionary<(Texture2D, string, bool), (Resource Owner, int Index)>();
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            if (share)
            {
                int id = 0;
                foreach (var resource in Textures.Values)
                {
                    if (resource.Cube || resource.SingleRead || !resource.SeparateFirst || resource.IndependentReferences != null) continue;
                    // A local sampler macro has an independent lifetime. Keep
                    // this input private across passes, while other inputs
                    // can still share their physical image and sampler.
                    string sampler = "sampler" + resource.Name;
                    if (source != null && source.Programs.Any(p => p.Definitions.Contains(sampler))) continue;
                    int index = shader.FindPropertyIndex(resource.Name);
                    string fallback = DefaultName(resource, index);
                    bool normal = Normal(index);
                    for (int i = 0; i < resource.Images.Length; i++)
                    {
                        if (resource.Encoded(i)) continue;
                        var image = (Texture2D)resource.Images[i];
                        if (image == null && (image is not null || string.IsNullOrEmpty(fallback))) continue;
                        // An assigned texture is immutable in the generated shader.
                        // Its unused default need not match a second declaration.
                        var key = (image, image == null ? fallback : null, normal);
                        if (owners.TryAdd(key, (resource, i))) continue;
                        var (owner, row) = owners[key];
                        if (!owner.Shared(row)) owner.Share(row, Prefix + "SharedImage" + id++);
                        resource.Share(i, owner.Physical(row));
                        SharesBindings = true;
                    }
                }
            }
            // Emit properties in contract order so existing unshared shaders
            // retain their serialized layout and compiler cache identity.
            foreach (var field in contract.Fields)
            {
                if (!field.Texture)
                {
                    if (!field.Native && !types.ContainsKey(field.Name)) continue;
                    int property = shader.FindPropertyIndex(field.Name);
                    bool hdr = (shader.GetPropertyFlags(property) & ShaderPropertyFlags.HDR) != 0;
                    for (int i = 0; i < Count; i++)
                    {
                        if (UniformRow(field.Name, i) != i) continue;
                        if (field.Scalar) Property(ColorName(field.Name, i), "Float", "0", field.Gamma ? "[Gamma] " : "");
                        else Property(ColorName(field.Name, i), "Color", "(1,1,1,1)", hdr ? "[HDR] " : "");
                    }
                    continue;
                }
                var resource = Textures[field.Name];
                foreach (var page in resource.Encodings) Property(page.PackedName, "2D", "\"white\" {}");
                if (resource.SingleRead) continue;
                int index = shader.FindPropertyIndex(resource.Name);
                for (int i = resource.FirstNewBinding; i < resource.Images.Length; i++)
                    if (!resource.Encoded(i) && emitted.Add(resource.Physical(i)))
                        Property(resource.Physical(i), resource.Cube ? "Cube" : "2D", "\"" + DefaultName(resource, index) + "\" {}",
                            Normal(index) ? "[Normal] " : "");
            }

            string DefaultName(Resource item, int index) =>
                item.HasDefault ? shader.GetPropertyTextureDefaultName(index) : "white";
            bool Normal(int index) => (shader.GetPropertyFlags(index) & ShaderPropertyFlags.Normal) != 0;
        }

        private void Pack(MaterialDrawContract.Field field)
        {
            if (!field.Scalar || scalars % 4 == 0)
            {
                if (field.Scalar) scalarColumn = numbers.Count;
                numbers.Add(new Vector4[Count]);
            }
            int col = field.Scalar ? scalarColumn : numbers.Count - 1;
            int component = field.Scalar ? scalars++ % 4 : -1;
            offsets.Add(field.Name, (col, component));
            for (int i = 0; i < Count; i++)
            {
                var v = field.Read(contract.Rows[i]);
                if (component < 0) numbers[col][i] = v;
                else numbers[col][i][component] = v.x;
            }
        }

        private void Property(string name, string type, string value, string flags = "") =>
            Properties.Append("\n[HideInInspector] ").Append(flags).Append(name).Append(" (\"ALTO\", ").Append(type)
                .Append(") = ").Append(value).Append('\n');

        private Texture2D CreateTable()
        {
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.RGBAFloat))
                throw new InvalidOperationException("float row texture unsupported");
            var texture = new Texture2D(numbers.Count, Count, TextureFormat.RGBAFloat, false, true)
            { name = "ALTO material rows", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, anisoLevel = 0 };
            owned.Add(texture);
            var values = new Vector4[Count * numbers.Count];
            for (int row = 0; row < Count; row++)
                for (int col = 0; col < numbers.Count; col++)
                    values[row * numbers.Count + col] = numbers[col][row];
            texture.SetPixelData(values, 0); texture.Apply(false, false);
            return texture;
        }

        // Stage native payloads before spending time validating every keyword
        // combination. Failure can still retry the independent binding plan.
        internal void StageImages()
        {
            foreach (var resource in Textures.Values)
            {
                foreach (var page in resource.Encodings)
                {
                    if (page.Packed != null) continue;
                    var texture = page.Decoder.CreateImage();
                    var inputs = (Texture2D[])page.Images;
                    if (texture == null || UnityEditor.EditorUtility.IsPersistent(texture) || owned.Contains(texture) ||
                        resource.Images.Contains(texture) || resource.Encodings.Any(p => p.Images.Contains(texture)))
                        throw new InvalidOperationException("texture decoder did not produce a new image");
                    owned.Add(texture);
                    if (!resource.SingleRead && (!TexturePayload.SameSampling(inputs[0], texture) ||
                        (inputs[0].mipmapCount > 1) != (texture.mipmapCount > 1) ||
                        texture.mipmapCount > 1 && !texture.streamingMipmaps))
                        throw new InvalidOperationException("partial texture layout changed sampler or streaming state");
                    if (inputs.Any(t => t.streamingMipmaps) && texture.mipmapCount > 1 &&
                        (!texture.streamingMipmaps || inputs.Any(t => t.streamingMipmaps &&
                        t.streamingMipmapsPriority != texture.streamingMipmapsPriority)))
                        throw new InvalidOperationException("decoder would remove or change mip streaming");
                    page.Packed = texture;
                }
            }
        }

        internal void Bind(Material destination)
        {
            StageImages();
            if (Lookup && numbers.Count != 0) bindings.Add((Table, CreateTable()));
            var bound = new HashSet<string>(StringComparer.Ordinal);
            foreach (var resource in Textures.Values)
            {
                if (resource.HasDecoder)
                {
                    foreach (var page in resource.Encodings) bindings.Add((page.PackedName, page.Packed));
                    destination.SetTexture(resource.Name, null);
                }
                if (!resource.SingleRead)
                    for (int i = resource.FirstNewBinding; i < resource.Images.Length; i++)
                        if (!resource.Encoded(i) && bound.Add(resource.Physical(i)))
                            bindings.Add((resource.Physical(i), resource.Images[i]));
            }
            foreach (var pair in bindings)
            {
                if (!destination.HasProperty(pair.Name)) throw new InvalidOperationException("missing generated texture property");
                destination.SetTexture(pair.Name, pair.Texture);
            }
            foreach (var resource in Textures.Values)
                if (resource.IndependentReferences != null)
                    for (int i = 0; i < resource.IndependentReferences.Count; i++)
                        SavedMaterialProperties.CopyEmptyTexture(resource.IndependentReferences[i],
                            resource.Name, destination, resource.Physical(i));
            foreach (var field in uniforms)
                for (int i = 0; i < Count; i++)
                {
                    if (UniformRow(field.Name, i) != i) continue;
                    var value = UniformValue(field, i);
                    if (field.Scalar) destination.SetFloat(ColorName(field.Name, i), value.x);
                    else destination.SetColor(ColorName(field.Name, i), value);
                }
        }

        internal void Save(Action<Object> save)
        {
            foreach (var asset in owned.ToArray()) { save(asset); owned.Remove(asset); }
        }
        public void Dispose()
        {
            foreach (var asset in owned) if (asset != null) Object.DestroyImmediate(asset);
            owned.Clear();
        }

        private static string Word(float n) => "0x" + unchecked((uint)BitConverter.SingleToInt32Bits(n)).ToString("X8", CultureInfo.InvariantCulture) + "u";
        private string Bits(int row, int col)
        {
            var v = numbers[col][row];
            return "uint4(" + Word(v.x) + "," + Word(v.y) + "," + Word(v.z) + "," + Word(v.w) + ")";
        }

        internal string Header()
        {
            var result = new StringBuilder("\nstatic uint " + Selector + ";\n");
            if (Lookup && numbers.Count != 0) result.Append("Texture2D<float4> ").Append(Table).Append(";\n");
            else if (Count > 2 && numbers.Count != 0)
            {
                result.Append("static const uint4 ").Append(Table).Append("[").Append(numbers.Count * Count).Append("] = {\n");
                for (int row = 0; row < Count; row++)
                    for (int col = 0; col < numbers.Count; col++)
                        result.Append(row + col != 0 ? ",\n" : "").Append(Bits(row, col));
                result.Append("\n};\n");
            }
            foreach (var color in uniforms)
                for (int i = 0; i < Count; i++)
                    if (UniformRow(color.Name, i) == i)
                        result.Append(InputType(color)).Append(" ").Append(ColorName(color.Name, i)).Append(";\n");
            return result.ToString();
        }

        internal string Value(MaterialDrawContract.Field field)
        {
            if (field.Native || types.ContainsKey(field.Name))
            {
                var result = new StringBuilder();
                string Binding(int row) => ColorName(field.Name, UniformRow(field.Name, row));
                for (int i = 0; i < Count - 1; i++)
                    result.Append(Selector).Append(" == ").Append(i).Append("u ? ").Append(Binding(i)).Append(" : ");
                return "(" + result.Append(Binding(Count - 1)) + ")";
            }
            int col = offsets[field.Name].Column;
            string expr = Lookup ? Table + ".Load(int3(" + col + "," + Selector + ",0))" :
                Count == 2 ? "asfloat(" + Selector + " == 0u ? " + Bits(0, col) + " : " + Bits(1, col) + ")" :
                "asfloat(" + Table + "[" + Selector + "*" + numbers.Count + "u+" + col + "u])";
            return expr + Swizzle(field);
        }

        internal string Swizzle(MaterialDrawContract.Field field) =>
            field.Scalar ? "." + "xyzw"[offsets[field.Name].Component] : "";

        internal string Channel(MaterialDrawContract.Field field, string value)
        {
            return !field.Scalar || VaryingWidth == 1 ? value : value + Swizzle(field);
        }
    }
}
