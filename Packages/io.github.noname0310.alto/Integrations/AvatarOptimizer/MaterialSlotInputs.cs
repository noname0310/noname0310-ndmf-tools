using System;
using System.Collections.Generic;
using Anatawa12.AvatarOptimizer;
using Noname.AvatarTools.Build;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    [InitializeOnLoad]
    internal static class MaterialSlotInputs
    {
        private static readonly Type Tile = typeof(RemoveMeshByMask).Assembly.GetType("Anatawa12.AvatarOptimizer.RemoveMeshByUVTile");
        private static readonly Type Toon = typeof(RemoveMeshByMask).Assembly.GetType("Anatawa12.AvatarOptimizer.MergeToonLitMaterial");

        static MaterialSlotInputs() => MaterialSlotPlan.Remapping += Remap;

        private static void Remap(Renderer renderer, IReadOnlyList<int> slots)
        {
            if (renderer.TryGetComponent<RemoveMeshByMask>(out var mask)) Compact(mask, slots);
            if (Tile != null && renderer.TryGetComponent(Tile, out var tile)) Compact(tile, slots);
            if (Toon != null && renderer.TryGetComponent(Toon, out var toon)) RewriteGroups(toon, slots);
        }

        private static void Compact(Component component, IReadOnlyList<int> slots)
        {
            using var serialized = new SerializedObject(component);
            var array = RequireArray(serialized.FindProperty("materials"), component);
            // The filter only removes slots. Preserve each complete record,
            // including masks, UV tile flags, and any future per-slot fields.
            for (int i = Math.Min(array.arraySize, slots.Count) - 1; i >= 0; i--)
                if (slots[i] < 0) array.DeleteArrayElementAtIndex(i);
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void RewriteGroups(Component component, IReadOnlyList<int> slots)
        {
            using var serialized = new SerializedObject(component);
            var groups = RequireArray(serialized.FindProperty("merges"), component);
            for (int i = groups.arraySize - 1; i >= 0; i--)
            {
                var sources = RequireArray(groups.GetArrayElementAtIndex(i).FindPropertyRelative("source"), component);
                for (int j = sources.arraySize - 1; j >= 0; j--)
                {
                    var index = sources.GetArrayElementAtIndex(j).FindPropertyRelative("materialIndex");
                    if (index == null || (uint)index.intValue >= (uint)slots.Count)
                        throw new InvalidOperationException("Invalid AAO Toon Lit material slot on " + component.name + ".");
                    int output = slots[index.intValue];
                    if (output < 0) sources.DeleteArrayElementAtIndex(j);
                    else index.intValue = output;
                }
                if (sources.arraySize == 0) groups.DeleteArrayElementAtIndex(i);
            }
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        private static SerializedProperty RequireArray(SerializedProperty property, Component component) =>
            property != null && property.isArray ? property :
                throw new InvalidOperationException("Cannot remap the material slots for " + component.GetType().Name +
                    " on " + component.name + ". Check the installed Avatar Optimizer version.");
    }
}
