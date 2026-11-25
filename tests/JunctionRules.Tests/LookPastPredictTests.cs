using System;
using System.Collections.Generic;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-027 (owner rule 20 Nov 2026, 1.2.0): the box look-past predicts each vehicle ahead from what is visibly ahead: a
    /// vehicle moving away carries on and stops only at the back of a visible standing queue / standing vehicle or a red stop
    /// line. The scenario set and the look-past scenes, with the models' stop point SEEN while closed (as the job sees a red
    /// light), off vs on.
    /// </summary>
    internal static partial class Program
    {
        private struct VisibleStopTotals
        {
            public int SetViolOff, SetViolOn, SetNoseOn, PausesOff, PausesOn, NeedOff, NeedOn, StoodOff, StoodOn, StoodLook, StoodLookDead;
            public bool Drained;
        }

        private static VisibleStopTotals VisibleStopRuns(bool print)
        {
            var t = new VisibleStopTotals { Drained = true };
            s_SimStopVisible = true;
            try
            {
                for (int seed = 1; seed <= 20; seed++)
                    foreach (int which in new[] { 0, 1, 2 })
                    {
                        SimLane Make() => which == 0 ? Alderwood(ExitBands.MergeGapMetres) : which == 1 ? Alderbrook(ExitBands.MergeGapMetres) : Chained(ExitBands.MergeGapMetres);
                        var on = SimRun(Make(), seed, true, 2400, 2400, true, false, out _, true);
                        var off = SimRun(Make(), seed, true, 2400, 2400, false, false, out _, true);
                        t.SetViolOff += off.violations; t.SetViolOn += on.violations; t.SetNoseOn += on.nose;
                        t.Drained &= on.drained && off.drained;
                    }
                foreach (LpScene sc in LpScenes())
                {
                    int pOff = 0, pOn = 0, nOff = 0, nOn = 0, sOff = 0, sOn = 0, sLook = 0;
                    for (int seed = 1; seed <= 20; seed++)
                    {
                        LpResult off = LpRun(sc, seed, false);
                        LpResult on = LpRun(sc, seed, true);
                        pOff += off.Pauses; nOff += off.Needless; sOff += off.StoodSteps;
                        pOn += on.Pauses; nOn += on.Needless; sOn += on.StoodSteps; sLook += on.StoodLook;
                        t.Drained &= on.Drained && off.Drained;
                    }
                    if (print) Console.WriteLine($"  seen stop, scene '{sc.Name}': pauses {pOff} -> {pOn}, needless {nOff} -> {nOn}, stood in box {sOff} -> {sOn} (let in by the look-past {sLook})");
                    t.PausesOff += pOff; t.PausesOn += pOn; t.NeedOff += nOff; t.NeedOn += nOn; t.StoodOff += sOff; t.StoodOn += sOn;
                    if (sc.HardStop) t.StoodLookDead += sLook; else t.StoodLook += sLook;
                }
            }
            finally { s_SimStopVisible = false; s_SimStopAt = float.NaN; }
            if (print)
            {
                Console.WriteLine($"  seen stop, box scenario set (60 runs): standing in a box not caused by a light off {t.SetViolOff} -> on {t.SetViolOn}, nose {t.SetNoseOn}, all drained {t.Drained}");
                Console.WriteLine($"  seen stop, look-past scenes total: pauses {t.PausesOff} -> {t.PausesOn}, needless {t.NeedOff} -> {t.NeedOn}, stood in box {t.StoodOff} -> {t.StoodOn}, let in by the look-past {t.StoodLook} (+ {t.StoodLookDead} dead stop)");
            }
            return t;
        }

        private static void LookPastPredictTests()
        {
            VisibleStopTotals t = VisibleStopRuns(true);
            Check(t.Drained, "seen stop: everything drains on and off (no deadlock)");
            // JR-T-029 (1.3.0, owner rule: nothing slow within 100 m -> go; vehicles beyond sight not read): nose 0 -> 3 on the
            // scenario set (its exits close dead past the sight edge). Worse than 1.2.0; reported in the digest; guarded at the measure.
            // JR-T-040 (1.6.0 owner rulings: uniform judging, no view end, hidden = not read): measured 3491 (1.5.0: 3); see BoxLookPastTests
            // JR-T-042 (1.6.0-cap): measured 42
            // JR-T-054 (1.6.4): the cap is gone (owner 25 Nov 2026: unseen exit is not a block; the rise in standing in a box is owner accepted): guard at the measured 1.6.4 level
            // JR-T-055 (1.6.5, stop point; not-braking slow vehicles carry on): measured 5078 (1.6.4: 1135): WORSE; guarded ~3% above
            // JR-T-056 (1.6.6, walking pace + two-update brake read): measured 5364: WORSE than 1.6.5 (the two-update read; the
            // walking pace alone: 2438); guarded ~3% above
            // JR-T-057 (1.6.7, proved blocked: only the room free now): measured 545 (1.6.6: 5364): far fewer; guarded ~3% above
            Check(t.SetNoseOn <= 565, $"seen stop: nose in a box on the scenario set stays at the measured 1.6.7 level ({t.SetNoseOn} <= 565; 1.6.6: 5364; 1.6.5: 5078; 1.6.4: 1135; 1.6.0: 3491; 1.6.0-cap 50; 1.5.0: 3)");
            Check(t.NeedOn < t.NeedOff && t.PausesOn < t.PausesOff, $"seen stop: fewer needless pauses ({t.NeedOff} -> {t.NeedOn}) and pauses ({t.PausesOff} -> {t.PausesOn})");
            // measured 1.2.0 levels (1.1.0 on the same runs: scenario set 0, scenes let in 8 + 0), guarded against growth
            // JR-T-028 (LookPastMinSpeed 5 m/s, was 3: 579 / 282 / 335, pauses 12233, needless 1790): measured 57 / 247 / 288,
            // pauses 12802, needless 1907; small headroom so growth is caught.
            // JR-T-029 (1.3.0): measured 211 / 261 / 309 (1.2.0: 57 / 247 / 288), pauses 12770, needless 1903. The set grows
            // because the 1.2.0 sight-end hold is gone (keeping it: 45); the no-stop-zone packing holds it down (without: 866).
            // JR-T-040 (1.6.0): measured 19167 / 6203 / 555 (1.5.0: 211 / 261 / 309), pauses 10178, needless 1150: the seen stop line
            // is read, but the queue standing before it behind a lorry is not (ruling 4), and the lorry carries on (rulings 1 / 3).
            // Split (no vehicle blocking the view): 979 / 326 / 323. Guarded at the measure; the digest's main open point.
            // JR-T-042 (1.6.0-cap: no carry-on credit past a view-blocking vehicle through road not seen): measured 308 / 226 / 341,
            // pauses 13798, needless 1434. Guarded at the measure, small headroom.
            // JR-T-054 (1.6.4: the cap is gone, owner 25 Nov 2026; the rise is owner accepted): measured about 11.9k / 5.56k / 328
            // (back toward 1.6.0: the offline sims have no eye, so the road past a view-blocking vehicle is not read).
            // JR-T-055 (1.6.5): measured 45451 / 8074 / 585 (1.6.4: 11956 / 5562 / 328), pauses 6189 (9916), needless 339 (1183):
            // WORSE standing, far fewer pauses. Guarded ~3% above the measure.
            // JR-T-056 (1.6.6): measured 41508 / 8540 / 450, pauses 6666, needless 445: set better, scenes WORSE than 1.6.5. Guarded ~3% above.
            // JR-T-057 (1.6.7): measured 9392 / 5940 / 318, pauses 10314 (6666), needless 916 (445): far less standing, MORE
            // pauses and needless pauses. Guarded ~3% above.
            Check(t.SetViolOn <= 9700 && t.StoodLook <= 6150 && t.StoodLookDead <= 330,
                $"seen stop: standing in a box by cars let in when the stop point closed after they committed stays at the measured 1.6.7 level (set {t.SetViolOn} <= 9700, scenes {t.StoodLook} <= 6150, dead {t.StoodLookDead} <= 330; 1.6.6: 41508 / 8540 / 450; 1.6.5: 45451 / 8074 / 585; 1.6.4: 11956 / 5562 / 328; 1.6.0: 19167 / 6203 / 555; 1.6.0-cap 320 / 240 / 360; 1.5.0: 211 / 261 / 309)");
            // JR-T-057 (1.6.7): pauses 10314, needless 916 sit under this 1.6.0-cap ceiling (kept).
            Check(t.PausesOn <= 13850 && t.NeedOn <= 1960, $"seen stop: pauses and needless pauses stay at the measured 1.6.0-cap level ({t.PausesOn} <= 13850, {t.NeedOn} <= 1960; 1.6.0 guard 13050)");
            // JR-T-055 (1.6.5): the clearly moving speed (JR-T-028, 5 m/s) is gone: a decelerating queue tail counts at its stop point

            // JR-T-028 (review E): the why-slowed readout uses the predicted room only with the look-past on (off = 1.0.1 MinRoomNow)
            string why = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "JunctionRules", "Stage2", "JRWhy.cs"));
            Check(why.Contains("float min = scan.LookPastOn ? scan.MinRoomPredicted : scan.MinRoomNow;")
                && System.Text.RegularExpressions.Regex.Matches(why, @"MinRoomPredicted").Count == 1,
                "JRWhy: MinRoomPredicted is read once, only when scan.LookPastOn (else MinRoomNow)");

            // ---- the rule on plain values (Core RoomScan)
            RoomScan Scan(float sight = 50f) { RoomScan r = RoomScan.Begin(4.2f, 1f); r.FreeNow = true; r.LookPast = true; r.SightLeft = sight; return r; }
            // Fernbrook 878675 (JR-T-026): leader in the box (queued), the next car's rear 1.4 m short of the exit at 17.7 m/s
            RoomScan fern = Scan(21f);
            fern.AddQueued(4.5f, 16.1f, 1, 1);
            fern.Add(-1.4f, 4.5f, 15f, 2, 1, 17.7f);
            fern.FinishLookPast();
            Check(fern.HasRoom && fern.AdmittedByLookPast,
                "Fernbrook 878675: a car moving through and one just past the box with nothing seen to stop them carry on: room (1.1.0: held, worst-case travel)");
            // they carry on to the back of a standing car: room = its rear - everything queued before it
            RoomScan stand = Scan();
            stand.AddQueued(4.5f, 16f, 1, 1);
            stand.Add(-1.4f, 4.5f, 15f, 2, 1, 17.7f);
            stand.Add(14f, 4.5f, 0f, 3, 1, 0f);   // 14 - 11 = 3 < 5.2
            stand.FinishLookPast();
            Check(!stand.HasRoom && stand.BlockerIndex == 3 && Math.Abs(stand.MinRoomPredicted - 3f) < 1e-4f,
                "a visible standing car: the cars ahead queue at its back; no room for X: held, naming the standing car (predicted room 3 m)");
            RoomScan standOk = Scan();
            standOk.AddQueued(4.5f, 16f, 1, 1);
            standOk.Add(-1.4f, 4.5f, 15f, 2, 1, 17.7f);
            standOk.Add(17f, 4.5f, 0f, 3, 1, 0f);   // 17 - 11 = 6 >= 5.2
            standOk.FinishLookPast();
            Check(standOk.HasRoom && standOk.AdmittedByLookPast, "a visible standing car far enough on: the queue at its back still leaves X its room: X goes");
            // a red light: its stop line is the stopping point (the old call, no speed)
            RoomScan red = Scan();
            red.Add(-1.4f, 4.5f, 15f, 2, 1, 17.7f);
            red.Add(9f, 0f, 0f, 0, 0);   // 9 - 5.5 = 3.5 < 5.2
            red.FinishLookPast();
            Check(!red.HasRoom && red.BlockerIndex == 0, "a red stop line: the cars ahead stop at it; no room for X: held");
            // JR-T-055: a crawling car braking counts at its stop point (4.5 m/s at 5 m/s2: 2.0 m, rear 4.0 < 5.2); not braking it carries on
            RoomScan crawl = Scan();
            crawl.AddSeen(2f, 4.5f, 1f, 7, 1, StopPoint.Travel(4.5f, true, 5f, 15f), false, default);
            crawl.FinishLookPast();
            RoomScan crawlOn = Scan();
            crawlOn.Add(2f, 4.5f, 1f, 7, 1, 4.5f);
            crawlOn.FinishLookPast();
            Check(!crawl.HasRoom && crawl.BlockerIndex == 7 && Math.Abs(crawl.MinRoomPredicted - 4.025f) < 1e-3f && crawlOn.HasRoom,
                "JR-T-055: a crawling car braking counts at its stop point (held, predicted room 4.0 m); not braking it carries on");
            // JR-T-029 (1.3.0): the room running past the sight edge no longer holds: nothing slow within sight -> go
            RoomScan sight = Scan(10f);
            sight.Add(2f, 4.5f, 10f, 7, 1, 8f);   // the room it relies on ends at 5.2 + 5.5 = 10.7 > 10 (1.2.0: held, room_beyond_sight)
            sight.FinishLookPast();
            Check(sight.HasRoom && sight.AdmittedByLookPast && sight.Refusal == (byte)LookPastRefusal.None,
                "sight (JR-T-029): the room up to the carrying-on car's predicted front runs past the sight edge, nothing slow seen -> go");
            // JR-T-040 (owner ruling 22 Nov 2026, item 1 overruled): a large vehicle past the box is judged as a car (it carries on
            // at >= the clearly moving speed); it only hides what lies beyond it (1.1.0-1.5.0: guaranteed travel less a margin)
            // JR-T-054 (1.6.4): the full carry-on again (the JR-T-042 cap, "counts where it is" without the eye, is gone)
            RoomScan big = Scan();
            big.Add(2f, 16.5f, 20f, 3, 1, 10f, true);
            big.Add(25f, 4.5f, 0f, 4, 1, 0f);   // standing car behind it: hidden (path order), not read
            big.FinishLookPast();
            RoomScan bigSlow = Scan();
            bigSlow.AddSeen(2f, 16.5f, 20f, 3, 1, StopPoint.Travel(4.5f, true, 5f, 13f), true, default);   // JR-T-055: braking
            bigSlow.FinishLookPast();
            Check(big.HasRoom && big.AdmittedByLookPast && big.HiddenSeen == 1 && !bigSlow.HasRoom && bigSlow.BlockerIndex == 3,
                "a view-blocking vehicle past the box is judged as a car (moving: carries on; braking to a stop close on: holds); what lies beyond it is not read");
        }
    }
}
