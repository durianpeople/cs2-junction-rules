using System;
using System.Collections.Generic;

namespace JunctionRules.Zipper
{
    /// <summary>Why the turn moved on (or was given).</summary>
    public enum TurnReason
    {
        None,
        /// <summary>The turn was free (start, after idle) and the merge order gave it to this lane.</summary>
        Planned,
        /// <summary>The front car of the lane whose turn it was passed the merge point; the merge order goes on.</summary>
        Passed,
        /// <summary>The lane whose turn it was has no car in the look-ahead any more.</summary>
        TurnLaneEmpty,
        /// <summary>The turn lane's front car stood still for the timeout while another lane had a car (deadlock guard).</summary>
        Timeout,
        /// <summary>A car that was not in the order before (it just entered the zone) is clearly closer to the merge and
        /// joined in front.</summary>
        Reordered,
    }

    /// <summary>JR-T-068: how the first car of the merge order was chosen (written to the turn log).</summary>
    public enum PickReason
    {
        None,
        /// <summary>It is the car closest to the merge point (no other front car within <see cref="TurnLogic.TieMetres"/>).</summary>
        Closest,
        /// <summary>Front cars within <see cref="TurnLogic.TieMetres"/> of each other: the lane that did not go last goes
        /// first (3+ lanes: round-robin).</summary>
        TieAlternate,
        /// <summary>A pair lock kept it first although another car is now closer (JR-T-073: only locks the follower can keep
        /// at <see cref="ZipPlanner.GentleRate"/>, dropped once the follower is more than <see cref="ZipState.BreakMetres"/> ahead).</summary>
        Held,
        /// <summary>The stopped timeout gave the turn to another lane until that lane's car passes.</summary>
        Forced,
    }

    /// <summary>
    /// JR-T-068 (1.10.1, owner 28 Nov): merge order for one zipper group, game-independent (unit-tested). Sources are
    /// indexed 0..n-1; every car of every source within "Plan the zip from" has a distance to the merge point, a lane's
    /// cars in driving order (nearest first). The order is:
    /// - closest to the merge point first, across all lanes;
    /// - a tie (front cars within <see cref="TieMetres"/>, e.g. both stopped at the line) is the only time alternation
    ///   applies: the lane that did not go last goes first; with 3+ lanes round-robin (each lane once per round);
    /// - no overtaking: two cars of different lanes that follow each other keep their order under a pair lock
    ///   (<see cref="ZipState"/>, JR-T-073: feasible locks only, broken locks dropped); a car new to the zone joins at its
    ///   position by distance;
    /// - same-lane cars always keep their driving order.
    /// Junction Rules reads the turn in its own driving copy (S2-61) and never writes Game.Net.LaneOverlap.
    /// </summary>
    public static class TurnLogic
    {
        /// <summary>Speed floor (m/s) for arrival times, so a queued (standing) car still has a finite one.</summary>
        public const float MinSpeed = 2f;

        public const float None = float.MaxValue;

        /// <summary>Front cars this close (m) in distance to the merge point count as level: the tie alternates.</summary>
        public const float TieMetres = 3f;

        /// <summary>Projected arrival time (s) at the merge point.</summary>
        public static float Eta(float distance, float speed) => Math.Max(0f, distance) / Math.Max(speed, MinSpeed);

        /// <summary>
        /// The merge order without locks (position order and the tie rule only). See
        /// <see cref="MergeOrder(IList{float}[], IOrderBlock, int, bool[], int, List{int}, int, ref int[], ref bool[], out bool)"/>.
        /// </summary>
        public static PickReason MergeOrder(IList<float>[] dist, int prev, bool[] served, int forced, List<int> order, int maxSlots,
            ref int[] idx, ref bool[] round) =>
            MergeOrder(dist, null, prev, served, forced, order, maxSlots, ref idx, ref round, out _);

        /// <summary>
        /// The merge order, one entry (lane index) per car slot, at most <paramref name="maxSlots"/>, into
        /// <paramref name="order"/>. dist[i] = lane i's cars' distances (m) to the merge point in driving order;
        /// block = the pair locks (null: none): a car whose locked leader is not placed yet waits; prev = the lane that
        /// went last (-1 none); served = lanes that went in the current round (not changed); forced = a lane that goes
        /// first while it has a car (timeout; -1 none). idx/round = the caller's scratch (grown when null or short).
        /// fellBack = every remaining head was blocked once (a lock cycle): the rest of the order ignored the locks.
        /// Returns how the first slot was chosen.
        /// </summary>
        public static PickReason MergeOrder(IList<float>[] dist, IOrderBlock block, int prev, bool[] served, int forced,
            List<int> order, int maxSlots, ref int[] idx, ref bool[] round, out bool fellBack)
        {
            order.Clear();
            fellBack = false;
            int n = dist.Length;
            if (idx == null || idx.Length < n) idx = new int[n];
            if (round == null || round.Length < n) round = new bool[n];
            Array.Clear(idx, 0, n);
            Array.Clear(round, 0, n);
            if (served != null) Array.Copy(served, round, Math.Min(n, served.Length));
            int p = prev;
            PickReason first = PickReason.None;
            while (order.Count < maxSlots)
            {
                int c;
                PickReason why;
                if (order.Count == 0 && forced >= 0 && forced < n && dist[forced].Count > 0)
                {
                    c = forced;
                    why = PickReason.Forced;
                }
                else
                {
                    c = Choose(dist, ref block, idx, round, p, out why, ref fellBack);
                }
                if (c < 0) break;
                if (order.Count == 0) first = why;
                order.Add(c);
                idx[c]++;
                round[c] = true;
                p = c;
            }
            return first;
        }

