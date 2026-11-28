using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-053 (JR 1.6.3, owner 24 Nov 2026): the access CORRIDOR. Core/AccessCorridor.cs (geometry from the car's path, the
    /// car's closing test, the walker's route entry, the per-walker step); system Systems/AccessClearSystem.cs (repo greps);
    /// scenes extend the JR-T-047/051/052 stream model (B2Run: gate-path walkers, pets, the lot-lane blind spot, the corridor).
    /// </summary>
    internal static partial class Program
    {
        /// <summary>Test polyline (x, z, half width) for Core AccessCorridor.IPoints.</summary>
        internal struct TPts : AccessCorridor.IPoints
        {
            public List<float[]> P;
            public int Count => P.Count;
            public float X(int i) => P[i][0];
            public float Z(int i) => P[i][1];
            public float H(int i) => P[i][2];
            public void SetH(int i, float h) => P[i][2] = h;
            /// <summary>JR-T-061: the point's height (NaN = unknown, never filtered).</summary>
            public float Y(int i) => P[i].Length > 3 ? P[i][3] : float.NaN;
            public static TPts Of(IEnumerable<(float x, float z)> pts) => new TPts { P = pts.Select(q => new[] { q.x, q.z, 0f }).ToList() };
            /// <summary>JR-T-061: every point at height y.</summary>
            public static TPts OfY(IEnumerable<(float x, float z)> pts, float y) => new TPts { P = pts.Select(q => new[] { q.x, q.z, 0f, y }).ToList() };
        }

        /// <summary>Points every <paramref name="step"/> m on a straight line from a to b (both ends).</summary>
        private static IEnumerable<(float, float)> CLine(float ax, float az, float bx, float bz, float step = 1f)
        {
            float l = (float)Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az));
            int n = Math.Max(1, (int)Math.Round(l / step));
            for (int i = 0; i <= n; i++) yield return (ax + (bx - ax) * i / n, az + (bz - az) * i / n);
        }

        /// <summary>Points on a circular arc (centre, radius, from angle a0 to a1 in radians), about 1 m apart, ends excluded at a0.</summary>
        private static IEnumerable<(float, float)> CArc(float cx, float cz, float r, float a0, float a1)
        {
            int n = Math.Max(2, (int)Math.Ceiling(Math.Abs(a1 - a0) * r));
            for (int i = 1; i <= n; i++)
            {
                double a = a0 + (a1 - a0) * i / n;
                yield return (cx + r * (float)Math.Cos(a), cz + r * (float)Math.Sin(a));
            }
        }

        /// <summary>
        /// The school gate as the model's corridor (live JR-T-053 geometry, simplified): the pavement's walking line is x = 0 (its
        /// direction = z), the lot lane comes from the west along z = 0 (the drive centre) and the car turns LEFT onto the
        /// northbound road lane (x = 3.75) on a 5 m radius (left-hand traffic, Lowrite Avenue one-way). The school's own gate path
        /// runs beside the lot lane at z = -1.75 (its south walking lane) to the pavement at (0, -1.75).
        /// </summary>
        internal static TPts GatePathLeft()
        {
            var pts = new List<(float, float)>();
            pts.AddRange(CLine(-14f, 0f, -1.25f, 0f));
            pts.AddRange(CArc(-1.25f, 5f, 5f, -(float)Math.PI / 2, 0f));   // centre (-1.25, 5): from (-1.25, 0) east to (3.75, 5) north
            pts.AddRange(CLine(3.75f, 5f, 3.75f, 12f).Skip(1));
            var t = TPts.Of(pts);
            AccessCorridor.Finish(ref t, AccessCorridor.CarHalfWidth);
            return t;
        }

        internal sealed class CorrGeo
        {
            /// <summary>The corridor on the pavement's walking line, relative to the drive centre (m).</summary>
            public float PaveLo, PaveHi;
            /// <summary>Metres of the gate path (from the pavement) inside the corridor.</summary>
            public float GateIn;
            /// <summary>JR-T-053b: the core (the car's body path) on the pavement's walking line; the gate path's metres (from the pavement) inside it, GateCoreLo .. GateCoreHi (-1: none).</summary>
            public float CoreLo, CoreHi, GateCoreLo = -1f, GateCoreHi = -1f;
        }

        /// <summary>JR-T-053b: a car still on the access longer than this at the end of a run counts as stuck (review: stood &gt; 15 s).</summary>
        internal const float StuckSeconds = 15f;

        private const float CorrGateOffset = -1.75f, CorrGateLength = 10f, CorrPetSpeed = 1.6f;
        /// <summary>The leaving car's real sweep over the pavement at the school gate (half, m; live JR-T-053: B1 blockers 0.35 m before the game span edge).</summary>
        private const float CorrLiveSweep = 1.95f;
        private static CorrGeo s_Corr;

        /// <summary>
        /// JR-T-053c (re-review R1): where the model car's B1 also stops for walkers within the core + e: on the pavement's walking
        /// line (PaveLo .. PaveHi about the drive centre) and on the gate path (GateLo .. GateHi m before the pavement; -1 none).
        /// </summary>
        internal sealed class WayGeo
        {
            public float PaveLo = float.MaxValue, PaveHi = float.MinValue, GateLo = -1f, GateHi = -1f;
        }
        private static readonly Dictionary<float, WayGeo> s_Way = new Dictionary<float, WayGeo>();

        /// <summary>JR-T-053c: the B1-beyond-the-core span for e metres (Core AccessCorridor.CoreClearance &lt;= e on <see cref="GatePathLeft"/>).</summary>
        internal static WayGeo CorrWay(float e)
        {
            if (s_Way.TryGetValue(e, out WayGeo w)) return w;
            var t = GatePathLeft();
            w = new WayGeo();
            for (float z = -6f; z <= 6f; z += 0.01f)
                if (AccessCorridor.CoreClearance(ref t, 0f, z) <= e) { w.PaveLo = Math.Min(w.PaveLo, z); w.PaveHi = Math.Max(w.PaveHi, z); }
            for (float s = 0f; s <= CorrGateLength; s += 0.01f)
            {
                if (AccessCorridor.CoreClearance(ref t, -s, CorrGateOffset) > e) continue;
                if (w.GateLo < 0f) w.GateLo = s;
                w.GateHi = s;
            }
            s_Way[e] = w;
            return w;
        }

        /// <summary>JR-T-053c: the B1-beyond-the-core variants run in every scene: off, the re-reviewer's 0.35 / 0.5 m, the live q95 0.9 m.</summary>
        internal static readonly float[] B1Variants = { 0f, 0.35f, 0.5f, 0.9f };

        /// <summary>The model's corridor, measured on <see cref="GatePathLeft"/> with Core AccessCorridor (both policies use it for the metrics).</summary>
        internal static CorrGeo Corr
        {
            get
            {
                if (s_Corr != null) return s_Corr;
                var t = GatePathLeft();
                var g = new CorrGeo { PaveLo = float.MaxValue, PaveHi = float.MinValue, CoreLo = float.MaxValue, CoreHi = float.MinValue };
                for (float z = -6f; z <= 6f; z += 0.01f)
                {
                    if (AccessCorridor.Inside(ref t, 0f, z)) { g.PaveLo = Math.Min(g.PaveLo, z); g.PaveHi = Math.Max(g.PaveHi, z); }
                    if (AccessCorridor.InsideCore(ref t, 0f, z)) { g.CoreLo = Math.Min(g.CoreLo, z); g.CoreHi = Math.Max(g.CoreHi, z); }
                }
                for (float s = 0f; s <= CorrGateLength; s += 0.01f)
                {
                    if (!AccessCorridor.Inside(ref t, -s, CorrGateOffset)) break;
                    g.GateIn = s;
                }
                // the core on the gate path (the bend's off-tracking reaches it beside the lot lane, not always at its end)
                for (float s = 0f; s <= CorrGateLength; s += 0.01f)
                {
                    if (!AccessCorridor.InsideCore(ref t, -s, CorrGateOffset)) continue;
                    if (g.GateCoreLo < 0f) g.GateCoreLo = s;
                    g.GateCoreHi = s;
                }
                s_Corr = g;
                return g;
            }
        }

        /// <summary>One corridor step of a model walker (Core AccessCorridor.Step), with the counters.</summary>
        private static bool CorrStep(B2Person p, AccessCorridor.Verdict v, uint key, uint frame, ref B2Result res, bool fixedCut, bool carForWalkers)
        {
            // JR-T-053b (review F3): a waiter is uncapped only while the car stands for walkers (6420abb: always)
            bool capped = fixedCut ? AccessCorridor.Capped(p.Waiter, carForWalkers) : !p.Waiter;
            bool hold = AccessCorridor.Step(ref p.CSt, p.CHas, v, key, frame, capped, out AccessClear.Event ev, out _);
            p.CHas = true;
            if (ev == AccessClear.Event.HoldStart) res.CorrHolds++;
            if (ev == AccessClear.Event.MaxWait) res.CorrMaxWaits++;
            if (hold && !p.CHeldOnce) { p.CHeldOnce = true; res.CorrHeld++; }
            return hold;
        }

        private static void AccessCorridorCoreTests()
        {
            const float Eps = 1e-3f;
            // off-tracking of the outer front corner
            Check(Math.Abs(AccessCorridor.OffTrack(5f, 3f) - ((float)Math.Sqrt(34) - 5f)) < Eps, "off-tracking: R 5 m, overhang 3 m = sqrt(34) - 5 = 0.83 m");
            Check(AccessCorridor.OffTrack(float.PositiveInfinity, 3f) == 0f && AccessCorridor.OffTrack(0f, 3f) == 0f && AccessCorridor.OffTrack(-1f, 3f) == 0f, "off-tracking: straight / unknown = 0");
            Check(AccessCorridor.OffTrack(1f, 3f) == AccessCorridor.MaxOffTrack, "off-tracking capped (tight turn)");

            // 1. straight out: car half + margin on both sides, nothing more
            var straight = TPts.Of(CLine(-10f, 0f, 10f, 0f));
            AccessCorridor.Finish(ref straight, 0.95f);
            float h = 0.95f + AccessCorridor.Margin;
            Check(Math.Abs(straight.H(5) - h) < Eps && Math.Abs(straight.H(0) - h) < Eps, "straight out: half width = car half + margin (1.45 m)");
            Check(AccessCorridor.Inside(ref straight, 0f, h - 0.02f) && AccessCorridor.Inside(ref straight, 0f, -(h - 0.02f))
                && !AccessCorridor.Inside(ref straight, 0f, h + 0.02f) && !AccessCorridor.Inside(ref straight, 0f, -(h + 0.02f)), "straight out: both sides, edge at 1.45 m");
            Check(!AccessCorridor.Inside(ref straight, 0f, 1.75f), "straight out: a parallel gate path 1.75 m beside the car stays outside");
            Check(Math.Abs(AccessCorridor.Clearance(ref straight, 0f, 3f) - (3f - h)) < Eps, "clearance = distance - half width");
            var one = TPts.Of(new[] { (0f, 0f) });
            Check(float.IsPositiveInfinity(AccessCorridor.Clearance(ref one, 0f, 0f)), "no path (one point): never inside");
            var wide = TPts.Of(CLine(-10f, 0f, 10f, 0f));
            AccessCorridor.Finish(ref wide, 1.25f);
            Check(Math.Abs(wide.H(3) - 1.75f) < Eps, "a wider car (bus, 2.5 m) widens the corridor");

            // 2. turn LEFT out (left-hand traffic: onto the near lane): the bend widens it, the gate path's end is covered
            var left = GatePathLeft();
            CorrGeo g = Corr;
            Check(g.PaveLo < -h && g.PaveHi > h, $"turn left out: wider than straight on the pavement ({g.PaveLo:0.00} .. {g.PaveHi:0.00} m)");
            Check(g.GateIn > 0.5f && g.GateIn < 4f, $"turn left out: the bend's outer side covers the gate path's last {g.GateIn:0.0} m, not the whole path");
            Check(!AccessCorridor.Inside(ref left, -8f, CorrGateOffset), "turn left out: the gate path 8 m back (beside the straight lot lane) is outside");
            Check(AccessCorridor.Inside(ref left, 3.75f, 8f) && !AccessCorridor.Inside(ref left, 0f, 8f), "turn left out: the road lane past the bend is in it, the pavement beside it is not");

            // 3. turn RIGHT out (across the road): mirror image, the outer side is the north side
            var rightPts = new List<(float, float)>();
            rightPts.AddRange(CLine(-14f, 0f, -1.25f, 0f));
            rightPts.AddRange(CArc(-1.25f, -5f, 5f, (float)Math.PI / 2, 0f));
            rightPts.AddRange(CLine(3.75f, -5f, 3.75f, -12f).Skip(1));
            var right = TPts.Of(rightPts);
            AccessCorridor.Finish(ref right, AccessCorridor.CarHalfWidth);
            Check(AccessCorridor.Inside(ref right, -0.3f, 1.75f) && !AccessCorridor.Inside(ref right, -8f, 1.75f), "turn right out: the mirrored gate path's end is covered, its far part is not");

            // 4. turn IN (from the road into the lot): the same path backwards gives the same corridor
            var inPts = TPts.Of(Enumerable.Range(0, left.Count).Select(i => (left.X(left.Count - 1 - i), left.Z(left.Count - 1 - i))));
            AccessCorridor.Finish(ref inPts, AccessCorridor.CarHalfWidth);
            bool same = true;
            for (float x = -6f; x <= 5f; x += 0.25f)
                for (float z = -4f; z <= 8f; z += 0.25f)
                    same &= Math.Abs(AccessCorridor.Clearance(ref inPts, x, z) - AccessCorridor.Clearance(ref left, x, z)) < 1e-3f;
            Check(same, "turn in: the corridor does not depend on the direction (both directions, one area)");

            // 5. walker routes: pavement (along z at x = 0), the gate path (along x at z = -1.75), an unmarked crossing (across)
            var pave = TPts.Of(CLine(0f, -12f, 0f, 8f, 0.5f));
            Check(AccessCorridor.Entry(ref left, ref pave, out bool inNow, out bool inCore, out float coreD, out int k, out float f, out float ed, out float xd) && !inNow,
                "pavement walker heading for the corridor: enters it");
            float holdZ = pave.Z(k - 1) + (pave.Z(k) - pave.Z(k - 1)) * f;
            Check(Math.Abs(holdZ - (g.PaveLo - AccessCorridor.BackOff)) < 0.03f && !AccessCorridor.Inside(ref left, 0f, holdZ), $"pavement walker: held at the corridor edge ({holdZ:0.00} m, outside)");
            Check(Math.Abs(ed - (holdZ + 12f)) < 0.03f && xd > ed && xd - ed > g.PaveHi - g.PaveLo - 0.6f, "entry / exit distances along the route");
            Check(AccessCorridor.Judge(true, true, inNow, inCore, coreD, ed, false) == AccessCorridor.Verdict.None, "edge farther than the look-ahead (8 m): not judged yet");
            var paveNear = TPts.Of(CLine(0f, -4f, 0f, 4f, 0.5f));
            AccessCorridor.Entry(ref left, ref paveNear, out inNow, out inCore, out coreD, out _, out _, out ed, out _);
            Check(AccessCorridor.Judge(true, true, inNow, inCore, coreD, ed, false) == AccessCorridor.Verdict.Hold && AccessCorridor.Judge(false, true, inNow, inCore, coreD, ed, false) == AccessCorridor.Verdict.None,
                "pavement walker within the look-ahead: held while closed, free when open");
            var gate = TPts.Of(CLine(-9f, CorrGateOffset, 0f, CorrGateOffset, 0.5f));
            Check(AccessCorridor.Entry(ref left, ref gate, out inNow, out _, out _, out k, out f, out ed, out _) && !inNow, "gate-path walker: enters the corridor on the gate path");
            float holdX = gate.X(k - 1) + (gate.X(k) - gate.X(k - 1)) * f;
            Check(Math.Abs(holdX - (-g.GateIn - AccessCorridor.BackOff)) < 0.1f, $"gate-path walker: held at the corridor edge on the gate path ({holdX:0.00} m)");
            var across = TPts.Of(CLine(-3f, 6f, -3f, -6f, 0.5f));
            Check(AccessCorridor.Entry(ref left, ref across, out inNow, out _, out _, out _, out _, out ed, out _) && !inNow && ed > 0f, "walker on a crossing over the lot lane: held at its edge");
            var inside = TPts.Of(CLine(0f, 0.2f, 0f, 6f, 0.5f));
            Check(AccessCorridor.Entry(ref left, ref inside, out inNow, out inCore, out coreD, out _, out _, out _, out _) && inNow && inCore && coreD == 0f
                && AccessCorridor.Judge(true, true, inNow, inCore, coreD, 0f, false) == AccessCorridor.Verdict.Inside, "walker in the core: Inside (never held, they clear it)");

            // 5b. JR-T-053b (review F1): core (the car's body path) and margin
            Check(Math.Abs(AccessCorridor.CoreClearance(ref straight, 0f, 3f) - (3f - 0.95f)) < Eps && AccessCorridor.InsideCore(ref straight, 0f, 0.9f)
                && !AccessCorridor.InsideCore(ref straight, 0f, 1.2f) && AccessCorridor.Inside(ref straight, 0f, 1.2f), "core = the corridor less the margin (car half width, straight: 0.95 m; 1.2 m is margin only)");
            Check(g.CoreLo > g.PaveLo && g.CoreHi < g.PaveHi && g.CoreLo < -0.95f, $"turn left out: core on the pavement {g.CoreLo:0.00} .. {g.CoreHi:0.00} m inside the corridor, wider than the car (off-tracking)");
            Check(g.GateCoreHi > g.GateCoreLo && g.GateCoreHi < g.GateIn, $"turn left out: the gate path's covered end ({g.GateIn:0.00} m) is core from {g.GateCoreHi:0.00} to {g.GateCoreLo:0.00} m before the pavement");
            // a gate walker in the margin walking on toward the pavement: the core lies ahead -> held where they stand
            float mx = -(g.GateCoreHi + g.GateIn) * 0.5f;
            var gateM = TPts.Of(CLine(mx, CorrGateOffset, 0f, CorrGateOffset, 0.25f));
            Check(AccessCorridor.Entry(ref left, ref gateM, out inNow, out inCore, out coreD, out _, out _, out ed, out _) && inNow && !inCore && coreD > 0f && coreD < 2f
                && AccessCorridor.Judge(true, true, inNow, inCore, coreD, ed, false) == AccessCorridor.Verdict.HoldHere, $"gate walker in the margin, core {coreD:0.00} m ahead: held where they stand");
            Check(AccessCorridor.Judge(true, true, inNow, inCore, coreD, ed, true) == AccessCorridor.Verdict.Inside, "the car's own blocker (it is stopped for them) is never held, even in the margin");
            var gateBack = TPts.Of(CLine(mx, CorrGateOffset, -9f, CorrGateOffset, 0.25f));
            Check(AccessCorridor.Entry(ref left, ref gateBack, out inNow, out inCore, out coreD, out _, out _, out ed, out _) && inNow && !inCore && float.IsPositiveInfinity(coreD)
                && AccessCorridor.Judge(true, true, inNow, inCore, coreD, ed, false) == AccessCorridor.Verdict.Leaving, "a margin walker walking away from the core: Leaving (not held)");
            // a pavement walker who overshot the edge into the margin (braking) is held where they stand
            var paveOver = TPts.Of(CLine(0f, g.PaveLo + 0.1f, 0f, 4f, 0.25f));
            Check(AccessCorridor.Entry(ref left, ref paveOver, out inNow, out inCore, out coreD, out _, out _, out ed, out _) && inNow && !inCore
                && AccessCorridor.Judge(true, true, inNow, inCore, coreD, ed, false) == AccessCorridor.Verdict.HoldHere, "a pavement walker who overshot into the margin: held where they stand");
            Check(AccessCorridor.Holds(AccessCorridor.Verdict.Hold) && AccessCorridor.Holds(AccessCorridor.Verdict.HoldHere) && !AccessCorridor.Holds(AccessCorridor.Verdict.Leaving)
                && !AccessCorridor.Holds(AccessCorridor.Verdict.Inside), "hold verdicts: Hold (edge) and HoldHere (margin)");
            // review F5: corridors merged (inside one car's path wins; else the nearest hold; leaving only when nothing holds)
            var mv = AccessCorridor.Verdict.None; float md = float.MaxValue;
            Check(!AccessCorridor.Merge(ref mv, ref md, AccessCorridor.Verdict.Leaving, 0f) && mv == AccessCorridor.Verdict.Leaving
                && !AccessCorridor.Merge(ref mv, ref md, AccessCorridor.Verdict.Hold, 3f) && mv == AccessCorridor.Verdict.Hold && md == 3f,
                "F5: in corridor A's margin (leaving) and before corridor B's edge: held at B's edge");
            Check(!AccessCorridor.Merge(ref mv, ref md, AccessCorridor.Verdict.Hold, 5f) && md == 3f && !AccessCorridor.Merge(ref mv, ref md, AccessCorridor.Verdict.HoldHere, 0f) && mv == AccessCorridor.Verdict.HoldHere,
                "F5: the nearest hold wins (in a margin = distance 0)");
            Check(AccessCorridor.Merge(ref mv, ref md, AccessCorridor.Verdict.Inside, 0f) && mv == AccessCorridor.Verdict.Inside, "F5: inside any car's path wins: never held (never trapped)");
            // review F3: a waiter waits uncapped only for a car standing for walkers
            Check(AccessCorridor.Capped(false, false) && AccessCorridor.Capped(false, true) && AccessCorridor.Capped(true, false) && !AccessCorridor.Capped(true, true),
                "F3: max wait for everyone except a waiter while the car stands for walkers (road traffic: 20 s)");
            var wr = default(AccessCorridor.WalkerState);
            bool relW = false;
            for (uint f3 = 1000; f3 < 1000 + 40 * 60; f3 += 16)
            {
                AccessCorridor.Step(ref wr, true, AccessCorridor.Verdict.Hold, AccessCorridor.Key(9, 1), f3, AccessCorridor.Capped(true, false), out var ev3, out _);
                if (ev3 == AccessClear.Event.MaxWait) { relW = true; break; }
            }
            Check(relW, "F3: a waiter held for a car standing for road traffic is released after the max wait");
            Check(AccessCorridor.PedestrianSideConnection == 0x10, "PedestrianLaneFlags.SideConnection mirrored (0x10)");
            var away = TPts.Of(CLine(0f, -3f, 0f, -8f, 0.5f));
            Check(!AccessCorridor.Entry(ref left, ref away, out _, out _, out _, out _, out _, out _, out _), "walker walking away: never enters");

            // 5c. JR-T-053c (re-review R1): the car's own stop span (B1 / G23) on the walker's lane
            bool spanSame = true;
            for (int ai = 0; ai < 2; ai++)
            {
                bool accessL = ai == 0;
                foreach (var (ra, rb) in new[] { (0.4f, 0.5f), (0.5f, 0.4f), (0.45f, 0.452f), (0.1f, 0.9f) })
                {
                    AccessCorridor.StopSpan(ra, rb, 40f, accessL, out float slo, out float shi);
                    for (float pp = 0f; pp <= 1f; pp += 0.0005f)
                    {
                        bool mine = pp * 40f >= slo && pp * 40f <= shi;
                        bool car = AccessCrossing.FullStopApplies(accessL, CrossingPush.PersonInPath(pp, ra, rb, 40f), AccessCrossing.PersonInWay(pp, ra, rb, 40f));
                        if (mine != car && Math.Abs(pp * 40f - slo) > 1e-3f && Math.Abs(pp * 40f - shi) > 1e-3f) spanSame = false;
                    }
                }
            }
            Check(spanSame, "R1: StopSpan = exactly the car side's full-stop test (B1 PersonInWay on an access, G23 PersonInPath elsewhere, either order, narrow range)");
            Check(AccessCorridor.WayAhead(2f, 10f, 4f, 6f, out bool wIn) == 2f && !wIn && float.IsPositiveInfinity(AccessCorridor.WayAhead(2f, 3f, 4f, 6f, out _))
                && AccessCorridor.WayAhead(9f, 0f, 4f, 6f, out _) == 3f && AccessCorridor.WayAhead(5f, 9f, 4f, 6f, out wIn) == 0f && wIn
                && float.IsPositiveInfinity(AccessCorridor.WayAhead(7f, 9f, 4f, 6f, out wIn)) && !wIn, "R1: stop span ahead / not reached / behind / in it");
            float inf = float.PositiveInfinity;
            Check(AccessCorridor.JudgeWay(true, true, true, false, 1f, 0f, true, 0f, out bool atw) == AccessCorridor.Verdict.Inside && !atw,
                "R1: a margin walker standing in the car's stop span is never held (the car waits for them; bd5b200 held them: one walker per max wait)");
            Check(AccessCorridor.JudgeWay(true, false, false, false, inf, 0f, true, 0f, out _) == AccessCorridor.Verdict.Inside,
                "R1: in the stop span but outside the corridor (B1 wider than the corridor): never held either");
            Check(AccessCorridor.JudgeWay(true, true, false, false, inf, 3f, false, 1.5f, out atw) == AccessCorridor.Verdict.Hold && atw
                && AccessCorridor.JudgeWay(true, true, false, false, inf, 1f, false, 1.5f, out atw) == AccessCorridor.Verdict.Hold && !atw
                && AccessCorridor.JudgeWay(true, false, false, false, inf, 0f, false, 2f, out atw) == AccessCorridor.Verdict.Hold && atw,
                "R1: held at the nearer of the corridor edge and the stop span edge");
            Check(AccessCorridor.JudgeWay(true, true, true, false, inf, 0f, false, 0.4f, out _) == AccessCorridor.Verdict.HoldHere
                && AccessCorridor.JudgeWay(true, true, true, false, inf, 0f, false, inf, out _) == AccessCorridor.Verdict.Leaving,
                "R1: in the margin with the stop span ahead (not the core): held where they stand; neither ahead: leaving");
            Check(AccessCorridor.JudgeWay(false, true, true, true, 0f, 0f, true, 0f, out _) == AccessCorridor.Verdict.None
                && AccessCorridor.JudgeWay(true, false, false, false, inf, 0f, false, inf, out _) == AccessCorridor.Verdict.None
                && AccessCorridor.JudgeWay(true, false, false, false, inf, 0f, false, AccessCorridor.LookAhead + 1f, out _) == AccessCorridor.Verdict.None,
                "R1: open corridor / nothing ahead / stop span beyond the look-ahead: no verdict");
            // bd5b200's Judge, verbatim (the reference: JudgeWay with no stop span ahead must not change any verdict)
            AccessCorridor.Verdict OldJudge(bool en, bool ins, bool ic, float cd, float ed0, bool cb)
            {
                if (!en) return AccessCorridor.Verdict.None;
                if (cb) return AccessCorridor.Verdict.Inside;
                if (ins) return ic ? AccessCorridor.Verdict.Inside : cd <= AccessCorridor.LookAhead ? AccessCorridor.Verdict.HoldHere : AccessCorridor.Verdict.Leaving;
                return ed0 <= AccessCorridor.LookAhead ? AccessCorridor.Verdict.Hold : AccessCorridor.Verdict.None;
            }
            bool sameJ = true;
            foreach (bool en in new[] { false, true }) foreach (bool ins in new[] { false, true }) foreach (bool ic in new[] { false, true }) foreach (bool cb in new[] { false, true })
                foreach (float cd in new[] { 0f, 3f, 20f, inf }) foreach (float edd in new[] { 0f, 5f, 20f })
                    sameJ &= OldJudge(en, ins, ic, cd, edd, cb) == AccessCorridor.JudgeWay(true, en, ins, ic, cd, edd, cb, inf, out _) && OldJudge(en, ins, ic, cd, edd, cb) == AccessCorridor.Judge(true, en, ins, ic, cd, edd, cb);
            Check(sameJ, "R1: with no stop span ahead JudgeWay = bd5b200's Judge");
            Check(AccessCorridor.NearCacheFrames == 16u, "L1: a proximity search result is reused for 16 frames");
            // re-review L3: the waiter cap is latched per hold (a flip of the car's blocker mid-hold does not fire the max wait)
            var wl = default(AccessCorridor.WalkerState);
            uint kl = AccessCorridor.Key(11, 1);
            bool latched = true;
            for (uint fl = 2016; fl < 2016 + 40 * 60; fl += 16)
            {
                bool carForWalkers = ((fl / 16) % 5) != 0;   // the car's blocker is null every 5th update (creeping)
                latched &= AccessCorridor.Step(ref wl, true, AccessCorridor.Verdict.Hold, kl, fl, AccessCorridor.Capped(true, carForWalkers), out var evl, out _) && evl != AccessClear.Event.MaxWait;
            }
            Check(latched, "L3: a waiter's uncapped hold stays uncapped while the car's blocker flips (no mid-wait max-wait release)");
            var wl2 = default(AccessCorridor.WalkerState);
            bool rel2 = false;
            for (uint fl = 2016; fl < 2016 + 40 * 60; fl += 16)
            {
                bool carForWalkers = ((fl / 16) % 5) == 0;   // starts capped (road traffic); the blocker flips to a walker now and then
                AccessCorridor.Step(ref wl2, true, AccessCorridor.Verdict.Hold, kl, fl, AccessCorridor.Capped(true, carForWalkers), out var evl, out _);
                if (evl == AccessClear.Event.MaxWait) { rel2 = true; break; }
            }
            Check(rel2, "L3: a hold that started capped (car standing for road traffic) keeps its 20 s max wait (F3)");

            // 6. the car closes the corridor (moving / waiting / on the crossing for walkers)
            float brk = 10f * 10f / 10f;
            Check(AccessCorridor.CarCloses(8f, false, 10f, brk, AccessCorridor.ClearSeconds, true, false, 4.5f, out bool w) && !w, "coming: G11 CarBlocks (10 m/s, 8 m away)");
            Check(!AccessCorridor.CarCloses(200f, false, 10f, brk, AccessCorridor.ClearSeconds, true, false, 4.5f, out _), "coming but far: open");
            Check(AccessCorridor.CarCloses(2f, false, 0f, 0f, AccessCorridor.ClearSeconds, true, false, 4.5f, out w) && w, "waiting within 4 m, any reason (road traffic): closed, waiting");
            Check(AccessCorridor.CarCloses(0f, false, 0f, 0f, AccessCorridor.ClearSeconds, true, false, 4.5f, out w) && w, "waiting right at the crossing: closed");
            Check(!AccessCorridor.CarCloses(AccessClear.WaitReach + 0.5f, false, 0f, 0f, AccessCorridor.ClearSeconds, true, true, 4.5f, out _), "standing farther back (queued): open");
            Check(AccessCorridor.CarCloses(-1.5f, false, 0f, 0f, AccessCorridor.ClearSeconds, true, true, 4.5f, out w) && w, "standing ON the crossing for walkers: closed");
            Check(!AccessCorridor.CarCloses(-1.5f, false, 0f, 0f, AccessCorridor.ClearSeconds, true, false, 4.5f, out _), "standing ON the crossing for anything else: open (game clamp + people pass 0.3.6)");
            Check(AccessCorridor.CarCloses(-1.5f, false, 3f, 1f, AccessCorridor.ClearSeconds, true, false, 4.5f, out w) && !w, "moving on the crossing: closed");
            Check(!AccessCorridor.CarCloses(-1.5f, true, 3f, 1f, AccessCorridor.ClearSeconds, true, false, 4.5f, out _), "rear past the crossing: open");
            Check(!AccessCorridor.CarCloses(-20f, false, 3f, 1f, AccessCorridor.ClearSeconds, true, false, 4.5f, out _), "far past (beyond its length + 4 m): open");
            Check(!AccessCorridor.CarCloses(2f, false, 0f, 0f, AccessCorridor.ClearSeconds, false, true, 4.5f, out _), "a car whose path does not take the access: open");

            // 7. walking lanes: pavement / paths and unmarked crossings judged; marked zebras / signal crossings never (JR-T-035, G23)
            Check(AccessCorridor.WalkingLane(0) && AccessCorridor.WalkingLane(ZebraSections.PedestrianCrosswalk | ZebraSections.PedestrianUnsafe)
                && !AccessCorridor.WalkingLane(ZebraSections.PedestrianCrosswalk), "walking lanes: pavement + unmarked crossing yes, marked zebra no");

            // 8. the per-walker step: hold, inside never held, entered, max wait, waiter uncapped, hysteresis, commit
            uint key = AccessCorridor.Key(7, 1);
            Check(key != 0 && key != AccessCorridor.Key(8, 1) && key != AccessClear.EdgeKey(7, 1, 0, true), "corridor keys: per access lane, never B2's span keys");
            var ws = default(AccessCorridor.WalkerState);
            uint fr = 1000;
            bool hold = AccessCorridor.Step(ref ws, false, AccessCorridor.Verdict.Hold, key, fr, true, out var ev, out bool ent);
            Check(hold && ev == AccessClear.Event.HoldStart && !ent && ws.OutsideKey == key, "hold: held at the edge, an episode starts");
            hold = AccessCorridor.Step(ref ws, true, AccessCorridor.Verdict.Inside, key, fr + 16, true, out ev, out ent);
            Check(!hold && ent, "a held walker found inside next update (released / pushed): never held, counted as entered");
            hold = AccessCorridor.Step(ref ws, true, AccessCorridor.Verdict.Inside, key, fr + 32, true, out ev, out ent);
            Check(!hold && !ent, "inside again: never held, counted once");
            var ws2 = default(AccessCorridor.WalkerState);
            AccessCorridor.Step(ref ws2, false, AccessCorridor.Verdict.Inside, key, fr, true, out _, out ent);
            Check(!ent, "already inside when the car came: not 'entered'");
            // max wait 20 s per walker (capped), waiter uncapped
            var wm = default(AccessCorridor.WalkerState);
            bool released = false; float heldFor = 0f;
            for (uint f2 = fr; f2 < fr + 40 * 60; f2 += 16)
            {
                bool hh = AccessCorridor.Step(ref wm, true, AccessCorridor.Verdict.Hold, key, f2, true, out ev, out _);
                if (ev == AccessClear.Event.MaxWait) { released = true; break; }
                if (hh) heldFor = (f2 - fr) / 60f;
            }
            Check(released && heldFor <= AccessClear.MaxWaitSeconds && heldFor > AccessClear.MaxWaitSeconds - 0.5f, $"max wait: released after 20 s (held {heldFor:0.0} s), then the game's behaviour");
            Check(!AccessCorridor.Step(ref wm, true, AccessCorridor.Verdict.Hold, key, fr + 41 * 60, true, out _, out _), "max wait: not held again in the episode");
            var wq = default(AccessCorridor.WalkerState);
            bool still = true;
            for (uint f2 = fr; f2 < fr + 40 * 60; f2 += 16) still &= AccessCorridor.Step(ref wq, true, AccessCorridor.Verdict.Hold, key, f2, false, out _, out _);
            Check(still, "a waiter (path end, stop) is not capped: they wait anyway");
            // hysteresis: one clear update still holds; the second clears and commits; a hold within the commit is ignored
            var wh = default(AccessCorridor.WalkerState);
            AccessCorridor.Step(ref wh, false, AccessCorridor.Verdict.Hold, key, fr, true, out _, out _);
            bool h1 = AccessCorridor.Step(ref wh, true, AccessCorridor.Verdict.None, 0, fr + 16, true, out _, out _);
            bool h2 = AccessCorridor.Step(ref wh, true, AccessCorridor.Verdict.None, 0, fr + 32, true, out ev, out _);
            Check(h1 && !h2 && ev == AccessClear.Event.Cleared, "hysteresis: held one more update after the corridor opens, then cleared");
            Check(!AccessCorridor.Step(ref wh, true, AccessCorridor.Verdict.Hold, key, fr + 48, true, out _, out _), "commit: a walker who was let go is not stopped again within 1.5 s");
            Check(AccessCorridor.Step(ref wh, true, AccessCorridor.Verdict.Hold, key, fr + 48 + (uint)(AccessClear.CommitSeconds * 60) + 16, true, out _, out _), "after the commit: held again");
            Check(!AccessCorridor.Step(ref ws2, false, AccessCorridor.Verdict.None, 0, fr, true, out _, out _), "no corridor, no episode: nothing");
            Check(AccessCorridor.Entered(true, key, fr, key, fr + 64, true, true) && !AccessCorridor.Entered(true, key, fr, key, fr + 65, true, true)
                && !AccessCorridor.Entered(true, key + 1, fr, key, fr + 16, true, true) && !AccessCorridor.Entered(true, key, fr, key, fr + 16, false, true), "entered: same corridor, within 64 frames, still closed");

            // 9. B1 floor kept: a walker in the car's way still stops it (AccessCrossing untouched); a walker inside is never held
            Check(AccessCrossing.PersonInWay(0.5f, 0.45f, 0.55f, 40f), "B1 floor: a walker in the car's way stops the car (unchanged)");

            // 10. counters
            var d = new long[AccessClearCounts.Count];
            d[AccessClearCounts.CorridorHolds] = 3; d[AccessClearCounts.CorridorEntered] = 1; d[AccessClearCounts.CorridorClearWaits] = 9;
            string tx = AccessClearCounts.Format(d, true);
            Check(AccessClearCounts.Any(d) && tx.Contains("corridor: holds 3") && tx.Contains("entered occupied 1") && tx.Contains("clear-waits 9"), "corridor counters in the log / why text");
            var d0 = new long[AccessClearCounts.Count]; d0[AccessClearCounts.CorridorsBuilt] = 5; d0[AccessClearCounts.CorridorJudged] = 9;
            Check(!AccessClearCounts.Any(d0), "cost counters alone make no log line");
        }

        private static string CorrRow(B2Result r) =>
            $"car-steps held by a walker {r.CarHeldSteps} | car wait mean/max/p95 {(r.CarWaits.Count > 0 ? r.CarWaits.Average() : 0):0.0} / {(r.CarWaits.Count > 0 ? r.CarWaits.Max() : 0):0.0} / {Pct(r.CarWaits, 0.95)} s"
            + $" | entered occupied corridor {r.CorrEntered} | held at corridor edge {r.CorrHeld} ({r.CorrHolds} episodes) | max-wait releases {r.MaxWaits + r.CorrMaxWaits}"
            + $" | walker wait added mean/max {(r.People > 0 ? r.PersonWait / r.People : 0):0.00} / {r.WalkerWaitMax:0.0} s | standing on drive {r.StandSteps} | cars {r.Cars} | walkers {r.People} (gate {r.GateWalkers}, pets {r.Pets})"
            + $" | into in-way {r.PushedInWay} | held inside {r.TrappedHolds} | margin holds {r.MarginHolds} | STUCK cars at end {r.StuckCars} (longest still standing {r.EndStandMax:0} s)";

        /// <summary>
        /// JR-T-053 scenes (20 x 600 s each): the school gate as live (stream both ways along the pavement, walkers out of the
        /// school's own gate path beside the car, pets, a leaving car on the lot's own lane until 1.8 m past the pavement start, cars
        /// waiting for road traffic). Before = c2836b8 (1.6.2), after = 1.6.3 (corridor). Then the JR-T-052 scenes with the corridor on.
        /// </summary>
        private static void AccessCorridorSceneTests()
        {
            B2Result Sum(int n, Func<int, B2Result> run) { B2Result r = default; for (int k = 0; k < n; k++) r = B2Sum(r, run(k)); return r; }
            CorrGeo g = Corr;
            Console.WriteLine($"  CORRIDOR geometry: pavement {g.PaveLo:0.00} .. {g.PaveHi:0.00} m about the drive centre (core {g.CoreLo:0.00} .. {g.CoreHi:0.00}), gate path last {g.GateIn:0.00} m (core {g.GateCoreHi:0.00} .. {g.GateCoreLo:0.00} m) (game span +-1.36, B2 widened +-2.86)");
            // c = policy: 0 = c2836b8 (1.6.2), 1 = 6420abb (first cut), 2 = bd5b200 (core / margin), 3 = 1.6.3c (+ the car's stop span, re-review R1)
            // e = JR-T-053c B1-beyond-the-core variant (B1Variants: off, 0.35, 0.5, 0.9 m)
            B2Result Run(int seed, int c, float e, float carGap, float walkerGap, float carOut, float roadHold = 0f, float gateGap = 0f, float petShare = 0f) =>
                B2Run(seed, B2Policy.B2, 600f, 1e9f, walkerGap, carGap, 1e9f, 0, carOut: carOut, roadHold: roadHold, corridor: c > 0, corrCore: c >= 2, gateGap: gateGap,
                    petShare: petShare, lotOver: 1.8f, wayHalf: CorrLiveSweep, b1Extra: e, wayFix: c == 3);
            var scenes = new (string Name, Func<int, int, float, B2Result> Run)[]
            {
                ("school gate: stream 0.6 s + gate path 3 s, cars 10 s (80% leaving), pets 10%", (k, c, e) => Run(5000 + k, c, e, 10f, 0.6f, 0.8f, gateGap: 3f, petShare: 0.1f)),
                ("school gate + exit give-way 8 s (road traffic)", (k, c, e) => Run(5100 + k, c, e, 15f, 0.6f, 1f, roadHold: 8f, gateGap: 3f, petShare: 0.1f)),
                ("gate path only 2 s, cars 10 s leaving", (k, c, e) => Run(5200 + k, c, e, 10f, 1e9f, 1f, gateGap: 2f)),
                ("pavement stream only 0.6 s, cars 10 s (half leaving), lot lane", (k, c, e) => Run(5300 + k, c, e, 10f, 0.6f, 0.5f)),
                ("pets only: stream 1 s, cars 10 s", (k, c, e) => Run(5400 + k, c, e, 10f, 1f, 0.5f, petShare: 1f)),
                ("quiet: stream 5 s + gate 15 s, cars 30 s", (k, c, e) => Run(5500 + k, c, e, 30f, 5f, 0.5f, gateGap: 15f)),
            };
            foreach (float e in B1Variants)
            {
                if (e > 0f)
                {
                    WayGeo wg = CorrWay(e);
                    Console.WriteLine($"  CORRIDOR B1 variant +{e:0.00} m: the car also stops for walkers on the pavement {wg.PaveLo:0.00} .. {wg.PaveHi:0.00} m and the gate path {wg.GateHi:0.00} .. {wg.GateLo:0.00} m");
                }
                string vn = e > 0f ? $"B1 +{e:0.00} m" : "B1 off";
                foreach (var sc in scenes)
                {
                    B2Result before = Sum(20, k => sc.Run(k, 0, e)), cut = Sum(20, k => sc.Run(k, 1, e)), mid = Sum(20, k => sc.Run(k, 2, e)), after = Sum(20, k => sc.Run(k, 3, e));
                    string n = $"{sc.Name} [{vn}]";
                    Console.WriteLine($"  CORRIDOR {n}: c2836b8 [{CorrRow(before)}]");
                    Console.WriteLine($"  CORRIDOR {n}: 6420abb [{CorrRow(cut)}]");
                    Console.WriteLine($"  CORRIDOR {n}: bd5b200 [{CorrRow(mid)}]");
                    Console.WriteLine($"  CORRIDOR {n}: 1.6.3c  [{CorrRow(after)}]");
                    Check(after.PushedInWay == 0 && after.TrappedHolds == 0 && after.StandInner == 0, $"JR-T-053 {n}: never into a walker in the way, never trapped, nobody standing on the drive");
                    // JR-T-053b (review F1) / 053c (re-review R1): no car left standing on the access at the end of any run, B1 variant on or off
                    Check(after.StuckCars == 0 && after.EndStandMax < AccessClear.MaxWaitSeconds,
                        $"JR-T-053c {n}: no car stuck on the access at the end (stuck {after.StuckCars}, longest standing still there {after.EndStandMax:0.0} s; bd5b200 {mid.StuckCars} / {mid.EndStandMax:0} s)");
                    // re-review R1: the max wait does not serve the stream one walker at a time (near 0 releases)
                    Check(after.MaxWaits + after.CorrMaxWaits <= 2, $"JR-T-053c {n}: max-wait releases near 0 ({after.MaxWaits + after.CorrMaxWaits}; bd5b200 {mid.MaxWaits + mid.CorrMaxWaits})");
                    Check(after.CorrEntered * 2 <= before.CorrEntered + 4 && after.CorrEntered <= cut.CorrEntered + 4,
                        $"JR-T-053 {n}: walkers entering an occupied corridor at least halved and not above the first cut ({after.CorrEntered} vs {before.CorrEntered} / {cut.CorrEntered})");
                    Check(after.CarHeldSteps <= before.CarHeldSteps && after.CarHeldSteps <= cut.CarHeldSteps + 20,
                        $"JR-T-053 {n}: car-steps held by a walker not up ({after.CarHeldSteps} vs {before.CarHeldSteps} / {cut.CarHeldSteps})");
                    Check(after.CarWait <= before.CarWait * 1.02f + 1f, $"JR-T-053 {n}: cars wait no longer in total ({after.CarWait:0} vs {before.CarWait:0} s)");
                    // re-review L2: two stochastic runs: 2 % tolerance against the first cut
                    Check(after.Cars >= before.Cars && after.Cars >= cut.Cars * 0.98f, $"JR-T-053 {n}: at least as many cars through, 2 % tolerance vs the first cut ({after.Cars} vs {before.Cars} / {cut.Cars})");
                    Check(before.CorrHolds == 0 && after.CorrHolds > 0, $"JR-T-053 {n}: corridor holds only with 1.6.3");
                    Check(after.WalkerWaitMax <= AccessClear.MaxWaitSeconds + 2f, $"JR-T-053b {n}: no walker waits much past the 20 s max wait ({after.WalkerWaitMax:0.0} s)");
                    if (sc.Name.StartsWith("gate path only"))
                        Check(after.Cars > 2 * cut.Cars || e > 0f, $"JR-T-053b {n}: the first cut's standstill is gone (cars {after.Cars} vs {cut.Cars}, stuck {after.StuckCars} vs {cut.StuckCars})");
                    if (sc.Name.StartsWith("pets only")) Check(after.Pets > 0 && after.CorrHeld > 0, $"JR-T-053 {n} pets: pets are held at the corridor edge like people");
                }
            }
            // regressions: the JR-T-052 waiting-car scenes with the corridor on (stock lot-lane geometry, no gate path), B1 variant off and +0.5 m
            var old = new (string Name, Func<int, int, float, B2Result> Run)[]
            {
                ("JR-T-052 school out", (k, c, e) => B2Run(2000 + k, B2Policy.B2, 600f, 1e9f, 0.6f, 10f, 1e9f, 0, carOut: 0.5f, corridor: c > 0, corrCore: c >= 2, b1Extra: e, wayFix: c == 3)),
                ("JR-T-052 exit give-way 8 s", (k, c, e) => B2Run(2400 + k, B2Policy.B2, 600f, 1e9f, 0.6f, 15f, 1e9f, 0, carOut: 1f, roadHold: 8f, corridor: c > 0, corrCore: c >= 2, b1Extra: e, wayFix: c == 3)),
                ("JR-T-052 stream + waiters", (k, c, e) => B2Run(2500 + k, B2Policy.B2, 600f, 12f, 0.6f, 10f, 120f, 0, carOut: 0.5f, corridor: c > 0, corrCore: c >= 2, b1Extra: e, wayFix: c == 3)),
                ("JR-T-051 crowd at the stop", (k, c, e) => B2Run(1000 + k, B2Policy.B2, 120f, 6f, 8f, 25f, 60f, 12, corridor: c > 0, corrCore: c >= 2, b1Extra: e, wayFix: c == 3)),
            };
            foreach (float e in new[] { 0f, 0.5f })
            {
                string vn = e > 0f ? $"B1 +{e:0.00} m" : "B1 off";
                foreach (var sc in old)
                {
                    B2Result before = Sum(10, k => sc.Run(k, 0, e)), cut = Sum(10, k => sc.Run(k, 1, e)), after = Sum(10, k => sc.Run(k, 3, e));
                    string n = $"{sc.Name} [{vn}]";
                    Console.WriteLine($"  CORRIDOR regression {n}: 1.6.2   [{CorrRow(before)}]");
                    Console.WriteLine($"  CORRIDOR regression {n}: 6420abb [{CorrRow(cut)}]");
                    Console.WriteLine($"  CORRIDOR regression {n}: 1.6.3c  [{CorrRow(after)}]");
                    Check(after.StuckCars <= before.StuckCars, $"JR-T-053b regression {n}: no more cars stuck at the end ({after.StuckCars} vs {before.StuckCars})");
                    Check(after.PushedInWay == 0 && after.TrappedHolds == 0 && after.StandInner <= before.StandInner, $"JR-T-053 regression {n}: never into in-way / trapped; standing on the drive not up");
                    // the old 1-D geometry (car body = game span less 0.4 m): B2 held walkers at the game span edge OUTSIDE the car's body; the
                    // corridor lets walkers already inside it clear it (owner rule), so a few now cross in front of the car: small, bounded
                    Check(after.Cars >= before.Cars - 1 && after.CarWait <= before.CarWait + 0.5f * after.Cars + 1f,
                        $"JR-T-053 regression {n}: cars through ({after.Cars} vs {before.Cars}), car wait up at most 0.5 s per car ({after.CarWait:0} vs {before.CarWait:0} s; car-steps held {after.CarHeldSteps} vs {before.CarHeldSteps})");
                    Check(after.CorrEntered <= before.CorrEntered, $"JR-T-053 regression {n}: entering an occupied corridor not up ({after.CorrEntered} vs {before.CorrEntered})");
                }
            }
        }

        private static void AccessCorridorRepoTests()
        {
            string root = RepoRoot();
            string sys = T59Flat(File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs")));
            string core = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "AccessCorridor.cs"));
            Check(!core.Contains("using Unity") && !core.Contains("unsafe") && !core.Contains("new "), "Core corridor: pure C#, no Unity, no unsafe, no allocation");
            Check(sys.Contains("if (m_RuleOn && AccessCorridor.WalkingLane(w.PedFlags))") && sys.IndexOf("if (m_HasPlan[i] != 0) cj = m_Judged[i];") > 0 && sys.IndexOf("if (m_HasPlan[i] != 0) cj = m_Judged[i];") < sys.IndexOf("changed = Person("),
                "every walking lane is judged (pavement, the building's own paths, unmarked crossings), before B2");
            Check(sys.Contains("if (corridorDecides) return changed;") && sys.IndexOf("if (corridorDecides) return changed;") < sys.IndexOf("if (StandingVehicle(b))"),
                "a closed corridor decides give-way (B2's span give-way, which held walkers inside the car's sweep, is skipped)");
            Check(sys.Contains("if (!m_KeyIndex.TryAdd(key, m_Keys.Length)) continue;") && sys.Contains("Add(AccessClearCounts.CorridorsBuilt, 1);"),
                "the corridor is built once per access lane and frame (cost bounded; JR-T-059/062: once per key in KEYS' list)");
            Check(sys.Contains("SampleLane(cl.m_Lane, cl.m_CurvePosition.x, cl.m_CurvePosition.z") && sys.Contains("nav[k].m_CurvePosition.x, nav[k].m_CurvePosition.y"),
                "the corridor follows the car's own lanes (current lane + navigation lanes), not the pavement span");
            // JR-T-061: through Core PavementRoute.Closes (CarCloses with the pavement-route lead): the access lane, the route lanes, the fallback road + feeder
            Check(sys.Split("PavementRoute.Closes(").Length - 1 == 5 && sys.Contains("WalkerBound(") && File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "PavementRoute.cs")).Contains("AccessCorridor.CarCloses(gap, rearPast, speed, StopDistance("),
                "closing cars: on the access lane, pulling out / in over the crossing, along the pavement route (road / lot lanes), the fallback road + feeder; on-crossing only when walker-bound");
            Check(sys.Contains("m_Walkers.IsWalker(cb.m_Blocker)") && sys.Contains("Walkers.Lanes(chunk"), "people and animals alike (shared Walkers)");
            Check(sys.Contains("Hold(ref lane, navs, blockers, i, transform, prefab, curve, limit, forward, hd, geometry, radius, car, BlockerType.Crossing);")
                && sys.Contains("limit = forward ? math.min(limit, math.max(x, tp)) : math.max(limit, math.min(x, tp));"), "held at the edge as the game's clamp, never moved forward");
            Check(sys.Contains("Add(AccessClearCounts.CorridorEntered, 1);") && sys.Contains("Add(AccessClearCounts.CorridorClearWaits, 1);") && sys.Contains("Add(AccessClearCounts.CorridorHolds, 1);")
                && sys.Contains("Add(AccessClearCounts.CorridorMaxWaitReleases, 1);") && sys.Contains("Add(AccessClearCounts.CorridorHeldUpdates, 1);"), "corridor counters");
            Check(sys.Contains("m_CorrStates.Remove(ck[i])") && !sys.Contains("m_Corridors") && sys.Contains("m_CorrStates.Clear();"), "corridor states swept and cleared with the rule off");
            // JR-T-053b review fixes
            Check(sys.Contains("AccessCorridor.JudgeWay(true, enters, insideNow, inCore, coreD, entryD, cor.CarBlocker == person || inWayNow, wayD, out bool atWay)") && sys.Contains("cor.CarBlocker = cb.m_Blocker;"),
                "F1 / R1: core / margin verdict per corridor; the car's own blocker and every walker in its stop span are never held");
            Check(sys.Contains("if (cj.Verdict == AccessCorridor.Verdict.HoldHere) Add(AccessClearCounts.CorridorMarginHolds, 1);") && sys.Contains("float limit = tp;"),
                "F1: a margin hold keeps the walker where they stand (limit = their own position; never moved forward)");
            Check(sys.Contains("if ((pedFlags & AccessCorridor.PedestrianSideConnection) != 0) near = true;") && sys.Contains("if (m_BuildingData.HasComponent(o)) { near = true; break; }")
                && sys.Contains("if (na.Gate != 1 && !(na.Searched != 0 && unchecked(m_Frame - na.Frame) < AccessCorridor.NearCacheFrames))") && sys.Contains("Add(AccessClearCounts.CorridorNearFound, 1);"),
                "F2: building paths / side-connection lanes with no access overlap find accesses by proximity (reused 16 frames per lane, counted)");
            // JR-T-053c re-review fixes
            int iStop = sys.IndexOf("float CarStopSpan(");
            string stop = iStop > 0 ? sys.Substring(iStop, Math.Min(2500, sys.Length - iStop)) : "";
            Check(stop.Contains("if (!cor.Lanes.Contains(other)) continue;") && stop.Contains("AccessCrossing.IsAccessLane((uint)ocl.m_Flags)")
                && stop.Contains("AccessCorridor.StopSpan(ov[k].m_ThisStart * (1f / 255f), ov[k].m_ThisEnd * (1f / 255f), len, access, out float lo, out float hi);")
                && sys.Contains("CarStopSpan(lane.m_Lane, lane.m_CurvePosition.x, y, len, ref body, out bool inWayNow, out float wayLimit)"),
                "R1: the car's stop span read as the car side reads it (its own lanes' overlap range on the walker's lane, the walker's curve position, B1 / G23 test)");
            Check(sys.Contains("if (curSampled) AddCarLane(ref body.Lanes, cl.m_Lane);") && sys.Contains("AddCarLane(ref body.Lanes, nav[k].m_Lane);") && sys.Contains("AddCarLane(ref body.Lanes, access);"),
                "R1: the corridor keeps the closing car's own lanes (current, navigation, the access)");
            Check(sys.Contains("if (atWay) { limit = wayLimit; entryD = wayD; }") && sys.Contains("Add(AccessClearCounts.CorridorStopSpanFree, 1);"),
                "R1: held before the stop span when it comes first; walkers let on in it counted");
            // JR-T-062: once per lane in LANES (Near); the skip is counted per walker in ASSEMBLE
            int iNear = sys.IndexOf("private void Near(ref Body m_B, Entity walkLane, Curve c, int pedFlags)");
            string near = iNear > 0 ? sys.Substring(iNear, Math.Min(5000, sys.Length - iNear)) : "";
            Check(near.IndexOf("na.Gate = (byte)(AccessNear(") > 0 && near.IndexOf("if (na.Gate != 1 &&") > near.IndexOf("na.Gate = (byte)(AccessNear(")
                && near.IndexOf("if (na.Gate != 1 &&") < near.IndexOf("m_MovingTree.Iterate(ref it);") && sys.Contains("if (nr.Na.Gate == 1) Add(AccessClearCounts.CorridorNearSkipped, 1);") && sys.Contains("bool AccessNear(Entity walkLane, int pedFlags, bool pedStreet, Bounds2 box)")
                && sys.Contains("edge = bd.m_RoadEdge;") && sys.Contains("if (!building && (pedFlags & AccessCorridor.PedestrianSideConnection) == 0 && !pedStreet) return true;"),
                "L1: the pre-gate (an access lane of the lane's road within reach; unknown road = search as before) runs before the moving-object search");
            Check(sys.Contains("if (building && edge != Entity.Null && m_OwnerData.HasComponent(edge)) return true;"), "L1: a building whose road edge is its own sub-net road (owned) is always searched (its access lanes sit on the public edge / node)");
            Check(sys.Contains("AccessCorridor.Capped(final, cj.ForWalkers)") && !sys.Contains("cj.Key, m_Frame, !final"), "F3: a waiter is uncapped only while the car stands for walkers");
            int iClosed = sys.IndexOf("if (!anyClosed)"), iRoute = sys.IndexOf("RouteOf(ref w, out RoutePts r, out float tp, out float endRun);");
            Check(iClosed > 0 && iRoute > iClosed, "F4: the route is sampled only after a closed corridor is found");
            Check(sys.Contains("bool stop = AccessCorridor.Merge(ref best, ref bestD, v,") && sys.Contains("if (stop) break;"), "F5: every closed corridor judged (merge), only the car's path ends the search");
            Check(sys.Split("Add(AccessClearCounts.CorridorCapHits, 1);").Length - 1 >= 4, "F6: corridor car cap hits counted (access lane, road lane, feeder search, proximity search)");
            Check(!sys.Contains("cor.Waiting") && !sys.Contains("public byte Waiting;") && sys.Contains("cor.ForWalkers = (byte)(WalkerBound(car) ? 1 : 0);"), "F7: no unread Corridor.Waiting; ForWalkers is read (F3)");
            string probe = File.ReadAllText(Path.Combine(root, "tools", "access_probe.py"));
            Check(probe.Contains("\"speed\": sim0.get(\"selectedSpeed\") or 1") && probe.Contains("def core_margin("), "F8: the probe restores the speed it found; core / margin readout");
            Check(core.Contains("public const float MaxWaitSeconds") == false && File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "AccessClear.cs")).Contains("public const float MaxWaitSeconds = 20f;"),
                "max wait 20 s unchanged (owner rule; the corridor uses AccessClear.Step)");
        }
    }
}
