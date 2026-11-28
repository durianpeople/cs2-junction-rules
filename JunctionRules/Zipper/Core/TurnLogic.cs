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
        /// <summary>The no-overtaking lock kept it first although another car is now closer (the order of two cars both in
        /// the zone never flips).</summary>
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
    /// - no overtaking: two cars that were both in the previous order keep their relative order (a strict pair lock, so
    ///   two nearly level cars never flip); a car new to the zone joins at its position by distance;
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
        /// The merge order, one entry (lane index) per car slot, at most <paramref name="maxSlots"/>, into
        /// <paramref name="order"/>. dist[i] = lane i's cars' distances (m) to the merge point in driving order;
        /// ids[i] = their ids (null: no lock); locked = car id -> its slot in the previous order (null or empty: none);
        /// prev = the lane that went last (-1 none); served = lanes that went in the current round (not changed);
        /// forced = a lane that goes first while it has a car (timeout; -1 none). idx/round = the caller's scratch (grown
        /// when null or short). Returns how the first slot was chosen.
        /// </summary>
        public static PickReason MergeOrder(IList<float>[] dist, IList<long>[] ids, int prev, bool[] served, int forced,
            Dictionary<long, int> locked, List<int> order, int maxSlots, ref int[] idx, ref bool[] round)
        {
            order.Clear();
            int n = dist.Length;
            if (idx == null || idx.Length < n) idx = new int[n];
            if (round == null || round.Length < n) round = new bool[n];
            Array.Clear(idx, 0, n);
            Array.Clear(round, 0, n);
            if (served != null) Array.Copy(served, round, Math.Min(n, served.Length));
            bool useLock = ids != null && locked != null && locked.Count > 0;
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
                    c = Choose(dist, ids, useLock ? locked : null, idx, round, p, out why);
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

        /// <summary>The lane whose next car goes next (-1: no car left). See <see cref="MergeOrder"/>.</summary>
        private static int Choose(IList<float>[] dist, IList<long>[] ids, Dictionary<long, int> locked, int[] idx, bool[] round, int p, out PickReason why)
        {
            why = PickReason.None;
            int n = dist.Length;
            int lmin = -1, lminRank = int.MaxValue;
            float headMin = None, ref0 = None;
            for (int i = 0; i < n; i++)
            {
                if (idx[i] >= dist[i].Count) continue;
                float d = dist[i][idx[i]];
                headMin = Math.Min(headMin, d);
                if (locked != null && idx[i] < ids[i].Count && locked.TryGetValue(ids[i][idx[i]], out int r))
                {
                    if (r < lminRank) { lmin = i; lminRank = r; }
                }
                else ref0 = Math.Min(ref0, d);
            }
            if (headMin == None) return -1;
            // the tie window starts at the first locked head (only the earliest of the locked heads may go: the others
            // are behind it by the lock) or the closest new head, whichever is closer
            if (lmin >= 0) ref0 = Math.Min(ref0, dist[lmin][idx[lmin]]);
            float limit = ref0 + TieMetres;
            int count = 0, only = -1;
            for (int i = 0; i < n; i++)
            {
                if (!IsCandidate(dist, ids, locked, idx, i, lmin, limit)) continue;
                count++;
                only = i;
            }
            if (count == 1)
            {
                why = dist[only][idx[only]] > headMin + TieMetres ? PickReason.Held : PickReason.Closest;
                return only;
            }
            why = PickReason.TieAlternate;
            int best = Best(dist, ids, locked, idx, round, lmin, limit, p, true);
            if (best < 0)
            {
                // every tied lane went this round: a new round, the lane that went last counts as served
                Array.Clear(round, 0, n);
                if (p >= 0 && p < n) round[p] = true;
                best = Best(dist, ids, locked, idx, round, lmin, limit, p, true);
            }
            if (best < 0) best = Best(dist, ids, locked, idx, round, lmin, limit, -1, false);
            return best;
        }

        private static bool IsCandidate(IList<float>[] dist, IList<long>[] ids, Dictionary<long, int> locked, int[] idx, int i, int lmin, float limit)
        {
            if (idx[i] >= dist[i].Count || dist[i][idx[i]] > limit) return false;
            if (i == lmin) return true;
            // a locked head other than the earliest locked one waits for it
            return locked == null || idx[i] >= ids[i].Count || !locked.ContainsKey(ids[i][idx[i]]);
        }

        /// <summary>The closest candidate (ties: lowest index) that is not <paramref name="p"/> and, when
        /// <paramref name="open"/>, not served this round.</summary>
        private static int Best(IList<float>[] dist, IList<long>[] ids, Dictionary<long, int> locked, int[] idx, bool[] round, int lmin, float limit, int p, bool open)
        {
            int best = -1;
            float bd = None;
            for (int i = 0; i < dist.Length; i++)
            {
                if (i == p || (open && round[i]) || !IsCandidate(dist, ids, locked, idx, i, lmin, limit)) continue;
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

    /// <summary>
    /// The turn state of one zipper group. <see cref="Step"/> runs once per planner update: it commits a pass (the turn
    /// lane's front car went through the merge point: that lane went last), handles the stopped timeout, rebuilds the
    /// merge order (<see cref="TurnLogic.MergeOrder"/>) under the no-overtaking lock and gives the turn to the lane of
    /// the first car in it. The lock holds every car's slot in the last order, so two cars both in the zone never swap.
    /// </summary>
    public sealed class ZipState
    {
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

        private Dictionary<long, int> m_Locked = new Dictionary<long, int>();
        private Dictionary<long, int> m_Next = new Dictionary<long, int>();
        private int[] m_Idx;
        private bool[] m_Round;

        /// <summary>Cars held by the no-overtaking lock (cars in the last order).</summary>
        public int LockedCount => m_Locked.Count;

        /// <summary>The slot car <paramref name="id"/> held in the last order (-1: not in it).</summary>
        public int LockedSlot(long id) => m_Locked.TryGetValue(id, out int s) ? s : -1;

        public void Reset(int n)
        {
            Turn = -1;
            Prev = -1;
            Forced = -1;
            Pick = PickReason.None;
            Served = new bool[n];
            Order.Clear();
            m_Locked.Clear();
            m_Next.Clear();
        }

        /// <summary>
        /// dist[i] / ids[i] = lane i's cars in the zone (driving order, distance to the merge point, car id); passed = the
        /// turn lane's front car passed the merge point since the last step; timedOut = the turn lane's front car stood
        /// for the timeout while another lane had a car.
        /// </summary>
        public TurnReason Step(IList<float>[] dist, IList<long>[] ids, bool passed, bool timedOut)
        {
            int n = dist.Length;
            if (Served.Length != n) Reset(n);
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
                m_Locked.Clear();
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
            Pick = TurnLogic.MergeOrder(dist, ids, Prev, Served, Forced, m_Locked, Order, int.MaxValue, ref m_Idx, ref m_Round);
            Turn = Order.Count > 0 ? Order[0] : -1;
            // the lock: every car keeps its slot rank until it leaves the zone
            m_Next.Clear();
            if (ids != null)
            {
                Array.Clear(m_Idx, 0, n);
                for (int s = 0; s < Order.Count; s++)
                {
                    int lane = Order[s];
                    int k = m_Idx[lane]++;
                    if (k < ids[lane].Count) m_Next[ids[lane][k]] = s;
                }
            }
            Dictionary<long, int> t = m_Locked;
            m_Locked = m_Next;
            m_Next = t;
            if (reason == TurnReason.None && Turn != old)
                reason = old < 0 || old >= n ? TurnReason.Planned : dist[old].Count == 0 ? TurnReason.TurnLaneEmpty : TurnReason.Reordered;
            return reason;
        }

        private void Commit(int lane)
        {
            if (lane < 0 || lane >= Served.Length) return;
            Served[lane] = true;
            Prev = lane;
            if (Forced == lane) Forced = -1;
        }
    }
}
