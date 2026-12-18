namespace Noname.AvatarTools.Analysis
{
    // Persistent facts are versioned by their producer contract, not by the
    // entire editor assembly. Inspector changes and unrelated optimization passes
    // must not discard compiler artifacts. Bump the relevant revision whenever
    // its algorithm, assumptions or serialized representation changes; dependent
    // certificates include those revisions transitively.
    internal static class AnalysisCacheContracts
    {
        internal const string EncodedTexture = "native texture encoding";
        internal const string NativeVariantSources = "native variant sources";
        internal const string ShaderDeclarationAccess = "shader declaration access";
        internal const string MaterialBindingProbe = "material texture binding probe";
        internal const string MaterialBindingLayout = "compiled material texture layout";
        internal const string MaterialRowValidation = "material row shader validation";
        internal const string PassVariantDirectives = "shader pass variant directives";
        internal const string MaterialStageValidation = "material program stage validation";
        internal const string D3DLayoutDigest = "compiled D3D layout digest";

        private const string Lexical = "lexical/1";
        private const string Imported = Lexical + "/imported-programs/1";
        private const string Declarations = Lexical + "/declarations/2";
        private const string Preprocessing = Imported + "/preprocessing/1";
        private const string NativeEnvironment = "native-environment/2";
        private const string NativeDependencies = Imported + "/" + NativeEnvironment + "/dependencies/1";
        private const string NativeProgram = NativeDependencies + "/native-artifact/1";
        internal const string CompiledInputs = "compiled-input-inventory/1";
        private const string NativeInputs = NativeProgram + "/" + Declarations + "/" + CompiledInputs + "/native-expression-proof/3";
        private const string Slices = Preprocessing + "/" + Declarations + "/" + CompiledInputs + "/input-slices/2";
        private const string Coverage = NativeInputs + "/" + Slices + "/keyword-coverage/2";
        private const string Rewrite = Preprocessing + "/" + Declarations + "/source-rewrite/2";

        // Unknown producers are deliberately not persistent. Adding a cache
        // requires choosing its invalidation dependencies here.
        internal static string Revision(string kind) => kind switch
        {
            EncodedTexture => "native-rgba-blocks/1",
            "cache input history" => "input-history/1",
            "shader lexical summary" => Lexical,
            "shaderlab summary" => Lexical + "/shaderlab/3",
            "shader declarations" => Declarations,
            "shader specialization" => Declarations + "/specialization/1",
            "shader preprocessing" => Preprocessing,
            "native shader environment" => NativeEnvironment,
            "native shader dependencies" => NativeDependencies,
            "native shader preprocessing" => NativeDependencies + "/" + Preprocessing,
            "native shader program" => NativeProgram,
            NativeVariantSources => NativeDependencies + "/" + Preprocessing + "/" + Coverage + "/variant-source/1",
            "native shader input evidence" => NativeInputs,
            "shader input slices" => Slices,
            "native shader build inputs" => NativeDependencies + "/" + Coverage,
            "complete shader input coverage" => Coverage,
            "retained shader input inspection" => Coverage + "/retained-input/1",
            "shader input analysis limit" => Coverage + "/analysis-limit/1",
            "completed shader unit coverage" => Coverage,
            "shader source rewrite dependencies" => Rewrite,
            "source shader constants" => Rewrite,
            // Shared by full-program and individual pass/stage certificates.
            PassVariantDirectives => Preprocessing + "/pass-variant-directives/1",
            ShaderDeclarationAccess => Rewrite + "/declaration-access/1",
            MaterialBindingProbe => Revision(MaterialRowValidation) + "/default-sharing/1",
            MaterialBindingLayout => NativeProgram + "/" + Coverage + "/binding-layout/1",
            // This worker sees the exact expanded program after all rewrites.
            // The caller still owns the original/generated proof and Unity tier checks.
            D3DLayoutDigest => "dxbc-layout/1",
            MaterialStageValidation => Rewrite + "/" + Coverage + "/row-stage/1",
            MaterialRowValidation => Revision(MaterialStageValidation) + "/row-validation/4",
            "runtime shared shader constants" => Rewrite + "/" + Coverage + "/runtime-constants/1",
            "runtime shared shader constants retained" => Rewrite + "/" + Coverage + "/runtime-constants/1",
            _ => null
        };
    }
}
