using System.Runtime.CompilerServices;

namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-047 item B2 (owner 20 Nov 2026, confirmed 23 Nov: "Pedestrians also should not be stationary / be blocking entrances
    /// and exits of buildings"): people keep building accesses clear. The person half of B1 (Core/AccessCrossing.cs: cars have
    /// the right of way where the pavement crosses a building access). One general rule for every person on an unmarked
    /// pavement lane crossed by a car access lane (CarLaneFlags.SideConnection: drives, lot entrances, depot gates):
    /// <list type="bullet">
    /// <item>Give way: a person still before the access, whose game target already lies past its near edge, is held at that
    ///   edge while a car could reach the access before the person is across plus 1 s (G11's judgement, UnmarkedCrossing.CarBlocks,
    ///   at walking speed). A standing car never holds them. At most <see cref="MaxWaitSeconds"/>, then the game's behaviour
    ///   (people walking through; a waiter has no max wait).</item>
    /// <item>Keep it clear (people walking through): a person who would come to rest on the access (the person ahead they queue
    ///   behind stands on it or too close past it) waits before it until there is room past it.</item>
    /// <item>A waiting queue never occupies a car access (Technical ruling 23 Nov, JR-T-047 fix 2): a WAITING person (transit
    ///   stop / taxi stand waiter, FindWaitingPosition, any path end on the pavement, and so everyone the game queues behind
    ///   them) gets the first free waiting place nearest the stop point outside every access (<see cref="WaitingPlace"/>), both
    ///   sides allowed, on the same pavement lane (the boarding reach); the queue simply skips the drive. A waiter already
    ///   standing on the access gets a place the same way and walks off (never trapped). No max wait for waiters.</item>
    /// </list>
    /// Never: hold a person already past the near edge (never trapped), move a person forward, touch zebras (a marked crosswalk
    /// over an access stays a zebra, JR-T-035), crosswalks (G11 / G23), or the car side (the B1 floor: a person in the car's way
    /// still gets the full stop). Hysteresis: a hold ends only after <see cref="ClearUpdates"/> clear judgements, then the person
    /// is committed for <see cref="CommitSeconds"/> (no stop-go).
    ///
    /// Stock (decompile 2026-11-13): people stop on a pavement only at their target: HumanNavigationSystem.UpdateNavigationTarget
    /// 769-781 (EndReached / TransformTarget / WaitPosition: brake to the target), the queue (CreatureCollisionIterator 343-372:
    /// Continuing behind a person in the same queue, speed to 0) and the stock clamp at a crossing (CreatureTargetIterator 62-103).
    /// Transit stop waiters: the path's last pavement element ends at the stop's AccessLane curve position (PathfindTargetSeeker
    /// 405-410); the next element is the stop's Waypoint, so HumanNavigationSystem 1031-1065 sets Transport and EndReached when
    /// the person is within radius + 1 m and slower than 0.1 m/s; later arrivals queue behind them (ResidentAISystem TickQueue
    /// 1504-1521: WaitingTransport). FindWaitingPosition (ResidentAISystem 2624-2676) ends the path at a random point of the
    /// first pavement lane. None of these test driveway overlaps.
    ///
    /// Pure logic, Burst-compatible (static methods on plain values); tests/JunctionRules.Tests/AccessClearTests.cs.
    /// </summary>
    public static class AccessClear
    {
        /// <summary>Own setting; default ON from 1.6.0 (main/owner ruling 23 Nov 2026, JR-T-050; research JR-T-034 had it off until a live check). Off = the game's behaviour, to compare.</summary>
        public const bool DefaultOn = true;

        /// <summary>Research JR-T-034: ~20 s of give-way, then the game's behaviour until the person has passed.</summary>
        public const float MaxWaitSeconds = 20f;

        /// <summary>Stuck guard for the room hold (a queue past the access that never moves): then the game's behaviour.</summary>
        public const float RoomMaxWaitSeconds = 60f;

        /// <summary>Clear judgements in a row (person updates, 16 frames each) before a hold ends.</summary>
        public const int ClearUpdates = 2;

        /// <summary>After a hold ends on a clear judgement the person is not held again for this long (no stop-go).</summary>
        public const float CommitSeconds = 1.5f;

        public const float FramesPerSecond = 60f;

        /// <summary>A person slower than this (m/s) stands (the game's own test: HumanNavigationSystem 1037, speed &lt; 0.1).</summary>
        public const float StandingSpeed = 0.1f;

        /// <summary>Metres past the access edge a moved waiting spot lies (the person's body clear of the edge).</summary>
        public const float SpotMargin = 0.6f;

        /// <summary>Free metres past the far edge a person needs to stop behind the person ahead (body + a step).</summary>
        public const float RoomGap = 0.2f;

        /// <summary>Most access overlaps one pavement lane is read for (more: not read).</summary>
        public const int MaxAccesses = 4;

        /// <summary>Most cars one person reads per update; when hit the person waits (as G11).</summary>
        public const int MaxCars = 64;

        /// <summary>Most navigation lanes of a road car read for "does it turn into the access".</summary>
        public const int MaxNavLanes = 8;

        /// <summary>Metres a person may be past the near edge and still count as before it (the game's clamp overshoot; G11).</summary>
        public const float EdgeTolerance = UnmarkedCrossing.KerbTolerance;

        /// <summary>The setting as used (always the switch; kept for the log line).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool On(bool setting) => setting;

        /// <summary>A pedestrian lane B2 acts on: an unmarked pavement (no Crosswalk flag). Zebras, signal and unmarked crossings are not pavements.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool PavementLane(int pedestrianLaneFlags) => (pedestrianLaneFlags & ZebraSections.PedestrianCrosswalk) == 0;

        /// <summary>One overlap of the pavement lane is a building access: a road crossing (not a merge) of a SideConnection car lane.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool AccessOverlap(bool roadOrTrack, bool merge, bool otherIsCarLane, uint carLaneFlags) =>
            PeoplePass.CountsAsCrossing(roadOrTrack, merge) && otherIsCarLane && AccessCrossing.IsAccessLane(carLaneFlags);

        /// <summary>A position (m along the lane) is on the access [lo, hi] (m).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool On(float p, float lo, float hi) => hi > lo && p >= lo && p <= hi;

        /// <summary>
        /// The person (p, m) walking forward (towards the lane end) or back is before the access [lo, hi] and may be held at its near
        /// edge: G11's BeforeKerb with <see cref="EdgeTolerance"/>. A person further in is never held (never trapped).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool BeforeAccess(float p, float lo, float hi, bool forward) => UnmarkedCrossing.BeforeKerb(p, lo, hi, forward, EdgeTolerance);

        /// <summary>The near edge of the access in the walking direction (m or curve delta).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float NearEdge(float lo, float hi, bool forward) => forward ? lo : hi;

        /// <summary>The game's target (same unit as lo/hi) lies past the near edge: the person is about to step on (G11 TargetPastKerb).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TargetPast(float target, float lo, float hi, bool forward) => UnmarkedCrossing.TargetPastKerb(target, lo, hi, forward);

        /// <summary>Seconds to be past the far edge from p (m) at the person's walking speed (people walk on a pavement).</summary>
        public static float ClearTime(float p, float lo, float hi, bool forward, float walkSpeed)
        {
            float far = forward ? hi - p : p - lo;
            return UnmarkedCrossing.ClearTime(far, walkSpeed);
        }

        /// <summary>One approaching car against the access: G11's CarBlocks (gap to the overlap start on the car's lane, speed, braking, clear time).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CarBlocks(float gap, float speed, float braking, float clearTime) => UnmarkedCrossing.CarBlocks(gap, speed, braking, clearTime);

        /// <summary>
        /// A road car counts for an access way in only when its navigation lanes take the access lane (unknown routes do not
        /// count here, unlike G11: nearly every car on the road passes by, and the game's own clamp still covers a car that turns
        /// in late).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool RoadCarCounts(bool navTakesAccess) => navTakesAccess;

        /// <summary>
        /// Room past the access for a person who would stop: true = no room (hold before it). Units metres along the lane.
        /// spotFinal / spot: the person's own final spot on this lane; aheadStanding / ahead: the standing person they would stop
        /// behind (the game's queue blocker, its position along this lane). No room when the spot is on the access or within the
        /// body radius past its far edge, or the standing person ahead is past the near edge but less than a body plus
        /// <see cref="RoomGap"/> past the far edge.
        /// </summary>
        public static bool RoomShort(bool forward, float lo, float hi, bool spotFinal, float spot, bool aheadStanding, float ahead, float personRadius)
        {
            if (!(hi > lo)) return false;
            float r = personRadius > 0f ? personRadius : 0f;
            if (spotFinal)
            {
                if (forward ? spot > lo && spot < hi + r : spot < hi && spot > lo - r) return true;
            }
            if (aheadStanding)
            {
                float need = 2f * r + RoomGap;
                if (forward ? ahead > lo && ahead < hi + need : ahead < hi && ahead > lo - need) return true;
            }
            return false;
        }

        /// <summary>
        /// A final spot on an access moves just outside it: to lo - margin or hi + margin (m), on the side nearer the person
        /// (person = their position along the lane), the other side when that one is off the lane [0, laneLength]. Returns
        /// false (spot kept) when the spot is not on the access or neither side fits. Same lane: never into the road.
        /// </summary>
        public static bool MoveSpot(float spot, float person, float lo, float hi, float laneLength, float margin, out float newSpot)
        {
            newSpot = spot;
            if (!(hi > lo) || !On(spot, lo, hi)) return false;
            float m = margin > 0f ? margin : 0f;
            float a = lo - m, b = hi + m;
            bool aOk = a >= 0f, bOk = b <= laneLength;
            bool preferA = person <= (lo + hi) * 0.5f;
            if (preferA ? aOk : !bOk && aOk) { newSpot = a; return true; }
            if (bOk) { newSpot = b; return true; }
            return false;
        }

        /// <summary>
        /// As <see cref="MoveSpot(float,float,float,float,float,float,out float)"/> over every access of the lane (a spot moved
        /// onto a neighbouring access moves on, in the same direction). Spans in metres. False when nothing moved or no free side.
        /// </summary>
        public static bool MoveSpot(float spot, float person, in Spans spans, float laneLength, float margin, out float newSpot)
        {
            newSpot = spot;
            int hit = spans.IndexOn(spot);
            if (hit < 0) return false;
            float lo = spans.Lo(hit), hi = spans.Hi(hit);
            if (!MoveSpot(spot, person, lo, hi, laneLength, margin, out float s)) return false;
            bool down = s < spot;
            for (int k = 0; k < Spans.Capacity; k++)
            {
                int j = spans.IndexOn(s);
                if (j < 0) { newSpot = s; return true; }
                s = down ? spans.Lo(j) - margin : spans.Hi(j) + margin;
                if (s < 0f || s > laneLength) return false;
            }
            return false;
        }

        // ---- waiting places (JR-T-047 fix 2, Technical ruling 23 Nov: a waiting queue never occupies a car access) ----

        /// <summary>The game's queue area pad: CreatureUtils.GetQueueArea radius = half the body width + 0.25 m.</summary>
        public const float QueuePad = 0.25f;

        /// <summary>Free metres between two neighbouring waiting places' queue areas (so a walker to one place never queues behind the next).</summary>
        public const float PlaceSlack = 0.1f;

        /// <summary>Most waiting places tried per person and update (both sides together); none free = no place (counted).</summary>
        public const int MaxPlaces = 48;

        private const float PlaceEps = 1e-4f;

        /// <summary>The game's queue area radius for a body of this half width (CreatureUtils.GetQueueArea 746-752).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float QueueReach(float halfWidth) => (halfWidth > 0f ? halfWidth : 0f) + QueuePad;

        /// <summary>Distance between waiting places: two queue areas plus <see cref="PlaceSlack"/>, so the areas of neighbours never touch.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float PlaceGap(float reach) => 2f * (reach > 0f ? reach : 0f) + PlaceSlack;

        /// <summary>
        /// p (m along the lane) is a waiting place: on the lane [0, laneLength] (the stop's boarding reach: RouteUtils.GetBoardingVehicle
        /// 300-321 only needs the person on a lane of the stop's edge) and at least <paramref name="margin"/> outside every access.
        /// </summary>
        public static bool IsPlace(float p, in Spans spans, float laneLength, float margin)
        {
            if (!(p >= 0f && p <= laneLength)) return false;
            for (int i = 0; i < spans.Count; i++)
                if (p > spans.Lo(i) - margin + PlaceEps && p < spans.Hi(i) + margin - PlaceEps) return false;
            return true;
        }

        /// <summary>p, or the first point below it at least margin before every access it is on or near (chained accesses skipped).</summary>
        private static float OffDown(float p, in Spans spans, float margin)
        {
            for (int k = 0; k <= Spans.Capacity; k++)
            {
                bool moved = false;
                for (int i = 0; i < spans.Count; i++)
                {
                    if (p > spans.Lo(i) - margin + PlaceEps && p < spans.Hi(i) + margin - PlaceEps) { p = spans.Lo(i) - margin; moved = true; }
                }
                if (!moved) return p;
            }
            return p;
        }

        /// <summary>As <see cref="OffDown"/>, upwards (past the far edge).</summary>
        private static float OffUp(float p, in Spans spans, float margin)
        {
            for (int k = 0; k <= Spans.Capacity; k++)
            {
                bool moved = false;
                for (int i = 0; i < spans.Count; i++)
                {
                    if (p > spans.Lo(i) - margin + PlaceEps && p < spans.Hi(i) + margin - PlaceEps) { p = spans.Hi(i) + margin; moved = true; }
                }
                if (!moved) return p;
            }
            return p;
        }

        /// <summary>Whether a waiting place is taken (the caller's view of the other waiters on the lane).</summary>
        public interface IPlaceTaken
        {
            bool Taken(float place);
        }

        /// <summary>
        /// A place's queue area [place - reach, place + reach] meets another body's area [centre - radius, centre + radius]
        /// (m along the lane): the game would queue a walker to that place behind them (CreatureCollisionIterator.ShouldQueue
        /// 468-523: the walker's target area meets the standing person's queue area), so the place is taken.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Meets(float place, float reach, float centre, float radius) =>
            centre + radius > place - reach + PlaceEps && centre - radius < place + reach - PlaceEps;

        /// <summary>Another waiter's claim on place t (they stand at other, this person at self) holds against this person unless this person is nearer to it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ClaimHolds(float t, float other, float self)
        {
            float a = other - t, b = self - t;
            return a * a <= b * b;
        }

        /// <summary>
        /// The waiting place of a waiting person (transit stop / taxi stand waiter, FindWaitingPosition, any path end on the
        /// pavement, and so also everyone queued behind them): the first FREE place nearest the stop point <paramref name="stop"/>
        /// (the game's spot) that lies outside every access by <paramref name="margin"/>, on the lane. Places run from the stop
        /// point outwards on both sides, <paramref name="gap"/> apart; a place that would fall on or near an access jumps just
        /// past it (the queue skips the drive: a gap the width of the access + margins). Nearer the stop first; a tie goes to
        /// the person's side. A side ends at the lane end (never into the road, never off the pavement): then only the other
        /// side. A person standing INSIDE an access (fix 3, re-review F2) takes the free place nearest to THEM on the side of
        /// the nearer edge (the shortest way off), unless that side has no free place (then the rule above). Returns false
        /// when no place within <see cref="MaxPlaces"/> is free on either side (the caller counts it).
        /// </summary>
        public static bool WaitingPlace<T>(float stop, float person, in Spans spans, float laneLength, float margin, float gap, ref T taken, out float place)
            where T : struct, IPlaceTaken
        {
            int inside = spans.IndexOn(person);
            if (inside >= 0)
            {
                float lo = spans.Lo(inside), hi = spans.Hi(inside);
                int side = person - lo <= hi - person ? -1 : 1;
                if (SearchPlace(person, person, spans, laneLength, margin, gap, side, ref taken, out place)) return true;
            }
            return SearchPlace(stop, person, spans, laneLength, margin, gap, 0, ref taken, out place);
        }

        /// <summary>
        /// The waiting place of a waiter held at the near edge of access [lo, hi] for longer than <see cref="WaiterEdgeSeconds"/>
        /// (fix 3, re-review F5): the first free place on the person's OWN side of it (before the near edge in the walking
        /// direction), nearest that edge; never on or across the access. False = no free place on that side (keep waiting).
        /// </summary>
        public static bool OwnSidePlace<T>(float lo, float hi, bool forward, float person, in Spans spans, float laneLength, float margin, float gap, ref T taken, out float place)
            where T : struct, IPlaceTaken
        {
            float edge = forward ? lo : hi;
            return SearchPlace(edge, person, spans, laneLength, margin, gap, forward ? -1 : 1, ref taken, out place);
        }

        /// <summary>
        /// Places from <paramref name="origin"/> outwards (side 0 = both, -1 = down only, +1 = up only), <paramref name="gap"/>
        /// apart, chained accesses jumped; the first free one, nearer the origin first, a tie to the person's side.
        /// </summary>
        private static bool SearchPlace<T>(float origin, float person, in Spans spans, float laneLength, float margin, float gap, int side, ref T taken, out float place)
            where T : struct, IPlaceTaken
        {
            place = origin;
            float g = gap > 0.05f ? gap : 0.05f;
            float m = margin > 0f ? margin : 0f;
            float d, u;
            if (IsPlace(origin, spans, laneLength, m))
            {
                if (!taken.Taken(origin)) { place = origin; return true; }
                d = OffDown(origin - g, spans, m);
                u = OffUp(origin + g, spans, m);
            }
            else
            {
                d = OffDown(origin, spans, m);
                u = OffUp(origin, spans, m);
            }
            bool personLow = person <= origin;
            for (int n = 0; n < MaxPlaces; n++)
            {
                bool dOk = side <= 0 && d >= 0f && d <= laneLength, uOk = side >= 0 && u <= laneLength && u >= 0f;
                if (!dOk && !uOk) return false;
                float dd = origin - d, du = u - origin;
                bool down = dOk && (!uOk || dd < du - PlaceEps || (dd <= du + PlaceEps && personLow));
                float c;
                if (down) { c = d; d = OffDown(d - g, spans, m); }
                else { c = u; u = OffUp(u + g, spans, m); }
                if (!taken.Taken(c)) { place = c; return true; }
            }
            return false;
        }

        /// <summary>A waiter held at an access edge this long (s, from the first hold of the episode) gives up crossing and waits on their own side (fix 3, re-review F5).</summary>
        public const float WaiterEdgeSeconds = 20f;

        /// <summary>A waiter's hold episode at this edge has run <see cref="WaiterEdgeSeconds"/>: give them a place on their own side.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WaiterGivesUp(in State s, uint frame) =>
            s.Episode != 0 && unchecked(frame - s.Start) >= WaiterEdgeSeconds * FramesPerSecond - 0.5f;

        /// <summary>Most group followers a leader reserves room for (a family; more are not reserved).</summary>
        public const int MaxGroup = 8;

        /// <summary>
        /// The queue reach of a group leader's place (fix 3, re-review F1): group followers (GroupMember) are never placed by B2,
        /// they follow their leader's spot (HumanNavigationSystem group job: a follower's path ends at the leader's lane and
        /// target), so the leader's place reserves room for them: half a place gap more on each side per follower (one place
        /// per follower, split over both sides).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float GroupReach(float reach, int followers, float gap)
        {
            int n = followers < 0 ? 0 : followers > MaxGroup ? MaxGroup : followers;
            return (reach > 0f ? reach : 0f) + n * 0.5f * (gap > 0f ? gap : 0f);
        }

        /// <summary>
        /// Counts a waiter with no free waiting place once per person (fix 3, re-review F6): true the first time. Keeps the
        /// state alive for the sweep (<see cref="State.Seen"/>).
        /// </summary>
        public static bool FirstNoPlace(ref State s, uint frame)
        {
            s.Seen = frame;
            if (s.NoPlaceCounted != 0) return false;
            s.NoPlaceCounted = 1;
            return true;
        }

        /// <summary>A kept state not judged (<see cref="State.Last"/>) nor seen (<see cref="State.Seen"/>) for more than <paramref name="frames"/>: the sweep drops it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Stale(in State s, uint frame, uint frames) => unchecked(frame - s.Last) > frames && unchecked(frame - s.Seen) > frames;

        // ---- per-person hold state ----

        public const byte KindNone = 0;
        public const byte KindGiveWay = 1;
        public const byte KindRoom = 2;

        /// <summary>
        /// Kept per person (frames are simulation frames). One hold episode = one person before one access edge
        /// (<see cref="Key"/>): its start times survive hold-kind changes, cleared holds and stale gaps (the game's own clamp
        /// holding the person at the edge, so B2 does not judge them), so the total wait is bounded per person, not per hold
        /// (review JR-T-047 F2).
        /// </summary>
        public struct State
        {
            /// <summary>The access edge the episode belongs to (the caller's key, never 0); another key starts a new episode.</summary>
            public uint Key;
            /// <summary>First hold of the episode (any kind): the overall cap <see cref="RoomMaxWaitSeconds"/> counts from here.</summary>
            public uint Start;
            /// <summary>First give-way judgement of the episode: <see cref="MaxWaitSeconds"/> counts from here.</summary>
            public uint GiveWayStart;
            public uint Last;
            public uint CommitUntil;
            public byte Kind;
            public byte Clear;
            /// <summary>Max wait ran out, or the person was handed to the game's clamp + people pass (<see cref="Defer"/>): no B2 hold for the rest of the episode.</summary>
            public byte Released;
            public byte Committed;
            public byte Episode;
            public byte GiveWayStarted;
            /// <summary>The "no waiting place" counter has counted this person (once per person, F6); kept across episodes.</summary>
            public byte NoPlaceCounted;
            /// <summary>Last frame the person was seen without a waiting place (keeps the state alive for the sweep).</summary>
            public uint Seen;
        }

        /// <summary>What happened in one judgement (for the counters).</summary>
        public enum Event
        {
            None = 0,
            /// <summary>A hold episode started (one per person and access edge).</summary>
            HoldStart = 1,
            /// <summary>The max wait ran out: the game's behaviour until the person has passed.</summary>
            MaxWait = 2,
            /// <summary>A hold ended on clear judgements (the person is committed).</summary>
            Cleared = 3,
        }

        /// <summary>A state not judged for this many frames is stale: hold streak and commit start over (the episode start does not, at the same key).</summary>
        public const uint StaleFrames = 64u;

        /// <summary>A new episode for another access edge (or a fresh state).</summary>
        private static void NewEpisode(ref State s, uint key)
        {
            byte np = s.NoPlaceCounted;
            uint seen = s.Seen;
            s = default;
            s.Key = key;
            s.NoPlaceCounted = np;
            s.Seen = seen;
        }

        /// <summary>Waited past a cap: overall <see cref="RoomMaxWaitSeconds"/> since the first hold, or <see cref="MaxWaitSeconds"/> since the first give-way while busy.</summary>
        private static bool Expired(in State s, bool busy, uint frame, bool capped)
        {
            if (!capped) return false;
            if (unchecked(frame - s.Start) >= RoomMaxWaitSeconds * FramesPerSecond - 0.5f) return true;
            return busy && s.GiveWayStarted != 0 && unchecked(frame - s.GiveWayStart) >= MaxWaitSeconds * FramesPerSecond - 0.5f;
        }

        /// <summary>
        /// One judgement of a person before an access edge (key != 0, the same for the same lane, access and walking direction):
        /// busy = a car does not leave the gap, roomShort = no room past it. fresh = the kept state was judged within
        /// <see cref="StaleFrames"/>. Returns whether to hold now. The total time from the first hold to the last is at most
        /// <see cref="RoomMaxWaitSeconds"/>, of it at most <see cref="MaxWaitSeconds"/> from the first give-way, per person and
        /// access edge, whatever the kind changes or gaps in between.
        /// </summary>
        public static bool Step(ref State s, bool fresh, uint key, bool busy, bool roomShort, uint frame, out Event ev) =>
            Step(ref s, fresh, key, busy, roomShort, frame, true, out ev);

        /// <summary>
        /// As <see cref="Step(ref State,bool,uint,bool,bool,uint,out Event)"/>; capped = false for a WAITING person (stop / taxi
        /// waiter, waiting position, path end): no max wait, they wait anyway (Technical ruling 23 Nov). The caps stay for people
        /// walking through.
        /// </summary>
        public static bool Step(ref State s, bool fresh, uint key, bool busy, bool roomShort, uint frame, bool capped, out Event ev)
        {
            ev = Event.None;
            if (s.Key != key) NewEpisode(ref s, key);
            else if (!fresh)
            {
                // same access edge, not judged for a while (the game's clamp held them at the edge): the episode goes on,
                // only the hold streak and the commit start over
                s.Kind = KindNone;
                s.Clear = 0;
                s.Committed = 0;
            }
            s.Last = frame;
            if (s.Released != 0) return false;
            bool want = busy || roomShort;
            if (want)
            {
                if (s.Kind == KindNone && s.Committed != 0 && unchecked((int)(s.CommitUntil - frame)) > 0) return false;
                s.Committed = 0;
                bool first = s.Episode == 0;
                if (first) { s.Episode = 1; s.Start = frame; }
                if (busy && s.GiveWayStarted == 0) { s.GiveWayStarted = 1; s.GiveWayStart = frame; }
                if (Expired(s, busy, frame, capped))
                {
                    s.Released = 1;
                    s.Kind = KindNone;
                    ev = Event.MaxWait;
                    return false;
                }
                s.Kind = busy ? KindGiveWay : KindRoom;
                s.Clear = 0;
                if (first) ev = Event.HoldStart;
                return true;
            }
            if (s.Kind == KindNone)
            {
                if (s.Committed != 0 && unchecked((int)(s.CommitUntil - frame)) <= 0) s.Committed = 0;
                return false;
            }
            if (++s.Clear >= ClearUpdates)
            {
                s.Kind = KindNone;
                s.Clear = 0;
                s.Committed = 1;
                s.CommitUntil = unchecked(frame + (uint)(CommitSeconds * FramesPerSecond));
                ev = Event.Cleared;
                return false;
            }
            return true;
        }

        /// <summary>
        /// The person stands at the edge of this access while the game's own clamp holds them (target at the edge, not judged):
        /// keeps a live episode of the same key fresh, so the sweep and the stale gap never restart its wait. Returns whether
        /// the state changed (the caller writes it back).
        /// </summary>
        public static bool Touch(ref State s, uint key, uint frame)
        {
            if (s.Key != key || (s.Episode == 0 && s.Released == 0)) return false;
            s.Last = frame;
            return true;
        }

        /// <summary>
        /// The person is held at this access by a standing vehicle (the game's crossing clamp; the people pass, PeoplePassSystem,
        /// lets them through after its wait). B2 hands the person over for the rest of the episode (Released), so it never
        /// re-holds a person the people pass has released (review JR-T-047 F6).
        /// </summary>
        public static void Defer(ref State s, uint key, uint frame)
        {
            if (s.Key != key) NewEpisode(ref s, key);
            s.Released = 1;
            s.Kind = KindNone;
            s.Last = frame;
        }

        /// <summary>The episode key of one access edge: lane entity (index, version), the span index and the walking direction; never 0.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint EdgeKey(int laneIndex, int laneVersion, int span, bool forward)
        {
            unchecked
            {
                uint h = (uint)laneIndex * 0x9E3779B1u ^ (uint)laneVersion * 0x85EBCA77u ^ (uint)(span * 2 + (forward ? 1 : 0)) * 0xC2B2AE3Du;
                h ^= h >> 15;
                return h == 0u ? 1u : h;
            }
        }

        /// <summary>Whether a kept state is fresh at <paramref name="frame"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Fresh(bool has, in State s, uint frame) => has && unchecked(frame - s.Last) <= StaleFrames;

        /// <summary>Up to <see cref="Capacity"/> access spans of one lane (lo &lt; hi, any unit), plain fields (Burst).</summary>
        public struct Spans
        {
            public const int Capacity = MaxAccesses;
            public int Count;
            public float Lo0, Hi0, Lo1, Hi1, Lo2, Hi2, Lo3, Hi3;

            public bool Add(float lo, float hi)
            {
                if (!(hi > lo) || Count >= Capacity) return false;
                switch (Count)
                {
                    case 0: Lo0 = lo; Hi0 = hi; break;
                    case 1: Lo1 = lo; Hi1 = hi; break;
                    case 2: Lo2 = lo; Hi2 = hi; break;
                    default: Lo3 = lo; Hi3 = hi; break;
                }
                Count++;
                return true;
            }

            public float Lo(int i) => i == 0 ? Lo0 : i == 1 ? Lo1 : i == 2 ? Lo2 : Lo3;
            public float Hi(int i) => i == 0 ? Hi0 : i == 1 ? Hi1 : i == 2 ? Hi2 : Hi3;

            /// <summary>The first span containing p, or -1.</summary>
            public int IndexOn(float p)
            {
                for (int i = 0; i < Count; i++) if (On(p, Lo(i), Hi(i))) return i;
                return -1;
            }

            /// <summary>
            /// The span the person walks into next: the nearest one whose near edge lies ahead of p (within the edge tolerance),
            /// walking forward (towards larger values) or back. -1 = none.
            /// </summary>
            public int NextAhead(float p, bool forward, float tolerance)
            {
                int best = -1;
                float bestEdge = 0f;
                for (int i = 0; i < Count; i++)
                {
                    float lo = Lo(i), hi = Hi(i);
                    if (forward ? p > lo + tolerance : p < hi - tolerance) continue;
                    float edge = forward ? lo : hi;
                    if (best < 0 || (forward ? edge < bestEdge : edge > bestEdge)) { best = i; bestEdge = edge; }
                }
                return best;
            }
        }
    }

    /// <summary>JR-T-047 (B2): the always-on counters (slots of the system's counter array) and their log / why text.</summary>
    public static class AccessClearCounts
    {
        /// <summary>Person-updates (16 frames each) of a person standing (&lt; 0.1 m/s) on an access overlap.</summary>
        public const int PeopleStanding = 0;
        /// <summary>Car-updates of a car standing on an access lane whose blocker is a person on that access (B1 floor / game stop).</summary>
        public const int CarStepsHeld = 1;
        /// <summary>Give-way hold episodes (a car could reach the access).</summary>
        public const int GiveWayHolds = 2;
        /// <summary>Room hold episodes (no room past the access).</summary>
        public const int RoomHolds = 3;
        /// <summary>Person-updates held by B2 (either kind).</summary>
        public const int HeldUpdates = 4;
        /// <summary>Max-wait releases (give-way 20 s or room 60 s ran out: the game's behaviour).</summary>
        public const int MaxWaitReleases = 5;
        /// <summary>Waiting places given (a waiter's spot on or near an access, or taken by another waiter, set to a free place).</summary>
        public const int SpotsMoved = 6;
        /// <summary>Of <see cref="SpotsMoved"/>: transit stop / taxi stand waiters.</summary>
        public const int StopSpotsMoved = 7;
        /// <summary>People judged on a pavement lane with an access overlap (person-updates: the cost driver).</summary>
        public const int PeopleOnAccessLanes = 8;
        /// <summary>Overlap buffers read (person-updates on any pavement lane: the base cost).</summary>
        public const int OverlapReads = 9;
        /// <summary>Car cap hits (more than MaxCars read: the person waits).</summary>
        public const int CapHits = 10;
        /// <summary>Waiting persons with no free waiting place on either side of the lane (<see cref="AccessClear.WaitingPlace"/> false), once per person (F6).</summary>
        public const int NoPlace = 11;
        /// <summary>Place-check cap hits (person-updates): the other-waiter list was full or the lane had more people than read, so a place may look free (F3).</summary>
        public const int PlaceCapHits = 12;
        /// <summary>Waiters held at an access edge for <see cref="AccessClear.WaiterEdgeSeconds"/> who got a place on their own side instead (F5).</summary>
        public const int OwnSidePlaces = 13;
        public const int Count = 14;

        /// <summary>
        /// "people at building accesses: standing N, car-steps held by a person N, give-way holds N, room holds N, held N,
        /// max-wait releases N, spots moved N (stop waiters N)"; rule on/off appended.
        /// </summary>
        public static string Format(long[] d, bool ruleOn)
        {
            if (d == null || d.Length < Count) return "people at building accesses: n/a";
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            return "people at building accesses: standing " + d[PeopleStanding].ToString(ci)
                + ", car-steps held by a person " + d[CarStepsHeld].ToString(ci)
                + ", give-way holds " + d[GiveWayHolds].ToString(ci)
                + ", room holds " + d[RoomHolds].ToString(ci)
                + ", held updates " + d[HeldUpdates].ToString(ci)
                + ", max-wait releases " + d[MaxWaitReleases].ToString(ci)
                + ", spots moved " + d[SpotsMoved].ToString(ci) + " (stop waiters " + d[StopSpotsMoved].ToString(ci) + ")"
                + ", no waiting place " + d[NoPlace].ToString(ci)
                + ", scanned " + d[PeopleOnAccessLanes].ToString(ci) + "/" + d[OverlapReads].ToString(ci)
                + (d[OwnSidePlaces] > 0 ? ", own-side places " + d[OwnSidePlaces].ToString(ci) : "")
                + (d[CapHits] > 0 ? ", car cap hits " + d[CapHits].ToString(ci) : "")
                + (d[PlaceCapHits] > 0 ? ", place cap hits " + d[PlaceCapHits].ToString(ci) : "")
                + (ruleOn ? " (keep accesses clear: on)" : " (keep accesses clear: off, counting only)");
        }

        /// <summary>Whether any counted slot (not the scan counts) moved: worth a log line.</summary>
        public static bool Any(long[] d)
        {
            if (d == null || d.Length < Count) return false;
            for (int i = 0; i < PeopleOnAccessLanes; i++) if (d[i] != 0) return true;
            return d[NoPlace] != 0 || d[PlaceCapHits] != 0 || d[OwnSidePlaces] != 0;
        }
    }
}
