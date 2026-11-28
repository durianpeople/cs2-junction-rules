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
    ///   at walking speed). A standing car holds them only while it WAITS at the access for people on that crossing (JR-T-052,
    ///   <see cref="CarWaiting"/>). At most <see cref="MaxWaitSeconds"/>, then the game's behaviour
    ///   (people walking through; a waiter has no max wait).</item>
    /// <item>Keep it clear (people walking through): a person who would come to rest on the access (the person ahead they queue
    ///   behind stands on it or too close past it) waits before it until there is room past it.</item>
    /// <item>Only a waiter on an access moves (JR-T-051, owner ruling 23 Nov 2026, replacing the JR-T-047 fix 2 places): a WAITING
    ///   person (transit stop / taxi stand waiter, FindWaitingPosition, any path end on the pavement, queue and group followers)
    ///   whose spot lies on a car access (incl. <see cref="SpotMargin"/>) goes to the nearest free place just off it, either side,
    ///   same pavement lane (<see cref="OffAccessPlace"/>). Every other waiter keeps the game's own spot and bunching. A waiter
    ///   standing on the access walks off (never trapped). No max wait for waiters.</item>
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

        // ---- JR-T-052 (JR 1.6.2, owner 23 Nov 2026: "pedestrians don't give way enough"): a car WAITING at an access ----

        /// <summary>
        /// Metres before the overlap start (car front to the access lane's overlap with the pavement, along the car's path) within
        /// which a car standing for people counts as waiting AT the access. Live (school gate, Lowrite Avenue, 23 Nov): cars stood
        /// with their front about 0.5-2.5 m before the walkers; a car queued behind another stands 5 m+ back (and its blocker is
        /// that car, not a person).
        /// </summary>
        public const float WaitReach = 4f;

        /// <summary>
        /// The car's binding reason is people on THIS crossing: its Blocker is a person (the game's pedestrian check, why
        /// stock_pedestrian, or the B1 floor) whose current lane is this pavement lane or another pedestrian lane over the same
        /// access lane. Anything else (exit give-way G7, exit box room, car ahead, signal, no blocker) = not held by people.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HeldByPersonOnCrossing(bool blockerIsPerson, bool blockerOnThisCrossing) => blockerIsPerson && blockerOnThisCrossing;

        /// <summary>
        /// JR-T-047 said "a standing car never holds them" (G11's CarBlocks needs 0.5 m/s): a car that stopped at the gate for a
        /// stream of people then waited for the whole stream. Now a STANDING (or near-standing: below G11's 0.5 m/s, the exact
        /// complement of <see cref="CarBlocks"/>) car whose path takes this access lane, front at or before the overlap start
        /// (gap &gt;= 0: a car standing ON the crossing is the game's clamp + the people pass, 0.3.6) and within
        /// <see cref="WaitReach"/>, and whose binding reason is people on this crossing (<see cref="HeldByPersonOnCrossing"/>),
        /// holds people still before the access, so those on it clear and the car goes. Way out (in the lot) and way in (from
        /// the road) alike.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CarWaiting(float gap, float speed, bool pathTakesAccess, bool heldByPersonOnCrossing) =>
            pathTakesAccess && heldByPersonOnCrossing && speed < UnmarkedCrossing.StandingSpeed && speed > -UnmarkedCrossing.StandingSpeed
            && gap >= 0f && gap <= WaitReach;

        /// <summary>
        /// A car seen on a lane FEEDING the access (way out: the lot's own lane; the game lists a car only on its current lane, so
        /// the access lane's objects never hold a car waiting in the lot): it counts when it waits for people on this crossing
        /// (<see cref="CarWaiting"/>), or when it moves and G11's <see cref="CarBlocks"/> says it reaches the access in time, but
        /// only within <see cref="WaitReach"/> of the overlap (the car that waited and now pulls away; farther lot traffic is not
        /// read). Out: waiting = the hold is for a waiting car (counters).
        /// </summary>
        public static bool FeederCarCounts(float gap, float speed, float braking, float clearTime, bool pathTakesAccess, bool heldByPersonOnCrossing, out bool waiting)
        {
            waiting = CarWaiting(gap, speed, pathTakesAccess, heldByPersonOnCrossing);
            if (waiting) return true;
            if (!pathTakesAccess || !(gap >= 0f) || gap > WaitReach) return false;
            return CarBlocks(gap, speed, braking, clearTime);
        }

        /// <summary>Half size (m) of the moving-object search box around the overlap point for feeding cars: reach + a car's length.</summary>
        public const float FeederSearch = WaitReach + 6f;

        /// <summary>Most moving objects read from one feeder search (more: not read).</summary>
        public const int MaxFeeders = 16;

        /// <summary>
        /// Counts a person held for a waiting car once per hold episode (the "people held for a waiting car" counter): true the
        /// first time in this episode.
        /// </summary>
        public static bool FirstWaitingCarHold(ref State s)
        {
            if (s.WaitCarCounted != 0) return false;
            s.WaitCarCounted = 1;
            return true;
        }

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

        // ---- waiting places (JR-T-051, owner ruling 23 Nov 2026: B2 moves ONLY a waiter whose spot lies on a car access) ----

        /// <summary>The game's queue area pad: CreatureUtils.GetQueueArea radius = half the body width + 0.25 m.</summary>
        public const float QueuePad = 0.25f;

        /// <summary>Free metres between two neighbouring moved waiters' queue areas (so a walker to one place never queues behind the next).</summary>
        public const float PlaceSlack = 0.1f;

        /// <summary>Most steps tried per side when looking for a free place past the people already standing there; none = no place (counted).</summary>
        public const int MaxPlaces = 64;

        private const float PlaceEps = 1e-4f;

        /// <summary>The game's queue area radius for a body of this half width (CreatureUtils.GetQueueArea 746-752).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float QueueReach(float halfWidth) => (halfWidth > 0f ? halfWidth : 0f) + QueuePad;

        /// <summary>
        /// Distance between two standing waiters' centres when their queue areas just do not meet: two queue areas plus
        /// <see cref="PlaceSlack"/>. This is the game's own queue density (CreatureCollisionIterator 296-299: a walker queues to a
        /// stop within its size + the other's half width + 0.5 m = two queue areas) plus 0.1 m: 1.1 m for a 0.5 m wide body.
        /// Used for the room a group leader reserves (<see cref="GroupReach"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float PlaceGap(float reach) => 2f * (reach > 0f ? reach : 0f) + PlaceSlack;

        /// <summary>
        /// p (m along the lane) is a waiting place: on the lane [0, laneLength] (the stop's boarding reach: RouteUtils.GetBoardingVehicle
        /// 300-321 only needs the person on a lane of the stop's edge) and at least <paramref name="margin"/> outside every access.
        /// </summary>
        public static bool IsPlace(float p, in Spans spans, float laneLength, float margin)
        {
            if (!(p >= 0f && p <= laneLength)) return false;
            return NearAccess(p, spans, margin) < 0;
        }

        /// <summary>The access p lies on or within <paramref name="margin"/> of (the first one), or -1: a spot B2 moves (owner ruling 23 Nov, incl. the margin).</summary>
        public static int NearAccess(float p, in Spans spans, float margin)
        {
            for (int i = 0; i < spans.Count; i++)
                if (p > spans.Lo(i) - margin + PlaceEps && p < spans.Hi(i) + margin - PlaceEps) return i;
            return -1;
        }

        /// <summary>p, or the first point below it at least margin before every access it is on or near (accesses whose margins touch count as one).</summary>
        private static float OffDown(float p, in Spans spans, float margin)
        {
            for (int k = 0; k <= Spans.Capacity; k++)
            {
                int i = NearAccess(p, spans, margin);
                if (i < 0) return p;
                p = spans.Lo(i) - margin;
            }
            return p;
        }

        /// <summary>As <see cref="OffDown"/>, upwards (past the far edge).</summary>
        private static float OffUp(float p, in Spans spans, float margin)
        {
            for (int k = 0; k <= Spans.Capacity; k++)
            {
                int i = NearAccess(p, spans, margin);
                if (i < 0) return p;
                p = spans.Hi(i) + margin;
            }
            return p;
        }

        /// <summary>
        /// The caller's view of the bodies a moved waiter must not be put on (people standing beside the access, other moved
        /// waiters' places). Taken: the place's queue area meets one of them; past = the first point in direction dir (-1 / +1)
        /// where it no longer meets the ones it met (the caller steps there and asks again).
        /// </summary>
        public interface IPlaceTaken
        {
            bool Taken(float place, int dir, out float past);
        }

        /// <summary>
        /// A place's queue area [place - reach, place + reach] meets another body's area [centre - radius, centre + radius]
        /// (m along the lane): the game would queue a walker to that place behind them (CreatureCollisionIterator.ShouldQueue
        /// 468-523: the walker's target area meets the standing person's queue area), so the place is taken.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Meets(float place, float reach, float centre, float radius) =>
            centre + radius > place - reach + PlaceEps && centre - radius < place + reach - PlaceEps;

        /// <summary>
        /// For an <see cref="IPlaceTaken"/>: when place (reach) meets the area (centre, radius), widens past to the first point in dir
        /// clear of it (+ <see cref="PlaceSlack"/>). Returns whether it met.
        /// </summary>
        public static bool MeetsPast(float place, float reach, float centre, float radius, int dir, ref float past)
        {
            if (!Meets(place, reach, centre, radius)) return false;
            float clear = centre + (dir < 0 ? -1f : 1f) * (radius + reach + PlaceSlack);
            if (dir < 0 ? clear < past : clear > past) past = clear;
            return true;
        }

        /// <summary>
        /// The place where a waiter whose spot lies on an access (or within <paramref name="margin"/> of it) waits instead
        /// (JR-T-051, owner ruling 23 Nov 2026): the nearest FREE place just off that access, on either side, on the same
        /// pavement lane (never into the road). Each side starts at the edge + margin (accesses whose margins touch are left as
        /// one) and steps outwards past the people already standing there and the other moved waiters' places (dense: the
        /// game's queue spacing, not a grid). A side ends at the lane end or at another access (never on another access).
        /// The free place nearer the PERSON wins (a waiter standing on the access: the shortest way off; one walking to a spot
        /// on the drive: their own side, no crossing just to wait); tie: nearer the spot, then the lower side.
        /// closedSide (-1 / +1, 0 = none): a side the game keeps queueing this waiter towards (the caller's choice; it is used
        /// only when the other side has no free place). Returns false when the spot is off every access (keep the game's spot).
        /// free = false: no free place on either side: place = the nearer edge point anyway (counted as "no waiting place"),
        /// or the spot when neither edge point is on the lane.
        /// </summary>
        public static bool OffAccessPlace<T>(float spot, float person, in Spans spans, float laneLength, float margin, int closedSide, ref T taken, out float place, out bool free)
            where T : struct, IPlaceTaken
        {
            place = spot;
            free = true;
            float m = margin > 0f ? margin : 0f;
            if (NearAccess(spot, spans, m) < 0) return false;
            float d0 = OffDown(spot, spans, m), u0 = OffUp(spot, spans, m);
            bool dOk = SideFree(d0, -1, spans, laneLength, m, ref taken, out float d);
            bool uOk = SideFree(u0, 1, spans, laneLength, m, ref taken, out float u);
            if (closedSide < 0 && uOk) dOk = false;
            if (closedSide > 0 && dOk) uOk = false;
            if (dOk || uOk)
            {
                bool down = dOk && (!uOk || Prefer(d, u, person, spot));
                place = down ? d : u;
                return true;
            }
            free = false;
            bool d0In = d0 >= 0f && d0 <= laneLength, u0In = u0 >= 0f && u0 <= laneLength;
            if (!d0In && !u0In) return true;
            place = d0In && (!u0In || Prefer(d0, u0, person, spot)) ? d0 : u0;
            return true;
        }

        /// <summary>The lower candidate a wins over the upper b: nearer the person; tie nearer the spot; tie the lower.</summary>
        private static bool Prefer(float a, float b, float person, float spot)
        {
            float pa = person - a, pb = b - person;
            pa = pa < 0f ? -pa : pa; pb = pb < 0f ? -pb : pb;
            if (pa < pb - PlaceEps) return true;
            if (pb < pa - PlaceEps) return false;
            float sa = spot - a, sb = b - spot;
            sa = sa < 0f ? -sa : sa; sb = sb < 0f ? -sb : sb;
            return sa <= sb + PlaceEps;
        }

        /// <summary>From c (already off the access) outwards in dir: the first point the taken view leaves free; false at the lane end or another access.</summary>
        private static bool SideFree<T>(float c, int dir, in Spans spans, float laneLength, float margin, ref T taken, out float place)
            where T : struct, IPlaceTaken
        {
            place = c;
            for (int n = 0; n < MaxPlaces; n++)
            {
                if (!(c >= 0f && c <= laneLength)) return false;
                if (NearAccess(c, spans, margin) >= 0) return false;   // the side ends at another access: never on it
                if (!taken.Taken(c, dir, out float past)) { place = c; return true; }
                float step = (past - c) * dir;
                c = step > 0.01f ? past : c + dir * 0.01f;
            }
            return false;
        }

        /// <summary>
        /// The waiting place of a waiter held at the near edge of access [lo, hi] for longer than <see cref="WaiterEdgeSeconds"/>
        /// (fix 3, re-review F5): the first free place on the person's OWN side of it (before the near edge in the walking
        /// direction), nearest that edge; never on or across the access. False = no free place on that side (keep waiting).
        /// </summary>
        public static bool OwnSidePlace<T>(float lo, float hi, bool forward, in Spans spans, float laneLength, float margin, ref T taken, out float place)
            where T : struct, IPlaceTaken
        {
            float m = margin > 0f ? margin : 0f;
            float start = forward ? OffDown(lo - m, spans, m) : OffUp(hi + m, spans, m);
            return SideFree(start, forward ? -1 : 1, spans, laneLength, m, ref taken, out place);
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
            /// <summary>JR-T-052: this episode already counted as "people held for a waiting car".</summary>
            public byte WaitCarCounted;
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

        /// <summary>
        /// JR-T-051b (main ruling 23 Nov 2026, JR 1.6.1): the drive itself is kept clear, not only the game's overlap. The game's
        /// overlap (LaneOverlapSystem.FindOverlapRange) shrinks each lane to a 0.4 x width tube, so a 3 m drive covers ~2.7 m of a
        /// 2 m pavement. Every access span is widened on each side by half its car lane's own width (NetLaneData.m_Width; the in
        /// and out lane of one drive: the wider), clamped to the lane [0, len]; spans that then touch or overlap merge into one
        /// (union). Any span unit: curve deltas (metresPerUnit = lane length, end = 1) or metres (1, lane length). Read by
        /// every consumer (places, give-way, room, counters); the B1 car side reads its own car range and is not changed.
        /// </summary>
        /// <param name="spans">Raw spans (merged per drive).</param>
        /// <param name="halfWidths">Per span: half the access car lane width (m); index as <paramref name="spans"/>.</param>
        /// <param name="metresPerUnit">Metres per span unit (the lane length for curve deltas; 1 for metres).</param>
        /// <param name="end">The lane end in span units (1 for curve deltas; the lane length for metres).</param>
        public static Spans Widened(in Spans spans, in HalfWidths halfWidths, float metresPerUnit, float end)
        {
            var w = default(Spans);
            if (!(metresPerUnit > 0f)) return spans;
            for (int i = 0; i < spans.Count; i++)
            {
                float pad = halfWidths.Get(i) > 0f ? halfWidths.Get(i) / metresPerUnit : 0f;
                float lo = spans.Lo(i) - pad, hi = spans.Hi(i) + pad;
                if (lo < 0f) lo = 0f;
                if (hi > end) hi = end;
                if (!(hi > lo)) continue;
                // union with every widened span it now meets (it may bridge two)
                bool merged = true;
                while (merged)
                {
                    merged = false;
                    for (int k = 0; k < w.Count; k++)
                    {
                        if (lo > w.Hi(k) || hi < w.Lo(k)) continue;
                        if (w.Lo(k) < lo) lo = w.Lo(k);
                        if (w.Hi(k) > hi) hi = w.Hi(k);
                        w.RemoveAt(k);
                        merged = true;
                        break;
                    }
                }
                w.Add(lo, hi);
            }
            return w;
        }

        /// <summary>
        /// JR-T-051c (Technical, within main's 23 Nov ruling): the widening (<see cref="Widened"/>) is for WHERE PEOPLE STAND (places,
        /// standing counters, room); give-way is judged on the game's own (unwidened) car span. The next car span ahead of p
        /// (<paramref name="game"/>, metres) decides "never trap": a person past its near edge (incl. the edge tolerance) is never held,
        /// a person in the widened strip but not yet on it is still judged like one before the access. Returns that game span's index
        /// (-1 = none ahead or already on it). Out: [lo, hi] = the span the person is held / judged at: the widened span over the car
        /// span while the person is still before it (they stop off the drive), else the car span itself (held at its edge inside the
        /// strip); [wlo, whi] = the widened span over the car span (room past the access, own-side places); beforeWide = the person is
        /// still before the widened span ([lo, hi] = [wlo, whi]).
        /// </summary>
        public static int GiveWaySpan(float p, bool forward, in Spans game, in Spans wide, out float lo, out float hi, out float wlo, out float whi, out bool beforeWide)
        {
            lo = hi = wlo = whi = 0f;
            beforeWide = false;
            int j = game.NextAhead(p, forward, EdgeTolerance);
            if (j < 0) return -1;
            float glo = game.Lo(j), ghi = game.Hi(j);
            if (!BeforeAccess(p, glo, ghi, forward)) return -1;
            wlo = glo; whi = ghi;
            for (int k = 0; k < wide.Count; k++)
            {
                if (wide.Lo(k) > glo || wide.Hi(k) < ghi) continue;
                wlo = wide.Lo(k); whi = wide.Hi(k);
                break;
            }
            beforeWide = BeforeAccess(p, wlo, whi, forward);
            if (beforeWide) { lo = wlo; hi = whi; }
            else { lo = glo; hi = ghi; }
            return j;
        }

        /// <summary>
        /// JR-T-051c: a moving car on the access's own car span (m along the car lane: its front past the overlap start, its rear
        /// not past the overlap end). The game's clamp (CheckOverlapLane) stops a person at the car span's edge for it, which is
        /// inside the widened strip; a person still before the widened span is held at the widened edge for it instead (B2
        /// give-way). A standing car is left to the people pass (as <see cref="CarBlocks"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CarOnSpan(float front, float rear, float start, float end, float speed) =>
            (speed >= StandingSpeed || speed <= -StandingSpeed) && front >= start && rear <= end;

        /// <summary>
        /// JR-T-051c: the queue flip (closedSide of <see cref="OffAccessPlace"/>) applies only to a waiter the game queues ON the car
        /// span (<paramref name="game"/>, m). One queued in the widened strip off the car span (people now stop at the car span's
        /// edge inside the strip) leaves by the side nearer to them: flipping them across the car span fought the own-side place
        /// (F5) and swapped their side every update. Returns the side to close (-1 / +1, 0 = none).
        /// </summary>
        public static int ClosedSide(bool queued, float target, float person, float queueAhead, in Spans wide, in Spans game, float laneLength)
        {
            if (!queued || !IsPlace(target, wide, laneLength, SpotMargin)) return 0;
            if (NearAccess(person, game, 0f) < 0) return 0;
            return queueAhead > person ? 1 : -1;
        }

        /// <summary>JR-T-051b: per access span (index as <see cref="Spans"/>), half its car lane's width in metres (the widest lane over it).</summary>
        public struct HalfWidths
        {
            public float W0, W1, W2, W3;

            public float Get(int i) => i == 0 ? W0 : i == 1 ? W1 : i == 2 ? W2 : W3;

            /// <summary>Keeps the wider of the stored half width and <paramref name="w"/> for span i.</summary>
            public void Max(int i, float w)
            {
                if (!(w > Get(i))) return;
                switch (i)
                {
                    case 0: W0 = w; break;
                    case 1: W1 = w; break;
                    case 2: W2 = w; break;
                    default: W3 = w; break;
                }
            }
        }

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

            /// <summary>Sets span i (i &lt; Count).</summary>
            public void Set(int i, float lo, float hi)
            {
                switch (i)
                {
                    case 0: Lo0 = lo; Hi0 = hi; break;
                    case 1: Lo1 = lo; Hi1 = hi; break;
                    case 2: Lo2 = lo; Hi2 = hi; break;
                    default: Lo3 = lo; Hi3 = hi; break;
                }
            }

            /// <summary>Removes span i (the later ones move down one).</summary>
            public void RemoveAt(int i)
            {
                if (i < 0 || i >= Count) return;
                for (int k = i; k < Count - 1; k++) Set(k, Lo(k + 1), Hi(k + 1));
                Count--;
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
        /// <summary>
        /// Car-updates of a car standing ON an access lane whose blocker is a person STANDING on that access (B1 floor / game stop).
        /// A car waiting before the pavement (in the lot, or on the road) for people walking across is not counted here (JR-T-052:
        /// see <see cref="WaitingCarHolds"/> / <see cref="WaitingCarUpdates"/>).
        /// </summary>
        public const int CarStepsHeld = 1;
        /// <summary>Give-way hold episodes (a car could reach the access).</summary>
        public const int GiveWayHolds = 2;
        /// <summary>Room hold episodes (no room past the access).</summary>
        public const int RoomHolds = 3;
        /// <summary>Person-updates held by B2 (either kind).</summary>
        public const int HeldUpdates = 4;
        /// <summary>Max-wait releases (give-way 20 s or room 60 s ran out: the game's behaviour).</summary>
        public const int MaxWaitReleases = 5;
        /// <summary>Waiters moved off an access (JR-T-051: only a spot on an access or within its margin; nobody else is moved).</summary>
        public const int SpotsMoved = 6;
        /// <summary>Of <see cref="SpotsMoved"/>: transit stop / taxi stand waiters.</summary>
        public const int StopSpotsMoved = 7;
        /// <summary>People judged on a pavement lane with an access overlap (person-updates: the cost driver).</summary>
        public const int PeopleOnAccessLanes = 8;
        /// <summary>Overlap buffers read (person-updates on any pavement lane: the base cost).</summary>
        public const int OverlapReads = 9;
        /// <summary>Car cap hits (more than MaxCars read: the person waits).</summary>
        public const int CapHits = 10;
        /// <summary>Waiters on an access with no free place just off it on either side (<see cref="AccessClear.OffAccessPlace"/> free = false: moved to the nearer edge anyway), once per person (F6).</summary>
        public const int NoPlace = 11;
        /// <summary>Place-check cap hits (on-access moves only): the lane had more people than read, so a place may look free (F3).</summary>
        public const int PlaceCapHits = 12;
        /// <summary>Waiters held at an access edge for <see cref="AccessClear.WaiterEdgeSeconds"/> who got a place on their own side instead (F5).</summary>
        public const int OwnSidePlaces = 13;
        /// <summary>JR-T-052: hold episodes (per person and access edge) in which a car WAITING at the access for people on it held the person.</summary>
        public const int WaitingCarHolds = 14;
        /// <summary>JR-T-052: person-updates held for a waiting car (of <see cref="HeldUpdates"/>).</summary>
        public const int WaitingCarUpdates = 15;
        /// <summary>JR-T-052: moving-object searches for cars on a lane feeding an access (the new cost driver; only for a person about to step on with no car seen yet).</summary>
        public const int FeederSearches = 16;
        /// <summary>JR-T-053: corridor hold episodes (per walker and access): a walker held at the edge of a closed access corridor.</summary>
        public const int CorridorHolds = 17;
        /// <summary>JR-T-053: walker-updates held at a corridor edge (not in <see cref="HeldUpdates"/>).</summary>
        public const int CorridorHeldUpdates = 18;
        /// <summary>JR-T-053: corridor clear-waits: walker-updates inside a closed corridor (the car waits for them to clear it; never held).</summary>
        public const int CorridorClearWaits = 19;
        /// <summary>JR-T-053: walkers who ENTERED an occupied (closed) corridor (judged outside it, then inside within 64 frames): the failure count.</summary>
        public const int CorridorEntered = 20;
        /// <summary>JR-T-053: corridor max-wait releases (20 s give-way / 60 s per walker ran out: the game's behaviour).</summary>
        public const int CorridorMaxWaitReleases = 21;
        /// <summary>JR-T-053: corridors built (one per access lane and frame: the car path read; the new cost driver).</summary>
        public const int CorridorsBuilt = 22;
        /// <summary>JR-T-053: walker route judgements against a corridor (walker-updates; the per-walker cost).</summary>
        public const int CorridorJudged = 23;
        /// <summary>JR-T-053b (review F1): walker-updates held where they stand in a corridor's margin (their route runs on into the car's body path).</summary>
        public const int CorridorMarginHolds = 24;
        /// <summary>JR-T-053b (review F2): walkers whose accesses were found only by the proximity search (a building's own path / a side-connection lane with no access overlap): the live answer which case a gate path is.</summary>
        public const int CorridorNearFound = 25;
        /// <summary>JR-T-053b (review F2): proximity searches (one moving-object search per lane and frame; cost).</summary>
        public const int CorridorNearSearches = 26;
        /// <summary>JR-T-053b (review F6): corridor car searches that hit a car cap (MaxCars on a lane / MaxFeeders): a closing car may be unread (corridor treated open).</summary>
        public const int CorridorCapHits = 27;
        /// <summary>JR-T-053c (re-review R1): walker-updates let on because they stand in the span the closing car's own pedestrian test stops it for (B1 / G23; never held there).</summary>
        public const int CorridorStopSpanFree = 28;
        /// <summary>JR-T-053c (re-review L1): proximity searches skipped by the pre-gate (no access lane of the lane's road within reach).</summary>
        public const int CorridorNearSkipped = 29;
        /// <summary>JR-T-058: of <see cref="CorridorHolds"/>: holds at a ROUTE corridor inside a lot / building (an access on a road).</summary>
        public const int CorridorHoldsLot = 30;
        /// <summary>JR-T-058: of <see cref="CorridorHolds"/>: holds at any corridor of an access on a pedestrian street.</summary>
        public const int CorridorHoldsPedStreet = 31;
        /// <summary>JR-T-058: of <see cref="CorridorEntered"/>: walkers entering an occupied route corridor in a lot / building.</summary>
        public const int CorridorEnteredLot = 32;
        /// <summary>JR-T-058: of <see cref="CorridorEntered"/>: walkers entering an occupied corridor of a pedestrian-street access.</summary>
        public const int CorridorEnteredPedStreet = 33;
        /// <summary>JR-T-058: route corridors built (one per car on a route and frame, only when a walker near it is judged; cost).</summary>
        public const int RouteBuilt = 34;
        /// <summary>JR-T-058: points of the route corridors built (cost; per corridor at most AccessCorridor.MaxPoints).</summary>
        public const int RoutePoints = 35;
        /// <summary>JR-T-058: cars on a route found by the walkers' route searches (cost).</summary>
        public const int RouteCars = 36;
        /// <summary>JR-T-058: route cap hits (points cut before the route's end within RouteAhead, MaxRouteCars per search, MaxRouteBuildsPerFrame): those corridors open / shorter.</summary>
        public const int RouteCapHits = 37;
        /// <summary>JR-T-059: mouth corridors whose static part (access curve, crossing span, road lane turning in, pedestrian street,
        /// building) came from the cache (cost).</summary>
        public const int StaticHits = 38;
        /// <summary>JR-T-059: mouth corridor static parts read from the net (first use, or after a drop; cost).</summary>
        public const int StaticMisses = 39;
        /// <summary>JR-T-059: whole static cache drops (net change, load, sweep); single entries refreshed because their access lane's curve changed count as StaticMisses.</summary>
        public const int StaticInvalidations = 40;
        /// <summary>JR-T-059: mouth corridors built this update from their dynamic part (the car search and its path; one per access lane and update).</summary>
        public const int DynamicBuilds = 41;
        /// <summary>JR-T-059: walking / pavement lanes whose access list (corridor) or access spans (B2) came from the cache (cost).</summary>
        public const int LaneCacheHits = 42;
        /// <summary>JR-T-059: walking / pavement lanes whose access list or spans were read from the overlap buffer (cost).</summary>
        public const int LaneCacheMisses = 43;
        /// <summary>JR-T-061: mouth corridors closed by a car found on a PAVEMENT ROUTE lane (the road / lot lanes leading to the access, not the access lane itself; Core PavementRoute).</summary>
        public const int PaveRouteBuilt = 44;
        /// <summary>JR-T-061: of <see cref="CorridorHolds"/>: holds at a corridor closed by a pavement-route car.</summary>
        public const int PaveRouteHolds = 45;
        /// <summary>JR-T-061: of <see cref="CorridorEntered"/>: walkers entering a corridor closed by a pavement-route car.</summary>
        public const int PaveRouteEntered = 46;
        /// <summary>JR-T-061: route lanes found by the static walks (per static miss; cost).</summary>
        public const int PaveRouteLanes = 47;
        /// <summary>JR-T-061: route lanes whose cars were read (per mouth corridor built; cost).</summary>
        public const int PaveRouteLanesRead = 48;
        /// <summary>JR-T-061: cars checked on the route lanes (cost; Core PavementRoute.MaxCarsChecked per corridor).</summary>
        public const int PaveRouteCarsChecked = 49;
        /// <summary>JR-T-061: pavement route caps hit (lanes per access, owners scanned, cars per corridor): part of the route unread.</summary>
        public const int PaveRouteCapHits = 50;
        /// <summary>JR-T-061: mouth corridors of an access lane with no route lane found (lane graph unresolved): 1.6.9's feeding lane + 10 m box used.</summary>
        public const int PaveRouteFallbacks = 51;
        /// <summary>JR-T-061: B2 feeder cars skipped because the crossing is on another level (Core PavementRoute.HeightBand).</summary>
        public const int HeightSkips = 52;
        /// <summary>JR-T-061f (review F2): mouth corridors built on a PARTIAL route walk (route lanes found, but a cap, an owner not found, the road lane missing or no next lane: Core PavementRoute.Partial); the finder used only the lanes it found.</summary>
        public const int PaveRoutePartial = 53;
        /// <summary>JR-T-065a step 0: walkers with corridor keys (planned) and their keys before the reach prefilter (keys per walker = keys / walkers).</summary>
        public const int PlannedWalkers = 54;
        public const int PlannedKeys = 55;
        /// <summary>JR-T-065a step 0: keys whose corridor was built closed (closed share = this / built).</summary>
        public const int KeysClosed = 56;
        /// <summary>JR-T-065a step 1: walker keys the reach prefilter left out (Core CorridorReach; never a judgement change).</summary>
        public const int PrefilterDropped = 57;
        /// <summary>JR-T-065a step 0: access lanes whose static route walk found no lane (per static read = distinct lanes; PaveRouteFallbacks = per build).</summary>
        public const int FallbackLanes = 58;
        /// <summary>JR-T-065a step 0: those by class (Core CorridorReach.FallbackKind, in its order): start owner lost, access lanes before,
        /// non-car lanes before, nothing ends at a road edge / node / other owner; and of them, way-in lanes (a road lane to turn in from).</summary>
        public const int FallbackStartLost = 59;
        public const int FallbackAccessBefore = 60;
        public const int FallbackNonCarBefore = 61;
        public const int FallbackStartEdge = 62;
        public const int FallbackStartNode = 63;
        public const int FallbackStartOther = 64;
        public const int FallbackWayIn = 65;
        /// <summary>JR-T-065b step 3: mouth corridors reused from the previous update (built 1 frame earlier, AccessCorridor.ReuseFrames) instead of rebuilt; not in "built".</summary>
        public const int ReuseHits = 66;
        /// <summary>JR-T-078 step 0: updates of the people instance with the setting on / off (the label tells which held over the interval).</summary>
        public const int UpdatesOn = 67;
        public const int UpdatesOff = 68;
        /// <summary>JR-T-078 step 0: walkers of the slice summed over the people updates (walkers per update = this / (on + off)).</summary>
        public const int UpdateWalkers = 69;
        /// <summary>JR-T-078 step 0: sampled updates (both instances; 16 consecutive updates in every 256 frames) and the wall time in
        /// microseconds between the chain's phase boundaries on them: PRE (prepare + pre with the lanes fused in, step 1), ASM (assemble), KEY, BUILD,
        /// JUDGE (statics + judge), APPLY (clear), PAVE (pave + pave cache), TOTAL (start to the whole chain's end). Per update = time / samples.</summary>
        public const int TimeSamples = 70;
        public const int TimePre = 71;
        public const int TimeAssemble = 72;
        public const int TimeKey = 73;
        public const int TimeBuild = 74;
        public const int TimeJudge = 75;
        public const int TimeApply = 76;
        public const int TimePave = 77;
        public const int TimeTotal = 78;
        /// <summary>JR-T-078 step 2: mouth keys the live-access gate let skip the car search (gate on), would have let skip
        /// (shadow), and shadow keys whose full build closed or found a near car although the gate was open (must stay 0).</summary>
        public const int GateSkipped = 79;
        public const int GateWould = 80;
        public const int GateMismatch = 81;
        public const int Count = 82;

        /// <summary>JR-T-078 step 0: the setting over the interval, from the update counts (the live setting when none were counted).</summary>
        public static string RuleLabel(long[] d, bool ruleOn)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            long on = d[UpdatesOn], off = d[UpdatesOff];
            if (on > 0 && off > 0) return " (keep accesses clear: on " + on.ToString(ci) + " / off " + off.ToString(ci) + " updates; off = counting only)";
            if (off > 0) return " (keep accesses clear: off, counting only)";
            if (on > 0) return " (keep accesses clear: on)";
            return ruleOn ? " (keep accesses clear: on)" : " (keep accesses clear: off, counting only)";
        }

        /// <summary>JR-T-078 step 0: ", per update: walkers W, us pre/asm/key/build/judge/apply/pave/total ... (N sampled)" and, given the
        /// interval's sim frames, ", per frame: planned P, built B, closed C"; empty when no update was counted.</summary>
        public static string Perf(long[] d, long frames)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            long updates = d[UpdatesOn] + d[UpdatesOff];
            if (updates <= 0) return "";
            string r = ", per update: walkers " + ((double)d[UpdateWalkers] / updates).ToString("0.#", ci);
            long n = d[TimeSamples];
            if (n > 0)
            {
                r += ", us pre/asm/key/build/judge/apply/pave/total ";
                for (int i = TimePre; i <= TimeTotal; i++) r += (i > TimePre ? "/" : "") + (d[i] / n).ToString(ci);
                r += " (" + n.ToString(ci) + " sampled)";
            }
            if (frames > 0)
                r += ", per frame: planned " + ((double)d[PlannedKeys] / frames).ToString("0.#", ci) + ", built " + ((double)d[CorridorsBuilt] / frames).ToString("0.#", ci)
                    + ", closed " + ((double)d[KeysClosed] / frames).ToString("0.##", ci);
            return r;
        }

        /// <summary>
        /// "people at building accesses: standing N, car-steps held by a person N, give-way holds N, room holds N, held N,
        /// max-wait releases N, spots moved N (stop waiters N)"; rule on/off appended.
        /// </summary>
        public static string Format(long[] d, bool ruleOn) => Format(d, ruleOn, 0);

        /// <summary>JR-T-078 step 0: as <see cref="Format(long[], bool)"/> with the per-update / per-frame segment (frames = the interval's sim frames, 0 = none).</summary>
        public static string Format(long[] d, bool ruleOn, long frames)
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
                + ", held for a waiting car " + d[WaitingCarHolds].ToString(ci) + " (updates " + d[WaitingCarUpdates].ToString(ci) + ")"
                + ", scanned " + d[PeopleOnAccessLanes].ToString(ci) + "/" + d[OverlapReads].ToString(ci)
                + (d[OwnSidePlaces] > 0 ? ", own-side places " + d[OwnSidePlaces].ToString(ci) : "")
                + (d[CapHits] > 0 ? ", car cap hits " + d[CapHits].ToString(ci) : "")
                + (d[PlaceCapHits] > 0 ? ", place cap hits " + d[PlaceCapHits].ToString(ci) : "")
                + (d[FeederSearches] > 0 ? ", feeder searches " + d[FeederSearches].ToString(ci) : "")
                + ", corridor: holds " + d[CorridorHolds].ToString(ci) + " (updates " + d[CorridorHeldUpdates].ToString(ci)
                + ", mouth " + (d[CorridorHolds] - d[CorridorHoldsLot] - d[CorridorHoldsPedStreet]).ToString(ci) + ", lot " + d[CorridorHoldsLot].ToString(ci)
                + ", ped-street " + d[CorridorHoldsPedStreet].ToString(ci) + ", pavement route " + d[PaveRouteHolds].ToString(ci) + ")"
                + ", clear-waits " + d[CorridorClearWaits].ToString(ci)
                + ", entered occupied " + d[CorridorEntered].ToString(ci)
                + " (mouth " + (d[CorridorEntered] - d[CorridorEnteredLot] - d[CorridorEnteredPedStreet]).ToString(ci) + ", lot " + d[CorridorEnteredLot].ToString(ci)
                + ", ped-street " + d[CorridorEnteredPedStreet].ToString(ci) + ", pavement route " + d[PaveRouteEntered].ToString(ci) + ")"
                + ", max-wait releases " + d[CorridorMaxWaitReleases].ToString(ci)
                + ", margin holds " + d[CorridorMarginHolds].ToString(ci)
                + ", stop-span free " + d[CorridorStopSpanFree].ToString(ci)
                + ", built " + d[CorridorsBuilt].ToString(ci) + ", judged " + d[CorridorJudged].ToString(ci)
                + ", near found " + d[CorridorNearFound].ToString(ci) + " (searches " + d[CorridorNearSearches].ToString(ci) + ", skipped " + d[CorridorNearSkipped].ToString(ci) + ")"
                + (d[CorridorCapHits] > 0 ? ", corridor car cap hits " + d[CorridorCapHits].ToString(ci) : "")
                + ", route built " + d[RouteBuilt].ToString(ci) + " (points " + d[RoutePoints].ToString(ci) + ", cars " + d[RouteCars].ToString(ci)
                + ", cap hits " + d[RouteCapHits].ToString(ci) + ")"
                + ", static: hits " + d[StaticHits].ToString(ci) + ", misses " + d[StaticMisses].ToString(ci) + ", invalidations " + d[StaticInvalidations].ToString(ci)
                + ", dynamic rebuilds " + d[DynamicBuilds].ToString(ci) + ", lane cache " + d[LaneCacheHits].ToString(ci) + "/" + d[LaneCacheMisses].ToString(ci)
                + ", pavement route: built " + d[PaveRouteBuilt].ToString(ci) + ", holds " + d[PaveRouteHolds].ToString(ci)
                + " (lanes " + d[PaveRouteLanes].ToString(ci) + ", lanes read " + d[PaveRouteLanesRead].ToString(ci) + ", cars checked " + d[PaveRouteCarsChecked].ToString(ci)
                + ", cap hits " + d[PaveRouteCapHits].ToString(ci) + ", fallbacks " + d[PaveRouteFallbacks].ToString(ci) + ", partial walks " + d[PaveRoutePartial].ToString(ci) + ")"
                + (d[HeightSkips] > 0 ? ", height skips " + d[HeightSkips].ToString(ci) : "")
                + ", walker keys: planned " + d[PlannedKeys].ToString(ci) + " for " + d[PlannedWalkers].ToString(ci) + " walkers, closed " + d[KeysClosed].ToString(ci)
                + ", prefilter dropped " + d[PrefilterDropped].ToString(ci)
                + ", fallback lanes " + d[FallbackLanes].ToString(ci) + " (start lost " + d[FallbackStartLost].ToString(ci) + ", access before " + d[FallbackAccessBefore].ToString(ci)
                + ", non-car before " + d[FallbackNonCarBefore].ToString(ci) + ", start edge " + d[FallbackStartEdge].ToString(ci) + ", start node " + d[FallbackStartNode].ToString(ci)
                + ", start other " + d[FallbackStartOther].ToString(ci) + "; way in " + d[FallbackWayIn].ToString(ci) + ")"
                + ", reused " + d[ReuseHits].ToString(ci)
                + (d[GateSkipped] + d[GateWould] + d[GateMismatch] > 0
                    ? ", gate skipped/would/mismatch " + d[GateSkipped].ToString(ci) + "/" + d[GateWould].ToString(ci) + "/" + d[GateMismatch].ToString(ci) : "")
                + Perf(d, frames)
                + RuleLabel(d, ruleOn);
        }

        /// <summary>Whether any counted slot (not the scan counts) moved: worth a log line.</summary>
        public static bool Any(long[] d)
        {
            if (d == null || d.Length < Count) return false;
            for (int i = 0; i < PeopleOnAccessLanes; i++) if (d[i] != 0) return true;
            return d[NoPlace] != 0 || d[PlaceCapHits] != 0 || d[OwnSidePlaces] != 0 || d[WaitingCarHolds] != 0 || d[WaitingCarUpdates] != 0
                || d[CorridorHolds] != 0 || d[CorridorHeldUpdates] != 0 || d[CorridorClearWaits] != 0 || d[CorridorEntered] != 0 || d[CorridorMaxWaitReleases] != 0
                || d[CorridorMarginHolds] != 0 || d[CorridorNearFound] != 0 || d[CorridorCapHits] != 0 || d[CorridorStopSpanFree] != 0
                || d[CorridorHoldsLot] != 0 || d[CorridorHoldsPedStreet] != 0 || d[CorridorEnteredLot] != 0 || d[CorridorEnteredPedStreet] != 0 || d[RouteCapHits] != 0
                || d[PaveRouteBuilt] != 0 || d[PaveRouteHolds] != 0 || d[PaveRouteEntered] != 0 || d[PaveRouteCapHits] != 0 || d[HeightSkips] != 0
                || d[PaveRouteFallbacks] != 0 || d[PaveRoutePartial] != 0 || d[GateMismatch] != 0;
        }
    }
}
