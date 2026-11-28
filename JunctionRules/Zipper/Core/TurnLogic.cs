using System;
using System.Collections.Generic;

namespace JunctionRules.Zipper
{
    /// <summary>Why the turn moved on (or was given).</summary>
    public enum TurnReason
    {
        None,
        /// <summary>The turn was free (start, after a pass) and the zip order gave it to this lane.</summary>
        Planned,
        /// <summary>The front car of the lane whose turn it was passed the merge point; the zip order goes on.</summary>
        Passed,
        /// <summary>The lane whose turn it was has no car in the look-ahead any more.</summary>
        TurnLaneEmpty,
        /// <summary>The turn lane's front car stood still for the timeout while another lane had a car (deadlock guard).</summary>
        Timeout,
    }

    /// <summary>
    /// Zipper order for one merge group, game-independent (unit-tested). Sources are indexed 0..n-1. Every car of every
    /// source within the look-ahead has a projected arrival time at the merge point (<see cref="Eta"/>); a lane's cars
    /// are in driving order and never arrive before the car ahead. The zip goes in rounds: within a round every lane
    /// that has a car goes once, in arrival order of their front cars, and the lane that went last never goes again
    /// straight away while another lane has a car. Two lanes therefore strictly alternate (A, B, A, B); three or more go
    /// round-robin in arrival order; a lane alone just flows. Junction Rules reads the turn in its own driving copy
    /// (S2-61) and never writes Game.Net.LaneOverlap.
    /// </summary>
    public static class TurnLogic
    {
        /// <summary>Speed floor (m/s) for arrival times, so a queued (standing) car still has a finite one.</summary>
        public const float MinSpeed = 2f;

        public const float None = float.MaxValue;

        /// <summary>Projected arrival time (s) at the merge point.</summary>
        public static float Eta(float distance, float speed) => Math.Max(0f, distance) / Math.Max(speed, MinSpeed);

        /// <summary>
        /// The lane that goes next. headEta[i] = arrival time of lane i's next car (<see cref="None"/> when it has
        /// none); served[i] = lane i went in the current round; prev = the lane that went last (-1 none). Starts a new
        /// round (clears <paramref name="served"/>) when every lane with a car went already. Returns -1 when no lane
        /// has a car. Ties go to the lowest index.
        /// </summary>
        public static int PickNext(int prev, bool[] served, float[] headEta)
        {
            int n = headEta.Length;
            bool any = false, open = false;
            for (int i = 0; i < n; i++)
            {
                if (headEta[i] == None) continue;
                any = true;
                if (!served[i]) open = true;
            }
            if (!any) return -1;
            if (!open) Array.Clear(served, 0, n);
            int best = -1, fallback = -1;
            float bestEta = None;
            for (int i = 0; i < n; i++)
            {
                if (headEta[i] == None || served[i]) continue;
                if (i == prev) { fallback = i; continue; }
                if (best < 0 || headEta[i] < bestEta) { best = i; bestEta = headEta[i]; }
            }
            return best >= 0 ? best : fallback;
        }

        /// <summary>
        /// The projected zip order, one entry (lane index) per car slot, at most <paramref name="maxSlots"/>:
        /// <paramref name="turn"/> first when it has a car, then <see cref="PickNext"/> repeatedly. etas[i] = arrival
        /// times of lane i's cars in driving order. <paramref name="served"/> is not changed.
        /// </summary>
        public static void ZipOrder(int turn, int prev, bool[] served, IList<float>[] etas, List<int> order, int maxSlots)
        {
            order.Clear();
            int n = etas.Length;
            var s = (bool[])served.Clone();
            var idx = new int[n];
            var heads = new float[n];
            int p = prev;
            if (turn >= 0 && turn < n && etas[turn].Count > 0)
            {
                order.Add(turn);
                s[turn] = true;
                idx[turn] = 1;
                p = turn;
            }
            while (order.Count < maxSlots)
            {
                for (int i = 0; i < n; i++) heads[i] = idx[i] < etas[i].Count ? etas[i][idx[i]] : None;
                int next = PickNext(p, s, heads);
                if (next < 0) break;
                order.Add(next);
                s[next] = true;
                idx[next]++;
                p = next;
            }
        }

        /// <summary>rank[i] = first slot of lane i in <paramref name="order"/>; int.MaxValue when it has none.</summary>
        public static void Ranks(List<int> order, int[] rank)
        {
            for (int i = 0; i < rank.Length; i++) rank[i] = int.MaxValue;
            for (int k = 0; k < order.Count; k++)
                if (rank[order[k]] == int.MaxValue) rank[order[k]] = k;
        }

    }

    /// <summary>
    /// Turn state of one zipper group: the lane whose car goes next (Turn, -1 none) stays fixed until that car passes
    /// the merge point, its lane runs empty or the timeout hits; then the zip order picks the next lane.
    /// </summary>
    public sealed class ZipState
    {
        public int Turn = -1;
        public int Prev = -1;
        public bool[] Served = new bool[0];

        public void Reset(int n)
        {
            Turn = -1;
            Prev = -1;
            Served = new bool[n];
        }

        /// <summary>
        /// One step. headEta[i] = arrival time of lane i's front car (<see cref="TurnLogic.None"/> when none in the
        /// look-ahead). passed: the turn lane's front car passed the merge point since the last step. timedOut: the turn
        /// lane's front car has stood still for the timeout. Returns why the turn changed (None = unchanged).
        /// </summary>
        public TurnReason Step(float[] headEta, bool passed, bool timedOut)
        {
            int n = headEta.Length;
            if (Served.Length != n) Reset(n);
            bool anyCar = false;
            for (int i = 0; i < n; i++) if (headEta[i] != TurnLogic.None) anyCar = true;
            if (!anyCar)
            {
                // nobody near: the next car to arrive leads, whichever lane it is on
                TurnReason r = Turn >= 0 && passed ? TurnReason.Passed : TurnReason.None;
                Turn = -1;
                Prev = -1;
                Array.Clear(Served, 0, n);
                return r;
            }
            TurnReason reason = TurnReason.None;
            if (Turn >= n) Turn = -1;
            if (Turn >= 0)
            {
                if (passed) { Commit(Turn); reason = TurnReason.Passed; }
                else if (headEta[Turn] == TurnLogic.None) { Turn = -1; reason = TurnReason.TurnLaneEmpty; }
                else if (timedOut && OtherHasCar(Turn, headEta)) { Commit(Turn); reason = TurnReason.Timeout; }
            }
            if (Turn < 0)
            {
                int next = TurnLogic.PickNext(Prev, Served, headEta);
                Turn = next;
                if (next >= 0 && reason == TurnReason.None) reason = TurnReason.Planned;
            }
            return reason;
        }

        private void Commit(int lane)
        {
            Served[lane] = true;
            Prev = lane;
            Turn = -1;
        }

        private static bool OtherHasCar(int lane, float[] headEta)
        {
            for (int i = 0; i < headEta.Length; i++) if (i != lane && headEta[i] != TurnLogic.None) return true;
            return false;
        }
    }
}
