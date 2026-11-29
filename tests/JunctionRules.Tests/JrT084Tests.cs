// JR-T-084 (1.12.0): per-connection look-up distance and arrow interval (owner 29 Nov: "add the look up distance from
// globally configured in settings, to configurable per junction ... also make the interval between the arrows
// configurable per junction"). Record / value / layout tests live in ZipperTests and MergeArrowTests; this file holds the
// planner independence test (offline sim) and the repo pins for the systems, settings, UI and API wiring.
using System;
using System.IO;
using System.Text.RegularExpressions;
using JunctionRules.Tests.ZipSim;
using JunctionRules.Zipper;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>Two zipper connections with different look-up distances plan independently: stepped interleaved in one
        /// process, each gives exactly what it gives alone, and the two differ (the zone length matters).</summary>
        private static void JrT084PlannerTests()
        {
            ScenarioSpec Spec(float zone)
            {
                ScenarioSpec s = ZipSimScenarios.Find("a");
                s.Zone = zone;
                s.Duration = 120f;
                return s;
            }
            string Alone(float zone) => new ZipSimulator(Spec(zone), true, null).Run().Row();
            string short80 = Alone(80f), long200 = Alone(200f);
            // interleaved: both groups step frame by frame in turn for a while, then each runs on and finishes
            var a = new ZipSimulator(Spec(80f), true, null);
            var b = new ZipSimulator(Spec(200f), true, null);
            int frames = (int)(60f * ZipPlanner.FramesPerSecond);
            for (int f = 0; f < frames; f++) { a.StepFrame(); b.StepFrame(); }
            string ra = a.Run().Row(), rb = b.Run().Row();
            // the same frame sequence, one group after the other
            var a2 = new ZipSimulator(Spec(80f), true, null);
            for (int f = 0; f < frames; f++) a2.StepFrame();
            string ra2 = a2.Run().Row();
            var b2 = new ZipSimulator(Spec(200f), true, null);
            for (int f = 0; f < frames; f++) b2.StepFrame();
            string rb2 = b2.Run().Row();
            Check(ra == ra2 && rb == rb2, "two connections (look-up 80 m and 200 m) stepped together plan exactly as each alone");
            Check(short80 != long200, "look-up 80 m and 200 m plan differently (the per-connection value is used)");
        }

        private static void JrT084RepoTests()
        {
            string root = RepoRoot();
            Check(root != null, "repo root found");
            if (root == null) return;
            string z = Path.Combine(root, "JunctionRules", "Zipper");
            string planner = StripComments(File.ReadAllText(Path.Combine(z, "ZipperPlannerSystem.cs")));
            string arrows = StripComments(File.ReadAllText(Path.Combine(z, "ZipperArrowSystem.cs")));
            int ug = planner.IndexOf("private int UpdateGroups()", StringComparison.Ordinal);
            int ugEnd = ug >= 0 ? planner.IndexOf("private static bool SameLanes", ug, StringComparison.Ordinal) : -1;
            string update = ug >= 0 && ugEnd > ug ? planner.Substring(ug, ugEnd - ug) : "";
            Check(update.Contains("float lookAhead = conn.LookAhead;") && !update.Contains("ZipperOptions.PlanFrom"), "planner: each connection's own look-up distance, never the global");
            Check(planner.Contains("rt.ResolvedLookAhead != lookAhead"), "planner: a changed look-up distance re-resolves the group at once");
            Check(arrows.Contains("Group(em, node, target, conn.LookAhead, conn.ArrowInterval, ref settled)") && arrows.Contains("MergeArrowLayout.Layout(m_Sources, planFrom, interval, m_Spots)"), "arrows: each connection's look-up distance (zone) and arrow interval");
            Check(arrows.Contains("ZipperStore.Revision") && StripComments(File.ReadAllText(Path.Combine(z, "ZipperStore.cs"))).Contains("Revision++;"), "arrows: the rebuild key changes with every link or value edit (store revision)");
            string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            Check(Regex.IsMatch(set, @"\[SettingsUIHidden\]\s*public float ZipperPlanFromMetres") && !set.Contains("GetOptionLabelLocaleID(nameof(JunctionRulesSettings.ZipperPlanFromMetres))"), "settings: the global Plan the zip from slider is gone (hidden stored value, no texts)");
            Check(!Regex.IsMatch(StripComments(set), @"^\s*ZipperPlanFromMetres = ", RegexOptions.Multiline), "settings: Reset does not change the hidden value (old zippers keep behaving as before)");
            string mod = File.ReadAllText(Path.Combine(root, "JunctionRules", "Mod.cs"));
            Check(mod.Contains("look-up distance per zipper") && !mod.Contains("\"on (plan from \""), "Mod.cs settings line names the per-zipper look-up distance");
            string conns = StripComments(File.ReadAllText(Path.Combine(z, "ZipperConnections.cs")));
            Check(conns.Contains("ZipperLimits.EffectiveLookAhead(LookAheadDm, ZipperOptions.PlanFrom)") && conns.Contains("ZipperLimits.EffectiveArrowInterval(ArrowIntervalDm)"), "connection: effective values with the migration fallback");
        }
    }
}
