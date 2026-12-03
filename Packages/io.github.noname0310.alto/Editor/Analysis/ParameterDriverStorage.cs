using System;
using System.Collections.Generic;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using Change = VRC.SDKBase.VRC_AvatarParameterDriver.ChangeType;
using Parameter = VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionParameters.Parameter;
using ValueType = VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionParameters.ValueType;

namespace Noname.AvatarTools.Analysis
{
    // Expression storage is distinct from Animator storage and from wire quantization.
    // In particular, Float Copy preserves values outside the destination's sync range,
    // whereas Set/Add/Random clamp them. Capture per analysis, after generators/policies.
    // https://creators.vrchat.com/avatars/state-behaviors/#avatar-parameter-driver
    internal sealed class ParameterDriverStorage
    {
        private readonly struct Declaration
        {
            internal readonly AnimatorControllerParameterType Type;
            internal readonly float Minimum, Maximum;
            internal readonly bool Valid;

            internal Declaration(Parameter parameter)
            {
                Valid = true;
                switch (parameter.valueType)
                {
                    case ValueType.Float:
                        Type = AnimatorControllerParameterType.Float;
                        Minimum = parameter.flippedRepresentation ? 0 : -1; Maximum = 1;
                        break;
                    case ValueType.Int:
                        Type = AnimatorControllerParameterType.Int;
                        int bits = parameter.GetBitWidthByType();
                        if (bits < 1 || bits > 8) { Valid = false; Minimum = Maximum = 0; break; }
                        Minimum = parameter.flippedRepresentation ? -(1 << (bits - 1)) : 0;
                        Maximum = parameter.flippedRepresentation ? (1 << (bits - 1)) - 1 : (1 << bits) - 1;
                        break;
                    case ValueType.Bool:
                        Type = AnimatorControllerParameterType.Bool; Minimum = 0; Maximum = 1;
                        break;
                    default:
                        Type = default; Minimum = Maximum = 0; Valid = false;
                        break;
                }
            }

            internal bool Same(Declaration other) => Valid && other.Valid && Type == other.Type &&
                Minimum == other.Minimum && Maximum == other.Maximum;
        }

        private readonly Dictionary<string, Declaration> expressions = new(StringComparer.Ordinal);

        internal ParameterDriverStorage(IEnumerable<Parameter> parameters)
        {
            if (parameters == null) return;
            foreach (var parameter in parameters)
            {
                if (parameter == null || string.IsNullOrEmpty(parameter.name)) continue;
                var declaration = new Declaration(parameter);
                if (expressions.TryGetValue(parameter.name, out var old) && !old.Same(declaration))
                    declaration = default;
                expressions[parameter.name] = declaration;
            }
        }

        internal static ParameterDriverStorage Capture(GameObject avatar)
            => new(avatar.GetComponent<VRCAvatarDescriptor>()?.expressionParameters?.parameters);

        internal ParameterValues Store(string name, AnimatorControllerParameterType type, Change operation, ParameterValues values)
        {
            var converted = values.ConvertTo(type);
            if (!expressions.TryGetValue(name, out var declaration)) return converted;
            if (!declaration.Valid) return ParameterValues.Unknown.ConvertTo(type);
            if (type != declaration.Type)
            {
                // Shared names may use different Expression/Animator types. An exact
                // value representable in both stores needs no conversion assumption.
                if (values.TryGetConstant(out float value) && value >= declaration.Minimum && value <= declaration.Maximum &&
                    ParameterDriverDataflow.ValidValue(type, value) && ParameterDriverDataflow.ValidValue(declaration.Type, value))
                    return converted;
                return ParameterValues.Unknown.ConvertTo(type);
            }
            if (operation == Change.Copy)
            {
                if (type != AnimatorControllerParameterType.Int) return converted;
                // Keep both possible Integer Copy storage interpretations until the
                // client's range conversion contract is verified for custom formats.
                return converted.Union(converted.Clamp(declaration.Minimum, declaration.Maximum));
            }
            return converted.Clamp(declaration.Minimum, declaration.Maximum);
        }

        internal bool CanReplaceCopyWithSet(string name, AnimatorControllerParameterType type, float value)
        {
            if (!ParameterDriverDataflow.ValidValue(type, value)) return false;
            var input = ParameterValues.Constant(value);
            return Store(name, type, Change.Copy, input).TryGetConstant(out float copied) &&
                Store(name, type, Change.Set, input).TryGetConstant(out float assigned) &&
                BitConverter.SingleToInt32Bits(copied) == BitConverter.SingleToInt32Bits(assigned);
        }
    }
}
