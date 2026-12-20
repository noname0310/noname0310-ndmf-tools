using System.Collections.Generic;
using System.Collections.Immutable;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;

namespace Noname.AvatarTools.Osc
{
    internal static class StartupAnimator
    {
        private enum Phase { Waiting = 0, Ready = 1, TimedOut = 2 }

        internal static void Append(BuildContext context, VirtualAnimatorController fx, OscAvatarStartup startup,
            bool writeDefaults)
        {
            var paths = context.Extension<AnimatorServicesContext>().ObjectPathRemapper;
            var layer = fx.AddLayer(LayerPriority.Default, "OSC Avatar Startup - " + startup.Parameter);
            var machine = layer.StateMachine;
            var waiting = VirtualClip.Create("Waiting");
            var ready = VirtualClip.Create("Ready");
            var timeout = VirtualClip.Create("Timed Out");
            foreach (var target in startup.Targets)
            {
                if (target?.Object == null) continue;
                var path = paths.GetVirtualPathForObject(target.Object);
                // Set the spawn pose on the build copy before the FX layer first evaluates.
                target.Object.SetActive(target.Waiting);
                Bind(waiting, path, target.Waiting, startup.DelaySeconds);
                Bind(ready, path, target.Ready, 1);
                Bind(timeout, path, target.TimedOut, 1);
            }

            VirtualState State(string name, VirtualClip clip, int x, int y)
            {
                var state = machine.AddState(name, clip, new Vector3(x, y));
                state.WriteDefaultValues = writeDefaults;
                return state;
            }

            var local = Test("IsLocal", true);
            var remote = Test("IsLocal", false);
            var signal = Test(startup.Parameter, true);
            var wait = State("Waiting", waiting, 300, 0);
            var received = State("Ready", ready, 800, 0);
            var expired = State("Timed Out", timeout, 550, -100);
            machine.DefaultState = wait;

            // The signal also wins on the exact evaluation that crosses the exit time.
            // Ready is terminal for this avatar load, even if the input falls back to false.
            Link(wait, received, null, local, signal);
            Link(wait, expired, 1f, local, Test(startup.Parameter, false));
            Link(expired, received, null, signal);

            // Separate observers never run a deadline or write network parameters.
            if (!startup.Synced)
            {
                var observer = State("Remote", ready, 300, 130);
                Link(wait, observer, null, remote);
                ReturnToLocal(observer);
                return;
            }

            var result = StartupParameters.ResultName(startup.Parameter);
            Publish(received, Phase.Ready);
            Publish(expired, Phase.TimedOut);
            var observers = new[]
            {
                State("Remote Waiting", waiting, 300, 150),
                State("Remote Ready", ready, 800, 150),
                State("Remote Timed Out", timeout, 550, 250)
            };

            // A late joiner may first see any phase. Follow updates in either direction.
            for (int i = 0; i < observers.Length; i++)
            {
                var match = new AnimatorCondition { parameter = result, mode = AnimatorConditionMode.Equals, threshold = i };
                Link(wait, observers[i], null, remote, match);
                ReturnToLocal(observers[i]);
                foreach (var observer in observers)
                    if (observer != observers[i]) Link(observer, observers[i], null, remote, match);
            }

            void ReturnToLocal(VirtualState observer)
            {
                // IsLocal can be initialized after the first FX evaluation.
                Link(observer, received, null, local, signal);
                Link(observer, wait, null, local, Test(startup.Parameter, false));
            }

            void Publish(VirtualState state, Phase phase)
            {
                var driver = ScriptableObject.CreateInstance<VRCAvatarParameterDriver>();
                driver.localOnly = true;
                driver.parameters = new List<VRC_AvatarParameterDriver.Parameter>
                {
                    new() { type = VRC_AvatarParameterDriver.ChangeType.Set, name = result, value = (int)phase }
                };
                state.Behaviours = state.Behaviours.Add(driver);
                context.AssetSaver.SaveAsset(driver);
            }
        }

        private static void Bind(VirtualClip clip, string path, bool active, float length) =>
            clip.SetFloatCurve(path, typeof(GameObject), "m_IsActive", AnimationCurve.Constant(0, length, active ? 1 : 0));

        private static AnimatorCondition Test(string name, bool expected) => new()
        {
            parameter = name, mode = expected ? AnimatorConditionMode.If : AnimatorConditionMode.IfNot
        };

        private static void Link(VirtualState from, VirtualState to, float? exitTime, params AnimatorCondition[] conditions)
        {
            var transition = VirtualStateTransition.Create();
            transition.SetDestination(to);
            transition.HasFixedDuration = true;
            transition.Duration = 0;
            transition.ExitTime = exitTime;
            transition.Conditions = conditions.ToImmutableList();
            from.Transitions = from.Transitions.Add(transition);
        }
    }
}