        /// <summary>The lane whose next car goes next (-1: no car left). See <see cref="MergeOrder(IList{float}[], IOrderBlock, int, bool[], int, List{int}, int, ref int[], ref bool[], out bool)"/>.</summary>
        private static int Choose(IList<float>[] dist, ref IOrderBlock block, int[] idx, bool[] round, int p, out PickReason why, ref bool fellBack)
        {
            why = PickReason.None;
            int n = dist.Length;
            float headMin = None, ref0 = None;
            for (int i = 0; i < n; i++)
            {
                if (idx[i] >= dist[i].Count) continue;
                float d = dist[i][idx[i]];
                headMin = Math.Min(headMin, d);
                if (block == null || !block.Blocked(i, idx[i], idx)) ref0 = Math.Min(ref0, d);
            }
            if (headMin == None) return -1;
            if (ref0 == None)
            {
                // every head waits for another (a lock cycle): drop the locks for the rest of this order
                fellBack = true;
                block = null;
                ref0 = headMin;
            }
            // the tie window starts at the closest head that may go
            float limit = ref0 + TieMetres;
            int count = 0, only = -1;
            for (int i = 0; i < n; i++)
            {
                if (!IsCandidate(dist, block, idx, i, limit)) continue;
                count++;
                only = i;
            }
            if (count == 1)
            {
                why = dist[only][idx[only]] > headMin + TieMetres ? PickReason.Held : PickReason.Closest;
                return only;
            }
            why = PickReason.TieAlternate;
            int best = Best(dist, block, idx, round, limit, p, true);
            if (best < 0)
            {
                // every tied lane went this round: a new round, the lane that went last counts as served
                Array.Clear(round, 0, n);
                if (p >= 0 && p < n) round[p] = true;
                best = Best(dist, block, idx, round, limit, p, true);
            }
            if (best < 0) best = Best(dist, block, idx, round, limit, -1, false);
            return best;
        }

        private static bool IsCandidate(IList<float>[] dist, IOrderBlock block, int[] idx, int i, float limit)
        {
            if (idx[i] >= dist[i].Count || dist[i][idx[i]] > limit) return false;
            return block == null || !block.Blocked(i, idx[i], idx);
        }

        /// <summary>The closest candidate (ties: lowest index) that is not <paramref name="p"/> and, when
        /// <paramref name="open"/>, not served this round.</summary>
        private static int Best(IList<float>[] dist, IOrderBlock block, int[] idx, bool[] round, float limit, int p, bool open)
        {
            int best = -1;
            float bd = None;
            for (int i = 0; i < dist.Length; i++)
            {
                if (i == p || (open && round[i]) || !IsCandidate(dist, block, idx, i, limit)) continue;
                float d = dist[i][idx[i]];
                if (best < 0 || d < bd) { best = i; bd = d; }
            }
            return best;
        }

        /// <summary>The lane of the closest front car, not <paramref name="exclude"/> (-1: none).</summary>
        public static int ClosestHead(IList<float>[] dist, int exclude)
        {
            int best = -1;
            float bd = None;
            for (int i = 0; i < dist.Length; i++)
            {
                if (i == exclude || dist[i].Count == 0) continue;
                if (best < 0 || dist[i][0] < bd) { best = i; bd = dist[i][0]; }
            }
            return best;
        }

        /// <summary>rank[i] = the first slot of lane i in <paramref name="order"/> (int.MaxValue when it has none).</summary>
        public static void Ranks(List<int> order, int[] rank)
        {
            for (int i = 0; i < rank.Length; i++) rank[i] = int.MaxValue;
            for (int k = 0; k < order.Count; k++)
            {
                int l = order[k];
                if (l >= 0 && l < rank.Length && rank[l] == int.MaxValue) rank[l] = k;
            }
        }
    }

    /// <summary>The pair locks as seen by <see cref="TurnLogic.MergeOrder(IList{float}[], IOrderBlock, int, bool[], int, List{int}, int, ref int[], ref bool[], out bool)"/>.</summary>
    public interface IOrderBlock
    {
        /// <summary>True when car k of lane <paramref name="lane"/> must wait: a car locked in front of it is not yet in
        /// the order (idx[j] = the number of lane j's cars already placed).</summary>
        bool Blocked(int lane, int k, int[] idx);
    }

    /// <summary>An unordered pair of car ids (the key of a pair lock).</summary>
    public readonly struct CarPair : IEquatable<CarPair>
    {
        public readonly long Lo, Hi;

        public CarPair(long a, long b)
        {
            Lo = Math.Min(a, b);
            Hi = Math.Max(a, b);
        }

        public long Other(long id) => id == Lo ? Hi : Lo;
        public bool Has(long id) => id == Lo || id == Hi;
        public bool Equals(CarPair o) => Lo == o.Lo && Hi == o.Hi;
        public override bool Equals(object obj) => obj is CarPair o && Equals(o);
        public override int GetHashCode() => (Lo.GetHashCode() * 397) ^ Hi.GetHashCode();
    }

