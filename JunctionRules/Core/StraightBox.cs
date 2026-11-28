using System;
using System.Collections.Generic;

namespace JunctionRules.Core
{
    // 0.4.2-probe (JR-T-007b, owner rulings 16 Nov 2026): the yellow box is a polygon of STRAIGHT sides only, for
    // junctions and building entrances alike (one shape code).
    //
    // - Each arm gives one straight side across its mouth (kerb to kerb), already set back from its stop / give-way
    //   line and zebra by the marking margin (CarriagewayOutline.StopDistances).
    // - Adjacent mouth sides' end points are joined by one straight edge.
    // - Where that edge would cross the kerb (leave the carriageway by more than KerbTolerance) or come nearer than the
    //   margin to a painted marking, a mouth SLIDES FORWARD along its arm toward the junction centre, parallel to
    //   itself; its end points are where the slid line meets the carriageway edge (the kerb chain).
    // - WHICH mouth slides: (1) priority-road rule: only the mouths of YIELDING arms (STOP / Give Way on the approach)
    //   move; the priority road's mouths stay exactly where they are. (2) Fallback when rule 1 does not decide (all arms
    //   equal: no signs, all-way STOP or signals; or moving only the yielding arms cannot clear every edge): every arm
    //   may move, and the search takes the smallest total shift. Hard constraint in both: every vehicle conflict point
    //   (crossing of two car paths through the node) stays inside the box. JR-T-007b-r (owner rule: the box never goes
    //   onto the pavement or over a zebra / stop line): if after the fallback an edge still does not clear, or a
    //   conflict point ends up outside, there is NO box (Failure names the corner / mouth); never a box left as it is.
    //
    // The search (Solve): every arm's shift is taken on a grid (GridStep) from 0 to its cap (the mouth line may not
    // pass the junction centre); a corner's verdict depends only on the shifts of its two arms, so the ring of arms is
    // an exact cyclic dynamic programme over the grid (fix arm 0's shift, chain the others, close the ring): cost =
    // 1e9 per conflict point pushed out + 1e6 per edge that does not clear + the sum of shifts. That finds the global
    // optimum on the grid in n * G^3 steps (n arms, G grid values; G <= MaxGrid), no iteration, so it always
    // terminates. Each moved arm is then refined by bisection between the grid value below and the found one, holding
    // the others, to the smallest shift that keeps its own corners as good (RefineSteps). Minimal by construction: an
    // arm whose edges already clear keeps shift 0 (any shift only adds cost).
    //
    // 0.4.7 (JR-T-013c, gap G5, owner rules: box on the carriageway only, straight-sided, 0.5 m marking margin, all
    // conflict points inside): CHAMFERED CORNERS. A joining edge is a chord of the kerb's corner curve, and a chord of
    // a fillet always runs over the pavement (by the arc's sagitta), so before 0.4.7 a corner cleared only when the
    // two mouths slid forward until their lines met ON the kerb. Where a conflict point pins a mouth (a car path that
    // crosses another inside a narrow side road's mouth, beyond the main road's kerb line: Crescent Street x Eastgate
    // Lane, an 8 m Alley across a 16 m street, refused in 0.4.6 with "corner ... still crosses the kerb ... no allowed
    // shift clears it"), the corner could never close and the whole junction got no box although a valid shape
    // exists. Now such a corner may instead be cut by ONE straight chamfer edge that touches the kerb curve but never
    // crosses it (a supporting line of the kerb between the two mouth ends: the line of one kerb segment, or the chord
    // moved parallel into the box past the deepest kerb point); its ends are where it meets the two mouth lines. Valid
    // only when each end stays within the half of its mouth side next to the corner (two chamfers of one narrow mouth
    // never overlap), it keeps the marking margin and every conflict point stays on the box side; of the valid lines
    // the one cutting the least carriageway off wins (TryChamfer). A chamfered
    // corner costs PenaltyChamfer (+ the area it cuts off): the search still closes a corner by sliding whenever it can, so every
    // junction that had a box in 0.4.6 keeps exactly the same shape (sliding costs only metres, far under the
    // penalty); the chamfer only turns a 0.4.6 refusal into a box.
    //
    // 1.9.0 (JR-T-064, owner 28 Nov 2026, "the yellow box drawn overlaps with the kerb again"; owner-approved drawing
    // logic, layered on every rule above): (1) the ALLOWED AREA is the carriageway (the kerb chains, corner fillets
    // included) offset inward by the kerb clearance C (KerbClearance, an Options slider) plus the paint's own spill
    // (PaintSpill); the painted footprint (outline; the border is painted inside it) must lie inside it with zero outward
    // tolerance (KerbTolerance no longer applies to it). (2) Mouth lines are unchanged; their ends are where they meet the
    // allowed-area edge. (3) Between two mouths the side FOLLOWS the inset kerb as straight pieces (KerbPieces): a straight
    // kerb along its line, a bend at the node with one piece per kerb run meeting at the bend (never one chord across a
    // kink), a curved fillet with one straight cut tangent to it (never a chord). That tangent cut is a normal corner,
    // scored like any other: a corner costs VertexCost per vertex plus the area it cuts off, a slide costs the area it
    // gives up (shift x mouth width), so a yielding mouth still slides where that gives the larger / cleaner box, and
    // priority mouths still move only when the yielding ones cannot clear. (4) Snap removes only outward vertices
    // (inward moves) and only float noise (SnapTolerance 0.02 m), so a side's bend at a kerb bend stays. (5) One final
    // check of the footprint against the allowed area (FootprintInside); fail = no box, with the reason. The 1.6.0
    // KerbMiss / StrictMiss re-solve (JR-T-046) is gone: corners close only where the mouth lines meet inside the allowed
    // area, and the final check refuses anything else.
    //
    // 1.9.1 (JR-T-066, owner 28 Nov 2026, "this is wrong": no inward notch the kerb does not force): the final check also
    // refuses any reflex corner of the box the inset kerb does not force there (UnforcedReflexCorners).
    // Owner rule (owner, 28 Nov 2026): "straight box over the step". Where the kerb really steps at a through side (the
    // two arms' footways differ), the box goes straight across the step, even where it then covers part of the wider
    // pavement: the kerb chain there is one straight piece across the step (CarriagewayOutline.SeamHull, limited to the
    // wider half and the step band; JR-T-066r). Only there: everywhere else the kerb chains are each arm's real inset
    // kerb, and the clearance and notch checks measure against them.
    //
    // Game-independent; unit-tested in StraightBoxTests and G5Tests.

    /// <summary>One mouth of the box: its two end points at shift 0 (Entry, then Exit, in CCW ring order) and the unit normal into the box.</summary>
    public sealed class BoxMouth
    {
        public V3 Entry, Exit;
        public V2 Inward;
        /// <summary>Largest forward shift allowed (metres): the mouth line may not pass the junction centre.</summary>
        public double MaxShift;
        /// <summary>
        /// 0.4.8 (JR-T-014b, G5): smallest shift (metres): the arm's marking (+ margin) lies past its kerb lines, so the
        /// box may not start at the mouth (it would lie on the zebra); 0 = none. Holds for priority arms too (it is
        /// where the box starts, not a slide). Set only by the 0.4.8 retry of CarriagewayOutline.BuildStraight.
        /// </summary>
        public double MinShift;
        /// <summary>STOP / Give Way on this approach (the game's CarLaneFlags.Stop / Yield on the node lanes from this arm).</summary>
        public bool Yielding;
        /// <summary>Label for notes (e.g. "arm 2").</summary>
        public string Name;
    }

    /// <summary>One car path through a node (a node car lane): its plan polyline and keys of the lanes it starts from / ends in.</summary>
    public struct LanePath
    {
        public List<V2> Points;
        public long From, To;
        public LanePath(List<V2> points, long from, long to) { Points = points; From = from; To = to; }

        /// <summary>
        /// JR-T-007b-r (F9): the full 64-bit key of a game PathNode rebuilt from its public parts, in the game's own
        /// layout (Game.Pathfind/PathNode.cs: owner entity index &lt;&lt; 32 | curve position * 32767 &lt;&lt; 16 | secondary bit 31 |
        /// segment &lt;&lt; 8 | lane = GetLaneIndex()). 0.4.2 used PathNode.GetHashCode() (ulong hash = high XOR low 32 bits),
        /// so two different lane ends could share a key.
        /// </summary>
        public static long Key(int ownerIndex, ushort laneIndex, float curvePos, bool secondary)
        {
            ulong q = (ulong)System.Math.Max(0, System.Math.Min(32767, (int)System.Math.Round(curvePos * 32767f)));
            ulong k = ((ulong)(uint)ownerIndex << 32) | (q << 16) | laneIndex | (secondary ? 0x80000000UL : 0UL);
            return unchecked((long)k);
        }
    }

    public enum BoxShapeRule
    {
        /// <summary>Only yielding arms moved (or nothing needed to move with a priority road present).</summary>
        PriorityRoad,
        /// <summary>All arms equal (no signs, all-way STOP, signals): smallest total shift over every arm.</summary>
        FallbackEqual,
        /// <summary>Moving only the yielding arms could not clear every edge: smallest total shift over every arm (code "priority-moved").</summary>
        FallbackCannotClear,
    }

    public sealed class StraightBoxResult
    {
        public List<V3> Outline;
        public string Failure;
        /// <summary>Per mouth (input order): forward shift in metres.</summary>
        public double[] Shift;
        public BoxShapeRule Rule;
        public List<string> Notes = new List<string>();
        /// <summary>Edges (corner index i = mouth i to mouth i+1) that no allowed shift clears of the kerb / a marking, or that would leave a conflict point outside; any entry = Failure, no box.</summary>
        public List<int> FailingCorners = new List<int>();
        /// <summary>0.4.7 (G5): corners (i = mouth i to mouth i+1) with a straight cut; 1.9.0 (JR-T-064): a cut tangent to a curved kerb (fillet), with its depth (m) inside the chord of that curve.</summary>
        public List<(int Corner, double Depth)> Chamfers = new List<(int, double)>();
        /// <summary>1.10.0 (JR-T-066b): corners whose mouth lines met inside the kerb clearance line, cut straight along it
        /// (corner index in ring order, and how far (m) the cut lies in from where the mouth lines meet).</summary>
        public List<(int Corner, double Back)> ClearanceCuts = new List<(int, double)>();
        /// <summary>1.9.0 (JR-T-064): kerb bends (kinks) the box sides follow with one straight piece per kerb run.</summary>
        public int KerbBends;
        /// <summary>0.4.8 review (G5 F2): conflict points left outside the box because a held mouth line lies past them (logged with the shape).</summary>
        public int SkippedConflicts;
        /// <summary>1.9.0 (JR-T-064f): the paint spill (m, the render expand: KerbKeep.Spill) the box keeps on top of the clearance.</summary>
        public double Spill;
        /// <summary>1.9.0 (JR-T-064f): the whole kerb lines (past the mouths too) the final check measured KerbClear against.</summary>
        public List<List<V3>> KerbLines;
        /// <summary>1.9.0 (JR-T-064): the kerb clearance C (m) the box was drawn with.</summary>
        public double Clearance;
        /// <summary>1.9.0 (JR-T-064): smallest distance (m) from the outline to the kerb chains it was built from (NaN without a box).</summary>
        public double KerbClear = double.NaN;
        /// <summary>1.9.0 (JR-T-064): the allowed area (kerb chains offset inward by the clearance, closed by the mouth lines at shift 0), CCW; null when it could not be formed.</summary>
        public List<V2> Allowed;
        /// <summary>Stable short code of the rule, for logs and tests.</summary>
        public string RuleCode => Rule == BoxShapeRule.PriorityRoad ? "priority-road" : Rule == BoxShapeRule.FallbackEqual ? "fallback-equal" : "priority-moved";
        /// <summary>The rule for logs: short code plus what it means (JR-T-007b-r: no wording that reads as an error).</summary>
        public string RuleText => Rule == BoxShapeRule.PriorityRoad ? "priority-road (only give-way / STOP arms moved)"
            : Rule == BoxShapeRule.FallbackEqual ? "fallback-equal (all arms equal: smallest total move)"
            : "priority-moved (priority arms moved: yielding arms alone cannot clear)";
    }

