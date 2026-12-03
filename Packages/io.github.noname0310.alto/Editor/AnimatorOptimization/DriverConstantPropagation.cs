using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDKBase;
using Operation = VRC.SDKBase.VRC_AvatarParameterDriver.Parameter;
using Change = VRC.SDKBase.VRC_AvatarParameterDriver.ChangeType;

namespace Noname.AvatarTools.AnimatorOptimization
{
    // A must analysis of values at Driver reads, separate from reachability's
    // lifetime value unions. Unknown facts are absent; unreachable states have
    // no environment. Joins only retain bit-identical values on every path.
    internal sealed class DriverConstantPropagation
    {
        private readonly Dictionary<string, AnimatorControllerParameterType> types = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<AnimatorControllerParameterType>> destinationTypes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, float> defaults = new(StringComparer.Ordinal);
        private readonly HashSet<string> blocked = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<VirtualLayer>> writers = new(StringComparer.Ordinal);
        private readonly Dictionary<VirtualLayer, int> layerOwners = new();
        private readonly Dictionary<VRC_AvatarParameterDriver, List<VirtualAnimatorController>> owners = new();
        private readonly Dictionary<VRC_AvatarParameterDriver, bool> valid = new();
        private readonly Dictionary<VRC_AvatarParameterDriver, Dictionary<int, float>> proposals = new();
        private Dictionary<string, float> globals;
        private ParameterDriverStorage storage;

        internal static int Apply(GameObject avatar, VirtualAnimatorController[] controllers,
            IEnumerable<string> preserved = null, IDictionary<object, VirtualAnimatorController> entries = null)
        {
            using var cost = AnalysisCost.Measure("Driver constant propagation");
            var pass = new DriverConstantPropagation();
            if (!pass.Collect(avatar, controllers, preserved)) return 0;
            if (!pass.owners.Keys.Any(d => d.parameters.Any(p => p.type == Change.Copy))) return 0;
            pass.FindInvariants();
            var contexts = AnimatorInstanceContexts.Analyze(avatar, controllers, entries);
            foreach (var controller in controllers.Distinct())
            foreach (var layer in controller.Layers)
            {
                bool owned = entries == null
                    ? avatar.GetComponentsInChildren<Animator>(true).All(a => a.gameObject == avatar)
                    : entries.Any(e => e.Value == controller) && entries.Where(e => e.Value == controller).All(e =>
                        e.Key is VRC.SDK3.Avatars.Components.VRCAvatarDescriptor.AnimLayerType ||
                        e.Key is Animator a && a != null && a.gameObject == avatar);
                if (owned && pass.FlowGraph(controller, layer))
                {
                    if (contexts == null) pass.Flow(layer, null);
                    else foreach (var context in contexts) pass.Flow(layer, context);
                }
                else
                {
                    // Nested, synchronized, interrupted or custom-owned machines still
                    // benefit from lifetime invariants and ordered operations in a callback.
                    foreach (var driver in Behaviours(layer).OfType<VRC_AvatarParameterDriver>())
                        pass.Transfer(driver, pass.globals, null, true);
                }
            }
            int count = 0;
            foreach (var pair in pass.proposals)
            foreach (var replacement in pair.Value)
            {
                var operation = pair.Key.parameters[replacement.Key];
                if (operation.type != Change.Copy) continue;
                // Publish a fresh operation; shared authored operation objects and cached
                // SDK parameter handles must not leak into the rewritten callback.
                pair.Key.parameters[replacement.Key] = new Operation {
                    type = Change.Set, name = operation.name, value = replacement.Value
                };
                count++;
            }
            return count;
        }

        private static IEnumerable<StateMachineBehaviour> Behaviours(VirtualLayer layer)
        {
            foreach (var node in layer.AllReachableNodes())
            {
                if (node is VirtualState state) foreach (var behaviour in state.Behaviours) yield return behaviour;
                if (node is VirtualStateMachine machine) foreach (var behaviour in machine.Behaviours) yield return behaviour;
            }
        }

