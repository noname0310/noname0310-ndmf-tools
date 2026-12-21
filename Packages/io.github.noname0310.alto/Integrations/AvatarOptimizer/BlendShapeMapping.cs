using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Anatawa12.AvatarOptimizer.API;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;
using Rule = Noname.AvatarTools.BlendShapeOptimization.BlendShapeProvenance.Rule;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    // The component survives just through AAO's mapping callback. Keep the
    // snapshot build-local, including references to destroyed Unity objects.
    [ComponentInformation(typeof(ALTOTraceAndOptimizeBlendShapes))]
    internal sealed class BlendShapeMapping : ComponentInformation<ALTOTraceAndOptimizeBlendShapes>
    {
        private static readonly ConditionalWeakTable<ALTOTraceAndOptimizeBlendShapes, Snapshot> Pending = new();

        internal static void Capture(GameObject root, BlendShapeProvenance provenance, HashSet<SMR> affected,
            PendingBlendShapeInputs inputs, Dictionary<SMR, HashSet<string>> downstream,
            Dictionary<SMR, Dictionary<string, string>> aliases)
        {
            var observer = root.GetComponentInChildren<ALTOTraceAndOptimizeBlendShapes>(true);
            if (observer == null) return;
            Pending.Remove(observer);
            var snapshot = new Snapshot(root, provenance, affected, downstream, aliases);
            Pending.Add(observer, snapshot);
            inputs.AfterExternal += snapshot.Publish;
        }

        protected override void CollectDependency(ALTOTraceAndOptimizeBlendShapes component,
            ComponentDependencyCollector collector)
        {
            if (Pending.TryGetValue(component, out var snapshot))
                collector.AddDependency(snapshot.Root.transform, component).EvenIfDependantDisabled();
        }

        // A clip can already target a post-merge or post-rename name.
        // AAO's own automatic freeze must see the runtime reader too.
        protected override void CollectMutations(ALTOTraceAndOptimizeBlendShapes component, ComponentMutationsCollector collector)
        {
            if (!Pending.TryGetValue(component, out var snapshot)) return;
            foreach (var pair in snapshot.Downstream)
                if (pair.Key != null) collector.ModifyProperties(pair.Key, pair.Value);
        }

        protected override void ApplySpecialMapping(ALTOTraceAndOptimizeBlendShapes component, MappingSource mappingSource)
        {
            if (!Pending.TryGetValue(component, out var snapshot)) return;
            Pending.Remove(component);
            snapshot.Apply(mappingSource);
        }

        private sealed class Snapshot
        {
            // AAO 1.x maps eyelid indices through this virtual property. A
            // rename is not necessarily recorded as a named property move.
            private const string IndexPrefix = "AvatarOptimizerExtraProps.BlendShapeIndex.";
            internal readonly GameObject Root;
            internal readonly Dictionary<SMR, HashSet<string>> Downstream;
            private readonly BlendShapeProvenance provenance;
            private readonly HashSet<SMR> affected;
            private readonly Dictionary<SMR, Dictionary<string, string>> aliases;
            private readonly Dictionary<SMR, (string name, Rule rule)[]> sources = new();

            internal Snapshot(GameObject root, BlendShapeProvenance provenance, HashSet<SMR> affected,
                Dictionary<SMR, HashSet<string>> downstream, Dictionary<SMR, Dictionary<string, string>> aliases)
            {
                Root = root;
                Downstream = downstream;
                this.provenance = provenance;
                this.affected = affected;
                this.aliases = aliases;
                foreach (var renderer in root.GetComponentsInChildren<SMR>(true))
                {
                    var mesh = renderer.sharedMesh;
                    if (mesh == null || mesh.blendShapeCount == 0) continue;
                    var shapes = new (string, Rule)[mesh.blendShapeCount];
                    provenance.TryGet(renderer, out var rules);
                    for (int i = 0; i < shapes.Length; i++)
                    {
                        var name = mesh.GetBlendShapeName(i);
                        Rule rule = null;
                        rules?.TryGetValue(name, out rule);
                        shapes[i] = (name, rule);
                    }
                    sources.Add(renderer, shapes);
                }
            }

            private readonly Dictionary<SMR, Dictionary<int, (string name, Rule rule)>> outputs = new();

            // ObjectMappingContext closes before MeshInfo2Context. At this
            // point the target renderer can still have a null or old mesh.
            internal void Apply(MappingSource mapping)
            {
                var targets = new HashSet<SMR>();
                foreach (var source in affected)
                {
                    var target = mapping.GetMappedComponent(source).MappedComponent;
                    if (target != null) targets.Add(target);
                }
                if (targets.Count == 0) return;
                foreach (var pair in sources)
                {
                    var info = mapping.GetMappedComponent(pair.Key);
                    var target = info.MappedComponent;
                    if (target == null || !targets.Contains(target)) continue;
                    if (!outputs.TryGetValue(target, out var shapes))
                        outputs.Add(target, shapes = new Dictionary<int, (string, Rule)>());
                    for (int i = 0; i < pair.Value.Length; i++)
                    {
                        var (name, rule) = pair.Value[i];
                        if (!info.TryMapProperty(IndexPrefix + i, out var moved)) continue;
                        if (moved.Component != target || moved.Property == null ||
                            !moved.Property.StartsWith(IndexPrefix, StringComparison.Ordinal) ||
                            !int.TryParse(moved.Property.Substring(IndexPrefix.Length), out int index) ||
                            index < 0 || !info.TryMapProperty("blendShape." + name, out var named) ||
                            named.Component != target || named.Property == null ||
                            !named.Property.StartsWith("blendShape.", StringComparison.Ordinal))
                        {
                            targets.Remove(target);
                            outputs.Remove(target);
                            break;
                        }
                        string mappedName = named.Property.Substring("blendShape.".Length);
                        if (aliases.TryGetValue(target, out var rename) && rename.TryGetValue(mappedName, out var finalName))
                            mappedName = finalName;
                        if (shapes.TryGetValue(index, out var other))
                        {
                            // Missing or inconsistent name mappings must never
                            // grant permissions based on index equality alone.
                            if (other.name != mappedName) mappedName = null;
                            rule = Rule.Intersect(other.rule, rule);
                        }
                        shapes[index] = (mappedName, rule);
                    }
                }
            }

            internal void Publish()
            {
                foreach (var entry in outputs)
                {
                    var renderer = entry.Key;
                    if (renderer == null) continue;
                    var mesh = renderer.sharedMesh;
                    if (mesh == null || mesh.blendShapeCount != entry.Value.Count) continue;
                    var shapes = new Dictionary<string, Rule>(StringComparer.Ordinal);
                    for (int i = 0; i < mesh.blendShapeCount; i++)
                    {
                        if (!entry.Value.TryGetValue(i, out var mapped)) break;
                        string output = mesh.GetBlendShapeName(i);
                        if (mapped.name != output) break;
                        shapes[output] = mapped.rule;
                    }
                    if (shapes.Count == mesh.blendShapeCount) provenance.RecordExternalMapping(renderer, shapes);
                }
            }
        }
    }
}