    /// <summary>
    /// The turn state of one zipper group. <see cref="Step(IList{float}[], IList{long}[], IList{float}[], IList{float}[], float, float, bool, bool)"/>
    /// runs once per planner update: it commits a pass (the turn lane's front car went through the merge point: that lane
    /// went last), handles the stopped timeout, rebuilds the merge order (<see cref="TurnLogic.MergeOrder(IList{float}[], IOrderBlock, int, bool[], int, List{int}, int, ref int[], ref bool[], out bool)"/>)
    /// under the pair locks and gives the turn to the lane of the first car in it.
    /// JR-T-073 (1.11.1, owner 29 Nov) pair locks (no overtaking), one per two cars of different lanes that follow each
    /// other in the order:
    /// - lock only what is feasible: when two cars first follow each other, the follower must be able to keep gap &gt;= G
    ///   behind the leader at decel &lt;= a (<see cref="Feasible"/>: v_f &lt;= <see cref="ZipPlanner.Target"/>, i.e.
    ///   (v_f - v_l)² / (2 (gap - G)) &lt;= a when closing; slower or level is always fine); if not, the reverse order is
    ///   locked when that is feasible for the other car (it then eases behind); if neither, the pair stays unlocked and goes
    ///   by distance with the 3 m tie rule, checked again every update;
    /// - drop broken locks: a locked follower more than <see cref="BreakMetres"/> ahead of its locked leader drops the lock
    ///   at once (the real order is used, so no car yields to a locked leader behind it); the pair may lock again only in
    ///   the new order (hysteresis against flip-flop);
    /// - a lock the final order contradicts (the stopped timeout, a cycle fall-back) is removed;
    /// - locks of a car that left the zone are forgotten; same-lane cars always keep their driving order (no lock).
    /// </summary>
    public sealed class ZipState : IOrderBlock
    {
        /// <summary>A locked follower this far (m) ahead of its locked leader drops the lock (JR-T-073 rule 2; JR-T-077 rule 4:
        /// one car length, was 2 m). Within it the two count as level.</summary>
        public const float BreakMetres = DefaultLength;
        /// <summary>JR-T-077 rule 4: a forward lock forms while the follower is at most this far (m) ahead of its leader
        /// (level within a car length keeps the current order).</summary>
        public const float HoldMetres = DefaultLength;
        /// <summary>JR-T-077 rule 4: a reverse lock forms only when the new leader is clearly ahead, by more than a car
        /// length: D(new follower) - D(new leader) &lt;= this (m).</summary>
        public const float ReverseHold = -DefaultLength;
        /// <summary>JR-T-077: level band (m) credited in the feasibility test, so a pair within a car length is feasible.</summary>
        public const float LevelBand = DefaultLength;
        /// <summary>Slack (m/s) in the feasibility test, so a level pair (v_f == target) is feasible despite rounding.</summary>
        public const float FeasibleEps = 0.05f;
        /// <summary>Car length (m) when the caller gives none.</summary>
        public const float DefaultLength = 4.5f;
        /// <summary>Re-order passes per step after reverse locks (a flowing car passing a queue reverses one pair per pass;
        /// the rest follows on the next steps).</summary>
        public const int MaxPasses = 12;

        /// <summary>JR-T-077c (owner F1, 29 Nov): a lane's front car WAITS when it is within this distance (m) of the merge point
        /// and slower than <see cref="WaitSpeed"/> (the gate's starvation definition, main's crawl correction).</summary>
        public const float WaitWithin = 30f;
        /// <summary>JR-T-077c (owner F1): speed (m/s) below which a front car near the merge point waits (a crawling queue counts),
        /// at most; see <see cref="WaitThreshold"/>.</summary>
        public const float WaitSpeed = 3f;
        /// <summary>JR-T-077c (main ruling 29 Nov, "slow for its own lane"): share of the lane's free speed below which a front
        /// car waits (<see cref="WaitThreshold"/>).</summary>
        public const float WaitShare = 0.5f;
        /// <summary>JR-T-077c: speed (m/s) below which a front car counts as stopped (waiting whatever its lane's free speed).</summary>
        public const float WaitStopped = 0.1f;

        /// <summary>JR-T-077c (main ruling 29 Nov): a front car within <see cref="WaitWithin"/> of the merge point waits when it is
        /// slower than min(<see cref="WaitSpeed"/>, <see cref="WaitShare"/> x its lane's free speed <paramref name="free"/>), or
        /// stopped (<see cref="WaitStopped"/>). A lane whose normal speed is ~3 m/s is not waiting just by driving at its own
        /// speed. <paramref name="free"/> &lt;= 0 or not finite: unknown, <see cref="WaitSpeed"/> alone.</summary>
        public static bool IsWaiting(float v, float free) =>
            v < WaitStopped || v < (free > 0f && free < TurnLogic.None ? Math.Min(WaitSpeed, WaitShare * free) : WaitSpeed);

        /// <summary>JR-T-077c: per source lane, the free speed (m/s) of its front car used by <see cref="IsWaiting"/> (game: the
        /// source lane's speed limit; sim: the limit at the front car's position). Null = unknown (<see cref="WaitSpeed"/>).
        /// Set by the caller before <c>Step</c>.</summary>
        public float[] FreeSpeed;
        /// <summary>JR-T-077c (owner F1): the launch acceleration (m/s²) credited to a waiting car once it has its turn, when
        /// judging whether an approaching car can still leave it the slot (a low bound: cars launch at several m/s²).</summary>
        public const float WaitLaunch = 1.5f;
        /// <summary>Slack (m/s) in the F1 commitment test.</summary>
        public const float CommitEps = 0.1f;

        /// <summary>JR-T-077c (owner F1): the lane whose waiting front car <see cref="WaitLeader"/> gets the next slot (strict
        /// one-for-one while it waits; -1 none). Set when a lane's front car starts waiting and another lane went last; ends
        /// when that car passes (or leaves the lane's front).</summary>
        public int WaitLane = -1;
        /// <summary>JR-T-077c: the waiting car that gets the next slot (0 none).</summary>
        public long WaitLeader;
        /// <summary>JR-T-077c: other-lane cars that passed (committed) during the current wait.</summary>
        public int WaitPassed;
        /// <summary>JR-T-077c: per slot of <see cref="Order"/>, true when the car follows the waiting car <see cref="WaitLeader"/>
        /// (it leaves the slot and may brake firmly, up to <see cref="ZipStock.FirmBrake"/>, as a last resort).</summary>
        public readonly List<bool> Firm = new List<bool>(16);
        private int m_StepNo;
        private long[] m_WaitId = new long[0];   // per lane: the front car waiting since m_WaitSince (0 none)
        private int[] m_WaitSince = new int[0];
        private int[,] m_PassBy = new int[0, 0];   // [waiting lane, other lane]: cars of that lane passed during this car's wait

