using System;
using System.Collections.Generic;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-073 addendum A (1.11.1, owner 29 Nov): the per-car easing state of one zipper group, game-independent
    /// (unit-tested). Owner report: easing cars "keep throttling and braking, not just slowing down". A raw per-update cap
    /// flapped on and off at the release margin and copied the leader's own speed wobble. With this state the planner
    /// (<see cref="ZipPlanner.Plan(List{int}, IList{float}[], IList{float}[], IList{float}[], float[], IList{long}[], IList{float}[], ZipEase, bool, float, float, float, float, List{float}[], List{float}[], ref int[])"/>)
    /// publishes an eased speed v_e per car instead:
    /// - leader speed: an exponential moving average per car, time constant <see cref="LeaderTau"/>;
    /// - v_e moves toward the target (<see cref="ZipPlanner.Target"/> at the smoothed leader speed) by at most a * dt per
    ///   update when falling and <see cref="RiseRate"/> * dt when rising, so the cap never vanishes in one step;
    /// - release (no cap, the state is dropped) only when v_e reached the lane limit or the car's speed plus
    ///   <see cref="ZipPlanner.ReleaseMargin"/>, AND the gap is at least G + <see cref="ReleaseBuffer"/>, AND the car is not
    ///   closing on its leader (at most <see cref="ClosingEps"/> faster than the smoothed leader speed).
    /// Lifecycle: an entry is created the first time a car is seen (leader average) or first capped (v_e, starting at the
    /// car's speed); the v_e is dropped when the car is released or is not capped in an update (it became the first car,
    /// follows on its own lane, or its leader left); the whole entry is dropped when the car is no longer in the zone (it
    /// passed the merge point or left). The planner system keeps one per group in memory; nothing is saved.
    /// </summary>
    public sealed class ZipEase
    {
        /// <summary>Fastest rise (m/s²) of v_e toward a higher target or the release: gentle, below the 1.2 m/s² default
        /// easing rate, so a car leaving the curve speeds up smoothly instead of stepping to its free speed.</summary>
        public const float RiseRate = 1.0f;

        /// <summary>Time constant (s) of the leader speed average (a ±1 m/s wobble faster than this is mostly filtered).</summary>
        public const float LeaderTau = 1.0f;

        /// <summary>Extra gap (m) over G a car must have before it is released, so a released car is not recapped at once.</summary>
        public const float ReleaseBuffer = 2f;

        /// <summary>Settling time (s) of the eased target around G (<see cref="ZipPlanner.SoftTarget"/>): the gap error
        /// decays over about this long instead of being chased with the infinitely steep square root.</summary>
        public const float SettleTime = 2f;

        /// <summary>A car at most this much (m/s) faster than its smoothed leader counts as not closing.</summary>
        public const float ClosingEps = 0.1f;

        private struct Entry
        {
            public float Lead;     // smoothed own speed (used when this car leads)
            public float Ve;       // eased speed (valid when VeStep == the step it was set)
            public int Seen;       // step the car was last in the zone
            public int VeStep;     // step v_e was last set (0: none)
        }

        private readonly Dictionary<long, Entry> m_Cars = new Dictionary<long, Entry>();
        private readonly List<long> m_Remove = new List<long>();
        private int m_Step;

        /// <summary>Cars with an eased speed (capped in the last update).</summary>
        public int EasedCount
        {
            get
            {
                int c = 0;
                foreach (KeyValuePair<long, Entry> e in m_Cars) if (e.Value.VeStep == m_Step && m_Step > 0) c++;
                return c;
            }
        }

        /// <summary>Cars known (in the zone at the last update).</summary>
        public int Count => m_Cars.Count;

        /// <summary>Forgets everything (group reset or rebuilt).</summary>
        public void Clear()
        {
            m_Cars.Clear();
            m_Step = 0;
        }

        /// <summary>Starts an update.</summary>
        public void Begin() => m_Step++;

        /// <summary>Records car <paramref name="id"/> (in the zone) at speed <paramref name="v"/>: updates its smoothed speed
        /// over <paramref name="dt"/> s (the first sighting starts the average at v).</summary>
        public void Observe(long id, float v, float dt)
        {
            v = Math.Max(0f, v);
            if (m_Cars.TryGetValue(id, out Entry e))
            {
                float alpha = 1f - (float)Math.Exp(-Math.Max(0f, dt) / LeaderTau);
                e.Lead += (v - e.Lead) * alpha;
            }
            else
            {
                e.Lead = v;
                e.VeStep = 0;
            }
            e.Seen = m_Step;
            m_Cars[id] = e;
        }

        /// <summary>The smoothed speed (m/s) of car <paramref name="id"/>, or <paramref name="fallback"/> when unknown.</summary>
        public float Smoothed(long id, float fallback) => m_Cars.TryGetValue(id, out Entry e) ? e.Lead : fallback;

        /// <summary>The eased speed car <paramref name="id"/> had at the previous update (false: it was not capped).</summary>
        public bool TryGetEased(long id, out float ve)
        {
            if (m_Cars.TryGetValue(id, out Entry e) && e.VeStep > 0 && e.VeStep >= m_Step - 1)
            {
                ve = e.Ve;
                return true;
            }
            ve = 0f;
            return false;
        }

        /// <summary>Stores car <paramref name="id"/>'s eased speed for this update.</summary>
        public void SetEased(long id, float ve)
        {
            m_Cars.TryGetValue(id, out Entry e);
            e.Ve = ve;
            e.VeStep = m_Step;
            if (e.Seen == 0) e.Seen = m_Step;
            m_Cars[id] = e;
        }

        /// <summary>Drops car <paramref name="id"/>'s eased speed (released).</summary>
        public void Release(long id)
        {
            if (!m_Cars.TryGetValue(id, out Entry e)) return;
            e.VeStep = 0;
            m_Cars[id] = e;
        }

        /// <summary>Ends an update: forgets cars not in the zone any more and the v_e of cars not capped in it.</summary>
        public void End()
        {
            m_Remove.Clear();
            foreach (KeyValuePair<long, Entry> e in m_Cars)
                if (e.Value.Seen != m_Step) m_Remove.Add(e.Key);
            foreach (long id in m_Remove) m_Cars.Remove(id);
        }

        /// <summary>One easing step: <paramref name="ve"/> moved toward <paramref name="goal"/> by at most
        /// <paramref name="fall"/> * dt down or <see cref="RiseRate"/> * dt up.</summary>
        public static float Approach(float ve, float goal, float fall, float dt)
        {
            dt = Math.Max(0f, dt);
            return goal < ve ? Math.Max(goal, ve - Math.Max(0f, fall) * dt) : Math.Min(goal, ve + RiseRate * dt);
        }
    }
}