        private bool Collect(GameObject avatar, VirtualAnimatorController[] controllers, IEnumerable<string> preserved)
        {
            // An opaque behaviour can write parameters from Awake/OnEnable even
            // when its state is unreachable. No private-storage invariant is
            // established until every callback's parameter effects are known.
            if (!UnreachableBindingCoverage.HasKnownBehaviourEffects(controllers)) return false;
            storage = ParameterDriverStorage.Capture(avatar);
            var external = ExternalParameterAccess.Collect();
            if (external.Uncertain) return false;
            blocked.UnionWith(AvatarParameterInputs.ExternalNames(avatar));
            blocked.UnionWith(AnimatorReachability.BuiltIns);
            if (preserved != null) blocked.UnionWith(preserved);
            foreach (var controller in controllers.Distinct())
            {
                foreach (var pair in controller.Parameters)
                {
                    var p = pair.Value;
                    if (!destinationTypes.TryGetValue(pair.Key, out var declarations))
                        destinationTypes.Add(pair.Key, declarations = new());
                    declarations.Add(p.type);
                    float initial = p.type == AnimatorControllerParameterType.Bool ? (p.defaultBool ? 1 : 0) :
                        p.type == AnimatorControllerParameterType.Int ? p.defaultInt : p.defaultFloat;
                    if (external.IsWritten(pair.Key) || !ParameterDriverDataflow.ValidValue(p.type, initial) ||
                        p.type == AnimatorControllerParameterType.Int && (double)initial != p.defaultInt ||
                        types.TryGetValue(pair.Key, out var oldType) && oldType != p.type ||
                        defaults.TryGetValue(pair.Key, out float old) && !Same(old, initial)) blocked.Add(pair.Key);
                    types[pair.Key] = p.type;
                    defaults[pair.Key] = initial;
                }
                foreach (var layer in controller.Layers)
                {
                    layerOwners.TryGetValue(layer, out int ownerCount);
                    layerOwners[layer] = ownerCount + 1;
                    foreach (var clip in layer.AllReachableNodes().OfType<VirtualClip>())
                    {
                        // An opaque clip or controller replacement can introduce unindexed writes.
                        var source = MotionAnalysis.Source(clip);
                        if (source == null || source.events.Length != 0 ||
                            clip.GetObjectCurveBindings().Any(b => b.type == typeof(Animator))) return false;
                        if (clip.IsMarkerClip) blocked.UnionWith(controller.Parameters.Keys);
                        foreach (var binding in clip.GetFloatCurveBindings())
                            if (binding.type == typeof(Animator)) blocked.Add(binding.propertyName);
                    }
                    foreach (var driver in Behaviours(layer).OfType<VRC_AvatarParameterDriver>())
                    {
                        if (!owners.TryGetValue(driver, out var list)) owners.Add(driver, list = new());
                        if (!list.Contains(controller)) list.Add(controller);
                        if (driver.parameters == null) return false;
                        foreach (var operation in driver.parameters)
                        {
                            if (operation == null || string.IsNullOrEmpty(operation.name)) return false;
                            if (!writers.TryGetValue(operation.name, out var sites)) writers.Add(operation.name, sites = new());
                            sites.Add(layer);
                        }
                    }
                }
            }
            foreach (var pair in owners)
            {
                bool verified = pair.Key.parameters.All(p => ParameterDriverDataflow.Valid(p, pair.Value));
                valid.Add(pair.Key, verified);
                if (!verified) foreach (var operation in pair.Key.parameters) blocked.Add(operation.name);
            }
            foreach (string name in blocked) defaults.Remove(name);
            return true;
        }

        private void FindInvariants()
        {
            globals = new(defaults, StringComparer.Ordinal);
            // Start with defaults and monotonically eliminate candidates when any possible
            // intermediate write differs. This also handles Copy cycles without inventing
            // an initial value. Unreachable writes are intentionally included here.
            bool changed;
            do
            {
                changed = false;
                var rejected = new HashSet<string>(StringComparer.Ordinal);
                foreach (var driver in owners.Keys)
                    Transfer(driver, globals, (name, value) => {
                        if (globals.TryGetValue(name, out float initial) &&
                            (!value.HasValue || !Same(initial, value.Value))) rejected.Add(name);
                    }, false);
                foreach (string name in rejected) changed |= globals.Remove(name);
            } while (changed);
        }

        private Dictionary<string, float> Transfer(VRC_AvatarParameterDriver driver, Dictionary<string, float> input,
            Action<string, float?> write, bool observe)
        {
            var current = new Dictionary<string, float>(input, StringComparer.Ordinal);
            var replacements = observe ? new Dictionary<int, float>() : null;
            for (int i = 0; i < driver.parameters.Count; i++)
            {
                var operation = driver.parameters[i];
                float? value = null;
                if (valid[driver])
                {
                    if (operation.type == Change.Set) value = operation.value;
                    else if (operation.type == Change.Copy && !operation.convertRange &&
                        current.TryGetValue(operation.source, out float source) &&
                        types.TryGetValue(operation.name, out var type) && ParameterDriverDataflow.ValidValue(type, source))
                    {
                        value = source;
                        // A Driver can write the same name in another playable with a
                        // different native type. Every store must accept the rewrite;
                        // the last visited declaration is not a runtime type guarantee.
                        if (observe && destinationTypes[operation.name].All(destination =>
                            storage.CanReplaceCopyWithSet(operation.name, destination, source)) &&
                            ParameterDriverDataflow.ValidSet(owners[driver],
                            new Operation { type = Change.Set, name = operation.name, value = source })) replacements.Add(i, source);
                    }
                }
                // Bool/Int storage has no signed zero. Do not propagate a float's
                // negative-zero bit pattern through a different native storage type.
                if (value == 0 && types.TryGetValue(operation.name, out var storedType) &&
                    storedType != AnimatorControllerParameterType.Float) value = 0;
                write?.Invoke(operation.name, value);
                if (value.HasValue && !blocked.Contains(operation.name)) current[operation.name] = value.Value;
                else current.Remove(operation.name);
            }
            if (observe)
            {
                if (!proposals.TryGetValue(driver, out var previous)) proposals.Add(driver, replacements);
                else foreach (int index in previous.Keys.ToArray())
                    if (!replacements.TryGetValue(index, out float value) || !Same(value, previous[index])) previous.Remove(index);
            }
            return current;
        }

