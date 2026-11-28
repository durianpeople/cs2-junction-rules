using System;
using System.Runtime.CompilerServices;

namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-063 (1.8.0, owner 27 Nov 2026, yellow boxes only; approved "proceed, yellow boxes only"): box anticipation.
    ///
    /// Rule 1 (Core <see cref="RoomScan"/>, <see cref="RoomScan.CouldStop"/>): in a box room test with the look-past on, each
    /// vehicle the scan reads that is moving and not visibly braking (StopPoint: carries on) is asked "do I SEE a reason for it
    /// to stop?". A reason = any stop point the scan reads further ahead of it: a standing / walking-pace / braking vehicle or
    /// queue (StopPoint, JR-T-055 / JR-T-056), a red / amber stop line, a further box or zebra the queue is packed past. With a
    /// reason it is judged exactly as before (it carries on to that stop point; the nearer braking point is NOT also taken:
    /// owner, parked). Without one (the road beyond it clear, or hidden per the sight module and size tiers, or beyond the
    /// sight radius) it could stop at any moment: its credit is its own braking distance at its current speed with the game's
    /// stock braking (CarData.m_Braking, VehicleUtils.GetBrakingDistance with the safe time step, the credit the scan already
    /// computes), not the carry-on credit.
    ///
    /// Rule 2 (this class, job: Stage2/JRYellowBox.cs): not enough room by that credit -> the car EASES OFF: a speed cap from
    /// which it stops at the box line with the comfortable deceleration <see cref="ComfortDecel"/> (the game's own stop curve,
    /// GetMaxBrakingSpeed, with that rate instead of the prefab's), recomputed every update, lifted when the room opens. Too
    /// close or too fast to stop at that rate (<see cref="CanEase"/> false) -> it carries on as 1.7.0 (never a hard stop).
    /// The easing car decelerates at about <see cref="ComfortDecel"/>, which shows the game's brake lights
    /// (<see cref="ShowsBrakeLights"/>), so the car behind reads it as visibly braking (StopPoint) and slows before the box too.
    ///
    /// Rule 3: hysteresis (<see cref="LiftMargin"/>, <see cref="MemoryFrames"/>): once easing, the car keeps easing until the
    /// could-stop room exceeds the need by <see cref="LiftMargin"/> m (JR-T-063f: the record lives <see cref="MemoryFrames"/>
    /// in the shared table, ProvedBlocked.PutFor, so it never crowds JR-T-057 records); "can ease" needs no memory
    /// (<see cref="CanEase"/>). The walking pace (JR-T-056) already turns a crawling vehicle into a standing one (a reason), so
    /// it never flips between the two.
    ///
    /// JR-T-071 (owner-approved 28 Nov 2026, layers on rule 1): such a leader keeps moving while the car drives up to its box
    /// line, so its could-stop point also gets the travel credit v_leader x T, T = the car's time to its line at its current
    /// speed (<see cref="TravelTime"/>: floor <see cref="TravelMinSpeed"/>, cap <see cref="TravelMaxSeconds"/>). Reasons
    /// (standing / walking-pace / braking vehicles, packed queues, red stop lines, obstacles read beyond it) never get it:
    /// they are not candidates (RoomScan.AddCandidate is the only place the credit is added).
    ///
    /// Pure arithmetic: Burst-safe.
    /// </summary>
    public static class BoxEase
    {
        /// <summary>
        /// Comfortable deceleration (m/s^2): 3.4 = the deceleration threshold of AASHTO "A Policy on Geometric Design of Highways
        /// and Streets" (Green Book, section 3.2.2 Stopping sight distance, 3.4 m/s^2 = 11.2 ft/s^2): about 90 % of drivers
        /// brake harder than this when they must stop for an unexpected object, and at this rate a driver keeps lane and steering
        /// control on a wet road (the design rate for a stop that is not an emergency; ITE's yellow-interval rate is a similar
        /// 3.0 m/s^2). The game has no comfort rate of its own (its prefabs: CarData.m_Braking 15 cars / 13 vans and
        /// lorries / 12 buses is its only braking rate), so 3.4 is about a quarter of a car's and under a third of a bus's game
        /// braking.
        /// </summary>
        public const float ComfortDecel = 3.4f;

        /// <summary>Hysteresis (m): a car easing for a box last update lifts its cap only when the could-stop room exceeds the need by this much.</summary>
        public const float LiftMargin = 2f;

        /// <summary>
        /// Hysteresis memory (simulation frames): the car remembers it was easing for this box for 3 updates (a car updates
        /// every 16 frames); older = not easing.
        /// </summary>
        public const uint MemoryFrames = 48u;

        /// <summary>The key of a box in the shared per-car table for the ease memory (the proved-blocked table, top bit set so it never equals a proved key).</summary>
        public static long MemoryKey(long provedBoxKey) => provedBoxKey | long.MinValue;

        /// <summary>JR-T-063f: the key of the carry-on note for a box from its ease key (<see cref="MemoryKey"/> with bit 62 flipped: never an ease or a proved key), one count per approach.</summary>
        public static long CarryOnKey(long memoryKey) => memoryKey ^ (1L << 62);

        /// <summary>
        /// JR-T-063f (review 3): how long a carry-on note lives (frames, refreshed by every carry-on update of the same approach):
        /// 2 s, longer than the 1.7.0 hold window a carry-on is judged in (the car reaches the line within it), short enough not to
        /// crowd the table (the slot is free for anyone after it, ProvedBlocked.PutFor).
        /// </summary>
        public const uint CarryOnFrames = 120u;

        /// <summary>
        /// JR-T-063f (review 1): a car is updated every 16 simulation frames (60 per game second): 4/15 s (the game's car
        /// timeStep, StopPoint.GameStep). The distance to the line shrinks by about speed x this between two box tests.
        /// </summary>
        public const float UpdateSeconds = 4f / 15f;

        /// <summary>
        /// The game's stop curve (VehicleUtils.GetMaxBrakingSpeed) with the comfortable rate: the highest speed from which the car
        /// stops within <paramref name="distance"/> m at <see cref="ComfortDecel"/>, reacting after <paramref name="timeStep"/> s.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Cap(float distance, float timeStep)
        {
            if (!(distance > 0f)) return 0f;
            float num = timeStep * ComfortDecel;
            return Math.Max(0f, (float)Math.Sqrt(num * num + 2f * ComfortDecel * distance) - num);
        }

        /// <summary>The game's braking distance (VehicleUtils.GetBrakingDistance) at the comfortable rate: v^2 / (2 a) + v t.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float StopDistance(float speed, float timeStep)
            => speed > 0f ? 0.5f * speed * speed / ComfortDecel + speed * timeStep : 0f;

        /// <summary>
        /// The car can still ease to a stop at the box line: stepping down to the cap (<see cref="Cap"/> of the front bumper's
        /// distance to the line, the limit the job applies) takes at most <see cref="ComfortDecel"/> over one update
        /// (<see cref="UpdateSeconds"/>), and the front bumper is not past the line (wait + margin, as Classify).
        /// JR-T-063f (review 1, HIGH): the 1.8.0 rule asked "comfortable stop distance within wait + margin"; the box test runs
        /// once the cap bites (wait below the comfortable stop distance) and the car moves speed x 4/15 s between two tests
        /// (3.7 m at 50 km/h), so the first test lands anywhere in that last update's travel and only the margin (0.9 m) caught
        /// it (15-40 % of cruising cars eased). This form states the comfort bound itself: the cap falls by less than
        /// ComfortDecel x 4/15 s over one update's travel at any road speed (its slope is ComfortDecel / (cap + ComfortDecel x
        /// timeStep)), so every arrival phase eases at its first test, and no eased car ever brakes harder than ComfortDecel
        /// (JrT063fCoverageTests: first arrival 2.9 / 3.1 / 3.1 / 3.2 m/s2 at 30 / 50 / 60 / 80 km/h; a room that turns short
        /// later eases only if the step fits, else carries on as 1.7.0). Never a hard stop.
        /// No memory: a car on its cap stays within the bound every update up to the line (its speed is the cap of the last
        /// update's distance), so a lost hysteresis record (ProvedBlocked full) never turns an ease into a carry-on (review 3).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CanEase(float speed, float wait, float margin, float timeStep)
            => wait + margin > 0f && Cap(wait, timeStep) >= speed - ComfortDecel * UpdateSeconds;

        /// <summary>
        /// JR-T-063f: the job's gate for one box test (JRYellowBox BoxHold junction / band line, BoxSpotRoomHold, and through them
        /// S2-60): the room scan runs when the 1.7.0 hold bites (<paramref name="holdOn"/>), or when the ease cap bites
        /// (<paramref name="easeBites"/>: Cap(wait) below the current limit) and the car can still ease (<see cref="CanEase"/>).
        /// Review 2: an ease-only test the car cannot act on (too close / too fast to ease, the 1.7.0 hold not biting yet) returns
        /// no limit whatever the scan says, so it is not run (the per-approach scan count stays near 1.7.0's: digest).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool RunsTest(bool holdOn, bool easeBites, bool canEase) => holdOn || (easeBites && canEase);

        /// <summary>
        /// The look-ahead the box test needs so that easing works from road speed (m, front bumper to the box line): the
        /// comfortable stop distance at <paramref name="speed"/> plus one more reaction step of travel. With the game's typical
        /// safe time step 0.567 s (4/15 s + the driving style's 0.3 s; range 0.367-0.767 s): 50 km/h 44 m, 60 km/h 60 m,
        /// 80 km/h 98 m. The game's own look-ahead ends 20 m past the car's stock braking distance (50 km/h ~34 m, 80 km/h ~49 m).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float LookAhead(float speed, float timeStep) => StopDistance(speed, timeStep) + speed * timeStep;

        /// <summary>
        /// The game's brake lights (TransformFlags.Braking, StopPoint.BrakeLights) show for a car slowing from
        /// <paramref name="speed"/> at <paramref name="decel"/> m/s^2 over one update of <paramref name="step"/> s.
        /// </summary>
        public static bool ShowsBrakeLights(float speed, float decel, float step)
            => StopPoint.BrakeLights(speed, Math.Max(0f, speed - decel * step), step);

        /// <summary>
        /// JR-T-071 (owner-approved 28 Nov 2026, layers on JR-T-063): the follower's time to its box line is reckoned at no less
        /// than this speed (m/s), so a crawling or standing follower does not get an unbounded travel credit for its leader.
        /// </summary>
        public const float TravelMinSpeed = 2f;

        /// <summary>JR-T-071: the travel time (s) a could-stop leader is credited for at most.</summary>
        public const float TravelMaxSeconds = 4f;

        /// <summary>
        /// JR-T-071: the follower's time to reach its box line (s): <paramref name="distance"/> (front bumper to the line, m) /
        /// max(<paramref name="followerSpeed"/>, <see cref="TravelMinSpeed"/>), at most <see cref="TravelMaxSeconds"/>; 0 at or
        /// past the line (or not known).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float TravelTime(float distance, float followerSpeed)
        {
            if (!(distance > 0f)) return 0f;
            float v = followerSpeed > TravelMinSpeed ? followerSpeed : TravelMinSpeed;
            float t = distance / v;
            return t < TravelMaxSeconds ? t : TravelMaxSeconds;
        }

        /// <summary>
        /// JR-T-071: the travel credit (m) of a moving leader with no visible reason ahead: it keeps moving at
        /// <paramref name="leaderSpeed"/> for the follower's <paramref name="travelTime"/> (<see cref="TravelTime"/>). 0 when either
        /// is not positive (or not known: NaN).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float TravelCredit(float leaderSpeed, float travelTime)
            => leaderSpeed > 0f && travelTime > 0f ? leaderSpeed * travelTime : 0f;

        /// <summary>
        /// JR-T-071: the why-slowed record has one number per rule (WhySlot fixed point, thousandths, +-2 147 483). The eased
        /// rule (JrBoxEased) carries the braking credit alone (as 1.8.0-1.10.0, &gt;= 0) when there is no travel credit, else
        /// both in decimetres as -(credit_dm x <see cref="PackTravelSpan"/> + travel_dm): credit shown up to 107.2 m, travel up
        /// to 199.9 m (the display caps there; the rule itself uses the real values).
        /// </summary>
        public const int PackTravelSpan = 2000, PackCreditMaxDm = 1072;

        /// <summary>JR-T-071: the eased rule's why number (<see cref="PackTravelSpan"/>).</summary>
        public static float PackCredit(float credit, float travel)
        {
            if (float.IsNaN(credit)) return credit;
            int t = travel > 0f ? (int)Math.Round(Math.Min(travel, (PackTravelSpan - 1) / 10f) * 10f) : 0;
            if (t <= 0) return credit;
            int c = credit > 0f ? (int)Math.Round(Math.Min(credit, PackCreditMaxDm / 10f) * 10f) : 0;
            return -(float)(c * PackTravelSpan + t);
        }

        /// <summary>JR-T-071: the eased rule's why number back to the braking credit and the travel credit (m; travel 0 = none).</summary>
        public static void UnpackCredit(float packed, out float credit, out float travel)
        {
            if (!(packed < 0f)) { credit = packed; travel = 0f; return; }
            int v = (int)Math.Round(-packed);
            credit = (v / PackTravelSpan) / 10f;
            travel = (v % PackTravelSpan) / 10f;
        }

        /// <summary>What the box test decided for an approach with no hold by the 1.7.0 rule.</summary>
        public enum Verdict : byte
        {
            /// <summary>Room by the could-stop rule too (or the rule does not apply): no change.</summary>
            None = 0,
            /// <summary>No visible reason, too little room: eases off (speed cap <see cref="Cap"/>).</summary>
            Eases = 1,
            /// <summary>No visible reason, too little room, but too close / too fast to ease: carries on as 1.7.0.</summary>
            CarriesOn = 2,
        }

        /// <summary>
        /// The ease decision once the 1.7.0 rule found room (<paramref name="roomToday"/>): <paramref name="short"/> = the
        /// could-stop room is short (<see cref="RoomScan.EaseShort"/>); <paramref name="canEase"/> from <see cref="CanEase"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Verdict Decide(bool roomToday, bool @short, bool canEase)
            => !roomToday || !@short ? Verdict.None : canEase ? Verdict.Eases : Verdict.CarriesOn;
    }
}
