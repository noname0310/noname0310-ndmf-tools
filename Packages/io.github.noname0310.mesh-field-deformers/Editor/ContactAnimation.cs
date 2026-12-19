using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    // Analyze the virtual controllers after the authoring tools have finished. Identical
    // signals share a channel even when renderers, paths or shape names are different.
    internal sealed class ContactAnimation
    {
        internal sealed class Signal
        {
            internal readonly Dictionary<VirtualClip, AnimationCurve> Curves =
                new Dictionary<VirtualClip, AnimationCurve>();
            internal readonly List<(SMR renderer, int index, float start, float scale)> Outputs =
                new List<(SMR, int, float, float)>();
            internal float Start, Min, Max;
            internal string Parameter;

            internal bool Same(Signal other, out float ratio)
            {
                ratio = 1;
                if (Curves.Count != other.Curves.Count)
                    return false;
                bool known = false;
                foreach (var entry in Curves)
                {
                    if (!other.Curves.TryGetValue(entry.Key, out var curve) || curve.length != entry.Value.length ||
                        curve.preWrapMode != entry.Value.preWrapMode || curve.postWrapMode != entry.Value.postWrapMode)
                        return false;
                    for (int i = 0; i < curve.length; i++)
                    {
                        var a = entry.Value[i];
                        var b = curve[i];
                        if (a.time != b.time || a.weightedMode != b.weightedMode || a.inWeight != b.inWeight ||
                            a.outWeight != b.outWeight)
                            return false;
                        if (!known && Mathf.Abs(a.value - Start) > 1e-5f)
                        {
                            ratio = (b.value - other.Start) / (a.value - Start);
                            known = true;
                        }
                    }
                }
                // A pulse can start and end at the setup value. If the values do
                // not fix the ratio, a finite nonzero slope still can.
                if (!known)
                {
                    foreach (var entry in Curves)
                    {
                        var otherCurve = other.Curves[entry.Key];
                        for (int i = 0; i < entry.Value.length; i++)
                        {
                            var a = entry.Value[i];
                            var b = otherCurve[i];
                            if (i > 0 && SurfaceNormalField.Finite(a.inTangent) && a.inTangent != 0)
                            {
                                ratio = b.inTangent / a.inTangent;
                                known = true;
                                break;
                            }
                            if (i + 1 < entry.Value.length && SurfaceNormalField.Finite(a.outTangent) &&
                                a.outTangent != 0)
                            {
                                ratio = b.outTangent / a.outTangent;
                                known = true;
                                break;
                            }
                        }
                        if (known)
                            break;
                    }
                }
                if (!known || !SurfaceNormalField.Finite(ratio) || Mathf.Abs(ratio) < 1e-8f)
                    return false;
                bool Equal(float a, float b, float scale) =>
                    float.IsInfinity(a) ? float.IsInfinity(b) : Mathf.Approximately(a * scale, b);
                foreach (var entry in Curves)
                {
                    var curve = other.Curves[entry.Key];
                    for (int i = 0; i < curve.length; i++)
                    {
                        var a = entry.Value[i];
                        var b = curve[i];
                        if (!Equal(a.value - Start, b.value - other.Start, ratio) ||
                            !Equal(a.inTangent, b.inTangent, ratio) || !Equal(a.outTangent, b.outTangent, ratio))
                            return false;
                    }
                }
                return true;
            }
        }

        // The mesh interpolates the correction between knots. Its animator
        // only needs one ramp from the setup value to the end of this side.
        internal sealed class FrameRange
        {
            internal readonly Pose Ramp;
            internal readonly float[] Weights;

            private FrameRange(Signal driver, float end, float[] weights)
            {
                Ramp = new Pose { Driver = driver, Value = end, Low = Mathf.Min(driver.Start, end),
                                  High = Mathf.Max(driver.Start, end), Range = this };
                Weights = weights;
            }

            internal static FrameRange Create(Signal driver, List<float> knots)
            {
                if (knots.Count <= 2)
                    return null;
                float end = knots[knots.Count - 1];
                double start = driver.Start;
                var weights = new float[knots.Count];
                for (int i = 1; i < knots.Count; i++)
                {
                    weights[i] = (float)(100 * ((knots[i] - start) / (end - start)));
                    // Unity requires strictly increasing frame weights. Keep
                    // independent basis functions if normalization loses a knot.
                    if (!(weights[i] > weights[i - 1]))
                        return null;
                }
                return new FrameRange(driver, end, weights);
            }
        }

        internal sealed class Pose
        {
            internal Signal Driver;
            internal float Value, Low, High;
            internal int ForbiddenGates;
            internal FrameRange Range;
            internal int FrameIndex;

            // A sample changes only the renderer weights written by this signal.
            // Other animated renderers have already been restored by Reset.
            internal bool Changes(SMR renderer)
            {
                if (Driver != null)
                    foreach (var output in Driver.Outputs)
                        if (output.renderer == renderer)
                            return true;
                return false;
            }

            internal void Apply()
            {
                if (Driver == null)
                    return;
                foreach (var (r, index, initial, scale) in Driver.Outputs)
                    r.SetBlendShapeWeight(index, initial + (Value - Driver.Start) * scale);
            }

            internal void Reset()
            {
                if (Driver != null)
                    foreach (var (r, index, initial, _) in Driver.Outputs)
                        r.SetBlendShapeWeight(index, initial);
            }
        }

        internal readonly List<Pose> Poses = new List<Pose> { new Pose() };
        internal readonly Dictionary<SMR, int> Groups = new Dictionary<SMR, int>();
        internal int InitialMask { get; private set; }
        private readonly List<List<Signal>> gates = new List<List<Signal>>();
        private readonly List<Signal> switches = new List<Signal>();
        private readonly int[] conflicts;

        // A driver shared by multiple garments is active if *any* of them is present.
        // Ungated surfaces can change the fit of every other mesh.
        internal int RequiredGroups(Pose pose)
        {
            if (pose.Driver == null)
                return 0;
            int bits = 0;
            foreach (var output in pose.Driver.Outputs)
            {
                if (!Groups.TryGetValue(output.renderer, out int bit) || bit == 0)
                    return 0;
                bits |= bit;
            }
            return bits;
        }

        internal int Compatible(int mask, int candidates)
        {
            if (conflicts != null)
                for (int i = 0; mask != 0; mask >>= 1, i++)
                    if ((mask & 1) != 0)
                        candidates &= ~conflicts[i];
            return candidates;
        }
        private readonly Dictionary<(GameObject, Type, string), Dictionary<VirtualClip, AnimationCurve>> tracks =
            new Dictionary<(GameObject, Type, string), Dictionary<VirtualClip, AnimationCurve>>();
        private readonly AnimatorServicesContext services;
        private readonly VirtualAnimatorController controller;
        private readonly bool wd;
        private readonly HashSet<VirtualClip> nonConvex = new HashSet<VirtualClip>();
        private readonly HashSet<SMR> hiddenReaders = new();
        private readonly HashSet<string> reserved = new(StringComparer.Ordinal);
        private readonly Dictionary<Signal, AnimatorSwitchAnalysis.Channel> channels = new();
        private readonly Dictionary<Pose, AnimatorSwitchAnalysis.Channel> binaryPoses = new();
        private readonly BinaryClipAnalysis placement;
        private readonly GeneratedSwitchOverrides late;
        internal int SharedTracks { get; private set; }
        private int sequence;

        // A hidden renderer can still emit particles or participate in cloth
        // simulation. Its own gate is only redundant for render-only outputs.
        internal bool TryOutputGate(SMR target, int mask, Pose pose, out int gate)
        {
            gate = mask;
            if (!Groups.TryGetValue(target, out int own) || own == 0 || hiddenReaders.Contains(target))
                return true;
            // Even a term without a visibility condition (such as the base
            // fit) is unobservable if the target is hidden throughout the pose.
            if ((own & pose.ForbiddenGates) != 0 || Compatible(own, mask) != mask)
                return false;
            gate &= ~own;
            return true;
        }

        internal ContactAnimation(ContactDeformation c, Transform root, SMR[] inner, SMR[] outer,
                                  AnimatorServicesContext asc, bool preview = false,
                                  ContactGroup group = null)
        {
            services = asc;
            if (asc != null && (c.SyncVisibility || c.FollowAnimatedShapes ||
                                group != null && group.Members.Any(x => x.SyncVisibility)))
            {
                var all = asc.ControllerContext.Controllers;
                controller = all.FirstOrDefault(p => p.Key.ToString() == "FX").Value;
                if (controller == null && root.TryGetComponent<Animator>(out var animator))
                    all.TryGetValue(animator, out controller);
            }
            if (controller != null)
            {
                foreach (var graph in asc.ControllerContext.Controllers.Values)
                    if (graph != null)
                        reserved.UnionWith(graph.Parameters.Keys);
                foreach (var ps in root.GetComponentsInChildren<ParticleSystem>(true))
                    if (ps.shape.skinnedMeshRenderer != null)
                        hiddenReaders.Add(ps.shape.skinnedMeshRenderer);
                foreach (var r in inner.Concat(outer))
                    if (r.GetComponent<Cloth>() != null)
                        hiddenReaders.Add(r);
                var nodes = controller.AllReachableNodes().ToArray();
                var states = nodes.OfType<VirtualState>().ToArray();
                foreach (var node in nodes)
                {
                    if (node is VirtualLayer layer &&
                            (layer.BlendingMode == AnimatorLayerBlendingMode.Additive || layer.SyncedLayerIndex >= 0) ||
                        node is VirtualBlendTree tree && tree.BlendType == BlendTreeType.Direct &&
                            !tree.NormalizedBlendValues)
                        nonConvex.UnionWith(node.AllReachableNodes().OfType<VirtualClip>());
                }
                wd = states.Count(s => s.WriteDefaultValues) * 2 >= states.Length;
                foreach (var clip in AnimatorSwitchAnalysis.LiveClips(root.gameObject, controller))
                    foreach (var binding in clip.GetFloatCurveBindings())
                    {
                        if (binding.propertyName != "m_IsActive" && binding.propertyName != "m_Enabled" &&
                            !binding.propertyName.StartsWith("blendShape.", StringComparison.Ordinal))
                            continue;
                        var go = asc.ObjectPathRemapper.GetObjectForPath(binding.path);
                        if (go == null)
                            continue;
                        var key = (go, binding.type, binding.propertyName);
                        if (!tracks.TryGetValue(key, out var map))
                            tracks.Add(key, map = new Dictionary<VirtualClip, AnimationCurve>());
                        map[clip] = clip.GetFloatCurve(binding);
                    }
            }
            foreach (var r in outer.Concat(inner.Where(r => c.LayerOf(r) > 0)))
            {
                if (preview)
                {
                    // The batch already resolved visibility on the incoming proxies.
                    Groups[r] = 0;
                    continue;
                }
                bool sync = (group != null && group.Owners.TryGetValue(r, out var owner) ? owner : c).SyncVisibility;
                var controls = new List<Signal>();
                bool visible = true;
                void Control(GameObject o, Type type, string prop, bool active)
                {
                    var signal = sync ? Read(o, type, prop, active ? 1 : 0) : null;
                    if (signal == null || IsFixed(signal))
                    {
                        visible &= active;
                        return;
                    }
                    foreach (var existing in switches)
                        if (existing.Start == signal.Start && existing.Same(signal, out float scale) && scale == 1)
                        {
                            signal = existing;
                            break;
                        }
                    if (!switches.Contains(signal))
                        switches.Add(signal);
                    if (!controls.Contains(signal))
                        controls.Add(signal);
                }
                Control(r.gameObject, typeof(SMR), "m_Enabled", r.enabled);
                for (var t = r.transform; t != null && t != root; t = t.parent)
                    Control(t.gameObject, typeof(GameObject), "m_IsActive", t.gameObject.activeSelf);
                if (!visible && sync)
                    continue;
                if (controls.Count == 0)
                {
                    Groups[r] = 0;
                    continue;
                }
                int id = gates.FindIndex(s => s.Count == controls.Count && s.All(controls.Contains));
                if (id < 0)
                {
                    id = gates.Count;
                    gates.Add(controls);
                }
                if (id >= 30)
                    throw new InvalidOperationException(
                        "Use separate Contact Deformation components for more than 30 independent garment switches.");
                Groups[r] = 1 << id;
                if (controls.All(s => s.Start > .5f))
                    InitialMask |= 1 << id;
            }
            if (controller != null && (gates.Count > 0 || c.FollowAnimatedShapes))
            {
                foreach (var s in switches)
                    channels.Add(s, new AnimatorSwitchAnalysis.Channel(s.Start, s.Curves));
                placement = new BinaryClipAnalysis(root.gameObject, controller, asc.ControllerContext.Controllers.Values);
                late = new GeneratedSwitchOverrides(controller);
            }
            if (controller == null || !c.FollowAnimatedShapes)
            {
                if (controller != null)
                    conflicts = AnalyzeSwitches();
                return;
            }
            var drivers = new List<Signal>();
            foreach (var r in inner.Where(r => c.LayerOf(r) == 0 || Groups.ContainsKey(r))
                                   .Concat(outer.Where(Groups.ContainsKey)))
                for (int i = 0; i < r.sharedMesh.blendShapeCount; i++)
                {
                    string shape = r.sharedMesh.GetBlendShapeName(i);
                    if (shape.StartsWith("__MFD_", StringComparison.Ordinal))
                        continue;
                    var input = Read(r.gameObject, typeof(SMR), "blendShape." + shape, r.GetBlendShapeWeight(i));
                    if (input == null || Mathf.Abs(input.Max - input.Min) < .0001f)
                        continue;
                    bool found = false;
                    foreach (var d in drivers)
                        if (d.Same(input, out float scale) &&
                            (d.Start * scale == input.Start || !d.Curves.Keys.Any(nonConvex.Contains)))
                        {
                            d.Outputs.Add((r, i, input.Start, scale));
                            found = true;
                            break;
                        }
                    if (found)
                        continue;
                    input.Outputs.Add((r, i, input.Start, 1));
                    drivers.Add(input);
                }
            int samples = Mathf.Clamp(c.ShapeSamples, 1, 4);
            var empty = new EmptyFrameCheck();
            foreach (var d in drivers)
                foreach (float end in new[] { d.Min, d.Max })
                {
                    if (Mathf.Abs(end - d.Start) < .0001f)
                        continue;
                    var knots = SampleKnots(d, end, samples);
                    var range = FrameRange.Create(d, knots);
                    for (int i = 1; i < knots.Count; i++)
                    {
                        float v = knots[i];
                        float next = i + 1 < knots.Count ? knots[i + 1] : v;
                        float low = Mathf.Min(knots[i - 1], next);
                        float high = Mathf.Max(knots[i - 1], next);
                        // Preserve the original support of neighboring samples
                        // even when this knot returns to the setup surface.
                        if (!empty.MatchesSetup(d, v))
                            Poses.Add(new Pose { Driver = d, Value = v, Low = low, High = high,
                                                 Range = range, FrameIndex = i });
                    }
                }
            conflicts = AnalyzeSwitches();
        }

        // Animation keys live in time, but each mesh also has its own piecewise
        // linear map from channel weight to geometry. Pull all its breakpoints
        // back into the shared driver's space, including reversed channels.
        internal static List<float> SampleKnots(Signal driver, float end, int samples)
        {
            float start = driver.Start;
            var values = new List<float>(samples + 1) { start };
            for (int i = 1; i < samples; i++)
                values.Add(Mathf.Lerp(start, end, (float)i / samples));
            values.Add(end);
            bool clamp = PlayerSettings.legacyClampBlendShapeWeights;
            foreach (var (renderer, shape, initial, scale) in driver.Outputs)
            {
                var mesh = renderer.sharedMesh;
                int count = mesh.GetBlendShapeFrameCount(shape);
                if (count == 0 || (!clamp && count == 1) || scale == 0)
                    continue;
                // Clamping introduces corners at zero and the final weight,
                // even for a shape with only one authored frame.
                if (clamp)
                    Include(0);
                for (int f = 0; f < count; f++)
                {
                    float weight = mesh.GetBlendShapeFrameWeight(shape, f);
                    if (!clamp || weight > 0)
                        Include(weight);
                }

                void Include(float weight)
                {
                    float at = start + (weight - initial) / scale;
                    if (at > Mathf.Min(start, end) && at < Mathf.Max(start, end))
                        values.Add(at);
                }
            }
            values.Sort();
            if (end < start)
                values.Reverse();
            int n = 1;
            for (int j = 1; j < values.Count; j++)
                if (Mathf.Abs(values[j] - values[n - 1]) >= .0001f &&
                    (values[j] == end || Mathf.Abs(values[j] - end) >= .0001f))
                    values[n++] = values[j];
            values.RemoveRange(n, values.Count - n);
            return values;
        }

        private int[] AnalyzeSwitches()
        {
            if (gates.Count == 0) return null;
            var inputs = gates.Select(g => g.Select(s => channels[s]).ToArray()).ToList();
            var binary = Poses.Where(p => p.Driver != null && BinaryPose(p) != null).ToArray();
            int[] result = null;
            // Query binary pose channels alongside visibility. All supersets
            // of a contradictory conjunction are also unreachable. Batching
            // keeps the bounded switch mask independent of the pose count.
            int width = 32 - gates.Count;
            for (int baseIndex = 0; baseIndex < Math.Max(1, binary.Length); baseIndex += width)
            {
                int count = Math.Min(width, binary.Length - baseIndex);
                for (int i = 0; i < count; i++)
                    inputs.Add(new[] { binaryPoses[binary[baseIndex + i]] });
                var pairs = AnimatorSwitchAnalysis.ExclusivePairs(controller, inputs,
                    services.ControllerContext.Controllers.Values, gates.Count);
                int flags = (1 << gates.Count) - 1;
                result ??= pairs.Take(gates.Count).Select(x => x & flags).ToArray();
                for (int i = 0; i < count; i++)
                    binary[baseIndex + i].ForbiddenGates = pairs[gates.Count + i] & flags;
                inputs.RemoveRange(gates.Count, count);
            }
            return result;
        }

        private sealed class EmptyFrameCheck
        {
            private Vector3[] positions, normals, tangents;

            internal bool MatchesSetup(Signal signal, float value)
            {
                foreach (var output in signal.Outputs)
                {
                    float start = output.start;
                    float end = start + (value - signal.Start) * output.scale;
                    if (end == start)
                        continue;
                    // Do not infer anything about interpolated frames or
                    // extrapolation from the endpoints of a multi-frame shape.
                    var mesh = output.renderer.sharedMesh;
                    int index = output.index;
                    int count = mesh.GetBlendShapeFrameCount(index);
                    if (count == 0)
                        continue;
                    if ((start != 0 && end != 0) || mesh.GetBlendShapeFrameWeight(index, 0) <= 0)
                        return false;
                    int frame = 0;
                    while (frame < count && mesh.GetBlendShapeFrameWeight(index, frame) != (start == 0 ? end : start))
                        frame++;
                    if (frame == count)
                        return false;
                    int n = mesh.vertexCount;
                    if (positions == null || positions.Length != n)
                    {
                        positions = new Vector3[n];
                        normals = new Vector3[n];
                        tangents = new Vector3[n];
                    }
                    mesh.GetBlendShapeFrameVertices(index, frame, positions, normals, tangents);
                    for (int i = 0; i < n; i++)
                        if (!positions[i].Equals(Vector3.zero) || !normals[i].Equals(Vector3.zero) ||
                            !tangents[i].Equals(Vector3.zero))
                            return false;
                }
                return true;
            }
        }

        private Signal Read(GameObject go, Type type, string property, float start)
        {
            if (!tracks.TryGetValue((go, type, property), out var curves))
                return null;
            var result = new Signal { Start = start, Min = start, Max = start };
            foreach (var entry in curves)
            {
                if (entry.Value == null || entry.Value.length == 0)
                    continue;
                result.Curves[entry.Key] = entry.Value;
                Range(entry.Value, result);
            }
            return result.Curves.Count > 0 ? result : null;
        }

        // The y extrema of weighted Hermite segments occur at the stationary
        // points of their cubic Bezier form. Key values alone miss a pulse
        // authored with equal endpoints and non-flat tangents.
        private static void Range(AnimationCurve curve, Signal signal)
        {
            void Include(float value)
            {
                if (!SurfaceNormalField.Finite(value))
                    throw new InvalidOperationException("Invalid BlendShape animation range.");
                signal.Min = Mathf.Min(signal.Min, value);
                signal.Max = Mathf.Max(signal.Max, value);
            }
            var keys = curve.keys;
            for (int i = 0; i < keys.Length; i++)
            {
                var k = keys[i];
                Include(k.value);
                if (i == 0)
                    continue;
                var p = keys[i - 1];
                if (float.IsInfinity(p.outTangent) || float.IsInfinity(k.inTangent))
                    continue;
                double dt = (double)k.time - p.time;
                double a = p.value, d = k.value;
                double b = a + p.outTangent * dt * ((p.weightedMode & WeightedMode.Out) != 0 ? p.outWeight : 1d / 3);
                double c = d - k.inTangent * dt * ((k.weightedMode & WeightedMode.In) != 0 ? k.inWeight : 1d / 3);
                if (b >= signal.Min && b <= signal.Max && c >= signal.Min && c <= signal.Max)
                    continue;
                double u = -a + 3 * b - 3 * c + d, v = 2 * (a - 2 * b + c), w = b - a;
                void Root(double t)
                {
                    if (t <= 0 || t >= 1)
                        return;
                    double q = 1 - t;
                    Include((float)(q * q * q * a + 3 * q * q * t * b + 3 * q * t * t * c + t * t * t * d));
                }
                double det = v * v - 4 * u * w;
                if (det < 0)
                    continue;
                if (Math.Abs(u) < 1e-12)
                {
                    if (Math.Abs(v) > 1e-12)
                        Root(-w / v);
                    continue;
                }
                double r = -.5 * (v + (v < 0 ? -1 : 1) * Math.Sqrt(det));
                Root(r / u);
                if (r != 0)
                    Root(w / r);
            }
        }

        private bool IsFixed(Signal signal)
        {
            foreach (var pair in signal.Curves)
                if (nonConvex.Contains(pair.Key) || !AnimatorSwitchAnalysis.IsConstant(pair.Value, signal.Start))
                    return false;
            return true;
        }

        // Sampled endpoints can themselves be switches. Require a constant
        // value on every writer, then use the same full-weight layer proof as
        // visibility. Intermediate values, blends and timed fades stay dynamic.
        private AnimatorSwitchAnalysis.Channel BinaryPose(Pose pose)
        {
            if (binaryPoses.TryGetValue(pose, out var cached))
                return cached;
            var curves = new Dictionary<VirtualClip, AnimationCurve>();
            foreach (var pair in pose.Driver.Curves)
            {
                bool peak = AnimatorSwitchAnalysis.IsConstant(pair.Value, pose.Value);
                if (!peak && !AnimatorSwitchAnalysis.IsConstant(pair.Value, pose.Driver.Start))
                    return binaryPoses[pose] = null;
                curves.Add(pair.Key, new AnimationCurve(new Keyframe(0, peak ? 1 : 0)));
            }
            return binaryPoses[pose] = new AnimatorSwitchAnalysis.Channel(0, curves);
        }

        // Bind to the actual writer. A lower motion can drive the continuous
        // input while later full-weight hidden states suppress its output.
        // Copying this placement avoids a frame of Animator-parameter latency.
        private bool Direct(Pose pose, SMR renderer, string shape, List<Signal> controls)
        {
            var d = pose.Driver;
            // A raw additive or unnormalized input can exceed the sampled
            // range and extrapolate the final segment. Retain the clamped ramp.
            if (pose.Range != null && d.Curves.Keys.Any(nonConvex.Contains))
                return false;
            bool linear = d != null && d.Start == 0 && d.Min == 0 && pose.Value == 100 && pose.Low == 0 &&
                          pose.High == 100 && (d.Outputs.Any(o => o.renderer == renderer && o.start == 0 && o.scale == 1) ||
                          placement != null && placement.CanRetarget(d.Curves.Keys));
            string path = services.ObjectPathRemapper.GetVirtualPathForObject(renderer.gameObject);
            if (controls.Count == 0 && linear)
            {
                foreach (var pair in d.Curves)
                    pair.Key.SetFloatCurve(path, typeof(SMR), "blendShape." + shape, pair.Value);
            }
            else
            {
                if (placement == null)
                    return false;
                var gates = controls.Select(s => channels[s]);
                IReadOnlyDictionary<VirtualClip, bool> plan = null;
                if (d != null && (!linear || !placement.TryPlan(gates, out plan, d.Curves.Keys, late)))
                {
                    var binary = BinaryPose(pose);
                    if (binary == null || !placement.TryPlan(gates.Append(binary), out plan))
                        return false;
                    linear = false;
                }
                else if (d == null && !placement.TryPlan(gates, out plan))
                    return false;
                foreach (var pair in plan)
                {
                    var curve = pair.Value && linear ? d.Curves[pair.Key] :
                                new AnimationCurve(new Keyframe(0, pair.Value ? 100 : 0));
                    pair.Key.SetFloatCurve(path, typeof(SMR), "blendShape." + shape, curve);
                }
            }
            SharedTracks++;
            return true;
        }

        private string Mirror(Signal signal)
        {
            if (signal.Parameter != null)
                return signal.Parameter;
            string name;
            do
                name = "__MFD/Input/" + sequence++;
            while (controller.Parameters.ContainsKey(name) || !reserved.Add(name));
            signal.Parameter = name;
            controller.SetParameter(
                name, new AnimatorControllerParameter { name = name, type = AnimatorControllerParameterType.Float,
                                                        defaultFloat = signal.Start });
            foreach (var entry in signal.Curves)
                entry.Key.SetFloatCurve("", typeof(Animator), name, entry.Value);
            return name;
        }

        internal int Bind(Dictionary<(int mask, Pose pose), List<(SMR renderer, string shape)>> bindings)
        {
            if (controller == null || bindings.Count == 0)
                return 0;
            var output = new GeneratedBlendShapeAnimator(controller, wd, reserved);
            foreach (var pair in bindings)
            {
                var (mask, pose) = pair.Key;
                var controls = new List<Signal>();
                for (int i = 0; i < gates.Count; i++)
                    if ((mask & (1 << i)) != 0)
                        foreach (var signal in gates[i])
                            if (!controls.Contains(signal))
                                controls.Add(signal);
                bool visible = controls.All(s => s.Start > .5f);
                string[] names = null;
                foreach (var (r, shape) in pair.Value)
                {
                    r.SetBlendShapeWeight(r.sharedMesh.GetBlendShapeIndex(shape),
                                          pose.Driver == null && visible ? 100 : 0);
                    if (Direct(pose, r, shape, controls))
                        continue;
                    names ??= controls.Select(Mirror).ToArray();
                    output.Add(services.ObjectPathRemapper.GetVirtualPathForObject(r.gameObject), shape, names,
                               visible, pose.Driver == null ? null : Mirror(pose.Driver), pose.Low, pose.Value, pose.High);
                }
            }
            return output.Emit() + (late?.Emit("__MFD_Overrides") ?? 0);
        }
    }
}
