using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor.Animations;
using UnityEngine;

namespace Noname.AvatarTools.Analysis
{
    /// <summary>
    /// Emits disjoint, caller-owned blend shape tracks. An identical set of gate
    /// parameters needs just one switch, not one state machine per sampled pose.
    /// Never rewrites an existing layer or infers ownership from a name prefix.
    /// </summary>
    public sealed class GeneratedBlendShapeAnimator
    {
        private readonly VirtualAnimatorController controller;
        private readonly bool writeDefaults;
        private readonly HashSet<string> names;
        private readonly HashSet<(string path, string shape)> bound = new();
        private readonly List<Group> groups = new();
        private string one;
        private bool emitted;

        private sealed class Group
        {
            internal string[] Gates;
            internal bool Initial;
            internal readonly List<Track> Tracks = new();
        }

        private readonly struct Track
        {
            internal readonly string Path, Shape, Driver;
            internal readonly float Low, Peak, High;

            internal Track(string path, string shape, string driver, float low, float peak, float high)
                => (Path, Shape, Driver, Low, Peak, High) = (path, shape, driver, low, peak, high);

            internal float Sample(float x) => Driver == null ? 100 :
                x == Peak ? 100 : x < Peak ? 100 * Mathf.InverseLerp(Low, Peak, x) :
                                             100 * Mathf.InverseLerp(High, Peak, x);
        }

        public GeneratedBlendShapeAnimator(VirtualAnimatorController controller, bool writeDefaults,
                                           IEnumerable<string> reservedParameters = null)
        {
            this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
            this.writeDefaults = writeDefaults;
            names = new HashSet<string>(reservedParameters ?? Array.Empty<string>(), StringComparer.Ordinal);
        }

        /// <summary>
        /// Add one new, exclusively owned output. Gates are ANDed mirrored floats
        /// with 0.5 as the switching threshold. A null driver is a steady 100.
        /// A coincident endpoint and peak holds 100 beyond that endpoint.
        /// </summary>
        public void Add(string path, string shape, IEnumerable<string> gates, bool initiallyVisible,
                        string driver = null, float low = 0, float peak = 100, float high = 100)
        {
            if (emitted) throw new InvalidOperationException("Cannot change an emitted controller.");
            if (path == null || string.IsNullOrEmpty(shape)) throw new ArgumentException("Missing output binding.");
            var inputs = gates.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (driver != null && (!(low <= peak && peak <= high && low < high) ||
                                   !float.IsFinite(low) || !float.IsFinite(high)))
                throw new ArgumentException("Invalid sample interval.");
            foreach (var name in driver == null ? inputs : inputs.Append(driver))
                if (!controller.Parameters.TryGetValue(name, out var p) || p.type != AnimatorControllerParameterType.Float)
                    throw new ArgumentException("Expected a float parameter: " + name);
            if (!bound.Add((path, shape))) throw new ArgumentException("Duplicate generated blend shape binding.");
            var group = groups.FirstOrDefault(g => g.Initial == initiallyVisible && g.Gates.SequenceEqual(inputs));
            if (group == null)
                groups.Add(group = new Group { Gates = inputs, Initial = initiallyVisible });
            group.Tracks.Add(new Track(path, shape, driver, low, peak, high));
        }

        public int Emit()
        {
            if (emitted) throw new InvalidOperationException("Controller was already emitted.");
            emitted = true;
            int count = 0;
            foreach (var group in groups)
            {
                // Each driver contributes a piecewise-linear function. Sampling
                // the union of its breakpoints preserves every individual curve.
                var motions = group.Tracks.GroupBy(t => t.Driver).Select(g => g.ToArray()).ToArray();
                if (writeDefaults && motions.Length > 1)
                {
                    var direct = VirtualBlendTree.Create(group.Tracks[0].Shape);
                    direct.BlendType = BlendTreeType.Direct;
                    direct.NormalizedBlendValues = false;
                    direct.Children = motions.Select(m => new VirtualBlendTree.VirtualChildMotion {
                        Motion = Build(m), DirectBlendParameter = UnitWeight()
                    }).ToImmutableList();
                    Switch(group, direct, group.Tracks);
                    count++;
                }
                else
                {
                    // Sparse, unnormalized Direct children can amplify retained
                    // WD Off values. Keep one complete writer per driver instead.
                    foreach (var tracks in motions)
                    {
                        Switch(group, Build(tracks), tracks);
                        count++;
                    }
                }
            }
            return count;
        }

        private string UnitWeight()
        {
            if (one != null) return one;
            string name = "__ALTO/GeneratedWeight";
            for (int i = 1; names.Contains(name) || controller.Parameters.ContainsKey(name); i++)
                name = "__ALTO/GeneratedWeight/" + i;
            controller.SetParameter(name, new AnimatorControllerParameter {
                name = name, type = AnimatorControllerParameterType.Float, defaultFloat = 1
            });
            return one = name;
        }

        private static VirtualClip Sample(IReadOnlyList<Track> tracks, float? x)
        {
            var clip = VirtualClip.Create(tracks[0].Shape + (x.HasValue ? " Sample" : " Off"));
            foreach (var t in tracks)
                clip.SetFloatCurve(t.Path, typeof(SkinnedMeshRenderer), "blendShape." + t.Shape,
                                   AnimationCurve.Constant(0, 1 / 60f, x.HasValue ? t.Sample(x.Value) : 0));
            return clip;
        }

        private static VirtualMotion Build(Track[] tracks)
        {
            if (tracks[0].Driver == null) return Sample(tracks, 0);
            var tree = VirtualBlendTree.Create(tracks[0].Shape);
            tree.BlendType = BlendTreeType.Simple1D;
            tree.UseAutomaticThresholds = false;
            tree.BlendParameter = tracks[0].Driver;
            var knots = new SortedSet<float>();
            foreach (var t in tracks)
            {
                knots.Add(t.Low);
                knots.Add(t.Peak);
                knots.Add(t.High);
            }
            tree.Children = knots.Select(x => new VirtualBlendTree.VirtualChildMotion {
                Threshold = x, Motion = Sample(tracks, x)
            }).ToImmutableList();
            return tree;
        }

        private void Switch(Group group, VirtualMotion motion, IReadOnlyList<Track> tracks)
        {
            var layer = controller.AddLayer(LayerPriority.Default, tracks[0].Shape);
            layer.DefaultWeight = 1;
            var sm = layer.StateMachine;
            var on = sm.DefaultState = sm.AddState("Active", motion);
            on.WriteDefaultValues = writeDefaults;
            if (group.Gates.Length == 0) return;
            var off = sm.AddState("Released", Sample(tracks, null), new Vector3(0, 80, 0));
            off.WriteDefaultValues = writeDefaults;
            if (!group.Initial) sm.DefaultState = off;
            VirtualStateTransition Edge(VirtualState to, IEnumerable<string> conditions, bool enable)
            {
                var t = VirtualStateTransition.Create();
                t.SetDestination(to);
                t.Duration = 0;
                t.ExitTime = null;
                t.Conditions = conditions.Select(name => new AnimatorCondition {
                    parameter = name, threshold = .5f, mode = enable ? AnimatorConditionMode.Greater : AnimatorConditionMode.Less
                }).ToImmutableList();
                return t;
            }
            off.Transitions = ImmutableList.Create(Edge(on, group.Gates, true));
            on.Transitions = group.Gates.Select(g => Edge(off, new[] { g }, false)).ToImmutableList();
        }
    }
}