    /// <summary>
    /// 1.9.0 (JR-T-064, owner 28 Nov 2026): the kerb clearance C, metres between the kerb face (the lane extent the box
    /// shape works from) and the painted footprint of every yellow box. Options slider. The default covers the kerb
    /// stone's lip and gutter as drawn, plus the shape's own kerb-model error (see the JR-T-064 digest for the measurement).
    /// </summary>
    public static class KerbClearance
    {
        public const float Default = 0.4f, Min = 0f, Max = 1f, Step = 0.05f;

        /// <summary>The clearance in force: the Options value clamped to [Min, Max]; NaN / infinity = Default.</summary>
        public static double Effective(double setting)
        {
            if (double.IsNaN(setting) || double.IsInfinity(setting)) return Default;
            return Math.Max(Min, Math.Min(Max, setting));
        }
    }

    /// <summary>
    /// 1.9.0 (JR-T-064f, review findings 5 and 8): how far every box side keeps off the kerb: the kerb clearance C plus the
    /// paint's own spill past the outline. The spill is the paint list's render "expand" (PaintRenderParams.Expand, the area
    /// decal's corner rounding / expand, colossal_AreaParameters.x), so the zero outward tolerance holds for any allowed
    /// expand value (ExpandMin..ExpandMax), not only the default 0.0075 m. There is no default value: every box builder takes
    /// one explicitly (production: BoxStore.Keep from the Options slider and the paint list; tests: At(c)).
    /// </summary>
    public readonly struct KerbKeep
    {
        /// <summary>The clearance C (m, &gt;= 0).</summary>
        public readonly double Clearance;
        /// <summary>The paint's spill past the outline (m): the render expand in force.</summary>
        public readonly double Spill;
        /// <summary>Largest render expand the paint list allows (PaintRenderParams.Clamp).</summary>
        public const double ExpandMax = 1.0;

        private KerbKeep(double clearance, double spill) { Clearance = clearance; Spill = spill; }

        /// <summary>Distance (m) every side keeps off every kerb line: Clearance + Spill.</summary>
        public double Total => Clearance + Spill;

        /// <summary>
        /// For a paint with this render expand: C as given (NaN / infinity / negative = 0: the builders never invent a
        /// clearance; the Options value goes through KerbClearance.Effective first) and the spill = the expand clamped to
        /// the range the paint list allows (NaN / infinity = the game default PaintSpill), so the outline keeps exactly as
        /// far in as the paint spreads out.
        /// </summary>
        public static KerbKeep ForPaint(double clearance, double renderExpand)
        {
            double c = double.IsNaN(clearance) || double.IsInfinity(clearance) ? 0 : Math.Max(0, clearance);
            double s = double.IsNaN(renderExpand) || double.IsInfinity(renderExpand) ? StraightBox.PaintSpill
                : Math.Max(PaintRenderParams.ExpandMin, Math.Min(ExpandMax, renderExpand));
            return new KerbKeep(c, s);
        }

        /// <summary>C with the default paint (render expand 0.0075 m = StraightBox.PaintSpill): tests and offline tools.</summary>
        public static KerbKeep At(double clearance) => ForPaint(clearance, StraightBox.PaintSpill);

        public override string ToString() => $"C {Clearance:0.00} m + spill {Spill:0.0000} m";
    }

    public static class StraightBox
    {
        /// <summary>
        /// Up to 1.8.0 how far (m) a joining edge could run over the carriageway edge and still count as clear. 1.9.0
        /// (JR-T-064, owner point 1: zero outward tolerance) no box check uses it any more; kept for tests and logs that
        /// compare old shapes.
        /// </summary>
        public const double KerbTolerance = 0.05;
        /// <summary>1.9.0: numerical tolerance (m) of the clearance checks (zero outward tolerance up to float noise).</summary>
        public const double FitTolerance = 1e-4;
        /// <summary>1.9.0: the paint's own spill past the outline at the DEFAULT render expand (the area decal's corner rounding, 0.0075 m). JR-T-064f: the spill a box keeps is the expand in force (KerbKeep.ForPaint); this is its default (KerbKeep.At).</summary>
        public const double PaintSpill = 0.0075;
        /// <summary>Largest offset (metres) of a vertex from its neighbours' line that Snap removes (outward vertices only). 1.9.0: 0.25 -> 0.02 m (float noise only: a box side's bend follows a kerb bend and stays).</summary>
        public const double SnapTolerance = 0.02;
        public const double GridStep = 0.25;
        public const int MaxGrid = 120;
        public const int RefineSteps = 14;
        private const double PenaltyConflict = 1e9, PenaltyEdge = 1e6;
        /// <summary>1.9.0 (JR-T-064): cost (m2) of one box vertex: a slide (area lost = shift x mouth width) wins over kerb-following pieces only when it saves more than this per vertex (owner point 3: "the larger / cleaner box"). 24 m2 (about a 3 m stub of an 8 m side road per vertex): a give-way stem's mouth slides onto the main road's kerb line as in the owner's drawing (Moonflower x Anchor: quad 1-2-3-4) and the 1.8.0 shape in the owner's shot (Lowrite Avenue x Driftwood Street), instead of the box running up the side road with extra corners. City scan: median 4 vertices (1.8.0: 5; at 1 m2: 7).</summary>
        public const double VertexCost = 24.0;
        /// <summary>1.9.0: turn (radians) at a kerb chain point above which the kerb bends there (0.5 degrees).</summary>
        public const double BendAngle = 0.5 * Math.PI / 180.0;
        /// <summary>1.9.0: how far (m) a kerb point that turns away from the box may lie off its neighbours' chord and still be dropped (KerbPieces: inward-only clean-up of join glitches; a kerb bulging away from the box becomes chords at most this far off it).</summary>
        public const double DipTolerance = 0.15;
        /// <summary>1.9.0 (JR-T-064, owner point 3 "no chord across a kink"): a kerb that bends AWAY from the box (as the game draws a kink at the node: a short smooth bend) is followed by chords whose kerb points lie at most this far (m) off them, split at the farthest point first; a 1 m chord gap across the bend at Lowrite Avenue x Driftwood Street becomes one piece per run meeting at the bend (0.26 m off).</summary>
        public const double BendSag = 0.3;
        /// <summary>1.9.0: how far (m, plus the clearance) the inset kerb chains are extended straight back out of their mouths, so every mouth line meets them.</summary>
        public const double ChainExtension = 3.0;
        /// <summary>1.10.0 (JR-T-066b): shortest kerb segment (m) InsetChain offsets; shorter ones are float noise.</summary>
        public const double InsetMinSegment = 1e-3;
        /// <summary>Kept for old callers / tests (0.4.7 meaning: cost of a chamfered corner); 1.9.0 corners cost VertexCost per vertex plus the area they cut off.</summary>
        public const double PenaltyChamfer = 1e4;

        /// <summary>A kerb chain with cumulative lengths.</summary>
        private sealed class Chain
        {
            public List<V3> P;
            public double[] S;
            public Chain(List<V3> p)
            {
                P = p;
                S = new double[p.Count];
                for (int i = 1; i < p.Count; i++) S[i] = S[i - 1] + V2.Distance(p[i - 1].XZ, p[i].XZ);
            }
            public double Length => S[S.Length - 1];
            public V3 At(double s)
            {
                if (s <= 0) return P[0];
                if (s >= Length) return P[P.Count - 1];
                int i = 1;
                while (i < S.Length - 1 && S[i] < s) i++;
                double seg = S[i] - S[i - 1];
                double t = seg < 1e-12 ? 0 : (s - S[i - 1]) / seg;
                V2 xz = P[i - 1].XZ + (P[i].XZ - P[i - 1].XZ) * t;
                return V3.FromXZ(xz, P[i - 1].Y + (P[i].Y - P[i - 1].Y) * t);
            }
        }

        private sealed class Ctx
        {
            public IList<BoxMouth> M;
            /// <summary>1.9.0: the kerb chains offset inward by Keep (clearance + paint spill) and extended past their mouth ends (the allowed-area edge).</summary>
            public Chain[] C;
            /// <summary>1.9.0: the kerb lines themselves (whole: past the mouths too) and the distance every side keeps off them (KerbKeep.Total: clearance + paint spill).</summary>
            public List<List<V3>> Kerb = new List<List<V3>>();
            public double Keep;
            public IList<CrosswalkStrip> Markings;
            public double Margin;
            public IList<V2> Conflicts;
            public V2[] Mid, Dir;
            /// <summary>1.9.0: each mouth's width at shift 0 (m): a slide costs shift x width (area).</summary>
            public double[] Width;
            /// <summary>0.4.3 (JR-T-007c, review F1): shift cost = sum of squares (a slide splits between mouths) instead of the plain sum.</summary>
            public bool Squared;
            public List<V2> Allowed;
        }

