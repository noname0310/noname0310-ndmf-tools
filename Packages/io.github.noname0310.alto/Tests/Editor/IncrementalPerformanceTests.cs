using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using nadena.dev.ndmf;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Meshes;
using Noname.AvatarTools.ObjectOptimization;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        [Test]
        public void NativeCompilerEnvironmentIgnoresProductAndUnrelatedPlatformSettings()
        {
            RequireD3DAnalysis();
            string product = PlayerSettings.productName;
            bool automatic = PlayerSettings.GetUseDefaultGraphicsAPIs(BuildTarget.iOS);
            var flag = typeof(ShaderUtil).GetProperty("disableShaderOptimization", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.That(flag, Is.Not.Null);
            bool disabled = (bool)flag.GetValue(null);
            string Identity() => new ShaderPropertyUsage().NativeEnvironment(BuildTarget.StandaloneWindows64);
            try
            {
                string before = Identity(); Assert.That(before, Is.Not.Null);
                PlayerSettings.productName = product + " ALTO cache test";
                PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.iOS, !automatic);
                Assert.That(Identity(), Is.EqualTo(before));
                flag.SetValue(null, !disabled);
                Assert.That(Identity(), Is.Not.EqualTo(before), "Compiler flags remain real inputs.");
                flag.SetValue(null, disabled);
                Assert.That(Identity(), Is.EqualTo(before));
            }
            finally
            {
                flag.SetValue(null, disabled);
                PlayerSettings.productName = product;
                PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.iOS, automatic);
            }
        }

        [Test]
        public void NativeCacheMissHistoryReportsChangedPremisesWithoutBeingProof()
        {
            string directory = Path.Combine(Path.GetTempPath(), "ALTO-cache-history-" + Guid.NewGuid().ToString("N"));
            try
            {
                var cache = new ContentFactCache(directory, "test");
                string[] labels = { "compiler", "source" };
                Assert.That(CacheInputHistory.CompareAndRecord(cache, "shader", labels, new[] { "a", "b" }), Is.EqualTo("first observation"));
                Assert.That(CacheInputHistory.CompareAndRecord(cache, "shader", labels, new[] { "a", "b" }), Is.EqualTo("artifact unavailable"));
                Assert.That(CacheInputHistory.CompareAndRecord(cache, "shader", labels, new[] { "a", "c" }), Is.EqualTo("source"));
                Assert.That(CacheInputHistory.CompareAndRecord(cache, "shader", labels, new[] { "d", "e" }), Is.EqualTo("compiler, source"));
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Test]
        public void MeasuredStepsPreserveNoOpsAndInvalidatePartialFailures()
        {
            var context = new BuildContext(root, null);
            var facts = context.GetState<OptimizationAnalysis>();
            int reads = 0;
            int Read() => facts.Get("mesh", AnalysisDomain.Meshes, () => ++reads);
            Assert.That(Read(), Is.EqualTo(1));
            OptimizationSession.StepChanges(context, "noop", AnalysisDomain.Meshes, _ => default);
            Assert.That(Read(), Is.EqualTo(1));
            OptimizationSession.StepChanges(context, "edit", AnalysisDomain.Meshes, _ => OptimizationChanges.From(1, AnalysisDomain.Meshes));
            Assert.That(Read(), Is.EqualTo(2));
            Assert.Throws<InvalidOperationException>(() => OptimizationSession.StepChanges(context, "failure", AnalysisDomain.Meshes,
                _ => throw new InvalidOperationException("partial rewrite")));
            Assert.That(Read(), Is.EqualTo(3));
            Assert.Throws<InvalidOperationException>(() => OptimizationSession.StepChanges(context, "bad contract", AnalysisDomain.Animation,
                _ => OptimizationChanges.From(1, AnalysisDomain.Meshes)));
            Assert.That(Read(), Is.EqualTo(4));
        }

        [TestCase(false)] [TestCase(true)]
        public void KnownConstraintRemovalKeepsParameterFlowUnlessAnExternalCallbackRuns(bool external)
        {
            var source = PolicyChild("Scale source").transform;
            var target = PolicyChild("Scale target").transform;
            var constraint = LocalScaleConstraint(source, target);
            var entries = ConstraintControllers();
            var settings = ObjectSettings();
            if (external) settings.DestroyObject = value => UnityEngine.Object.DestroyImmediate(value);
            var facts = new OptimizationAnalysis();
            var shared = facts.Avatar(root, entries, null, null);
            var reachability = shared.Reachability; var shaders = facts.Shaders;
            var snapshot = new ObjectAnalysisSnapshot(root, entries, null, settings, null, shaders, shared);
            Assert.That(RedundantConstraints.Apply(root, entries, null, settings, null, new List<string>(), shaders, snapshot), Is.EqualTo(1));
            Assert.That(constraint == null, Is.True);
            Assert.That(target.localScale, Is.EqualTo(Vector3.one));
            Assert.That(ReferenceEquals(facts.Avatar(root, entries, null, null).Reachability, reachability), Is.EqualTo(!external));
            Assert.That(ReferenceEquals(facts.Shaders, shaders), Is.EqualTo(!external));
            Assert.That(snapshot.Mutations.MayChangeScale(target), Is.False, "The dependent writer graph is always rebuilt.");
        }

        [TestCase((int)AnalysisDomain.Animation)] [TestCase((int)AnalysisDomain.Hierarchy)] [TestCase((int)AnalysisDomain.Materials)]
        [TestCase((int)AnalysisDomain.Physics)] [TestCase((int)AnalysisDomain.ShaderSources)] [TestCase((int)AnalysisDomain.ExternalInputs)]
        public void MeshCandidateEpochIsRetiredByEveryNonlocalInputChange(int value)
        {
            var domain = (AnalysisDomain)value;
            var facts = new OptimizationAnalysis();
            MeshPlanningCache Read() => facts.Get(typeof(MeshPlanningCache), AnalysisDomain.All, () => new MeshPlanningCache());
            var before = Read();
            facts.Invalidate(new OptimizationChanges(1, domain, meshInputs: new[] { renderer }));
            Assert.That(Read(), Is.Not.SameAs(before));
        }

        [Test]
        public void LocalMeshInvalidationRetainsOtherCandidatesAndRechecksAffectedPairs()
        {
            var pair = MergePair();
            var index = FrameIndex(); var shaders = new ShaderPropertyUsage();
            var facts = new OptimizationAnalysis();
            var memo = facts.Get(typeof(MeshPlanningCache), AnalysisDomain.All, () => new MeshPlanningCache());
            var policy = new MeshMergePolicy(); memo.Begin(index, shaders, policy);
            int firstReads = 0, secondReads = 0;
            MeshMergeCandidate First() => memo.Inspect(pair.First, () => { firstReads++; return (new MeshMergeCandidate { Renderer = pair.First }, null); }, out _);
            MeshMergeCandidate Second() => memo.Inspect(pair.Second, () => { secondReads++; return (new MeshMergeCandidate { Renderer = pair.Second }, null); }, out _);
            var first = First(); var second = Second();
            Assert.That(First(), Is.SameAs(first)); Assert.That(Second(), Is.SameAs(second));
            facts.Invalidate(new OptimizationChanges(1, AnalysisDomain.Meshes, meshInputs: new[] { pair.First }));
            Assert.That(facts.Get(typeof(MeshPlanningCache), AnalysisDomain.All, () => new MeshPlanningCache()), Is.SameAs(memo));
            memo.Begin(index, shaders, policy);
            Assert.That(First(), Is.Not.SameAs(first)); Assert.That(Second(), Is.SameAs(second));
            Assert.That(firstReads, Is.EqualTo(2)); Assert.That(secondReads, Is.EqualTo(1));
            facts.Invalidate(AnalysisDomain.Meshes);
            Assert.That(facts.Get(typeof(MeshPlanningCache), AnalysisDomain.All, () => new MeshPlanningCache()), Is.Not.SameAs(memo),
                "An unspecified mesh mutation cannot use the local-edit contract.");
        }

        [Test]
        public void MeshPlanningEpochRechecksChangedRendererPermissions()
        {
            var pair = MergePair(); var index = FrameIndex(); var shaders = new ShaderPropertyUsage();
            var memo = new MeshPlanningCache();
            MeshOptimizationPermissions permission = MeshOptimizationPermissions.None;
            MeshMergePolicy Policy() => new MeshMergePolicy { PermissionsFor = _ => permission };
            memo.Begin(index, shaders, Policy());
            int reads = 0;
            MeshMergeCandidate Read() => memo.Inspect(pair.First, () => { reads++; return (new MeshMergeCandidate { Renderer = pair.First }, null); }, out _);
            var first = Read();
            memo.Begin(index, shaders, Policy()); Assert.That(Read(), Is.SameAs(first));
            permission = MeshOptimizationPermissions.All;
            memo.Begin(index, shaders, Policy()); Assert.That(Read(), Is.Not.SameAs(first)); Assert.That(reads, Is.EqualTo(2));
        }

        [Test]
        public void DisabledPreparationPassesReportNoMutation()
        {
            var context = new BuildContext(root, null);
            Assert.That(ParameterPolicy.ParameterFreezePass.ApplyChanges(context).Domains, Is.EqualTo(AnalysisDomain.None));
            Assert.That(MeshReduction.MeshReductionPass.ApplyChanges(context).Domains, Is.EqualTo(AnalysisDomain.None));
            Assert.That(GeneratedOutputFilterPass.ApplyChanges(context).Domains, Is.EqualTo(AnalysisDomain.None));
            Assert.That(Materials.MaterialOptimizationPass.ApplyChanges(context).Domains, Is.EqualTo(AnalysisDomain.None));
        }
    }
}
