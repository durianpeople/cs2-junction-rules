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
    /// - gap &gt;= G: cap = v_leader + sqrt(2 a (gap - G)) (a = the rate passed in; the 1.10-1.11.3 "Easing rate", tests only since JR-T-077d): the speed from which the car can slow to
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
        /// <summary>Frames since the anchor's last move (<see cref="ZipPlanner.FramesSinceMove"/>; 0 = unknown), for the seen gap.</summary>
        public int Moved;
    }

    /// <summary>
    /// JR-T-077 (main ruling R1): which car is the anchor, the last car past the merge point, for one group. Each plan the
    /// caller first re-reads the current anchor's distance past the merge point (<see cref="Keep"/>), then offers every
    /// front car a source lane lost since the last plan that is now past the merge point (<see cref="Offer"/>); the car
    /// nearest the merge point (the latest to cross) wins. Distances are m to the merge point, &lt;= 0 past it.
    /// </summary>
    public sealed class ZipAnchorTrack
    {
        /// <summary>A re-read this much (m) nearer the merge point than the last one means another car / lane: dropped.</summary>
        public const float BackTolerance = 0.5f;

        public bool Valid { get; private set; }
        public long Id { get; private set; }
        public int Lane { get; private set; }
        /// <summary>The anchor's last read distance to the merge point (m, &lt;= 0).</summary>
        public float Distance { get; private set; }

        public void Clear() { Valid = false; Id = 0; Lane = -1; Distance = 0f; }

        /// <summary>The anchor's distance now; false (caller clears) when it is no longer past the merge point or reads
        /// nearer to it than before (it left the target lane).</summary>
        public bool Keep(float dist)
        {
            if (!Valid || dist > 0f || dist > Distance + BackTolerance) return false;
            Distance = dist;
            return true;
        }

        /// <summary>Offers car <paramref name="id"/> from source <paramref name="lane"/>, <paramref name="dist"/> m to the
        /// merge point; true when it becomes the anchor (past the merge point and nearer to it than the current anchor).</summary>
        public bool Offer(long id, int lane, float dist)
        {
            if (dist > 0f || (Valid && dist <= Distance)) return false;
            Valid = true; Id = id; Lane = lane; Distance = dist;
            return true;
        }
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
            float minGap, float rate, float period, List<float>[] caps, List<float>[] gaps, ref int[] work) =>
            Plan(order, dist, speed, length, limit, zone, held, anchor, null, ids, braking, ease, stockGap, dt, minGap, rate, period, caps, gaps, ref work);

        /// <summary>
        /// JR-T-077 (1.11.4), the full planner. Beyond the overloads above:
        /// - held[s] (<see cref="ZipState.Held"/>; null = every cross-lane pair): only a car pair-locked behind the car in the
        ///   slot before it is eased; an unlocked pair (neither car can stay behind the other at <see cref="GentleRate"/>) goes by
        ///   distance, uncapped. A held car also gets the no-overtaking cap <see cref="NoPass"/> (rule 3), never eased; when
        ///   it binds the eased speed follows it down (one source of truth per car), so it rises again only by the easing rules;
        /// - anchor: the first car in the order follows the last car past the merge point (<see cref="AnchorApplies"/>);
        /// - moved[i][k] (null = none) = frames since each car's last move (<see cref="FramesSinceMove"/>): the gap is the one
        ///   the follower sees at its own move, the leader's last stored position (CarLaneSpeedIterator.UpdateMaxSpeed reads
        ///   it), i.e. the extrapolated gap less v_leader * ((moved_leader - moved_follower) &amp; 15) / 60 (main ruling R5);
        /// - the full gap is limited by the zone (<see cref="ZoneGap"/>, R3).
        /// </summary>
        public static int Plan(List<int> order, IList<float>[] dist, IList<float>[] speed, IList<float>[] length, float[] limit,
            float[] zone, IList<bool> held, ZipAnchor anchor, IList<int>[] moved, IList<long>[] ids, IList<float>[] braking, ZipEase ease,
            bool stockGap, float dt, float minGap, float rate, float period, List<float>[] caps, List<float>[] gaps, ref int[] work) =>
            Plan(order, dist, speed, length, limit, zone, held, null, anchor, moved, ids, braking, ease, stockGap, dt, minGap, rate, period, caps, gaps, ref work);

        /// <summary>JR-T-077c (owner F1): as above, plus firm[s] (<see cref="ZipState.Firm"/>; null = none): the car in slot s
        /// leaves the slot to a waiting car. Since JR-T-077d (N1) a firm car falls at up to the same ceiling as every car
        /// (<paramref name="rate"/>, the "Strongest braking for merging" setting) and aims only for the crash-free gap
        /// (<see cref="FullGap"/>) instead of the ease gap.</summary>
        public static int Plan(List<int> order, IList<float>[] dist, IList<float>[] speed, IList<float>[] length, float[] limit,
            float[] zone, IList<bool> held, IList<bool> firm, ZipAnchor anchor, IList<int>[] moved, IList<long>[] ids, IList<float>[] braking, ZipEase ease,
            bool stockGap, float dt, float minGap, float rate, float period, List<float>[] caps, List<float>[] gaps, ref int[] work,
            ZipPlanTrace trace = null)
        {
            int n = dist.Length;
            if (trace != null) trace.Begin();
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
            // JR-T-077d (N1): the previous slot's predicted motion (see Lead), handed to the next car as its leader's prediction
            Lead prevLead = default;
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
                int movedL;
                Lead lead;
                // this car's own prediction for the next slot, until it is capped below
                // the leader's speed for predictions is its smoothed speed (073 addendum A, LeaderTau), so a leader's speed
                // jitter does not shake its follower's necessary speed
                // (the first car in the order is free to go: credited with the acceleration it is seen making, at most the
                // launch rate; any other uncapped car is predicted to hold its speed, it may be following a car the planner
                // does not see)
                float vSm = ease != null && ids != null ? ease.Smoothed(ids[lane][k], speed[lane][k]) : speed[lane][k];
                Lead own = first ? Lead.Free(dist[lane][k], vSm, speed[lane][k], limit[lane]) : Lead.Hold(dist[lane][k], vSm);
                if (first)
                {
                    // the first car in the order is capped only behind the anchor (another lane's car past the merge)
                    vLead = Math.Max(0f, anchor.Speed); lenL = anchor.Length; dLead = anchor.Distance; leadId = anchor.Id;
                    movedL = anchor.Moved;
                    bL = anchor.Braking > 0f ? anchor.Braking : ZipStock.DefaultBraking;
                    prevLead = own;
                    if (!AnchorApplies(anchor, lane, FullGap(stockGap, minGap, speed[lane][k], vLead)))
                    {
                        if (trace != null) trace.Add(s, lane, k, -1, -1);   // JR-T-083: first car, free (no anchor ahead)
                        continue;
                    }
                    // the anchor is past the merge point on the target lane: predicted at its speed (no acceleration credited)
                    lead = Lead.Hold(dLead, ease != null ? ease.Smoothed(leadId, vLead) : vLead);
                }
                else
                {
                    vLead = Math.Max(0f, speed[leadLane][leadK]); lenL = length[leadLane][leadK]; dLead = dist[leadLane][leadK];
                    leadId = ids == null ? 0 : ids[leadLane][leadK];
                    bL = braking == null ? ZipStock.DefaultBraking : braking[leadLane][leadK];
                    movedL = moved == null ? 0 : moved[leadLane][leadK];
                    lead = prevLead;
                    prevLead = own;
                }
                float gap = Gap(dist[lane][k], dLead, lenL);
                if (moved != null) gap -= SeenLag(vLead, movedL, moved[lane][k]);
                gaps[lane][k] = gap;
                // JR-T-083: the live trace's per-slot record (null = off: no work)
                int ts = trace != null ? trace.Add(s, lane, k, first ? -2 : leadLane, first ? -1 : leadK) : -1;
                if (ts >= 0)
                {
                    if (held != null && s < held.Count && held[s]) trace.Flags[ts] |= ZipPlanTrace.FlagHeld;
                    if (!first && firm != null && s < firm.Count && firm[s]) trace.Flags[ts] |= ZipPlanTrace.FlagFirm;
                }
                // same-lane following: the game's own following
                if (!first && (lanesWithCars < 2 || leadLane == lane))
                {
                    if (ts >= 0) trace.Flags[ts] |= ZipPlanTrace.FlagSameLane;
                    continue;
                }
                // JR-T-077: with locks known, only a car pair-locked behind its leader is eased (an unlocked pair is one
                // neither car can keep behind the other at GentleRate: it goes by distance, uncapped)
                if (!first && held != null && !(s < held.Count && held[s]))
                {
                    if (ts >= 0) trace.Flags[ts] |= ZipPlanTrace.FlagUnlocked;
                    continue;
                }
                float v = Math.Max(0f, speed[lane][k]);
                float bF = braking == null ? ZipStock.DefaultBraking : braking[lane][k];
                float z = zone == null || lane >= zone.Length ? 0f : zone[lane];
                float dF = dist[lane][k];
                // JR-T-077b lead-in before the zone: only a car ahead of level is brought back (an eased one until released)
                bool pre = z > 0f && dF > z;
                float cap;
                bool isFirm = !first && firm != null && s < firm.Count && firm[s];
                // JR-T-077d (N1, owner 29 Nov): the necessary speed, the highest speed that held to the merge point still
                // arrives with the required gap behind the leader's predicted motion (seen at the follower's own move, R5)
                if (moved != null) lead.D += SeenLag(vLead, movedL, moved[lane][k]);
                float need = Necessary(dF, v, lead, lenL, limit[lane], stockGap, minGap, bL, bF, z, isFirm, rate);
                if (ts >= 0)
                {
                    trace.Need[ts] = need;
                    trace.Req[ts] = Required(v, vLead, v, lenL, stockGap, minGap, bL, bF, z, isFirm);
                    if (pre) trace.Flags[ts] |= ZipPlanTrace.FlagLeadIn;
                    if (first) trace.Flags[ts] |= ZipPlanTrace.FlagAnchor;
                    if (ease != null && ease.TryGetEased(ids[lane][k], out _)) trace.Flags[ts] |= ZipPlanTrace.FlagWasEased;
                }
                if (ease == null)
                    cap = need >= limit[lane] || need >= v + ReleaseMargin(period) ? TurnLogic.None
                        : Math.Max(need, v - Math.Max(0f, rate) * Math.Max(0f, period));
                else
                    cap = Reach(ease, ids[lane][k], need, v, limit[lane], dt, rate, period);
                // rule 3 (no overtaking), never eased: the stock following rule toward the leader's FRONT bumper
                // (JR-T-077b: not before the zone, where the eased target alone brings the car to level by the zone start)
                float noPass = !first && held != null && s < held.Count && held[s] && !pre
                    ? NoPass(gap, vLead, lenL, bL, bF) : TurnLogic.None;
                if (noPass < (cap == TurnLogic.None ? Math.Min(limit[lane], v + ReleaseMargin(period)) : cap))
                {
                    cap = noPass;
                    if (ts >= 0) trace.Flags[ts] |= ZipPlanTrace.FlagNoPass;
                    // single source of truth (R4): the eased speed follows the no-pass cap down, so it rises again only by the easing rules
                    if (ease != null) ease.SetEased(ids[lane][k], noPass);
                }
                if (cap == TurnLogic.None) continue;
                caps[lane][k] = cap;
                capped++;
                // a capped car is predicted to hold its necessary speed (or the lower cap) to the merge point and beyond
                prevLead = Lead.Hold(dF, Math.Min(cap, Math.Max(need, 0f)));
            }
            if (ease != null) ease.End();
            return capped;
        }


        // ---------------------------------------------------------------------------------------------------------------
        // JR-T-077d (owner approved 29 Nov, N1 "necessary speed"): replaces the fixed easing rate as the shaping mechanism.
        // ---------------------------------------------------------------------------------------------------------------

        /// <summary>JR-T-077d: the gentle reference deceleration (m/s², the 1.11.x default "Easing rate") used only to decide
        /// what counts as reachable by gentle easing: the short-zone reach of the game's following gap (owner ruling G,
        /// <see cref="ZoneGap"/>), the lead-in length (<see cref="PreZone"/>) and the 073 lock feasibility (ZipState). It does
        /// not shape speed: speed is shaped by <see cref="Necessary"/> + <see cref="Reach"/> under the braking ceiling.</summary>
        public const float GentleRate = 1.2f;

        /// <summary>JR-T-077d: the horizon (s) over which a car reaches its necessary speed: decel = (v_e - target) / horizon,
        /// at most the braking ceiling. 1 s = about 4 navigation evaluations (<see cref="NavEvalPeriod"/> 0.267 s), so a
        /// correction is spread over several evaluations (no one-step jump), yet the car follows its target within 1-2 s; the
        /// target itself is recomputed every plan from the whole remaining distance, so no lag builds up.</summary>
        public const float Horizon = 1f;

        /// <summary>JR-T-077d: acceleration (m/s²) credited to an uncapped car (free to go) when predicting its arrival: the
        /// same low bound as the F1 launch (<see cref="ZipState.WaitLaunch"/>), so a follower never counts on a leader being
        /// earlier than it will be.</summary>
        public const float LaunchAccel = ZipState.WaitLaunch;

        /// <summary>JR-T-077d: one car's predicted motion: distance to the merge point now (m, negative past it), speed now,
        /// acceleration credited and the speed it stops accelerating at.</summary>
        public struct Lead
        {
            public float D, V, A, VMax;

            /// <summary>An uncapped car seen at smoothed speed <paramref name="v"/> and raw speed <paramref name="vNow"/>:
            /// credited with the acceleration it is seen making, (vNow - v) / <see cref="ZipEase.LeaderTau"/> (the lag of
            /// the smoothed speed behind a steady acceleration), at most <see cref="LaunchAccel"/>, and only for one
            /// <see cref="Horizon"/> past its speed now (at most its lane limit): a seen acceleration is not extrapolated
            /// further (a wobbling leader is not credited a run to the limit). A car cruising (or stopped) is credited none:
            /// a follower never counts on a leader speeding up that does not.</summary>
            public static Lead Free(float d, float v, float vNow, float limit)
            {
                v = Math.Max(0f, v);
                float a = Math.Min(LaunchAccel, Math.Max(0f, (vNow - v) / ZipEase.LeaderTau));
                float vMax = Math.Max(v, vNow + a * Horizon);
                if (limit > 0f && limit < TurnLogic.None) vMax = Math.Min(vMax, Math.Max(limit, v));
                return new Lead { D = d, V = v, A = a, VMax = a > 0f ? vMax : v };
            }

            /// <summary>A capped car (or the anchor): holds <paramref name="v"/> (no acceleration credited).</summary>
            public static Lead Hold(float d, float v) => new Lead { D = d, V = Math.Max(0f, v), A = 0f, VMax = Math.Max(0f, v) };

            /// <summary>Distance (m) travelled in <paramref name="t"/> s.</summary>
            public float Travel(float t)
            {
                if (t <= 0f) return 0f;
                if (A <= 0f || V >= VMax) return V * t;
                float tu = (VMax - V) / A;
                return t <= tu ? V * t + 0.5f * A * t * t : V * tu + 0.5f * A * tu * tu + VMax * (t - tu);
            }

            /// <summary>Speed (m/s) after <paramref name="t"/> s.</summary>
            public float SpeedAt(float t) => A <= 0f ? V : Math.Min(VMax, V + A * Math.Max(0f, t));

            /// <summary>True when it never moves (a stopped car held at 0).</summary>
            public bool Stationary => V <= 0.01f && (A <= 0f || VMax <= 0.01f);
        }

        /// <summary>
        /// JR-T-077d (N1, design point 1): the HIGHEST speed (m/s, at most <paramref name="limit"/>) that, held until the
        /// merge point, still arrives with the required gap behind the leader's predicted motion <paramref name="lead"/>. The
        /// car's own way there is modelled: from <paramref name="v"/> down to the candidate over the reach time (Reach:
        /// (v - target) / <see cref="Horizon"/>, at most <paramref name="ceiling"/>), then holding it; a rise is credited at
        /// once. The gap (measured along the merged lane, d - leaderD - leaderLength) is judged where the car reaches the merge
        /// point, where it ends slowing (if later) and one horizon ahead (if later; a car already past the merge point: one
        /// horizon ahead), so the rule runs on continuously as car following past the merge point. Required gap = the game's
        /// following gap (<see cref="EaseGap"/>) where gentle easing reaches it over the zone (<see cref="ZoneGap"/> at
        /// <see cref="GentleRate"/>, owner ruling G), floored at the crash-free gap (owner O3; a firm follower, F1, only the
        /// crash-free gap), at the follower's and the leader's predicted speeds at that moment; with the fixed gap G (setting
        /// off), G plus the crash-free closing term. A car already slow enough gets &gt;= its speed (no reduction: merge fast).
        /// A leader that never moves (held at 0): the speed from which the car still stops at <see cref="GentleRate"/> the
        /// standstill gap behind it (before the merge point when the leader has not reached it: stop only where the merge is
        /// blocked), less one horizon of travel.
        /// </summary>
        public static float Necessary(float d, float v, Lead lead, float leaderLength, float limit, bool stockGap, float minGap,
            float bLeader, float bFollower, float zone, bool firm, float ceiling = 0f)
        {
            float hi = limit > 0f && limit < TurnLogic.None ? limit : Math.Max(v, 0f) + 20f;
            if (lead.Stationary)
            {
                // stop the required standstill gap behind it, measured along the merged lane (a leader still before the
                // merge point: before the merge point, never level with or past its leader in merge order)
                // (less one horizon of travel at its speed: the car follows this falling target one horizon behind)
                float room = d - lead.D - Math.Max(0f, leaderLength)
                    - Required(0f, 0f, v, leaderLength, stockGap, minGap, bLeader, bFollower, zone, firm) - Math.Max(0f, v) * Horizon;
                return Math.Min(hi, (float)Math.Sqrt(2f * GentleRate * Math.Max(0f, room)));
            }
            if (Arrives(d, hi, v, lead, leaderLength, stockGap, minGap, bLeader, bFollower, zone, firm, ceiling)) return hi;
            float lo = 0f;
            for (int i = 0; i < 20; i++)   // 20 / 2^20 m/s resolution: no sub-mm/s dither
            {
                float m = 0.5f * (lo + hi);
                if (m <= 0f) break;
                if (Arrives(d, m, v, lead, leaderLength, stockGap, minGap, bLeader, bFollower, zone, firm, ceiling)) lo = m; else hi = m;
            }
            return lo;
        }

        /// <summary>Whether holding <paramref name="vt"/> to the merge point keeps the required gap (see <see cref="Necessary"/>).</summary>
        private static bool Arrives(float d, float vt, float v, Lead lead, float leaderLength, bool stockGap, float minGap,
            float bLeader, float bFollower, float zone, bool firm, float ceiling)
        {
            // the follower's own motion: from v down to vt over the reach time (Reach: (v - vt) / Horizon, at most the
            // ceiling), then holding vt; a rise is credited at once (it only arrives later than that, never earlier)
            v = Math.Max(0f, v);
            float c = ceiling > 0f ? ceiling : ZipStock.FirmBrake;
            float tau = vt < v ? Math.Max(Horizon, (v - vt) / c) : 0f;
            float a = tau > 0f ? (v - vt) / tau : 0f;
            float sTau = tau > 0f ? 0.5f * (v + vt) * tau : 0f;
            // judged where it reaches the merge point (a car already past it: one horizon ahead), and, when it reaches the merge point
            // while still slowing, again where it ends slowing (the gap is smallest there while it is still faster)
            float tm;
            if (d <= 0f) tm = Horizon;   // already past it: one horizon ahead (a car-following look-ahead, no jitter)
            else if (tau > 0f && d <= sTau) tm = (v - (float)Math.Sqrt(Math.Max(0f, v * v - 2f * a * d))) / Math.Max(1e-4f, a);
            else if (vt <= 1e-3f) return true;   // stops short of the merge point
            else tm = tau + (d - sTau) / vt;
            if (!GapHolds(tm, d, vt, v, tau, a, sTau, lead, leaderLength, stockGap, minGap, bLeader, bFollower, zone, firm)) return false;
            if (tau > tm && !GapHolds(tau, d, vt, v, tau, a, sTau, lead, leaderLength, stockGap, minGap, bLeader, bFollower, zone, firm)) return false;
            // and one horizon ahead when it gets there sooner, so the rule runs on continuously past the merge point
            return Horizon <= Math.Max(tm, tau) || GapHolds(Horizon, d, vt, v, tau, a, sTau, lead, leaderLength, stockGap, minGap, bLeader, bFollower, zone, firm);
        }

        private static bool GapHolds(float t, float d, float vt, float v, float tau, float a, float sTau, Lead lead, float leaderLength,
            bool stockGap, float minGap, float bLeader, float bFollower, float zone, bool firm)
        {
            float s = t < tau ? v * t - 0.5f * a * t * t : sTau + vt * (t - tau);
            float vf = t < tau ? v - a * t : vt;
            float gap = (d - s) - (lead.D - lead.Travel(t)) - Math.Max(0f, leaderLength);
            return gap >= Required(vf, lead.SpeedAt(t), v, leaderLength, stockGap, minGap, bLeader, bFollower, zone, firm);
        }

        /// <summary>The required gap (m) at follower speed <paramref name="vt"/> behind a leader at <paramref name="vl"/>:
        /// the eased gap where gentle easing reaches it (a firm follower: the full gap), floored at the crash-free gap.
        /// "Use the game's following distance" OFF (fixed gap G): G plus the same closing term as the crash-free gap,
        /// (vt² - vl²) / (2 * <see cref="ZipStock.FirmBrake"/>), so a faster follower arriving at G can still shed its
        /// speed difference without closing under G after the merge point.</summary>
        private static float Required(float vt, float vl, float v, float leaderLength, bool stockGap, float minGap,
            float bLeader, float bFollower, float zone, bool firm)
        {
            float g = Math.Max(ZoneGap(firm ? FullGap(stockGap, minGap, vt, vl) : EaseGap(stockGap, minGap, vt, vl, bLeader, bFollower),
                zone, v, leaderLength, GentleRate), FloorGap(stockGap, vt, vl));
            return stockGap ? g : g + Math.Max(0f, vt * vt - vl * vl) / (2f * ZipStock.FirmBrake);
        }

        /// <summary>JR-T-077e (main D2, 29 Nov): the necessary speed must exceed the eased speed by at least this much (m/s)
        /// before an eased car re-accelerates (a dead band against throttle/brake flapping on small rises).</summary>
        public const float RiseBand = 0.5f;

        /// <summary>JR-T-077e (main D2): ... and it must stay that far above for this long (s): one nav period (16 frames), the
        /// time a car keeps one m_MaxSpeed anyway.</summary>
        public const float RiseHold = NavEvalPeriod;

        /// <summary>
        /// JR-T-077d (N1, design points 2-4): one plan step of a car's eased speed v_e toward its necessary speed
        /// <paramref name="need"/>: falling, at (v_e - need) / <see cref="Horizon"/>, at most <paramref name="ceiling"/> (the
        /// "Strongest braking for merging" setting, below hard braking): a small correction is soft, a big one firm, and no
        /// fixed rate. Rising (JR-T-077e, main D2: dead band against throttle/brake flapping): only when the necessary speed
        /// is at least <see cref="RiseBand"/> above v_e and has stayed so for <see cref="RiseHold"/> (one nav period); then at
        /// once to the necessary speed (or released). A smaller rise keeps v_e. v_e never sits more than the release margin
        /// above the car's own speed (so a car held lower by the game reacts at once), and while a rise waits it is not held
        /// below the car's own speed where the necessary speed allows that speed. An eased car is released
        /// (<see cref="TurnLogic.None"/>) only when the necessary speed reaches the lane limit (after the rise is taken, or
        /// inside the band); a car not yet eased is released at the lane limit or v + <see cref="ReleaseMargin"/> and starts
        /// only where it would be capped (the JR-T-068f entry rule), with no rise to wait for.
        /// </summary>
        public static float Reach(ZipEase ease, long id, float need, float v, float limit, float dt, float ceiling, float period)
        {
            float margin = ReleaseMargin(period);
            v = Math.Max(0f, v);
            need = Math.Max(0f, need);
            bool free = need >= limit || need >= v + margin;
            if (!ease.TryGetEased(id, out float ve))
            {
                ease.RiseReset(id);
                if (free)
                {
                    ease.Release(id);
                    return TurnLogic.None;
                }
                ve = Approach(v, need, ceiling, dt);
                ease.SetEased(id, ve);
                return ve;
            }
            ve = Math.Min(ve, v + margin);
            if (need > ve)
            {
                // while a rise waits (or is inside the band) v_e is kept, but never below the car's own speed where the
                // necessary speed allows that speed (N1: no reduction more than necessary; holding v_e under v would brake
                // a car whose speed is already fine, then let it accelerate again: the very flapping the band is for)
                float hold = Math.Max(ve, Math.Min(need, v));
                if (need - ve >= RiseBand)
                {
                    // a real rise: taken once it has held for one nav period
                    if (ease.RisePending(id, dt) < RiseHold - 1e-4f)
                    {
                        ease.SetEased(id, hold);
                        return hold;
                    }
                    ease.RiseReset(id);
                }
                else
                {
                    // inside the band: v_e stays (released only at the lane limit)
                    ease.RiseReset(id);
                    if (need < limit)
                    {
                        ease.SetEased(id, hold);
                        return hold;
                    }
                }
                // the rise is taken: to the necessary speed, kept eased (released only when free at the lane limit). Releasing
                // at v + margin here let the car accelerate at its full rate past the necessary speed and be recapped below
                // it (a step up then a dip: more flips in e/g/i in the sim)
                if (need >= limit)
                {
                    ease.Release(id);
                    return TurnLogic.None;
                }
                ease.SetEased(id, need);
                return need;
            }
            // falls stay immediate (up to the ceiling)
            ease.RiseReset(id);
            ve = Approach(ve, need, ceiling, dt);
            ease.SetEased(id, ve);
            return ve;
        }

        /// <summary>JR-T-077d: v_e after <paramref name="dt"/> s toward <paramref name="need"/>: up at once, down at
        /// (v_e - need) / <see cref="Horizon"/>, at most <paramref name="ceiling"/> m/s², never below need.</summary>
        public static float Approach(float ve, float need, float ceiling, float dt)
        {
            if (need >= ve) return need;
            float a = Math.Min(Math.Max(0f, ceiling), (ve - need) / Horizon);
            return Math.Max(need, ve - a * Math.Max(0f, dt));
        }

        /// <summary>
        /// JR-T-077b (zone entry by anticipation): how far (m) before the zone start the planner already scans, orders and
        /// eases cars, so a follower is brought back to level gently before the zone's no-overtaking cap
        /// (<see cref="NoPass"/>) applies: the distance to slow from the lane limit to standstill at <paramref name="rate"/>,
        /// limit² / (2 rate), at most <see cref="PreZoneMax"/>. Only where the road goes on: the scan still stops at the first
        /// upstream junction (ZipZone.Walk), so a zone cut short by a junction gets no lead-in.
        /// </summary>
        /// <remarks>JR-T-077d: callers pass <see cref="GentleRate"/> (the lead-in length is unchanged by the N1 planner).</remarks>
        public static float PreZone(float limit, float rate) =>
            rate <= 0f || !(limit > 0f) ? 0f : Math.Min(PreZoneMax, limit * limit / (2f * rate));

        /// <summary>Upper bound (m) of <see cref="PreZone"/>.</summary>
        public const float PreZoneMax = 150f;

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

        /// <summary>JR-T-077 R5: how much less (m) gap the follower sees at its own move than the extrapolated gap: the leader
        /// moved <paramref name="movedLeader"/> frames ago, the follower <paramref name="movedFollower"/>; when the follower
        /// next moves the leader's stored position is ((movedLeader - movedFollower) &amp; 15) frames old. 0 when either is unknown (0).</summary>
        public static float SeenLag(float vLeader, int movedLeader, int movedFollower) =>
            movedLeader <= 0 || movedFollower <= 0 ? 0f
            : Math.Max(0f, vLeader) * ((movedLeader - movedFollower) & (Slices - 1)) / FramesPerSecond;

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
            bool stockGap, float dt, float minGap, float rate, float period, float d, float zone, float leaderLength) =>
            Eased(ease, id, vLeadSmoothed, gap, v, bLeader, bFollower, limit, stockGap, dt, minGap, rate, period, d, zone, leaderLength, rate);

        /// <summary>As above; <paramref name="fall"/> = the most the eased speed may fall per second (the easing rate, or
        /// <see cref="ZipStock.FirmBrake"/> for a car leaving a waiting car its slot, JR-T-077c F1).</summary>
        public static float Eased(ZipEase ease, long id, float vLeadSmoothed, float gap, float v, float bLeader, float bFollower, float limit,
            bool stockGap, float dt, float minGap, float rate, float period, float d, float zone, float leaderLength, float fall)
        {
            // JR-T-077c: an easing car aims for the game's following distance where the zone lets it open that at the easing
            // rate (the game restores it right after the merge anyway: a smaller gap there = a late dip, more speed change);
            // the crash-free gap stays the floor and the slot test. A firm follower (F1, fall above the easing rate) aims only
            // for the crash-free gap.
            // the closing term is judged at the speed the target curve itself allows at this gap (ClosingSpeed), not at the car's
            // own speed: judged at v it fed back (dG/dv = v / FirmBrake, ~5 m per m/s) and the cap hunted around the leader's speed
            float vc = ClosingSpeed(gap, vLeadSmoothed, rate, limit);
            float g = Math.Max(ZoneGap(fall > rate ? FullGap(stockGap, minGap, vc, vLeadSmoothed)
                : EaseGap(stockGap, minGap, vc, vLeadSmoothed, bLeader, bFollower), zone, v, leaderLength, rate), FloorGap(stockGap, vc, vLeadSmoothed));
            gap += LeadShift(d, zone, g, leaderLength);
            // feed-forward: the virtual leader drifts back as the ramp grows, at v the requirement grows by v * slope per
            // second, so the target follows a leader that much slower (no steady lag behind the ramp)
            float drift = Math.Max(0f, v) * LeadSlope(d, zone, g, leaderLength);
            float vRef = Math.Max(0f, vLeadSmoothed - drift);
            float ahead = GapAhead(gap, vRef, v, period);
            // JR-T-077 departure from 073 addendum C: no stock-speed minimum on the virtual gap (it is 0 at a negative virtual
            // gap although the leader opens; the soft target still converges to the stock gap G)
            float target = Math.Max(0f, SoftTarget(ahead, vRef, g, rate, ZipEase.SettleTime));
            float margin = ReleaseMargin(period);
            float ve;
            if (!ease.TryGetEased(id, out ve))
            {
                // entry: only where the stateless cap would cap the car (JR-T-068f ruling 3 and the release margin)
                float entry = Math.Max(Math.Max(target, v - Math.Max(0f, rate) * Math.Max(0f, period)), 0f);
                if (entry >= limit || entry >= v + margin) return TurnLogic.None;
                ve = v;
            }
            ve = Math.Max(0f, ZipEase.Approach(ve, target, fall, dt));
            // release when v_e or (R2, main ruling 29 Nov) the TARGET reached the lane limit or v + margin: the eased cap
            // rises only at RiseRate, so waiting for v_e alone kept discharging queues rate-limited
            bool risen = ve >= limit || ve >= v + margin || target >= limit || target >= v + margin;
            bool roomy = gap >= g + ZipEase.ReleaseBuffer;
            bool closing = v - vRef > ZipEase.ClosingEps;
            if (risen && roomy && !closing)
            {
                ease.Release(id);
                return TurnLogic.None;
            }
            ease.SetEased(id, ve);
            return ve;
        }

        /// <summary>JR-T-077c (owner O3, 29 Nov; supersedes JR-T-077 rule 2): the full gap at the merge point for a follower at
        /// <paramref name="vFollower"/> behind a leader at <paramref name="vLeader"/>. "Use the game's following distance" ON: the
        /// crash-free gap <see cref="ZipStock.CrashFreeGap"/> (stock standstill distance + closing term at the firm limit);
        /// OFF: the "Minimum gap" slider.</summary>
        public static float FullGap(bool stockGap, float minGap, float vFollower, float vLeader) =>
            stockGap ? ZipStock.CrashFreeGap(vFollower, vLeader) : minGap;

        /// <summary>JR-T-077c: the follower speed (m/s) at which the crash-free closing term is judged for a follower
        /// <paramref name="gap"/> m behind a leader at <paramref name="vLeader"/>: the highest v (leader speed .. limit) that
        /// the target curve still allows with that v's own crash-free gap, v = Target(gap, vLeader, CrashFreeGap(v, vLeader), rate)
        /// (a function of the gap only, so the target does not feed back on the car's speed).</summary>
        public static float ClosingSpeed(float gap, float vLeader, float rate, float limit)
        {
            float lo = Math.Max(0f, vLeader), hi = Math.Max(lo, limit);
            if (Target(gap, lo, ZipStock.CrashFreeGap(lo, lo), rate) <= lo) return lo;
            if (Target(gap, lo, ZipStock.CrashFreeGap(hi, lo), rate) >= hi) return hi;
            for (int i = 0; i < 14; i++)
            {
                float m = 0.5f * (lo + hi);
                if (Target(gap, vLeader, ZipStock.CrashFreeGap(m, vLeader), rate) >= m) lo = m; else hi = m;
            }
            return lo;
        }

        /// <summary>JR-T-077c (owner O3): the crash-free gap is a floor the short-zone limit (<see cref="ZoneGap"/>, R3) never
        /// goes below ("Use the game's following distance" ON; OFF: 0, the slider's own value is the target).</summary>
        public static float FloorGap(bool stockGap, float vFollower, float vLeader) =>
            stockGap ? ZipStock.CrashFreeGap(vFollower, vLeader) : 0f;

        /// <summary>JR-T-077c (owner ruling 29 Nov, "open the gap early, gently"): the gap an easing follower aims for at the
        /// merge point: "Use the game's following distance" ON: the game's normal following gap (<see cref="ZipStock.StockGap"/>,
        /// which the game restores right after the merge anyway), never below the crash-free gap. It is approached only at the
        /// easing rate (from the lead-in on); where the zone cannot open it at that rate the planner limits it to what easing can
        /// reach (<see cref="ZoneGap"/>, R3), floored at the crash-free gap (<see cref="FloorGap"/>). A firm follower (F1) aims
        /// for the crash-free gap only (<see cref="FullGap"/>). OFF: minGap.</summary>
        public static float EaseGap(bool stockGap, float minGap, float vFollower, float vLeader, float bLeader, float bFollower) =>
            stockGap ? Math.Max(ZipStock.CrashFreeGap(vFollower, vLeader), ZipStock.StockGap(vLeader, bLeader, bFollower)) : minGap;

        /// <summary>
        /// JR-T-077 R3 (main 29 Nov, short zones): the full gap at the merge point, limited to what a follower at
        /// <paramref name="v"/> m/s can open from level over the zone at the easing rate <paramref name="rate"/> and be back
        /// at its speed at the merge (slow down at rate for half the zone time, speed up for the other half: opening =
        /// rate * (zone / v)² / 4), less the leader's length (level = -leaderLength). zone &lt;= 0: <paramref name="full"/>.
        /// </summary>
        /// <remarks>JR-T-077b (review A5, owner: never side by side): never below 0, so the planner never asks for less than
        /// bumper-to-bumper at the merge point even where the zone is too short to open a gap (<see cref="ZoneReach"/> &lt; 0).</remarks>
        public static float ZoneGap(float full, float zone, float v, float leaderLength, float rate) =>
            zone <= 0f ? full : Math.Min(full, Math.Max(0f, ZoneReach(zone, v, leaderLength, rate)));

        /// <summary>The R3 opening alone (m, may be negative): rate * (zone / v)² / 4 - leaderLength, the gap a follower at
        /// <paramref name="v"/> can open from level over the zone (the gate's short-zone reference, JR-T-079 decision 6).</summary>
        public static float ZoneReach(float zone, float v, float leaderLength, float rate)
        {
            float t = zone / Math.Max(1f, v);
            return Math.Max(0f, rate) * t * t * 0.25f - Math.Max(0f, leaderLength);
        }

        /// <summary>
        /// JR-T-077 rule 1: the bumper gap (m) a follower <paramref name="d"/> m from the merge point needs behind a leader in
        /// another lane (<paramref name="leaderLength"/> m long) when the full gap is <paramref name="full"/>: a linear ramp
        /// in d over the zone (<paramref name="zone"/> m), from level (front bumpers side by side: -leaderLength, the
        /// no-overtaking floor of rule 3) at the zone start to the full gap at the merge point. zone &lt;= 0: the full gap.
        /// </summary>
        public static float Required(float d, float zone, float full, float leaderLength)
        {
            if (zone <= 0f) return full;
            float level = -Math.Max(0f, leaderLength);
            float r = 1f - Math.Max(0f, Math.Min(1f, d / zone));
            return level + r * (full - level);
        }

        /// <summary>d<see cref="Required"/>/d(travel) (m per m driven) inside the ramp (0 &lt; d &lt; zone), else 0.</summary>
        public static float RampSlope(float d, float zone, float full, float leaderLength) =>
            zone <= 0f || d <= 0f || d >= zone ? 0f : Math.Max(0f, full + Math.Max(0f, leaderLength)) / zone;

        /// <summary>JR-T-077 rule 3: the highest speed (m/s) at which a follower <paramref name="gap"/> m behind a leader in
        /// another lane stays behind the leader's front bumper (level at most): the stock following rule
        /// (<see cref="ZipStock.StockSpeed"/>) toward a point the leader's length plus the stock gap further ahead, so its
        /// equilibrium (follower at the leader's speed) is exactly level.</summary>
        public static float NoPass(float gap, float vLeader, float leaderLength, float bLeader, float bFollower) =>
            ZipStock.StockSpeed(gap + Math.Max(0f, leaderLength) + ZipStock.StockGap(vLeader, bLeader, bFollower), vLeader, bLeader, bFollower);

        /// <summary>How far (m) the ramp moves the leader ahead: full - <see cref="Required"/> (0 at the merge point).</summary>
        public static float Shift(float d, float zone, float full, float leaderLength) =>
            Math.Max(0f, full - Required(d, zone, full, leaderLength));

        /// <summary>JR-T-077b: <see cref="Shift"/> with the ramp continued before the zone (the lead-in, <see cref="PreZone"/>):
        /// there the follower may still be ahead of level by the ramp's slope times its distance to the zone start, so a car
        /// ahead of level drifts back at the ramp's own rate and reaches the zone start level, already at the ramp's speed.</summary>
        public static float LeadShift(float d, float zone, float full, float leaderLength) =>
            Shift(d, zone, full, leaderLength) + (zone > 0f && d > zone ? (d - zone) * Math.Max(0f, full + Math.Max(0f, leaderLength)) / zone : 0f);

        /// <summary>d<see cref="LeadShift"/>/d(travel): <see cref="RampSlope"/> inside the zone and over the lead-in before it.</summary>
        public static float LeadSlope(float d, float zone, float full, float leaderLength) =>
            zone <= 0f || d <= 0f ? 0f : Math.Max(0f, full + Math.Max(0f, leaderLength)) / zone;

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