        /// <summary>
        /// The box for mouths in CCW ring order and the kerb chains between them (chain i runs from mouth i's Exit along
        /// the carriageway edge to mouth i+1's Entry). extraYielding: a yielding arm with no mouth of its own (a building
        /// driveway): the mouths given then all count as priority road. signals: all arms equal. keep (1.9.0,
        /// JR-T-064; JR-T-064f: required, no default): the kerb clearance C plus the paint spill every side keeps off the kerb chains.
        /// </summary>
        public static StraightBoxResult Solve(IList<BoxMouth> mouths, IList<List<V3>> chains, IList<CrosswalkStrip> markings, double margin,
            IList<V2> conflictPoints, bool signals, KerbKeep keep, bool extraYielding = false, bool squaredShiftCost = false,
            IList<List<V3>> fullChains = null)
        {
            // 1.6.0 (JR-T-046) solved a box that ran over a kerb a second time with "strict" corners (KerbMiss / StrictMiss).
            // 1.9.0 (JR-T-064): there is one pass. Every corner is built against the inset kerb (the allowed-area edge) and
            // closes only where the mouth lines meet inside it, and the final footprint check refuses any box that leaves the
            // allowed area, so the second pass has nothing left to fix.
            var res = new StraightBoxResult();
            int n = mouths?.Count ?? 0;
            if (n < 2 || chains == null || chains.Count != n) { res.Failure = "fewer than 2 mouths or chain count mismatch"; return res; }
            // JR-T-064f: a default(KerbKeep) (spill 0) still keeps the default paint spill: the outline never reaches the kerb by omission
            if (!(keep.Spill >= PaintRenderParams.ExpandMin)) keep = KerbKeep.ForPaint(keep.Clearance, double.NaN);
            double cl = keep.Clearance;
            res.Clearance = cl;
            res.Spill = keep.Spill;
            var ctx = new Ctx { M = mouths, C = new Chain[n], Markings = markings ?? new List<CrosswalkStrip>(), Margin = Math.Max(0, margin), Mid = new V2[n], Dir = new V2[n], Width = new double[n], Squared = squaredShiftCost, Keep = keep.Total };
            for (int i = 0; i < n; i++)
            {
                var ch = chains[i];
                if (ch == null || ch.Count < 2) { res.Failure = $"kerb chain {i + 1} has fewer than 2 points"; return res; }
                // 1.9.0: the clearance line is the inset of the WHOLE kerb (fullChains: the chain plus the kerb past each mouth,
                // cut off when the arm was trimmed to its stop line / zebra), so a mouth line ends C clear of a fillet that
                // runs on past the mouth (city scan: 1172479, 0.14 m from the kerb just past its mouth with the trimmed chain).
                var whole = fullChains != null && i < fullChains.Count && fullChains[i] != null && fullChains[i].Count >= 2 ? fullChains[i] : ch;
                ctx.Kerb.Add(new List<V3>(whole));
                var inset = InsetChain(whole, ctx.Keep, 0);
                if (inset == null) { res.Failure = $"kerb chain {i + 1} has no length"; return res; }
                // extended straight back out of both mouths (against each mouth's inward normal), so every mouth line meets it
                // first along the kerb's own end direction (the box stays C clear of the kerb's last piece also on a skewed
                // mouth: city scan 117804, 0.28 m), then square out of the mouth so every mouth line meets it
                double ext = ChainExtension + cl;
                V2 t0 = (whole[0].XZ - whole[1].XZ).Normalized, t1 = (whole[whole.Count - 1].XZ - whole[whole.Count - 2].XZ).Normalized;
                if (V2.Dot(t0, mouths[i].Inward) < 0) inset.Insert(0, V3.FromXZ(inset[0].XZ + t0 * ext, inset[0].Y));
                inset.Insert(0, V3.FromXZ(inset[0].XZ - mouths[i].Inward * ext, inset[0].Y));
                if (V2.Dot(t1, mouths[(i + 1) % n].Inward) < 0) inset.Add(V3.FromXZ(inset[inset.Count - 1].XZ + t1 * ext, inset[inset.Count - 1].Y));
                inset.Add(V3.FromXZ(inset[inset.Count - 1].XZ - mouths[(i + 1) % n].Inward * ext, inset[inset.Count - 1].Y));
                ctx.C[i] = new Chain(inset);
                ctx.Mid[i] = (mouths[i].Entry.XZ + mouths[i].Exit.XZ) * 0.5;
                ctx.Dir[i] = (mouths[i].Exit.XZ - mouths[i].Entry.XZ).Normalized;
                if (ctx.Dir[i].Length < 0.5) ctx.Dir[i] = mouths[i].Inward.Left * -1;
                ctx.Width[i] = Math.Max(1.0, V2.Distance(mouths[i].Entry.XZ, mouths[i].Exit.XZ));
            }
            // 0.4.8 review (G5 F1): a mouth held clear of a marking past its kerb lines may never be held past the junction
            // centre (MaxShift): that box would cross itself / drop most conflict points. Refuse instead.
            for (int i = 0; i < n; i++)
                if (mouths[i].MinShift > Math.Max(0, mouths[i].MaxShift) + 1e-6)
                {
                    res.Failure = $"{Name(mouths, i)}: the marking (+ margin) ends {mouths[i].MinShift:0.0} m in, past the junction centre ({Math.Max(0, mouths[i].MaxShift):0.0} m): no box clear of it";
                    return res;
                }
            // 1.9.0 (owner point 1): the allowed area = the carriageway offset inward by C (inset chains), closed by the
            // mouth lines at shift 0.
            ctx.Allowed = AllowedArea(ctx, out string allowedWhy);
            res.Allowed = ctx.Allowed;
            if (ctx.Allowed == null) { res.Failure = $"no box: the kerb clearance line could not be formed ({allowedWhy})"; return res; }
            // Conflict points: only those inside every base mouth line count (a point already behind a stop line is not the box's business).
            // 0.4.8 (JR-T-014b): an arm held clear of a marking past its kerb lines (MinShift) has its base line there,
            // exactly as an arm trimmed to its zebra + margin has (a point between the mouth and that line is skipped too).
            var cps = new List<V2>();
            int skipped = 0;
            if (conflictPoints != null)
                foreach (var c in conflictPoints)
                {
                    bool ok = true;
                    for (int i = 0; i < n; i++) if (V2.Dot(c - ctx.Mid[i], mouths[i].Inward) < Math.Max(0, mouths[i].MinShift) - 1e-6) ok = false;
                    if (ok) cps.Add(c); else skipped++;
                }
            ctx.Conflicts = cps;
            if (skipped > 0) res.Notes.Add($"{skipped} conflict point(s) behind a mouth line, not held inside");
            res.SkippedConflicts = skipped;

            int yielding = 0;
            foreach (var m in mouths) if (m.Yielding) yielding++;
            bool equal = signals || (!extraYielding && (yielding == 0 || yielding == n));
            if (Trace != null)
                for (int i = 0; i < n; i++)
                    for (double sv = 0; sv <= Cap(ctx, i) + 1e-9; sv += 0.5)
                    {
                        int p = (i + n - 1) % n;
                        Trace($"{Name(mouths, i)} s={sv:0.0} cap={Cap(ctx, i):0.00} prevCorner={CornerPenalty(ctx, p, 0, sv):0.00} ({Corner(ctx, p, 0, sv).Why}) nextCorner={CornerPenalty(ctx, i, sv, 0):0.00} ({Corner(ctx, i, sv, 0).Why}) exit={ctx.C[i].At(ExitParam(ctx, i, sv)).XZ} entry={ctx.C[p].At(EntryParam(ctx, i, sv)).XZ}");
                    }
            double[] shift = Shifts(ctx, equal, out double cost, out BoxShapeRule rule);
            res.Rule = rule;
            res.Shift = shift;
            // JR-T-007b-r F2: a corner that still fails after the fallback, or a conflict point pushed out, means no box.
            var fails = new List<string>();
            var corners = new CornerShape[n];
            for (int i = 0; i < n; i++)
            {
                corners[i] = Corner(ctx, i, shift[i], shift[(i + 1) % n]);
                double p = corners[i].Penalty;
                string corner = $"corner {Name(mouths, i)} - {Name(mouths, (i + 1) % n)}";
                if (p >= PenaltyConflict) { res.FailingCorners.Add(i); fails.Add($"{corner}: no shift keeps every conflict point inside"); }
                else if (p >= PenaltyEdge)
                {
                    res.FailingCorners.Add(i);
                    fails.Add($"{corner} cannot follow the kerb {cl:0.00} m clear and keep the marking margin: no allowed shift clears it" + (corners[i].Why != null ? $" ({corners[i].Why})" : ""));
                }
            }
            for (int i = 0; i < n; i++) if (MouthPenalty(ctx, i, shift[i]) > 0) fails.Add($"{Name(mouths, i)}: a conflict point lies outside its mouth line");
            if (fails.Count > 0)
            {
                res.Notes.AddRange(fails);
                res.Failure = BoxReasonText.CornerHead + string.Join("; ", fails);
                return res;
            }

            // Polygon: Entry_i, Exit_i, the corner's kerb-following vertices, ...; a closed corner gives one vertex (where the mouth lines meet).
            var ring = new List<V3>();
            for (int i = 0; i < n; i++)
            {
                var ci = corners[i];
                string cn = $"corner {Name(mouths, i)} - {Name(mouths, (i + 1) % n)}";
                if (ci.Closed) res.Notes.Add($"{cn} closed: the mouth lines meet inside the kerb clearance line");
                else if (ci.ClearanceCut)
                {
                    res.ClearanceCuts.Add((i, ci.CutBack));
                    res.Notes.Add($"{cn}: the mouth lines meet inside the kerb clearance line: cut straight along it ({ci.CutBack:0.00} m in)");
                }
                else
                {
                    if (ci.Cuts > 0)
                    {
                        res.Chamfers.Add((i, ci.CutDepth));
                        res.Notes.Add($"{cn}: {ci.Cuts} straight cut(s) tangent to the curved kerb ({ci.CutDepth:0.00} m inside its chord)");
                    }
                    if (ci.Bends > 0)
                    {
                        res.KerbBends += ci.Bends;
                        res.Notes.Add($"{cn}: the side follows {ci.Bends} kerb bend(s), one straight piece per kerb run");
                    }
                }
            }
            for (int i = 0; i < n; i++)
            {
                int prev = (i + n - 1) % n;
                var cp = corners[prev];
                if (cp.Closed) ring.Add(cp.Path[0]);
                else ring.Add(cp.Path[cp.Path.Count - 1]);
                var ci = corners[i];
                if (!ci.Closed) for (int k = 0; k < ci.Path.Count - 1; k++) ring.Add(ci.Path[k]);
            }
            ring = Clean(ring);
            if (ring.Count < 3) { res.Failure = "box collapsed to fewer than 3 points (mouths met)"; return res; }
            if (BoxPaintGeometry.SignedArea(ring) < 0) ring.Reverse();
            if (!BoxPaintGeometry.IsSimple(BoxPaintGeometry.ToXZ(ring))) { res.Failure = "box crosses itself (slid mouths passed each other)"; return res; }
            if (BoxPaintGeometry.SignedArea(ring) < 0.5) { res.Failure = "box area under 0.5 m2"; return res; }
            ring = Snap(ring, cps, res.Notes);
            var xz = BoxPaintGeometry.ToXZ(ring);
            int outside = 0;
            foreach (var c in cps) if (!BoxPaintGeometry.Contains(xz, c, 1e-3)) outside++;
            if (outside > 0) { res.Failure = $"no box: {outside} conflict point(s) outside the box"; return res; }
            // 1.9.0 (owner point 5) + 1.9.1 (JR-T-066): the final checks (footprint, kerb distance, unforced notch); fail = no box.
            string fail = FinalCheck(xz, ctx.Allowed, ctx.Kerb, ctx.Keep, cl, out double kc);
            if (fail != null) { res.Failure = fail; return res; }
            res.KerbClear = kc;
            res.KerbLines = ctx.Kerb;
            res.Outline = ring;
            return res;
        }

        /// <summary>
        /// The final checks every box (junction, entrance, exit) passes at the end of Solve, in order; null = paint it,
        /// else the reason for no box. 1.9.0 (owner point 5): the painted footprint stays inside the allowed area (the
        /// border is painted inside the outline and the hatch clipped to it, so the footprint is the outline plus the
        /// paint's spill, KerbKeep.Spill, already inside the inset chains), and at least keep off the kerb lines themselves
        /// (where two arms' kerbs are joined end to end the offset line can pass nearer a kerb than C: city scan 117811 at
        /// C 0.25, 0.19 m). 1.9.1 (JR-T-066, owner 28 Nov 2026: no inward notch the kerb does not force): a reflex corner
        /// only where the inset kerb itself turns into the box at that place; any other is refused (no box, with the place),
        /// never painted. 1.9.1 review (JR-T-066r, F5): its own method so the refusal is tested on a real fixture.
        /// kerbClear = the footprint's distance to the kerb lines.
        /// </summary>
        public static string FinalCheck(IList<V2> xz, IList<V2> allowed, IList<List<V3>> kerb, double keep, double clearance, out double kerbClear)
        {
            kerbClear = double.NaN;
            if (!FootprintInside(xz, allowed, out double over, out V2 where))
                return $"no box: the painted footprint would come {over:0.00} m nearer the kerb than the {clearance:0.00} m clearance at ({where.X:0.0}, {where.Z:0.0})";
            kerbClear = KerbDistance(xz, kerb);
            if (!(kerbClear >= keep - FitTolerance))
                return $"no box: the painted footprint would come {Math.Max(0, keep - kerbClear):0.00} m nearer the kerb than the {clearance:0.00} m clearance";
            var notch = UnforcedReflexCorners(xz, kerb, keep);
            if (notch.Count > 0)
                return $"no box: the box would have an inward notch the kerb does not force at ({notch[0].X:0.0}, {notch[0].Z:0.0})" + (notch.Count > 1 ? $" and {notch.Count - 1} more" : "");
            return null;
        }

