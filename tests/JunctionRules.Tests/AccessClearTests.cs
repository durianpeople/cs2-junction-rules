using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-047 item B2 (owner 20/23 Nov 2026): people keep building accesses clear (give way to a car about to use the access,
    /// never stop on it, waiting spots moved off it). Core/AccessClear.cs; system Systems/AccessClearSystem.cs (repo greps).
    /// </summary>
    internal static partial class Program
    {
        private const float F = AccessClear.FramesPerSecond;

        private static void AccessClearCoreTests()
        {
            // classification
            Check(AccessClear.AccessOverlap(true, false, true, 0x8u) && AccessClear.AccessOverlap(true, false, true, 0x8u | 0x400u),
                "access overlap: road crossing of a SideConnection lane (way in and way out)");
            Check(!AccessClear.AccessOverlap(true, false, true, 0x400u) && !AccessClear.AccessOverlap(true, true, true, 0x8u) && !AccessClear.AccessOverlap(false, false, true, 0x8u)
                && !AccessClear.AccessOverlap(true, false, false, 0x8u), "not an access: plain road lane, merge, no road flag, not a car lane");
            Check(AccessClear.PavementLane(0) && AccessClear.PavementLane(0x10) && !AccessClear.PavementLane(ZebraSections.PedestrianCrosswalk)
                && !AccessClear.PavementLane(ZebraSections.PedestrianCrosswalk | ZebraSections.PedestrianUnsafe),
                "pavement = no Crosswalk flag (a door lane counts); zebras / unmarked crossings are not (JR-T-035, G11)");

            // give way: hold / no hold (G11 CarBlocks at walking speed)
            float clear = AccessClear.ClearTime(10f, 11f, 17f, true, 1.3f);   // 7 m to the far edge at 1.3 m/s = 5.4 s
            Check(Math.Abs(clear - 7f / 1.3f) < 1e-4f && AccessClear.ClearTime(18f, 11f, 17f, false, 1.3f) == 7f / 1.3f, "clear time: to the far edge in the walking direction");
            Check(AccessClear.CarBlocks(10f, 8f, 6.4f, clear), "car 10 m off at 8 m/s: the person waits");
            Check(!AccessClear.CarBlocks(80f, 8f, 6.4f, clear), "car 80 m off at 8 m/s: the person goes");
            Check(!AccessClear.CarBlocks(3f, 0.2f, 0f, clear), "a standing car never holds people (the G7 exit car waiting before the pavement)");
            Check(!AccessClear.CarBlocks(-1f, 8f, 6.4f, clear), "a car already on the overlap: the game's own clamp decides");
            Check(AccessClear.RoadCarCounts(true) && !AccessClear.RoadCarCounts(false), "road cars count only when their route takes the access");

            // never trap: only before the near edge
            Check(AccessClear.BeforeAccess(10.9f, 11f, 17f, true) && AccessClear.BeforeAccess(11.4f, 11f, 17f, true) && !AccessClear.BeforeAccess(11.6f, 11f, 17f, true),
                "forward: before the near edge (0.5 m tolerance); further in = never held");
            Check(AccessClear.BeforeAccess(17.2f, 11f, 17f, false) && !AccessClear.BeforeAccess(15f, 11f, 17f, false) && !AccessClear.BeforeAccess(5f, 11f, 17f, false),
                "backward: mirror (a person past it is not held either)");
            Check(AccessClear.TargetPast(11.5f, 11f, 17f, true) && !AccessClear.TargetPast(11f, 11f, 17f, true) && AccessClear.TargetPast(16f, 11f, 17f, false),
                "target past the near edge (exactly at the edge = the game already holds them)");

            // state: hold, max wait, hysteresis, commit, stale
            var s = default(AccessClear.State);
            uint fr = 1000;
            Check(AccessClear.Step(ref s, false, true, false, fr, out var ev) && ev == AccessClear.Event.HoldStart && s.Kind == AccessClear.KindGiveWay, "busy: hold starts (give-way)");
            Check(AccessClear.Step(ref s, true, true, false, fr + 16, out ev) && ev == AccessClear.Event.None, "busy: hold goes on");
            Check(AccessClear.Step(ref s, true, false, false, fr + 32, out ev) && ev == AccessClear.Event.None, "hysteresis: one clear judgement still holds");
            Check(AccessClear.Step(ref s, true, true, false, fr + 48, out ev), "busy again: streak reset");
            Check(AccessClear.Step(ref s, true, false, false, fr + 64, out _) && !AccessClear.Step(ref s, true, false, false, fr + 80, out ev) && ev == AccessClear.Event.Cleared,
                "two clear judgements in a row: hold ends");
            Check(!AccessClear.Step(ref s, true, true, false, fr + 96, out ev) && ev == AccessClear.Event.None, "committed: no new hold within the commit time (no stop-go)");
            uint after = fr + 80 + (uint)(AccessClear.CommitSeconds * F) + 16;
            Check(AccessClear.Step(ref s, true, true, false, after, out ev) && ev == AccessClear.Event.HoldStart, "after the commit time a new car holds again");

            s = default;
            uint f0 = 5000, f = f0;
            AccessClear.Step(ref s, false, true, false, f, out _);
            bool held = true;
            while (held && f < f0 + 40 * 60)
            {
                f += 16;
                held = AccessClear.Step(ref s, true, true, false, f, out ev);
            }
            float waited = (f - f0) / F;
            Check(!held && ev == AccessClear.Event.MaxWait && waited >= AccessClear.MaxWaitSeconds - 0.3f && waited <= AccessClear.MaxWaitSeconds + 0.3f,
                $"give-way max wait {AccessClear.MaxWaitSeconds} s then stock (released after {waited:0.0} s)");
            Check(!AccessClear.Step(ref s, true, true, true, f + 16, out ev) && ev == AccessClear.Event.None, "released: no hold while the person is still before it (stock until passed)");
            Check(AccessClear.Step(ref s, AccessClear.Fresh(true, s, f + 16 + AccessClear.StaleFrames + 1), true, false, f + 16 + AccessClear.StaleFrames + 1, out ev) && ev == AccessClear.Event.HoldStart,
                "a state not judged for the stale time starts over (the next access / next time)");

            s = default; f = f0;
            AccessClear.Step(ref s, false, false, true, f, out ev);
            Check(ev == AccessClear.Event.HoldStart && s.Kind == AccessClear.KindRoom, "no room past: hold starts (room)");
            held = true;
            while (held && f < f0 + 90 * 60) { f += 16; held = AccessClear.Step(ref s, true, false, true, f, out ev); }
            waited = (f - f0) / F;
            Check(ev == AccessClear.Event.MaxWait && Math.Abs(waited - AccessClear.RoomMaxWaitSeconds) < 0.3f, $"room hold: {AccessClear.RoomMaxWaitSeconds} s stuck guard ({waited:0.0} s)");
            Check(AccessClear.Fresh(true, new AccessClear.State { Last = 100 }, 164) && !AccessClear.Fresh(true, new AccessClear.State { Last = 100 }, 165) && !AccessClear.Fresh(false, default, 100),
                "fresh = judged within 64 frames");
            Check(AccessClear.Fresh(true, new AccessClear.State { Last = uint.MaxValue - 10 }, 20), "frame wrap: unsigned difference");

            // room past (keep it clear), r = 0.3 m
            const float lo = 11f, hi = 17f, r = 0.3f;
            Check(AccessClear.RoomShort(true, lo, hi, false, 0f, true, 13f, r), "the person ahead stands on the access: no room");
            Check(AccessClear.RoomShort(true, lo, hi, false, 0f, true, 17.5f, r), "the person ahead stands 0.5 m past the far edge: no room (needs body + gap)");
            Check(!AccessClear.RoomShort(true, lo, hi, false, 0f, true, 17.9f, r), "0.9 m past the far edge: room");
            Check(!AccessClear.RoomShort(true, lo, hi, false, 0f, true, 10.5f, r), "the person ahead stands before the access: they queue before it anyway");
            Check(!AccessClear.RoomShort(true, lo, hi, false, 0f, false, 13f, r), "the person ahead walks: no hold (stock collision / queue)");
            Check(AccessClear.RoomShort(true, lo, hi, true, 14f, false, 0f, r) && AccessClear.RoomShort(true, lo, hi, true, 17.2f, false, 0f, r) && !AccessClear.RoomShort(true, lo, hi, true, 17.4f, false, 0f, r),
                "own final spot on the access (or within the body past it): no room");
            Check(AccessClear.RoomShort(false, lo, hi, false, 0f, true, 10.6f, r) && !AccessClear.RoomShort(false, lo, hi, false, 0f, true, 10.0f, r) && AccessClear.RoomShort(false, lo, hi, true, 12f, false, 0f, r),
                "walking back: mirrored");

            // waiting spot moves, both sides, never off the lane
            Check(AccessClear.MoveSpot(13f, 5f, lo, hi, 40f, AccessClear.SpotMargin, out float ns) && Math.Abs(ns - (lo - AccessClear.SpotMargin)) < 1e-5f, "spot on the access, person before it: just before the near edge (never enters)");
            Check(AccessClear.MoveSpot(13f, 30f, lo, hi, 40f, AccessClear.SpotMargin, out ns) && Math.Abs(ns - (hi + AccessClear.SpotMargin)) < 1e-5f, "person on the other side: just past the far edge");
            Check(AccessClear.MoveSpot(13f, 13.5f, lo, hi, 40f, AccessClear.SpotMargin, out ns) && ns < lo, "person standing on it: the nearer edge (shortest way off)");
            Check(AccessClear.MoveSpot(13f, 16f, lo, hi, 40f, AccessClear.SpotMargin, out ns) && ns > hi, "person standing nearer the far edge: off that side");
            Check(AccessClear.MoveSpot(1f, 0.2f, 0.3f, 6f, 40f, AccessClear.SpotMargin, out ns) && ns > 6f, "the near side is off the lane: the other side");
            Check(!AccessClear.MoveSpot(1f, 0.2f, 0.3f, 6f, 6.2f, AccessClear.SpotMargin, out ns) && ns == 1f, "no side fits on the lane: spot kept");
            Check(!AccessClear.MoveSpot(20f, 5f, lo, hi, 40f, AccessClear.SpotMargin, out ns) && ns == 20f, "a spot off the access is never moved");
            var spans = default(AccessClear.Spans);
            spans.Add(10f, 14f); spans.Add(14.3f, 18f);
            Check(AccessClear.MoveSpot(12f, 30f, spans, 40f, AccessClear.SpotMargin, out ns) && Math.Abs(ns - 18.6f) < 1e-4f, "two drives side by side: the moved spot skips the second one too");
            Check(AccessClear.MoveSpot(16f, 2f, spans, 40f, AccessClear.SpotMargin, out ns) && Math.Abs(ns - 9.4f) < 1e-4f, "and the other way");
            Check(spans.IndexOn(14.15f) < 0 && spans.IndexOn(14.3f) == 1 && spans.NextAhead(9f, true, 0.5f) == 0 && spans.NextAhead(12f, true, 0.5f) == 1
                && spans.NextAhead(16f, false, 0.5f) == 0 && spans.NextAhead(20f, false, 0.5f) == 1 && spans.NextAhead(30f, true, 0.5f) == -1, "spans: on / next ahead both ways");
            var full = default(AccessClear.Spans);
            for (int k = 0; k < 6; k++) full.Add(k * 2f, k * 2f + 1f);
            Check(full.Count == AccessClear.MaxAccesses && !full.Add(1f, 0.5f), "spans: capacity 4, empty span refused");

            // stop-waiter spot: the Fernbrook stop (fixture below)
            Check(AccessClear.MoveSpot(FbStop, FbStop - 15f, FbLo, FbHi, FbLane, AccessClear.SpotMargin, out ns) && ns < FbLo && FbLo - ns < 1f,
                "Fernbrook stop waiter from the west: waiting point just west of the drive");
            Check(AccessClear.MoveSpot(FbStop, FbStop + 15f, FbLo, FbHi, FbLane, AccessClear.SpotMargin, out ns) && ns > FbHi && ns - FbHi < 1f,
                "Fernbrook stop waiter from the east: just east of the drive (either side allowed)");
            Check(AccessClear.MoveSpot(FbStop, FbChild, FbLo, FbHi, FbLane, AccessClear.SpotMargin, out ns) && ns < FbLo, "the child standing on the drive at the stop: walks the short way off (west)");

            // queue flip: standing on the drive behind a queue to a spot off it -> leave by the other edge
            Check(AccessClear.QueueFlip(20f, 18.9f, 19.5f, 26.5f, true, 19.2f, 40f, 0.6f, out ns) && Math.Abs(ns - 27.1f) < 1e-4f, "queue flip: queue west of the person, spot west -> past the east edge");
            Check(AccessClear.QueueFlip(26f, 27.5f, 19.5f, 26.5f, true, 26.8f, 40f, 0.6f, out ns) && Math.Abs(ns - 18.9f) < 1e-4f, "queue flip: mirrored");
            Check(!AccessClear.QueueFlip(20f, 18.9f, 19.5f, 26.5f, false, 0f, 40f, 0.6f, out _) && !AccessClear.QueueFlip(18f, 17f, 19.5f, 26.5f, true, 17.5f, 40f, 0.6f, out _)
                && !AccessClear.QueueFlip(20f, 22f, 19.5f, 26.5f, true, 21f, 40f, 0.6f, out _) && !AccessClear.QueueFlip(20f, 18.9f, 19.5f, 26.5f, true, 21f, 40f, 0.6f, out _),
                "no flip: nobody ahead, person off the drive, spot on the drive, the standing person on the other side");
            Check(!AccessClear.QueueFlip(20f, 18.9f, 19.5f, 26.5f, true, 19.2f, 26.8f, 0.6f, out ns) && ns == 18.9f, "no flip when the other side is off the lane");
            var fl = new AccessClear.State { Flipped = 1, Last = 10 };
            AccessClear.Step(ref fl, false, false, false, 10000, out _);
            Check(fl.Flipped == 1, "the flip is kept across a stale reset (once per person)");

            // counters text
            var d = new long[AccessClearCounts.Count];
            Check(!AccessClearCounts.Any(d) && AccessClearCounts.Format(d, false).Contains("counting only"), "counters: nothing counted = no log line; off = counting only");
            d[AccessClearCounts.PeopleStanding] = 12; d[AccessClearCounts.CarStepsHeld] = 3; d[AccessClearCounts.StopSpotsMoved] = 2; d[AccessClearCounts.SpotsMoved] = 2;
            string t = AccessClearCounts.Format(d, true);
            Check(AccessClearCounts.Any(d) && t.Contains("standing 12") && t.Contains("car-steps held by a person 3") && t.Contains("(stop waiters 2)") && t.Contains("on)"), "counters text");
            Check(AccessClearCounts.Format(new long[2], true).Contains("n/a"), "counters text: short array = n/a");
            Check(!AccessClear.DefaultOn, "default off (research JR-T-034: on after a live check)");
        }

        // ---- Fernbrook fixture (owner screenshot 23 Nov, brief coordinates; metres along the Fernbrook pavement) ----
        // Stop 1201920:1 waiting point (983.4, 755.0), the drive of 298 Fernbrook Street at (987, 753), child 299781:3 at
        // (983.5, 753.7) in the SUV's way (B1 floor, jr_access_person_in_way). The live overlap bounds could not be read (no
        // lane reader in the bridge; the game closed during the job): ESTIMATE = the turning SUV's sweep over the 3.5 m pavement
        // plus lane widths, 7 m, with the stop point 0.5 m inside its west end (the child, at the stop, was in the car's way).
        private const float FbLane = 40f, FbLo = 19.5f, FbHi = 26.5f, FbStop = 20.0f, FbChild = 20.1f;
        private const float FbWayA = 19.9f, FbWayB = 26.1f;   // the SUV's range on the pavement (PersonInWay range)

        internal enum B2Policy { Off, V150, B2 }

        internal struct B2Result
        {
            public int Cars, Flips, StandSteps, CarHeldSteps, PushedInWay, TrappedHolds, Boarded, SpotsMoved, GiveWayHolds, RoomHolds, MaxWaits, StopGo, PeoplePasses;
            public float PersonWait, MaxHold, CarWait, ClearedAt;
            public override string ToString() =>
                $"cars {Cars}, queue flips {Flips}, standing on the drive {StandSteps}, car held by a person {CarHeldSteps}, car wait {CarWait:0}s, people wait {PersonWait:0}s, boarded {Boarded}, " +
                $"spots moved {SpotsMoved}, holds give-way {GiveWayHolds} / room {RoomHolds}, max-wait releases {MaxWaits}, longest hold {MaxHold:0.0}s, stop-go {StopGo}, people passes {PeoplePasses}, " +
                $"into a person in the way {PushedInWay}, held inside {TrappedHolds}";
        }

        private sealed class B2Person
        {
            public float Pos, Dir, Spot, HeldFor, HoldRun, LastClear = -99f;
            public bool Waiter, Standing, Done, StockHeld, MovedSpot, Flipped;
            public AccessClear.State St;
            public bool HasSt;
        }

        private const float B2Dt = 16f / 60f;   // one person / car update (16 frames), as the game's slices
        private const float B2Walk = 1.3f, B2QueueGap = 0.8f, B2Radius = 0.3f;

        /// <summary>
        /// 1-D model of the Fernbrook stop: bus stop waiters (arrive either side, walk to the stop point, queue behind standing
        /// waiters, board every busGap s), through walkers (weave past standing people as the game's Limit push), and cars turning
        /// into the drive (one at a time). Game parts: people wait at the drive edge for a car covering it (CheckOverlapLane), the
        /// car brakes for a walking person in its range, creeps past a standing one in stock, JR 1.5.0 full-stops for a standing
        /// person in its way (B1 floor) and passes people after 2 s; B2 = Core AccessClear (spot move, give-way, room, state).
        /// crowd = waiters already standing at the stop point at t = 0 (the live case).
        /// </summary>
        internal static B2Result B2Run(int seed, B2Policy pol, float seconds, float waiterGap, float walkerGap, float carGap, float busGap, int crowd, float stop = FbStop, bool westOnly = false)
        {
            var rng = new Random(seed);
            var people = new List<B2Person>();
            var res = default(B2Result);
            res.ClearedAt = -1f;
            float nextWaiter = waiterGap * (float)rng.NextDouble(), nextWalker = walkerGap * (float)rng.NextDouble(), nextCar = crowd > 0 ? 0f : carGap * (float)rng.NextDouble(), nextBus = busGap;
            float carX = 0f, carV = 0f, carStood = 0f;
            bool car = false;
            const float carLen = 4.5f, pave = 3.5f;
            for (int c = 0; c < crowd; c++)
                people.Add(new B2Person { Pos = stop + (c % 2 == 0 ? 1 : -1) * 0.4f * (c / 2) + 0.1f, Dir = 1f, Spot = stop, Waiter = true });
            uint frame = 100000;
            for (float t = 0f; t < seconds; t += B2Dt, frame += 16)
            {
                if (t >= nextWaiter)
                {
                    bool west = westOnly || rng.NextDouble() < 0.5;
                    people.Add(new B2Person { Pos = west ? 0f : FbLane, Dir = west ? 1f : -1f, Spot = stop, Waiter = true });
                    nextWaiter = t + waiterGap * (0.5f + (float)rng.NextDouble());
                }
                if (t >= nextWalker)
                {
                    bool west = rng.NextDouble() < 0.5;
                    people.Add(new B2Person { Pos = west ? 0f : FbLane, Dir = west ? 1f : -1f, Spot = west ? FbLane + 1f : -1f });
                    nextWalker = t + walkerGap * (0.5f + (float)rng.NextDouble());
                }
                if (t >= nextBus)
                {
                    foreach (var p in people) if (!p.Done && p.Waiter && p.Standing && Math.Abs(p.Pos - stop) < 15f) { p.Done = true; res.Boarded++; }
                    nextBus = t + busGap;
                }
                if (!car && t >= nextCar) { car = true; carX = -40f; carV = 10f; carStood = 0f; }
                bool carOn = car && carX >= 0f && carX - carLen < pave;
                float carReach = carV * carV / 10f + carV * 0.5f;
                bool carCovering = car && (carOn || (carV > 0.5f && -carX <= carReach + 1f));

                foreach (var p in people)
                {
                    if (p.Done) continue;
                    float before = p.Pos;
                    // B2: a final spot on the drive moves just off it (waiters; walkers' spot is off the pavement)
                    if (pol == B2Policy.B2 && p.Waiter && !p.MovedSpot && AccessClear.MoveSpot(p.Spot, p.Pos, FbLo, FbHi, FbLane, AccessClear.SpotMargin, out float ns))
                    {
                        p.Spot = ns; p.MovedSpot = true; res.SpotsMoved++;
                    }
                    float target = p.Spot;
                    if (Math.Abs(target - p.Pos) < 0.05f)
                    {
                        p.Standing = true;
                        if (!p.Waiter) { p.Done = true; }
                        continue;
                    }
                    float dir = target > p.Pos ? 1f : -1f;
                    bool forward = dir > 0f;
                    float next = p.Pos + dir * B2Walk * B2Dt;
                    if (forward ? next > target : next < target) next = target;
                    // queue (waiters): stop behind the nearest standing waiter ahead
                    bool aheadStanding = false;
                    float ahead = 0f;
                    if (p.Waiter)
                    {
                        float best = float.MaxValue;
                        foreach (var o in people)
                        {
                            if (o == p || o.Done || !o.Waiter || !o.Standing) continue;
                            float rel = (o.Pos - p.Pos) * dir;
                            if (rel > 0.01f && rel < best) { best = rel; ahead = o.Pos; }
                        }
                        if (best < float.MaxValue && (target - p.Pos) * dir > best - 0.01f)
                        {
                            aheadStanding = true;
                            float stopAt = ahead - dir * B2QueueGap;
                            if (forward ? next > stopAt : next < stopAt) next = forward ? Math.Max(p.Pos, stopAt) : Math.Min(p.Pos, stopAt);
                        }
                    }
                    // B2: standing on the drive in the queue to a spot off it: leave by the other edge (once)
                    if (pol == B2Policy.B2 && p.Waiter && !p.Flipped && aheadStanding && Math.Abs(next - p.Pos) < 0.01f
                        && AccessClear.QueueFlip(p.Pos, p.Spot, FbLo, FbHi, true, ahead, FbLane, AccessClear.SpotMargin, out float fsp))
                    {
                        p.Spot = fsp; p.Flipped = true; res.Flips++;
                        continue;
                    }
                    float edge = forward ? FbLo : FbHi;
                    bool before0 = AccessClear.BeforeAccess(p.Pos, FbLo, FbHi, forward);
                    bool entering = before0 && (forward ? next > edge : next < edge);
                    // stock: the game's clamp at the drive edge while a car covers it; JR people pass after 2 s of a standing car on it
                    if (entering && carCovering)
                    {
                        if (pol != B2Policy.Off && carOn && carV < 0.5f && p.HeldFor >= 2f) { res.PeoplePasses++; p.HeldFor = 0f; }
                        else { next = edge; p.HeldFor += B2Dt; res.PersonWait += B2Dt; p.StockHeld = true; }
                    }
                    else { p.HeldFor = 0f; p.StockHeld = false; }
                    // B2: give way / room, only before the near edge with the target past it
                    if (pol == B2Policy.B2 && before0 && AccessClear.TargetPast(next + dir * 1f, FbLo, FbHi, forward) && !p.StockHeld)
                    {
                        float clear = AccessClear.ClearTime(p.Pos, FbLo, FbHi, forward, B2Walk);
                        bool busy = car && !carOn && carX < 0f && AccessClear.CarBlocks(-carX, carV, carV * carV / 10f, clear);
                        bool room = p.Waiter && AccessClear.RoomShort(forward, FbLo, FbHi, true, p.Spot, aheadStanding, ahead, B2Radius);
                        bool fresh = AccessClear.Fresh(p.HasSt, p.St, frame);
                        bool hold = AccessClear.Step(ref p.St, fresh, busy, room, frame, out var ev);
                        p.HasSt = true;
                        if (ev == AccessClear.Event.HoldStart)
                        {
                            if (p.St.Kind == AccessClear.KindGiveWay) res.GiveWayHolds++; else res.RoomHolds++;
                            if (t - p.LastClear < AccessClear.CommitSeconds + 0.01f) res.StopGo++;
                        }
                        if (ev == AccessClear.Event.Cleared) p.LastClear = t;
                        if (ev == AccessClear.Event.MaxWait) res.MaxWaits++;
                        if (hold)
                        {
                            if (AccessClear.On(p.Pos, FbLo + AccessClear.EdgeTolerance, FbHi - AccessClear.EdgeTolerance)) res.TrappedHolds++;
                            if (forward ? next > edge : next < edge) next = forward ? Math.Max(p.Pos, Math.Min(next, edge)) : Math.Min(p.Pos, Math.Max(next, edge));
                            p.HoldRun += B2Dt; res.PersonWait += B2Dt;
                            if (p.HoldRun > res.MaxHold) res.MaxHold = p.HoldRun;
                        }
                        else p.HoldRun = 0f;
                    }
                    p.Pos = next;
                    p.Standing = Math.Abs(p.Pos - before) < 0.01f;
                    if (!p.Waiter && (p.Pos < 0f || p.Pos > FbLane)) p.Done = true;
                }
                people.RemoveAll(q => q.Done);

                int onDrive = 0;
                foreach (var p in people) if (p.Standing && AccessClear.On(p.Pos, FbLo, FbHi)) onDrive++;
                res.StandSteps += onDrive;
                if (crowd > 0 && res.ClearedAt < 0f && onDrive == 0) res.ClearedAt = t;
                if (!car) continue;

                // the car: brakes for a walking person in its range, creeps past a standing one (stock) / full stop for one in its way (JR)
                float limit = 10f, turn = 4f;
                if (carX < -5f) limit = Math.Max(turn, (float)Math.Sqrt(turn * turn + 2f * 3f * (-5f - carX)));
                else limit = turn;
                bool byPerson = false, standingInWay = false;
                if (carX - carLen < pave)
                {
                    foreach (var p in people)
                    {
                        bool inWay = AccessCrossing.PersonInWay(p.Pos / FbLane, FbWayA / FbLane, FbWayB / FbLane, FbLane);
                        bool beside = AccessClear.On(p.Pos, FbLo - 0.5f, FbHi + 0.5f);
                        if (!inWay && !beside) continue;
                        if (-carX > 25f) continue;
                        float vStop = carX < -0.5f ? (float)Math.Sqrt(2f * 5f * Math.Max(0f, -0.5f - carX)) : 0f;
                        float v;
                        if (!p.Standing) v = inWay ? vStop : limit;
                        else
                        {
                            if (inWay) standingInWay = true;
                            bool full = pol != B2Policy.Off && inWay;
                            v = full ? vStop : CrossingPush.CreepSpeed;
                        }
                        if (v < limit) { limit = v; if (v < CrossingPush.CreepSpeed) byPerson = true; }
                    }
                }
                if (carOn && carV >= 0.5f && standingInWay) res.PushedInWay++;
                carV = limit < carV ? Math.Max(limit, carV - 8f * B2Dt) : Math.Min(limit, carV + 3f * B2Dt);
                if (carV < 0.5f) { carStood += B2Dt; res.CarWait += B2Dt; if (byPerson) res.CarHeldSteps++; }
                else carStood = 0f;
                carX += carV * B2Dt;
                if (carX - carLen > pave + 2f) { car = false; res.Cars++; nextCar = t + carGap * (0.5f + (float)rng.NextDouble()); }
            }
            return res;
        }

        private static B2Result B2Sum(B2Result a, B2Result b) => new B2Result
        {
            Cars = a.Cars + b.Cars, Flips = a.Flips + b.Flips, StandSteps = a.StandSteps + b.StandSteps, CarHeldSteps = a.CarHeldSteps + b.CarHeldSteps, PushedInWay = a.PushedInWay + b.PushedInWay,
            TrappedHolds = a.TrappedHolds + b.TrappedHolds, Boarded = a.Boarded + b.Boarded, SpotsMoved = a.SpotsMoved + b.SpotsMoved, GiveWayHolds = a.GiveWayHolds + b.GiveWayHolds,
            RoomHolds = a.RoomHolds + b.RoomHolds, MaxWaits = a.MaxWaits + b.MaxWaits, StopGo = a.StopGo + b.StopGo, PeoplePasses = a.PeoplePasses + b.PeoplePasses,
            PersonWait = a.PersonWait + b.PersonWait, CarWait = a.CarWait + b.CarWait, MaxHold = Math.Max(a.MaxHold, b.MaxHold),
        };

        private static void AccessClearSceneTests()
        {
            // 1. the live case: a crowd of 12 waiting at the Fernbrook stop point (on the drive), an SUV turning in, no bus for 90 s
            B2Result o = B2Run(7, B2Policy.Off, 90f, 1e9f, 1e9f, 1e9f, 1e9f, 12), v = B2Run(7, B2Policy.V150, 90f, 1e9f, 1e9f, 1e9f, 1e9f, 12), b = B2Run(7, B2Policy.B2, 90f, 1e9f, 1e9f, 1e9f, 1e9f, 12);
            Console.WriteLine($"  Fernbrook crowd (12 waiting on the drive, SUV turning in, 90 s): off [{o}] | 1.5.0 [{v}] | B2 [{b}] (cleared at {b.ClearedAt:0.0} s)");
            Check(v.Cars == 0 && v.CarHeldSteps > 250, "1.5.0: the SUV is held by the crowd for the whole wait (the live case: jr_access_person_in_way)");
            Check(o.PushedInWay > 0, "stock: the SUV creeps into people standing in its way");
            Check(b.Cars == 1 && b.ClearedAt >= 0f && b.ClearedAt < 15f, "B2: the stop's waiters move off the drive (cleared within 15 s) and the SUV gets in");
            Check(b.PushedInWay == 0 && v.PushedInWay == 0 && b.TrappedHolds == 0, "B2 safety: never into a person in the way, nobody held on the drive");
            Check(b.SpotsMoved == 12, "B2: every waiter's spot moved off the drive");

            // 2. random hour-long runs: waiters every ~12 s, walkers every ~5 s, a car turning in every ~25 s, a bus every 120 s
            B2Result ot = default, vt = default, bt = default;
            int seeds = 30;
            for (int sd = 0; sd < seeds; sd++)
            {
                ot = B2Sum(ot, B2Run(500 + sd, B2Policy.Off, 1800f, 12f, 5f, 25f, 120f, 0));
                vt = B2Sum(vt, B2Run(500 + sd, B2Policy.V150, 1800f, 12f, 5f, 25f, 120f, 0));
                bt = B2Sum(bt, B2Run(500 + sd, B2Policy.B2, 1800f, 12f, 5f, 25f, 120f, 0));
            }
            Console.WriteLine($"  Fernbrook random ({seeds} x 1800 s): off [{ot}]");
            Console.WriteLine($"                                    1.5.0 [{vt}]");
            Console.WriteLine($"                                    B2 [{bt}]");
            Check(bt.StandSteps * 10 < vt.StandSteps, "B2: people standing on the drive cut by > 90% vs 1.5.0");
            Check(bt.CarHeldSteps * 10 < vt.CarHeldSteps, "B2: car-steps held by a person at the drive cut by > 90% vs 1.5.0");
            Check(bt.Cars >= vt.Cars, "B2: at least as many cars into the drive as 1.5.0");
            Check(bt.PushedInWay == 0 && vt.PushedInWay == 0, "safety floor kept: no car moves over a person standing in its way (1.5.0 and B2)");
            Check(bt.TrappedHolds == 0, "never trap: no B2 hold on a person already on the drive");
            Check(bt.Boarded * 100 >= vt.Boarded * 95, "B2: stop waiters still board (>= 95% of 1.5.0)");
            Check(bt.MaxHold <= AccessClear.RoomMaxWaitSeconds + 0.5f, "B2: no hold longer than the stuck guard");
            Check(bt.StopGo == 0, "hysteresis: no hold restarted within the commit time");
            Check(bt.GiveWayHolds > 0, "give-way holds occur in the scene");

            // 3. room: the stop point just past the drive (27.5 m), arrivals from the west only, so the queue grows back onto the drive
            B2Result vr = default, br = default;
            for (int sd = 0; sd < 10; sd++)
            {
                vr = B2Sum(vr, B2Run(900 + sd, B2Policy.V150, 1800f, 15f, 1e9f, 25f, 90f, 0, 27.5f, true));
                br = B2Sum(br, B2Run(900 + sd, B2Policy.B2, 1800f, 15f, 1e9f, 25f, 90f, 0, 27.5f, true));
            }
            Console.WriteLine($"  queue past the drive (10 x 1800 s): 1.5.0 [{vr}]");
            Console.WriteLine($"                                      B2 [{br}]");
            Check(br.RoomHolds > 0 && br.StandSteps * 2 < vr.StandSteps, "B2 room: arrivals wait before the drive, people standing on it more than halved");
            Check(br.CarHeldSteps * 2 < vr.CarHeldSteps && br.Cars >= vr.Cars, "B2 room: car-steps held by a person more than halved, cars not fewer");
            Check(br.PushedInWay == 0 && br.TrappedHolds == 0 && br.Boarded * 100 >= vr.Boarded * 90, "B2 room: safety floor, never trap, boarding kept (>= 90%)");
        }

        private static void AccessClearBenchTests()
        {
            // micro-benchmark of the Core work one person costs per update (judgement + spot + room + state step)
            var spans = default(AccessClear.Spans);
            spans.Add(FbLo, FbHi); spans.Add(30f, 33f);
            var st = default(AccessClear.State);
            int n = 2_000_000, holds = 0;
            float acc = 0f;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < n; i++)
            {
                float p = (i % 400) * 0.1f;
                bool fwd = (i & 1) == 0;
                int j = spans.NextAhead(p, fwd, AccessClear.EdgeTolerance);
                if (j >= 0)
                {
                    float lo = spans.Lo(j), hi = spans.Hi(j);
                    float clr = AccessClear.ClearTime(p, lo, hi, fwd, 1.3f);
                    bool busy = AccessClear.CarBlocks(5f + (i % 50), 8f, 6.4f, clr);
                    bool room = AccessClear.RoomShort(fwd, lo, hi, true, FbStop, (i & 2) != 0, hi + 0.4f, 0.3f);
                    if (AccessClear.Step(ref st, true, busy, room, (uint)(i * 16), out _)) holds++;
                }
                if (AccessClear.MoveSpot(FbStop + (i % 7), p, spans, FbLane, AccessClear.SpotMargin, out float ns)) acc += ns;
            }
            sw.Stop();
            double ns1 = sw.Elapsed.TotalMilliseconds * 1e6 / n;
            Console.WriteLine($"  AccessClear core: {ns1:0.0} ns per person-update ({n} judgements, {holds} holds, checksum {acc:0})");
            Check(ns1 < 2000.0, "core judgement well under 2 us per person-update (managed, unoptimised by Burst)");
        }

        private static void AccessClearRepoTests()
        {
            string root = RepoRoot();
            string sys = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs"));
            string mod = File.ReadAllText(Path.Combine(root, "JunctionRules", "Mod.cs"));
            string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            string api = File.ReadAllText(Path.Combine(root, "JunctionRules", "Api", "JunctionRulesApi.cs"));
            string dev = File.ReadAllText(Path.Combine(root, "DEVIATIONS.md"));
            Check(mod.Contains("updateSystem.UpdateAfter<AccessClearSystem, HumanNavigationSystem>(SystemUpdatePhase.GameSimulation);"), "registered after the game's HumanNavigationSystem (post-pass)");
            Check(!Directory.GetFiles(Path.Combine(root, "JunctionRules", "Vanilla")).Any(f2 => Path.GetFileName(f2).Contains("Human")), "no copy of HumanNavigationSystem");
            Check(sys.Contains("if (!AccessClear.PavementLane((int)ped.m_Flags)) continue;"), "zebras / crosswalks untouched (pavement lanes only)");
            Check(sys.Contains("if (!AccessClear.BeforeAccess(p, lo, hi, forward) || !AccessClear.TargetPast(x * len, lo, hi, forward)) return changed;"), "holds only before the near edge (never trap)");
            Check(sys.Contains("if (!m_RuleOn) return false;") && sys.IndexOf("Add(AccessClearCounts.PeopleStanding, 1);") < sys.IndexOf("if (!m_RuleOn) return false;"),
                "counters run with the setting off (before the rule gate)");
            Check(sys.Contains("AccessClear.MoveSpot(y * len, p, m, len, AccessClear.SpotMargin, out float ns)") && sys.Contains("m_WaypointData.HasComponent(next) || m_TaxiStandData.HasComponent(next)"),
                "final spots incl. transit stop / taxi stand waiters move off an access");
            Check(set.Contains("PeopleKeepAccessesClear = AccessClear.DefaultOn;") && set.Contains("\"People keep building accesses clear\""), "own setting, default from Core, locale");
            Check(api.Contains("AccessClearSystem.Summary()"), "counters readable through the why API notes");
            Check(dev.Contains("JR-T-047 B2"), "DEVIATIONS documents B2");
        }
    }
}
