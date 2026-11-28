// JR-T-067 (1.10.0): Zipper merge as a Junction Rules module. Ported from the Zipper Merge mod's tests (record round
// trip and forward-compatible skip, lane matching and the tool toggle, zip order, turn steps; the priority-delta and
// LaneOverlap pair-state tests are gone with that code) plus the smooth zip planner (Zipper/Core/ZipPlanner.cs) and repo
// pins (JR never writes LaneOverlap; the S2-61/S2-62 driving-copy blocks; settings defaults).
using System;
using System.Collections.Generic;
using System.IO;
using JunctionRules.Zipper;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>Test stream: bytes and entities (ints) in one int sequence.</summary>
        private struct IntStream : IRecordReader<int>, IRecordWriter<int>
        {
            public int[] Data;
            public int Pos;
            public List<int> Out;
            public byte ReadByte() => checked((byte)Data[Pos++]);
            public int ReadEntity() => Data[Pos++];
            public void WriteByte(byte b) => Out.Add(b);
            public void WriteEntity(int e) => Out.Add(e);
        }

        private static void ZipperRecordTests()
        {
            // v2 round trip
            var rec = ZipperRecord.Link(2, 4, 1, 0, 0);
            var w = new IntStream { Out = new List<int>() };
            ZipperRecord.Write(ref w, rec, 1001, 2002);
            Check(w.Out.Count == 11 && w.Out[0] == 2 && w.Out[1] == 1001 && w.Out[2] == 6 && w.Out[9] == 1 && w.Out[10] == 2002, "record v2: layout");
            var r = new IntStream { Data = w.Out.ToArray() };
            ZipperRecord back = ZipperRecord.Read(ref r, out int target, out int source);
            Check(back.Version == 2 && back.HasSource && back.LaneIndex == 2 && back.Segment == 4 && back.SourceLaneIndex == 1
                && back.SourceSegment == 0 && target == 1001 && source == 2002 && r.Pos == 11, "record v2: round trip");
            Check(back.SameTarget(rec), "record v2: same target");
            // a single link (the only record into its target) round-trips on its own
            var lone = ZipperRecord.Link(0, 0, 3, 1, 0);
            var wl = new IntStream { Out = new List<int>() };
            ZipperRecord.Write(ref wl, lone, 7, 8);
            var rl = new IntStream { Data = wl.Out.ToArray() };
            ZipperRecord lb = ZipperRecord.Read(ref rl, out int lt, out int ls);
            Check(lb.HasSource && lb.SourceLaneIndex == 3 && lb.SourceSegment == 1 && lt == 7 && ls == 8 && rl.Pos == wl.Out.Count, "record: single link round trip");

            // v1 (0.1.0) element: version 1, target, length 3, lane, segment, flags; next element must stay untouched
            var v1 = new IntStream { Data = new[] { 1, 1182, 3, 2, 4, 0, 0xAB } };
            ZipperRecord old = ZipperRecord.Read(ref v1, out int t1, out int s1);
            Check(old.Version == 1 && !old.HasSource && old.LaneIndex == 2 && old.Segment == 4 && t1 == 1182 && s1 == 0 && v1.Pos == 6
                && v1.ReadByte() == 0xAB, "record v1: read as target only");
            // a v1 record written back is a v2 element without source (never migrated)
            var w1 = new IntStream { Out = new List<int>() };
            ZipperRecord.Write(ref w1, old, t1, 0);
            var r1 = new IntStream { Data = w1.Out.ToArray() };
            ZipperRecord old2 = ZipperRecord.Read(ref r1, out int t2, out int _);
            Check(old2.Version == 2 && !old2.HasSource && old2.LaneIndex == 2 && t2 == 1182 && r1.Pos == w1.Out.Count && w1.Out[w1.Out.Count - 1] == 0,
                "record v1: written back as v2 without source, no entity (never migrated)");

            // a newer build appended 2 payload bytes and 1 entity: skipped, next element intact
            var newer = new IntStream { Data = new[] { 3, 7, 8, 1, 0, 5, 1, 3, 4, 99, 98, 2, 70, 71, 0xCD } };
            ZipperRecord fwd = ZipperRecord.Read(ref newer, out int tf, out int sf);
            Check(fwd.HasSource && fwd.LaneIndex == 1 && fwd.Flags == 5 && fwd.SourceLaneIndex == 3 && fwd.SourceSegment == 4
                && tf == 7 && sf == 70 && newer.Pos == 14 && newer.ReadByte() == 0xCD, "record: longer payload and extra entity skipped");

            // v2 with has-source flag but no entity: treated as target only
            var odd = new IntStream { Data = new[] { 2, 9, 6, 1, 0, 0, 1, 2, 4, 0 } };
            ZipperRecord o = ZipperRecord.Read(ref odd, out int _, out int so);
            Check(!o.HasSource && so == 0 && odd.Pos == 10, "record: source flag without entity = target only");

            var shorter = new IntStream { Data = new[] { 1, 5, 1, 3, 0xCD } };
            ZipperRecord s = ZipperRecord.Read(ref shorter, out int _, out int _);
            Check(s.LaneIndex == 3 && s.Segment == 0 && shorter.Pos == 4, "record: shorter payload ok");
        }

        private static void ZipperConnectionTests()
        {
            const ulong A = 0x10, B = 0x20, C = 0x30, T = 0x99, U = 0x77;
            var lanes = new List<LaneLink> { new LaneLink(A, T), new LaneLink(B, T), new LaneLink(C, U), new LaneLink(A, U) };
            var idx = new int[3];

            // full match
            int m = ConnectionLogic.Match(lanes, new List<ulong> { A, B }, T, idx);
            Check(m == 2 && idx[0] == 0 && idx[1] == 1 && ConnectionLogic.IsActive(true, m), "match: both sources");
            Check(ConnectionLogic.StateOf(true, true) == SourceState.Active, "match: active state");

            // partial: C does not feed T; A and B still do -> active on A, B, C broken
            m = ConnectionLogic.Match(lanes, new List<ulong> { A, B, C }, T, idx);
            bool act = ConnectionLogic.IsActive(true, m);
            Check(m == 2 && act && idx[2] == -1 && ConnectionLogic.StateOf(idx[2] >= 0, act) == SourceState.Broken
                && ConnectionLogic.StateOf(idx[0] >= 0, act) == SourceState.Active, "partial: active on the 2 matching, 1 broken");

            // partial below 2: only A feeds U from {A, B} -> inactive, A drawn inactive, B broken
            m = ConnectionLogic.Match(lanes, new List<ulong> { A, B }, U, idx);
            act = ConnectionLogic.IsActive(true, m);
            Check(m == 1 && !act && ConnectionLogic.StateOf(idx[0] >= 0, act) == SourceState.Inactive
                && ConnectionLogic.StateOf(idx[1] >= 0, act) == SourceState.Broken, "partial: 1 match -> inactive, kept");

            // lane connection removed / road changed: nothing matches
            m = ConnectionLogic.Match(new List<LaneLink>(), new List<ulong> { A, B }, T, idx);
            Check(m == 0 && !ConnectionLogic.IsActive(true, m), "broken: no lanes");
            // target edge gone: inactive even with matches
            Check(!ConnectionLogic.IsActive(false, 2), "broken: target gone");

            // tool: create / extend / remove
            // tool toggle (Traffic-style): add when absent, remove when saved; a single link is allowed
            Check(ConnectionLogic.Toggle(new List<ulong>(), A) == LinkToggle.Add, "toggle: first link adds");
            Check(ConnectionLogic.Toggle(new List<ulong> { A }, A) == LinkToggle.Remove, "toggle: same link removes");
            Check(ConnectionLogic.Toggle(new List<ulong> { A }, B) == LinkToggle.Add, "toggle: second source adds");
            Check(!ConnectionLogic.ActiveAfter(true, 0, true, LinkToggle.Add), "toggle: one link alone is not a zipper");
            Check(ConnectionLogic.ActiveAfter(true, 1, true, LinkToggle.Add), "toggle: second matched link makes the zipper");
            Check(!ConnectionLogic.ActiveAfter(true, 1, false, LinkToggle.Add), "toggle: unmatched second link does not");
            Check(!ConnectionLogic.ActiveAfter(true, 2, true, LinkToggle.Remove), "toggle: removing one of 2 ends the zipper");
            Check(ConnectionLogic.ActiveAfter(true, 3, true, LinkToggle.Remove), "toggle: removing one of 3 keeps it");
            Check(ConnectionLogic.ActiveAfter(true, 2, false, LinkToggle.Remove), "toggle: removing a broken link keeps it");
            Check(!ConnectionLogic.ActiveAfter(false, 1, true, LinkToggle.Add), "toggle: target gone -> never active");
            int[] one = new int[1];
            int m1 = ConnectionLogic.Match(lanes, new[] { A }, T, one);
            Check(m1 == 1 && !ConnectionLogic.IsActive(true, m1) && ConnectionLogic.StateOf(true, false) == SourceState.Inactive,
                "single link: kept, inactive (needs a second lane)");
        }

        private const float N = TurnLogic.None;

        private static string Order(int turn, int prev, bool[] served, params float[][] etas)
        {
            var lists = new IList<float>[etas.Length];
            for (int i = 0; i < etas.Length; i++) lists[i] = etas[i];
            var order = new List<int>();
            TurnLogic.ZipOrder(turn, prev, served, lists, order, 8);
            return string.Concat(order.ConvertAll(k => ((char)('A' + k)).ToString()));
        }

        private static void ZipperOrderTests()
        {
            bool[] s2 = new bool[2], s3 = new bool[3];
            // 2 lanes: strict alternation; the first car to arrive goes first
            Check(Order(-1, -1, s2, new[] { 1f, 2f, 3f }, new[] { 1.5f }) == "ABAA", "zip: alternate, then the other lane just flows");
            Check(Order(-1, -1, s2, new[] { 5f }, new[] { 1f }) == "BA", "zip: arrival decides who starts");
            Check(Order(-1, -1, s2, new[] { 1f, 1.2f, 1.4f }, new[] { 9f, 9.5f, 10f }) == "ABABAB", "zip: alternation beats arrival");
            Check(Order(-1, 0, s2, new[] { 1f }, new[] { 4f }) == "BA", "zip: the lane that went last does not go again");
            Check(Order(0, -1, s2, new[] { 9f }, new[] { 1f, 2f }) == "ABB", "zip: the locked turn stays first");
            // 3 lanes: round-robin in arrival order, never the same lane twice in a row
            Check(Order(-1, -1, s3, new[] { 1f, 4f }, new[] { 2f, 5f }, new[] { 3f, 6f }) == "ABCABC", "zip3: rounds in arrival order");
            Check(Order(-1, -1, s3, new[] { 1f, 1.1f }, new[] { 5f }, new[] { 6f }) == "ABCA", "zip3: each lane once per round");
            Check(Order(-1, -1, s3, new[] { 3f, 9f }, new[] { 2f, 3f }, new[] { 1f, 8f }) == "CBABCA", "zip3: second round by arrival, no repeat at the round edge");
            // empty lane: the other just flows
            Check(Order(-1, -1, s2, new[] { 1f, 2f }, new float[0]) == "AA", "zip: empty lane");
            Check(Order(-1, -1, s3, new[] { 1f, 2f }, new float[0], new[] { 1.5f }) == "ACA", "zip3: empty middle lane skipped");
            Check(Order(-1, -1, s2, new float[0], new float[0]) == "", "zip: nobody");
            // served lanes of the current round wait for the next round
            Check(Order(-1, 0, new[] { true, false, false }, new[] { 1f }, new[] { 3f }, new[] { 2f }) == "CBA", "zip3: mid-round state respected");

            Check(TurnLogic.Eta(100f, 20f) == 5f && TurnLogic.Eta(10f, 0f) == 10f / TurnLogic.MinSpeed && TurnLogic.Eta(-1f, 5f) == 0f, "eta: distance / max(speed, floor)");
        }

        private static void ZipperStepTests()
        {
            var z = new ZipState();
            z.Reset(2);
            Check(z.Step(new[] { 3f, 1f }, false, false) == TurnReason.Planned && z.Turn == 1, "step: first arrival gets the turn");
            Check(z.Step(new[] { 0.5f, 1f }, false, false) == TurnReason.None && z.Turn == 1, "step: turn stays until a pass");
            Check(z.Step(new[] { 0.5f, 2f }, true, false) == TurnReason.Passed && z.Turn == 0, "step: pass hands on");
            Check(z.Step(new[] { 0.5f, 2f }, true, false) == TurnReason.Passed && z.Turn == 1, "step: and back");
            Check(z.Step(new[] { 0.5f, N }, false, false) == TurnReason.TurnLaneEmpty && z.Turn == 0, "step: empty turn lane");
            Check(z.Step(new[] { 0.5f, N }, true, false) == TurnReason.Passed && z.Turn == 0, "step: lone lane keeps the turn");
            Check(z.Step(new[] { 0.5f, N }, false, true) == TurnReason.None && z.Turn == 0, "step: no timeout without a waiting lane");
            Check(z.Step(new[] { 0.5f, 4f }, false, true) == TurnReason.Timeout && z.Turn == 1, "step: timeout hands on");
            Check(z.Step(new[] { N, N }, false, false) == TurnReason.None && z.Turn == -1 && z.Prev == -1, "step: idle resets");
            Check(z.Step(new[] { 2f, 1f }, false, false) == TurnReason.Planned && z.Turn == 1, "step: after idle, arrival leads again");
            var z3 = new ZipState();
            Check(z3.Step(new[] { 1f, 2f, 3f }, false, false) == TurnReason.Planned && z3.Turn == 0, "step3: auto reset to size");
            z3.Step(new[] { 1f, 2f, 3f }, true, false);
            Check(z3.Turn == 1, "step3: B");
            z3.Step(new[] { 1f, 2f, 3f }, true, false);
            Check(z3.Turn == 2, "step3: C");
            z3.Step(new[] { 1f, 2f, 3f }, true, false);
            Check(z3.Turn == 0, "step3: new round A");
        }

        private static void ZipperRankTests()
        {
            var order = new List<int> { 1, 0, 1, 2 };
            var rank = new int[4];
            TurnLogic.Ranks(order, rank);
            Check(rank[1] == 0 && rank[0] == 1 && rank[2] == 3 && rank[3] == int.MaxValue, "rank: first slot per lane");
        }

        /// <summary>Runs the planner on per-lane car lists (distance, speed), zip order from TurnLogic, limit 20 m/s.</summary>
        private static List<float>[] ZPlan(float gap, float period, out List<int> order, int turn, params (float d, float v)[][] lanes)
        {
            int n = lanes.Length;
            var dist = new IList<float>[n]; var speed = new IList<float>[n]; var etas = new IList<float>[n];
            var caps = new List<float>[n]; var limit = new float[n];
            for (int i = 0; i < n; i++)
            {
                var d = new List<float>(); var v = new List<float>(); var e = new List<float>();
                foreach (var c in lanes[i]) { d.Add(c.d); v.Add(c.v); e.Add(TurnLogic.Eta(c.d, c.v)); }
                dist[i] = d; speed[i] = v; etas[i] = e; caps[i] = new List<float>(); limit[i] = 20f;
            }
            order = new List<int>();
            TurnLogic.ZipOrder(turn, -1, new bool[n], etas, order, 8);
            int[] work = null;
            ZipPlanner.Plan(order, dist, speed, limit, gap, period, caps, ref work);
            return caps;
        }

        private static bool Near(float a, float b) => Math.Abs(a - b) < 0.01f;

        private static void ZipPlannerTests()
        {
            const float N2 = TurnLogic.None;
            const float P = ZipPlanner.NavEvalPeriod;   // the decel period in the game: a car's speed is re-evaluated every 16 frames
            // lone car (the other source empty): never capped
            var c = ZPlan(1.6f, P, out var o, -1, new[] { (100f, 10f) }, new (float, float)[0]);
            Check(c[0][0] == N2 && c[1].Count == 0, "planner: lone car, no cap");
            // a lone lane with several cars: stock following, no cap
            c = ZPlan(1.6f, 10f, out o, -1, new[] { (20f, 10f), (30f, 10f), (40f, 10f) }, new (float, float)[0]);
            Check(c[0][0] == N2 && c[0][1] == N2 && c[0][2] == N2, "planner: one lane only, no cap for anyone");
            // two equal cars: A goes first (tie -> lowest index) and is never capped; B gets slot 10 + 1.6 s
            c = ZPlan(1.6f, 10f, out o, -1, new[] { (100f, 10f) }, new[] { (100f, 10f) });
            Check(o.Count == 2 && o[0] == 0 && c[0][0] == N2 && Near(c[1][0], 100f / 11.6f), "planner: two equal, second capped to d / (slot + gap)");
            // ... with the real period the cap only eases off 1.2 m/s^2
            c = ZPlan(1.6f, P, out o, -1, new[] { (100f, 10f) }, new[] { (100f, 10f) });
            Check(c[0][0] == N2 && Near(c[1][0], 10f - 1.2f * P), "planner: the cap drops at most 1.2 m/s^2 below the speed");
            // the gap setting changes the slot
            c = ZPlan(3f, 10f, out o, -1, new[] { (100f, 10f) }, new[] { (100f, 10f) });
            Check(Near(c[1][0], 100f / 13f), "planner: gap 3 s");
            // a car whose turn it is never slows, even when it arrives later than the other lane's car
            c = ZPlan(1.6f, 10f, out o, 1, new[] { (20f, 10f) }, new[] { (100f, 10f) });
            Check(o[0] == 1 && c[1][0] == N2 && Near(c[0][0], 20f / 11.6f < ZipPlanner.Floor ? ZipPlanner.Floor : 20f / 11.6f), "planner: my-turn front car never capped; the other waits for its slot");
            // a few cars: A0 5 s, B0 6 s -> slot 6.6 (capped), A1 10 s -> on time (no cap)
            c = ZPlan(1.6f, 10f, out o, -1, new[] { (50f, 10f), (100f, 10f) }, new[] { (60f, 10f) });
            Check(o.Count == 3 && o[0] == 0 && o[1] == 1 && o[2] == 0, "planner: few cars zip order A B A");
            Check(c[0][0] == N2 && Near(c[1][0], 60f / 6.6f) && c[0][1] == N2, "planner: few cars, only the late one capped; on-time cars free");
            // same-lane follower after a capped car keeps stock following (slot not pushed by the gap)
            c = ZPlan(1.6f, 10f, out o, -1, new[] { (50f, 10f) }, new[] { (55f, 10f), (70f, 10f) });
            Check(o[0] == 0 && o[1] == 1 && o[2] == 1 && Near(c[1][0], 55f / 6.6f) && c[1][1] == N2, "planner: same-lane follower uncapped when on time");
            // low-speed queue: floor 2 m/s, so a queued car is never planned to a stop
            c = ZPlan(1.6f, 10f, out o, -1, new[] { (5f, 1f) }, new[] { (6f, 1f) });
            Check(c[0][0] == N2 && c[1][0] == ZipPlanner.Floor, "planner: low-speed queue capped at the 2 m/s floor");
            // never above the limit: a cap at or over 20 m/s is no cap
            Check(ZipPlanner.Cap(100f, 4f, 25f, 20f, 1f) == N2 && Near(ZipPlanner.Cap(100f, 10f, 12f, 20f, 1f), 10.8f), "planner: no cap at or above the limit; drop limited");
            // 3 lanes: slots 1, 2.6, 4.2
            c = ZPlan(1.6f, 10f, out o, -1, new[] { (10f, 10f) }, new[] { (20f, 10f) }, new[] { (30f, 10f) });
            Check(o.Count == 3 && c[0][0] == N2 && Near(c[1][0], 20f / 2.6f) && Near(c[2][0], 30f / 4.2f), "planner: 3 lanes round robin, each later slot capped");
            // a car rerouting away: its lane runs empty, the other car is no longer capped
            c = ZPlan(1.6f, 10f, out o, -1, new (float, float)[0], new[] { (100f, 10f) });
            Check(c[1][0] == N2, "planner: car rerouted away -> the remaining car relaxes");
            // and a capped car whose rival reroutes mid-queue: the next plan frees it
            c = ZPlan(1.6f, 10f, out o, -1, new[] { (50f, 10f) }, new[] { (55f, 10f) });
            bool wasCapped = c[1][0] != N2;
            c = ZPlan(1.6f, 10f, out o, -1, new (float, float)[0], new[] { (50f, 10f) });
            Check(wasCapped && c[1][0] == N2, "planner: rival leaves -> cap lifted at the next plan");
            // order with an out-of-range lane index or more slots than cars is ignored safely
            var caps = new[] { new List<float>(), new List<float>() };
            int[] work = new int[2];
            int[] work0 = work;
            int capped = ZipPlanner.Plan(new List<int> { 0, 1, 5, 1 }, new IList<float>[] { new[] { 10f }, new[] { 10f } },
                new IList<float>[] { new[] { 10f }, new[] { 10f } }, new[] { 20f, 20f }, 1.6f, 10f, caps, ref work);
            Check(capped == 1 && caps[1].Count == 1, "planner: bad slots ignored");
            // JR-T-067f (F3): the per-group scratch array is reused (no allocation per plan) and cleared between plans
            capped = ZipPlanner.Plan(new List<int> { 0, 1 }, new IList<float>[] { new[] { 10f }, new[] { 10f } },
                new IList<float>[] { new[] { 10f }, new[] { 10f } }, new[] { 20f, 20f }, 1.6f, 10f, caps, ref work);
            Check(ReferenceEquals(work, work0) && capped == 1 && caps[1][0] != N2, "planner: scratch array reused across plans, cleared each time");
            int[] small = new int[1];
            ZipPlanner.Plan(new List<int> { 0, 1 }, new IList<float>[] { new[] { 10f }, new[] { 10f } },
                new IList<float>[] { new[] { 10f }, new[] { 10f } }, new[] { 20f, 20f }, 1.6f, 10f, caps, ref small);
            Check(small.Length >= 2, "planner: a too-short scratch array is grown once");
            ZipDecelTests();
        }

        /// <summary>JR-T-067f (review F1): the cap's decel period is the car's navigation evaluation period (16 frames), so
        /// the real slow-down per second is about MaxDecel = 1.2 m/s^2, not a quarter of it.</summary>
        private static void ZipDecelTests()
        {
            const float N2 = TurnLogic.None;
            Check(ZipPlanner.NavEvalFrames == 16 && Near(ZipPlanner.NavEvalPeriod, 16f / 60f), "decel: period pinned to 16 frames = 0.267 s (the car's navigation evaluation interval)");
            // one evaluation: a 15 m/s car with a far later slot is capped MaxDecel * 16/60 below its speed
            float cap1 = ZipPlanner.Cap(200f, 60f, 15f, 20f, ZipPlanner.NavEvalPeriod);
            Check(cap1 != N2 && Near(cap1, 15f - 1.2f * 16f / 60f), "decel: one evaluation drops the cap 0.32 m/s");
            Check(Near((15f - cap1) / ZipPlanner.NavEvalPeriod, 1.2f), "decel: per-evaluation drop / evaluation period = 1.2 m/s^2");
            // repeated evaluations: the car holds each cap for one evaluation period; measured per-second rate ~1.2 m/s^2
            float v = 15f, t = 0f, d = 200f, slot = 60f;
            for (int e = 0; e < 15; e++)
            {
                float cap = ZipPlanner.Cap(d, slot, v, 20f, ZipPlanner.NavEvalPeriod);
                if (cap == N2) break;
                float dt = ZipPlanner.NavEvalPeriod;
                d -= (v + cap) * 0.5f * dt;
                slot -= dt;
                v = cap;
                t += dt;
            }
            float rate = (15f - v) / t;
            Check(t > 3.9f && rate > 1.15f && rate < 1.25f, "decel: over 15 evaluations (4 s) the real slow-down is ~1.2 m/s^2 (got " + rate.ToString("0.00") + ")");
            // the old planner-interval period (4 frames) would give only ~0.3 m/s^2: guard against it coming back
            float old = (15f - ZipPlanner.Cap(200f, 60f, 15f, 20f, 4f / 60f)) / ZipPlanner.NavEvalPeriod;
            Check(old < 0.35f, "decel: a 4-frame period would ease off only ~0.3 m/s^2 per second (the bug the pin guards)");
        }

        private static void ZipPriorityTests()
        {
            // the zipper swaps the stock merge delta (num9) for its own: my turn -1, yield +1 (0 when asking for space)
            Check(ZipPriority.Delta(ZipPriority.KindMyTurn, false) == -1 && ZipPriority.Delta(ZipPriority.KindMyTurn, true) == -1, "priority: my turn delta -1");
            Check(ZipPriority.Delta(ZipPriority.KindYield, false) == 1 && ZipPriority.Delta(ZipPriority.KindYield, true) == 0, "priority: yield +1, 0 when the car asks for space");
            Check(ZipPriority.Delta(ZipPriority.KindNone, false) == 0, "priority: none = 0");
            // stock: num6 = p - num9 (num9 = +1: I yield). Zipper my turn: p - (-1)
            int p = 3;
            Check(ZipPriority.Adjust(p - 1, ZipPriority.KindMyTurn, 0, 1, false) == p + 1, "priority: my turn replaces stock +1 by -1");
            Check(ZipPriority.Adjust(p + 1, ZipPriority.KindYield, 0, -1, false) == p - 1, "priority: yield replaces stock -1 by +1");
            Check(ZipPriority.Adjust(p, ZipPriority.KindYield, 0, 0, true) == p, "priority: yield while asking for space leaves 0");
            Check(ZipPriority.Adjust(p - 1, ZipPriority.KindMyTurn, 2, 1, false) == p - 1, "priority: a signal override (num8 != 0) wins, num6 unchanged");
            Check(ZipPriority.Adjust(p - 1, ZipPriority.KindNone, 0, 1, false) == p - 1, "priority: no verdict leaves num6 unchanged");
            Check(ZipPriority.Adjust(p - 1, 7, 0, 1, false) == p - 1, "priority: unknown kind leaves num6 unchanged");
            // JR-T-067f (F2): the stock ease-off branch reads the zipper delta for linked lanes, the stock one otherwise
            Check(ZipPriority.EaseDelta(ZipPriority.KindMyTurn, 0, 1, false) == -1, "ease: my turn never eased (stock +1 -> -1)");
            Check(ZipPriority.EaseDelta(ZipPriority.KindYield, 0, -1, false) == 1, "ease: yielding car eased (stock -1 -> +1)");
            Check(ZipPriority.EaseDelta(ZipPriority.KindYield, 0, 1, true) == 0, "ease: yield while asking for space reads 0 (as the main path)");
            Check(ZipPriority.EaseDelta(ZipPriority.KindMyTurn, -1, 1, false) == 1 && ZipPriority.EaseDelta(ZipPriority.KindNone, 0, 1, false) == 1 && ZipPriority.EaseDelta(7, 0, -1, false) == -1, "ease: signal override / no verdict / unknown kind keep the stock delta");
            // limits
            Check(ZipperLimits.PlanFrom(10f) == ZipperLimits.PlanFromMin && ZipperLimits.PlanFrom(999f) == ZipperLimits.PlanFromMax && ZipperLimits.PlanFrom(float.NaN) == ZipperLimits.PlanFromDefault, "limits: plan from clamped, NaN = default");
            Check(ZipperLimits.Gap(0.2f) == ZipperLimits.GapMin && ZipperLimits.Gap(9f) == ZipperLimits.GapMax && ZipperLimits.Gap(float.PositiveInfinity) == ZipperLimits.GapDefault, "limits: gap clamped, infinity = default");
            Check(ZipperLimits.Timeout(0f) == ZipperLimits.TimeoutMin && ZipperLimits.Timeout(99f) == ZipperLimits.TimeoutMax && ZipperLimits.Timeout(12f) == 12f, "limits: timeout clamped, inside kept");
            Check(ZipperLimits.PlanFromDefault == 120f && ZipperLimits.GapDefault == 1.6f && ZipperLimits.TimeoutDefault == 8f, "limits: defaults 120 m, 1.6 s, 8 s");
        }

        private static void ZipperRepoTests()
        {
            string root = RepoRoot();
            string zdir = Path.Combine(root, "JunctionRules", "Zipper");
            Check(Directory.Exists(zdir), "repo: JunctionRules/Zipper exists");
            if (!Directory.Exists(zdir)) return;
            var all = new List<string>(Directory.GetFiles(zdir, "*.cs", SearchOption.AllDirectories));
            bool laneOverlapWrite = false, legacy = false;
            foreach (string f in all)
            {
                string t = File.ReadAllText(f);
                // code lines only (comments may name what the module no longer does)
                var code = new System.Text.StringBuilder();
                foreach (string line in t.Split('\n'))
                {
                    string l = line.TrimStart();
                    if (l.StartsWith("//")) continue;
                    code.AppendLine(line);
                }
                string c = code.ToString();
                // reads are fine (merge geometry); any write path or a non-read-only buffer is not
                if (c.Contains("m_PriorityDelta") || c.Contains("ComponentLookup<LaneOverlap>") || c.Contains("BufferLookup<LaneOverlap>") || System.Text.RegularExpressions.Regex.IsMatch(c, @"GetBuffer<LaneOverlap>\([^,()]*\)") || c.Contains("Game.Net.LaneOverlap")) laneOverlapWrite = true;
                if (c.Contains("PairState") || c.Contains("EaseOff") || c.Contains("Mod.Active")) legacy = true;
            }
            Check(!laneOverlapWrite, "repo: the zipper never writes LaneOverlap / m_PriorityDelta (reads only; turns go through S2-61)");
            Check(!legacy, "repo: no ZipperMerge 0.4 pair state / ease-off / own Mod.Active left");
            foreach (string f in Directory.GetFiles(Path.Combine(zdir, "Core"), "*.cs"))
            {
                string t = File.ReadAllText(f);
                Check(!System.Text.RegularExpressions.Regex.IsMatch(t, @"^\s*using\s+(Unity|UnityEngine|Game|Colossal)\b", System.Text.RegularExpressions.RegexOptions.Multiline), "repo: Zipper/Core/" + Path.GetFileName(f) + " is game-independent");
            }
            string iter = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarLaneSpeedIterator.cs"));
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            int Count(string t, string id) => System.Text.RegularExpressions.Regex.Matches(t, @"// JR-STAGE2 BEGIN " + id + @"\b").Count;
            Check(Count(iter, "S2-61") == 2 && iter.Contains("m_Zip.Priority(lane, m_Lane, num6, num8, num9, requestSpace)"), "repo: S2-61 (2 blocks) swaps the merge delta in CheckOverlappingLanes");
            int s61 = iter.LastIndexOf("// JR-STAGE2 BEGIN S2-61", StringComparison.Ordinal);
            int ease = iter.IndexOf("laneOverlap.m_PriorityDelta = (sbyte)m_Zip.EaseDelta(lane, m_Lane, num8, laneOverlap.m_PriorityDelta, requestSpace);", StringComparison.Ordinal);
            int easeEnd = s61 >= 0 ? iter.IndexOf("// JR-STAGE2 END", s61, StringComparison.Ordinal) : -1;
            int stockEase = iter.IndexOf("else if (math.select(math.select(laneOverlap.m_PriorityDelta, yieldOverride, num8 != 0), 1, (laneOverlap.m_Flags & OverlapFlags.Slow) != 0) > 0)", StringComparison.Ordinal);
            Check(ease > s61 && ease < easeEnd && stockEase > easeEnd, "repo: S2-61 hands the zipper delta to the stock ease-off branch via the local laneOverlap copy (JR-T-067f F2)");
            Check(System.Text.RegularExpressions.Regex.IsMatch(iter, @"LaneOverlap laneOverlap = bufferData\[i\];"), "repo: the iterator's laneOverlap is a local copy (the ease delta never reaches the buffer)");
            Check(iter.IndexOf("// JR-STAGE2 BEGIN S2-13", StringComparison.Ordinal) >= 0 && iter.LastIndexOf("m_Zip.Priority(", StringComparison.Ordinal) > iter.IndexOf("// JR-STAGE2 BEGIN S2-13", StringComparison.Ordinal), "repo: S2-61 runs after S2-13");
            Check(Count(nav, "S2-62") == 4 && nav.Contains("JunctionRules.Zipper.ZipperBridge.Readers = JobHandle.CombineDependencies(JunctionRules.Zipper.ZipperBridge.Readers, jobHandle)"), "repo: S2-62 (4 blocks) hands the verdicts in and registers the job as reader");
            Check(System.Text.RegularExpressions.Regex.IsMatch(nav, @"\[ReadOnly\]\s*public NativeParallelHashMap<Entity, JunctionRules\.Zipper\.ZipVerdict> m_JRZipVerdicts") && System.Text.RegularExpressions.Regex.IsMatch(nav, @"\[ReadOnly\]\s*public NativeParallelHashSet<JunctionRules\.Zipper\.LanePair> m_JRZipPairs"), "repo: the navigation job reads the verdicts [ReadOnly]");
            string rules = File.ReadAllText(Path.Combine(root, "tools", "vanilla_rules.json"));
            string dev = File.ReadAllText(Path.Combine(root, "DEVIATIONS.md"));
            Check(rules.Contains("\"S2-61\"") && rules.Contains("\"S2-62\"") && dev.Contains("S2-61") && dev.Contains("S2-62"), "repo: S2-61/S2-62 declared in vanilla_rules.json and DEVIATIONS.md");
            string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            Check(set.Contains("ZipperOn = false;") && !System.Text.RegularExpressions.Regex.IsMatch(set, @"bool ZipperOn \{ get; set; \} = true"), "repo: Zipper merge off by default");
            Check(set.Contains("BindingKeyboard.M, kToggleZipperToolAction, ctrl: true"), "repo: zipper tool shortcut Ctrl+M");
            Check(set.Contains("ZipperPlanFromMetres = ZipperLimits.PlanFromDefault;") && set.Contains("ZipperGapSeconds = ZipperLimits.GapDefault;") && set.Contains("ZipperTurnTimeoutSeconds = ZipperLimits.TimeoutDefault;"), "repo: zipper SetDefaults use ZipperLimits");
            string mod = File.ReadAllText(Path.Combine(root, "JunctionRules", "Mod.cs"));
            int reg = mod.IndexOf("Zipper.ZipperRegistration.Register(updateSystem)", StringComparison.Ordinal);
            Check(reg > 0 && mod.LastIndexOf("if (Gate.CopyAllowed)", reg, StringComparison.Ordinal) > mod.LastIndexOf("Boxes.BoxRegistration.Register", reg, StringComparison.Ordinal), "repo: the zipper is registered only when the gate allows the copy");
            string planner = File.ReadAllText(Path.Combine(zdir, "ZipperPlannerSystem.cs"));
            Check(planner.Contains("gap, ZipPlanner.NavEvalPeriod, rt.Caps, ref rt.PlanWork)") && !planner.Contains("kInterval / 60f"), "repo: Publish plans with the navigation evaluation period and the group's reusable scratch (JR-T-067f F1, F3)");
            Check(nav.Contains("frameIndex % " + ZipPlanner.NavEvalFrames + ";"), "repo: the navigation copy evaluates each car every NavEvalFrames frames");
            string zp = File.ReadAllText(Path.Combine(zdir, "Core", "ZipPlanner.cs"));
            Check(System.Text.RegularExpressions.Regex.Matches(zp, @"new int\[").Count == 1 && zp.Contains("if (work == null || work.Length < n) work = new int[n];"), "repo: ZipPlanner.Plan allocates only when the caller's scratch is too short");
            Check(planner.Contains("ZipperOptions.CopyDrives") && planner.Contains("ZipperBridge.BeginWrite()") && planner.Contains("ZipperBridge.Release()"), "repo: the planner acts only while the copy drives, completes readers before writing, frees on destroy");
            string mjs = File.ReadAllText(Path.Combine(root, "JunctionRules", "UI", "JunctionRules.mjs"));
            Check(mjs.Contains("\"toggleZipperTool\"") && mjs.Contains("\"zipperToolActive\"") && mjs.Contains("append(\"GameTopLeft\", ZipperButton)"), "repo: zipper toolbar button bound to the UI system");
        }
    }
}