        /// <summary>
        /// 1.9.1 (JR-T-066, owner 28 Nov 2026, "this is wrong": an L-shaped box with a bite out of one corner where there is only
        /// open carriageway): the reflex (inward) corners of a box ring that the kerb does not force. A reflex corner (the ring
        /// turning right by more than BendAngle; CCW ring, box on the left) is forced only where the kerb inset by 'keep'
        /// (InsetChain: the allowed-area edge) itself turns into the box at that place: the inset kerb reaches into the
        /// corner's own wedge (the triangle of the corner and its two neighbouring ring vertices, which the box leaves out)
        /// more than NotchEps past the wedge's open side (the chord between the two neighbours). The box lies inside the
        /// allowed area, so a kerb line that reaches into the wedge has come in across that chord and turns back out: it
        /// turns into the box there. That covers a corner on a kerb kink (the kink point is the corner) and the tangent cuts
        /// across a kerb curve (the curve runs through the wedge the cut leaves out). A corner no more than NotchEps past its
        /// own chord is no notch, and neither is a corner on the inset kerb itself (within NotchEps: a slight kerb bend the
        /// side follows, no air for a straight side). A wedge the inset kerb does not reach into, with the corner off the kerb, is
        /// open carriageway the box could cover: a notch the kerb does not force. 'kerb': the whole kerb lines (box on
        /// their left), as the solver uses them (StraightBoxResult.KerbLines). Empty when there is none (also for a
        /// degenerate ring).
        /// </summary>
        public static List<V2> UnforcedReflexCorners(IList<V2> ring, IList<List<V3>> kerb, double keep)
        {
            var r = new List<V2>();
            if (ring == null || ring.Count < 4) return r;
            var p = new List<V2>(ring);
            if (BoxPaintGeometry.SignedArea(p) < 0) p.Reverse();
            var insetPts = new List<(int Line, V2 P)>();
            int lineNo = 0;
            if (kerb != null)
                foreach (var line in kerb)
                {
                    if (line == null || line.Count < 2) continue;
                    var ins = InsetChain(line, Math.Max(0, keep), 0);
                    if (ins == null) continue;
                    foreach (var q in ins) insetPts.Add((lineNo, q.XZ));
                    lineNo++;
                }
            int n = p.Count;
            for (int i = 0; i < n; i++)
            {
                V2 a = p[(i + n - 1) % n], v = p[i], b = p[(i + 1) % n];
                V2 e1 = v - a, e2 = b - v;
                if (e1.Length < 1e-9 || e2.Length < 1e-9) continue;
                if (Math.Atan2(V2.Cross(e1, e2), V2.Dot(e1, e2)) >= -BendAngle) continue;
                V2 ab = b - a;
                if (ab.Length < 1e-9 || V2.Cross(ab, v - a) / ab.Length <= NotchEps) continue; // a jog no deeper than NotchEps: no notch
                bool forced = false;
                foreach (var t in insetPts) if (InWedge(a, v, b, t.P)) { forced = true; break; }
                // a corner on the inset kerb itself (within NotchEps) leaves no air for a straight side: the kerb turns there
                for (int k = 0; k + 1 < insetPts.Count && !forced; k++)
                    if (insetPts[k].Line == insetPts[k + 1].Line && BoxPaintGeometry.DistanceToSegment(v, insetPts[k].P, insetPts[k + 1].P) <= NotchEps) forced = true;
                if (!forced) r.Add(v);
            }
            return r;
        }

        /// <summary>1.9.1 (JR-T-066): how far (m) the inset kerb must reach into a reflex corner's wedge to force it (rounding
        /// of the inset and Snap; far below any notch a driver would see).</summary>
        public const double NotchEps = 0.05;

        // t reaches more than NotchEps past the chord a-b into the wedge (a, v, b) of a reflex ring corner, within NotchEps
        // of its two box sides
        private static bool InWedge(V2 a, V2 v, V2 b, V2 t)
        {
            V2 ab = b - a, av = v - a, vb = b - v;
            double lab = ab.Length, lav = av.Length, lvb = vb.Length;
            if (lab < 1e-9 || lav < 1e-9 || lvb < 1e-9) return false;
            // (a, b, v) is counter-clockwise for a reflex corner of a CCW ring: inside = left of a->b, b->v, v->a
            if (V2.Cross(ab, t - a) / lab <= NotchEps) return false;
            if (V2.Cross(v - b, t - b) / lvb < -NotchEps) return false;
            if (V2.Cross(a - v, t - v) / lav < -NotchEps) return false;
            return true;
        }

        /// <summary>1.6.0 (JR-T-046): how far (m) the deepest kerb chain point lies inside the box ring (0 = none inside).</summary>
        public static double KerbOverlap(IList<V3> ring, IList<List<V3>> chains)
        {
            if (ring == null || ring.Count < 3 || chains == null) return 0;
            var xz = BoxPaintGeometry.ToXZ(ring);
            double worst = 0;
            foreach (var ch in chains)
                if (ch != null)
                    foreach (var p in ch)
                        if (BoxPaintGeometry.Contains(xz, p.XZ)) worst = Math.Max(worst, BoxPaintGeometry.DistanceToBoundary(xz, p.XZ));
            return worst;
        }

        /// <summary>
        /// 1.9.0 (JR-T-064): the smallest plan distance (m) from the box ring to the kerb chains, counting only the chain
        /// stretches the box faces (a chain point inside the ring counts negative). For logs and tests.
        /// </summary>
        public static double KerbDistance(IList<V2> ring, IList<List<V3>> chains)
        {
            if (ring == null || ring.Count < 3 || chains == null) return double.NaN;
            double best = double.MaxValue;
            int n = ring.Count;
            foreach (var ch in chains)
            {
                if (ch == null) continue;
                for (int k = 0; k + 1 < ch.Count; k++)
                {
                    V2 a = ch[k].XZ, b = ch[k + 1].XZ;
                    // ring vertices to the chain segment
                    for (int v = 0; v < n; v++) best = Math.Min(best, BoxPaintGeometry.DistanceToSegment(ring[v], a, b));
                    // chain points to the ring sides
                    double da = BoxPaintGeometry.DistanceToBoundary(ring, a);
                    best = Math.Min(best, BoxPaintGeometry.Contains(ring, a, 0) ? -da : da);
                }
                if (ch.Count > 0)
                {
                    V2 last = ch[ch.Count - 1].XZ;
                    double dl = BoxPaintGeometry.DistanceToBoundary(ring, last);
                    best = Math.Min(best, BoxPaintGeometry.Contains(ring, last, 0) ? -dl : dl);
                }
            }
            return best == double.MaxValue ? double.NaN : best;
        }

        /// <summary>
        /// 1.9.0 (JR-T-064): polyline 'line' offset by d to its LEFT (the box side of a kerb chain), mitre joins (a sharp
        /// outward bend is squared off at 4 d, never nearer than d), local loops removed, then extended by 'extend'
        /// metres past both ends along the end directions. Null when the line has no length.
        /// </summary>
        public static List<V3> InsetChain(IList<V3> line, double d, double extend)
        {
            var p = new List<V3>();
            // 1.10.0 (JR-T-066b): points within InsetMinSegment of the last kept one are dropped (a sub-millimetre segment's
            // direction is float noise; mitring it spiked the clearance line up to 1 m in at end-to-end kerb joins)
            foreach (var v in line) if (p.Count == 0 || V2.Distance(p[p.Count - 1].XZ, v.XZ) > InsetMinSegment) p.Add(v);
            if (p.Count < 2 && line.Count >= 2 && V2.Distance(line[0].XZ, line[line.Count - 1].XZ) > 1e-6) { p.Clear(); p.Add(line[0]); p.Add(line[line.Count - 1]); }
            if (p.Count < 2) return null;
            int m = p.Count;
            var u = new V2[m - 1];
            for (int k = 0; k < m - 1; k++) u[k] = (p[k + 1].XZ - p[k].XZ).Normalized;
            var r = new List<V3>();
            if (d <= 0) r.AddRange(p);
            else
            {
                r.Add(V3.FromXZ(p[0].XZ + u[0].Left * d, p[0].Y));
                for (int k = 1; k < m - 1; k++)
                {
                    V2 a = p[k].XZ + u[k - 1].Left * d, b = p[k].XZ + u[k].Left * d;
                    double cr = V2.Cross(u[k - 1], u[k]);
                    if (Math.Abs(cr) < 1e-9 || !LineHit(a, u[k - 1], b, u[k], out V2 x)) { r.Add(V3.FromXZ(b, p[k].Y)); continue; }
                    if (cr < 0 && V2.Distance(x, p[k].XZ) > 4 * d)
                    {
                        // sharp turn away from the box side: square the join off (both points d clear of the vertex's lines)
                        r.Add(V3.FromXZ(a + u[k - 1] * d, p[k].Y));
                        r.Add(V3.FromXZ(b - u[k] * d, p[k].Y));
                    }
                    else r.Add(V3.FromXZ(x, p[k].Y));
                }
                r.Add(V3.FromXZ(p[m - 1].XZ + u[m - 2].Left * d, p[m - 1].Y));
                RemoveLoops(r);
            }
            if (extend > 0)
            {
                V2 d0 = (r[1].XZ - r[0].XZ).Normalized, d1 = (r[r.Count - 1].XZ - r[r.Count - 2].XZ).Normalized;
                if (d0.Length < 0.5) d0 = u[0];
                if (d1.Length < 0.5) d1 = u[m - 2];
                r.Insert(0, V3.FromXZ(r[0].XZ - d0 * extend, r[0].Y));
                r.Add(V3.FromXZ(r[r.Count - 1].XZ + d1 * extend, r[r.Count - 1].Y));
            }
            return r;
        }

        /// <summary>Cuts out every local loop of a polyline (two non-adjacent segments that cross: the points between go, the crossing point stays).</summary>
        private static void RemoveLoops(List<V3> r)
        {
            bool again = true;
            int guard = 0;
            while (again && guard++ < 200)
            {
                again = false;
                for (int a = 0; a + 1 < r.Count && !again; a++)
                    for (int b = r.Count - 2; b >= a + 2 && !again; b--)
                        if (BoxPaintGeometry.SegmentIntersect(r[a].XZ, r[a + 1].XZ, r[b].XZ, r[b + 1].XZ, out double t, out _) && t > 1e-9)
                        {
                            V2 x = r[a].XZ + (r[a + 1].XZ - r[a].XZ) * t;
                            double y = r[a].Y + (r[a + 1].Y - r[a].Y) * t;
                            r.RemoveRange(a + 1, b - a);
                            r.Insert(a + 1, V3.FromXZ(x, y));
                            again = true;
                        }
            }
        }

