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
    /// JR-T-066c (1.9.1): review fixes on JR-T-066 / 066b.
    /// F1: node 226015 (data/jrt066c_node226015.json) flipped from a ~206 m2 box to 127-163 m2 when the seam between two
    /// arms' outer curves opened by 2 cm or more. Fix: SeamSnap = FootwayStepMin (seams up to 10 cm meet at the midpoint)
    /// and StraightBox.KerbPieces keeps one quiet seam point between two bends of the same sign inside one curve.
    /// F2: a building with no real car access shows nothing on hover. F3: the highway reason in plain words (retired by JR-T-086).
    /// F4: a failed shape with no position draws no marker (never one at the world origin).
    /// </summary>
    internal static partial class Program
    {
        private const string JrT066cFixture = "jrt066c_node226015.json";

        private static void JrT066cTests()
        {
            var keep = KerbKeep.At(0.4);

            // ---- node 226015 as read: a box, clear of the kerb
            var node = JrT066bLoad(0, 0, JrT066cFixture);
            var r = CW.BuildStraight(node.Arms, node.Centre, node.Marks, node.Margin, node.Conflicts, node.Signals, keep);
            double a0 = r.Outline == null ? 0 : Math.Abs(G.SignedArea(r.Outline));
            Check(r.Outline != null, "JR-T-066c node 226015: boxes (" + (r.Failure ?? $"{a0:0.0} m2") + ")");
            Check(a0 > 195 && a0 < 207, $"JR-T-066c node 226015: area as solved by 1.9.1 (~201 m2; 066b 206.5; {a0:0.00} m2)");
            Check(r.Straight != null && r.Straight.KerbClear >= keep.Total - 1e-3, $"JR-T-066c node 226015: clearance kept ({r.Straight?.KerbClear:0.000})");

            // ---- seam sweep: every outer curve's node end (and its tangent point with it) moved g/2 in a seeded direction,
            // so adjacent arms' kerb ends lie up to g apart; gaps 0 .. 0.09 m x 12 seeds (stops below SeamSnap 0.1 m, JR-T-067m). Before the fix gaps >= 0.02 m
            // flipped some seeds to 127-163 m2; now every seed boxes within a few % of the unmoved box.
            double[] gaps = { 0, 0.005, 0.01, 0.015, 0.02, 0.03, 0.04, 0.06, 0.08, 0.09 };
            int refused = 0, n = 0;
            double lo = double.MaxValue, hi = 0, minClear = double.MaxValue;
            string worst = "";
            for (int gi = 0; gi < gaps.Length; gi++)
            {
                double g = gaps[gi];
                for (int seed = 0; seed < 12; seed++)
                {
                    var rng = new Random(seed * 1000 + gi);
                    void Move(double[] c)
                    {
                        double th = rng.NextDouble() * 2 * Math.PI, dx = g / 2 * Math.Cos(th), dz = g / 2 * Math.Sin(th);
                        c[9] += dx; c[11] += dz;   // node-end point
                        c[6] += dx; c[8] += dz;    // its tangent point (the curve keeps its end direction)
                    }
                    var nn = JrT066bLoad(0, 0, JrT066cFixture, Move);
                    var rn = CW.BuildStraight(nn.Arms, nn.Centre, nn.Marks, nn.Margin, nn.Conflicts, nn.Signals, keep);
                    n++;
                    if (rn.Outline == null) { refused++; worst = $"gap {g:0.000} seed {seed}: {rn.Failure}"; continue; }
                    double ar = Math.Abs(G.SignedArea(rn.Outline));
                    if (ar < lo) lo = ar;
                    if (ar > hi) { hi = ar; }
                    if (Math.Abs(ar - a0) > 0.05 * a0) worst = $"gap {g:0.000} seed {seed}: {ar:0.00} m2";
                    minClear = Math.Min(minClear, rn.Straight.KerbClear);
                }
            }
            Console.WriteLine($"    JR-T-066c node 226015 seam sweep: {n} cases, {refused} refused, area {lo:0.00} .. {hi:0.00} m2 (unmoved {a0:0.00}), min clearance {minClear:0.000} m");
            Check(refused == 0, $"JR-T-066c node 226015 seam sweep: boxes in {n - refused}/{n} cases ({worst})");
            Check(lo >= 0.95 * a0 && hi <= 1.05 * a0, $"JR-T-066c node 226015 seam sweep: area stays within 5% of {a0:0.00} m2 for seam gaps 0-0.09 m ({lo:0.00} .. {hi:0.00}; {worst})");
            Check(minClear >= keep.Total - 1e-3 - 0.05, $"JR-T-066c node 226015 seam sweep: clearance kept within the gap/2 seam snap ({minClear:0.000})");
        }

        private static void JrT066cToolTests()
        {
            // ---- F2: a building with no real car access is no exit target: no highlight, no marker (the reason the tool
            // gets comes from Core/BuildingAccess.Targets, so this test reads it from there)
            AccessRules.Targets(new List<ExitCandidate>(), new List<ExitCandidate>(), out string noAccess);
            Check(!string.IsNullOrEmpty(noAccess) && !BoxReasonText.ShowOnHover(noAccess), $"JR-T-066c hover: a building with no real car access shows nothing ('{noAccess}')");
            Check(BoxReasonText.For(noAccess) == BoxReasonText.Prefix + "the building has no car exit", $"JR-T-066c tooltip: that reason maps to plain words ({BoxReasonText.For(noAccess)})");
            Check(!BoxReasonText.ShowOnHover("no car exit and no road access") && !BoxReasonText.ShowOnHover("the building has no car exit and no road access any more"),
                "JR-T-066c hover: the other no-car-access reasons (BoxSelection, BuildingExit) show nothing either");

            // ---- hover classification over the real producers' reasons: shape failures and real junctions / exits show
            var keep = KerbKeep.At(0.4);
            var narrow = JrT066bSquare(0.45, 0.2, 0.3, keep, out _);
            var table = new (string Why, bool Show)[]
            {
                (BoxCommand.NoShapePrefix + narrow.Failure, true),
                (BoxCommand.NoShapePrefix + "no road at the exit", true),
                ("roundabout", true), ("level crossing", true),
                (noAccess, false), ("mid-road node", false), ("dead end", false), ("not a road node", false), (null, false),
            };
            foreach (var (why, show) in table)
                Check(BoxReasonText.ShowOnHover(why) == show, $"JR-T-066c hover: '{why}' {(show ? "shows" : "shows nothing")}");

            // ---- F3 retired by 1.12.1 (JR-T-086): highways take boxes, so no highway refusal text is left
            Check(typeof(BoxReasonText).GetField("HighwayText") == null && BoxReasonText.For("highway") == BoxReasonText.Fallback,
                "JR-T-086 tooltip: no highway refusal text left (" + BoxReasonText.For("highway") + ")");

            // ---- F4: no position = no marker (an exit whose road is gone fails before its position is set)
            Check(BoxHover.NoBoxHint(null, null) == null, "JR-T-066c hover: a failed shape with no position and no hint draws nothing (no marker at the origin)");
            Check(BoxHover.NoBoxHint(null, new V3(double.NaN, 0, 0)) == null, "JR-T-066c hover: a non-finite position draws nothing");
            var at = BoxHover.NoBoxHint(null, new V3(10, 2, -5));
            Check(at != null && at.All(p => Math.Abs(Math.Sqrt((p.X - 10) * (p.X - 10) + (p.Z + 5) * (p.Z + 5)) - BoxHover.NoBoxMarkerRadius) < 1e-9 && p.Y == 2),
                "JR-T-066c hover: a known position gets the marker circle there");
            var hint = new List<V3> { new V3(0, 0, 0), new V3(1, 0, 0), new V3(0, 0, 1) };
            Check(ReferenceEquals(BoxHover.NoBoxHint(hint, null), hint), "JR-T-066c hover: the shape's own hint ring wins");
        }

        private static void JrT066cRepoTests()
        {
            string root = RepoRoot();
            string R(params string[] p) => File.ReadAllText(Path.Combine(new[] { root, "JunctionRules" }.Concat(p).ToArray()));
            string sb = R("Core", "StraightBox.cs"), cw = R("Core", "CarriagewayOutline.cs"), tgt = R("Boxes", "BoxTargeting.cs"), shapes = R("Boxes", "BoxShapes.cs");
            Check(sb.Contains("JR-T-066c F1") && cw.Contains("JR-T-066c F1"), "JR-T-066c repo: the seam fixes carry their JR-T-066c comment");
            Check(tgt.Contains("BoxHover.NoBoxHint(") && !tgt.Contains("BoxHover.Circle(shape.Position"), "JR-T-066c repo: the hover hint goes through NoBoxHint (no unconditional circle at shape.Position)");
            Check(shapes.Split(new[] { "s.HasPosition = true;" }, StringSplitOptions.None).Length - 1 == shapes.Split(new[] { "s.Position = " }, StringSplitOptions.None).Length - 1,
                "JR-T-066c repo: every place that sets a shape's Position also sets HasPosition");
            var files = new[] { Path.Combine(root, "tests", "JunctionRules.Tests", "data", JrT066cFixture), Path.Combine(root, "tests", "JunctionRules.Tests", "JrT066cTests.cs") };
            string[] priv = { "/" + "home/", "/" + "tmp/", "C:" + "\\\\Users", "steam" + "apps", "compat" + "data", "765" + "6119" };
            foreach (var f in files)
            {
                string t = File.ReadAllText(f);
                var hit = priv.Where(x => t.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                Check(hit.Count == 0, $"JR-T-066c repo: {Path.GetFileName(f)} carries no private paths or ids ({string.Join(", ", hit)})");
            }
        }
    }
}
