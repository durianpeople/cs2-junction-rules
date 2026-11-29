using System;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-073 addendum C (1.11.1, owner 29 Nov): the game's own following distance, game-independent (unit-tested).
    /// With "Use the game's following distance" ON, a follower behind its merge-order leader in the other lane aims at
    /// the gap the stock car following would keep behind that leader on the same lane (JRCarLaneSpeedIterator
    /// UpdateMaxSpeed, the CarData branch, mirrored line by line):
    /// - v' = max(0, v_leader - b_leader * timeStep * 2);
    /// - d = gap - <see cref="StockStopMargin"/> (CheckCurrentLane: <c>distance -= 0.9f</c>);
    /// - b_follower &gt;= b_leader: d += v' * safeTimeStep, max speed = GetMaxBrakingSpeed(follower, d, v', safeTimeStep);
    /// - otherwise: d += GetBrakingDistance(leader, v', safeTimeStep), max speed = GetMaxBrakingSpeed(follower, d, safeTimeStep).
    /// timeStep = <see cref="NavTimeStep"/> (the nav copy's <c>4f / 15f</c>), safeTimeStep = timeStep + the driver's
    /// safetyTime (VehicleUtils.GetDrivingStyle, per car, 0.1-0.5 s). The planner does not know a car's driving style, so it
    /// uses <see cref="FollowSafeTimeStep"/>, the lower end (JR-T-077 rule 2: the least careful driver, so the zipper is
    /// never more cautious than any driver the game follows with). The equilibrium gap (<see cref="StockGap"/>) grows with
    /// speed: about the stop margin at standstill. Same-lane following stays the game's own.
    /// </summary>
    public static class ZipStock
    {
        /// <summary>The navigation time step (s): JRCarNavigationSystem <c>float num = 4f / 15f;</c> (a repo test pins it).</summary>
        public const float NavTimeStep = 4f / 15f;

        /// <summary>The driver safetyTime (s) the planner assumes: the smallest GetDrivingStyle gives (0.3 - 0.2; range 0.1-0.5 s).</summary>
        public const float FollowSafetyTime = 0.1f;

        /// <summary>safeTimeStep (s): JRCarNavigationSystem <c>m_SafeTimeStep = num + safetyTime;</c> at the least careful end.</summary>
        public const float FollowSafeTimeStep = NavTimeStep + FollowSafetyTime;

        /// <summary>The stock stop margin (m) in front of the car ahead: CheckCurrentLane <c>math.select(0.9f, 0.4f, m_IsBicycle)</c>.</summary>
        public const float StockStopMargin = 0.9f;

        /// <summary>JR-T-077c (owner O3): the standstill distance offset (m) the stock rule adds at a stop: JRCarNavigationSystem
        /// <c>m_DistanceOffset = math.select(0f, math.max(-0.5f, -0.5f * math.lengthsq(1.5f - num2)), num2 &lt; 1.5f)</c> = -0.5
        /// at standstill, so a stopped car closes up to <see cref="StockStopMargin"/> + 0.5 m behind the car ahead.</summary>
        public const float StandstillOffset = 0.5f;

        /// <summary>JR-T-077c (owner O3, 29 Nov): the stock bumper-to-bumper distance of stopped cars (m): the 0.9 m stop margin
        /// (CheckCurrentLane) plus the 0.5 m standstill distance offset = 1.4 m. The smallest gap that is never a crash.</summary>
        public const float StandstillGap = StockStopMargin + StandstillOffset;

        /// <summary>JR-T-077c (owner F1/O3, 29 Nov): the firm braking limit (m/s²) a car may use, as a last resort, to leave a
        /// slot: strictly below the 3 m/s² hard-brake threshold. 2.5 keeps a 0.5 m/s² margin for the game's 16-frame speed steps
        /// (a cap drop of FirmBrake * 0.267 s per evaluation) and lies in the usual comfortable-braking range (2-3 m/s²).</summary>
        public const float FirmBrake = 2.5f;

        /// <summary>JR-T-077c (owner O3): the crash-free gap (m) at the merge point for a follower at <paramref name="vFollower"/>
        /// behind a leader at <paramref name="vLeader"/> m/s: <see cref="StandstillGap"/> + max(0, (vF² - vL²) / (2 FirmBrake)),
        /// the standstill distance plus what the follower needs to slow to the leader's speed at the firm limit.</summary>
        public static float CrashFreeGap(float vFollower, float vLeader)
        {
            float vf = Math.Max(0f, vFollower), vl = Math.Max(0f, vLeader);
            return StandstillGap + Math.Max(0f, (vf * vf - vl * vl) / (2f * FirmBrake));
        }

        /// <summary>CarData.m_Braking (m/s²) when the caller has none (a typical car).</summary>
        public const float DefaultBraking = 15f;

        private static float B(float braking) => braking > 0.01f ? braking : DefaultBraking;

        /// <summary>VehicleUtils.GetMaxBrakingSpeed(car, distance, maxResultSpeed, timeStep).</summary>
        public static float BrakingSpeed(float braking, float distance, float maxResultSpeed, float timeStep)
        {
            float b = B(braking);
            float tb = timeStep * b;
            float r = tb * tb + 2f * b * distance + maxResultSpeed * maxResultSpeed;
            float v = (float)Math.Sqrt(r > 0f ? r : 0f) - tb;
            return v > 0f ? v : 0f;
        }

        /// <summary>VehicleUtils.GetBrakingDistance(car, speed, timeStep).</summary>
        public static float BrakingDistance(float braking, float speed, float timeStep) =>
            0.5f * speed * speed / B(braking) + speed * timeStep;

        /// <summary>The leader speed the stock rule plans with: max(0, v_leader - b_leader * timeStep * 2).</summary>
        public static float LeaderSpeed(float vLeader, float bLeader) => Math.Max(0f, vLeader - B(bLeader) * NavTimeStep * 2f);

        /// <summary>The stock max speed (m/s) of a follower (braking <paramref name="bFollower"/>) <paramref name="gap"/> m
        /// bumper to bumper behind a leader at <paramref name="vLeader"/> m/s (braking <paramref name="bLeader"/>).</summary>
        public static float StockSpeed(float gap, float vLeader, float bLeader, float bFollower)
        {
            float vl = LeaderSpeed(Math.Max(0f, vLeader), bLeader);
            float d = gap - StockStopMargin;
            const float T = FollowSafeTimeStep;
            if (B(bFollower) >= B(bLeader))
                return BrakingSpeed(bFollower, d + vl * T, vl, T);
            return BrakingSpeed(bFollower, d + BrakingDistance(bLeader, vl, T), 0f, T);
        }

        /// <summary>The stock equilibrium gap (m, bumper to bumper): the gap at which <see cref="StockSpeed"/> equals the
        /// leader's speed, so a follower at the leader's speed keeps it. Never below <see cref="StockStopMargin"/>.</summary>
        public static float StockGap(float vLeader, float bLeader, float bFollower) => StockGapFor(vLeader, vLeader, bLeader, bFollower);

        /// <summary>The smallest gap (m, bumper to bumper) at which <see cref="StockSpeed"/> still allows a follower
        /// <paramref name="vFollower"/> m/s behind a leader at <paramref name="vLeader"/> m/s: the game's following rule for
        /// that pair of speeds (= <see cref="StockGap"/> when both are equal). Never below <see cref="StockStopMargin"/>.</summary>
        public static float StockGapFor(float vFollower, float vLeader, float bLeader, float bFollower)
        {
            float v = Math.Max(0f, vFollower);
            float vl = LeaderSpeed(Math.Max(0f, vLeader), bLeader);
            float bf = B(bFollower);
            const float T = FollowSafeTimeStep;
            // BrakingSpeed(D, vres, T) = v  <=>  D = (v² + 2 T b v - vres²) / (2 b)
            float d = B(bFollower) >= B(bLeader)
                ? (v * v + 2f * T * bf * v - vl * vl) / (2f * bf) - vl * T
                : (v * v + 2f * T * bf * v) / (2f * bf) - BrakingDistance(bLeader, vl, T);
            return Math.Max(0f, d) + StockStopMargin;
        }
    }
}
