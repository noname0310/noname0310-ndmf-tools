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
        private readonly Dictionary<int, (Hash128 key, ContactMotions hit)> jobs = new();
        private readonly Dictionary<(int surface, int mask), int> uses = new();
        private readonly Dictionary<(int surface, int mask), ContactSolution> saved = new();
        private readonly Dictionary<int, ContactSolveInputs> prepared = new();

        private const int WindowWidth = 4;
        // A workspace owns all writes for a single mask. Posed fields and
        // projections are shared read-only. Keep Unity settings, pressure
        // ownership, warnings and publication on the calling thread.
        private sealed class Workspace
        {
            internal readonly List<SurfaceContact>[] Contacts;
            internal readonly ContactSolution[] Solutions;
            internal ContactSolveInputs Active;
            internal LayerCoupling Coupling;
            internal FoldClearance.Pass Clearance;
            internal Vector3[][] Releases;
            internal float Gap;

            internal Workspace(ContactSolveInputs inputs)
            {
                Contacts = new List<SurfaceContact>[inputs.Bodies.Length];
                Solutions = new ContactSolution[inputs.Bodies.Length];
                for (int i = 0; i < Contacts.Length; i++)
                    Contacts[i] = new List<SurfaceContact>(inputs.Shells.Length);
            }
        }

        private readonly Workspace primary;
        private readonly Dictionary<int, Workspace> ready = new();
        private Workspace[] workers;
        private GarmentClearance.Limits[] limits;
        private Workspace current;
        internal ContactSolveInputs Active => current.Active;
        internal ContactSolution[] Solutions => current.Solutions;
        internal LayerCoupling.Draft Draft() => new LayerCoupling.Draft(current.Coupling, Solutions);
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
            current = primary = new Workspace(inputs);
            relevant = new int[inputs.Bodies.Length];
            for (int i = 0; i < inputs.Bodies.Length; i++)
            {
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

        // Look ahead within one pose. Preserve fold selection, pressure
        // ownership and emission order. Cache hits require no workspace.
        internal void PrepareWindow(IReadOnlyList<int> order, int start)
        {
            if (!building || pressure == null || prepared.Count != 0 || jobs.Count < 2 ||
                jobs[order[start]].hit != null ||
                Environment.ProcessorCount < 2) return;
            // Preserve the small-machine budget. On larger machines allow
            // more than one dense patch per batch, capped at 192 MiB.
            long budget = Mathf.Clamp(SystemInfo.systemMemorySize / 256, 64, 192) * 1024L * 1024;
            int width = Math.Min(WindowWidth, Environment.ProcessorCount);
            if (inputs.Layered)
            {
                // Limit additional live pose data, layer graphs and BVH copies.
                long bytes = 1;
                foreach (var b in inputs.Bodies) bytes += 256L * b.G.Count + 80L * b.G.ContactTriangles.Length;
                foreach (var shell in inputs.Shells) bytes += 64L * shell.Fitted.Length;
                width = (int)Math.Min(width, 1 + 128L * 1024 * 1024 / bytes);
            }
            var masks = new List<int>(width);
            var pending = new List<(int surface, int mask, List<SurfaceContact> sets, long bytes)>();
            folds ??= new ContactFoldDirections(inputs);
            for (int k = start; k < order.Count && prepared.Count < width; k++)
            {
                int mask = order[k];
                if (!jobs.TryGetValue(mask, out var job) || job.hit != null) continue;
                var active = folds.ForMask(mask);
                prepared.Add(mask, active);
                masks.Add(mask);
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
                    if (bytes > budget) continue;
                    saved.Add(patch, null); // reserve the first consumer of this pressure patch
                    pending.Add((i, patch.mask, sets, bytes));
                }
            }
            // A mask can contain several small linings and a much larger body.
            // Batch the same surface across masks, so large solves can overlap.
            // The rest pose populates a bounded cache in original consumer order.
            if (!rest) pending.Sort((a, b) => a.surface != b.surface
                ? a.surface.CompareTo(b.surface) : a.mask.CompareTo(b.mask));
            int first = 0;
            while (first < pending.Count)
            {
                int end = first;
                long estimate = 0;
                while (end < pending.Count && estimate + pending[end].bytes <= budget)
                    estimate += pending[end++].bytes;
                RunBatch(first, end);
                first = end;
            }

            SettleWindow(masks);

            void RunBatch(int begin, int end)
            {
                var batch = new ContactSolver.Batch();
                var solvers = new ContactSolver[end - begin];
                for (int k = begin; k < end; k++)
                {
                    var (i, _, sets, _) = pending[k];
                    bool recover = !inputs.Layered || inputs.Levels[i] == 0;
                    solvers[k - begin] = batch.Prepare(sets[0].Body, sets, sets[0].Profile, recover);
                }
                batch.Run();
                for (int k = begin; k < end; k++)
                {
                    var (i, mask, sets, _) = pending[k];
                    saved[(i, mask)] = pressure.Publish(i + firstSurface, mask, rest, sets, solvers[k - begin]);
                }
            }
        }

        private async ValueTask<ContactSolution> Pressure(int i, int mask, ContactSolveInputs active,
                                                          List<SurfaceContact> sets, PreviewWork work)
        {
            var patch = (surface: i, mask: mask & relevant[i]);
            if (!saved.TryGetValue(patch, out var solution))
            {
                var body = sets.Count == 0 ? active.Bodies[i] : sets[0].Body;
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

        private async ValueTask PrepareMask(Workspace slot, int mask, ContactSolveInputs active, PreviewWork work)
        {
            if (slot.Active != active)
            {
                slot.Active = active;
                slot.Coupling = null;
            }
            for (int i = 0; i < inputs.Bodies.Length; i++)
            {
                var sets = slot.Contacts[i];
                sets.Clear();
                slot.Solutions[i] = null;
                if (!inputs.HasBody(i, mask)) continue;
                Gather(active, i, mask, sets);
                if (inputs.Layered || sets.Count != 0)
                    slot.Solutions[i] = await Pressure(i, mask, active, sets, work);
                await work.Checkpoint();
            }

            slot.Gap = 0;
            slot.Clearance ??= new FoldClearance.Pass(inputs);
            slot.Releases = inputs.Layered ? new Vector3[inputs.Shells.Length][] : Array.Empty<Vector3[]>();
            if (inputs.Layered)
            {
                slot.Coupling ??= new LayerCoupling(inputs.Settings, active.Bodies, inputs.Levels, inputs.Gates);
                limits ??= Array.ConvertAll(inputs.Profiles, p => new GarmentClearance.Limits(p));
            }
        }

        private void SettleWindow(List<int> masks)
        {
            if (masks.Count < 2 || !inputs.Layered) return;
            // The layer solver can visit any supporting surface. Materialize
            // lazy BVHs once before worker threads read them.
            foreach (var body in inputs.Bodies)
            {
                _ = body.G.Field;
                _ = body.G.Unfitted?.Field;
            }
            workers ??= new Workspace[WindowWidth];
            for (int k = 0; k < masks.Count; k++)
            {
                int mask = masks[k];
                var slot = workers[k] ??= new Workspace(inputs);
                // Build-only: the pressure cache is present and no async
                // preview checkpoint or Unity operation runs in Parallel.For.
                PrepareMask(slot, mask, prepared[mask], default).GetAwaiter().GetResult();
                ready.Add(mask, slot);
            }
            Parallel.For(0, masks.Count, k => Settle(workers[k], masks[k]));
        }

        internal async ValueTask<ContactMotions> Solve(int mask, PreviewWork work)
        {
            var job = jobs[mask];
            jobs.Remove(mask);
            if (job.hit != null) return job.hit;

            if (!ready.Remove(mask, out current))
            {
                // A hidden garment must not change how an active one moves the surface.
                folds ??= new ContactFoldDirections(inputs);
                var active = prepared.TryGetValue(mask, out var selected) ? selected : folds.ForMask(mask);
                current = primary;
                await PrepareMask(current, mask, active, work);
                if (work.Enabled && (inputs.Layered || current.Clearance.Needed))
                {
                    await Task.Run(() => Settle(current, mask));
                    work.CheckValidity();
                }
                else
                    Settle(current, mask);
            }
            prepared.Remove(mask);
            var releases = current.Releases;
            if (building)
                for (int j = 0; j < releases.Length; j++)
                    if (releases[j] != null)
                        GarmentClearance.UpdateWarnings(inputs.Shells[j], releases[j], j, Solutions,
                                                        current.Contacts, Active.Projected);
            var result = new ContactMotions(Solutions, releases, current.Gap);
            cache?.Store(job.key, result);
            return result;
        }

        private void Settle(Workspace slot, int mask)
        {
            if (!inputs.Layered)
            {
                slot.Clearance.Apply(mask, slot.Solutions, null);
                return;
            }
            bool checkPull = false;
            for (int j = 0; j < inputs.Shells.Length; j++)
                checkPull |= inputs.HasShell(j, mask) && inputs.Shells[j].Movable != null;
            slot.Gap = slot.Coupling.Solve(mask, slot.Solutions, slot.Contacts, checkPull);
            var settled = slot.Coupling.Settled;
            slot.Clearance.Apply(mask, slot.Solutions, settled);
            for (int j = 0; j < inputs.Shells.Length; j++)
                if (inputs.HasShell(j, mask))
                    slot.Releases[j] = GarmentClearance.Release(inputs.Shells[j], settled, inputs.Levels, limits[j]);
        }
    }
}
