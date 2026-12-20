using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using nadena.dev.ndmf;
using UnityEngine;

namespace Noname.AvatarTools.Osc
{
    [ParameterProviderFor(typeof(OscAvatarStartup))]
    internal sealed class StartupParameters : IParameterProvider
    {
        private readonly OscAvatarStartup startup;

        public StartupParameters(OscAvatarStartup startup) => this.startup = startup;

        // https://creators.vrchat.com/avatars/animator-parameters/
        private static readonly HashSet<string> BuiltIns = new()
        {
            "IsLocal", "PreviewMode", "Viseme", "Voice", "GestureLeft", "GestureRight",
            "GestureLeftWeight", "GestureRightWeight", "AngularY", "VelocityX", "VelocityY",
            "VelocityZ", "VelocityMagnitude", "Upright", "Grounded", "Seated", "AFK",
            "TrackingType", "VRMode", "MuteSelf", "InStation", "Earmuffs", "IsOnFriendsList",
            "AvatarVersion", "IsAnimatorEnabled", "ScaleModified", "ScaleFactor", "ScaleFactorInverse",
            "EyeHeightAsMeters", "EyeHeightAsPercent", "UserEyeTracking", "UserFaceTracking"
        };

        internal static bool ValidName(string name) =>
            !string.IsNullOrEmpty(name) && !BuiltIns.Contains(name) &&
            Regex.IsMatch(name, @"\A[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*\z");

        internal static string ResultName(string input) => input + "/StartupState";

        internal static bool HasTargets(OscAvatarStartup component) =>
            component.enabled && component.Targets.Any(t => t?.Object != null);

        public IEnumerable<ProvidedParameter> GetSuppliedParameters(BuildContext context = null)
        {
            if (!HasTargets(startup) || !ValidName(startup.Parameter)) yield break;

            yield return new ProvidedParameter(startup.Parameter, ParameterNamespace.Animator, startup,
                OscAvatarStartupPlugin.Instance, AnimatorControllerParameterType.Bool)
                { WantSynced = false, DefaultValue = 0 };

            // Use the same wire format even if platform filtering removes some objects.
            if (startup.Synced)
                yield return new ProvidedParameter(ResultName(startup.Parameter), ParameterNamespace.Animator, startup,
                    OscAvatarStartupPlugin.Instance, AnimatorControllerParameterType.Int)
                    { WantSynced = true, NumericBitWidth = 2, DefaultValue = 0 };
        }
    }
}
