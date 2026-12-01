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
            int def = LookTuning.Pack(200f, 2f, false);   // JR-T-088 step 5: default sight 200 m
            Check(def == 0, $"tuning: the defaults (200 m, large vehicles only, 2 s) pack to 0 ({def})");
            Check(LookTuning.SightMetres(0) == RoomScan.LookPastSightMetres && RoomScan.LookPastSightMetres == 200f, "tuning 0: look-ahead distance 200 m");
            Check(!LookTuning.AllVehiclesBlock(0), "tuning 0: large vehicles only block the view");
            Check(LookTuning.LookAhead(0) == ArrivalProjection.StockLookAhead && ArrivalProjection.StockLookAhead == 2f, "tuning 0: give-way look-ahead 2 s");
            Check(LookTuning.Describe(0) == "driver's sight 200 m, seen vehicles count at their stop point (walking pace 5 km/h or slower = standing), view blocked by large vehicles only, give-way look-ahead 2.0 s, building shadow inset 2.0 m, roundabout entry rule on",
                $"tuning 0 described for the log ({LookTuning.Describe(0)})");

            // ---- round trips over the slider ranges
            bool rt = true;
            for (int m = 25; m <= 250; m += 5)
                for (int h = 0; h <= 12; h++)
                    foreach (bool all in new[] { false, true })
                    {
                        int t = LookTuning.Pack(m, h * 0.5f, all);
                        if (LookTuning.SightMetres(t) != m || LookTuning.LookAhead(t) != h * 0.5f || LookTuning.AllVehiclesBlock(t) != all || (t & 0xFF00) != 0) rt = false;
                    }
            Check(rt, "tuning: every slider position packs and unpacks exactly (46 x 13 x 2); with the default walking pace bits 8-15 stay 0");
            // JR-T-056: "Walking pace" (km/h, 0-15 step 1, default 5 = bits 0; stored + 1 in bits 8-15)
            bool wrt = true;
            for (int k = 0; k <= 15; k++)
            {
                int t = LookTuning.Pack(200f, 2f, false, 2f, k);
                if (LookTuning.WalkingPaceKmh(t) != k || Math.Abs(LookTuning.WalkingPace(t) - k / 3.6f) > 1e-6f || LookTuning.SightMetres(t) != 200f
                    || LookTuning.LookAhead(t) != 2f || LookTuning.BuildingInset(t) != 2f || ((t == 0) != (k == 5))) wrt = false;
            }
            Check(wrt && LookTuning.WalkingPaceKmh(0) == 5 && StopPoint.DefaultWalkingPaceKmh == 5 && LookTuning.WalkingPace(LookTuning.Pack(200f, 2f, false, 2f, 0f)) == 0f
                && LookTuning.Pack(200f, 2f, false, 2f) == 0 && LookTuning.WalkingPaceKmh(LookTuning.Pack(200f, 2f, false, 2f, 99f)) == 15
                && LookTuning.WalkingPaceKmh(LookTuning.Pack(200f, 2f, false, 2f, -3f)) == 0 && LookTuning.WalkingPaceKmh(LookTuning.Pack(200f, 2f, false, 2f, float.NaN)) == 0,
                "JR-T-056 tuning: walking pace 0-15 km/h round trips; default 5 = tuning 0; 0 = off (0 m/s); out of range clamps to 0 / 15"); 
            int clamped = LookTuning.Pack(9999f, 99f, false);
            Check(LookTuning.SightMetres(clamped) == 250f && LookTuning.LookAhead(clamped) == 6f, "tuning: out-of-range values clamp to the slider ends");
            int low = LookTuning.Pack(float.NaN, -1f, true);
            Check(LookTuning.SightMetres(low) == 25f && LookTuning.LookAhead(low) == 0f && LookTuning.AllVehiclesBlock(low), "tuning: NaN / negative values clamp to the low ends");
            Check(LookTuning.Pack(202f, 2.2f, false) == 0 && LookTuning.SightMetres(LookTuning.Pack(102f, 2f, false)) == 100f, "tuning: values snap to the slider steps (202 m -> 200, 102 m -> 100, 2.2 s -> 2)");
            Check(LookTuning.Describe(LookTuning.Pack(50f, 0f, true, 2f, 0f)) == "driver's sight 50 m, seen vehicles count at their stop point (walking pace off), view blocked by all vehicles, give-way look-ahead 0.0 s, building shadow inset 2.0 m, roundabout entry rule on", "tuning described (non-default)");
            // JR-T-056: bits 8-15 now carry the walking pace; the other fields read the same whatever is in them (the int is
            // built from the settings each run, never saved, so no 1.6.4 moving speed can arrive in it)
            int old = LookTuning.Pack(50f, 0f, true) | (30 << 8);
            Check(LookTuning.SightMetres(old) == 50f && LookTuning.AllVehiclesBlock(old) && LookTuning.LookAhead(old) == 0f, "JR-T-056: bits 8-15 do not touch the other fields");

            // ---- A1: the sight radius
            Check(RoomScan.SightPast(10f) == RoomScan.SightPast(10f, 200f), "A1: SightPast default = 200 m (JR-T-088 step 5)");
            Check(RoomScan.SightPast(10f, 50f) < RoomScan.SightPast(10f, 100f) && RoomScan.SightPast(10f, 50f) > 0f, "A1: a 50 m look-ahead sees less past the exit than 100 m");
            Check(RoomScan.SightPast(60f, 50f) <= 0f, "A1: an exit beyond the look-ahead distance: nothing past it is seen");
            RoomScan near = RoomScan.Begin(4.2f, 1f); near.FreeNow = true; near.LookPast = true; near.SightLeft = RoomScan.SightPast(5f, 40f);
            near.Add(2f, 4.2f, 4f, 1, 1, 8f); near.Add(60f, 4.2f, 0f, 2, 1, 0f); near.FinishLookPast();
            Check(near.HasRoom && near.BeyondSightSkipped == 1, "A1: a standing car beyond a 40 m look-ahead is not read");

            // ---- A2 (the clearly moving speed): gone in 1.6.5 (JR-T-055, owner ruling 25 Nov 2026); the speed no longer decides
            // JR-T-056 (1.6.6, owner ruling 25 Nov 2026): the "Walking pace" setting (default 5 km/h): at or below it stands
            RoomScan s5 = RoomScan.Begin(4.2f, 1f); s5.FreeNow = true; s5.LookPast = true; s5.WalkingPace = 0f;
            s5.Add(1f, 4.2f, 3f, 1, 1, 1f); s5.FinishLookPast();
            Check(s5.HasRoom && s5.AdmittedByLookPast, "JR-T-055: walking pace off (0): a car at 1 m/s past the box, not braking, carries on (as 1.6.5)");
            RoomScan w5 = RoomScan.Begin(4.2f, 1f); w5.FreeNow = true; w5.LookPast = true;
            w5.Add(1f, 4.2f, 3f, 1, 1, 1f); w5.FinishLookPast();
            Check(!w5.HasRoom && w5.BlockerIndex == 1 && RoomScan.Begin(4f, 1f).WalkingPace == StopPoint.DefaultWalkingPace,
                "JR-T-056: default walking pace 5 km/h: the car at 1 m/s (3.6 km/h) past the box counts as standing: held, naming it");

            // ---- A3: who blocks the view (path order, no eye)
            RoomScan lg = RoomScan.Begin(4.2f, 1f); lg.FreeNow = true; lg.LookPast = true;
            lg.Add(1f, 4.2f, 3f, 1, 1, 8f, false); lg.Add(6f, 4.2f, 0f, 2, 1, 0f, false); lg.FinishLookPast();
            // JR-T-054 (1.6.4): the car ahead carries on with the full credit (the JR-T-042 cap is gone); what it hides is not read
            RoomScan av = RoomScan.Begin(4.2f, 1f); av.FreeNow = true; av.LookPast = true; av.AllVehiclesBlock = true;
            av.Add(1f, 4.2f, 3f, 1, 1, 8f, false); av.Add(6f, 4.2f, 0f, 2, 1, 0f, false); av.FinishLookPast();
            Check(!lg.HasRoom && lg.BlockerIndex == 2, "A3 large only: a car does not block the view; the standing car past it is read and holds");
            Check(av.HasRoom && av.HiddenSeen == 1 && av.OccluderIndex == 1, "A3 all vehicles: the car hides the standing car past it (not read, named as occluder)");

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
            Check((byte)LookPastRefusal.SlowAhead == 1 && (byte)LookPastRefusal.FollowedStops == 10 && (byte)LookPastRefusal.ViewEndsAtLarge == 2 && (byte)LookPastRefusal.BeyondSight == 3
                && (byte)LookPastRefusal.Building == 4 && (byte)LookPastRefusal.LargeQueuedAhead == 5 && (byte)LookPastRefusal.QueuePushedByZebra == 6
                && (byte)LookPastRefusal.QueuePushedByBox == 7 && (byte)LookPastRefusal.QueuePushedByJunction == 8 && (byte)LookPastRefusal.HiddenPastCarryOn == 9
                && (byte)LookPastRefusal.ProvedBlocked == 11,
                "why-slowed: refusal ids unchanged (1, 2, 4, 5, 9 retired, never reused; 10 = followed_vehicle_stops, JR-T-055; 11 = box_proved_blocked, JR-T-057)");
            string zs = File.ReadAllText(Path.Combine(RepoRoot(), "JunctionRules", "Core", "ZebraSections.cs"));
            Check(!zs.Contains("LookPastRefusal.SlowAhead") && !zs.Contains("LookPastRefusal.ViewEndsAtLarge") && !zs.Contains("LookPastRefusal.Building") && !zs.Contains("LookPastRefusal.LargeQueuedAhead"),
                "why-slowed: the scan never sets a retired refusal");

            // ---- wiring: settings -> handoff -> bridge -> job
            string root = RepoRoot();
            string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            string sw = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "CarDrivingSwitchSystem.cs"));
            string br = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRStage2Bridge.cs"));
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            string wj = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string eg = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRExitGiveWay.cs"));
            // JR-T-056: the "Walking pace" setting: a NEW key (BoxWalkingPaceKmh, not the retired A2 BoxMovingSpeedKmh, so an old
            // saved 18 never lands on it); default 5 from SetDefaults, which the settings constructor runs before the game loads
            // the saved file: a file saved before 1.6.6 has no such key and keeps 5
            Check(set.Contains("public int BoxWalkingPaceKmh { get; set; }") && set.Contains("BoxWalkingPaceKmh = StopPoint.DefaultWalkingPaceKmh;")
                && set.Contains("[SettingsUISlider(min = StopPoint.WalkingPaceKmhMin, max = StopPoint.WalkingPaceKmhMax, step = StopPoint.WalkingPaceKmhStep, unit = \"integer\")]")
                && StopPoint.WalkingPaceKmhMin == 0 && StopPoint.WalkingPaceKmhMax == 15 && StopPoint.WalkingPaceKmhStep == 1
                && set.Contains("GetOptionLabelLocaleID(nameof(JunctionRulesSettings.BoxWalkingPaceKmh)), \"Walking pace (km/h)\"")
                && set.Contains("A seen vehicle this slow or slower counts as standing")
                && set.Contains("BuildingShadowInset, BoxWalkingPaceKmh, RoundaboutEntryRule)") && !set.Contains("public int BoxMovingSpeedKmh"),
                "JR-T-056 settings: Walking pace slider 0-15 km/h step 1, default 5, new key, label + description, packed into the tuning");
            Check(set.IndexOf("SetDefaults();", StringComparison.Ordinal) > 0 && set.IndexOf("SetDefaults();", StringComparison.Ordinal) < set.IndexOf("public override void SetDefaults()", StringComparison.Ordinal),
                "JR-T-056 settings: the constructor runs SetDefaults (a saved file without the walking pace key loads 5)");
            Check(set.Contains("BoxLookAheadMetres = (int)RoomScan.LookPastSightMetres;") && !set.Contains("BoxMovingSpeedKmh =")
                && set.Contains("BoxViewBlockers = BoxViewBlockers.LargeVehicles;") && set.Contains("GiveWayLookAheadSeconds = ArrivalProjection.StockLookAhead;"),
                "settings: defaults 100 m, large vehicles only, 2 s (JR-T-055: no moving-speed setting)");
            Check(!set.Contains("public int BoxMovingSpeedKmh") && !set.Contains("GetOptionLabelLocaleID(nameof(JunctionRulesSettings.BoxMovingSpeedKmh))"),
                "JR-T-055: the A2 slider is gone (property, label, description); an old saved value has no property to land on and is skipped");
            Check(set.Contains("[SettingsUISlider(min = LookTuning.SightMin, max = LookTuning.SightMax, step = LookTuning.SightStep") && set.Contains("[SettingsUISlider(min = LookTuning.LookAheadMin, max = LookTuning.LookAheadMax, step = LookTuning.LookAheadStep")
                && LookTuning.SightMin == 25f && LookTuning.SightMax == 250f && LookTuning.SightStep == 5f && LookTuning.LookAheadMin == 0f && LookTuning.LookAheadMax == 6f && LookTuning.LookAheadStep == 0.5f, "settings: slider ranges 25-250 m step 5, 0-6 s step 0.5");
            foreach (string key in new[] { "BoxLookAheadMetres", "BoxViewBlockers", "GiveWayLookAheadSeconds" })
                Check(set.Contains($"GetOptionLabelLocaleID(nameof(JunctionRulesSettings.{key}))") && set.Contains($"GetOptionDescLocaleID(nameof(JunctionRulesSettings.{key}))"), $"settings: en-US label and description for {key}");
            Check(set.Contains("GetEnumValueLocaleID(BoxViewBlockers.LargeVehicles)") && set.Contains("GetEnumValueLocaleID(BoxViewBlockers.AllVehicles)"), "settings: en-US names for both view-blocker choices");
            Check(sw.Contains("TuningHandoff.Publish(") && br.Contains("AppliedTuning") && br.Contains("TuningHandoff.Requested"), "wiring: the switch system publishes the tuning, the bridge applies it per step");
            Check(nav.Contains("public int m_JRTuning;") && nav.Contains("m_JRTuning = ") && nav.Contains("AppliedTuning") && nav.Contains("m_JRTuning)"), "wiring: the copy's job carries m_JRTuning into the junction rules");
            Check(wj.Contains("scan.Sight = SightView.Begin(m_Tuning);") && !wj.Contains("MinSpeed") && wj.Contains("LookTuning.LookAhead(m_Tuning)"),
                "wiring: the junction rules use A1, A3 (box scan) and A4 (gap projection); no moving speed (JR-T-055)");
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
            // JR-T-054 (1.6.4): every mode without the JR-T-042 cap (1.6.3 numbers: the JR-T-054 digest)
            // JR-T-055 (1.6.5): + two attribution runs (large only): no brake lights read, and the 1.6.4 moving speed kept on top
            // JR-T-056 (1.6.6): + walking pace off (setting 0), the 1.6.5 one-update brake read, and 1.6.5 itself (both) per A3 choice
            // JR-T-057 (1.6.7): runs 0-6 with the proved-blocked memory; + the split "proved-blocked off (zebra F3 only)" per A3
            // choice (the sims have no credit-mode zebra room, so that split is the 1.6.6 rule here); 1.6.5 runs without it
            // JR-T-061s: runs 0-10 with the size-tier rule (s_SimTierRule); + run 11 = the 1.6.10 class flag, all vehicles block (memory on, as run 1)
            foreach (int run in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11 })
            {
                int mode = run == 1 || run == 8 || run == 10 || run == 11 ? 1 : run == 2 ? 2 : 0;
                string name = run == 0 ? "1.6.7, large only (default)" : run == 1 ? "1.6.7, all vehicles block" : run == 2 ? "1.6.7, no vehicle blocks (split only)"
                    : run == 3 ? "1.6.7 split: no brake lights read (moving above walking pace = carries on)" : run == 4 ? "1.6.7 split: 1.6.4 moving speed kept (under 5 m/s not braking = stands)"
                    : run == 5 ? "1.6.7 split: walking pace off (setting 0), two-update brake read" : run == 6 ? "1.6.7 split: one-update brake read (1.6.5), walking pace 5 km/h"
                    : run == 7 ? "1.6.5 (walking pace off + one-update read), large only" : run == 8 ? "1.6.5 (walking pace off + one-update read), all vehicles block"
                    : run == 9 ? "1.6.7 split: proved-blocked off (zebra F3 only), large only" : run == 10 ? "1.6.7 split: proved-blocked off (zebra F3 only), all vehicles block"
                    : "1.6.10 class flag (JR-T-061s before), all vehicles block";
                s_SimTierRule = run != 11;
                s_SimBlockers = mode;
                s_SimStopSplit = run == 3 ? 1 : run == 4 ? 2 : 0;
                s_SimWalk = run == 5 || run == 7 || run == 8 ? 0f : StopPoint.DefaultWalkingPace;
                s_SimOneUpdate = run == 6 || run == 7 || run == 8;
                s_SimProved = run <= 6 || run == 11;   // JR-T-061s: run 11 compares with 1.6.10 run 1 (memory on)
                s_SimProvedHeld = 0;
                try
                {
                    int viol = 0, nose = 0, resid = 0; bool drained = true;
                    for (int seed = 1; seed <= 20; seed++)
                        foreach (int which in new[] { 0, 1, 2 })
                        {
                            SimLane Make() => which == 0 ? Alderwood(ExitBands.MergeGapMetres) : which == 1 ? Alderbrook(ExitBands.MergeGapMetres) : Chained(ExitBands.MergeGapMetres);
                            var on = SimRun(Make(), seed, true, 2400, 2400, true, false, out _, true);
                            viol += on.violations; nose += on.nose; resid += on.residual; drained &= on.drained;
                        }
                    int pauses = 0, need = 0, stood = 0, look = 0, dead = 0, through = 0;
                    foreach (LpScene sc in LpScenes())
                        for (int seed = 1; seed <= 20; seed++)
                        {
                            LpResult on = LpRun(sc, seed, true);
                            pauses += on.Pauses; need += on.Needless; stood += on.StoodSteps; through += on.Through; drained &= on.Drained;
                            if (sc.HardStop) dead += on.StoodLook; else look += on.StoodLook;
                        }
                    VisibleStopTotals vs = VisibleStopRuns(false);
                    FbTally fb = FbReplay(FbLoad(), true);
                    Console.WriteLine($"  JR-T-057 numbers, {name}: box set standing {viol}, nose {nose}, light-change residual {resid}; scenes pauses {pauses}, needless {need}, stood {stood}, let in {look} + {dead} dead, through {through};"
                        + $" seen stop: set {vs.SetViolOn}, nose {vs.SetNoseOn}, scenes pauses {vs.PausesOn}, needless {vs.NeedOn}, stood {vs.StoodOn}, let in {vs.StoodLook} + {vs.StoodLookDead} dead;"
                        + $" Fernbrook held / needless / stood {fb.Held} / {fb.Needless} / {fb.Misjudged}; proved-blocked holds {s_SimProvedHeld}");
                    Check(drained && vs.Drained, $"JR-T-057 numbers, {name}: everything drains (no deadlock)");
                    // JR-T-057: throughput of the default measured 32210 (1.6.6: 32503; look-past off: 31393): guarded ~1% below,
                    // and never below look-past off (the stricter reading 'held until it leaves the box' measured 30473: rejected)
                    if (run == 0) Check(through >= 31900, $"JR-T-057 numbers, {name}: throughput stays above look-past off ({through} >= 31900; 1.6.6: 32503; off: 31393)");
                    // the split without the memory is 1.6.6 exactly (the sims have no credit-mode zebra room)
                    // JR-T-061s: Large only is unchanged by the tier rule (tier 3 = the sims' large class): = 1.6.9 exactly
                    if (run == 0) Check(viol == 9965 && nose == 730 && resid == 3872 && pauses == 9226 && need == 821 && through == 32210 && vs.SetViolOn == 9392 && fb.Held == 1,
                        $"JR-T-061s numbers, {name}: = 1.6.9 ({viol} / {nose} / {resid} / {pauses} / {need} / {through} / {vs.SetViolOn} / {fb.Held})");
                    // the 1.6.10 class flag reproduces 1.6.10 run 1 (all vehicles, memory on) exactly
                    if (run == 11) Check(viol == 71171 && nose == 5750 && pauses == 7610 && through == 32305 && vs.SetViolOn == 73313,
                        $"JR-T-061s numbers, {name}: = 1.6.10 all vehicles ({viol} / {nose} / {pauses} / {through} / {vs.SetViolOn})");
                    if (run == 9) Check(viol == 44544 && nose == 5293 && pauses == 5441 && through == 32503 && vs.SetNoseOn == 5364 && s_SimProvedHeld == 0,
                        $"JR-T-057 numbers, {name}: = 1.6.6 ({viol} / {nose} / {pauses} / {through} / {vs.SetNoseOn})");
                }
                finally { s_SimBlockers = 0; s_SimStopSplit = 0; s_SimWalk = StopPoint.DefaultWalkingPace; s_SimOneUpdate = false; s_SimProved = true; s_SimProvedHeld = 0; s_SimTierRule = true; }
            }
        }
    }
}
