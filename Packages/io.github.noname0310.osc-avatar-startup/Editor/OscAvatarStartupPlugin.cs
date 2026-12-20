using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using nadena.dev.ndmf.localization;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using Object = UnityEngine.Object;
using Parameter = VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionParameters.Parameter;

[assembly: ExportsPlugin(typeof(Noname.AvatarTools.Osc.OscAvatarStartupPlugin))]
[assembly: InternalsVisibleTo("Noname.OscAvatarStartup.Tests")]

namespace Noname.AvatarTools.Osc
{
    public sealed class OscAvatarStartupPlugin : Plugin<OscAvatarStartupPlugin>
    {
        public override string QualifiedName => "io.github.noname0310.osc-avatar-startup";
        public override string DisplayName => "OSC Avatar Startup";

        private static readonly Localizer Messages = new("en", () =>
            new List<(string, Func<string, string>)> { ("en", key => key == "setup" ? "{0}" : null) });

        protected override void Configure()
        {
            InPhase(BuildPhase.Transforming)
                .AfterPlugin("nadena.dev.modular-avatar")
                .WithRequiredExtension(typeof(AnimatorServicesContext),
                    s => s.Run("Build OSC startup states", Apply));
        }

        internal static void Apply(BuildContext context)
        {
            var root = context.AvatarRootObject;
            var components = root.GetComponentsInChildren<OscAvatarStartup>(true);
            var active = components.Where(StartupParameters.HasTargets).ToArray();
            if (active.Length > 0) Build(context, active);
            foreach (var component in components) Object.DestroyImmediate(component);
        }

        private static void Build(BuildContext context, OscAvatarStartup[] active)
        {
            var services = context.Extension<AnimatorServicesContext>();
            if (!context.AvatarRootObject.TryGetComponent<VRCAvatarDescriptor>(out var avatar) ||
                !services.ControllerContext.Controllers.TryGetValue(VRCAvatarDescriptor.AnimLayerType.FX, out var fx))
            {
                ErrorReport.ReportError(Messages, ErrorSeverity.Error, "setup",
                    "OSC Avatar Startup requires a VRChat avatar with an FX playable layer.", active[0]);
                return;
            }

            // Preserve the SDK's default expressions when the avatar has no customized asset.
            var template = avatar.expressionParameters;
            if (template == null) template = SdkAsset<VRCExpressionParameters>("03a6d797deb62f0429471c4e17ea99a7");
            var parameters = new List<Parameter>(template?.parameters ?? Array.Empty<Parameter>());
            var names = new HashSet<string>(parameters.Select(p => p.name), StringComparer.Ordinal);
            var targets = new HashSet<GameObject>();
            var additions = new List<ProvidedParameter>();
            var fxParameters = fx.Parameters;
            names.UnionWith(fxParameters.Keys);

            if (fxParameters.TryGetValue("IsLocal", out var identity) && identity.type != AnimatorControllerParameterType.Bool)
            {
                ErrorReport.ReportError(Messages, ErrorSeverity.Error, "setup",
                    "The FX parameter IsLocal must be a Bool.", active[0]);
                return;
            }

            // Validate all components before changing any target or controller.
            foreach (var startup in active)
            {
                string error = Validate(startup, context.AvatarRootTransform, services, targets);
                if (error != null)
                {
                    ErrorReport.ReportError(Messages, ErrorSeverity.Error, "setup", error, startup);
                    return;
                }

                foreach (var p in new StartupParameters(startup).GetSuppliedParameters(context))
                {
                    if (!names.Add(p.OriginalName))
                    {
                        ErrorReport.ReportError(Messages, ErrorSeverity.Error, "setup",
                            $"Parameter '{p.OriginalName}' is already in use. Give each OSC Avatar Startup a dedicated signal name.", startup);
                        return;
                    }
                    additions.Add(p);
                }
            }

            var expressions = template != null ? Object.Instantiate(template) : ScriptableObject.CreateInstance<VRCExpressionParameters>();
            if (identity == null) fx.SetParameter("IsLocal", new AnimatorControllerParameter
                { name = "IsLocal", type = AnimatorControllerParameterType.Bool });
            foreach (var p in additions)
            {
                fx.SetParameter(p.OriginalName, new AnimatorControllerParameter
                    { name = p.OriginalName, type = p.ParameterType.Value });
                parameters.Add(new Parameter
                {
                    name = p.OriginalName, saved = false, defaultValue = 0, networkSynced = p.WantSynced,
                    valueType = p.ParameterType == AnimatorControllerParameterType.Bool
                        ? VRCExpressionParameters.ValueType.Bool : VRCExpressionParameters.ValueType.Int,
                    bitWidth = (byte)(p.NumericBitWidth ?? 8)
                });
            }

            expressions.parameters = parameters.ToArray();
            expressions.isEmpty = false;
            expressions.name = "OSC Avatar Startup Parameters";
            context.AssetSaver.SaveAsset(expressions);
            avatar.expressionParameters = expressions;
            if (!avatar.customExpressions && avatar.expressionsMenu == null)
                avatar.expressionsMenu = SdkAsset<VRCExpressionsMenu>("024fb8ef5b3988c46b446863c92f4522");
            avatar.customExpressions = true;

            // Keep all-WD-On controllers consistent. Every startup clip writes every target explicitly.
            bool writeDefaults = fx.Layers.Where(l => l.StateMachine != null)
                .SelectMany(l => l.StateMachine.AllStates()).All(s => s.WriteDefaultValues);
            foreach (var startup in active) StartupAnimator.Append(context, fx, startup, writeDefaults);
        }

        private static T SdkAsset<T>(string guid) where T : Object =>
            AssetDatabase.LoadAssetAtPath<T>(AssetDatabase.GUIDToAssetPath(guid));

        internal static string Validate(OscAvatarStartup startup, Transform root,
            AnimatorServicesContext services, HashSet<GameObject> targets)
        {
            if (!StartupParameters.ValidName(startup.Parameter))
                return "Choose a custom OSC parameter name using letters, numbers, slashes, periods, underscores or hyphens.";
            if (!float.IsFinite(startup.DelaySeconds) || startup.DelaySeconds < 0.1f)
                return "The startup delay must be at least 0.1 seconds.";

            foreach (var row in startup.Targets)
            {
                var target = row?.Object;
                if (target == null) continue;
                if (target.transform == root || !target.transform.IsChildOf(root))
                    return $"'{target.name}' must be a child of this avatar.";
                if (!targets.Add(target))
                    return $"'{target.name}' has more than one startup rule. Keep one row per object.";
                for (var node = target.transform; node != root; node = node.parent)
                    if (string.IsNullOrEmpty(node.name) || node.name.Contains("/") ||
                        node.parent.Cast<Transform>().Any(t => t != node && t.name == node.name))
                        return $"'{target.name}' has an ambiguous animation path. Give '{node.name}' a unique name without slashes.";

                foreach (var path in services.ObjectPathRemapper.GetAllPathsForObject(target))
                    foreach (var clip in services.AnimationIndex.GetClipsForObjectPath(path))
                        if (clip.GetFloatCurveBindings().Any(b => b.path == path && b.type == typeof(GameObject) &&
                                                                  b.propertyName == "m_IsActive"))
                            return $"'{target.name}' is already toggled by '{clip.Name}'. Apply the startup rule to a separate parent object.";
            }
            return null;
        }
    }
}
