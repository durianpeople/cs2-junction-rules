using System;
using System.Collections.Generic;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-022 (owner 19 Nov 2026: "when humans drive over a box, they look over the cars in front of it, and if logically
    /// the human thinks it obviously has space, they don't like to jitter and pause behind the box for the car right in
    /// front to clear it first"; addendum: "I usually can see ahead, but not infinitely ahead"). Setting "Look past the car
    /// in front at a box" (RoomScan.LookPast, default on).
    ///
    /// Metric: a PAUSE = a vehicle stood still at a box line held by the box rule. It was NEEDLESS when the same vehicle,
    /// ignoring that one hold from the moment it began (everything ahead of it unchanged: the step model is deterministic and
    /// vehicles ahead never react to vehicles behind), would have driven through the box without ever standing still. The
    /// counterfactual is run for every pause. "Stood in box" = vehicle-steps standing with any part of the body inside a
    /// painted box or on the boxed junction.
    /// </summary>
    internal static partial class Program
    {
        /// <summary>One lane of the look-past model: boxes, a stop point S past them (a junction / queue head) that opens and closes.</summary>
        private sealed class LpScene
        {
            public string Name;
            public SimLane Lane;
            public float Sink;            // the stop point past the boxes
            public bool HardStop;         // adversarial: the queue head stops dead at S (no braking distance)
            public double OpenRun, ClosedRun; // mean run lengths (steps) of the stop point's open / closed state
            public float SlowShare;       // share of arrivals that are slow lorries (16.5 m, 2.5-3.5 m/s)
            public float[] Lengths = { 4.2f, 4.2f, 4.2f, 6.5f, 6.5f, 12f, 16.5f };
            public double Arrival = 0.2;
        }

        private sealed class LpWorld
        {
            public List<SimVehicle> Vs = new List<SimVehicle>();
            public int Step;
        }

        private static List<SimVehicle> LpClone(List<SimVehicle> vs)
        {
            var r = new List<SimVehicle>(vs.Count);
            foreach (SimVehicle v in vs) r.Add(v.Clone());
            return r;
        }

        /// <summary>One step of every vehicle (front first), as SimRun's vehicle loop, without the yard / light.</summary>
        private static void LpStep(LpScene sc, List<SimVehicle> vs, bool[] open, int step, bool lookPast)
        {
            SimLane lane = sc.Lane;
            bool isOpen = step >= open.Length || open[step];
            s_SimStopAt = s_SimStopVisible && !isOpen ? sc.Sink : float.NaN;   // JR-T-027
            vs.Sort((x, y) => y.Front.CompareTo(x.Front));
            SimVehicle ahead = null;
            foreach (SimVehicle v in vs)
            {
                float hard = 1e9f;
                if (ahead != null) hard = ahead.Front - ahead.Length - 1f;
                if (!isOpen && sc.HardStop && v.Front <= sc.Sink + 1e-3f) hard = Math.Min(hard, sc.Sink);
                float soft = 1e9f;
                // car following as the game: a gap it can stop in even if the vehicle ahead brakes as hard as it can
                if (ahead != null) soft = Math.Min(soft, ahead.Front - ahead.Length - 1f + SimMinStop(ahead));
                if (!isOpen && !sc.HardStop && v.Front <= sc.Sink + 1e-3f && SimCanStop(v, sc.Sink - v.Front)) soft = sc.Sink;
                v.HeldByBox = false;
                float easeCap = float.PositiveInfinity;   // JR-T-063
                foreach (var band in SimBands(lane, v.Length))
                {
                    if (v.Front > band.b0 + 1e-3f) continue;
                    if (v.IgnoreLine == band.b0) break;   // counterfactual: this one hold ignored
                    bool canStop = SimCanStop(v, band.b0 - v.Front);
                    bool room = SimRoom(lane, vs, v, band.b0, band.b1, step, true, out _, lookPast);
                    easeCap = SimEase(v, room, band.b0, step, canStop);   // JR-T-063 (before the second, look-past-off read below)
                    v.LastLookAdmit = lookPast && room && !SimRoom(lane, vs, v, band.b0, band.b1, step, true, out _, false);
                    if (!room && canStop)
                    {
                        soft = Math.Min(soft, band.b0 - 0.5f);
                        v.HeldByBox = true;
                        v.HoldLine = band.b0;
                    }
                    break;
                }
                float vNext = Math.Min(v.Speed + v.Accel * SimDt, v.VMax);
                vNext = Math.Min(vNext, easeCap);   // JR-T-063
                vNext = Math.Min(vNext, SimSafeSpeed(v, soft - v.Front));
                vNext = Math.Max(vNext, Math.Max(0f, v.Speed - v.Decel * SimDt));
                float move = vNext * SimDt;
                if (move > hard - v.Front) move = Math.Max(0f, hard - v.Front);
                foreach (var band in SimBands(lane, v.Length))
                    if (v.Front <= band.b0 && v.Front + move > band.b0) v.EnteredByLook = v.LastLookAdmit;
                v.PrevSpeed2 = v.PrevSpeed;   // JR-T-056: two-update brake read
                v.PrevSpeed = v.Speed;   // JR-T-055: speed history (brake lights)
                v.Speed = move / SimDt;
                v.Front += move;
                ahead = v;
            }
            for (int i = vs.Count - 1; i >= 0; i--) if (vs[i].Front > sc.Sink + 40f) vs.RemoveAt(i);
        }

        /// <summary>The boxes a standing body may not touch: the painted ones and the boxed junction.</summary>
        private static bool LpInBox(SimLane lane, SimVehicle v, out float boxStart)
        {
            boxStart = 0f;
            foreach (var b in lane.Painted)
                if (v.Front > b.a + 0.01f && v.Front - v.Length < b.b - 0.01f) { boxStart = b.a; return true; }
            if (lane.JunctionBoxed && v.Front > lane.End + 0.01f && v.Front - v.Length < lane.JunctionEnd - 0.01f) { boxStart = lane.End; return true; }
            return false;
        }

        /// <summary>The far end of the box (painted or junction) whose line is at <paramref name="line"/>, via the vehicle's chained bands.</summary>
        private static float LpBandEnd(SimLane lane, float length, float line)
        {
            foreach (var b in SimBands(lane, length)) if (b.b0 == line) return b.b1;
            return line;
        }

        /// <summary>
        /// The counterfactual for a pause: from the world before step <paramref name="from"/>, the vehicle ignores its hold at
        /// <paramref name="line"/>; true when it then passes the whole band without ever standing still.
        /// </summary>
        private static bool LpWouldClear(LpScene sc, List<SimVehicle> snapshot, int id, float line, bool[] open, int from, bool lookPast)
        {
            SimVehicle me0 = snapshot.Find(x => x.Id == id);
            if (me0 == null) return false;
            var vs = new List<SimVehicle>();
            foreach (SimVehicle v in snapshot) if (v.Front >= me0.Front) vs.Add(v.Clone());
            SimVehicle me = vs.Find(x => x.Id == id);
            me.IgnoreLine = line;
            float end = LpBandEnd(sc.Lane, me.Length, line);
            bool count = s_SimEaseCount;
            s_SimEaseCount = false;   // JR-T-063: a replay is not counted
            try
            {
                for (int k = 0; k < 600; k++)
                {
                    LpStep(sc, vs, open, from + k, lookPast);
                    if (!vs.Contains(me) || me.Front - me.Length > end + 0.01f) return true;
                    if (me.Speed < 0.01f) return false;
                }
                return false;
            }
            finally { s_SimEaseCount = count; }
        }

        private struct LpResult
        {
            public int Pauses, Needless, StoodSteps, StoodLook, Through, Admitted;
            public bool Drained;
        }

        private static bool[] LpSchedule(LpScene sc, int seed, int steps)
        {
            var rnd = new Random(seed * 7919 + 13);
            var open = new bool[steps];
            bool state = true;
            for (int i = 0; i < steps; i++)
            {
                double mean = state ? sc.OpenRun : sc.ClosedRun;
                if (rnd.NextDouble() < 1.0 / Math.Max(1.0, mean)) state = !state;
                open[i] = state;
            }
            return open;
        }

        private static LpResult LpRun(LpScene sc, int seed, bool lookPast, int steps = 1600, int drain = 1200)
        {
            bool[] open = LpSchedule(sc, seed, steps);   // open after 'steps' (drain)
            var rnd = new Random(seed);
            var w = new LpWorld();
            var res = new LpResult();
            var history = new List<List<SimVehicle>>();
            var holdStart = new Dictionary<(int, float), int>();
            var counted = new HashSet<(int, float)>();
            int nextId = 1;
            for (int step = 0; step < steps + drain; step++)
            {
                history.Add(LpClone(w.Vs));
                LpStep(sc, w.Vs, open, step, lookPast);
                if (s_SimEaseCount) s_SimVehSteps += w.Vs.Count;   // JR-T-063: delay
                foreach (SimVehicle v in w.Vs)
                {
                    if (v.HeldByBox)
                    {
                        var key = (v.Id, v.HoldLine);
                        if (!holdStart.ContainsKey(key)) holdStart[key] = step;
                        if (v.Speed < 0.01f && !counted.Contains(key))
                        {
                            counted.Add(key);
                            res.Pauses++;
                            int from = holdStart[key];
                            if (history[from] != null && LpWouldClear(sc, history[from], v.Id, v.HoldLine, open, from, lookPast)) res.Needless++;
                        }
                    }
                    else
                    {
                        // the hold episode ended (the car went or the hold lifted): a later hold at the same line is a new episode
                        holdStart.Remove((v.Id, v.HoldLine));
                        counted.Remove((v.Id, v.HoldLine));
                    }
                    if (v.Speed < 0.01f && v.Front > 0f && LpInBox(sc.Lane, v, out _))
                    {
                        res.StoodSteps++;
                        if (v.EnteredByLook) res.StoodLook++;   // stood in a box it entered only thanks to the look-past
                    }
                }
                int before = w.Vs.Count;
                if (step < steps && rnd.NextDouble() < sc.Arrival)
                {
                    bool slow = rnd.NextDouble() < sc.SlowShare;
                    float len = slow ? 16.5f : sc.Lengths[rnd.Next(sc.Lengths.Length)];
                    float vmax = slow ? 2.5f + (float)rnd.NextDouble() : SimVmax;
                    float lastRear = 1e9f;
                    foreach (SimVehicle o in w.Vs) lastRear = Math.Min(lastRear, o.Front - o.Length);
                    if (lastRear > SimSpawn + len + 2f)
                        w.Vs.Add(new SimVehicle
                        {
                            Id = nextId++, Front = SimSpawn, Length = len, Speed = vmax, VMax = vmax,
                            Accel = len < 5f ? 2.5f : len < 7f ? 2f : len < 13f ? 1.2f : 1f, Decel = len < 5f ? 5f : len < 7f ? 4.5f : len < 13f ? 3.5f : 3f,
                        });
                }
                // keep the history short (holds begin within a few seconds of a pause; 400 steps = 200 s)
                if (history.Count > 400) history[history.Count - 401] = null;
            }
            res.Through = nextId - 1 - w.Vs.Count;
            res.Drained = w.Vs.Count == 0;
            return res;
        }

        private static List<LpScene> LpScenes()
        {
            SimLane Exit() => new SimLane { Name = "exit box", End = 1000f, JunctionEnd = 1000f, Painted = new List<(float a, float b)> { (40f, 48f) } };
            SimLane Junction() => new SimLane { Name = "boxed junction", End = 60f, JunctionEnd = 74f, JunctionBoxed = true };
            SimLane Junction2() => new SimLane { Name = "boxed junction", End = 60f, JunctionEnd = 74f, JunctionBoxed = true, TwoElementArtics = true };
            SimLane Chain() => new SimLane { Name = "two boxes", End = 1000f, JunctionEnd = 1000f, Painted = new List<(float a, float b)> { (40f, 48f), (62f, 70f) } };
            return new List<LpScene>
            {
                new LpScene { Name = "exit box, flowing", Lane = Exit(), Sink = 140f, OpenRun = 80, ClosedRun = 12 },
                new LpScene { Name = "exit box, stop-and-go", Lane = Exit(), Sink = 110f, OpenRun = 16, ClosedRun = 16, Arrival = 0.25 },
                new LpScene { Name = "boxed junction, stop-and-go", Lane = Junction(), Sink = 120f, OpenRun = 18, ClosedRun = 14, Arrival = 0.22 },
                new LpScene { Name = "two boxes, flowing", Lane = Chain(), Sink = 150f, OpenRun = 60, ClosedRun = 12 },
                // adversarial
                new LpScene { Name = "ADV queue ahead brakes hard (stop point 14 m past the box)", Lane = Exit(), Sink = 62f, OpenRun = 10, ClosedRun = 8, Arrival = 0.25 },
                new LpScene { Name = "ADV queue ahead stops dead (no braking distance)", Lane = Exit(), Sink = 66f, HardStop = true, OpenRun = 10, ClosedRun = 8, Arrival = 0.25 },
                new LpScene { Name = "ADV slow lorries", Lane = Exit(), Sink = 120f, OpenRun = 30, ClosedRun = 12, SlowShare = 0.25f },
                new LpScene { Name = "ADV trailers (artics)", Lane = Junction(), Sink = 110f, OpenRun = 20, ClosedRun = 14, Lengths = new[] { 16.5f, 16.5f, 12f, 4.2f } },
                // JR-T-022c: the same, the scan reading each artic as the game does (trailer + tractor, two objects of one vehicle)
                new LpScene { Name = "ADV trailers (artics as trailer + tractor)", Lane = Junction2(), Sink = 110f, OpenRun = 20, ClosedRun = 14, Lengths = new[] { 16.5f, 16.5f, 12f, 4.2f } },
            };
        }

        /// <summary>What happened to X in an owner case.</summary>
        private struct OwnerOutcome
        {
            public bool StoppedAtLine;   // X stood still before the box line
            public bool StoodInBox;      // X stood still with any part of it in the box
            public bool Cleared;         // X's rear passed the box's far end
            public bool LookUsed;        // before the line, X was let go by the look-past where the free-now rule held it
            public float MinSpeed;       // X's lowest speed before its rear cleared the box
            public int HeldSteps;        // steps X was braking for the box line (held)
        }

        /// <summary>
        /// JR-T-022 owner cases: an exit box from 40 m to <paramref name="boxEnd"/>; X (8 m/s) 14 m before its line; two cars
        /// inside the box (fronts 1 m and 7 m short of the exit) and two cars past it, the nearer one's rear
        /// <paramref name="pastRear"/> m past the exit, all moving at <paramref name="vq"/>. <paramref name="inBoxSpeed"/> /
        /// <paramref name="pastSpeed"/> &gt; 0 give those cars that (lower) speed. <paramref name="brakeAt"/> &gt;= 0: from that
        /// step the car just past the exit brakes as hard as it can to a stop. In-box gap <paramref name="inGap"/>, X's start
        /// <paramref name="xStart"/>.
        /// </summary>
        private static OwnerOutcome OwnerCase(bool lookPast, float vq, float pastRear, float inBoxSpeed, float pastSpeed, float xLength, float boxEnd, int brakeAt, float inGap = 6f, float xStart = 26f,
            float aheadLen = 4.2f, float beyondGap = 5f, bool twoElements = false)
        {
            var lane = new SimLane { Name = "owner", End = 1000f, JunctionEnd = 1000f, Painted = new List<(float a, float b)> { (40f, boxEnd) }, TwoElementArtics = twoElements };
            var sc = new LpScene { Name = "owner", Lane = lane, Sink = 1e6f };
            SimVehicle Car(int id, float front, float len, float v) => new SimVehicle
            {
                Id = id, Front = front, Length = len, Speed = v, VMax = v,
                Accel = len < 5f ? 2.5f : len < 13f ? 1.2f : 1f, Decel = len < 5f ? 5f : len < 13f ? 3.5f : 3f,
            };
            float vPast = pastSpeed > 0f ? pastSpeed : vq, vIn = inBoxSpeed > 0f ? inBoxSpeed : vq;
            float f3 = boxEnd + pastRear + aheadLen;
            var vs = new List<SimVehicle>
            {
                Car(4, f3 + 4.2f + beyondGap, 4.2f, vPast), Car(3, f3, aheadLen, vPast),
                Car(2, boxEnd - 1f, 4.2f, vIn), Car(1, boxEnd - 1f - 4.2f - inGap, 4.2f, vIn),
                Car(9, xStart, xLength, SimVmax),
            };
            return RunX(lane, sc, vs, 3, brakeAt, boxEnd, lookPast);
        }

        /// <summary>
        /// Runs an owner-style case: X (id 9) approaches the box [40, <paramref name="boxEnd"/>]; from step
        /// <paramref name="brakeAt"/> (&gt;= 0) the vehicle <paramref name="brakeId"/> brakes as hard as it can to a stop (and
        /// everything behind it queues).
        /// </summary>
        private static OwnerOutcome RunX(SimLane lane, LpScene sc, List<SimVehicle> vs, int brakeId, int brakeAt, float boxEnd, bool lookPast)
        {
            var open = new bool[400];
            for (int i = 0; i < open.Length; i++) open[i] = true;
            var res = new OwnerOutcome { MinSpeed = 1e9f };
            SimVehicle x = vs.Find(v => v.Id == 9);
            for (int step = 0; step < 400; step++)
            {
                if (brakeAt >= 0 && step == brakeAt) { SimVehicle f = vs.Find(v => v.Id == brakeId); if (f != null) sc.Sink = f.Front + SimMinStop(f) + 0.01f; for (int i = step; i < open.Length; i++) open[i] = false; }
                LpStep(sc, vs, open, step, lookPast);
                if (x.Speed < 0.01f && x.Front <= 40.01f) res.StoppedAtLine = true;
                if (x.Speed < 0.01f && LpInBox(lane, x, out _)) res.StoodInBox = true;
                if (x.LastLookAdmit && x.Front <= 40f) res.LookUsed = true;
                if (x.HeldByBox) res.HeldSteps++;
                res.MinSpeed = Math.Min(res.MinSpeed, x.Speed);
                if (x.Front - x.Length > boxEnd) { res.Cleared = true; break; }
                if (brakeAt >= 0 && step > brakeAt + 60) break;
            }
            return res;
        }

        private static void BoxLookPastTests()
        {
            // ---- owner cases (19 Nov): X at the box line, 2 cars in the box, 2 past the exit; look-past on vs off
            {
                // (a) all four moving at 8 m/s (above the minimum), the guaranteed room past the exit holds both in-box cars + X
                OwnerOutcome aOff = OwnerCase(false, 8f, 8f, 0f, 0f, 4.2f, 56f, -1, 7f, 18f);
                OwnerOutcome aOn = OwnerCase(true, 8f, 8f, 0f, 0f, 4.2f, 56f, -1, 7f, 18f);
                Console.WriteLine($"  owner (a) all moving: off brakes to {aOff.MinSpeed:0.0} m/s at the line; on keeps {aOn.MinSpeed:0.0} m/s (look-past used {aOn.LookUsed})");
                Check(aOff.MinSpeed < 7f && aOff.Cleared && !aOff.StoodInBox, "owner (a), off: X brakes for the line (free-now room short) then goes");
                Check(aOn.MinSpeed >= 7.9f && aOn.LookUsed && aOn.Cleared && !aOn.StoodInBox && !aOn.StoppedAtLine, "owner (a), on: X goes through without braking (look-past)");
                // (b) one in-box car crawls (2 m/s < minimum): today's free-now rule, the same as off
                OwnerOutcome bOff = OwnerCase(false, 8f, 8f, 2f, 0f, 4.2f, 56f, -1, 7f, 18f);
                OwnerOutcome bOn = OwnerCase(true, 8f, 8f, 2f, 0f, 4.2f, 56f, -1, 7f, 18f);
                Console.WriteLine($"  owner (b) in-box car slow: off min {bOff.MinSpeed:0.0}, on min {bOn.MinSpeed:0.0} m/s, on used look-past {bOn.LookUsed}");
                // JR-T-055 (1.6.5, owner 25 Nov 2026 replaces the moving speed): the crawling car is not braking: it carries on, X may
                // go by the look-past (1.6.4: below 18 km/h it counted as standing, the free-now rule decided, exactly as off)
                Check(!bOn.StoodInBox && bOn.Cleared && bOn.MinSpeed >= bOff.MinSpeed,
                    $"owner (b), 1.6.5: a slow car in the box that is not braking carries on: X never stands in the box, never slower than off (look-past used {bOn.LookUsed})");
                // (c) the cars past the box crawl (2.5 m/s < minimum): free-now rule
                OwnerOutcome cOff = OwnerCase(false, 8f, 8f, 0f, 2.5f, 4.2f, 56f, -1, 7f, 18f);
                OwnerOutcome cOn = OwnerCase(true, 8f, 8f, 0f, 2.5f, 4.2f, 56f, -1, 7f, 18f);
                Console.WriteLine($"  owner (c) cars past the box slow: off min {cOff.MinSpeed:0.0}, on min {cOn.MinSpeed:0.0} m/s, on used look-past {cOn.LookUsed}");
                // JR-T-027 (1.2.0): the crawling cars count where they are; the in-box cars carry on and queue at their back
                // JR-T-055 (1.6.5): crawling at a steady speed (not braking) they carry on: X keeps more speed (1.6.4: they counted where they were)
                Check(!cOn.StoodInBox && cOn.Cleared && cOn.MinSpeed >= cOff.MinSpeed,
                    $"owner (c), 1.6.5: slow cars past the box that are not braking carry on: X never in the box, never worse than off (look-past used {cOn.LookUsed})");
                // (d) the car just past the exit brakes as hard as it can, at every moment around X's decision (48 runs)
                int dRuns = 0, dStoodIn = 0, dStoppedLine = 0, dLookThenBrake = 0;
                foreach (float pr in new[] { 2f, 4f, 8f })
                    foreach (float ig in new[] { 3.5f, 7f })
                        for (int k = 0; k < 8; k++)
                        {
                            OwnerOutcome d = OwnerCase(true, 8f, pr, 0f, 0f, 4.2f, 56f, k, ig, 18f);
                            dRuns++;
                            if (d.StoodInBox) dStoodIn++;
                            if (d.StoppedAtLine) dStoppedLine++;
                            if (d.LookUsed) dLookThenBrake++;
                        }
                Console.WriteLine($"  owner (d) car ahead brakes hard ({dRuns} runs, braking at each step 0-7): X stopped at the line {dStoppedLine}, went on a look-past decision {dLookThenBrake}, stood in the box {dStoodIn}");
                Check(dStoodIn == 0 && dStoppedLine > 0 && dLookThenBrake > 0, "owner (d): the queue ahead brakes hard after X decided -> X stops at the line while it can, never stands in the box");
                // (e) the room X needs ends beyond its sight: no look-past credit (decision snapshot)
                var eLane = new SimLane { Name = "sight", End = 1000f, JunctionEnd = 1000f, Painted = new List<(float a, float b)> { (40f, 56f) } };
                List<SimVehicle> EScene(float xFront, float xLen) => new List<SimVehicle>
                {
                    new SimVehicle { Id = 3, Front = 56f + 26f + 4.2f, Length = 4.2f, Speed = 8f, VMax = 8f, Decel = 5f, Accel = 2.5f },   // rear 26 m past the exit
                    new SimVehicle { Id = 2, Front = 55f, Length = 4.2f, Speed = 8f, VMax = 8f, Decel = 5f, Accel = 2.5f },
                    new SimVehicle { Id = 1, Front = 48f, Length = 4.2f, Speed = 8f, VMax = 8f, Decel = 5f, Accel = 2.5f },
                    new SimVehicle { Id = 9, Front = xFront, Length = xLen, Speed = 8f, VMax = 8f, Decel = 3f, Accel = 1f },
                };
                bool ERoom(float xFront, float xLen, bool lp) { var l = EScene(xFront, xLen); return SimRoom(eLane, l, l[3], 40f, 56f, 0, true, out _, lp); }
                // artic 16.5 m: needs 17.5 + 2 x 5.2 = 27.9 m past the exit; free now 26 m, the car there moves away (guaranteed 2.4 m)
                // JR-T-027: behind the car that carries on, the road up to its predicted front must be seen: 27.9 + 5.2 = 33.1 m
                bool eFar = ERoom(36f, 16.5f, true), eNear = ERoom(40f, 16.5f, true), eOff = ERoom(40f, 16.5f, false);
                Console.WriteLine($"  owner (e) sight {RoomScan.LookPastSightMetres} m: artic 20 m before the exit (sees 30 m past it, needs 33.1) room {eFar}; 16 m before (sees 34 m) room {eNear}; off {eOff}");
                // JR-T-029 (1.3.0, owner rule 2): nothing standing or slow within the 100 m sight = the way is unblocked: the room
                // needed may run past the sight edge (1.2.0: 50 m, the far case held)
                bool eFar50 = ERoom(-10f, 16.5f, true);   // 66 m before the exit: sees 34 m past it
                Check(eFar && eNear && eFar50 && !eOff, "owner (e), 1.3.0: nothing slow within sight -> let in, also when the room it needs ends beyond the sight edge (1.2.0 held the far case); off holds");
            }

            BoxSightTests();

            // ---- Core: the rule on plain values
            RoomScan a = RoomScan.Begin(4.2f, 1f);
            a.FreeNow = true;
            a.Add(2f, 4.5f, 6f, 7, 1);
            Check(!a.HasRoom, "1.0.1: a car 2 m past the box moving away still holds the next car (free now only)");
            RoomScan b = RoomScan.Begin(4.2f, 1f);
            b.FreeNow = true; b.LookPast = true;
            b.Add(2f, 4.5f, 6f, 7, 1, 8f);   // guaranteed 2 m (1.1.0: 4 < 5.2, held)
            b.FinishLookPast();
            Check(b.HasRoom && b.AdmittedByLookPast, "JR-T-027: a car moving away with nothing seen to stop it carries on (no worst-case travel): room (JR-T-029: the road to its predicted front need not be seen)");
            RoomScan c = RoomScan.Begin(4.2f, 1f);
            c.FreeNow = true; c.LookPast = true;
            c.Add(2f, 4.5f, 10f, 7, 1, 8f);   // 6 m: 8 >= 5.2
            c.FinishLookPast();
            Check(c.HasRoom && c.AdmittedByLookPast, "look-past: a car moving away whose guaranteed travel leaves the room lets the next car in");
            // JR-T-055 (1.6.5): no speed threshold: a crawling car that is not braking carries on; braking, it stops after its own
            // stop distance (3 m/s at 3 m/s2: 1.5 m, rear 2 + 1.5 = 3.5 < 5.2 = 4.2 + margin 1)
            RoomScan slow = RoomScan.Begin(4.2f, 1f);
            slow.FreeNow = true; slow.LookPast = true;
            slow.Add(2f, 4.5f, 10f, 7, 1, 3f);
            slow.FinishLookPast();
            RoomScan slowBrakes = RoomScan.Begin(4.2f, 1f);
            slowBrakes.FreeNow = true; slowBrakes.LookPast = true;
            slowBrakes.AddSeen(2f, 4.5f, 10f, 7, 1, StopPoint.Travel(3f, true, 3f, 15f), false, default);
            slowBrakes.FinishLookPast();
            Check(slow.HasRoom && slow.AdmittedByLookPast && !slowBrakes.HasRoom && slowBrakes.BlockerIndex == 7,
                "JR-T-055: a crawling car not braking carries on (room); the same car braking stops 1.5 m on: held, naming it (1.6.4: both held, below 18 km/h)");
            RoomScan q = RoomScan.Begin(4.2f, 1f);
            q.FreeNow = true; q.LookPast = true;
            q.AddQueuedSeen(4.2f, -3f, StopPoint.Travel(1f, true, 2f, 15f), 5, 1, false, default);   // a slow car crossing the box ahead, braking: stops 0.25 m on, in the box
            q.Add(8f, 4.5f, 10f, 7, 1, 8f);
            q.FinishLookPast();
            Check(!q.HasRoom && q.BlockerIndex == 5 && q.Refusal == (byte)LookPastRefusal.FollowedStops,
                "JR-T-055: held while a vehicle the car follows through the box stops in it (braking; names it, followed_vehicle_stops)");
            RoomScan q2 = RoomScan.Begin(4.2f, 1f);
            q2.FreeNow = true; q2.LookPast = true;
            q2.WalkingPace = 0f;            // JR-T-056: walking pace off = 1.6.5
            q2.AddQueued(4.2f, 1f, 5, 1);   // slow, not braking: it carries on
            q2.Add(30f, 4.5f, 0f, 7, 1, 0f);
            q2.FinishLookPast();
            Check(q2.HasRoom && !q2.AdmittedByLookPast, "walking pace off: a slow vehicle ahead that is not braking does not hold a car that has room free now");
            RoomScan q3 = RoomScan.Begin(4.2f, 1f);
            q3.FreeNow = true; q3.LookPast = true;
            q3.AddQueued(4.2f, 1f, 5, 1);   // JR-T-056: 3.6 km/h, at or below the walking pace: stands in the box
            q3.Add(30f, 4.5f, 0f, 7, 1, 0f);
            q3.FinishLookPast();
            Check(!q3.HasRoom && q3.BlockerIndex == 5 && q3.Refusal == (byte)LookPastRefusal.FollowedStops,
                "JR-T-056: the same vehicle at 3.6 km/h with the default walking pace (5 km/h) stands in the box: held (followed_vehicle_stops)");
            RoomScan st = RoomScan.Begin(4.2f, 1f);
            st.FreeNow = true; st.LookPast = true;
            st.Add(2f, 4.5f, 0f, 7, 1, 0f);
            Check(!st.HasRoom, "a standing vehicle past the box holds as before");
            RoomScan light = RoomScan.Begin(4.2f, 1f);
            light.FreeNow = true; light.LookPast = true;
            light.Add(6f, 4.5f, 10f, 7, 1, 8f);
            light.Add(8.4f, 0f, 0f, 0, 0);   // a red light 8.4 m past the box (standing obstacle, old call)
            light.FinishLookPast();
            Check(!light.HasRoom, "a red / amber light inside the window holds as before (no look-past through a light)");
            RoomScan ext = RoomScan.Begin(4.2f, 1f);
            ext.FreeNow = true; ext.LookPast = true;
            ext.Add(3f, 4.5f, 10f, 7, 1, 8f);   // now 3 < 5.2, carries on: used
            ext.Add(16f, 4.2f, 0f, 8, 1, 0f);   // a standing car: car 7 queues at its back: 16 - 5.5 = 10.5 >= 5.2
            ext.ExtendPast(6f);                       // a further box: needed 11.2 > 10.5: blocked by the standing car
            Check(ext.LookPastUsed && !ext.HasRoom && ext.BlockerIndex == 8, "a further box in the window re-judges the look-past room (the standing car's predicted room)");
            Check(!new RoomScan().LookPastOn && !RoomScan.Begin(4f, 1f).LookPastOn, "look-past off unless set");
            RoomScan zebra = RoomScan.Begin(4.2f, 1f);
            zebra.LookPast = true;   // without FreeNow (zebra rule): no effect
            zebra.Add(2f, 4.5f, 6f, 7, 1, 8f);
            Check(zebra.HasRoom && !zebra.LookPastOn, "look-past acts only in box room tests (free now); the zebra rule keeps its credit");

            // ---- limited sight (owner addendum): only what is within LookPastSightMetres of the front bumper counts
            Check(RoomScan.SightPast(20f, SimSightMetres) == 80f && RoomScan.SightPast(-3f, SimSightMetres) == 100f && RoomScan.SightPast(20f) == RoomScan.LookPastSightMetres - 20f, "JR-T-029: sight past the box = sight (100 m here; default 200 m since JR-T-088) - front to the box's far end");
            RoomScan near = RoomScan.Begin(16.5f, 1f);
            near.FreeNow = true; near.LookPast = true; near.SightLeft = RoomScan.SightPast(20f, SimSightMetres);   // 30 m seen past the box
            near.AddQueued(4.2f, 8f, 3, 1);                                                     // occupied 5.2
            near.Add(10f, 4.2f, 30f, 7, 1, 8f);                                             // pred 24.8 >= 17.5; room ends at 22.7 <= 30
            near.FinishLookPast();
            Check(near.HasRoom && near.AdmittedByLookPast, "sight: the room the artic needs ends within sight (22.7 of 30 m): look-past");
            RoomScan far = RoomScan.Begin(16.5f, 1f);
            far.FreeNow = true; far.LookPast = true; far.SightLeft = RoomScan.SightPast(90f, SimSightMetres);    // only 10 m seen past the box
            far.AddQueued(4.2f, 8f, 3, 1);
            far.Add(10f, 4.2f, 30f, 7, 1, 8f);
            far.FinishLookPast();
            Check(far.HasRoom && far.AdmittedByLookPast, "JR-T-029 sight: the same scene seen from 90 m before the box's end (10 m past it seen): nothing slow within sight -> let in (1.2.0 held)");
            RoomScan beyond = RoomScan.Begin(4.2f, 1f);
            beyond.FreeNow = true; beyond.LookPast = true; beyond.SightLeft = 10f;
            beyond.Add(40f, 4.2f, 0f, 7, 1, 0f);   // a standing car far beyond sight: room free now anyway
            beyond.FinishLookPast();
            Check(beyond.HasRoom && !beyond.AdmittedByLookPast, "sight: a vehicle beyond sight never counts against the car (room free now is today's rule)");
            RoomScan extSight = RoomScan.Begin(4.2f, 1f);
            extSight.FreeNow = true; extSight.LookPast = true; extSight.SightLeft = 8f;
            extSight.Add(3f, 4.5f, 10f, 7, 1, 8f);   // used (5.2 <= 8)
            extSight.ExtendPast(1f);                       // needed 6.2 <= pred 7, but... 6.2 + 5.5 > 8: beyond sight
            extSight.FinishLookPast();
            Check(extSight.HasRoom && extSight.AdmittedByLookPast, "JR-T-029 sight: a further box that pushes the room needed beyond sight: nothing slow seen -> still let in (1.2.0 held)");

            // ---- OFF = 1.0.1 bit for bit: random differential test of the RoomScan calls
            var rr = new Random(2211);
            bool same = true;
            for (int i = 0; i < 20000 && same; i++)
            {
                RoomScan o = RoomScan.Begin((float)rr.NextDouble() * 18f, (float)rr.NextDouble() * 3f);
                RoomScan n = o;
                bool fn = rr.Next(2) == 0; rr.Next(2);   // (the second draw was QueuedMayStand, retired in 1.5.0; kept so the sequence is unchanged)
                o.FreeNow = n.FreeNow = fn;
                n.LookPast = false; n.SightLeft = (float)rr.NextDouble() * 60f;
                int ops = rr.Next(1, 9);
                for (int k = 0; k < ops; k++)
                {
                    int op = rr.Next(5);
                    float x = (float)rr.NextDouble() * 40f - 5f, len = (float)rr.NextDouble() * 17f, cr = (float)rr.NextDouble() * 12f, sp = (float)rr.NextDouble() * 12f;
                    int id = rr.Next(100);
                    if (op == 0) { o.Add(x, len, cr, id, 1); n.Add(x, len, cr, id, 1, sp); }
                    else if (op == 1) { o.AddQueued(len); n.AddQueued(len, sp, id, 1); }
                    else if (op == 2) { o.ExtendPast(x); n.ExtendPast(x); }
                    else if (op == 3) { o.BlockBy(id, 1); n.BlockBy(id, 1); }
                    else { o.Add(x, len, 0f, 0, 0); n.Add(x, len, 0f, 0, 0); }
                }
                n.FinishLookPast();
                same = o.HasRoom == n.HasRoom && o.Blocked == n.Blocked && o.BlockerIndex == n.BlockerIndex && o.BlockerVersion == n.BlockerVersion
                    && o.Needed == n.Needed && o.Reach == n.Reach && o.Obstacles == n.Obstacles && o.Extensions == n.Extensions
                    && o.HeldForMovingQueue == n.HeldForMovingQueue && o.Done(30f) == n.Done(30f) && !n.LookPastUsed && !n.AdmittedByLookPast;
            }
            Check(same, "setting off: the JR-T-022 calls (speeds, travel, FinishLookPast) give the 1.0.1 RoomScan state exactly (20000 random scans)");

            // OFF on the box scenario set (Alderwood, Alderbrook, chained boxes): every room decision and vehicle position, step by step
            bool traceSame = true;
            int lookViol = 0, lookNose = 0, offViol = 0, offNose = 0, lookResid = 0, offResid = 0;
            bool lookDrained = true;
            for (int seed = 1; seed <= 20; seed++)
                foreach (int which in new[] { 0, 1, 2 })
                {
                    SimLane Make() => which == 0 ? Alderwood(ExitBands.MergeGapMetres) : which == 1 ? Alderbrook(ExitBands.MergeGapMetres) : Chained(ExitBands.MergeGapMetres);
                    var legacy = SimRun(Make(), seed, true, 2400, 2400, false, true, out long tLegacy);
                    var off = SimRun(Make(), seed, true, 2400, 2400, false, false, out long tOff);
                    if (tLegacy != tOff || legacy.violations != off.violations || legacy.served != off.served) traceSame = false;
                    // look-past off vs on with the game's car following (a gap the follower can stop in; the 0.4.10 model has only the 1 m clamp)
                    var on = SimRun(Make(), seed, true, 2400, 2400, true, false, out _, true);
                    off = SimRun(Make(), seed, true, 2400, 2400, false, false, out _, true);
                    offViol += off.violations; offNose += off.nose; offResid += off.residual + off.residualCommitted;
                    lookViol += on.violations; lookNose += on.nose; lookResid += on.residual + on.residualCommitted;
                    lookDrained &= on.drained;
                }
            Check(traceSame, "setting off: identical decisions and positions to the 1.0.1 calls on the whole box scenario set (60 runs, step-by-step hash)");
            Console.WriteLine($"  look-past on the 0.4.10 box scenario set (60 runs): standing in a box not caused by a light {offViol} -> {lookViol}, nose {offNose} -> {lookNose}, light-change residual {offResid} -> {lookResid}, all drained {lookDrained}");
            // JR-T-027 (1.2.0, owner rule 20 Nov 2026): the queue past these boxes stops at a closed exit the scan never sees
            // (a dead stop, re-drawn every step): with vehicles predicted to carry on, cars let in can stand in a box when it
            // closes after they could no longer stop: the owner-accepted misjudgement, here at its worst (1.1.0: 0). Measured,
            // guarded against growth; with the stop point seen (as the job sees a light) see LookPastPredictTests.
            // JR-T-028: LookPastMinSpeed 5 m/s (was 3: 633): measured 55, small headroom.
            // JR-T-029 (1.3.0, owner rule 20 Nov 2026): nothing slow within 100 m -> go, vehicles beyond sight are not read (the
            // 1.2.0 sight-end hold is gone). Here the exit closes dead and unseen: WORSE than 1.2.0, measured 200 standing and
            // 3 nose (1.2.0: 55 / 0). Attribution: keeping the 1.2.0 sight-end hold gives 52 / 0; without the no-stop-zone
            // packing (rule 4) 723 / 8. Owner-accepted misjudgement class; reported in the JR-T-029 digest; guarded at the measure.
            // JR-T-040 (1.6.0, owner rulings 22 Nov 2026): every vehicle judged alike (a moving lorry carries on), the room's end
            // needs no sight test, a vehicle hidden behind a view-blocking one is not read at all. With no eye (the sim, path order)
            // everything past a lorry / artic (2 in 7 of this traffic) is hidden, and the lorry is predicted to carry on into a
            // dead stop the scan never reads: measured 17436 standing / 2904 nose (1.5.0: 200 / 3). Split: no vehicle blocking
            // the view 1241 / 213 (ruling 1 alone); hidden vehicles still taking their length 17292 / 2850 (so the rise is the
            // dropped view end, ruling 3, with hiding). Owner-accepted misjudgement class ("a hidden queue right past the exit");
            // reported in the JR-T-040 digest as the main open point.
            // JR-T-042 (1.6.0-cap, main 23 Nov 2026: a vehicle ahead carries on only through road the driver can see is free): with no
            // eye the road past a lorry / artic is all hidden, so it counts where it is (or, queued ahead, standing in the box):
            // measured 337 standing / 0 nose (1.6.0: 17436 / 2904; 1.5.0: 200 / 3). Guarded at the measure, small headroom.
            // JR-T-054 (1.6.4): the cap is gone (owner 25 Nov 2026: unseen exit is not a block; the rise in standing in a box is owner accepted): guard at the measured 1.6.4 level
            // JR-T-055 (1.6.5, owner 25 Nov 2026: seen vehicles count at their predicted stop point, no moving speed): a slow queue
            // that is not braking (creeping on, pulling away) now carries on: measured 48926 standing / 4750 nose (1.6.4: 12983 /
            // 1094). WORSE (x3.8 / x4.3); attribution (ViewBlockerNumbersTests): 1.6.4's moving speed kept on top of the brake
            // lights gives 9282 / 764; no brake lights read 83971 / 16469. Guarded ~3% above the measure.
            // JR-T-056 (1.6.6, owner 25 Nov 2026: walking pace 5 km/h counts as standing; brake lights over two updates): measured
            // 44544 standing (better than 1.6.5's 48926) / 5293 nose (WORSE than 1.6.5's 4750). Splits (ViewBlockerNumbersTests):
            // walking pace alone 28843 / 2459; the two-update read alone 69919 / 8605: the late brake read lets cars in behind a
            // queue that started braking one update ago (the sim's step is 0.5 s, so the delay is 1 s here vs 0.53 s in the game).
            // Guarded ~3% above the measure.
            // JR-T-057 (1.6.7, owner 26 Nov 2026: once a box has proved blocked, only the room free now counts): measured 9965 standing
            // / 730 nose (1.6.6: 44544 / 5293): far fewer. Split proved-blocked off = 1.6.6 exactly. Guarded ~3% above the measure.
            Check(lookNose <= 760 && lookViol <= 10300, $"look-past: nose in a box and standing in a box with an unseen dead-stop exit stay at the measured 1.6.7 level (nose {lookNose} <= 760, {lookViol} <= 10300; 1.6.6: 5293 / 44544; 1.6.5: 4750 / 48926; 1.6.4: 1094 / 12983; 1.6.0: 2904 / 17436; 1.6.0-cap 5 / 350; 1.5.0: 3 / 200)");
            Check(lookDrained, "look-past: no deadlock on the scenario set (everything drains)");
            // JR-T-054b (review F2): the light-change residual (vehicles still in a box when the light turns) rose with the cap
            // removal: 1.6.3 3831, look-past off 5123, 1.6.4 measured 17199. Owner-accepted class; guarded ~2% above the measure.
            // JR-T-055 (1.6.5): measured 18533 (1.6.4: 17199): guarded ~3% above.
            // JR-T-056 (1.6.6): measured 18454: guarded ~3% above.
            // JR-T-057 (1.6.7): measured 15513: guarded ~3% above.
            Check(lookResid <= 16000, $"look-past: light-change residual on the box scenario set stays at the measured 1.6.7 level ({lookResid} <= 16000; 1.6.6: 18454; 1.6.5: 18533; 1.6.4: 17199; 1.6.3: 3831, look-past off {offResid})");

            // ---- the pause metric, before / after, and stood-in-box, over the look-past scenes (20 seeds each)
            int totPausesOff = 0, totPausesOn = 0, needOff = 0, needOn = 0, stoodOff = 0, stoodOn = 0, stoodLook = 0, stoodLookDead = 0;
            bool allDrained = true;
            foreach (LpScene sc in LpScenes())
            {
                int pOff = 0, pOn = 0, nOff = 0, nOn = 0, sOff = 0, sOn = 0, thOff = 0, thOn = 0, sLook = 0;
                for (int seed = 1; seed <= 20; seed++)
                {
                    LpResult off = LpRun(sc, seed, false);
                    LpResult on = LpRun(sc, seed, true);
                    pOff += off.Pauses; nOff += off.Needless; sOff += off.StoodSteps; thOff += off.Through;
                    pOn += on.Pauses; nOn += on.Needless; sOn += on.StoodSteps; thOn += on.Through; sLook += on.StoodLook;
                    allDrained &= on.Drained && off.Drained;
                }
                Console.WriteLine($"  look-past scene '{sc.Name}': pauses at the line {pOff} -> {pOn}, needless (would have cleared) {nOff} -> {nOn}, stood in box (vehicle-steps) {sOff} -> {sOn} (of which entered by the look-past {sLook}), vehicles through {thOff} -> {thOn}");
                totPausesOff += pOff; totPausesOn += pOn; needOff += nOff; needOn += nOn; stoodOff += sOff; stoodOn += sOn;
                if (sc.HardStop) stoodLookDead += sLook; else stoodLook += sLook;
                // JR-T-027: the scenes' stop point is unseen here (the queue stops for no reason the scan reads): measured below
            }
            Console.WriteLine($"  look-past total: pauses {totPausesOff} -> {totPausesOn}, needless pauses {needOff} -> {needOn}, stood in box {stoodOff} -> {stoodOn}, of which by a vehicle the look-past let in {stoodLook} (physical braking) + {stoodLookDead} (queue stops dead, no braking distance: no game vehicle can do that)");
            Check(needOff > 0, "measure first: 1.0.1 pauses at the line although the car would have cleared (reproduced)");
            Check(needOn < needOff, $"look-past: fewer needless pauses ({needOff} -> {needOn})");
            // JR-T-027 (1.2.0): with the stop point UNSEEN, a queue that brakes for no visible reason after X could no longer stop
            // leaves X in the box (1.1.0's worst-case travel prevented that: 8 + 0). The owner accepts rare misjudgements; in the
            // game a queue stops at what the scan reads (a standing vehicle, a red light): LookPastPredictTests runs the same
            // scenes with the stop point seen. Here: measured, guarded against growth.
            // JR-T-028 (LookPastMinSpeed 5 m/s): measured 1086 / 610, pauses 11893, needless 1811; small headroom.
            // JR-T-029 (1.3.0): measured 986 / 706 (1.2.0: 1086 / 610): the dead-stop share grows (sight-end hold removed), physical braking falls
            // JR-T-040 (1.6.0 rulings, as above): measured 7863 / 1330 (1.5.0: 986 / 706); pauses 8955, needless 1049
            // JR-T-042 (1.6.0-cap): measured 1310 / 746; pauses 13248, needless 1392 (the cap holds cars behind a lorry / artic
            // until it leaves the room standing: more pauses than 1.5.0's 11938, fewer needless than its 1800)
            // JR-T-054 (1.6.4): the cap is gone (owner 25 Nov 2026: unseen exit is not a block; the rise in standing in a box is owner accepted): guard at the measured 1.6.4 level
            // JR-T-055 (1.6.5): measured 9938 / 1794 (1.6.4: 7226 / 1033), pauses 5032 (9177), needless 120 (1130): far fewer
            // pauses, more standing in a box. Guarded ~3% above the measure.
            // JR-T-056 (1.6.6): measured 10973 / 2004, pauses 5441, needless 250: WORSE than 1.6.5 (the two-update brake read lets
            // cars in one update later; the walking pace alone lowers it: ViewBlockerNumbersTests splits). Guarded ~3% above.
            // JR-T-057 (1.6.7): measured 7740 / 1000 (1.6.6: 10973 / 2004), pauses 9226 (5441), needless 821 (250): fewer let in,
            // MORE pauses and needless pauses (a car waits for the room to open physically). Guarded ~3% above.
            Check(stoodLook <= 8000 && stoodLookDead <= 1040, $"look-past, unseen stop point (worst case): standing by vehicles it let in stays at the measured 1.6.7 level ({stoodLook} <= 8000, dead stop {stoodLookDead} <= 1040; 1.6.6: 10973 / 2004; 1.6.5: 9938 / 1794; 1.6.4: 7226 / 1033; 1.6.0: 7863 / 1330; 1.6.0-cap 1350 / 800; 1.5.0: 986 / 706)");
            // JR-T-057 (1.6.7): pauses 9226, needless 821 sit under this 1.6.0-cap ceiling (kept: the owner's bound on pausing).
            Check(totPausesOn <= 13300 && needOn <= 1860, $"look-past, unseen stop point: pauses and needless pauses stay at the measured 1.6.0-cap level ({totPausesOn} <= 13300, {needOn} <= 1860; 1.2.0 guard was 12150)");
            Check(allDrained, "look-past scenes drain (no deadlock), on and off");

            // ---- job wiring (source)
            string root = RepoRoot();
            string wj = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string yb = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRYellowBox.cs"));
            string eg = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRExitGiveWay.cs"));
            string settings = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            string sw = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Systems", "CarDrivingSwitchSystem.cs"));
            Check(wj.Contains("scan.LookPast = freeNow && m_BoxLookPast && lookPast;") && wj.Contains("j.m_BoxLookPast = (mode & Stage2Mode.BoxLookPast) != 0;")
                && wj.Contains("if (hasEye) scan.LimitSight(read);") && wj.Contains("scan.FinishLookPast();")
                && wj.Contains("scan.SightLeft = hasEye ? float.MaxValue : frontToStart >= 0f ? RoomScan.SightPast(frontToStart, scan.SightMetres) : 0f;")
                && wj.Contains("hasEye = frontToStart >= 0f && (FrontTipEye(self, out eye) || Eye(self, ref laneObjects, ref curves, out eye));"),
                "job: the look-past runs only in box room tests with the setting on (one flag guards every new call)");
            // JR-T-022b: the sight radius is cut lane by lane only when the driver's position is known (hasEye, set only with the look-past)
            // JR-T-040: every size judged alike (no guaranteed travel); queued and past vehicles carry their footprints
            Check(wj.Contains("if (hasEye && curves.TryGetComponent(lane, out Curve boxCurve))") && wj.Contains("if (hasEye && !inBox) SightCut(ref scan, navCurve,")
                && wj.Contains("credit, who.Index, who.Version, stop, tiers, in vb, fwd);")
                && wj.Contains("lw.Index, lw.Version, SightTiers(e, lw, pr.m_Prefab, g, ref prefabCars, sight), in qb, qCredit, qv);")   /* JR-T-063: + its credit */
                && !wj.Contains("GuaranteedTravel")
                && wj.Contains("int tiers = SightTiers(e, who, pr.m_Prefab, g, ref prefabCars, sight);"),
                "job: sight radius per path lane from the driver's position; JR-T-061s: each part's size tier (Core VehicleTier from the prefab's SizeClass and size), for vehicles past and queued in the box");
            int guarded = 0, at = 0;
            while ((at = wj.IndexOf("if (scan.LookPast", at, StringComparison.Ordinal)) >= 0) { guarded++; at++; }
            Check(guarded == 7 && wj.Contains("if (scan.LookPastOn) scan.NoStopOnLane(sameBands[i].x, sameBands[i].y, fromDriving, 1f, length, 0f, RoomScan.ZoneBox);")
                && wj.Contains("int maxLanes = scan.LookPastOn ? MaxLookLanes : MaxRoomLanes;")
                && wj.Contains("if (!inBox && scan.LookPastOn) NoStopZones(") && wj.Contains("if (scan.LookPast && !m_SightEye && m_NodeLaneData.HasComponent(nav.m_Lane)) scan.LimitSight(read);"),
                $"job: seven guarded look-past branches (sight, finish, queued speed, past speed, probe, the next junction ends the look-past only without the driver's position, JR-T-029 boxes on the same lane) + no-stop zones and the longer path read only with the look-past ({guarded})");
            int sightCallers = 0; at = 0;
            string callers = yb + eg;
            while ((at = callers.IndexOf("freeNow: true", at, StringComparison.Ordinal)) >= 0) { sightCallers++; at++; }
            int withSight = 0; at = 0;
            while ((at = callers.IndexOf("frontToStart:", at, StringComparison.Ordinal)) >= 0) { withSight++; at++; }
            Check(sightCallers == 4 && withSight == 4, "every box room test (junction, band, turn spot, leaving into a band) tells the scan how far the car's front is from the box end (sight)");
            Check(settings.Contains("BoxLookPast = true;") && settings.Contains("\"Look past the car in front at a box\"") && settings.Contains("GetOptionDescLocaleID(nameof(JunctionRulesSettings.BoxLookPast))"),
                "setting default on, label and description");
            Check(sw.Contains("Mod.Settings.BoxLookPast"), "the switch system hands the setting over every step");
            Check((Stage2Mode.BoxBits(true, true, true, 8f, true) & Stage2Mode.BoxLookPast) != 0 && (Stage2Mode.BoxBits(true, true, true, 8f) & Stage2Mode.BoxLookPast) == 0
                && Stage2Mode.BoxBits(false, true, true, 8f, true) == 0 && (Stage2Mode.Stripped & Stage2Mode.BoxLookPast) != 0,
                "mode bit: set only with the box rule and the setting; stripped from the job's stage 2 mode");
            var gs = new GapRuleSwitch();
            gs.Step(JunctionGapRule.Stock, false, out int m1, boxObey: true, boxLookPast: true);
            string flip = gs.Step(JunctionGapRule.Stock, false, out int m2, boxObey: true, boxLookPast: false);
            Check(flip != null && flip.Contains("switched") && (m1 & Stage2Mode.BoxLookPast) != 0 && (m2 & Stage2Mode.BoxLookPast) == 0 && Stage2Mode.RuleName(m1).Contains("looking past the car in front"),
                "turning the setting on / off is logged as a rule switch");
            Check(Stage2Counters.BoxLookPastAdmitted == Stage2Counters.Count - 11 && Stage2Counters.Format(2, new long[Stage2Counters.Count], 0, 0, 2, 2, 2).Contains("let into a box by looking past the car in front")
                && Stage2Counters.Format(2, new long[Stage2Counters.Count], 0, 0, 2, 2, 3).Contains("let into a box by looking past the car in front"),
                "probe counter at the end, on the timing line (setting on / switched in the window)");
            // JR-T-022c (review finding 2): with the setting off the timing line is the 1.0.1 text
            Check(!Stage2Counters.Format(2, new long[Stage2Counters.Count], 0, 0, 2, 2, 1).Contains("looking past") && !Stage2Counters.Format(2, new long[Stage2Counters.Count], 0, 0, 2, 2).Contains("looking past"),
                "timing line: no look-past text with the setting off");
            string probe = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Systems", "NavTimingProbeSystems.cs"));
            Check(probe.Contains("m_LookPastMask |= (mode & Stage2Mode.BoxLookPast) != 0 ? 2 : 1;") && probe.Contains("m_BoxMask, m_ExitMask, m_LookPastMask);"),
                "the timing probe hands the look-past setting's mask to the timing line");
        }

        /// <summary>
        /// JR-T-022b truck snapshot: exit box 40-56 m, X (4.2 m car) 26 m before the exit; past the exit a vehicle of
        /// <paramref name="aheadLen"/> m (16.5 m artic = Large, blocks the view; 4.2 m car does not), its rear 2 m past the exit
        /// at <paramref name="aheadSpeed"/>; <paramref name="gap"/> m beyond its front a car at <paramref name="beyondSpeed"/>.
        /// Does X have room (look-past on / off), and who blocks?
        /// </summary>
        private static bool TruckRoom(bool lookPast, float aheadLen, float aheadSpeed, float beyondSpeed, float gap, out int blocker, bool twoElements = false, bool slowBrake = false)
        {
            var lane = new SimLane { Name = "truck", End = 1000f, JunctionEnd = 1000f, Painted = new List<(float a, float b)> { (40f, 56f) }, TwoElementArtics = twoElements };
            float aheadFront = 56f + 2f + aheadLen;
            var vs = new List<SimVehicle>
            {
                new SimVehicle { Id = 4, Front = aheadFront + gap + 4.2f, Length = 4.2f, Speed = beyondSpeed, VMax = beyondSpeed, Decel = 5f, Accel = 2.5f },
                new SimVehicle { Id = 3, Front = aheadFront, Length = aheadLen, Speed = aheadSpeed, VMax = aheadSpeed, Decel = aheadLen < 5f ? 5f : 3f, Accel = 1f },
                new SimVehicle { Id = 9, Front = 30f, Length = 4.2f, Speed = 8f, VMax = 8f, Decel = 5f, Accel = 2.5f },
            };
            // JR-T-055: slowBrake = the slow ones (under 5 m/s) slowed at their full deceleration over the last step (brake lights)
            // JR-T-056: over the last two steps (the two-update brake read)
            if (slowBrake) foreach (SimVehicle v in vs) if (v.Speed < 5f) { v.PrevSpeed = v.Speed + v.Decel * SimDt; v.PrevSpeed2 = v.PrevSpeed + v.Decel * SimDt; }
            return SimRoomBlocker(lane, vs, vs[2], 40f, 56f, lookPast, out blocker);
        }

        /// <summary>SimRoom (free now, JR-T-022 calls) also returning the blocker's id (0 = none).</summary>
        private static bool SimRoomBlocker(SimLane lane, List<SimVehicle> vs, SimVehicle me, float b0, float b1, bool lookPast, out int blocker)
        {
            // the same scan as SimRoom for a lane with no light and no further box: queued ahead first, then past by position
            RoomScan scan = RoomScan.Begin(me.Length, SimMargin);
            scan.WalkingPace = s_SimWalk;   // JR-T-056
            s_SimViewerLarge = me.Length >= 12f;   // JR-T-055 addendum
            SimViewer(ref scan, me);   // JR-T-061s
            scan.FreeNow = true;
            scan.LookPast = lookPast;
            if (scan.LookPast) scan.SightLeft = RoomScan.SightPast(b1 - me.Front, SimSightMetres);   // JR-T-088 step 5: measured at 100 m
            var past = new List<SimVehicle>();
            foreach (SimVehicle v in vs)
            {
                if (v == me || v.Front <= me.Front) continue;
                foreach (SimVehicle o in SimElements(lane, v))   // JR-T-022c: an artic as trailer + tractor on a two-element lane
                {
                    if (o.Front - o.Length < b1) { if (o.Speed < 0.5f) scan.BlockBy(o.Id, 1); else scan.AddQueuedSeen(o.Length, o.Front - o.Length - b1, SimStop(o), o.Id, 1, SimTiers(o), default); }
                    else past.Add(o);
                }
            }
            past.Sort((x, y) => x.Front.CompareTo(y.Front));
            foreach (SimVehicle o in past)
            {
                float credit = o.Speed > 0.01f ? o.Speed * o.Speed / (2f * 4f) + o.Speed * 0.5f : 0f;
                scan.AddSeen(o.Front - o.Length - b1, o.Length, credit, o.Id, 1, SimStop(o), SimTiers(o), default);   // JR-T-055
            }
            scan.FinishLookPast();
            blocker = scan.HasRoom ? 0 : scan.BlockerIndex;
            bool same = scan.HasRoom == SimRoom(lane, vs, me, b0, b1, 0, true, out _, lookPast);
            Check(same, "truck snapshot: the probe scan agrees with SimRoom");
            return scan.HasRoom;
        }

        /// <summary>
        /// JR-T-022b (owner sight rule): straight-line radius, large vehicles block the view but are judged themselves,
        /// ordinary cars never block, a queued large vehicle hides the road past the box, the radius on a turn.
        /// </summary>
        private static void BoxSightTests()
        {
            // ---- the game's "large" (SizeClass Large = 2)
            Check(RoomScan.BlocksView(2) && !RoomScan.BlocksView(0) && !RoomScan.BlocksView(1) && !RoomScan.BlocksView(3),
                "large = the game's SizeClass Large (lorries, buses, artics); Small cars, Medium vans and Undefined do not block the view");

            // ---- truck cases, decision snapshot (X 26 m before the exit; past it a vehicle 2 m past the exit, then a car beyond it)
            bool fastTruck = TruckRoom(true, 16.5f, 10f, 2.5f, 6f, out _);
            bool fastTruckOff = TruckRoom(false, 16.5f, 10f, 2.5f, 6f, out _);
            bool slowTruck = TruckRoom(true, 16.5f, 2.5f, 2.5f, 6f, out int bSlow, false, true);   // JR-T-055: braking (brake lights)
            bool crawlTruck = TruckRoom(true, 16.5f, 2.5f, 2.5f, 6f, out _);                       // JR-T-055: steady 2.5 m/s, not braking
            bool truckHidesFast = TruckRoom(true, 16.5f, 10f, 10f, 2f, out int bHide);
            bool carSeesFast = TruckRoom(true, 4.2f, 10f, 10f, 2f, out _);
            bool carSeesSlow = TruckRoom(true, 4.2f, 10f, 2.5f, 2f, out int bCar, false, true);
            Console.WriteLine($"  truck snapshot: fast artic, room behind the car beyond it free now: room {fastTruck} (off {fastTruckOff}); slow artic: {slowTruck} (blocker {bSlow}); "
                + $"fast artic, a fast car close beyond it (hidden: not read): {truckHidesFast} (blocker {bHide}); fast car instead, the same car beyond (seen, credited): {carSeesFast}; fast car, a slow car close beyond: {carSeesSlow} (blocker {bCar})");
            Check(fastTruck && !fastTruckOff, "truck: a fast artic just past the box is seen and credited with its own position + guaranteed travel -> X goes (off: held)");
            Check(!slowTruck && bSlow == 3 && crawlTruck, "truck (JR-T-055): a slow artic braking stops close on -> X waits, naming the artic; the same artic crawling without braking carries on (1.6.4: held below 18 km/h)");
            // JR-T-022d (owner ruling 1): the car close beyond the artic is not read at all; the artic's own credit (travel less the
            // large-vehicle margin) gives X its room behind the artic
            Check(truckHidesFast && bHide == 0 && carSeesFast, "view: the car beyond an artic is not read (neither for nor against): X goes on the artic's own credit; an ordinary car does not block the view (the car beyond it is seen and credited)");
            Check(!carSeesSlow && bCar == 4, "view: over an ordinary car X sees the slow car beyond it braking -> held by that car");

            // ---- truck cases, driven (the owner layout: X 22 m before the line, 2 cars in the box, then an artic and a car past the exit)
            OwnerOutcome tOn = OwnerCase(true, 8f, 10f, 0f, 0f, 4.2f, 56f, -1, 7f, 18f, 16.5f, 12f);
            OwnerOutcome tOff = OwnerCase(false, 8f, 10f, 0f, 0f, 4.2f, 56f, -1, 7f, 18f, 16.5f, 12f);
            OwnerOutcome tSlow = OwnerCase(true, 8f, 10f, 0f, 2.5f, 4.2f, 56f, -1, 7f, 18f, 16.5f, 12f);
            OwnerOutcome tSlowOff = OwnerCase(false, 8f, 10f, 0f, 2.5f, 4.2f, 56f, -1, 7f, 18f, 16.5f, 12f);
            Console.WriteLine($"  truck driven: fast artic past the exit: on min {tOn.MinSpeed:0.0} m/s (look-past {tOn.LookUsed}, stopped at line {tOn.StoppedAtLine}), off min {tOff.MinSpeed:0.0}; "
                + $"slow artic: on min {tSlow.MinSpeed:0.0} (off {tSlowOff.MinSpeed:0.0}), look-past {tSlow.LookUsed}, in box {tSlow.StoodInBox}");
            Check(tOn.LookUsed && tOn.Cleared && !tOn.StoodInBox && !tOn.StoppedAtLine && tOn.MinSpeed > tOff.MinSpeed,
                "truck driven: a fast artic past the box -> X goes on the look-past (less braking than off), never in the box");
            Check(!tSlow.StoodInBox && tSlow.Cleared && tSlow.MinSpeed >= tSlowOff.MinSpeed, "truck driven: a slow artic counts where it is (JR-T-027: the in-box cars queue at its back) -> never in the box, never worse than off");
            int tRuns = 0, tStood = 0, tLook = 0, tLine = 0;
            foreach (float len in new[] { 16.5f, 12f })
                foreach (float pr in new[] { 8f, 10f })
                    for (int k = 0; k < 8; k++)
                    {
                        OwnerOutcome d = OwnerCase(true, 8f, pr, 0f, 0f, 4.2f, 56f, k, 7f, 18f, len, 12f);
                        tRuns++;
                        if (d.StoodInBox) tStood++;
                        if (d.LookUsed) tLook++;
                        if (d.StoppedAtLine) tLine++;
                    }
            Console.WriteLine($"  truck driven, the artic / lorry past the exit brakes as hard as it can at each step 0-7 ({tRuns} runs): stopped at the line {tLine}, went on a look-past decision {tLook}, stood in the box {tStood}");
            Check(tStood == 0 && tLook > 0, "truck driven: the artic / lorry past the exit brakes hard after X decided -> X stops at the line while it can, never stands in the box");

            // ---- JR-T-040 (replaces JR-T-022f): a large vehicle queued ahead inside the box hides what lies behind it (path order
            // without the eye): those vehicles are not read
            RoomScan qb = RoomScan.Begin(4.2f, 1f);
            qb.FreeNow = true; qb.LookPast = true; qb.SightLeft = 40f;
            qb.AddQueued(12f, 8f, 5, 1, true);          // a lorry crossing the box ahead (occupied 13)
            qb.Add(14f, 4.2f, 10f, 7, 1, 8f);      // now 1; pred 7 >= 5.2 would be credited if it were seen
            qb.FinishLookPast();
            RoomScan qc = RoomScan.Begin(4.2f, 1f);
            qc.FreeNow = true; qc.LookPast = true; qc.SightLeft = 40f;
            qc.AddQueued(6.5f, 8f, 5, 1, false);        // a van ahead instead (occupied 7.5)
            qc.Add(8.5f, 4.2f, 10f, 7, 1, 8f);      // now 1, pred 7 >= 5.2: credited (seen over the van)
            qc.FinishLookPast();
            RoomScan qbOff = RoomScan.Begin(4.2f, 1f);
            qbOff.FreeNow = true;
            qbOff.AddQueued(12f, 8f, 5, 1, true);
            qbOff.Add(14f, 4.2f, 10f, 7, 1, 8f);
            Check(qb.HasRoom && qb.HiddenSeen == 1 && qb.OccluderIndex == 5 && !qbOff.HasRoom
                && qc.HasRoom && qc.AdmittedByLookPast && qc.HiddenSeen == 0,
                "JR-T-040 (022f removed; driver position unknown = path order): a lorry queued ahead in the box hides the car past it (not read: X goes, the lorry named as occluder; off: held); over a van the car is seen and credited");
            // ---- hidden beyond a large vehicle: skipped; a light beyond it is never hidden
            RoomScan hl = RoomScan.Begin(4.2f, 1f);
            hl.FreeNow = true; hl.LookPast = true; hl.SightLeft = 40f;
            hl.Add(2f, 16.5f, 20f, 3, 1, 10f, true);   // artic: now 2, pred 14 >= 5.2
            hl.Add(25f, 4.2f, 9f, 4, 1, 8f);             // a car beyond it moving away: hidden; free now 7.5 >= 5.2
            Check(hl.HasRoom && hl.HiddenSeen == 1 && hl.AdmittedByLookPast, "a car hidden beyond a fast artic: not read; X goes on the artic's own credit");
            RoomScan hh = RoomScan.Begin(4.2f, 1f);
            hh.FreeNow = true; hh.LookPast = true; hh.SightLeft = 40f;
            hh.Add(2f, 16.5f, 20f, 3, 1, 10f, true);
            hh.Add(21f, 4.2f, 9f, 4, 1, 8f);             // hidden, free now 3.5 < 5.2 (pred 8.5 would do if seen)
            Check(hh.HasRoom && hh.HiddenSeen == 1 && hh.AdmittedByLookPast, "JR-T-022d: a car hidden close beyond the artic is not read (not against either): X goes on the artic's own credit");
            hl.Add(30f, 0f, 0f, 0, 0);                       // a red light 30 m past the box: 30 - 23.7 = 6.3 >= 5.2
            Check(hl.HasRoom, "a red light beyond, room before it: still room");
            // ---- the radius on a turn: eye at (0, 0); the box's far end 30 m ahead at (0, 30); the path turns 90 degrees into a
            // road along +x. JR-T-029: straight-line 100 m reaches x = 95.4 there (path 95.4 m past the box end); 100 m along the path only 70 m.
            // straight Beziers: control points at thirds
            bool exitA = SightLine.FirstExit(0f, 0f, 0f, 10f, 0f, 20f, 0f, 30f, 0f, 0f, SimSightMetres, 0f, 1f, out float tA);
            bool exitB = SightLine.FirstExit(0f, 30f, 33.333f, 30f, 66.667f, 30f, 100f, 30f, 0f, 0f, SimSightMetres, 0f, 1f, out float tB);
            float cut = tB * 100f;
            Check(!exitA && exitB && Math.Abs(cut - 95.394f) < 0.05f, $"radius on a turn: the road turned into is seen up to 95.4 m past the corner (straight line 100 m), not 70 m along the path ({cut:0.00})");
            bool exitC = SightLine.FirstExit(0f, 30f, 33.333f, 30f, 66.667f, 30f, 100f, 30f, 0f, 0f, SimSightMetres, 1f, 0f, out float tC);
            Check(exitC && tC == 1f, "radius: a span starting outside the radius is cut at its start");
            // a curved lane: quarter circle of radius 30 around (30, 30) from (0, 30) to (30, 60) (k = 0.5523); the cut lies where |p| = 50
            float kk = 0.5523f * 30f;
            bool exitD = SightLine.FirstExit(0f, 30f, 0f, 30f + kk, 30f - kk, 60f, 30f, 60f, 0f, 0f, 50f, 0f, 1f, out float tD);
            Check(exitD && Math.Abs(Math.Sqrt(SightLine.Dist2(0f, 30f, 0f, 30f + kk, 30f - kk, 60f, 30f, 60f, 0f, 0f, tD)) - 50.0) < 0.05,
                "radius on a curved lane: the cut lies on the 50 m circle");
            Check(!SightLine.FirstExit(0f, 0f, 1f, 1f, 2f, 2f, 3f, 3f, 0f, 0f, 50f, 0f, 1f, out _), "radius: a lane wholly inside (control points inside) is seen whole");
            // the scan (JR-T-029): an artic X (17.5 m needed) behind one car queued in the box; past the box 14 cars moving away
            // (occupied 77 m) and a STANDING car whose rear is 80 m round the corner: packed at its back, X's room is 80 - 82.8 < 17.5
            RoomScan Turn(float sightCut, float standingRear)
            {
                RoomScan r = RoomScan.Begin(16.5f, 1f);
                r.FreeNow = true; r.LookPast = true; r.SightLeft = float.MaxValue;
                r.LimitSight(sightCut);
                r.AddQueued(4.2f, 8f, 3, 1);
                for (int i = 0; i < 14; i++) r.Add(8f + 5.3f * i, 4.2f, 30f, 20 + i, 1, 8f);
                r.Add(standingRear, 4.2f, 0f, 7, 1, 0f);
                r.FinishLookPast();
                return r;
            }
            RoomScan seen = Turn(cut, 80f), alongPath = Turn(RoomScan.SightPast(30f, SimSightMetres), 80f);
            Check(!seen.HasRoom && seen.BlockerIndex == 7 && alongPath.HasRoom && alongPath.BeyondSightSkipped == 3,
                "radius on a turn: the standing car 80 m round the corner is within 100 m straight line: seen, the packed queue holds X; 100 m along the path (70 m past the box) would not see it");
            RoomScan far = Turn(cut, 96f);
            Check(far.HasRoom && far.AdmittedByLookPast && far.BeyondSightSkipped == 1,
                "radius on a turn: a standing car beyond 100 m straight line (96 m round the corner > 95.4) is not seen: nothing slow within sight -> X goes");

            BoxArticTests();
        }

        /// <summary>
        /// JR-T-022c (review finding 1): the game reads an articulated vehicle as two lane objects, its trailer (first in path
        /// order when it drives away) and its tractor, both Large, both named by the controller. The trailer must not hide its
        /// own tractor: the whole artic is credited as ONE vehicle by its leading element (position + guaranteed travel), and
        /// vehicles beyond the whole artic stay hidden.
        /// </summary>
        private static void BoxArticTests()
        {
            // RoomScan: X 4.2 m + 1 m margin (needed 5.2). Trailer 12 m (rear 2 m past the box), tractor 5.5 m over its front by 1 m.
            RoomScan Artic(bool lookPast, bool split, float speed, float travel, float beyondRear = -1f, float beyondSpeed = 0f, float beyondTravel = 0f, float rear0 = 2f, bool brakes = false)
            {
                RoomScan r = RoomScan.Begin(4.2f, 1f);
                r.FreeNow = true; r.LookPast = lookPast; r.SightLeft = 40f;
                float credit = speed > 0f ? travel + 2f * speed * 0.25f : 0f;
                float stop = brakes ? StopPoint.Travel(speed, true, 3f, 13f) : StopPoint.Steady(speed);   // JR-T-055: braking 3 m/s2 (artic 13)
                if (split)
                {
                    r.AddSeen(rear0, 12f, credit, 3, 1, stop, true, default);           // trailer (named by its controller 3)
                    r.AddSeen(rear0 + 11f, 5.5f, credit, 3, 1, stop, true, default);    // tractor
                }
                else r.AddSeen(rear0, 16.5f, credit, 3, 1, stop, true, default);  // the same artic as one object
                if (beyondRear >= 0f) r.Add(beyondRear, 4.2f, beyondTravel + 2f * beyondSpeed * 0.25f, 4, 1, beyondSpeed);
                r.FinishLookPast();
                return r;
            }
            RoomScan fastSplit = Artic(true, true, 10f, 12f), fastWhole = Artic(true, false, 10f, 12f), fastOff = Artic(false, true, 10f, 12f);
            Check(fastSplit.HasRoom && fastSplit.AdmittedByLookPast && fastSplit.HiddenSeen == 0 && fastSplit.ElementsJoined == 1 && fastWhole.HasRoom && !fastOff.HasRoom,
                "artic as trailer + tractor: a fast artic is credited like one object (the trailer does not hide its own tractor); off: held");
            RoomScan slowSplit = Artic(true, true, 2.5f, 2f, brakes: true), slowWhole = Artic(true, false, 2.5f, 2f, brakes: true);
            Check(!slowSplit.HasRoom && slowSplit.BlockerIndex == 3 && !slowWhole.HasRoom, "artic as trailer + tractor: a slow artic braking stops close on (held, naming the artic; JR-T-055)");
            // whole artic: rear 2, front 18.5; occupied after it 17.5. A fast car beyond it (rear 21): now 3.5 < 5.2 (pred 8.5 if seen)
            RoomScan beyondSplit = Artic(true, true, 10f, 12f, 21f, 8f, 5f), beyondWhole = Artic(true, false, 10f, 12f, 21f, 8f, 5f);
            Check(beyondSplit.HasRoom && beyondSplit.HiddenSeen == 1 && beyondWhole.HasRoom && beyondWhole.HiddenSeen == 1,
                "artic as trailer + tractor: a car beyond the whole artic is not read (JR-T-022d): X goes on the artic's own credit, as with the one-object artic");
            RoomScan roomSplit = Artic(true, true, 10f, 12f, 23f, 8f, 5f), roomWhole = Artic(true, false, 10f, 12f, 23f, 8f, 5f);
            Check(roomSplit.HasRoom && roomWhole.HasRoom && roomSplit.Reach == roomWhole.Reach && roomSplit.Done(30f) == roomWhole.Done(30f),
                "artic as trailer + tractor: room free now behind the car beyond it -> X goes; the two elements occupy what the one object does");
            // a different vehicle with the same length pattern is not joined; a hidden vehicle is never the hider's own element only
            RoomScan two = RoomScan.Begin(4.2f, 1f);
            two.FreeNow = true; two.LookPast = true; two.SightLeft = 40f;
            two.Add(2f, 12f, 20f, 3, 1, 10f, true);
            two.Add(15f, 5.5f, 20f, 5, 1, 10f, true);   // another lorry, 1 m gap: hidden (now 15 - 13 = 2 < 5.2)
            two.FinishLookPast();
            Check(two.HasRoom && two.ElementsJoined == 0 && two.HiddenSeen == 1, "a different large vehicle right beyond a lorry is not taken as its tractor: hidden (not read)");
            // an artic whose trailer is still crossing the box ahead of X and whose tractor is past it: the tractor is not hidden by its own trailer
            RoomScan straddle = RoomScan.Begin(4.2f, 1f);
            straddle.FreeNow = true; straddle.LookPast = true; straddle.SightLeft = 40f;
            straddle.AddQueued(12f, 10f, 3, 1, true);           // occupied 13
            straddle.Add(11f, 5.5f, 20f, 3, 1, 10f, true); // now -2, pred 10 >= 5.2
            straddle.FinishLookPast();
            Check(straddle.HasRoom && straddle.AdmittedByLookPast && straddle.HiddenSeen == 0,
                "JR-T-040 (022f removed): an artic straddling the box: its trailer queued in the box does not hide its own tractor, which carries on (look-past)");
            // setting off: the same calls give 1.0.1 exactly (no join, no hiding)
            RoomScan o1 = RoomScan.Begin(4.2f, 1f), o2 = RoomScan.Begin(4.2f, 1f);
            o1.FreeNow = o2.FreeNow = true;
            o1.Add(2f, 12f, 20f, 3, 1); o1.Add(13f, 5.5f, 20f, 3, 1);
            o2.Add(2f, 12f, 20f, 3, 1, 10f, true); o2.Add(13f, 5.5f, 20f, 3, 1, 10f, true); o2.FinishLookPast();
            Check(o1.HasRoom == o2.HasRoom && o1.BlockerIndex == o2.BlockerIndex && o1.Reach == o2.Reach && o1.Obstacles == o2.Obstacles && o2.ElementsJoined == 0,
                "setting off: an artic's two elements give the 1.0.1 scan exactly");

            // ON never refuses what OFF allows, with artics read as two elements (random scans)
            var ra = new Random(2231);
            int superViol = 0, joinedRuns = 0;
            for (int i = 0; i < 20000; i++)
            {
                RoomScan off = RoomScan.Begin(4.2f + (float)ra.NextDouble() * 12f, 1f);
                off.FreeNow = true;
                RoomScan on = off;
                on.LookPast = true; on.SightLeft = 20f + (float)ra.NextDouble() * 40f;
                float pos = (float)ra.NextDouble() * 6f - 2f;
                // JR-T-055: a third visibly braking (they can only stop further on than where they are now)
                float PastStop(float sp) => ra.Next(3) == 0 ? StopPoint.Travel(sp, true, 1f + (float)ra.NextDouble() * 14f, 15f) : StopPoint.Steady(sp);
                int ops = ra.Next(1, 6);
                for (int k = 0; k < ops; k++)
                {
                    float sp = (float)ra.NextDouble() * 12f, tr = (float)ra.NextDouble() * 15f, cr = tr + 2f * sp * 0.25f;
                    bool large = ra.Next(2) == 0;
                    int id = 10 + k;
                    if (ra.Next(3) == 0)
                    {
                        // an artic: trailer then tractor (coupled, overlap 0-1.5 m), the same name
                        float tl = 8f + (float)ra.NextDouble() * 6f, cl = 4f + (float)ra.NextDouble() * 3f, ov = (float)ra.NextDouble() * 1.5f;
                        float ast = PastStop(sp);
                        off.Add(pos, tl, cr, id, 1); off.Add(pos + tl - ov, cl, cr, id, 1);
                        on.AddSeen(pos, tl, cr, id, 1, ast, true, default); on.AddSeen(pos + tl - ov, cl, cr, id, 1, ast, true, default);
                        pos += tl - ov + cl + (float)ra.NextDouble() * 8f;
                    }
                    else
                    {
                        float l = 4f + (float)ra.NextDouble() * 12f;
                        off.Add(pos, l, cr, id, 1); on.AddSeen(pos, l, cr, id, 1, PastStop(sp), large, default);
                        pos += l + (float)ra.NextDouble() * 8f;
                    }
                }
                on.FinishLookPast();
                if (off.HasRoom && !on.HasRoom) superViol++;
                if (on.ElementsJoined > 0) joinedRuns++;
            }
            Check(superViol == 0 && joinedRuns > 500, $"look-past with artics as two elements admits a superset of the setting off (20000 random scans, {joinedRuns} with a joined artic, {superViol} refusals)");

            // JR-T-022f (owner call B): ON never refuses what OFF allows, with vehicles queued ahead before / inside the box (large
            // ones among them), large vehicles and artics past it, further zebras (ExtendPast) and sight cuts; a queued vehicle
            // now and then read after the first vehicle past the box (robustness). A queued large vehicle = 1.0.1 verdict exactly.
            var rq = new Random(2232);
            int qViol = 0, qLargeRuns = 0, qLargeDiff = 0, qLookRuns = 0, qSlowHolds = 0, qSlowOther = 0;
            for (int i = 0; i < 40000; i++)
            {
                RoomScan off = RoomScan.Begin(4.2f + (float)rq.NextDouble() * 12f, 1f);
                off.FreeNow = true;
                RoomScan on = off;
                on.LookPast = true; on.SightLeft = 20f + (float)rq.NextDouble() * 40f;
                bool queuedLarge = false, late = false, slowQueued = false;
                void Queue(int id)
                {
                    float ql = 4f + (float)rq.NextDouble() * 14f, qs = (float)rq.NextDouble() * 12f;
                    bool ql2 = rq.Next(3) == 0;
                    queuedLarge |= ql2;
                    // JR-T-055: a third of them visibly braking (observed 1-15 m/s2, car braking 15) or standing (speed under 0.6 m/s)
                    float qstop = rq.Next(3) == 0 ? StopPoint.Travel(qs, true, 1f + (float)rq.NextDouble() * 14f, 15f) : StopPoint.Steady(qs < 0.6f ? 0f : qs);
                    slowQueued |= qstop < StopPoint.CarriesOn;
                    off.AddQueued(ql); on.AddQueuedSeen(ql, -(float)rq.NextDouble() * ql, qstop, id, 1, ql2, default);
                }
                // JR-T-055: past the box too, a third visibly braking (they can only stop further on than where they are now)
                float PastStop(float sp) => rq.Next(3) == 0 ? StopPoint.Travel(sp, true, 1f + (float)rq.NextDouble() * 14f, 15f) : StopPoint.Steady(sp);
                int nq = rq.Next(0, 3);
                for (int k = 0; k < nq; k++) Queue(30 + k);
                float pos = (float)rq.NextDouble() * 30f - 2f;
                int ops = rq.Next(1, 6);
                for (int k = 0; k < ops; k++)
                {
                    float sp = (float)rq.NextDouble() * 12f, tr = (float)rq.NextDouble() * 15f, cr = tr + 2f * sp * 0.25f;
                    bool large = rq.Next(2) == 0;
                    int id = 10 + k;
                    int kind = rq.Next(8);
                    if (kind == 0)
                    {
                        float tl = 8f + (float)rq.NextDouble() * 6f, cl = 4f + (float)rq.NextDouble() * 3f, ov = (float)rq.NextDouble() * 1.5f;
                        float ast = PastStop(sp);
                        off.Add(pos, tl, cr, id, 1); off.Add(pos + tl - ov, cl, cr, id, 1);
                        on.AddSeen(pos, tl, cr, id, 1, ast, true, default); on.AddSeen(pos + tl - ov, cl, cr, id, 1, ast, true, default);
                        pos += tl - ov + cl + (float)rq.NextDouble() * 8f;
                    }
                    else if (kind == 1) { float ze = (float)rq.NextDouble() * 10f; off.ExtendPast(ze); on.ExtendPast(ze); }
                    else if (kind == 2) { float at = (float)rq.NextDouble() * 50f; off.LimitSight(at); on.LimitSight(at); }
                    else if (kind == 3 && k == 1) { late = true; Queue(40 + k); }
                    else
                    {
                        float l = 4f + (float)rq.NextDouble() * 12f;
                        off.Add(pos, l, cr, id, 1); on.AddSeen(pos, l, cr, id, 1, PastStop(sp), large, default);
                        pos += l + (float)rq.NextDouble() * 8f;
                    }
                }
                on.FinishLookPast();
                // JR-T-054 (1.6.4) / JR-T-055 (1.6.5): a vehicle the car follows through the box that stops in it (standing or
                // braking: its predicted stop point) holds the car; the free-now room let it in: the one place ON refuses more
                if (off.HasRoom && !on.HasRoom)
                {
                    if (!slowQueued) qViol++;
                    else if (on.Refusal == (byte)LookPastRefusal.FollowedStops) qSlowHolds++;
                    else qSlowOther++;
                }
                if (on.AdmittedByLookPast) qLookRuns++;
                if (queuedLarge) qLargeRuns++;
                if (late) qLargeDiff += 0;   // JR-T-040: a queued large vehicle no longer switches the look-past off (it hides what is behind it)
            }
            Check(qViol == 0 && qLargeRuns > 5000 && qLookRuns > 1000,
                $"JR-T-040: look-past with queued vehicles (large ones hide what follows them, path order without the eye) admits a superset of the setting off (40000 random scans, {qLargeRuns} with a queued large vehicle, {qLookRuns} admitted by the look-past, {qViol} refusals without a stopping queued vehicle)");
            Check(qSlowHolds > 0 && qSlowOther == 0,
                $"JR-T-055: the extra refusals all come from a vehicle the car follows through the box that stops in it (followed_vehicle_stops: {qSlowHolds}, other {qSlowOther})");

            // ---- the sim's truck snapshot with the artic read as two elements: as the one-object artic
            bool fastTruck2 = TruckRoom(true, 16.5f, 10f, 2.5f, 6f, out _, true);
            bool fastTruck2Off = TruckRoom(false, 16.5f, 10f, 2.5f, 6f, out _, true);
            bool slowTruck2 = TruckRoom(true, 16.5f, 2.5f, 2.5f, 6f, out int bSlow2, true, true);
            bool hides2 = TruckRoom(true, 16.5f, 10f, 10f, 2f, out int bHide2, true);
            Console.WriteLine($"  truck snapshot, artic as trailer + tractor: fast {fastTruck2} (off {fastTruck2Off}); slow {slowTruck2} (blocker {bSlow2}); fast car close beyond {hides2} (blocker {bHide2})");
            Check(fastTruck2 && !fastTruck2Off && !slowTruck2 && bSlow2 == 3 && hides2 && bHide2 == 0,
                "truck snapshot, artic as trailer + tractor: fast -> credited (off: held); slow and braking -> held; the car close beyond it -> not read");

            // ---- driven, artic as two elements: as the one-object artic
            OwnerOutcome aOn = OwnerCase(true, 8f, 10f, 0f, 0f, 4.2f, 56f, -1, 7f, 18f, 16.5f, 12f, true);
            OwnerOutcome aOff = OwnerCase(false, 8f, 10f, 0f, 0f, 4.2f, 56f, -1, 7f, 18f, 16.5f, 12f, true);
            OwnerOutcome aSlow = OwnerCase(true, 8f, 10f, 0f, 2.5f, 4.2f, 56f, -1, 7f, 18f, 16.5f, 12f, true);
            OwnerOutcome aSlowOff = OwnerCase(false, 8f, 10f, 0f, 2.5f, 4.2f, 56f, -1, 7f, 18f, 16.5f, 12f, true);
            int aRuns = 0, aStood = 0, aLook = 0;
            foreach (float pr in new[] { 8f, 10f })
                for (int k = 0; k < 8; k++)
                {
                    OwnerOutcome d = OwnerCase(true, 8f, pr, 0f, 0f, 4.2f, 56f, k, 7f, 18f, 16.5f, 12f, true);
                    aRuns++;
                    if (d.StoodInBox) aStood++;
                    if (d.LookUsed) aLook++;
                }
            Console.WriteLine($"  truck driven, artic as trailer + tractor: fast on min {aOn.MinSpeed:0.0} m/s (look-past {aOn.LookUsed}), off min {aOff.MinSpeed:0.0}; slow on min {aSlow.MinSpeed:0.0} (off {aSlowOff.MinSpeed:0.0}); brakes hard at step 0-7 ({aRuns} runs): look-past {aLook}, stood in box {aStood}");
            Check(aOn.LookUsed && aOn.Cleared && !aOn.StoodInBox && aOn.MinSpeed > aOff.MinSpeed, "truck driven, artic as trailer + tractor: a fast artic -> X goes on the look-past, never in the box");
            Check(!aSlow.StoodInBox && aSlow.MinSpeed >= aSlowOff.MinSpeed, "truck driven, artic as trailer + tractor: a slow artic -> never in the box, never worse than off");
            Check(aStood == 0 && aLook > 0, "truck driven, artic as trailer + tractor, braking hard after X decided: never in the box");

            BoxSightOwnerRulingTests();
        }
    }
}
