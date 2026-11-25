using System;

namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-055 (1.6.5, owner ruling 25 Nov 2026: a seen vehicle counts where it will actually stop, not by a speed threshold):
    /// how far a SEEN vehicle ahead still travels before it stands, judged only from what a driver sees of it: its speed and its
    /// brake lights. Used by the box look-past (<see cref="RoomScan"/>) for every box kind.
    /// - Standing (speed at or below <see cref="StandingSpeed"/>): it stands where it is (travel 0).
    /// - Visibly braking (the game's brake lights: <see cref="BrakeLights"/>, and its speed fell since the update before): it stops
    ///   after v^2 / (2 b), b = the observed deceleration (the speed drop over one update), at most the vehicle's own braking rate
    ///   (prefab CarData.m_Braking: a car cannot slow faster, VehicleUtils.CalculateSpeedRange). No reaction term: the vehicle is
    ///   already braking, its driver has reacted.
    /// - Otherwise (moving, not braking): it carries on (<see cref="CarriesOn"/>); it stops only behind a standing vehicle / queue
    ///   or at a red light the driver sees, which the scan reads itself (the nearest of these wins: the scan's least room).
    /// JR-T-056 (1.6.6, owner ruling 25 Nov 2026: "very slow is evidence again"): a seen vehicle at or below the walking pace
    /// (setting "Walking pace", default <see cref="DefaultWalkingPaceKmh"/> km/h, 0 = off = 1.6.5) stands where it is, braking or
    /// not, any class. Brake lights count only when shown over the last two updates (review F3): the game's lights in both
    /// of the last two frames; the observed deceleration is then the drop over those two updates (<see cref="TwoUpdateLights"/>).
    /// A one-update ease-off (a bend, a step-down to a new cruise) carries on.
    /// Pure arithmetic: Burst-safe.
    /// </summary>
    public static class StopPoint
    {
        /// <summary>The game's vehicle update step (s): 16 simulation frames (CarNavigationSystem / CarMoveSystem: 4f / 15f).</summary>
        public const float GameStep = 4f / 15f;

        /// <summary>
        /// Stands (m/s): the only floor, and only for float noise. A vehicle moving at all (above 1 cm/s) and not braking carries
        /// on; one that has stopped (the game sets the speed to exactly 0 for a held car) stands where it is. A reversing vehicle
        /// (forward speed &lt; 0) stands as well.
        /// </summary>
        public const float StandingSpeed = 0.01f;

        /// <summary>Travel of a vehicle that carries on (no stop point of its own).</summary>
        public const float CarriesOn = float.MaxValue;

        /// <summary>JR-T-056: setting "Walking pace" (km/h): default 5, range 0-15, step 1; 0 = off (1.6.5).</summary>
        public const int DefaultWalkingPaceKmh = 5, WalkingPaceKmhMin = 0, WalkingPaceKmhMax = 15, WalkingPaceKmhStep = 1;

        /// <summary>JR-T-056: the walking pace in m/s from km/h (0 or less = off).</summary>
        public static float WalkingPace(float kmh) => kmh > 0f ? kmh / 3.6f : 0f;

        /// <summary>JR-T-056: the default walking pace (m/s).</summary>
        public static float DefaultWalkingPace => DefaultWalkingPaceKmh / 3.6f;

        /// <summary>
        /// JR-T-056: the vehicle counts as standing where it is: at or below the float-noise floor <see cref="StandingSpeed"/> or
        /// at or below the walking pace <paramref name="walkingPace"/> (m/s; 0 = off). A reversing vehicle stands as well.
        /// </summary>
        public static bool Stands(float speed, float walkingPace)
            => !(speed > StandingSpeed) || !(speed > walkingPace);

        /// <summary>
        /// JR-T-057 (1.6.7, review F3 of JR-T-056, main decided: one rule): a seen vehicle's braking-distance credit in a zebra
        /// room scan (any look-past setting) and, from JR-T-058m (1.6.8), in a building exit's join room scan (the lane it joins):
        /// none when it stands (<see cref="Stands"/>: at or below the walking pace), else <paramref name="credit"/> unchanged.
        /// </summary>
        public static float ZebraCredit(float speed, float credit, float walkingPace) => Stands(speed, walkingPace) ? 0f : credit;

        /// <summary>
        /// The game's brake lights (CarMoveSystem: TransformFlags.Braking): the new speed is at or below
        /// old * (1 - step / (1 + old)) + 0.1 * step (speeds as magnitudes, m/s). A standing vehicle shows them too.
        /// </summary>
        public static bool BrakeLights(float previousSpeed, float speed, float step)
            => speed <= previousSpeed * (1f - step / (1f + previousSpeed)) + 0.1f * step;

        /// <summary>The observed deceleration (m/s^2): the speed drop over one update of <paramref name="step"/> s (&lt;= 0 = not slowing).</summary>
        public static float Observed(float previousSpeed, float speed, float step) => step > 0f ? (previousSpeed - speed) / step : 0f;

        /// <summary>
        /// Metres the vehicle still travels before it stands: 0 = stands, <see cref="CarriesOn"/> = no stop point of its own.
        /// <paramref name="speed"/> = its forward speed (m/s); <paramref name="braking"/> = its brake lights are on;
        /// <paramref name="observedDecel"/> = the observed deceleration (m/s^2); <paramref name="maxBraking"/> = its braking
        /// rate (CarData.m_Braking; &lt;= 0 = not known: no clamp).
        /// </summary>
        public static float Travel(float speed, bool braking, float observedDecel, float maxBraking)
            => Travel(speed, braking, observedDecel, maxBraking, 0f);

        /// <summary>JR-T-056: as above with the walking pace (m/s; at or below it = stands; 0 = off = 1.6.5).</summary>
        public static float Travel(float speed, bool braking, float observedDecel, float maxBraking, float walkingPace)
        {
            if (Stands(speed, walkingPace)) return 0f;
            if (!braking || !(observedDecel > 0f)) return CarriesOn;
            float b = maxBraking > 0f && observedDecel > maxBraking ? maxBraking : observedDecel;
            return speed * speed / (2f * b);
        }

        /// <summary>
        /// 1.6.5 one-update read (kept for the harness attribution split only): from the speeds of the last two updates
        /// (<paramref name="step"/> s apart), brake lights by the game's own test over ONE update. No walking pace.
        /// </summary>
        public static float Travel(float speed, float previousSpeed, float maxBraking, float step)
            => Travel(speed, BrakeLights(previousSpeed, speed, step), Observed(previousSpeed, speed, step), maxBraking);

        /// <summary>
        /// JR-T-056 (review F3): brake lights shown over the last two updates: the game's lights for the update before
        /// (<paramref name="speed2"/> -> <paramref name="speed1"/>) AND for the latest one (<paramref name="speed1"/> ->
        /// <paramref name="speed"/>). Speeds of the last three updates: speed2 (oldest), speed1, speed (now).
        /// </summary>
        public static bool TwoUpdateLights(float speed2, float speed1, float speed, float step)
            => BrakeLights(speed2, speed1, step) && BrakeLights(speed1, speed, step);

        /// <summary>
        /// JR-T-056: the two-update read from the speeds of the last three updates (<paramref name="step"/> s apart): braking
        /// only when the lights showed in both updates (<see cref="TwoUpdateLights"/>); b_obs = the drop over the two updates
        /// ((speed2 - speed) / 2 step), clamped to <paramref name="maxBraking"/>; at or below <paramref name="walkingPace"/> stands.
        /// </summary>
        public static float Travel(float speed, float speed1, float speed2, float maxBraking, float step, float walkingPace)
            => Travel(speed, TwoUpdateLights(speed2, speed1, speed, step), Observed(speed2, speed, 2f * step), maxBraking, walkingPace);

        /// <summary>
        /// The game's frame ring (TransformFrame, one frame written per vehicle update): the newest of <paramref name="count"/>
        /// frames, given which frames carry the vehicle's current velocity (<paramref name="matchMask"/> bit j: frame j's velocity
        /// equals Moving.m_Velocity, written together by CarMoveSystem). The newest is a matching frame whose next frame (ring
        /// order) does not match; every frame matching = a steady speed (any frame; the one before it matches too). -1 = none.
        /// </summary>
        public static int LatestFrame(uint matchMask, int count)
        {
            if (count < 2 || count > 32) return -1;
            uint all = count == 32 ? uint.MaxValue : (1u << count) - 1u;
            matchMask &= all;
            if (matchMask == 0u) return -1;
            if (matchMask == all) return 0;
            for (int j = 0; j < count; j++)
            {
                int next = j + 1 == count ? 0 : j + 1;
                if ((matchMask & (1u << j)) != 0u && (matchMask & (1u << next)) == 0u) return j;
            }
            return -1;
        }

        /// <summary>The frame written the update before frame <paramref name="latest"/> (ring of <paramref name="count"/>).</summary>
        public static int PreviousFrame(int latest, int count) => latest <= 0 ? count - 1 : latest - 1;

        /// <summary>A vehicle seen without its speed history: stands when not moving, else carries on (never braking).</summary>
        public static float Steady(float speed) => speed > StandingSpeed ? CarriesOn : 0f;

        /// <summary>JR-T-056: as above with the walking pace (m/s): at or below it stands.</summary>
        public static float Steady(float speed, float walkingPace) => Stands(speed, walkingPace) ? 0f : CarriesOn;

        /// <summary>
        /// JR-T-055b (review F2): the whole stop-travel decision from a vehicle's frame ring (pure; the job's StopTravel only
        /// adapts the game's TransformFrame buffer to <see cref="IFrameRing"/>). <paramref name="speed"/> = the forward speed of
        /// the element read; (<paramref name="movingX"/>, <paramref name="movingY"/>, <paramref name="movingZ"/>) = its controller's
        /// Moving.m_Velocity, which marks the newest frame (CarMoveSystem writes both together); <paramref name="maxBraking"/> =
        /// CarData.m_Braking (&lt;= 0 = no clamp); <paramref name="step"/> = the update step (<see cref="GameStep"/>).
        /// <paramref name="read"/> (review F1, the timing log): <see cref="FrameRead.NotRead"/> = standing (no read needed),
        /// <see cref="FrameRead.Matched"/> = the newest frame was found, <see cref="FrameRead.Unmatched"/> = ring length outside
        /// 3..32 or no frame carries the current velocity (then: no brake lights seen, carries on).
        /// JR-T-056 (1.6.6): <paramref name="walkingPace"/> (m/s; 0 = off): at or below it the vehicle stands (NotRead). Braking
        /// only when the lights show in the newest frame AND the one before it (two updates, review F3); b_obs = the speed drop
        /// from the frame two updates back to the newest, over 2 steps, clamped. A ring of 2 frames holds only one update:
        /// Unmatched (carries on); the game's ring is 4.
        /// </summary>
        public static float FromFrames<T>(float speed, ref T ring, float movingX, float movingY, float movingZ, float maxBraking, float step, float walkingPace, out FrameRead read)
            where T : struct, IFrameRing
        {
            read = FrameRead.NotRead;
            if (Stands(speed, walkingPace)) return 0f;
            read = FrameRead.Unmatched;
            int n = ring.Count;
            if (n < 3 || n > 32) return CarriesOn;
            int latest = LatestFrame(MatchMask(ref ring, n, movingX, movingY, movingZ), n);
            if (latest < 0) return CarriesOn;
            read = FrameRead.Matched;
            int prev = PreviousFrame(latest, n), prev2 = PreviousFrame(prev, n);
            bool lights = ring.BrakeLights(latest) && ring.BrakeLights(prev);
            float now = Length(ref ring, latest), before2 = Length(ref ring, prev2);
            return Travel(speed, lights, Observed(before2, now, 2f * step), maxBraking, walkingPace);
        }

        private static uint MatchMask<T>(ref T ring, int n, float movingX, float movingY, float movingZ) where T : struct, IFrameRing
        {
            uint match = 0u;
            for (int j = 0; j < n; j++)
            {
                ring.Velocity(j, out float x, out float y, out float z);
                if (x == movingX && y == movingY && z == movingZ) match |= 1u << j;
            }
            return match;
        }

        private static float Length<T>(ref T ring, int j) where T : struct, IFrameRing
        {
            ring.Velocity(j, out float x, out float y, out float z);
            return (float)Math.Sqrt(x * x + y * y + z * z);
        }
    }

    /// <summary>JR-T-055b: how a frame ring was read (<see cref="StopPoint.FromFrames"/>; counted for the timing log).</summary>
    public enum FrameRead : byte
    {
        /// <summary>Not read: the vehicle stands (or the job has no frames to read).</summary>
        NotRead = 0,
        /// <summary>The newest frame was found (its velocity equals Moving.m_Velocity).</summary>
        Matched = 1,
        /// <summary>A moving vehicle whose ring could not be matched (no ring, bad length, no frame equal): read as not braking.</summary>
        Unmatched = 2,
    }

    /// <summary>JR-T-055b: a vehicle's frame ring (game: DynamicBuffer&lt;TransformFrame&gt;), one frame per update.</summary>
    public interface IFrameRing
    {
        /// <summary>Frames in the ring.</summary>
        int Count { get; }

        /// <summary>Frame <paramref name="j"/>'s velocity (m/s, world).</summary>
        void Velocity(int j, out float x, out float y, out float z);

        /// <summary>Frame <paramref name="j"/> shows brake lights (TransformFlags.Braking).</summary>
        bool BrakeLights(int j);
    }
}