        /// <summary>
        /// 1.9.0: the allowed area: for each mouth (ring order) its base line (shift 0) from where it meets the previous
        /// inset chain to where it meets its own, then its own inset chain up to the next mouth's base line. CCW.
        /// </summary>
        private static List<V2> AllowedArea(Ctx ctx, out string why)
        {
            why = null;
            int n = ctx.M.Count;
            var tx = new double[n];
            var te = new double[n];
            for (int i = 0; i < n; i++)
            {
                int p = (i + n - 1) % n;
                te[i] = FirstHit(ctx.C[p], ctx.Mid[i], ctx.Dir[i], true, out bool he);
                tx[i] = FirstHit(ctx.C[i], ctx.Mid[i], ctx.Dir[i], false, out bool hx);
                if (!he || !hx)
                {
                    why = $"{Name(ctx.M, i)}: its line does not meet the {(he ? "next" : "previous")} kerb";
                    return null;
                }
            }
            var poly = new List<V2>();
            for (int i = 0; i < n; i++)
            {
                int q = (i + 1) % n;
                var c = ctx.C[i];
                double a = tx[i], b = te[q];
                poly.Add(c.At(a).XZ);
                if (b > a)
                    for (int k = 0; k < c.P.Count; k++) if (c.S[k] > a + 1e-6 && c.S[k] < b - 1e-6) poly.Add(c.P[k].XZ);
                poly.Add(c.At(Math.Max(a, b)).XZ);
            }
            var clean = new List<V2>();
            foreach (var v in poly) if (clean.Count == 0 || V2.Distance(clean[clean.Count - 1], v) > 1e-6) clean.Add(v);
            while (clean.Count > 1 && V2.Distance(clean[0], clean[clean.Count - 1]) <= 1e-6) clean.RemoveAt(clean.Count - 1);
            if (clean.Count < 3) { why = "fewer than 3 points"; return null; }
            if (BoxPaintGeometry.SignedArea(clean) < 0) clean.Reverse();
            return clean;
        }

        /// <summary>
        /// 1.9.0 (owner point 5): the box ring lies inside the allowed area: every point of every side (sampled every
        /// 5 cm, plus the vertices) inside or on it (FitTolerance), and no allowed-area vertex inside the ring. 'over' /
        /// 'where': the worst miss.
        /// </summary>
        public static bool FootprintInside(IList<V2> ring, IList<V2> allowed, out double over, out V2 where)
        {
            over = 0;
            where = default;
            if (ring == null || allowed == null || ring.Count < 3 || allowed.Count < 3) { over = double.PositiveInfinity; return false; }
            int n = ring.Count;
            for (int i = 0; i < n; i++)
            {
                V2 a = ring[i], b = ring[(i + 1) % n];
                int steps = Math.Max(1, (int)Math.Ceiling(V2.Distance(a, b) / 0.05));
                for (int s = 0; s < steps; s++)
                {
                    V2 p = a + (b - a) * (s / (double)steps);
                    if (BoxPaintGeometry.Contains(allowed, p, FitTolerance)) continue;
                    double d = BoxPaintGeometry.DistanceToBoundary(allowed, p);
                    if (d > over) { over = d; where = p; }
                }
            }
            foreach (var v in allowed)
                if (BoxPaintGeometry.Contains(ring, v, 0) && BoxPaintGeometry.DistanceToBoundary(ring, v) > FitTolerance)
                {
                    double d = BoxPaintGeometry.DistanceToBoundary(ring, v);
                    if (d > over) { over = d; where = v; }
                }
            return over <= 0;
        }

        /// <summary>
        /// The mouth shifts by the rule (priority road: only yielding arms move; fallback: every arm). The priority-road
        /// shape is kept whenever it clears (no corner fails, no conflict point outside); otherwise every arm may move.
        /// </summary>
        private static double[] Shifts(Ctx ctx, bool equal, out double cost, out BoxShapeRule rule)
        {
            int n = ctx.M.Count;
            var all = new bool[n];
            for (int i = 0; i < n; i++) all[i] = true;
            if (equal)
            {
                rule = BoxShapeRule.FallbackEqual;
                return Search(ctx, all, out cost);
            }
            var movable = new bool[n];
            for (int i = 0; i < n; i++) movable[i] = ctx.M[i].Yielding;
            double[] shift = Search(ctx, movable, out cost);
            if (cost < PenaltyEdge) { rule = BoxShapeRule.PriorityRoad; return shift; }
            double[] shiftAll = Search(ctx, all, out double costAll);
            rule = BoxShapeRule.FallbackCannotClear;
            cost = costAll;
            return shiftAll;
        }

        /// <summary>Test / diagnostics hook (null in the game).</summary>
        public static Action<string> Trace;

        /// <summary>0.4.7 (G5): straight cuts at curved kerbs on (the game always). 1.9.0: off = a corner whose kerb curves between its mouths cannot be drawn (tests only).</summary>
        public static bool ChamferCorners = true;

        private static string Name(IList<BoxMouth> m, int i) => string.IsNullOrEmpty(m[i].Name) ? $"mouth {i + 1}" : m[i].Name;

        private static double Cap(Ctx ctx, int i) => Math.Max(0, ctx.M[i].MaxShift);

        /// <summary>0.4.8 (JR-T-014b): the smallest shift of mouth i (BoxMouth.MinShift, 0 unless a marking lies past its kerb lines).</summary>
        private static double Lo(Ctx ctx, int i) => Math.Max(0, ctx.M[i].MinShift);

        /// <summary>1.9.0: what sliding mouth i by s costs: the area it gives up (s x width; squared mode s^2 x width), plus conflict points left outside.</summary>
        private static double NodeCost(Ctx ctx, int i, double s) => (ctx.Squared ? s * s : s) * ctx.Width[i] + MouthPenalty(ctx, i, s);

        /// <summary>Exact cyclic DP over the shift grid, then per-arm local refinement. Returns shifts; cost = total penalty + slide area + corner costs.</summary>
        private static double[] Search(Ctx ctx, bool[] movable, out double cost)
        {
            int n = ctx.M.Count;
            var grid = new double[n][];
            for (int i = 0; i < n; i++)
            {
                double lo0 = Lo(ctx, i);
                if (!movable[i] || Cap(ctx, i) <= lo0 + 1e-9) { grid[i] = new[] { lo0 }; continue; }
                double step = Math.Max(GridStep, (Cap(ctx, i) - lo0) / (MaxGrid - 1));
                var g = new List<double>();
                for (double s = lo0; s < Cap(ctx, i) - 1e-9; s += step) g.Add(s);
                g.Add(Cap(ctx, i));
                grid[i] = g.ToArray();
            }
            var node = new double[n][];
            for (int i = 0; i < n; i++)
            {
                node[i] = new double[grid[i].Length];
                for (int a = 0; a < grid[i].Length; a++) node[i][a] = NodeCost(ctx, i, grid[i][a]);
            }
            var corner = new double[n][,];
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                corner[i] = new double[grid[i].Length, grid[j].Length];
                for (int a = 0; a < grid[i].Length; a++)
                    for (int b = 0; b < grid[j].Length; b++) corner[i][a, b] = CornerPenalty(ctx, i, grid[i][a], grid[j][b]);
            }
            double best = double.MaxValue;
            int[] bestPick = null;
            for (int a0 = 0; a0 < grid[0].Length; a0++)
            {
                var dp = new double[n][];
                var from = new int[n][];
                dp[0] = new double[grid[0].Length];
                for (int a = 0; a < dp[0].Length; a++) dp[0][a] = a == a0 ? node[0][a0] : double.MaxValue;
                for (int i = 1; i < n; i++)
                {
                    dp[i] = new double[grid[i].Length];
                    from[i] = new int[grid[i].Length];
                    for (int b = 0; b < grid[i].Length; b++)
                    {
                        double m = double.MaxValue;
                        int arg = -1;
                        for (int a = 0; a < grid[i - 1].Length; a++)
                        {
                            if (dp[i - 1][a] == double.MaxValue) continue;
                            double v = dp[i - 1][a] + corner[i - 1][a, b];
                            if (v < m) { m = v; arg = a; }
                        }
                        dp[i][b] = m == double.MaxValue ? m : m + node[i][b];
                        from[i][b] = arg;
                    }
                }
                for (int b = 0; b < grid[n - 1].Length; b++)
                {
                    if (dp[n - 1][b] == double.MaxValue) continue;
                    double total = dp[n - 1][b] + corner[n - 1][b, a0];
                    if (total < best - 1e-9)
                    {
                        best = total;
                        bestPick = new int[n];
                        bestPick[n - 1] = b;
                        for (int i = n - 1; i >= 1; i--) bestPick[i - 1] = i - 1 == 0 ? a0 : from[i][bestPick[i]];
                    }
                }
            }
            var shift = new double[n];
            for (int i = 0; i < n; i++) shift[i] = grid[i][bestPick[i]];
            // refinement: each moved arm to the best shift between its grid neighbours, holding the others (smaller shift on a tie)
            for (int i = 0; i < n; i++)
            {
                if (shift[i] <= Lo(ctx, i) + 1e-9 || grid[i].Length < 2) continue;
                int p = (i + n - 1) % n, q = (i + 1) % n;
                double Total(double s) => NodeCost(ctx, i, s) + CornerPenalty(ctx, p, shift[p], s) + CornerPenalty(ctx, i, s, shift[q]);
                int k = Array.IndexOf(grid[i], shift[i]);
                double lo = k > 0 ? grid[i][k - 1] : Lo(ctx, i), hi = k >= 0 && k + 1 < grid[i].Length ? grid[i][k + 1] : shift[i];
                double bestS = shift[i], bestT = Total(shift[i]);
                int steps = 2 * RefineSteps;
                for (int it = 0; it <= steps; it++)
                {
                    double s = lo + (hi - lo) * it / steps;
                    double t = Total(s);
                    if (t < bestT - 1e-9 || (Math.Abs(t - bestT) <= 1e-9 && s < bestS)) { bestT = t; bestS = s; }
                }
                shift[i] = bestS;
            }
            cost = 0;
            for (int i = 0; i < n; i++) cost += NodeCost(ctx, i, shift[i]) + CornerPenalty(ctx, i, shift[i], shift[(i + 1) % n]);
            return shift;
        }

        private static double MouthPenalty(Ctx ctx, int i, double s)
        {
            double pen = 0;
            foreach (var c in ctx.Conflicts) if (V2.Dot(c - ctx.Mid[i], ctx.M[i].Inward) < s - 1e-6) pen += PenaltyConflict;
            return pen;
        }

        /// <summary>Where mouth i's slid line meets chain i (from its start); the chain length when it never does.</summary>
        private static double ExitParam(Ctx ctx, int i, double s) => FirstHit(ctx.C[i], ctx.Mid[i] + ctx.M[i].Inward * s, ctx.Dir[i], false);

        /// <summary>Where mouth i's slid line meets chain i-1 (searched from that chain's end); 0 when it never does.</summary>
        private static double EntryParam(Ctx ctx, int i, double s)
        {
            int n = ctx.M.Count;
            return FirstHit(ctx.C[(i + n - 1) % n], ctx.Mid[i] + ctx.M[i].Inward * s, ctx.Dir[i], true);
        }

        private static double FirstHit(Chain c, V2 o, V2 d, bool fromEnd) => FirstHit(c, o, d, fromEnd, out _);

