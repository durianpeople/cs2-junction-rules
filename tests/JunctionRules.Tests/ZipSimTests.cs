using System;
using System.Collections.Generic;
using System.IO;
using JunctionRules.Zipper;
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
    //     JR_ZIPSIM_SEED_OFFSET=n  add n to every scenario's seed (per-seed verification; criteria unchanged)
    //   The merge-gap criterion pools merge events over ZipSimCriteria.GapSeedOffsets (base seed + 3 extra, relative to
    //   the seed in use); the other criteria use the base-seed run.
    internal static partial class Program
    {
        private static void ZipSimReport()
        {
            bool gate = Environment.GetEnvironmentVariable("JR_ZIPSIM_GATE") == "1";
            string only = Environment.GetEnvironmentVariable("JR_ZIPSIM_SCENARIO");
            string csvDir = ZipSimCsvDir();
            Console.WriteLine("zipsim: scenario | mode | " + Metrics.Header);
            int.TryParse(Environment.GetEnvironmentVariable("JR_ZIPSIM_SEED_OFFSET"), out int seedOffset);
            foreach (ScenarioSpec s in ZipSimScenarios.All())
            {
                if (!string.IsNullOrEmpty(only) && !Array.Exists(only.Split(','), p => s.Name.StartsWith(p.Trim()))) continue;
                int baseSeed = s.Seed + seedOffset;
                var offGap = new List<Metrics>();
                var curGap = new List<Metrics>();
                foreach (int o in ZipSimCriteria.GapSeedOffsets)
                {
                    s.Seed = baseSeed + o;
                    offGap.Add(ZipSimRun(s, false, o == 0 ? csvDir : null));
                    curGap.Add(ZipSimRun(s, true, o == 0 ? csvDir : null));
                }
                s.Seed = baseSeed;
                Metrics off = offGap[0];
                Metrics cur = curGap[0];
                Console.WriteLine($"zipsim: {s.Name,-20} | off | {off.Row()}");
                Console.WriteLine($"zipsim: {s.Name,-20} | cur | {cur.Row()}");
                Console.WriteLine($"zipsim: {s.Name,-20} | starvation (gated: <= 1 pass per other lane per wait; per lane longest slow front-car wait within {ZipSimulator.StarveWithin:0} m / most other-lane cars past during it; seeds pooled max) | off {StarvePooled(offGap)} | cur {StarvePooled(curGap)}");
                Console.WriteLine($"zipsim: {s.Name,-20} | fast-lane stops while the ordered leader moves > 2 m/s (gated in b, criterion change 10) | cur {cur.FastStopsBehindMoving}");
                Console.WriteLine($"zipsim: {s.Name,-20} | {ZipSimCriteria.SpeedTable(cur, off)}");
                Console.WriteLine($"zipsim: {s.Name,-20} | {ZipSimCriteria.LateTable(cur, off, curGap, offGap)}");
                Console.WriteLine($"zipsim: {s.Name,-20} | {ZipSimCriteria.DecelTable(cur, off)}");
                Console.WriteLine($"zipsim: {s.Name,-20} | (info) flips/car past the merge point: off {off.FlipsAfterMean:0.00} of {off.FlipsMean:0.00} | cur {cur.FlipsAfterMean:0.00} of {cur.FlipsMean:0.00}");
                Console.WriteLine($"zipsim: {s.Name,-20} | {ZipSimCriteria.CrashFreeTable(curGap)} (gated, criterion change 9)");
                Console.WriteLine($"zipsim: {s.Name,-20} | (info, not gated since change 9) merge-gap p10 by speed (x = zipper cross-lane, s = stock same-lane; seeds pooled) | {ZipSimCriteria.MergeGapTable(curGap, offGap)}");
                Check(off.Through > 0 && cur.Through > 0, $"zipsim {s.Name}: cars pass the merge in both modes");
                List<string> fails = ZipSimCriteria.Evaluate(s, cur, off, curGap, offGap);
                foreach (string f in fails) Console.WriteLine($"zipsim: {s.Name}: criterion not met: {f}");
                if (gate) Check(fails.Count == 0, $"zipsim gate {s.Name}: " + string.Join("; ", fails));
            }
        }

        private static string StarvePooled(List<Metrics> runs)
        {
            var m = new Metrics { StarveSec = (float[])runs[0].StarveSec.Clone(), StarvePass = (int[])runs[0].StarvePass.Clone(), StarveRun = (int[])runs[0].StarveRun.Clone(), StarvePassPerLane = (int[])runs[0].StarvePassPerLane.Clone(), WaitSpeedSum = new double[runs[0].StarveSec.Length], WaitSpeedN = new int[runs[0].StarveSec.Length] };
            foreach (Metrics r in runs)
                for (int i = 0; i < m.StarveSec.Length; i++) { m.StarveSec[i] = Math.Max(m.StarveSec[i], r.StarveSec[i]); m.StarvePass[i] = Math.Max(m.StarvePass[i], r.StarvePass[i]); m.StarveRun[i] = Math.Max(m.StarveRun[i], r.StarveRun[i]); m.StarvePassPerLane[i] = Math.Max(m.StarvePassPerLane[i], r.StarvePassPerLane[i]); m.WaitSpeedSum[i] += r.WaitSpeedSum[i]; m.WaitSpeedN[i] += r.WaitSpeedN[i]; }
            return m.StarveRow();
        }

        private static string ZipSimCsvDir()
        {
            string v = Environment.GetEnvironmentVariable("JR_ZIPSIM_CSV");
            if (string.IsNullOrEmpty(v)) return null;
            string dir = v == "1" ? Path.Combine(AppContext.BaseDirectory, "zipsim") : v;
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>JR-T-083: JR_ZIPSIM_TRACECSV=&lt;dir&gt; writes each zipper run's planner trace in the game's live-trace format
        /// (Core/ZipTrace.cs) to &lt;dir&gt;/&lt;name&gt;.trace.csv, for side-by-side plots and the replay (JR_ZIP_REPLAY).</summary>
        internal static StreamWriter ZipSimTraceCsv(ZipSimulator sim, string name)
        {
            string dir = Environment.GetEnvironmentVariable("JR_ZIPSIM_TRACECSV");
            if (string.IsNullOrEmpty(dir)) return null;
            Directory.CreateDirectory(dir);
            var tw = new StreamWriter(Path.Combine(dir, name + ".trace.csv"));
            sim.TraceCsv = new ZipTraceWriter(tw);
            sim.TraceGroup = name;
            return tw;
        }

        private static Metrics ZipSimRun(ScenarioSpec s, bool zipper, string csvDir)
        {
            StreamWriter w = csvDir == null ? null : new StreamWriter(Path.Combine(csvDir, $"{s.Name}_{(zipper ? "current" : "off")}.csv"));
            var sim = new ZipSimulator(s, zipper, w);
            if (zipper && Environment.GetEnvironmentVariable("JR_ZIPSIM_TRACE") == "1") sim.Trace = Console.Out;
            StreamWriter tw = zipper ? ZipSimTraceCsv(sim, $"{s.Name}_seed{s.Seed}") : null;
            try { return sim.Run(); }
            finally { w?.Dispose(); tw?.Dispose(); }
        }
    }
}
