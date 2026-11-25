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
        {
            if (!(speed > StandingSpeed)) return 0f;
            if (!braking || !(observedDecel > 0f)) return CarriesOn;
            float b = maxBraking > 0f && observedDecel > maxBraking ? maxBraking : observedDecel;
            return speed * speed / (2f * b);
        }

        /// <summary>As above from the speeds of the last two updates (<paramref name="step"/> s apart): brake lights by the game's own test.</summary>
        public static float Travel(float speed, float previousSpeed, float maxBraking, float step)
            => Travel(speed, BrakeLights(previousSpeed, speed, step), Observed(previousSpeed, speed, step), maxBraking);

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

        /// <summary>
        /// JR-T-055b (review F2): the whole stop-travel decision from a vehicle's frame ring (pure; the job's StopTravel only
        /// adapts the game's TransformFrame buffer to <see cref="IFrameRing"/>). <paramref name="speed"/> = the forward speed of
        /// the element read; (<paramref name="movingX"/>, <paramref name="movingY"/>, <paramref name="movingZ"/>) = its controller's
        /// Moving.m_Velocity, which marks the newest frame (CarMoveSystem writes both together); <paramref name="maxBraking"/> =
        /// CarData.m_Braking (&lt;= 0 = no clamp); <paramref name="step"/> = the update step (<see cref="GameStep"/>).
        /// <paramref name="read"/> (review F1, the timing log): <see cref="FrameRead.NotRead"/> = standing (no read needed),
        /// <see cref="FrameRead.Matched"/> = the newest frame was found, <see cref="FrameRead.Unmatched"/> = ring length outside
        /// 2..32 or no frame carries the current velocity (then: no brake lights seen, carries on).
        /// </summary>
        public static float FromFrames<T>(float speed, ref T ring, float movingX, float movingY, float movingZ, float maxBraking, float step, out FrameRead read)
            where T : struct, IFrameRing
        {
            read = FrameRead.NotRead;
            if (!(speed > StandingSpeed)) return 0f;
            read = FrameRead.Unmatched;
            int n = ring.Count;
            if (n < 2 || n > 32) return CarriesOn;
            uint match = 0u;
            for (int j = 0; j < n; j++)
            {
                ring.Velocity(j, out float x, out float y, out float z);
                if (x == movingX && y == movingY && z == movingZ) match |= 1u << j;
            }
            int latest = LatestFrame(match, n);
            if (latest < 0) return CarriesOn;
            read = FrameRead.Matched;
            float now = Length(ref ring, latest), before = Length(ref ring, PreviousFrame(latest, n));
            return Travel(speed, ring.BrakeLights(latest), Observed(before, now, step), maxBraking);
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
