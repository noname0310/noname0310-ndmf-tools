using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Expressions;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace Noname.AvatarTools.AnimatorOptimization
{
    internal static class UnusedParameterDeclarations
    {
        internal static void Apply(GameObject avatar, VirtualAnimatorController[] controllers,
            IEnumerable<string> preservedParameters, AnimatorOptimizationReport report)
        {
            var external = ExternalParameterAccess.Collect();
            if (external.Uncertain) return;
            var nodes = controllers.SelectMany(c => c.AllReachableNodes()).Distinct().ToArray();
            var clips = nodes.OfType<VirtualClip>().ToArray();
            // Events and opaque motion assets may access Animator parameters by name.
            if (clips.Any(c => MotionAnalysis.Source(c) == null || MotionAnalysis.Source(c).events.Length != 0)) return;
            var names = new HashSet<string>(controllers.SelectMany(c => c.Parameters.Keys), StringComparer.Ordinal);
            var externalNames = new HashSet<string>(AvatarParameterInputs.ExternalNames(avatar), StringComparer.Ordinal);
            externalNames.UnionWith(AnimatorReachability.BuiltIns);
            externalNames.UnionWith(preservedParameters ?? Array.Empty<string>());
            externalNames.UnionWith(names.Where(n => external.IsRead(n) || external.IsWritten(n)));
            externalNames.UnionWith(ExpressionMenuOptimizer.Menus(avatar.GetComponent<VRCAvatarDescriptor>()?.expressionsMenu)
                .SelectMany(m => m.controls ?? new()).SelectMany(ExpressionMenuOptimizer.Parameters));
            var local = controllers.ToDictionary(c => c, c => References(c, names));
            var used = new HashSet<string>(local.Values.SelectMany(s => s), StringComparer.Ordinal);
            var declaredConsumers = new HashSet<string>(controllers.SelectMany(c => c.Parameters.Keys.Where(local[c].Contains)), StringComparer.Ordinal);
            var defaults = new Dictionary<string, AnimatorControllerParameter>(StringComparer.Ordinal);
            var conflicting = new HashSet<string>(StringComparer.Ordinal);
            foreach (var declaration in controllers.SelectMany(c => c.Parameters.Values))
            {
                if (!defaults.TryGetValue(declaration.name, out var previous)) defaults.Add(declaration.name, declaration);
                else if (!SameDefault(previous, declaration)) conflicting.Add(declaration.name);
            }
            foreach (var controller in controllers)
                foreach (var declaration in controller.Parameters.Values.ToArray())
                {
                    string name = declaration.name;
                    if (externalNames.Contains(name) || local[controller].Contains(name)) continue;
                    // A surviving consumer retains its own declaration. Removing an unused
                    // duplicate cannot change shared initialization when every declared
                    // type and initial value agrees. Conflicting defaults remain in place.
                    if (used.Contains(name) && (!declaredConsumers.Contains(name) || conflicting.Contains(name) ||
                        declaration.type == AnimatorControllerParameterType.Trigger)) continue;
                    controller.Parameters = controller.Parameters.Remove(name);
                    report.ParameterDeclarations++;
                }
        }

        private static bool SameDefault(AnimatorControllerParameter a, AnimatorControllerParameter b) => a.type == b.type && (a.type switch
        {
            AnimatorControllerParameterType.Float => BitConverter.SingleToInt32Bits(a.defaultFloat) == BitConverter.SingleToInt32Bits(b.defaultFloat),
            AnimatorControllerParameterType.Int => a.defaultInt == b.defaultInt,
            AnimatorControllerParameterType.Bool => a.defaultBool == b.defaultBool,
            _ => false
        });

        private static HashSet<string> References(VirtualAnimatorController controller, ISet<string> names)
        {
            var nodes = controller.AllReachableNodes().ToArray();
            var clips = nodes.OfType<VirtualClip>().ToArray();
            var used = new HashSet<string>(StringComparer.Ordinal);
            // Keep opaque motions' complete local interface. Their presence does not
            // make an unused, identical declaration in another controller observable.
            if (clips.Any(c => c.IsMarkerClip)) used.UnionWith(controller.Parameters.Keys);
            foreach (var transition in nodes.OfType<VirtualTransitionBase>())
                used.UnionWith(transition.Conditions.Select(c => c.parameter));
            foreach (var state in nodes.OfType<VirtualState>())
                used.UnionWith(new[] { state.TimeParameter, state.SpeedParameter, state.CycleOffsetParameter, state.MirrorParameter });
            foreach (var tree in nodes.OfType<VirtualBlendTree>())
            {
                if (tree.BlendType == UnityEditor.Animations.BlendTreeType.Direct)
                    used.UnionWith(tree.Children.Select(c => c.DirectBlendParameter));
                else
                {
                    used.Add(tree.BlendParameter);
                    if (tree.BlendType != UnityEditor.Animations.BlendTreeType.Simple1D) used.Add(tree.BlendParameterY);
                }
            }
            foreach (var clip in clips)
                used.UnionWith(clip.GetFloatCurveBindings().Concat(clip.GetObjectCurveBindings())
                    .Where(b => b.type == typeof(Animator)).Select(b => b.propertyName));
            foreach (var behaviour in nodes.OfType<VirtualState>().SelectMany(s => s.Behaviours)
                .Concat(nodes.OfType<VirtualStateMachine>().SelectMany(s => s.Behaviours)).Where(b => b != null).Distinct())
            {
                using var serialized = new SerializedObject(behaviour);
                var property = serialized.GetIterator();
                while (property.Next(true))
                    if (property.propertyType == SerializedPropertyType.String && names.Contains(property.stringValue))
                        used.Add(property.stringValue);
            }
            return used;
        }
    }
}