        private bool FlowGraph(VirtualAnimatorController controller, VirtualLayer layer)
        {
            var machine = layer.StateMachine;
            if (machine == null || machine.DefaultState == null || layerOwners[layer] != 1 || layer.SyncedLayerIndex >= 0 ||
                controller.Layers.Any(l => l.SyncedLayerIndex == layer.VirtualLayerIndex) ||
                machine.StateMachines.Count != 0 || machine.Behaviours.Count != 0 ||
                machine.AnyStateTransitions.Count != 0 || machine.StateMachineTransitions.Count != 0) return false;
            var states = new HashSet<VirtualState>(machine.States.Select(s => s.State));
            if (!states.Contains(machine.DefaultState)) return false;
            foreach (var state in states)
            {
                // Callback ordering between behaviours is not assumed. Likewise, no
                // facts cross blending/interruption boundaries whose entry ordering is unknown.
                if (state == null || state.Behaviours.Count > 1 || state.Behaviours.Any(b =>
                    b is not VRC_AvatarParameterDriver d || !valid[d])) return false;
                foreach (var transition in state.Transitions)
                    if (transition.IsExit || transition.DestinationStateMachine != null ||
                        !states.Contains(transition.DestinationState) || transition.Duration != 0 ||
                        transition.InterruptionSource != TransitionInterruptionSource.None) return false;
            }
            return machine.EntryTransitions.All(t => !t.IsExit && t.DestinationStateMachine == null && states.Contains(t.DestinationState));
        }

        private void Flow(VirtualLayer layer, AnimatorInstanceContexts.Context context)
        {
            var eligible = new HashSet<string>(defaults.Keys.Where(name =>
                !writers.TryGetValue(name, out var sites) || sites.Count == 1 && sites.Contains(layer) && layerOwners[layer] == 1), StringComparer.Ordinal);
            var initial = new Dictionary<string, float>(globals, StringComparer.Ordinal);
            foreach (string name in eligible) initial[name] = defaults[name];
            var incoming = new Dictionary<VirtualState, Dictionary<string, float>>();
            var queue = new Queue<VirtualState>();
            var queued = new HashSet<VirtualState>();
            void Offer(VirtualState state, Dictionary<string, float> facts)
            {
                if (context != null && !context.IsReachable(state)) return;
                bool changed;
                if (!incoming.TryGetValue(state, out var previous)) { incoming.Add(state, new(facts, StringComparer.Ordinal)); changed = true; }
                else changed = Intersect(previous, facts);
                if (changed && queued.Add(state)) queue.Enqueue(state);
            }
            bool Takes(VirtualTransitionBase t) => !t.Mute && (context == null || context.CanTake(t));
            Offer(layer.StateMachine.DefaultState, initial);
            foreach (var t in layer.StateMachine.EntryTransitions) if (Takes(t)) Offer(t.DestinationState, initial);
            while (queue.Count != 0)
            {
                var state = queue.Dequeue(); queued.Remove(state);
                var output = Evaluate(state, incoming[state], false);
                foreach (var transition in state.Transitions)
                    if (Takes(transition)) Offer(transition.DestinationState, output);
            }
            // Only publish proofs after the must fixed point. Intermediate visits can be
            // optimistic before a back edge or second predecessor has been discovered.
            foreach (var pair in incoming) Evaluate(pair.Key, pair.Value, true);

            Dictionary<string, float> Evaluate(VirtualState state, Dictionary<string, float> input, bool observe)
            {
                var driver = state.Behaviours.FirstOrDefault() as VRC_AvatarParameterDriver;
                if (driver == null || context != null && !context.Executes(driver)) return input;
                var output = Transfer(driver, input, null, observe);
                if (driver.localOnly && (context == null || context.OtherBehaviours.Contains(driver))) Intersect(output, input);
                foreach (string name in output.Keys.ToArray())
                    if (!eligible.Contains(name) && !globals.ContainsKey(name)) output.Remove(name);
                return output;
            }
        }

        private static bool Same(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
        private static bool Intersect(Dictionary<string, float> target, Dictionary<string, float> other)
        {
            bool changed = false;
            foreach (string name in target.Keys.ToArray())
                if (!other.TryGetValue(name, out float value) || !Same(target[name], value)) changed |= target.Remove(name);
            return changed;
        }
    }
}
