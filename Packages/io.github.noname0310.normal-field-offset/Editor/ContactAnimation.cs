using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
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

        internal sealed class Pose
        {
            internal Signal Driver;
            internal float Value, Low, High;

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
        private readonly List<List<Signal>> gates = new List<List<Signal>>();
        private readonly List<Signal> switches = new List<Signal>();
        private readonly Dictionary<(GameObject, Type, string), Dictionary<VirtualClip, AnimationCurve>> tracks =
            new Dictionary<(GameObject, Type, string), Dictionary<VirtualClip, AnimationCurve>>();
        private readonly AnimatorServicesContext services;
        private readonly VirtualAnimatorController controller;
        private readonly bool wd;
        private readonly HashSet<VirtualClip> nonConvex = new HashSet<VirtualClip>();
        private int sequence;

        internal ContactAnimation(ContactDeformation c, Transform root, SMR[] inner, SMR[] outer,
                                  AnimatorServicesContext asc, Dictionary<SMR, SMR> proxies = null,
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
                foreach (var clip in nodes.OfType<VirtualClip>().Distinct())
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
            foreach (var r in outer)
            {
                bool sync = (group == null ? c : group.Owners[r]).SyncVisibility;
                if (proxies != null)
                {
                    if (!sync || proxies[r].enabled)
                        Groups[r] = 0;
                    continue;
                }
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
            }
            if (controller == null || !c.FollowAnimatedShapes)
                return;
            var drivers = new List<Signal>();
            foreach (var r in inner.Concat(outer.Where(Groups.ContainsKey)))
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
            foreach (var d in drivers)
                foreach (float end in new[] { d.Min, d.Max })
                {
                    if (Mathf.Abs(end - d.Start) < .0001f)
                        continue;
                    float step = (end - d.Start) / samples;
                    for (int i = 1; i <= samples; i++)
                    {
                        float v = i == samples ? end : d.Start + i * step;
                        float low = step > 0 ? v - step : (i < samples ? v + step : v);
                        float high = step < 0 ? v - step : (i < samples ? v + step : v);
                        Poses.Add(new Pose { Driver = d, Value = v, Low = low, High = high });
                    }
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
            {
                if (nonConvex.Contains(pair.Key))
                    return false;
                var keys = pair.Value.keys;
                for (int i = 0; i < keys.Length; i++)
                {
                    if (keys[i].value != signal.Start)
                        return false;
                    if (i == 0)
                        continue;
                    float a = keys[i - 1].outTangent, b = keys[i].inTangent;
                    if (!float.IsInfinity(a) && !float.IsInfinity(b) && (a != 0 || b != 0))
                        return false;
                }
            }
            return true;
        }

        // When a correction is linear over the complete 0..100 channel and has
        // no garment gate, attach it to the same clips on the same renderer.
        // This preserves masking and WD coverage, and lets downstream optimizers
        // fold the matching morphs without proving anything about a proxy layer.
        private bool Direct(Pose pose, SMR renderer, string shape)
        {
            var d = pose.Driver;
            if (d == null || d.Start != 0 || d.Min != 0 || pose.Value != 100 || pose.Low != 0 || pose.High != 100 ||
                !d.Outputs.Any(o => o.renderer == renderer && o.start == 0 && o.scale == 1))
                return false;
            string path = services.ObjectPathRemapper.GetVirtualPathForObject(renderer.gameObject);
            foreach (var pair in d.Curves)
                pair.Key.SetFloatCurve(path, typeof(SMR), "blendShape." + shape, pair.Value);
            return true;
        }

        private string Mirror(Signal signal)
        {
            if (signal.Parameter != null)
                return signal.Parameter;
            string name;
            do
                name = "__MFD/Input/" + sequence++;
            while (controller.Parameters.ContainsKey(name));
            signal.Parameter = name;
            controller.SetParameter(
                name, new AnimatorControllerParameter { name = name, type = AnimatorControllerParameterType.Float,
                                                        defaultFloat = signal.Start });
            foreach (var entry in signal.Curves)
                entry.Key.SetFloatCurve("", typeof(Animator), name, entry.Value);
            return name;
        }

        internal void Bind(int group, Pose pose, List<(SMR renderer, string shape)> bindings)
        {
            if (bindings.Count == 0 || controller == null)
                return;
            if (group == 0 && pose.Driver != null)
            {
                bindings = bindings.Where(b => !Direct(pose, b.renderer, b.shape)).ToList();
                if (bindings.Count == 0)
                    return;
            }
            var controls = new List<Signal>();
            for (int i = 0; i < gates.Count; i++)
                if ((group & (1 << i)) != 0)
                    foreach (var signal in gates[i])
                        if (!controls.Contains(signal))
                            controls.Add(signal);
            bool initial = pose.Driver == null && controls.All(s => s.Start > .5f);
            foreach (var (r, shape) in bindings)
                r.SetBlendShapeWeight(r.sharedMesh.GetBlendShapeIndex(shape), initial ? 100 : 0);
            string label = bindings[0].shape;
            VirtualClip Make(float w)
            {
                var clip = VirtualClip.Create(label + (w > 0 ? " On" : " Off"));
                foreach (var (r, shape) in bindings)
                    clip.SetFloatCurve(services.ObjectPathRemapper.GetVirtualPathForObject(r.gameObject), typeof(SMR),
                                       "blendShape." + shape, AnimationCurve.Constant(0, 1 / 60f, w));
                return clip;
            }
            var off = Make(0);
            var on = Make(100);
            VirtualMotion motion = on;
            if (pose.Driver != null)
            {
                var tree = VirtualBlendTree.Create(label);
                tree.BlendType = BlendTreeType.Simple1D;
                tree.UseAutomaticThresholds = false;
                tree.BlendParameter = Mirror(pose.Driver);
                var children = ImmutableList.CreateBuilder<VirtualBlendTree.VirtualChildMotion>();
                void Add(float threshold, VirtualMotion clip) =>
                    children.Add(new VirtualBlendTree.VirtualChildMotion { Motion = clip, Threshold = threshold });
                if (pose.Low < pose.Value)
                    Add(pose.Low, off);
                Add(pose.Value, on);
                if (pose.High > pose.Value)
                    Add(pose.High, off);
                tree.Children = children.ToImmutable();
                motion = tree;
            }
            var layer = controller.AddLayer(LayerPriority.Default, label);
            layer.DefaultWeight = 1;
            var sm = layer.StateMachine;
            var active = sm.AddState("Contact", motion);
            active.WriteDefaultValues = wd;
            sm.DefaultState = active;
            if (controls.Count == 0)
                return;
            var hidden = sm.AddState("Released", off, new Vector3(0, 80, 0));
            hidden.WriteDefaultValues = wd;
            sm.DefaultState = controls.All(s => s.Start > .5f) ? active : hidden;
            VirtualStateTransition Switch(VirtualState to, IEnumerable<Signal> conditions, bool enable)
            {
                var t = VirtualStateTransition.Create();
                t.SetDestination(to);
                t.Duration = 0;
                t.ExitTime = null;
                t.Conditions = conditions
                                   .Select(s => new AnimatorCondition { parameter = Mirror(s), threshold = .5f,
                                                                        mode = enable ? AnimatorConditionMode.Greater
                                                                                      : AnimatorConditionMode.Less })
                                   .ToImmutableList();
                return t;
            }
            hidden.Transitions = ImmutableList.Create(Switch(active, controls, true));
            active.Transitions = controls.Select(s => Switch(hidden, new[] { s }, false)).ToImmutableList();
        }
    }
}
