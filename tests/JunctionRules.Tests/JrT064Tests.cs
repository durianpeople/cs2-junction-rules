using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using JunctionRules.Core;
using G = JunctionRules.Core.BoxPaintGeometry;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-064 (1.9.0): the yellow box keeps a clearance C off the kerb. Owner points: (1) allowed area = carriageway inset
    /// by C, footprint incl. border inside it, zero outward tolerance; (2) mouth lines unchanged, ending on the allowed
    /// edge; (3) sides follow the inset kerb as straight pieces (one piece per run at a kink, a tangent cut at a fillet,
    /// never a chord); (4) simplification only inward; (5) one final footprint check, fail = no box. Fixture: the live node
    /// Lowrite Avenue (Small Road Oneway) x Driftwood Street (Small Road, give way) where 1.8.0 painted over the kerb on
    /// the through side (data/jrt064_node226000.json: slice curves, the game's kerb remap tables, lane paths).
    /// </summary>
    internal static partial class Program
    {
        private sealed class JrT064Node
        {
            public List<ArmInput> Arms = new List<ArmInput>();
            public List<CrosswalkStrip> Marks = new List<CrosswalkStrip>();
            public List<V2> Conflicts;
            public V2 Centre;
            public double Margin;
            public bool Signals;
            public List<List<V3>> GameKerbs = new List<List<V3>>();
            public List<V3> Carriageway;
        }

        private static double[] JrT064Arr(JsonElement e) => e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().Select(x => x.GetDouble()).ToArray() : null;

        private static long JrT064Key(string s) { long h = 1469598103934665603; foreach (char ch in s) h = unchecked((h ^ ch) * 1099511628211); return h; }

        /// <summary>The fixture's arms as BoxShapes.Junction builds them (with the game's kerb remap), stop lines as 0.3 m
        /// strips whose junction-side edge sits the marking margin before the logged box start, conflict points from the
        /// lane paths, the game kerbs (untrimmed, own footway inset) and the carriageway they enclose.</summary>
        private static JrT064Node JrT064Load()
        {
            var d = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tests", "JunctionRules.Tests", "data", "jrt064_node226000.json"))).RootElement;
            var n = new JrT064Node
            {
                Centre = new V2(d.GetProperty("centre")[0].GetDouble(), d.GetProperty("centre")[1].GetDouble()),
                Margin = d.GetProperty("margin").GetDouble(),
                Signals = d.GetProperty("signals").GetBoolean(),
            };
            double[] stops = JrT064Arr(d.GetProperty("logStops"));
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
                if (stops != null && k < stops.Length && stops[k] > 1e-6)
                {
                    double edge = stops[k] - n.Margin;
                    var ka = CarriagewayOutline.KerbLine(x.OuterA, x.InnerA, x.HalfA, x.InsetA, x.OuterB[0].XZ);
                    var kb = CarriagewayOutline.KerbLine(x.OuterB, x.InnerB, x.HalfB, x.InsetB, x.OuterA[0].XZ);
                    V2 p = ka[0].XZ, q = kb[0].XZ, mid = (p + q) * 0.5, across = (q - p).Normalized;
                    var nrm = new V2(-across.Z, across.X);
                    if (V2.Dot(nrm, n.Centre - mid) < 0) nrm = nrm * -1;
                    const double w = 0.3;
                    n.Marks.Add(new CrosswalkStrip(p + nrm * (edge - w / 2), q + nrm * (edge - w / 2), w, true));
                }
                n.Arms.Add(x);
                k++;
            }
            var paths = new List<LanePath>();
            foreach (var p in d.GetProperty("paths").EnumerateArray())
                paths.Add(new LanePath(G5bSample(JrT064Arr(p.GetProperty("ctrl"))).Select(v => v.XZ).ToList(), JrT064Key(p.GetProperty("from").GetString()), JrT064Key(p.GetProperty("to").GetString())));
            n.Conflicts = StraightBox.ConflictPoints(paths);
            var slices = new List<ArmSlice>();
            foreach (var a in n.Arms)
            {
                var ka = a.RemapA.KerbLine(a.InsetA, a.HalfA);
                var kb = a.RemapB.KerbLine(a.InsetB, a.HalfB);
                n.GameKerbs.Add(ka);
                n.GameKerbs.Add(kb);
                slices.Add(new ArmSlice(ka, kb));
            }
            n.Carriageway = G.BuildOutline(slices, n.Centre, 0, out _);
            return n;
        }

        private static double JrT064PointKerb(V2 p, List<List<V3>> kerbs)
        {
            double best = double.MaxValue;
            foreach (var k in kerbs) for (int i = 0; i + 1 < k.Count; i++) best = Math.Min(best, G.DistanceToSegment(p, k[i].XZ, k[i + 1].XZ));
            return best;
        }

        private static CarriagewayResult JrT064Build(JrT064Node n, double clearance)
            => CarriagewayOutline.BuildStraight(n.Arms, n.Centre, n.Marks, n.Margin, n.Conflicts, n.Signals, KerbKeep.At(clearance));

        private static void JrT064Tests()
        {
            var n = JrT064Load();
            Check(n.Arms.Count == 3 && n.Arms.All(a => a.RemapA.KerbLine(a.InsetA, a.HalfA) != null) && n.Carriageway != null, "JR-T-064 fixture: 3 arms with the game's kerbs, carriageway built");
            Check(!n.Arms[0].Yielding && !n.Arms[1].Yielding && n.Arms[2].Yielding, "JR-T-064 fixture: Lowrite Avenue priority both ways, Driftwood Street gives way");
            double keep = KerbClearance.Default + StraightBox.PaintSpill;

            var res = JrT064Build(n, KerbClearance.Default);
            Check(res.Outline != null && res.Straight != null, $"JR-T-064 C 0.4: box built ({res.Failure})");
            if (res.Outline == null || res.Straight == null) return;
            var ring = G.ToXZ(res.Outline);
            var sb = res.Straight;
            Check(sb.Rule == BoxShapeRule.PriorityRoad && sb.Shift[0] == 0 && sb.Shift[1] == 0, $"JR-T-064 C 0.4: priority mouths stay, only Driftwood may slide ({sb.RuleText})");
            Check(Math.Abs(sb.Clearance - KerbClearance.Default) < 1e-9, $"JR-T-064 C 0.4: clearance recorded ({sb.Clearance})");

            // owner point 1: the footprint inside the allowed area, zero outward tolerance; every side >= C off the game kerb
            Check(sb.Allowed != null && StraightBox.FootprintInside(ring, sb.Allowed, out double over, out _), "JR-T-064 point 1: footprint inside the allowed area (carriageway inset by C)");
            double kd = StraightBox.KerbDistance(ring, n.GameKerbs);
            Check(kd >= keep - 1e-3, $"JR-T-064 point 1: every side at least C (+ paint spill) off the game kerb ({kd:0.000} m, need {keep:0.000})");
            Check(!double.IsNaN(sb.KerbClear) && sb.KerbClear >= keep - 1e-4, $"JR-T-064 point 5: the final check's nearest kerb recorded ({sb.KerbClear:0.000} m)");

            // no corner on the pavement: every vertex inside the game carriageway (mouth ends on its mouth lines) and at least
            // C off every game kerb
            var cw = G.ToXZ(n.Carriageway);
            bool onPavement = false;
            double minIn = double.MaxValue;
            foreach (var v in ring)
            {
                if (!G.Contains(cw, v, 1e-3)) onPavement = true;
                minIn = Math.Min(minIn, JrT064PointKerb(v, n.GameKerbs));
            }
            Check(!onPavement && minIn >= keep - 1e-3, $"JR-T-064: no corner on the pavement (every vertex inside the carriageway, at least C off the kerb: {minIn:0.000} m)");

            // owner point 2: every vertex sits on the allowed edge (mouth ends where the mouth line meets it, kerb joints on it)
            // or is a closed corner inside it
            int onEdge = 0;
            foreach (var v in ring) if (G.DistanceToBoundary(sb.Allowed, v) < 1e-3) onEdge++;
            Check(onEdge >= 4, $"JR-T-064 point 2: mouth ends on the allowed edge ({onEdge}/{ring.Count} vertices on it)");

            // owner point 3, the kink: Lowrite's through-side kerb (arm 0 right + arm 1 left, joined at the node) bends away
            // from the box; the side meets the bend with a vertex near its apex instead of one chord across it
            var through = new List<V3>(n.GameKerbs[1]);
            var other = n.GameKerbs[2];
            for (int i = other.Count - 1; i >= 0; i--) through.Add(other[i]);
            V2 t0 = through[0].XZ, t1 = through[through.Count - 1].XZ, chord = (t1 - t0).Normalized, apex = t0;
            double sag = -1;
            foreach (var p in through) { double dv = Math.Abs(V2.Cross(chord, p.XZ - t0)); if (dv > sag) { sag = dv; apex = p.XZ; } }
            Check(sag > 0.8, $"JR-T-064 fixture: the through kerb bends at the node ({sag:0.00} m off its chord)");
            double nearApex = ring.Min(v => V2.Distance(v, apex));
            Check(nearApex < keep + 0.5 && sb.KerbBends >= 1, $"JR-T-064 point 3: a vertex at the kink ({nearApex:0.00} m from the kerb's bend, {sb.KerbBends} bend(s) followed)");
            double worstGap = 0;
            for (int i = 0; i < ring.Count; i++)
            {
                V2 a = ring[i], b = ring[(i + 1) % ring.Count];
                if (JrT064PointKerb(a, new List<List<V3>> { through }) > keep + 0.1) continue;
                if (JrT064PointKerb(b, new List<List<V3>> { through }) > keep + 0.1) continue;
                V2 m = (a + b) * 0.5;
                worstGap = Math.Max(worstGap, JrT064PointKerb(m, new List<List<V3>> { through }));
            }
            Check(worstGap > 0 && worstGap <= keep + StraightBox.BendSag + 0.05, $"JR-T-064 point 3: no chord across the kink (through side at most {worstGap:0.00} m off the kerb mid-piece, 1 m with one chord)");

            // the top edge stops at the corner: no edge comes nearer any game kerb (fillets included) than C
            bool edgeNear = false;
            for (int i = 0; i < ring.Count; i++)
            {
                var e = new List<V2> { ring[i], ring[(i + 1) % ring.Count] };
                if (StraightBox.KerbDistance(e, n.GameKerbs) < keep - 1e-3) edgeNear = true;
            }
            Check(!edgeNear, "JR-T-064 point 3: every edge stops short of the corner fillets (no edge nearer a kerb than C)");

            // all conflict points inside
            int cpOut = n.Conflicts.Count(c => !G.Contains(ring, c, 1e-3));
            Check(n.Conflicts.Count > 0 && cpOut == 0, $"JR-T-064: all conflict points inside ({cpOut}/{n.Conflicts.Count} outside)");
            Check(ring.Count <= 6, $"JR-T-064: few straight sides ({ring.Count} vertices)");

            // other clearances: built and clear, area shrinking as C grows
            double prevArea = double.MaxValue;
            foreach (double c in new[] { 0.0, 0.25, 0.4, 0.6, 1.0 })
            {
                var r = JrT064Build(n, c);
                Check(r.Outline != null, $"JR-T-064 C {c}: box built ({r.Failure})");
                if (r.Outline == null) continue;
                var rr = G.ToXZ(r.Outline);
                double kc = StraightBox.KerbDistance(rr, n.GameKerbs);
                Check(kc >= c + StraightBox.PaintSpill - 1e-3, $"JR-T-064 C {c}: at least C off the game kerb ({kc:0.000} m)");
                double area = Math.Abs(G.SignedArea(r.Outline));
                Check(area <= prevArea + 1e-6, $"JR-T-064 C {c}: area no larger than at a smaller C ({area:0.0} m2)");
                prevArea = area;
            }

            // the setting's clamp
            Check(KerbClearance.Effective(double.NaN) == KerbClearance.Default && KerbClearance.Effective(double.PositiveInfinity) == KerbClearance.Default, "JR-T-064 setting: NaN / infinity = default");
            Check(KerbClearance.Effective(-1) == KerbClearance.Min && KerbClearance.Effective(5) == KerbClearance.Max && Math.Abs(KerbClearance.Effective(0.25) - 0.25) < 1e-6, "JR-T-064 setting: clamped to [min, max]");
            Check(KerbClearance.Default == 0.4f && KerbClearance.Min == 0f && KerbClearance.Max == 1f && KerbClearance.Step == 0.05f, "JR-T-064 setting: default 0.4 m, range 0-1 m, step 0.05 m");
        }

        /// <summary>JR-T-064 repo checks: the setting reaches every box build, the hover cache and the paint; the KerbMiss /
        /// StrictMiss re-solve is gone.</summary>
        private static void JrT064RepoTests()
        {
            string root = RepoRoot();
            string R(params string[] p) => File.ReadAllText(Path.Combine(new[] { root, "JunctionRules" }.Concat(p).ToArray()));
            string settings = R("Settings", "JunctionRulesSettings.cs"), shapes = R("Boxes", "BoxShapes.cs"), store = R("Boxes", "BoxStore.cs"),
                hover = R("Core", "HoverCache.cs"), tool = R("Boxes", "YellowBoxToolSystem.cs"), paint = R("Paint", "YellowBoxPaintSystem.cs"),
                sb = R("Core", "StraightBox.cs"), cw = R("Core", "CarriagewayOutline.cs");
            Check(settings.Contains("public float YellowBoxKerbClearance") && settings.Contains("min = KerbClearance.Min, max = KerbClearance.Max, step = KerbClearance.Step")
                && settings.Contains("= KerbClearance.Default;"), "JR-T-064 repo: Options slider for the kerb clearance (0-1 m, default 0.4 m)");
            string solve = R("Core", "BoxSolve.cs"); // JR-T-074: BoxShapes snapshots the inputs (Keep = BoxStore.Keep), BoxSolve runs the solve
            Check(shapes.Contains("Signals = signals, Keep = BoxStore.Keep,") && shapes.Contains("Margin = margin, Hold = hold, Keep = BoxStore.Keep,")
                && solve.Contains("CarriagewayOutline.BuildStraight(Arms, Centre, Markings, Margin, conflicts, Signals, Keep)")
                && solve.Contains("EntranceBox.BuildStraight(Centre, Half, FootLeft, FootRight, Markings, Margin, Hold, Keep)"), "JR-T-064 repo: junction and entrance boxes built with the clearance");
            Check(store.Contains("Clearance => Params.Clearance") && store.Contains("SetClearanceSetting"), "JR-T-064 repo: BoxStore keeps the clearance in its shape params");
            Check(hover.Contains("Clearance.Equals(o.Clearance)") && tool.Contains("key.Clearance = BoxStore.Keep.Total"), "JR-T-064 repo: the hover cache rebuilds when the clearance changes");
            Check(paint.Contains("YellowBoxKerbClearance") && paint.Contains("m_Clearance"), "JR-T-064 repo: the paint rebuilds when the clearance changes");
            Check(!sb.Contains("KerbMissFixed") && !sb.Contains("StrictMiss(") && !cw.Contains("StrictMiss("), "JR-T-064 repo: the KerbMiss / StrictMiss re-solve is gone");
            Check(sb.Contains("FootprintInside(") && sb.Contains("KerbDistance("), "JR-T-064 repo: one final footprint check plus the kerb distance check");
        }
    }
}
