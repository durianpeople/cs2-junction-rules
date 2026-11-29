using System.Collections.Generic;

namespace JunctionRules.Tests.ZipSim
{
    /// <summary>JR-T-079 scenarios (a)-(h), JR-T-077c (i). Speeds m/s; 13.89 = 50 km/h. Every scenario is deterministic (seeded).</summary>
    public static class ZipSimScenarios
    {
        private const float Kmh50 = 13.89f;
        private const float Kmh80 = 80f / 3.6f;

        private static LaneSpec Lane(float rate, float length = 220f, float limit = Kmh50) =>
            new LaneSpec { Rate = rate, Length = length, Limit = limit, SpawnSpeed = limit };

        private static List<float> Every(float start, float headway, float until)
        {
            var t = new List<float>();
            for (float x = start; x < until; x += headway) t.Add(x);
            return t;
        }

        public static List<ScenarioSpec> All()
        {
            var list = new List<ScenarioSpec>
            {
                // (a) the owner's live case (node 1182414 02:11): two dense lanes, demand above one lane's capacity, the
                // target lane free downstream. Expected stock behaviour: queue, but the merge area keeps serving.
                new ScenarioSpec
                {
                    Name = "a_dense_queue", Description = "two-lane dense queue, downstream free",
                    Lanes = new[] { Lane(0.40f), Lane(0.40f) }, Duration = 300f, Seed = 11,
                },
                // (b) a fast lane beside a slow (crawling) lane
                new ScenarioSpec
                {
                    Name = "b_fast_beside_slow", Description = "lane 0 flowing at 50 km/h, lane 1 crawling at 3 m/s through the zone",
                    Lanes = new[] { Lane(0.20f), new LaneSpec { Rate = 0.15f, Length = 220f, Limit = Kmh50, SpawnSpeed = 3f, SlowFrom = 200f, SlowTo = 0f, SlowLimit = 3f } },
                    Duration = 240f, Seed = 12,
                },
                // (c) light, sparse traffic
                new ScenarioSpec
                {
                    Name = "c_light", Description = "light sparse traffic (6 cars/min per lane)",
                    Lanes = new[] { Lane(0.10f), Lane(0.10f) }, Duration = 300f, Seed = 13,
                },
                // (d) mixed fleet
                new ScenarioSpec
                {
                    Name = "d_mixed_fleet", Description = "dense, 10% buses, 10% trucks, 15% vans",
                    Lanes = new[] { Lane(0.30f), Lane(0.30f) }, Duration = 300f, Seed = 14, BusShare = 0.10, TruckShare = 0.10, VanShare = 0.15,
                },
                // (e) three-lane merge
                new ScenarioSpec
                {
                    Name = "e_three_lane", Description = "three source lanes into one, dense",
                    Lanes = new[] { Lane(0.25f), Lane(0.25f), Lane(0.25f) }, Duration = 300f, Seed = 15,
                },
                // (f) tie storm: both lanes spawn at exactly the same moments, same speed
                new ScenarioSpec
                {
                    Name = "f_tie_storm", Description = "cars arriving exactly level on both lanes (fixed 3 s headway, same times)",
                    Lanes = new[]
                    {
                        new LaneSpec { Times = Every(1f, 3f, 240f), Length = 220f, Limit = Kmh50, SpawnSpeed = Kmh50 },
                        new LaneSpec { Times = Every(1f, 3f, 240f), Length = 220f, Limit = Kmh50, SpawnSpeed = Kmh50 },
                    },
                    Duration = 240f, Seed = 16,
                },
                // (g) short zone: the first upstream junction 30 m back
                new ScenarioSpec
                {
                    Name = "g_short_zone", Description = "zone 30 m (junction 30 m upstream), dense",
                    Lanes = new[] { Lane(0.35f), Lane(0.35f) }, Zone = 30f, JunctionAt = 30f, Duration = 300f, Seed = 17,
                },
                // (h) stop-start downstream: a signal 60 m past the merge, 20 s red of 40 s
                new ScenarioSpec
                {
                    Name = "h_stop_start", Description = "downstream signal 60 m past the merge (red 20 s of 40 s)",
                    Lanes = new[] { Lane(0.25f), Lane(0.25f) }, SignalAt = 60f, SignalCycle = 40f, SignalRed = 20f, Duration = 320f, Seed = 18,
                },
                // (i) JR-T-077c (owner F1, live Belmont Hwy -> Hickory Hwy 29 Nov): a fast free-flowing lane beside a lane that yields
                // in stock and queues; 80 km/h source edges, node lanes from 30 m at lerp(80, 120 km/h). Stock: the yielding lane
                // starves (live stock blocks: up to 20-47 cars past one waiting car); the zipper must take turns one for one.
                new ScenarioSpec
                {
                    Name = "i_fast_beside_queue", Description = "lane 0 free at 80 km/h, lane 1 yields in stock and queues (node lanes, 120 km/h target)",
                    Lanes = new[] { Lane(0.48f, 300f, Kmh80), new LaneSpec { Rate = 0.45f, Length = 300f, Limit = Kmh80, SpawnSpeed = Kmh80, StockDelta = 1 } },
                    TargetLimit = 120f / 3.6f, NodeFrom = 30f, Zone = 150f, Duration = 300f, Seed = 19,
                },
            };
            return list;
        }

        public static ScenarioSpec Find(string name) => All().Find(s => s.Name.StartsWith(name) || s.Name == name);
    }
}
