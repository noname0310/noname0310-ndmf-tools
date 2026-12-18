using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Layout = Noname.AvatarTools.Analysis.ShaderVertexIdRewriter.Layout;

namespace Noname.AvatarTools.Materials
{
    // Resolve literal UsePass against Unity's actual pass selection. Extract
    // the ShaderLab block with its own state and includes. Never rely on a
    // pass name alone or use a program from an unsupported subshader.
    // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-UsePass.html
    internal static class MaterialPassSource
    {
        internal sealed class CapturePassException : InvalidOperationException
        {
            internal CapturePassException() : base("unverified shader dependency") { }
        }

        private sealed class Pass
        {
            internal int Begin, End;
            internal bool Capture;
            internal string Name, Import;
            internal ShaderData.Pass Native;
        }

        private sealed class FileData
        {
            internal readonly string Source, Directory;
            internal readonly List<Pass> Passes = new();
            internal readonly Layout Code;
            internal FileData(Shader shader, string source, string path, bool inspectCapture = false)
            {
                Directory = Path.GetDirectoryName(path);
                var native = ShaderUtil.GetShaderData(shader);
                if (native.SerializedSubshaderCount != 1 || native.SubshaderCount < 1)
                    throw new InvalidOperationException("ambiguous subshader selection");
                var sub = native.GetSerializedSubshader(0);
                var layout = ShaderBuildSource.Layout(shader, source);
                if (layout.DependencyReferences.Any(d => d.Suffix != "") &&
                    layout.Programs.Any(p => p.Prefix.EndsWith("INCLUDE", StringComparison.Ordinal)))
                    throw new InvalidOperationException("mixed shared and imported program scopes");
                Source = MaterialProgramSource.ExpandShared(source, layout);
                Code = ReferenceEquals(Source, source) ? layout : Layout.Parse(Source, allowDependencies: true);
                int depth = 0, blocks = 0, subshaders = 0, programs = 0;
                Pass current = null;
                var tokens = PpLexer.Lex(Source, trackOffsets: true);
                int Next(int pos)
                {
                    while (++pos < tokens.Count && tokens[pos].Kind == PpTokenKind.Newline) { }
                    if (pos >= tokens.Count) throw new InvalidOperationException("truncated pass");
                    return pos;
                }
                string Quoted(int pos)
                {
                    var t = tokens[pos];
                    if (t.Kind != PpTokenKind.String || t.Text.Length < 2 || t.Text.Contains("\\"))
                        throw new InvalidOperationException("non-literal pass");
                    return t.Text.Substring(1, t.Text.Length - 2);
                }
                for (int i = 0; i < tokens.Count; i++)
                {
                    var t = tokens[i];
                    if (t.Kind == PpTokenKind.Newline) continue;
                    if (blocks < Code.Programs.Count && t.Offset == Code.Programs[blocks].Offset)
                    {
                        if (current == null || depth != 3) throw new InvalidOperationException("program outside pass");
                        var block = Code.Programs[blocks++]; programs++;
                        while (i + 1 < tokens.Count && tokens[i + 1].Offset < block.Offset + block.Length) i++;
                        continue;
                    }
                    if (t.Text == "{") { depth++; continue; }
                    if (t.Text == "}")
                    {
                        if (--depth == 2 && current != null)
                        {
                            if (programs != (current.Capture ? 0 : 1)) throw new InvalidOperationException("incomplete or ambiguous pass");
                            current.End = t.Offset + t.Length;
                            Passes.Add(current); current = null;
                        }
                        continue;
                    }
                    if (t.Kind != PpTokenKind.Identifier) continue;
                    switch (t.Text.ToUpperInvariant())
                    {
                        case "SUBSHADER" when depth == 1: subshaders++; break;
                        case "PASS" when depth == 2:
                            if (tokens[Next(i)].Text != "{") throw new InvalidOperationException("unsupported pass header");
                            current = new Pass { Begin = t.Offset }; programs = 0; break;
                        case "NAME" when depth == 3 && current != null:
                            if (current.Name != null) throw new InvalidOperationException("repeated pass name");
                            current.Name = Quoted(Next(i)); break;
                        case "USEPASS" when depth == 2:
                            var arg = tokens[Next(i)];
                            Passes.Add(new Pass { Begin = t.Offset, End = arg.Offset + arg.Length, Import = Quoted(Next(i)) });
                            break;
                        case "FALLBACK" when depth == 1:
                            // The built-in unlit texture fallback reads the
                            // retained (or explicitly projected) albedo only.
                            int value = Next(i);
                            if (!tokens[value].Text.Equals("Off", StringComparison.OrdinalIgnoreCase) &&
                                Quoted(value) != "Unlit/Texture") throw new InvalidOperationException("unverified ShaderLab fallback");
                            break;
                        case "DEPENDENCY" when depth == 1:
                            throw new InvalidOperationException("unverified shader dependency");
                        case "GRABPASS" when depth == 2:
                            if (!inspectCapture) throw new CapturePassException();
                            // A framebuffer copy has no user shader. Verify the
                            // literal target and native pass without changing
                            // the program or granting permission to move draws.
                            // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-GrabPass.html
                            int open = Next(i), argIndex = Next(open);
                            string texture = "_GrabTexture";
                            if (tokens[argIndex].Kind == PpTokenKind.String)
                            {
                                texture = Quoted(argIndex);
                                argIndex = Next(argIndex);
                            }
                            if (tokens[open].Text != "{" || tokens[argIndex].Text != "}" ||
                                string.IsNullOrWhiteSpace(texture) || shader.FindPropertyIndex(texture) >= 0)
                                throw new InvalidOperationException("unresolved framebuffer capture");
                            current = new Pass { Begin = t.Offset, Capture = true };
                            programs = 0;
                            break;
                    }
                }
                if (depth != 0 || blocks != Code.Programs.Count || subshaders != 1 || Passes.Count != sub.PassCount)
                    throw new InvalidOperationException("pass inventory mismatch");
                for (int i = 0; i < Passes.Count; i++)
                {
                    var pass = Passes[i];
                    pass.Native = sub.GetPass(i);
                    if (pass.Native.IsGrabPass != pass.Capture || pass.Name != null && !string.Equals(pass.Name, pass.Native.Name, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("native pass mismatch");
                }
            }

            internal string Export(Pass pass)
            {
                var p = Code.Programs.Single(b => b.Offset > pass.Begin && b.Offset < pass.End);
                string body = ShaderSourceExpansion.Expand(p.Body, Directory, new HashSet<string>(), 0, retainUnresolvedIncludes: true);
                return Source.Substring(pass.Begin, p.Offset - pass.Begin) + p.Prefix + "\n" + body + "\n" +
                    p.Suffix + Source.Substring(p.Offset + p.Length, pass.End - p.Offset - p.Length);
            }
        }

        internal static string Resolve(Shader shader, string text, string path, bool inspectCapture = false,
            MaterialShaderSources catalog = null)
        {
            var main = new FileData(shader, text, path, inspectCapture);
            if (inspectCapture && (!main.Passes.Any(p => p.Capture) || main.Passes.Any(p => p.Import != null)))
                throw new InvalidOperationException("cannot isolate framebuffer capture");
            var imports = main.Passes.Where(p => p.Import != null).OrderByDescending(p => p.Begin).ToArray();
            if (imports.Length == 0) return main.Source;
            catalog ??= new MaterialShaderSources();
            var sources = new Dictionary<Shader, FileData>();
            var dependencies = ShaderBuildSource.Dependencies(shader);
            text = main.Source;
            foreach (var pass in imports)
            {
                int split = pass.Import.LastIndexOf('/');
                if (split < 1 || split >= pass.Import.Length - 1)
                    throw new InvalidOperationException("unsupported pass name");
                string owner = pass.Import.Substring(0, split);
                string name = pass.Import.Substring(split + 1);
                var target = ShaderPropertyUsage.ResolveImportedDependency(owner, dependencies, out bool ambiguous);
                if (target == null || target == shader || ambiguous)
                    throw new InvalidOperationException("unresolved pass owner");
                if (!sources.TryGetValue(target, out var data))
                {
                    if (!catalog.TryRead(target, out string asset, out string file))
                        throw new InvalidOperationException("pass source unavailable");
                    sources[target] = data = new FileData(target, asset, file);
                }
                var matching = data.Passes.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matching.Length != 1 || data.Passes.Any(p => p.Import != null))
                    throw new InvalidOperationException("ambiguous or indirect pass");
                var native = matching[0].Native;
                if (native.Name != pass.Native.Name || string.IsNullOrWhiteSpace(native.SourceCode) ||
                    native.SourceCode != pass.Native.SourceCode ||
                    !native.FindTagValue(new ShaderTagId("LightMode")).Equals(pass.Native.FindTagValue(new ShaderTagId("LightMode"))) ||
                    ShaderMeshInputs.Stages.Any(s => native.HasShaderStage(s) != pass.Native.HasShaderStage(s)))
                    throw new InvalidOperationException("imported pass differs from owner");
                text = text.Remove(pass.Begin, pass.End - pass.Begin).Insert(pass.Begin, data.Export(matching[0]));
            }
            return text;
        }
    }
}
