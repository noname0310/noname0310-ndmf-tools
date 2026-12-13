using System;
using System.Collections.Generic;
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
        private readonly bool rest, warnings;
        private readonly ContactPressureCache pressure;
        private readonly ContactSolveCache cache;
        private readonly ContactSolveKeys keys;
        private readonly Dictionary<int, (Hash128 key, ContactMotions hit)> jobs = new();
        private readonly Dictionary<(int surface, int mask), int> uses = new();
        private readonly Dictionary<(int surface, int mask), ContactSolution> saved = new();
        private readonly List<SurfaceContact>[] contacts;
        private LayerCoupling coupling;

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
            warnings = build;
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

        private ContactSolution Pressure(int i, int mask)
        {
            var patch = (surface: i, mask: mask & relevant[i]);
            var sets = contacts[i];
            if (!saved.TryGetValue(patch, out var solution))
            {
                var body = sets.Count == 0 ? inputs.Bodies[i] : sets[0].Body;
                var profile = sets.Count == 0 ? inputs.Settings : sets[0].Profile;
                bool recover = !inputs.Layered || inputs.Levels[i] == 0;
                solution = pressure == null
                               ? new ContactSolution(new ContactSolver(body, sets, profile, recover))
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

        internal ContactMotions Solve(int mask)
        {
            var job = jobs[mask];
            jobs.Remove(mask);
            if (job.hit != null)
                return job.hit;
            for (int i = 0; i < inputs.Bodies.Length; i++)
            {
                var sets = contacts[i];
                sets.Clear();
                Solutions[i] = null;
                if (!inputs.HasBody(i, mask))
                    continue;
                for (int j = 0; j < inputs.Shells.Length; j++)
                    if (inputs.HasShell(j, mask) && inputs.HasPressure(i, j))
                        sets.Add(inputs.Projected[i][j]);
                if (inputs.Layered || sets.Count != 0)
                    Solutions[i] = Pressure(i, mask);
            }
            var releases = inputs.Layered ? new Vector3[inputs.Shells.Length][] : Array.Empty<Vector3[]>();
            float gap = 0;
            if (inputs.Layered)
            {
                coupling ??= new LayerCoupling(inputs.Settings, inputs.Bodies, inputs.Levels, inputs.Gates);
                bool checkPull = false;
                for (int j = 0; j < inputs.Shells.Length; j++)
                    checkPull |= inputs.HasShell(j, mask) && inputs.Shells[j].Movable != null;
                gap = coupling.Solve(mask, Solutions, contacts, checkPull);
                for (int j = 0; j < inputs.Shells.Length; j++)
                {
                    var shell = inputs.Shells[j];
                    if (!inputs.HasShell(j, mask))
                        continue;
                    var motion = releases[j] = GarmentClearance.Release(shell, coupling.Settled, inputs.Profiles[j]);
                    if (motion != null && warnings)
                        GarmentClearance.UpdateWarnings(shell, motion, j, Solutions, contacts, inputs.Projected);
                }
            }
            var result = new ContactMotions(Solutions, releases, gap);
            cache?.Store(job.key, result);
            return result;
        }
    }
}
