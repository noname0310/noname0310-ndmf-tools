using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // The planner and the cache must agree on which inputs participate in
    // each solve. An independent surface uses the same model without gates.
    internal sealed class ContactSolveInputs
    {
        internal readonly ContactDeformation Settings;
        internal readonly ContactSurface[] Bodies;
        internal readonly GarmentFit[] Shells;
        internal readonly ContactDeformation[] Profiles;
        internal readonly SurfaceContact[][] Projected;
        internal readonly int[] Levels, Gates;
        internal bool Layered => Levels != null;

        internal ContactSolveInputs(ContactDeformation settings, ContactSurface[] bodies, GarmentFit[] shells,
                                    ContactDeformation[] profiles, SurfaceContact[][] projected,
                                    int[] levels = null, int[] gates = null)
        {
            Settings = settings;
            Bodies = bodies;
            Shells = shells;
            Profiles = profiles;
            Projected = projected;
            Levels = levels;
            Gates = gates;
        }

        internal bool HasBody(int i, int mask) => !Layered || (Gates[i] & mask) == Gates[i];
        internal bool HasShell(int j, int mask) => (mask & Shells[j].Group) == Shells[j].Group;

        // The independent solve also considers empty profiles when determining
        // smoothing, volume recovery and the primary surface.
        internal bool HasPressure(int i, int j) => !Layered || Projected[i][j].Planes.Length > 0;
    }

    // Plan one independent surface or one coupled stack at a sampled pose.
    // Scheduling is separate from execution so a cache hit never keeps pressure
    // scratch buffers alive or forces a layer graph to be constructed.
    internal sealed class ContactMaskSolver
    {
        private readonly ContactSolveInputs inputs;
        private readonly int[] relevant;
        private readonly int firstSurface;
        private readonly bool rest, building;
        private readonly ContactPressureCache pressure;
        private readonly ContactSolveCache cache;
        private readonly ContactSolveKeys keys;
        private ContactFoldDirections folds;
        internal ContactSolveInputs Active { get; private set; }
        private readonly Dictionary<int, (Hash128 key, ContactMotions hit)> jobs = new();
        private readonly Dictionary<(int surface, int mask), int> uses = new();
        private readonly Dictionary<(int surface, int mask), ContactSolution> saved = new();
        private readonly Dictionary<int, ContactSolveInputs> prepared = new();
        private readonly List<SurfaceContact>[] contacts;
        private LayerCoupling coupling;
        private GarmentClearance.Limits[] limits;

        // Drag previews need the uncompressed pressure state and the live graph.
        internal readonly ContactSolution[] Solutions;
        internal LayerCoupling.Draft Draft() => new LayerCoupling.Draft(coupling, Solutions);
        internal int Hits { get; private set; }

        internal ContactMaskSolver(ContactSolveInputs inputs, int firstSurface, bool rest, bool build,
                                   ContactPressureCache pressure, ContactSolveCache cache)
        {
            this.inputs = inputs;
            this.firstSurface = firstSurface;
            this.rest = rest;
            building = build;
            this.pressure = pressure;
            this.cache = build ? cache : null;
            if (this.cache != null)
                keys = new ContactSolveKeys(inputs);
            contacts = new List<SurfaceContact>[inputs.Bodies.Length];
            Solutions = new ContactSolution[inputs.Bodies.Length];
            relevant = new int[inputs.Bodies.Length];
            for (int i = 0; i < inputs.Bodies.Length; i++)
            {
                contacts[i] = new List<SurfaceContact>(inputs.Shells.Length);
                for (int j = 0; j < inputs.Shells.Length; j++)
                    if (inputs.HasPressure(i, j))
                        relevant[i] |= inputs.Shells[j].Group;
            }
        }

        internal bool Scheduled(int mask) => jobs.ContainsKey(mask);

        internal void Schedule(int mask)
        {
            var key = keys?.ForMask(mask) ?? default;
            if (cache != null && cache.TryGet(key, out var hit))
            {
                jobs.Add(mask, (key, hit));
                Hits++;
                return;
            }
            jobs.Add(mask, (key, null));
            for (int i = 0; i < inputs.Bodies.Length; i++)
                if (inputs.HasBody(i, mask))
                {
                    var patch = (surface: i, mask: mask & relevant[i]);
                    uses.TryGetValue(patch, out int count);
                    uses[patch] = count + 1;
                }
        }

        private void Gather(ContactSolveInputs active, int i, int mask, List<SurfaceContact> sets)
        {
            for (int j = 0; j < inputs.Shells.Length; j++)
                if (inputs.HasShell(j, mask) && inputs.HasPressure(i, j))
                    sets.Add(active.Projected[i][j]);
        }

        // Only look ahead within this pose. Keep the order of fold selection,
        // cache ownership, coupling and emission identical to the serial path.
        // A hit needs neither projected contact lists nor pressure scratch space.
        internal void PrepareWindow(IReadOnlyList<int> order, int start)
        {
            if (!building || pressure == null || prepared.Count != 0 || jobs.Count < 2 ||
                jobs[order[start]].hit != null ||
                Environment.ProcessorCount < 2) return;
            const long budget = 64L * 1024 * 1024;
            long estimate = 0;
            int width = Math.Min(4, Environment.ProcessorCount);
            var batch = new ContactSolver.Batch();
            var results = new List<(int surface, int mask, List<SurfaceContact> sets, ContactSolver solver)>();
            folds ??= new ContactFoldDirections(inputs);
            for (int k = start; k < order.Count && prepared.Count < width && estimate < budget; k++)
            {
                int mask = order[k];
                if (!jobs.TryGetValue(mask, out var job) || job.hit != null) continue;
                var active = folds.ForMask(mask);
                prepared.Add(mask, active);
                for (int i = 0; i < inputs.Bodies.Length; i++)
                {
                    var patch = (surface: i, mask: mask & relevant[i]);
                    if (!inputs.HasBody(i, mask) || saved.ContainsKey(patch)) continue;
                    var sets = new List<SurfaceContact>(inputs.Shells.Length);
                    Gather(active, i, mask, sets);
                    if (sets.Count == 0) continue;
                    var body = sets[0].Body;
                    var profile = sets[0].Profile;
                    var reused = pressure.Reuse(i + firstSurface, patch.mask, rest, body, sets, profile);
                    if (reused != null)
                    {
                        saved.Add(patch, reused);
                        continue;
                    }
                    // Estimate live springs, stencils, planes and working arrays.
                    // Oversized patches fall through to the ordinary single solve.
                    long bytes = 512L * body.G.Count;
                    foreach (var set in sets) bytes += 80L * set.Planes.Length;
                    estimate += bytes;
                    if (estimate > budget) break;
                    bool recover = !inputs.Layered || inputs.Levels[i] == 0;
                    saved.Add(patch, null); // reserve the first consumer of this pressure patch
                    results.Add((i, patch.mask, sets, batch.Prepare(body, sets, profile, recover)));
                }
            }
            batch.Run();
            foreach (var (i, mask, sets, solver) in results)
                saved[(i, mask)] = pressure.Publish(i + firstSurface, mask, rest, sets, solver);
        }

        private async ValueTask<ContactSolution> Pressure(int i, int mask, PreviewWork work)
        {
            var patch = (surface: i, mask: mask & relevant[i]);
            var sets = contacts[i];
            if (!saved.TryGetValue(patch, out var solution))
            {
                var body = sets.Count == 0 ? Active.Bodies[i] : sets[0].Body;
                var profile = sets.Count == 0 ? inputs.Settings : sets[0].Profile;
                bool recover = !inputs.Layered || inputs.Levels[i] == 0;
                solution = pressure == null
                               ? await ContactSolver.Pressure(body, sets, profile, recover, work)
                               : pressure.Solve(i + firstSurface, patch.mask, rest, body, sets, profile, recover);
            }
            // Coupling mutates both arrays. Only the final consumer may take ownership.
            if (--uses[patch] > 0)
            {
                saved[patch] = solution;
                return new ContactSolution(solution);
            }
            saved.Remove(patch);
            return solution;
        }

        internal async ValueTask<ContactMotions> Solve(int mask, PreviewWork work)
        {
            var job = jobs[mask];
            jobs.Remove(mask);
            if (job.hit != null)
                return job.hit;
            // A hidden garment must not change how an active one moves the
            // surface. Adapt the basis only after selecting the visible loads.
            folds ??= new ContactFoldDirections(inputs);
            var next = prepared.Remove(mask, out var selected) ? selected : folds.ForMask(mask);
            if (next != Active)
            {
                Active = next;
                coupling = null;
            }
            for (int i = 0; i < inputs.Bodies.Length; i++)
            {
                var sets = contacts[i];
                sets.Clear();
                Solutions[i] = null;
                if (!inputs.HasBody(i, mask))
                    continue;
                Gather(Active, i, mask, sets);
                if (inputs.Layered || sets.Count != 0)
                    Solutions[i] = await Pressure(i, mask, work);
                await work.Checkpoint();
            }
            var releases = inputs.Layered ? new Vector3[inputs.Shells.Length][] : Array.Empty<Vector3[]>();
            float gap = 0;
            if (inputs.Layered)
            {
                coupling ??= new LayerCoupling(inputs.Settings, Active.Bodies, inputs.Levels, inputs.Gates);
                limits ??= Array.ConvertAll(inputs.Profiles, p => new GarmentClearance.Limits(p));
                if (work.Enabled)
                {
                    gap = await Task.Run(() => Settle(mask, releases));
                    work.CheckValidity();
                }
                else
                    gap = Settle(mask, releases);

                if (building)
                    for (int j = 0; j < releases.Length; j++)
                        if (releases[j] != null)
                            GarmentClearance.UpdateWarnings(inputs.Shells[j], releases[j], j, Solutions, contacts,
                                                            Active.Projected);
            }
            var result = new ContactMotions(Solutions, releases, gap);
            cache?.Store(job.key, result);
            return result;
        }

        // Private arrays for this solve only. Unity objects, preview drafts,
        // warnings and the shared build cache stay on the calling thread.
        private float Settle(int mask, Vector3[][] releases)
        {
            bool checkPull = false;
            for (int j = 0; j < inputs.Shells.Length; j++)
                checkPull |= inputs.HasShell(j, mask) && inputs.Shells[j].Movable != null;
            float gap = coupling.Solve(mask, Solutions, contacts, checkPull);
            for (int j = 0; j < inputs.Shells.Length; j++)
                if (inputs.HasShell(j, mask))
                    releases[j] = GarmentClearance.Release(inputs.Shells[j], coupling.Settled, inputs.Levels, limits[j]);
            return gap;
        }
    }
}
