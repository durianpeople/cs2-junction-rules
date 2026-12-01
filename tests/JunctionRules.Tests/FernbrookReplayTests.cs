using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-027: the Fernbrook box (node 49960, northbound left lane) replayed offline from the JR-T-026 track log
    /// (data/fernbrook_northbound.tsv: every vehicle on the lane within reach, per poll of about 0.26 s). For every poll and
    /// every car that can still stop at the stop line, the box room test is run with the same Core calls as the job
    /// (Stage2/JRWholeJunction.cs HasRoomPast: AheadFirst / in-box vehicles RoomScan.AddQueued, vehicles past the box
    /// RoomScan.Add with speed and guaranteed travel, the 50 m sight radius from the driver, FinishLookPast).
    ///
    /// Frame (JR-T-026 analysis): s = metres along northbound from the box centre; stop line (front bumper) at -9.7, box line
    /// -7, north mouth (the window start) +8.6. Braking as measured (15.5 m/s2, time step 4/15 s).
    ///
    /// Metrics, per pass of a car through the box:
    /// - HELD: at some poll it could still stop at the line and the room test said no room (a line hold binds);
    /// - NEEDLESS: held, and ignoring the hold from its first held poll it would have cleared the box without standing in it
    ///   (counterfactual: the car keeps its speed, never closer than 1 m behind the vehicles ahead, which move as logged;
    ///   they never react to a car behind them);
    /// - MISJUDGED: at its last poll able to stop the room test let it go, and the same counterfactual has it standing in the
    ///   box (the risk of any look-ahead).
    /// </summary>
    internal static partial class Program
    {
        private const float FbExit = 8.6f, FbStopLine = -9.7f, FbBoxLine = -7f, FbBraking = 15.5f, FbStep = 4f / 15f, FbFrameSeconds = 0.26f / 19f, FbPollSeconds = 0.26f;

        private struct FbVehicle
        {
            public int Id;
            public float S, Speed, Length;
            public bool Large;
            /// <summary>JR-T-055: its logged speed at the poll before (NaN = first sight) and the seconds since that poll.</summary>
            public float PrevSpeed, PrevDt;
            /// <summary>JR-T-056: its logged speed two polls before (NaN = none) and the seconds between those two earlier polls.</summary>
            public float PrevSpeed2, PrevDt2;
        }

        /// <summary>JR-T-055: the prefab braking rate (CarData.m_Braking) of the logged class: bus 12, van 13, car 15.</summary>
        private static float FbPrefabBraking(in FbVehicle v) => v.Large ? 12f : v.Length > 5f ? 13f : 15f;

        /// <summary>JR-T-055: the logged vehicle's stop travel from its last two logged polls (brake lights by the game's test over that step).</summary>
        private static float FbStopTravel(in FbVehicle v)
            => SimSplitStop(v.Speed, SimHistoryStop(v.Speed, v.PrevSpeed, v.PrevSpeed2, v.PrevDt, v.PrevDt2, FbPrefabBraking(v)));   // JR-T-056: two-update read + walking pace

        private sealed class FbFrame
        {
            public int Frame;
            public List<FbVehicle> Vs = new List<FbVehicle>();
        }

        private static List<FbFrame> FbLoad()
        {
            string path = Path.Combine(RepoRoot(), "tests", "JunctionRules.Tests", "data", "fernbrook_northbound.tsv");
            var frames = new List<FbFrame>();
            FbFrame cur = null;
            var last = new Dictionary<int, (int frame, float speed)>();
            var last2 = new Dictionary<int, (int frame, float speed)>();   // JR-T-056: the poll before that
            foreach (string line in File.ReadLines(path))
            {
                if (line.Length == 0 || line[0] == '#') continue;
                string[] p = line.Split('\t');
                int frame = int.Parse(p[0], CultureInfo.InvariantCulture);
                if (cur == null || cur.Frame != frame) { cur = new FbFrame { Frame = frame }; frames.Add(cur); }
                char k = p[4][0];
                int id = int.Parse(p[1], CultureInfo.InvariantCulture);
                float speed = float.Parse(p[3], CultureInfo.InvariantCulture);
                bool had = last.TryGetValue(id, out var lp) && lp.frame < frame;
                bool had2 = had && last2.TryGetValue(id, out var lp2) && lp2.frame < lp.frame;
                (int frame, float speed) q2 = had2 ? last2[id] : default;
                cur.Vs.Add(new FbVehicle
                {
                    Id = id, S = float.Parse(p[2], CultureInfo.InvariantCulture),
                    Speed = speed, Length = k == 'L' ? 12f : k == 'v' ? 6.5f : 4.5f, Large = k == 'L',
                    PrevSpeed = had ? lp.speed : float.NaN, PrevDt = had ? (frame - lp.frame) * FbFrameSeconds : 0f,
                    PrevSpeed2 = had2 ? q2.speed : float.NaN, PrevDt2 = had2 ? (lp.frame - q2.frame) * FbFrameSeconds : 0f,
                });
                if (had) last2[id] = lp;
                last[id] = (frame, speed);
            }
            return frames;
        }

        /// <summary>The game's braking distance (VehicleUtils.GetBrakingDistance shape: v^2 / 2b + v * t).</summary>
        private static float FbBrakingDistance(float v) => v > 0.001f ? v * v / (2f * FbBraking) + v * FbStep : 0f;


        /// <summary>JR-T-040: blocks the view under the sim's blocker setting (<see cref="s_SimBlockers"/>).</summary>
        /// JR-T-055 addendum: a large deciding vehicle (<see cref="s_SimViewerLarge"/>) is view-blocked by large vehicles only.
        private static bool FbBlocks(in FbVehicle v) => (s_SimBlockers == 1 && !s_SimViewerLarge) || (s_SimBlockers != 2 && v.Large);

        /// <summary>JR-T-061s: a logged vehicle's size tier (bus / lorry 3, van over 5 m 2, car 1).</summary>
        private static byte FbTier(in FbVehicle v) => v.Large ? VehicleTier.Large : v.Length > 5f ? VehicleTier.Van : VehicleTier.Car;

        /// <summary>JR-T-061s: the tiers the replay passes (<see cref="s_SimTierRule"/> false = the 1.6.9 flag).</summary>
        private static int FbTiers(in FbVehicle v)
            => !s_SimTierRule ? VehicleTier.Tiers(FbBlocks(v)) : VehicleTier.Pack(s_SimBlockers == 2 ? VehicleTier.TwoWheeler : FbTier(v), FbTier(v));

        /// <summary>The job's box room test for car <paramref name="x"/> in this poll (look-past on / off).</summary>
        private static bool FbRoom(FbFrame f, in FbVehicle x, bool lookPast, out RoomScan scan) => FbRoom(f, x, lookPast, out scan, null);

        /// <summary>
        /// JR-T-057: as above with the deciding cars' proved-blocked memory (<paramref name="mem"/>: car -> remembered vehicle and
        /// the poll frame it was last set; null = no memory). Box = the node from its line (FbBoxLine) to the exit (FbExit).
        /// </summary>
        private static bool FbRoom(FbFrame f, in FbVehicle x, bool lookPast, out RoomScan scan, Dictionary<int, (int id, int frame)> mem)
        {
            scan = RoomScan.Begin(x.Length, RoomScan.DefaultMargin);
            scan.WalkingPace = s_SimWalk;   // JR-T-056
            s_SimViewerLarge = x.Large;   // JR-T-055 addendum
            if (s_SimTierRule) { scan.AllVehiclesBlock = s_SimBlockers == 1; scan.Sight.SetViewerTier(FbTier(x)); }   // JR-T-061s
            scan.FreeNow = true;
            scan.LookPast = lookPast;
            if (scan.LookPast) scan.SightLeft = x.S + SimSightMetres - FbExit;   // JR-T-088 step 5: measured at 100 m;   // straight road: the radius from the driver's point
            bool useMem = mem != null && s_SimProved && scan.LookPastOn;
            if (useMem)
            {
                scan.BoxStart = FbBoxLine - FbExit;
                if (mem.TryGetValue(x.Id, out var m) && m.id != 0 && (f.Frame - m.frame) * FbFrameSeconds <= ProvedBlocked.ExpirySeconds && f.Vs.Exists(v => v.Id == m.id))
                    scan.SetProved(m.id, 1);
            }
            var ahead = new List<FbVehicle>();
            foreach (FbVehicle v in f.Vs) if (v.Id != x.Id && v.S > x.S) ahead.Add(v);
            ahead.Sort((a, b) => a.S.CompareTo(b.S));
            var past = new List<FbVehicle>();
            foreach (FbVehicle v in ahead)
            {
                // the game lists a vehicle on the lane its front is on: front still in the node = in the box (queued), front on
                // the exit road = past the box, judged by its rear (which may still be in the box: negative room)
                if (v.S + 0.5f * v.Length < FbExit)
                {
                    // AheadFirst / in the box: a standing one blocks (named); a moving one takes exit room first
                    if (v.Speed < 0.5f) scan.BlockByQueued(v.Id, 1, v.S - 0.5f * v.Length - FbExit, v.Length);   // JR-T-057: in the box = evidence
                    else scan.AddQueuedSeen(v.Length, v.S - 0.5f * v.Length - FbExit, FbStopTravel(v), v.Id, 1, FbTiers(v), default);   // JR-T-055
                }
                else past.Add(v);
            }
            foreach (FbVehicle v in past)
            {
                float credit = FbBrakingDistance(v.Speed);
                scan.AddSeen(v.S - 0.5f * v.Length - FbExit, v.Length, credit, v.Id, 1, FbStopTravel(v), FbTiers(v), default);   // JR-T-055
            }
            scan.FinishLookPast();
            if (useMem)
            {
                if (scan.ProvedOutcome == ProvedBlocked.Set) mem[x.Id] = (scan.EvidenceIndex, f.Frame);
                else if (scan.ProvedOutcome == ProvedBlocked.Clear) mem.Remove(x.Id);
                if (scan.ProvedHeld) s_SimProvedHeld++;
            }
            return scan.HasRoom;
        }

        /// <summary>
        /// Counterfactual from poll <paramref name="from"/>: car <paramref name="id"/> keeps its speed (never closer than 1 m
        /// behind the vehicles that were ahead of it, which move by their logged speeds). True = its rear passes the box exit
        /// without it standing still with its front past the box line.
        /// </summary>
        private static bool FbWouldClear(List<FbFrame> frames, int from, int id) => FbCounterfactual(frames, from, id) == 1;

        /// <summary>1 = clears, 2 = stands with its front past the box line (in the box), 0 = stops before the box (a light, a queue).</summary>
        private static int FbCounterfactual(List<FbFrame> frames, int from, int id)
        {
            bool[] red = FbRed(frames);
            FbVehicle x = default;
            bool found = false;
            foreach (FbVehicle v in frames[from].Vs) if (v.Id == id) { x = v; found = true; }
            if (!found) return 0;
            var pos = new Dictionary<int, float>();
            var len = new Dictionary<int, float>();
            var spd = new Dictionary<int, float>();
            foreach (FbVehicle v in frames[from].Vs)
                if (v.Id != id && v.S > x.S) { pos[v.Id] = v.S; len[v.Id] = v.Length; spd[v.Id] = v.Speed; }
            float s = x.S, speed = Math.Max(x.Speed, 1f);
            for (int i = from; i + 1 < frames.Count && i < from + 400; i++)
            {
                float dt = (frames[i + 1].Frame - frames[i].Frame) * FbFrameSeconds;
                foreach (FbVehicle v in frames[i].Vs) if (spd.ContainsKey(v.Id)) spd[v.Id] = v.Speed;
                var keys = new List<int>(pos.Keys);
                foreach (int k in keys) pos[k] += spd[k] * dt;
                float limit = float.MaxValue;
                foreach (int k in keys) limit = Math.Min(limit, pos[k] - 0.5f * len[k] - 1f - 0.5f * x.Length);
                float next = Math.Min(s + speed * dt, limit);
                if (next < s) next = s;
                // the light is red (or amber) when the car would cross the stop line: it would have stopped anyway
                if (red[i + 1] && s + 0.5f * x.Length <= FbStopLine && next + 0.5f * x.Length > FbStopLine) return 0;
                bool stands = (next - s) < 0.5f * dt;
                s = next;
                if (s - 0.5f * x.Length > FbExit) return 1;
                if (stands && s + 0.5f * x.Length > FbBoxLine) return 2;
                if (stands) return 0;   // stopped before the box: did not clear without stopping
            }
            return 0;
        }

        private static bool[] s_FbRed;

        /// <summary>
        /// Polls with the northbound light not green (the log has no signal states): a vehicle stands with its front at the
        /// stop line (the first car at red), and the 3 s before (amber, and the first car braking to the line).
        /// </summary>
        private static bool[] FbRed(List<FbFrame> frames)
        {
            if (s_FbRed != null && s_FbRed.Length == frames.Count) return s_FbRed;
            var red = new bool[frames.Count];
            for (int i = 0; i < frames.Count; i++)
                foreach (FbVehicle v in frames[i].Vs)
                {
                    float front = v.S + 0.5f * v.Length;
                    if (v.Speed < 0.5f && front > FbStopLine - 3f && front < FbStopLine + 0.5f)
                    {
                        for (int j = i; j >= 0 && frames[i].Frame - frames[j].Frame <= 3f / FbFrameSeconds; j--) red[j] = true;
                        break;
                    }
                }
            return s_FbRed = red;
        }

        private struct FbTally
        {
            public int Passes, Held, Needless, Misjudged;
            public HashSet<int> HeldIds, NeedlessIds, MisjudgedIds;
        }

        private static readonly int s_FbDebug = int.TryParse(Environment.GetEnvironmentVariable("JR_FB_DEBUG"), out int fbd) ? fbd : 0;

        private static FbTally FbReplay(List<FbFrame> frames, bool lookPast)
        {
            var t = new FbTally { HeldIds = new HashSet<int>(), NeedlessIds = new HashSet<int>(), MisjudgedIds = new HashSet<int>() };
            var firstHeld = new Dictionary<int, int>();
            var lastCanStop = new Dictionary<int, (int frame, bool room)>();
            var seenBefore = new HashSet<int>();
            var crossed = new HashSet<int>();
            var mem = new Dictionary<int, (int id, int frame)>();   // JR-T-057: each car's proved-blocked memory
            for (int i = 0; i < frames.Count; i++)
            {
                foreach (FbVehicle x in frames[i].Vs)
                {
                    float front = x.S + 0.5f * x.Length;
                    float d = FbStopLine - front;
                    if (d > 0f && d < 60f) seenBefore.Add(x.Id);
                    if (front - 0.5f * x.Length > FbExit && seenBefore.Contains(x.Id)) crossed.Add(x.Id);
                    if (!(d > 0f) || d > 60f) continue;
                    // the box decision is taken where the car's look-ahead reaches the line (its braking distance): a hold binds
                    // (brakes the car) only from the poll before its last chance to stop
                    float bd = FbBrakingDistance(x.Speed);
                    bool canStop = bd <= d;
                    if (!canStop || bd + x.Speed * FbPollSeconds < d) continue;
                    bool room = FbRoom(frames[i], x, lookPast, out RoomScan sc, mem);
                    if (s_FbDebug == x.Id)
                        Console.WriteLine($"      dbg {(lookPast ? "on " : "off")} poll {frames[i].Frame} s {x.S:0.0} v {x.Speed:0.0} d {d:0.0} room {room} blocker {sc.BlockerIndex} refusal {sc.Refusal} minNow {sc.MinRoomNow:0.0} needed {sc.Needed:0.0} red {FbRed(frames)[i]}");
                    lastCanStop[x.Id] = (i, room);
                    if (!room && !firstHeld.ContainsKey(x.Id)) firstHeld[x.Id] = i;
                }
            }
            foreach (int id in crossed)
            {
                t.Passes++;
                if (firstHeld.TryGetValue(id, out int fh))
                {
                    t.Held++; t.HeldIds.Add(id);
                    if (FbWouldClear(frames, fh, id)) { t.Needless++; t.NeedlessIds.Add(id); }
                }
                if (lastCanStop.TryGetValue(id, out var lc) && lc.room && FbCounterfactual(frames, lc.frame, id) == 2) { t.Misjudged++; t.MisjudgedIds.Add(id); }
            }
            return t;
        }

        private static void FernbrookReplayTests()
        {
            List<FbFrame> frames = FbLoad();
            Check(frames.Count > 400, $"Fernbrook log loaded ({frames.Count} polls)");
            FbTally off = FbReplay(frames, false), on = FbReplay(frames, true);
            string Ids(HashSet<int> s) { var l = new List<int>(s); l.Sort(); return string.Join(",", l); }
            Console.WriteLine($"  Fernbrook replay ({on.Passes} northbound passes): held at the line off {off.Held} / look-past {on.Held}; "
                + $"needless (would have cleared) off {off.Needless} / look-past {on.Needless}; let go then would stand in the box off {off.Misjudged} / look-past {on.Misjudged}");
            Console.WriteLine($"    look-past held: {Ids(on.HeldIds)}; needless: {Ids(on.NeedlessIds)}; misjudged: {Ids(on.MisjudgedIds)}");
            Console.WriteLine($"    off needless: {Ids(off.NeedlessIds)}; off misjudged: {Ids(off.MisjudgedIds)}");
            foreach (int id in new[] { 878675, 878858, 878489, 878522, 878444, 878447 })
                Console.WriteLine($"    case {id}: look-past held {on.HeldIds.Contains(id)} (needless {on.NeedlessIds.Contains(id)}), off held {off.HeldIds.Contains(id)}");
            // Before (1.1.0 look-past, worst-case guaranteed travel; the same replay at the commit before JR-T-027's Core change):
            // held 22, needless 19, misjudged 0; 878675 / 878858 / 878447 held, 878522 / 878444 not (878489: no poll in its
            // last-chance window in this log). Off (1.0.1): held 26, needless 23, misjudged 0.
            Check(off.Held == 26 && off.Needless == 23 && off.Misjudged == 0, "Fernbrook replay, off: the 1.0.1 numbers (26 held, 23 needless)");
            // JR-T-027 (1.2.0, 50 m sight with the sight-end hold): held 9, needless 7, misjudged 0 (the needless ones were the
            // sight limit: from the last-chance point it saw only ~9-10 m past the exit).
            // JR-T-029 (1.3.0, 100 m, nothing slow within sight -> go, packing skips no-stop zones): measured 1 / 1 / 0.
            Console.WriteLine($"  Fernbrook table (held / needless / stood in box): off {off.Held} / {off.Needless} / {off.Misjudged}; 1.2.0 9 / 7 / 0; 1.3.0 {on.Held} / {on.Needless} / {on.Misjudged}");
            // JR-T-055 (1.6.5): measured 2 / 2 / 0 (1.6.4: 0 / 0 / 0): WORSE by two needless holds, both behind a car in the box
            // that braked (brake lights; 519346 behind 878803, which slowed 9.9 -> 9.0 m/s and drove on; 878880 behind 878085,
            // which slowed 5.9 -> 1.0 m/s and drove on): followed_vehicle_stops. Guarded at the measure.
            // JR-T-056 (1.6.6): measured 1 / 1 / 0. 519346 now goes (878803's 9.9 -> 9.0 m/s was a one-update ease-off: the
            // two-update read carries it on). 878880 is still held (followed_vehicle_stops): 878085 slowed 5.9 -> 1.0 m/s, braking
            // shown over two updates and then at 3.6 km/h (at or below the walking pace; the walking-pace-off split holds it too),
            // and then drove on. Guarded at the measure.
            // JR-T-057 (1.6.7, proved blocked): measured 1 / 1 / 0, unchanged (the same hold). Guarded at the measure.
            Check(on.Needless <= 1 && on.Held <= 1 && on.Misjudged == 0,
                $"JR-T-029 Fernbrook replay: needless holds 7 (1.2.0) -> {on.Needless}, held 9 -> {on.Held}, no car let go that would stand in the box ({on.Misjudged})");
            Check(!on.HeldIds.Contains(878675) && !on.HeldIds.Contains(878522) && !on.HeldIds.Contains(878444),
                "JR-T-027 Fernbrook: 878675 (held live under 1.1.0) now goes; 878522 / 878444 still go");
            // why the holds left are held: the refusal / blocker of each last-chance poll
            foreach (int id in on.HeldIds)
                for (int i = 0; i < frames.Count; i++)
                    foreach (FbVehicle x in frames[i].Vs)
                    {
                        if (x.Id != id) continue;
                        float d = FbStopLine - (x.S + 0.5f * x.Length), bd = FbBrakingDistance(x.Speed);
                        if (!(d > 0f) || bd > d || bd + x.Speed * FbPollSeconds < d) continue;
                        bool room = FbRoom(frames[i], x, true, out RoomScan sc);
                        Console.WriteLine($"    1.3.0 held {id} (needless {on.NeedlessIds.Contains(id)}): poll {i} room {room}, blocker {sc.BlockerIndex}, refusal {WhyRules.RefusalId((LookPastRefusal)sc.Refusal)}, skipped beyond sight {sc.BeyondSightSkipped}");
                    }
        }
    }
}