        /// <summary>1.6.0 (JR-T-046): as FirstHit; hit = false when the line never meets the chain (the chain length / 0 is then returned, as before).</summary>
        private static double FirstHit(Chain c, V2 o, V2 d, bool fromEnd, out bool hit)
        {
            hit = true;
            int m = c.P.Count;
            double Side(int k) => V2.Cross(d, c.P[k].XZ - o);
            if (!fromEnd)
            {
                double s0 = Side(0);
                if (Math.Abs(s0) < 1e-9) return 0;
                for (int k = 1; k < m; k++)
                {
                    double s1 = Side(k);
                    if (Math.Abs(s1) < 1e-9 || (s0 < 0) != (s1 < 0))
                    {
                        double t = Math.Abs(s1) < 1e-9 ? 1 : s0 / (s0 - s1);
                        return c.S[k - 1] + (c.S[k] - c.S[k - 1]) * t;
                    }
                    s0 = s1;
                }
                hit = false;
                return c.Length;
            }
            else
            {
                double s0 = Side(m - 1);
                if (Math.Abs(s0) < 1e-9) return c.Length;
                for (int k = m - 2; k >= 0; k--)
                {
                    double s1 = Side(k);
                    if (Math.Abs(s1) < 1e-9 || (s0 < 0) != (s1 < 0))
                    {
                        double t = Math.Abs(s1) < 1e-9 ? 1 : s0 / (s0 - s1);
                        return c.S[k + 1] - (c.S[k + 1] - c.S[k]) * t;
                    }
                    s0 = s1;
                }
                hit = false;
                return 0;
            }
        }

        /// <summary>Cost of corner i (mouth i at shift si, mouth i+1 at sj): VertexCost per vertex + the area it cuts off, or a penalty.</summary>
        private static double CornerPenalty(Ctx ctx, int i, double si, double sj) => Corner(ctx, i, si, sj).Penalty;

        /// <summary>1.10.0 (JR-T-066b): how far (m, past the clearance) a clearance cut is drawn, so float noise never puts it a hair inside.</summary>
        public const double CutMargin = 1e-3;

        /// <summary>
        /// 1.10.0 (JR-T-066b): the straight cut across a corner whose mouth lines meet at x inside the kerb clearance line.
        /// The cut is square to the nearest kerb point's direction (a fillet's bisector) and lies Keep (+ CutMargin) off that
        /// point (or, when that cut crosses neither mouth line, square to the corner's bisector); while any kerb comes nearer the cut than Keep, the cut moves in by the shortfall (same direction). Its ends
        /// a and b lie on the two mouth lines between each mouth's middle and x (each mouth keeps its own half: 0.4.7), and
        /// inside the allowed area. False when no such cut exists (nothing sensible is left). back: how far the cut lies in
        /// from x; area: the triangle cut off; lost: conflict points in it.
        /// </summary>
        private static bool ClearanceCut(Ctx ctx, V2 oi, V2 oj, V2 x, out V2 a, out V2 b, out double back, out double area, out int lost)
        {
            a = b = x;
            back = area = 0;
            lost = 0;
            double d0 = NearestKerb(ctx.Kerb, x, out V2 k, out V2 nrm);
            if (double.IsNaN(d0)) return false;
            if (CutAlong(ctx, oi, oj, x, nrm, V2.Dot(k, nrm) + ctx.Keep + CutMargin, out a, out b, out back, out area, out lost)) return true;
            // the nearest kerb piece faces sideways (a kerb nose beside the corner: its normal runs along the mouth lines, so a
            // cut square to it crosses neither): cut square to the corner's bisector instead, moved in until clear
            V2 bis = (oi - x).Normalized + (oj - x).Normalized;
            if (bis.Length < 1e-6) return false;
            bis = bis.Normalized;
            return CutAlong(ctx, oi, oj, x, bis, V2.Dot(x, bis) + Math.Max(0, ctx.Keep - d0) + CutMargin, out a, out b, out back, out area, out lost);
        }

        // the cut dot(p, nrm) = off between the two mouth segments, moved in (along nrm) by the shortfall until every kerb is
        // Keep clear of it; false when it leaves a mouth segment or the allowed area first
        private static bool CutAlong(Ctx ctx, V2 oi, V2 oj, V2 x, V2 nrm, double off, out V2 a, out V2 b, out double back, out double area, out int lost)
        {
            a = b = x;
            back = area = 0;
            lost = 0;
            for (int it = 0; it < 32; it++)
            {
                if (!CutEnd(oi, x, nrm, off, out a) || !CutEnd(oj, x, nrm, off, out b)) return false;
                double d = SegmentKerbDistance(ctx.Kerb, a, b);
                if (d >= ctx.Keep - FitTolerance)
                {
                    if (!BoxPaintGeometry.Contains(ctx.Allowed, a, 1e-3) || !BoxPaintGeometry.Contains(ctx.Allowed, b, 1e-3)) return false;
                    back = off - V2.Dot(x, nrm);
                    var tri = new List<V2> { a, x, b };
                    area = Math.Abs(BoxPaintGeometry.SignedArea(tri));
                    if (ctx.Conflicts != null)
                        foreach (var cp in ctx.Conflicts)
                            if (V2.Dot(cp, nrm) < off - 1e-3 && BoxPaintGeometry.Contains(tri, cp, 0)) lost++;
                    return true;
                }
                off += ctx.Keep - d + CutMargin;
            }
            return false;
        }

        // the point on segment o..x where dot(p, nrm) = off (false when the line does not cross it there)
        private static bool CutEnd(V2 o, V2 x, V2 nrm, double off, out V2 p)
        {
            p = o;
            double den = V2.Dot(x - o, nrm);
            if (Math.Abs(den) < 1e-9) return false;
            double t = (off - V2.Dot(o, nrm)) / den;
            if (t < -1e-9 || t > 1 + 1e-9) return false;
            p = o + (x - o) * t;
            return true;
        }

        /// <summary>
        /// 1.10.0 (JR-T-066b): distance (m) from p to the nearest kerb line point k, and the cut normal there: from k
        /// towards p when p lies on the box side (left) of that kerb piece, else the piece's box-side normal. NaN when there is no kerb.
        /// </summary>
        private static double NearestKerb(IList<List<V3>> kerb, V2 p, out V2 k, out V2 nrm)
        {
            k = p;
            nrm = new V2(0, 0);
            double best = double.MaxValue;
            V2 segLeft = new V2(0, 0);
            if (kerb != null)
                foreach (var line in kerb)
                {
                    if (line == null) continue;
                    for (int q = 0; q + 1 < line.Count; q++)
                    {
                        V2 a = line[q].XZ, b = line[q + 1].XZ, ab = b - a;
                        double l2 = V2.Dot(ab, ab);
                        if (l2 < 1e-12) continue;
                        double t = Math.Max(0, Math.Min(1, V2.Dot(p - a, ab) / l2));
                        V2 c = a + ab * t;
                        double d = V2.Distance(p, c);
                        if (d < best) { best = d; k = c; segLeft = ab.Normalized.Left; }
                    }
                }
            if (best == double.MaxValue) return double.NaN;
            V2 kp = p - k;
            nrm = kp.Length > 1e-6 && V2.Dot(kp, segLeft) > 0 ? kp.Normalized : segLeft;
            return best;
        }

        // smallest distance (m) between segment a-b and the kerb lines (0 where they cross)
        private static double SegmentKerbDistance(IList<List<V3>> kerb, V2 a, V2 b)
        {
            double best = double.MaxValue;
            foreach (var line in kerb)
            {
                if (line == null) continue;
                for (int q = 0; q + 1 < line.Count; q++)
                {
                    V2 p = line[q].XZ, r = line[q + 1].XZ;
                    if (BoxPaintGeometry.SegmentIntersect(a, b, p, r, out _, out _)) return 0;
                    best = Math.Min(best, Math.Min(BoxPaintGeometry.DistanceToSegment(p, a, b), BoxPaintGeometry.DistanceToSegment(r, a, b)));
                    best = Math.Min(best, Math.Min(BoxPaintGeometry.DistanceToSegment(a, p, r), BoxPaintGeometry.DistanceToSegment(b, p, r)));
                }
            }
            return best;
        }

        /// <summary>1.9.0 (JR-T-064): how corner i is drawn for given shifts: closed (the mouth lines meet) or a kerb-following path.</summary>
        private struct CornerShape
        {
            public bool Closed;
            /// <summary>Closed: one point (where the mouth lines meet). Open: the end on mouth i's line, the vertices along the kerb, the end on mouth i+1's line.</summary>
            public List<V3> Path;
            public int Bends, Cuts;
            public double CutDepth, CutArea, Penalty;
            /// <summary>Why the corner cannot be drawn (null when it can).</summary>
            public string Why;
            /// <summary>1.10.0 (JR-T-066b): the corner is a straight cut along the kerb clearance line (Path = the two cut ends).</summary>
            public bool ClearanceCut;
            /// <summary>1.10.0: how far (m) the cut lies in from where the mouth lines meet.</summary>
            public double CutBack;
        }

        /// <summary>
        /// 1.9.0 (JR-T-064, owner points 2 and 3): corner i for given shifts. Each mouth line ends where it meets the
        /// inset kerb (the allowed-area edge). When the two lines meet before reaching it (or a line passes the whole
        /// corner), the corner is CLOSED where they meet, valid only when that point is inside the inset kerb. Otherwise
        /// the side between them FOLLOWS the inset kerb (KerbPieces): a straight run along its line, a bend with one
        /// piece per run meeting at the bend, a curved fillet with one straight cut tangent to it. Cost: VertexCost per
        /// vertex plus the area cut off between the side and the inset kerb; PenaltyEdge when the side cannot be drawn
        /// inside the allowed area or keeps less than the margin from a marking; PenaltyConflict per conflict point left
        /// outside.
        /// </summary>
        private static CornerShape Corner(Ctx ctx, int i, double si, double sj)
        {
            int n = ctx.M.Count, j = (i + 1) % n;
            var c = ctx.C[i];
            var r = new CornerShape();
            V2 oi = ctx.Mid[i] + ctx.M[i].Inward * si, oj = ctx.Mid[j] + ctx.M[j].Inward * sj;
            V2 di = ctx.Dir[i], dj = ctx.Dir[j];
            double ta = FirstHit(c, oi, di, false, out bool hitI);
            double tb = FirstHit(c, oj, dj, true, out bool hitJ);
            if (!hitI || !hitJ || ta >= tb - 1e-6)
            {
                r.Closed = true;
                bool met = LineHit(oi, di, oj, dj, out V2 x);
                double y = hitI ? c.At(ta).Y : hitJ ? c.At(tb).Y : c.P[0].Y;
                if (met && NoKerbInside(c, oi, ctx.M[i].Inward, oj, ctx.M[j].Inward)
                    && (!hitI || V2.Dot(x - oi, di) <= V2.Dot(c.At(ta).XZ - oi, di) + FitTolerance)
                    && (!hitJ || V2.Dot(x - oj, dj) >= V2.Dot(c.At(tb).XZ - oj, dj) - FitTolerance)
                    && BoxPaintGeometry.Contains(ctx.Allowed, x, FitTolerance)
                    && NearestKerb(ctx.Kerb, x, out _, out _) >= ctx.Keep - FitTolerance)
                {
                    r.Path = new List<V3> { V3.FromXZ(x, y) };
                    r.Penalty = VertexCost;
                    return r;
                }
                // 1.10.0 (JR-T-066b, owner 28 Nov 2026: tight 4-way signalised junctions lost their box since 1.9.0; 1.8.0
                // boxed them). Owner rule (owner, 28 Nov 2026): where a corner's mouth lines meet inside the kerb clearance
                // line, the corner is cut straight along the clearance line (a convex chamfer: two straight sides, no notch)
                // and the footprint pulled in to keep the clearance, instead of no box. "No box" only when nothing sensible
                // is left. One corner logic with the JR-T-066r seam work: the kerb the cut keeps clear of is the same whole
                // kerb (seams met, snapped or bridged straight over a footway step) the final check measures.
                if (met && ClearanceCut(ctx, oi, oj, x, out V2 ca, out V2 cb, out double back, out double cutArea, out int lost))
                {
                    r.Closed = false;
                    r.ClearanceCut = true;
                    r.CutBack = back;
                    r.Path = new List<V3> { V3.FromXZ(ca, y), V3.FromXZ(cb, y) };
                    r.CutArea = cutArea;
                    r.Penalty = 2 * VertexCost + cutArea + PenaltyConflict * lost;
                    return r;
                }
                r.Penalty = PenaltyEdge;
                r.Why = met ? "the mouth lines meet inside the kerb clearance line and no straight cut along it is left"
                    : "the mouth lines do not meet inside the kerb clearance line";
                return r;
            }
            // the inset kerb between the two mouth ends
            var kerb = new List<V3> { c.At(ta) };
            for (int k = 0; k < c.P.Count; k++) if (c.S[k] > ta + 1e-6 && c.S[k] < tb - 1e-6) kerb.Add(c.P[k]);
            kerb.Add(c.At(tb));
            // the end segments next to a fillet are taken into its cut, or kept as their own runs: whichever corner is cheaper
            CornerShape best = FollowKerb(ctx, c, oi, di, oj, dj, kerb, true);
            CornerShape keep = FollowKerb(ctx, c, oi, di, oj, dj, kerb, false);
            return keep.Penalty < best.Penalty ? keep : best;
        }

