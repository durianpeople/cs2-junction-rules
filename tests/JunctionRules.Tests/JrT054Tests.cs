using System;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-054 (1.6.4, owner ruling 25 Nov 2026): "Unseen exit should not count as a block. If a car in the box in front is very
    /// slow or stopped, the car behind can reasonably think the exit is probably blocked. If not, even when the exit is not seen,
    /// there is no reason to assume the exit is blocked." + "if it sees a car a few cars ahead being blocked, under 100 m, it
    /// should count as blocking." The JR-T-042 cap is gone: a seen vehicle moving at the moving speed or faster carries on with
    /// the full credit, seen road past it or not; a seen slower one within the sight counts where it stands (the ones before it
    /// pack behind it); a hidden or out-of-sight vehicle is not read (free). The owner's eight cases: the deciding vehicle is a
    /// 12 m bus needing 13.5 m past the box (12 m + 1.5 m margin), defaults otherwise (large vehicles block the view, 100 m
    /// sight, 18 km/h moving speed). The eye at (0, 0), the path runs north, the window start (box far end) at z = 10.
    /// Built with -p:DefineConstants=JR163 against 1.6.3 (d0b6686) the same cases assert the 1.6.3 verdicts (the cap fed by
    /// its path points as the job did); without it the 1.6.4 verdicts. JR-T-055 (1.6.5): seen vehicles count at their predicted
    /// stop point (brake lights); with no braking given every verdict stays except S4 (a slow bus that is not braking carries on).
    /// </summary>
    internal static partial class Program
    {
        private const float BusLength = 12f, BusMargin = 1.5f;   // Needed = 13.5 m
        private const float Moving = 8f;                        // m/s (29 km/h): at / above the 18 km/h moving speed
        private const float Crawl = 5f / 3.6f;                  // 5 km/h

        /// <summary>The bend of cases B1-B3: straight north to the window start, then a right-hand bend of radius 25 m.</summary>
        private const float BendRadius = 25f;

        private static void BendAt(float s, out float x, out float z)
        {
            if (s <= 0f) { x = 0f; z = Window + s; return; }
            double t = s / BendRadius;
            x = (float)(BendRadius - BendRadius * Math.Cos(t));
            z = (float)(Window + BendRadius * Math.Sin(t));
        }

        /// <summary>A vehicle on the bend: rear s path metres past the window start, length len, a box along the tangent at its middle.</summary>
        private static VehicleBox OnBend(float rear, float len)
        {
            float mid = rear + 0.5f * len;
            BendAt(mid, out float x, out float z);
            double t = mid > 0f ? mid / BendRadius : 0.0;
            return VehicleBox.At(x, z, (float)Math.Sin(t), (float)Math.Cos(t), -1.25f, 1.25f, -0.5f * len, 0.5f * len);
        }

        /// <summary>The deciding 12 m bus's scan (look-past on, defaults, eye at the front tip (0, 0)).</summary>
        private static RoomScan BusScan()
        {
            RoomScan r = RoomScan.Begin(BusLength, BusMargin);
            r.FreeNow = true; r.LookPast = true; r.SightLeft = float.MaxValue;
            r.SetEye(0f, 0f);
            return r;
        }

        /// <summary>Ends the scan as the job does (1.6.3: the cap's path points first).</summary>
        private static void Finish(ref RoomScan r, bool bend)
        {
#if JR163
            var nb = new BoxLines();
            if (bend) Feed(ref r, ref nb, 0f, 100f, BendAt); else Feed(ref r, ref nb, 0f, 100f);
#endif
            r.FinishLookPast();
        }

        /// <summary>The verdict expected: 1.6.3 (JR163 build) or 1.6.4.</summary>
        private static bool Expect(bool before, bool after)
        {
#if JR163
            return before;
#else
            return after;
#endif
        }

        private static string Go(bool room) => room ? "GO" : "WAIT";

        private static void JrT054CaseTests()
        {
            const int Bus = 5, Car = 7, Ahead = 6;
            // the bus ahead in the box on the straight: z 1.5..13.5 (it straddles the window start), facing north
            VehicleBox busInBox = VehicleBox.At(0f, 7.5f, 0f, 1f, -1.25f, 1.25f, -6f, 6f);
            VehicleBox carInBox = VehicleBox.At(0f, 5.25f, 0f, 1f, -1f, 1f, -2.25f, 2.25f);

            // ======== S1: a moving bus in the box, nothing seen past it: 1.6.3 WAIT (cap) -> 1.6.4 GO
            RoomScan s1 = BusScan();
            s1.AddQueued(BusLength, Moving, Bus, 1, true, busInBox);
            Finish(ref s1, false);
            Check(s1.HasRoom == Expect(false, true), $"JR-T-054 S1: moving bus in the box, nothing seen past it: {Go(s1.HasRoom)} (1.6.3 WAIT, 1.6.4 GO)");

            // ======== S2: same + a stopped car right behind it, hidden by it: WAIT -> GO (not read)
            RoomScan s2 = BusScan();
            s2.AddQueued(BusLength, Moving, Bus, 1, true, busInBox);
            s2.Add(4f, 4.5f, 0f, Car, 1, 0f, false, OnRoad(4f, 4.5f));
            Finish(ref s2, false);
            Check(s2.HasRoom == Expect(false, true) && s2.HiddenByVehicle == 1 && s2.OccluderIndex == Bus,
                $"JR-T-054 S2: + a stopped car hidden behind the bus (not read): {Go(s2.HasRoom)} (1.6.3 WAIT, 1.6.4 GO; the follower may stand in the box: owner accepted)");

            // ======== S3: a moving car in the box (not view-blocking), a stopped car seen past it, packed room 12.5 m: WAIT both
            RoomScan s3 = BusScan();
            s3.AddQueued(4.5f, Moving, Ahead, 1, false, carInBox);
            s3.Add(18f, 4.5f, 0f, Car, 1, 0f, false, OnRoad(18f, 4.5f));
            Finish(ref s3, false);
            Check(!s3.HasRoom && s3.BlockerIndex == Car && Math.Abs(s3.MinRoomPredicted - 12.5f) < 1e-3f,
                $"JR-T-054 S3: moving car in the box, stopped car seen past it, packed room {s3.MinRoomPredicted:0.0} m < 13.5: WAIT (both), naming the stopped car");

            // ======== S4: the bus in the box at 5 km/h. 1.6.4: WAIT (a slow view-blocking vehicle in the box counted where it stood,
            // slow_vehicle_ahead). JR-T-055 (1.6.5, owner 25 Nov 2026: a seen vehicle counts at its predicted stop point, no speed
            // threshold, no class split): not braking it carries on: GO; braking (brake lights) it stops 0.08 m on (5 km/h at
            // 12 m/s2), in the box: WAIT (followed_vehicle_stops); standing: WAIT.
            RoomScan s4 = BusScan();
            s4.AddQueued(BusLength, Crawl, Bus, 1, true, busInBox);
            Finish(ref s4, false);
#if JR163
            Check(!s4.HasRoom && s4.BlockerIndex == Bus, "JR-T-054 S4: bus in the box at 5 km/h: WAIT (1.6.3), naming the bus");
#else
            // JR-T-056 (1.6.6, owner ruling 25 Nov 2026): 5 km/h is the default walking pace: the bus counts as standing: WAIT
            // (followed_vehicle_stops); walking pace off (0) = the 1.6.5 verdict GO
            Check(!s4.HasRoom && s4.BlockerIndex == Bus && s4.Refusal == (byte)LookPastRefusal.FollowedStops,
                "JR-T-056 S4: bus in the box at 5 km/h (= the walking pace), not braking: stands: WAIT, followed_vehicle_stops (1.6.3 / 1.6.4 WAIT, 1.6.5 GO)");
            RoomScan s4o = BusScan(); s4o.WalkingPace = 0f;
            s4o.AddQueued(BusLength, Crawl, Bus, 1, true, busInBox);
            Finish(ref s4o, false);
            Check(s4o.HasRoom, "JR-T-056 S4: walking pace off (0): the bus at 5 km/h not braking carries on: GO (1.6.5)");
            RoomScan s4b = BusScan();
            s4b.AddQueuedSeen(BusLength, 1.5f - Window, StopPoint.Travel(Crawl, true, 20f, 12f), Bus, 1, true, busInBox);
            Finish(ref s4b, false);
            Check(!s4b.HasRoom && s4b.BlockerIndex == Bus && s4b.Refusal == (byte)LookPastRefusal.FollowedStops,
                "JR-T-055 S4: the same bus braking (observed 20 m/s2 clamped to its 12): stops in the box: WAIT, followed_vehicle_stops");
            RoomScan s4s = BusScan();
            s4s.AddQueuedSeen(BusLength, 1.5f - Window, StopPoint.Travel(0f, true, 0f, 12f), Bus, 1, true, busInBox);
            Finish(ref s4s, false);
            Check(!s4s.HasRoom && s4s.BlockerIndex == Bus, "JR-T-055 S4: the bus standing in the box (0 m/s): WAIT");
            // a slow CAR in the box (not view-blocking): judged exactly as the bus (one rule for every class)
            RoomScan s4c = BusScan(); s4c.WalkingPace = 0f;   // JR-T-056: walking pace off (1.6.5)
            s4c.AddQueued(4.5f, Crawl, Ahead, 1, false, carInBox);
            Finish(ref s4c, false);
            RoomScan s4cw = BusScan();                         // JR-T-056: default walking pace: stands, as the bus
            s4cw.AddQueued(4.5f, Crawl, Ahead, 1, false, carInBox);
            Finish(ref s4cw, false);
            RoomScan s4cb = BusScan();
            s4cb.AddQueuedSeen(4.5f, 3f - Window, StopPoint.Travel(Crawl, true, 3f, 15f), Ahead, 1, false, carInBox);
            Finish(ref s4cb, false);
            Check(s4c.HasRoom && !s4cb.HasRoom && s4cb.Refusal == (byte)LookPastRefusal.FollowedStops && !s4cw.HasRoom && s4cw.Refusal == (byte)LookPastRefusal.FollowedStops,
                "JR-T-055 / JR-T-056 S4: a slow car in the box: walking pace off not braking GO, braking WAIT; default walking pace WAIT (as the bus: no class split)");
#endif

            // ======== S5: a moving car in the box, a stopped car 105 m away (beyond the 100 m sight): GO both
            RoomScan s5 = BusScan();
            s5.SightMetres = SimSightMetres;   // JR-T-088 step 5: the case is about the 100 m sight (default 200 m)
            s5.AddQueued(4.5f, Moving, Ahead, 1, false, carInBox);
            s5.Add(95f, 4.5f, 0f, Car, 1, 0f, false, OnRoad(95f, 4.5f));
            Finish(ref s5, false);
            Check(s5.HasRoom && s5.BeyondSightSkipped == 1, "JR-T-054 S5: stopped car at 105 m (beyond the sight, not read): GO (both)");

            // ======== B1 (bend R 25 m): a moving bus past the box (rear 7 m), a stopped car round the bend, rear hidden by the bus,
            // front seen (read), packed room 7 m: WAIT both
            RoomScan b1 = BusScan();
            VehicleBox busBend = OnBend(7f, BusLength);
            b1.Add(7f, BusLength, 10f, Bus, 1, Moving, true, busBend);
            VehicleBox carB1 = OnBend(20f, 4.5f);
            b1.Add(20f, 4.5f, 0f, Car, 1, 0f, false, carB1);
            Finish(ref b1, true);
            Check(!b1.HasRoom && b1.HiddenSeen == 0 && Math.Abs(b1.MinRoomNow - 7f) < 1e-3f,
                $"JR-T-054 B1: bend, stopped car with its rear hidden by the bus and its front seen (read), packed room {b1.MinRoomNow:0.0} m: WAIT (both)");
            RoomScan b1Rear = BusScan(); b1Rear.Sight.RearOnly = true;
            b1Rear.Add(7f, BusLength, 10f, Bus, 1, Moving, true, busBend);
            Check(b1Rear.VehicleHides(carB1, Car, 1, out int b1Occ, out _) && b1Occ == Bus, "JR-T-054 B1 geometry: the car's rear line is blocked by the bus (front seen: either end)");

            // ======== B2: the moving bus in the box (rear 5 m before the window start), a stopped car wholly in its shadow: WAIT -> GO
            VehicleBox busB = OnBend(-5f, BusLength);
            RoomScan b2 = BusScan();
            b2.AddQueued(BusLength, Moving, Bus, 1, true, busB);
            b2.Add(8f, 4.5f, 0f, Car, 1, 0f, false, OnBend(8f, 4.5f));
            Finish(ref b2, true);
            Check(b2.HasRoom == Expect(false, true) && b2.HiddenByVehicle == 1,
                $"JR-T-054 B2: bend, stopped car wholly in the bus's shadow (not read): {Go(b2.HasRoom)} (1.6.3 WAIT, 1.6.4 GO)");

            // ======== B3: the same bus, a clear bend, the stretch just past the bus hidden (seen again from 17 m): WAIT -> GO
            RoomScan b3 = BusScan();
            b3.AddQueued(BusLength, Moving, Bus, 1, true, busB);
            Finish(ref b3, true);
            Check(b3.HasRoom == Expect(false, true), $"JR-T-054 B3: bend clear, the road just past the bus hidden: {Go(b3.HasRoom)} (1.6.3 WAIT, 1.6.4 GO)");
#if !JR163
            // the B3 geometry: path points 8..16 m past the window start are hidden by the bus, 17 m on seen
            RoomScan g = BusScan();
            g.AddQueued(BusLength, Moving, Bus, 1, true, busB);
            BendAt(12f, out float hx, out float hz); BendAt(17.5f, out float sx, out float sz);
            Check(g.Sight.KeptHides(hx, hz, 0, 0, out int gOcc, out _) && gOcc == Bus && !g.Sight.KeptHides(sx, sz, 0, 0, out _, out _),
                "JR-T-054 B3 geometry: the road 12 m past the window start is in the bus's shadow, 17.5 m is seen");
#endif
        }
    }
}
