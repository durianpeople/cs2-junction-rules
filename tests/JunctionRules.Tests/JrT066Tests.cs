using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using JunctionRules.Core;
using G = JunctionRules.Core.BoxPaintGeometry;
using CW = JunctionRules.Core.CarriagewayOutline;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-066 (1.9.1): no inward notch the kerb does not force (owner 28 Nov 2026, "this is wrong"). The live node
    /// Fernbrook Street T (data/jrt066_node117822.json) got an L-shaped box in 1.9.0: a ~2 m x 5 m bite out of one corner
    /// where there is only open carriageway. Cause: on the through side the two Fernbrook halves' kerbs (each with its own
    /// footway, 5 m and 2 m) miss each other at the node and were joined end to end; the box followed that step. The solver's
    /// final check (StraightBox.FinalCheck) refuses any reflex corner the inset kerb does not force
    /// (StraightBox.UnforcedReflexCorners), for junction and entrance / exit boxes alike.
    /// 1.9.1 review (JR-T-066r) + owner rule (owner, 28 Nov 2026): "straight box over the step". Only where the kerb really
    /// steps at a through side (the two halves' footways differ by FootwayStepMin or more) is the step bridged by one straight
    /// piece along the WIDER half (SeamHull walk +1 / -1, no point deeper than the footway difference + JoinTolerance left
    /// out), each recorded in CarriagewayResult.Steps. Everywhere else the box is measured against each arm's real inset kerb
    /// (CarriagewayResult.Kerbs), never against the solver's own kerb lines alone (F2).
    /// </summary>
    internal static partial class Program
    {
        // ------------------------------------------------------------------ the reusable test helper

        /// <summary>
        /// Test-side check of the owner rule, independent of the solver's code: the reflex (inward) corners of the ring
        /// (turning right by more than StraightBox.BendAngle after orienting it counter-clockwise) that the kerb does not
        /// force. A corner is forced when some point of its wedge (the triangle of the corner and its two neighbours, which
        /// the box leaves out) more than StraightBox.NotchEps past the wedge's open side lies nearer a kerb line than keep
        /// (= not allowed area: the inset kerb turns into the box there). A corner itself no more than NotchEps past that
        /// side is no notch. The wedge is sampled on a 5 cm grid; the kerb distance is exact (point to segment).
        /// </summary>
        internal static List<V2> UnforcedReflexCorners(IList<V2> ring, IList<List<V3>> kerb, double keep)
        {
            var r = new List<V2>();
            if (ring == null || ring.Count < 4) return r;
            var p = new List<V2>(ring);
            if (G.SignedArea(p) < 0) p.Reverse();
            var segs = new List<(V2 A, V2 B)>();
            if (kerb != null) foreach (var l in kerb) if (l != null) for (int i = 0; i + 1 < l.Count; i++) segs.Add((l[i].XZ, l[i + 1].XZ));
            double KerbDist(V2 q) { double best = double.MaxValue; foreach (var s in segs) best = Math.Min(best, G.DistanceToSegment(q, s.A, s.B)); return best; }
            int n = p.Count;
            const double step = 0.05;
            for (int i = 0; i < n; i++)
            {
                V2 a = p[(i + n - 1) % n], v = p[i], b = p[(i + 1) % n];
                V2 e1 = v - a, e2 = b - v, ab = b - a;
                if (e1.Length < 1e-9 || e2.Length < 1e-9 || ab.Length < 1e-9) continue;
                if (Math.Atan2(V2.Cross(e1, e2), V2.Dot(e1, e2)) >= -StraightBox.BendAngle) continue;
                double depth = V2.Cross(ab, v - a) / ab.Length;
                if (depth <= StraightBox.NotchEps) continue;
                // a corner that touches the kerb's keep line leaves no air between it and the kerb: the kerb turns there
                bool forced = KerbDist(v) < keep + StraightBox.NotchEps;
                double minX = Math.Min(a.X, Math.Min(v.X, b.X)), maxX = Math.Max(a.X, Math.Max(v.X, b.X));
                double minZ = Math.Min(a.Z, Math.Min(v.Z, b.Z)), maxZ = Math.Max(a.Z, Math.Max(v.Z, b.Z));
                for (double x = minX; x <= maxX + 1e-9 && !forced; x += step)
                    for (double z = minZ; z <= maxZ + 1e-9 && !forced; z += step)
                    {
                        var q = new V2(x, z);
                        // inside the wedge (a, b, v counter-clockwise), past its open side by more than NotchEps
                        if (V2.Cross(ab, q - a) / ab.Length <= StraightBox.NotchEps) continue;
                        if (V2.Cross(v - b, q - b) < 0 || V2.Cross(a - v, q - v) < 0) continue;
                        if (KerbDist(q) < keep - 0.02) forced = true;
                    }
                if (!forced) r.Add(v);
            }
            return r;
        }

        private static string JrT066Pts(IEnumerable<V2> q) => string.Join(" ", q.Select(v => $"({v.X:0.00}, {v.Z:0.00})"));

        private static double JrT066LineDist(V2 q, IList<V3> line)
        {
            if (line == null || line.Count == 0) return double.MaxValue;
            if (line.Count == 1) return V2.Distance(q, line[0].XZ);
            double best = double.MaxValue;
            for (int i = 0; i + 1 < line.Count; i++) best = Math.Min(best, G.DistanceToSegment(q, line[i].XZ, line[i + 1].XZ));
            return best;
        }

        /// <summary>
        /// JR-T-066r F2: the REAL kerb, rebuilt from the result's own data and not from the solver's kerb lines: every arm's
        /// inset kerb halves as they went into the merge (CarriagewayResult.Kerbs), with only the points each recorded footway
        /// step (CarriagewayResult.Steps) left out removed, and each step's straight piece added. A box measured against this
        /// cannot hide a hull that replaced real kerb points anywhere but across a step. Also returns why the steps are not
        /// valid (a dropped point not on the wider arm's kerb, or deeper than the step allows), null when they are.
        /// </summary>
        internal static List<List<V3>> JrT066RealKerb(CarriagewayResult res, out string bad)
        {
            bad = null;
            var dropped = new List<V2>();
            foreach (var st in res.Steps)
            {
                if (st.WideArm < 0 || st.WideArm >= res.Kerbs.Count) { bad = $"step's wide arm {st.WideArm} not in the kerbs"; continue; }
                var ks = res.Kerbs[st.WideArm];
                if (!(st.WideFootway - st.NarrowFootway >= CW.FootwayStepMin - 1e-9)) bad = $"step {st.NarrowFootway:0.00}|{st.WideFootway:0.00} m is no step";
                foreach (var v in st.Dropped)
                {
                    if (Math.Min(JrT066LineDist(v.XZ, ks.LeftKerb), JrT066LineDist(v.XZ, ks.RightKerb)) > 1e-6) bad = $"dropped point ({v.X:0.00}, {v.Z:0.00}) not on arm {st.WideArm + 1}'s kerb";
                    double depth = G.DistanceToSegment(v.XZ, st.From, st.To);
                    if (depth > st.MaxDepth + 1e-6) bad = $"dropped point ({v.X:0.00}, {v.Z:0.00}) {depth:0.00} m off the step piece (max {st.MaxDepth:0.00})";
                    dropped.Add(v.XZ);
                }
            }
            var r = new List<List<V3>>();
            foreach (var ks in res.Kerbs)
                foreach (var line in new[] { ks.LeftKerb, ks.RightKerb })
                {
                    if (line == null) continue;
                    var run = new List<V3>();
                    foreach (var v in line)
                    {
                        if (dropped.Any(d => V2.Distance(d, v.XZ) < 1e-6)) { if (run.Count > 0) r.Add(run); run = new List<V3>(); continue; }
                        run.Add(v);
                    }
                    if (run.Count > 0) r.Add(run);
                }
            foreach (var st in res.Steps) r.Add(new List<V3> { V3.FromXZ(st.From, 0), V3.FromXZ(st.To, 0) });
            return r;
        }

        /// <summary>A copy of a ring with a bite (along x along, across) cut out of corner k: a reflex corner off any kerb.</summary>
        private static List<V2> JrT066Bite(IList<V2> ring, int k, double along, double across)
        {
            int n = ring.Count;
            V2 v = ring[k], d1 = (ring[(k + n - 1) % n] - v).Normalized, d2 = (ring[(k + 1) % n] - v).Normalized;
            var r = new List<V2>();
            for (int i = 0; i < n; i++)
            {
                if (i != k) { r.Add(ring[i]); continue; }
                r.Add(v + d1 * along);
                r.Add(v + d1 * along + d2 * across);
                r.Add(v + d2 * across);
            }
            return r;
        }

        // ------------------------------------------------------------------ the node fixture

        private sealed class JrT066Node
        {
            public List<ArmInput> Arms = new List<ArmInput>();
            public List<CrosswalkStrip> Marks = new List<CrosswalkStrip>();
            public List<int> MarkArm = new List<int>();
            public List<V2> Conflicts;
            public V2 Centre;
            public double Margin;
            public bool Signals;
            public List<V2> Live190, Offline190, Shape180;
            public double Live190Area, Offline190Area, Shape180Area;
        }

        private static List<V2> JrT066Ring(JsonElement e) => e.GetProperty("outline").EnumerateArray().Select(p => new V2(p[0].GetDouble(), p[1].GetDouble())).ToList();

        /// <summary>The fixture's arms as BoxShapes.Junction builds them (the game's kerb remap, the logged footways), each
        /// arm's marking as a 0.3 m strip whose junction-side edge sits the marking margin before the logged box start
        /// (held first, else the stop line), conflict points from the lane paths.</summary>
        private static JrT066Node JrT066Load()
        {
            var d = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tests", "JunctionRules.Tests", "data", "jrt066_node117822.json"))).RootElement;
            var n = new JrT066Node
            {
                Centre = new V2(d.GetProperty("centre")[0].GetDouble(), d.GetProperty("centre")[1].GetDouble()),
                Margin = d.GetProperty("margin").GetDouble(),
                Signals = d.GetProperty("signals").GetBoolean(),
            };
            double[] stops = JrT064Arr(d.GetProperty("logStops"));
            var held = new Dictionary<int, double>();
            foreach (var p in d.GetProperty("logHeld").EnumerateObject()) held[int.Parse(p.Name)] = p.Value.GetDouble();
            int k = 0;
            foreach (var a in d.GetProperty("arms").EnumerateArray())
            {
                double[] oa = JrT064Arr(a.GetProperty("outerA")), ia = JrT064Arr(a.GetProperty("innerA")), ob = JrT064Arr(a.GetProperty("outerB")), ib = JrT064Arr(a.GetProperty("innerB"));
                var x = new ArmInput
                {
                    OuterA = G5bSample(oa), InnerA = G5bSample(ia), OuterB = G5bSample(ob), InnerB = G5bSample(ib),
                    InsetA = a.GetProperty("insetA").GetDouble(), InsetB = a.GetProperty("insetB").GetDouble(),
                    Yielding = a.GetProperty("yielding").GetBoolean(),
                };
                x.HalfA = V2.Distance(x.OuterA[0].XZ, x.InnerA[0].XZ);
                x.HalfB = V2.Distance(x.OuterB[0].XZ, x.InnerB[0].XZ);
                x.RemapA = new KerbRemap { Outer = G5bCtrl(oa), Inner = G5bCtrl(ia), Offsets = JrT064Arr(a.GetProperty("offL")), Targets = JrT064Arr(a.GetProperty("tgtL")), OuterIsLeft = true, Half = a.GetProperty("compHalfA").GetDouble() };
                x.RemapB = new KerbRemap { Outer = G5bCtrl(ob), Inner = G5bCtrl(ib), Offsets = JrT064Arr(a.GetProperty("offR")), Targets = JrT064Arr(a.GetProperty("tgtR")), OuterIsLeft = false, Half = a.GetProperty("compHalfB").GetDouble() };
                double start = held.TryGetValue(k + 1, out double h) ? h : (stops != null && k < stops.Length ? stops[k] : 0);
                if (start > 1e-6)
                {
                    double edge = start - n.Margin;
                    var ka = CW.KerbLine(x.OuterA, x.InnerA, x.HalfA, x.InsetA, x.OuterB[0].XZ);
                    var kb = CW.KerbLine(x.OuterB, x.InnerB, x.HalfB, x.InsetB, x.OuterA[0].XZ);
                    V2 p = ka[0].XZ, q = kb[0].XZ, mid = (p + q) * 0.5, across = (q - p).Normalized;
                    var nrm = new V2(-across.Z, across.X);
                    if (V2.Dot(nrm, n.Centre - mid) < 0) nrm = nrm * -1;
                    const double w = 0.3;
                    n.Marks.Add(new CrosswalkStrip(p + nrm * (edge - w / 2), q + nrm * (edge - w / 2), w, true));
                    n.MarkArm.Add(k);
                }
                n.Arms.Add(x);
                k++;
            }
            var paths = new List<LanePath>();
            foreach (var p in d.GetProperty("paths").EnumerateArray())
                paths.Add(new LanePath(G5bSample(JrT064Arr(p.GetProperty("ctrl"))).Select(v => v.XZ).ToList(), JrT064Key(p.GetProperty("from").GetString()), JrT064Key(p.GetProperty("to").GetString())));
            n.Conflicts = StraightBox.ConflictPoints(paths);
            n.Live190 = JrT066Ring(d.GetProperty("live190"));
            n.Live190Area = d.GetProperty("live190").GetProperty("area").GetDouble();
            n.Offline190 = JrT066Ring(d.GetProperty("offline190"));
            n.Offline190Area = d.GetProperty("offline190").GetProperty("area").GetDouble();
            n.Shape180 = JrT066Ring(d.GetProperty("shape180"));
            n.Shape180Area = d.GetProperty("shape180").GetProperty("area").GetDouble();
            return n;
        }

        // ------------------------------------------------------------------ the tests

        private static void JrT066Tests()
        {
            var keep = KerbKeep.At(KerbClearance.Default);
            double total = keep.Total;

            // ---- the helper itself (core and test side agree)
            {
                // an L: a 10 x 10 square with a 4 x 4 bite out of its top-right corner; the kerb a straight line far above
                var L = new List<V2> { new V2(0, 0), new V2(10, 0), new V2(10, 6), new V2(6, 6), new V2(6, 10), new V2(0, 10) };
                var far = new List<List<V3>> { new List<V3> { new V3(-5, 0, 20), new V3(15, 0, 20) } };
                var core = StraightBox.UnforcedReflexCorners(L, far, total);
                var test = UnforcedReflexCorners(L, far, total);
                Check(core.Count == 1 && V2.Distance(core[0], new V2(6, 6)) < 1e-9 && test.Count == 1, $"JR-T-066 helper: an L with open carriageway in its bite has one unforced corner (core {JrT066Pts(core)}, test {JrT066Pts(test)})");
                // the same L where the kerb itself turns into the box at the corner (the block corner sits in the bite)
                var corner = new List<List<V3>> { new List<V3> { new V3(10 + total, 0, -5), new V3(10 + total, 0, 6 + total), new V3(6 + total, 0, 6 + total), new V3(6 + total, 0, 15) } };
                core = StraightBox.UnforcedReflexCorners(L, corner, total);
                test = UnforcedReflexCorners(L, corner, total);
                Check(core.Count == 0 && test.Count == 0, $"JR-T-066 helper: an L whose kerb turns into the box at the corner is forced (core {core.Count}, test {test.Count})");
                // a convex quad: nothing to find
                var sq = new List<V2> { new V2(0, 0), new V2(10, 0), new V2(10, 10), new V2(0, 10) };
                Check(StraightBox.UnforcedReflexCorners(sq, far, total).Count == 0 && UnforcedReflexCorners(sq, far, total).Count == 0, "JR-T-066 helper: a convex ring has none");
                // clockwise input is oriented first
                var Lcw = new List<V2>(L);
                Lcw.Reverse();
                Check(StraightBox.UnforcedReflexCorners(Lcw, far, total).Count == 1 && UnforcedReflexCorners(Lcw, far, total).Count == 1, "JR-T-066 helper: orientation does not matter");
                // a jog no deeper than NotchEps is no notch
                var jog = new List<V2> { new V2(0, 0), new V2(10, 0), new V2(10, 5), new V2(10 - StraightBox.NotchEps * 0.5, 5.01), new V2(10 - StraightBox.NotchEps * 0.5, 10), new V2(0, 10) };
                Check(StraightBox.UnforcedReflexCorners(jog, far, total).Count == 0 && UnforcedReflexCorners(jog, far, total).Count == 0, "JR-T-066 helper: a jog no deeper than NotchEps is not a notch");
                // a side that follows a slight kerb bend: the corner (0.06 m past its chord) sits 0.04 m off the inset kerb, which
                // itself comes only 0.02 m past the chord: no air for a straight side, so the kerb forces it (live: node 696034)
                var bend = new List<V2> { new V2(0, 0), new V2(9.9, 0), new V2(9.84, 5), new V2(9.9, 10), new V2(0, 10) };
                var bent = new List<List<V3>> { new List<V3> { new V3(9.9 + total, 0, -5), new V3(9.88 + total, 0, 5), new V3(9.9 + total, 0, 15) } };
                core = StraightBox.UnforcedReflexCorners(bend, bent, total);
                test = UnforcedReflexCorners(bend, bent, total);
                Check(core.Count == 0 && test.Count == 0, $"JR-T-066 helper: a corner on the inset kerb (slight bend followed) is forced (core {core.Count}, test {test.Count})");
                Check(StraightBox.UnforcedReflexCorners(bend, far, total).Count == 1 && UnforcedReflexCorners(bend, far, total).Count == 1, "JR-T-066 helper: the same corner with the kerb far away is a notch");
            }

            // ---- SeamHull on its own
            {
                // halves along z = 0 (box above: +z) going +x; the first half's tail runs into the box toward the node middle,
                // the second starts back out on the kerb line: the hull leaves the tail out and joins kerb line to kerb line
                var p = new List<V3> { new V3(-6, 0, 0), new V3(-4, 0, 0), new V3(-2, 0, 0), new V3(-1, 0, 0.8), new V3(0, 0, 1.6) };
                var q = new List<V3> { new V3(0.5, 0, 0), new V3(2, 0, 0), new V3(4, 0, 0), new V3(6, 0, 0) };
                var h = CW.SeamHull(p, q, out int dropped);
                Check(dropped == 2 && h.Count == 7 && V2.Distance(h[2].XZ, new V2(-2, 0)) < 1e-9 && V2.Distance(h[3].XZ, new V2(0.5, 0)) < 1e-9,
                    $"JR-T-066 SeamHull: the tail into the box is left out, kerb line joined to kerb line ({dropped} dropped, {h.Count} points)");
                // Fernbrook's case: two parallel halves, the second 2.5 m further out (its footway 3 m narrower): the taper
                // from the first half's mouth to the second half's node end (the game draws one kerb across the node)
                var p1 = new List<V3> { new V3(-6, 0, 0), new V3(-4, 0, 0), new V3(-2, 0, 0), new V3(0, 0, 0) };
                var q1 = new List<V3> { new V3(0, 0, -2.5), new V3(2, 0, -2.5), new V3(4, 0, -2.5) };
                var h1 = CW.SeamHull(p1, q1, out int d1);
                Check(d1 == 3 && h1.Count == 4 && V2.Distance(h1[0].XZ, new V2(-6, 0)) < 1e-9 && V2.Distance(h1[1].XZ, new V2(0, -2.5)) < 1e-9,
                    $"JR-T-066 SeamHull: a step out becomes the taper from the narrower half's mouth to the wider half ({d1} dropped)");
                // JR-T-066r: the limited hull walks only the wider half (p1 here: its kerb sits 2.5 m nearer the box) and never
                // chords deeper than maxDepth past a kerb point it leaves out
                var w1 = CW.SeamHull(p1, q1, +1, 2.5 + CW.JoinTolerance, out int dw1);
                Check(dw1 == 3 && w1.Count == 4 && V2.Distance(w1[1].XZ, new V2(0, -2.5)) < 1e-9, $"JR-T-066r SeamHull walk +1, step 2.5 m: the wider half's 3 points inside the step left out ({dw1})");
                var w2 = CW.SeamHull(p1, q1, +1, 1.75, out int dw2);
                Check(dw2 == 1 && w2.Count == 6, $"JR-T-066r SeamHull walk +1, max depth 1.75 m: stops where the next point lies deeper than the step band ({dw2} dropped)");
                var w3 = CW.SeamHull(p1, q1, -1, 2.75, out int dw3);
                Check(dw3 == 0 && w3.Count == 7, $"JR-T-066r SeamHull walk -1: the narrower half keeps every point ({dw3} dropped)");
                var w4 = CW.SeamHull(p, q, -1, 2.75, out int dw4);
                Check(dw4 == 0 && w4.Count == 9 && dropped == 2, $"JR-T-066r SeamHull walk -1: a tail into the box on the other half is NOT chorded away (limited {dw4}, free hull {dropped})");
                // halves that miss each other only along the same line: unchanged
                var p2 = new List<V3> { new V3(-4, 0, 0), new V3(-2, 0, 0), new V3(0, 0, 0) };
                var q2 = new List<V3> { new V3(0.3, 0, 0), new V3(2, 0, 0), new V3(4, 0, 0) };
                var h2 = CW.SeamHull(p2, q2, out int d2);
                Check(d2 == 0 && h2.Count == 6, $"JR-T-066 SeamHull: collinear halves stay as they are ({d2} dropped)");
                // a kerb that turns toward the box past the seam: nothing to leave out
                var p3 = new List<V3> { new V3(-4, 0, 0), new V3(-2, 0, 0), new V3(0, 0, 0) };
                var q3 = new List<V3> { new V3(0.2, 0, 0.1), new V3(2, 0, 1), new V3(4, 0, 2) };
                var h3 = CW.SeamHull(p3, q3, out int d3);
                Check(d3 == 0 && h3.Count == 6, $"JR-T-066 SeamHull: a kerb turning toward the box keeps every point ({d3} dropped)");
                Check(CW.SeamHull(null, q, out int d4).Count == q.Count && d4 == 0, "JR-T-066 SeamHull: a missing half returns the other");
            }

            // ---- the live node (Fernbrook Street T)
            var n = JrT066Load();
            Check(n.Arms.Count == 3 && n.Marks.Count == 3, $"JR-T-066 fixture: 3 arms, 3 markings (zebras on both Fernbrook arms, the side road's give-way) ({n.Arms.Count}, {n.Marks.Count})");
            Check(!n.Arms[0].Yielding && !n.Arms[1].Yielding && n.Arms[2].Yielding, "JR-T-066 fixture: Fernbrook priority both ways, the side road gives way");

            // the 1.9.0 shapes: offline matches live, and the bite corner is the notch the owner saw
            double vmax = 0;
            for (int i = 0; i < n.Live190.Count; i++) vmax = Math.Max(vmax, V2.Distance(n.Live190[i], n.Offline190[i]));
            Check(n.Live190.Count == 6 && n.Offline190.Count == 6 && vmax < 0.05, $"JR-T-066 fixture: 1.9.0 offline = live, vertex for vertex ({vmax:0.000} m)");

            var res = CW.BuildStraight(n.Arms, n.Centre, n.Marks, n.Margin, n.Conflicts, n.Signals, keep);
            Check(res.Outline != null && res.Straight != null, $"JR-T-066 C 0.4: box built ({res.Failure})");
            if (res.Outline == null || res.Straight == null) return;
            var sb = res.Straight;
            var ring = G.ToXZ(res.Outline);
            Check(res.Notes.Any(s => s.Contains("do not meet (through side, footway step 2.00|5.00 m): straight across the step")), "JR-T-066r: the through-side seam (Fernbrook 2 m against 5 m footway) goes straight across the step, not end to end");
            Check(res.Steps.Count == 1 && res.Steps[0].Dropped.Count == 11 && Math.Abs(res.Steps[0].NarrowFootway - 2) < 1e-6 && Math.Abs(res.Steps[0].WideFootway - 5) < 1e-6,
                $"JR-T-066r: one step recorded, 11 kerb points of the 5 m half inside it ({res.Steps.Count} step(s), {res.Steps.Sum(x => x.Dropped.Count)} points)");

            // F2: measured against the REAL kerb (each arm's inset kerb, only the step's own points replaced by the step piece)
            var real = JrT066RealKerb(res, out string stepBad);
            Check(stepBad == null, $"JR-T-066r F2: every left-out kerb point is on the wider arm's kerb and inside the step band ({stepBad})");
            double realGap = JrT064fKerbGap(ring, real);
            Check(realGap >= total - 1e-4, $"JR-T-066r F2: every side at least C + spill off the real kerb ({realGap:0.000} m, need {total:0.000})");
            var unforcedReal = UnforcedReflexCorners(ring, real, total);
            Check(unforcedReal.Count == 0, $"JR-T-066r F2: no unforced notch against the real kerb ({JrT066Pts(unforcedReal)})");
            // the check above can fail: a step that also claims (drops) a real kerb point away from the step is caught
            {
                var st = res.Steps[0];
                var far = res.Kerbs[st.WideArm].LeftKerb.Concat(res.Kerbs[st.WideArm].RightKerb).OrderByDescending(v => G.DistanceToSegment(v.XZ, st.From, st.To)).First();
                st.Dropped.Add(far);
                JrT066RealKerb(res, out string caught);
                st.Dropped.RemoveAt(st.Dropped.Count - 1);
                Check(caught != null && caught.Contains("off the step piece"), $"JR-T-066r F2: a kerb point away from the step taken by the hull is caught ({caught})");
            }

            // the owner rule
            var unforced = UnforcedReflexCorners(ring, sb.KerbLines, total);
            Check(unforced.Count == 0 && StraightBox.UnforcedReflexCorners(ring, sb.KerbLines, total).Count == 0, $"JR-T-066 owner rule: no inward notch the kerb does not force ({JrT066Pts(unforced)})");
            var old = UnforcedReflexCorners(n.Live190, real, total);
            Check(old.Count == 1 && V2.Distance(old[0], new V2(1028.93, 690.36)) < 0.05 && StraightBox.UnforcedReflexCorners(n.Live190, sb.KerbLines, total).Count == 1,
                $"JR-T-066 owner rule: the 1.9.0 box's bite corner is an unforced notch against the real kerb ({JrT066Pts(old)})");
            // F5: the solver's final check itself refuses that box (not just the helper), and passes the new one
            // (the 1.9.0 shape shrunk 0.5 % about its centroid, a few cm: it was painted right on the 1.9.0 clearance line, so
            // against 1.9.1's kerb the footprint check could catch a 0.00-0.01 m overlap first; the bite stays the same)
            var c190 = new V2(n.Live190.Average(v => v.X), n.Live190.Average(v => v.Z));
            var live190in = n.Live190.Select(v => c190 + (v - c190) * 0.995).ToList();
            string refuse = StraightBox.FinalCheck(live190in, sb.Allowed, sb.KerbLines, total, keep.Clearance, out _);
            var at = refuse == null ? null : System.Text.RegularExpressions.Regex.Match(refuse, @"does not force at \((-?[0-9.]+), (-?[0-9.]+)\)");
            Check(refuse != null && refuse.StartsWith("no box: the box would have an inward notch the kerb does not force at") && at.Success
                && V2.Distance(new V2(double.Parse(at.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), double.Parse(at.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)), new V2(1028.93, 690.36)) < 0.15,
                $"JR-T-066r F5: StraightBox.FinalCheck refuses the live 1.9.0 Fernbrook box at its bite corner ({refuse})");
            Check(StraightBox.FinalCheck(ring, sb.Allowed, sb.KerbLines, total, keep.Clearance, out _) == null, "JR-T-066r F5: StraightBox.FinalCheck passes the 1.9.1 box");

            // every other rule kept
            Check(sb.Allowed != null && StraightBox.FootprintInside(ring, sb.Allowed, out _, out _) && JrT064fOutside(ring, sb.Allowed) <= 1e-3,
                $"JR-T-066: footprint inside the allowed area ({JrT064fOutside(ring, sb.Allowed ?? new List<V2>()):0.0000} m out)");
            double gap = Math.Min(JrT064fKerbGap(ring, sb.KerbLines), realGap);
            Check(gap >= total - 1e-4 && Math.Abs(sb.Clearance - keep.Clearance) < 1e-9, $"JR-T-066: every side at least C + spill off the kerb ({gap:0.000} m, need {total:0.000})");
            Check(G.IsSimple(ring) && ring.Count <= 8, $"JR-T-066: simple straight-sided ring ({ring.Count} vertices)");
            for (int m = 0; m < n.Marks.Count; m++)
            {
                double g = double.MaxValue;
                for (int i = 0; i < ring.Count; i++) g = Math.Min(g, StraightBox.SegmentToStrip(ring[i], ring[(i + 1) % ring.Count], n.Marks[m]));
                bool inside = G.Contains(ring, (n.Marks[m].A + n.Marks[m].B) * 0.5, 0);
                bool priority = !n.Arms[n.MarkArm[m]].Yielding;
                // the priority (Fernbrook) mouths sit on their zebras' margin lines; the side road's mouth slides further in
                // (the yielding slide decides it, as in 1.9.0) but never onto its marking
                Check(!inside && (priority ? Math.Abs(g - n.Margin) < 0.02 : g >= n.Margin - 0.02),
                    $"JR-T-066: arm {n.MarkArm[m] + 1} mouth {(priority ? "on" : "behind")} its marking's {n.Margin} m margin line ({g:0.000} m)");
            }
            Check(sb.Rule == BoxShapeRule.PriorityRoad && sb.Shift[1] == 0, $"JR-T-066: priority-road rule, priority mouths do not slide ({sb.RuleText})");
            int cpOut = n.Conflicts.Count(c => !G.Contains(ring, c, 1e-3));
            Check(cpOut == 0, $"JR-T-066: all conflict points inside ({cpOut}/{n.Conflicts.Count} outside; the node's 4 lane paths do not cross)");
            double area = Math.Abs(G.SignedArea(res.Outline));
            Check(area >= n.Offline190Area - 1e-6, $"JR-T-066: area at least the 1.9.0 notched box ({area:0.00} m2 against {n.Offline190Area:0.00})");

            // 1.8.0 comparison: bigger, five sides, but over the kerb (its 0.4.0 "one kerb" inset 5 m on both halves)
            double gap180 = JrT064fKerbGap(n.Shape180, real);
            Check(n.Shape180.Count == 5 && gap180 < total, $"JR-T-066 comparison: 1.8.0 painted {n.Shape180Area:0.00} m2 with 5 sides but only {gap180:0.00} m off the kerb (needs {total:0.00})");
            Console.WriteLine($"    JR-T-066 Fernbrook Street T: 1.8.0 {n.Shape180Area:0.00} m2 (5 sides, {gap180:0.00} m off the kerb), 1.9.0 {n.Offline190Area:0.00} m2 (live {n.Live190Area:0.00}, L-shaped, notch at {JrT066Pts(old)}), 1.9.1 {area:0.00} m2 ({ring.Count} sides, {gap:0.00} m off the kerb, no notch)");

            // ---- synthetic: a T whose through side's two halves have different footways (2 m against 5 m)
            {
                var arms = Synth(new double[] { 0, 90, 180 }, 8, 20, 6, 3, new[] { false, true, false });
                arms[0].InsetB = 2;
                arms[2].InsetA = 5;
                var r = CW.BuildStraight(arms, new V2(0, 0), null, 0.5, null, false, keep);
                Check(r.Outline != null, $"JR-T-066 synthetic T, through side 2 m against 5 m footway: builds ({r.Failure})");
                if (r.Outline != null)
                {
                    var rr = G.ToXZ(r.Outline);
                    var rk = JrT066RealKerb(r, out string bad);
                    Check(r.Steps.Count == 1 && bad == null && r.Steps[0].WideFootway - r.Steps[0].NarrowFootway > 2.9, $"JR-T-066r synthetic T, 2 m against 5 m: one step, its left-out points inside the step band ({r.Steps.Count}, {bad})");
                    var u = UnforcedReflexCorners(rr, rk, total);
                    Check(u.Count == 0 && UnforcedReflexCorners(rr, r.Straight.KerbLines, total).Count == 0, $"JR-T-066 synthetic T, 2 m against 5 m: no unforced notch ({JrT066Pts(u)})");
                    Check(JrT064fKerbGap(rr, rk) >= total - 1e-4 && JrT064fKerbGap(rr, r.Straight.KerbLines) >= total - 1e-4, "JR-T-066 synthetic T, 2 m against 5 m: every side at least C + spill off the real kerb");
                }
            }

            // ---- F3: no step, no hull. The same T with footways 3.00 against 3.05 m (under FootwayStepMin; live node 226015
            // read 3|3 with the halves 0.01 m apart): joined end to end as in 1.9.0, no kerb point left out
            {
                var arms = Synth(new double[] { 0, 90, 180 }, 8, 20, 6, 3, new[] { false, true, false });
                arms[0].InsetB = 3.05;
                var r = CW.BuildStraight(arms, new V2(0, 0), null, 0.5, null, false, keep);
                Check(r.Outline != null, $"JR-T-066r no step (3.00 against 3.05 m): builds ({r.Failure})");
                Check(r.Steps.Count == 0 && !r.Notes.Any(x => x.Contains("straight across the step")), $"JR-T-066r no step: no step recorded, no hull ({r.Steps.Count}; {string.Join(" / ", r.Notes.Where(x => x.Contains("do not meet")))})");
                if (r.Outline != null)
                {
                    var rr = G.ToXZ(r.Outline);
                    var rk = JrT066RealKerb(r, out _);
                    Check(JrT064fKerbGap(rr, rk) >= total - 1e-4 && UnforcedReflexCorners(rr, rk, total).Count == 0, "JR-T-066r no step: clear of the real kerb, no unforced notch");
                }
            }

            // ---- F8: exit / entrance boxes go through the same final check
            {
                var straight = new List<V3> { new V3(-10, 0, 0), new V3(-5, 0, 0), new V3(0, 0, 0), new V3(5, 0, 0), new V3(10, 0, 0) };
                var bend = Arc(30, 12);
                foreach (var (name, c, exit) in new[] { ("straight road", straight, new V2(1, 2)), ("bend R 30 m", bend, OnArc(30, 6, -1.5)) })
                {
                    var r = EntranceBox.BuildStraight(c, 8, 3, 3, null, 0.5, exit, keep);
                    Check(r.Outline != null, $"JR-T-066r F8 exit box, {name}: builds ({r.Failure})");
                    if (r.Outline == null) continue;
                    var xz = G.ToXZ(r.Outline);
                    var u = UnforcedReflexCorners(xz, r.KerbLines, total);
                    Check(u.Count == 0 && StraightBox.FinalCheck(xz, r.Allowed, r.KerbLines, total, keep.Clearance, out _) == null,
                        $"JR-T-066r F8 exit box, {name}: no unforced notch, passes the final check ({JrT066Pts(u)})");
                    // a bite out of a corner (open carriageway in it): the final check refuses it with the place
                    int k = 0;
                    var bit = JrT066Bite(xz, k, 2.0, 1.0);
                    string why = StraightBox.FinalCheck(bit, r.Allowed, r.KerbLines, total, keep.Clearance, out _);
                    Check(why != null && why.StartsWith("no box: the box would have an inward notch the kerb does not force at"),
                        $"JR-T-066r F8 exit box, {name}: the same box with a 2 x 1 m bite out of a corner is refused ({why})");
                }
            }
        }

        private static void JrT066RepoTests()
        {
            string root = RepoRoot();
            string R(params string[] p) => File.ReadAllText(Path.Combine(new[] { root, "JunctionRules" }.Concat(p).ToArray()));
            string sb = R("Core", "StraightBox.cs"), cw = R("Core", "CarriagewayOutline.cs"), eb = R("Core", "EntranceBox.cs");
            // the final check in Solve: after the kerb distance check, before the result is filled; refuses with a reason
            int call = sb.IndexOf("string fail = FinalCheck(xz, ctx.Allowed, ctx.Kerb, ctx.Keep, cl, out double kc);", StringComparison.Ordinal);
            int fill = sb.IndexOf("res.KerbClear = kc;", StringComparison.Ordinal);
            int fc = sb.IndexOf("public static string FinalCheck(", StringComparison.Ordinal);
            int kd = sb.IndexOf("return $\"no box: the painted footprint would come", fc, StringComparison.Ordinal);
            int nt = sb.IndexOf("var notch = UnforcedReflexCorners(xz, kerb, keep);", fc, StringComparison.Ordinal);
            Check(call > 0 && fill > call && fc > 0 && kd > fc && nt > kd && sb.Contains("no box: the box would have an inward notch the kerb does not force at"), "JR-T-066 repo: Solve's final check (StraightBox.FinalCheck: footprint, kerb distance, then notch) refuses an unforced notch (no box, with the place)");
            // junction and entrance / exit boxes both go through Solve
            Check(cw.Contains("StraightBox.Solve(") && eb.Contains("StraightBox.Solve("), "JR-T-066 repo: junction and entrance / exit boxes both end in StraightBox.Solve's final check");
            Check(cw.Contains("var hull = SeamHull(ex, rev, walk, maxDepth, out int dropped);") && cw.Contains("if (step && !IsCorner(arms[order[k].idx], arms[order[(k + 1) % n].idx], ex[ex.Count - 1].XZ))")
                && !cw.Contains("chain.AddRange(SeamHull(ex, rev, out int dropped));"),
                "JR-T-066r repo: only through-side footway steps go straight across (limited SeamHull); corners and no-step seams keep the plain join");
            Check(sb.Contains("1.9.1 (JR-T-066") && cw.Contains("1.9.1 (JR-T-066"), "JR-T-066 repo: changes carry their 1.9.1 (JR-T-066) comment");
            string dev = File.ReadAllText(Path.Combine(root, "DEVIATIONS.md"));
            Check(cw.Contains("owner, 28 Nov 2026") && sb.Contains("owner, 28 Nov 2026") && dev.Contains("owner, 28 Nov 2026") && dev.Contains("straight box over the step"),
                "JR-T-066r repo: the owner rule \"straight box over the step\" (owner, 28 Nov 2026) is recorded in CarriagewayOutline, StraightBox and DEVIATIONS");
            // F7: no private paths in any file this change commits (public repo)
            var files = new[] { Path.Combine(root, "tests", "JunctionRules.Tests", "data", "jrt066_node117822.json"), Path.Combine(root, "tests", "JunctionRules.Tests", "JrT066Tests.cs"),
                Path.Combine(root, "JunctionRules", "Core", "StraightBox.cs"), Path.Combine(root, "JunctionRules", "Core", "CarriagewayOutline.cs"), Path.Combine(root, "DEVIATIONS.md") };
            string[] priv = { "/" + "home/", "/" + "tmp/", "C:" + "\\\\Users", "steam" + "apps", "compat" + "data" };
            foreach (var f in files)
            {
                string t = File.ReadAllText(f);
                var hit = priv.Where(x => t.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                Check(hit.Count == 0, $"JR-T-066r repo F7: {Path.GetFileName(f)} carries no private paths ({string.Join(", ", hit)})");
            }
        }
    }
}