        /// <summary>Lane whose front car has my-turn (-1 none).</summary>
        public int Turn = -1;
        /// <summary>Lane that went last (-1 none).</summary>
        public int Prev = -1;
        /// <summary>Lane given the turn by the stopped timeout, first until its car passes (-1 none).</summary>
        public int Forced = -1;
        /// <summary>Lanes that went in the current round (round-robin on ties).</summary>
        public bool[] Served = new bool[0];
        /// <summary>How the first car of the current order was chosen.</summary>
        public PickReason Pick;
        /// <summary>The current merge order (lane per car slot).</summary>
        public readonly List<int> Order = new List<int>(16);
        /// <summary>JR-T-077: per slot of <see cref="Order"/>, true when that car is pair-locked behind the car in the slot
        /// before it (the no-overtaking cap applies only to these; empty without ids).</summary>
        public readonly List<bool> Held = new List<bool>(16);

        /// <summary>Locks dropped by <see cref="BreakMetres"/> in the last step.</summary>
        public int DroppedThisStep;
        /// <summary>Pairs locked in the reverse order in the last step that survived the step (a reverse lock the final
        /// order then contradicts, removed by <see cref="RemoveContradicted"/>, is not counted).</summary>
        public int ReversedThisStep;
        /// <summary>Pairs newly left unlocked (neither order feasible) in the last step.</summary>
        public int UnlockedThisStep;
        /// <summary>The last drop: the follower that got ahead, its locked leader and how far ahead (m).</summary>
        public long LastDropFollower, LastDropLeader;
        public float LastDropMetres;
        /// <summary>The last reverse lock: the car that goes first and the car that eases behind it.</summary>
        public long LastReverseLeader, LastReverseFollower;

        private readonly Dictionary<CarPair, long> m_Locks = new Dictionary<CarPair, long>();     // pair -> leader
        private readonly Dictionary<CarPair, long> m_Hyst = new Dictionary<CarPair, long>();      // pair -> allowed leader
        private readonly HashSet<CarPair> m_Unlocked = new HashSet<CarPair>();
        private readonly List<CarPair> m_NewReverse = new List<CarPair>();                        // reverse locks made this step
        private readonly Dictionary<long, int> m_Pos = new Dictionary<long, int>();               // id -> lane << 20 | k
        private readonly Dictionary<long, int> m_Slot = new Dictionary<long, int>();              // id -> slot in Order
        private readonly List<CarPair> m_Remove = new List<CarPair>();
        private readonly List<long> m_Stack = new List<long>();
        private readonly HashSet<long> m_Seen = new HashSet<long>();
        private int[] m_Idx;
        private bool[] m_Round;
        private IList<float>[] m_Dist, m_Speed, m_Length, m_Braking;
        private bool m_StockGap;
        private float[] m_Zone;
        private IList<long>[] m_Ids;
        private float m_G, m_A;

        /// <summary>Pair locks held.</summary>
        public int LockedCount => m_Locks.Count;

        /// <summary>True when <paramref name="leader"/> is locked in front of <paramref name="follower"/>.</summary>
        public bool IsLocked(long leader, long follower) =>
            m_Locks.TryGetValue(new CarPair(leader, follower), out long l) && l == leader;

        /// <summary>The locked leader of the pair (0: not locked).</summary>
        public long LockedLeader(long a, long b) => m_Locks.TryGetValue(new CarPair(a, b), out long l) ? l : 0;

        public void Reset(int n)
        {
            Turn = -1;
            Prev = -1;
            Forced = -1;
            Pick = PickReason.None;
            Served = new bool[n];
            Order.Clear();
            ClearLocks();
            EndWait();
        }

        private void EndWait()
        {
            WaitLane = -1;
            WaitLeader = 0;
            WaitPassed = 0;
        }

        private void ClearLocks()
        {
            m_Locks.Clear();
            m_Hyst.Clear();
            m_Unlocked.Clear();
        }

        /// <summary>The 1.10.1 entry: no speeds or lengths (all cars standing, 4.5 m), default G and a.</summary>
        public TurnReason Step(IList<float>[] dist, IList<long>[] ids, bool passed, bool timedOut) =>
            Step(dist, ids, null, null, ZipperLimits.MinGapDefault, ZipperLimits.EasingRateDefault, passed, timedOut);

        /// <summary>
        /// dist[i] / ids[i] / speed[i] / length[i] = lane i's cars in the zone (driving order: distance to the merge point
        /// (m), car id, speed (m/s), length with trailers (m); speed/length null = 0 / <see cref="DefaultLength"/>);
        /// minGap = G (m), rate = a (m/s²) for the feasibility test; passed = the turn lane's front car passed the merge
        /// point since the last step; timedOut = the turn lane's front car stood for the timeout while another lane had a car.
        /// </summary>
        public TurnReason Step(IList<float>[] dist, IList<long>[] ids, IList<float>[] speed, IList<float>[] length, float minGap, float rate,
            bool passed, bool timedOut) =>
            Step(dist, ids, speed, length, null, false, minGap, rate, passed, timedOut);

