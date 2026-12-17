using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Analysis
{
    // One source shader can be paired with many generated material layouts.
    // Keep its native preprocessing output separate from the result of any
    // equivalence check. Each derived program still needs its own full proof.
    internal sealed class ShaderVariantSources : IDisposable
    {
        private const string Kind = AnalysisCacheContracts.NativeVariantSources;
        private const int PageSize = 16;
        private const int MaxPageBytes = 16 * 1024 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly ContentFactCache cache;
        private readonly string stageKey;
        private readonly string[][] keywords;
        private readonly GraphicsTier[] tiers;
        private int start = -1;
        private string[] page;
        private string key;
        private int characters;
        private Task writing;

        // The identity includes the native compiler, imported passes, platform
        // settings, all dependencies, active keywords and generated source.
        // Missing/volatile inputs must not acquire a partial identity.
        internal ShaderVariantSources(ContentFactCache cache, string identity, int subshader, int pass,
            ShaderType stage, BuildTarget target, string[][] keywords, GraphicsTier[] tiers)
        {
            this.cache = cache;
            this.keywords = keywords;
            this.tiers = tiers;
            if (!string.IsNullOrEmpty(identity))
                stageKey = cache.Key(Kind, "original", identity, subshader.ToString(), pass.ToString(),
                    stage.ToString(), target.ToString(), "D3D", "stripLineDirectives:false");
        }

        internal string Read(int variant, int tier)
        {
            if (stageKey == null) return null;
            int index = variant * tiers.Length + tier;
            // Variant zero runs in the early rejection sweep. Do not wait
            // for a full batch before testing that representative.
            if (index == 0) return null;
            if (start < 0 || index < start || index >= start + page.Length)
            {
                start = 1 + (index - 1) / PageSize * PageSize;
                int size = Math.Min(keywords.Length * tiers.Length - start, PageSize);
                var parts = new string[size * 2 + 1];
                parts[0] = stageKey;
                for (int i = 0; i < size; i++)
                {
                    int at = start + i;
                    parts[2 * i + 1] = tiers[at % tiers.Length].ToString();
                    parts[2 * i + 2] = string.Join("\0", keywords[at / tiers.Length]);
                }
                key = cache.Key(Kind, parts);
                if (cache.TryReadBlob(Kind, key, out var bytes) && TryDecode(bytes, size, out page))
                    key = null;
                else page = new string[size];
                characters = 0;
            }
            return page[index - start];
        }

        internal void Record(int variant, int tier, string source)
        {
            if (key == null || string.IsNullOrWhiteSpace(source)) return;
            int at = variant * tiers.Length + tier - start;
            if ((uint)at >= page.Length) return;
            if (source.Length > MaxPageBytes - characters) { key = null; return; }
            page[at] = source;
            characters += source.Length;
            if (at + 1 != page.Length) return;
            foreach (string value in page) if (value == null) return;
            // Bound both memory and outstanding writes. Only plain strings
            // and cache I/O cross this boundary. Never call Unity on a worker.
            writing?.GetAwaiter().GetResult();
            var values = page;
            var name = key;
            key = null;
            writing = Task.Run(() => Write(name, values));
        }

        private void Write(string name, string[] values)
        {
            try
            {
                using var stream = new MemoryStream();
                using (var compressed = new DeflateStream(stream, CompressionLevel.Fastest, true))
                using (var writer = new BinaryWriter(compressed, Utf8))
                {
                    int available = MaxPageBytes;
                    foreach (var text in values)
                    {
                        int count = Utf8.GetByteCount(text);
                        if (count > available) return;
                        available -= count;
                        writer.Write(count);
                        writer.Write(Utf8.GetBytes(text));
                    }
                }
                cache.StoreBlob(Kind, name, stream.ToArray());
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is InvalidDataException) { }
        }

        private static bool TryDecode(byte[] bytes, int count, out string[] values)
        {
            values = null;
            try
            {
                using var stream = new MemoryStream(bytes, false);
                using var decompressed = new DeflateStream(stream, CompressionMode.Decompress);
                using var reader = new BinaryReader(decompressed, Utf8);
                int available = MaxPageBytes;
                var result = new string[count];
                for (int i = 0; i < count; i++)
                {
                    int length = reader.ReadInt32();
                    if (length <= 0 || length > available) return false;
                    available -= length;
                    var data = reader.ReadBytes(length);
                    if (data.Length != length) return false;
                    result[i] = Utf8.GetString(data);
                    if (string.IsNullOrWhiteSpace(result[i])) return false;
                }
                if (decompressed.ReadByte() >= 0) return false;
                values = result;
                return true;
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is InvalidDataException)
            { return false; }
        }

        public void Dispose() => writing?.GetAwaiter().GetResult();
    }
}
