// JR-T-040 (1.6.0): the look-ahead settings (A1-A4), their handoff to the job, the retired refusal ids, and the offline
// numbers per "What blocks the view" choice.
using System;
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static void LookTuningTests()
        {
            // ---- defaults = 0 = 1.5.0
            int def = LookTuning.Pack(100f, 18, 2f, false);
            Check(def == 0, $"tuning: the defaults (100 m, 18 km/h, large vehicles only, 2 s) pack to 0 ({def})");
            Check(LookTuning.SightMetres(0) == RoomScan.LookPastSightMetres && RoomScan.LookPastSightMetres == 100f, "tuning 0: look-ahead distance 100 m");
            Check(LookTuning.MinSpeed(0) == RoomScan.LookPastMinSpeed && RoomScan.LookPastMinSpeed == 5f, "tuning 0: clearly moving 5 m/s");
            Check(LookTuning.SpeedFromKmh(18) == 5f, "18 km/h is exactly 5 m/s in float arithmetic");
            Check(!LookTuning.AllVehiclesBlock(0), "tuning 0: large vehicles only block the view");
            Check(LookTuning.LookAhead(0) == ArrivalProjection.StockLookAhead && ArrivalProjection.StockLookAhead == 2f, "tuning 0: give-way look-ahead 2 s");
            Check(LookTuning.Describe(0) == "look-ahead at a box 100 m, clearly moving from 18 km/h, view blocked by large vehicles only, give-way look-ahead 2.0 s",
                $"tuning 0 described for the log ({LookTuning.Describe(0)})");

            // ---- round trips over the slider ranges
            bool rt = true;
            for (int m = 25; m <= 250; m += 5)
                for (int k = 5; k <= 50; k++)
                    for (int h = 0; h <= 12; h++)
                        foreach (bool all in new[] { false, true })
                        {
                            int t = LookTuning.Pack(m, k, h * 0.5f, all);
                            if (LookTuning.SightMetres(t) != m || LookTuning.MinSpeedKmh(t) != k || LookTuning.MinSpeed(t) != (k == 18 ? 5f : LookTuning.SpeedFromKmh(k))
                                || LookTuning.LookAhead(t) != h * 0.5f || LookTuning.AllVehiclesBlock(t) != all) rt = false;
                        }
            Check(rt, "tuning: every slider position packs and unpacks exactly (46 x 46 x 13 x 2)");
            int clamped = LookTuning.Pack(9999f, 999, 99f, false);
            Check(LookTuning.SightMetres(clamped) == 250f && LookTuning.MinSpeedKmh(clamped) == 50 && LookTuning.LookAhead(clamped) == 6f, "tuning: out-of-range values clamp to the slider ends");
            int low = LookTuning.Pack(float.NaN, -3, -1f, true);
            Check(LookTuning.SightMetres(low) == 25f && LookTuning.MinSpeedKmh(low) == 5 && LookTuning.LookAhead(low) == 0f && LookTuning.AllVehiclesBlock(low), "tuning: NaN / negative values clamp to the low ends");
            Check(LookTuning.Pack(102f, 18, 2.2f, false) == 0, "tuning: values snap to the slider steps (102 m -> 100, 2.2 s -> 2)");
            Check(LookTuning.Describe(LookTuning.Pack(50f, 30, 0f, true)) == "look-ahead at a box 50 m, clearly moving from 30 km/h, view blocked by all vehicles, give-way look-ahead 0.0 s", "tuning described (non-default)");

            // ---- A1: the sight radius
            Check(RoomScan.SightPast(10f) == RoomScan.SightPast(10f, 100f), "A1: SightPast default = 100 m");
            Check(RoomScan.SightPast(10f, 50f) < RoomScan.SightPast(10f, 100f) && RoomScan.SightPast(10f, 50f) > 0f, "A1: a 50 m look-ahead sees less past the exit than 100 m");
            Check(RoomScan.SightPast(60f, 50f) <= 0f, "A1: an exit beyond the look-ahead distance: nothing past it is seen");
            RoomScan near = RoomScan.Begin(4.2f, 1f); near.FreeNow = true; near.LookPast = true; near.SightLeft = RoomScan.SightPast(5f, 40f);
            near.Add(2f, 4.2f, 4f, 1, 1, 8f); near.Add(60f, 4.2f, 0f, 2, 1, 0f); near.FinishLookPast();
            Check(near.HasRoom && near.BeyondSightSkipped == 1, "A1: a standing car beyond a 40 m look-ahead is not read");

            // ---- A2: the clearly moving speed
            RoomScan s5 = RoomScan.Begin(4.2f, 1f); s5.FreeNow = true; s5.LookPast = true;
            s5.Add(1f, 4.2f, 3f, 1, 1, 8f); s5.FinishLookPast();
            RoomScan s10 = RoomScan.Begin(4.2f, 1f); s10.FreeNow = true; s10.LookPast = true; s10.MinSpeed = LookTuning.SpeedFromKmh(36);
            s10.Add(1f, 4.2f, 3f, 1, 1, 8f); s10.FinishLookPast();
            Check(s5.HasRoom && s5.AdmittedByLookPast && !s10.HasRoom && s10.BlockerIndex == 1, "A2: an 8 m/s car carries on at 18 km/h, counts as standing at 36 km/h (10 m/s)");
            RoomScan q10 = RoomScan.Begin(4.2f, 1f); q10.FreeNow = true; q10.LookPast = true; q10.MinSpeed = 10f;
            q10.AddQueued(4.2f, 8f, 7, 1); q10.Add(1f, 4.2f, 3f, 1, 1, 12f); q10.FinishLookPast();
            Check(!q10.HasRoom && q10.Refusal == (byte)LookPastRefusal.SlowAhead && q10.BlockerIndex == 7, "A2: a queued car slower than the setting holds the car (slow ahead)");

            // ---- A3: who blocks the view (path order, no eye)
            RoomScan lg = RoomScan.Begin(4.2f, 1f); lg.FreeNow = true; lg.LookPast = true;
            lg.Add(1f, 4.2f, 3f, 1, 1, 8f, false); lg.Add(6f, 4.2f, 0f, 2, 1, 0f, false); lg.FinishLookPast();
            // JR-T-042: av pins the uncapped 1.6.0 credit (CapCarryOn = false); avCap = the cap (the car ahead hides the road past it)
            RoomScan av = RoomScan.Begin(4.2f, 1f); av.FreeNow = true; av.LookPast = true; av.AllVehiclesBlock = true; av.CapCarryOn = false;
            av.Add(1f, 4.2f, 3f, 1, 1, 8f, false); av.Add(6f, 4.2f, 0f, 2, 1, 0f, false); av.FinishLookPast();
            RoomScan avCap = RoomScan.Begin(4.2f, 1f); avCap.FreeNow = true; avCap.LookPast = true; avCap.AllVehiclesBlock = true;
            avCap.Add(1f, 4.2f, 3f, 1, 1, 8f, false); avCap.Add(6f, 4.2f, 0f, 2, 1, 0f, false); avCap.FinishLookPast();
            RoomScan lgCap = RoomScan.Begin(4.2f, 1f); lgCap.FreeNow = true; lgCap.LookPast = true;
            lgCap.Add(1f, 4.2f, 3f, 1, 1, 8f, false); lgCap.FinishLookPast();
            Check(!lg.HasRoom && lg.BlockerIndex == 2, "A3 large only: a car does not block the view; the standing car past it is read and holds");
            Check(av.HasRoom && av.HiddenSeen == 1 && av.OccluderIndex == 1, "A3 all vehicles: the car hides the standing car past it (not read, named as occluder)");
            Check(!avCap.HasRoom && avCap.BlockerIndex == 1 && avCap.Refusal == (byte)LookPastRefusal.HiddenPastCarryOn && lgCap.HasRoom && lgCap.CapsMade == 0,
                "JR-T-042 cap with A3 all vehicles: the moving car ahead hides the road past it: no credit past its front (held by it); large only: a car keeps its carry-on");

            // ---- A4: the give-way look-ahead
            float oy = 0.2f, sy = 0.2f + 0.3f;   // stock projection v * 2 / len = 0.3
            Check(ArrivalProjection.ExtendLookAhead(oy, sy, 0f, 2f) == sy && ArrivalProjection.ExtendLookAhead(oy, sy, 0.7f, 2f) == ArrivalProjection.ExtendLookAhead(oy, sy, 0.7f),
                "A4: 2 s = the 1.5.0 projection (same bits, with and without the extra time)");
            float z = ArrivalProjection.ExtendLookAhead(oy, sy, 0f, 0f), four = ArrivalProjection.ExtendLookAhead(oy, sy, 0f, 4f);
            Check(z == oy && !float.IsNaN(z), $"A4: 0 s and no extra time = no projection, no division by zero ({z})");
            Check(Math.Abs(four - (oy + 0.6f)) < 1e-5f, $"A4: 4 s doubles the projection ({four})");
            Check(Math.Abs(ArrivalProjection.ExtendLookAhead(oy, sy, 1f, 0f) - (oy + 0.15f)) < 1e-5f, "A4: 0 s plus 1 s extra time projects 1 s");
            Check(ArrivalProjection.ExtendLookAhead(oy, oy, 1f, 4f) == oy, "A4: no stock projection, none added");
            // the exit give-way reach: braking + v * (look-ahead + delta)
            Check(ExitGiveWay.VehicleBlocks(30f, false, 10f, 5f, 0f) == ExitGiveWay.VehicleBlocks(30f, false, 10f, 5f, 0f, 2f), "A4 exit: 2 s = the 1.5.0 reach");
            Check(!ExitGiveWay.VehicleBlocks(30f, false, 10f, 5f, 0f, 2f) && ExitGiveWay.VehicleBlocks(30f, false, 10f, 5f, 0f, 3f), "A4 exit: a car 30 m away at 10 m/s blocks with 3 s, not with 2 s");
            Check(!ExitGiveWay.VehicleBlocks(30f, false, 10f, 5f, 0f, 0f) && ExitGiveWay.VehicleBlocks(4f, false, 10f, 5f, 0f, 0f), "A4 exit: 0 s keeps braking distance and presence only");

            // ---- retired refusals keep their ids (never renumbered)
            Check((byte)LookPastRefusal.SlowAhead == 1 && (byte)LookPastRefusal.ViewEndsAtLarge == 2 && (byte)LookPastRefusal.BeyondSight == 3
                && (byte)LookPastRefusal.Building == 4 && (byte)LookPastRefusal.LargeQueuedAhead == 5 && (byte)LookPastRefusal.QueuePushedByZebra == 6
                && (byte)LookPastRefusal.QueuePushedByBox == 7, "why-slowed: refusal ids unchanged (2, 4, 5 retired, never reused)");
            string zs = File.ReadAllText(Path.Combine(RepoRoot(), "JunctionRules", "Core", "ZebraSections.cs"));
            Check(!zs.Contains("LookPastRefusal.ViewEndsAtLarge") && !zs.Contains("LookPastRefusal.Building") && !zs.Contains("LookPastRefusal.LargeQueuedAhead"),
                "why-slowed: the scan never sets a retired refusal");

            // ---- wiring: settings -> handoff -> bridge -> job
            string root = RepoRoot();
            string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            string sw = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "CarDrivingSwitchSystem.cs"));
            string br = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRStage2Bridge.cs"));
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            string wj = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string eg = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRExitGiveWay.cs"));
            Check(set.Contains("BoxLookAheadMetres = (int)RoomScan.LookPastSightMetres;") && set.Contains("BoxMovingSpeedKmh = LookTuning.DefaultSpeedKmh;")
                && set.Contains("BoxViewBlockers = BoxViewBlockers.LargeVehicles;") && set.Contains("GiveWayLookAheadSeconds = ArrivalProjection.StockLookAhead;"),
                "settings: defaults 100 m, 18 km/h, large vehicles only, 2 s");
            Check(set.Contains("[SettingsUISlider(min = LookTuning.SightMin, max = LookTuning.SightMax, step = LookTuning.SightStep") && set.Contains("[SettingsUISlider(min = LookTuning.LookAheadMin, max = LookTuning.LookAheadMax, step = LookTuning.LookAheadStep")
                && LookTuning.SightMin == 25f && LookTuning.SightMax == 250f && LookTuning.SightStep == 5f && LookTuning.LookAheadMin == 0f && LookTuning.LookAheadMax == 6f && LookTuning.LookAheadStep == 0.5f, "settings: slider ranges 25-250 m step 5, 0-6 s step 0.5");
            foreach (string key in new[] { "BoxLookAheadMetres", "BoxMovingSpeedKmh", "BoxViewBlockers", "GiveWayLookAheadSeconds" })
                Check(set.Contains($"GetOptionLabelLocaleID(nameof(JunctionRulesSettings.{key}))") && set.Contains($"GetOptionDescLocaleID(nameof(JunctionRulesSettings.{key}))"), $"settings: en-US label and description for {key}");
            Check(set.Contains("GetEnumValueLocaleID(BoxViewBlockers.LargeVehicles)") && set.Contains("GetEnumValueLocaleID(BoxViewBlockers.AllVehicles)"), "settings: en-US names for both view-blocker choices");
            Check(sw.Contains("TuningHandoff.Publish(") && br.Contains("AppliedTuning") && br.Contains("TuningHandoff.Requested"), "wiring: the switch system publishes the tuning, the bridge applies it per step");
            Check(nav.Contains("public int m_JRTuning;") && nav.Contains("m_JRTuning = ") && nav.Contains("AppliedTuning") && nav.Contains("m_JRTuning)"), "wiring: the copy's job carries m_JRTuning into the junction rules");
            Check(wj.Contains("LookTuning.SightMetres(m_Tuning)") && wj.Contains("LookTuning.MinSpeed(m_Tuning)") && wj.Contains("LookTuning.AllVehiclesBlock(m_Tuning)") && wj.Contains("LookTuning.LookAhead(m_Tuning)"),
                "wiring: the junction rules use A1, A2, A3 (box scan) and A4 (gap projection)");
            Check(eg.Contains("LookTuning.LookAhead(m_Tuning)"), "wiring: the exit give-way uses A4");
            Check(!zs.Contains("LookPastLargeMargin") && !zs.Contains("GuaranteedTravel") && !zs.Contains("ViewEndsAt") && !zs.Contains("FinishSight"),
                "rulings 1 / 3: no large-vehicle margin, no guaranteed travel, no view end, no sight finish");
        }

        /// <summary>
        /// JR-T-040: the offline numbers under "What blocks the view": large only (the default, measured in the guarded tests),
        /// all vehicles (A3), and no vehicle (only to split ruling 1 from the hiding in the digest). Printed, not guarded
        /// except that everything drains.
        /// </summary>
        private static void ViewBlockerNumbersTests()
        {
            // JR-T-042: every mode with the cap off (1.6.0) and on (1.6.0-cap), for the digest's before / after table
            var split = new System.Collections.Generic.Dictionary<bool, string>();
            foreach (bool cap in new[] { false, true })
            foreach (int mode in new[] { 0, 1, 2 })
            {
                string name = (cap ? "1.6.0-cap, " : "1.6.0, ") + (mode == 0 ? "large only (default)" : mode == 1 ? "all vehicles block" : "no vehicle blocks (split only)");
                s_SimBlockers = mode;
                s_SimCap = cap;
                try
                {
                    int viol = 0, nose = 0; bool drained = true;
                    for (int seed = 1; seed <= 20; seed++)
                        foreach (int which in new[] { 0, 1, 2 })
                        {
                            SimLane Make() => which == 0 ? Alderwood(ExitBands.MergeGapMetres) : which == 1 ? Alderbrook(ExitBands.MergeGapMetres) : Chained(ExitBands.MergeGapMetres);
                            var on = SimRun(Make(), seed, true, 2400, 2400, true, false, out _, true);
                            viol += on.violations; nose += on.nose; drained &= on.drained;
                        }
                    int pauses = 0, need = 0, stood = 0, look = 0, dead = 0;
                    foreach (LpScene sc in LpScenes())
                        for (int seed = 1; seed <= 20; seed++)
                        {
                            LpResult on = LpRun(sc, seed, true);
                            pauses += on.Pauses; need += on.Needless; stood += on.StoodSteps; drained &= on.Drained;
                            if (sc.HardStop) dead += on.StoodLook; else look += on.StoodLook;
                        }
                    VisibleStopTotals vs = VisibleStopRuns(false);
                    FbTally fb = FbReplay(FbLoad(), true);
                    Console.WriteLine($"  JR-T-040 numbers, {name}: box set standing {viol}, nose {nose}; scenes pauses {pauses}, needless {need}, stood {stood}, let in {look} + {dead} dead;"
                        + $" seen stop: set {vs.SetViolOn}, nose {vs.SetNoseOn}, scenes pauses {vs.PausesOn}, needless {vs.NeedOn}, stood {vs.StoodOn}, let in {vs.StoodLook} + {vs.StoodLookDead} dead;"
                        + $" Fernbrook held / needless / stood {fb.Held} / {fb.Needless} / {fb.Misjudged}");
                    Check(drained && vs.Drained, $"JR-T-040 numbers, {name}: everything drains (no deadlock)");
                    if (mode == 2) split[cap] = $"{viol}/{nose}/{pauses}/{need}/{stood}/{look}/{dead}/{vs.SetViolOn}/{vs.PausesOn}/{fb.Held}";
                }
                finally { s_SimBlockers = 0; s_SimCap = true; }
            }
            // JR-T-042: with no vehicle blocking the view nothing is capped: the cap changes nothing (= 1.6.0 numbers)
            Check(split[false] == split[true], $"JR-T-042: no view-blocking vehicle -> the cap changes no number ({split[false]} = {split[true]})");
        }
    }
}
