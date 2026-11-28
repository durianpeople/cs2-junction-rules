// JR-T-063 (1.8.0, owner 27 Nov 2026, yellow boxes only): box anticipation. In every box room test with the look-past, a
// vehicle read that carries on with no visible reason to stop further ahead of it could stop: its room counts only its own
// braking distance. Too little room -> the car eases off (comfortable-stop cap to the line, Core BoxEase), lifted when the
// room opens; too close / too fast to ease -> carries on as 1.7.0. Room margin RoomScan.DefaultMargin (1 m): a 4.2 m car
// needs 5.2 m past the box.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>A box room scan with the look-past (T55Scan) and the could-stop rule on or off.</summary>
        private static RoomScan T63Scan(bool couldStop, float extra = 0f)
        {
            RoomScan r = T55Scan();
            r.CouldStop = couldStop;
            r.EaseExtra = extra;
            return r;
        }

        /// <summary>The game's GetMaxBrakingSpeed (VehicleUtils) with braking <paramref name="b"/>.</summary>
        private static float T63GameCap(float b, float d, float t) => (float)Math.Sqrt((t * b) * (t * b) + 2f * b * d) - t * b;

        private static void JrT063CoreTests()
        {
            float tau = 4f / 15f + 0.3f;   // the game's typical safe time step (4/15 s + the driving style's mean 0.3 s)
            // ---- BoxEase arithmetic: the game's stop curve at the comfortable rate
            Check(BoxEase.ComfortDecel == 3.4f && BoxEase.LiftMargin == 2f && BoxEase.MemoryFrames == 48u, "BoxEase: comfort 3.4 m/s2 (AASHTO), lift margin 2 m, memory 48 frames (3 updates)");
            bool capOk = true, stopOk = true, mono = true;
            float prev = -1f;
            for (float d = 0.5f; d < 120f; d += 0.5f)
            {
                float c = BoxEase.Cap(d, tau);
                capOk &= Math.Abs(c - T63GameCap(3.4f, d, tau)) < 1e-3f;
                stopOk &= Math.Abs(BoxEase.StopDistance(c, tau) - d) < 1e-2f;
                mono &= c > prev;
                prev = c;
            }
            Check(capOk && stopOk && mono && BoxEase.Cap(0f, tau) == 0f && BoxEase.Cap(-1f, tau) == 0f,
                "BoxEase.Cap = GetMaxBrakingSpeed at 3.4 m/s2; its comfortable stop distance is the distance given; rising with distance; 0 at / past the line");
            float la50 = BoxEase.LookAhead(50f / 3.6f, tau), la60 = BoxEase.LookAhead(60f / 3.6f, tau), la80 = BoxEase.LookAhead(80f / 3.6f, tau);
            Console.WriteLine($"  JR-T-063 look-ahead (safe time step {tau:0.000} s, 3.4 m/s2): 50 km/h {la50:0.0} m, 60 km/h {la60:0.0} m, 80 km/h {la80:0.0} m");
            Check(Math.Abs(la50 - 44f) < 1f && Math.Abs(la60 - 60f) < 1f && Math.Abs(la80 - 98f) < 1.5f, "look-ahead 44 / 60 / 98 m at 50 / 60 / 80 km/h (docstring)");
            // the game's own look-ahead (stock braking 15 m/s2): braking distance + 20 m
            float stock50 = 0.5f * (50f / 3.6f) * (50f / 3.6f) / 15f + 50f / 3.6f * tau + 20f;
            Check(stock50 < la50, $"the game's look-ahead at 50 km/h ({stock50:0.0} m) is shorter than the ease needs ({la50:0.0} m): S2-60 reads on");
            // can ease / carries on
            float v50 = 50f / 3.6f, s50 = BoxEase.StopDistance(v50, tau), edge50 = BoxEase.StopDistance(v50 - BoxEase.ComfortDecel * BoxEase.UpdateSeconds, tau);
            Check(BoxEase.CanEase(v50, 45f, 0.9f, tau) && !BoxEase.CanEase(v50, 20f, 0.9f, tau) && !BoxEase.CanEase(5f, -1f, 0.9f, tau)
                  && BoxEase.CanEase(v50, edge50 + 0.02f, 0.9f, tau) && !BoxEase.CanEase(v50, edge50 - 0.02f, 0.9f, tau) && s50 - edge50 > v50 * BoxEase.UpdateSeconds,
                $"CanEase (JR-T-063f): 50 km/h 45 m out eases; 20 m out too close (carries on); past the line never; eases down to {edge50:0.0} m (the step to the cap = 3.4 m/s2 over one update), more than one update's travel inside the comfortable stop distance {s50:0.0} m");
            Check(BoxEase.Decide(true, true, true) == BoxEase.Verdict.Eases && BoxEase.Decide(true, true, false) == BoxEase.Verdict.CarriesOn
                  && BoxEase.Decide(true, false, true) == BoxEase.Verdict.None && BoxEase.Decide(false, true, true) == BoxEase.Verdict.None,
                "Decide: short + can ease = eases; short + cannot = carries on; room = none");
            Check(BoxEase.MemoryKey(ProvedBlocked.BoxKey(123, 456)) != ProvedBlocked.BoxKey(123, 456) && BoxEase.MemoryKey(ProvedBlocked.BoxKey(123, 456)) < 0L,
                "ease memory key: top bit set, never a proved-blocked key");

            // ---- enough credit lets it go
            RoomScan go = T63Scan(true);
            go.AddSeen(2f, 4.2f, 12f, 7, 1, StopPoint.CarriesOn, false, default);   // 8 m/s: braking credit ~12 m
            go.FinishLookPast();
            Check(go.HasRoom && !go.EaseShort && go.EaseCandidates == 1, "no visible reason, leader 2 m past the box with 12 m braking credit: room 14 >= 5.2: goes (no ease)");

            // ---- too little credit: eases (the 1.7.0 verdict unchanged)
            RoomScan sh = T63Scan(true);
            sh.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, false, default);   // 2 m/s: credit 1.5 m
            sh.FinishLookPast();
            RoomScan sh170 = T63Scan(false);
            sh170.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, false, default);
            sh170.FinishLookPast();
            Check(sh.HasRoom && sh170.HasRoom && sh.EaseShort && sh.EaseIndex == 7 && sh.EaseCredit == 1.5f && Math.Abs(sh.EaseRoom - 3.5f) < 1e-4f && !sh170.EaseShort,
                $"no visible reason, leader 2 m past the box at 2 m/s (credit 1.5 m): could stop at 3.5 m < 5.2: short (leader 7, credit 1.5); 1.7.0 room unchanged ({sh.HasRoom} = {sh170.HasRoom})");

            // ---- a visible queue ahead of it: today's prediction, no ease
            RoomScan q = T63Scan(true), q170 = T63Scan(false);
            foreach (int k in new[] { 0, 1 })
            {
                ref RoomScan s = ref (k == 0 ? ref q : ref q170);
                s.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, false, default);   // carries on
                s.AddSeen(30f, 4.2f, 0f, 8, 1, 0f, false, default);                     // standing 30 m on: the reason
                s.FinishLookPast();
            }
            Check(q.HasRoom == q170.HasRoom && q.MinRoomPredicted == q170.MinRoomPredicted && !q.EaseShort && q.EaseReasoned == 1,
                $"a standing vehicle seen ahead of the leader (a reason): judged as 1.7.0 (room {q.MinRoomPredicted:0.0} = {q170.MinRoomPredicted:0.0}), no ease, not min(reason, braking)");
            // a red stop line ahead (fixed obstacle) is a reason too
            RoomScan red = T63Scan(true);
            red.AddSeen(2f, 4.2f, 1.5f, 7, 1, StopPoint.CarriesOn, false, default);
            red.Add(40f, 0f, 0f, -1, 0);
            red.FinishLookPast();
            Check(red.HasRoom && !red.EaseShort, "a red stop line ahead of the leader: a reason (no ease)");
            // its own brake lights: a stop point (StopPoint), judged as 1.7.0
            float bt = StopPoint.Travel(6f - 2f * StopPoint.GameStep * 3f, 6f - StopPoint.GameStep * 3f, 6f, 15f, StopPoint.GameStep, StopPoint.DefaultWalkingPace);
            RoomScan br = T63Scan(true), br170 = T63Scan(false);
            br.AddSeen(9f, 4.2f, 1f, 7, 1, bt, false, default); br.FinishLookPast();
            br170.AddSeen(9f, 4.2f, 1f, 7, 1, bt, false, default); br170.FinishLookPast();
            Check(bt < StopPoint.CarriesOn && br.HasRoom == br170.HasRoom && br.MinRoomPredicted == br170.MinRoomPredicted && !br.EaseShort && br.EaseCandidates == 0,
                "a leader with brake lights (two updates): its stop point, exactly 1.7.0 (no candidate)");

            // ---- hidden road beyond a bus: the could-stop rule (what is hidden is no reason)
            RoomScan bus = T63Scan(true);
            bus.AddSeen(2f, 12f, 3f, 7, 1, StopPoint.CarriesOn, true, default);   // a bus carrying on at ~3 m/s (credit 3 m)
            bus.AddSeen(20f, 4.2f, 0f, 8, 1, 0f, false, default);                // a car standing behind it: hidden by the bus
            bus.FinishLookPast();
            Check(bus.HiddenByVehicle == 1 && bus.HasRoom && bus.EaseShort && bus.EaseIndex == 7,
                "the road beyond a bus hidden: the standing car is not read (no reason), the bus could stop: room 2 + 3 = 5 < 5.2: short (eases for the bus)");
            RoomScan busFast = T63Scan(true);
            busFast.AddSeen(2f, 12f, 9f, 7, 1, StopPoint.CarriesOn, true, default);
            busFast.FinishLookPast();
            Check(busFast.HasRoom && !busFast.EaseShort, "the same bus at speed (credit 9 m): room 11 >= 5.2: goes");

            // ---- a followed vehicle (queued through the box) with its credit
            RoomScan fq = T63Scan(true);
            fq.AddQueuedSeen(4.2f, -6f, StopPoint.CarriesOn, 5, 1, VehicleTier.Tiers(false), default, 2f);   // in the box, 2 m credit
            fq.FinishLookPast();
            RoomScan fq170 = T63Scan(true);
            fq170.AddQueuedSeen(4.2f, -6f, StopPoint.CarriesOn, 5, 1, VehicleTier.Tiers(false), default);    // no credit given: never a candidate
            fq170.FinishLookPast();
            Check(fq.HasRoom && fq.EaseShort && fq.EaseIndex == 5 && fq170.HasRoom && !fq170.EaseShort,
                "a vehicle followed through the box, no reason past it, 2 m credit: could stop in the box: short; without a credit given: 1.7.0");

            // ---- hysteresis: easing keeps easing until the room clears the need by the lift margin
            RoomScan h0 = T63Scan(true), h1 = T63Scan(true, BoxEase.LiftMargin), h2 = T63Scan(true, BoxEase.LiftMargin);
            h0.AddSeen(2f, 4.2f, 4.2f, 7, 1, StopPoint.CarriesOn, false, default); h0.FinishLookPast();   // room 6.2 >= 5.2
            h1.AddSeen(2f, 4.2f, 4.2f, 7, 1, StopPoint.CarriesOn, false, default); h1.FinishLookPast();   // 6.2 < 7.2: still short
            h2.AddSeen(2f, 4.2f, 5.5f, 7, 1, StopPoint.CarriesOn, false, default); h2.FinishLookPast();   // 7.5 >= 7.2: lifted
            Check(!h0.EaseShort && h1.EaseShort && !h2.EaseShort, "hysteresis: room 6.2 lets a new car go but keeps an easing one easing (needs 7.2); 7.5 lifts it");

            // ---- the scan reads on to the sight edge while a short candidate waits for a reason
            RoomScan rd = T63Scan(true);
            rd.AddSeen(2f, 4.2f, 1f, 7, 1, StopPoint.CarriesOn, false, default);
            Check(!rd.Done(20f) && rd.Done(RoomScan.LookPastSightMetres), "a short candidate keeps the scan reading (a reason further on would clear it) up to the sight edge");
            RoomScan rd170 = T63Scan(false);
            rd170.AddSeen(2f, 4.2f, 1f, 7, 1, StopPoint.CarriesOn, false, default);
            Check(rd170.Done(20f) == T55DoneAt(20f), "the rule off: Done as 1.7.0");

            // ---- at most MaxCandidates kept (bounded): the most binding survives, wherever it comes in the read order
            RoomScan many = T63Scan(true);
            for (int i = 0; i < 6; i++) many.AddSeen(2f + 6f * i, 4.2f, 30f, 10 + i, 1, StopPoint.CarriesOn, false, default);
            many.FinishLookPast();
            RoomScan many2 = T63Scan(true);
            for (int i = 0; i < 6; i++) many2.AddSeen(2f + 6f * i, 4.2f, i == 5 ? 0f : 30f, 10 + i, 1, StopPoint.CarriesOn, false, default);
            many2.FinishLookPast();
            Console.WriteLine($"  JR-T-063 six candidates: all fast room {many.EaseRoom:0.0}; the sixth crawling room {many2.EaseRoom:0.0} (leader {many2.EaseIndex})");
            Check(many.EaseCandidates == 6 && !many.EaseShort && many2.EaseCandidates == 6 && many2.EaseIndex == 15 && many2.EaseRoom < many.EaseRoom,
                "six candidates, four slots: all with room -> no ease; the sixth (read last, the slots full) the most binding -> it is the one kept");

            // ---- the rule off = 1.7.0, and on never changes the 1.7.0 verdict (random scenes)
            var rnd = new Random(63);
            int same = 0, scenes = 4000, shortN = 0;
            for (int n = 0; n < scenes; n++)
            {
                RoomScan a = T63Scan(false), b = T63Scan(true);
                int cnt = rnd.Next(1, 7);
                float rear = (float)rnd.NextDouble() * 6f - 8f;
                for (int i = 0; i < cnt; i++)
                {
                    float len = rnd.NextDouble() < 0.2 ? 12f : 4.2f;
                    float v = (float)rnd.NextDouble() * 12f;
                    float stop = rnd.NextDouble() < 0.3 ? 0f : rnd.NextDouble() < 0.3 ? (float)rnd.NextDouble() * 10f : StopPoint.CarriesOn;
                    float credit = v * v / 30f + v * tau;
                    if (rear < 0f)
                    {
                        a.AddQueuedSeen(len, rear, stop, 20 + i, 1, VehicleTier.Tiers(len > 10f), default, credit);
                        b.AddQueuedSeen(len, rear, stop, 20 + i, 1, VehicleTier.Tiers(len > 10f), default, credit);
                    }
                    else
                    {
                        a.AddSeen(rear, len, credit, 20 + i, 1, stop, len > 10f, default);
                        b.AddSeen(rear, len, credit, 20 + i, 1, stop, len > 10f, default);
                    }
                    rear += len + 1f + (float)rnd.NextDouble() * 12f;
                }
                a.FinishLookPast(); b.FinishLookPast();
                if (a.HasRoom == b.HasRoom && a.Blocked == b.Blocked && a.MinRoomPredicted == b.MinRoomPredicted && a.Refusal == b.Refusal && !a.EaseShort) same++;
                if (b.EaseShort) shortN++;
            }
            Check(same == scenes && shortN > 0, $"random scenes: the 1.7.0 verdict is identical with the rule on ({same}/{scenes}); could-stop short in {shortN}");

            // ---- perf: the could-stop bookkeeping per scan (4 fixed slots, no allocation): microbench on / off, same scenes
            var sw = new System.Diagnostics.Stopwatch();
            double[] ns = new double[2];
            for (int pass = 0; pass < 2; pass++)
                for (int mode = 0; mode <= 1; mode++)
                {
                    var rb = new Random(631);
                    sw.Restart();
                    int n = 200000, sink = 0;
                    for (int k = 0; k < n; k++)
                    {
                        RoomScan b = T63Scan(mode == 1);
                        float rear = 1f;
                        for (int i = 0; i < 5; i++)
                        {
                            float v = (float)rb.NextDouble() * 12f;
                            b.AddSeen(rear, 4.2f, v * v / 30f + v * tau, 20 + i, 1, rb.NextDouble() < 0.3 ? 0f : StopPoint.CarriesOn, false, default);
                            rear += 6f + (float)rb.NextDouble() * 8f;
                        }
                        b.FinishLookPast();
                        if (b.EaseShort) sink++;
                    }
                    sw.Stop();
                    if (pass == 1) ns[mode] = sw.Elapsed.TotalMilliseconds * 1e6 / n;
                }
            Console.WriteLine($"  JR-T-063 microbench (managed, 5 vehicles read per scan): rule off {ns[0]:0} ns/scan, on {ns[1]:0} ns/scan ({ns[1] - ns[0]:+0;-0} ns)");
            Check(ns[1] < ns[0] * 2.0 + 200.0, "microbench: the could-stop bookkeeping stays a small constant per scan");
        }

        /// <summary>1.7.0's Done for the scan built in the test above (one car read): the packed reach.</summary>
        private static bool T55DoneAt(float read)
        {
            RoomScan s = T55Scan();
            s.AddSeen(2f, 4.2f, 1f, 7, 1, StopPoint.CarriesOn, false, default);
            return s.Done(read);
        }

        // ---- scenes (the offline sim, LpStep: the job's rule as the box sims run it)

        private sealed class T63Trace
        {
            public float MinSpeed = 1e9f, MaxDecel, FirstSlowFront = float.NaN, FollowerFirstSlowFront = float.NaN, FollowerMinSpeed = 1e9f;
            public bool StoodInBox, FollowerStoodInBox, StoppedAtLine, Cleared;
            public int Transitions, EasedSteps;
            public bool CapMonotone = true;
        }

        /// <summary>
        /// An exit box [40, 48]; P (id 3) past the exit, rear <paramref name="pRear"/> past it, steady at <paramref name="pSpeed"/>
        /// (no brake lights, nothing seen ahead of it: no reason); from step <paramref name="brakeAt"/> P brakes to a dead stop
        /// (a reason the drivers behind could not see before). X (id 9) starts at <paramref name="xStart"/> at 8 m/s; F (id 10)
        /// follows X 14 m behind. <paramref name="ease"/>: 1.8.0 (true) or 1.7.0.
        /// </summary>
        private static T63Trace T63Scene(bool ease, float pRear, float pSpeed, int brakeAt, float xStart = -10f, int steps = 120)
        {
            var lane = new SimLane { Name = "jr-t-063", End = 1000f, JunctionEnd = 1000f, Painted = new List<(float a, float b)> { (40f, 48f) } };
            var sc = new LpScene { Name = "jr-t-063", Lane = lane, Sink = 1e6f };
            SimVehicle Car(int id, float front, float v) => new SimVehicle { Id = id, Front = front, Length = 4.2f, Speed = v, VMax = v, Accel = 2.5f, Decel = 5f };
            var vs = new List<SimVehicle> { Car(3, 48f + pRear + 4.2f, pSpeed), Car(9, xStart, SimVmax), Car(10, xStart - 14f, SimVmax) };
            var open = new bool[steps];
            for (int i = 0; i < steps; i++) open[i] = true;
            var tr = new T63Trace();
            SimVehicle x = vs[1], f = vs[2];
            bool wasEased = false;
            float lastCap = float.PositiveInfinity;
            bool keep = s_SimEase;
            s_SimEase = ease;
            try
            {
                for (int step = 0; step < steps; step++)
                {
                    if (brakeAt >= 0 && step == brakeAt) { SimVehicle p = vs.Find(v => v.Id == 3); sc.HardStop = true; sc.Sink = p.Front; for (int i = step; i < steps; i++) open[i] = false; }
                    float before = x.Speed, fBefore = f.Speed;
                    long eases0 = s_SimEaseSteps;
                    LpStep(sc, vs, open, step, true);
                    bool eased = s_SimEaseSteps > eases0 && x.EaseStep == step && x.EaseLine == 40f && x.Front <= 40f;
                    if (x.Front <= 40.01f && vs.Contains(x))
                    {
                        if (eased != wasEased) tr.Transitions++;
                        if (eased)
                        {
                            tr.EasedSteps++;
                            float cap = x.Speed;
                            if (cap > lastCap + 1e-4f) tr.CapMonotone = false;
                            lastCap = cap;
                        }
                        else lastCap = float.PositiveInfinity;
                        wasEased = eased;
                        tr.MaxDecel = Math.Max(tr.MaxDecel, (before - x.Speed) / SimDt);
                        if (float.IsNaN(tr.FirstSlowFront) && x.Speed < SimVmax - 0.01f) tr.FirstSlowFront = x.Front;
                        if (x.Speed < 0.01f) tr.StoppedAtLine = true;
                    }
                    if (f.Front <= 40.01f && float.IsNaN(tr.FollowerFirstSlowFront) && f.Speed < SimVmax - 0.01f) tr.FollowerFirstSlowFront = f.Front;
                    if (f.Front <= 40.01f) tr.FollowerMinSpeed = Math.Min(tr.FollowerMinSpeed, f.Speed);
                    tr.MinSpeed = Math.Min(tr.MinSpeed, x.Speed);
                    if (x.Speed < 0.01f && LpInBox(lane, x, out _)) tr.StoodInBox = true;
                    if (f.Speed < 0.01f && LpInBox(lane, f, out _)) tr.FollowerStoodInBox = true;
                    if (x.Front - x.Length > 48f) tr.Cleared = true;
                }
            }
            finally { s_SimEase = keep; }
            return tr;
        }

        private static void JrT063SceneTests()
        {
            // (1) eases, not hard-brakes: P rolls at 1.6 m/s (above the walking pace) just past the exit, then stops dead (hidden reason): 1.7.0 lets X in at
            // speed and X stands in the box or brakes hard; 1.8.0 eases X off early and gently
            T63Trace e170 = T63Scene(false, 0f, 1.6f, 4, 16f), e180 = T63Scene(true, 0f, 1.6f, 4, 16f);
            Console.WriteLine($"  JR-T-063 scene ease: 1.7.0 min {e170.MinSpeed:0.0} m/s, max decel {e170.MaxDecel:0.0} m/s2, stood in box {e170.StoodInBox}; 1.8.0 eased {e180.EasedSteps} steps from front {e180.FirstSlowFront:0.0}, max decel {e180.MaxDecel:0.0}, stood in box {e180.StoodInBox}");
            Check(!e180.StoodInBox && e180.EasedSteps > 0 && e180.MaxDecel <= 0.6f * 5f + 0.05f,
                $"eases: X slows at most at the comfortable rate ({e180.MaxDecel:0.00} <= 3.0 m/s2) and never stands in the box");
            Check(e170.StoodInBox || e170.MaxDecel > e180.MaxDecel, "1.7.0 on the same scene: X stands in the box or brakes harder");
            // (2) enough credit goes: P at 8 m/s 4 m past the exit: X never eases
            T63Trace g = T63Scene(true, 4f, 8f, -1);
            Check(g.EasedSteps == 0 && g.Cleared && g.MinSpeed >= SimVmax - 0.01f, "enough credit (leader at 8 m/s): X goes through at speed (no ease)");
            // (3) the follower behind an easing car slows before the box too (brake lights)
            Check(!float.IsNaN(e180.FollowerFirstSlowFront) && e180.FollowerFirstSlowFront < 40f && !e180.FollowerStoodInBox,
                $"the follower F slows before the box (first below top speed at front {e180.FollowerFirstSlowFront:0.0} m < 40) and never stands in it");
            // (4) too close to ease: X 6 m before the line at 8 m/s -> carries on as 1.7.0 (no hard stop by the ease)
            long c0 = s_SimEaseCarryOns;
            T63Trace close180 = T63Scene(true, 0f, 1.6f, -1, 34f, 30), close170 = T63Scene(false, 0f, 1.6f, -1, 34f, 30);
            Check(s_SimEaseCarryOns > c0 && Math.Abs(close180.MinSpeed - close170.MinSpeed) < 1e-4f && close180.Cleared == close170.Cleared,
                $"too close / too fast to ease: carries on exactly as 1.7.0 (min speed {close180.MinSpeed:0.0} = {close170.MinSpeed:0.0}; counted as a carry-on)");
            // (5) no flicker: steady scene (P steady at 1.6 m/s, never stops): eased on once, lifted once at most, cap monotone
            T63Trace st = T63Scene(true, 0f, 1.6f, -1, 16f, 40);
            Console.WriteLine($"  JR-T-063 steady scene: eased {st.EasedSteps} steps, transitions {st.Transitions}, cap monotone {st.CapMonotone}");
            Check(st.Transitions <= 2 && st.CapMonotone && !st.StoodInBox, $"no flicker: in a steady scene the ease turns on and off at most once ({st.Transitions}) and the cap never rises while easing");
            // (6) a visible queue: P standing in plain view 20 m past the exit, X judged by today's prediction (the same run as 1.7.0)
            T63Trace v180 = T63Scene(true, 20f, 0f, -1), v170 = T63Scene(false, 20f, 0f, -1);
            Check(v180.Cleared == v170.Cleared && v180.StoodInBox == v170.StoodInBox && !v180.StoodInBox, "a visible standing vehicle past the box: the same outcome as 1.7.0 (room by today's prediction)");
        }

        /// <summary>
        /// JR-T-063 harness (the JR-T-057 / JR-T-061s method, default settings: large vehicles block, walking pace 5 km/h,
        /// two-update brake read, proved-blocked memory): the box set (Alderwood / Alderbrook / Chained, seeds 1-20, 2400 + 2400
        /// steps) and the look-past scenes (LpScenes, seeds 1-20). Delay = vehicle-seconds in the sim per vehicle served.
        /// JR-T-063f: four runs: the rule off (= 1.7.0), the f075c3f sim as committed (ungated: overstated), f075c3f's real job
        /// rule (gated, no tolerance) and 1.8.0 as fixed (the job's gate + CanEase: the step to the cap within 3.4 m/s2). Eases / carry-ons = episodes
        /// (steps in brackets).
        /// </summary>
        private static void JrT063HarnessTests()
        {
            var rows = new List<string>();
            string[] names = { "1.7.0 (rule off)", "f075c3f sim as committed (ungated)", "f075c3f job rule (gated, no tolerance)", "1.8.0 fixed (JR-T-063f)" };
            const int runs = 4;
            int[] noseBy = new int[runs], violBy = new int[runs], throughBy = new int[runs], servedBy = new int[runs], noRoomBy = new int[runs], stoodBy = new int[runs];
            long[] easeBy = new long[runs], carryBy = new long[runs];
            for (int run = 0; run < runs; run++)
            {
                s_SimEase = run > 0;
                s_SimEaseMode = run == 1 ? 1 : run == 2 ? 2 : 0;
                s_SimEases = 0; s_SimEaseCarryOns = 0; s_SimEaseSteps = 0; s_SimCarryOnSteps = 0; s_SimVehSteps = 0;
                try
                {
                    int viol = 0, nose = 0, resid = 0, served = 0, noRoom = 0, noseLight = 0; bool drained = true;
                    for (int seed = 1; seed <= 20; seed++)
                        foreach (int which in new[] { 0, 1, 2 })
                        {
                            SimLane Make() => which == 0 ? Alderwood(ExitBands.MergeGapMetres) : which == 1 ? Alderbrook(ExitBands.MergeGapMetres) : Chained(ExitBands.MergeGapMetres);
                            var r = SimRun(Make(), seed, true, 2400, 2400, true, false, out _, true);
                            viol += r.violations; nose += r.nose; resid += r.residual; drained &= r.drained; served += r.served; noRoom += r.enteredNoRoom; noseLight += r.noseLight;
                        }
                    long setEases = s_SimEases, setCarry = s_SimEaseCarryOns, setEaseSteps = s_SimEaseSteps, setCarrySteps = s_SimCarryOnSteps, setSteps = s_SimVehSteps;
                    s_SimEases = 0; s_SimEaseCarryOns = 0; s_SimEaseSteps = 0; s_SimCarryOnSteps = 0; s_SimVehSteps = 0;
                    int pauses = 0, need = 0, stood = 0, look = 0, dead = 0, through = 0;
                    foreach (LpScene sc in LpScenes())
                        for (int seed = 1; seed <= 20; seed++)
                        {
                            LpResult r = LpRun(sc, seed, true);
                            pauses += r.Pauses; need += r.Needless; stood += r.StoodSteps; through += r.Through; drained &= r.Drained;
                            if (sc.HardStop) dead += r.StoodLook; else look += r.StoodLook;
                        }
                    string name = names[run];
                    string ratio(long e, long c) => c > 0 ? $"{(double)e / c:0.0}:1" : e > 0 ? "all eased" : "-";
                    rows.Add($"  JR-T-063 harness, {name}: box set standing {viol}, nose {nose}, entered without room {noRoom}, light-change residual {resid}, served {served}, delay {setSteps * SimDt / Math.Max(1, served):0.00} s/veh, eases {setEases} ({setEaseSteps} steps), carry-ons {setCarry} ({setCarrySteps} steps), eases:carry-ons {ratio(setEases, setCarry)};"
                        + $" scenes pauses {pauses}, needless {need}, stood {stood}, let in {look} + {dead} dead, through {through}, delay {s_SimVehSteps * SimDt / Math.Max(1, through):0.00} s/veh, eases {s_SimEases} ({s_SimEaseSteps} steps), carry-ons {s_SimEaseCarryOns} ({s_SimCarryOnSteps} steps), eases:carry-ons {ratio(s_SimEases, s_SimEaseCarryOns)}");
                    Check(drained, $"JR-T-063 harness, {name}: everything drains (no deadlock)");
                    if (run == 0) Check(viol == 9965 && nose == 730 && resid == 3872 && pauses == 9226 && need == 821 && through == 32210,
                        $"JR-T-063 harness, rule off = 1.7.0 exactly ({viol} / {nose} / {resid} / {pauses} / {need} / {through})");
                    if (run == 1) Check(nose == 6 && viol == 792 && through == 30516 && served == 12775,
                        $"JR-T-063 harness, f075c3f sim mode reproduces the committed numbers ({nose} / {viol} / {through} / {served})");
                    noseBy[run] = nose; violBy[run] = viol; throughBy[run] = through; servedBy[run] = served; noRoomBy[run] = noRoom; stoodBy[run] = stood;
                    easeBy[run] = setEases + s_SimEases; carryBy[run] = setCarry + s_SimEaseCarryOns;
                }
                finally { s_SimEase = false; s_SimEaseMode = 0; s_SimEases = 0; s_SimEaseCarryOns = 0; s_SimEaseSteps = 0; s_SimCarryOnSteps = 0; s_SimVehSteps = 0; }
            }
            foreach (string r in rows) Console.WriteLine(r);
            const int F = 3;   // 1.8.0 fixed
            Check(noseBy[F] < noseBy[0], $"JR-T-063 harness: box nose-past falls ({noseBy[0]} -> {noseBy[F]})");
            Check(violBy[F] <= violBy[0], $"JR-T-063 harness: standing in the box does not rise ({violBy[0]} -> {violBy[F]})");
            Check(easeBy[F] >= 20 * carryBy[F], $"JR-T-063f harness: eases dominate carry-ons (episodes {easeBy[F]} : {carryBy[F]}; f075c3f job rule {easeBy[2]} : {carryBy[2]})");
            Console.WriteLine($"  JR-T-063f harness: nose-past {noseBy[0]} -> {noseBy[F]} (f075c3f job rule {noseBy[2]}), standing {violBy[0]} -> {violBy[F]} ({violBy[2]}), entered without room {noRoomBy[0]} -> {noRoomBy[F]} ({noRoomBy[2]}), scenes stood {stoodBy[0]} -> {stoodBy[F]} ({stoodBy[2]}), scenes through {throughBy[0]} -> {throughBy[F]} ({100.0 * (throughBy[F] - throughBy[0]) / throughBy[0]:0.0} %; {throughBy[2]}), box set served {servedBy[0]} -> {servedBy[F]} ({100.0 * (servedBy[F] - servedBy[0]) / servedBy[0]:0.0} %; {servedBy[2]})");
            // throughput: a real cost, reported in the digest (owner: report any cost honestly). Guarded against a collapse (10 %).
            Check(throughBy[F] >= throughBy[0] * 0.90 && servedBy[F] >= servedBy[0] * 0.90,
                $"JR-T-063 harness: throughput cost under 10 % (scenes {throughBy[0]} -> {throughBy[F]}, box set served {servedBy[0]} -> {servedBy[F]})");
            Check(noseBy[F] == PinNose && violBy[F] == PinViol && throughBy[F] == PinThrough && servedBy[F] == PinServed, $"JR-T-063f harness: 1.8.0 pinned ({noseBy[F]} / {violBy[F]} / {throughBy[F]} / {servedBy[F]})");
        }

        // JR-T-063f harness pins (measured 27 Nov 2026), so a change shows
        private const int PinNose = 6, PinViol = 672, PinThrough = 30490, PinServed = 12583;

        private static void JrT063RepoTests()
        {
            string root = RepoRoot();
            string yb = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRYellowBox.cs"));
            string wj = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            string zs = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "ZebraSections.cs"));
            string rules = File.ReadAllText(Path.Combine(root, "tools", "vanilla_rules.json"));
            string dev = File.ReadAllText(Path.Combine(root, "DEVIATIONS.md"));
            // every box room test asks the could-stop question: junction line, band line, spot re-check (3 calls)
            Check(Regex.Matches(yb, @"couldStop: true").Count == 3, "JRYellowBox: the junction line, the band line and the in-box spot re-check pass couldStop: true");
            Check(yb.Contains("proved: holdOn, couldStop: true") && yb.Contains("proved: holdOnB, couldStop: true"),
                "an ease-only test (the 1.7.0 hold not yet biting) never touches the JR-T-057 memory");
            foreach (string f in new[] { "JRExitGiveWay.cs", "JRExitZebraWait.cs", "JRZebraDriveUp.cs" })
                Check(!File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", f)).Contains("couldStop"), $"{f}: exits / zebras unchanged (no could-stop rule)");
            Check(wj.Contains("scan.CouldStop = couldStop && scan.LookPast;") && wj.Contains("bool couldStop = false,"), "HasRoomPast: the rule only with the look-past (box tests)");
            Check(wj.Contains("BoxEase.MemoryKey(ProvedBlocked.BoxKey(lane.Index, boxNode.Index))") && yb.Contains("m_EventFrame, BoxEase.MemoryFrames)"),
                "hysteresis memory: the proved-blocked table under the ease key, 48 frames (JR-T-063f: PutFor)");
            Check(wj.Contains("AddQueuedSeen(") && wj.Contains("qCredit = VehicleUtils.GetBrakingDistance(lcd, qv, safeTimeStep)"),
                "a followed vehicle's credit: its own stock braking distance (CarData, GetBrakingDistance)");
            Check(yb.Contains("if (!BoxEase.CanEase(currentSpeed, wait, margin, safeTimeStep))") && yb.Contains("WhyNote(WhyRule.JrBoxEased, distance, BoxEase.PackCredit(m_BoxEaseCredit, m_BoxEaseTravel))"),
                "BoxEaseApply: can ease else carries on; why = eased with the leader's credit");
            // S2-60
            Check(nav.Contains("// JR-STAGE2 BEGIN S2-60:") && nav.Contains("laneIterator.m_JR.BoxEaseAhead(") && nav.IndexOf("S2-60:", StringComparison.Ordinal) < nav.IndexOf("BEGIN S2-30:", StringComparison.Ordinal)
                  && nav.IndexOf("IL_09cd:", StringComparison.Ordinal) < nav.IndexOf("S2-60:", StringComparison.Ordinal),
                "S2-60 at IL_09cd, before S2-30 (the look-ahead past the iteration)");
            Check(rules.Contains("\"S2-60\"") && dev.Contains("| S2-60 |") && dev.Contains("- JR-T-063 (1.8.0"), "S2-60 declared in vanilla_rules.json and DEVIATIONS.md");
            Check(yb.Contains("public const int MaxEaseLanes = MaxLookLanes;") && yb.Contains("BoxEase.LookAhead(currentSpeed, safeTimeStep)"), "S2-60 bounded: look-ahead metres and MaxLookLanes lanes");
            // why + counters
            Check((byte)WhyRule.JrBoxEased == 59 && WhyRules.Id(WhyRule.JrBoxEased) == "jr_box_eased" && WhyRules.IsJr(WhyRule.JrBoxEased)
                  && WhyBook.ExtraText(WhyRule.JrBoxEased, 1.5f).Contains("leader braking credit 1.5 m"),
                "why slowed: jr_box_eased (59), extra = the leader's braking credit");
            Check(Stage2Counters.BoxEases == Stage2Counters.Count - 3 && Stage2Counters.BoxEaseCarryOns == Stage2Counters.Count - 2 && Stage2Counters.BoxEases == Stage2Counters.StopFramesUnmatched + 1
                  && Stage2Counters.BoxEaseMemoryFull == Stage2Counters.Count - 1,
                "counters: box eases and box ease carry-ons appended at the end (nose = BoxNosePast); JR-T-063f ease memory full last");
            var d = new long[Stage2Counters.Count];
            d[Stage2Counters.BoxEases] = 11; d[Stage2Counters.BoxEaseCarryOns] = 3;
            string line = Stage2Counters.Format(2, d, 0, 0, 2, 2, 2);
            Check(line.Contains("eased off before a box (the vehicle ahead could stop, no visible reason to keep going) 11") && line.Contains("carried on 3"), "timing line: eases and carry-ons");
            Check(zs.Contains("public bool CouldStop;") && zs.Contains("if (CandidatePending()) { ReasonOnly = true; return false; }"), "RoomScan: the could-stop rule and the read-on (reasons only, JR-T-063f) while a candidate waits for a reason");
        }
    }
}