        /// <summary>
        /// As above, plus braking[i] = lane i's cars' CarData braking (m/s², null = <see cref="ZipStock.DefaultBraking"/>)
        /// and stockGap = "Use the game's following distance": the feasibility test then uses the stock equilibrium gap
        /// (<see cref="ZipStock.StockGap"/>) behind the leader instead of minGap (JR-T-073 addendum C).
        /// </summary>
        public TurnReason Step(IList<float>[] dist, IList<long>[] ids, IList<float>[] speed, IList<float>[] length, IList<float>[] braking,
            bool stockGap, float minGap, float rate, bool passed, bool timedOut) =>
            Step(dist, ids, speed, length, braking, null, stockGap, minGap, rate, passed, timedOut);

        /// <summary>As above, plus zone[i] = lane i's zone length (m; null = no ramp): the feasibility test uses the JR-T-077
        /// ramped gap (<see cref="ZipPlanner.Required"/>) instead of the full gap (rule 5).</summary>
        public TurnReason Step(IList<float>[] dist, IList<long>[] ids, IList<float>[] speed, IList<float>[] length, IList<float>[] braking,
            float[] zone, bool stockGap, float minGap, float rate, bool passed, bool timedOut)
        {
            int n = dist.Length;
            if (Served.Length != n) Reset(n);
            DroppedThisStep = ReversedThisStep = UnlockedThisStep = 0;
            m_NewReverse.Clear();
            int old = Turn;
            bool any = false;
            for (int i = 0; i < n; i++) if (dist[i].Count > 0) any = true;
            if (!any)
            {
                // idle: forget the state in place (no allocation per idle step)
                Turn = -1;
                Prev = -1;
                Forced = -1;
                Pick = PickReason.None;
                Array.Clear(Served, 0, n);
                Order.Clear();
                Held.Clear();
                Firm.Clear();
                ClearLocks();
                EndWait();
                return old >= 0 && passed ? TurnReason.Passed : TurnReason.None;
            }
            TurnReason reason = TurnReason.None;
            if (passed && old >= 0)
            {
                Commit(old);
                reason = TurnReason.Passed;
            }
            if (Forced >= 0 && (Forced >= n || dist[Forced].Count == 0)) Forced = -1;
            if (timedOut && reason == TurnReason.None && old >= 0)
            {
                int other = TurnLogic.ClosestHead(dist, old);
                if (other >= 0)
                {
                    Commit(old);
                    Forced = other;
                    reason = TurnReason.Timeout;
                }
            }
            m_Dist = dist; m_Ids = ids; m_Speed = speed; m_Length = length; m_Braking = braking;
            m_StockGap = stockGap;
            m_Zone = zone;
            m_G = minGap; m_A = rate;
            bool useLocks = ids != null && IndexCars();
            if (!useLocks) { ClearLocks(); EndWait(); }
            else { UpdateWait(); DropBroken(); }
            bool fellBack = false;
            for (int pass = 0; pass < MaxPasses; pass++)
            {
                Pick = TurnLogic.MergeOrder(dist, useLocks ? this : null, Prev, Served, Forced, Order, int.MaxValue, ref m_Idx, ref m_Round, out fellBack);
                if (useLocks) PlaceWait();
                if (!useLocks || !LockPairs()) break;
            }
            if (useLocks) RemoveContradicted();
            Held.Clear();
            Firm.Clear();
            if (useLocks) MarkHeld();
            m_Dist = null; m_Ids = null; m_Speed = null; m_Length = null; m_Braking = null; m_Zone = null;
            Turn = Order.Count > 0 ? Order[0] : -1;
            if (reason == TurnReason.None && Turn != old)
                reason = old < 0 || old >= n ? TurnReason.Planned : dist[old].Count == 0 ? TurnReason.TurnLaneEmpty : TurnReason.Reordered;
            return reason;
        }

        /// <summary>Lock events of the last step for the turn log ("" when none).</summary>
        public string LockNote()
        {
            if (DroppedThisStep == 0 && ReversedThisStep == 0) return "";
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string s = "; locks";
            if (DroppedThisStep > 0)
                s += $" dropped {DroppedThisStep} (car {LastDropFollower} ahead of {LastDropLeader} by {LastDropMetres.ToString("0.0", inv)} m)";
            if (ReversedThisStep > 0)
                s += (DroppedThisStep > 0 ? "," : "") + $" reversed {ReversedThisStep} (car {LastReverseLeader} before {LastReverseFollower})";
            return s;
        }

        /// <summary>Indexes the cars by id and forgets locks of cars that left. False when the ids do not match the lanes.</summary>
        private bool IndexCars()
        {
            m_Pos.Clear();
            for (int i = 0; i < m_Dist.Length; i++)
            {
                if (m_Ids[i] == null || m_Ids[i].Count < m_Dist[i].Count) return false;
                for (int k = 0; k < m_Dist[i].Count; k++) m_Pos[m_Ids[i][k]] = (i << 20) | k;
            }
            Prune(m_Locks);
            Prune(m_Hyst);
            m_Remove.Clear();
            foreach (CarPair p in m_Unlocked) if (!m_Pos.ContainsKey(p.Lo) || !m_Pos.ContainsKey(p.Hi)) m_Remove.Add(p);
            foreach (CarPair p in m_Remove) m_Unlocked.Remove(p);
            return true;
        }

        private void Prune(Dictionary<CarPair, long> map)
        {
            m_Remove.Clear();
            foreach (KeyValuePair<CarPair, long> e in map)
                if (!m_Pos.TryGetValue(e.Key.Lo, out int a) || !m_Pos.TryGetValue(e.Key.Hi, out int b) || (a >> 20) == (b >> 20))
                    m_Remove.Add(e.Key);
            foreach (CarPair p in m_Remove) map.Remove(p);
        }

