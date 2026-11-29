using System;
using System.IO;
using JunctionRules.Tests.ZipSim;
using JunctionRules.Zipper;

namespace JunctionRules.Tests
{
    // JR-T-079: pins every constant the zipper simulator mirrors from the game (JR nav copy in the repo; the decomp when
    // present, as ArrivalRepoTests does), the planner-system constants it mirrors, and the harness's determinism.
    internal static partial class Program
    {
        private static void ZipSimRepoTests()
        {
            string root = RepoRoot();
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            string it = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarLaneSpeedIterator.cs"));
            string ps = File.ReadAllText(Path.Combine(root, "JunctionRules", "Zipper", "ZipperPlannerSystem.cs"));
            Check(nav.Contains("float num = 4f / 15f;") && ZipSimGame.TimeStep == 4f / 15f, "zipsim repo: nav timeStep 4/15");
            Check(nav.Contains("carLaneSpeedIterator.m_SafeTimeStep = num + safetyTime;"), "zipsim repo: safeTimeStep = timeStep + safetyTime");
            Check(nav.Contains("math.select(0f, math.max(-0.5f, -0.5f * math.lengthsq(1.5f - num2)), num2 < 1.5f)")
                && ZipSimGame.DistanceOffset(0f) == -0.5f && ZipSimGame.DistanceOffset(1.5f) == 0f && Math.Abs(ZipSimGame.DistanceOffset(1f) + 0.125f) < 1e-6f,
                "zipsim repo: m_DistanceOffset mirrored");
            Check(nav.Contains("carLaneSpeedIterator.m_MaxSpeed = math.min(carLaneSpeedIterator.m_MaxSpeed, math.max(jrZip.Cap, speedRange.min));"),
                "zipsim repo: S2-62 cap = min(max, max(cap, speedRange.min))");
            Check(nav.Contains("VehicleUtils.CalculateSpeedRange(prefabCarData, num2, num)") && nav.Contains("carLaneSpeedIterator.m_MaxSpeed = speedRange.max;"),
                "zipsim repo: max speed starts at speedRange.max");
            Check(it.Contains("float num = math.select(0.9f, 0.4f, m_IsBicycle);") && ZipSimGame.FollowMargin == 0.9f, "zipsim repo: 0.9 m following margin");
            Check(it.Contains("objectSpeed = math.max(0f, objectSpeed - componentData3.m_Braking * m_TimeStep * 2f) * distanceFactor;")
                && it.Contains("num4 += objectSpeed * m_SafeTimeStep;")
                && it.Contains("num4 += VehicleUtils.GetBrakingDistance(componentData3, objectSpeed, m_SafeTimeStep);"),
                "zipsim repo: UpdateMaxSpeed leader rule mirrored by FollowSpeed");
            Check(it.Contains("(m_Distance + m_DistanceOffset - 20f >= brakingDistance)") && ZipSimGame.LookBeyond == 20f, "zipsim repo: iterator looks 20 m past the braking distance");
            Check(it.Contains("if (maxBrakingSpeed2 >= speedLimit * 0.5f && maxBrakingSpeed2 < m_MaxSpeed)") && ZipSimGame.EaseOffLimitShare == 0.5f,
                "zipsim repo: overlap ease-off to half the limit");
            Check(it.Contains("if (offset > num10 || priority2 > num6)"), "zipsim repo: reservation test");
            Check(it.Contains("num6 = m_Zip.Priority(lane, m_Lane, num6, num8, num9, requestSpace);"), "zipsim repo: S2-61 priority swap");
            Check(ps.Contains("internal const int kInterval = 4;") && ZipSimulator.PlannerInterval == 4, "zipsim repo: planner every 4 frames");
            Check(ps.Contains("private const float kPassNear = 15f;") && ZipSimulator.PassNear == 15f, "zipsim repo: kPassNear 15 m");
            Check(ps.Contains("private const float kStandingSpeed = 1f;") && ZipSimulator.StandingSpeed == 1f, "zipsim repo: kStandingSpeed 1 m/s");
            Check(ps.Contains("byte kind = i == turn && k == 0 ? ZipPriority.KindMyTurn") && ps.Contains(": i != turn && present >= 2 ? ZipPriority.KindYield"),
                "zipsim repo: verdict kinds as Publish");
            Check(ps.Contains("kInterval / ZipPlanner.FramesPerSecond,") && ps.Contains("minGap, rate, ZipPlanner.NavEvalPeriod, rt.Caps, rt.Gaps, ref rt.PlanWork, planTrace);"),
                "zipsim repo: Plan dt / period as the planner system");
            Check(ZipPlanner.NavEvalFrames == ZipSimGame.Slices && Math.Abs(ZipPlanner.NavEvalPeriod - ZipSimGame.TimeStep) < 1e-6f, "zipsim repo: 16 slices = timeStep");
            // the decomp (not in the repo): driving style, move system
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string vu = Path.Combine(home, "Code", "decomp", "yb-2026-11-13", "full", "Game.Vehicles", "VehicleUtils.cs");
            string mv = Path.Combine(home, "Code", "decomp", "yb-2026-11-13", "full", "Game.Simulation", "CarMoveSystem.cs");
            if (File.Exists(vu) && File.Exists(mv))
            {
                string v = File.ReadAllText(vu), m = File.ReadAllText(mv);
                Check(v.Contains("float x = (float)(simulationFrame & 0xFFFu) * 0.0015339808f + randomSeed.GetRandom(PseudoRandomSeed.kDrivingStyle).NextFloat(MathF.PI * 2f);")
                    && v.Contains("math.select(new float2(0.3f, 0.2f), new float2(0.2f, 0.1f), isBicycle);")
                    && ZipSimGame.SafetyMean == 0.3f && ZipSimGame.SafetyAmp == 0.2f && ZipSimGame.SafetyFreq == 0.0015339808f,
                    "zipsim decomp: GetDrivingStyle safetyTime = 0.3 + 0.2 sin(x)");
                Check(m.Contains("float num = 4f / 15f;") && m.Contains("float num2 = num * 0.5f;") && m.Contains("value2.m_Position = float7 + float6;"),
                    "zipsim decomp: CarMoveSystem moves v * timeStep per update");
            }
            // FollowSpeed at the least careful safety time (JR-T-077 rule 2: 0.1 s, was the most careful 0.5 s) equals ZipStock.StockSpeed (same rule, real functions)
            bool same = true;
            foreach (float gap in new[] { 1f, 3f, 8f, 20f })
                foreach (float vl in new[] { 0f, 3f, 13.89f })
                    foreach ((float bl, float bf) in new[] { (15f, 15f), (12f, 15f), (15f, 12f) })
                        same &= Math.Abs(ZipSimGame.FollowSpeed(gap - ZipSimGame.FollowMargin, vl, bl, bf, ZipStock.FollowSafeTimeStep) - ZipStock.StockSpeed(gap, vl, bl, bf)) < 1e-4f;
            Check(same, "zipsim: FollowSpeed(safety 0.1 s) == ZipStock.StockSpeed");
            Check(ZipSimGame.SafetyTime(0, (float)(Math.PI / 2)) > 0.499f && ZipSimGame.SafetyTime(0, -(float)(Math.PI / 2)) < 0.101f, "zipsim: safety time spans 0.1-0.5 s");
            // CarData values (JR_braking_research table)
            Check(CarType.Car.Braking == 15f && CarType.Car.Accel == 8f && CarType.Bus.Braking == 12f && CarType.Bus.Accel == 6f
                && CarType.Truck.Braking == 13f && CarType.Van.Braking == 13f, "zipsim: CarData braking/accel per class");
            // determinism: same seed, same numbers
            ScenarioSpec s = ZipSimScenarios.Find("f_");
            s.Duration = 90f;
            Metrics a = new ZipSimulator(s, true).Run(), b = new ZipSimulator(s, true).Run();
            Check(a.Row() == b.Row(), "zipsim: deterministic for a seed (" + a.Row() + ")");
        }
    }
}
