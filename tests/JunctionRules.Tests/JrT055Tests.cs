// JR-T-055 (1.6.5, owner ruling 25 Nov 2026): a seen vehicle counts at its predicted stop point (behind a seen standing
// vehicle / queue, at a red stop line, or after its own stop distance when it visibly brakes); the moving-speed threshold
// (A2, 18 km/h) and the 1.6.4 S4 class split are gone. Room margin in every case: RoomScan.DefaultMargin (1 m).
using System;
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>A car X (4.2 m) deciding at a box: look-past on, free now, 100 m sight, margin 1 m: needs 5.2 m past the box.</summary>
        private static RoomScan T55Scan(float length = 4.2f)
        {
            RoomScan r = RoomScan.Begin(length, RoomScan.DefaultMargin);
            r.FreeNow = true; r.LookPast = true; r.SightLeft = RoomScan.LookPastSightMetres;
            return r;
        }

        private static void JrT055StopPointTests()
        {
            float step = StopPoint.GameStep;
            Check(RoomScan.DefaultMargin == 1f && StopPoint.GameStep == 4f / 15f && StopPoint.StandingSpeed == 0.01f,
                "JR-T-055: room margin 1 m (default), game update step 4/15 s, the only floor 1 cm/s (float noise)");
            // the game's brake lights (CarMoveSystem): new <= old * (1 - step / (1 + old)) + 0.1 * step
            Check(StopPoint.BrakeLights(10f, 10f - 15f * step, step) && !StopPoint.BrakeLights(10f, 10f, step) && !StopPoint.BrakeLights(10f, 10.5f, step)
                && StopPoint.BrakeLights(0f, 0f, step) && !StopPoint.BrakeLights(10f, 9.9f, step),
                "brake lights: a full brake shows them; steady, speeding up or a 0.1 m/s coast does not; a standing car shows them (as in the game)");
            Check(Math.Abs(StopPoint.Observed(10f, 6f, step) - 15f) < 1e-4f && StopPoint.Observed(5f, 6f, step) < 0f && StopPoint.Observed(5f, 4f, 0f) == 0f,
                "observed deceleration = speed drop / step (10 -> 6 m/s over 4/15 s = 15 m/s2); speeding up < 0; no step = 0");
            // the rule on plain values
            Check(StopPoint.Travel(0f, true, 5f, 15f) == 0f && StopPoint.Travel(0.005f, false, 0f, 15f) == 0f && StopPoint.Travel(-1f, false, 0f, 15f) == 0f
                && StopPoint.Travel(float.NaN, false, 0f, 15f) == 0f,
                "0 m/s stands (travel 0); under 1 cm/s, reversing or NaN stand as well");
            Check(StopPoint.Travel(4.17f, false, 0f, 15f) == StopPoint.CarriesOn && StopPoint.Travel(0.5f, false, 3f, 15f) == StopPoint.CarriesOn
                && StopPoint.Travel(8f, true, 0f, 15f) == StopPoint.CarriesOn && StopPoint.Travel(8f, true, -2f, 15f) == StopPoint.CarriesOn,
                "not braking (any speed, 15 km/h or 0.5 m/s): carries on; brake lights without a speed drop (holding speed): carries on");
            Check(Math.Abs(StopPoint.Travel(8f, true, 4f, 15f) - 8f) < 1e-4f, "braking: v^2 / 2b (8 m/s at 4 m/s2: 8 m); no reaction term");
            // observed above the prefab braking: clamped (a car cannot slow faster: VehicleUtils.CalculateSpeedRange)
            Check(Math.Abs(StopPoint.Travel(10f, true, 40f, 15f) - 100f / 30f) < 1e-4f && Math.Abs(StopPoint.Travel(10f, true, 14f, 15f) - 100f / 28f) < 1e-4f
                && Math.Abs(StopPoint.Travel(10f, true, 40f, 0f) - 100f / 80f) < 1e-4f,
                "observed 40 m/s2 > m_Braking 15: clamped to 15 (3.33 m); 14 below it is kept; no prefab rate (0): no clamp");
            // bus (12) vs car (15): same speed and observed decel (20, above both): different stop points
            float car = StopPoint.Travel(10f, true, 20f, 15f), bus = StopPoint.Travel(10f, true, 20f, 12f);
            Check(Math.Abs(car - 100f / 30f) < 1e-4f && Math.Abs(bus - 100f / 24f) < 1e-4f && bus > car,
                $"bus (m_Braking 12) stops after {bus:0.00} m, car (15) after {car:0.00} m from 10 m/s, both observed 20 m/s2");
            // from two speeds (the harness / frame form)
            Check(Math.Abs(StopPoint.Travel(6f, 10f, 15f, step) - 36f / 30f) < 1e-4f && StopPoint.Travel(10f, 10f, 15f, step) == StopPoint.CarriesOn
                && Math.Abs(StopPoint.Travel(8f, 10f, 15f, step) - 64f / 15f) < 1e-4f,
                "from the last two speeds: 10 -> 6 over a step (observed 15) stops 1.2 m on; steady carries on; 10 -> 8 (7.5 m/s2) 4.27 m");
            Check(StopPoint.Steady(0f) == 0f && StopPoint.Steady(3f) == StopPoint.CarriesOn, "no history: standing stands, moving carries on");
            // the frame ring: the newest frame carries Moving's velocity; the one before it is the previous update
            Check(StopPoint.LatestFrame(0b0010, 4) == 1 && StopPoint.LatestFrame(0b0110, 4) == 2 && StopPoint.LatestFrame(0b1001, 4) == 0
                && StopPoint.LatestFrame(0b1111, 4) == 0 && StopPoint.LatestFrame(0, 4) == -1 && StopPoint.LatestFrame(1, 1) == -1 && StopPoint.LatestFrame(0b1000, 4) == 3,
                "frame ring: newest = a matching frame whose next does not match (wraps); all match = steady (0); none = -1");
            Check(StopPoint.PreviousFrame(0, 4) == 3 && StopPoint.PreviousFrame(2, 4) == 1, "frame ring: the frame before (wraps)");
            JrT055FromFramesTests();
        }

        /// <summary>JR-T-055b: a frame ring for StopPoint.FromFrames (speeds along x; brake light flags).</summary>
        private struct T55Ring : IFrameRing
        {
            public float[] Speeds;
            public bool[] Lights;
            public int Count => Speeds.Length;
            public void Velocity(int j, out float x, out float y, out float z) { x = Speeds[j]; y = 0f; z = 0f; }
            public bool BrakeLights(int j) => Lights[j];
        }

        private static float T55From(float speed, float[] speeds, bool[] lights, float moving, float maxBraking, out FrameRead read, float walkingPace = 0f)
        {
            T55Ring r = new T55Ring { Speeds = speeds, Lights = lights };
            return StopPoint.FromFrames(speed, ref r, moving, 0f, 0f, maxBraking, StopPoint.GameStep, walkingPace, out read);
        }

        /// <summary>
        /// JR-T-055b (review F2): the job's stop-travel decision as a pure function of the frame ring. JR-T-056 (1.6.6, review F3):
        /// braking only with the lights on in the newest frame AND the one before it; b_obs over those two updates.
        /// </summary>
        private static void JrT055FromFramesTests()
        {
            float step = StopPoint.GameStep;
            float v1 = 10f - 6f * step, v2 = 10f - 12f * step;   // 10 m/s braking at 6 m/s2 over one / two updates
            bool[] two = { false, true, true, false }, one = { false, false, true, false }, off = new bool[4];
            // braking over two updates: newest = frame 2 (equals Moving), frames 1 and 2 lit, frame 0 = 10 m/s: observed 6 m/s2
            float t = T55From(v2, new[] { 10f, v1, v2, 11f }, two, v2, 15f, out FrameRead rd);
            Check(rd == FrameRead.Matched && Math.Abs(t - v2 * v2 / 12f) < 1e-3f,
                $"FromFrames: braking over two updates (10 -> {v1:0.00} -> {v2:0.00} m/s, lights on in both): stops after v^2/(2*6) = {t:0.00} m");
            // JR-T-056: lights in the newest frame only (a one-update ease-off): carries on
            Check(T55From(v2, new[] { 10f, v1, v2, 11f }, one, v2, 15f, out FrameRead r1) == StopPoint.CarriesOn && r1 == FrameRead.Matched,
                "JR-T-056 FromFrames: lights in the newest frame only (one-update ease-off): carries on (matched)");
            // clamp, ring wrapping: newest frame 0, before it frames 3 and 2: 12 -> 6 -> 2 m/s (observed 18.75 over two updates)
            float tc = T55From(2f, new[] { 2f, 11f, 12f, 6f }, new[] { true, false, false, true }, 2f, 15f, out FrameRead rc);
            float tb = T55From(2f, new[] { 2f, 11f, 12f, 6f }, new[] { true, false, false, true }, 2f, 12f, out _);
            Check(rc == FrameRead.Matched && Math.Abs(tc - 4f / 30f) < 1e-4f && Math.Abs(tb - 4f / 24f) < 1e-4f && tb > tc,
                $"FromFrames: ring wraps (newest frame 0, then frames 3 and 2); observed 18.75 clamped: car (15) {tc:0.00} m, bus (12) {tb:0.00} m");
            // not braking: lights off -> carries on
            Check(T55From(v2, new[] { 10f, v1, v2, 11f }, off, v2, 15f, out FrameRead r2) == StopPoint.CarriesOn && r2 == FrameRead.Matched,
                "FromFrames: same speeds, lights off: carries on (matched)");
            // steady: every frame matches -> frame 0, the frames before it the same speed: no drop -> carries on
            Check(T55From(8f, new[] { 8f, 8f, 8f, 8f }, new[] { true, true, true, true }, 8f, 15f, out FrameRead r3) == StopPoint.CarriesOn && r3 == FrameRead.Matched,
                "FromFrames: steady ring (all frames match), lights on but no speed drop: carries on");
            // unmatched ring: no frame equals Moving -> carries on, counted unmatched
            Check(T55From(7f, new[] { 9f, 8f, 7.5f, 9.5f }, two, 7f, 15f, out FrameRead r4) == StopPoint.CarriesOn && r4 == FrameRead.Unmatched,
                "FromFrames: no frame carries Moving's velocity: carries on, read Unmatched");
            Check(T55From(7f, new[] { 7f }, new[] { true }, 7f, 15f, out FrameRead r5) == StopPoint.CarriesOn && r5 == FrameRead.Unmatched
                && T55From(7f, new float[33], new bool[33], 0f, 15f, out FrameRead r6) == StopPoint.CarriesOn && r6 == FrameRead.Unmatched,
                "FromFrames: ring length outside 3..32: carries on, Unmatched");
            // JR-T-056: a ring of 2 frames holds one update only: no two-update read: carries on, Unmatched (the game's ring is 4)
            Check(T55From(6f, new[] { 10f, 6f }, new[] { true, true }, 6f, 15f, out FrameRead r2f) == StopPoint.CarriesOn && r2f == FrameRead.Unmatched,
                "JR-T-056 FromFrames: a ring of 2 frames (one update) carries on, counted Unmatched");
            // 0 m/s: stands, ring not read
            Check(T55From(0f, new[] { 1f, 0f, 2f, 3f }, two, 0f, 15f, out FrameRead r7) == 0f && r7 == FrameRead.NotRead
                && T55From(0.005f, new[] { 1f, 0f, 0f }, new[] { true, true, true }, 0.5f, 15f, out FrameRead r8) == 0f && r8 == FrameRead.NotRead,
                "FromFrames: 0 m/s (or under 1 cm/s) stands where it is, the ring is not read");
            // JR-T-056: at or below the walking pace: stands, ring not read (braking or not); above it: the frames decide
            float wp = StopPoint.WalkingPace(5f);
            Check(T55From(1f, new[] { 1f, 1f, 1f, 1f }, off, 1f, 15f, out FrameRead rw, wp) == 0f && rw == FrameRead.NotRead
                && T55From(wp, new[] { wp, wp, wp, wp }, off, wp, 15f, out _, wp) == 0f
                && T55From(1f, new[] { 1f, 1f, 1f, 1f }, off, 1f, 15f, out _, 0f) == StopPoint.CarriesOn,
                "JR-T-056 FromFrames: 1 m/s steady at walking pace 5 km/h stands (not read); exactly 5 km/h stands; walking pace 0: carries on (1.6.5)");
            // speed of the element read decides the distance (articulated: trailer speed, controller frames)
            float tt = T55From(9f, new[] { 10f, v1, v2, 11f }, two, v2, 15f, out _);
            Check(Math.Abs(tt - 81f / 12f) < 1e-3f, "FromFrames: the element's own speed (9 m/s) with the controller's observed 6 m/s2: 6.75 m");
            // same as the plain three-speed form
            Check(Math.Abs(T55From(4f, new[] { 10f, 7f, 4f }, new[] { false, true, true }, 4f, 15f, out _, wp) - StopPoint.Travel(4f, 7f, 10f, 15f, step, wp)) < 1e-5f,
                "JR-T-056 FromFrames equals Travel(speed, previous, two back, braking, step, walking pace) when the lights are the game's own");
        }

        private static void JrT055RuleTests()
        {
            // ---- 20 km/h braking behind a seen queue: counts stopping there (the queue is nearer than its own stop distance)
            float v20 = 20f / 3.6f;
            RoomScan q = T55Scan();
            q.AddSeen(2f, 4.5f, 0f, 7, 1, StopPoint.Travel(v20, true, 1f, 15f), false, default);   // own stop 15.4 m on
            q.AddSeen(9f, 4.5f, 0f, 8, 1, 0f, false, default);                                        // a standing car, rear 9
            q.FinishLookPast();
            Check(!q.HasRoom && q.BlockerIndex == 8 && Math.Abs(q.MinRoomPredicted - 3.5f) < 1e-4f,
                $"20 km/h braking (own stop 15.4 m on) behind a seen standing car: it stops behind it: room 9 - 5.5 = 3.5 < 5.2: held, naming the queue ({q.MinRoomPredicted:0.0})");
            RoomScan qf = T55Scan();
            qf.AddSeen(2f, 4.5f, 0f, 7, 1, StopPoint.Travel(v20, true, 1f, 15f), false, default);
            qf.AddSeen(12f, 4.5f, 0f, 8, 1, 0f, false, default);
            qf.FinishLookPast();
            Check(qf.HasRoom && qf.AdmittedByLookPast && Math.Abs(qf.MinRoomPredicted - 6.5f) < 1e-4f,
                "the same with the standing car at 12: it stops behind it, 6.5 >= 5.2: X goes");

            // ---- 15 km/h, seen road clear, not braking: carries on
            RoomScan clear = T55Scan();
            clear.AddSeen(1f, 4.5f, 0f, 7, 1, StopPoint.Travel(15f / 3.6f, false, 0f, 15f), false, default);
            clear.FinishLookPast();
            Check(clear.HasRoom && clear.AdmittedByLookPast && clear.MinRoomPredicted == float.MaxValue,
                "15 km/h not braking, seen road clear: carries on (full credit): X goes (1.6.4: held, below 18 km/h)");

            // ---- visibly braking alone: stops at its own stop distance
            RoomScan alone = T55Scan();
            alone.AddSeen(2f, 4.5f, 0f, 7, 1, StopPoint.Travel(8f, true, 4f, 15f), false, default);   // 8 m on: rear 10
            alone.FinishLookPast();
            RoomScan aloneBus = T55Scan(12f);   // a 12 m bus deciding: needs 13
            aloneBus.AddSeen(2f, 4.5f, 0f, 7, 1, StopPoint.Travel(8f, true, 4f, 15f), false, default);
            aloneBus.FinishLookPast();
            Check(alone.HasRoom && Math.Abs(alone.MinRoomPredicted - 10f) < 1e-4f && !aloneBus.HasRoom && aloneBus.BlockerIndex == 7,
                "braking alone (8 m/s at 4 m/s2): it stops with its rear at 10 m: a car (5.2) goes, a 12 m bus (13) waits");

            // ---- 0 m/s: stands where it is
            RoomScan st = T55Scan();
            st.AddSeen(4f, 4.5f, 0f, 7, 1, StopPoint.Travel(0f, false, 0f, 15f), false, default);
            st.FinishLookPast();
            Check(!st.HasRoom && st.BlockerIndex == 7 && Math.Abs(st.MinRoomNow - 4f) < 1e-4f && Math.Abs(st.MinRoomPredicted - 4f) < 1e-4f,
                "0 m/s: stands where it is (room 4 < 5.2): held");

            // ---- bus (12) vs car (15) braking: different stop points, different verdicts (rear 1.5, 10 m/s, observed 20)
            RoomScan sc = T55Scan(), sb = T55Scan();
            sc.AddSeen(1.5f, 4.5f, 0f, 7, 1, StopPoint.Travel(10f, true, 20f, 15f), false, default);    // stops at 4.83
            sb.AddSeen(1.5f, 12f, 0f, 7, 1, StopPoint.Travel(10f, true, 20f, 12f), true, default);      // stops at 5.67
            sc.FinishLookPast(); sb.FinishLookPast();
            Check(!sc.HasRoom && sb.HasRoom && sb.MinRoomPredicted > sc.MinRoomPredicted,
                $"car ahead (braking 15) stops at {sc.MinRoomPredicted:0.00} < 5.2: held; bus ahead (braking 12) at {sb.MinRoomPredicted:0.00}: X goes");

            // ---- observed above m_Braking: clamped (unclamped 40 m/s2 would put it at 2.75 and hold)
            RoomScan cl = T55Scan();
            cl.AddSeen(2f, 4.5f, 0f, 7, 1, StopPoint.Travel(10f, true, 40f, 15f), false, default);   // clamped: 3.33 m: rear 5.33
            cl.FinishLookPast();
            Check(cl.HasRoom && Math.Abs(cl.MinRoomPredicted - (2f + 100f / 30f)) < 1e-4f,
                "observed 40 m/s2 above m_Braking 15: clamped: stops at 5.33 >= 5.2: X goes (unclamped 2.75: held)");

            // ---- a hidden vehicle stays free: behind a view-blocking lorry (path order), a car braking hard is not read
            RoomScan hid = T55Scan();
            hid.AddSeen(1f, 12f, 0f, 3, 1, StopPoint.CarriesOn, true, default);
            hid.AddSeen(14f, 4.5f, 0f, 4, 1, StopPoint.Travel(5f, true, 10f, 15f), false, default);
            hid.FinishLookPast();
            Check(hid.HasRoom && hid.HiddenSeen == 1 && hid.OccluderIndex == 3, "a braking car hidden behind a lorry is not read: free (X goes)");

            // ---- queued (in / before the box) vehicles: the same rule from their real position (no class split)
            RoomScan qs = T55Scan();
            qs.AddQueuedSeen(4.5f, -6f, StopPoint.Travel(3f, true, 3f, 15f), 5, 1, false, default);   // stops 1.5 m on, rear -4.5: in the box
            qs.FinishLookPast();
            RoomScan qc = T55Scan();
            qc.AddQueuedSeen(4.5f, -6f, StopPoint.Travel(3f, false, 0f, 15f), 5, 1, false, default);  // not braking: goes first
            qc.FinishLookPast();
            RoomScan qo = T55Scan();
            qo.AddQueuedSeen(4.5f, -6f, StopPoint.Travel(12f, true, 3f, 15f), 5, 1, false, default);  // stops 24 m on: rear 18 past the box
            qo.FinishLookPast();
            Check(!qs.HasRoom && qs.Refusal == (byte)LookPastRefusal.FollowedStops && qc.HasRoom && qo.HasRoom,
                "queued: braking to a stop in the box holds (followed_vehicle_stops); not braking goes first; braking to a stop well past the box leaves X its room");
            RoomScan qbBus = T55Scan(), qbCar = T55Scan();
            qbBus.AddQueuedSeen(12f, -6f, StopPoint.Travel(3f, true, 3f, 12f), 5, 1, true, default);
            qbCar.AddQueuedSeen(4.5f, -6f, StopPoint.Travel(3f, true, 3f, 15f), 5, 1, false, default);
            Check(qbBus.Blocked == qbCar.Blocked && qbBus.Refusal == qbCar.Refusal, "queued: a view-blocking bus and a car braking alike get the same verdict (S4 split gone)");
            // a queued vehicle with the position not known (the speed-only call): standing stops in the box
            RoomScan qn = T55Scan();
            qn.AddQueued(4.5f, 0f, 5, 1);
            Check(qn.Blocked && qn.Refusal == (byte)LookPastRefusal.FollowedStops, "queued, position not known, standing: holds (stops in the box)");

            // ---- packing (JR-T-029 rules 3 + 4): a car carrying on packs behind a braking car's stop point, never in a further box
            RoomScan Pack(bool zone)
            {
                RoomScan r = T55Scan();
                if (zone) r.NoStopZone(6f, 12f, RoomScan.ZoneBox);
                r.AddSeen(1f, 4.5f, 0f, 6, 1, StopPoint.CarriesOn, false, default);                       // carries on
                r.AddSeen(8f, 4.5f, 0f, 7, 1, StopPoint.Travel(6f, true, 3f, 15f), false, default);      // stops 6 m on: rear 14
                r.FinishLookPast();
                return r;
            }
            RoomScan pk = Pack(true), pk0 = Pack(false);
            Check(pk0.HasRoom && Math.Abs(pk0.MinRoomPredicted - 8.5f) < 1e-4f && !pk.HasRoom && pk.BlockerIndex == 7 && pk.Refusal != (byte)LookPastRefusal.None,
                $"packing at a braking car's stop point: the car before it packs to 14 - 5.5 = 8.5 (X goes); with a box 6..12 it is pushed before the box: held ({pk.MinRoomPredicted:0.0}), refusal {pk.Refusal}");

            // ---- off: the 1.0.1 free-now scan exactly
            RoomScan off = RoomScan.Begin(4.2f, 1f); off.FreeNow = true;
            off.AddSeen(1f, 4.5f, 0f, 7, 1, StopPoint.CarriesOn, false, default);
            RoomScan off0 = RoomScan.Begin(4.2f, 1f); off0.FreeNow = true;
            off0.Add(1f, 4.5f, 0f, 7, 1);
            Check(off.HasRoom == off0.HasRoom && off.BlockerIndex == off0.BlockerIndex, "look-past off: AddSeen = the 1.0.1 call");
        }

        /// <summary>
        /// JR-T-055 addendum (owner ruling 25 Nov 2026): "big vehicles are not blocked by normal cars, only by other big vehicles".
        /// One rule in the sight module for every caller: a large viewer is view-blocked only by large vehicles whatever A3 says;
        /// an ordinary viewer keeps A3. Eye (0, 0) facing north; a 4.5 m car / 12 m lorry centred at z = 15 in the lane; the
        /// target car at z = 35 behind it.
        /// </summary>
        private static void JrT055ViewerTests()
        {
            var noB = new BoxLines();
            VehicleBox target = Veh(0f, 35f, 0f, 1f, 4.2f);
            var car = ListMoving.Of((Veh(0f, 15f, 0f, 1f, 4.5f), 5, false));
            var lorry = ListMoving.Of((Veh(0f, 15f, 0f, 1f, 12f), 5, true));
            SightView View(bool viewerLarge, bool allBlock) { SightView v = EyeAt(0f, 0f, allBlock: allBlock); v.SetViewer(viewerLarge); return v; }
            // ---- the module (every caller)
            SightView busCar = View(true, true), carCar = View(false, true), busLorry = View(true, true), busLorryLarge = View(true, false), carCarLarge = View(false, false);
            Check(busCar.Look(ref noB, ref car, target, 9, 1, out _, out _) == SightView.Seen, "module: a bus behind a car sees past it with A3 = All vehicles");
            Check(carCar.Look(ref noB, ref car, target, 9, 1, out int occ, out _) == SightView.HiddenByVehicle && occ == 5, "module: a car behind a car with A3 = All vehicles is blocked");
            Check(busLorry.Look(ref noB, ref lorry, target, 9, 1, out _, out _) == SightView.HiddenByVehicle && busLorryLarge.Look(ref noB, ref lorry, target, 9, 1, out _, out _) == SightView.HiddenByVehicle,
                "module: a bus behind a lorry is blocked (A3 either way)");
            Check(carCarLarge.Look(ref noB, ref car, target, 9, 1, out _, out _) == SightView.Seen && !busCar.Blocks(false) && busCar.Blocks(true) && carCar.Blocks(false),
                "module: large only (A3 default): a car does not block anyone; Blocks() follows the viewer");
            // ---- give-way (GiveWaySight.Reads: the job's GiveWaySees), target 35 m before the conflict (outside the 10 m near band)
            SightView g1 = View(true, true), g2 = View(false, true), g3 = View(true, true);
            Check(GiveWaySight.Reads(ref g1, ref noB, ref car, target, 9, 1, 35f) && !GiveWaySight.Reads(ref g2, ref noB, ref car, target, 9, 1, 35f)
                && !GiveWaySight.Reads(ref g3, ref noB, ref lorry, target, 9, 1, 35f),
                "give-way, A3 All vehicles: a bus reads the car past a car; a car does not; a bus does not past a lorry");
            // ---- box (RoomScan with the eye): X waits for a standing car seen past the vehicle ahead (rear 4 + 4.5 m car / 12 m lorry)
            RoomScan Box(bool viewerLarge, bool aheadLarge)
            {
                RoomScan r = EyeScan(viewerLarge ? 12f : 4.2f, true, true);
                r.LargeViewer = viewerLarge;
                float len = aheadLarge ? 12f : 4.5f;
                r.AddSeen(1f, len, 0f, 3, 1, StopPoint.CarriesOn, aheadLarge, OnRoad(1f, len));
                r.AddSeen(1f + len + 1f, 4.2f, 0f, 4, 1, 0f, false, OnRoad(1f + len + 1f, 4.2f));   // a standing car right behind it
                r.FinishLookPast();
                return r;
            }
            RoomScan bc = Box(true, false), cc = Box(false, false), bl = Box(true, true);
            Check(!bc.HasRoom && bc.BlockerIndex == 4 && bc.HiddenSeen == 0, "box, A3 All vehicles: a bus behind a car sees the standing car past it (held by it)");
            Check(cc.HasRoom && cc.HiddenSeen == 1 && cc.OccluderIndex == 3, "box, A3 All vehicles: a car behind a car does not see it (hidden: free)");
            Check(bl.HasRoom && bl.HiddenSeen == 1 && bl.OccluderIndex == 3, "box: a bus behind a lorry does not see it (hidden: free)");
            // no eye (path order): the same class rule
            RoomScan pb = RoomScan.Begin(12f, 1f); pb.FreeNow = true; pb.LookPast = true; pb.AllVehiclesBlock = true; pb.LargeViewer = true;
            pb.AddSeen(1f, 4.5f, 0f, 3, 1, StopPoint.CarriesOn, false, default); pb.AddSeen(6.5f, 4.2f, 0f, 4, 1, 0f, false, default); pb.FinishLookPast();
            RoomScan pc = RoomScan.Begin(4.2f, 1f); pc.FreeNow = true; pc.LookPast = true; pc.AllVehiclesBlock = true;
            pc.AddSeen(1f, 4.5f, 0f, 3, 1, StopPoint.CarriesOn, false, default); pc.AddSeen(6.5f, 4.2f, 0f, 4, 1, 0f, false, default); pc.FinishLookPast();
            Check(!pb.HasRoom && pb.BlockerIndex == 4 && pc.HasRoom && pc.HiddenSeen == 1, "box, no eye (path order): a bus is not hidden by a car, a car is (A3 All vehicles)");
            // LookTuning / A3 text says it
            string set = File.ReadAllText(Path.Combine(RepoRoot(), "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            Check(set.Contains("a van hides a car from a car driver but nothing from a bus driver"), "A3 option text (JR-T-061s tiers): a bigger viewer is not view-blocked by smaller vehicles");
        }

        private static void JrT055RepoTests()
        {
            string root = RepoRoot();
            string wj = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string zs = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "ZebraSections.cs"));
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            string sight = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRSight.cs"));
            Check(wj.Contains("(m_Ring[j].m_Flags & TransformFlags.Braking) != 0") && wj.Contains("StopPoint.FromFrames(speed, ref view, m.m_Velocity.x, m.m_Velocity.y, m.m_Velocity.z, maxBraking, StopPoint.GameStep, walkingPace, out read)")
                && wj.Contains("cd.m_Braking") && !wj.Contains("StopPoint.LatestFrame("),
                "job (JR-T-055b F2): StopTravel is a thin caller of Core StopPoint.FromFrames (TransformFrame ring, Moving velocity, prefab CarData.m_Braking)");
            // JR-T-055b (review F1): matched / unmatched reads counted and on the timing line
            Check(wj.Contains("Add(counters, Stage2Counters.StopFramesMatched, m_StopFramesMatched)") && wj.Contains("Add(counters, Stage2Counters.StopFramesUnmatched, m_StopFramesUnmatched)")
                && wj.Contains("(*frames->Matched)++") && wj.Contains("(*frames->Unmatched)++"),
                "F1 (job): matched / unmatched frame reads are counted per car-update and added to the shared counters");
            long[] d = new long[Stage2Counters.Count];
            d[Stage2Counters.StopFramesMatched] = 40; d[Stage2Counters.StopFramesUnmatched] = 2;
            Check(Stage2Counters.StopFramesMatched == Stage2Counters.Count - 4 && Stage2Counters.StopFramesUnmatched == Stage2Counters.Count - 3
                && Stage2Counters.Format(2, d, 0, 0, 2, 2, 2).Contains("brake lights read from the frame ring 40 (not matched, read as carrying on 2)")
                && Stage2Counters.Format(2, new long[Stage2Counters.Count], 0, 0, 2, 2, 2).Contains("brake lights read from the frame ring 0 (not matched, read as carrying on 0)")
                && !Stage2Counters.Format(2, new long[Stage2Counters.Count], 0, 0, 2, 2, 0).Contains("frame ring")
                && Stage2Counters.Format(2, d, 0, 0, 2, 2, 0).Contains("not matched, read as carrying on 2"),
                "F1: timing line shows matched / unmatched frame reads (look-past on, or any unmatched read); counters appended last");
            Check(nav.Contains("public BufferLookup<TransformFrame> m_JRFrames;") && nav.Contains("GetBufferLookup<TransformFrame>(isReadOnly: true)") && nav.Contains("[ReadOnly]"),
                "copy: one read-only TransformFrame lookup");
            Check(sight.Contains("BufferLookup<TransformFrame>"), "sight hand-over carries the frames");
            Check(!zs.Contains("LookPastMinSpeed") && !zs.Contains("MinSpeed") && !zs.Contains("m_LookSlow"), "scan: no moving-speed threshold left");
            // give-way untouched: it reads no stop point / frames (owner 25 Nov: no reading of commanded speed or intent)
            foreach (string f in new[] { "JRExitGiveWay.cs" })
            {
                string t = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", f));
                Check(!t.Contains("StopPoint") && !t.Contains("TransformFrame"), $"give-way untouched: {f} reads no stop point");
            }
            Check(wj.Contains("scan.Sight.SetViewerTier(ViewerTier(self, ref prefabRefs, ref geometries, ref prefabCars));") && sight.Contains("m_GwSight.SetViewerTier(PartTierOf(self));"),
                "addendum (JR-T-061s: tier): the box view and the give-way view both take the viewer's size tier");
            string core = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "Sight.cs"));
            Check(core.Contains("index, version, minTier, out occluderIndex") && core.Contains("if (bt < minTier ||") && core.Contains("int minTier = VehicleTier.MinHider(ViewerTier, VehicleTier.AsTarget(targetTier), AllBlock);"),
                "addendum (JR-T-061s: tier rule): kept footprints and the moving tree both use the one least-hider tier (viewer, target, A3)");
            string gwCore = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "ExitGiveWay.cs"));
            Check(!gwCore.Contains("StopPoint"), "give-way core untouched");
        }
    }
}
