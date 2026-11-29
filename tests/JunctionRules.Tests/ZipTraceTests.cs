using System;
using System.Collections.Generic;
using System.IO;
using JunctionRules.Tests.ZipSim;
using JunctionRules.Zipper;

namespace JunctionRules.Tests
{
    // JR-T-083: the zipper planner live trace (Core/ZipTrace.cs, ZipperTrace.cs, S2-63) and its replay (ZipSim/ZipTraceReplay.cs).
    // Tool mode: JR_ZIP_REPLAY=<trace.csv>[;<trace2.csv>...] replays those files and prints the comparison summary.
    internal static partial class Program
    {
        private static ScenarioSpec With(this ScenarioSpec s, float duration)
        {
            s.Duration = duration;
            return s;
        }

        private static void ZipTraceTests()
        {
            // --- format
            Check(ZipTraceWriter.Header.Split(',').Length == ZipTraceWriter.Columns, "zip trace: header has Columns fields");
            foreach (float x in new[] { 0f, 1f / 3f, 13.888889f, -0.1234567f, 1e-7f, 123456.79f })
                Check(float.Parse(ZipTraceWriter.F(x), System.Globalization.CultureInfo.InvariantCulture) == x, "zip trace: float round-trips " + x.ToString("R"));
            Check(ZipTraceWriter.F(TurnLogic.None) == "" && ZipTraceWriter.F(float.NaN) == "", "zip trace: none / NaN written empty");
            var sw0 = new StringWriter();
            var w0 = new ZipTraceWriter(sw0);
            w0.Reset(5, "g", "new");
            w0.Gap(9, "g", 12);
            w0.Nav(10, "g", 1, "7:1", 33.5f, 12f, 15f, TurnLogic.None, -1, 11.5f, 0.25f, "99:1");
            string[] lines0 = sw0.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            bool allCols = lines0.Length == 4;
            foreach (string l in lines0) allCols &= ZipTraceWriter.Split(l.TrimEnd('\r')) != null;
            Check(allCols, "zip trace: every row has the header's column count");
            string[] nav = ZipTraceWriter.Split(lines0[3].TrimEnd('\r'));
            Check(nav[0] == "N" && nav[ZipTraceWriter.Col("d")] == "33.5" && nav[ZipTraceWriter.Col("cap")] == "" && nav[ZipTraceWriter.Col("vkind")] == ""
                && nav[ZipTraceWriter.Col("navmax")] == "11.5" && nav[ZipTraceWriter.Col("navlane")] == "99:1", "zip trace: N row fields");

            // --- plan trace sink: off = null changes nothing; on = same caps as off
            {
                ScenarioSpec s = ZipSimScenarios.Find("a_");
                s.Duration = 60f;
                Metrics plain = new ZipSimulator(s, true).Run();
                var sw = new StringWriter();
                var sim = new ZipSimulator(ZipSimScenarios.Find("a_").With(60f), true) { TraceCsv = new ZipTraceWriter(sw), TraceGroup = "a" };
                Metrics traced = sim.Run();
                Check(plain.Row() == traced.Row(), "zip trace: tracing does not change the simulation (" + traced.Row() + ")");
                string text = sw.ToString();
                ZipTraceReplay rep = ZipTraceReplay.Run(new StringReader(text));
                Console.WriteLine(rep.Summary());
                Check(rep.Passes > 500 && rep.Cars > 2000 && rep.BadLines == 0, $"zip trace: sim trace parses ({rep.Passes} passes, {rep.Cars} car rows)");
                Check(rep.MismatchTotal == 0, "zip trace: replay of a sim trace == sim, line by line (" + rep.MismatchTotal + " mismatches)");
                bool exact = true;
                foreach (var kv in rep.Fields) exact &= kv.Value.Exact == kv.Value.Compared;
                Check(exact, "zip trace: replay of a sim trace is bit-exact in every field");
                long capped = 0, published = 0, missed = 0, rows = 0;
                for (int b = 0; b < rep.NavRows.Length; b++) { rows += rep.NavRows[b]; published += rep.NavPublished[b]; missed += rep.NavMissed[b]; capped += rep.NavApplied[b]; }
                Check(rows > 1000 && published > 0 && capped == published && missed == 0, $"zip trace: sim nav rows: every published cap is seen in nav ({rows} rows, {published} published, {missed} missed)");
                ZipTraceReplay rep2 = ZipTraceReplay.Run(new StringReader(text));
                Check(rep2.Summary() == rep.Summary(), "zip trace: replay is deterministic");

                // a G row (pass not written) restarts that group: no exception, the passes after it counted apart
                var cut = new List<string>(text.Split('\n'));
                int pAt = cut.FindIndex(200, l => l.StartsWith("P,"));
                int end = cut.FindIndex(pAt + 1, l => l.StartsWith("P,") || l.StartsWith("N,"));
                string[] pf = ZipTraceWriter.Split(cut[pAt].TrimEnd('\r'));
                cut.RemoveRange(pAt, end - pAt);
                cut.Insert(pAt, $"G,{pf[1]},{pf[2]}" + new string(',', ZipTraceWriter.Columns - 3));
                ZipTraceReplay rep3 = ZipTraceReplay.Run(new StringReader(string.Join("\n", cut)));
                Check(rep3.Gaps == 1 && rep3.PassesAfterGap > 0 && rep3.Passes == rep.Passes - 1 && rep3.BadLines == 0,
                    $"zip trace: a G row restarts the group's state (after gap {rep3.PassesAfterGap})");
                // a changed input is detected (a car's speed in one pass)
                var bad = new List<string>(text.Split('\n'));
                int cAt = bad.FindIndex(3000, l => l.StartsWith("C,") && l.Contains(",H"));
                if (cAt < 0) cAt = bad.FindIndex(3000, l => l.StartsWith("C,"));
                string[] cf = ZipTraceWriter.Split(bad[cAt].TrimEnd('\r'));
                int cv = ZipTraceWriter.Col("cap");
                cf[cv] = cf[cv] == "" ? "1.5" : "";
                bad[cAt] = string.Join(",", cf);
                ZipTraceReplay rep4 = ZipTraceReplay.Run(new StringReader(string.Join("\n", bad)));
                Check(rep4.MismatchTotal >= 1, "zip trace: a cap that differs from the replay is reported (" + rep4.MismatchTotal + ")");
                // a file cut in the middle of a C row (copied while the game writes it): that last pass is dropped, not
                // replayed with fewer cars (1.11.4 release: zt_live1's 11 mismatches were all in its cut last pass)
                var lines = new List<string>(text.Split('\n'));
                int last = lines.FindLastIndex(l => l.StartsWith("C,"));
                int pBefore = 0;
                for (int q = 0; q < last; q++) if (lines[q].StartsWith("P,")) pBefore++;
                string cutText = string.Join("\n", lines.GetRange(0, last)) + "\n" + lines[last].Substring(0, lines[last].Length / 2);
                ZipTraceReplay rep5 = ZipTraceReplay.Run(new StringReader(cutText));
                Check(rep5.CutTail == 1 && rep5.BadLines == 1 && rep5.Passes == pBefore - 1 && rep5.MismatchTotal == 0,
                    $"zip trace: a pass cut off at the end of the file is dropped (cut {rep5.CutTail}, passes {rep5.Passes} of {pBefore}, mismatches {rep5.MismatchTotal})");
                // ... and a complete file without a final newline loses nothing
                ZipTraceReplay rep6 = ZipTraceReplay.Run(new StringReader(text.TrimEnd('\n')));
                Check(rep6.CutTail == 0 && rep6.Passes == rep.Passes && rep6.BadLines == 0, "zip trace: a whole last line without a newline is not a cut tail");
            }

            // --- three lanes + anchor + F1 (scenario e) replays exactly too
            {
                var sw = new StringWriter();
                new ZipSimulator(ZipSimScenarios.Find("e_").With(90f), true) { TraceCsv = new ZipTraceWriter(sw), TraceGroup = "e" }.Run();
                ZipTraceReplay rep = ZipTraceReplay.Run(new StringReader(sw.ToString()));
                Check(rep.Passes > 1000 && rep.MismatchTotal == 0, $"zip trace: scenario e replays exactly ({rep.Passes} passes, {rep.MismatchTotal} mismatches)");
                Check(sw.ToString().Contains("\nA,"), "zip trace: anchor rows written");
            }

            // --- repo pins: the game side is off by default and cheap when off
            string root = RepoRoot();
            string ps = File.ReadAllText(Path.Combine(root, "JunctionRules", "Zipper", "ZipperPlannerSystem.cs"));
            string zt = File.ReadAllText(Path.Combine(root, "JunctionRules", "Zipper", "ZipperTrace.cs"));
            string navSrc = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            string zn = File.ReadAllText(Path.Combine(root, "JunctionRules", "Zipper", "ZipperNative.cs"));
            Check(zt.Contains("Environment.GetEnvironmentVariable(\"JR_ZIP_TRACE\")") && zt.Contains("Mod.Settings?.ZipperTraceFile"),
                "zip trace repo: switched by env JR_ZIP_TRACE or the hidden setting ZipperTraceFile");
            Check(zt.Contains("\"Z:\" + path.Replace('/', '\\\\')"), "zip trace repo: a Unix path maps to Wine's Z: drive");
            Check(ps.Contains("rt.Traced = ZipperTrace.On && ZipperTrace.Traces(node.Index);") && ps.Contains("if (ZipperTrace.On) DrainNavTrace(em);")
                && ps.Contains("ref rt.PlanWork, planTrace);") && ps.Contains("ZipPlanTrace planTrace = null;"),
                "zip trace repo: planner pays one bool per group pass when off (no plan sink, no drain)");
            Check(navSrc.Contains("// JR-STAGE2 BEGIN S2-63") && navSrc.Contains("if (m_JRZipTraceOn)")
                && navSrc.Contains("jobData.m_JRZipTraceOn = JunctionRules.Zipper.ZipperBridge.TraceOn;"),
                "zip trace repo: S2-63 records only while the trace is on (one bool per car)");
            Check(zn.Contains("s_TraceQueue = new NativeQueue<ZipNavRec>(Allocator.Persistent);") && zn.Contains("s_TraceQueue.Dispose();"),
                "zip trace repo: nav queue created once with the bridge containers, disposed with them");
            string settings = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            Check(settings.Contains("[SettingsUIHidden]\n        public string ZipperTraceFile { get; set; }") || settings.Contains("[SettingsUIHidden]\r\n        public string ZipperTraceFile { get; set; }"),
                "zip trace repo: ZipperTraceFile is a hidden setting");

            // --- tool mode
            string files = Environment.GetEnvironmentVariable("JR_ZIP_REPLAY");
            if (!string.IsNullOrEmpty(files))
                foreach (string f in files.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    using var r = new StreamReader(f);
                    Console.WriteLine("zip replay file: " + f);
                    Console.Write(ZipTraceReplay.Run(r).Summary());
                }
        }
    }
}
