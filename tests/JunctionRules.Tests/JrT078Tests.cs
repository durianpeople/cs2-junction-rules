// JR-T-078 (1.11.4, PURE PERFORMANCE): B2 AccessClearSystem CPU work. Step 0: counters (updates on / off, walkers per update,
// phase times on sampled updates, planned / built / closed per sim frame) and a truthful setting label. Later steps: scheduling,
// the live-access gate (with its shadow check) and the dense lane table. Every hold, release and judgement must equal 1.11.2's.
using System;
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static void JrT078CountTests()
        {
            Check(AccessClearCounts.UpdatesOn == AccessClearCounts.ReuseHits + 1 && AccessClearCounts.UpdatesOff == 68 && AccessClearCounts.UpdateWalkers == 69
                && AccessClearCounts.TimeSamples == 70 && AccessClearCounts.TimePre == 71 && AccessClearCounts.TimeTotal == 78,
                "JR-T-078 slots appended after ReuseHits (1.11.2's slots unchanged)");
            var d = new long[AccessClearCounts.Count];
            Check(AccessClearCounts.Format(d, true).EndsWith("(keep accesses clear: on)") && AccessClearCounts.Format(d, false).EndsWith("(keep accesses clear: off, counting only)"),
                "label: no update counted = the live setting");
            d[AccessClearCounts.UpdatesOff] = 5;
            Check(AccessClearCounts.Format(d, true).EndsWith("(keep accesses clear: off, counting only)"), "label: off updates only = off, whatever the setting at log time");
            d[AccessClearCounts.UpdatesOff] = 0; d[AccessClearCounts.UpdatesOn] = 5;
            Check(AccessClearCounts.Format(d, false).EndsWith("(keep accesses clear: on)"), "label: on updates only = on");
            d[AccessClearCounts.UpdatesOff] = 3;
            string mixed = AccessClearCounts.Format(d, true);
            Check(mixed.EndsWith("(keep accesses clear: on 5 / off 3 updates; off = counting only)") && mixed.Contains("counting only"), "label: a toggle inside the interval names both: " + mixed);
            Check(AccessClearCounts.Perf(new long[AccessClearCounts.Count], 600) == "", "perf: nothing without counted updates");
            var p = new long[AccessClearCounts.Count];
            p[AccessClearCounts.UpdatesOn] = 4; p[AccessClearCounts.UpdateWalkers] = 1000;
            p[AccessClearCounts.TimeSamples] = 2;
            for (int i = AccessClearCounts.TimePre; i <= AccessClearCounts.TimeTotal; i++) p[i] = 20 * (i - AccessClearCounts.TimePre + 1);
            p[AccessClearCounts.PlannedKeys] = 1500; p[AccessClearCounts.CorridorsBuilt] = 600; p[AccessClearCounts.KeysClosed] = 3;
            string perf = AccessClearCounts.Perf(p, 300);
            Check(perf == ", per update: walkers 250, us pre/asm/key/build/judge/apply/pave/total 10/20/30/40/50/60/70/80 (2 sampled), per frame: planned 5, built 2, closed 0.01",
                "perf segment: " + perf);
            Check(AccessClearCounts.Format(p, true, 300).Contains(perf + " (keep accesses clear: on)") && !AccessClearCounts.Format(p, true).Contains("per frame"),
                "the segment sits before the label on the one line; no frames = no per-frame part");
            p[AccessClearCounts.TimeSamples] = 0;
            Check(!AccessClearCounts.Perf(p, 0).Contains("us "), "no sampled update = no times");
        }

        private static void JrT078RepoTests()
        {
            string root = RepoRoot();
            string sys = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs"));
            Check(sys.Contains("Body.AddTo(s_Counts, on ? AccessClearCounts.UpdatesOn : AccessClearCounts.UpdatesOff, 1);")
                && sys.Contains("\"settings (B2): people keep building accesses clear changed to \"")
                && sys.Contains("AccessClearCounts.Format(t, LiveRuleOn()) + \" since load\"") && sys.Contains("if (!LiveRuleOn()) notes.Add("),
                "step 0: the label counts on / off updates, a toggle is logged, the summary and readout read the live setting");
            Check(sys.Contains("bool timing = ((frame >> 4) & 15u) == 0u;") && sys.Contains("private struct StampJob : IJob") && sys.Contains("private struct TallyJob : IJob")
                && sys.Contains("AccessClearCounts.Format(d, s_RuleOn, frames)"),
                "step 0: phase stamps on sampled updates, tallied after the chain; the interval's frames on the log line");
            Check(sys.Contains("private const int kBuildBatch = 16;") && sys.Contains("}.Schedule(m_Keys, kBuildBatch, h);"),
                "step 1: the build runs 16 keys a work item (was 1)");
            Check(sys.Contains("private struct LaneWork") && !sys.Contains("private struct LaneJob")
                && sys.Contains("if (w.Valid != 0) m_LaneWork.Run(ref m_B, in w);") && sys.Contains("public LaneWork m_LaneWork;"),
                "step 1: LANES fused into PRE (run per judged walker right after its read; claimed per lane as before)");
            Check(sys.Contains("bool chain = on && walkers > 0;") && sys.Contains("if (chain || whyWalker != Entity.Null)")
                && sys.Contains("m_NoPlans = !chain") && sys.Contains("int planned = m_NoPlans ? 0 : m_HasPlan.Length;"),
                "step 1: the corridor chain is skipped with the rule off or an empty slice; KEYS still clears the why readout (no plans read)");
            Check(sys.Contains("if (!map.IsEmpty) map.Clear();") && sys.Contains("if (!m_Blocked.IsEmpty) m_Blocked.Clear();"),
                "step 1: PrepareJob clears only maps that were used");
            int prep = sys.IndexOf("JobHandle prepared = h;"), pre = sys.IndexOf("h = new PreJob");
            Check(prep > 0 && pre > prep, "step 1: the prefilter inputs (MaxHalf, Blocked) start beside PRE, after PREPARE");
        }
    }
}
