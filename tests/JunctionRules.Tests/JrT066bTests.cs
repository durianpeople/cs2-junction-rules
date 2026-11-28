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
    /// JR-T-066b (1.10.0): tight signalised 4-ways lost their box in 1.9.0 (owner, 28 Nov 2026; node 1172491, Fernbrook x
    /// Embershade, data/jrt066b_node1172491.json, live read game date 2033-01-03). Cause: adjacent arms' kerbs meet at the
    /// node point within float noise, SegmentIntersect missed them, the kerbs were "joined end to end" with a sub-millimetre
    /// segment, and InsetChain mitred that segment into a spike up to 1 m into the clearance line; the closed corners then sat
    /// inside the real clearance and the final kerb check refused the box. Fix: kerb ends within CW.SeamSnap meet
    /// (CarriagewayOutline), InsetChain drops sub-InsetMinSegment segments, and a corner whose mouth lines meet inside the
    /// clearance line is cut straight along it (StraightBox ClearanceCut, owner rule 28 Nov 2026) instead of refusing.
    /// Tool: an unboxable junction still highlights on hover with a plain-words reason (BoxReasonText, BoxHover.NoBoxRing).
    /// </summary>
    internal static partial class Program
    {
        private sealed class JrT066bNode
        {
            public V2 Centre;
            public double Margin;
            public bool Signals;
            public List<ArmInput> Arms = new List<ArmInput>();
            public List<CrosswalkStrip> Marks = new List<CrosswalkStrip>();
            public List<V2> Conflicts;
            public double LiveArea;
        }

        /// <summary>Loads the live fixture; noise (seeded) adds +-amp m to every outer / inner control point's plan position.</summary>
        /// <remarks>JR-T-066c: <paramref name="file"/> picks another fixture of the same shape; <paramref name="tweakOuter"/>
        /// may move an arm's outer curve control points (x,y,z x4) before sampling.</remarks>
        private static JrT066bNode JrT066bLoad(int seed = 0, double amp = 0, string file = "jrt066b_node1172491.json", Action<double[]> tweakOuter = null)
        {
            var d = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tests", "JunctionRules.Tests", "data", file))).RootElement;
            var rng = new Random(seed);
            double[] Noisy(double[] a)
            {
                if (amp <= 0) return a;
                var r = (double[])a.Clone();
                for (int i = 0; i < r.Length; i += 3) { r[i] += (rng.NextDouble() * 2 - 1) * amp; r[i + 2] += (rng.NextDouble() * 2 - 1) * amp; }
                return r;
            }
            var n = new JrT066bNode
            {
                Centre = new V2(d.GetProperty("centre")[0].GetDouble(), d.GetProperty("centre")[1].GetDouble()),
                Margin = d.GetProperty("margin").GetDouble(),
                Signals = d.GetProperty("signals").GetBoolean(),
                LiveArea = d.GetProperty("live").GetProperty("area").GetDouble(),
            };
            double[] stops = JrT064Arr(d.GetProperty("logStops"));
            var counts = new List<ArmLaneCounts>();
            int k = 0;
            foreach (var a in d.GetProperty("arms").EnumerateArray())
            {
                double[] oa = Noisy(JrT064Arr(a.GetProperty("outerA"))), ia = Noisy(JrT064Arr(a.GetProperty("innerA"))), ob = Noisy(JrT064Arr(a.GetProperty("outerB"))), ib = Noisy(JrT064Arr(a.GetProperty("innerB")));
                if (tweakOuter != null) { tweakOuter(oa); tweakOuter(ob); }
                var x = new ArmInput
                {
                    OuterA = G5bSample(oa), InnerA = G5bSample(ia), OuterB = G5bSample(ob), InnerB = G5bSample(ib),
                    InsetA = a.GetProperty("insetA").GetDouble(), InsetB = a.GetProperty("insetB").GetDouble(),
                };
                x.HalfA = V2.Distance(x.OuterA[0].XZ, x.InnerA[0].XZ);
                x.HalfB = V2.Distance(x.OuterB[0].XZ, x.InnerB[0].XZ);
                x.RemapA = new KerbRemap { Outer = G5bCtrl(oa), Inner = G5bCtrl(ia), Offsets = JrT064Arr(a.GetProperty("offL")), Targets = JrT064Arr(a.GetProperty("tgtL")), OuterIsLeft = true, Half = a.GetProperty("compHalfA").GetDouble() };
                x.RemapB = new KerbRemap { Outer = G5bCtrl(ob), Inner = G5bCtrl(ib), Offsets = JrT064Arr(a.GetProperty("offR")), Targets = JrT064Arr(a.GetProperty("tgtR")), OuterIsLeft = false, Half = a.GetProperty("compHalfB").GetDouble() };
                var c = a.GetProperty("counts");
                var cnt = new ArmLaneCounts();
                int lanes = c.GetProperty("lanes").GetInt32(), th = c.GetProperty("th").GetInt32(), thy = c.GetProperty("thy").GetInt32(), yl = c.GetProperty("yl").GetInt32();
                for (int i = 0; i < lanes; i++) { bool t = i < th; cnt.Add(t ? i < thy : (i - th) < yl - thy, t); }
                counts.Add(cnt);
                if (stops != null && k < stops.Length && stops[k] > 1e-6)
                {
                    double edge = stops[k] - n.Margin;
                    var ka = CW.KerbLine(x.OuterA, x.InnerA, x.HalfA, x.InsetA, x.OuterB[0].XZ);
                    var kb = CW.KerbLine(x.OuterB, x.InnerB, x.HalfB, x.InsetB, x.OuterA[0].XZ);
                    V2 p = ka[0].XZ, q = kb[0].XZ, mid = (p + q) * 0.5, across = (q - p).Normalized;
                    var nrm = new V2(-across.Z, across.X);
                    if (V2.Dot(nrm, n.Centre - mid) < 0) nrm = nrm * -1;
                    const double w = 0.3;
                    n.Marks.Add(new CrosswalkStrip(p + nrm * (edge - w / 2), q + nrm * (edge - w / 2), w, true));
                }
                n.Arms.Add(x);
                k++;
            }
            bool[] y = ArmYield.Classify(counts);
            for (int i = 0; i < n.Arms.Count; i++) n.Arms[i].Yielding = y[i];
            var paths = new List<LanePath>();
            foreach (var p in d.GetProperty("paths").EnumerateArray())
                paths.Add(new LanePath(G5bSample(JrT064Arr(p.GetProperty("ctrl"))).Select(v => v.XZ).ToList(), JrT064Key(p.GetProperty("from").GetString()), JrT064Key(p.GetProperty("to").GetString())));
            n.Conflicts = StraightBox.ConflictPoints(paths);
            return n;
        }

        private static bool JrT066bConvex(IList<V3> ring)
        {
            int m = ring.Count, pos = 0, neg = 0;
            for (int i = 0; i < m; i++)
            {
                V2 a = ring[i].XZ, b = ring[(i + 1) % m].XZ, c = ring[(i + 2) % m].XZ;
                double cr = V2.Cross(b - a, c - b);
                if (cr > 1e-6) pos++; else if (cr < -1e-6) neg++;
            }
            return pos == 0 || neg == 0;
        }

        /// <summary>
        /// Synthetic square 4-way for StraightBox.Solve: arms along +x, +z, -x, -z (CCW), carriageway half-width w, kerb
        /// fillets of radius R, mouths at the fillet ends, every mouth held at shift s (MinShift = MaxShift = s). Chains run
        /// round each fillet; full chains carry the kerb 4 m on past each mouth.
        /// </summary>
        private static StraightBoxResult JrT066bSquare(double w, double R, double s, KerbKeep keep, out List<List<V3>> full, double finger = 0, double fw = 0.05)
        {
            var u = new[] { new V2(1, 0), new V2(0, 1), new V2(-1, 0), new V2(0, -1) };
            var mouths = new List<BoxMouth>();
            for (int i = 0; i < 4; i++)
            {
                V2 n = u[i].Left;
                mouths.Add(new BoxMouth { Entry = V3.FromXZ(u[i] * (w + R) - n * w, 0), Exit = V3.FromXZ(u[i] * (w + R) + n * w, 0), Inward = u[i] * -1, MinShift = s, MaxShift = s, Name = $"arm {i + 1}" });
            }
            var chains = new List<List<V3>>();
            full = new List<List<V3>>();
            for (int i = 0; i < 4; i++)
            {
                V2 ui = u[i], ni = ui.Left, c = (ui + ni) * (w + R);
                var ch = new List<V3>();
                for (int q = 0; q <= 12; q++)
                {
                    double t = q / 12.0 * Math.PI / 2;
                    ch.Add(V3.FromXZ(c - (ni * Math.Cos(t) + ui * Math.Sin(t)) * R, 0));
                }
                if (finger > 0)
                {
                    // a thin kerb nose at the fillet's middle, poking finger m towards the junction centre (fw m wide)
                    int mid = ch.Count / 2;
                    V2 pm = ch[mid].XZ, dn = (ui + ni).Normalized * -1, tn = dn.Left;
                    ch.RemoveAt(mid);
                    ch.InsertRange(mid, new[] { V3.FromXZ(pm - tn * fw, 0), V3.FromXZ(pm + dn * finger, 0), V3.FromXZ(pm + tn * fw, 0) });
                }
                chains.Add(ch);
                var f = new List<V3> { V3.FromXZ(ch[0].XZ + ui * 4, 0) };
                f.AddRange(ch);
                f.Add(V3.FromXZ(ch[ch.Count - 1].XZ + ni * 4, 0));
                full.Add(f);
            }
            return StraightBox.Solve(mouths, chains, new List<CrosswalkStrip>(), 0.5, null, true, keep, false, false, full);
        }

        private static List<V3> JrT066bKerb(List<V3> outer, V2? c, V2 outward, double R, double w)
        {
            var r = new List<V3>();
            foreach (var p in outer)
                r.Add(c.HasValue && Math.Abs(V2.Distance(p.XZ, c.Value) - R) < 1e-6 ? V3.FromXZ(c.Value + (p.XZ - c.Value).Normalized * (R + w), 0) : V3.FromXZ(p.XZ - outward * w, 0));
            return r;
        }

        private static void JrT066bTests()
        {
            var keep = KerbKeep.At(0.4);

            // ---- node 1172491 (live 2033-01-03): boxes, clear of the kerb, kerb pairs meet (no end-to-end join)
            var node = JrT066bLoad();
            var r = CW.BuildStraight(node.Arms, node.Centre, node.Marks, node.Margin, node.Conflicts, node.Signals, keep);
            double area = r.Outline == null ? 0 : Math.Abs(G.SignedArea(r.Outline));
            Check(r.Outline != null, "JR-T-066b node 1172491: the tight 4-way gets a box (" + (r.Failure ?? $"{area:0.0} m2") + ")");
            Check(r.Straight != null && r.Straight.KerbClear >= keep.Total - 1e-3, $"JR-T-066b node 1172491: the box keeps the 0.40 m clearance + spill ({r.Straight?.KerbClear:0.000} >= {keep.Total:0.000})");
            Check(area > 100 && area < 140, $"JR-T-066b node 1172491: area plausible ({area:0.0} m2; live 1.9.x box {node.LiveArea:0.0} m2, 1.8.0 133.4 m2)");
            Check(!r.Notes.Any(t => t.Contains("joined end to end")), "JR-T-066b node 1172491: the kerbs of adjacent arms meet (no 'joined end to end')");
            Check(r.Outline != null && JrT066bConvex(r.Outline), "JR-T-066b node 1172491: the box is convex");

            // ---- the same node under float noise (+-1e-4 m on every control point, 10 seeds): always boxes
            int boxed = 0, joined = 0;
            double minClear = double.MaxValue;
            for (int seed = 1; seed <= 10; seed++)
            {
                var nn = JrT066bLoad(seed, 1e-4);
                var rn = CW.BuildStraight(nn.Arms, nn.Centre, nn.Marks, nn.Margin, nn.Conflicts, nn.Signals, keep);
                if (rn.Outline != null) { boxed++; minClear = Math.Min(minClear, rn.Straight.KerbClear); }
                if (rn.Notes.Any(t => t.Contains("joined end to end"))) joined++;
            }
            Check(boxed == 10, $"JR-T-066b node 1172491 + 1e-4 m noise: boxes in 10/10 seeds ({boxed})");
            Check(joined == 0, $"JR-T-066b node 1172491 + 1e-4 m noise: no seed joins kerbs end to end ({joined})");
            Check(minClear >= keep.Total - 1e-3, $"JR-T-066b node 1172491 + noise: every box keeps the clearance (min {minClear:0.000})");

            // ---- generic tight 4-way (game-shaped slices: 16 m roads = 9 m carriageway + 3.5 m footways, mouths 16 m out, outer
            // fillet R 3 m, stop lines 1 m past the kerb fillets), kerb ends of adjacent arms nudged 1e-4 m apart (float noise)
            var arms = GameArms(new double[] { 0, 90, 180, 270 }, 8, 16, 3, out var fc);
            for (int k = 0; k < 4; k++)
            {
                // the kerb (inner edge of the 3.5 m footway) as the game gives it: parallel on the straights, concentric on the
                // fillets, so both arms' kerbs end at the same node corner point (then 1e-4 m of float noise on one of them)
                var a = arms[k];
                double ang = k * Math.PI / 2;
                V2 nk = new V2(Math.Cos(ang), Math.Sin(ang)).Left;
                a.InnerA = JrT066bKerb(a.OuterA, fc[k], nk, 3, 3.5);
                a.InnerB = JrT066bKerb(a.OuterB, fc[(k + 3) % 4], nk * -1, 3, 3.5);
                a.HalfA = a.HalfB = 3.5;
                int la = a.InnerA.Count - 1;
                if (Environment.GetEnvironmentVariable("JRN") != "0") a.InnerA[la] = new V3(a.InnerA[la].X + 1e-4, 0, a.InnerA[la].Z - 0.7e-4);
            }
            var marks = new List<CrosswalkStrip>();
            for (int k = 0; k < 4; k++)
            {
                double ang = k * Math.PI / 2, e = 4.5 + 6.5 + 1.0;
                V2 uk = new V2(Math.Cos(ang), Math.Sin(ang)), nk = uk.Left;
                marks.Add(new CrosswalkStrip(uk * e - nk * 4.5, uk * e + nk * 4.5, 0.3, true));
            }
            var g = CW.BuildStraight(arms, new V2(0, 0), marks, 0.5, null, true, keep);
            Check(g.Outline != null, "JR-T-066b generic tight 4-way: boxes (" + (g.Failure ?? "ok") + ")");
            Check(!g.Notes.Any(t => t.Contains("joined end to end")), "JR-T-066b generic tight 4-way: kerb ends 1e-4 m apart meet (no end-to-end join): " + string.Join(" | ", g.Notes.Where(t => t.Contains("meet"))));
            Check(g.Straight != null && g.Straight.KerbClear >= keep.Total - 1e-3, $"JR-T-066b generic tight 4-way: clearance kept ({g.Straight?.KerbClear:0.000})");
            // JR-T-066c F1: SeamSnap grew to FootwayStepMin (seam gaps up to 10 cm meet; a real footway step is never snapped)
            Check(CW.SeamSnap >= 1e-3 && CW.SeamSnap <= CW.FootwayStepMin, "JR-T-066b/c: SeamSnap is a seam tolerance (1 mm .. FootwayStepMin), not a geometry change");

            // ---- InsetChain: a sub-millimetre segment does not spike the clearance line
            var line = new List<V3> { new V3(0, 0, 0), new V3(5, 0, 0), new V3(5.00005, 0, 0.00008), new V3(10, 0, 0) };
            var inset = StraightBox.InsetChain(line, 0.5, 0);
            double maxOff = inset.Max(v => Math.Abs(v.Z));
            Check(inset != null && maxOff < 0.5 + 1e-3, $"JR-T-066b InsetChain: a 0.1 mm kink is dropped, the inset stays 0.5 m off ({maxOff:0.000})");
            var tiny = StraightBox.InsetChain(new List<V3> { new V3(0, 0, 0), new V3(0.0002, 0, 0), new V3(0.0005, 0, 0) }, 0.5, 0);
            Check(tiny == null || tiny.All(v => double.IsFinite(v.X) && double.IsFinite(v.Z)), "JR-T-066b InsetChain: an all-noise chain gives no NaN");

            // ---- corner chamfer along the clearance line (owner rule 28 Nov 2026): mouth lines meeting inside the clearance
            // (each corner has a thin kerb nose poking 0.3 m towards the centre; the mouths are held 0.6 m in, so the mouth lines
            // cross 0.04 m from the nose tip, before they reach the clearance line)
            var sq = JrT066bSquare(5, 0.5, 0.6, keep, out var full, 0.3, 0.05);
            Check(sq.Outline != null, "JR-T-066b chamfer: mouth lines meeting inside the clearance line give a box, not a refusal (" + (sq.Failure ?? "ok") + ")");
            Check(sq.ClearanceCuts.Count == 4, $"JR-T-066b chamfer: all 4 corners are cut along the clearance line ({sq.ClearanceCuts.Count})");
            if (sq.Outline != null)
            {
                var xz = sq.Outline.Select(v => v.XZ).ToList();
                double kd = StraightBox.KerbDistance(xz, full);
                Check(kd >= keep.Total - 1e-3, $"JR-T-066b chamfer: the cut keeps the clearance ({kd:0.000} >= {keep.Total:0.000})");
                Check(JrT066bConvex(sq.Outline), "JR-T-066b chamfer: convex (straight sides, no notch)");
                Check(sq.Outline.Count == 8, $"JR-T-066b chamfer: 4 mouth sides + 4 cuts = 8 corners ({sq.Outline.Count})");
                Check(StraightBox.UnforcedReflexCorners(xz, sq.KerbLines, keep.Total).Count == 0, "JR-T-066b chamfer: no unforced notch");
                Check(sq.Notes.Any(t => t.Contains("cut straight along it")), "JR-T-066b chamfer: the cut is named in the notes");
            }
            // the same square with clean corners (no shift): no clearance cut (the cut is only for corners inside the line)
            var plain = JrT066bSquare(5, 0.5, 0, keep, out _);
            var deep = JrT066bSquare(5, 0.5, 1.2, keep, out _, 0.3, 0.05);
            Check(deep.Outline != null && deep.ClearanceCuts.Count == 0 && deep.Outline.Count == 4, $"JR-T-066b chamfer: mouths held far enough in to meet clear of the nose need no cut ({deep.ClearanceCuts.Count} cuts, {deep.Outline?.Count} pts)");
            var wide = JrT066bSquare(5, 0.5, 0.6, keep, out _, 0.3, 0.3);
            Check(wide.Outline != null && wide.ClearanceCuts.Count == 4, $"JR-T-066b chamfer: a sideways-facing kerb nose (0.6 m wide) is cut along the corner bisector ({wide.ClearanceCuts.Count}, {wide.Failure ?? "ok"})");
            Check(plain.Outline != null && plain.ClearanceCuts.Count == 0, $"JR-T-066b chamfer: corners that meet clear of the kerb are not cut ({plain.ClearanceCuts.Count}, {plain.Failure ?? "ok"})");

            // ---- refusal only when nothing is left, with a reason the tooltip can say
            var narrow = JrT066bSquare(0.45, 0.2, 0.3, keep, out _);
            Check(narrow.Outline == null && !string.IsNullOrEmpty(narrow.Failure), "JR-T-066b: a junction too narrow for any box is refused with a reason (" + narrow.Failure + ")");
            string tip = BoxReasonText.For(BoxCommand.NoShapePrefix + narrow.Failure);
            Check(tip.StartsWith(BoxReasonText.Prefix) && tip != BoxReasonText.Fallback, "JR-T-066b: that reason maps to plain words (" + tip + ")");
            Check(BoxReasonText.For(BoxCommand.NoShapePrefix + BoxReasonText.CornerHead + "corner arm 1 - arm 2: the mouth lines meet inside the kerb clearance line and no straight cut along it is left")
                == "No box here: too tight against the kerb", "JR-T-066b: 'no straight cut left' reads 'No box here: too tight against the kerb'");
        }

        private static void JrT066bToolTests()
        {
            string P = BoxCommand.NoShapePrefix;
            // the owner's example, from the real 1.9.0 failure of node 1172491
            Check(BoxReasonText.For(P + "no box: the painted footprint would come 0.11 m nearer the kerb than the 0.40 m clearance") == "No box here: too tight against the kerb",
                "JR-T-066b tooltip: the 1172491 refusal reads 'No box here: too tight against the kerb'");
            var cases = new (string Why, string Want)[]
            {
                ("roundabout", "a roundabout (the box would cover the island)"),
                ("highway node", BoxReasonText.HighwayText),
                ("exit on a highway", BoxReasonText.HighwayText),
                ("level crossing", "a level crossing"),
                (P + "no box: the box would have an inward notch the kerb does not force at (1.0, 2.0)", "the kerbs leave no clean box shape"),
                (P + "a zebra lies inside the box", "too tight against a crossing or stop line"),
                (P + "box area under 1 m2 (collapsed)", "too small for a box"),
                (P + "a conflict point lies outside the box", "the box cannot cover where the traffic crosses"),
                (P + "non-finite input", "the road data here cannot be read"),
                (P + BoxReasonText.CornerHead + "corner arm 1 - arm 2: leaves a conflict point outside", "the box cannot cover where the traffic crosses"),
                (P + BoxReasonText.CornerHead + "corner arm 1 - arm 2: something new", "the kerbs and markings leave no room for a box"),
            };
            foreach (var (why, want) in cases)
                Check(BoxReasonText.For(why) == BoxReasonText.Prefix + want, $"JR-T-066b tooltip: '{why}' -> '{BoxReasonText.For(why)}' (want '{want}')");
            Check(BoxReasonText.For("not at ground level (bridge / tunnel)") == BoxReasonText.Fallback,
                "JR-T-070 tooltip: the retired 'not at ground level' reason has no text of its own (bridges and tunnels take boxes)");
            Check(BoxReasonText.For(null) == BoxReasonText.Fallback && BoxReasonText.For("") == BoxReasonText.Fallback && BoxReasonText.For(P + "xyzzy") == BoxReasonText.Fallback,
                "JR-T-066b tooltip: unknown / empty reasons give the plain fallback, never the raw text");
            // no internals in any tooltip: no digits, no code words, short
            var all = cases.Select(c => BoxReasonText.For(c.Why)).Append(BoxReasonText.Fallback).ToList();
            Check(all.All(t => !t.Any(char.IsDigit) && t.Length <= 80 && !t.Contains("arm ") && !t.Contains("Core")), "JR-T-066b tooltip: every text is short plain words (no numbers, arms or code words)");

            // hover: shape failures and real-junction reasons show; non-targets (mid-road node, dead end, path) do not
            Check(BoxReasonText.ShowOnHover(P + "anything"), "JR-T-066b hover: every shape failure highlights");
            Check(BoxReasonText.ShowOnHover("roundabout") && BoxReasonText.ShowOnHover("highway node") && BoxReasonText.ShowOnHover("level crossing"), "JR-T-066b hover: real junctions refused by kind still highlight");
            Check(!BoxReasonText.ShowOnHover("mid-road node") && !BoxReasonText.ShowOnHover("dead end") && !BoxReasonText.ShowOnHover("a path joining a road") && !BoxReasonText.ShowOnHover(null) && !BoxReasonText.ShowOnHover("not a road node"),
                "JR-T-066b hover: things that are not junctions do not highlight");

            // the no-box highlight ring: convex hull of the mouth points, circle fallback
            var pts = new List<V3> { new V3(0, 0, 0), new V3(4, 0, 0), new V3(4, 0, 4), new V3(0, 0, 4), new V3(2, 0, 2), new V3(1, 0, 3) };
            var ring = BoxHover.NoBoxRing(pts);
            Check(ring != null && ring.Count == 4 && Math.Abs(G.SignedArea(ring)) > 15.9, $"JR-T-066b hover: the no-box ring is the hull of the mouth points ({ring?.Count} pts)");
            var deg = BoxHover.NoBoxRing(new List<V3> { new V3(1, 0, 1), new V3(1.1, 0, 1) });
            Check(deg != null && deg.Count >= 12 && Math.Abs(G.SignedArea(deg)) > 1, "JR-T-066b hover: a degenerate set falls back to a circle");
            Check(BoxHover.NoBoxRing(new List<V3> { new V3(double.NaN, 0, 0) }) == null, "JR-T-066b hover: no finite point gives no ring");
            // JR-T-066c F5: parenthesised (was a && b || c) and compares channel by channel
            Check(BoxHover.NoBoxColour.Length == 4 && BoxHover.AddColour.Length == 4 && Enumerable.Range(0, 3).Any(i => BoxHover.NoBoxColour[i] != BoxHover.AddColour[i]), "JR-T-066b hover: the no-box highlight colour differs from the add colour");
        }

        private static void JrT066bRepoTests()
        {
            string root = RepoRoot();
            string R(params string[] p) => File.ReadAllText(Path.Combine(new[] { root, "JunctionRules" }.Concat(p).ToArray()));
            string sb = R("Core", "StraightBox.cs"), cw = R("Core", "CarriagewayOutline.cs"), tool = R("Boxes", "YellowBoxToolSystem.cs"), tip = R("Boxes", "YellowBoxTooltipSystem.cs"), reg = R("Boxes", "BoxRegistration.cs");
            Check(sb.Contains("1.10.0 (JR-T-066b") && cw.Contains("1.10.0 (JR-T-066b"), "JR-T-066b repo: changes carry their 1.10.0 (JR-T-066b) comment");
            Check(sb.Contains("ClearanceCut(ctx, oi, oj, x,") && sb.Contains("Owner rule (owner, 28 Nov 2026)"), "JR-T-066b repo: the closed-corner branch tries the clearance cut (owner rule recorded)");
            Check(tool.Contains("BoxReasonText.For(") && tool.Contains("BoxReasonText.ShowOnHover(") && tip.Contains("AddMouseTooltip") && reg.Contains("UpdateAt<YellowBoxTooltipSystem>(SystemUpdatePhase.UITooltip)"),
                "JR-T-066b repo: the tool highlights refused junctions and shows the plain reason in a tooltip");
            var files = new[] { Path.Combine(root, "tests", "JunctionRules.Tests", "data", "jrt066b_node1172491.json"), Path.Combine(root, "tests", "JunctionRules.Tests", "JrT066bTests.cs"),
                Path.Combine(root, "JunctionRules", "Core", "BoxReasonText.cs"), Path.Combine(root, "JunctionRules", "Core", "BoxHover.cs"), Path.Combine(root, "JunctionRules", "Boxes", "YellowBoxTooltipSystem.cs") };
            string[] priv = { "/" + "home/", "/" + "tmp/", "C:" + "\\\\Users", "steam" + "apps", "compat" + "data", "765" + "6119" };
            foreach (var f in files)
            {
                string t = File.ReadAllText(f);
                var hit = priv.Where(x => t.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                Check(hit.Count == 0, $"JR-T-066b repo: {Path.GetFileName(f)} carries no private paths or ids ({string.Join(", ", hit)})");
            }
        }
    }
}
