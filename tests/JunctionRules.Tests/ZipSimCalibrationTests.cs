using System;
using System.Collections.Generic;
using System.IO;
using JunctionRules.Tests.ZipSim;

namespace JunctionRules.Tests
{
    // JR-T-079 calibration hook. Unit-tests the import on synthetic rows (no recorded data in the repo). With
    // JR_ZIPSIM_CALIB=<recorder csv> it also compares that recording with a simulator run of the scenario named by
    // JR_ZIPSIM_CALIB_SCENARIO (default calib_flow: two lanes at ~26 cars/min total, the 02:28 recording's flow).
    internal static partial class Program
    {
        private static void ZipSimCalibrationTests()
        {
            var lines = new List<string> { "frame,car,dist,lat,lane,speed" };
            // two cars in lane "left" (lat -2), one in "right" (lat 3), 16-frame samples, 10 m/s
            for (int k = 0; k < 10; k++)
            {
                int f = 1000 + 16 * k;
                float d = 100f - 10f * (16 * k / 60f);
                lines.Add($"{f},a:1,{d:0.00},-2.0,B,10.00");
                lines.Add($"{f},b:1,{d + 12f:0.00},-2.1,A,10.00");
                lines.Add($"{f},c:1,{d + 5f:0.00},3.0,A,10.00");
            }
            List<TrajSample> s = ZipSimCalibration.Parse(lines);
            Check(s.Count == 30 && Math.Abs(s[0].T - 1000 / 60.0) < 1e-9, "zipsim calib: recorder rows parsed, frame -> s");
            int la = s.Find(x => x.Car == "a:1").Lane, lb = s.Find(x => x.Car == "b:1").Lane, lc = s.Find(x => x.Car == "c:1").Lane;
            Check(la == lb && la != lc && la >= 0 && lc >= 0, "zipsim calib: lanes re-derived from lat (recorder lane column ignored)");
            TrajStats st = ZipSimCalibration.Stats(s);
            Check(Math.Abs(st.FreeSpeed - 10) < 1e-6 && Math.Abs(st.SpacingMedian - 12) < 0.01 && st.Cars == 3, "zipsim calib: stats (" + st.Row() + ")");
            Check(ZipSimCalibration.Compare(st, st, out _) == 0, "zipsim calib: identical stats compare to 0");
            // the simulator's own CSV round-trips through the same import
            ScenarioSpec sc = ZipSimCalibScenario();
            sc.Duration = 60f; sc.Warmup = 0f;
            var sw = new StringWriter();
            new ZipSimulator(sc, true, sw).Run();
            List<TrajSample> sim = ZipSimCalibration.Parse(sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Check(sim.Count > 100 && sim.TrueForAll(x => x.Lane >= 0), "zipsim calib: simulator CSV imports");

            // replay + matched sampling on synthetic rows: arrivals per lane, samples at the recording's frames
            var arrivals = ZipSimCalibration.Arrivals(ZipSimCalibration.GroupCars(s.ConvertAll(x => { x.D -= 100f; return x; })), 2, s[0].T, 5f);
            Check(arrivals[0].Count + arrivals[1].Count == 3 && Math.Abs(arrivals[la][0].T - 5f) < 1e-4f, "zipsim calib: arrivals per lane from the first sample");

            string rec = Environment.GetEnvironmentVariable("JR_ZIPSIM_CALIB");
            if (!string.IsNullOrEmpty(rec) && File.Exists(rec)) ZipSimCalibrate(rec);
        }

        /// <summary>
        /// Compares a recording with the simulator, apples to apples:
        ///   raw     = recording vs the simulator's own per-update rows, Poisson calib_flow arrivals (the first version);
        ///   matched = the recording's group cars (reaching the merge) vs a replay of exactly those arrivals (time, lane from
        ///             lat, distance, speed), with the simulator sampled at the recording's own frames (same cadence, same
        ///             finite differences, same statistics). Zipper on, as recorded.
        /// </summary>
        private static void ZipSimCalibrate(string path)
        {
            List<TrajSample> all = ZipSimCalibration.Load(path);
            TrajStats r = ZipSimCalibration.Stats(all);
            ScenarioSpec cs = ZipSimCalibScenario();
            var w = new StringWriter();
            new ZipSimulator(cs, true, w).Run();
            TrajStats m = ZipSimCalibration.Stats(ZipSimCalibration.Parse(w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)));
            Console.WriteLine("zipsim calib raw: recording " + r.Row());
            Console.WriteLine("zipsim calib raw: simulator " + m.Row());
            Console.WriteLine($"zipsim calib raw: worst {ZipSimCalibration.Compare(r, m, out string d1):0%}: {d1}");

            List<TrajSample> group = ZipSimCalibration.GroupCars(all);
            double t0 = double.MaxValue, t1 = 0;
            foreach (TrajSample x in all) { t0 = Math.Min(t0, x.T); t1 = Math.Max(t1, x.T); }
            const float offset = 30f;   // simulator warm-up before the first recorded frame
            // the site's speed limit (m/s): JR_ZIPSIM_CALIB_LIMIT, default 100 km/h (the 02:28 recording reaches 27.4 m/s
            // at the merge, so the lanes there are not 50 km/h)
            float limit = float.TryParse(Environment.GetEnvironmentVariable("JR_ZIPSIM_CALIB_LIMIT"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float lim) ? lim : 100f / 3.6f;
            var arrivals = ZipSimCalibration.Arrivals(group, 2, t0, offset);
            var frames = new HashSet<uint>();
            foreach (TrajSample x in all) frames.Add((uint)Math.Round((x.T - t0 + offset) * 60.0));
            var spec = new ScenarioSpec
            {
                Name = "calib_replay", Description = "replay of the recorded arrivals",
                Lanes = new[] { new LaneSpec { Arrivals = arrivals[0], Length = 220f, Limit = limit }, new LaneSpec { Arrivals = arrivals[1], Length = 220f, Limit = limit } },
                TargetLimit = limit, Zone = 150f, Duration = (float)(t1 - t0) + offset + 1f, Warmup = 0f, Seed = 22,
            };
            var sw = new StringWriter();
            bool zipper = Environment.GetEnvironmentVariable("JR_ZIPSIM_CALIB_OFF") != "1";   // 1 = replay with the zipper off
            var sim = new ZipSimulator(spec, zipper) { SampleAt = frames, SampleOut = sw };
            sim.Run();
            string csvDir = ZipSimCsvDir();
            if (csvDir != null) File.WriteAllText(Path.Combine(csvDir, $"calib_replay_{(zipper ? "current" : "off")}.csv"), "t,id,lane,type,d,v,cap,kind\n" + sw);
            List<TrajSample> simSamples = ZipSimCalibration.Parse(("t,id,lane,type,d,v,cap,kind\n" + sw).Split('\n', StringSplitOptions.RemoveEmptyEntries));
            simSamples = simSamples.FindAll(x => x.D >= 0f && x.D <= 150f);
            TrajStats rg = ZipSimCalibration.Stats(group), sg = ZipSimCalibration.Stats(simSamples);
            Console.WriteLine($"zipsim calib matched: arrivals lane0 {arrivals[0].Count}, lane1 {arrivals[1].Count}");
            Console.WriteLine("zipsim calib matched: recording " + rg.Row());
            Console.WriteLine("zipsim calib matched: simulator " + sg.Row());
            Console.WriteLine($"zipsim calib matched: worst {ZipSimCalibration.Compare(rg, sg, out string d2):0%}: {d2}");
            Console.WriteLine($"zipsim calib matched: sim metrics {sim.M.Row()}");
        }

        private static ScenarioSpec ZipSimCalibScenario()
        {
            string name = Environment.GetEnvironmentVariable("JR_ZIPSIM_CALIB_SCENARIO");
            ScenarioSpec s = string.IsNullOrEmpty(name) ? null : ZipSimScenarios.Find(name);
            return s ?? new ScenarioSpec
            {
                Name = "calib_flow", Description = "two lanes, ~26 cars/min total, 50 km/h",
                Lanes = new[] { new LaneSpec { Rate = 0.22f, Length = 220f }, new LaneSpec { Rate = 0.22f, Length = 220f } },
                Duration = 200f, Warmup = 0f, Seed = 21,
            };
        }
    }
}