        /// <summary>
        /// JR-T-077c (owner F1, 29 Nov): strict one-for-one while a lane's front car waits at the merge. A wait starts when a
        /// lane's front car is within <see cref="WaitWithin"/> m of the merge point and waiting (<see cref="IsWaiting"/>), another lane
        /// has a car, and the lane that went last is another one (with no lane gone yet: only when it is the only waiting lane).
        /// It ends when that car passes (<see cref="Commit"/>) or is no longer its lane's front car.
        /// </summary>
        private void UpdateWait()
        {
            int n = m_Dist.Length;
            if (WaitLane >= 0 && (WaitLane >= n || m_Dist[WaitLane].Count == 0 || m_Ids[WaitLane][0] != WaitLeader)) EndWait();
            if (m_Speed == null) return;
            m_StepNo++;
            if (m_WaitId.Length != n) { m_WaitId = new long[n]; m_WaitSince = new int[n]; m_PassBy = new int[n, n]; }
            int best = -1, waiting = 0;
            for (int i = 0; i < n; i++)
            {
                if (m_Dist[i].Count == 0 || m_Dist[i][0] > WaitWithin
                    || !IsWaiting(V((i << 20) | 0), FreeSpeed != null && i < FreeSpeed.Length ? FreeSpeed[i] : 0f)) { m_WaitId[i] = 0; continue; }
                if (m_WaitId[i] != m_Ids[i][0])
                {
                    m_WaitId[i] = m_Ids[i][0]; m_WaitSince[i] = m_StepNo;
                    for (int j = 0; j < n; j++) m_PassBy[i, j] = 0;
                }
                bool other = false;
                for (int j = 0; j < n; j++) if (j != i && m_Dist[j].Count > 0) other = true;
                if (!other) continue;
                waiting++;
            }
            if (WaitLane >= 0) return;
            // three or more lanes (round robin, change 8b): the CLOSEST waiting front car (other than the lane that went last)
            // goes, unless its lane already passed once during another front car's current wait (a second car of that lane
            // would starve it); when every candidate is barred, the longest-waiting one (FIFO)
            int fifo = -1;
            for (int i = 0; i < n; i++)
            {
                if (m_WaitId[i] == 0 || i == Prev || m_Dist[i].Count == 0 || m_Ids[i][0] != m_WaitId[i] || !OtherHasCars(i)) continue;
                if (fifo < 0 || m_WaitSince[i] < m_WaitSince[fifo] || (m_WaitSince[i] == m_WaitSince[fifo] && m_Dist[i][0] < m_Dist[fifo][0])) fifo = i;
                bool barred = false;
                for (int w = 0; w < n && !barred; w++)
                    if (w != i && m_WaitId[w] != 0 && m_PassBy[w, i] > 0) barred = true;
                if (barred) continue;
                if (best < 0 || m_Dist[i][0] < m_Dist[best][0]) best = i;
            }
            if (best < 0) best = fifo;
            if (best < 0 || (Prev < 0 && waiting > 1)) return;
            WaitLane = best;
            WaitLeader = m_Ids[best][0];
            WaitPassed = 0;
        }

        /// <summary>
        /// JR-T-077c (owner F1): the waiting car takes the first slot of <see cref="Order"/>, or the second when the first is
        /// another lane's car that can no longer leave it the slot (<see cref="Committed"/>) and no other-lane car passed during
        /// this wait yet (that car is the one allowed). Lane order is kept (only the waiting lane's first slot moves forward).
        /// </summary>
        private bool OtherHasCars(int i)
        {
            for (int j = 0; j < m_Dist.Length; j++) if (j != i && m_Dist[j].Count > 0) return true;
            return false;
        }

        private int PassedDuring(int w, int lane) =>
            w < m_WaitId.Length && lane < m_WaitId.Length && m_WaitId[w] == WaitLeader ? m_PassBy[w, lane] : 0;

        private void PlaceWait()
        {
            PreArm();
            if (WaitLane < 0 || Order.Count == 0) return;
            int at = Order.IndexOf(WaitLane);
            if (at <= 0) return;
            int p = 0;
            int first = Order[0];
            // round robin (n lanes): the allowed car must come from a lane none of whose cars passed during this car's whole
            // wait (the car may have waited through an earlier lane's turn)
            // owner ruling 2 (29 Nov, always closest-first): that car may also be one nearer the merge point than the waiting car
            if (WaitPassed == 0 && first != WaitLane && PassedDuring(WaitLane, first) == 0
                && (D(first << 20) < D(WaitLane << 20) || Committed(first << 20, WaitLane << 20))) p = 1;
            if (at <= p) return;
            Order.RemoveAt(at);
            Order.Insert(p, WaitLane);
        }

        /// <summary>
        /// JR-T-077c (owner F1, planned one turn ahead): the lane that went last (<see cref="Prev"/>) whose front car already
        /// waits gets its slot right after one car of each other lane (round robin), so the cars it will pass are told early
        /// and ease back instead of stopping when its turn comes. Only moves that slot forward (never behind a car it leads).
        /// </summary>
        private void PreArm()
        {
            int c = Prev;
            if (c < 0 || c == WaitLane || c >= m_WaitId.Length || m_WaitId[c] == 0 || Order.Count < 3) return;
            int at = Order.IndexOf(c);
            if (at < 2) return;
            int p = -1;
            for (int i = 1; i < at && p < 0; i++)
                for (int j = 0; j < i; j++)
                    if (Order[j] == Order[i]) { p = i; break; }
            if (p < 0) return;
            Order.RemoveAt(at);
            Order.Insert(p, c);
        }

