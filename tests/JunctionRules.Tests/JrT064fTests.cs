using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JunctionRules.Core;
using G = JunctionRules.Core.BoxPaintGeometry;
using CW = JunctionRules.Core.CarriagewayOutline;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-064f (review fixes on 1.9.0). Finding 1: every legacy shape fixture (live junctions, synthetic rule cases,
    /// entrance / exit boxes on straights and bends, divided and joint exit boxes) rebuilt at the PRODUCTION default
    /// clearance (KerbClearance.Default, 0.4 m) must build and keep the kerb clearance (outline inside the inset allowed
    /// area, every side at least C + spill off the kerb lines, both the solver's own and the input kerbs) and the kept
    /// owner rules (conflict / exit points inside, 0.5 m marking margin, priority mouths stay under the priority-road rule,
    /// simple straight-sided ring), or be an explicitly listed exception. The legacy groups keep C = 0 (KerbKeep.At(0))
    /// only where they pin geometry that exists only at C = 0 (see JrT064fLegacyZero). Findings 3, 5 and 8: the paced
    /// rebuild, the paint spill from the render expand, no silent clearance default.
    /// </summary>
    internal static partial class Program
    {
        /// <summary>
        /// Finding 1, explicit exceptions at C 0.4: no box, with the solver's reason. Both are the synthetic G5 5-arm
        /// junction (arms at 0/60/140/220/300 deg, 16 m roads, 6 m fillets, no signs). At 0.4 its five 6 m fillets inset by
        /// 0.4075 m leave no straight side that keeps the clearance and closes every corner: the final check refuses it
        /// ("the painted footprint would come 0.34 m nearer the kerb than the 0.40 m clearance"; review finding 2: the
        /// per-corner checks accept a shape the final check refuses, so the box is lost, never wrong). No city node has
        /// this shape (city scan, 58/58 boxes at 0.4). Accepted by main's ruling (28 Nov) when documented here and in the digest.
        /// </summary>
        private static readonly Dictionary<string, string> JrT064fExceptions = new Dictionary<string, string>
        {
            { "synthetic 5-arm 0/60/140/220/300 (chamfers on)", "G5 5-arm synthetic: final footprint check refuses (review finding 2), no city node like it" },
            { "synthetic 5-arm 0/60/140/220/300 (chamfers off)", "same junction with tangent cuts switched off (0.4.6 mode): the same final-check refusal (0.34 m)" },
        };

        /// <summary>
        /// Finding 1: which legacy tests still run at C = 0 (KerbKeep.At(0)) and why. Kept: they pin geometry that only exists
        /// at C = 0 (corners on the kerb lines, the 0.4.6 / 0.4.7 / 1.8.0 shapes reproduced, exact kerb-line coordinates) or
        /// a rule decision that does not depend on C. Every one of their fixtures is also rebuilt at 0.4 by
        /// JrT064fSweepTests.
        /// </summary>
        internal static readonly string[] JrT064fLegacyZero =
        {
            "StraightBoxTests: Moonflower anchor points on the kerb (within the spill), T through side on z = -5 less the spill, rule cases (fallback-equal, priority-road, containment)",
            "G5Tests / G5bTests / JrT046Tests: 0.4.6 / 0.4.7 / 1.5.0 refusals and slivers reproduced cm for cm, chamfer on/off comparisons",
            "G24Tests / G26Tests / ReviewFixTests: marking / median-nose holds and pavement-only conflict points (rule decisions, C-independent)",
            "ExitTests / BendExitTests / MarginHoverTests / BoxMergeTests / MergedOutlineTests: kerb-line coordinates (|z| = 5 - spill), corner counts, divided widths",
            "reference carriageways (BuildOutline of a C 0 build's kerbs): the kerb model itself, independent of C",
        };

        private static int s_064fCases, s_064fBuilt, s_066Notches;
        private static readonly List<string> s_064fLost = new List<string>();
        private static readonly List<string> s_064fWhy = new List<string>();

        // ------------------------------------------------------------------ geometry helpers (test side)

        private static double JrT064fSegSeg(V2 a, V2 b, V2 c, V2 d)
        {
            if (G.SegmentIntersect(a, b, c, d, out _, out _)) return 0;
            return Math.Min(Math.Min(G.DistanceToSegment(a, c, d), G.DistanceToSegment(b, c, d)), Math.Min(G.DistanceToSegment(c, a, b), G.DistanceToSegment(d, a, b)));
        }

        /// <summary>Nearest distance (m) from the ring's sides to the kerb polylines (exact segment-to-segment).</summary>
        private static double JrT064fKerbGap(IList<V2> ring, IEnumerable<IList<V3>> kerbs)
        {
            double best = double.MaxValue;
            foreach (var k in kerbs)
                if (k != null)
                    for (int j = 0; j + 1 < k.Count; j++)
                        for (int i = 0; i < ring.Count; i++)
                            best = Math.Min(best, JrT064fSegSeg(ring[i], ring[(i + 1) % ring.Count], k[j].XZ, k[j + 1].XZ));
            return best;
        }

        /// <summary>Largest distance (m) a sampled point (every 5 cm) of the ring's sides lies outside the polygon (0 = inside).</summary>
        private static double JrT064fOutside(IList<V2> ring, IList<V2> poly)
        {
            double worst = 0;
            for (int i = 0; i < ring.Count; i++)
            {
                V2 a = ring[i], b = ring[(i + 1) % ring.Count];
                int steps = Math.Max(1, (int)(V2.Distance(a, b) / 0.05));
                for (int k = 0; k <= steps; k++)
                {
                    V2 p = a + (b - a) * (k / (double)steps);
                    if (!G.Contains(poly, p, StraightBox.FitTolerance)) worst = Math.Max(worst, G.DistanceToBoundary(poly, p));
                }
            }
            return worst;
        }

        /// <summary>
        /// One case at the production default: built (or a listed exception refused with a reason), outline inside the inset
        /// allowed area, every side at least C + spill off the solver's whole kerb lines and off the input kerbs, holds inside,
        /// marking margin kept, priority mouths unmoved under the priority-road rule (no markings), simple straight-sided ring.
        /// </summary>
        private static void JrT064fCase(string tag, StraightBoxResult sb, string failure, IEnumerable<IList<V3>> inputKerbs, IList<V2> holds,
            IList<CrosswalkStrip> marks, double margin, bool[] priority, KerbKeep keep)
        {
            s_064fCases++;
            string name = $"JR-T-064f C {keep.Clearance:0.00}: {tag}";
            bool exception = JrT064fExceptions.ContainsKey(tag);
            if (sb == null || sb.Outline == null)
            {
                s_064fLost.Add(tag);
                s_064fWhy.Add($"{tag}: {failure}");
                Check(exception && failure != null && failure.StartsWith("no box"), $"{name}: builds ({failure})" + (exception ? " [listed exception: refused with a reason]" : ""));
                return;
            }
            Check(!exception, $"{name}: listed exception now builds: take it off the list");
            s_064fBuilt++;
            var ring = G.ToXZ(sb.Outline);
            double total = keep.Total;
            Check(Math.Abs(sb.Clearance - keep.Clearance) < 1e-9 && Math.Abs(sb.Spill - keep.Spill) < 1e-12, $"{name}: drawn with C {keep.Clearance} + spill {keep.Spill} ({sb.Clearance} + {sb.Spill})");
            Check(sb.Allowed != null && StraightBox.FootprintInside(ring, sb.Allowed, out _, out _) && JrT064fOutside(ring, sb.Allowed) <= 1e-3,
                $"{name}: outline (border included) inside the inset allowed area (sampled worst {(sb.Allowed == null ? double.NaN : JrT064fOutside(ring, sb.Allowed)):0.0000} m out)");
            double solverGap = sb.KerbLines == null ? -1 : JrT064fKerbGap(ring, sb.KerbLines);
            Check(solverGap >= total - 1e-4, $"{name}: every side >= C + spill off the whole kerb lines ({solverGap:0.0000} m, need {total:0.0000})");
            Check(!double.IsNaN(sb.KerbClear) && Math.Abs(sb.KerbClear - solverGap) < 1e-3, $"{name}: logged nearest kerb matches ({sb.KerbClear:0.0000} vs {solverGap:0.0000} m)");
            if (inputKerbs != null)
            {
                double inGap = JrT064fKerbGap(ring, inputKerbs);
                Check(inGap >= total - 1e-3, $"{name}: every side >= C + spill off the input kerbs ({inGap:0.0000} m)");
            }
            Check(G.IsSimple(ring) && ring.Count >= 3 && ring.Count <= 20, $"{name}: simple straight-sided ring ({ring.Count} vertices)");
            // 1.9.1 (JR-T-066, owner 28 Nov 2026): no inward notch the kerb does not force, checked by the test-side helper
            // against the solver's whole kerb lines (new check on every built fixture; 1.9.0 had none)
            var notch = UnforcedReflexCorners(ring, sb.KerbLines, total);
            s_066Notches += notch.Count;
            Check(notch.Count == 0, $"{name}: no inward notch the kerb does not force ({JrT066Pts(notch)})");
            if (holds != null && holds.Count > 0)
            {
                // a point behind a mouth's base line (stop line / zebra + margin) is not the box's business (StraightBox:
                // SkippedConflicts); every other one must be inside
                int outside = holds.Count(h => !G.Contains(ring, h, 1e-3));
                Check(outside <= sb.SkippedConflicts, $"{name}: every conflict / exit point inside ({outside}/{holds.Count} outside, {sb.SkippedConflicts} behind a base line)");
            }
            if (marks != null && marks.Count > 0)
            {
                double gap = double.MaxValue;
                bool inside = false;
                for (int i = 0; i < ring.Count; i++) foreach (var m in marks) gap = Math.Min(gap, StraightBox.SegmentToStrip(ring[i], ring[(i + 1) % ring.Count], m));
                foreach (var m in marks) inside |= G.Contains(ring, (m.A + m.B) * 0.5, 0);
                Check(gap >= margin - 0.02 && !inside, $"{name}: marking margin {margin} m kept, no marking inside ({gap:0.000} m)");
            }
            else if (priority != null && sb.Rule == BoxShapeRule.PriorityRoad && sb.Shift != null && sb.Shift.Length == priority.Length)
            {
                bool still = true;
                for (int i = 0; i < priority.Length; i++) if (priority[i] && sb.Shift[i] != 0) still = false;
                Check(still, $"{name}: priority mouths stay under the priority-road rule (shifts {string.Join(", ", sb.Shift.Select(s => s.ToString("0.00")))})");
            }
        }

        private static IEnumerable<IList<V3>> JrT064fArmKerbs(CarriagewayResult res)
        {
            if (res?.Kerbs == null) yield break;
            foreach (var k in res.Kerbs) { yield return k.LeftKerb; yield return k.RightKerb; }
        }

        private static void JrT064fJunction(string tag, List<ArmInput> arms, V2 centre, List<CrosswalkStrip> marks, double margin, List<V2> cps, bool signals, KerbKeep keep, bool chamfer = true)
        {
            bool was = StraightBox.ChamferCorners;
            StraightBox.ChamferCorners = chamfer;
            CarriagewayResult res;
            try { res = CW.BuildStraight(arms, centre, marks, margin, cps, signals, keep); }
            finally { StraightBox.ChamferCorners = was; }
            bool[] priority = signals ? null : arms.Select(a => !a.Yielding).ToArray();
            if (priority != null && priority.All(p => p)) priority = null;   // all equal: fallback-equal, no priority mouths
            JrT064fCase(tag, res.Straight, res.Failure, JrT064fArmKerbs(res).ToList(), cps, marks, margin, priority, keep);
        }

        /// <summary>The road's kerb lines over the window as the input describes them (centre offset by half - footway each side).</summary>
        private static List<IList<V3>> JrT064fRoadKerbs(IList<V3> centre, double half, double footLeft, double footRight)
        {
            V2 d0 = (centre[1].XZ - centre[0].XZ).Normalized;
            return new List<IList<V3>> { G.OffsetToward(centre, half - footLeft, centre[0].XZ + d0.Left), G.OffsetToward(centre, half - footRight, centre[0].XZ - d0.Left) };
        }

        private static void JrT064fEntrance(string tag, IList<V3> centre, double half, double footLeft, double footRight, List<CrosswalkStrip> marks, double margin, V2? exit, KerbKeep keep)
        {
            var r = EntranceBox.BuildStraight(centre, half, footLeft, footRight, marks, margin, exit, keep);
            JrT064fCase(tag, r, r.Failure, JrT064fRoadKerbs(centre, half, footLeft, footRight), exit.HasValue ? new List<V2> { exit.Value } : null, marks, margin, new[] { true, true }, keep);
        }

        /// <summary>The Capper Street x Lilac Street stubs of G24Tests (short outer edges, zebras 2.8 m in, past the kerb lines).</summary>
        private static List<ArmInput> JrT064fCapper(out List<CrosswalkStrip> zebras, out List<V2> cps)
        {
            const double H = 8, r = 10, stub = 2;
            var deg = new double[] { 0, 90, 180, 270 };
            var arms = new List<ArmInput>();
            zebras = new List<CrosswalkStrip>();
            for (int i = 0; i < 4; i++)
            {
                double ang = deg[i] * Math.PI / 180;
                var u = new V2(Math.Cos(ang), Math.Sin(ang));
                var arm = new ArmInput();
                arm.OuterA.Add(V3.FromXZ(u * r + u.Left * H, 0)); arm.OuterA.Add(V3.FromXZ(u * (r - stub) + u.Left * H, 0));
                arm.OuterB.Add(V3.FromXZ(u * r - u.Left * H, 0)); arm.OuterB.Add(V3.FromXZ(u * (r - stub) - u.Left * H, 0));
                arm.InsetA = arm.InsetB = i == 3 ? 0.5 : 3;
                arm.Yielding = i == 1 || i == 3;
                arms.Add(arm);
                V2 c = u * (r - 2.3 + 1.5);
                zebras.Add(new CrosswalkStrip(c + u.Left * (H - 0.5), c - u.Left * (H - 0.5), 3.0));
            }
            cps = new List<V2> { new V2(2, 2), new V2(-2, 2), new V2(2, -2), new V2(-2, -2) };
            return arms;
        }

        private static List<V3> JrT064fArc(double R, double len, int n = 16)
        {
            var c = new List<V3>();
            for (int i = 0; i <= n; i++) { double a = (i / (double)n) * (len / R); c.Add(new V3(R * Math.Sin(a), 0, R - R * Math.Cos(a))); }
            return c;
        }

        private static V2 JrT064fOnArc(double R, double along, double offsetOut) { double a = along / R, r = R + offsetOut; return new V2(r * Math.Sin(a), R - r * Math.Cos(a)); }

        // ------------------------------------------------------------------ finding 1: the sweep at the production default

        private static void JrT064fSweepTests()
        {
            s_064fCases = s_064fBuilt = s_066Notches = 0;
            s_064fLost.Clear();
            s_064fWhy.Clear();
            var keep = KerbKeep.At(KerbClearance.Default);
            Check(Math.Abs(keep.Clearance - 0.4) < 1e-6 && Math.Abs(keep.Spill - StraightBox.PaintSpill) < 1e-12, "JR-T-064f sweep runs at the production default (C 0.4 m + default spill)");
            V2 o = new V2(0, 0);

            // ---- live junctions
            {
                var mc = new V2(LiveFixtures.MoonflowerCentre[0], LiveFixtures.MoonflowerCentre[1]);
                JrT064fJunction("Moonflower x Anchor (live)", LiveInputs(LiveFixtures.MoonflowerArms, true), mc, null, MarkingMargin.Default, LiveConflicts(LiveFixtures.MoonflowerPaths), false, keep);
                var lc = new V2(LiveFixtures.LindberghCentre[0], LiveFixtures.LindberghCentre[1]);
                JrT064fJunction("Lindbergh x Anchor (live)", LiveInputs(LiveFixtures.LindberghArms, true), lc, null, MarkingMargin.Default, LiveConflicts(LiveFixtures.LindberghPaths), false, keep);
                var cc = new V2(LiveFixturesG5.CrescentCentre[0], LiveFixturesG5.CrescentCentre[1]);
                var ccps = LiveConflicts(LiveFixturesG5.CrescentPaths);
                foreach (bool remap in new[] { false, true })
                {
                    var arms = G5bInputs(remap, out var zebras);
                    JrT064fJunction($"Crescent x Eastgate (live, {(remap ? "game corner data" : "0.4.7 read")})", arms, cc, zebras, 0.5, ccps, false, keep);
                }
                var bc = new V2(LiveFixturesJrT046.BellwoodCentre[0], LiveFixturesJrT046.BellwoodCentre[1]);
                var bcps = LiveConflicts(LiveFixturesJrT046.BellwoodPaths);
                foreach (bool remap in new[] { false, true })
                {
                    var arms = JrT046Inputs(remap, out var marks);
                    JrT064fJunction($"Bellwood x Fernbrook (live, {(remap ? "game corner data" : "no corner data")})", arms, bc, marks, 0.5, bcps, false, keep);
                }
                // node 621408 (G26 J2): median noses as markings
                {
                    var la = LiveFixtures621408.Arms;
                    var centre = new V2(LiveFixtures621408.Centre[0], LiveFixtures621408.Centre[1]);
                    var noses = new List<CrosswalkStrip>();
                    for (int k = 0; k < la.Length; k++)
                    {
                        var oa = Pts(la[k].OuterA); var ia = Pts(la[k].InnerA); var ob = Pts(la[k].OuterB); var ib = Pts(la[k].InnerB);
                        var node = LiveFixtures621408.Nodes[k];
                        var mouth = new NodeMouth(oa[0].XZ, ia[0].XZ, ib[0].XZ, ob[0].XZ, node.Width, node.MiddleOffset);
                        V2 inward = (ia[1].XZ - ia[0].XZ) + (ib[1].XZ - ib[0].XZ);
                        var pieces = new List<MedianPiece>();
                        foreach (var d in node.Dividers) pieces.Add(new MedianPiece(d.Offset, d.Width, 0.6, true, d.PreserveShape));
                        MedianNose.AddStrips(mouth, inward, pieces, noses, out _);
                    }
                    JrT064fJunction("node 621408 Sunset Street (live, median noses)", LiveInputs(la, true), centre, noses, 0.5, new List<V2>(), false, keep);
                }
                // JR-T-064's own node (Lowrite Avenue x Driftwood Street)
                {
                    var n = JrT064Load();
                    JrT064fJunction("Lowrite Avenue x Driftwood Street (live 226000)", n.Arms, n.Centre, n.Marks, n.Margin, n.Conflicts, n.Signals, keep);
                }
            }

            // ---- synthetic junction fixtures (StraightBoxTests, G5Tests, G24Tests, ReviewFixTests)
            {
                JrT064fJunction("synthetic T priority (stem STOP)", Synth(new double[] { 0, 90, 180 }, 8, 20, 6, 3, new[] { false, true, false }), o, null, 0.5, null, false, keep);
                JrT064fJunction("synthetic 4-way skew, no signs", Synth(new double[] { 0, 70, 180, 250 }, 8, 20, 6, 3, null), o, null, 0.5, null, false, keep);
                JrT064fJunction("synthetic 4-way skew, all-way STOP", Synth(new double[] { 0, 70, 180, 250 }, 8, 20, 6, 3, new[] { true, true, true, true }), o, null, 0.5, null, false, keep);
                JrT064fJunction("synthetic 4-way skew, signals", Synth(new double[] { 0, 70, 180, 250 }, 8, 20, 6, 3, new[] { false, true, false, true }), o, null, 0.5, null, true, keep);
                JrT064fJunction("synthetic cross, one STOP arm", Synth(new double[] { 0, 90, 180, 270 }, 8, 20, 6, 3, new[] { false, false, false, true }), o, null, 0.5, null, false, keep);
                JrT064fJunction("synthetic T, conflict point holds the stem (containment)", Synth(new double[] { 0, 90, 180 }, 8, 20, 6, 3, new[] { false, true, false }), o, null, 0.5,
                    new List<V2> { new V2(0, 9), new V2(12, 0), new V2(-12, 0) }, false, keep);
                JrT064fJunction("synthetic cross, conflict point on the carriageway (ReviewFix F2)", Synth(new double[] { 0, 90, 180, 270 }, 8, 20, 6, 3, null), o, null, 0.5, new List<V2> { new V2(1, 1) }, false, keep);
                foreach (bool chamfer in new[] { true, false })
                    JrT064fJunction($"synthetic 5-arm 0/60/140/220/300 (chamfers {(chamfer ? "on" : "off")})", Synth(new double[] { 0, 60, 140, 220, 300 }, 8, 20, 6, 3, null), o, null, 0.5, null, false, keep, chamfer);
                {
                    var arms = JrT064fCapper(out var zebras, out var cps);
                    JrT064fJunction("Capper Street x Lilac Street stubs (G24, zebras past the kerb lines)", arms, o, zebras, 0.5, cps, false, keep);
                    JrT064fJunction("Capper Street stubs, no markings (G24 plain)", Synth(new double[] { 0, 90, 180, 270 }, 8, 20, 6, 3, new[] { false, true, false, true }), o, null, 0.5, null, false, keep);
                }
                foreach (double skew in new[] { 0.0, -15, 15 })
                    foreach (double half in new[] { 3.0, 4.0 })
                        foreach (double R in new[] { 3.0, 5.0, 8.0 })
                        {
                            G5Crescent(skew, 0, half, R, out var arms, out var zebras, out var cps, out _);
                            JrT064fJunction($"Crescent x Eastgate synthetic (skew {skew}, alley half {half} m, kerb radius {R} m)", arms, o, zebras, 0.5, cps, false, keep);
                        }
            }

            // ---- entrance / exit boxes (MarginHoverTests, ExitTests F1, BendExitTests, BoxMergeTests D2, G26 E2, MergedOutlineTests)
            {
                var straight = new List<V3>();
                for (int i = 0; i <= 8; i++) straight.Add(new V3(i, 0, 0));
                JrT064fEntrance("entrance straight (Capper Street Small Road), no exit point", straight, 8, 3, 3, null, 0.5, null, keep);
                JrT064fEntrance("exit straight, exit point mid-window", straight, 8, 3, 3, null, 0.5, new V2(4, 2), keep);
                JrT064fEntrance("entrance on a bend R 60, no exit point (MarginHover)", JrT064fArc(60, 8), 8, 3, 3, null, 0.5, null, keep);
                foreach (double R in new[] { 30.0, 60.0 })
                    JrT064fEntrance($"exit F1 R {R}, off-centre exit 1 m in from the outer kerb", JrT064fArc(R, 8), 8, 3, 3, null, 0.5, JrT064fOnArc(R, 5.6, 4), keep);
                foreach (double R in new[] { 20.0, 30.0, 60.0, 100.0 })
                    foreach (double along in new[] { 4.0, 2.2, 5.8 })
                        foreach (double off in new[] { 0.0, -3.5, 3.5 })
                            JrT064fEntrance($"bend exit R {R}, exit {along:0.0} m along, {off:+0.0;-0.0;0} m off the centre", JrT064fArc(R, 8), 8, 3, 3, null, 0.5, JrT064fOnArc(R, along, off), keep);
                foreach (double R in new[] { 25.0, 60.0 })
                {
                    var strip = new CrosswalkStrip(JrT064fOnArc(R, 8.3, -5), JrT064fOnArc(R, 8.3, 5), 0.3, true);
                    JrT064fEntrance($"bend exit R {R}, stop line 0.3 m past the window", JrT064fArc(R, 8), 8, 3, 3, new List<CrosswalkStrip> { strip }, 0.5, JrT064fOnArc(R, 6.0, 0), keep);
                }
                {
                    // D2: divided road, the box from the kerb to the median only
                    MedianSplit.SideSpan(IronplaceLanes(), false, out SideSpanResult r);
                    MedianSplit.Insets(12, 3, 3, r, false, out double iL, out double iR);
                    var c = new List<V3>(); for (int i = 0; i <= 8; i++) c.Add(new V3(i * 2, 0, 0));
                    JrT064fEntrance($"divided exit box (BoxMerge D2, insets {iL} | {iR})", c, 12, iL, iR, null, 0.5, new V2(8, -5), keep);
                }
                foreach (bool left in new[] { true, false })
                {
                    const double half = 8, foot = 3, margin = 0.5;
                    MedianSplit.SideSpan(SunsetLanes(), SunsetMedian, left, margin, out SideSpanResult s);
                    MedianSplit.Insets(half, foot, foot, s, left, out double iL, out double iR);
                    var c = new List<V3>(); for (int i = 0; i <= 20; i++) c.Add(new V3(i * 2, 605.25, 0));
                    JrT064fEntrance($"Sunset Street exit box, {(left ? "left" : "right")} side of the median (G26 E2)", c, half, iL, iR, null, margin, new V2(20, left ? 2.5 : -2.5), keep);
                }
                foreach (var (name, origin, dir, a0, b1, a1) in new[]
                {
                    ("No. 40 Alderwood joint box", new V2(-1950, 270), new V2(-1, 0), 34.7, 53.5, 42.7),
                    ("Alderbrook 193433 + 843726 joint box", new V2(-1900.96, 456.58), new V2(0.02424, -0.99971), 110.0, 127.3, 118.0),
                })
                {
                    V2 d = dir.Normalized;
                    V2 exit = origin + d * ((a0 + a1) / 2) + d.Left * 4.0;
                    JrT064fEntrance($"{name} (MergedOutline)", RoadCentre(origin, d, a0, b1), 8, 3, 3, null, 0.5, exit, keep);
                }
            }

            Check(s_064fLost.Count == JrT064fExceptions.Count && s_064fLost.All(JrT064fExceptions.ContainsKey),
                $"JR-T-064f sweep: lost boxes are exactly the listed exceptions ({string.Join("; ", s_064fLost)})");
            // 1.9.1 (JR-T-066): the sweep set carries no unforced notch anywhere
            Check(s_066Notches == 0, $"JR-T-066 sweep: no unforced notch on any built fixture ({s_066Notches})");
            Console.WriteLine($"    JR-T-064f sweep at C {keep.Clearance:0.00}: {s_064fBuilt}/{s_064fCases} fixtures build and keep the clearance; unforced notches {s_066Notches}; listed exceptions: {string.Join(" | ", s_064fWhy)}");
        }

        // ------------------------------------------------------------------ finding 5: spill from the render expand

        private static void JrT064fSpillTests()
        {
            // KerbKeep: clearance as given (>= 0), spill = the render expand clamped to the paint list's range
            Check(Math.Abs(KerbKeep.At(0.4).Total - (0.4 + StraightBox.PaintSpill)) < 1e-12 && KerbKeep.At(0.4).Spill == StraightBox.PaintSpill, "JR-T-064f keep: At(C) = C + the default spill");
            Check(KerbKeep.ForPaint(0.4, 0.5).Spill == 0.5 && KerbKeep.ForPaint(0.4, 7).Spill == KerbKeep.ExpandMax && KerbKeep.ForPaint(0.4, 0).Spill == PaintRenderParams.ExpandMin
                && KerbKeep.ForPaint(0.4, double.NaN).Spill == StraightBox.PaintSpill, "JR-T-064f keep: spill = expand clamped to [ExpandMin, ExpandMax], NaN = default");
            Check(KerbKeep.ForPaint(double.NaN, 0.01).Clearance == 0 && KerbKeep.ForPaint(-1, 0.01).Clearance == 0 && KerbKeep.ForPaint(0.65, 0.01).Clearance == 0.65, "JR-T-064f keep: clearance >= 0, never invented");
            // the clamp range matches the paint list's own clamp of "expand"
            var big = PaintTestConfig.Parse("{\"paint\": {\"expand\": 5}}");
            var tiny = PaintTestConfig.Parse("{\"paint\": {\"expand\": 0.0001}}");
            Check(big.Render.Expand == KerbKeep.ExpandMax && tiny.Render.Expand == PaintRenderParams.ExpandMin, $"JR-T-064f keep: the paint list clamps expand to the same range ({big.Render.Expand}, {tiny.Render.Expand})");
            // the shape parameters carry the list's expand into the keep (the paint and the hover use BoxStore.Keep = Params.Keep)
            var p = BoxShapeParams.From(PaintTestConfig.Parse("{\"paint\": {\"expand\": 0.3}}"), 0.5, 0.4);
            Check(Math.Abs(p.Keep.Spill - 0.3) < 1e-12 && Math.Abs(p.Keep.Clearance - 0.4) < 1e-6, $"JR-T-064f keep: shape params from a list with expand 0.3 keep C 0.4 + 0.3 ({p.Keep})");
            var none = BoxShapeParams.From(null, 0.5, 0.4);
            Check(none.Keep.Spill == StraightBox.PaintSpill, "JR-T-064f keep: no list = the default spill");
            // a default(KerbKeep) never draws on the kerb by omission: the solver keeps the default spill
            {
                var c = new List<V3>(); for (int i = 0; i <= 8; i++) c.Add(new V3(i, 0, 0));
                var r = EntranceBox.BuildStraight(c, 8, 3, 3, null, 0.5, null, default(KerbKeep));
                Check(r.Outline != null && Math.Abs(r.Spill - StraightBox.PaintSpill) < 1e-12 && r.KerbClear >= StraightBox.PaintSpill - 1e-4, $"JR-T-064f keep: default(KerbKeep) keeps the default spill ({r.Spill}, nearest {r.KerbClear:0.0000} m)");
            }
            // zero outward tolerance for any allowed expand: painted footprint = outline grown by the expand stays C off the kerb
            var n = JrT064Load();
            var straight = new List<V3>(); for (int i = 0; i <= 8; i++) straight.Add(new V3(i, 0, 0));
            foreach (double expand in new[] { PaintRenderParams.ExpandMin, StraightBox.PaintSpill, 0.05, 0.2, 0.5, KerbKeep.ExpandMax, 3.0 })
            {
                var keep = KerbKeep.ForPaint(KerbClearance.Default, expand);
                double paint = Math.Min(KerbKeep.ExpandMax, Math.Max(PaintRenderParams.ExpandMin, expand));   // what the paint list would draw with
                var jr = CW.BuildStraight(n.Arms, n.Centre, n.Marks, n.Margin, n.Conflicts, n.Signals, keep);
                if (jr.Outline != null)
                {
                    double gap = StraightBox.KerbDistance(G.ToXZ(jr.Outline), n.GameKerbs);
                    Check(gap - paint >= KerbClearance.Default - 1e-3, $"JR-T-064f expand {expand}: node 226000 paint edge (outline + {paint} m) stays >= C off the game kerb ({gap - paint:0.000} m)");
                }
                else Check(jr.Failure != null && jr.Failure.StartsWith("no box") && expand >= 0.5, $"JR-T-064f expand {expand}: node 226000 builds, or at a large expand is refused with a reason ({jr.Failure})");
                var er = EntranceBox.BuildStraight(straight, 8, 3, 3, null, 0.5, new V2(4, 0), keep);
                Check(er.Outline != null, $"JR-T-064f expand {expand}: straight exit box builds ({er.Failure})");
                if (er.Outline != null)
                {
                    double zmax = er.Outline.Max(v => Math.Abs(v.Z));
                    Check(5 - zmax - paint >= KerbClearance.Default - 1e-6, $"JR-T-064f expand {expand}: exit box paint edge >= C inside the kerb lines z = +-5 ({5 - zmax - paint:0.0000} m)");
                }
            }
        }

        // ------------------------------------------------------------------ finding 3: paced rebuild

        private static void JrT064fPaceTests()
        {
            // settle: a slider drag (requests every 0.1 s) starts one pass SettleSeconds after the last move
            {
                var p = new PacedRebuild(0.35, 6);
                for (int i = 0; i <= 10; i++) { p.Request(i * 0.1, true); Check(!p.Begin(i * 0.1 + 0.05), $"JR-T-064f pace: no pass while the slider moves (t {i * 0.1 + 0.05:0.00} s)"); }
                Check(p.Waiting && !p.Running, "JR-T-064f pace: pass waiting after the drag");
                Check(!p.Begin(1.0 + 0.34), "JR-T-064f pace: not before the settle time");
                Check(p.Begin(1.0 + 0.35) && p.Running && p.Next == 0 && !p.Waiting, "JR-T-064f pace: one pass starts 0.35 s after the last move");
            }
            // immediate requests (paint mode, city load) start at once; a slider move afterwards defers to its final value
            {
                var p = new PacedRebuild();
                p.Request(5, false);
                Check(p.Begin(5), "JR-T-064f pace: immediate request starts at once");
                var q = new PacedRebuild();
                q.Request(5, false); q.Request(5.01, true);
                Check(!q.Begin(5.02) && q.Begin(5.01 + PacedRebuild.DefaultSettleSeconds), "JR-T-064f pace: a slider move after an immediate request: one pass at the slider's final value");
            }
            // spread: at most BudgetMs per frame, at least one box per frame, every box exactly once, in order
            {
                var p = new PacedRebuild(0.35, 6);
                double clock = 0;
                var cost = new double[58];
                for (int i = 0; i < cost.Length; i++) cost[i] = i % 3 == 0 ? 1.0 : 2.5;   // ms per box
                var seen = new List<int>();
                p.Request(0, false); p.Begin(0);
                int frames = 0;
                double worst = 0;
                bool done = false;
                while (!done && frames < 1000)
                {
                    frames++;
                    double start = clock;
                    done = p.Step(cost.Length, () => clock - start, i => { seen.Add(i); clock += cost[i]; });
                    worst = Math.Max(worst, clock - start);
                }
                Check(done && !p.Running && p.Passes == 1, $"JR-T-064f pace: the pass finishes ({frames} frames)");
                Check(seen.Count == cost.Length && seen.SequenceEqual(Enumerable.Range(0, cost.Length)), "JR-T-064f pace: every box rebuilt once, in order");
                Check(worst < 6 + 2.5 + 1e-9, $"JR-T-064f pace: worst frame under the budget plus one box ({worst:0.0} ms)");
                p.Estimate(cost, out int ef, out double ew);
                Check(ef == frames && Math.Abs(ew - worst) < 1e-9, $"JR-T-064f pace: Estimate matches Step ({ef} frames, {ew:0.0} ms)");
            }
            // one slow box per frame: the pass never stalls on a box over the budget
            {
                var p = new PacedRebuild(0.35, 6);
                p.Request(0, false); p.Begin(0);
                int n = 0, frames = 0;
                while (p.Running && frames < 100) { frames++; p.Step(5, () => 1000, i => n++); }
                Check(n == 5 && frames == 5, $"JR-T-064f pace: a box over the budget still advances one per frame ({n} boxes, {frames} frames)");
            }
            // a request during a pass restarts it from the first box when due; Cancel drops everything
            {
                var p = new PacedRebuild(0.35, 6);
                p.Request(0, false); p.Begin(0);
                p.Step(10, () => 10, i => { });
                p.Step(10, () => 10, i => { });
                Check(p.Running && p.Next == 2, $"JR-T-064f pace: two frames done ({p.Next})");
                p.Request(1, true);
                Check(!p.Begin(1.1) && p.Running && p.Next == 2, "JR-T-064f pace: the running pass goes on while the new request settles");
                Check(p.Begin(1.35) && p.Next == 0, "JR-T-064f pace: the settled request restarts the pass from the first box");
                p.Cancel();
                Check(!p.Running && !p.Waiting && !p.Step(10, () => 0, i => { }), "JR-T-064f pace: Cancel drops the pass");
                var e = new PacedRebuild(); bool any = false;
                Check(e.Step(0, () => 0, i => any = true) == false && !any, "JR-T-064f pace: no pass, no work");
                p.Request(0, false); p.Begin(0);
                Check(p.Step(0, () => 0, i => any = true) && !any, "JR-T-064f pace: a pass over no boxes finishes at once");
            }
            // the paint system uses it: slider moves settle, every rebuild-all is paced, edits still checked every frame
            {
                string paint = StripComments(File.ReadAllText(Path.Combine(RepoRoot(), "JunctionRules", "Paint", "YellowBoxPaintSystem.cs")));
                Check(paint.Contains("if (s.UpdateShapeParams()) s.m_NeedSettledRebuild = true;") && paint.Contains("m_Pace.Request(paceNow, true)") && paint.Contains("m_Pace.Request(paceNow, false)"),
                    "JR-T-064f pace repo: shape sliders settle, other rebuild-all requests start at once");
                Check(paint.Contains("m_Pace.Begin(paceNow)") && paint.Contains("m_Pace.Step(m_PassBoxes.Count,") && !paint.Contains("foreach (Box b in m_Boxes) RebuildBox(b);"),
                    "JR-T-064f pace repo: no all-boxes-in-one-frame loop left; the pass runs through PacedRebuild.Step");
                Check(paint.Contains("changed |= CheckEdits();") && paint.Contains("m_Pace.Cancel();"), "JR-T-064f pace repo: road edits checked every frame during a pass; Deactivate cancels it");
                int load = paint.IndexOf("protected override void OnGameLoadingComplete(");
                int loadEnd = load < 0 ? -1 : paint.IndexOf("ApplySettings();", load);
                Check(load >= 0 && loadEnd > load && paint.Substring(load, loadEnd - load).Contains("m_Pace.Cancel();"), "JR-T-064f review finding 1: a city load cancels a running paced rebuild");
            }
        }

        // ------------------------------------------------------------------ findings 4, 8, 9: repo checks

        private static void JrT064fRepoTests()
        {
            string root = RepoRoot();
            string R(params string[] p) => File.ReadAllText(Path.Combine(new[] { root, "JunctionRules" }.Concat(p).ToArray()));
            string sb = R("Core", "StraightBox.cs"), cw = R("Core", "CarriagewayOutline.cs"), eb = R("Core", "EntranceBox.cs"), settings = R("Settings", "JunctionRulesSettings.cs"),
                tool = R("Boxes", "YellowBoxToolSystem.cs"), store = R("Boxes", "BoxStore.cs"), prm = R("Core", "BoxShapeParams.cs");
            // finding 8: no clearance default on any box builder; the keep is a required parameter
            Check(!System.Text.RegularExpressions.Regex.IsMatch(sb + cw + eb, @"double clearance\s*=") && sb.Contains("bool signals, KerbKeep keep, bool extraYielding = false")
                && cw.Contains("IList<V2> conflictPoints, bool signals, KerbKeep keep)") && eb.Contains("V2? exitPoint, KerbKeep keep)") && eb.Contains("double margin, KerbKeep keep)"),
                "JR-T-064f repo (finding 8): Solve / CarriagewayOutline.BuildStraight / EntranceBox.BuildStraight take a required KerbKeep, no clearance default");
            int tests0 = 0;
            foreach (var f in Directory.GetFiles(Path.Combine(root, "tests", "JunctionRules.Tests"), "*.cs"))
            {
                string t = File.ReadAllText(f);
                tests0 += System.Text.RegularExpressions.Regex.Matches(t, @"KerbKeep\.At\(0\)").Count;
            }
            Check(tests0 >= 40, $"JR-T-064f repo (finding 8): legacy tests pass C = 0 explicitly ({tests0} calls with KerbKeep.At(0))");
            // finding 5: the production keep carries the paint list's expand
            Check(prm.Contains("p.PaintExpand = list.Render.Expand") && prm.Contains("KerbKeep.ForPaint(Clearance, PaintExpand)") && store.Contains("Keep => Params.Keep"), "JR-T-064f repo (finding 5): BoxStore.Keep = clearance + the list's render expand");
            // finding 4: two decimals on the 0.05 m slider
            Check(settings.Contains("step = KerbClearance.Step, unit = \"floatTwoFractions\")"), "JR-T-064f repo (finding 4): kerb clearance slider shows two decimals");
            // finding 9: the 0.4.4 comment sits on its own line again; README status 1.9.0
            Check(tool.Contains("key.GroupsVersion = MergedBoxes.Version;   // 0.4.4: the drawn boxes changed = the merged hover changes") && !tool.Contains("// 1.9.0 (JR-T-064)   // 0.4.4"), "JR-T-064f repo (finding 9): stale comment moved back to its line");
            string readme = File.ReadAllText(Path.Combine(root, "README.md"));
            // 1.10.0 (JR-T-067m): README status moves with the version
            Check(readme.Contains("Status: 1.11.0,"), "JR-T-064f repo (finding 9): README status 1.11.0");
            Check(JrT064fLegacyZero.Length == 5 && JrT064fExceptions.Count == 2, "JR-T-064f: C 0 tests kept and exceptions listed (documented in the digest)");
        }
    }
}
