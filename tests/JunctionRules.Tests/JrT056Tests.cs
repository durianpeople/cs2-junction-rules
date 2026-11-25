// JR-T-056 (1.6.6, owner ruling 25 Nov 2026): a seen vehicle at or below the walking pace (setting, default 5 km/h, 0 = off)
// counts as standing where it is, braking or not, any class, wherever the look-past judges room; brake lights count only
// when shown over the last two updates (review F3). Room margin in every case: RoomScan.DefaultMargin (1 m): a 4.2 m car
// needs 5.2 m past the box.
using System;
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>The job's stop travel from a vehicle's last three speeds (oldest first), one game update apart, at walking pace <paramref name="walk"/>.</summary>
        private static float T56Stop(float s2, float s1, float s, float maxBraking, float walk)
            => StopPoint.Travel(s, s1, s2, maxBraking, StopPoint.GameStep, walk);

        private static void JrT056RuleTests()
        {
            float step = StopPoint.GameStep, walk = StopPoint.DefaultWalkingPace;
            float k3 = 3f / 3.6f, k5 = 5f / 3.6f, k10 = 10f / 3.6f;
            Check(StopPoint.DefaultWalkingPaceKmh == 5 && Math.Abs(walk - 5f / 3.6f) < 1e-6f && StopPoint.WalkingPace(0f) == 0f && StopPoint.WalkingPace(-2f) == 0f,
                "JR-T-056: default walking pace 5 km/h (1.39 m/s); 0 or less = off");

            // ---- steady 3 km/h: stands, in the box (queued) and past it; WAIT when the room is short
            float st3 = T56Stop(k3, k3, k3, 15f, walk);
            Check(st3 == 0f, "steady 3 km/h (not braking): stands where it is (travel 0)");
            RoomScan past = T55Scan();
            past.AddSeen(3f, 4.5f, 0f, 7, 1, st3, false, default);      // rear 3 m past the box: 3 < 5.2
            past.FinishLookPast();
            RoomScan pastRoom = T55Scan();
            pastRoom.AddSeen(8f, 4.5f, 0f, 7, 1, st3, false, default);  // rear 8: room enough
            pastRoom.FinishLookPast();
            Check(!past.HasRoom && past.BlockerIndex == 7 && Math.Abs(past.MinRoomNow - 3f) < 1e-4f && pastRoom.HasRoom,
                "steady 3 km/h past the box, rear at 3 m: counts standing: WAIT naming it; rear at 8 m: room: GO");
            RoomScan inBox = T55Scan();
            inBox.AddQueuedSeen(4.5f, -5f, st3, 5, 1, false, default);
            inBox.AddSeen(30f, 4.5f, 0f, 7, 1, StopPoint.CarriesOn, false, default);
            inBox.FinishLookPast();
            Check(!inBox.HasRoom && inBox.BlockerIndex == 5 && inBox.Refusal == (byte)LookPastRefusal.FollowedStops,
                "steady 3 km/h in the box (followed through it): stands in the box: WAIT, followed_vehicle_stops (10)");
            // a queue at walking pace: the vehicles before it pack behind it (JR-T-029)
            RoomScan pack = T55Scan();
            pack.AddSeen(1f, 4.5f, 0f, 6, 1, T56Stop(8f, 8f, 8f, 15f, walk), false, default);   // carries on
            pack.AddSeen(8f, 4.5f, 0f, 7, 1, st3, false, default);                              // the 3 km/h tail, rear 8
            pack.FinishLookPast();
            Check(!pack.HasRoom && pack.BlockerIndex == 7 && Math.Abs(pack.MinRoomPredicted - (8f - 4.5f - RoomScan.Spacing)) < 1e-3f,
                $"a car carrying on ahead of a 3 km/h tail packs behind it: room {pack.MinRoomPredicted:0.0} < 5.2: WAIT naming the tail");

            // ---- 10 km/h steady, clear road: carries on
            float st10 = T56Stop(k10, k10, k10, 15f, walk);
            RoomScan clear = T55Scan();
            clear.AddSeen(1f, 4.5f, 0f, 7, 1, st10, false, default);
            clear.FinishLookPast();
            Check(st10 == StopPoint.CarriesOn && clear.HasRoom && clear.AdmittedByLookPast, "steady 10 km/h, seen road clear: carries on: GO");

            // ---- 5 km/h exactly: stands; just above: carries on
            Check(T56Stop(k5, k5, k5, 15f, walk) == 0f && StopPoint.Steady(k5, walk) == 0f && T56Stop(5.1f / 3.6f, 5.1f / 3.6f, 5.1f / 3.6f, 15f, walk) == StopPoint.CarriesOn,
                "5 km/h exactly = the walking pace: stands; 5.1 km/h steady: carries on");
            // braking or not: at or below the walking pace it stands where it is (no stop distance added)
            Check(T56Stop(k5 + 2f * 15f * step, k5 + 15f * step, k5, 15f, walk) == 0f && T56Stop(2f, 1.5f, 1f, 15f, walk) == 0f,
                "at or below the walking pace braking or not: stands (travel 0)");

            // ---- one-update ease-off (a bend, a step-down to a new cruise): carries on; two-update braking: stop point
            float e1 = T56Stop(14f, 14f, 10f, 15f, walk);   // 14 -> 10 in the latest update only (lights on only now)
            float e2 = T56Stop(14f, 10f, 10f, 15f, walk);   // stepped down an update ago, cruising now
            Check(StopPoint.BrakeLights(14f, 10f, step) && e1 == StopPoint.CarriesOn && e2 == StopPoint.CarriesOn,
                "one-update ease-off 14 -> 10 m/s (lights on for one update only, now or the update before): carries on");
            Check(StopPoint.Travel(10f, 14f, 15f, step) < StopPoint.CarriesOn, "  (the 1.6.5 one-update read stopped the same car after 3.3 m: review F3)");
            float b2 = T56Stop(14f, 12f, 10f, 15f, walk);  // 2 m/s per update over two updates: 7.5 m/s2
            Check(Math.Abs(b2 - 100f / 15f) < 1e-3f, $"two-update braking 14 -> 12 -> 10 m/s: stop point after v^2 / (2 * 7.5) = {b2:0.00} m");
            float bv = 6f - 2f * step * 3f, bt = T56Stop(6f, 6f - 1f * step * 3f, bv, 15f, walk);
            RoomScan brk = T55Scan();
            brk.AddSeen(1f, 4.5f, 0f, 7, 1, bt, false, default);   // 6 -> 5.2 -> 4.4 m/s at 3 m/s2: stops 3.2 m on: rear 4.2 < 5.2
            brk.FinishLookPast();
            Check(bt > 0f && bt < StopPoint.CarriesOn && !brk.HasRoom && brk.BlockerIndex == 7,
                $"two-update braking at 3 m/s2 from 6 m/s: stops {bt:0.00} m on, rear {1f + bt:0.00} < 5.2: WAIT naming it");
            // observed over two updates is clamped to the prefab rate
            Check(Math.Abs(T56Stop(12f, 8f, 4f, 15f, walk) - 16f / 30f) < 1e-4f && Math.Abs(T56Stop(12f, 8f, 4f, 12f, walk) - 16f / 24f) < 1e-4f,
                "two-update observed 15 m/s2 per update clamped: car (15) 0.53 m, bus (12) 0.67 m");

            // ---- setting 0 = 1.6.5: the walking pace is off; for every speed history that is steady or braking evenly over both
            // updates, the two-update read gives the 1.6.5 one-update travel (the brake read change is the separate F3 change)
            var rnd = new Random(56);
            bool same = true; int n = 0;
            for (int i = 0; i < 4000; i++)
            {
                float s = (float)rnd.NextDouble() * 14f, b = rnd.Next(3) == 0 ? 0f : (float)rnd.NextDouble() * 15f;
                float s1 = s + b * step, s2 = s1 + b * step, mb = rnd.Next(2) == 0 ? 15f : 12f;
                float t165 = StopPoint.Travel(s, s1, mb, step), t0 = T56Stop(s2, s1, s, mb, 0f);
                bool lightsBoth = StopPoint.BrakeLights(s2, s1, step) == StopPoint.BrakeLights(s1, s, step);
                if (!lightsBoth) continue;   // the lights' own threshold moves with the speed: a borderline case may light only once
                n++;
                if (!(t165 == t0 || Math.Abs(t165 - t0) < 1e-3f * Math.Max(1f, t165))) same = false;
            }
            Check(same && n > 3000, $"walking pace 0: {n} steady / evenly braking histories give exactly the 1.6.5 travel");
            RoomScan off = T55Scan(); off.WalkingPace = 0f;
            off.AddQueued(4.5f, k3, 5, 1);
            off.Add(3f, 4.5f, 0f, 7, 1, k3);
            off.FinishLookPast();
            RoomScan on = T55Scan();
            on.AddQueued(4.5f, k3, 5, 1);
            on.FinishLookPast();
            Check(off.HasRoom && off.AdmittedByLookPast && !on.HasRoom && on.BlockerIndex == 5,
                "speed-only calls: walking pace 0 = 1.6.5 (3 km/h queued and 3 m past the box, not braking: both carry on: GO); default: the queued one stands in the box: WAIT");
            RoomScan off2 = T55Scan(); off2.WalkingPace = 0f;
            off2.AddQueued(4.5f, k3, 5, 1);
            off2.Add(10f, 4.5f, 0f, 7, 1, k3);
            off2.FinishLookPast();
            Check(off2.HasRoom, "walking pace 0: 3 km/h queued and past the box (rear 10), not braking: GO as in 1.6.5");

            // ---- any class: the same threshold for a car, a bus and an artic (two elements, one vehicle)
            RoomScan car = T55Scan(), bus = T55Scan(), art = T55Scan();
            car.AddSeen(3f, 4.5f, 0f, 7, 1, T56Stop(k3, k3, k3, 15f, walk), false, default);
            bus.AddSeen(3f, 12f, 0f, 7, 1, T56Stop(k3, k3, k3, 12f, walk), true, default);
            art.AddSeen(3f, 12f, 0f, 7, 1, T56Stop(k3, k3, k3, 13f, walk), true, default);    // trailer
            art.AddSeen(14f, 5.5f, 0f, 7, 1, T56Stop(k3, k3, k3, 13f, walk), true, default);  // its tractor
            car.FinishLookPast(); bus.FinishLookPast(); art.FinishLookPast();
            Check(!car.HasRoom && !bus.HasRoom && !art.HasRoom && car.BlockerIndex == 7 && bus.BlockerIndex == 7 && art.BlockerIndex == 7,
                "any class at 3 km/h, rear 3 m past the box: car, bus and artic all stand: WAIT (one rule, no class case)");
            RoomScan carQ = T55Scan(), busQ = T55Scan();
            carQ.AddQueuedSeen(4.5f, -5f, T56Stop(k3, k3, k3, 15f, walk), 5, 1, false, default);
            busQ.AddQueuedSeen(12f, -13f, T56Stop(k3, k3, k3, 12f, walk), 5, 1, true, default);
            carQ.FinishLookPast(); busQ.FinishLookPast();
            Check(!carQ.HasRoom && !busQ.HasRoom && carQ.Refusal == busQ.Refusal && busQ.Refusal == (byte)LookPastRefusal.FollowedStops,
                "any class queued in the box at 3 km/h: car and bus alike: WAIT, followed_vehicle_stops");

            // ---- hidden stays free: a 3 km/h car behind a view-blocking lorry (path order) is not read
            RoomScan hid = T55Scan();
            hid.AddSeen(1f, 12f, 0f, 3, 1, StopPoint.CarriesOn, true, default);
            hid.AddSeen(14f, 4.5f, 0f, 4, 1, T56Stop(k3, k3, k3, 15f, walk), false, default);
            hid.FinishLookPast();
            Check(hid.HasRoom && hid.HiddenSeen == 1 && hid.OccluderIndex == 3, "a 3 km/h car hidden behind a lorry is not read: free (GO)");
            // with an eye: hidden by a vehicle footprint on the straight line: not read either
            RoomScan eye = EyeScan(4.2f);
            eye.AddSeen(1f, 12f, 0f, 3, 1, StopPoint.CarriesOn, true, OnRoad(1f, 12f));
            eye.AddSeen(16f, 4.5f, 0f, 4, 1, T56Stop(k3, k3, k3, 15f, walk), false, OnRoad(16f, 4.5f));
            eye.FinishLookPast();
            Check(eye.HasRoom && eye.HiddenByVehicle == 1, "eye known: the 3 km/h car behind the lorry's footprint is hidden: free (GO)");
        }

        private static void JrT056RepoTests()
        {
            string root = RepoRoot();
            string wj = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string zs = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "ZebraSections.cs"));
            string sp = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "StopPoint.cs"));
            Check(wj.Contains("scan.WalkingPace = LookTuning.WalkingPace(m_Tuning);")
                && wj.Contains("StopTravel(lw, qv, scan.WalkingPace, ref moving") && wj.Contains("StopTravel(who, fwd, scan.WalkingPace, ref moving")
                && wj.Contains("if (StopPoint.Stands(speed, walkingPace)) return 0f;"),
                "job: the one HasRoomPast scan (every box kind, exit zebra wait) sets the setting's walking pace; both StopTravel sites (queued, past) pass it");
            Check(zs.Contains("StopPoint.Steady(speed, WalkingPace)") && !zs.Contains("StopPoint.Steady(speed)") && zs.Contains("r.WalkingPace = StopPoint.DefaultWalkingPace;"),
                "RoomScan: the speed-only calls apply the scan's walking pace; Begin sets the default");
            Check(sp.Contains("bool lights = ring.BrakeLights(latest) && ring.BrakeLights(prev);") && sp.Contains("Observed(before2, now, 2f * step)") && sp.Contains("if (n < 3 || n > 32) return CarriesOn;"),
                "StopPoint.FromFrames: lights in both of the last two frames, b_obs over two updates, a ring under 3 frames unread");
            // give-way and physical braking untouched
            string eg = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRExitGiveWay.cs"));
            string ce = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "ExitGiveWay.cs"));
            Check(!eg.Contains("WalkingPace") && !ce.Contains("WalkingPace") && !eg.Contains("StopPoint.") && !ce.Contains("StopPoint."),
                "give-way untouched: no walking pace or stop point in the exit / entry give-way");
        }
    }
}
