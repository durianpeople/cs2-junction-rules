// JR-T-077 (1.11.4, owner 29 Nov): zipper ramped gap + stable order. Rules: ramped gap behind other-lane merge-order leaders
// (level at the zone start, full at the merge point), full gap = the game's own following rule at its tightest, no overtaking
// (level at most), stable order within a car length, feasibility on the ramped gap; main rulings R1 anchor, R2 release on
// target, R3 short zones, R4 one source of truth for the cap, R5 the gap the follower sees at its own move.
using System;
using System.Collections.Generic;
using System.IO;
using JunctionRules.Tests.ZipSim;
using JunctionRules.Zipper;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static void JrT077Tests()
        {
            const float L = ZipState.DefaultLength;

            // rule 1: stagger grows toward the merge (monotone in distance-to-merge, level at the zone start, full at the merge)
            {
                float zone = 120f, full = 9.11f;
                bool mono = true;
                float prev = float.MaxValue;
                for (float d = 0f; d <= zone; d += 2f)
                {
                    float r = ZipPlanner.Required(d, zone, full, L);
                    if (r > prev + 1e-4f) mono = false;
                    prev = r;
                }
                Check(mono, "JR-T-077 rule 1: required gap never grows with distance to the merge (stagger grows toward it)");
                Check(Math.Abs(ZipPlanner.Required(zone, zone, full, L) + L) < 1e-4f && Math.Abs(ZipPlanner.Required(0f, zone, full, L) - full) < 1e-4f,
                    "JR-T-077 rule 1: level (-length) at the zone start, the full gap at the merge point");
                Check(ZipPlanner.Required(50f, 0f, full, L) == full, "JR-T-077 rule 1: no zone = the full gap everywhere");
                Check(Math.Abs(ZipPlanner.Shift(0f, zone, full, L)) < 1e-5f && Math.Abs(ZipPlanner.Shift(zone, zone, full, L) - (full + L)) < 1e-4f,
                    "JR-T-077 rule 1: the virtual leader shift is full + length at the zone start, 0 at the merge");
                Check(Math.Abs(ZipPlanner.RampSlope(60f, zone, full, L) - (full + L) / zone) < 1e-5f && ZipPlanner.RampSlope(-1f, zone, full, L) == 0f
                    && ZipPlanner.RampSlope(zone + 1f, zone, full, L) == 0f, "JR-T-077: ramp slope (feed-forward) inside the zone only");
            }

            // rule 2: stock-tightest safety time = GetDrivingStyle 0.3 - 0.2 (pinned against the decomp when present and the nav copy)
            {
                Check(ZipStock.FollowSafetyTime == 0.1f && Math.Abs(ZipStock.FollowSafetyTime - (ZipSimGame.SafetyMean - ZipSimGame.SafetyAmp)) < 1e-6f,
                    "JR-T-077 rule 2: the planner's safety time is the least careful driver's 0.3 - 0.2 = 0.1 s");
                Check(Math.Abs(ZipStock.FollowSafeTimeStep - (4f / 15f + 0.1f)) < 1e-6f, "JR-T-077 rule 2: safeTimeStep = 4/15 + 0.1 s");
                string root = RepoRoot();
                string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
                Check(nav.Contains("VehicleUtils.GetDrivingStyle(") && nav.Contains("carLaneSpeedIterator.m_SafeTimeStep = num + safetyTime;"),
                    "JR-T-077 rule 2: the nav copy takes safetyTime from the game's VehicleUtils.GetDrivingStyle (not copied)");
                string vu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Code", "decomp", "yb-2026-11-13", "full", "Game.Vehicles", "VehicleUtils.cs");
                if (File.Exists(vu))
                    Check(File.ReadAllText(vu).Contains("math.select(new float2(0.3f, 0.2f), new float2(0.2f, 0.1f), isBicycle);"),
                        "JR-T-077 rule 2: decomp GetDrivingStyle safetyTime = 0.3 + 0.2 sin(x) (a stock change breaks this pin)");
                // StockGapFor generalises StockGap (equal speeds) and is the smallest gap at which StockSpeed allows the follower its speed
                bool ok = true;
                foreach (float vl in new[] { 3f, 8f, 13.89f })
                    foreach (float vf in new[] { 2f, 8f, 13.89f })
                    {
                        float g = ZipStock.StockGapFor(vf, vl, 15f, 15f);
                        if (g > ZipStock.StockStopMargin + 1e-3f && Math.Abs(ZipStock.StockSpeed(g, vl, 15f, 15f) - vf) > 1e-2f) ok = false;
                        if (vf == vl && Math.Abs(g - ZipStock.StockGap(vl, 15f, 15f)) > 1e-5f) ok = false;
                    }
                Check(ok, "JR-T-077: StockGapFor(vF, vL) inverts StockSpeed; = StockGap at equal speeds");
            }

            // R3: short zones limit the full gap to what the follower can open from level at the easing rate
            {
                float g30 = ZipPlanner.ZoneGap(9.11f, 30f, 10f, L, 1.2f);
                Check(Math.Abs(ZipPlanner.ZoneReach(30f, 10f, L, 1.2f) - (1.2f * 9f / 4f - L)) < 1e-4f, "JR-T-077 R3: 30 m at 10 m/s, 1.2 m/s^2 -> rate (zone/v)^2 / 4 - length");
                Check(g30 == 0f, "JR-T-077b (review A5): the gap asked for at the merge is never below bumper-to-bumper (never side by side)");
                Check(Math.Abs(ZipPlanner.ZoneGap(9.11f, 60f, 10f, L, 1.2f) - (1.2f * 36f / 4f - L)) < 1e-4f, "JR-T-077 R3: 60 m at 10 m/s opens rate (zone/v)^2 / 4 - length");
                Check(ZipPlanner.ZoneGap(9.11f, 200f, 13.89f, L, 1.2f) == 9.11f && ZipPlanner.ZoneGap(9.11f, 0f, 13.89f, L, 1.2f) == 9.11f,
                    "JR-T-077 R3: long zones (and no zone) keep the full gap");
            }

            // R5 / extrapolation: slices and the seen gap
            {
                Check(ZipPlanner.FramesSinceMove(100, 99) == 1 && ZipPlanner.FramesSinceMove(100, 100 % 16) == 16 && ZipPlanner.FramesSinceMove(17, 0) == 1,
                    "JR-T-077: frames since a car's last move (it moves in frames f % 16 == slice, before this frame's navigation)");
                Check(Math.Abs(ZipPlanner.DistanceNow(10f, 6f, 10) - 9f) < 1e-5f && ZipPlanner.DistanceNow(0.5f, 6f, 16) == 0f
                    && Math.Abs(ZipPlanner.Advance(-2f, 6f, 10) + 3f) < 1e-5f, "JR-T-077: distances brought to the plan's frame");
                Check(Math.Abs(ZipPlanner.SeenLag(12f, 10, 4) - 12f * 6f / 60f) < 1e-5f && Math.Abs(ZipPlanner.SeenLag(12f, 4, 10) - 12f * 10f / 60f) < 1e-5f
                    && ZipPlanner.SeenLag(12f, 0, 4) == 0f, "JR-T-077 R5: the follower sees the leader's position ((movedL - movedF) & 15) frames old");
            }

            // R1: anchor choice and when it leads
            {
                var t = new ZipAnchorTrack();
                Check(!t.Offer(1, 0, 2f) && !t.Valid, "JR-T-077 R1: a car not yet past the merge point is no anchor");
                Check(t.Offer(1, 0, -3f) && t.Id == 1 && t.Lane == 0, "JR-T-077 R1: the first car past the merge point anchors");
                Check(!t.Offer(2, 1, -5f) && t.Id == 1, "JR-T-077 R1: an older crossing (further past) does not replace the latest");
                Check(t.Offer(3, 1, -0.5f) && t.Id == 3 && t.Lane == 1, "JR-T-077 R1: the latest crossing (nearest the merge point) wins");
                Check(t.Keep(-2f) && t.Distance == -2f, "JR-T-077 R1: the anchor is kept while it drives on past the merge point");
                Check(!t.Keep(1f) && !t.Keep(-1f), "JR-T-077 R1: dropped when it reads before the merge point or nearer to it (left the target lane)");
                var a = new ZipAnchor { Valid = true, Lane = 1, Distance = -6f, Length = L };
                Check(ZipPlanner.AnchorApplies(a, 0, 9.11f) && !ZipPlanner.AnchorApplies(a, 1, 9.11f),
                    "JR-T-077 R1: the anchor leads the first car of another lane only (same lane = the game's own following)");
                a.Distance = -(9.11f + ZipPlanner.AnchorMargin + L + 0.1f);
                Check(!ZipPlanner.AnchorApplies(a, 0, 9.11f), "JR-T-077 R1: an anchor more than full gap + margin past the merge no longer leads");
            }

            // rule 4: level cars keep their order within a car length; a real pass beyond it drops the lock
            {
                var z = new ZipState();
                long[] idA = { 1 }, idB = { 2 };
                float[] len = { L }, brk = { 15f }, zone = { 120f, 120f };
                Func<float, float, IList<float>[]> D = (da, db) => new IList<float>[] { new[] { da }, new[] { db } };
                var ids = new IList<long>[] { idA, idB };
                var sp = new IList<float>[] { new[] { 12f }, new[] { 12f } };
                var ln = new IList<float>[] { len, len };
                var br = new IList<float>[] { brk, brk };
                z.Step(D(80f, 80.3f), ids, sp, ln, br, zone, true, 4f, 1.2f, false, false);
                long leader = z.LockedLeader(1, 2);
                Check(leader != 0, "JR-T-077 rule 4: two near-level cars lock an order");
                long follower = leader == 1 ? 2 : 1;
                // the follower drifts 3 m ahead (within a car length): same order, no drop / reverse
                float dl = 78f, df = 75f;
                z.Step(leader == 1 ? D(dl, df) : D(df, dl), ids, sp, ln, br, zone, true, 4f, 1.2f, false, false);
                Check(z.LockedLeader(1, 2) == leader && z.DroppedThisStep == 0 && z.ReversedThisStep == 0,
                    "JR-T-077 rule 4: a follower up to one car length ahead keeps the order (no drop / reverse churn)");
                // a real pass beyond one car length drops the lock
                dl = 76f; df = 70f;
                z.Step(leader == 1 ? D(dl, df) : D(df, dl), ids, sp, ln, br, zone, true, 4f, 1.2f, false, false);
                Check(z.LockedLeader(1, 2) != leader || z.DroppedThisStep > 0, "JR-T-077 rule 4: a pass beyond one car length drops / reorders");
                Check(ZipState.BreakMetres == L && ZipState.HoldMetres == L && ZipState.ReverseHold == -L && ZipState.LevelBand == L,
                    "JR-T-077 rule 4: break / hold / reverse / level band = one car length");
            }

            // rule 3: the no-overtaking cap keeps a held follower at most level (equilibrium at level in the stock rule)
            {
                float vl = 12f;
                float level = -L;
                Check(Math.Abs(ZipPlanner.NoPass(level, vl, L, 15f, 15f) - vl) < 0.05f, "JR-T-077 rule 3: no-pass cap = the leader's speed when level");
                Check(ZipPlanner.NoPass(level - 2f, vl, L, 15f, 15f) < vl && ZipPlanner.NoPass(level + 2f, vl, L, 15f, 15f) > vl,
                    "JR-T-077 rule 3: below the leader's speed when ahead of level, above it when behind");
            }

            // JR-T-077b lead-in: the zone entry is shaped before the zone (anticipation, not a rate-limited no-pass cap)
            {
                Check(Math.Abs(ZipPlanner.PreZone(13.89f, 1.2f) - 13.89f * 13.89f / 2.4f) < 1e-3f && ZipPlanner.PreZone(13.89f, 0f) == 0f
                    && ZipPlanner.PreZone(TurnLogic.None, 1.2f) == ZipPlanner.PreZoneMax,
                    "JR-T-077b: lead-in = limit^2 / (2 rate), at most PreZoneMax, none without easing");
                float zone = 120f, full = 9.11f, slope = (full + L) / zone;
                Check(Math.Abs(ZipPlanner.LeadShift(60f, zone, full, L) - ZipPlanner.Shift(60f, zone, full, L)) < 1e-5f
                    && Math.Abs(ZipPlanner.LeadShift(zone + 40f, zone, full, L) - (full + L + 40f * slope)) < 1e-3f,
                    "JR-T-077b: the ramp continues over the lead-in (same as the zone ramp inside the zone)");
                Check(Math.Abs(ZipPlanner.LeadSlope(zone + 40f, zone, full, L) - slope) < 1e-6f && ZipPlanner.LeadSlope(0f, zone, full, L) == 0f
                    && ZipPlanner.LeadShift(zone + 40f, 0f, full, L) == 0f,
                    "JR-T-077b: feed-forward drift over the lead-in; no zone = no ramp");

                // a held follower before the zone gets no no-pass cap; the same pair inside the zone does
                Func<float, float, float> capOf = (dLead, dFol) =>
                {
                    var order = new List<int> { 0, 1 };
                    var dist = new IList<float>[] { new[] { dLead }, new[] { dFol } };
                    var spd = new IList<float>[] { new[] { 13.89f }, new[] { 13.89f } };
                    var len = new IList<float>[] { new[] { L }, new[] { L } };
                    var ids = new IList<long>[] { new long[] { 1 }, new long[] { 2 } };
                    var caps = new[] { new List<float>(), new List<float>() };
                    var gaps = new[] { new List<float>(), new List<float>() };
                    int[] work = null;
                    ZipPlanner.Plan(order, dist, spd, len, new[] { 13.89f, 13.89f }, new[] { zone, zone }, new List<bool> { false, true }, default, null, ids, null,
                        new ZipEase(), true, 4f / 60f, 4f, 1.2f, ZipPlanner.NavEvalPeriod, caps, gaps, ref work);
                    return caps[1][0];
                };
                // follower 3 m ahead of level: inside the zone the no-pass cap binds at once, before the zone the ramp only
                // asks for the easing step
                float inZone = capOf(100f, 97f), before = capOf(170f, 167f);
                Check(inZone < 13.89f - 1f, $"JR-T-077b: inside the zone a follower ahead of level is capped by no-pass ({inZone:0.00})");
                Check(before == TurnLogic.None || before >= 13.89f - 1.2f * ZipPlanner.NavEvalPeriod - 0.01f,
                    $"JR-T-077b: before the zone it eases at most at the easing rate, no no-pass step ({before:0.00})");

                // ZipState.LeadIn: before the zone a follower locks only near level; one far behind stays unlocked
                var z = new ZipState();
                float[] zoneArr = { zone, zone };
                var ids2 = new IList<long>[] { new long[] { 1 }, new long[] { 2 } };
                var sp2 = new IList<float>[] { new[] { 13.89f }, new[] { 13.89f } };
                var ln2 = new IList<float>[] { new[] { L }, new[] { L } };
                var br2 = new IList<float>[] { new[] { 15f }, new[] { 15f } };
                z.Step(new IList<float>[] { new[] { 150f }, new[] { 150.5f } }, ids2, sp2, ln2, br2, zoneArr, true, 4f, 1.2f, false, false);
                Check(z.LockedLeader(1, 2) != 0, "JR-T-077b: a near-level pair locks over the lead-in");
                var z2 = new ZipState();
                z2.Step(new IList<float>[] { new[] { 150f }, new[] { 190f } }, ids2, sp2, ln2, br2, zoneArr, true, 4f, 1.2f, false, false);
                Check(z2.LockedLeader(1, 2) == 0, "JR-T-077b: a follower far behind does not lock before the zone");
                // without the floor a leader past the merge keeps moving in its follower's gap
                Check(ZipPlanner.Advance(0.5f, 6f, 16) < 0f, "JR-T-077b: planner distances extrapolate past the merge point (no 0 floor)");
            }

            // JR-T-077c owner O3: crash-free gap = stock standstill distance + closing term at the firm limit (pinned to the nav copy)
            {
                string root = RepoRoot();
                Check(File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarLaneSpeedIterator.cs")).Contains("float num = math.select(0.9f, 0.4f, m_IsBicycle);"),
                    "JR-T-077c O3: stock stop margin 0.9 m (JRCarLaneSpeedIterator CheckCurrentLane)");
                Check(File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs")).Contains(
                    "carLaneSpeedIterator.m_DistanceOffset = math.select(0f, math.max(-0.5f, -0.5f * math.lengthsq(1.5f - num2)), num2 < 1.5f);"),
                    "JR-T-077c O3: standstill distance offset 0.5 m (JRCarNavigationSystem m_DistanceOffset)");
                Check(ZipStock.StockStopMargin == 0.9f && ZipStock.StandstillOffset == 0.5f && Math.Abs(ZipStock.StandstillGap - 1.4f) < 1e-6f,
                    "JR-T-077c O3: StandstillGap = 0.9 + 0.5 = 1.4 m");
                Check(ZipStock.FirmBrake == 2.5f && ZipStock.FirmBrake < 3f, "JR-T-077c F1: firm limit 2.5 m/s^2 < the 3 m/s^2 hard brake");
                Check(Math.Abs(ZipStock.CrashFreeGap(10f, 10f) - 1.4f) < 1e-5f && Math.Abs(ZipStock.CrashFreeGap(10f, 5f) - (1.4f + 75f / 5f)) < 1e-4f
                    && Math.Abs(ZipStock.CrashFreeGap(5f, 10f) - 1.4f) < 1e-5f, "JR-T-077c O3: crash-free gap = 1.4 + max(0, (vF^2 - vL^2) / (2 * 2.5))");
                Check(ZipPlanner.FullGap(true, 3f, 12f, 12f) == ZipStock.CrashFreeGap(12f, 12f) && ZipPlanner.FullGap(false, 3f, 12f, 12f) == 3f,
                    "JR-T-077c O3: full gap = crash-free with the game's following distance, else the slider");
                Check(Math.Abs(ZipPlanner.EaseGap(true, 3f, 12f, 12f, 15f, 15f) - Math.Max(ZipStock.StockGap(12f, 15f, 15f), ZipStock.CrashFreeGap(12f, 12f))) < 1e-4f
                    && ZipPlanner.EaseGap(true, 3f, 14f, 6f, 15f, 15f) >= ZipStock.CrashFreeGap(14f, 6f) && ZipPlanner.EaseGap(false, 3f, 12f, 12f, 15f, 15f) == 3f,
                    "JR-T-077c owner ruling 1: an easing car aims for the game's following gap, never below crash-free (OFF: the slider)");
                Check(ZipPlanner.FloorGap(true, 14f, 12f) == ZipStock.CrashFreeGap(14f, 12f) && ZipPlanner.FloorGap(false, 14f, 12f) == 0f
                    && Math.Max(ZipPlanner.ZoneGap(ZipStock.CrashFreeGap(14f, 12f), 30f, 14f, L, 1.2f), ZipPlanner.FloorGap(true, 14f, 12f)) >= ZipStock.CrashFreeGap(14f, 12f),
                    "JR-T-077c O3: the short-zone limit never takes the target below the crash-free gap");
            }

            // JR-T-077c owner F1: a waiting front car (< 3 m/s within 30 m) gets the next slot; an approaching car leaves it
            {
                float[] len2 = { L, L }, brk2 = { 15f, 15f }, len1 = { L }, brk1 = { 15f }, zone = { 120f, 120f };
                Func<float[], float[], float[], float[], ZipState> Run = (d0, v0, d1, v1) =>
                {
                    var z = new ZipState();
                    var ids = new IList<long>[] { d0.Length == 2 ? new long[] { 1, 3 } : new long[] { 1 }, new long[] { 2 } };
                    var dist = new IList<float>[] { d0, d1 };
                    var sp = new IList<float>[] { v0, v1 };
                    var ln = new IList<float>[] { d0.Length == 2 ? len2 : len1, len1 };
                    var br = new IList<float>[] { d0.Length == 2 ? brk2 : brk1, brk1 };
                    z.Step(dist, ids, sp, ln, br, zone, true, 4f, 1.2f, false, false);
                    return z;
                };
                // (JR-T-077c owner ruling 2: lane 0 now starts at 30 m, behind the waiting car; it was at 20 m, nearer the merge)
                ZipState far = Run(new[] { 30f, 40f }, new[] { 5f, 5f }, new[] { 25f }, new[] { 0.5f });
                Check(far.WaitLane == 1 && far.WaitLeader == 2 && far.Order.Count > 0 && far.Order[0] == 1,
                    "JR-T-077c F1: the waiting front car goes first; the approaching car (can still slow at the firm limit) leaves it the slot");
                Check(far.Firm.Count > 1 && far.Firm[1], "JR-T-077c F1: the car leaving the slot may brake firmly (Firm)");
                ZipState close = Run(new[] { 8f }, new[] { 12f }, new[] { 10f }, new[] { 0.5f });
                Check(close.WaitLane == 1 && close.Order.Count > 1 && close.Order[0] == 0 && close.Order[1] == 1,
                    "JR-T-077c F1: an approaching car that cannot stop or drop behind at the firm limit goes first (committed), the waiting car next");
                ZipState nearer = Run(new[] { 20f, 40f }, new[] { 5f, 5f }, new[] { 25f }, new[] { 0.5f });
                Check(nearer.WaitLane == 1 && nearer.Order.Count > 2 && nearer.Order[0] == 0 && nearer.Order[1] == 1 && nearer.Order[2] == 0,
                    "JR-T-077c owner ruling 2 (closest-first): an other-lane car nearer the merge than the waiting car goes first (the one allowed car), the waiting car next");
                ZipState moving = Run(new[] { 40f }, new[] { 10f }, new[] { 5f }, new[] { 3.5f });
                Check(moving.WaitLane < 0, "JR-T-077c F1: a front car at 3 m/s or more is not waiting");
                ZipState farCar = Run(new[] { 40f }, new[] { 10f }, new[] { 31f }, new[] { 0.5f });
                Check(farCar.WaitLane < 0, "JR-T-077c F1: a slow front car more than 30 m from the merge is not waiting");
                Check(ZipState.WaitWithin == 30f && ZipState.WaitSpeed == 3f, "JR-T-077c F1: waiting = front car < 3 m/s within 30 m (the gate's definition)");
                Check(ZipState.IsWaiting(2.9f, 13.9f) && !ZipState.IsWaiting(2.9f, 3f) && ZipState.IsWaiting(1.4f, 3f) && ZipState.IsWaiting(0.05f, 0.08f)
                    && ZipState.IsWaiting(2.9f, 0f) && !ZipState.IsWaiting(3f, 13.9f),
                    "JR-T-077c (main ruling 29 Nov): waiting = slower than min(3 m/s, half the lane's free speed) or stopped; a 3 m/s crawl lane is not waiting at its own speed");
                {
                    var z = new ZipState();
                    z.FreeSpeed = new[] { 13.9f, 3f };
                    var ids = new IList<long>[] { new long[] { 1 }, new long[] { 2 } };
                    z.Step(new IList<float>[] { new[] { 40f }, new[] { 10f } }, ids, new IList<float>[] { new[] { 10f }, new[] { 2.8f } },
                        new IList<float>[] { len1, len1 }, new IList<float>[] { brk1, brk1 }, zone, true, 4f, 1.2f, false, false);
                    Check(z.WaitLane < 0, "JR-T-077c (main ruling 29 Nov): a front car at 2.8 m/s on a 3 m/s lane is not waiting (ZipState.FreeSpeed)");
                }
            }

            // scenario checks in the simulator (fast): no upstream stall, no order violation, both lanes keep moving
            foreach (string name in new[] { "a_", "d_", "f_" })
            {
                ScenarioSpec s = ZipSimScenarios.Find(name);
                Metrics on = new ZipSimulator(s, true).Run(), off = new ZipSimulator(ZipSimScenarios.Find(name), false).Run();
                Check(on.StallVehSec <= ZipSimCriteria.StallTolerance, $"JR-T-077 {s.Name}: two-lane queue does not stall upstream while the merge is free ({on.StallVehSec:0.0} veh-s)");
                Check(on.Throughput >= off.Throughput * 0.97, $"JR-T-077 {s.Name}: both lanes keep moving (throughput {on.Throughput:0.0} vs stock {off.Throughput:0.0}/min)");
                Check(on.OrderViolations <= Math.Max(1.0, ZipSimCriteria.OvertakesPerCar * on.Through),
                    $"JR-T-077 {s.Name}: no follower gets ahead of its ordered leader ({on.OrderViolations} order violations)");
                Check(on.GapMin == float.MaxValue || on.GapMin >= 0f, $"JR-T-077 {s.Name}: never side by side at the merge (min gap {on.GapMin:0.00})");
            }

            // JR-T-077d (owner N1): necessary speed + reach under the braking ceiling
            {
                const float len = 4.5f, G = 5f, c = 2.5f, dt = 16f / 60f;
                Check(ZipPlanner.GentleRate == 1.2f && ZipPlanner.Horizon == 1f && ZipPlanner.LaunchAccel == ZipState.WaitLaunch,
                    "JR-T-077d: gentle reference 1.2 m/s2 (reach only), horizon 1 s, launch credit <= the F1 launch 1.5 m/s2");
                // already slow enough: never reduced (merge fast)
                float slow = ZipPlanner.Necessary(100f, 8f, ZipPlanner.Lead.Hold(20f, 10f), len, 20f, false, G, 15f, 15f, 0f, false, c);
                Check(slow >= 8f, $"JR-T-077d: a car slow enough is not reduced (need {slow:0.00} >= 8)");
                // hold-speed solution: a car that need not slow (v 0, a rise is credited at once) gets the highest v whose
                // arrival at t = d / v leaves exactly the required gap G + (v² - vL²) / (2 * 2.5) behind a 10 m/s leader at the merge point
                float need = ZipPlanner.Necessary(100f, 0f, ZipPlanner.Lead.Hold(0f, 10f), len, 20f, false, G, 15f, 15f, 0f, false, c);
                float tArr = 100f / need, gapArr = 10f * tArr - len, req = G + Math.Max(0f, need * need - 100f) / (2f * 2.5f);
                Check(need > 10f && need < 20f && Math.Abs(gapArr - req) < 0.05f, $"JR-T-077d: necessary speed = highest hold speed arriving with the required gap ({need:0.00} m/s, gap {gapArr:0.00} vs {req:0.00})");
                // a faster car slows over the horizon: its own slowing is part of the check, so it must aim lower than the hold solution
                float needFast = ZipPlanner.Necessary(100f, 20f, ZipPlanner.Lead.Hold(0f, 10f), len, 20f, false, G, 15f, 15f, 0f, false, c);
                Check(needFast < need, $"JR-T-077d: a faster car's own slowing is counted (need {needFast:0.00} < {need:0.00})");
                // a leader that never moves: stop the standstill gap behind it, along the merged lane, at the gentle rate
                float stop = ZipPlanner.Necessary(10f, 0f, ZipPlanner.Lead.Hold(-20f, 0f), len, 20f, false, G, 15f, 15f, 0f, false, c);
                Check(Math.Abs(stop - (float)Math.Sqrt(2f * 1.2f * (10f + 20f - len - G))) < 0.01f, $"JR-T-077d: stopped leader -> stop profile to the standstill gap ({stop:0.00} m/s)");
                // firm (F1): the crash-free gap only, so never lower than the eased follower's need
                float soft = ZipPlanner.Necessary(60f, 12f, ZipPlanner.Lead.Hold(30f, 12f), len, 20f, true, G, 15f, 15f, 0f, false, c);
                float firm = ZipPlanner.Necessary(60f, 12f, ZipPlanner.Lead.Hold(30f, 12f), len, 20f, true, G, 15f, 15f, 0f, true, c);
                Check(firm >= soft, $"JR-T-077d: a firm follower aims for the crash-free gap only (need {firm:0.00} >= eased {soft:0.00})");
                // reach: rise at once; fall at (v_e - need) / horizon, at most the ceiling
                Check(ZipPlanner.Approach(10f, 12f, c, dt) == 12f, "JR-T-077d: the eased speed rises at once with the necessary speed");
                Check(Math.Abs(ZipPlanner.Approach(10f, 9.5f, c, dt) - (10f - 0.5f * dt)) < 1e-4f, "JR-T-077d: a small reduction is soft ((v_e - need) / 1 s)");
                Check(Math.Abs(ZipPlanner.Approach(10f, 0f, c, dt) - (10f - c * dt)) < 1e-4f, "JR-T-077d: a big reduction is capped at the ceiling");
                // JR-T-077e (main D2): re-acceleration dead band: rise only when need >= v_e + 0.5 m/s for one nav period (16
                // frames); falls immediate; no hold below the car's own speed; released only at the lane limit once eased
                {
                    float pdt = 4f / ZipPlanner.FramesPerSecond, per = ZipPlanner.NavEvalPeriod, lim = 20f;
                    Check(ZipPlanner.RiseBand == 0.5f && ZipPlanner.RiseHold == ZipPlanner.NavEvalPeriod && ZipPlanner.NavEvalFrames == 16,
                        "JR-T-077e: rise band 0.5 m/s held one nav period (16 frames)");
                    var ze = new ZipEase();
                    float Pass(float nd, float vv)
                    {
                        ze.Begin();
                        ze.Observe(7, vv, pdt);
                        float r = ZipPlanner.Reach(ze, 7, nd, vv, lim, pdt, c, per);
                        ze.End();
                        return r;
                    }
                    // a fresh car is capped at its need at once (no rise to wait for), eased at v from then on
                    Check(Pass(9f, 10f) < 10f, "JR-T-077e: a fresh car above its need is capped");
                    ze.Clear();
                    Check(Pass(10.2f, 10f) == 10.2f, "JR-T-077e: a fresh car below its need gets the need at once");
                    ze.Clear();
                    Pass(9.9f, 10f); ze.SetEased(7, 10f);
                    // inside the band: kept, however long
                    bool kept = true;
                    for (int i = 0; i < 20; i++) kept &= Pass(10.4f, 10f) == 10f;
                    Check(kept, "JR-T-077e: a rise below 0.5 m/s keeps the eased speed");
                    // a real rise: kept for 16 frames (4 passes of 4 frames after the first), taken at the 5th
                    float a1 = Pass(11f, 10f), a2 = Pass(11f, 10f), a3 = Pass(11f, 10f), a4 = Pass(11f, 10f), a5 = Pass(11f, 10f);
                    Check(a1 == 10f && a2 == 10f && a3 == 10f && a4 == 10f && a5 == 11f, $"JR-T-077e: a rise >= 0.5 m/s is taken after one nav period ({a1} {a2} {a3} {a4} {a5})");
                    // a break in the rise restarts the period
                    ze.SetEased(7, 11f);
                    float b1 = Pass(12f, 11f), b2 = Pass(12f, 11f), b3 = Pass(11.2f, 11f), b4 = Pass(12f, 11f), b5 = Pass(12f, 11f), b6 = Pass(12f, 11f), b7 = Pass(12f, 11f), b8 = Pass(12f, 11f);
                    Check(b1 == 11f && b2 == 11f && b3 == 11f && b4 == 11f && b7 == 11f && b8 == 12f, $"JR-T-077e: a broken rise restarts its nav period ({b1} {b2} {b3} {b4} {b5} {b6} {b7} {b8})");
                    // falls stay immediate (soft (v_e - need) / 1 s, at most the ceiling)
                    float f1 = Pass(11.5f, 12f);
                    Check(Math.Abs(f1 - (12f - 0.5f * pdt)) < 1e-4f, $"JR-T-077e: a fall is immediate ({f1:0.000})");
                    // while a rise waits, never held below the car's own speed where the need allows it
                    ze.SetEased(7, 10f);
                    Check(Pass(10.4f, 10.3f) == 10.3f && Pass(11.5f, 10.6f) == 10.6f, "JR-T-077e: a waiting rise holds no lower than the car's own speed");
                    // a taken rise above v + margin but below the limit stays eased (no release, no full-rate overshoot)
                    ze.SetEased(7, 10f); ze.RiseReset(7);
                    float t = 0f;
                    for (int i = 0; i < 5; i++) t = Pass(15f, 10f);
                    float tn = Pass(15f, 10f), mg = ZipPlanner.ReleaseMargin(per);
                    Check(t == 15f && Math.Abs(tn - (10f + mg)) < 1e-4f,
                        $"JR-T-077e: a taken rise below the limit stays eased ({t}), then sits the release margin above the car ({tn:0.000})");
                    // the lane limit releases: inside the band, or once the rise is taken
                    ze.SetEased(7, 19.8f);
                    Check(Pass(20f, 19.8f) == TurnLogic.None, "JR-T-077e: inside the band at the lane limit -> released");
                    Pass(15f, 15f); ze.SetEased(7, 15f);
                    float r1 = 0f;
                    for (int i = 0; i < 5; i++) r1 = Pass(20f, 15f);
                    Check(r1 == TurnLogic.None, "JR-T-077e: a taken rise to the lane limit -> released");
                }
                // leader prediction: an uncapped first car is credited only the acceleration it is seen making, for one horizon
                var fr = ZipPlanner.Lead.Free(50f, 5f, 6f, 20f);
                Check(Math.Abs(fr.A - 1f) < 1e-4f && Math.Abs(fr.VMax - 7f) < 1e-4f && Math.Abs(fr.Travel(1f) - 5.5f) < 1e-4f && Math.Abs(fr.Travel(10f) - 68f) < 1e-3f,
                    "JR-T-077d: seen acceleration (6 - 5) / 1 s credited up to 7 m/s, travel 5.5 m in 1 s, 68 m in 10 s");
                var cruise = ZipPlanner.Lead.Free(50f, 10f, 10f, 20f);
                Check(cruise.A == 0f && cruise.Travel(4f) == 40f && ZipPlanner.Lead.Hold(0f, 0f).Stationary, "JR-T-077d: a cruising first car is credited no acceleration; a stopped hold never moves");
                // the setting: same key, new meaning, migration of the old default
                Check(ZipperLimits.EasingRateDefault == 2.5f && ZipperLimits.EasingRateMin == 1f && ZipperLimits.EasingRateMax == 3f && ZipperLimits.EasingRateOldDefault == 1.2f,
                    "JR-T-077d: Strongest braking for merging 2.5 m/s2 (1-3); the old default 1.2 recorded for the migration");
                Check(JunctionRules.Core.ZipperSettingsMigration.Current == 3 && JunctionRules.Core.ZipperSettingsMigration.BrakingCeilingSince == 3
                    && JunctionRules.Core.ZipperSettingsMigration.BrakingCeiling(2, 1.2f, 1.2f, 2.5f) == 2.5f
                    && JunctionRules.Core.ZipperSettingsMigration.BrakingCeiling(0, 1.21f, 1.2f, 2.5f) == 2.5f
                    && JunctionRules.Core.ZipperSettingsMigration.BrakingCeiling(2, 1.5f, 1.2f, 2.5f) == 1.5f
                    && JunctionRules.Core.ZipperSettingsMigration.BrakingCeiling(3, 1.2f, 1.2f, 2.5f) == 1.2f
                    && JunctionRules.Core.ZipperSettingsMigration.BrakingCeiling(1, float.NaN, 1.2f, 2.5f) == 2.5f,
                    "JR-T-077d: schema 3: an older save's 1.2 counts as unset (-> 2.5); another value or a schema-3 save keeps its own");
            }

            // game side mirrors the simulator's planner inputs (and no temporary switches remain)
            {
                string root = RepoRoot();
                string ps = File.ReadAllText(Path.Combine(root, "JunctionRules", "Zipper", "ZipperPlannerSystem.cs"));
                Check(ps.Contains("rt.Zip.Step(rt.Dist, rt.Ids, rt.Speeds, rt.Lengths, rt.Brakings, rt.Reach, stockGap,"),
                    "JR-T-077 game: Step gets each source's zone (rule 5 feasibility on the ramp)");
                Check(ps.Contains("ZipPlanner.Plan(order, rt.Dist, rt.Speeds, rt.Lengths, rt.Limit, rt.Reach, rt.Zip.Held, rt.Zip.Firm, anchor, rt.Moved, rt.Ids, rt.Brakings,"),
                    "JR-T-077 game: Plan gets zone, held, anchor and moved (the simulator's full overload)");
                Check(ps.Contains("GetSharedComponent<UpdateFrame>(car).m_Index") && ps.Contains("ZipPlanner.Advance(cars[k].Dist, cars[k].Speed, cars[k].Moved)"),
                    "JR-T-077 game: distances extrapolated by each car's UpdateFrame slice (JR-T-077b: no 0 floor, as the simulator)");
                // JR-T-077b lead-in, the game twin of ZipSimulator.ScanReach
                Check(ps.Contains("rt.ScanTo[i] = lookAhead + ZipPlanner.PreZone(rt.Limit[i], ZipPlanner.GentleRate);") && ps.Contains("rt.Reach[i] = Math.Min(walked, lookAhead);")
                    && ps.Contains("if (d > rt.ScanTo[i] || !HeadsInto(em, car, lane)) continue;"),
                    "JR-T-077b game: cars scanned over the lead-in (plan from + PreZone, walk stops at the junction), zone = walk cut at plan from");
                // JR-T-077c review F1: game twins pinned
                Check(ps.Contains("rt.Zip.FreeSpeed = rt.Limit;"), "JR-T-077c game: the F1 free speed is the lane limit (twin of the simulator's FreeSpeed)");
                Check(ps.Contains("m_StartNode.Equals(em.GetComponentData<Game.Net.Lane>(source).m_EndNode)"),
                    "JR-T-077b game: a car past the merge point counts only on the lane continuing from the source's end (PastMerge)");
                string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
                Check(set.Contains("ZipperSettingsMigration.BrakingCeiling(from, ceilingBefore, ZipperLimits.EasingRateOldDefault, ZipperLimits.EasingRateDefault)")
                    && set.Contains("\"Strongest braking for merging (m/s²)\""), "JR-T-077d game: the setting is labelled Strongest braking for merging and migrated once (schema 3)");
                bool clean = true;
                foreach (string f in Directory.GetFiles(Path.Combine(root, "JunctionRules", "Zipper"), "*.cs", SearchOption.AllDirectories))
                    // JR-T-083: the live trace's switch (ZipperTrace.cs, env JR_ZIP_TRACE*) is the one deliberate developer switch
                    if (Path.GetFileName(f) != "ZipperTrace.cs" && File.ReadAllText(f).Contains("GetEnvironmentVariable(\"JR_")) clean = false;
                foreach (string f in Directory.GetFiles(Path.Combine(root, "tests", "JunctionRules.Tests", "ZipSim"), "*.cs"))
                {
                    string t = File.ReadAllText(f);
                    if (t.Contains("\"JR_DBG\"") || t.Contains("\"JR_EX\"") || t.Contains("\"JR_SEEN\"")) clean = false;
                }
                Check(clean, "JR-T-077: no temporary JR_* switches or debug prints in the zipper or the simulator");
            }
        }
    }
}
