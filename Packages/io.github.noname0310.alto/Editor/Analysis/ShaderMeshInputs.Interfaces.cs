using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Analysis
{
    internal sealed partial class ShaderMeshInputs
    {
        private readonly Dictionary<(Shader, ShaderData.Pass, ShaderCompilerPlatform, GraphicsTier, BuildTarget, string, string),
            ShaderInputVariantProof.Result> interfaceProofs = new();

        private ShaderInputVariantProof.Result CombinedInterface(Shader root, InspectionUnit unit, Material material,
            BuildTarget target, ShaderInputQuery query, string keywordSignature)
        {
            var key = (root, unit.Pass, unit.Backend, unit.Tier, target, query.Signature, keywordSignature);
            if (interfaceProofs.TryGetValue(key, out var previous)) return previous;
            var stages = Stages.Where(unit.Pass.HasShaderStage).ToDictionary(stage => stage, stage => Entry(unit.Pass, stage));
            ShaderInputVariantProof.Result result;
            if (!stages.ContainsKey(ShaderType.Vertex) || stages.Any(s =>
                s.Key != ShaderType.Vertex && s.Key != ShaderType.Fragment || s.Value == null))
                result = new ShaderInputVariantProof.Result { Issue = "Combined shader stage coverage is incomplete" };
            else
            {
                ShaderInputUseSlice slice = null;
                string sourceId = ShaderPropertyUsage.ProgramSourceId(unit.Shader);
                result = ShaderInputVariantProof.Analyze(query, stages[ShaderType.Vertex], enabled =>
                {
                    var variantKey = (unit.Pass, ShaderType.Vertex, string.Join(";", enabled), unit.Backend, target, unit.Tier);
                    if (!preprocessed.TryGetValue(variantKey, out var variant))
                    {
                        PreprocessCalls++;
                        variant = NativePreprocess(unit.Pass, ShaderType.Vertex, enabled, unit.Backend, target, unit.Tier);
                        preprocessed.Add(variantKey, variant);
                    }
                    slice = variant.Success ? ShaderPassInputInterface.Analyze(variant.Code, sourceId, stages, query) :
                        new ShaderInputUseSlice { Issue = "Combined shader preprocessing failed" };
                    return new ShaderInputVariantProof.Sample { Original = variant.Code, Specialized = variant.Code, SourceId = sourceId,
                        InputLive = slice.Issue == IndexIssue, Issue = slice.Complete ? null : slice.Issue };
                }, demand => sources.InputDemand(root, unit.Shader, unit.Pass, demand, target, unit.Backend, unit.Stage, unit.Tier, allStages: true),
                    (graph, representative) => Plan(root, unit, material, graph, representative), null, _ => slice,
                    validateDependencies: ShaderPassInputInterface.ValidateDependencies);
            }
            UnitDiagnostics.Add(unit.Shader.name + "/" + unit.Pass.Name + "/" + unit.Backend + "/" + unit.Tier +
                ": interface samples=" + result.Samples + ", complete=" + result.Complete + ", issue=" + result.Issue);
            interfaceProofs.Add(key, result);
            return result;
        }
    }
}