        /// <summary>
        /// JR-T-077c (owner F1): the car at <paramref name="a"/> (another lane) can no longer leave the waiting car at
        /// <paramref name="w"/> its slot with firm braking (<see cref="ZipStock.FirmBrake"/>): it can neither stop before the
        /// merge point nor slow behind the waiting car to the crash-free gap, the waiting car credited with a launch at
        /// <see cref="WaitLaunch"/> over its distance to the merge.
        /// </summary>
        private bool Committed(int a, int w)
        {
            float va = V(a), da = D(a);
            // JR-T-077d: firm = the braking ceiling ("Strongest braking for merging", m_A; default ZipStock.FirmBrake)
            float firm = m_A > 0f ? m_A : ZipStock.FirmBrake;
            float stop = (float)Math.Sqrt(2f * firm * Math.Max(0f, da - ZipStock.StandstillGap));
            float vw = Math.Max(V(w), (float)Math.Sqrt(2f * WaitLaunch * Math.Max(0f, D(w))));
            float behind = ZipPlanner.Target(ZipPlanner.Gap(da, D(w), Len(w)), vw, ZipStock.StandstillGap, firm);
            return va > Math.Max(stop, behind) + CommitEps;
        }

        /// <summary>Rule 2: a locked follower more than <see cref="BreakMetres"/> ahead of its leader drops the lock.</summary>
        private void DropBroken()
        {
            m_Remove.Clear();
            foreach (KeyValuePair<CarPair, long> e in m_Locks)
            {
                long leader = e.Value, follower = e.Key.Other(leader);
                if (leader == WaitLeader && WaitLeader != 0) continue;   // F1: the slot behind a waiting car holds until it passes
                float ahead = D(m_Pos[leader]) - D(m_Pos[follower]);
                if (ahead <= BreakMetres) continue;
                m_Remove.Add(e.Key);
                DroppedThisStep++;
                LastDropFollower = follower;
                LastDropLeader = leader;
                LastDropMetres = ahead;
            }
            foreach (CarPair p in m_Remove)
            {
                long leader = m_Locks[p];
                m_Locks.Remove(p);
                m_Hyst[p] = p.Other(leader);   // may lock again only in the new order
            }
        }

        /// <summary>Rule 1 over the cars that follow each other in <see cref="Order"/> across lanes. True when a reverse lock
        /// changed the order (the caller orders again).</summary>
        private bool LockPairs()
        {
            int n = m_Dist.Length;
            Array.Clear(m_Idx, 0, n);
            int prevPos = -1;
            bool reorder = false;
            for (int s = 0; s < Order.Count; s++)
            {
                int lane = Order[s];
                int pos = (lane << 20) | m_Idx[lane]++;
                int pp = prevPos;
                prevPos = pos;
                if (pp < 0 || (pp >> 20) == lane) continue;
                long a = Id(pp), b = Id(pos);
                var key = new CarPair(a, b);
                if (a == WaitLeader && WaitLeader != 0)
                {
                    // F1: the car after the waiting car leaves it the slot (no feasibility reversal); replaces any old lock
                    m_Locks[key] = a;
                    m_Hyst.Remove(key);
                    m_Unlocked.Remove(key);
                    continue;
                }
                if (m_Locks.ContainsKey(key)) continue;
                bool hyst = m_Hyst.TryGetValue(key, out long allowed);
                if ((!hyst || allowed == a) && Holds(pp, pos) && LeadIn(pp, pos) && Feasible(pp, pos))
                {
                    m_Locks[key] = a;
                    m_Unlocked.Remove(key);
                }
                else if ((!hyst || allowed == b) && D(pos) - D(pp) <= ReverseHold && LeadIn(pos, pp) && Feasible(pos, pp) && !Reaches(a, b))
                {
                    m_Locks[key] = b;
                    m_Unlocked.Remove(key);
                    m_NewReverse.Add(key);   // counted in RemoveContradicted, only if it survives the step
                    reorder = true;
                }
                else if (m_Unlocked.Add(key)) UnlockedThisStep++;
            }
            return reorder;
        }

        /// <summary>A lock leader at <paramref name="l"/> then follower at <paramref name="f"/> that rule 2 would not drop at
        /// once: the follower is at most <see cref="BreakMetres"/> ahead of the leader. A reverse lock on a car further back
        /// (a flowing car 80 m behind a queued one) would be dropped on the next update and its hysteresis would then ban
        /// the real order; such a pair stays unlocked and is tried again every update (it locks once the cars are level).</summary>
        private bool Holds(int l, int f) => D(l) - D(f) <= HoldMetres;

        /// <summary>JR-T-077b: a follower at <paramref name="f"/> still before its zone (the planner's lead-in,
        /// <see cref="ZipPlanner.PreZone"/>) locks only near level with the leader at <paramref name="l"/>: at most the leader's
        /// length + <see cref="LevelBand"/> behind its front. The lead-in only smooths the zone entry of near-level pairs;
        /// a car farther back is ordered (and capped) from the zone start as before.</summary>
        private bool LeadIn(int l, int f)
        {
            int lane = f >> 20;
            float zone = m_Zone == null || lane >= m_Zone.Length ? 0f : m_Zone[lane];
            return zone <= 0f || D(f) <= zone || D(f) - D(l) <= Len(l) + LevelBand;
        }

