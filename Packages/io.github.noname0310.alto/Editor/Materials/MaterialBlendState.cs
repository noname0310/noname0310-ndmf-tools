using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using ShaderPropertyType = UnityEngine.Rendering.ShaderPropertyType;

namespace Noname.AvatarTools.Materials
{
    // A queue number determines the sorting algorithm, not whether a pass
    // reads the framebuffer. Even an opaque-queue pass can use alpha blending.
    // https://docs.unity3d.com/2022.3/Documentation/Manual/built-in-rendering-order.html
    // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-Blend.html
    internal static class MaterialBlendState
    {
        // Imported pass state includes inherited SubShader commands. Check
        // properties on the material, including writes from every controller.
        // A UsePass can be deferred until the linked program has been imported.
        internal static bool ColorOverwrite(Material row, ISet<string> writers, bool deferUsePass = false)
        {
            if (!Application.unityVersion.StartsWith("2022.3.", StringComparison.Ordinal)) return false;
            var shader = row.shader;
            var data = ShaderUtil.GetShaderData(shader);
            using var serialized = new SerializedObject(shader);
            var subs = serialized.FindProperty("m_ParsedForm.m_SubShaders");
            if (subs == null || !subs.isArray || subs.arraySize == 0 || subs.arraySize != data.SerializedSubshaderCount)
                return false;
            var lightMode = new ShaderTagId("LightMode");
            for (int i = 0; i < subs.arraySize; i++)
            {
                var passes = subs.GetArrayElementAtIndex(i).FindPropertyRelative("m_Passes");
                var programs = data.GetSerializedSubshader(i);
                if (passes == null || !passes.isArray || passes.arraySize != programs.PassCount) return false;
                for (int j = 0; j < passes.arraySize; j++)
                {
                    var mode = programs.GetPass(j).FindTagValue(lightMode).name ?? "";
                    if (mode.Length > 0 && !row.GetShaderPassEnabled(mode)) continue;
                    // The relative order of additional lights and repeated
                    // passes is governed separately by CheckPhases.
                    if (mode.ToUpperInvariant() is "SHADOWCASTER" or "META" or "MOTIONVECTORS" or "FORWARDADD") continue;
                    var pass = passes.GetArrayElementAtIndex(j);
                    var type = pass.FindPropertyRelative("m_Type");
                    if (type == null || type.propertyType != SerializedPropertyType.Integer) return false;
                    if (type.intValue == 1 && deferUsePass) continue;
                    if (type.intValue != 0) return false;
                    var state = pass.FindPropertyRelative("m_State");
                    var separate = state?.FindPropertyRelative("rtSeparateBlend");
                    if (separate == null || separate.propertyType != SerializedPropertyType.Boolean) return false;
                    int targets = separate.boolValue ? 8 : 1;
                    for (int t = 0; t < targets; ++t)
                    {
                        var target = state.FindPropertyRelative("rtBlend" + t);
                        if (target == null) return false;
                        int Value(string field)
                        {
                            var entry = target.FindPropertyRelative(field);
                            var input = entry?.FindPropertyRelative("name");
                            if (input == null || input.propertyType != SerializedPropertyType.String) return -1;
                            string name = input.stringValue;
                            float value;
                            if (string.IsNullOrEmpty(name) || name == "<noninit>")
                            {
                                var literal = entry.FindPropertyRelative("val");
                                if (literal == null || literal.propertyType != SerializedPropertyType.Float) return -1;
                                value = literal.floatValue;
                            }
                            else
                            {
                                int p = shader.FindPropertyIndex(name);
                                if (p < 0 || writers.Contains(name) ||
                                    (shader.GetPropertyFlags(p) & ShaderPropertyFlags.PerRendererData) != 0 ||
                                    shader.GetPropertyType(p) is not (ShaderPropertyType.Float or ShaderPropertyType.Range))
                                    return -1;
                                value = row.GetFloat(name);
                            }
                            return value >= 0 && value <= 15 && value == (int)value ? (int)value : -1;
                        }
                        bool Copy(string suffix) =>
                            Value("srcBlend" + suffix) == (int)BlendMode.One &&
                            Value("destBlend" + suffix) == (int)BlendMode.Zero &&
                            Value("blendOp" + suffix) == (int)BlendOp.Add;
                        int channels = Value("colMask");
                        if (channels < 0 || (channels & 14) != 0 && !Copy("") ||
                            (channels & 1) != 0 && !Copy("Alpha")) return false;
                    }
                }
            }
            return true;
        }
    }
}
