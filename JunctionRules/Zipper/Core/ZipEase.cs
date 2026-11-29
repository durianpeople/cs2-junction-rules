using System;
using System.Collections.Generic;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-073 addendum A (1.11.1, owner 29 Nov): the per-car easing state of one zipper group, game-independent
    /// (unit-tested). Owner report: easing cars "keep throttling and braking, not just slowing down". A raw per-update cap
    /// flapped on and off at the release margin and copied the leader's own speed wobble. With this state the planner
    /// (<see cref="ZipPlanner.Plan(List{int}, IList{float}[], IList{float}[], IList{float}[], float[], IList{long}[], IList{float}[], ZipEase, bool, float, float, float, float, List{float}[], List{float}[], ref int[])"/>)
    /// publishes an eased speed v_e per cross-lane follower instead (the step itself is <see cref="ZipPlanner.Eased"/>):
    /// - smoothed speed: every car in the zone has an exponential moving average of its own speed (<see cref="Observe"/>,
    ///   time constant <see cref="LeaderTau"/>); a follower's target uses its leader's average, not the leader's raw speed;
    /// - G: the "Minimum gap" setting, or with "Use the game's following distance" on, the stock equilibrium gap behind
    ///   that leader (<see cref="ZipStock.StockGap"/>);
    /// - target: <see cref="ZipPlanner.SoftTarget"/> (settling time <see cref="SettleTime"/>) at the leader's smoothed speed,
    ///   judged on the gap one evaluation period ahead (<see cref="ZipPlanner.GapAhead"/>); with the following-distance
    ///   option on it is also at most the stock follow speed (<see cref="ZipStock.StockSpeed"/>);
    /// - entry: a car without a v_e gets one only where the stateless <see cref="ZipPlanner.Cap"/> would cap it (the
    ///   JR-T-068f rule); v_e then starts at the car's own speed;
    /// - each plan v_e moves toward the target by at most rate * dt when falling (rate = the fixed rate the 1.10-1.11.3
    ///   "Easing rate" setting gave; since JR-T-077d the game shapes v_e with <see cref="ZipPlanner.Reach"/> instead, capped by
    ///   the "Strongest braking for merging" setting, and this legacy path runs only in tests) and
    ///   <see cref="RiseRate"/> * dt when rising (<see cref="Approach"/>), never below 0, so the cap never vanishes in one step;
    /// - release (no cap, v_e dropped) only when all three hold: v_e reached the lane limit or the car's speed plus
    ///   <see cref="ZipPlanner.ReleaseMargin"/>; the gap is at least G + <see cref="ReleaseBuffer"/>; and the car is not
    ///   closing on its leader (at most <see cref="ClosingEps"/> faster than the leader's smoothed speed).
    /// Lifecycle: an entry is created the first time a car is seen (average starts at its speed); its v_e counts only if
    /// it was set in this or the previous plan (<see cref="TryGetEased"/>), so a car not capped in a plan (it became the
    /// first car, follows on its own lane, or its leader left) re-enters by the entry rule; the whole entry is dropped at
    /// <see cref="End"/> when the car was not in the zone in that plan (it passed the merge point or left);
    /// <see cref="Clear"/> runs on a group reset or rebuild. The planner system keeps one per group in memory; nothing is saved.
    /// </summary>
    public sealed class ZipEase
    {
        /// <summary>Fastest rise (m/s²) of v_e toward a higher target or the release on the legacy fixed-rate path (tests only
        /// since JR-T-077d): gentle, below <see cref="ZipPlanner.GentleRate"/>, so a car leaving the curve speeds up smoothly
        /// instead of stepping to its free speed.</summary>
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
            public float Rise;     // JR-T-077e: seconds the necessary speed has stayed >= v_e + rise band (< 0: not pending)
            public bool Rising;    // JR-T-077e: a rise is pending (Rise valid)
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

        /// <summary>JR-T-083 (trace): the eased speed car <paramref name="id"/> got in this update (false: none set in it).</summary>
        public bool TryGetEasedNow(long id, out float ve)
        {
            if (m_Cars.TryGetValue(id, out Entry e) && e.VeStep > 0 && e.VeStep == m_Step)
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
            e.Rising = false;
            m_Cars[id] = e;
        }

        /// <summary>JR-T-077e (main D2, re-acceleration dead band): car <paramref name="id"/>'s necessary speed is above its
        /// eased speed by at least the rise band in this update. Returns for how long (s) that has held without a break: 0 at
        /// the first such update, + <paramref name="dt"/> at each further one.</summary>
        public float RisePending(long id, float dt)
        {
            m_Cars.TryGetValue(id, out Entry e);
            e.Rise = e.Rising ? e.Rise + Math.Max(0f, dt) : 0f;
            e.Rising = true;
            if (e.Seen == 0) e.Seen = m_Step;
            m_Cars[id] = e;
            return e.Rise;
        }

        /// <summary>JR-T-077e: ends a pending rise of car <paramref name="id"/> (the necessary speed fell back inside the band,
        /// fell below v_e, or the rise was taken).</summary>
        public void RiseReset(long id)
        {
            if (!m_Cars.TryGetValue(id, out Entry e) || !e.Rising) return;
            e.Rising = false;
            e.Rise = 0f;
            m_Cars[id] = e;
        }

        /// <summary>Ends an update: forgets cars not in the zone in it (a v_e not set in it goes stale by itself, see
        /// <see cref="TryGetEased"/>).</summary>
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