        /// <summary>The follower at <paramref name="f"/> can keep gap &gt;= G behind the leader at <paramref name="l"/> at
        /// decel &lt;= a: its speed is at most the planner's target speed for that gap (<see cref="ZipPlanner.Target"/>).
        /// G = minGap, or with the game's following distance the stock equilibrium gap behind that leader.</summary>
        private bool Feasible(int l, int f)
        {
            float gap = ZipPlanner.Gap(D(f), D(l), Len(l));
            float g = ZipPlanner.FullGap(m_StockGap, m_G, V(f), V(l));
            int lane = f >> 20;
            float zone = m_Zone == null || lane >= m_Zone.Length ? 0f : m_Zone[lane];
            // JR-T-077d: the 073 lock rule keeps its gentle reference (ZipPlanner.GentleRate, the 1.11.x default easing
            // rate); the braking setting (m_A) is now the N1 ceiling, not a lock criterion
            g = ZipPlanner.ZoneGap(g, zone, V(f), Len(l), ZipPlanner.GentleRate);
            gap += ZipPlanner.Shift(D(f), zone, g, Len(l)) + LevelBand;
            return V(f) <= ZipPlanner.Target(gap, V(l), g, ZipPlanner.GentleRate) + FeasibleEps;
        }

        /// <summary>True when the order already puts <paramref name="from"/> before <paramref name="to"/> (lane order or
        /// locks): locking <paramref name="to"/> first would make a cycle.</summary>
        private bool Reaches(long from, long to)
        {
            m_Stack.Clear();
            m_Seen.Clear();
            m_Stack.Add(from);
            m_Seen.Add(from);
            while (m_Stack.Count > 0)
            {
                long x = m_Stack[m_Stack.Count - 1];
                m_Stack.RemoveAt(m_Stack.Count - 1);
                if (x == to) return true;
                int pos = m_Pos[x];
                int lane = pos >> 20, k = pos & 0xFFFFF;
                if (k + 1 < m_Dist[lane].Count) Push(m_Ids[lane][k + 1]);
                foreach (KeyValuePair<CarPair, long> e in m_Locks)
                    if (e.Value == x) Push(e.Key.Other(x));
            }
            return false;
        }

        private void Push(long id)
        {
            if (m_Seen.Add(id)) m_Stack.Add(id);
        }

        /// <summary>Removes locks the final order breaks (the stopped timeout, a cycle fall-back).</summary>
        private void RemoveContradicted()
        {
            m_Slot.Clear();
            Array.Clear(m_Idx, 0, m_Dist.Length);
            for (int s = 0; s < Order.Count; s++)
            {
                int lane = Order[s];
                m_Slot[m_Ids[lane][m_Idx[lane]++]] = s;
            }
            m_Remove.Clear();
            foreach (KeyValuePair<CarPair, long> e in m_Locks)
                if (m_Slot.TryGetValue(e.Value, out int sl) && m_Slot.TryGetValue(e.Key.Other(e.Value), out int sf) && sf < sl)
                    m_Remove.Add(e.Key);
            foreach (CarPair p in m_Remove) m_Locks.Remove(p);
            CountReversed();
        }

        /// <summary>JR-T-077: <see cref="Held"/>[s] = the car in slot s is pair-locked behind the car in slot s - 1.</summary>
        private void MarkHeld()
        {
            Array.Clear(m_Idx, 0, m_Dist.Length);
            long prev = 0;
            for (int s = 0; s < Order.Count; s++)
            {
                int lane = Order[s];
                long id = m_Ids[lane][m_Idx[lane]++];
                Held.Add(prev != 0 && IsLocked(prev, id));
                Firm.Add(prev != 0 && prev == WaitLeader && lane != WaitLane);
                prev = id;
            }
        }

        /// <summary>1.11.1 follow-up: <see cref="ReversedThisStep"/> and the last-reverse note count only the reverse locks of
        /// this step that are still held after <see cref="RemoveContradicted"/>.</summary>
        private void CountReversed()
        {
            foreach (CarPair p in m_NewReverse)
            {
                if (!m_Locks.TryGetValue(p, out long leader)) continue;
                ReversedThisStep++;
                LastReverseLeader = leader;
                LastReverseFollower = p.Other(leader);
            }
            m_NewReverse.Clear();
        }

        bool IOrderBlock.Blocked(int lane, int k, int[] idx)
        {
            if (m_Locks.Count == 0) return false;
            long id = m_Ids[lane][k];
            foreach (KeyValuePair<CarPair, long> e in m_Locks)
            {
                if (e.Value == id || !e.Key.Has(id)) continue;
                int lp = m_Pos[e.Value];
                if (idx[lp >> 20] <= (lp & 0xFFFFF)) return true;
            }
            return false;
        }

        private long Id(int pos) => m_Ids[pos >> 20][pos & 0xFFFFF];
        private float D(int pos) => m_Dist[pos >> 20][pos & 0xFFFFF];
        private float V(int pos) => m_Speed == null ? 0f : Math.Max(0f, m_Speed[pos >> 20][pos & 0xFFFFF]);
        private float Len(int pos) => m_Length == null ? DefaultLength : m_Length[pos >> 20][pos & 0xFFFFF];
        private float Brk(int pos) => m_Braking == null ? ZipStock.DefaultBraking : m_Braking[pos >> 20][pos & 0xFFFFF];

        private void Commit(int lane)
        {
            if (lane < 0 || lane >= Served.Length) return;
            Served[lane] = true;
            Prev = lane;
            if (Forced == lane) Forced = -1;
            for (int i = 0; i < m_WaitId.Length; i++)
                if (i != lane && m_WaitId[i] != 0 && lane < m_WaitId.Length) m_PassBy[i, lane]++;
            if (WaitLane >= 0)
            {
                if (lane == WaitLane) EndWait();
                else WaitPassed++;
            }
        }
    }
}
