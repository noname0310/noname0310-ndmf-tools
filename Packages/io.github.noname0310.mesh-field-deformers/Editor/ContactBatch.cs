using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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
        internal int TrianglesAdded, Poses, Shapes, ShapeFrames, ReusedSolves, GeneratedLayers, FoldedFrames;
        internal int ReweightedVertices;
        internal long WeightMilliseconds;
        internal int ReusedFaces, ReusedPlanes;
        internal int ReusedPatches, ReusedFits, UnreachableCombinations, CachedMasks;
        internal ContactSolveCache Cache = ContactSolveCache.Shared;
        private ContactPressureCache pressure;
        private readonly Dictionary<(int inner, int outer), ContactProjection> projections = new();
        private readonly Dictionary<(SurfaceOutput output, int mask), SurfaceOutput.Frame> pending = new();
        private readonly Dictionary<SurfaceOutput, SurfaceOutput.ShadingPose> shadingPoses = new();
        private readonly Dictionary<(SurfaceOutput output, int mask), SurfaceOutput.Frame.Sample[]> samples = new();
        private ContactAnimation.FrameRange currentRange;
        private readonly Dictionary<SurfaceOutput, SurfaceOutput.Frame> unconditional = new();
        internal ContactTopology Prepared;
        internal ContactDragPreview Drag;
        private readonly ContactDeformation c;
        private readonly ContactAnimation animation;
        private readonly ContactGroup group;
        private readonly ContactDeformation display;
        private readonly ContactDeformation[] profiles;
        private readonly float toleranceMm;
        private readonly Dictionary<ContactDeformation, ContactRig> rigs = new();
        private readonly ComputeContext preview;
        private readonly SurfaceOutput[] inside, outside;
        private readonly int serial;
        private readonly int[] layers, gates, pressing;
        private readonly Dictionary<(SurfaceOutput, int), Vector3[]> baseline =
            new Dictionary<(SurfaceOutput, int), Vector3[]>();
        // Weight fitting reads the raw setup terms. Only after all supports
        // have been visited can we emit shading, follower and animation data.
        private List<(SurfaceOutput output, int mask, Vector3[] motion, Dictionary<int, Vector3[]> terms)> setup;
        private readonly Dictionary<(int, ContactAnimation.Pose), List<(SMR, string)>> bindings =
            new Dictionary<(int, ContactAnimation.Pose), List<(SMR, string)>>();
        private bool warned;
        private readonly Dictionary<SurfaceOutput, SurfaceNormalField> trees =
            new Dictionary<SurfaceOutput, SurfaceNormalField>();
        // Invariant inputs within this solve. Nothing survives the build or preview node.
        private readonly GarmentFit.Reference[] restFits;
        private readonly Dictionary<(SurfaceOutput, ContactDeformation), ContactSurface> fixedBodies =
            new Dictionary<(SurfaceOutput, ContactDeformation), ContactSurface>();
        // The authored surface defines the fit. Refinement changes the inner mesh
        // only. Keep one fitted shell per sample within this pass, never across MA.
        private readonly Dictionary<ContactAnimation.Pose, GarmentFit[]> fitted =
            new Dictionary<ContactAnimation.Pose, GarmentFit[]>();

        // Followers are output-only. They share their source's poses, clips and
        // switch masks and cannot change the pressure solve or its cache keys.
        private sealed class Follower
        {
            internal SurfaceOutput Output;
            internal SurfaceBinding Binding;
            internal Vector3[] Pose;
            internal readonly Dictionary<int, Vector3[]> Terms = new();
        }

        private readonly Dictionary<SurfaceOutput, List<Follower>> followers;

        internal ContactBatch(ContactDeformation settings, Transform root, int serial,
                              AnimatorServicesContext services = null, Dictionary<SMR, SMR> proxies = null,
                              ComputeContext preview = null)
            : this(new ContactGroup(settings), root, serial, services, proxies, preview)
        {
        }

        internal ContactBatch(ContactGroup group, Transform root, int serial,
                              AnimatorServicesContext services = null, Dictionary<SMR, SMR> proxies = null,
                              ComputeContext preview = null, ContactSkinBindings bindings = null)
        {
            this.group = group;
            c = group.First;
            toleranceMm = group.Members.Min(x => float.IsFinite(x.CorrectionToleranceMm)
                                                    ? Mathf.Max(0, x.CorrectionToleranceMm) : 0);
            display = group.Members.FirstOrDefault(x => x.Visualization != ContactPreview.Deformed) ?? c;
            this.serial = serial;
            this.preview = preview;
            foreach (var profile in group.Members)
                rigs.Add(profile, new ContactRig(root, profile, preview, proxies, bindings));
            bool Valid(SMR r)
            {
                var surface = ContactGroup.ResolveSurface(r, root, proxies);
                return surface != null && surface.sharedMesh != null && surface.sharedMesh.vertexCount > 0;
            }
            var inners = c.AllInnerMeshes().Where(Valid).Distinct().ToArray();
            if (c.AdditionalLayers.Count > 0)
            {
                var assigned = new HashSet<SMR>(c.InnerMeshes.Where(Valid));
                foreach (var layer in c.AdditionalLayers)
                    if (layer != null)
                        foreach (var r in layer.Meshes.Where(Valid).Distinct())
                            if (!assigned.Add(r))
                                throw new InvalidOperationException($"Contact Deformation: {r.name} appears on multiple layers.");
            }
            var outers = group.Members.SelectMany(ContactGroup.ActiveOuters).Where(Valid).Distinct().ToArray();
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
            animation = new ContactAnimation(c, root, inners, outers, services, proxies != null, group);
            SurfaceOutput Wrap(SMR r) => new SurfaceOutput(r, proxies == null ? r : proxies[r])
                { SkinAliases = bindings?.Aliases(r) };
            inside = inners.Where(r => c.LayerOf(r) == 0 || animation.Groups.ContainsKey(r)).Select(Wrap).ToArray();
            layers = inside.Select(o => c.LayerOf(o.Original)).ToArray();
            gates = inside.Select(o => animation.Groups.TryGetValue(o.Original, out int gate) ? gate : 0).ToArray();
            outside = outers.Where(animation.Groups.ContainsKey).Select(Wrap).ToArray();
            // Each pressing layer has two roles but exactly one output.
            // Append its loads after the independent garments so the existing
            // layer gate also controls every pressure term it generates.
            pressing = Enumerable.Range(0, inside.Length)
                .Where(i => layers[i] > 0 && c.AdditionalLayers[layers[i] - 1].PressureWeightFor(inside[i].Original) > 0)
                .ToArray();
            profiles = outside.Select(o => group.Owners[o.Original]).Concat(Enumerable.Repeat(c, pressing.Length)).ToArray();
            Outputs.AddRange(inside);
            Outputs.AddRange(outside);
            if (group.FollowerSources.Count != 0)
            {
                foreach (var profile in group.Members)
                {
                    var conflict = ContactGroup.FollowerConflict(profile);
                    if (conflict != null)
                        throw new InvalidOperationException("Contact Deformation: " + conflict);
                }
                var sources = Outputs.ToDictionary(o => o.Original);
                followers = new Dictionary<SurfaceOutput, List<Follower>>();
                foreach (var pair in group.FollowerSources)
                {
                    if (!sources.TryGetValue(pair.Value, out var source) || !Valid(pair.Key))
                        continue;
                    if (!followers.TryGetValue(source, out var list))
                        followers.Add(source, list = new List<Follower>());
                    var target = Wrap(pair.Key);
                    source.DrivesFollowers = true;
                    list.Add(new Follower { Output = target });
                    Outputs.Add(target);
                }
            }
            if (animation.Poses.Count > 1 && preview == null)
                restFits = new GarmentFit.Reference[profiles.Length];
        }

        internal void Prepare(ContactTopology plan)
        {
            Prepared = plan;
            if (inside.Length == 0 || profiles.Length == 0 || inside.All(o => plan.Deferred(o.Original)?.Length == 0))
                return;
            try
            {
                using var visible = new SkinnedSurface.VisiblePose();
                foreach (var o in inside)
                    o.HiddenPalette = visible.Sample(o.Renderer);
                foreach (var o in outside)
                    o.HiddenPalette = visible.Sample(o.Renderer);
                Subdivide(true, default).GetAwaiter().GetResult();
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

        internal void Run() => RunCore(default).GetAwaiter().GetResult();

        internal async ValueTask RunCore(PreviewWork work)
        {
            TrianglesAdded = Prepared?.Added ?? 0;
            if (inside.Length == 0)
                return;
            bool hasContact = outside.Length != 0 || layers.Any(l => l > 0);
            if (!hasContact && (preview == null || display.Visualization != ContactPreview.Softness))
                return;
            try
            {
                using var visible = new SkinnedSurface.VisiblePose();
                foreach (var o in Outputs)
                    o.HiddenPalette = visible.Sample(o.Renderer);
                if (!hasContact)
                {
                    foreach (var o in inside)
                    {
                        var g = new SurfaceGraph(o.Renderer, c.IgnoreCollapsedInnerFaces);
                        Colorize(o, new ContactSurface(g, o.Original, rigs[display], display, true, preview), null);
                    }
                    return;
                }
                if (profiles.Length != 0 && group.Budget > TrianglesAdded)
                    await Subdivide(false, work);
                if (animation.Poses.Count > 1)
                    pressure = new ContactPressureCache();
                foreach (var pose in animation.Poses)
                {
                    if (currentRange != pose.Range)
                    {
                        FlushRange();
                        currentRange = pose.Range;
                    }
                    pose.Apply();
                    try
                    {
                        await Evaluate(pose, null, work);
                        await work.Checkpoint();
                        Emit(pose);
                        Poses++;
                    }
                    finally
                    {
                        shadingPoses.Clear();
                        pose.Reset();
                    }
                }
                FlushRange();
                // Base offsets are applied only after all samples have been solved.
                foreach (var pair in baseline)
                    if (pair.Key.Item2 == 0)
                    {
                        pair.Key.Item1.Write(pair.Value, null);
                        await work.Checkpoint();
                    }
                foreach (var pair in unconditional)
                    pair.Key.CommitFrame(pair.Value, null);
                unconditional.Clear();
                if (followers != null && c.AdaptSkinWeights)
                    FitFollowerSkin();
                foreach (var o in Outputs)
                {
                    // Keep the meshes sampled by all poses unchanged until the
                    // last correction has been converted through inverse skinning.
                    if (o.Skin != null)
                    {
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        o.Skin.Commit(o);
                        ReweightedVertices += o.Skin.Changed;
                        WeightMilliseconds += timer.ElapsedMilliseconds;
                        o.Skin = null;
                    }
                    o.Finish();
                    await work.Checkpoint();
                }
                GeneratedLayers = animation.Bind(bindings);
                ReusedPatches = pressure?.Hits ?? 0;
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
            finally
            {
                pressure = null;
                projections.Clear();
                fixedBodies.Clear();
                fitted.Clear();
                trees.Clear();
                if (restFits != null) Array.Clear(restFits, 0, restFits.Length);
            }
        }

        private async ValueTask Subdivide(bool preparing, PreviewWork work)
        {
            int remaining = group.Budget - TrianglesAdded;
            int levels = preparing ? 1 : group.Levels;
            var patches = new HashSet<long>[inside.Length];
            for (int level = 0; level < levels && remaining > 0; level++)
            {
                var split = new AdaptiveSubdivision[inside.Length];
                for (int i = 0; i < split.Length; i++)
                {
                    split[i] = new AdaptiveSubdivision(new SurfaceGraph(inside[i].Renderer, c.IgnoreCollapsedInnerFaces));
                    split[i].PreviousQuads = patches[i];
                    await work.Checkpoint();
                }
                foreach (var pose in animation.Poses)
                {
                    pose.Apply();
                    try
                    {
                        await Evaluate(pose, split, work, level);
                    }
                    finally
                    {
                        pose.Reset();
                    }
                }
                int start = remaining;
                projections.Clear();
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
                await work.Checkpoint();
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
                await work.Checkpoint();
                if (start == remaining && !(level == 0 && TrianglesAdded > 0))
                    break;
                fixedBodies.Clear();
            }
            TrianglesAdded = group.Budget - remaining;
            if (preparing)
                Prepared.Added = TrianglesAdded;
        }

        private async ValueTask Evaluate(ContactAnimation.Pose pose, AdaptiveSubdivision[] split,
                                         PreviewWork work, int level = 0)
        {
            bool fitNeeded = !fitted.TryGetValue(pose, out var shells);
            ContactSurface Snapshot(SurfaceOutput o, ContactDeformation profile, bool inner,
                                    SurfaceGraph existing = null)
            {
                bool constant = inner && animation.Poses.Count > 1 && !pose.Changes(o.Renderer);
                if (constant && fixedBodies.TryGetValue((o, profile), out var found))
                    return found;
                var g = existing ?? new SurfaceGraph(o.Renderer, inner && profile.IgnoreCollapsedInnerFaces);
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
            GarmentFit Fit(int slot, SurfaceOutput output, ContactSurface[] supports, int gate,
                           SurfaceNormalField previous, ContactDragPreview drag, SurfaceGraph graph = null)
            {
                var profile = profiles[slot];
                GarmentFit.Reference reference = null;
                if (restFits != null && drag == null && !pose.Changes(output.Renderer))
                {
                    reference = restFits[slot];
                    // Intermediate garments can be subdivided between levels.
                    if (reference == null || graph != null && reference.Source.G != graph)
                        restFits[slot] = reference = new GarmentFit.Reference(Snapshot(output, profile, false, graph), profile);
                }
                var garment = reference?.Source.ForFit() ?? Snapshot(output, profile, false, graph);
                var fit = new GarmentFit(garment, supports, profile, gate, previous, Prepared?.Loops, drag, output, reference);
                if (fit.Reused) ReusedFits++;
                return fit;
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
                    await work.Checkpoint();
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
                    var supports = bodies[profile];
                    if (gates.Any(bit => bit != 0))
                        supports = supports.Where((_, index) => gates[index] == 0).ToArray();
                    shells[i] = Fit(i, o, supports, animation.Groups[o.Original], old, Drag);
                    trees[o] = shells[i].Field;
                    await work.Checkpoint();
                }
                if (split != null)
                    fitted.Add(pose, shells);
            }
            if (split == null)
                fitted.Remove(pose);
            if (pressing.Length != 0)
            {
                // Unlike a separate outer garment a layer can be subdivided
                // between passes. Refit its current topology at each level.
                var all = new GarmentFit[profiles.Length];
                Array.Copy(shells, all, shells.Length);
                shells = all;
                for (int k = 0; k < pressing.Length; k++)
                {
                    int i = pressing[k];
                    var o = inside[i];
                    var supports = body.Where((_, j) => layers[j] < layers[i] &&
                        (gates[j] == 0 || gates[j] == gates[i])).ToArray();
                    int slot = outside.Length + k;
                    shells[slot] = Fit(slot, o, supports, gates[i], null,
                        split == null && pose.Driver == null ? Drag : null, body[i].G);
                    await work.Checkpoint();
                }
                // All fits start from the same authored pose, so a lower
                // layer's indentation is never requested a second time.
                for (int k = 0; k < pressing.Length; k++)
                {
                    int i = pressing[k];
                    var fit = shells[outside.Length + k];
                    if (fit.Field == null)
                        continue;
                    var shifted = new SurfaceGraph(body[i].G, fit);
                    foreach (var inputs in bodies.Values)
                        inputs[i] = inputs[i].WithFit(shifted);
                    if (split == null && pose.Driver == null && display.Visualization == ContactPreview.EdgeInfluence)
                        Colorize(inside[i], fit.PreviewSurface, fit.Delta, c);
                }
            }
            bool layered = layers.Any(l => l > 0);
            if (split == null && pose.Driver == null && group.Members.Any(p => rigs[p].Motion?.Count > 0))
                setup = new();
            if (split == null && followers != null)
            {
                for (int i = 0; i < inside.Length; i++)
                    PrepareFollowers(inside[i], body[i].G, pose);
                for (int j = 0; j < outside.Length; j++)
                    PrepareFollowers(outside[j], shells[j].PreviewSurface?.G, pose);
            }
            if (split == null && !layered)
                for (int i = 0; i < outside.Length; i++)
                {
                    SaveMotion(outside[i], 0, pose, shells[i].Delta);
                    Colorize(outside[i], shells[i].PreviewSurface, shells[i].Delta, profiles[i]);
                }
            var projected = split == null ? new SurfaceContact[body.Length][] : null;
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
                    var surface = bodies[p][i];
                    if (shells[j].Layer > 0 && layers[i] >= shells[j].Layer)
                    {
                        // A peer or the pressing surface itself is never a receiver.
                        if (split == null)
                            planes[j] = new SurfaceContact { Body = surface, Profile = p };
                        continue;
                    }
                    ContactProjection reference = null;
                    if (animation.Poses.Count > 1 && surface.G.HasSurface && shells[j].Field != null)
                    {
                        if (pose.Driver == null)
                            projections[(i, j)] = reference = new ContactProjection(surface, shells[j], p, split != null);
                        else
                            projections.TryGetValue((i, j), out reference);
                    }
                    var contact = planes[j] = SurfaceContact.Find(surface, shells[j], p, split != null, reference);
                    ReusedFaces += contact.ReusedFaces;
                    ReusedPlanes += contact.ReusedPlanes;
                    await work.Checkpoint();
                }
                if (split != null)
                {
                    // Each profile requests detail on the same undivided surface.
                    // AdaptiveSubdivision keeps the highest request per edge.
                    foreach (var requests in planes.Where(x => x != null).GroupBy(x => x.Profile))
                    {
                        split[i].SelectContact(bodies[requests.Key][i], requests.ToArray(), requests.Key, level);
                        await work.Checkpoint();
                    }
                    continue;
                }
                projected[i] = planes;
            }
            if (split != null)
                return;
            var shown = bodies[display];
            if (layered)
                await SolveMasks(pose, body, shown, shells, projected, 0, true, work);
            else
                for (int i = 0; i < body.Length; i++)
                {
                    await SolveMasks(pose, new[] { body[i] }, new[] { shown[i] }, shells,
                                     new[] { projected[i] }, i, false, work);
                    await work.Checkpoint();
                }
            if (c.AdaptSkinWeights && pose.Driver == null)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var fields = new List<ContactWeightField>();
                // A later component can request stabilization on a shared
                // lining. Use one joint-label space for all of its layers.
                var receiver = group.Members.FirstOrDefault(p => p.StabilizeNarrowGaps && rigs[p].BoneField != null) ?? c;
                for (int i = 0; i < inside.Length; i++)
                {
                    var input = bodies[receiver][i];
                    var pins = bodies.Count > 1 ? (float[])input.Pin.Clone() : null;
                    if (pins != null)
                        foreach (var other in bodies.Values)
                            for (int v = 0; v < pins.Length; v++)
                                pins[v] = Mathf.Max(pins[v], other[i].Pin[v]);
                    fields.Add(new ContactWeightField(inside[i], input, layers[i], gates[i],
                                                       receiver.GetFitGapMm(inside[i].Original), baseline, pins,
                                                       rigs[receiver].BoneField, receiver, rigs[receiver].Motion));
                }
                for (int j = 0; j < outside.Length; j++)
                    fields.Add(new ContactWeightField(outside[j], shells[j].PreviewSurface, int.MaxValue,
                                                       shells[j].Group, profiles[j].ClearanceMm, baseline,
                                                       boneField: rigs[profiles[j]].BoneField, profile: profiles[j],
                                                       motion: rigs[profiles[j]].Motion));
                ContactWeightField.Solve(fields, animation);
                WeightMilliseconds += timer.ElapsedMilliseconds;
                if (setup != null)
                {
                    var rows = setup;
                    setup = null;
                    // Rebuild only terms affected by release. A gated layer
                    // may have no setup contribution for mask zero.
                    foreach (var row in rows)
                        if (row.output.Release != null && row.terms?.Count > 0) row.terms.Clear();
                    foreach (var row in rows)
                        if (row.output.Release == null)
                            EmitMotion(row.output, row.mask, pose, row.motion, row.terms,
                                       row.terms == null ? row.motion : row.terms[row.mask]);
                        else SaveMotion(row.output, row.mask, pose, row.motion, row.terms);
                }
            }
        }

        private void StoreSolve(ContactAnimation.Pose pose, int i, ContactSurface shown,
                                ContactMotion result, int mask, Dictionary<int, Vector3[]> terms)
        {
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
            Colorize(inside[i], shown, result.Delta);
            SaveMotion(inside[i], mask, pose, result.Delta, terms);
        }

        private async ValueTask SolveMasks(ContactAnimation.Pose pose, ContactSurface[] body, ContactSurface[] shown,
                                           GarmentFit[] shells, SurfaceContact[][] planes, int first, bool layered,
                                           PreviewWork work)
        {
            var inputs = new ContactSolveInputs(c, body, shells, profiles, planes, layered ? layers : null,
                                                layered ? gates : null);
            var combinations = Combinations(body, shells, planes).ToList();
            if (pose.Driver != null)
                foreach (var key in baseline.Keys)
                    if ((layered ? inside.Contains(key.Item1) : key.Item1 == inside[first]) &&
                        !combinations.Contains(key.Item2))
                        combinations.Add(key.Item2);
            if (layered || pose.Driver != null)
                combinations.Sort();
            if (pose.ForbiddenGates != 0)
                UnreachableCombinations += combinations.RemoveAll(mask => (pose.ForbiddenGates & mask) != 0);

            // A pose which only changes hidden linings cannot change the fit.
            // Its earlier terms still contribute to larger visible combinations.
            int required = animation.RequiredGroups(pose);
            bool Reuse(int mask)
            {
                if (required == 0 || (mask & required) != 0)
                    return false;
                for (int i = 0; i < body.Length; i++)
                    if (inputs.HasBody(i, mask) && !baseline.ContainsKey((inside[first + i], mask)))
                        return false;
                return true;
            }

            var solver = new ContactMaskSolver(inputs, first, pose.Driver == null, preview == null, pressure,
                                               Drag == null ? Cache : null);
            foreach (int mask in combinations)
                if (!Reuse(mask))
                    solver.Schedule(mask);

            var terms = new Dictionary<int, Vector3[]>[body.Length];
            for (int i = 0; i < body.Length; i++)
                terms[i] = new Dictionary<int, Vector3[]>();
            var garmentTerms = new Dictionary<int, Vector3[]>[layered ? outside.Length : 0];
            for (int j = 0; j < garmentTerms.Length; j++)
                garmentTerms[j] = new Dictionary<int, Vector3[]>();
            CachedMasks += solver.Hits;
            for (int k = 0; k < combinations.Count; k++)
            {
                int mask = combinations[k];
                if (!solver.Scheduled(mask))
                {
                    ReusedSolves++;
                    for (int i = 0; i < body.Length; i++)
                        ReuseTerm(inside[first + i], mask, terms[i]);
                    for (int j = 0; j < garmentTerms.Length; j++)
                    {
                        if (mask == 0 && shells[j].Group != 0)
                            SaveGarment(pose, mask, j, shells[j], null, garmentTerms[j]);
                        else
                            ReuseTerm(outside[j], mask, garmentTerms[j]);
                    }
                    continue;
                }
                solver.PrepareWindow(combinations, k);
                var motions = await solver.Solve(mask, work);
                for (int j = 0; j < garmentTerms.Length; j++)
                    SaveGarment(pose, mask, j, shells[j], motions.Releases[j], garmentTerms[j]);
                if (motions.GapError > MaxResidual)
                {
                    MaxResidual = motions.GapError;
                    worstSample = "Check the layer gaps, pins and maximum indentation.";
                }
                for (int i = 0; i < body.Length; i++)
                {
                    var result = motions.Bodies[i];
                    if (result.Delta == null)
                        continue;
                    if (mask == 0 && pose.Driver == null)
                        Drag?.Body(inside[first + i], solver.Active.Bodies[i], shells,
                                   solver.Active.Projected[i], solver.Solutions[i]);
                    StoreSolve(pose, first + i, shown[i], result, mask, terms[i]);
                }
                if (layered && Drag != null && pose.Driver == null && mask == 0)
                    Drag.Stack = solver.Draft();
            }
        }

        // Subtract lower-order switch effects in the original order. The input
        // may be shared with another mask, a cached solution or the initial fit.
        private static Vector3[] Contribution(Vector3[] motion, int mask, Dictionary<int, Vector3[]> terms)
        {
            var result = motion;
            foreach (var other in terms)
            {
                if ((other.Key & mask) != other.Key)
                    continue;
                if (result == motion)
                    result = (Vector3[])motion.Clone();
                for (int v = 0; v < result.Length; v++)
                    result[v] -= other.Value[v];
            }
            terms.Add(mask, result);
            return result;
        }

        // Preserve the ordinary fit at mask zero. A switched lining can also
        // change the outer garment, so its release needs the same combination
        // terms as the body, including cancellation in a sampled shape pose.
        private void SaveGarment(ContactAnimation.Pose pose, int mask, int j, GarmentFit shell, Vector3[] motion,
                                  Dictionary<int, Vector3[]> terms)
        {
            bool active = (mask & shell.Group) == shell.Group;
            if (!active && mask != 0)
                return;
            var output = outside[j];
            if (mask == 0)
            {
                motion ??= shell.Delta;
                SaveMotion(output, 0, pose, motion, terms);
                Colorize(output, shell.PreviewSurface, motion, profiles[j]);
                return;
            }
            if (motion == null && terms.Count == 1 && terms[0] == shell.Delta &&
                (pose.Driver == null || !baseline.ContainsKey((output, mask))))
                return;
            SaveMotion(output, mask, pose, motion ?? shell.Delta, terms);
        }

        private void FitFollowerSkin()
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            foreach (var pair in followers)
            {
                if (pair.Key.Skin == null)
                    continue;
                foreach (var follower in pair.Value)
                {
                    var target = follower.Output;
                    if (target.Result == null)
                        continue;
                    target.Skin = ContactSkin.Read(target);
                    if (target.Skin != null)
                        follower.Binding.FitSkin(target.Skin, pair.Key.Skin);
                }
            }
            WeightMilliseconds += timer.ElapsedMilliseconds;
        }

        private void PrepareFollowers(SurfaceOutput source, SurfaceGraph graph, ContactAnimation.Pose pose)
        {
            if (!followers.TryGetValue(source, out var list))
                return;
            graph = graph.Unfitted ?? graph;
            foreach (var f in list)
            {
                f.Terms.Clear();
                f.Pose = graph.P;
                if (pose.Driver != null || !graph.HasSurface)
                    continue;
                SkinnedSurface.BakeWorld(f.Output.Renderer, out var positions, out _);
                f.Binding = new SurfaceBinding(graph.Field, graph.P, graph.ContactTriangles, positions, graph.Rep);
            }
        }

        private void ReuseTerm(SurfaceOutput source, int mask, Dictionary<int, Vector3[]> terms)
        {
            if (baseline.TryGetValue((source, mask), out var term))
                terms.Add(mask, term);
            if (followers != null && followers.TryGetValue(source, out var list))
                foreach (var f in list)
                    if (baseline.TryGetValue((f.Output, mask), out term))
                        f.Terms.Add(mask, term);
        }

        private void SaveMotion(SurfaceOutput source, int mask, ContactAnimation.Pose pose, Vector3[] motion,
                                Dictionary<int, Vector3[]> terms = null)
        {
            if (setup != null)
            {
                var raw = terms == null ? motion : Contribution(motion, mask, terms);
                if (animation.TryOutputGate(source.Original, mask, pose, out _)) baseline[(source, mask)] = raw;
                setup.Add((source, mask, motion, terms));
                return;
            }
            if (source.Release != null) motion = source.Release.Apply(motion);
            var term = terms == null ? motion : Contribution(motion, mask, terms);
            EmitMotion(source, mask, pose, motion, terms, term);
        }

        private void EmitMotion(SurfaceOutput source, int mask, ContactAnimation.Pose pose, Vector3[] motion,
                                Dictionary<int, Vector3[]> terms, Vector3[] term)
        {
            if (!animation.TryOutputGate(source.Original, mask, pose, out int gate))
                return;
            Save(source, mask, pose, term, gate);
            if (followers == null || !followers.TryGetValue(source, out var list))
                return;
            foreach (var f in list)
            {
                if (f.Binding == null)
                    continue;
                // Offset rotation is nonlinear. Evaluate the full contact first,
                // then decompose the follower's own switch interaction terms.
                var moved = new Vector3[f.Output.Source.vertexCount];
                f.Binding.Transfer(f.Pose, motion, moved);
                if (pose.Driver == null && mask == 0)
                    Drag?.Follow(source, f.Output, f.Binding, f.Pose, motion, moved);
                Save(f.Output, mask, pose, terms == null ? moved : Contribution(moved, mask, f.Terms), gate);
            }
        }

        private IEnumerable<int> Combinations(ContactSurface[] surfaces, GarmentFit[] shells, SurfaceContact[][] contacts)
        {
            yield return 0;
            var flags = shells.Where((s, i) => s.Group != 0 && (s.Movable != null || contacts.Any(rows => rows[i].Planes.Length != 0)))
                              .Select(s => s.Group).Concat(gates.Where(x => x > 0)).Distinct().OrderBy(x => x).ToArray();
            if (flags.Length == 0)
                yield break;
            if (flags.Length == 1)
            {
                yield return flags[0];
                yield break;
            }
            var neighbors = new int[flags.Length];
            ContactFootprints.AddPressureEdges(flags, neighbors, surfaces, shells, contacts, profiles);
            ContactFootprints.AddLayerEdges(flags, neighbors, layers, gates, surfaces, shells, contacts, profiles, c);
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
                next = animation.Compatible(mask, next & ~mask);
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

        private void Save(SurfaceOutput o, int mask, ContactAnimation.Pose pose, Vector3[] data, int outputMask)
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
            // Keep each independent effect intact. Only its residual relative
            // to the sum of the contributing effects can consume the budget.
            bool interaction = mask != 0 && (pose.Driver != null || (mask & (mask - 1)) != 0);
            if (!shadingPoses.TryGetValue(o, out var shading))
                shadingPoses.Add(o, shading = new SurfaceOutput.ShadingPose());
            var frame = o.PrepareFrame(data, true, interaction ? toleranceMm : 0, shading);
            if (frame == null)
                return;
            var target = (o, outputMask);
            if (pending.TryGetValue(target, out var accumulated))
            {
                accumulated.Add(frame);
                FoldedFrames++;
            }
            else
                pending.Add(target, frame);
        }

        private void Emit(ContactAnimation.Pose pose)
        {
            foreach (var item in pending)
            {
                var (o, mask) = item.Key;
                if (currentRange != null)
                {
                    var frame = new SurfaceOutput.Frame.Sample(item.Value);
                    if (frame.IsEmpty)
                        continue;
                    if (!samples.TryGetValue(item.Key, out var track))
                        samples.Add(item.Key, track = new SurfaceOutput.Frame.Sample[currentRange.Weights.Length]);
                    track[pose.FrameIndex] = frame;
                    continue;
                }
                if (item.Value.Empty())
                    continue;
                if (mask == 0 && pose.Driver == null)
                {
                    unconditional.Add(o, item.Value);
                    FoldedFrames++;
                    continue;
                }
                o.CommitFrame(item.Value, Register(o, mask, pose, Poses));
                ShapeFrames++;
            }
            pending.Clear();
        }

        private void FlushRange()
        {
            SurfaceOutput.Frame scratch = null;
            foreach (var item in samples)
            {
                var (o, mask) = item.Key;
                string label = Register(o, mask, currentRange.Ramp, Poses - 1);
                int count = o.Result.vertexCount;
                // Missing terms include returns to setup and masks that only
                // interact at some poses. Write explicit zeroes at those knots.
                for (int i = 1; i < item.Value.Length; i++)
                {
                    o.CommitFrame(item.Value[i].Expand(ref scratch, count), label, currentRange.Weights[i]);
                    ShapeFrames++;
                }
            }
            samples.Clear();
            currentRange = null;
        }

        private string Register(SurfaceOutput o, int mask, ContactAnimation.Pose pose, int sample)
        {
            string label = $"__MFD_{serial}_{mask}_{sample}";
            while (o.Result.GetBlendShapeIndex(label) >= 0)
                label += "_";
            Shapes++;
            if (!bindings.TryGetValue((mask, pose), out var list))
                bindings[(mask, pose)] = list = new List<(SMR, string)>();
            list.Add((o.Renderer, label));
            return label;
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
