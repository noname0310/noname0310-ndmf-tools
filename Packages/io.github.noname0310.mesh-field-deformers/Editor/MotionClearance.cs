using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // One coefficient per welded vertex blends the fitted skin back towards
    // the authored one. Each point contributes one row per shared moving
    // ancestor. A vertex on a spanning strip is therefore fitted against all
    // the sheets and corners it supports, never just the last closest face.
    internal sealed class MotionClearance
    {
        internal const float ContactRadius = .003f;
        // Beyond a fraction of the search band the supporting triangle can
        // change sides in a compression fold. Leave most of that band intact.
        internal const float MaxRelease = ContactRadius * .22f;
        private const float Noise = .000025f;
        private readonly List<Constraint> points = new();
        private readonly List<Term> terms = new();

        internal readonly struct Stencil
        {
            internal readonly int A, B, C;
            internal readonly Vector3 Bary;
            internal Stencil(int a, int b, int c, Vector3 bary)
            {
                A = a;
                B = b;
                C = c;
                Bary = bary;
            }

            internal Vector3 Values(float[] x) => new(x[A], x[B], x[C]);
            internal Vector3 Point(Vector3[] p) => p[A] * Bary.x + p[B] * Bary.y + p[C] * Bary.z;

            internal void Add(float[] x, Vector3 delta)
            {
                x[A] += delta.x;
                x[B] += delta.y;
                x[C] += delta.z;
            }
        }

        internal readonly struct Term
        {
            // All three are in metres of possible normal motion. The original
            // also includes the lower surface's authored weights.
            internal readonly float Original, Fitted;
            internal readonly Vector3 Change;

            internal Term(float original, float fitted, Vector3 change)
            {
                Original = original;
                Fitted = fitted;
                Change = change;
            }

            internal float Error(Vector3 x) => Fitted + Vector3.Dot(Change, x);
        }

        private readonly struct Constraint
        {
            internal readonly Stencil Face;
            internal readonly int Start, End;
            internal readonly Vector3 Gain;
            internal readonly float Gap, Existing, Fitted;
            internal bool AtRisk => Fitted > Noise && Fitted - Gap > Existing + Noise;

            internal Constraint(Stencil face, int start, int end, Vector3 gain, float gap, float existing,
                                float fitted)
            {
                Face = face;
                Start = start;
                End = end;
                Gain = gain;
                Gap = gap;
                Existing = existing;
                Fitted = fitted;
            }
        }

        internal int Count => points.Count;
        internal int Begin => terms.Count;
        internal void Add(Term term) => terms.Add(term);

        internal void Constrain(Stencil face, int start, Vector3 gain, float gap, float originalGap)
        {
            float before = 0, fitted = 0;
            for (int j = start; j < terms.Count; j++)
            {
                before += Mathf.Abs(terms[j].Original);
                fitted += Mathf.Abs(terms[j].Fitted);
            }
            // Preserve intentional intersections. A margin already provided by
            // the artist counts towards the estimate instead of being added twice.
            float existing = Mathf.Max(0, before - originalGap);
            bool risk = fitted > Noise && fitted - gap > existing + Noise;
            if (!risk)
            {
                // A currently safe row still limits how far its corners may
                // move to improve other, overlapping supports.
                bool affected = false;
                for (int j = start; j < terms.Count; j++)
                    affected |= terms[j].Change.sqrMagnitude > 1e-14f;
                if (!affected)
                {
                    terms.RemoveRange(start, terms.Count - start);
                    return;
                }
            }
            points.Add(new Constraint(face, start, terms.Count, risk ? gain : Vector3.zero, gap, existing, fitted));
        }

        // Minimize squared relative travel on every contact support, plus a
        // small penalty for departing from the fitted skin. A diagonal bound
        // from the absolute row sum majorizes the full normal matrix. A sweep
        // only needs two vertex arrays, regardless of the number of joints.
        internal void FitWeights(float[] retain)
        {
            var slope = new float[retain.Length];
            var scale = new float[retain.Length];
            for (int pass = 0; pass < 6; pass++)
            {
                System.Array.Clear(slope, 0, slope.Length);
                foreach (var p in points)
                {
                    if (!p.AtRisk) continue;
                    var x = p.Face.Values(retain);
                    for (int j = p.Start; j < p.End; j++)
                    {
                        var term = terms[j];
                        var d = term.Change;
                        p.Face.Add(slope, d * term.Error(x));
                        if (pass == 0)
                        {
                            var abs = new Vector3(Mathf.Abs(d.x), Mathf.Abs(d.y), Mathf.Abs(d.z));
                            p.Face.Add(scale, abs * (abs.x + abs.y + abs.z));
                        }
                    }
                }
                for (int i = 0; i < scale.Length; i++)
                    if (scale[i] > 0)
                        retain[i] = Mathf.Clamp01((retain[i] - slope[i] / scale[i]) / 1.1f);
            }

            // Bound each corner independently by the remaining slack, even
            // if another constraint later scales its neighbours back to zero.
            // The norm of an affine function is convex, so checking all eight
            // corners of this three-coefficient box bounds its interior too.
            foreach (var p in points)
            {
                var x = p.Face.Values(retain);
                if (x.sqrMagnitude == 0) continue;
                float ceiling = Mathf.Max(p.Fitted, p.Gap + p.Existing) + Noise;
                float max = 0;
                for (int bits = 1; bits < 8; bits++)
                {
                    var subset = new Vector3((bits & 1) != 0 ? x.x : 0, (bits & 2) != 0 ? x.y : 0,
                                             (bits & 4) != 0 ? x.z : 0);
                    float value = 0;
                    for (int j = p.Start; j < p.End; j++) value += Mathf.Abs(terms[j].Error(subset));
                    max = Mathf.Max(max, value);
                }
                if (max <= ceiling) continue;
                float fraction = (ceiling - p.Fitted) / (max - p.Fitted);
                retain[p.Face.A] = x.x * fraction;
                retain[p.Face.B] = x.y * fraction;
                retain[p.Face.C] = x.z * fraction;
            }
        }

        // Project remaining deficits onto bounded release of the original
        // pull. Never increase a pull, invent an outward offset, or spend a
        // layer's allowance on contacts which another switch makes impossible.
        internal void Release(float[] retain, float[] limits, float[] release)
        {
            foreach (var p in points)
            {
                if (p.Gain.sqrMagnitude == 0) continue;
                var x = p.Face.Values(retain);
                float travel = 0;
                for (int j = p.Start; j < p.End; j++)
                    travel += Mathf.Abs(terms[j].Error(x));
                float needed = Mathf.Min(MaxRelease, travel - p.Existing - p.Gap);
                if (needed <= Noise) continue;
                var capacity = p.Face.Values(limits);
                var value = p.Face.Values(release);
                for (int step = 0; step < 3; step++)
                {
                    float shortfall = needed - Vector3.Dot(p.Gain, value);
                    if (shortfall < 1e-7f) break;
                    var dir = p.Gain;
                    if (value.x >= capacity.x) dir.x = 0;
                    if (value.y >= capacity.y) dir.y = 0;
                    if (value.z >= capacity.z) dir.z = 0;
                    if (dir.sqrMagnitude < 1e-14f) break;
                    value = Vector3.Min(capacity, value + dir * (shortfall / dir.sqrMagnitude));
                }
                release[p.Face.A] = Mathf.Max(release[p.Face.A], value.x);
                release[p.Face.B] = Mathf.Max(release[p.Face.B], value.y);
                release[p.Face.C] = Mathf.Max(release[p.Face.C], value.z);
            }
        }
    }
}
