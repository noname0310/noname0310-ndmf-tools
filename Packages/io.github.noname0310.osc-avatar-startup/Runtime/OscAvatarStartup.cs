using System;
using System.Collections.Generic;
using nadena.dev.ndmf;
using UnityEngine;

namespace Noname.AvatarTools
{
    [AddComponentMenu("Noname/OSC Avatar Startup")]
    public sealed class OscAvatarStartup : MonoBehaviour, INDMFEditorOnly
    {
        [Tooltip("Send true once per avatar load. Use a dedicated Bool name without the /avatar/parameters/ prefix.")]
        public string Parameter = "OSC/Ready";

        [Min(0.1f), Tooltip("Seconds to wait after the local avatar starts evaluating its FX controller.")]
        public float DelaySeconds = 5f;

        [Tooltip("Show the wearer's startup state to other players. Otherwise they always see Ready.")]
        public bool Synced;

        [Serializable]
        public sealed class Target
        {
            public GameObject Object;
            public bool Waiting;
            public bool Ready;
            public bool TimedOut = true;
        }

        public List<Target> Targets = new();
    }
}
