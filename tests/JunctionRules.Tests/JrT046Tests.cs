using System;
using System.Collections.Generic;
using JunctionRules.Core;
using G = JunctionRules.Core.BoxPaintGeometry;
using CW = JunctionRules.Core.CarriagewayOutline;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-046 (1.6.0): the narrow-box sliver at Bellwood Lane (Alley, footways 1|1) x Fernbrook Street (3.5|3.5, 5|5), live
    /// node data in LiveFixturesJrT046. 1.5.0 painted a 23.3 m2, ~15 m x 1.5 m strip. Cause 1 (CarriagewayOutline): the
    /// 0.4.7 "one kerb, one inset" corners put the 5 m / 3.5 m footway on the Alley's 4 m halves (the Alley-side "kerb" on or
    /// 0.5 m from its centre line); that shape built, so the game-corner way (0.4.8) never ran. Fix A: a one-kerb corner
    /// that leaves an arm less than half of its own carriageway half sends the build to the game-corner way. Cause 2
    /// (StraightBox): a slid mouth line that passes a whole corner kerb chain counted the corner as closed at the chain's
    /// end and slanted the side over the pavement. Fix B: when the solved box crosses its own kerb chains, solve again with
    /// such corners closed only where the two mouth lines meet on the asphalt.
    /// </summary>
    internal static partial class Program
    {
        /// <summary>The live node's arms as BoxShapes.Junction builds them (withRemap = with the game's corner kerb data), plus
        /// the arm-1 stop line as a 0.3 m strip whose junction-side edge sits 0.5 m before the logged box start (+0.5 m).</summary>
        private static List<ArmInput> JrT046Inputs(bool withRemap, out List<CrosswalkStrip> marks)
        {
            var arms = new List<ArmInput>();
            marks = new List<CrosswalkStrip>();
            var centre = new V2(LiveFixturesJrT046.BellwoodCentre[0], LiveFixturesJrT046.BellwoodCentre[1]);
            foreach (var a in LiveFixturesJrT046.BellwoodArms)
            {
                var x = new ArmInput { OuterA = G5bSample(a.OuterA), InnerA = G5bSample(a.InnerA), OuterB = G5bSample(a.OuterB), InnerB = G5bSample(a.InnerB), InsetA = a.InsetA, InsetB = a.InsetB, Yielding = a.Yielding };
                x.HalfA = V2.Distance(x.OuterA[0].XZ, x.InnerA[0].XZ);
                x.HalfB = V2.Distance(x.OuterB[0].XZ, x.InnerB[0].XZ);
                if (withRemap)
                {
                    x.RemapA = new KerbRemap { Outer = G5bCtrl(a.OuterA), Inner = G5bCtrl(a.InnerA), Offsets = a.OffsetsLeft, Targets = a.TargetsLeft, OuterIsLeft = true, Half = a.CompHalf };
                    x.RemapB = new KerbRemap { Outer = G5bCtrl(a.OuterB), Inner = G5bCtrl(a.InnerB), Offsets = a.OffsetsRight, Targets = a.TargetsRight, OuterIsLeft = false, Half = a.CompHalf };
                }
                arms.Add(x);
            }
            {
                var x = arms[0];
                const double boxStart = 0.5, margin = 0.5, w = 0.3;
                var ka = CW.KerbLine(x.OuterA, x.InnerA, x.HalfA, x.InsetA, x.OuterB[0].XZ);
                var kb = CW.KerbLine(x.OuterB, x.InnerB, x.HalfB, x.InsetB, x.OuterA[0].XZ);
                V2 p = ka[0].XZ, q = kb[0].XZ, mid = (p + q) * 0.5, across = (q - p).Normalized;
                var n = new V2(-across.Z, across.X);
                if (V2.Dot(n, centre - mid) < 0) n = n * -1;
                double edge = boxStart - margin;
                marks.Add(new CrosswalkStrip(p + n * (edge - w / 2), q + n * (edge - w / 2), w, true));
            }
            return arms;
        }

        private static void JrT046Tests()
        {
            var centre = new V2(LiveFixturesJrT046.BellwoodCentre[0], LiveFixturesJrT046.BellwoodCentre[1]);
            var cps = LiveConflicts(LiveFixturesJrT046.BellwoodPaths);
            const string tag = "Bellwood x Fernbrook (live 23 Nov)";

            // 1. 1.5.0 reproduced: the 0.4.7 one-kerb shape, a ~23 m2 sliver like the live 23.29 m2 box, same merged-kerb notes
            {
                var arms = JrT046Inputs(false, out var marks);
                var old = CW.BuildStraight(arms, centre, marks, 0.5, cps, false, KerbKeep.At(0));
                double a = old.Outline == null ? 0 : Math.Abs(G.SignedArea(old.Outline));
                var lb = LiveFixturesJrT046.BellwoodLiveBox;
                var live = new List<V3>();
                for (int i = 0; i + 1 < lb.Length; i += 2) live.Add(new V3(lb[i], 0, lb[i + 1]));
                double al = Math.Abs(G.SignedArea(live));
                // 1.9.0 (JR-T-064): the sides follow the kerb, so even the 0.4.7 one-kerb inputs no longer give the 1.5.0 sliver
                // (was: the 23.3 m2 sliver reproduced, +-0.5 m2)
                Check(old.Outline != null && old.GameCorners == 0 && a > 2 * al, $"{tag}: without the game data 1.9.0 builds no sliver ({a:0.00} m2, live 1.5.0 {al:0.00} m2)");
                Check(old.Notes.Exists(s => s.Contains("kerb between arm 1A and arm 3B: one kerb, inset 5.00 m (halves were 1.00|5.00)"))
                    && old.Notes.Exists(s => s.Contains("kerb between arm 1B and arm 2A: one kerb, inset 3.50 m (halves were 1.00|3.50)")), $"{tag}: 1.5.0 merged-kerb notes reproduced");
            }

            // 2. 1.6.0 with the game data: the swallowed corners send the build the game's way; a full-width box
            CarriagewayResult res;
            List<CrosswalkStrip> zb;
            {
                var arms = JrT046Inputs(true, out zb);
                res = CW.BuildStraight(arms, centre, zb, 0.5, cps, false, KerbKeep.At(0));
                double a = res.Outline == null ? 0 : Math.Abs(G.SignedArea(res.Outline));
                Check(res.Outline != null && res.GameCorners == 2, $"{tag}: built with 2 corner kerbs the game's way ({res.GameCorners}; {res.Failure})");
                // 1.9.0: the Alley mouth slides onto the Fernbrook kerb line instead of both Fernbrook mouths (1.6.0: 80-90 m2)
                Check(a > 80 && a < 150, $"{tag}: box covers the junction, not a sliver ({a:0.00} m2, was 23.2 m2)");
                Check(res.Notes.Exists(s => s.Contains("one-kerb corner inset swallows most of an arm's own carriageway half at 2 corner(s)")), $"{tag}: note says why the 0.4.7 shape was not kept");
                // 1.9.0 (JR-T-064, owner point 5): no second "strict" pass any more; the one pass builds every corner inside the
                // allowed area (KerbMissFixed and its note are gone)
                Check(res.Straight != null && !res.Notes.Exists(s => s.Contains("solved again")), $"{tag}: one pass, no kerb-miss re-solve (1.9.0)");
                Console.WriteLine($"    {tag}: {res.ShapeSummary()}");
                if (res.Outline != null) Console.WriteLine("      outline " + string.Join(" ", res.Outline.ConvertAll(v => $"({v.X:0.00},{v.Z:0.00})")));
            }
            if (res.Outline == null) return;

            // 3. owner rules
            {
                var xz = G.ToXZ(res.Outline);
                // carriageway only: inside the game-drawn kerbs (each kerb with its own footway)
                var refArms = JrT046Inputs(true, out _);
                var kerbs = new List<ArmSlice>();
                foreach (var a in refArms) kerbs.Add(new ArmSlice(a.RemapA.KerbLine(a.InsetA, a.HalfA), a.RemapB.KerbLine(a.InsetB, a.HalfB)));
                double worst = WorstOutside(res.Outline, G.ToXZ(G.BuildOutline(kerbs, centre, 0, out _)));
                Check(worst <= StraightBox.KerbTolerance + 1e-6, $"{tag}: box on the asphalt (worst {worst:0.000} m over the game's kerb)");
                // and inside its own kerb chains
                var chains = new List<List<V3>>();
                foreach (var k in res.Kerbs) { chains.Add(k.LeftKerb); chains.Add(k.RightKerb); }
                double over = StraightBox.KerbOverlap(res.Outline, chains);
                Check(over <= StraightBox.KerbTolerance, $"{tag}: no kerb chain inside the box ({over:0.000} m)");
                // every conflict point inside
                int inside = 0;
                foreach (var c in cps) if (G.Contains(xz, c, 1e-3)) inside++;
                Check(cps.Count >= 1 && inside == cps.Count, $"{tag}: every conflict point inside ({inside}/{cps.Count})");
                // straight sides, simple ring
                // 1.9.0: sides follow the kerb runs and cut the fillets tangent (was <= 6 with slid mouths)
                Check(G.IsSimple(xz) && res.Outline.Count <= 14, $"{tag}: straight-sided simple ring ({res.Outline.Count} vertices)");
                // 0.5 m from the stop line
                double gap = G5MarkingGap(res.Outline, zb);
                Check(gap >= 0.5 - 1e-3, $"{tag}: every side keeps 0.5 m from the stop line ({gap:0.000} m)");
                // mouths only slide forward; the priority mouths move only because the yielding slide alone cannot clear
                bool fwd = true;
                foreach (var s in res.Straight.Shift) fwd &= s >= 0;
                // 1.9.0: the priority-road rule now clears with the Alley slide alone (was fallback-cannot-clear with both Fernbrook mouths slid)
                Check(fwd && res.Straight.Rule == BoxShapeRule.PriorityRoad, $"{tag}: shifts forward only, rule {res.Straight.RuleCode} ({string.Join(", ", Array.ConvertAll(res.Straight.Shift, v => v.ToString("0.00")))})");
            }

            // 4. the swallowed-kerb test itself (half, own footway, shared inset)
            Check(CW.SwallowedKerb(4, 1, 5), "swallowed: Alley half 4 m, own 1 m, shared 5 m (past the centre line)");
            Check(CW.SwallowedKerb(4, 1, 3.5), "swallowed: Alley half 4 m, own 1 m, shared 3.5 m (0.5 m of 3 m left)");
            Check(!CW.SwallowedKerb(4, 1, 2), "not swallowed: Alley half 4 m, own 1 m, shared 2 m (2 m of 3 m left)");
            Check(!CW.SwallowedKerb(8, 3.5, 5), "not swallowed: half 8 m, own 3.5 m, shared 5 m (3 m of 4.5 m left)");
            Check(!CW.SwallowedKerb(8, 5, 5), "not swallowed: shared = own footway");
            Check(!CW.SwallowedKerb(0, 0, 3), "not swallowed: no half");

            // 5. KerbOverlap: deepest chain point inside the ring
            {
                var sq = new List<V3> { new V3(0, 0, 0), new V3(10, 0, 0), new V3(10, 0, 10), new V3(0, 0, 10) };
                var inChain = new List<List<V3>> { new List<V3> { new V3(-1, 0, 5), new V3(2, 0, 5), new V3(-1, 0, 6) } };
                var outChain = new List<List<V3>> { new List<V3> { new V3(-1, 0, 5), new V3(-0.5, 0, 6) } };
                Check(Math.Abs(StraightBox.KerbOverlap(sq, inChain) - 2) < 1e-9, $"KerbOverlap: chain 2 m into the ring ({StraightBox.KerbOverlap(sq, inChain):0.000})");
                Check(StraightBox.KerbOverlap(sq, outChain) == 0, "KerbOverlap: chain outside the ring = 0");
            }
        }
    }
}