        /// <summary>1.9.0: corner side along the inset kerb between the two mouth ends (KerbPieces; absorbEnds: see there).</summary>
        private static CornerShape FollowKerb(Ctx ctx, Chain c, V2 oi, V2 di, V2 oj, V2 dj, List<V3> kerb, bool absorbEnds)
        {
            var r = new CornerShape();
            var lines = KerbPieces(kerb, absorbEnds, out r.Bends, out r.Cuts, out r.CutDepth, out var joints);
            if (lines == null) { r.Penalty = PenaltyEdge; r.Why = "the kerb between the mouths has no length"; return r; }
            if (r.Cuts > 0 && !ChamferCorners) { r.Penalty = PenaltyEdge; r.Why = "straight cuts at curved kerbs are off"; return r; }
            var path = new List<V3>();
            if (!LineHit(oi, di, lines[0].O, lines[0].D, out V2 pc)) { r.Penalty = PenaltyEdge; r.Why = "the kerb runs along a mouth line"; return r; }
            if (!LineHit(oj, dj, lines[lines.Count - 1].O, lines[lines.Count - 1].D, out V2 qc)) { r.Penalty = PenaltyEdge; r.Why = "the kerb runs along a mouth line"; return r; }
            // the mouth ends stay on their own half of the mouth (0.4.7 rule: two corners of one narrow mouth never overlap) and inside the inset kerb
            if (V2.Dot(pc - oi, di) < -FitTolerance || V2.Dot(pc - oi, di) > V2.Dot(kerb[0].XZ - oi, di) + FitTolerance
                || V2.Dot(qc - oj, dj) > FitTolerance || V2.Dot(qc - oj, dj) < V2.Dot(kerb[kerb.Count - 1].XZ - oj, dj) - FitTolerance)
            {
                r.Penalty = PenaltyEdge;
                r.Why = "following the kerb would take more than half of a mouth side";
                return r;
            }
            path.Add(V3.FromXZ(pc, kerb[0].Y));
            for (int k = 0; k + 1 < lines.Count; k++)
            {
                if (!LineHit(lines[k].O, lines[k].D, lines[k + 1].O, lines[k + 1].D, out V2 v)) { r.Penalty = PenaltyEdge; r.Why = "two kerb pieces do not meet"; return r; }
                path.Add(V3.FromXZ(v, kerb[joints[k]].Y));
            }
            path.Add(V3.FromXZ(qc, kerb[kerb.Count - 1].Y));
            // every piece runs the way its kerb runs (two kerb lines that meet far off would fold the side back on itself:
            // city scan 117811 at C 0.25, a spike between two short pieces of a corner kerb as the game draws it)
            for (int k = 0; k + 1 < path.Count; k++)
                if (V2.Dot(path[k + 1].XZ - path[k].XZ, lines[k].D) < -FitTolerance)
                { r.Penalty = PenaltyEdge; r.Why = "two kerb pieces meet behind each other (the side would fold back)"; return r; }
            // inside the allowed area: every vertex inside, no side crossing the inset kerb
            foreach (var v in path)
                if (!BoxPaintGeometry.Contains(ctx.Allowed, v.XZ, FitTolerance)) { r.Penalty = PenaltyEdge; r.Why = "a kerb piece meets the next one outside the kerb clearance line"; return r; }
            for (int k = 0; k + 1 < path.Count; k++)
            {
                V2 a = path[k].XZ, b = path[k + 1].XZ;
                for (int q = 0; q + 1 < c.P.Count; q++)
                    if (BoxPaintGeometry.SegmentIntersect(a, b, c.P[q].XZ, c.P[q + 1].XZ, out double t, out double u) && t > 1e-6 && t < 1 - 1e-6 && u > 1e-6 && u < 1 - 1e-6
                        && CrossesProperly(a, b, c.P[q].XZ, c.P[q + 1].XZ))
                    { r.Penalty = PenaltyEdge; r.Why = "a side would cross the kerb clearance line"; return r; }
                foreach (var kl in ctx.Kerb)
                    for (int q = 0; q + 1 < kl.Count; q++)
                        if (SegmentDistance(a, b, kl[q].XZ, kl[q + 1].XZ) < ctx.Keep - FitTolerance)
                        { r.Penalty = PenaltyEdge; r.Why = "a side would come nearer a kerb than the clearance"; return r; }
                foreach (var m in ctx.Markings)
                    if (SegmentToStrip(a, b, m) < ctx.Margin - 1e-3) { r.Penalty = PenaltyEdge; r.Why = "a side would come within the marking margin"; return r; }
            }
            // the area cut off between the side and the inset kerb, and conflict points in it
            var cut = new List<V2>();
            foreach (var v in path) cut.Add(v.XZ);
            for (int k = kerb.Count - 1; k >= 0; k--) cut.Add(kerb[k].XZ);
            r.CutArea = Math.Abs(BoxPaintGeometry.SignedArea(cut));
            double conflictPen = 0;
            foreach (var cp in ctx.Conflicts)
                if (BoxPaintGeometry.Contains(cut, cp, 0) && BoxPaintGeometry.DistanceToBoundary(cut, cp) > 1e-6) conflictPen += PenaltyConflict;
            r.Path = path;
            r.Penalty = conflictPen + VertexCost * path.Count + r.CutArea;
            return r;
        }

        /// <summary>1.9.0: the plan distance between segments ab and cd (0 when they cross).</summary>
        private static double SegmentDistance(V2 a, V2 b, V2 c, V2 d)
        {
            if (BoxPaintGeometry.SegmentIntersect(a, b, c, d, out _, out _)) return 0;
            return Math.Min(Math.Min(BoxPaintGeometry.DistanceToSegment(a, c, d), BoxPaintGeometry.DistanceToSegment(b, c, d)),
                Math.Min(BoxPaintGeometry.DistanceToSegment(c, a, b), BoxPaintGeometry.DistanceToSegment(d, a, b)));
        }

        /// <summary>True when segments ab and cd cross (each one's ends strictly on both sides of the other's line).</summary>
        private static bool CrossesProperly(V2 a, V2 b, V2 c, V2 d)
        {
            double s1 = V2.Cross(b - a, c - a), s2 = V2.Cross(b - a, d - a), s3 = V2.Cross(d - c, a - c), s4 = V2.Cross(d - c, b - c);
            return ((s1 > FitTolerance && s2 < -FitTolerance) || (s1 < -FitTolerance && s2 > FitTolerance))
                && ((s3 > FitTolerance && s4 < -FitTolerance) || (s3 < -FitTolerance && s4 > FitTolerance));
        }

