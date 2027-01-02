using System;
using System.Collections.Generic;
using nadena.dev.ndmf.preview;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Capture pivots on the editor thread. Chain membership is reconstructed
    // from the skin's resolved palette, not the name or order of a bone.
    internal sealed class MotionJoints
    {
        internal const float DefaultAngle = 30;
        private readonly Transform root;
        private readonly ContactBoneField correspondence;
        private readonly PreviewObservations observations;
        private readonly Dictionary<Transform, int> slots = new();
        private readonly List<Hinge> hinges = new();

        internal int Count => hinges.Count;
        internal Hinge this[int slot] => hinges[slot];

        internal readonly struct Hinge
        {
            private readonly Vector3 pivot;
            private readonly float sine, bend;
            internal readonly bool Descendants;

            internal Hinge(Vector3 origin, float degrees, bool descendants)
            {
                pivot = origin;
                sine = Mathf.Sin(Mathf.Deg2Rad * degrees);
                bend = 1 - Mathf.Cos(Mathf.Deg2Rad * degrees);
                Descendants = descendants;
            }

            // Normal component of a small rotation about this pivot, including
            // the second order chord term. Allow for translation under a press
            // even where the normal passes through the pivot. This is a motion
            // estimate, not an attempt to run the platform's physics solver.
            internal float Travel(Vector3 point, Vector3 normal)
            {
                var radius = point - pivot;
                float turn = Vector3.Cross(radius, normal).magnitude * sine + radius.magnitude * bend;
                return Mathf.Min(.05f, Mathf.Max(.03f * sine, turn));
            }
        }

        internal MotionJoints(Transform root, ContactBoneField correspondence,
                              List<BoneInfluence> soft, ComputeContext context)
        {
            this.root = root;
            this.correspondence = correspondence;
            if (context != null) observations = new PreviewObservations(context);
            AddConstraints(context);
            if (soft == null) return;
            foreach (var item in soft)
                if (item?.Bone != null && item.Strength > 0)
                    Add(item.Bone, DefaultAngle * Mathf.Clamp01(item.Strength), item.IncludeChildren);
        }

        // Constraint hosts and driven transforms need not coincide. In
        // particular a physics chain may drive a completely separate rig.
        // Only the driven transform enters the skin response, not the host.
        private void AddConstraints(ComputeContext context)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var type = assembly.GetType("VRC.Dynamics.VRCConstraintBase");
                if (type == null) continue;
                var target = type.GetField("TargetTransform");
                if (target == null) break;
                var components = context == null ? root.GetComponentsInChildren(type, true)
                    : context.GetComponentsInChildren(root.gameObject, type, true);
                foreach (var component in components)
                {
                    context?.Observe(component);
                    if (NormalFieldOffsetPlugin.IsEditorOnly(component.transform)) continue;
                    var joint = target.GetValue(component) as Transform;
                    Add(joint != null ? joint : component.transform, DefaultAngle);
                }
                break;
            }
            var native = typeof(UnityEngine.Animations.IConstraint);
            var nativeConstraints = context == null ? root.GetComponentsInChildren(native, true)
                : context.GetComponentsInChildren(root.gameObject, native, true);
            foreach (var component in nativeConstraints)
                if (!NormalFieldOffsetPlugin.IsEditorOnly(component.transform)) Add(component.transform, DefaultAngle);
        }

        internal void Add(Transform joint, float degrees, bool descendants = true)
        {
            if (!(degrees > 0)) return;
            joint = correspondence.Resolve(joint) ?? joint;
            if (joint == null || joint == root || !joint.IsChildOf(root)) return;
            observations?.Transform(joint);
            if (slots.TryGetValue(joint, out int id))
            {
                if (descendants) hinges[id] = new Hinge(joint.position, degrees, true);
                return;
            }
            slots.Add(joint, hinges.Count);
            hinges.Add(new Hinge(joint.position, degrees, descendants));
        }

        // Flatten the chain once per palette. Both a simulated bone and a
        // static child bound to it follow every participating ancestor.
        internal sealed class Field
        {
            internal struct Entry
            {
                internal int Joint;
                internal float Original, Fitted;
            }

            internal readonly int[] Start;
            internal readonly Entry[] Rows;
            internal readonly bool[] Present;
            internal bool Moving(int v) => Start[v] != Start[v + 1];

            internal bool Overlaps(Field other)
            {
                for (int i = 0; i < Present.Length; i++)
                    if (Present[i] && other.Present[i]) return true;
                return false;
            }

            internal Field(MotionJoints rig, ContactSkin skin, int vertices)
            {
                var chain = new List<int>[skin.PaletteCount];
                Present = new bool[rig.Count];
                Start = new int[vertices + 1];
                for (int i = 0; i < chain.Length; i++)
                {
                    var bone = skin.Joint(i);
                    for (var t = bone; t != null && t != rig.root; t = t.parent)
                        if (rig.slots.TryGetValue(t, out var j) && (t == bone || rig[j].Descendants))
                            (chain[i] ??= new List<int>()).Add(j);
                }
                var data = new List<Entry>();
                for (int v = 0; v < vertices; v++)
                {
                    Collect(v, true);
                    Collect(v, false);
                    Start[v + 1] = data.Count;
                }
                Rows = data.ToArray();

                void Collect(int v, bool original)
                {
                    foreach (var w in skin.Weights(v, original))
                    {
                        if ((uint)w.boneIndex >= chain.Length || chain[w.boneIndex] == null || !(w.weight > 0))
                            continue;
                        foreach (var id in chain[w.boneIndex])
                        {
                            int k = Start[v];
                            while (k < data.Count && data[k].Joint != id) k++;
                            if (k == data.Count) data.Add(new Entry { Joint = id });
                            var entry = data[k];
                            if (original) entry.Original += w.weight;
                            else entry.Fitted += w.weight;
                            data[k] = entry;
                            Present[id] = true;
                        }
                    }
                }
            }
        }
    }
}
