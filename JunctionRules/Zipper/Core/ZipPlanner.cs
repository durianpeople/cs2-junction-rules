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
    /// <summary>JR-T-077: the last car past the merge point (see ZipPlanner.Plan): its source lane, id, distance to the merge
    /// point (negative past it), speed, length and braking. default = none.</summary>
    public struct ZipAnchor
    {
        public bool Valid;
        public int Lane;
        public long Id;
        public float Distance, Speed, Length, Braking;
    }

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
            float minGap, float rate, float period, List<float>[] caps, List<float>[] gaps, ref int[] work) =>
            Plan(order, dist, speed, length, limit, null, null, null, false, period, minGap, rate, period, caps, gaps, ref work);

        /// <summary>
        /// JR-T-073 (1.11.1): as above, plus
        /// - ids[i][k] = the car's id (keys of <paramref name="ease"/>), braking[i][k] = its CarData braking (m/s², null =
        ///   <see cref="ZipStock.DefaultBraking"/>);
        /// - ease = the group's easing state (addendum A, <see cref="ZipEase"/>; null = the stateless 1.11.0 <see cref="Cap"/>);
        ///   dt = seconds since the previous plan of this group (the planner's interval). With it each cross-lane follower
        ///   gets an eased speed v_e: the target is <see cref="Target"/> at the leader's smoothed speed, v_e falls toward it by
        ///   at most rate * dt and rises by at most <see cref="ZipEase.RiseRate"/> * dt per plan, and the car is released only
        ///   when v_e reached its lane limit or its speed + <see cref="ReleaseMargin"/>, the gap is at least G +
        ///   <see cref="ZipEase.ReleaseBuffer"/> and it is not closing on the leader. A car not yet eased starts only where
        ///   <see cref="Cap"/> would cap it (the JR-T-068f entry rule: slower and far-behind cars stay untouched);
        /// - stockGap = "Use the game's following distance" (addendum C): G is the stock equilibrium gap behind that leader
        ///   (<see cref="ZipStock.StockGap"/>) instead of minGap, and the target is also at most the stock follow speed
        ///   (<see cref="ZipStock.StockSpeed"/>); the easing above still governs how fast the car gets there, so it eases to
        ///   the game's own distance instead of braking at stock force.
        /// </summary>
        public static int Plan(List<int> order, IList<float>[] dist, IList<float>[] speed, IList<float>[] length, float[] limit,
            IList<long>[] ids, IList<float>[] braking, ZipEase ease, bool stockGap, float dt,
            float minGap, float rate, float period, List<float>[] caps, List<float>[] gaps, ref int[] work) =>
            Plan(order, dist, speed, length, limit, null, null, ids, braking, ease, stockGap, dt, minGap, rate, period, caps, gaps, ref work);

        /// <summary>
        /// JR-T-077 (1.11.4, owner 29 Nov): as above, plus zone[i] = lane i's zone length (m, the planner's reach; null = no
        /// ramp, the full gap everywhere). A follower behind a merge-order leader in ANOTHER lane needs only the ramped gap
        /// <see cref="Required"/>: level with its leader at the zone start, the full gap at the merge point, linear in its
        /// distance to the merge. It is eased toward a virtual leader <see cref="Shift"/> metres further ahead, so every rule
        /// above (soft target, stock speed, entry, release) applies to the ramped gap unchanged. Same-lane following stays stock.
        /// </summary>
        public static int Plan(List<int> order, IList<float>[] dist, IList<float>[] speed, IList<float>[] length, float[] limit,
            float[] zone, IList<bool> held, IList<long>[] ids, IList<float>[] braking, ZipEase ease, bool stockGap, float dt,
            float minGap, float rate, float period, List<float>[] caps, List<float>[] gaps, ref int[] work) =>
            Plan(order, dist, speed, length, limit, zone, held, default, ids, braking, ease, stockGap, dt, minGap, rate, period, caps, gaps, ref work);

        /// <summary>As above, plus <paramref name="anchor"/>: the last car that crossed the merge point while it is still near
        /// it. The first car in the order follows it with the ramp (full gap at d = 0) when it came from another lane, so
        /// the full gap holds up to the follower's own merge instead of ending when its leader crosses.</summary>
        public static int Plan(List<int> order, IList<float>[] dist, IList<float>[] speed, IList<float>[] length, float[] limit,
            float[] zone, IList<bool> held, ZipAnchor anchor, IList<long>[] ids, IList<float>[] braking, ZipEase ease, bool stockGap, float dt,
            float minGap, float rate, float period, List<float>[] caps, List<float>[] gaps, ref int[] work)
        {
            int n = dist.Length;
            if (ids == null) ease = null;
            if (ease != null) ease.Begin();
            int lanesWithCars = 0;
            for (int i = 0; i < n; i++)
            {
                caps[i].Clear();
                gaps[i].Clear();
                for (int k = 0; k < dist[i].Count; k++)
                {
                    caps[i].Add(TurnLogic.None);
                    gaps[i].Add(TurnLogic.None);
                    if (ease != null) ease.Observe(ids[i][k], speed[i][k], dt);
                }
                if (dist[i].Count > 0) lanesWithCars++;
            }
            if (ease != null && anchor.Valid) ease.Observe(anchor.Id, anchor.Speed, dt);
            if (order.Count == 0)
            {
                if (ease != null) ease.End();
                return 0;
            }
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
                bool first = leadLane < 0;
                prevLane = lane;
                prevK = k;
                float vLead, lenL, bL, dLead;
                long leadId;
                if (first)
                {
                    // the first car in the order is capped only behind the anchor (another lane's car past the merge)
                    if (Environment.GetEnvironmentVariable("JR_AN") != "1") continue;
                    vLead = Math.Max(0f, anchor.Speed); lenL = anchor.Length; dLead = anchor.Distance; leadId = anchor.Id;
                    bL = anchor.Braking > 0f ? anchor.Braking : ZipStock.DefaultBraking;
                    float bF0 = braking == null ? ZipStock.DefaultBraking : braking[lane][k];
                    if (!AnchorApplies(anchor, lane, stockGap ? ZipStock.StockGap(vLead, bL, bF0) : minGap)) continue;
                }
                else
                {
                    vLead = Math.Max(0f, speed[leadLane][leadK]); lenL = length[leadLane][leadK]; dLead = dist[leadLane][leadK];
                    leadId = ids == null ? 0 : ids[leadLane][leadK];
                    bL = braking == null ? ZipStock.DefaultBraking : braking[leadLane][leadK];
                }
                float gap = Gap(dist[lane][k], dLead, lenL);
                if (SeenAdj != null) gap -= SeenAdj(ids[lane][k], leadId, vLead);
                gaps[lane][k] = gap;
                // same-lane following: the game's own following
                if (!first && (lanesWithCars < 2 || leadLane == lane)) continue;
                // JR-T-077: with locks known, only a car pair-locked behind its leader is eased (an unlocked pair is one
                // neither car can keep behind the other at the easing rate: it goes by distance, uncapped)
                if (!first && Environment.GetEnvironmentVariable("JR_HO") == "1" && held != null && !(s < held.Count && held[s])) { if (DbgId != 0 && ids[lane][k] == DbgId) Console.WriteLine($"EZ id={DbgId} UNHELD slot={s} leader={leadId} leadLane={leadLane} lane={lane} d={dist[lane][k]:0.0} dLead={dLead:0.0}"); continue; }
                float v = Math.Max(0f, speed[lane][k]);
                float bF = braking == null ? ZipStock.DefaultBraking : braking[lane][k];
                float z = zone == null || lane >= zone.Length ? 0f : zone[lane];
                float dF = dist[lane][k];
                float cap;
                if (ease == null)
                {
                    float g = stockGap ? ZipStock.StockGap(vLead, bL, bF) : minGap;
                    if (R3) g = ZoneGap(g, z, v, lenL, rate);
                    cap = Cap(gap + Shift(dF, z, g, lenL), vLead, v, limit[lane], g, rate, period);
                }
                else
                {
                    cap = Eased(ease, ids[lane][k], ease.Smoothed(leadId, vLead), gap, v, bL, bF, limit[lane], stockGap,
                        dt, minGap, rate, period, dF, z, lenL);
                }
                // rule 3 (no overtaking), never eased: the stock following rule toward the leader's FRONT bumper
                float noPass = !first && Environment.GetEnvironmentVariable("JR_NP") != "0" && held != null && s < held.Count && held[s] ? NoPass(gap, vLead, lenL, bL, bF) : TurnLogic.None;
                if (noPass < (cap == TurnLogic.None ? Math.Min(limit[lane], v + ReleaseMargin(period)) : cap))
                {
                    cap = noPass;
                    // single source of truth (R4): the eased speed follows the no-pass cap down, so it rises again only by the easing rules
                    if (ease != null && ids != null && Environment.GetEnvironmentVariable("JR_SS") == "1") ease.SetEased(ids[lane][k], noPass);
                }
                if (cap == TurnLogic.None) continue;
                caps[lane][k] = cap;
                capped++;
            }
            if (ease != null) ease.End();
            return capped;
        }

        /// <summary>Navigation slices: a car is evaluated and moved once per this many frames, in the frame whose index mod
        /// this equals its UpdateFrame index (JRCarNavigationSystem.OnUpdate / CarMoveSystem: <c>frameIndex % 16</c>).</summary>
        public const int Slices = 16;

        /// <summary>
        /// JR-T-077: frames since a car in update slice <paramref name="slice"/> last moved, seen by a planner that runs in
        /// frame <paramref name="frame"/> BEFORE that frame's navigation (ZipperPlannerSystem updates before CarNavigationSystem):
        /// the last move was in the latest frame f &lt; frame with f % 16 == slice, so 1..16.
        /// </summary>
        public static int FramesSinceMove(uint frame, uint slice) => (int)((frame - slice - 1u) & (Slices - 1)) + 1;

        /// <summary>
        /// JR-T-077: a car's distance to the merge point brought to the planner's frame. Cars move in steps once per 16 frames
        /// in their own slice, so two cars read in the same plan were measured up to 15 frames apart (a leader that just moved
        /// looks up to 3.7 m further ahead at 50 km/h, and the follower's target jumps). Each distance is advanced by the
        /// car's speed over the frames since its last move: d - v * frames / 60 (never below 0).
        /// </summary>
        public static float DistanceNow(float d, float v, int framesSinceMove) => Math.Max(0f, Advance(d, v, framesSinceMove));

        /// <summary>As <see cref="DistanceNow"/> without the floor (a car past the merge point, the anchor): d - v * frames / 60.</summary>
        public static float Advance(float d, float v, int framesSinceMove) => d - Math.Max(0f, v) * framesSinceMove / FramesPerSecond;

        /// <summary>Metres beyond the full gap past which the anchor no longer leads: its rear is already that far past the
        /// merge point, so the follower reaches the merge with at least the full gap.</summary>
        public const float AnchorMargin = 5f;

        /// <summary>JR-T-077: whether <paramref name="anchor"/> leads the first car of the order on <paramref name="lane"/>:
        /// it exists, came from another lane (same lane = the game's own following), is past the merge point and its rear
        /// is at most the full gap <paramref name="fullGap"/> + <see cref="AnchorMargin"/> past it.</summary>
        public static bool AnchorApplies(ZipAnchor anchor, int lane, float fullGap) =>
            anchor.Valid && anchor.Lane != lane && anchor.Distance <= 0f
            && -anchor.Distance - Math.Max(0f, anchor.Length) <= fullGap + AnchorMargin;

        /// <summary>One eased follower (see the stateful <see cref="Plan(List{int}, IList{float}[], IList{float}[], IList{float}[], float[], IList{long}[], IList{float}[], ZipEase, bool, float, float, float, float, List{float}[], List{float}[], ref int[])"/>):
        /// its v_e for this plan, or <see cref="TurnLogic.None"/> when it is (or stays) released.</summary>
        public static float Eased(ZipEase ease, long id, float vLeadSmoothed, float gap, float v, float bLeader, float bFollower, float limit,
            bool stockGap, float dt, float minGap, float rate, float period) =>
            Eased(ease, id, vLeadSmoothed, gap, v, bLeader, bFollower, limit, stockGap, dt, minGap, rate, period, 0f, 0f, 0f);

        /// <summary>As above with the JR-T-077 ramp: <paramref name="d"/> = the follower's distance to the merge point,
        /// <paramref name="zone"/> = its zone length (0: no ramp), <paramref name="leaderLength"/> = the leader's length.
        /// The car is judged at the virtual gap gap + <see cref="Shift"/>.</summary>
        public static float Eased(ZipEase ease, long id, float vLeadSmoothed, float gap, float v, float bLeader, float bFollower, float limit,
            bool stockGap, float dt, float minGap, float rate, float period, float d, float zone, float leaderLength)
        {
            float g = stockGap ? ZipStock.StockGap(vLeadSmoothed, bLeader, bFollower) : minGap;
            if (R3) g = ZoneGap(g, zone, v, leaderLength, rate);
            gap += Shift(d, zone, g, leaderLength);
            // the virtual leader drifts back as the ramp grows: at v the requirement grows by v * slope per second
            float drift = FeedForward * Math.Max(0f, v) * RampSlope(d, zone, g, leaderLength);
            float vRef = Math.Max(0f, vLeadSmoothed - drift);
            float ahead = GapAhead(gap, vRef, v, period);
            float target = SoftTarget(ahead, vRef, g, rate, ZipEase.SettleTime);
            string sm = Environment.GetEnvironmentVariable("JR_SM");
            if (stockGap && sm == "1" && gap - Shift(d, zone, g, leaderLength) > 0f)
                target = Math.Min(target, ZipStock.StockSpeed(GapAhead(gap - Shift(d, zone, g, leaderLength), vLeadSmoothed, v, period), vLeadSmoothed, bLeader, bFollower));
            else if (stockGap && sm != "0" && sm != "1") target = Math.Min(target, ZipStock.StockSpeed(ahead, vLeadSmoothed, bLeader, bFollower) - drift);
            target = Math.Max(0f, target);
            float margin = ReleaseMargin(period);
            float ve;
            if (!ease.TryGetEased(id, out ve))
            {
                // entry: only where the stateless cap would cap the car (JR-T-068f ruling 3 and the release margin)
                float entry = Math.Max(Math.Max(target, v - Math.Max(0f, rate) * Math.Max(0f, period)), 0f);
                if (entry >= limit || entry >= v + margin) return TurnLogic.None;
                ve = v;
            }
            ve = Math.Max(0f, ZipEase.Approach(ve, target, rate, dt));
            bool risen = ve >= limit || ve >= v + margin;
            if (Environment.GetEnvironmentVariable("JR_RT") == "1") risen = risen || target >= limit || target >= v + margin;
            if (Environment.GetEnvironmentVariable("JR_RT") == "6") risen = risen || target >= v + margin;
            if (Environment.GetEnvironmentVariable("JR_RT") == "2" && target >= v + margin) ve = Math.Max(ve, target);
            if (Environment.GetEnvironmentVariable("JR_RT") == "3" || Environment.GetEnvironmentVariable("JR_RT") == "4")
            {
                int need = dt > 0f ? Math.Max(1, (int)Math.Round(period / dt)) : 1;
                if (ease.RoomyStreak(id, target >= v + margin && (Environment.GetEnvironmentVariable("JR_RT") == "4" || v - vRef <= ZipEase.ClosingEps), target, out float tmin) >= need) ve = Math.Max(ve, tmin);
            }
            if (Environment.GetEnvironmentVariable("JR_RT") == "5")
            {
                int need = dt > 0f ? Math.Max(1, (int)Math.Round(period / dt)) : 1;
                if (ease.RoomyStreak(id, target >= limit || target >= v + margin, target, out _) >= need) risen = true;
            }
            bool roomy = gap >= g + ZipEase.ReleaseBuffer;
            bool closing = v - vRef > ZipEase.ClosingEps;
            if (risen && roomy && !closing)
            {
                ease.Release(id);
                return TurnLogic.None;
            }
            if (DbgId != 0 && id == DbgId) Console.WriteLine($"EZ id={id} d={d:0.0} gap={gap - Shift(d, zone, g, leaderLength):0.00} req={Required(d, zone, g, leaderLength):0.00} g={g:0.00} vL={vLeadSmoothed:0.00} vRef={vRef:0.00} tgt={target:0.00} ve={ve:0.00} v={v:0.00}");
            ease.SetEased(id, ve);
            return ve;
        }

        /// <summary>
        /// JR-T-077 rule 1: the bumper gap (m) a follower <paramref name="d"/> m from the merge point needs behind a leader in
        /// another lane (<paramref name="leaderLength"/> m long) when the full gap is <paramref name="full"/>: a linear ramp
        /// in d over the zone (<paramref name="zone"/> m), from level (front bumpers side by side: -leaderLength, the
        /// no-overtaking floor of rule 3) at the zone start to the full gap at the merge point. zone &lt;= 0: the full gap.
        /// </summary>
        public static Func<long, long, float, float> SeenAdj;
        static readonly long DbgId = long.Parse(Environment.GetEnvironmentVariable("JR_DBGID") ?? "0");
        /// <summary>
        /// JR-T-077 R3 (main 29 Nov, short zones): the full gap at the merge point, limited to what a follower at
        /// <paramref name="v"/> m/s can open from level over the zone at the easing rate <paramref name="rate"/> and be back
        /// at its speed at the merge (slow down at rate for half the zone time, speed up for the other half: opening =
        /// rate * (zone / v)² / 4), less the leader's length (level = -leaderLength). zone &lt;= 0: <paramref name="full"/>.
        /// </summary>
        public static float ZoneGap(float full, float zone, float v, float leaderLength, float rate)
        {
            if (zone <= 0f) return full;
            float t = zone / Math.Max(1f, v);
            float open = Math.Max(0f, rate) * t * t * R3K - Math.Max(0f, leaderLength);
            float r = Math.Min(full, open);
            return R3Floor ? Math.Max(r, Math.Min(full, 0f)) : r;
        }
        public static bool R3 = Environment.GetEnvironmentVariable("JR_R3") == "1";
        static readonly float R3K = float.Parse(Environment.GetEnvironmentVariable("JR_R3K") ?? "0.25", System.Globalization.CultureInfo.InvariantCulture);
        public static bool R3Floor = Environment.GetEnvironmentVariable("JR_R3F") == "1";

        public static float Required(float d, float zone, float full, float leaderLength)
        {
            if (zone <= 0f) return full;
            float level = -Math.Max(0f, leaderLength);
            float end = RampEnd(zone, full, leaderLength);
            float r = 1f - Math.Max(0f, Math.Min(1f, (d - end) / (zone - end)));
            return level + r * (full - level);
        }

        /// <summary>Where (m from the merge point) the ramp reaches the full gap: full + leaderLength, the follower's distance
        /// when its leader reaches the merge point at the full gap (the planner loses the leader there), at most half the zone.</summary>
        public static float RampEnd(float zone, float full, float leaderLength) =>
            Environment.GetEnvironmentVariable("JR_RE") == "1" ? Math.Min(0.5f * Math.Max(0f, zone), Math.Max(0f, full) + Math.Max(0f, leaderLength)) : 0f;

        /// <summary>d<see cref="Required"/>/d(travel) (m per m driven) inside the ramp, else 0.</summary>
        public static float RampSlope(float d, float zone, float full, float leaderLength)
        {
            float end = RampEnd(zone, full, leaderLength);
            return zone <= 0f || d <= end || d >= zone ? 0f : Math.Max(0f, full + Math.Max(0f, leaderLength)) / (zone - end);
        }

        /// <summary>JR-T-077 rule 3: the highest speed (m/s) at which a follower <paramref name="gap"/> m behind a leader in
        /// another lane can still stay behind the leader's front bumper (level at most): the stock following rule
        /// (<see cref="ZipStock.StockSpeed"/>) toward a point <paramref name="leaderLength"/> m further ahead.</summary>
        public static float NoPass(float gap, float vLeader, float leaderLength, float bLeader, float bFollower) =>
            ZipStock.StockSpeed(gap + Math.Max(0f, leaderLength) + NPB * ZipState.BreakMetres + (Environment.GetEnvironmentVariable("JR_NE") == "1" ? 1f : NPS) * ZipStock.StockGap(vLeader, bLeader, bFollower), vLeader, bLeader, bFollower);
        static readonly float NPB = float.Parse(Environment.GetEnvironmentVariable("JR_NPB") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        static readonly float NPS = float.Parse(Environment.GetEnvironmentVariable("JR_NPS") ?? "0", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>How far (m) the ramp moves the leader ahead: full - <see cref="Required"/> (0 at the merge point).</summary>
        public static float FeedForward = float.Parse(System.Environment.GetEnvironmentVariable("JR_FF") ?? "1", System.Globalization.CultureInfo.InvariantCulture);

        public static float Shift(float d, float zone, float full, float leaderLength) =>
            Math.Max(0f, full - Required(d, zone, full, leaderLength));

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

        /// <summary>
        /// The eased target (m/s): like <see cref="Target"/> far from G, but with a finite slope (1 / <paramref name="settle"/>
        /// per metre) around it: v_leader ± (sqrt(2a|gap - G| + (a T)²) - a T). The plain square root is infinitely steep at G,
        /// so a car sampled every <see cref="NavEvalPeriod"/> s hunted around G (brake, throttle, brake); this curve lets the
        /// gap error decay over about T s instead, and its implied deceleration never exceeds a.
        /// </summary>
        public static float SoftTarget(float gap, float vLeader, float minGap, float rate, float settle)
        {
            float a = Math.Max(0f, rate);
            float c = a * Math.Max(0f, settle);
            float e = gap - minGap;
            float off = (float)Math.Sqrt(2f * a * Math.Abs(e) + c * c) - c;
            return e >= 0f ? vLeader + off : Math.Max(0f, vLeader - off);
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
