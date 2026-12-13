using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // A finished numerical solution has no dependency on a Renderer, Animator,
    // pressure multipliers or surface graph. Arrays are read-only after publishing.
    internal readonly struct ContactMotion
    {
        internal readonly Vector3[] Delta;
        internal readonly float MaxError, UnavoidableError;

        internal ContactMotion(ContactSolution value)
        {
            Delta = value.Delta;
            MaxError = value.MaxError;
            UnavoidableError = value.UnavoidableError;
        }
    }

    internal sealed class ContactMotions
    {
        internal readonly ContactMotion[] Bodies;
        internal readonly Vector3[][] Releases;
        internal readonly float GapError;
        internal readonly long Bytes;

        internal ContactMotions(ContactSolution[] bodies, Vector3[][] releases, float gapError)
        {
            Bodies = new ContactMotion[bodies.Length];
            Releases = releases;
            GapError = gapError;
            Bytes = 256L + 48L * (bodies.Length + releases.Length);
            for (int i = 0; i < bodies.Length; i++)
                if (bodies[i] != null)
                {
                    Bodies[i] = new ContactMotion(bodies[i]);
                    Bytes += 12L * bodies[i].Delta.Length;
                }
            foreach (var motion in releases)
                if (motion != null)
                    Bytes += 12L * motion.Length;
        }
    }

    // Main-thread editor cache. Domain reload discards all results, including
    // those produced by an earlier solver. No Unity objects are kept alive.
    internal sealed class ContactSolveCache
    {
        internal static readonly ContactSolveCache Shared = new(192L * 1024 * 1024);
        private readonly long budget;
        private long used;
        private readonly LinkedList<Hash128> recent = new();
        private readonly Dictionary<Hash128, (LinkedListNode<Hash128> node, ContactMotions value)> entries = new();

        internal ContactSolveCache(long bytes) => budget = bytes;

        internal bool TryGet(Hash128 key, out ContactMotions motion)
        {
            motion = null;
            if (!entries.TryGetValue(key, out var entry))
                return false;
            recent.Remove(entry.node);
            recent.AddLast(entry.node);
            motion = entry.value;
            return true;
        }

        internal void Store(Hash128 key, ContactMotions motion)
        {
            if (motion.Bytes > budget || entries.ContainsKey(key))
                return;
            while (used + motion.Bytes > budget || recent.Count >= 2048)
            {
                var first = recent.First.Value;
                used -= entries[first].value.Bytes;
                entries.Remove(first);
                recent.RemoveFirst();
            }
            used += motion.Bytes;
            entries.Add(key, (recent.AddLast(key), motion));
        }
    }
}
