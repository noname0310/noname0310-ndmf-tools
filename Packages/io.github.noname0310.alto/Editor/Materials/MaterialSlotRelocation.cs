using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.AnimatorOptimization;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.Meshes;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    // An animated slot or a material-scoped emitter must keep a distinct
    // surface. Its slot number can move as long as every reader is relocated.
    internal sealed class MaterialSlotRelocation
    {
        private readonly List<ParticleMeshBinding> particles = new();
        private readonly List<(AvatarAnimationIndex.BindingUse Use, int Slot)> swaps = new();
        private readonly List<(AvatarAnimationIndex.BindingUse Use, EditorCurveBinding Target)> moves = new();
        internal readonly HashSet<int> Isolated = new();
        private int[] slots;
        internal bool ChangesAnimation => moves.Count != 0;
        // Set during Capture, before any destinations have been assigned.
        internal bool ChangesPrimaryMaterial { get; private set; }

        internal string Capture(MaterialOutputInputs inputs, AvatarDependencyGraph graph, Renderer renderer,
            MaterialOutputInputs.Writers writers, Mesh mesh, Material[] materials)
        {
            bool colors = mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.Color);
            if (graph.ReferenceOwners.TryGetValue(renderer, out var readers))
                foreach (var reader in readers)
                {
                    if (reader is VRCAvatarDescriptor || reader is VRCContactReceiver) continue;
                    if (!(renderer is SkinnedMeshRenderer skinned) || !(reader is ParticleSystem system) ||
                        !ParticleMeshBinding.TryCapture(system, skinned, inputs.Index, out var binding) ||
                        !colors && system.shape.useMeshColors) return "external renderer reader";
                    particles.Add(binding);
                    Isolated.Add(binding.MaterialSlot);
                }
            if (renderer is MeshRenderer && graph.ReferenceOwners.ContainsKey(renderer.GetComponent<MeshFilter>()))
                return "external mesh filter reader";
            foreach (var use in writers.Slots)
            {
                if (!inputs.Uses.Swaps.Contains(use) || use.Targets.Length != 1 || use.Objects().Count() != 1 ||
                    !ConstantMaterialSlots.TrySlot(use.Binding.propertyName, out int slot) || slot < 0 || slot >= materials.Length)
                    return "non-relocatable material-slot animation";
                swaps.Add((use, slot));
                ChangesPrimaryMaterial |= slot == 0;
                Isolated.Add(slot);
            }
            return null;
        }

        internal IEnumerable<Material> SwapMaterials => swaps.SelectMany(s => s.Use.ObjectKeys)
            .Select(k => k.value).OfType<Material>();

        internal bool Prepare(MaterialRowMesh layout, int subMeshes, int materialCount)
        {
            slots = new int[materialCount];
            for (int i = 0; i < layout.Groups.Count; i++)
                foreach (int old in layout.Groups[i].Slots) slots[old] = i;
            for (int i = subMeshes; i < materialCount; i++)
                slots[i] = layout.Groups.Count + i - subMeshes;
            foreach (var (use, slot) in swaps)
            {
                if (slots[slot] == slot) continue;
                var target = use.Binding;
                target.propertyName = MaterialFilterPass.SlotPrefix + slots[slot] + "]";
                moves.Add((use, target));
            }
            foreach (var edits in moves.GroupBy(m => m.Use.Clip))
            {
                var originals = edits.Select(e => e.Use.Binding).ToHashSet();
                var targets = new HashSet<EditorCurveBinding>();
                foreach (var edit in edits)
                    if (!targets.Add(edit.Target) ||
                        !originals.Contains(edit.Target) && edits.Key.GetObjectCurve(edit.Target) != null) return false;
            }
            return true;
        }

        internal void Apply(Renderer renderer, ISet<Object> owners)
        {
            foreach (var (use, _) in moves) use.Clip.SetObjectCurve(use.Binding, null);
            foreach (var (use, target) in moves) use.Clip.SetObjectCurve(target, use.ObjectKeys);
            foreach (var binding in particles)
            {
                if (slots[binding.MaterialSlot] == binding.MaterialSlot) continue;
                binding.Apply((SkinnedMeshRenderer)renderer, slots);
                owners.Add(binding.Particles);
            }
        }
    }
}
