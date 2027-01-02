using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.runtime;
using UnityEditor;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    internal static class DeformerFields
    {
        internal static void Draw(SerializedProperty p, string label = null, string hint = null)
        {
            var title = new GUIContent(label ?? p.displayName, hint ?? p.tooltip);
            if (p.isArray)
            {
                EditorGUILayout.PropertyField(p, title, true);
                return;
            }
            float old = EditorGUIUtility.labelWidth;
            try
            {
                float available = EditorGUIUtility.currentViewWidth - 48;
                float required = EditorStyles.label.CalcSize(title).x + 6 + 15 * EditorGUI.indentLevel;
                float control = p.propertyType == SerializedPropertyType.Boolean ? 22 : 105;
                if (required + control > available)
                {
                    EditorGUILayout.LabelField(title, EditorStyles.wordWrappedLabel);
                    EditorGUILayout.PropertyField(p, GUIContent.none, true);
                }
                else
                {
                    EditorGUIUtility.labelWidth = Mathf.Max(required, Mathf.Min(available - control, Mathf.Max(old, 165)));
                    EditorGUILayout.PropertyField(p, title, true);
                }
            }
            finally
            {
                EditorGUIUtility.labelWidth = old;
            }
        }
    }

    [CustomEditor(typeof(ContactDeformation))]
    internal sealed class ContactEditor : UnityEditor.Editor
    {
        private readonly HashSet<string> open = new HashSet<string>();
        private readonly BoundaryPicker picker = new BoundaryPicker();
        private readonly ContactRangeControl range = new ContactRangeControl();
        private readonly MeshResponseControl slider = new MeshResponseControl();
        private SerializedProperty P(string name) => serializedObject.FindProperty(name);

        private void Field(string name, string label = null, string hint = null)
        {
            if (name == "VolumeRecovery" || name == "Tension" || name == "FitStrength")
                range.Slider(P(name), label, hint);
            else
                DeformerFields.Draw(P(name), label, hint);
        }

        private bool Section(string title)
        {
            EditorGUILayout.Space(3);
            bool show = EditorGUILayout.Foldout(open.Contains(title), title, true, EditorStyles.foldoutHeader);
            if (show)
                open.Add(title);
            else
                open.Remove(title);
            return show;
        }

        private void Meshes(SerializedProperty list, string label, bool weighted = false, int layer = -1)
        {
            var overrides = weighted ? P(nameof(ContactDeformation.OuterMeshWeights)) : null;
            var layerData = layer < 0 ? null : P(nameof(ContactDeformation.AdditionalLayers)).GetArrayElementAtIndex(layer);
            var settings = overrides ?? layerData?.FindPropertyRelative(nameof(ContactLayer.MeshSettings)) ??
                           P(nameof(ContactDeformation.InnerMeshSettings));
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                if (layer >= 0)
                {
                    var groups = P(nameof(ContactDeformation.AdditionalLayers));
                    int destination = layer;
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        EditorGUILayout.LabelField(label, EditorStyles.boldLabel, GUILayout.MinWidth(60));
                        using (new EditorGUI.DisabledScope(layer == 0))
                            if (GUILayout.Button(new GUIContent("↑", "Move toward the body"), EditorStyles.miniButtonLeft, GUILayout.Width(26)))
                                destination--;
                        using (new EditorGUI.DisabledScope(layer + 1 == groups.arraySize))
                            if (GUILayout.Button(new GUIContent("↓", "Move toward the outer garment"), EditorStyles.miniButtonMid, GUILayout.Width(26)))
                                destination++;
                        if (GUILayout.Button("Remove", EditorStyles.miniButtonRight, GUILayout.Width(56)))
                            destination = -1;
                    }
                    if (destination != layer)
                    {
                        if (destination < 0)
                            groups.DeleteArrayElementAtIndex(layer);
                        else
                            groups.MoveArrayElement(layer, destination);
                        serializedObject.ApplyModifiedProperties();
                        GUIUtility.ExitGUI();
                        return;
                    }
                }
                else
                    EditorGUILayout.LabelField(label, EditorStyles.boldLabel);
                bool edited = false;
                for (int i = 0; i < list.arraySize; i++)
                {
                    var item = list.GetArrayElementAtIndex(i);
                    var row = EditorGUILayout.GetControlRect(false);
                    var remove = new Rect(row.xMax - 24, row.y, 24, row.height);
                    var reference = row;
                    reference.xMax = remove.xMin - 4;
                    LayerMeshControl.Foldout(row, item, settings, weighted);
                    reference.xMin += 25;
                    EditorGUI.BeginChangeCheck();
                    EditorGUI.PropertyField(reference, item, GUIContent.none);
                    edited |= EditorGUI.EndChangeCheck();
                    if (GUI.Button(remove, "−"))
                    {
                        item.objectReferenceValue = null;
                        list.DeleteArrayElementAtIndex(i--);
                        edited = true;
                    }
                    else if (item.isExpanded && item.objectReferenceValue != null)
                    {
                        using (new EditorGUI.IndentLevelScope())
                        {
                            if (weighted)
                            {
                                var mesh = item.objectReferenceValue as SMR;
                                if (slider.Draw(settings, mesh, MeshResponseControl.Kind.Outer, out float weight))
                                    MeshResponseControl.SetWeight(settings, mesh, weight);
                            }
                            else
                                LayerMeshControl.Draw(item, settings, slider,
                                    layerData?.FindPropertyRelative(nameof(ContactLayer.Attachment)).floatValue,
                                    layerData?.FindPropertyRelative(nameof(ContactLayer.ApplyPressure)).boolValue == true);
                            LayerMeshControl.DrawFollowers(settings, item.objectReferenceValue as SMR, weighted,
                                layerData?.FindPropertyRelative(nameof(ContactLayer.Attachment)).floatValue ?? 1);
                        }
                    }
                }
                if (edited)
                    LayerMeshControl.Prune(settings, list);
                var rect = GUILayoutUtility.GetRect(0, 26, GUILayout.ExpandWidth(true));
                if (GUI.Button(rect, "+   Add mesh or drop a hierarchy here", EditorStyles.miniButton))
                {
                    list.arraySize++;
                    list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = null;
                }
                if (layer >= 0)
                {
                    EditorGUILayout.PropertyField(layerData.FindPropertyRelative(nameof(ContactLayer.ApplyPressure)),
                        new GUIContent("Apply Pressure", "Fit this layer to the surfaces beneath it, even when " +
                            "nothing covers it. Expand a mesh to adjust its Pressure Weight. Leave off for a passive lining."));
                    range.Slider(layerData.FindPropertyRelative(nameof(ContactLayer.Attachment)), "Attachment",
                        "How closely this layer follows the surface beneath it. Zero still enforces the minimum gap.");
                }
                var e = Event.current;
                if (!rect.Contains(e.mousePosition) ||
                    e.type != EventType.DragUpdated && e.type != EventType.DragPerform)
                    return;
                DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
                if (e.type == EventType.DragPerform)
                {
                    DragAndDrop.AcceptDrag();
                    foreach (var o in DragAndDrop.objectReferences)
                    {
                        var obj = o is Component component ? component.gameObject : o as GameObject;
                        if (obj == null)
                            continue;
                        foreach (var r in obj.GetComponentsInChildren<SMR>(true))
                        {
                            if (r.sharedMesh == null)
                                continue;
                            if (Enumerable.Range(0, list.arraySize)
                                    .Any(j => list.GetArrayElementAtIndex(j).objectReferenceValue == r))
                                continue;
                            list.arraySize++;
                            list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = r;
                        }
                    }
                }
                e.Use();
            }
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            var c = (ContactDeformation)target;
            var groups = P(nameof(c.AdditionalLayers));
            Meshes(P(nameof(c.InnerMeshes)), groups.arraySize == 0 ? "Inner meshes  ·  Body or lining" : "Base  ·  Inner meshes");
            for (int i = 0; i < groups.arraySize; i++)
            {
                var layer = groups.GetArrayElementAtIndex(i);
                Meshes(layer.FindPropertyRelative(nameof(ContactLayer.Meshes)), $"Layer {i + 1}", layer: i);
            }
            if (GUILayout.Button(new GUIContent("+  Add intermediate layer",
                    "Place a lining, tights or another layer between the inner meshes and the outer garments."),
                    EditorStyles.miniButton))
            {
                int index = groups.arraySize++;
                var item = groups.GetArrayElementAtIndex(index);
                item.FindPropertyRelative(nameof(ContactLayer.Meshes)).ClearArray();
                item.FindPropertyRelative(nameof(ContactLayer.ApplyPressure)).boolValue = false;
                item.FindPropertyRelative(nameof(ContactLayer.GapMm)).floatValue = .5f;
                item.FindPropertyRelative(nameof(ContactLayer.Attachment)).floatValue = 1;
                item.FindPropertyRelative(nameof(ContactLayer.MeshSettings)).ClearArray();
                serializedObject.ApplyModifiedProperties();
                GUIUtility.ExitGUI();
                return;
            }
            Meshes(P(nameof(c.OuterMeshes)), "Outer meshes  ·  Clothing or straps", true);
            serializedObject.ApplyModifiedProperties();
            var root = RuntimeUtil.FindAvatarInParents(c.transform);
            var outer = ContactGroup.ActiveOuters(c).ToArray();
            var inputs = c.AllInnerMeshes().Concat(outer).Concat(ContactGroup.Followers(c).Select(x => x.target))
                          .Where(r => r != null).ToArray();
            var conflict = ContactGroup.FollowerConflict(c);
            if (conflict != null)
                EditorGUILayout.HelpBox(conflict, MessageType.Error);
            if (!c.InnerMeshes.Any(r => r != null) || (outer.Length == 0 && !ContactGroup.PressingLayers(c).Any()))
                EditorGUILayout.HelpBox("Choose an inner surface and drop one or more garments. Add this component " +
                                            "on a garment to start with its renderers.",
                                        MessageType.Info);
            if (c.AdditionalLayers.Any(l => l == null || !l.Meshes.Any(r => r != null)))
                EditorGUILayout.HelpBox("Empty layers are skipped. Drop one or more meshes into each layer, working from the body out.", MessageType.Info);
            var assigned = new HashSet<SMR>(c.InnerMeshes);
            if (c.AdditionalLayers.Where(l => l != null).Any(l => l.Meshes.Distinct().Any(r => r != null && !assigned.Add(r))) ||
                outer.Any(assigned.Contains))
                EditorGUILayout.HelpBox("Assign each renderer to only one layer.", MessageType.Error);
            if (inputs.Any(r => r.sharedMesh == null || root != null && !r.transform.IsChildOf(root)))
                EditorGUILayout.HelpBox("Missing meshes and external references are skipped.", MessageType.Warning);
            if (inputs.Any(r => NormalFieldOffsetPlugin.IsEditorOnly(r.transform)))
                EditorGUILayout.HelpBox("EditorOnly meshes follow visibility in the Scene preview. Builds skip these meshes.",
                                        MessageType.Info);
            Field("PullOuterMeshIn", "Pull Outer Mesh In",
                  "Fit the garment to the inner surface. Turn this off to keep the garment in place.");
            range.Draw(serializedObject);
            if (P("PullOuterMeshIn").boolValue)
                Field("Tension", "Tension", "Tighten fabric over curved areas and straighten spans between supports. The contact range and pull limit still apply.");
            Field("VolumeRecovery", "Volume recovery",
                  "Restore a fraction of the displaced volume on the base meshes. Intermediate layers follow the base.");
            Field("SyncVisibility", "Follow clothing toggles",
                  "Follow animated GameObject and renderer visibility after animator composition.");
            Field(
                "FollowAnimatedShapes", "Follow animated shapes",
                "Sample keyed body and clothing shapes during the build. The preview only solves the current pose.");
            Field("Visualization", "Scene preview",
                  "Softness shows the inner surface. Edge Influence shows the outer surface. Blue is low and " +
                  "orange is high.");
            if (Section("Fit and contact"))
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox)) using (
                    new EditorGUI.IndentLevelScope())
                {
                    if (!P("PullOuterMeshIn").boolValue)
                        range.Slider(P("CompressionMm"), "Inner expansion (mm)",
                                     "Allow the body to expand toward the fixed garment while keeping the gap.",
                                     Mathf.Max(6, Mathf.Ceil(-P("CompressionMm").floatValue)));
                    Field("ResolvePenetration");
                    if (!P("PullOuterMeshIn").boolValue && !P("ResolvePenetration").boolValue)
                        EditorGUILayout.HelpBox("Enable Resolve Penetration to enforce the minimum gap against " +
                                                "a fixed garment.", MessageType.Info);
                    Field("IgnoreCollapsedInnerFaces", "Ignore collapsed inner faces",
                          "Skip inner triangles that BlendShapes shrink below 20% of their original area or " +
                          "turn inside out. Only contact calculations are affected.");
                    Field("PreventFoldovers", "Prevent foldovers",
                          "Limit local deformation when a triangle would collapse or turn over.");
                    Field("MaximumIndentMm", "Indent limit (mm)");
                    Field("CaptureMm", "Capture radius (mm)");
                    if (P("PullOuterMeshIn").boolValue)
                    {
                        Field("MaximumPullMm", "Maximum pull (mm)");
                        Field("FitStrength", "Fit strength");
                        Field("ShapePreservation", "Stretch resistance");
                        Field("BendingResistance", "Bending resistance");
                        Field("DetailScaleMm", "Detail radius (mm)",
                              "Share the pull across nearby folds and trim. Set to zero for individual vertex " +
                              "targets.");
                    }
                }
            if (Section("Hems and edge pressure"))
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox)) using (
                    new EditorGUI.IndentLevelScope())
                {
                    Field("RelaxPhysBoneTrim", "Relax PhysBone trim",
                          "Reduce pull and pressure on loose garment parts. Restore the fit gradually near " +
                          "rigid fabric. Intermediate layers also follow the body less in loose areas. " +
                          "Minimum gap and penetration checks still apply.");
                    Field("EdgePressure", "Enable edge pressure");
                    if (P("EdgePressure").boolValue)
                    {
                        Field("BoundarySelection");
                        picker.Draw(serializedObject, outer.Concat(ContactGroup.PressingLayers(c)).Distinct().ToArray());
                        Field("HemWidthMm", "Hem width (mm)");
                        Field("EdgeFalloffMm", "Falloff distance (mm)");
                        Field("EdgeProfile", "Edge profile");
                        if (P("PullOuterMeshIn").boolValue)
                        {
                            Field("InteriorFit");
                            Field("EdgeFit");
                            Field("EdgeShapePreservation", "Edge stretch resistance");
                        }
                        if (P("PullOuterMeshIn").boolValue && P("CompressionMm").floatValue > 0)
                            Field("EdgeCompression", "Edge compression multiplier");
                    }
                }
            if (Section("Volume and direction"))
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox)) using (
                    new EditorGUI.IndentLevelScope())
                {
                    Field("InfluenceMm", "Recovery distance (mm)");
                    Field("ContactSmoothing", "Contact smoothing",
                          "Resist abrupt changes in indentation while retaining contact constraints and authored " +
                          "surface details.");
                    Field("MaximumBulgeMm", "Maximum bulge (mm)");
                    Field("RecoveryProfile");
                    Field("RecoveryMode");
                    if (P("RecoveryMode").enumValueIndex == (int)ContactRecovery.Direction)
                    {
                        Field("Direction", "Direction (local Z)");
                        Field("DirectionBias");
                    }
                    Field("BoneAxisBlend", "Radial direction from bone axis");
                }
            if (Section("Softness and bones"))
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox)) using (
                    new EditorGUI.IndentLevelScope())
                {
                    Field("BaseSoftness");
                    Field("UseHumanoidJointProtection", "Use Humanoid joint protection");
                    if (P("UseHumanoidJointProtection").boolValue)
                    {
                        Field("JointProtection", "Protection strength");
                        Field("JointWidth", "Fraction of limb length");
                    }
                    Field("TreatPhysBonesAsSoft", "Treat PhysBone regions as soft");
                    if (P("TreatPhysBonesAsSoft").boolValue)
                        Field("PhysBoneInfluence");
                    Field("FilterContactByBoneWeights", "Filter contact by bone weights",
                          "Use shared bones to distinguish nearby surfaces, such as fingers inside a glove. " +
                          "Disable for intentional pressure across branches. Adjust bone weights controls skinning.");
                    Field("SoftBones");
                    Field("RigidBones");
                }
            if (Section("Masks and pins"))
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox)) using (
                    new EditorGUI.IndentLevelScope())
                {
                    EditorGUILayout.HelpBox(
                        "Apply in list order. Leave Renderer empty for all meshes. A pin prevents " +
                            "movement, even for contact correction.",
                        MessageType.None);
                    Field("Masks");
                }
            if (Section("Geometry and animation"))
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox)) using (
                    new EditorGUI.IndentLevelScope())
                {
                    Field("AdaptiveTessellation");
                    if (P("AdaptiveTessellation").boolValue)
                    {
                        Field("SubdivisionLevels", "Subdivision levels", "Maximum number of refinement passes.");
                        if (P("SubdivisionLevels").intValue > 1)
                            Field("RefinementWidthMm", "Rim width (mm)",
                                  "Fade subdivision density along the surface from the contact rim. Zero " +
                                  "spreads refinement over the entire contact patch.");
                        Field("TargetEdgeMm", "Target edge length (mm)");
                        Field("AdditionalTriangles", "Extra triangle budget",
                              "Garments sharing a body solve use the largest enabled budget once across the group.");
                        EditorGUILayout.HelpBox(
                            "Subdivision appends vertices to the inner meshes. Disable it if an " +
                                "effect cannot rebuild its per-vertex data after subdivision.",
                            MessageType.Info);
                    }
                    Field("AdaptSkinWeights", "Adjust bone weights",
                          "Match nearby layers on shared bones while respecting pins and garment-specific joints. " +
                          "With bone filtering enabled, close inward-facing linings can also follow the skin. " +
                          "All poses share one set of weights.");
                    if (P("AdaptSkinWeights").boolValue && P("FilterContactByBoneWeights").boolValue)
                    {
                        using (new EditorGUI.IndentLevelScope())
                        {
                            Field("ProtectAnimatedClearance", "Protect clearance in motion",
                                  "Compare motion on both sides of the fitted surface. Keep more of the original " +
                                  "weights and ease the pull locally where PhysBones, constraints or Soft Bones could cause clipping. " +
                                  "Estimates a range of motion at setup. Very strong compression can still clip.");
                            Field("StabilizeNarrowGaps", "Stabilize narrow gaps",
                                  "Keep the weight split on loose spans and reduce motion where fabric gets pinched. " +
                                  "Changes weights on both the body and the garment, even when the garment is hidden.");
                        }
                    }
                    if (P("FollowAnimatedShapes").boolValue)
                        Field("ShapeSamples", "Samples per direction",
                              "Sample the animated range evenly in each direction from the setup pose. " +
                              "Multi-frame BlendShapes always include their authored frame weights. " +
                              "More distinct samples increase build time.");
                    if (P("SyncVisibility").boolValue)
                        Field("CorrectionToleranceMm", "Correction tolerance (mm)",
                              "Maximum cumulative displacement omitted per vertex from interactions " +
                              "between switches and animated shapes in the sampled pose. Set to zero " +
                              "to keep small corrections. Shared solves use the smallest tolerance.");
                }
            serializedObject.ApplyModifiedProperties();
        }

        private void OnSceneGUI()
        {
            if (((ContactDeformation)target).EdgePressure)
                picker.Scene(serializedObject);
            else
                picker.Clear();
        }
        private void OnDisable()
        {
            ContactDragPreview.End(target as ContactDeformation);
            picker.Clear();
        }
    }

    internal sealed class BoundaryPicker
    {
        private readonly List<(SMR r, Vector3[] local, Vector3[] world, List<int> vertices)> loops =
            new List<(SMR, Vector3[], Vector3[], List<int>)>();
        internal void Clear() => loops.Clear();

        internal void Draw(SerializedObject so, IEnumerable<SMR> renderers)
        {
            var mode = (ContactEdgeMode)so.FindProperty("BoundarySelection").enumValueIndex;
            if (mode != ContactEdgeMode.SelectedLoops)
            {
                Clear();
                if (mode == ContactEdgeMode.Mask)
                    EditorGUILayout.HelpBox("Paint or define Edge regions in Masks.", MessageType.Info);
                return;
            }
            if (GUILayout.Button(loops.Count == 0 ? "Pick boundary loops in Scene view" : "Finish picking"))
            {
                if (loops.Count > 0)
                    Clear();
                else
                    foreach (var r in renderers)
                    {
                        if (r == null || r.sharedMesh == null)
                            continue;
                        var g = new SurfaceGraph(r);
                        var local = g.Mesh.vertices;
                        foreach (var b in EdgeInfluence.BoundaryLoops(g))
                            loops.Add((r, local, g.P, b));
                    }
                SceneView.RepaintAll();
            }
            EditorGUILayout.PropertyField(so.FindProperty("SelectedLoops"), true);
        }

        internal void Scene(SerializedObject so)
        {
            if (loops.Count == 0)
                return;
            so.Update();
            var list = so.FindProperty("SelectedLoops");
            using var drawing = new Handles.DrawingScope(Handles.color);
            foreach (var (r, local, world, vertices) in loops)
            {
                if (r == null || vertices.Count == 0)
                    continue;
                int v = vertices[0], found = -1;
                for (int i = 0; i < list.arraySize; i++)
                {
                    var e = list.GetArrayElementAtIndex(i);
                    if (e.FindPropertyRelative("Renderer").objectReferenceValue == r &&
                        vertices.Contains(e.FindPropertyRelative("Vertex").intValue))
                        found = i;
                }
                Handles.color = found >= 0 ? Color.green : Color.cyan;
                foreach (int i in vertices)
                    Handles.DotHandleCap(0, world[i], Quaternion.identity,
                                         HandleUtility.GetHandleSize(world[i]) * .012f, EventType.Repaint);
                float size = HandleUtility.GetHandleSize(world[v]) * .045f;
                if (!Handles.Button(world[v], Quaternion.identity, size, size, Handles.SphereHandleCap))
                    continue;
                if (found >= 0)
                    list.DeleteArrayElementAtIndex(found);
                else
                {
                    list.arraySize++;
                    var e = list.GetArrayElementAtIndex(list.arraySize - 1);
                    e.FindPropertyRelative("Renderer").objectReferenceValue = r;
                    e.FindPropertyRelative("Vertex").intValue = v;
                    e.FindPropertyRelative("LocalPoint").vector3Value = local[v];
                    e.FindPropertyRelative("Topology").intValue =
                        EdgeInfluence.Topology(local.Length, r.sharedMesh.triangles);
                }
                so.ApplyModifiedProperties();
                SceneView.RepaintAll();
            }
        }
    }
}
