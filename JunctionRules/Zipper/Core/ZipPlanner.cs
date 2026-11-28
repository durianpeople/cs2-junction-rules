using System;
using System.Collections.Generic;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// Smooth zip planner for one zipper group, game-independent (unit-tested). Given the zip order
    /// (<see cref="TurnLogic.ZipOrder"/>, one lane index per car slot) and every car's distance to the merge point and
    /// speed, it gives each car a merge slot and, when that slot is later than the car would arrive on its own, a speed
    /// cap that brings it there on time instead of braking hard at the merge:
    /// - arrival_i = d_i / max(v_i, <see cref="TurnLogic.MinSpeed"/>);
    /// - slot_0 = arrival_0 (the car whose turn it is never waits);
    /// - slot_i = max(arrival_i, slot_{i-1} + gap) when car i is on a different lane from the car before it (a merge);
    ///   max(arrival_i, slot_{i-1}) when it follows on the same lane (stock following keeps its own gap);
    /// - cap_i = d_i / slot_i when slot_i is later than arrival_i, but never more than <see cref="MaxDecel"/> m/s²
    ///   below the current speed over one planner period, never below <see cref="Floor"/>, and none at or above the
    ///   limit. A car alone (only one lane has cars) or on time gets no cap.
    /// Caps only ever lower the game's own speed (the caller takes the minimum).
    /// </summary>
    public static class ZipPlanner
    {
        /// <summary>Largest planned slow-down (m/s²): a cap is never lower than speed - MaxDecel * period.</summary>
        public const float MaxDecel = 1.2f;

        /// <summary>Lowest cap (m/s): a zipper never plans a car to a stop; the game's own checks still can.</summary>
        public const float Floor = 2f;

        /// <summary>A slot this much later than the arrival (s) or less counts as on time.</summary>
        public const float OnTime = 0.05f;

        /// <summary>
        /// Plans one group. order = lane per slot (from <see cref="TurnLogic.ZipOrder"/>); dist[i][k], speed[i][k] =
        /// distance (m) to the merge point and speed (m/s) of lane i's k-th car in driving order; limit[i] = lane i's
        /// speed limit (m/s); gap = seconds between merging cars; period = seconds between plans. caps[i][k] is set to
        /// the cap (m/s) or <see cref="TurnLogic.None"/>; cars beyond the order get none. Returns the number of capped
        /// cars.
        /// </summary>
        public static int Plan(List<int> order, IList<float>[] dist, IList<float>[] speed, float[] limit, float gap, float period, List<float>[] caps)
        {
            int n = dist.Length;
            int lanesWithCars = 0;
            for (int i = 0; i < n; i++)
            {
                caps[i].Clear();
                for (int k = 0; k < dist[i].Count; k++) caps[i].Add(TurnLogic.None);
                if (dist[i].Count > 0) lanesWithCars++;
            }
            if (lanesWithCars < 2 || order.Count == 0) return 0;
            var idx = new int[n];
            float prevSlot = 0f;
            int prevLane = -1, capped = 0;
            for (int s = 0; s < order.Count; s++)
            {
                int lane = order[s];
                if (lane < 0 || lane >= n) continue;
                int k = idx[lane]++;
                if (k >= dist[lane].Count) continue;
                float d = Math.Max(0f, dist[lane][k]);
                float v = Math.Max(0f, speed[lane][k]);
                float arrival = TurnLogic.Eta(d, v);
                float slot = s == 0 ? arrival : Math.Max(arrival, lane != prevLane ? prevSlot + gap : prevSlot);
                prevSlot = slot;
                prevLane = lane;
                if (s == 0 || slot <= arrival + OnTime || slot <= 0f) continue;
                float cap = Cap(d, slot, v, limit[lane], period);
                if (cap == TurnLogic.None) continue;
                caps[lane][k] = cap;
                capped++;
            }
            return capped;
        }

        /// <summary>The cap that brings a car <paramref name="d"/> m away to the merge point in <paramref name="slot"/> s,
        /// limited as described on the class; <see cref="TurnLogic.None"/> when it would not slow the car.</summary>
        public static float Cap(float d, float slot, float v, float limit, float period)
        {
            float cap = d / slot;
            cap = Math.Max(cap, v - MaxDecel * Math.Max(0f, period));
            cap = Math.Max(cap, Floor);
            return cap >= limit ? TurnLogic.None : cap;
        }
    }
}
