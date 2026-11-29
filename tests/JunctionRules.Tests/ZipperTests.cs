// JR-T-067 (1.10.0): Zipper merge as a Junction Rules module. Ported from the Zipper Merge mod's tests (record round
// trip and forward-compatible skip, lane matching and the tool toggle, zip order, turn steps; the priority-delta and
// LaneOverlap pair-state tests are gone with that code) plus the smooth zip planner (Zipper/Core/ZipPlanner.cs) and repo
// pins (JR never writes LaneOverlap; the S2-61/S2-62 driving-copy blocks; settings defaults).
// JR-T-068 (1.10.1): merge order by distance with the no-overtaking lock, ties alternating / round-robin, gap-based
// easing to the minimum gap at the easing rate (tests 1-10 of the brief), the new limits and the settings migration.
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
            // v3 round trip (JR-T-084: + look-up distance and arrow interval, decimetres, low byte first)
            var rec = ZipperRecord.Link(2, 4, 1, 0, 0, 2000, 250);
            var w = new IntStream { Out = new List<int>() };
            ZipperRecord.Write(ref w, rec, 1001, 2002);
            Check(w.Out.Count == 15 && w.Out[0] == 3 && w.Out[1] == 1001 && w.Out[2] == 10 && w.Out[9] == (2000 & 0xFF) && w.Out[10] == (2000 >> 8)
                && w.Out[11] == 250 && w.Out[12] == 0 && w.Out[13] == 1 && w.Out[14] == 2002, "record v3: layout");
            var r = new IntStream { Data = w.Out.ToArray() };
            ZipperRecord back = ZipperRecord.Read(ref r, out int target, out int source);
            Check(back.Version == 3 && back.HasSource && back.LaneIndex == 2 && back.Segment == 4 && back.SourceLaneIndex == 1
                && back.SourceSegment == 0 && target == 1001 && source == 2002 && r.Pos == 15, "record v3: round trip");
            Check(back.LookAheadDm == 2000 && back.ArrowIntervalDm == 250, "record v3: look-up distance and arrow interval round trip");
            Check(back.SameTarget(rec), "record v3: same target");
            // the largest values (250 m = 2500 dm, 100 m = 1000 dm) need the high byte
            var big = ZipperRecord.Link(0, 0, 1, 0, 0, 2500, 1000);
            var wb = new IntStream { Out = new List<int>() };
            ZipperRecord.Write(ref wb, big, 1, 2);
            var rb = new IntStream { Data = wb.Out.ToArray() };
            ZipperRecord bb = ZipperRecord.Read(ref rb, out int _, out int _);
            Check(bb.LookAheadDm == 2500 && bb.ArrowIntervalDm == 1000 && rb.Pos == wb.Out.Count, "record v3: 250 m / 100 m round trip");

            // a v2 element (1.10.0-1.11.4 save): fields not set (0), next element intact
            var v2 = new IntStream { Data = new[] { 2, 1001, 6, 2, 4, 0, 1, 1, 0, 1, 2002, 0xAB } };
            ZipperRecord old2v = ZipperRecord.Read(ref v2, out int t2v, out int s2v);
            Check(old2v.Version == 2 && old2v.HasSource && old2v.LaneIndex == 2 && old2v.SourceLaneIndex == 1 && t2v == 1001 && s2v == 2002
                && old2v.LookAheadDm == 0 && old2v.ArrowIntervalDm == 0 && v2.Pos == 11 && v2.ReadByte() == 0xAB, "record v2: read with look-up distance and arrow interval not set");
            // a v2 element written back is v3, still not set (0 = the migration value), so the save keeps behaving as before
            var w2 = new IntStream { Out = new List<int>() };
            ZipperRecord.Write(ref w2, old2v, t2v, s2v);
            var r2 = new IntStream { Data = w2.Out.ToArray() };
            ZipperRecord again = ZipperRecord.Read(ref r2, out int _, out int _);
            Check(again.Version == 3 && again.LookAheadDm == 0 && again.ArrowIntervalDm == 0 && again.HasSource, "record v2: written back as v3 with the fields still not set");
            // a half-written field (payload cut inside it) is not set
            var cut = new IntStream { Data = new[] { 3, 5, 9, 1, 0, 0, 1, 2, 0, 0xD0, 0x07, 0xFA, 1, 6 } };
            ZipperRecord cr = ZipperRecord.Read(ref cut, out int _, out int cs);
            Check(cr.LookAheadDm == 2000 && cr.ArrowIntervalDm == 0 && cs == 6 && cut.Pos == 14, "record v3: a field cut short is not set, the rest read");
            // 1.11.4 (a v2 reader) reads a v3 element: it skips payload bytes 6-9 and finds the source entity
            var w3 = new IntStream { Out = new List<int>() };
            ZipperRecord.Write(ref w3, ZipperRecord.Link(2, 4, 1, 0, 0, 1500, 300), 1001, 2002);
            w3.Out.Add(0xEE);
            var r3 = new IntStream { Data = w3.Out.ToArray() };
            ReadAs1114(ref r3, out byte l3, out byte sl3, out int t3, out int s3, out bool hs3);
            Check(l3 == 2 && sl3 == 1 && t3 == 1001 && s3 == 2002 && hs3 && r3.ReadByte() == 0xEE, "record v3: the 1.11.4 reader reads it and stops at the next element");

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
            // a v1 record written back is a current-version element without source (never migrated)
            var w1 = new IntStream { Out = new List<int>() };
            ZipperRecord.Write(ref w1, old, t1, 0);
            var r1 = new IntStream { Data = w1.Out.ToArray() };
            ZipperRecord old2 = ZipperRecord.Read(ref r1, out int t2, out int _);
            Check(old2.Version == ZipperRecord.CurrentVersion && !old2.HasSource && old2.LaneIndex == 2 && t2 == 1182 && r1.Pos == w1.Out.Count && w1.Out[w1.Out.Count - 1] == 0,
                "record v1: written back without source, no entity (never migrated)");

            // a newer build appended 2 payload bytes (after the v3 fields) and 1 entity: skipped, next element intact
            var newer = new IntStream { Data = new[] { 4, 7, 12, 1, 0, 5, 1, 3, 4, 0xB0, 0x04, 0x2C, 0x01, 99, 98, 2, 70, 71, 0xCD } };
            ZipperRecord fwd = ZipperRecord.Read(ref newer, out int tf, out int sf);
            Check(fwd.HasSource && fwd.LaneIndex == 1 && fwd.Flags == 5 && fwd.SourceLaneIndex == 3 && fwd.SourceSegment == 4
                && fwd.LookAheadDm == 1200 && fwd.ArrowIntervalDm == 300
                && tf == 7 && sf == 70 && newer.Pos == 18 && newer.ReadByte() == 0xCD, "record: longer payload and extra entity skipped");

            // v2 with has-source flag but no entity: treated as target only
            var odd = new IntStream { Data = new[] { 2, 9, 6, 1, 0, 0, 1, 2, 4, 0 } };
            ZipperRecord o = ZipperRecord.Read(ref odd, out int _, out int so);
            Check(!o.HasSource && so == 0 && odd.Pos == 10, "record: source flag without entity = target only");

            var shorter = new IntStream { Data = new[] { 1, 5, 1, 3, 0xCD } };
            ZipperRecord s = ZipperRecord.Read(ref shorter, out int _, out int _);
            Check(s.LaneIndex == 3 && s.Segment == 0 && shorter.Pos == 4, "record: shorter payload ok");
        }

        /// <summary>The 1.11.4 (v2) ZipperRecord.Read, copied: proves an older build reads a v3 element (JR-T-084).</summary>
        private static void ReadAs1114(ref IntStream rd, out byte lane, out byte sourceLane, out int target, out int source, out bool hasSource)
        {
            int version = rd.ReadByte();
            target = rd.ReadEntity();
            source = 0;
            lane = 0; sourceLane = 0;
            int length = rd.ReadByte();
            bool flag = false;
            for (int i = 0; i < length; i++)
            {
                byte b = rd.ReadByte();
                switch (i) { case 0: lane = b; break; case 3: flag = b != 0; break; case 4: sourceLane = b; break; }
            }
            hasSource = false;
            if (version >= 2)
            {
                int entities = rd.ReadByte();
                for (int i = 0; i < entities; i++) { int e = rd.ReadEntity(); if (i == 0) source = e; }
                hasSource = flag && entities >= 1;
            }
        }

        private static void ZipperValueTests()
        {
            // JR-T-084: per-connection look-up distance and arrow interval
            Check(ZipperLimits.EffectiveLookAhead(0, 200f) == 200f, "values: an old link (not set) uses the former global Plan the zip from (migration)");
            Check(ZipperLimits.EffectiveLookAhead(0, 400f) == 250f && ZipperLimits.EffectiveLookAhead(0, float.NaN) == 120f, "values: migration value clamped, NaN = default");
            Check(ZipperLimits.EffectiveLookAhead(1500, 200f) == 150f, "values: a set look-up distance wins over the global");
            Check(ZipperLimits.EffectiveArrowInterval(0) == 25f && ZipperLimits.EffectiveArrowInterval(400) == 40f, "values: arrow interval not set = 25 m, set = its own");
            Check(ZipperLimits.LookAhead(37.4f) == 50f && ZipperLimits.LookAhead(999f) == 250f && ZipperLimits.LookAhead(123.6f) == 124f, "values: look-up clamped 50-250, whole metres");
            Check(ZipperLimits.ArrowInterval(3f) == 10f && ZipperLimits.ArrowInterval(101f) == 100f && ZipperLimits.ArrowInterval(17.2f) == 17f, "values: interval clamped 10-100, whole metres");
            Check(ZipperLimits.ToDm(200f) == 2000 && ZipperLimits.ToDm(0f) == 0 && ZipperLimits.ToDm(float.NaN) == 0 && ZipperLimits.FromDm(250) == 25f, "values: decimetre conversion");
            // UI steps: 10 m / 5 m, Shift 1 m, snapped to the step's grid, clamped
            Check(ZipperLimits.Step(120f, 1, 10f, 50f, 250f) == 130f && ZipperLimits.Step(120f, -1, 10f, 50f, 250f) == 110f, "step: look-up 10 m");
            Check(ZipperLimits.Step(123f, 1, 10f, 50f, 250f) == 130f && ZipperLimits.Step(123f, -1, 10f, 50f, 250f) == 120f, "step: off-grid value snaps to the grid");
            Check(ZipperLimits.Step(250f, 1, 10f, 50f, 250f) == 250f && ZipperLimits.Step(50f, -1, 10f, 50f, 250f) == 50f, "step: clamped at the ends");
            Check(ZipperLimits.Step(123f, 1, 1f, 50f, 250f) == 124f && ZipperLimits.Step(25f, -1, 5f, 10f, 100f) == 20f && ZipperLimits.Step(12f, -1, 5f, 10f, 100f) == 10f, "step: fine 1 m, interval 5 m");
            Check(ZipperLimits.StepLookAhead(200f, 1, false) == 210f && ZipperLimits.StepLookAhead(200f, -1, true) == 199f && ZipperLimits.StepLookAhead(245f, 1, false) == 250f && ZipperLimits.StepLookAhead(30f, -1, false) == 50f, "step: panel look-up distance 10 m / Shift 1 m, 50-250");
            Check(ZipperLimits.StepArrowInterval(25f, 1, false) == 30f && ZipperLimits.StepArrowInterval(25f, -1, true) == 24f && ZipperLimits.StepArrowInterval(98f, 1, false) == 100f && ZipperLimits.StepArrowInterval(10f, -1, false) == 10f, "step: panel arrow interval 5 m / Shift 1 m, 10-100");
            // connection values: the first link's; a disagreement is reported
            Check(ConnectionLogic.ConnectionValues(new ushort[] { 1500, 1500 }, new ushort[] { 300, 300 }, out ushort lk, out ushort iv) && lk == 1500 && iv == 300, "values: links agree");
            Check(!ConnectionLogic.ConnectionValues(new ushort[] { 1500, 2000 }, new ushort[] { 300, 300 }, out lk, out iv) && lk == 1500, "values: disagreement reported, first link wins");
            Check(ConnectionLogic.ConnectionValues(new ushort[0], new ushort[0], out lk, out iv) && lk == 0 && iv == 0, "values: no links = not set");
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

        /// <summary>Per-lane distance lists; ids = lane * 1000 + k + 1 (stable while the same cars stay).</summary>
        private static IList<float>[] ZD(params float[][] lanes)
        {
            var d = new IList<float>[lanes.Length];
            for (int i = 0; i < lanes.Length; i++) d[i] = new List<float>(lanes[i]);
            return d;
        }

        private static IList<long>[] ZIds(IList<float>[] d, int[] first = null)
        {
            var ids = new IList<long>[d.Length];
            for (int i = 0; i < d.Length; i++)
            {
                var l = new List<long>();
                for (int k = 0; k < d[i].Count; k++) l.Add(i * 1000 + (first == null ? 0 : first[i]) + k + 1);
                ids[i] = l;
            }
            return ids;
        }

        private static string Letters(List<int> order) => string.Concat(order.ConvertAll(k => ((char)('A' + k)).ToString()));

        /// <summary>One fresh step: the merge order for these lanes.</summary>
        private static string Order(params float[][] lanes)
        {
            var z = new ZipState();
            var d = ZD(lanes);
            z.Step(d, ZIds(d), false, false);
            return Letters(z.Order);
        }

        /// <summary>Equal queues (spacing 7.5 m, lane i offset by i * 0.5 m): every step the turn lane's front car passes;
        /// returns the sequence of turns.</summary>
        private static string Drain(int lanes, int carsPerLane)
        {
            var z = new ZipState();
            var lists = new List<float>[lanes];
            var first = new int[lanes];
            for (int i = 0; i < lanes; i++)
            {
                lists[i] = new List<float>();
                for (int k = 0; k < carsPerLane; k++) lists[i].Add(1f + i * 0.5f + k * 7.5f);
            }
            var seq = new System.Text.StringBuilder();
            bool passed = false;
            for (int guard = 0; guard < lanes * carsPerLane + 2; guard++)
            {
                var d = new IList<float>[lanes];
                for (int i = 0; i < lanes; i++) d[i] = lists[i];
                z.Step(d, ZIds(d, first), passed, false);
                if (z.Turn < 0) break;
                seq.Append((char)('A' + z.Turn));
                lists[z.Turn].RemoveAt(0);
                first[z.Turn]++;
                passed = true;
            }
            return seq.ToString();
        }

        /// <summary>JR-T-068: merge order by distance to the merge point, the no-overtaking lock, ties, rounds.</summary>
        private static void ZipperOrderTests()
        {
            // test 1 (the log case): the closer car goes first, by distance
            var z = new ZipState();
            var d = ZD(new[] { 12f }, new[] { 31.5f });
            Check(z.Step(d, ZIds(d), false, false) == TurnReason.Planned && z.Turn == 0 && z.Pick == PickReason.Closest && Letters(z.Order) == "AB",
                "order: closest to the merge point first (12 m before 31.5 m)");
            // order by distance, not alternation: a lane with two cars ahead of the other lane's car keeps both
            Check(Order(new[] { 5f, 12f }, new[] { 30f }) == "AAB", "order: two closer cars in one lane both go before a far car");
            Check(Order(new[] { 30f }, new[] { 5f }) == "BA", "order: lane index does not matter, distance does");
            // test 6: a tie (front cars within 3 m): the lane that did not go last goes first
            z = new ZipState();
            z.Reset(2);
            z.Prev = 0;
            z.Served[0] = true;
            d = ZD(new[] { 10f }, new[] { 11.5f });
            z.Step(d, ZIds(d), false, false);
            Check(z.Turn == 1 && z.Pick == PickReason.TieAlternate, "order: tie -> the lane that did not go last (B after A)");
            z = new ZipState();
            z.Reset(2);
            z.Prev = 1;
            z.Served[1] = true;
            z.Step(d, ZIds(d), false, false);
            Check(z.Turn == 0 && z.Pick == PickReason.TieAlternate, "order: tie -> the lane that did not go last (A after B)");
            Check(Order(new[] { 10f }, new[] { 13.5f }) == "AB" && Order(new[] { 13.5f }, new[] { 10f }) == "BA", "order: 3.5 m apart is no tie, closest first");
            // test 7: queues in both lanes zip 1:1
            Check(Order(new[] { 0.5f, 8f, 15.5f, 23f }, new[] { 1f, 8.5f, 16f, 23.5f }) == "ABABABAB", "order: two queues zip 1:1");
            string two = Drain(2, 8);
            Check(two == "ABABABABABABABAB", "order: two queues drained pass by pass stay 1:1 (" + two + ")");
            // test 8: three lanes, round-robin
            Check(Order(new[] { 1f, 9f }, new[] { 1.5f, 9.5f }, new[] { 2f, 10f }) == "ABCABC", "order3: level queues round-robin");
            string three = Drain(3, 6);
            Check(three == "ABCABCABCABCABCABC", "order3: three queues drained pass by pass stay round-robin (" + three + ")");
            Check(Order(new[] { 1f, 2f }, new float[0], new[] { 1.5f }) == "ACA", "order3: empty middle lane skipped");
            Check(Order(new[] { 1f, 2f }, new float[0]) == "AA" && Order(new float[0], new float[0]) == "", "order: one lane just flows; nobody -> empty");
            // test 9: nearly level cars never flip once both are in the zone
            z = new ZipState();
            d = ZD(new[] { 40f }, new[] { 45f });
            var ids = ZIds(d);
            z.Step(d, ids, false, false);
            Check(z.Turn == 0, "lock: A at 40 m before B at 45 m");
            d = ZD(new[] { 35f }, new[] { 34f });
            Check(z.Step(d, ids, false, false) == TurnReason.None && z.Turn == 0 && Letters(z.Order) == "AB", "lock: B creeps 1 m ahead -> no flip");
            d = ZD(new[] { 35f }, new[] { 33.2f });
            z.Step(d, ids, false, false);
            Check(z.Turn == 0 && z.DroppedThisStep == 0 && Letters(z.Order) == "AB" && z.IsLocked(1, 1001), "lock: B 1.8 m ahead (within BreakMetres) -> still held behind A");
            // JR-T-073 rule 2: B more than BreakMetres (JR-T-077: 4.5 m, was 2 m) ahead of its locked leader -> the lock is
            // dropped, the real order is used (B 5 m ahead; was 4 m)
            d = ZD(new[] { 35f }, new[] { 30f });
            z.Step(d, ids, false, false);
            Check(z.Turn == 1 && Letters(z.Order) == "BA" && z.DroppedThisStep == 1 && !z.IsLocked(1, 1001) && z.IsLocked(1001, 1),
                "lock: B 5 m ahead -> lock dropped, B first, re-locked only in the new order (" + Letters(z.Order) + ")");
            // a car new to the zone joins at its position
            d = ZD(new[] { 35f, 60f }, new[] { 30f, 40f });
            ids = new IList<long>[] { new List<long> { 1, 2 }, new List<long> { 1001, 1002 } };
            z.Step(d, ids, false, false);
            Check(Letters(z.Order) == "BABA" && z.IsLocked(1, 1002) && z.IsLocked(1002, 2), "lock: newcomers join by distance behind the locked cars (" + Letters(z.Order) + ")");
            // a pass hands the turn on; idle resets
            d = ZD(new[] { 33f, 58f }, new[] { 38f });
            ids = new IList<long>[] { new List<long> { 1, 2 }, new List<long> { 1002 } };
            Check(z.Step(d, ids, true, false) == TurnReason.Passed && z.Turn == 0 && z.Prev == 1 && Letters(z.Order) == "ABA", "step: pass commits the lane and hands on");
            d = ZD(new float[0], new float[0]);
            Check(z.Step(d, ZIds(d), false, false) == TurnReason.None && z.Turn == -1 && z.Prev == -1 && z.LockedCount == 0, "step: idle resets");
            // timeout: the turn lane's car stood too long -> the other lane's closest car goes first
            z = new ZipState();
            d = ZD(new[] { 2f }, new[] { 4f });
            z.Step(d, ZIds(d), false, false);
            Check(z.Turn == 0 && z.Step(d, ZIds(d), false, true) == TurnReason.Timeout && z.Turn == 1 && z.Pick == PickReason.Forced, "step: timeout forces the other lane");
            d = ZD(new[] { 2f }, new float[0]);
            Check(z.Step(d, ZIds(d), false, false) == TurnReason.TurnLaneEmpty && z.Turn == 0, "step: forced lane empty -> back");
            Check(z.Step(d, ZIds(d), false, true) == TurnReason.None && z.Turn == 0, "step: no timeout without a waiting lane");
            Check(TurnLogic.Eta(100f, 20f) == 5f && TurnLogic.Eta(10f, 0f) == 10f / TurnLogic.MinSpeed && TurnLogic.Eta(-1f, 5f) == 0f, "eta: distance / max(speed, floor)");
        }

        private static void ZipperStepTests()
        {
            // three level front cars; each pass removes the car that went (as in the game), new level cars start a new round
            var z3 = new ZipState();
            var ids3 = new IList<long>[] { new List<long> { 1 }, new List<long> { 1001 }, new List<long> { 2001 } };
            var d = ZD(new[] { 1f }, new[] { 2f }, new[] { 3f });
            Check(z3.Step(d, ids3, false, false) == TurnReason.Planned && z3.Turn == 0, "step3: auto reset to size");
            Check(z3.Step(ZD(new float[0], new[] { 2f }, new[] { 3f }), ids3, true, false) == TurnReason.Passed && z3.Turn == 1, "step3: B");
            Check(z3.Step(ZD(new float[0], new float[0], new[] { 3f }), ids3, true, false) == TurnReason.Passed && z3.Turn == 2, "step3: C");
            var ids4 = new IList<long>[] { new List<long> { 2 }, new List<long> { 1002 }, new List<long>() };
            z3.Step(ZD(new[] { 4f }, new[] { 4.5f }, new float[0]), ids4, true, false);
            Check(z3.Turn == 0, "step3: new round A");
        }

        private static void ZipperRankTests()
        {
            var order = new List<int> { 1, 0, 1, 2 };
            var rank = new int[4];
            TurnLogic.Ranks(order, rank);
            Check(rank[1] == 0 && rank[0] == 1 && rank[2] == 3 && rank[3] == int.MaxValue, "rank: first slot per lane");
        }

        private const float ZG = ZipperLimits.MinGapDefault;      // 5 m
        private const float ZA = ZipperLimits.EasingRateDefault;  // 2.5 m/s^2 (JR-T-077d: the braking ceiling)
        /// <summary>The 1.11.x fixed easing rate (m/s^2), for the legacy stateless helpers (Cap, Target, EasingStart).</summary>
        private const float ZA_OLD = 1.2f;
        private const float ZP = ZipPlanner.NavEvalPeriod;        // 16/60 s

        /// <summary>One group: merge order from a fresh ZipState, then the planner (limit 20 m/s, length 4.5 m unless given).</summary>
        private static int ZPlan(out List<float>[] caps, out List<float>[] gaps, out List<int> order, float len, params (float d, float v)[][] lanes)
        {
            int n = lanes.Length;
            var dist = new IList<float>[n]; var speed = new IList<float>[n]; var length = new IList<float>[n];
            caps = new List<float>[n]; gaps = new List<float>[n]; var limit = new float[n];
            for (int i = 0; i < n; i++)
            {
                var d = new List<float>(); var v = new List<float>(); var l = new List<float>();
                foreach (var c in lanes[i]) { d.Add(c.d); v.Add(c.v); l.Add(len); }
                dist[i] = d; speed[i] = v; length[i] = l; caps[i] = new List<float>(); gaps[i] = new List<float>(); limit[i] = 20f;
            }
            var z = new ZipState();
            z.Step(dist, ZIds(dist), false, false);
            order = new List<int>(z.Order);
            int[] work = null;
            return ZipPlanner.Plan(order, dist, speed, length, limit, ZG, ZA, ZP, caps, gaps, ref work);
        }

        private static bool Near(float a, float b) => Math.Abs(a - b) < 0.01f;

        /// <summary>Two cars in two lanes, the follower driving under its cap (or accelerating at 1.5 m/s^2 when uncapped)
        /// every navigation evaluation; the leader at a steady speed; the order re-stepped each evaluation (lock).</summary>
        private static void Follow(float gap0, float vL, float v0, float seconds, out float peakDecel, out float minGap, out float gapEnd, out float vEnd, out bool flipped)
        {
            const float len = 4.5f, limit = 20f, accel = 1.5f;
            float dL = 20f, dF = 20f + len + gap0, v = v0;
            peakDecel = 0f; minGap = float.MaxValue; flipped = false;
            var z = new ZipState();
            var caps = new[] { new List<float>(), new List<float>() };
            var gaps = new[] { new List<float>(), new List<float>() };
            int[] work = null;
            var ids = new IList<long>[] { new List<long> { 1 }, new List<long> { 1001 } };
            for (float t = 0f; t < seconds; t += ZP)
            {
                var dist = new IList<float>[] { new List<float> { dL }, new List<float> { dF } };
                z.Step(dist, ids, false, false);
                if (z.Turn != 0) flipped = true;
                ZipPlanner.Plan(z.Order, dist, new IList<float>[] { new[] { vL }, new[] { v } }, new IList<float>[] { new[] { len }, new[] { len } },
                    new[] { limit, limit }, ZG, ZA, ZP, caps, gaps, ref work);
                float cap = caps[1][0];
                // uncapped, the car accelerates back to its own cruising speed v0 (the game's own desired speed)
                float next = cap != N ? cap : Math.Min(Math.Min(limit, v0), v + accel * ZP);
                peakDecel = Math.Max(peakDecel, (v - next) / ZP);
                dF -= (v + next) * 0.5f * ZP;
                dL -= vL * ZP;
                v = next;
                float gap = ZipPlanner.Gap(dF, dL, len);
                minGap = Math.Min(minGap, gap);
            }
            gapEnd = ZipPlanner.Gap(dF, dL, len);
            vEnd = v;
        }

        /// <summary>JR-T-068: gap-based easing behind the car in front in merge order.</summary>
        private static void ZipPlannerTests()
        {
            // test 1 (the log case): 143238 d=12.0 | 143570 d=31.5 gap=14.8 (leader 4.7 m long)
            ZPlan(out var c, out var g, out var o, 4.7f, new[] { (12f, 10f) }, new[] { (31.5f, 10f) });
            Check(Letters(o) == "AB" && g[0][0] == N && Near(g[1][0], 14.8f) && c[0][0] == N, "planner: log case, the follower's gap 31.5 - 12 - 4.7 = 14.8 m; front car uncapped");
            // test 2: a faster car behind settles at G and the leader's speed, never passes, decel <= a
            Follow(30f, 10f, 16f, 90f, out float peak, out float minGap, out float gapEnd, out float vEnd, out bool flipped);
            Check(!flipped && minGap > 0f, "follow: the faster car never passes (min gap " + minGap.ToString("0.00") + " m)");
            Check(peak <= ZA + 0.01f, "follow: peak deceleration " + peak.ToString("0.000") + " <= the ceiling (16/60 s steps)");
            Check(minGap > ZG - 0.5f, "follow: the gap never drops well under G (min " + minGap.ToString("0.00") + " m)");
            Check(Math.Abs(gapEnd - ZG) < 0.5f && Math.Abs(vEnd - 10f) < 0.5f, "follow: settles at G and v_leader (gap " + gapEnd.ToString("0.00") + " m, v " + vEnd.ToString("0.00") + " m/s)");
            // test 3: 60 behind 40 km/h with a = 1.2 starts easing (dv)^2 / 2a = 12.86 m above G (not 18 m), plus the
            // one-evaluation look-ahead dv * 16/60 = 1.48 m: 14.34 m
            float v60 = 60f / 3.6f, v40 = 40f / 3.6f;
            Check(Math.Abs(ZipPlanner.EasingStart(v60, v40, 1.2f, 0f) - 12.86f) < 0.01f, "easing: 60 behind 40 km/h, the formula's (dv)^2/2a = 12.86 m");
            Check(Math.Abs(ZipPlanner.EasingStart(v60, v40, 1.2f, ZP) - 14.34f) < 0.01f, "easing: with the 16/60 s look-ahead it starts 14.34 m above G");
            // JR-T-068f: a cap that does not slow the car may now be held (release margin), so easing = the cap slowing it
            float e145 = ZipPlanner.Cap(ZG + 14.5f, v40, v60, 20f, ZG, 1.2f, ZP), e142 = ZipPlanner.Cap(ZG + 14.2f, v40, v60, 20f, ZG, 1.2f, ZP);
            Check((e145 == N || e145 >= v60) && e142 != N && e142 < v60, "easing: not slowed at G + 14.5 m, slowed at G + 14.2 m");
            Check(Near(ZipPlanner.GapAhead(10f, 10f, 16f, ZP), 10f - 6f * ZP) && ZipPlanner.GapAhead(10f, 12f, 8f, ZP) == 10f, "easing: look-ahead gap closes by (v - vL) * period, an opening gap is not credited");
            Check(ZipPlanner.EasingStart(10f, 12f, 1.2f, ZP) == 0f, "easing: a slower car never starts easing");
            // test 4: a slower or far-behind car is not capped
            Check(ZipPlanner.Cap(10f, 10f, 8f, 20f, ZG, ZA_OLD, ZP) == N, "cap: slower car behind, no cap");
            Check(ZipPlanner.Cap(200f, 10f, 16f, 20f, ZG, ZA_OLD, ZP) == N, "cap: far-behind faster car, no cap");
            ZPlan(out c, out g, out o, 4.5f, new[] { (10f, 10f) }, new[] { (120f, 16f) });
            Check(c[1][0] == N && Near(g[1][0], 105.5f), "cap: far-behind car not capped in the plan, gap still logged");
            // test 5: a gap under G opens with decel <= a
            float cap5 = ZipPlanner.Cap(2f, 10f, 10f, 20f, ZG, ZA_OLD, ZP);
            Check(cap5 != N && Near(cap5, 10f - ZA_OLD * ZP), "cap: gap 2 m < G -> drop by a * period this evaluation");
            Check(Near(ZipPlanner.Target(2f, 10f, ZG, ZA_OLD), 10f - (float)Math.Sqrt(2 * 1.2 * 3)) && ZipPlanner.Target(0f, 1f, ZG, ZA_OLD) == 0f, "cap: target under G = max(0, vL - sqrt(2a(G - gap)))");
            Follow(2f, 10f, 10f, 60f, out peak, out minGap, out gapEnd, out vEnd, out flipped);
            Check(peak <= ZA + 0.01f && Math.Abs(gapEnd - ZG) < 0.5f && minGap > 0f, "follow: a short gap opens to G gently (peak " + peak.ToString("0.000") + ", end gap " + gapEnd.ToString("0.00") + ")");
            // a stopped leader: the follower may be capped down to 0 (never negative)
            Check(ZipPlanner.Cap(4f, 0f, 0.2f, 20f, ZG, ZA_OLD, ZP) == 0f, "cap: a stopped leader close ahead -> cap 0");
            // no cap at or above the lane limit
            Check(ZipPlanner.Cap(10f, 19f, 22f, 20f, ZG, ZA_OLD, ZP) == N, "cap: never at or above the lane limit");
            // the first car and lone cars are never capped; same-lane following stays stock (gap logged)
            ZPlan(out c, out g, out o, 4.5f, new[] { (20f, 10f), (30f, 16f) }, new (float, float)[0]);
            Check(c[0][0] == N && c[0][1] == N && Near(g[0][1], 5.5f), "planner: one lane only, no cap, gap logged");
            ZPlan(out c, out g, out o, 4.5f, new[] { (10f, 10f), (17f, 16f) }, new[] { (40f, 10f) });
            Check(Letters(o) == "AAB" && c[0][1] == N && c[1][0] == N, "planner: same-lane leader -> stock following (no cap)");
            ZPlan(out c, out g, out o, 4.5f, new[] { (10f, 10f) }, new[] { (17f, 14f) });
            Check(c[0][0] == N && c[1][0] != N && Near(c[1][0], 14f - ZA * ZP), "planner: other-lane follower 2.5 m behind capped at decel a");
            // 3 lanes: each follower capped behind the previous slot
            int n3 = ZPlan(out c, out g, out o, 4.5f, new[] { (10f, 10f) }, new[] { (17f, 12f) }, new[] { (24f, 12f) });
            Check(Letters(o) == "ABC" && n3 == 2 && c[1][0] != N && c[2][0] != N, "planner: 3 lanes, each follower follows the previous slot");
            // order with an out-of-range lane index or more slots than cars is ignored safely; scratch reuse
            var caps = new[] { new List<float>(), new List<float>() };
            var gaps = new[] { new List<float>(), new List<float>() };
            var dd = new IList<float>[] { new[] { 10f }, new[] { 12f } };
            var vv = new IList<float>[] { new[] { 10f }, new[] { 12f } };
            var ll = new IList<float>[] { new[] { 4.5f }, new[] { 4.5f } };
            int[] work = new int[2];
            int[] work0 = work;
            int capped = ZipPlanner.Plan(new List<int> { 0, 1, 5, 1 }, dd, vv, ll, new[] { 20f, 20f }, ZG, ZA, ZP, caps, gaps, ref work);
            Check(capped == 1 && caps[1].Count == 1 && gaps[1].Count == 1, "planner: bad slots ignored");
            capped = ZipPlanner.Plan(new List<int> { 0, 1 }, dd, vv, ll, new[] { 20f, 20f }, ZG, ZA, ZP, caps, gaps, ref work);
            Check(ReferenceEquals(work, work0) && capped == 1 && caps[1][0] != N, "planner: scratch array reused across plans, cleared each time");
            int[] small = new int[1];
            ZipPlanner.Plan(new List<int> { 0, 1 }, dd, vv, ll, new[] { 20f, 20f }, ZG, ZA, ZP, caps, gaps, ref small);
            Check(small.Length >= 2, "planner: a too-short scratch array is grown once");
            capped = ZipPlanner.Plan(new List<int>(), new IList<float>[] { new float[0], new float[0] }, new IList<float>[] { new float[0], new float[0] },
                new IList<float>[] { new float[0], new float[0] }, new[] { 20f, 20f }, ZG, ZA, ZP, caps, gaps, ref work);
            Check(capped == 0 && caps[0].Count == 0, "planner: empty group");
            Check(ZipPlanner.NavEvalFrames == 16 && Near(ZipPlanner.NavEvalPeriod, 16f / 60f), "decel: period pinned to 16 frames = 0.267 s (the car's navigation evaluation interval)");
            ZipReleaseTests();
        }

        /// <summary>Two cars in two lanes over <paramref name="seconds"/>: the leader at vL(t); the follower starts at
        /// <paramref name="v0"/> and wants <paramref name="vWant"/>, accelerating at most <paramref name="accel"/> and never
        /// above its cap (the copy's m_MaxSpeed). Tracks the smallest gap and the worst excess of the follower's speed over
        /// the easing curve (max(Target at the gap, v - a * period)) at each evaluation.</summary>
        private static void FollowAccel(float gap0, Func<float, float> vL, float v0, float vWant, float accel, float seconds,
            out float minGap, out float maxOver, out float gapEnd, out float vEnd, out int released)
        {
            const float len = 4.5f, limit = 20f;
            float dL = 20f, dF = 20f + len + gap0, v = v0;
            minGap = float.MaxValue; maxOver = float.MinValue; released = 0;
            var z = new ZipState();
            var caps = new[] { new List<float>(), new List<float>() };
            var gaps = new[] { new List<float>(), new List<float>() };
            int[] work = null;
            var ids = new IList<long>[] { new List<long> { 1 }, new List<long> { 1001 } };
            for (float t = 0f; t < seconds; t += ZP)
            {
                float vl = Math.Max(0f, vL(t));
                var dist = new IList<float>[] { new List<float> { dL }, new List<float> { dF } };
                z.Step(dist, ids, false, false);
                ZipPlanner.Plan(z.Order, dist, new IList<float>[] { new[] { vl }, new[] { v } }, new IList<float>[] { new[] { len }, new[] { len } },
                    new[] { limit, limit }, ZG, ZA, ZP, caps, gaps, ref work);
                float cap = caps[1][0];
                if (cap == N) released++;
                float next = Math.Min(Math.Min(limit, vWant), v + accel * ZP);
                if (cap != N) next = Math.Min(next, cap);
                // the curve as the planner drives it: Target at the gap, or v - a * period while easing down to it
                maxOver = Math.Max(maxOver, next - Math.Max(ZipPlanner.Target(ZipPlanner.Gap(dF, dL, len), vl, ZG, ZA), v - ZA * ZP));
                dF -= (v + next) * 0.5f * ZP;
                dL -= vl * ZP;
                v = next;
                minGap = Math.Min(minGap, ZipPlanner.Gap(dF, dL, len));
            }
            gapEnd = ZipPlanner.Gap(dF, dL, len);
            vEnd = v;
        }

        /// <summary>JR-T-068f: the cap is released only with room to spare (cap &gt;= limit or cap &gt;= v + margin), so a
        /// stopped or crawling follower cannot creep below G and an accelerating car stays on the curve.</summary>
        private static void ZipReleaseTests()
        {
            Check(Near(ZipPlanner.ReleaseMargin(ZP), 4f * ZP) && ZipPlanner.ReleaseMargin(0f) == 1f && ZipPlanner.ReleaseMargin(0.1f) == 1f, "release: margin = max(1 m/s, 4 m/s^2 * period) = 1.07 m/s at 16/60 s");
            // the defect: a stopped car behind a stopped leader at G was freed (cap 0 >= v 0)
            Check(ZipPlanner.Cap(ZG, 0f, 0f, 20f, ZG, ZA_OLD, ZP) == 0f, "release: stopped follower at G behind a stopped leader keeps cap 0");
            Check(ZipPlanner.Cap(ZG - 1f, 0f, 0f, 20f, ZG, ZA_OLD, ZP) == 0f, "release: stopped follower under G behind a stopped leader keeps cap 0");
            float c1 = ZipPlanner.Cap(ZG + 0.3f, 0f, 0f, 20f, ZG, ZA_OLD, ZP);
            Check(c1 != N && c1 < ZipPlanner.ReleaseMargin(ZP), "release: stopped follower just over G keeps a small cap (" + c1.ToString("0.00") + " m/s), not freed");
            // stopped leader, stopped follower at G: no creep over 20 s of evaluations
            FollowAccel(ZG, t => 0f, 0f, 14f, 3f, 20f, out float minGap, out float over, out float gapEnd, out float vEnd, out int rel);
            Check(rel == 0 && vEnd == 0f && Math.Abs(gapEnd - ZG) < 1e-4f && minGap >= ZG - 1e-4f, "release: stopped behind stopped at G, no creep (gap " + gapEnd.ToString("0.000") + ", released " + rel + ")");
            // stopped follower a little over G behind a stopped leader: closes to G on the curve, never under it
            FollowAccel(ZG + 2f, t => 0f, 0f, 14f, 3f, 30f, out minGap, out over, out gapEnd, out vEnd, out rel);
            Check(minGap >= ZG - 0.05f && over <= 0.01f, "release: stopped behind stopped from G + 2 m, closes on the curve (min gap " + minGap.ToString("0.000") + ", over " + over.ToString("0.000") + ")");
            // crawling leader (1 m/s): the follower stays on/under the curve, the gap never below G
            FollowAccel(ZG, t => 1f, 0f, 14f, 3f, 40f, out minGap, out over, out gapEnd, out vEnd, out rel);
            Check(minGap >= ZG - 0.1f && over <= 0.01f, "release: crawling leader 1 m/s from G, gap never below G (cm dither) (min " + minGap.ToString("0.000") + ", over " + over.ToString("0.000") + ")");
            Check(Math.Abs(vEnd - 1f) < 0.3f && gapEnd < ZG + 1f, "release: behind a crawling leader the follower crawls at its speed near G (v " + vEnd.ToString("0.00") + ", gap " + gapEnd.ToString("0.00") + ")");
            // stop-go leader (1 m/s for 2 s, stopped for 2 s): no sawtooth below G
            // the leader stops instantly, the follower at <= 1 m/s eases at a: it may dip 1^2/2a + 1 * period = 0.68 m once,
            // but the dip must not deepen cycle after cycle (1.10.1: 2.2 m and the car crept on in every stopped phase)
            // JR-T-077d (N1): the first stop-go cycles settle in over 40 s (the dip is set by the leader's smoothed speed), so the
            // no-deepening check compares 40 s with 80 s
            FollowAccel(ZG + 1f, t => (t % 4f) < 2f ? 1f : 0f, 0f, 14f, 4f, 40f, out float minGap20, out over, out gapEnd, out vEnd, out rel);
            FollowAccel(ZG + 1f, t => (t % 4f) < 2f ? 1f : 0f, 0f, 14f, 4f, 80f, out minGap, out float over40, out gapEnd, out vEnd, out rel);
            // (the fixed-rate curve check is dropped here: N1 replaces that curve)
            Check(minGap >= ZG - 0.7f && Math.Abs(minGap - minGap20) < 0.06f, "release: stop-go leader, no sawtooth below G (min " + minGap20.ToString("0.000") + " at 40 s, " + minGap.ToString("0.000") + " at 80 s)");
            // accelerating car catching up (from 6 m/s, wants 16, accel 4 = the release bound) behind 10 m/s, gap 25 m
            FollowAccel(25f, t => 10f, 6f, 16f, 4f, 60f, out minGap, out over, out gapEnd, out vEnd, out rel);
            Check(minGap >= ZG - 0.05f && over <= 0.01f, "release: accelerating car stays on the curve while catching up (min " + minGap.ToString("0.000") + ", over " + over.ToString("0.000") + ")");
            Check(Math.Abs(gapEnd - ZG) < 0.5f && Math.Abs(vEnd - 10f) < 0.5f, "release: the accelerating car settles at G and the leader's speed");
            // from standstill behind a moving leader at G (the queue starts): follows on the curve, never under G
            FollowAccel(ZG, t => Math.Min(10f, 1.5f * t), 0f, 14f, 3f, 40f, out minGap, out over, out gapEnd, out vEnd, out rel);
            Check(minGap >= ZG - 0.05f && over <= 0.01f, "release: queue start, the follower trails its accelerating leader without closing under G (min " + minGap.ToString("0.000") + ")");
            // ruling 3 stays: slower and far-behind cars are released (cases repeated with the margin)
            Check(ZipPlanner.Cap(10f, 10f, 8f, 20f, ZG, ZA_OLD, ZP) == N && ZipPlanner.Cap(200f, 10f, 16f, 20f, ZG, ZA_OLD, ZP) == N && ZipPlanner.Cap(10f, 19f, 22f, 20f, ZG, ZA_OLD, ZP) == N, "release: slower, far-behind and at-limit cars still have no cap");
            FollowAccel(120f, t => 10f, 16f, 16f, 1.5f, 3f, out minGap, out over, out gapEnd, out vEnd, out rel);
            Check(rel == (int)Math.Ceiling(3f / ZP) && vEnd == 16f, "release: a far-behind car is never capped while far behind (released " + rel + ")");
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
            // test 10: clamps and the 1.10.0 -> 1.10.1 settings migration
            Check(ZipperLimits.MinGap(0.1f) == ZipperLimits.MinGapMin && ZipperLimits.MinGap(0.5f) == 0.5f && ZipperLimits.MinGap(99f) == ZipperLimits.MinGapMax && ZipperLimits.MinGap(float.PositiveInfinity) == ZipperLimits.MinGapDefault && ZipperLimits.MinGap(float.NaN) == ZipperLimits.MinGapDefault && ZipperLimits.MinGap(7.5f) == 7.5f, "limits: minimum gap clamped 0.5..15, NaN/infinity = default, inside kept");
            Check(ZipperLimits.EasingRate(0.1f) == ZipperLimits.EasingRateMin && ZipperLimits.EasingRate(9f) == ZipperLimits.EasingRateMax && ZipperLimits.EasingRate(float.NaN) == ZipperLimits.EasingRateDefault && ZipperLimits.EasingRate(float.NegativeInfinity) == ZipperLimits.EasingRateDefault && ZipperLimits.EasingRate(2f) == 2f, "limits: braking ceiling clamped 1.0..3.0, NaN/infinity = default, inside kept");
            Check(ZipperLimits.MinGapMin == 0.5f && ZipperLimits.MinGapMax == 15f && ZipperLimits.MinGapStep == 0.5f && ZipperLimits.EasingRateMin == 1f && ZipperLimits.EasingRateMax == 3f && ZipperLimits.EasingRateStep == 0.1f, "limits: slider ranges 0.5-15 m step 0.5, braking ceiling 1-3 m/s2 step 0.1 (JR-T-077d)");
            Check(Array.IndexOf(JunctionRules.Core.ZipperSettingsMigration.RemovedKeys, "ZipperGapSeconds") >= 0 && JunctionRules.Core.ZipperSettingsMigration.Due(0) && !JunctionRules.Core.ZipperSettingsMigration.Due(JunctionRules.Core.ZipperSettingsMigration.Current), "migration: 1.10.0 settings (version 0) drop ZipperGapSeconds once");
            Check(ZipperLimits.Timeout(0f) == ZipperLimits.TimeoutMin && ZipperLimits.Timeout(99f) == ZipperLimits.TimeoutMax && ZipperLimits.Timeout(12f) == 12f, "limits: timeout clamped, inside kept");
            Check(ZipperLimits.PlanFromDefault == 120f && ZipperLimits.MinGapDefault == 5f && ZipperLimits.EasingRateDefault == 2.5f && ZipperLimits.TimeoutDefault == 8f, "limits: defaults 120 m, 5 m, 2.5 m/s2 (braking ceiling, JR-T-077d), 8 s");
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
            Check(!System.Text.RegularExpressions.Regex.IsMatch(set, @"^\s*ZipperPlanFromMetres = ", System.Text.RegularExpressions.RegexOptions.Multiline) && set.Contains("ZipperMinGapMetres = ZipperLimits.MinGapDefault;") && set.Contains("ZipperEasingRate = ZipperLimits.EasingRateDefault;") && set.Contains("ZipperTurnTimeoutSeconds = ZipperLimits.TimeoutDefault;"), "repo: zipper SetDefaults use ZipperLimits (the hidden former Plan the zip from is not reset, JR-T-084)");
            Check(!set.Contains("ZipperGapSeconds {") && set.Contains("ZipperSettingsVersion = ZipperSettingsMigration.Current;"), "repo: the 1.10.0 time-gap setting is gone and the migration stamps the schema version");
            string mod = File.ReadAllText(Path.Combine(root, "JunctionRules", "Mod.cs"));
            int reg = mod.IndexOf("Zipper.ZipperRegistration.Register(updateSystem)", StringComparison.Ordinal);
            Check(reg > 0 && mod.LastIndexOf("if (Gate.CopyAllowed)", reg, StringComparison.Ordinal) > mod.LastIndexOf("Boxes.BoxRegistration.Register", reg, StringComparison.Ordinal), "repo: the zipper is registered only when the gate allows the copy");
            string planner = File.ReadAllText(Path.Combine(zdir, "ZipperPlannerSystem.cs"));
            Check(planner.Contains("minGap, rate, ZipPlanner.NavEvalPeriod, rt.Caps, rt.Gaps, ref rt.PlanWork, planTrace)") && !planner.Contains("kInterval / 60f"), "repo: Publish plans with the navigation evaluation period and the group's reusable scratch (JR-T-067f F1, F3)");
            Check(nav.Contains("frameIndex % " + ZipPlanner.NavEvalFrames + ";"), "repo: the navigation copy evaluates each car every NavEvalFrames frames");
            string zp = File.ReadAllText(Path.Combine(zdir, "Core", "ZipPlanner.cs"));
            Check(System.Text.RegularExpressions.Regex.Matches(zp, @"new int\[").Count == 1 && zp.Contains("if (work == null || work.Length < n) work = new int[n];"), "repo: ZipPlanner.Plan allocates only when the caller's scratch is too short");
            Check(planner.Contains("ZipperOptions.CopyDrives") && planner.Contains("ZipperBridge.BeginWrite()") && planner.Contains("ZipperBridge.Release()"), "repo: the planner acts only while the copy drives, completes readers before writing, frees on destroy");
            string mjs = File.ReadAllText(Path.Combine(root, "JunctionRules", "UI", "JunctionRules.mjs"));
            Check(mjs.Contains("\"toggleZipperTool\"") && mjs.Contains("\"zipperToolActive\"") && mjs.Contains("append(\"GameTopLeft\", ZipperButton)"), "repo: zipper toolbar button bound to the UI system");
        }
    }
}
