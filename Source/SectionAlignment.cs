using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CustomProceduralParts
{
    // Best-fit point pairing for a Spine whose sections are polygons with any number of vertices. The mesh is one
    // grid (each node's ring is shared by the segments above and below it, and a segment lerps ring point k to ring
    // point k), so each node gets ONE sampling of its outline, chosen so ring point k sits on matching features all
    // along the spine:
    //   1. each pair of neighbouring outlines is matched by a monotone map around their perimeters (dynamic time
    //      warping on dense arc-length samples, scored on position and edge direction, over the best few starting
    //      rotations); two outlines with the same vertex count also try vertex i -> vertex i+o, kept unless the warp
    //      is far better (a third the cost), so a family of sections drawn alike morphs vertex to vertex;
    //   2. the maps chain into "tracks" running through every node, parametrized by their mean perimeter fraction;
    //   3. every node's vertices are placed on that parameter and clustered: a cluster is a feature shared across
    //      nodes, one ring point. Sharp corners come first, then the rest by how much they turn; what doesn't fit
    //      in the ring's n points is the vertex that bends the outline least. The remaining ring points spread
    //      evenly over the gaps;
    //   4. each node samples its own outline at those parameters, snapping onto its own vertex where it has one in
    //      that cluster, so every kept vertex is exact.
    // Two things are built in rather than patched on afterwards:
    //   - the spine's two END nodes trace their section's END OUTLINE (see End): a simplification of the section
    //     that depends on the section and n alone, so two parts meeting at a section trace one polygon there, to
    //     the bit. Its corners are features every node keeps before any other (the two ends' corners paired off
    //     along the track where the ring has no room for both sets), and each end puts its own ring point on each
    //     of its corners whatever the reach; its other ring points lie on the straight edges between them.
    //   - a spine whose sections are all their own mirror images about x = 0 is aligned as one HALF (the tracks made
    //     mirror symmetric, the features folded onto one side, the ring's points chosen for that side) and the
    //     other half is its mirror image: point j and point (a - j) mod n mirror each other on every node by
    //     construction, with nothing to put right afterwards.
    // Everything is in the unit box (the morph's space: a ring is the lerp of two unit outlines, then scaled).
    internal static class SectionAlignment
    {
        private const int Dense = 128;          // perimeter samples per outline for the matching
        private const float DirWeight = 0.1f;   // edge-direction term, against squared distance in the unit box
        private const float HardTurnDeg = 20f;  // a vertex turning this much is a corner, kept before any other
        private const float SoftTurnDeg = 0.5f; // below this a vertex is on a straight run and needn't be a ring point
        private const float SameCountSlack = 3f;      // vertex-to-vertex kept unless the warp costs a third as much
        private const float SnapReach = 0.5f;   // a ring point snaps onto a node's vertex within this many ring spacings
        private const float SoftSnapReach = 0.15f;    // ... onto one that is no corner (under HardTurnDeg), within this many
        private const float CornerReach = 0.5f; // a corner left without a ring point takes the nearest within this many ring spacings
        private const float MirrorTol = 1e-3f;  // a section is its own mirror image to within this (the unit box)
        private const float CornersApart = 1f;  // an inside corner and an outside one on one feature: ring points this many spacings apart
        private const float ClusterTol = 0.35f; // vertices within this many ring spacings on the track are one feature
        private const float EndMergeTol = 0.5f; // the two ends' corners within this many ring spacings share a ring point
        private const float EndFreeTol = 2e-4f; // an end outline drops any vertex it can without moving this far (unit box)
        private const float EndShare = 0.75f;   // an end outline's corners take at most this share of the ring's points
        private const float CentreEps = 2e-4f;  // a vertex this near the centreline (perimeter fraction) is on it
        private const float Nudge = 1e-4f;      // ring points pushed into order go this far past the one before

        // One node's outline: a closed CCW polygon in the unit box, and which of its vertices are real ones (a
        // custom's vertices; a built-in's samples are only its corners).
        public struct Shape
        {
            public Vector2[] poly;
            public bool samplesOnly;   // a built-in sampled densely: only its sharp corners count as vertices
        }

        public static Vector2[][] Align(IList<Shape> shapes, int n)
        {
            int k = shapes.Count;
            if (k == 0) return new Vector2[0][];
            var outlines = new Outline[k];
            for (int i = 0; i < k; i++) outlines[i] = new Outline(shapes[i], i == 0);

            var centre = new float[k];
            var sym = new bool[k];
            bool allSym = k > 0;
            for (int i = 0; i < k; i++) allSym &= sym[i] = outlines[i].MirrorCentre(out centre[i]);

            // the ends' own outlines (a built-in's samples are no vertices to keep: its end stays a plain sampling)
            var ends = new End[k];
            if (k > 0)
                foreach (int i in new[] { 0, k - 1 })
                    if (ends[i] == null && !shapes[i].samplesOnly && outlines[i].poly.Length >= 3)
                        ends[i] = End.Of(outlines[i], sym[i], centre[i], n);

            // 1. neighbour maps: maps[i] takes a fraction of outline i to the matching (unwrapped) fraction of i+1
            var maps = new float[Math.Max(0, k - 1)][];
            for (int i = 0; i + 1 < k; i++) maps[i] = Match(outlines[i], outlines[i + 1]);

            // 2. tracks: Dense of them, starting evenly around outline 0
            int T = Dense;
            var f = new float[k][];
            for (int i = 0; i < k; i++) f[i] = new float[T + 1];
            void Chain(float x0)
            {
                for (int m = 0; m <= T; m++)
                {
                    f[0][m] = x0 + (float)m / T;
                    for (int i = 0; i + 1 < k; i++) f[i + 1][m] = Eval(maps[i], f[i][m]);
                }
            }
            Chain(0f);

            bool onTop = false, onBottom = false;
            bool folded = allSym && n >= 4 && CentrePoints(outlines, ends, centre, n, out onTop, out onBottom);
            // the track parameter s, 0 to 1 over the tracks: the mean perimeter fraction, from track 0
            var sPar = new float[T + 1];
            if (folded)
            {
                // track 0 up the centreline (where the nodes' top crossings fall on the tracks, on average), and
                // each node's tracks made mirror symmetric about it: track m and track T - m mirror images. The maps
                // between symmetric outlines are symmetric but for the warp's noise, so this moves little.
                float m0 = TrackAt(f[0], centre[0]), dm = 0f;
                for (int i = 1; i < k; i++)
                {
                    float d = (TrackAt(f[i], centre[i]) - m0) / T;
                    dm += Wrap(d) * T;
                }
                Chain(Lerp(f[0], m0 + dm / k));
                for (int i = 0; i < k; i++)
                {
                    float c = centre[i] = f[i][0] + Wrap(centre[i] - f[i][0]);
                    var g = new float[T + 1];
                    for (int m = 0; m <= T; m++) g[m] = 0.5f * (f[i][m] + 2f * c + 1f - f[i][T - m]);
                    f[i] = g;
                }
                for (int m = 0; m <= T; m++)
                {
                    float s = 0f;
                    for (int i = 0; i < k; i++) s += f[i][m] - centre[i];
                    sPar[m] = s / k;
                }
                return Folded(outlines, ends, f, centre, sPar, n, onTop, onBottom);
            }
            for (int m = 0; m <= T; m++)
            {
                float s = 0f;
                for (int i = 0; i < k; i++) s += f[i][m] - f[i][0];
                sPar[m] = s / k;
            }
            return Cyclic(outlines, ends, f, sPar, n);
        }

        // ---------------------------------------------------------------------------------------------------------
        // Every section its own mirror image: one half's ring points (perimeter fraction d from the top crossing of
        // the centreline, 0 to 0.5 at the bottom crossing), the other half their mirror images; a point on the top
        // crossing and one on the bottom as CentrePoints says.
        private static Vector2[][] Folded(Outline[] outlines, End[] ends, float[][] f, float[] cen, float[] sPar, int n, bool onTop, bool onBottom)
        {
            int k = outlines.Length;
            // 3. every vertex on the track parameter, folded onto the first half
            var cands = new List<Cand>();
            for (int i = 0; i < k; i++)
            {
                Outline o = outlines[i];
                End e = ends[i];
                if (e != null)
                {
                    for (int h = 0; h < e.halfD.Length; h++)
                    {
                        float s = Mathf.Clamp(Lerp(sPar, TrackAt(f[i], cen[i] + e.halfD[h])), 0f, 0.5f);
                        cands.Add(new Cand { s = s, node = i, own = e.halfD[h], turn = 180f, hard = true, forced = true });
                    }
                    continue;
                }
                for (int v = 0; v < o.poly.Length; v++)
                {
                    float turn = o.turn[v];
                    if (turn < SoftTurnDeg) continue;
                    if (o.samplesOnly && turn < HardTurnDeg) continue;
                    float d = Frac(o.vFrac[v] - cen[i]);
                    float own = d <= 0.5f ? d : 1f - d;
                    if (own < CentreEps || own > 0.5f - CentreEps) continue;   // on the centreline: the ring's point there, if it has one
                    float s = Frac(Lerp(sPar, TrackAt(f[i], o.vFrac[v])));
                    s = Mathf.Clamp(d <= 0.5f ? s : 1f - s, 0f, 0.5f);
                    cands.Add(new Cand { s = s, node = i, own = own, turn = turn, hard = turn >= HardTurnDeg, concave = o.concave[v] });
                }
            }
            int H = (n - (onTop ? 1 : 0) - (onBottom ? 1 : 0)) / 2;        // the half's points off the centreline
            List<Cluster> kept = Features(cands, k, H, n, false);

            // the half's targets: the kept features, and the rest spread over the gaps between them (a gap across the
            // centreline, when the ring has no point there, spread with its mirror image: half a space at the centre)
            var half = new List<Target>();
            foreach (Cluster c in kept) half.Add(new Target { s = c.at, cluster = c });
            int fills = H - kept.Count;
            if (fills > 0)
            {
                int C = kept.Count;
                var lo = new float[C + 1];
                var hi = new float[C + 1];
                for (int c = 0; c <= C; c++)
                {
                    lo[c] = c == 0 ? 0f : kept[c - 1].at;
                    hi[c] = c == C ? 0.5f : kept[c].at;
                }
                int[] share = Apportion(lo.Select((x, c) => Mathf.Max(hi[c] - x, 0f)).ToArray(), fills);
                for (int c = 0; c <= C; c++)
                {
                    int q = share[c];
                    bool openLo = c == 0 && !onTop, openHi = c == C && !onBottom;
                    // spaces: a whole one at an end with a point on it, half a one at an open end
                    float spaces = q + 1 - (openLo ? 0.5f : 0f) - (openHi ? 0.5f : 0f);
                    for (int j = 1; j <= q; j++)
                        half.Add(new Target { s = lo[c] + (hi[c] - lo[c]) * (j - (openLo ? 0.5f : 0f)) / spaces });
                }
            }
            half.Sort((a, b) => a.s.CompareTo(b.s));

            // 4. each node's half ring, then the whole ring from it
            // ring point 0: the first target round from outline 0's start
            float sStart = Frac(Lerp(sPar, TrackAt(f[0], 0f)));
            var order = new List<KeyValuePair<float, int>>();   // the target's place round the ring, and which: 0 top, 1.. half, -1.. mirrored half, n bottom
            if (onTop) order.Add(new KeyValuePair<float, int>(0f, 0));
            if (onBottom) order.Add(new KeyValuePair<float, int>(0.5f, n));
            for (int j = 0; j < H; j++)
            {
                order.Add(new KeyValuePair<float, int>(half[j].s, j + 1));
                order.Add(new KeyValuePair<float, int>(1f - half[j].s, -(j + 1)));
            }
            // (stable: the half's points in their own order where they share a place)
            var ringOrder = order.Select((o, at) => new { o, at })
                .OrderBy(x => Frac(x.o.Key - sStart + 1e-6f))
                .Select(x => x.o.Value).ToArray();
            // (a tie between a point and its own mirror image at the centre cannot be: they are Nudge apart at least)

            var rings = new Vector2[k][];
            var ds = new float[H];
            var locked = new bool[H];
            for (int i = 0; i < k; i++)
            {
                Outline o = outlines[i];
                End e = ends[i];
                for (int j = 0; j < H; j++)
                {
                    float d = Lerp(f[i], TrackAt(sPar, half[j].s)) - cen[i];
                    Cluster cl = half[j].cluster;
                    locked[j] = e != null && cl != null && cl.locked.Contains(i);
                    // onto its own vertex in the cluster, if that vertex is where the cluster is: a cluster chained
                    // across many nodes' vertices can hold one of this node's from well along the track, and
                    // snapping there drags the point across the outline (a twist in the skin). An end's corner
                    // always: it is one of the outline the next part meets.
                    if (cl != null && cl.own.TryGetValue(i, out float mine) && (locked[j] || (e == null && Mathf.Abs(cl.sOf[i] - cl.s) <= cl.Reach(i) / n)))
                        d = mine;
                    ds[j] = d;
                }
                if (e != null) Between(ds, locked, 0f, 0.5f, false);
                else
                {
                    InOrder(ds, 0f, 0.5f);
                    Cornered(o, cen[i], ds);
                    float c0 = cen[i];
                    OnCorners(o, ds, n, v => { float d = Frac(o.vFrac[v] - c0); return d <= 0.5f ? d : 1f - d; }, 0f, 0.5f);
                }

                var ring = new Vector2[n];
                for (int r = 0; r < n; r++)
                {
                    int t = ringOrder[r];
                    if (t == 0) ring[r] = e != null ? e.topPt : OnCentre(o.At(cen[i]));
                    else if (t == n) ring[r] = e != null ? e.botPt : OnCentre(o.At(cen[i] + 0.5f));
                    else if (t > 0) ring[r] = e != null ? e.AtD(ds[t - 1]) : o.At(cen[i] + ds[t - 1]);
                    else if (e != null) { Vector2 p = e.AtD(ds[-t - 1]); ring[r] = new Vector2(-p.x, p.y); }
                    else ring[r] = o.MirrorOf(cen[i], ds[-t - 1]);
                }
                rings[i] = ring;
            }
            return rings;
        }

        private static Vector2 OnCentre(Vector2 p) => new Vector2(0f, p.y);

        // Whether a symmetric spine's ring has a point on the centreline at its top crossing and at its bottom one.
        // The two halves take the same number of points, so with n even it is both or neither: both when any section
        // has a vertex on the centreline (a V keel, a ridge). With n odd it is the one or the other: the one an end
        // outline has a corner on, else the one with the more vertices on it; false if the ends have corners on both
        // (no symmetric ring can hold them: the spine is then aligned as a whole ring, unsymmetric).
        private static bool CentrePoints(Outline[] outlines, End[] ends, float[] centre, int n, out bool onTop, out bool onBottom)
        {
            bool endTop = false, endBottom = false;
            float top = 0f, bottom = 0f;
            for (int i = 0; i < outlines.Length; i++)
            {
                Outline o = outlines[i];
                if (ends[i] != null)
                {
                    endTop |= ends[i].top;
                    endBottom |= ends[i].bottom;
                    continue;
                }
                for (int v = 0; v < o.poly.Length; v++)
                {
                    if (o.turn[v] < (o.samplesOnly ? HardTurnDeg : SoftTurnDeg)) continue;
                    float d = Frac(o.vFrac[v] - centre[i]);
                    if (d < CentreEps || d > 1f - CentreEps) top += o.turn[v];
                    else if (Mathf.Abs(d - 0.5f) < CentreEps) bottom += o.turn[v];
                }
            }
            if (n % 2 == 0)
            {
                onTop = onBottom = endTop || endBottom || top > 0f || bottom > 0f;
                return true;
            }
            onTop = endTop || (!endBottom && top >= bottom);
            onBottom = !onTop;
            return !(endTop && endBottom);
        }

        // An interior node's half ring into order, strictly between lo and hi (a point at or before the one before it
        // goes a hair past it)
        private static void InOrder(float[] ds, float lo, float hi)
        {
            int H = ds.Length;
            float prev = lo;
            for (int j = 0; j < H; j++)
            {
                float d = ds[j];
                if (d <= prev) d = prev + Nudge;
                float top = hi - Nudge * (H - j);
                if (d > top) d = top;
                ds[j] = prev = d;
            }
        }

        // An end's ring points that are not its corners: each kept where the track put it if that is between the
        // corners either side of it (they are in order: one target each, in the track's order), else the nearest
        // place that is. All of them between two corners lie on the one straight edge joining those, so wherever they
        // go the ring traces the end outline exactly. lo and hi: the range's ends (the centreline crossings; for a
        // whole ring, wrap: the last corner a turn back and the first a turn on).
        private static void Between(float[] ds, bool[] locked, float lo, float hi, bool wrap)
        {
            int H = ds.Length;
            int first = Array.IndexOf(locked, true), last = Array.LastIndexOf(locked, true);
            if (wrap && first >= 0) { lo = ds[last] - 1f; hi = ds[first] + 1f; }
            for (int a = -1; a < H;)
            {
                int b = a + 1;
                while (b < H && !locked[b]) b++;
                float from = a < 0 ? lo : ds[a], to = b >= H ? hi : ds[b];
                int count = b - a - 1;
                float eps = Mathf.Min(Nudge, (to - from) / (count + 1));
                float prev = from;
                for (int j = a + 1; j < b; j++)
                {
                    float d = Mathf.Max(ds[j], prev + eps);
                    d = Mathf.Min(d, to - eps * (b - j));
                    ds[j] = prev = d;
                }
                a = b;
            }
        }

        // A flat across the centreline (a keel cut flat where a second part meets it) keeps its corners: its two
        // corners are one feature of the half and can be left without a ring point when that feature, chained along
        // the spine, sits out of this node's reach; the half's point nearest the corner goes onto it.
        private static void Cornered(Outline o, float cen, float[] ds)
        {
            int H = ds.Length;
            for (int side = 0; side < 2; side++)
            {
                // the flat's corner going round from the crossing: at the top that is in this half, at the bottom in
                // the other (its mirror image in this one)
                float corner = o.FlatCorner(cen + 0.5f * side);
                if (float.IsNaN(corner)) continue;
                float d = Frac(corner - cen - 0.5f * side);
                if (side == 1) d = 0.5f - d;
                if (d <= Nudge || d >= 0.5f - Nudge) continue;
                int near = -1;
                for (int j = 0; j < H; j++)
                    if (near < 0 || Mathf.Abs(ds[j] - d) < Mathf.Abs(ds[near] - d)) near = j;
                if (near < 0 || Mathf.Abs(ds[near] - d) < 1e-6f) continue;
                if ((near > 0 && ds[near - 1] >= d) || (near + 1 < H && ds[near + 1] <= d)) continue;
                ds[near] = d;
            }
        }

        // A node's corners (HardTurnDeg) left without a ring point -- their feature, chained along the spine, sits out
        // of this node's reach, or two of them close together are one feature -- take the nearest ring point that is
        // not on a corner already, if it is within CornerReach ring spacings and the ring stays in order: the sharpest
        // first. xs: the ring's (or half ring's) places, in order; at: a vertex's place among them; lo, hi: the ends
        // the places stay between (NaN: a whole ring, round from its last point to its first a turn on).
        private static void OnCorners(Outline o, float[] xs, int n, Func<int, float> at, float lo, float hi)
        {
            int N = xs.Length;
            if (N == 0 || CornerReach <= 0f) return;
            bool whole = float.IsNaN(lo);
            var corners = Enumerable.Range(0, o.poly.Length).Where(v => o.turn[v] >= HardTurnDeg)
                .OrderByDescending(v => o.turn[v]).Select(at).ToList();
            var taken = new bool[N];
            var left = new List<float>();
            foreach (float c in corners)
            {
                bool on = false;
                for (int j = 0; j < N && !on; j++)
                    if (Mathf.Abs(whole ? Wrap(xs[j] - c) : xs[j] - c) < 1e-6f) on = taken[j] = true;
                if (!on && !left.Any(x => Mathf.Abs(x - c) < 1e-6f)) left.Add(c);
            }
            foreach (float c in left)
            {
                int near = -1;
                float nearBy = float.MaxValue;
                for (int j = 0; j < N; j++)
                {
                    float by = whole ? Wrap(c - xs[j]) : c - xs[j];
                    if (!taken[j] && Mathf.Abs(by) < Mathf.Abs(nearBy)) { nearBy = by; near = j; }
                }
                if (near < 0 || Mathf.Abs(nearBy) > CornerReach / n) continue;
                float x = xs[near] + nearBy;
                float before = near > 0 ? xs[near - 1] : whole ? xs[N - 1] - 1f : lo;
                float after = near + 1 < N ? xs[near + 1] : whole ? xs[0] + 1f : hi;
                if (x <= before || x >= after) continue;
                xs[near] = x;
                taken[near] = true;
            }
        }

        // ---------------------------------------------------------------------------------------------------------
        // Sections not all symmetric: the whole ring round, from outline 0's start
        private static Vector2[][] Cyclic(Outline[] outlines, End[] ends, float[][] f, float[] sPar, int n)
        {
            int k = outlines.Length;
            // 3. every vertex on the track parameter
            var cands = new List<Cand>();
            for (int i = 0; i < k; i++)
            {
                Outline o = outlines[i];
                End e = ends[i];
                if (e != null)
                {
                    foreach (float x in e.cornerFrac)
                        cands.Add(new Cand { s = Frac(Lerp(sPar, TrackAt(f[i], x))), node = i, own = x, turn = 180f, hard = true, forced = true });
                    continue;
                }
                for (int v = 0; v < o.poly.Length; v++)
                {
                    float turn = o.turn[v];
                    if (turn < SoftTurnDeg) continue;
                    if (o.samplesOnly && turn < HardTurnDeg) continue;
                    cands.Add(new Cand { s = Frac(Lerp(sPar, TrackAt(f[i], o.vFrac[v]))), node = i, own = o.vFrac[v], turn = turn, hard = turn >= HardTurnDeg, concave = o.concave[v] });
                }
            }
            List<Cluster> kept = Features(cands, k, n, n, true);

            // targets on the track parameter: the kept clusters, and the rest spread over the gaps between them
            var targets = new List<Target>();
            foreach (Cluster c in kept) targets.Add(new Target { s = c.at, cluster = c });
            int fills = n - kept.Count;
            if (kept.Count == 0)
            {
                for (int j = 0; j < fills; j++) targets.Add(new Target { s = (float)j / n });
            }
            else
            {
                int C = kept.Count;
                var gap = new float[C];
                for (int c = 0; c < C; c++) gap[c] = c + 1 < C ? Mathf.Max(kept[c + 1].at - kept[c].at, 0f) : Frac(kept[0].at - kept[c].at + 1f);
                if (C == 1) gap[0] = 1f;
                int[] share = Apportion(gap, fills);
                for (int c = 0; c < C; c++)
                    for (int j = 1; j <= share[c]; j++)
                        targets.Add(new Target { s = Frac(kept[c].at + gap[c] * j / (share[c] + 1)) });
            }
            // ring point 0 at outline 0's start (its rightmost point), the rest in order around. (Stable: features
            // pushed onto one place keep their order.)
            targets = targets.Select((t, at) => new { t, at }).OrderBy(x => Frac(x.t.s + 1e-6f)).ThenBy(x => x.at).Select(x => x.t).ToList();

            // 4. each node's ring: its outline at the targets' fractions, on its own vertex where it has one
            var frs = new float[k][];
            var locked = new bool[n];
            for (int i = 0; i < k; i++)
            {
                Outline o = outlines[i];
                End e = ends[i];
                var fr = frs[i] = new float[n];
                float prev = float.NegativeInfinity, lastLocked = float.NaN;
                for (int j = 0; j < n; j++)
                {
                    float sj = Frac(targets[j].s - targets[0].s) + targets[0].s;   // unwrapped from the first target up
                    float x = Lerp(f[i], TrackAt(sPar, sj) + (sj >= 1f ? Dense : 0));
                    Cluster cl = targets[j].cluster;
                    locked[j] = e != null && cl != null && cl.locked.Contains(i);
                    if (locked[j])
                    {
                        // an end's corners: the first on the track's turn of the perimeter, the rest on round from it
                        float mine = cl.own[i];
                        x = float.IsNaN(lastLocked) ? mine + Mathf.Round(x - mine) : lastLocked + Frac(mine - lastLocked);
                        lastLocked = x;
                    }
                    else if (e == null)
                    {
                        if (cl != null && cl.own.TryGetValue(i, out float mine) && Mathf.Abs(Wrap(cl.sOf[i] - cl.s)) <= cl.Reach(i) / n)
                            x = mine + Mathf.Round(x - mine);       // the same turn of the perimeter as the track
                        if (x <= prev) x = prev + Nudge;
                    }
                    fr[j] = prev = x;
                }
                if (e != null) Between(fr, locked, 0f, 0f, true);
                else OnCorners(o, fr, n, v => fr[0] + Frac(o.vFrac[v] - fr[0]), float.NaN, float.NaN);
            }
            // (a symmetric section among unsymmetric ones: its ring symmetric too, if that moves no point of it more
            // than a ring spacing -- further is a twist in the skin to its neighbours -- and an end's still traces
            // its end outline)
            float[][] was = frs.Select(x => (float[])x.Clone()).ToArray();
            Symmetrize(outlines, frs, n, (i, u) => (ends[i] == null || ends[i].Traced(u))
                                                   && Enumerable.Range(0, n).All(j => Mathf.Abs(Wrap(u[j] - was[i][j])) <= 1f / n));
            var rings = new Vector2[k][];
            for (int i = 0; i < k; i++)
            {
                var ring = new Vector2[n];
                for (int j = 0; j < n; j++) ring[j] = ends[i] != null ? ends[i].At(frs[i][j]) : outlines[i].At(frs[i][j]);
                rings[i] = ring;
            }
            return rings;
        }

        // ---------------------------------------------------------------------------------------------------------
        // 3. The features kept, in order along the track parameter: at most `budget` of them. The ends' corners
        // first, every one: each is a feature of its own (two of one end never share a ring point), and one of each
        // end share one where they fall within EndMergeTol ring spacings on the track -- or further apart, the
        // nearest pairs first, when the ring has no room for both ends' corners otherwise (an end outline has at
        // most EndShare of the ring's points, so the larger set always fits). Then the other vertices: one within
        // ClusterTol of an end's corner is that feature on its node; the rest cluster as vertices do, the sharpest
        // clusters kept while there is room.
        private static List<Cluster> Features(List<Cand> cands, int k, int budget, int n, bool cyclic)
        {
            float Dist(float a, float b) => cyclic ? Mathf.Abs(Wrap(a - b)) : Mathf.Abs(a - b);
            List<Cand> A = cands.Where(c => c.forced && c.node == 0).OrderBy(c => c.s).ToList();
            List<Cand> B = cands.Where(c => c.forced && c.node != 0).OrderBy(c => c.s).ToList();
            var slots = new List<Cluster>();
            if (A.Count + B.Count > 0)
            {
                int p = A.Count, q = B.Count;
                var D = new float[p + 1, q + 1];
                for (float gain = EndMergeTol / n; ; gain *= 2f)
                {
                    // D[a, b]: the least cost of the first a and b corners, a pair sharing a ring point costing how
                    // far apart they are less the gain of the point saved
                    for (int a = 1; a <= p; a++)
                        for (int b = 1; b <= q; b++)
                            D[a, b] = Mathf.Min(Mathf.Min(D[a - 1, b], D[a, b - 1]), D[a - 1, b - 1] + Mathf.Abs(A[a - 1].s - B[b - 1].s) - gain);
                    slots.Clear();
                    for (int a = p, b = q; a > 0 || b > 0;)
                    {
                        var cl = new Cluster { forced = true, hard = true };
                        if (a > 0 && b > 0 && D[a, b] == D[a - 1, b - 1] + Mathf.Abs(A[a - 1].s - B[b - 1].s) - gain)
                        {
                            cl.Add(A[--a], 0f);
                            cl.Add(B[--b], 0f);
                        }
                        else
                        {
                            // one on its own: the later of the two along the track, where either may go
                            bool mayA = a > 0 && (b == 0 || D[a, b] == D[a - 1, b]), mayB = b > 0 && (a == 0 || D[a, b] == D[a, b - 1]);
                            if (mayA && (!mayB || A[a - 1].s >= B[b - 1].s)) cl.Add(A[--a], 0f);
                            else cl.Add(B[--b], 0f);
                        }
                        slots.Add(cl);
                    }
                    if (slots.Count <= budget || gain > 4f) break;
                }
                slots.Reverse();
                // (in order along the track: a pair's mean can pass a corner left on its own between them)
                for (int c = 1; c < slots.Count; c++) slots[c].s = Mathf.Max(slots[c].s, slots[c - 1].s + 1e-6f);
            }

            // the other vertices: onto an end's corner within tolerance, else clustered among themselves
            float tol = ClusterTol / n;
            var pool = new List<Cand>();
            foreach (Cand c in cands)
            {
                if (c.forced) continue;
                Cluster near = null;
                foreach (Cluster cl in slots)
                    if (near == null || Dist(cl.s, c.s) < Dist(near.s, c.s)) near = cl;
                if (near != null && Dist(near.s, c.s) <= tol) near.Join(c);
                else pool.Add(c);
            }
            List<Cluster> kept = slots.Take(budget).ToList();
            kept.AddRange(ClusterCands(pool, tol, cyclic).OrderByDescending(c => c.hard ? 1e6f + c.weight : c.weight).Take(budget - kept.Count));
            for (int c = kept.Count - 1; c >= 0 && kept.Count < budget; c--)
                if (Split(kept[c], n, cyclic, out Cluster first, out Cluster second))
                {
                    kept[c] = first;
                    kept.Add(second);
                }
            return kept.OrderBy(c => c.at).ToList();
        }

        // A feature holding one node's inside corner (a notch in a plus) and another node's outside one (a box's
        // corner): two features, a ring spacing apart along the track, each node's own corner on its own and the other
        // one's point a little along its edge. On one point, each edge either side of it runs into an edge at right
        // angles to it on the next node, and the skin twists all at once there (a collider's hull pulls off it);
        // apart, the twist is spread over two strips. (The one coming first along the track stays first.) Two nodes
        // apart or more, no skin joins the two corners and the feature stays one.
        private static bool Split(Cluster cl, int n, bool cyclic, out Cluster first, out Cluster second)
        {
            first = second = null;
            if (cl.forced) return false;
            List<Cand> inside = cl.members.Where(c => c.concave).ToList(), outside = cl.members.Where(c => !c.concave).ToList();
            if (!inside.Any(c => c.hard) || !outside.Any(c => c.hard)) return false;
            if (inside.Any(c => outside.Any(d => d.node == c.node))) return false;   // one node's own step: its points stay on it
            // (and only between neighbours: the skin runs from one to the other)
            if (!inside.Any(c => c.hard && outside.Any(d => d.hard && Math.Abs(d.node - c.node) == 1))) return false;
            float sIn = inside.Average(c => c.s), sOut = outside.Average(c => c.s);
            bool insideFirst = sIn < sOut;
            first = Of(insideFirst ? inside : outside);
            second = Of(insideFirst ? outside : inside);
            float mid = 0.5f * (first.s + second.s), half = 0.5f * CornersApart / n;
            first.at = cyclic ? Frac(mid - half) : Mathf.Max(mid - half, 0f);
            second.at = cyclic ? Frac(mid + half) : Mathf.Min(mid + half, 0.5f);
            return true;

            Cluster Of(List<Cand> cs)
            {
                var c = new Cluster();
                float f0 = cs[0].s;
                foreach (Cand x in cs) c.Add(x, cyclic && x.s < f0 - 0.5f ? 1f : 0f);
                return c;
            }
        }

        // 5. sections that are each their own mirror image about x = 0 (a ship's hull, a fuselage's) get rings that are
        // too: the steps above pair features one by one and can drop or spread points differently on the two sides,
        // and the skin then leans to one side (a hull pushed sideways by its own water). Ring point j's mirror is ring
        // point (a - j) mod n, the same a on every node (the one that pairs them best), so the morph between nodes
        // still takes point k to point k. Of each pair the first (j below its mate) keeps its point and the mate goes
        // onto its mirror image, the same way on every node: the ring moves from node to node as smoothly as those
        // points do. (Each pair onto whichever of its two points was a vertex gave up on many hulls, two pairs then
        // on one vertex, and left those nodes lopsided; tried node by node, neighbours paired differently, a point
        // jumping across the outline between them.) A node not symmetric keeps its own.
        private static void Symmetrize(Outline[] outlines, float[][] frs, int n, Func<int, float[], bool> ok)
        {
            int k = outlines.Length;
            var centre = new float[k];
            var sym = new bool[k];
            bool any = false;
            for (int i = 0; i < k; i++) any |= sym[i] = outlines[i].MirrorCentre(out centre[i]);
            if (!any || n < 4) return;
            float Mirror(int i, float x) => Frac(2f * centre[i] - x);

            int best = -1;
            double bestCost = double.MaxValue;
            for (int a = 0; a < n; a++)
            {
                double cost = 0;
                for (int i = 0; i < k && cost < bestCost; i++)
                {
                    if (!sym[i]) continue;
                    for (int j = 0; j < n; j++)
                        cost += Mathf.Abs(Wrap(Mirror(i, Frac(frs[i][j])) - Frac(frs[i][((a - j) % n + n) % n])));
                }
                if (cost < bestCost) { bestCost = cost; best = a; }
            }
            int Mate(int j) => ((best - j) % n + n) % n;

            for (int i = 0; i < k; i++)
            {
                if (!sym[i]) continue;
                Outline o = outlines[i];
                // one side's points mirrored, then the vertices that side missed and the other had, then any within
                // reach (a part's end section shares its ring's outline with the next part's start: a vertex one
                // keeps and the other cuts is a gap in the skin between them, a V keel cut flat the worst)
                float[] h = OnVertices(i, o, Mirrored(i), true);
                // (a first point past its crossing of the centreline puts the ring out of order: half way between
                // each pair instead, on the node's vertices where they fit)
                float[] u = InOrder(Cornered(i, o, h)) ?? InOrder(h) ?? InOrder(OnVertices(i, o, Midway(i), false));
                if (u != null && ok(i, u)) frs[i] = u;
            }

            // a ring point that is its own mirror: onto the nearer of the two crossings of the centreline
            float OnCentre(int i, float x)
            {
                float c0 = Frac(centre[i]), c1 = Frac(centre[i] + 0.5f);
                return Mathf.Abs(Wrap(x - c0)) <= Mathf.Abs(Wrap(x - c1)) ? c0 : c1;
            }

            float[] Mirrored(int i)
            {
                var h = new float[n];
                for (int j = 0; j < n; j++)
                {
                    int s = Mate(j);
                    if (s == j) h[j] = OnCentre(i, Frac(frs[i][j]));
                    else if (j < s)
                    {
                        h[j] = Frac(frs[i][j]);
                        h[s] = Mirror(i, h[j]);
                    }
                }
                return h;
            }

            // each pair half way between its point and its mate's mirrored: in order whenever the points were (they
            // run one way round, their mirrors too, and so does the average)
            float[] Midway(int i)
            {
                var h = new float[n];
                for (int j = 0; j < n; j++)
                {
                    float x1 = Frac(frs[i][j]);
                    h[j] = Mate(j) == j ? OnCentre(i, x1) : Frac(x1 + Wrap(Mirror(i, Frac(frs[i][Mate(j)])) - x1) * 0.5f);
                }
                return h;
            }

            // then onto the node's own vertices: first (own) each pair whose second point the steps above put on a
            // vertex and the first not; then the sharpest first, each taking the nearest pair (its mirror vertex the
            // mate; a vertex on the centreline both of a pair astride it) within SnapReach ring spacings. Each only
            // where the ring stays in order.
            float[] OnVertices(int i, Outline o, float[] h, bool own)
            {
                h = (float[])h.Clone();
                for (int j = 0; own && j < n; j++)
                {
                    int s = Mate(j);
                    if (s <= j) continue;
                    float x1 = Frac(frs[i][j]), x2 = Mirror(i, Frac(frs[i][s]));
                    if (o.OnVertex(x1) || !o.OnVertex(x2)) continue;
                    float wasJ = h[j], wasS = h[s];
                    h[j] = x2;
                    h[s] = Frac(frs[i][s]);
                    if (InOrder(h) == null) { h[j] = wasJ; h[s] = wasS; }
                }
                foreach (int v in Enumerable.Range(0, o.vFrac.Length).Where(v => o.turn[v] >= SoftTurnDeg).OrderByDescending(v => o.turn[v]))
                {
                    float p = o.vFrac[v];
                    if (h.Any(x => Mathf.Abs(Wrap(x - p)) < 1e-5f)) continue;
                    int near = -1;
                    for (int j = 0; j < n; j++)
                        if (Mate(j) != j && (near < 0 || Mathf.Abs(Wrap(h[j] - p)) < Mathf.Abs(Wrap(h[near] - p))))
                            near = j;
                    if (near < 0 || Mathf.Abs(Wrap(h[near] - p)) > SnapReach / n) continue;
                    int mate = Mate(near);
                    float wasNear = h[near], wasMate = h[mate];
                    h[near] = p;
                    h[mate] = Mirror(i, p);
                    if (InOrder(h) == null) { h[near] = wasNear; h[mate] = wasMate; }
                }
                return h;
            }

            // A flat across the centreline (a keel cut flat where a second part meets it) keeps its corners: the
            // steps above can leave one ring point on it, which the mirror puts on the centreline, the flat then a
            // point; the pair nearest its corners goes onto them.
            float[] Cornered(int i, Outline o, float[] g)
            {
                float[] cornered = (float[])g.Clone();
                foreach (float c in new[] { Frac(centre[i]), Frac(centre[i] + 0.5f) })
                {
                    float corner = o.FlatCorner(c);
                    if (float.IsNaN(corner) || cornered.Any(x => Mathf.Abs(Wrap(x - corner)) < 1e-5f)) continue;
                    int near = -1;
                    for (int j = 0; j < n; j++)
                        if (Mate(j) != j && (near < 0 || Mathf.Abs(Wrap(cornered[j] - corner)) < Mathf.Abs(Wrap(cornered[near] - corner))))
                            near = j;
                    if (near < 0) continue;
                    int mate = Mate(near);
                    cornered[near] = corner;
                    cornered[mate] = Mirror(i, corner);
                }
                return cornered;
            }

            // in order around from ring point 0, inside one turn; null if not. Points on one spot are in order (a small
            // section's ring stacks several on its vertices before this step, and its mirror image the same)
            float[] InOrder(float[] g)
            {
                var u = new float[n];
                u[0] = g[0];
                for (int j = 1; j < n; j++)
                {
                    float d = Frac(g[j] - g[j - 1]);
                    if (d > 1f - 1e-6f) d = 0f;   // (a hair back: the same spot)
                    u[j] = u[j - 1] + d;
                    if (!(u[j] < u[0] + 1f)) return null;
                }
                return u;
            }
        }

        // ---------------------------------------------------------------------------------------------------------

        private sealed class Outline
        {
            public readonly Vector2[] poly;
            public readonly bool samplesOnly;
            public readonly float[] cum;      // perimeter fraction at each vertex, cum[V] = 1
            public readonly float[] vFrac;    // = cum[v]
            public readonly float[] turn;     // degrees turned at each vertex
            public readonly bool[] concave;   // ... against the outline's way round (an inside corner)
            public readonly Vector2[] pts, dirs;   // Dense samples by arc length and the edge direction there

            public Outline(Shape s, bool startRightmost)
            {
                Vector2[] p = Dedupe(s.poly);
                if (startRightmost)
                {
                    int start = 0;
                    for (int i = 1; i < p.Length; i++)
                    {
                        Vector2 a = p[i], b = p[start];
                        if (a.x > b.x + 1e-5f || (a.x >= b.x - 1e-5f && Mathf.Abs(a.y) < Mathf.Abs(b.y) - 1e-5f)) start = i;
                    }
                    p = p.Skip(start).Concat(p.Take(start)).ToArray();
                }
                poly = p;
                samplesOnly = s.samplesOnly;
                int V = p.Length;
                cum = new float[V + 1];
                for (int i = 0; i < V; i++) cum[i + 1] = cum[i] + (p[(i + 1) % V] - p[i]).magnitude;
                float per = Mathf.Max(cum[V], 1e-6f);
                for (int i = 0; i <= V; i++) cum[i] /= per;
                vFrac = cum.Take(V).ToArray();
                turn = new float[V];
                concave = new bool[V];
                float area = 0f;
                for (int i = 0; i < V; i++) area += p[i].x * p[(i + 1) % V].y - p[(i + 1) % V].x * p[i].y;
                for (int i = 0; i < V; i++)
                {
                    Vector2 a = p[i] - p[(i + V - 1) % V], b = p[(i + 1) % V] - p[i];
                    turn[i] = (a.sqrMagnitude < 1e-12f || b.sqrMagnitude < 1e-12f) ? 0f : Vector2.Angle(a, b);
                    concave[i] = (a.x * b.y - a.y * b.x) * area < 0f;
                }
                pts = new Vector2[Dense];
                dirs = new Vector2[Dense];
                for (int m = 0; m < Dense; m++)
                {
                    float x = (float)m / Dense;
                    pts[m] = At(x);
                    dirs[m] = DirAt(x);
                }
            }

            private int Edge(float x)
            {
                int V = poly.Length;
                int lo = 0, hi = V - 1;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (cum[mid] <= x) lo = mid; else hi = mid - 1;
                }
                return lo;
            }

            public Vector2 At(float x)
            {
                x = Frac(x);
                int e = Edge(x), V = poly.Length;
                float len = cum[e + 1] - cum[e];
                float t = len > 1e-9f ? (x - cum[e]) / len : 0f;
                return Vector2.Lerp(poly[e], poly[(e + 1) % V], Mathf.Clamp01(t));
            }

            // Where the centreline crosses this outline at fraction c on a straight run (no corner at c itself), the
            // fraction of the corner that ends the run going round from c, if it is a hard one; NaN otherwise.
            public float FlatCorner(float c)
            {
                int V = poly.Length;
                int first = -1;
                float firstAt = float.MaxValue;
                for (int v = 0; v < V; v++)
                {
                    float d = Frac(vFrac[v] - c);
                    if (Mathf.Abs(Wrap(d)) < 1e-5f)
                    {
                        if (turn[v] >= SoftTurnDeg) return float.NaN;   // a corner on the centreline: no flat
                        continue;
                    }
                    if (turn[v] >= SoftTurnDeg && d < firstAt) { firstAt = d; first = v; }
                }
                return first >= 0 && turn[first] >= HardTurnDeg ? vFrac[first] : float.NaN;
            }

            // The fraction (unwrapped, past centre) where a mirror-symmetric outline crosses the centreline at its
            // bottom; centre: where it does at its top (MirrorCentre)
            public float BottomCentre(float centre)
            {
                int V = poly.Length;
                float yBot = float.PositiveInfinity, at = float.NaN;
                for (int e = 0; e < V; e++)
                {
                    Vector2 a = poly[e], b = poly[(e + 1) % V];
                    if (a.x * b.x > 0f || (Mathf.Abs(a.x) < 1e-7f && Mathf.Abs(b.x) < 1e-7f)) continue;
                    float t = Mathf.Abs(a.x - b.x) > 1e-9f ? Mathf.Clamp01(a.x / (a.x - b.x)) : 0f;
                    float y = Mathf.Lerp(a.y, b.y, t);
                    if (y < yBot) { yBot = y; at = cum[e] + t * (cum[e + 1] - cum[e]); }
                }
                float span = float.IsNaN(at) ? 0.5f : Frac(at - centre);
                return centre + (span > 0.25f && span < 0.75f ? span : 0.5f);
            }

            // The mirror image's place on the outline of the point at fraction d on from centre (a top crossing of
            // the centreline): d back from it, on the outline's own vertex there when the point is on one (the two
            // halves' lengths differ a hair)
            public Vector2 MirrorOf(float centre, float d)
            {
                float x = Frac(centre - d);
                if (OnVertex(centre + d))
                {
                    int near = 0;
                    for (int v = 1; v < vFrac.Length; v++)
                        if (Mathf.Abs(Wrap(vFrac[v] - x)) < Mathf.Abs(Wrap(vFrac[near] - x))) near = v;
                    if (Mathf.Abs(Wrap(vFrac[near] - x)) < 2e-3f) return poly[near];
                }
                return At(x);
            }

            public bool OnVertex(float x)
            {
                for (int v = 0; v < vFrac.Length; v++)
                    if (Mathf.Abs(Wrap(x - vFrac[v])) < 1e-5f) return true;
                return false;
            }

            // Whether the outline is its own mirror image about x = 0 (every vertex's mirror on it, within MirrorTol of
            // the unit box), and if so the perimeter fraction where it crosses the centreline at its top: the mirror
            // of fraction x is then 2 centre - x
            public bool MirrorCentre(out float centre)
            {
                centre = 0f;
                int V = poly.Length;
                if (V < 3) return false;
                foreach (Vector2 p in poly)
                {
                    var q = new Vector2(-p.x, p.y);
                    float d = float.MaxValue;
                    for (int e = 0; e < V && d > MirrorTol; e++) d = Mathf.Min(d, SegDist(q, poly[e], poly[(e + 1) % V]));
                    if (d > MirrorTol) return false;
                }
                float yTop = float.NegativeInfinity;
                bool found = false;
                for (int e = 0; e < V; e++)
                {
                    Vector2 a = poly[e], b = poly[(e + 1) % V];
                    if (a.x * b.x > 0f || (Mathf.Abs(a.x) < 1e-7f && Mathf.Abs(b.x) < 1e-7f)) continue;
                    float t = Mathf.Abs(a.x - b.x) > 1e-9f ? Mathf.Clamp01(a.x / (a.x - b.x)) : 0f;
                    float y = Mathf.Lerp(a.y, b.y, t);
                    if (y > yTop)
                    {
                        yTop = y;
                        centre = cum[e] + t * (cum[e + 1] - cum[e]);
                        found = true;
                    }
                }
                if (!found) return false;
                // (the halves the same length: a point a quarter round from the top and its mirror image agree)
                for (int m = 1; m < 8; m++)
                {
                    float x = centre + m / 16f;
                    Vector2 p = At(x), q = At(2f * centre - x);
                    if ((new Vector2(-p.x, p.y) - q).magnitude > 4f * MirrorTol) return false;
                }
                return true;
            }

            private static float SegDist(Vector2 p, Vector2 a, Vector2 b)
            {
                Vector2 ab = b - a;
                float t = ab.sqrMagnitude > 1e-12f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
                return (p - (a + ab * t)).magnitude;
            }

            private Vector2 DirAt(float x)
            {
                int e = Edge(Frac(x)), V = poly.Length;
                Vector2 d = poly[(e + 1) % V] - poly[e];
                return d.sqrMagnitude > 1e-12f ? d.normalized : Vector2.right;
            }
        }

        private static Vector2[] Dedupe(Vector2[] p)
        {
            var o = new List<Vector2>(p.Length);
            foreach (Vector2 v in p)
                if (o.Count == 0 || (v - o[o.Count - 1]).sqrMagnitude > 1e-10f) o.Add(v);
            while (o.Count > 3 && (o[0] - o[o.Count - 1]).sqrMagnitude <= 1e-10f) o.RemoveAt(o.Count - 1);
            return o.ToArray();
        }

        // The map from outline a's fractions to b's: map[m] = b's unwrapped fraction matching a's m / Dense, m = 0..Dense
        // (map[Dense] = map[0] + 1). Strictly increasing.
        private static float[] Match(Outline a, Outline b)
        {
            int M = Dense;
            float Cost(int i, int j) =>
                (a.pts[i % M] - b.pts[j % M]).sqrMagnitude + DirWeight * (1f - Vector2.Dot(a.dirs[i % M], b.dirs[j % M]));

            // starting rotations: the few best rigid ones
            var rigid = new float[M];
            for (int o = 0; o < M; o++)
            {
                float s = 0f;
                for (int i = 0; i < M; i++) s += Cost(i, i + o);
                rigid[o] = s;
            }
            var starts = Enumerable.Range(0, M)
                .Where(o => rigid[o] <= rigid[(o + M - 1) % M] && rigid[o] <= rigid[(o + 1) % M])
                .OrderBy(o => rigid[o]).Take(3).ToList();

            float best = float.PositiveInfinity;
            float[] bestMap = null;
            int band = M / 3;
            foreach (int o in starts)
            {
                // D[i, j]: least cost pairing a[0..i] with b[o..o+j], (0,0) and (M,M) paired
                var D = new float[M + 1, M + 1];
                var step = new byte[M + 1, M + 1];
                for (int i = 0; i <= M; i++)
                    for (int j = 0; j <= M; j++)
                    {
                        D[i, j] = float.PositiveInfinity;
                        if (Math.Abs(i - j) > band) continue;
                        float c = Cost(i, o + j);
                        if (i == 0 && j == 0) { D[i, j] = c; continue; }
                        float dg = (i > 0 && j > 0) ? D[i - 1, j - 1] : float.PositiveInfinity;
                        float up = i > 0 ? D[i - 1, j] : float.PositiveInfinity;
                        float lf = j > 0 ? D[i, j - 1] : float.PositiveInfinity;
                        if (dg <= up && dg <= lf) { D[i, j] = c + dg; step[i, j] = 0; }
                        else if (up <= lf) { D[i, j] = c + up; step[i, j] = 1; }
                        else { D[i, j] = c + lf; step[i, j] = 2; }
                    }
                if (D[M, M] >= best) continue;
                best = D[M, M];
                // a's index i -> the mean of the b indices it pairs with
                var sum = new float[M + 1];
                var cnt = new int[M + 1];
                for (int i = M, j = M; ;)
                {
                    sum[i] += j; cnt[i]++;
                    if (i == 0 && j == 0) break;
                    byte s = step[i, j];
                    if (s == 0) { i--; j--; } else if (s == 1) i--; else j--;
                }
                var map = new float[M + 1];
                for (int i = 0; i <= M; i++) map[i] = (o + sum[i] / cnt[i]) / M;
                bestMap = map;
            }

            // same vertex count: vertex i -> vertex i + r for the best r, unless the warp is clearly better
            if (a.poly.Length == b.poly.Length && !a.samplesOnly && !b.samplesOnly)
            {
                int V = a.poly.Length;
                float bestV = float.PositiveInfinity;
                float[] vMap = null;
                for (int r = 0; r < V; r++)
                {
                    var map = new float[M + 1];
                    float b0 = b.vFrac[r];
                    for (int m = 0; m <= M; m++)
                    {
                        float x = (float)m / M;
                        int e = Math.Min(V - 1, Array.BinarySearch(a.cum, x) is int bs && bs >= 0 ? bs : ~bs - 1);
                        if (e < 0) e = 0;
                        float t = (x - a.cum[e]) / Mathf.Max(a.cum[e + 1] - a.cum[e], 1e-9f);
                        // b's vertex e + r to e + r + 1, unwrapped from b0
                        float s0 = B(b, e + r) - b0, s1 = B(b, e + r + 1) - b0;
                        map[m] = b0 + Mathf.Lerp(s0, s1, t);
                    }
                    float c = 0f;
                    for (int m = 0; m < M; m++)
                    {
                        float y = map[m];
                        c += (a.pts[m] - b.At(y)).sqrMagnitude + DirWeight * (1f - Vector2.Dot(a.dirs[m], DirOf(b, y)));
                    }
                    if (c < bestV) { bestV = c; vMap = map; }
                }
                if (vMap != null && bestV <= best * SameCountSlack) return vMap;   // already strictly increasing
            }

            // the warp strictly increasing (a long pairing of many to one would stack ring points): a little of the
            // straight map. Not the vertex map above: it would pull paired vertices off each other.
            float o0 = bestMap[0];
            for (int i = 0; i <= M; i++) bestMap[i] = 0.98f * bestMap[i] + 0.02f * (o0 + (float)i / M);
            return bestMap;
        }

        // b's vertex fraction for an index past V, unwrapped
        private static float B(Outline b, int idx)
        {
            int V = b.poly.Length;
            return b.vFrac[idx % V] + idx / V;
        }

        private static Vector2 DirOf(Outline b, float x)
        {
            Vector2 d = b.At(x + 1e-4f) - b.At(x - 1e-4f);
            return d.sqrMagnitude > 1e-14f ? d.normalized : Vector2.right;
        }

        // the map at an unwrapped fraction x
        private static float Eval(float[] map, float x)
        {
            float w = Mathf.Floor(x);
            float r = (x - w) * (map.Length - 1);
            int i = Mathf.Min((int)r, map.Length - 2);
            return Mathf.Lerp(map[i], map[i + 1], r - i) + w;
        }

        // the (real) track index where a node's tracks f reach fraction x, modulo whole turns
        private static float TrackAt(float[] f, float x)
        {
            int T = f.Length - 1;
            x = Frac(x - f[0]) + f[0];
            int lo = 0, hi = T;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                if (f[mid] <= x) lo = mid; else hi = mid;
            }
            float span = f[hi] - f[lo];
            return lo + (span > 1e-9f ? (x - f[lo]) / span : 0.5f);
        }

        // the (real) track index at track parameter v (unwrapped, from u[0])
        private static float TrackAtU(float[] u, float v)
        {
            int T = u.Length - 1;
            float w = Mathf.Floor((v - u[0]) / (u[T] - u[0]));
            v -= w * (u[T] - u[0]);
            int lo = 0, hi = T;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                if (u[mid] <= v) lo = mid; else hi = mid;
            }
            float span = u[hi] - u[lo];
            return w * T + lo + (span > 1e-9f ? (v - u[lo]) / span : 0.5f);
        }

        // linear interpolation into a periodic table (table[T] = table[0] + 1) at a real index, any number of turns
        private static float Lerp(float[] table, float m)
        {
            int T = table.Length - 1;
            float w = Mathf.Floor(m / T);
            float r = m - w * T;
            int i = Mathf.Min((int)r, T - 1);
            return Mathf.Lerp(table[i], table[i + 1], r - i) + w * (table[T] - table[0]);
        }

        private static float Frac(float x) => x - Mathf.Floor(x);
        private static float Wrap(float d) => Frac(d + 0.5f) - 0.5f;   // a difference of fractions, -0.5..0.5

        private struct Cand { public float s, own, turn; public int node; public bool hard, forced, concave; }

        private sealed class Cluster
        {
            public float s, weight;
            public float at;   // where along the track its ring point goes: s, unless split off an opposite corner (Split)
            public bool hard, forced;
            public readonly List<Cand> members = new List<Cand>();
            public readonly HashSet<int> locked = new HashSet<int>();   // the ends whose corner this is
            public readonly Dictionary<int, float> own = new Dictionary<int, float>();   // node -> its vertex's fraction
            public readonly Dictionary<int, float> sOf = new Dictionary<int, float>();   // node -> that vertex on the track
            private readonly Dictionary<int, float> _turn = new Dictionary<int, float>();
            private float _ss, _sw;

            public void Add(Cand c, float shift)
            {
                float w = Mathf.Max(c.turn, 1e-3f);
                _ss += (c.s + shift) * w;
                _sw += w;
                s = _ss / _sw;
                if (s >= 1f) s -= 1f;
                at = s;
                Join(c);
            }

            // a vertex of this feature that does not move it
            public void Join(Cand c)
            {
                weight += c.turn;
                hard |= c.hard;
                members.Add(c);
                if (locked.Contains(c.node)) return;
                if (c.forced || !_turn.TryGetValue(c.node, out float t) || c.turn > t) { _turn[c.node] = c.turn; own[c.node] = c.own; sOf[c.node] = c.s; }
                if (c.forced) { locked.Add(c.node); forced = true; }
            }

            // how far (ring spacings along the track) node i's vertex here draws the ring point onto itself: a corner
            // from further than a vertex on a curve, which loses little cut and slides the point along the skin if kept
            public float Reach(int i) => _turn[i] >= HardTurnDeg ? SnapReach : SoftSnapReach;
        }

        // vertices within tol of each other on the track parameter (around the seam too, on a whole ring) are one cluster
        private static List<Cluster> ClusterCands(List<Cand> cands, float tol, bool cyclic)
        {
            var sorted = cands.OrderBy(c => c.s).ToList();
            var groups = new List<List<Cand>>();
            foreach (Cand c in sorted)
            {
                if (groups.Count > 0 && c.s - groups[groups.Count - 1].Last().s <= tol) groups[groups.Count - 1].Add(c);
                else groups.Add(new List<Cand> { c });
            }
            if (cyclic && groups.Count > 1 && groups[0][0].s + 1f - groups[groups.Count - 1].Last().s <= tol)
            {
                groups[0].InsertRange(0, groups[groups.Count - 1]);
                groups.RemoveAt(groups.Count - 1);
            }
            var clusters = new List<Cluster>();
            foreach (List<Cand> g in groups)
            {
                var cl = new Cluster();
                float first = g[0].s;
                foreach (Cand c in g) cl.Add(c, c.s < first - 0.5f ? 1f : 0f);
                clusters.Add(cl);
            }
            return clusters;
        }

        // n split over the gaps in proportion to their size (largest remainder)
        private static int[] Apportion(float[] gaps, int n)
        {
            float total = gaps.Sum();
            var share = new int[gaps.Length];
            if (n <= 0 || total <= 0f) return share;
            var rem = new float[gaps.Length];
            int given = 0;
            for (int i = 0; i < gaps.Length; i++)
            {
                float exact = n * gaps[i] / total;
                share[i] = (int)exact;
                rem[i] = exact - share[i];
                given += share[i];
            }
            foreach (int i in Enumerable.Range(0, gaps.Length).OrderByDescending(i => rem[i]).Take(n - given)) share[i]++;
            return share;
        }

        private struct Target { public float s; public Cluster cluster; }

        // ---------------------------------------------------------------------------------------------------------
        // A spine's end node traces its section's END OUTLINE: the section with the vertices it can spare dropped,
        // until what is left moves the outline EndFreeTol at most and takes EndShare of the ring's points at most
        // (the vertex whose loss moves the outline least going first; a symmetric section's in mirror pairs, its
        // second half the exact mirror image of its first). It depends on the section and the points a ring alone,
        // not on the spine: two parts meeting at a section have the same end outline there, every corner of it a
        // ring point of both and every other ring point on a straight edge of it, so their rings trace one polygon.
        // (Each part's rings fitted to its own neighbours, the same section came out sampled two ways, a vertex on
        // one ring cut by the other: a gap in the skin, 8 cm on a ship; a V keel cut flat, 0.9 m.) The share left
        // over is what lets the ring follow the spine's other features and spread along a long straight edge.
        private sealed class End
        {
            public bool top, bottom;        // symmetric: a corner on the centreline at its top / bottom crossing
            public Vector2 topPt, botPt;    // symmetric: where the end outline crosses the centreline
            public float[] halfD;           // symmetric: the first half's corners, as fractions from the top crossing (0 .. 0.5 at the bottom)
            public float[] cornerFrac;      // every corner's fraction round the section's outline
            private Vector2[] _halfPts, _pts;
            private bool _sym;
            private float _c, _span;        // symmetric: the top crossing's fraction, and the first half's share of the perimeter

            public static End Of(Outline o, bool sym, float centre, int n)
            {
                int hcap = Mathf.Max(1, Mathf.Min((int)(EndShare * n / 2f) - 1, n / 2 - 1));
                var e = new End { _sym = sym };
                int V = o.poly.Length;
                if (!sym)
                {
                    bool[] keep = Simplify(o.poly, Enumerable.Range(0, V).ToArray(), int.MaxValue, 2 * hcap + 2);
                    int[] at = Enumerable.Range(0, V).Where(v => keep[v]).ToArray();
                    e.cornerFrac = at.Select(v => o.vFrac[v]).ToArray();
                    e._pts = at.Select(v => o.poly[v]).ToArray();
                    return e;
                }

                float c = e._c = centre, span = e._span = o.BottomCentre(centre) - centre;
                int topV = -1, botV = -1;
                var half = new List<int>();
                for (int v = 0; v < V; v++)
                {
                    float rel = Frac(o.vFrac[v] - c);
                    if (rel < 1e-6f || rel > 1f - 1e-6f) topV = v;
                    else if (Mathf.Abs(rel - span) < 1e-6f) botV = v;
                    else if (rel < span) half.Add(v);
                }
                half = half.OrderBy(v => Frac(o.vFrac[v] - c)).ToList();
                int h = half.Count;
                // the whole outline round from the top: [top] half [bottom] mirrored half
                int t0 = topV >= 0 ? 1 : 0, b0 = botV >= 0 ? 1 : 0, W = t0 + b0 + 2 * h;
                var q = new Vector2[W];
                var mate = new int[W];
                if (topV >= 0) q[0] = OnCentre(o.poly[topV]);
                if (botV >= 0) { q[t0 + h] = OnCentre(o.poly[botV]); mate[t0 + h] = t0 + h; }
                for (int j = 0; j < h; j++)
                {
                    Vector2 p = o.poly[half[j]];
                    int a = t0 + j, b = W - 1 - j;   // (b: as far back from the top as a is on from it)
                    q[a] = p;
                    q[b] = new Vector2(-p.x, p.y);
                    mate[a] = b;
                    mate[b] = a;
                }
                bool[] kept = Simplify(q, mate, 2 * hcap, int.MaxValue);
                int[] on = Enumerable.Range(0, h).Where(j => kept[t0 + j]).ToArray();
                e.halfD = on.Select(j => Mathf.Clamp(Frac(o.vFrac[half[j]] - c) * 0.5f / span, 0f, 0.5f)).ToArray();
                e._halfPts = on.Select(j => q[t0 + j]).ToArray();
                e.top = topV >= 0 && kept[0];
                e.bottom = botV >= 0 && kept[t0 + h];
                e.topPt = e.top ? q[0] : OnCentre(e._halfPts[0]);
                e.botPt = e.bottom ? q[t0 + h] : OnCentre(e._halfPts[e._halfPts.Length - 1]);
                var fr = new List<float>();
                if (e.top) fr.Add(c);
                foreach (float d in e.halfD) fr.Add(c + d * span / 0.5f);
                if (e.bottom) fr.Add(c + span);
                for (int j = e.halfD.Length - 1; j >= 0; j--) fr.Add(c + 1f - e.halfD[j] * (1f - span) / 0.5f);
                e.cornerFrac = fr.Select(Frac).ToArray();
                return e;
            }

            // the end outline's point at fraction d of the first half (0 the top crossing, 0.5 the bottom)
            public Vector2 AtD(float d)
            {
                int H = halfD.Length;
                int lo = -1;
                while (lo + 1 < H && halfD[lo + 1] <= d) lo++;
                float d0 = lo < 0 ? 0f : halfD[lo], d1 = lo + 1 < H ? halfD[lo + 1] : 0.5f;
                Vector2 p0 = lo < 0 ? topPt : _halfPts[lo], p1 = lo + 1 < H ? _halfPts[lo + 1] : botPt;
                return Vector2.Lerp(p0, p1, d1 - d0 > 1e-9f ? Mathf.Clamp01((d - d0) / (d1 - d0)) : 0f);
            }

            // the end outline's point for a fraction round the section's outline
            public Vector2 At(float x)
            {
                if (_sym)
                {
                    float rel = Frac(x - _c);
                    if (rel <= _span) return AtD(rel * 0.5f / _span);
                    Vector2 p = AtD((1f - rel) * 0.5f / (1f - _span));
                    return new Vector2(-p.x, p.y);
                }
                x = Frac(x);
                int C = cornerFrac.Length;
                int lo = C - 1;
                for (int j = 0; j < C; j++) if (cornerFrac[j] <= x) lo = j; else break;
                int hi = (lo + 1) % C;
                float len = Frac(cornerFrac[hi] - cornerFrac[lo]);
                if (C == 1 || len <= 1e-9f) return _pts[lo];
                return Vector2.Lerp(_pts[lo], _pts[hi], Mathf.Clamp01(Frac(x - cornerFrac[lo]) / len));
            }

            // whether a ring (fractions round the section's outline) has a point on every corner
            public bool Traced(float[] ring)
            {
                foreach (float c in cornerFrac)
                    if (!ring.Any(x => Mathf.Abs(Wrap(x - c)) < 1e-6f)) return false;
                return true;
            }

            // The vertices of a closed polygon to keep: the one whose loss moves the outline least (the furthest any
            // dropped vertex is from the edge that replaces it) goes while that is under EndFreeTol or there are more
            // than the caps allow (capOff: of those with a mate; capAll: in all). mate: a vertex's mirror image, which
            // goes with it; itself if it has none.
            private static bool[] Simplify(Vector2[] q, int[] mate, int capOff, int capAll)
            {
                int W = q.Length;
                var keep = Enumerable.Repeat(true, W).ToArray();
                int all = W, off = Enumerable.Range(0, W).Count(i => mate[i] != i);
                float Moved(int i)
                {
                    // the kept vertices either side, and the dropped ones between them
                    int a = (i + W - 1) % W, b = (i + 1) % W, guard = 0;
                    while (!keep[a] && guard++ < W) a = (a + W - 1) % W;
                    while (!keep[b] && guard++ < W) b = (b + 1) % W;
                    if (a == b) return float.MaxValue;
                    float worst = 0f;
                    for (int j = (a + 1) % W; j != b; j = (j + 1) % W) worst = Mathf.Max(worst, SegDist(q[j], q[a], q[b]));
                    return worst;
                }
                while (true)
                {
                    bool overOff = off > capOff, over = overOff || all > capAll;
                    int best = -1;
                    float bestErr = float.MaxValue;
                    for (int i = 0; i < W; i++)
                    {
                        int m = mate[i];
                        if (!keep[i] || m < i || (overOff && m == i)) continue;
                        if (all - (m == i ? 1 : 2) < 3 || (m != i && off <= 2)) continue;
                        keep[i] = keep[m] = false;
                        float err = Mathf.Max(Moved(i), Moved(m));
                        keep[i] = keep[m] = true;
                        // (a tie: the higher, then the further out; not the order they are listed in)
                        if (err < bestErr - 1e-9f || (best >= 0 && Mathf.Abs(err - bestErr) <= 1e-9f && (q[i].y > q[best].y || (q[i].y == q[best].y && Mathf.Abs(q[i].x) > Mathf.Abs(q[best].x)))))
                        { bestErr = err; best = i; }
                    }
                    if (best < 0 || (!over && bestErr >= EndFreeTol)) break;
                    int mb = mate[best];
                    keep[best] = keep[mb] = false;
                    all -= mb == best ? 1 : 2;
                    if (mb != best) off -= 2;
                }
                return keep;
            }

            private static float SegDist(Vector2 p, Vector2 a, Vector2 b)
            {
                Vector2 ab = b - a;
                float t = ab.sqrMagnitude > 1e-12f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
                return (p - (a + ab * t)).magnitude;
            }
        }
    }
}