        /// <summary>
        /// 1.9.0 (JR-T-064, owner point 3): the straight pieces a box side takes along a kerb polyline (box on its left).
        /// The kerb's turn at each point marks bends (over BendAngle); one bend between straight stretches is a KINK (each
        /// run keeps its own line, the lines meet at the bend: no chord across it); two or more bends in a row turning the
        /// same way are a CURVE: one that bulges into the box (a corner fillet) is replaced by one straight line parallel to
        /// its chord and moved onto the box side until no curve point lies in front of it (one straight cut tangent to it,
        /// never a chord); one that bends away (the game's short smooth bend at a kink) takes chords split at its farthest
        /// point while one lies more than BendSag off (one piece per run meeting at the bend, no chord across it). Every line is moved onto the box side past its own points
        /// (a slightly curved run stays behind its line). Consecutive lines that turn less than BendAngle are merged.
        /// joints[k]: the kerb point where piece k meets piece k+1. Null when the kerb has no length.
        /// </summary>
        private static List<(V2 O, V2 D)> KerbPieces(List<V3> kerb, bool absorbEnds, out int bends, out int cuts, out double cutDepth, out List<int> joints)
        {
            bends = cuts = 0;
            cutDepth = 0;
            joints = new List<int>();
            var k2 = new List<V2>();
            var src = new List<int>();
            for (int k = 0; k < kerb.Count; k++)
                if (k2.Count == 0 || V2.Distance(k2[k2.Count - 1], kerb[k].XZ) > 1e-4) { k2.Add(kerb[k].XZ); src.Add(k); }
            // Inward-only clean-up first: a point where the kerb turns AWAY from the box (left turn: an outward corner of the
            // allowed area) within DipTolerance of its neighbours' chord is dropped, least deviation first. That removes
            // join glitches of two kerbs joined end to end and turns a kerb bulging away from the box into chords at most
            // DipTolerance off it; the chord lies on the box side, so this only moves the side inward (owner point 4).
            bool dropped = true;
            while (dropped && k2.Count > 2)
            {
                dropped = false;
                int best = -1;
                double bestDev = DipTolerance;
                for (int k = 1; k + 1 < k2.Count; k++)
                {
                    V2 a = k2[k] - k2[k - 1], b = k2[k + 1] - k2[k];
                    if (V2.Cross(a, b) <= 0) continue;
                    V2 e = k2[k + 1] - k2[k - 1];
                    double len = e.Length;
                    double dev = len < 1e-9 ? 0 : Math.Abs(V2.Cross(e, k2[k] - k2[k - 1])) / len;
                    if (dev <= bestDev) { bestDev = dev; best = k; }
                }
                if (best > 0) { k2.RemoveAt(best); src.RemoveAt(best); dropped = true; }
            }
            int m = k2.Count;
            if (m < 2) return null;
            var turn = new double[m];
            for (int k = 1; k < m - 1; k++)
            {
                V2 a = k2[k] - k2[k - 1], b = k2[k + 1] - k2[k];
                turn[k] = Math.Atan2(V2.Cross(a, b), V2.Dot(a, b));
            }
            // pieces as index ranges [s, e] with a kind: 0 run, 1 curve
            var pieces = new List<(int S, int E, bool Curve)>();
            int start = 0, idx = 1;
            while (idx <= m - 2)
            {
                if (Math.Abs(turn[idx]) <= BendAngle) { idx++; continue; }
                int g = idx, sign = Math.Sign(turn[idx]);
                // 1.9.1 (JR-T-066c F1): one quiet point (turn within BendAngle, either way) between two bends of the same
                // sign stays inside the curve. A seam where two arms' kerbs meet (met, or snapped within SeamSnap) leaves a
                // point whose turn is noise; it split one fillet into two curves (one more vertex), and the solver then
                // flipped to a very different box (node 226015: 206 -> 135 m2 for a 2 cm seam gap).
                while (true)
                {
                    if (g + 1 <= m - 2 && Math.Abs(turn[g + 1]) > BendAngle && Math.Sign(turn[g + 1]) == sign) { g++; continue; }
                    if (g + 2 <= m - 2 && Math.Abs(turn[g + 1]) <= BendAngle && Math.Abs(turn[g + 2]) > BendAngle && Math.Sign(turn[g + 2]) == sign) { g += 2; continue; }
                    break;
                }
                if (g == idx)
                {
                    pieces.Add((start, idx, false));
                    start = idx;
                }
                else if (sign > 0)
                {
                    // a bend AWAY from the box: chords on the inset kerb (inside it, as the allowed area bulges out here),
                    // split at the farthest kerb point while one lies more than BendSag off: never one chord across a kink
                    // (from the start of the run before it, and to the last point when only one segment is left after it:
                    // a straight stretch stays one piece when the split lands at its end)
                    void Split(int s0, int e0)
                    {
                        int far = -1;
                        double dev = BendSag;
                        V2 e = (k2[e0] - k2[s0]).Normalized;
                        for (int q = s0 + 1; q < e0; q++)
                        {
                            double dq = Math.Abs(V2.Cross(e, k2[q] - k2[s0]));
                            if (dq > dev) { dev = dq; far = q; }
                        }
                        if (far < 0) { pieces.Add((s0, e0, false)); return; }
                        Split(s0, far);
                        Split(far, e0);
                    }
                    int end = g + 1 == m - 1 ? m - 1 : g;
                    Split(start, end);
                    start = end;
                }
                else
                {
                    if (idx > start) pieces.Add((start, idx, false));
                    pieces.Add((idx, g, true));
                    start = g;
                }
                idx = g + 1;
            }
            if (m - 1 > start) pieces.Add((start, m - 1, false));
            // a curve that reaches the first / last interior point takes the end segment too: one segment between a mouth
            // and a curve is the curve's own end, not a straight kerb run (an exit box on a bend: one cut per side, not three)
            if (absorbEnds && pieces.Count > 1 && pieces[0].S == 0 && pieces[0].E == 1 && !pieces[0].Curve && pieces[1].Curve)
            {
                pieces[1] = (0, pieces[1].E, true);
                pieces.RemoveAt(0);
            }
            int last = pieces.Count - 1;
            if (absorbEnds && last > 0 && pieces[last].S == m - 2 && pieces[last].E == m - 1 && !pieces[last].Curve && pieces[last - 1].Curve)
            {
                pieces[last - 1] = (pieces[last - 1].S, m - 1, true);
                pieces.RemoveAt(last);
            }
            // merge pieces whose lines turn less than BendAngle (or that have no length)
            List<(V2 O, V2 D, double Push)> Lines()
            {
                var l = new List<(V2, V2, double)>();
                foreach (var pc in pieces)
                {
                    V2 d = (k2[pc.E] - k2[pc.S]).Normalized;
                    double push = 0;
                    for (int k = pc.S; k <= pc.E; k++) push = Math.Max(push, V2.Cross(d, k2[k] - k2[pc.S]));
                    l.Add((k2[pc.S] + d.Left * push, d, push));
                }
                return l;
            }
            bool merged = true;
            while (merged && pieces.Count > 1)
            {
                merged = false;
                for (int k = 0; k + 1 < pieces.Count; k++)
                {
                    V2 d1 = (k2[pieces[k].E] - k2[pieces[k].S]).Normalized, d2 = (k2[pieces[k + 1].E] - k2[pieces[k + 1].S]).Normalized;
                    bool empty1 = V2.Distance(k2[pieces[k].E], k2[pieces[k].S]) < 1e-3, empty2 = V2.Distance(k2[pieces[k + 1].E], k2[pieces[k + 1].S]) < 1e-3;
                    if (empty1 || empty2 || Math.Abs(Math.Atan2(V2.Cross(d1, d2), V2.Dot(d1, d2))) <= BendAngle)
                    {
                        pieces[k] = (pieces[k].S, pieces[k + 1].E, pieces[k].Curve || pieces[k + 1].Curve);
                        pieces.RemoveAt(k + 1);
                        merged = true;
                        break;
                    }
                }
            }
            var lines = Lines();
            var res = new List<(V2 O, V2 D)>();
            for (int k = 0; k < pieces.Count; k++)
            {
                res.Add((lines[k].O, lines[k].D));
                if (pieces[k].Curve && lines[k].Push > 1e-3) { cuts++; cutDepth = Math.Max(cutDepth, lines[k].Push); }
                if (k + 1 < pieces.Count)
                {
                    joints.Add(src[pieces[k].E]);
                    if (!pieces[k].Curve && !pieces[k + 1].Curve) bends++;
                }
            }
            return res;
        }

        /// <summary>0.4.8 (JR-T-014b): no point of kerb chain c lies inside both mouth lines (origins o1/o2, inward
        /// normals n1/n2), so the box corner where the lines meet is on the asphalt. 1.9.0: zero tolerance (FitTolerance).</summary>
        private static bool NoKerbInside(Chain c, V2 o1, V2 n1, V2 o2, V2 n2)
        {
            foreach (var p in c.P) if (V2.Dot(p.XZ - o1, n1) > FitTolerance && V2.Dot(p.XZ - o2, n2) > FitTolerance) return false;
            return true;
        }

        /// <summary>Where the line o1 + t d1 meets the line o2 + u d2 (false when parallel).</summary>
        private static bool LineHit(V2 o1, V2 d1, V2 o2, V2 d2, out V2 x)
        {
            double den = V2.Cross(d1, d2);
            x = o1;
            if (Math.Abs(den) < 1e-9) return false;
            double t = V2.Cross(o2 - o1, d2) / den;
            x = o1 + d1 * t;
            return true;
        }

        /// <summary>Plan distance from segment pq to a marking's painted rectangle (0 when they touch or overlap).</summary>
        public static double SegmentToStrip(V2 p, V2 q, CrosswalkStrip m)
        {
            V2 along = (m.B - m.A).Normalized;
            V2 off = along.Left * (Math.Max(0, m.Width) * 0.5);
            var rect = new List<V2> { m.A - off, m.B - off, m.B + off, m.A + off };
            if (BoxPaintGeometry.Contains(rect, p) || BoxPaintGeometry.Contains(rect, q)) return 0;
            double best = double.MaxValue;
            for (int k = 0; k < 4; k++)
            {
                V2 a = rect[k], b = rect[(k + 1) % 4];
                if (BoxPaintGeometry.SegmentIntersect(p, q, a, b, out _, out _)) return 0;
                best = Math.Min(best, BoxPaintGeometry.DistanceToSegment(a, p, q));
                best = Math.Min(best, BoxPaintGeometry.DistanceToSegment(p, a, b));
                best = Math.Min(best, BoxPaintGeometry.DistanceToSegment(q, a, b));
            }
            return best;
        }

        /// <summary>
        /// The vehicle conflict points of a node: every proper crossing of two car paths (node car lane curves, sampled)
        /// that start from different lanes AND end in different lanes. Merges into one lane (same To) and diverges from
        /// one lane (same From) are left out: those paths meet at the lane end / start, i.e. ON a mouth line, and holding
        /// them inside would pin every exit arm at its mouth (at Moonflower x Anchor the merge into Moonflower's exit
        /// lane lies on its mouth, 2.8 m outside the owner's quad 1-2-3-4).
        /// </summary>
        public static List<V2> ConflictPoints(IList<LanePath> paths)
        {
            var r = new List<V2>();
            if (paths == null) return r;
            for (int a = 0; a < paths.Count; a++)
                for (int b = a + 1; b < paths.Count; b++)
                {
                    var p = paths[a];
                    var q = paths[b];
                    if (p.Points == null || q.Points == null || p.From == q.From || p.To == q.To) continue;
                    for (int i = 0; i < p.Points.Count - 1; i++)
                        for (int j = 0; j < q.Points.Count - 1; j++)
                            if (BoxPaintGeometry.SegmentIntersect(p.Points[i], p.Points[i + 1], q.Points[j], q.Points[j + 1], out double t, out _))
                            {
                                V2 x = p.Points[i] + (p.Points[i + 1] - p.Points[i]) * t;
                                bool dup = false;
                                foreach (var e in r) if (V2.Distance(e, x) < 0.05) { dup = true; break; }
                                if (!dup) r.Add(x);
                            }
                }
            return r;
        }

        /// <summary>
        /// Drops near-collinear OUTWARD vertices (within SnapTolerance of the line through their neighbours): a slid mouth
        /// stops as soon as its joining edges are within KerbTolerance of the kerb, which can leave its end points a
        /// few centimetres to decimetres proud of the neighbours' line (at Moonflower x Anchor 0.20 m above 1-4). Removing an
        /// outward vertex only shrinks the box (it stays on the carriageway and clear of markings); a removal that
        /// would push a conflict point out or make the ring not simple is skipped. CCW ring in, CCW ring out. 1.9.0
        /// (JR-T-064, owner point 4): still inward only, and only float noise (SnapTolerance 0.02 m): kerb-following sides
        /// leave no proud vertices, and a bend that follows a kerb bend must stay.
        /// </summary>
        public static List<V3> Snap(List<V3> ring, IList<V2> conflicts, List<string> notes)
        {
            var r = new List<V3>(ring);
            int removed = 0;
            while (r.Count > 3)
            {
                int best = -1;
                double bestD = SnapTolerance;
                for (int i = 0; i < r.Count; i++)
                {
                    V2 u = r[(i + r.Count - 1) % r.Count].XZ, v = r[i].XZ, w = r[(i + 1) % r.Count].XZ;
                    V2 e = w - u;
                    double len = e.Length;
                    if (len < 1e-6) continue;
                    double side = V2.Cross(e, v - u) / len;   // < 0: v right of u->w = outside a CCW ring
                    if (side > 1e-9) continue;
                    double d = -side;
                    if (d > bestD) continue;
                    var t = new List<V3>(r);
                    t.RemoveAt(i);
                    var xz = BoxPaintGeometry.ToXZ(t);
                    if (!BoxPaintGeometry.IsSimple(xz)) continue;
                    bool ok = true;
                    if (conflicts != null) foreach (var c in conflicts) if (!BoxPaintGeometry.Contains(xz, c, 1e-3)) { ok = false; break; }
                    if (!ok) continue;
                    best = i;
                    bestD = d;
                }
                if (best < 0) break;
                r.RemoveAt(best);
                removed++;
            }
            if (removed > 0) notes?.Add($"{removed} near-collinear corner(s) (within {SnapTolerance:0.00} m) straightened");
            return r;
        }

        private static List<V3> Clean(List<V3> ring)
        {
            var r = new List<V3>(ring.Count);
            foreach (var p in ring) if (r.Count == 0 || V2.Distance(r[r.Count - 1].XZ, p.XZ) > 1e-4) r.Add(p);
            while (r.Count > 1 && V2.Distance(r[0].XZ, r[r.Count - 1].XZ) <= 1e-4) r.RemoveAt(r.Count - 1);
            return r;
        }
    }
}
