using System;
using System.Collections.Generic;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-068 (1.10.1, owner 28 Nov): gap-based easing for one zipper group, game-independent (unit-tested). Given the
    /// merge order (<see cref="ZipState.Order"/>, one lane index per car slot, closest to the merge point first) and every
    /// car's distance to the merge point, speed and length, each car after the first follows the car in front of it in
    /// merge order (the slot before it, in either lane) at a bumper-to-bumper gap of at least G ("Minimum gap"):
    /// - gap = d - d_leader - length_leader (the leader's length with trailers), judged at the car's next speed
    ///   evaluation (<see cref="GapAhead"/>) because the car holds its cap until then;
    /// - gap &gt;= G: cap = v_leader + sqrt(2 a (gap - G)) (a = "Easing rate"): the speed from which the car can slow to
    ///   the leader's speed at a by the time the gap is G;
    /// - gap &lt; G: cap = max(0, v_leader - sqrt(2 a (G - gap))): the car drops back gently until the gap is G;
    /// - the cap never asks for more than a: it is at least v - a * period (<see cref="NavEvalPeriod"/>: the game
    ///   re-evaluates a car's speed limit only every <see cref="NavEvalFrames"/> frames and the car holds it until then);
    /// - no cap when the cap is at or above its lane's limit, or at least <see cref="ReleaseMargin"/> above the car's
    ///   current speed (JR-T-068f): more than the car can gain before its next evaluation, so a far-behind or slower car
    ///   is untouched while a stopped, crawling or accelerating car stays on the curve. (The 1.10.1 test cap &gt;= v freed a
    ///   stopped car behind a stopped or crawling leader, cap 0 &gt;= v 0, and it crept up in a sawtooth below G.)
    /// The first car in the order and cars alone (only one lane has cars) are never capped; a car whose leader is on its
    /// own lane is left to the game's own following. No time gap and no arrival slots. Caps only ever lower the game's
    /// own speed (the caller takes the minimum).
    /// </summary>
    public static class ZipPlanner
    {
        /// <summary>
        /// Frames between two navigation evaluations of one car (JRCarNavigationSystem: <c>frameIndex % 16</c> with the
        /// UpdateFrame filter). The car keeps the m_MaxSpeed set at one evaluation until the next, so the per-step drop of
        /// the cap must be the easing rate times this period, not times the planner's own interval (JR-T-067f, review F1).
        /// </summary>
        public const int NavEvalFrames = 16;

        /// <summary>Simulation frames per second.</summary>
        public const float FramesPerSecond = 60f;

        /// <summary>The decel period (s) the caller passes to <see cref="Plan"/>: NavEvalFrames / 60 = 0.267 s.</summary>
        public const float NavEvalPeriod = NavEvalFrames / FramesPerSecond;

        /// <summary>Smallest release margin (m/s): a cap less than this above the car's speed is kept (JR-T-068f).</summary>
        public const float ReleaseMarginMin = 1f;

        /// <summary>
        /// Assumed upper bound (m/s²) of a car's own acceleration at merge speeds (the copy accelerates at
        /// InverseSmoothStep(maxSpeed, 0, v) * m_Acceleration, highest from standstill). With <see cref="NavEvalPeriod"/>
        /// it gives the speed a released car can gain before its next evaluation (JR-T-068f).
        /// </summary>
        public const float ReleaseAccel = 4f;

        /// <summary>How far (m/s) above the car's current speed a cap must be before the car is released (no cap):
        /// max(<see cref="ReleaseMarginMin"/>, <see cref="ReleaseAccel"/> * period) = 1.07 m/s at the game's period. A
        /// released car cannot gain more than this before its next evaluation, so it cannot overtake the curve.</summary>
        public static float ReleaseMargin(float period) => Math.Max(ReleaseMarginMin, ReleaseAccel * Math.Max(0f, period));

        /// <summary>
        /// Plans one group. order = lane per slot (<see cref="ZipState.Order"/>); dist[i][k], speed[i][k], length[i][k] =
        /// distance (m) to the merge point, speed (m/s) and length with trailers (m) of lane i's k-th car in driving order;
        /// limit[i] = lane i's speed limit (m/s); minGap = G (m); rate = a (m/s²); period = seconds between two speed
        /// evaluations of a car (in the game <see cref="NavEvalPeriod"/>). caps[i][k] is set to the cap (m/s) or
        /// <see cref="TurnLogic.None"/>; gaps[i][k] to the gap (m) behind the car in front in merge order, or
        /// <see cref="TurnLogic.None"/> for the first car (for the turn log). work = the caller's reusable per-group scratch
        /// array (grown only when shorter than the lane count, so a caller that keeps it allocates nothing per plan).
        /// Returns the number of capped cars.
        /// </summary>
        public static int Plan(List<int> order, IList<float>[] dist, IList<float>[] speed, IList<float>[] length, float[] limit,
            float minGap, float rate, float period, List<float>[] caps, List<float>[] gaps, ref int[] work)
        {
            int n = dist.Length;
            int lanesWithCars = 0;
            for (int i = 0; i < n; i++)
            {
                caps[i].Clear();
                gaps[i].Clear();
                for (int k = 0; k < dist[i].Count; k++)
                {
                    caps[i].Add(TurnLogic.None);
                    gaps[i].Add(TurnLogic.None);
                }
                if (dist[i].Count > 0) lanesWithCars++;
            }
            if (order.Count == 0) return 0;
            if (work == null || work.Length < n) work = new int[n];
            int[] idx = work;
            Array.Clear(idx, 0, n);
            int prevLane = -1, prevK = -1, capped = 0;
            for (int s = 0; s < order.Count; s++)
            {
                int lane = order[s];
                if (lane < 0 || lane >= n) continue;
                int k = idx[lane]++;
                if (k >= dist[lane].Count) continue;
                int leadLane = prevLane, leadK = prevK;
                prevLane = lane;
                prevK = k;
                if (leadLane < 0) continue;   // the first car in the order is never capped
                float gap = Gap(dist[lane][k], dist[leadLane][leadK], length[leadLane][leadK]);
                gaps[lane][k] = gap;
                // lone cars and same-lane following: the game's own following
                if (lanesWithCars < 2 || leadLane == lane) continue;
                float cap = Cap(gap, Math.Max(0f, speed[leadLane][leadK]), Math.Max(0f, speed[lane][k]), limit[lane], minGap, rate, period);
                if (cap == TurnLogic.None) continue;
                caps[lane][k] = cap;
                capped++;
            }
            return capped;
        }

        /// <summary>Bumper-to-bumper gap (m) of a car <paramref name="d"/> m from the merge point behind a leader
        /// <paramref name="dLeader"/> m from it and <paramref name="leaderLength"/> m long.</summary>
        public static float Gap(float d, float dLeader, float leaderLength) => d - dLeader - Math.Max(0f, leaderLength);

        /// <summary>The unlimited target speed (m/s) for a car <paramref name="gap"/> m behind a leader at
        /// <paramref name="vLeader"/> m/s (see the class).</summary>
        public static float Target(float gap, float vLeader, float minGap, float rate)
        {
            float a = Math.Max(0f, rate);
            return gap >= minGap
                ? vLeader + (float)Math.Sqrt(2f * a * (gap - minGap))
                : Math.Max(0f, vLeader - (float)Math.Sqrt(2f * a * (minGap - gap)));
        }

        /// <summary>The cap for a car at <paramref name="v"/> m/s, limited as described on the class;
        /// <see cref="TurnLogic.None"/> when it is at or above <paramref name="limit"/> or at least
        /// <see cref="ReleaseMargin"/> above <paramref name="v"/>.</summary>
        public static float Cap(float gap, float vLeader, float v, float limit, float minGap, float rate, float period)
        {
            // the car holds the cap until its next evaluation: judge it by the gap at that moment, so the car is never
            // above the easing curve by one period's closing (which cost ~(v - v_leader) * period of gap in tests)
            float cap = Target(GapAhead(gap, vLeader, v, period), vLeader, minGap, rate);
            cap = Math.Max(cap, v - Math.Max(0f, rate) * Math.Max(0f, period));
            cap = Math.Max(cap, 0f);
            // release only with room to spare: cap >= v alone freed a stopped car behind a stopped leader (0 >= 0)
            return cap >= limit || cap >= v + ReleaseMargin(period) ? TurnLogic.None : cap;
        }

        /// <summary>The gap (m) at the car's next speed evaluation, <paramref name="period"/> s from now, if both cars keep
        /// their speeds: gap - max(0, v - v_leader) * period (a gap that is opening is not credited).</summary>
        public static float GapAhead(float gap, float vLeader, float v, float period) =>
            gap - Math.Max(0f, v - vLeader) * Math.Max(0f, period);

        /// <summary>How far (m) above the minimum gap a car at <paramref name="v"/> m/s starts easing behind a leader at
        /// <paramref name="vLeader"/> m/s: (v - v_leader)² / (2 a) + (v - v_leader) * period (the one-evaluation look-ahead);
        /// 0 when it is not faster.</summary>
        public static float EasingStart(float v, float vLeader, float rate, float period)
        {
            float dv = v - vLeader;
            return dv <= 0f || rate <= 0f ? 0f : dv * dv / (2f * rate) + dv * Math.Max(0f, period);
        }
    }
}
