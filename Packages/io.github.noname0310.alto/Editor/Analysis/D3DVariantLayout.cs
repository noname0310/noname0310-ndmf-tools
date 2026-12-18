using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UnityEditor.Rendering;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Analysis
{
    // Only selects extra Unity compiler checks. This does not prove equal
    // shader behavior. The caller independently compares both preprocessed
    // programs and all routed reads on every variant before compilation.
    internal static class D3DVariantLayout
    {
        internal static string Compile(string source, string entry, ShaderType stage) =>
            Resolve(source, entry, stage, D3DShaderInputs.CompilerFingerprint, ContentFactCache.Shared, CompileDigest);

        private static byte[] CompileDigest(string source, string entry, ShaderType stage)
        {
            if (!D3DShaderInputs.TryCompileBytecode(source, entry, stage, out var bytes, out _)) return null;
            return Digest(bytes, stage);
        }

        // The same expanded HLSL can recur in different passes, material combinations
        // and avatars. Reuse just its layout digest, never the decision to accept it.
        internal static string Resolve(string source, string entry, ShaderType stage, string compiler,
            ContentFactCache cache, Func<string, string, ShaderType, byte[]> compile)
        {
            const string kind = AnalysisCacheContracts.D3DLayoutDigest;
            string key = !ContentFactCache.Enabled || string.IsNullOrEmpty(compiler) ? null :
                cache.Key(kind, compiler, stage.ToString(), entry, ContentFactCache.TextDigest(source));
            if (key != null && cache.TryRead(kind, key, ReadDigest, out byte[] saved))
                return BitConverter.ToString(saved);
            var digest = compile(source, entry, stage);
            if (digest == null || digest.Length != 32) return null;
            if (key != null) cache.Store(kind, key, writer => writer.Write(digest));
            return BitConverter.ToString(digest);
        }

        private static byte[] ReadDigest(BinaryReader reader)
        {
            byte[] digest = reader.ReadBytes(32);
            if (digest.Length != 32) throw new InvalidDataException();
            return digest;
        }

        // Preserve the full input/output signatures, resource definitions
        // (including cbuffer types, offsets, bindings and usage flags), and
        // any unknown payload. Exclude only the individual instructions,
        // their statistics, and the container offsets and checksum. Require
        // SM5 metadata from our own unstripped D3DCompile invocation.
        // https://llvm.org/docs/DirectX/DXContainer.html
        // https://github.com/microsoft/DirectXShaderCompiler/blob/main/include/dxc/DxilContainer/DxilContainer.h
        internal static string Fingerprint(byte[] bytes, ShaderType stage)
        {
            var digest = Digest(bytes, stage);
            return digest == null ? null : BitConverter.ToString(digest);
        }

        private static byte[] Digest(byte[] bytes, ShaderType stage)
        {
            if (bytes == null || bytes.Length < 32 || !BitConverter.IsLittleEndian ||
                stage != ShaderType.Vertex && stage != ShaderType.Fragment) return null;
            int Word(int offset) => BitConverter.ToInt32(bytes, offset);
            if (Word(0) != 0x43425844 || Word(20) != 1 || Word(24) != bytes.Length) return null;
            int parts = Word(28);
            if (parts < 4 || parts > 128 || 32 + 4 * parts > bytes.Length) return null;
            bool input = false, output = false, definitions = false, instructions = false;
            int next = 32 + 4 * parts;
            using var hash = SHA256.Create();
            for (int i = 0; i < parts; i++)
            {
                int offset = Word(32 + 4 * i);
                if (offset < next || offset > bytes.Length - 8) return null;
                int size = Word(offset + 4);
                if (size < 0 || size > bytes.Length - offset - 8) return null;
                next = offset + 8 + size;
                string tag = Encoding.ASCII.GetString(bytes, offset, 4);
                switch (tag)
                {
                    case "SHDR": case "SHEX":
                        int version = stage == ShaderType.Vertex ? 0x10050 : 0x50;
                        if (instructions || size < 8 || Word(offset + 8) != version ||
                            (size & 3) != 0 || Word(offset + 12) != size / 4) return null;
                        instructions = true;
                        continue;
                    case "STAT": continue;
                    case "ISGN": case "ISG1": input = size >= 8; break;
                    case "OSGN": case "OSG1": case "OSG5": output = size >= 8; break;
                    case "RDEF": definitions = size >= 28; break;
                }
                hash.TransformBlock(bytes, offset, 8 + size, null, 0);
            }
            if (!input || !output || !definitions || !instructions || next != bytes.Length) return null;
            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return hash.Hash;
        }
    }

    // Each instance serves a single pass, stage and entry point. Only the
    // editor thread calls the Unity compiler. Keep the queue bounded because
    // one expanded program can occupy several megabytes.
    internal sealed class D3DVariantChecks : IDisposable
    {
        private readonly HashSet<(GraphicsTier, string)> confirmed;
        private readonly Queue<(string Layout, string[] Keywords, GraphicsTier Tier)> ready = new();
        private readonly Queue<(Task<string> Task, string[] Keywords, GraphicsTier Tier)> pending = new();
        // A variant still needs its own original/generated proof. Only share
        // the pure D3D compile after validation produces exactly the same text
        // for this entry point and stage. Never share Unity's tier decisions.
        private readonly BoundedAnalysisCache<string, Lazy<string>> compiled =
            new(32, 16 * 1024 * 1024, StringComparer.Ordinal);
        private readonly int width;
        private readonly Action<string[], GraphicsTier> unity;
        private readonly Func<string, string> compile;

        // Compiling a large program can take much more memory than its
        // source. Keep the original cap on small or unknown configurations.
        internal static int WorkerLimit(int processors, int memoryMiB)
        {
            int baseline = Math.Max(1, (processors - 1) / 2);
            return baseline > 8 && memoryMiB >= 24 * 1024 ? Math.Min(16, processors / 2) : Math.Min(8, baseline);
        }

        internal D3DVariantChecks(Action<string[], GraphicsTier> unity, Func<string, string> compile, int width = 0,
            HashSet<(GraphicsTier, string)> confirmed = null)
        {
            this.confirmed = confirmed ?? new();
            this.unity = unity;
            this.compile = compile;
            this.width = width > 0 ? width : WorkerLimit(Environment.ProcessorCount, 0);
        }

        internal void Enqueue(string program, string[] keywords, GraphicsTier tier, Func<string, string> verify = null)
        {
            if (pending.Count >= width) FinishOne();
            var job = Task.Run(() =>
            {
                // A failed equivalence proof must veto the candidate. Only
                // the native compiler may defer its decision to Unity.
                if (verify != null) program = verify(program);
                return Layout(program);
            });
            pending.Enqueue((job, keywords, tier));
        }

        private string Layout(string program)
        {
            if (string.IsNullOrEmpty(program)) return null;
            Lazy<string> work;
            lock (compiled)
            {
                if (!compiled.TryGetValue(program, out work) || work.IsValueCreated && work.Value == null)
                {
                    // Publish in-flight work before starting it. A transient
                    // failure still falls back to Unity for every waiting
                    // variant, and the next request retries the compiler.
                    work = new Lazy<string>(() =>
                    {
                        try { return compile(program); }
                        catch (Exception) { return null; }
                    });
                    compiled.Add(program, work, checked(2 * program.Length));
                }
            }
            return work.Value;
        }

        private void ConfirmNext()
        {
            var (layout, keywords, tier) = ready.Dequeue();
            if (string.IsNullOrEmpty(layout))
            {
                unity(keywords, tier);
                return;
            }

            if (confirmed.Contains((tier, layout))) return;
            unity(keywords, tier);
            confirmed.Add((tier, layout));
        }

        private void FinishOne()
        {
            // Run Unity checks on the editor thread while the next worker
            // finishes. Keep FIFO order and defer only small layout records.
            // Neither a native failure nor an incomplete sweep is a proof.
            while (ready.Count != 0 && !pending.Peek().Task.IsCompleted) ConfirmNext();
            var (job, keywords, tier) = pending.Dequeue();
            string layout;
            try { layout = job.GetAwaiter().GetResult(); }
            catch
            {
                // A previous rejection (e.g. binding limit) must still select
                // the same retry strategy even if a later worker failed first.
                while (ready.Count != 0) ConfirmNext();
                throw;
            }
            if (!string.IsNullOrEmpty(layout) && confirmed.Contains((tier, layout))) return;
            ready.Enqueue((layout, keywords, tier));
            if (ready.Count >= width) ConfirmNext();
        }

        internal void Finish()
        {
            while (pending.Count != 0) FinishOne();
            while (ready.Count != 0) ConfirmNext();
        }

        public void Dispose()
        {
            // An earlier rejected program cancels publication of the whole
            // shader. Drain outstanding workers without another Unity call.
            ready.Clear();
            while (pending.Count != 0)
            {
                var task = pending.Dequeue().Task;
                try { task.GetAwaiter().GetResult(); }
                catch (Exception) when (task.IsFaulted || task.IsCanceled)
                {
                    // FinishOne or the caller already rejected this draw.
                    // Drain every job without masking the first diagnostic.
                }
            }
        }
    }
}
