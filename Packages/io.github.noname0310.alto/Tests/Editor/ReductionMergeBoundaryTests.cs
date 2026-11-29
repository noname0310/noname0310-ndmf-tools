using System;
using System.Linq;
using Noname.AvatarTools.MeshReduction;
using NUnit.Framework;

namespace Noname.AvatarTools.BlendShapeOptimization.Tests
{
    public sealed class ReductionMergeBoundaryTests
    {
        private static ReductionInput Input(bool inScope = true, bool selected = true,
            bool preserved = false, double weight = 1, int minimum = 0) => new()
        { InScope = inScope, Selected = selected, Preserved = preserved, Weight = weight, Minimum = minimum };

        [Test]
        public void ReductionMergeBoundariesKeepPreservedRegionsSeparateFromTheReducibleMajority()
        {
            var inputs = new[] { Input(preserved: true), Input(), Input(), Input(), Input(preserved: true) };
            Assert.That(ReductionMergeBoundaries.Select(inputs), Is.EqualTo(new[] { true, false, false, false, true }));
        }

        [TestCase("Scope")] [TestCase("Selection")] [TestCase("Preservation")]
        public void ReductionMergeBoundariesDoNotBlockTheUnrelatedMajority(string kind)
        {
            var inputs = Enumerable.Range(0, 3).Select(_ => kind == "Scope" ? Input(inScope: false) :
                kind == "Selection" ? Input(selected: false) : Input(preserved: true)).Concat(new[] { Input() }).ToArray();
            Assert.That(ReductionMergeBoundaries.Select(inputs), Is.EqualTo(new[] { false, false, false, true }));
        }

        [Test]
        public void ReductionMergeBoundariesKeepScopeCountingSeparateEvenWhenNothingIsReduced()
        {
            var inputs = new[] { Input(inScope: false), Input(inScope: false), Input(preserved: true) };
            Assert.That(ReductionMergeBoundaries.Select(inputs), Is.EqualTo(new[] { false, false, true }));
        }

        [Test]
        public void ReductionMergeBoundariesTreatPreservedAndUnselectedGeometryAsTheSameFixedPolicy()
        {
            var inputs = new[] { Input(preserved: true), Input(selected: false, weight: 4, minimum: 100) };
            Assert.That(ReductionMergeBoundaries.Select(inputs), Is.All.False);
        }

        [Test]
        public void ReductionMergeBoundariesRespectWeightsAndIndividualMinima()
        {
            var inputs = new[] { Input(), Input(), Input(), Input(weight: 2), Input(weight: 2), Input(minimum: 40) };
            Assert.That(ReductionMergeBoundaries.Select(inputs), Is.EqualTo(new[] { false, false, false, true, true, true }));
            Assert.That(ReductionMergeBoundaries.Select(new[] { Input(weight: 2), Input(weight: 2) }), Is.All.False);
            Assert.That(ReductionMergeBoundaries.Select(new[] { Input(minimum: 10), Input(minimum: 10) }), Is.All.True);
        }

        [Test]
        public void ReductionMergeBoundariesHandleEmptyInputsAndStableTies()
        {
            Assert.That(ReductionMergeBoundaries.Select(Array.Empty<ReductionInput>()), Is.Empty);
            var inputs = new[] { Input(), Input(preserved: true), Input(preserved: true), Input() };
            Assert.That(ReductionMergeBoundaries.Select(inputs), Is.EqualTo(new[] { false, true, true, false }));
        }

        [Test]
        public void ReductionMergeBoundariesNeverLeaveIncompatibleInputsMergeable()
        {
            var random = new Random(0x327ac);
            for (int run = 0; run < 150; run++)
            {
                var inputs = Enumerable.Range(0, random.Next(1, 45)).Select(_ => Input(
                    random.Next(3) != 0, random.Next(3) != 0, random.Next(4) == 0,
                    random.Next(1, 4), random.Next(4) == 0 ? 20 : 0)).ToArray();
                var boundaries = ReductionMergeBoundaries.Select(inputs);
                var open = inputs.Where((_, i) => !boundaries[i]).ToArray();
                foreach (var input in open)
                {
                    var first = open[0];
                    bool reduced = input.InScope && input.Selected && !input.Preserved;
                    bool firstReduced = first.InScope && first.Selected && !first.Preserved;
                    Assert.That(input.InScope, Is.EqualTo(first.InScope), "Mixed scope at seed iteration " + run);
                    Assert.That(reduced, Is.EqualTo(firstReduced), "Mixed preservation at seed iteration " + run);
                    if (!reduced) continue;
                    Assert.That(input.Weight, Is.EqualTo(first.Weight), "Mixed weights at seed iteration " + run);
                    Assert.That(input.Minimum, Is.Zero, "An aggregate minimum cannot preserve each source region.");
                }
            }
        }
    }
}
