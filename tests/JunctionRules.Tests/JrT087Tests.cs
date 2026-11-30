// JR-T-087 (1.13.0, owner fix request 30 Nov 2026: "JR-T-087 adds the entry hold on roundabout entries"): roundabout
// entrants give way to the ring (B, jr_rb_entry_giveway) and need room past their merge (A, jr_rb_entry_room), entry lanes
// only, one decision at the waiting spot, 60 s safety release, on-duty emergency exempt, setting default on. Option C (ring
// priority change) is NOT part of it. The pure part (Core/RoundaboutEntry.cs) is tested directly; the job side
// (Stage2/JRRoundaboutEntry.cs, iterator S2-64/S2-65) by repo text.
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static void JrT087Tests()
        {
            // Decide: the give-way first, then the room.
            Check(RoundaboutEntry.Decide(false, true) == RoundaboutEntry.Decision.Go, "JR-T-087 decide: gap + room -> go");
            Check(RoundaboutEntry.Decide(true, true) == RoundaboutEntry.Decision.WaitGap, "JR-T-087 decide: ring car approaching -> give way");
            Check(RoundaboutEntry.Decide(true, false) == RoundaboutEntry.Decision.WaitGap, "JR-T-087 decide: busy and no room -> the give-way is the named reason");
            Check(RoundaboutEntry.Decide(false, false) == RoundaboutEntry.Decision.WaitRoom, "JR-T-087 decide: gap but no room past the merge -> wait for room");

            // Entry lanes only: ring / exit pieces (start on the node), approach lanes, plain junction lanes, edge lanes untouched.
            Check(RoundaboutEntry.IsEntryLane(true, false, true, false), "JR-T-087 entry lane: roundabout node lane starting on the incoming edge");
            Check(!RoundaboutEntry.IsEntryLane(true, false, true, true), "JR-T-087 ring / exit piece (starts on the roundabout node): not judged (no hold on circulating cars)");
            Check(!RoundaboutEntry.IsEntryLane(true, true, true, false), "JR-T-087 approach lane: not judged");
            Check(!RoundaboutEntry.IsEntryLane(false, false, true, false), "JR-T-087 non-roundabout node lane: not judged");
            Check(!RoundaboutEntry.IsEntryLane(true, false, false, false), "JR-T-087 edge lane (not a node lane): not judged");

            // Key: its own bit, never a box record.
            long key = RoundaboutEntry.Key(1234, 77);
            Check((key & RoundaboutEntry.KeyBit) != 0 && RoundaboutEntry.KeyBit == 1L << 62, "JR-T-087 key carries bit 62");
            Check(key != ProvedBlocked.BoxKey(1234, 77) && (key & ~RoundaboutEntry.KeyBit) == ProvedBlocked.BoxKey(1234, 77), "JR-T-087 key differs from the box key of the same lane / node");
            Check(RoundaboutEntry.Key(1234, 78) != key && RoundaboutEntry.Key(1235, 77) != key, "JR-T-087 keys per lane and node");

            // Release clock: 60 s of continuous waiting.
            Check(RoundaboutEntry.MaxWaitFrames == 3600 && RoundaboutEntry.MaxWaitSeconds == 60f, "JR-T-087 max wait 60 s = 3600 frames");
            var t = new T57Words { W = new long[ProvedBlocked.Words * 64] };
            uint f0 = 1000;
            Check(!RoundaboutEntry.Clock(ref t, 9, 1, key, f0, true), "JR-T-087 release: first wait starts the clock, held");
            Check(RoundaboutEntry.Waited(ref t, 9, 1, key, f0 + 60) == 1f, "JR-T-087 release: waited readout in seconds");
            bool heldAll = true;
            for (uint f = f0 + 300; f < f0 + 3600; f += 300) heldAll &= !RoundaboutEntry.Clock(ref t, 9, 1, key, f, true);
            Check(heldAll && !RoundaboutEntry.Clock(ref t, 9, 1, key, f0 + 3599, true), "JR-T-087 release: still held at 3599 frames");
            Check(RoundaboutEntry.Clock(ref t, 9, 1, key, f0 + 3600, true), "JR-T-087 release: released at 60 s");
            Check(RoundaboutEntry.Clock(ref t, 9, 1, key, f0 + 3700, true) && RoundaboutEntry.Clock(ref t, 9, 1, key, f0 + 3800, false),
                "JR-T-087 release: stays released while it drives through (waiting or not)");
            Check(!RoundaboutEntry.Clock(ref t, 9, 1, key, f0 + 3800 + ProvedBlocked.ExpiryFrames + 1, true),
                "JR-T-087 release: the released record ages out after 10 s without refresh; a new wait holds again");
            // Another car / another entry: independent clocks.
            Check(!RoundaboutEntry.Clock(ref t, 10, 1, key, f0 + 3600, true) && !RoundaboutEntry.Clock(ref t, 9, 1, RoundaboutEntry.Key(1234, 78), f0 + 3600, true),
                "JR-T-087 release: other cars and other entries have their own clocks");
            // A go in between: not waiting -> no clock refresh; the record ages out and the next wait starts afresh.
            var t2 = new T57Words { W = new long[ProvedBlocked.Words * 64] };
            Check(!RoundaboutEntry.Clock(ref t2, 5, 1, key, 0, true), "JR-T-087 release: wait at frame 0");
            Check(!RoundaboutEntry.Clock(ref t2, 5, 1, key, 100, false), "JR-T-087 release: a go is never a hold");
            Check(!RoundaboutEntry.Clock(ref t2, 5, 1, key, 3000, true) && RoundaboutEntry.Waited(ref t2, 5, 1, key, 3000) == 0f,
                "JR-T-087 release: after a long go (record aged out) the clock starts again");
            bool held2 = true;
            for (uint f = 3300; f < 3000 + 3600; f += 300) held2 &= !RoundaboutEntry.Clock(ref t2, 5, 1, key, f, true);
            Check(held2 && RoundaboutEntry.Clock(ref t2, 5, 1, key, 3000 + 3600, true), "JR-T-087 release: the new clock releases 60 s after the new wait began");
            // Full table: the clock cannot run -> released (never a lock).
            var full = new T57Words { W = new long[ProvedBlocked.Words * ProvedBlocked.Probes] };
            int stored = 0;
            for (int i = 0; i < 64 && stored < ProvedBlocked.Probes; i++)
                if (ProvedBlocked.Put(ref full, 100 + i, 1, ProvedBlocked.BoxKey(i, 1), 0, 0, 0, ProvedBlocked.ExpiryFrames)) stored++;
            Check(stored == ProvedBlocked.Probes && RoundaboutEntry.Clock(ref full, 9, 1, key, 10, true), "JR-T-087 release: full table -> released (no hold without a clock)");

            // Setting in the tuning int: bit 25 = off, default on (the 5-arg Pack leaves it clear).
            int on = LookTuning.Pack(100f, 2f, false, 2f, 5f, true), off = LookTuning.Pack(100f, 2f, false, 2f, 5f, false);
            Check(LookTuning.RoundaboutEntryOffBit == 1 << 25 && !LookTuning.RoundaboutEntryOff(on) && LookTuning.RoundaboutEntryOff(off) && (on ^ off) == (1 << 25),
                "JR-T-087 tuning: bit 25 = roundabout entry rule off");
            Check(LookTuning.Pack(100f, 2f, false, 2f, 5f) == on && !LookTuning.RoundaboutEntryOff(0), "JR-T-087 tuning: default packing / 0 = rule on");
            Check(LookTuning.Describe(on).Contains("roundabout entry rule on") && LookTuning.Describe(off).Contains("roundabout entry rule off"), "JR-T-087 tuning: described in the log");

            // Why codes.
            Check((byte)WhyRule.JrRbEntryRoom == 60 && (byte)WhyRule.JrRbEntryGiveway == 61, "JR-T-087 why codes 60 / 61");
            Check(WhyRules.Id(WhyRule.JrRbEntryRoom) == "jr_rb_entry_room" && WhyRules.Id(WhyRule.JrRbEntryGiveway) == "jr_rb_entry_giveway", "JR-T-087 why ids");
            Check(WhyRules.IsJr(WhyRule.JrRbEntryRoom) && WhyRules.IsJr(WhyRule.JrRbEntryGiveway), "JR-T-087 why codes are JR rules");
            Check(WhyBook.ExtraText(WhyRule.JrRbEntryRoom, 1.25f) == "room short by 1.3 m" || WhyBook.ExtraText(WhyRule.JrRbEntryRoom, 1.25f) == "room short by 1.2 m",
                "JR-T-087 room reason reads the shortfall");
        }

        private static void JrT087RepoTests()
        {
            string root = RepoRoot();
            string it = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarLaneSpeedIterator.cs"));
            string rb = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRRoundaboutEntry.cs"));
            string ww = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            string rules = File.ReadAllText(Path.Combine(root, "tools", "vanilla_rules.json"));
            string dev = File.ReadAllText(Path.Combine(root, "DEVIATIONS.md"));
            string ana = File.ReadAllText(Path.Combine(root, "docs", "STAGE2-ANALYSIS.md"));

            int s29 = it.IndexOf("// JR-STAGE2 BEGIN S2-29");
            int s64 = it.IndexOf("// JR-STAGE2 BEGIN S2-64");
            int s64End = it.IndexOf("// JR-STAGE2 END", s64);
            int s29End = it.IndexOf("// JR-STAGE2 END", s29);
            Check(s29 > 0 && s29End < s64 && s64End > s64 && it.IndexOf("// JR-STAGE2 BEGIN", s29End + 1) == s64 && it.IndexOf("RbEntryHold(", s64) < s64End,
                "JR-T-087 repo: S2-64 asks RbEntryHold right after S2-29");
            int loop = it.IndexOf("for (int i = 0; i < bufferData.Length; i++)", s64End);
            Check(loop > s64End && loop - s64End < 40 && it.IndexOf("BlockerType.Crossing", s64) < s64End, "JR-T-087 repo: S2-64 holds right before the overlap loop");
            int s65 = it.IndexOf("// JR-STAGE2 BEGIN S2-65");
            int brk = it.IndexOf("float maxBrakingSpeed2 = VehicleUtils.GetMaxBrakingSpeed");
            Check(brk > 0 && s65 > brk && s65 - brk < 200 && it.IndexOf("m_JR.RbEntryJudged(lane)", s65) > s65, "JR-T-087 repo: S2-65 replaces the stock ease-off for the judged lane only");
            Check(it.IndexOf("m_JR.m_RbEntryRule", s64) < s64End, "JR-T-087 repo: S2-64 gated by the setting");

            int hold = rb.IndexOf("public float RbEntryHold(");
            int entry = rb.IndexOf("RoundaboutEntry.IsEntryLane(", hold);
            int firstScan = rb.IndexOf("ConflictBusy(", hold);
            Check(hold > 0 && entry > hold && firstScan > entry, "JR-T-087 repo: non-entry lanes return before any judgement (no hold on circulating cars)");
            Check(rb.IndexOf("ExitGiveWay.IsEmergency(priority)", hold) is int em && em > 0 && em < firstScan, "JR-T-087 repo: on-duty emergency exempt");
            Check(rb.Contains("joinRoom: true") && rb.Contains("m_EntryScan = true") && rb.Contains("RoundaboutEntry.Clock(") && rb.Contains("ExitGiveWay.CanHold("),
                "JR-T-087 repo: room test (credit mode), entrant's scan, release clock, committed cars untouched");
            Check(rb.Contains("WhyRule.JrRbEntryGiveway") && rb.Contains("WhyRule.JrRbEntryRoom"), "JR-T-087 repo: both why codes noted");
            Check(ww.Contains("j.m_RbEntryRule = !LookTuning.RoundaboutEntryOff(tuning);"), "JR-T-087 repo: rule read from the tuning int");
            string sroom = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRStockRoom.cs"));
            Check(sroom.Contains("StockRoomSkip.Applies(RuleOn, m_ExitRule && m_ExitLookups,"), "JR-T-087 review F1: the G25 stock-room skip still needs the exit rule (the roundabout rule's lookups alone never switch it on)");
            Check(nav.Contains("m_JR.m_ExitRule || carLaneSpeedIterator.m_JR.m_RbEntryRule)"), "JR-T-087 repo: navigation hands path / exits when the rule is on");
            Check(set.Contains("RoundaboutEntryRule = true"), "JR-T-087 repo: setting default on");
            Check(rules.Contains("\"S2-64\"") && rules.Contains("\"S2-65\"") && dev.Contains("| S2-64 |") && dev.Contains("| S2-65 |"), "JR-T-087 repo: blocks declared and documented");
            const string sentence = "JR-T-087 adds the entry hold on roundabout entries (owner fix request 30 Nov)";
            Check(dev.Contains(sentence) && ana.Contains(sentence), "JR-T-087 repo: DEVIATIONS and STAGE2-ANALYSIS record the entry hold");
        }
    }
}
