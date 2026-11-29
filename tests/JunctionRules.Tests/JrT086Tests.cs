using System;
using System.Collections.Generic;
using JunctionRules.Core;
using G = JunctionRules.Core.BoxPaintGeometry;
using CW = JunctionRules.Core.CarriagewayOutline;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>1.12.1 (JR-T-086, owner "yellow boxes can be added to highways"): the straight box solve on highway-like
        /// synthetic junctions (wide carriageway, no footway or a shoulder inset, shallow split / merge angles). Study only:
        /// asserts sane invariants (a box on the carriageway or a clean failure) and prints the numbers; no carve-out.</summary>
        private static void JrT086ShapeTests()
        {
            V2 o = new V2(0, 0);
            foreach (double H in new[] { 6.0, 9.0 })
            foreach (double inset in new[] { 0.0, 2.5 })
            foreach (double theta in new[] { 5.0, 10.0, 15.0, 20.0, 30.0 })
            {
                // Y split / merge: mainline 180 -> 0, ramp leaves at -theta (left-hand traffic: diverges to the left side).
                // The mouths sit past the gore so the edges do not cross: gore corner at H / sin(theta / 2) from the centre.
                double R = 30;
                double r = H / Math.Sin(theta * Math.PI / 360) + R + 10;
                var deg = new double[] { 0, 180, 360 - theta };
                Array.Sort(deg);
                string name = $"Y split {theta:0} deg, H {H:0.0} m, inset {inset:0.0} m";
                CarriagewayResult res;
                try { res = CW.BuildStraight(Synth(deg, H, r, R, inset, null), o, null, 0.5, null, false, KerbKeep.At(0)); }
                catch (Exception e) { Check(false, name + ": throws " + e.GetType().Name + " " + e.Message); continue; }
                Check(res.Outline != null || !string.IsNullOrEmpty(res.Failure), name + ": a box or a clean failure");
                if (res.Outline == null) { Console.WriteLine($"    {name}: no box ({res.Failure})"); continue; }
                var xz = G.ToXZ(res.Outline);
                double area = Math.Abs(G.SignedArea(xz));
                double minX = double.MaxValue, maxX = double.MinValue, minZ = double.MaxValue, maxZ = double.MinValue;
                foreach (var p in xz) { minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X); minZ = Math.Min(minZ, p.Z); maxZ = Math.Max(maxZ, p.Z); }
                double len = maxX - minX, wid = maxZ - minZ;
                Check(!double.IsNaN(area) && area > 0, name + ": finite positive area");
                var reference = G.ToXZ(G.BuildOutline(CW.BuildStraight(Synth(deg, H, r, R, inset, null), o, null, 0, null, false, KerbKeep.At(0)).Kerbs, o, 0, out _));
                double worst = WorstOutside(res.Outline, reference);
                Check(worst <= StraightBox.KerbTolerance + 1e-6, $"{name}: box on the carriageway (worst {worst:0.000} m)");
                Console.WriteLine($"    {name}: mouth r {r:0.0} m, area {area:0.0} m2, length {len:0.0} m, width {wid:0.0} m, len/wid {len / Math.Max(wid, 1e-9):0.0}, {res.Outline.Count} vertices, rule {res.Straight?.RuleText}, shifts {string.Join(", ", Array.ConvertAll(res.Straight?.Shift ?? new double[0], s => s.ToString("0.0")))} m");
            }
        }
    }
}
