using System;
using System.Collections.Generic;
using System.IO;
using JunctionRules.Tests.ZipSim;

namespace JunctionRules.Tests
{
    // JR-T-079: the offline zipper simulation harness as test groups.
    //   ZipSimReport : runs every scenario, current zipper vs "zipper off" (same seeds), prints the table. Always green
    //                  except for determinism / sanity checks.
    //   Environment:
    //     JR_ZIPSIM_GATE=1         turn the pass criteria (ZipSimCriteria) into assertions (JR-T-077 turns this on)
    //     JR_ZIPSIM_SCENARIO=a,f   only these scenarios (name prefixes)
    //     JR_ZIPSIM_TRACE=1        print the current zipper's merge order every 5 s
    //     JR_ZIPSIM_CSV=1|<dir>    write time-space CSVs per run (1 = <test output dir>/zipsim)
    internal static partial class Program
    {
        private static void ZipSimReport()
        {
            bool gate = Environment.GetEnvironmentVariable("JR_ZIPSIM_GATE") == "1";
            string only = Environment.GetEnvironmentVariable("JR_ZIPSIM_SCENARIO");
            string csvDir = ZipSimCsvDir();
            Console.WriteLine("zipsim: scenario | mode | " + Metrics.Header);
            foreach (ScenarioSpec s in ZipSimScenarios.All())
            {
                if (!string.IsNullOrEmpty(only) && !Array.Exists(only.Split(','), p => s.Name.StartsWith(p.Trim()))) continue;
                Metrics off = ZipSimRun(s, false, csvDir);
                Metrics cur = ZipSimRun(s, true, csvDir);
                Console.WriteLine($"zipsim: {s.Name,-20} | off | {off.Row()}");
                Console.WriteLine($"zipsim: {s.Name,-20} | cur | {cur.Row()}");
                Console.WriteLine($"zipsim: {s.Name,-20} | merge-gap p10 by speed (x = zipper cross-lane, s = stock same-lane) | {ZipSimCriteria.MergeGapTable(cur, off)}");
                Check(off.Through > 0 && cur.Through > 0, $"zipsim {s.Name}: cars pass the merge in both modes");
                List<string> fails = ZipSimCriteria.Evaluate(s, cur, off);
                foreach (string f in fails) Console.WriteLine($"zipsim: {s.Name}: criterion not met: {f}");
                if (gate) Check(fails.Count == 0, $"zipsim gate {s.Name}: " + string.Join("; ", fails));
            }
        }

        private static string ZipSimCsvDir()
        {
            string v = Environment.GetEnvironmentVariable("JR_ZIPSIM_CSV");
            if (string.IsNullOrEmpty(v)) return null;
            string dir = v == "1" ? Path.Combine(AppContext.BaseDirectory, "zipsim") : v;
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static Metrics ZipSimRun(ScenarioSpec s, bool zipper, string csvDir)
        {
            StreamWriter w = csvDir == null ? null : new StreamWriter(Path.Combine(csvDir, $"{s.Name}_{(zipper ? "current" : "off")}.csv"));
            var sim = new ZipSimulator(s, zipper, w);
            if (zipper && Environment.GetEnvironmentVariable("JR_ZIPSIM_TRACE") == "1") sim.Trace = Console.Out;
            try { return sim.Run(); }
            finally { w?.Dispose(); }
        }
    }
}
