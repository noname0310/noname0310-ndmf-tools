using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using nadena.dev.ndmf.preview;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    internal sealed class ContactBatch
    {
        internal readonly List<SurfaceOutput> Outputs = new List<SurfaceOutput>();
        internal float MaxResidual;
        private string worstSample;
        internal int TrianglesAdded, Poses, Shapes;
        internal ContactTopology Prepared;
        internal ContactDragPreview Drag;
        private readonly ContactDeformation c;
        private readonly ContactAnimation animation;
        private readonly ContactGroup group;
        private readonly ContactDeformation display;
        private readonly ContactDeformation[] profiles;
        private readonly Dictionary<ContactDeformation, ContactRig> rigs = new();
        private readonly ComputeContext preview;
        private readonly SurfaceOutput[] inside, outside;
        private readonly int serial;
        private readonly Dictionary<(SurfaceOutput, int), Vector3[]> baseline =
            new Dictionary<(SurfaceOutput, int), Vector3[]>();
        private readonly Dictionary<(int, ContactAnimation.Pose), List<(SMR, string)>> bindings =
            new Dictionary<(int, ContactAnimation.Pose), List<(SMR, string)>>();
        private bool warned;
        private readonly Dictionary<SurfaceOutput, SurfaceNormalField> trees =
            new Dictionary<SurfaceOutput, SurfaceNormalField>();
        // Invariant inputs within this solve. Nothing survives the build or preview node.
        private readonly HashSet<SMR> animated = new HashSet<SMR>();
        private readonly Dictionary<(SurfaceOutput, ContactDeformation), ContactSurface> fixedBodies =
            new Dictionary<(SurfaceOutput, ContactDeformation), ContactSurface>();
        // The authored surface defines the fit. Refinement changes the inner mesh
        // only. Keep one fitted shell per sample within this pass, never across MA.
        private readonly Dictionary<ContactAnimation.Pose, GarmentFit[]> fitted =
            new Dictionary<ContactAnimation.Pose, GarmentFit[]>();

        internal ContactBatch(ContactDeformation settings, Transform root, int serial,
                              AnimatorServicesContext services = null, Dictionary<SMR, SMR> proxies = null,
                              ComputeContext preview = null)
            : this(new ContactGroup(settings), root, serial, services, proxies, preview)
        {
        }

        internal ContactBatch(ContactGroup group, Transform root, int serial,
                              AnimatorServicesContext services = null, Dictionary<SMR, SMR> proxies = null,
                              ComputeContext preview = null)
        {
            this.group = group;
            c = group.First;
            display = group.Members.FirstOrDefault(x => x.Visualization != ContactPreview.Deformed) ?? c;
            this.serial = serial;
            this.preview = preview;
            foreach (var profile in group.Members)
                rigs.Add(profile, new ContactRig(root, profile));
            bool Valid(SMR r)
            {
                if (r == null || !r.transform.IsChildOf(root) || NormalFieldOffsetPlugin.IsEditorOnly(r.transform))
                    return false;
                if (proxies != null && !proxies.TryGetValue(r, out r))
                    return false;
                return r != null && r.sharedMesh != null && r.sharedMesh.vertexCount > 0;
            }
            var inners = c.InnerMeshes.Where(Valid).Distinct().ToArray();
            var outers = group.Members.SelectMany(x => x.OuterMeshes).Where(Valid).Distinct().ToArray();
            if (group.Members.Count > 1)
            {
                // Visit the same constraints in the same order after component reordering.
                var selected = new HashSet<SMR>(outers);
                outers = root.GetComponentsInChildren<SMR>(true).Where(selected.Contains).ToArray();
            }
            if (proxies != null && group.Members.Any(x => x.BoundarySelection == ContactEdgeMode.SelectedLoops))
                Prepared = new ContactTopology(group, root, proxies);
            if (inners.Intersect(outers).Any())
                throw new InvalidOperationException("Contact Deformation cannot use the same mesh on both sides.");
            animation = new ContactAnimation(c, root, inners, outers, services, proxies, group);
            SurfaceOutput Wrap(SMR r) => new SurfaceOutput(r, proxies == null ? r : proxies[r]);
            inside = inners.Select(Wrap).ToArray();
            outside = outers.Where(animation.Groups.ContainsKey).Select(Wrap).ToArray();
            profiles = outside.Select(o => group.Owners[o.Original]).ToArray();
            Outputs.AddRange(inside);
            Outputs.AddRange(outside);
            foreach (var pose in animation.Poses)
                if (pose.Driver != null)
                    foreach (var output in pose.Driver.Outputs)
                        animated.Add(output.renderer);
        }

        internal void Prepare(ContactTopology plan)
        {
            Prepared = plan;
            if (inside.Length == 0 || outside.Length == 0 || inside.All(o => plan.Deferred(o.Original)?.Length == 0))
                return;
            try
            {
                Subdivide(true);
                foreach (var o in inside)
                    o.Finish();
            }
            catch
            {
                foreach (var o in inside)
                    o.Restore();
                throw;
            }
        }

        internal void Run()
        {
            TrianglesAdded = Prepared?.Added ?? 0;
            if (inside.Length == 0)
                return;
            try
            {
                if (outside.Length == 0)
                {
                    if (preview != null && display.Visualization == ContactPreview.Softness)
                        foreach (var o in inside)
                        {
                            var g = new SurfaceGraph(o.Renderer);
                            Colorize(o, new ContactSurface(g, o.Original, rigs[display], display, true, preview), null);
                        }
                    return;
                }
                if (group.Budget > TrianglesAdded)
                    Subdivide(false);
                foreach (var pose in animation.Poses)
                {
                    pose.Apply();
                    try
                    {
                        Evaluate(pose, null);
                        Poses++;
                    }
                    finally
                    {
                        pose.Reset();
                    }
                }
                // Base offsets are applied only after all samples have been solved.
                foreach (var pair in baseline)
                    if (pair.Key.Item2 == 0)
                        pair.Key.Item1.Write(pair.Value, null);
                foreach (var o in Outputs)
                    o.Finish();
                foreach (var pair in bindings)
                    animation.Bind(pair.Key.Item1, pair.Key.Item2, pair.Value);
                if (preview == null && MaxResidual > .00025f)
                    Debug.LogWarning(
                        $"Contact Deformation on {c.name} has an unresolved contact of {MaxResidual*1000:F2} mm. {worstSample}",
                        c);
            }
            catch
            {
                foreach (var o in Outputs)
                    o.Restore();
                throw;
            }
        }

        private void Subdivide(bool preparing)
        {
            int remaining = group.Budget - TrianglesAdded;
            int levels = preparing ? 1 : group.Levels;
            var patches = new HashSet<long>[inside.Length];
            for (int level = 0; level < levels && remaining > 0; level++)
            {
                var split = inside.Select(o => new AdaptiveSubdivision(new SurfaceGraph(o.Renderer))).ToArray();
                for (int i = 0; i < split.Length; i++)
                    split[i].PreviousQuads = patches[i];
                foreach (var pose in animation.Poses)
                {
                    pose.Apply();
                    try
                    {
                        Evaluate(pose, split, level);
                    }
                    finally
                    {
                        pose.Reset();
                    }
                }
                int start = remaining;
                var prior = new HashSet<Vector3>[inside.Length];
                var originals = new SMR[inside.Length];
                for (int i = 0; i < inside.Length; i++)
                {
                    originals[i] = inside[i].Original;
                    if (preparing)
                        split[i].Defer(Prepared.Deferred(originals[i]));
                    else if (level == 0)
                        prior[i] = Prepared?.FirstLevel(originals[i]);
                }
                bool more = level + 1 < group.Levels;
                var subdivisions = AdaptiveSubdivision.BuildAll(split, originals, prior, preview, more, ref remaining);
                for (int i = 0; i < inside.Length; i++)
                {
                    var output = inside[i];
                    var mesh = subdivisions[i];
                    if (preparing && mesh != null)
                        Prepared.Record(output.Original, output.Source.vertexCount, mesh);
                    patches[i] = split[i].ChildQuads;
                    output.Replace(mesh);
                }
                if (start == remaining && !(level == 0 && TrianglesAdded > 0))
                    break;
                fixedBodies.Clear();
            }
            TrianglesAdded = group.Budget - remaining;
            if (preparing)
                Prepared.Added = TrianglesAdded;
        }

        private void Evaluate(ContactAnimation.Pose pose, AdaptiveSubdivision[] split, int level = 0)
        {
            bool fitNeeded = !fitted.TryGetValue(pose, out var shells);
            ContactSurface Snapshot(SurfaceOutput o, ContactDeformation profile, bool inner,
                                    SurfaceGraph existing = null)
            {
                bool constant = inner && animation.Poses.Count > 1 && !animated.Contains(o.Renderer);
                if (constant && fixedBodies.TryGetValue((o, profile), out var found))
                    return found;
                var g = existing ?? new SurfaceGraph(o.Renderer);
                if (inner && fitNeeded && profile == c)
                {
                    if (trees.TryGetValue(o, out var old))
                        g.Reuse(old);
                    trees[o] = g.Field;
                }
                var input = new ContactSurface(g, o.Original, rigs[profile], profile, inner, preview);
                if (constant)
                    fixedBodies[(o, profile)] = input;
                return input;
            }
            // A split was created at the setup pose. Only a driver sample
            // can have changed the renderer's weights since that bake.
            var bodies = new Dictionary<ContactDeformation, ContactSurface[]>();
            var body = new ContactSurface[inside.Length];
            foreach (var profile in group.Members)
            {
                var inputs = profile == c ? body : new ContactSurface[inside.Length];
                for (int i = 0; i < inside.Length; i++)
                {
                    var graph = body[i]?.G ?? (pose.Driver == null ? split?[i].Source : null);
                    inputs[i] = Snapshot(inside[i], profile, true, graph);
                }
                bodies.Add(profile, inputs);
            }
            if (fitNeeded)
            {
                shells = new GarmentFit[outside.Length];
                for (int i = 0; i < outside.Length; i++)
                {
                    var o = outside[i];
                    trees.TryGetValue(o, out var old);
                    var profile = profiles[i];
                    shells[i] = new GarmentFit(Snapshot(o, profile, false), bodies[profile], profile,
                                               animation.Groups[o.Original], old, Prepared?.Loops, Drag, o);
                    trees[o] = shells[i].Field;
                }
                if (split != null)
                    fitted.Add(pose, shells);
            }
            if (split == null)
                fitted.Remove(pose);
            if (split == null)
                for (int i = 0; i < outside.Length; i++)
                {
                    Save(outside[i], 0, pose, shells[i].Delta);
                    Colorize(outside[i], shells[i].PreviewSurface, shells[i].Delta, profiles[i]);
                }
            for (int i = 0; i < body.Length; i++)
            {
                var b = body[i];
                if (split == null && pose.Driver == null)
                {
                    float radius = 0;
                    foreach (var p in profiles)
                        radius = Mathf.Max(radius, Mathf.Max(.1f, p.InfluenceMm) * .0005f *
                                                   Mathf.Clamp01(p.ContactSmoothing));
                    if (radius > 0)
                    {
                        inside[i].ShadingMetric = b.G.P;
                        inside[i].ShadingRadius = radius;
                    }
                }
                var planes = new SurfaceContact[shells.Length];
                for (int j = 0; j < shells.Length; j++)
                {
                    var p = profiles[j];
                    if (split != null && (!p.AdaptiveTessellation || p.AdditionalTriangles <= 0 ||
                                          level >= Mathf.Clamp(p.SubdivisionLevels, 1, 3)))
                        continue;
                    planes[j] = SurfaceContact.Find(bodies[p][i], shells[j], p, split != null);
                }
                if (split != null)
                {
                    // Each profile requests detail on the same undivided surface.
                    // AdaptiveSubdivision keeps the highest request per edge.
                    foreach (var requests in planes.Where(x => x != null).GroupBy(x => x.Profile))
                        split[i].SelectContact(bodies[requests.Key][i], requests.ToArray(), requests.Key, level);
                    continue;
                }
                var terms = new Dictionary<int, Vector3[]>();
                var combinations = Combinations(b, shells, planes).ToList();
                if (pose.Driver != null)
                {
                    foreach (var previous in baseline.Keys)
                        if (previous.Item1 == inside[i] && !combinations.Contains(previous.Item2))
                            combinations.Add(previous.Item2);
                    combinations.Sort();
                }
                foreach (int mask in combinations)
                {
                    var sets = new List<SurfaceContact>();
                    for (int j = 0; j < shells.Length; j++)
                        if ((mask & shells[j].Group) == shells[j].Group)
                            sets.Add(planes[j]);
                    if (sets.Count == 0)
                        continue;
                    var result = new ContactSolver(sets[0].Body, sets, sets[0].Profile);
                    if (result.MaxError > MaxResidual)
                    {
                        MaxResidual = result.MaxError;
                        if (MaxResidual > .00025f)
                        {
                            string sample = "the setup pose";
                            if (pose.Driver != null)
                            {
                                var source = pose.Driver.Outputs[0];
                                sample = source.renderer.name + "." +
                                         source.renderer.sharedMesh.GetBlendShapeName(source.index) + " at " +
                                         pose.Value;
                            }
                            string hint = result.UnavoidableError > .00025f
                                              ? "Check pins, normals and the maximum indentation."
                                              : "Check surface density and contact direction.";
                            worstSample = $"Affected mesh {inside[i].Original.name} in {sample}. {hint}";
                        }
                    }
                    if (mask == 0 && pose.Driver == null)
                        Drag?.Body(inside[i], b, shells, planes, result);
                    var contribution = result.Delta;
                    Colorize(inside[i], bodies[display][i], contribution);
                    // Inclusion-exclusion leaves only the extra displacement required when
                    // a given set of garments is worn together. Each term has an AND gate.
                    foreach (var other in terms)
                        if ((other.Key & mask) == other.Key)
                            for (int v = 0; v < contribution.Length; v++)
                                contribution[v] -= other.Value[v];
                    terms.Add(mask, contribution);
                    Save(inside[i], mask, pose, contribution);
                }
            }
        }

        private IEnumerable<int> Combinations(ContactSurface b, GarmentFit[] shells, SurfaceContact[] planes)
        {
            yield return 0;
            var flags = shells.Select(x => x.Group).Where(x => x > 0).Distinct().OrderBy(x => x).ToArray();
            if (flags.Length == 0)
                yield break;
            if (flags.Length == 1)
            {
                yield return flags[0];
                yield break;
            }
            var neighbors = new int[flags.Length];
            var touched = new int[b.G.Count];
            for (int i = 0; i < flags.Length; i++)
            {
                var seeds = new HashSet<int>();
                for (int s = 0; s < shells.Length; s++)
                {
                    if (shells[s].Group != flags[i])
                        continue;
                    foreach (var p in planes[s].Planes)
                    {
                        seeds.Add(p.A);
                        seeds.Add(p.B);
                        seeds.Add(p.C);
                    }
                }
                float reach = .0001f;
                foreach (var profile in profiles)
                    reach = Mathf.Max(reach, profile.InfluenceMm * .001f);
                var dist = b.G.Distances(seeds, reach, out _);
                for (int v = 0; v < touched.Length; v++)
                {
                    if (float.IsInfinity(dist[v]))
                        continue;
                    for (int j = 0; j < i; j++)
                        if ((touched[v] & flags[j]) != 0)
                            neighbors[j] |= flags[i];
                    neighbors[i] |= touched[v];
                    touched[v] |= flags[i];
                }
            }
            var seen = new HashSet<int>();
            var pending = new Queue<int>();
            foreach (int bit in flags)
            {
                pending.Enqueue(bit);
                seen.Add(bit);
            }
            while (pending.Count != 0)
            {
                int mask = pending.Dequeue();
                yield return mask;
                int next = 0, count = 0;
                for (int j = 0; j < flags.Length; j++)
                    if ((mask & flags[j]) != 0)
                    {
                        next |= neighbors[j];
                        count++;
                    }
                next &= ~mask;
                if (count >= 4 && next != 0)
                {
                    if (!warned)
                        Debug.LogWarning("Contact Deformation approximates intersections of more than four " +
                                         "independent switches. Split overlapping groups to control the combinations.",
                                         c);
                    warned = true;
                    continue;
                }
                for (; next != 0; next &= next - 1)
                {
                    int combo = mask | (next & -next);
                    if (seen.Add(combo))
                        pending.Enqueue(combo);
                }
            }
        }

        private void Save(SurfaceOutput o, int mask, ContactAnimation.Pose pose, Vector3[] data)
        {
            var key = (o, mask);
            if (pose.Driver == null)
            {
                baseline[key] = data;
                if (mask == 0)
                    return;
            }
            else if (baseline.TryGetValue(key, out var initial))
            {
                var adjusted = new Vector3[data.Length];
                for (int k = 0; k < data.Length; k++)
                    adjusted[k] = data[k] - initial[k];
                data = adjusted;
            }
            string label = $"__MFD_{serial}_{mask}_{Poses}";
            while (o.Renderer.sharedMesh.GetBlendShapeIndex(label) >= 0)
                label += "_";
            if (!o.Write(data, label))
                return;
            Shapes++;
            if (!bindings.TryGetValue((mask, pose), out var list))
                bindings[(mask, pose)] = list = new List<(SMR, string)>();
            list.Add((o.Renderer, label));
        }

        private void Colorize(SurfaceOutput output, ContactSurface surface, Vector3[] delta,
                              ContactDeformation profile = null)
        {
            var c = profile ?? display;
            if (preview == null || c.Visualization == ContactPreview.Deformed ||
                (c.Visualization == ContactPreview.Softness && !surface.IsInner) ||
                (c.Visualization == ContactPreview.EdgeInfluence && surface.IsInner))
                return;
            output.EnsureCopy();
            output.Heatmap = true;
            var colors = new Color[surface.G.Count];
            for (int i = 0; i < colors.Length; i++)
            {
                float v = c.Visualization switch { ContactPreview.Softness => surface.Softness[i],
                                                   ContactPreview.EdgeInfluence => surface.Edge[i],
                                                   ContactPreview.Pressure =>
                                                       Mathf.Max(0, -Vector3.Dot(surface.G.N[i], delta[i])) * 1000 /
                                                       Mathf.Max(.1f, Mathf.Abs(c.InnerOffsetMm)),
                                                   _ => delta[i].magnitude * 1000 / Mathf.Max(1, c.MaximumPullMm) };
                colors[i] = Color.Lerp(new Color(.05f, .14f, .6f), new Color(1, .32f, .05f), v);
            }
            output.Result.colors = colors;
        }
    }
}
