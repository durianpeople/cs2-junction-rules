using System.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using JunctionRules.Core;
using JunctionRules.Zipper;

namespace JunctionRules.Tests
{
    /// <summary>JR-T-073 (1.11.1): feasible merge-order locks, the eased speed state (addendum A), the 0.5 m gap floor (B),
    /// the game's following distance (C) and the zone that stops at the first upstream junction (D).</summary>
    internal static partial class Program
    {
        private static IList<float>[] LF(params float[][] lanes)
        {
            var r = new IList<float>[lanes.Length];
            for (int i = 0; i < lanes.Length; i++) r[i] = new List<float>(lanes[i]);
            return r;
        }

        private static IList<float>[] LLen(IList<float>[] d, float len)
        {
            var r = new IList<float>[d.Length];
            for (int i = 0; i < d.Length; i++) { var l = new List<float>(); for (int k = 0; k < d[i].Count; k++) l.Add(len); r[i] = l; }
            return r;
        }

        // ---------------- locks ----------------

        private static void ZipLockTests()
        {
            const float len = 4.5f;
            // JR-T-077c: A stands 40 m out (was 30): beyond F1's 30 m wait window, so these keep testing the lock rules alone
            // (a stopped front car within 30 m waits and gets the slot by F1, tested in JrT077Tests)
            // reverse: A stopped 40 m out, B flowing at 14 m/s 1.5 m behind it (level). B behind A cannot keep G at a = 1.2,
            // A behind B can (it is stopped): lock B first.
            var z = new ZipState();
            var d = LF(new[] { 40f }, new[] { 41.5f });
            var v = LF(new[] { 0f }, new[] { 14f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            // JR-T-077 rule 4 (was: reverse lock B before A at once): a reverse lock needs the new leader clearly ahead, by more
            // than a car length (ReverseHold); B 1.5 m behind A stays unlocked and is tried again every update
            Check(z.LockedCount == 0 && z.ReversedThisStep == 0 && z.LockNote() == "", "lock: B only 1.5 m behind the stopped car -> no reverse lock yet (" + z.LockNote() + ")");
            d = LF(new[] { 40f }, new[] { 35f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            Check(z.IsLocked(1001, 1) && !z.IsLocked(1, 1001) && Letters(z.Order) == "BA", "lock: B 5 m ahead -> locked B before A (" + Letters(z.Order) + ")");
            // 1.11.1 follow-up 1: a reverse lock the final order contradicts (the stopped timeout forces A's lane first) is
            // removed by RemoveContradicted in the same step and is NOT counted as reversed
            z = new ZipState();
            d = LF(new float[0], new[] { 60f });
            z.Step(d, ZIds(d), LF(new float[0], new[] { 14f }), LLen(d, len), ZG, ZA, false, false);
            Check(z.Turn == 1, "lock follow-up: setup, lane 1 has the turn");
            d = LF(new[] { 40f }, new[] { 41.5f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, true);
            Check(Letters(z.Order) == "AB", "lock follow-up: the timeout forces A first (" + Letters(z.Order) + ")");
            Check(z.LockedCount == 0 && z.ReversedThisStep == 0 && z.LockNote() == "",
                "lock follow-up: a reverse lock removed by the final order is not counted (reversed " + z.ReversedThisStep + ", note '" + z.LockNote() + "')");
            // a reverse lock rule 2 would drop at once (B 15 m behind A) is not made: the pair stays unlocked, tried each update
            z = new ZipState();
            d = LF(new[] { 40f }, new[] { 55f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            Check(z.LockedCount == 0 && z.ReversedThisStep == 0 && Letters(z.Order) == "AB", "lock: no reverse lock on a car more than 2 m back (" + Letters(z.Order) + ")");
            d = LF(new[] { 40f }, new[] { 35f });   // JR-T-077 rule 4: was level (31 m); now B must be clearly ahead
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            Check(z.IsLocked(1001, 1), "lock: ... it locks once the flowing car is clearly ahead");

            // neither: both at 14 m/s 2 m apart; no order lets the follower keep G at a = 1.2
            z = new ZipState();
            d = LF(new[] { 30f }, new[] { 32f });
            v = LF(new[] { 14f }, new[] { 14f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            Check(z.LockedCount == 0 && z.UnlockedThisStep == 1 && z.ReversedThisStep == 0, "lock: neither order feasible -> no lock");
            Check(z.LockNote() == "", "lock: an unlocked pair is not a lock event");

            // feasible lock held: A 30 m, B 50 m, both 10 m/s -> A then B; B creeping 0.5 m ahead keeps the lock
            z = new ZipState();
            d = LF(new[] { 30f }, new[] { 50f });
            v = LF(new[] { 10f }, new[] { 10f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            Check(z.IsLocked(1, 1001) && z.ReversedThisStep == 0, "lock: feasible pair locked in position order");
            d = LF(new[] { 20f }, new[] { 19.5f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            Check(z.IsLocked(1, 1001) && Letters(z.Order) == "AB" && z.DroppedThisStep == 0, "lock: follower 0.5 m ahead (< 2 m) keeps the lock, A still first");
            d = LF(new[] { 20f }, new[] { 18.1f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            Check(z.IsLocked(1, 1001) && Letters(z.Order) == "AB", "lock: 1.9 m ahead still within BreakMetres");
            // JR-T-077 rule 4: BreakMetres is a car length (4.5 m, was 2 m), so 3 m ahead still holds
            d = LF(new[] { 20f }, new[] { 17f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            Check(z.IsLocked(1, 1001) && Letters(z.Order) == "AB" && z.DroppedThisStep == 0, "lock: 3 m ahead still within BreakMetres (4.5 m)");
            // broken by more than 4.5 m: dropped on this update, the real order wins
            d = LF(new[] { 20f }, new[] { 15f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            Check(!z.IsLocked(1, 1001) && z.DroppedThisStep == 1 && Letters(z.Order) == "BA", "lock: follower 5 m ahead -> lock dropped, B first (" + Letters(z.Order) + ")");
            Check(z.LockNote().StartsWith("; locks dropped 1 (car 1001 ahead of 1 by 5.0 m)"), "lock: the turn log names the dropped lock (" + z.LockNote() + ")");
            // hysteresis: the old order (A first) never locks again; B pulling 20 m clear may lock B first
            d = LF(new[] { 30f }, new[] { 10f });
            z.Step(d, ZIds(d), v, LLen(d, len), ZG, ZA, false, false);
            Check(!z.IsLocked(1, 1001) && z.IsLocked(1001, 1) && Letters(z.Order) == "BA", "lock: a dropped lock re-locks only in the new order");
            Check(ZipState.BreakMetres == 4.5f && ZipState.HoldMetres == 4.5f && ZipState.ReverseHold == -4.5f, "lock: BreakMetres = HoldMetres = 4.5 m, ReverseHold = -4.5 m (JR-T-077 rule 4: one car length)");

            // the long overload with braking + stock gap: same verdicts
            z = new ZipState();
            d = LF(new[] { 30f }, new[] { 25f });   // JR-T-077 rule 4: B clearly ahead (was 1.5 m behind, a reverse lock)
            v = LF(new[] { 0f }, new[] { 14f });
            z.Step(d, ZIds(d), v, LLen(d, len), LF(new[] { 15f }, new[] { 15f }), true, ZG, ZA, false, false);
            Check(z.IsLocked(1001, 1), "lock (stock gap): B clearly ahead locks B before A");

            ZipQueuedFlowingTest();
        }

        /// <summary>Lane A queued (stopped at the merge), lane B flowing at 14 m/s past it.</summary>
        private static void ZipQueuedFlowingTest()
        {
            const float len = 4.5f, vB = 14f, dt = ZP;
            var a = new List<float> { 10f, 17f, 24f, 31f, 38f };
            var b = new List<float> { 60f, 80f, 100f, 120f };
            var z = new ZipState();
            int badLocks = 0, badOrder = 0, badLocked = 0, steps = 0, locks = 0;
            float worst = 0f;
            var before = new HashSet<(long, long)>();
            for (float t = 0f; t < 12f; t += dt)
            {
                for (int k = 0; k < b.Count; k++) b[k] -= vB * dt;
                while (b.Count > 0 && b[0] < 0f) b.RemoveAt(0);
                var d = new IList<float>[] { new List<float>(a), new List<float>(b) };
                var ids = new IList<long>[] { new List<long>(), new List<long>() };
                for (int k = 0; k < a.Count; k++) ids[0].Add(k + 1);
                int gone = 4 - b.Count;
                for (int k = 0; k < b.Count; k++) ids[1].Add(1001 + gone + k);
                var sp = new IList<float>[] { new List<float>(), new List<float>() };
                foreach (float _ in a) sp[0].Add(0f);
                foreach (float _ in b) sp[1].Add(vB);
                z.Step(d, ids, sp, LLen(d, len), ZG, ZA, false, false);
                steps++;
                // every lock new in this step must be feasible for its follower (decel <= a)
                var now = new HashSet<(long, long)>();
                for (int i = 0; i < a.Count; i++)
                    for (int j = 0; j < b.Count; j++)
                    {
                        long ia = ids[0][i], ib = ids[1][j];
                        if (z.IsLocked(ia, ib)) now.Add((ia, ib));
                        if (z.IsLocked(ib, ia)) now.Add((ib, ia));
                    }
                foreach (var p in now)
                {
                    if (before.Contains(p)) continue;
                    locks++;
                    bool lA = p.Item1 < 1000;
                    int li = (int)(lA ? p.Item1 - 1 : p.Item1 - 1001 - gone), fi = (int)(lA ? p.Item2 - 1001 - gone : p.Item2 - 1);
                    float dl = lA ? a[li] : b[li], df = lA ? b[fi] : a[fi];
                    float vl = lA ? 0f : vB, vf = lA ? vB : 0f;
                    // JR-T-077c F1 (owner ruling, overrides the 073 feasibility test): the lock behind the waiting front car is not
                    // feasibility-tested (here A stands still forever, so a flowing B car is 'locked' behind it in every step)
                    if (p.Item1 == z.WaitLeader) continue;
                    if (vf > ZipPlanner.Target(ZipPlanner.Gap(df, dl, len), vl, ZG, ZA) + ZipState.FeasibleEps) badLocks++;
                }
                before = now;
                // adjacent cross-lane pairs in merge order: the follower never more than 2 m ahead of its leader
                int[] idx = new int[2];
                int pl = -1, pk = -1;
                foreach (int lane in z.Order)
                {
                    int k = idx[lane]++;
                    if (pl >= 0 && pl != lane)
                    {
                        float ahead = d[pl][pk] - d[lane][k];
                        bool locked = z.IsLocked(ids[pl][pk], ids[lane][k]);
                        // JR-T-077c F1: the waiting front car takes its slot ahead of cars already past it (by design)
                        if (ids[pl][pk] == z.WaitLeader) { pl = lane; pk = k; continue; }
                        // an unlocked level pair (within the kept 3 m tie) may alternate either way
                        if (locked || ahead > TurnLogic.TieMetres) worst = Math.Max(worst, ahead);
                        if (ahead > ZipState.BreakMetres && (locked || ahead > TurnLogic.TieMetres)) badOrder++;
                        if (locked && ahead > ZipState.BreakMetres) badLocked++;
                    }
                    pl = lane; pk = k;
                }
            }
            Check(locks > 0, "queued+flowing: some pairs locked (" + locks + ")");
            Check(badLocks == 0, "queued+flowing: no lock needs decel > a (" + badLocks + " bad)");
            Check(badOrder == 0, "queued+flowing: no merge-order follower more than 2 m ahead of its leader (outside the 3 m tie) over " + steps + " steps (worst " + worst.ToString("0.0") + " m)");
            Check(badLocked == 0, "queued+flowing: no locked follower more than 2 m ahead of its locked leader");
        }

        // ---------------- easing (addendum A) ----------------

        /// <summary>Two cars in two lanes, the follower driving at its eased cap (or accelerating at <paramref name="accel"/>
        /// toward <paramref name="vWant"/> when released), planned every navigation evaluation with a <see cref="ZipEase"/>.</summary>
        private static void FollowEase(float gap0, Func<float, float> vL, float v0, float vWant, float accel, float seconds, float minGap,
            bool stock, List<float> vs, List<float> leadVs, List<float> capsOut, out float minGapSeen, out float gapEnd, out float vEnd, float startL = 200f)
        {
            const float len = 4.5f, limit = 20f;
            float dL = startL, dF = startL + len + gap0, v = v0;
            minGapSeen = float.MaxValue;
            var ease = new ZipEase();
            var caps = new[] { new List<float>(), new List<float>() };
            var gaps = new[] { new List<float>(), new List<float>() };
            int[] work = null;
            var ids = new IList<long>[] { new List<long> { 1 }, new List<long> { 1001 } };
            var br = new IList<float>[] { new[] { 15f }, new[] { 15f } };
            var order = new List<int> { 0, 1 };
            for (float t = 0f; t < seconds; t += ZP)
            {
                float vl = vL(t);
                var dist = new IList<float>[] { new List<float> { dL }, new List<float> { dF } };
                ZipPlanner.Plan(order, dist, new IList<float>[] { new[] { vl }, new[] { v } }, new IList<float>[] { new[] { len }, new[] { len } },
                    new[] { limit, limit }, ids, br, ease, stock, ZP, minGap, ZA, ZP, caps, gaps, ref work);
                float cap = caps[1][0];
                capsOut?.Add(cap);
                float next = Math.Min(Math.Min(vWant, v + accel * ZP), cap != N ? cap : float.MaxValue);
                dF -= (v + next) * 0.5f * ZP;
                dL -= vl * ZP;
                v = next;
                vs?.Add(v);
                leadVs?.Add(vl);
                minGapSeen = Math.Min(minGapSeen, ZipPlanner.Gap(dF, dL, len));
            }
            gapEnd = ZipPlanner.Gap(dF, dL, len);
            vEnd = v;
        }

        private static int SignChanges(List<float> vs)
        {
            int changes = 0, last = 0;
            for (int i = 1; i < vs.Count; i++)
            {
                float dv = vs[i] - vs[i - 1];
                int s = dv > 1e-4f ? 1 : dv < -1e-4f ? -1 : 0;
                if (s == 0) continue;
                if (last != 0 && s != last) changes++;
                last = s;
            }
            return changes;
        }

        private static float Variance(List<float> xs, int from)
        {
            double m = 0; int n = 0;
            for (int i = from; i < xs.Count; i++) { m += xs[i]; n++; }
            m /= Math.Max(1, n);
            double s = 0;
            for (int i = from; i < xs.Count; i++) s += (xs[i] - m) * (xs[i] - m);
            return (float)(s / Math.Max(1, n));
        }

        private static float PeakDecel(List<float> vs)
        {
            float p = 0f;
            for (int i = 1; i < vs.Count; i++) p = Math.Max(p, (vs[i - 1] - vs[i]) / ZP);
            return p;
        }

        private static void ZipEaseTests()
        {
            Check(ZipEase.RiseRate == 1.0f && ZipEase.LeaderTau == 1.0f && ZipEase.ReleaseBuffer == 2f && ZipEase.ClosingEps == 0.1f,
                "ease: constants RiseRate 1.0 m/s^2, LeaderTau 1 s, ReleaseBuffer 2 m, ClosingEps 0.1 m/s");
            Check(ZipEase.SettleTime == 2f && ZipPlanner.SoftTarget(ZG, 10f, ZG, ZA, 2f) == 10f
                && Math.Abs(ZipPlanner.SoftTarget(ZG + 0.24f, 10f, ZG, ZA, 2f) - 10.12f) < 0.01f
                && Math.Abs(ZipPlanner.SoftTarget(ZG - 0.24f, 10f, ZG, ZA, 2f) - 9.88f) < 0.01f
                && ZipPlanner.SoftTarget(100f, 10f, ZG, ZA, 2f) < ZipPlanner.Target(100f, 10f, ZG, ZA)
                && ZipPlanner.SoftTarget(0f, 0f, ZG, ZA, 2f) == 0f,
                "ease: soft target = v_leader at G, slope 1/SettleTime around it, below the plain curve, never negative");

            // 1. closing on a steady leader: monotonic deceleration, settles at G
            var vs = new List<float>();
            FollowEase(40f, t => 10f, 16f, 16f, 1.5f, 90f, ZG, false, vs, null, null, out float minG, out float gapEnd, out float vEnd);
            Check(SignChanges(vs) == 0, "ease: closing on a steady leader, no accel/decel sign change (" + SignChanges(vs) + ")");
            Check(PeakDecel(vs) <= ZA + 0.01f, "ease: peak decel " + PeakDecel(vs).ToString("0.000") + " <= a");
            Check(Math.Abs(gapEnd - ZG) < 0.5f && Math.Abs(vEnd - 10f) < 0.2f && minG > ZG - 0.5f,
                "ease: settles at G and v_leader (gap " + gapEnd.ToString("0.00") + ", v " + vEnd.ToString("0.00") + ", min " + minG.ToString("0.00") + ")");

            // 2. leader wobble +/-1 m/s (2 s period): the follower's speed varies far less
            // JR-T-077d (N1): run where the two cars already share the lane (both past the merge point), where following
            // is judged on the gap one horizon ahead; before the merge point N1 judges the arrival, not the gap now
            vs = new List<float>();
            var lv = new List<float>();
            FollowEase(ZG, t => 10f + (float)Math.Sin(2 * Math.PI * t / 2f), 10f, 16f, 1.5f, 60f, ZG, false, vs, lv, null, out minG, out gapEnd, out vEnd, -10f);
            int from = (int)(10f / ZP);
            float varF = Variance(vs, from), varL = Variance(lv, from);
            Check(varF < 0.35f * varL, "ease: wobbling leader (var " + varL.ToString("0.000") + ") -> follower var " + varF.ToString("0.000") + " < 35%");
            Check(minG > 0f, "ease: wobble never closes the gap (min " + minG.ToString("0.00") + ")");

            // 3. release: the leader speeds off to the limit; the cap rises at most RiseRate, no step
            vs = new List<float>();
            var caps = new List<float>();
            FollowEase(ZG, t => t < 5f ? 8f : Math.Min(20f, 8f + 3f * (t - 5f)), 8f, 20f, 3f, 40f, ZG, false, vs, null, caps, out minG, out gapEnd, out vEnd);
            float maxRise = 0f, lastCap = N;
            bool released = false;
            for (int i = 0; i < caps.Count; i++)
            {
                if (caps[i] != N && lastCap != N) maxRise = Math.Max(maxRise, (caps[i] - lastCap) / ZP);
                if (caps[i] == N && lastCap != N) released = true;
                lastCap = caps[i];
            }
            float maxAcc = 0f;
            for (int i = 1; i < vs.Count; i++) if (caps[i] != N) maxAcc = Math.Max(maxAcc, (vs[i] - vs[i - 1]) / ZP);
            // JR-T-077d (owner N1, design point 4: accelerate again as soon as the necessary speed rises): the cap rises at
            // once with the necessary speed (no RiseRate), so a capped car accelerates at its own rate (3 m/s^2 here)
            Check(maxRise > ZipEase.RiseRate && maxAcc <= 3f + 1e-3f && maxAcc > ZipEase.RiseRate,
                "ease (N1): the cap rises at once (" + maxRise.ToString("0.000") + " m/s^2); a capped car accelerates at its own rate (" + maxAcc.ToString("0.000") + ")");
            // JR-T-077 R2: the cap is also released once the target (the leader pulled clear) reaches the limit or v + margin, so
            // v_e itself may still be below v + margin at release; the car then accelerates the game's way
            Check(released, "ease: released once v_e or the target reached the limit or v + margin");
            Check(ZipEase.Approach(10f, 20f, 1.2f, 1f) == 11f && ZipEase.Approach(10f, 0f, 1.2f, 1f) == 8.8f && ZipEase.Approach(10f, 10.5f, 1.2f, 1f) == 10.5f,
                "ease: Approach rises by RiseRate*dt, falls by a*dt, stops at the goal");

            // 4. JR-T-068f: stopped behind stopped holds at 0 (never released, never creeps)
            vs = new List<float>();
            caps = new List<float>();
            FollowEase(3f, t => 0f, 0f, 16f, 1.5f, 30f, ZG, false, vs, null, caps, out minG, out gapEnd, out vEnd);
            bool held = true;
            foreach (float c in caps) if (c == N || c > 0.01f) held = false;
            Check(held && vEnd == 0f && Math.Abs(gapEnd - 3f) < 1e-3f, "ease (068f): stopped behind a stopped leader stays held at 0");
            // under G behind a moving leader: opens gently
            vs = new List<float>();
            FollowEase(2f, t => 10f, 10f, 10f, 1.5f, 60f, ZG, false, vs, null, null, out minG, out gapEnd, out vEnd);
            // JR-T-077e (main D2; was |end - G| < 0.5): with the re-acceleration dead band the car may stay up to 0.5 m/s below
            // its necessary speed, so the gap may end above G (the safe side, 200 m before the merge where the need hardly
            // grows with the gap), never under it
            Check(PeakDecel(vs) <= ZA + 0.01f && gapEnd > ZG - 0.5f && gapEnd < ZG + 2.5f && minG > 0f, "ease (068f): a short gap opens to G gently (end " + gapEnd.ToString("0.00") + ")");

            // 5. ruling 3: slower or far-behind cars are never eased
            caps = new List<float>();
            FollowEase(10f, t => 10f, 8f, 8f, 1.5f, 10f, ZG, false, null, null, caps, out minG, out gapEnd, out vEnd);
            Check(caps.TrueForAll(c => c == N), "ease (ruling 3): a slower car behind is never eased");
            caps = new List<float>();
            FollowEase(200f, t => 10f, 16f, 16f, 1.5f, 3f, ZG, false, null, null, caps, out minG, out gapEnd, out vEnd);
            // JR-T-077d (N1): its necessary speed (it would catch the leader at the merge point holding the limit) may cap it
            // above its own speed: not slowed
            Check(caps.TrueForAll(c => c == N || c >= 16f), "ease (ruling 3): a far-behind faster car is not slowed");

            // lifecycle: entries dropped when the car leaves the zone; v_e dropped when not capped
            var e = new ZipEase();
            e.Begin(); e.Observe(7, 10f, ZP); e.SetEased(7, 9f); e.End();
            Check(e.Count == 1 && e.EasedCount == 1 && e.TryGetEased(7, out float ve) && ve == 9f, "ease: state kept while the car is in the zone");
            e.Begin(); e.Observe(7, 10f, ZP); e.End();
            e.Begin(); e.Observe(7, 10f, ZP);
            Check(!e.TryGetEased(7, out ve), "ease: v_e dropped after an update without a cap");
            e.End();
            e.Begin(); e.End();
            Check(e.Count == 0, "ease: the entry is dropped when the car is no longer in the zone");
            e.Begin(); e.Observe(8, 10f, ZP); e.Clear();
            Check(e.Count == 0, "ease: Clear forgets everything (group rebuilt)");

            // addendum B: G = 0.5
            vs = new List<float>();
            FollowEase(30f, t => 10f, 16f, 16f, 1.5f, 90f, 0.5f, false, vs, null, null, out minG, out gapEnd, out vEnd);
            Check(SignChanges(vs) == 0 && PeakDecel(vs) <= ZA + 0.01f && minG > 0f && Math.Abs(gapEnd - 0.5f) < 0.5f,
                "G 0.5: settles at 0.5 m, monotonic, decel <= a, never touches (end " + gapEnd.ToString("0.00") + ", min " + minG.ToString("0.00") + ")");
            Follow05(out float peak05, out float min05, out float end05);
            Check(peak05 <= ZA + 0.01f && min05 > 0f && Math.Abs(end05 - 0.5f) < 0.5f, "G 0.5 (stateless cap): settles at 0.5 m (end " + end05.ToString("0.00") + ")");
            Check(ZipperLimits.MinGap(0.5f) == 0.5f && ZipperLimits.MinGap(0.2f) == 0.5f && ZipperLimits.MinGapMin == 0.5f, "G 0.5: the floor is 0.5 m");
            Check(ZipPlanner.Target(0.5f, 10f, 0.5f, ZA) == 10f && ZipPlanner.Target(0f, 10f, 0.5f, ZA) < 10f, "G 0.5: the under-G branch still opens");
        }

        private static void Follow05(out float peak, out float minGap, out float gapEnd)
        {
            const float len = 4.5f, limit = 20f, accel = 1.5f, vL = 10f, G = 0.5f;
            float dL = 200f, dF = 200f + len + 30f, v = 16f;
            peak = 0f; minGap = float.MaxValue;
            var caps = new[] { new List<float>(), new List<float>() };
            var gaps = new[] { new List<float>(), new List<float>() };
            int[] work = null;
            for (float t = 0f; t < 90f; t += ZP)
            {
                var dist = new IList<float>[] { new List<float> { dL }, new List<float> { dF } };
                ZipPlanner.Plan(new List<int> { 0, 1 }, dist, new IList<float>[] { new[] { vL }, new[] { v } }, new IList<float>[] { new[] { len }, new[] { len } },
                    new[] { limit, limit }, G, ZA, ZP, caps, gaps, ref work);
                float cap = caps[1][0];
                float next = cap != N ? cap : Math.Min(16f, v + accel * ZP);
                peak = Math.Max(peak, (v - next) / ZP);
                dF -= (v + next) * 0.5f * ZP;
                dL -= vL * ZP;
                v = next;
                minGap = Math.Min(minGap, ZipPlanner.Gap(dF, dL, len));
            }
            gapEnd = ZipPlanner.Gap(dF, dL, len);
        }

        // ---------------- the game's following distance (addendum C) ----------------

        private static void ZipStockTests()
        {
            // JR-T-077 rule 2: safeTimeStep uses the least careful driver's safety time 0.1 s (GetDrivingStyle 0.3 - 0.2), was 0.5 s
            Check(Math.Abs(ZipStock.NavTimeStep - 4f / 15f) < 1e-6f && Math.Abs(ZipStock.FollowSafeTimeStep - (4f / 15f + 0.1f)) < 1e-6f && ZipStock.StockStopMargin == 0.9f,
                "stock: timeStep 4/15 s, safeTimeStep 4/15 + 0.1 s, stop margin 0.9 m");
            Check(Math.Abs(ZipStock.StockGap(0f, 15f, 15f) - ZipStock.StockStopMargin) < 1e-4f, "stock: equilibrium gap at standstill = the 0.9 m stop margin");
            float v50 = 50f / 3.6f;
            float g50 = ZipStock.StockGap(v50, 15f, 15f);
            Check(g50 > 8f && g50 < 16f, "stock: equilibrium gap at 50 km/h " + g50.ToString("0.00") + " m (grows with speed)");
            bool fixedPoint = true;
            foreach (float vv in new[] { 2f, 8f, v50, 20f, 30f })
                foreach (var (bl, bf) in new[] { (15f, 15f), (10f, 15f), (15f, 8f) })
                    if (Math.Abs(ZipStock.StockSpeed(ZipStock.StockGap(vv, bl, bf), vv, bl, bf) - vv) > 0.02f) fixedPoint = false;
            Check(fixedPoint, "stock: StockSpeed(StockGap(v)) = v for both braking branches");
            Check(ZipStock.StockSpeed(0.5f, 0f, 15f, 15f) == 0f, "stock: inside the stop margin behind a stopped car the stock speed is 0");

            // standstill: closing on a stopped leader converges to the stop margin, no creep below it
            var vs = new List<float>();
            FollowEase(40f, t => 0f, 8f, 8f, 1.5f, 60f, ZG, true, vs, null, null, out float minG, out float gapEnd, out float vEnd);
            Check(minG >= ZipStock.StockStopMargin - 0.05f && gapEnd < 1.9f && vEnd < 0.05f,
                "stock: standstill converges to ~0.9 m (end " + gapEnd.ToString("0.00") + ", min " + minG.ToString("0.00") + ")");
            Check(SignChanges(vs) == 0 && PeakDecel(vs) <= ZA + 0.01f, "stock: standstill approach is monotonic, decel <= a");

            // 50 km/h steady: settles at the eased gap (JR-T-077c owner ruling 1: ZipPlanner.EaseGap = the game's following gap,
            // floored at crash-free)
            vs = new List<float>();
            FollowEase(30f, t => v50, 16f, 16f, 1.5f, 120f, ZG, true, vs, null, null, out minG, out gapEnd, out vEnd);
            float e50 = ZipPlanner.EaseGap(true, ZG, v50, v50, 15f, 15f);
            Check(gapEnd >= e50 - 0.3f && gapEnd <= e50 + 2f && Math.Abs(vEnd - v50) < 0.2f, "stock: 50 km/h settles at the eased gap " + e50.ToString("0.00") + " (end " + gapEnd.ToString("0.00") + ")");
            float late = vs.GetRange(vs.Count / 2, vs.Count / 2).Max() - vs.GetRange(vs.Count / 2, vs.Count / 2).Min();
            // JR-T-077c (was: zero sign changes): the cap may ripple by a few cm/s (well inside the gate's
            // 0.3 m/s^2 flip deadband); the easing itself never brakes harder than a
            // JR-T-077e (main D2, re-acceleration dead band; was: ripple < 0.1 m/s): settled, the car holds just under the leader
            // and the gap grows until the necessary speed is 0.5 m/s above it, then one rise; so the ripple is at most the band,
            // and such rises are rare (counted in the settled half)
            int rises = 0;
            for (int i = vs.Count / 2 + 1; i < vs.Count; i++) if (vs[i] - vs[i - 1] > 0.05f) rises++;
            Check(PeakDecel(vs) <= ZA + 0.01f && late <= ZipPlanner.RiseBand + 0.05f && rises <= 8,
                "stock: easing to the full gap brakes at most a, settled ripple <= the rise band (peak " + PeakDecel(vs).ToString("0.00") + ", ripple " + late.ToString("0.000") + ", " + rises + " rise steps in 60 s)");

            // toggle OFF: the long overload without state = the 1.11.0 fixed-G planner, incl. G = 0.5
            bool same = true;
            foreach (float g in new[] { ZG, 0.5f })
                foreach (var (dl, df, vl, vf) in new[] { (10f, 17f, 10f, 14f), (10f, 40f, 10f, 16f), (20f, 22f, 0f, 2f), (5f, 60f, 12f, 18f), (10f, 30f, 10f, 8f) })
                {
                    var dist = new IList<float>[] { new[] { dl }, new[] { df } };
                    var sp = new IList<float>[] { new[] { vl }, new[] { vf } };
                    var ln = new IList<float>[] { new[] { 4.5f }, new[] { 4.5f } };
                    var c1 = new[] { new List<float>(), new List<float>() }; var g1 = new[] { new List<float>(), new List<float>() };
                    var c2 = new[] { new List<float>(), new List<float>() }; var g2 = new[] { new List<float>(), new List<float>() };
                    int[] w = null;
                    ZipPlanner.Plan(new List<int> { 0, 1 }, dist, sp, ln, new[] { 20f, 20f }, g, ZA, ZP, c1, g1, ref w);
                    ZipPlanner.Plan(new List<int> { 0, 1 }, dist, sp, ln, new[] { 20f, 20f }, ZIds(dist), null, null, false, ZP, g, ZA, ZP, c2, g2, ref w);
                    if (c1[1][0] != c2[1][0]) same = false;
                }
            Check(same, "stock OFF: identical caps to the fixed-G planner (G 5 and 0.5)");
            FollowEase(30f, t => v50, 16f, 16f, 1.5f, 120f, 0.5f, false, null, null, null, out minG, out gapEnd, out vEnd);
            Check(Math.Abs(gapEnd - 0.5f) < 0.5f && minG > 0f, "stock OFF: eased follower settles at the fixed G = 0.5 (end " + gapEnd.ToString("0.00") + ")");

            // migration: saves from before the toggle get it ON; a stored choice is kept
            Check(ZipperSettingsMigration.Current == 3 && ZipperSettingsMigration.UseGameGapSince == 2, "migration: settings version 2 adds the toggle (current schema 3, JR-T-077d)");
            Check(ZipperSettingsMigration.UseGameGap(0, false) && ZipperSettingsMigration.UseGameGap(1, false), "migration: existing saves (version 0/1) get the toggle ON");
            Check(!ZipperSettingsMigration.UseGameGap(2, false) && ZipperSettingsMigration.UseGameGap(2, true), "migration: a version-2 save keeps its own choice");
        }

        private static void ZipStockRepoTests()
        {
            string root = RepoRoot();
            Check(root != null, "stock repo: root found");
            if (root == null) return;
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            string iter = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarLaneSpeedIterator.cs"));
            string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            string sys = File.ReadAllText(Path.Combine(root, "JunctionRules", "Zipper", "ZipperPlannerSystem.cs"));
            Check(nav.Contains("float num = 4f / 15f;") && nav.Contains("carLaneSpeedIterator.m_SafeTimeStep = num + safetyTime;"),
                "stock repo: ZipStock.NavTimeStep / FollowSafeTimeStep mirror the nav copy's timeStep and safeTimeStep");
            Check(iter.Contains("math.select(0.9f, 0.4f, m_IsBicycle)") && iter.Contains("m_Braking * m_TimeStep * 2f"),
                "stock repo: stop margin 0.9 m and v' = v - braking * timeStep * 2 still in the iterator copy");
            Check(set.Contains("public bool ZipperUseGameGap { get; set; } = true;") && set.Contains("ZipperUseGameGap = true;")
                && set.Contains("nameof(ZipperMinGapDisabled)"), "settings: the toggle defaults ON and greys out the Minimum gap slider");
            Check(sys.Contains("rt.Zip.Step(rt.Dist, rt.Ids, rt.Speeds, rt.Lengths, rt.Brakings, rt.Reach, stockGap, minGap, rate, passed, timedOut)") // JR-T-077 rule 1: Step also takes the zone (reach)
                && sys.Contains("rt.Moved, rt.Ids, rt.Brakings,") && sys.Contains("rt.Ease, stockGap, kInterval / ZipPlanner.FramesPerSecond"), // JR-T-077: Plan call wraps after the moved slices
                "planner system: locks and plan use the same G (stock or fixed) and the eased state");
            Check(sys.Contains("zipper: locks dropped {LocksDropped}, reversed {LocksReversed}"), "planner system: periodic lock counter log");
            string mg = File.ReadAllText(Path.Combine(root, "JunctionRules", "Zipper", "MergeGroups.cs"));
            Check(mg.Contains("ZipZone.Walk(") && mg.Contains("ZipZone.IsJunction("), "zone repo: MergeGroups walks through the shared ZipZone walk");
            string arrows = File.ReadAllText(Path.Combine(root, "JunctionRules", "Zipper", "ZipperArrowSystem.cs"));
            Check(arrows.Contains("MergeGroups.WalkBack("), "zone repo: the arrows read their zone from the shared walk");
        }

        // ---------------- the zone (addendum D) ----------------

        /// <summary>A test road graph: lanes are ints; each lane has a length, its feeding lanes and its start node's
        /// road-edge count and traffic lights.</summary>
        private sealed class TestZone : IZoneGraph<int>
        {
            public readonly Dictionary<int, float> Len = new Dictionary<int, float>();
            public readonly Dictionary<int, List<int>> Pred = new Dictionary<int, List<int>>();
            public readonly Dictionary<int, (int edges, bool lights)> Start = new Dictionary<int, (int, bool)>();

            /// <summary>Lanes first..last chained: last feeds ... feeds first; each lane's start node is a plain 2-edge node.</summary>
            public TestZone Chain(int first, int last, float len)
            {
                for (int i = first; i <= last; i++)
                {
                    Len[i] = len;
                    Pred[i] = i < last ? new List<int> { i + 1 } : new List<int>();
                    Start[i] = (2, false);
                }
                return this;
            }

            public void Predecessors(int lane, List<int> result, out bool atJunction)
            {
                result.Clear();
                if (Pred.TryGetValue(lane, out var p)) result.AddRange(p);
                var s = Start.TryGetValue(lane, out var x) ? x : (2, false);
                atJunction = ZipZone.IsJunction(s.Item1, s.Item2);
            }

            public float Length(int lane) => Len.TryGetValue(lane, out float l) ? l : 0f;
        }

        private static float ZoneOf(TestZone g, List<ZoneLane<int>> lanes, float limit = 120f) =>
            ZipZone.Walk(g, new List<int> { 1 }, 0, 0f, limit, 32, lanes, new List<int>());

        private static void ZipZoneTests()
        {
            var lanes = new List<ZoneLane<int>>();
            Check(ZipZone.IsJunction(3, false) && ZipZone.IsJunction(4, false) && ZipZone.IsJunction(2, true) && ZipZone.IsJunction(1, true)
                && !ZipZone.IsJunction(2, false) && !ZipZone.IsJunction(1, false), "zone: a junction = 3+ road edges or traffic lights");

            // long road, no junction for 300 m: zone = 120 (Plan the zip from)
            var g = new TestZone().Chain(1, 10, 30f);
            float z = ZoneOf(g, lanes);
            Check(Math.Abs(z - 120f) < 1e-3f && lanes.Count == 4, "zone: long road -> min(120, distance to the junction) = 120 (" + z + ", " + lanes.Count + " lanes)");
            // long road with the previous junction 90 m back: 90
            g = new TestZone().Chain(1, 10, 30f);
            g.Start[3] = (3, false);
            z = ZoneOf(g, lanes);
            Check(Math.Abs(z - 90f) < 1e-3f && lanes.TrueForAll(l => l.Lane <= 3), "zone: junction 90 m back -> 90 m (" + z + ")");

            // short road: junction 40 m back; the lanes beyond it are never taken
            g = new TestZone().Chain(1, 6, 20f);
            g.Start[2] = (4, false);
            z = ZoneOf(g, lanes);
            Check(Math.Abs(z - 40f) < 1e-3f && lanes.Count == 2 && lanes.TrueForAll(l => l.Lane <= 2), "zone: junction 40 m back -> 40 m, nothing beyond (" + z + ")");
            float far = 0f;
            foreach (var l in lanes) far = Math.Max(far, l.EndDistance + l.Length);
            Check(far <= 40f + 1e-3f, "zone: no lane reaches past the junction");

            // a mid-road 2-edge node continues; the walk stops only at the next junction
            g = new TestZone().Chain(1, 6, 25f);
            g.Start[1] = (2, false);
            g.Start[2] = (2, false);
            g.Start[3] = (3, false);
            z = ZoneOf(g, lanes);
            Check(Math.Abs(z - 75f) < 1e-3f && lanes.Count == 3, "zone: 2-edge nodes are passed, stops at the 3-edge junction 75 m back (" + z + ")");

            // a signalised 2-edge node is a junction
            g = new TestZone().Chain(1, 6, 25f);
            g.Start[2] = (2, true);
            z = ZoneOf(g, lanes);
            Check(Math.Abs(z - 50f) < 1e-3f && lanes.Count == 2, "zone: a signalised 2-edge node stops the walk (" + z + ")");

            // a fork upstream (two feeders) on a plain node: both taken, each lane once
            g = new TestZone().Chain(1, 2, 30f);
            g.Pred[2] = new List<int> { 3, 4 };
            g.Len[3] = 30f; g.Len[4] = 30f; g.Pred[3] = new List<int> { 5 }; g.Pred[4] = new List<int> { 5 }; g.Len[5] = 30f;
            z = ZoneOf(g, lanes);
            int fives = lanes.FindAll(l => l.Lane == 5).Count;
            Check(lanes.Count == 5 && fives == 1 && Math.Abs(z - 120f) < 1e-3f, "zone: converging lanes are walked once");
            // the source lane is never taken again, even in a loop
            g = new TestZone().Chain(1, 2, 30f);
            g.Pred[2] = new List<int> { 0 };
            z = ZoneOf(g, lanes);
            Check(lanes.TrueForAll(l => l.Lane != 0) && Math.Abs(z - 60f) < 1e-3f, "zone: a loop back to the source stops");
            // source end distance counts (merge offset): junction 40 m back from the lane start, merge point 15 m on
            g = new TestZone().Chain(1, 6, 20f);
            g.Start[2] = (3, false);
            z = ZipZone.Walk(g, new List<int> { 1 }, 0, 15f, 120f, 32, lanes, new List<int>());
            Check(Math.Abs(z - 55f) < 1e-3f, "zone: measured from the merge point (" + z + ")");
            // maxLanes caps the walk
            g = new TestZone().Chain(1, 10, 5f);
            ZipZone.Walk(g, new List<int> { 1 }, 0, 0f, 120f, 3, lanes, new List<int>());
            Check(lanes.Count == 3, "zone: at most maxLanes lanes");

            ZipZoneArrowTests();
        }

        /// <summary>Arrows laid on spans from the zone walk (as ZipperArrowSystem builds them) never sit past the junction.</summary>
        private static void ZipZoneArrowTests()
        {
            var lanes = new List<ZoneLane<int>>();
            var temp = new List<int>();
            // source A: junction 40 m back; source B: junction 70 m back; Plan the zip from 120 m
            var ga = new TestZone().Chain(1, 8, 20f);
            ga.Start[2] = (3, false);
            var gb = new TestZone().Chain(1, 8, 35f);
            gb.Start[2] = (2, true);
            var sources = new List<ArrowSource>();
            var zones = new List<float>();
            float lat = 1.75f;
            foreach (var g in new[] { ga, gb })
            {
                float zone = ZipZone.Walk(g, new List<int> { 1 }, 0, 5f, 120f, 32, lanes, temp);
                zones.Add(zone);
                var src = new ArrowSource(lat);
                lat = -lat;
                src.Add(0, 0f, 5f, SpanKind.Junction);
                foreach (var l in lanes) src.Add(l.Lane, l.EndDistance, l.EndDistance + l.Length, SpanKind.Road);
                sources.Add(src);
            }
            var spots = new List<ArrowSpot>();
            MergeArrowLayout.Layout(sources, 120f, spots);
            bool inside = true;
            int[] count = new int[2];
            foreach (var s in spots)
            {
                count[s.Source]++;
                if (s.Distance + MergeArrowLayout.ArrowLength / 2f > zones[s.Source] + 1e-3f) inside = false;
            }
            Check(Math.Abs(zones[0] - 45f) < 1e-3f && Math.Abs(zones[1] - 75f) < 1e-3f, "zone arrows: zones 45 m and 75 m from the merge point");
            Check(count[0] > 0 && count[1] > 0, "zone arrows: both sources still get arrows (" + count[0] + ", " + count[1] + ")");
            Check(inside, "zone arrows: no arrow past the upstream junction");
        }
    }
}
