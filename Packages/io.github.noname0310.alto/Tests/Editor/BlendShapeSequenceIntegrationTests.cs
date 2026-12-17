using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Installer;
using Noname.AvatarTools.ParameterPolicy;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed partial class BlendShapeOptimizationTests
    {
        [TestCase(false)] [TestCase(true)]
        public void CumulativeShape_EnabledByDefaultInTemplateAndInstaller(bool mobile)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AvatarInstaller.TemplatePath);
            Assert.That(prefab.GetComponentInChildren<ALTOTraceAndOptimizeBlendShapes>(true)
                .OptimizeCumulativeBlendShapes, Is.True);
            var configured = InstallerSettings(InstallerChoices(mobile));
            Assert.That(configured.GetComponentInChildren<ALTOTraceAndOptimizeBlendShapes>(true)
                .OptimizeCumulativeBlendShapes, Is.True);
        }

        [TestCase(true, false, NumericalOptimization.All)]
        [TestCase(true, true, NumericalOptimization.All)]
        [TestCase(false, false, NumericalOptimization.All)]
        [TestCase(true, false, NumericalOptimization.BlendShapes)]
        [TestCase(true, false, NumericalOptimization.AnimationOutputs)]
        public void CumulativeShape_ScopePolicyInvalidationAndFixedPoint(bool enabled, bool late,
            NumericalOptimization permissions)
        {
            var source = PoseInputs("early", "late");
            var settings = root.AddComponent<ALTOTraceAndOptimizeBlendShapes>();
            Assert.That(settings.OptimizeCumulativeBlendShapes, Is.True);
            settings.IgnoreUnreachableStates = settings.MergeProportionalBlendShapes = false;
            settings.FreezeConstantAnimatedBlendShapes = false;
            if (!enabled) settings.OptimizeCumulativeBlendShapes = false;
            var context = LateShapeContext(numericalPermissions: permissions);
            var entries = LateShapeEntries(Controller(
                ProportionalClip("Half", ("early", 100), ("late", 0)),
                ProportionalClip("Full", ("early", 100), ("late", 100))));
            bool allowed = enabled && permissions == NumericalOptimization.All;
            int result = late ? LateShapes(context, entries) :
                ALTOPlugin.ApplyCurrent(root, entries, null, new ResolvedParameterPolicy(),
                    context.GetState<OptimizationState>(), context.GetState<OptimizationPolicy>(),
                    context.GetState<OptimizationBuildReport>(), value => Track(value), false);
            Assert.That(result, Is.EqualTo(allowed ? 1 : 0));
            var mesh = renderer.sharedMesh;
            Assert.That(mesh == source, Is.EqualTo(!allowed));
            Assert.That(mesh.blendShapeCount, Is.EqualTo(2));
            var clip = entries.Values.Single().AllReachableNodes().OfType<VirtualClip>().Single(c => c.Name == "Full");
            Assert.That(clip.GetFloatCurve(Binding("early")).Evaluate(0), Is.EqualTo(allowed ? 0 : 100));
            Assert.That(LateShapes(context, entries), Is.Zero);
            Assert.That(renderer.sharedMesh, Is.SameAs(mesh));
        }

        [Test]
        public void PiecewiseProportional_StorageProbeKeepsRowsThatUnityWouldDrop()
        {
            var mesh = Mesh();
            Frame(mesh, "a", 100, Vector3.right * 1.5e-5f);
            var vertices = new[] { Vector3.zero, Vector3.up * .2f, Vector3.forward * .2f };
            mesh.AddBlendShapeFrame("b", 50, vertices, null, null);
            mesh.AddBlendShapeFrame("b", 100, vertices, null, null);
            renderer.sharedMesh = mesh;
            var plan = ProportionalPlan(Usage(ProportionalClip("Active", ("a", 100), ("b", 100))).usage);
            if (plan.HasChanges)
            {
                // An engine retaining all tiny rows can legitimately optimize this.
                var result = Track(MeshOptimization.Generate(plan, MeshOptimization.CreateRecipe(plan)));
                AssertSameSkin(mesh, result, new[] { 50f, 50 }, new[] { 50f });
            }
            else Assert.That(renderer.sharedMesh, Is.SameAs(mesh));
        }

        [Test]
        public void PiecewiseProportional_CostComparisonAccountsForTheExistingLinearMerge()
        {
            var source = Mesh("a", "b");
            foreach (float w in new[] { 30f, 60, 100 })
                source.AddBlendShapeFrame("multi", w, new[] { Vector3.zero, Vector3.up, Vector3.zero }, null, null);
            renderer.sharedMesh = source;
            var plan = ProportionalPlan(Usage(ProportionalClip("All", ("a", 100), ("b", 100), ("multi", 100))).usage);
            // Nine authored sparse rows fit the combined representation.
            // The existing two-channel output already stores just six.
            var group = plan.Groups.Single();
            Assert.That(group.Inputs.Select(i => i.Name), Is.EquivalentTo(new[] { "a", "b" }));
            Assert.That(group.Piecewise, Is.Null);
        }

        [Test]
        public void CumulativeShape_PartitionsAllWritersBeforeSorting()
        {
            PoseInputs("early", "other", "late");
            var shared = ProportionalClip("Shared", ("early", 100), ("other", 100), ("late", 100));
            var sweep = ProportionalClip("Sweep", ("early", 100), ("late", 0));
            var extra = ProportionalClip("Extra", ("other", 50));
            var plan = PosePlan(Usage(shared, sweep, extra).usage, proportional: false);
            Assert.That(plan.Poses.Select(p => p.Name), Is.EqualTo(new[] { "early", "late" }));
        }

        [TestCase(false)] [TestCase(true)]
        public void PiecewiseProportional_InteriorCancellationRespectsMmdProtection(bool preserveMmd)
        {
            var source = Mesh();
            foreach (var name in new[] { "a", "b" })
            {
                int sign = name == "a" ? 1 : -1;
                Frame(source, name, 40, Vector3.up * sign);
                Frame(source, name, 100, Vector3.down * sign);
            }
            renderer.sharedMesh = source;
            var settings = root.AddComponent<ALTOTraceAndOptimizeBlendShapes>();
            // "a" is an externally controlled MMD mouth shape if protected.
            settings.PreserveMmdBlendShapes = preserveMmd;
            settings.IgnoreUnreachableStates = false;
            settings.FreezeConstantAnimatedBlendShapes = false;
            var context = LateShapeContext();
            var entries = LateShapeEntries(Controller(ProportionalClip("All", ("a", 100), ("b", 100))));
            Assert.That(LateShapes(context, entries), Is.EqualTo(preserveMmd ? 0 : 2));
            Assert.That(renderer.sharedMesh.blendShapeCount, Is.EqualTo(preserveMmd ? 2 : 0));
            Assert.That(source.blendShapeCount, Is.EqualTo(2));
            Assert.That(LateShapes(context, entries), Is.Zero);
        }
    }
}
