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

            string rec = Environment.GetEnvironmentVariable("JR_ZIPSIM_CALIB");
            if (!string.IsNullOrEmpty(rec) && File.Exists(rec))
            {
                TrajStats r = ZipSimCalibration.Stats(ZipSimCalibration.Load(rec));
                ScenarioSpec cs = ZipSimCalibScenario();
                var w = new StringWriter();
                new ZipSimulator(cs, true, w).Run();
                TrajStats m = ZipSimCalibration.Stats(ZipSimCalibration.Parse(w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)));
                double e = ZipSimCalibration.Compare(r, m, out string detail);
                Console.WriteLine("zipsim calib: recording " + r.Row());
                Console.WriteLine("zipsim calib: simulator " + m.Row());
                Console.WriteLine($"zipsim calib: worst relative error {e:0%}: {detail}");
            }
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
