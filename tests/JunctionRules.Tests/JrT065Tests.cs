// JR-T-065a (1.8.1, PURE PERFORMANCE): the walker corridor work of AccessClearSystem, part A. Step 0: counters (keys per planned
// walker, keys closed, the reach prefilter's drops, the static route walk's fallbacks by kind). Step 1: the reach prefilter (Core
// CorridorReach: a mouth key is left out of a walker's keys when its corridor cannot change the walker's judgement). Step 2: the
// corridor split into a header and a payload, read by reference, the lists sized uninitialised. Step 6: KEYS keeps only the
// first-encounter test and the cap order; the B2 pavement spans read in a parallel phase. Every hold, release and judgement must
// equal 1.8.0's. These tests: Core CorridorReach (the bound, fuzzed against Core AccessCorridor.Entry), the offline model run
// phased with and without the prefilter (identical traces), the numbers, a C# mirror of the per-key copy traffic, and repo pins.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static void JrT065CoreTests()
        {
            // the bound's parts
            Check(Math.Abs(CorridorReach.MaxHalf(0.9f) - (Math.Max(0.9f, AccessCorridor.CarHalfWidth) + AccessCorridor.Margin + AccessCorridor.MaxOffTrack)) < 1e-6f
                && Math.Abs(CorridorReach.MaxHalf(2.5f) - (2.5f + AccessCorridor.Margin + AccessCorridor.MaxOffTrack)) < 1e-6f
                && CorridorReach.MaxHalf(0f) >= AccessCorridor.CarHalfWidth + AccessCorridor.Margin && CorridorReach.MaxHalf(-3f) >= 0.5f + AccessCorridor.Margin,
                "MaxHalf: the largest half width a mouth point can have (car half >= 0.5 / CarHalfWidth, + Margin + MaxOffTrack)");
            Check(float.IsPositiveInfinity(CorridorReach.MaxHalf(float.NaN)) && float.IsPositiveInfinity(CorridorReach.Radius(float.NaN))
                && !CorridorReach.Outside(0f, 0f, 1f, 1f, 1e6f, 1e6f, CorridorReach.Radius(float.NaN)),
                "MaxHalf / Radius: an unknown (NaN) prefab width never lets a key drop");
            Check(Math.Abs(CorridorReach.Radius(1f) - (AccessCorridor.Reach + CorridorReach.MaxHalf(1f) + CorridorReach.Slack)) < 1e-6f, "Radius = Reach + MaxHalf + Slack");
            Check(CorridorReach.Outside(0f, 0f, 2f, 2f, 10f, 1f, 7.9f) && !CorridorReach.Outside(0f, 0f, 2f, 2f, 10f, 1f, 8f) && !CorridorReach.Outside(0f, 0f, 2f, 2f, 1f, 1f, 0f)
                && CorridorReach.Outside(0f, 0f, 2f, 2f, 5f, 6f, 4.9f) && !CorridorReach.Outside(0f, 0f, 2f, 2f, 5f, 6f, 5f)
                && !CorridorReach.Outside(0f, 0f, 2f, 2f, float.NaN, 1f, 1f) && !CorridorReach.Outside(float.NaN, 0f, 2f, 2f, 50f, 1f, 1f),
                "Outside: strictly farther than the radius from the box (corner distance), NaN never outside");
            // the stop span: JudgeWay(entered = false) returns None exactly when WayClear says so
            Check(CorridorReach.WayClear(false, float.PositiveInfinity, false) && CorridorReach.WayClear(false, AccessCorridor.LookAhead + 0.01f, false)
                && !CorridorReach.WayClear(false, AccessCorridor.LookAhead, false) && !CorridorReach.WayClear(true, float.PositiveInfinity, false)
                && CorridorReach.WayClear(false, float.PositiveInfinity, true) && !CorridorReach.WayClear(false, 20f, true) && !CorridorReach.WayClear(false, float.NaN, false) == false,
                "WayClear: not in a stop span, none within LookAhead (none at all when the walker is a car's blocker)");
            bool wayAgrees = true;
            foreach (bool blocker in new[] { false, true })
                foreach (bool inNow in new[] { false, true })
                    foreach (float wayD in new[] { 0f, 0.25f, 3f, AccessCorridor.LookAhead - 0.01f, AccessCorridor.LookAhead, AccessCorridor.LookAhead + 0.01f, 9.75f, 30f, float.PositiveInfinity })
                    {
                        var v = AccessCorridor.JudgeWay(true, false, false, false, float.PositiveInfinity, float.PositiveInfinity, blocker || inNow, wayD, out _);
                        // a superset read (every overlap of the walker's lane) gives inNowAny >= inNow and nearest <= this wayD
                        if (CorridorReach.WayClear(inNow, wayD, blocker) && v != AccessCorridor.Verdict.None) wayAgrees = false;
                    }
            Check(wayAgrees, "WayClear true => Core JudgeWay(not entered) = None for that corridor (Merge leaves the verdict as it was)");
            Check(CorridorReach.Drop(true, false, true, false, false) && CorridorReach.Drop(true, false, false, true, true) && !CorridorReach.Drop(true, false, false, true, false)
                && !CorridorReach.Drop(true, false, false, false, true) && !CorridorReach.Drop(false, false, true, true, true) && !CorridorReach.Drop(true, true, true, true, true),
                "Drop: mouth keys only, never for the tracked readout walker; open, or beyond reach with the way clear");
            Check(CorridorReach.Classify(false, true, true, true, true) == CorridorReach.FallbackKind.StartLost && CorridorReach.Classify(true, true, true, true, true) == CorridorReach.FallbackKind.AccessBefore
                && CorridorReach.Classify(true, false, true, true, true) == CorridorReach.FallbackKind.NonCarBefore && CorridorReach.Classify(true, false, false, true, true) == CorridorReach.FallbackKind.StartEdge
                && CorridorReach.Classify(true, false, false, false, true) == CorridorReach.FallbackKind.StartNode && CorridorReach.Classify(true, false, false, false, false) == CorridorReach.FallbackKind.StartOther,
                "fallback kinds: start lost, fed by access lanes, by non-car lanes, start edge / node / other");
            Check(CorridorReach.Slot(CorridorReach.FallbackKind.StartLost) == AccessClearCounts.FallbackStartLost && CorridorReach.Slot(CorridorReach.FallbackKind.StartOther) == AccessClearCounts.FallbackStartOther
                && AccessClearCounts.FallbackStartOther + 1 == AccessClearCounts.FallbackWayIn && AccessClearCounts.FallbackWayIn + 1 == AccessClearCounts.ReuseHits && AccessClearCounts.ReuseHits + 1 == AccessClearCounts.UpdatesOn,
                "fallback slots in kind order, appended last");
            var cc = new long[AccessClearCounts.Count];
            cc[AccessClearCounts.PlannedWalkers] = 4; cc[AccessClearCounts.PlannedKeys] = 10; cc[AccessClearCounts.KeysClosed] = 2; cc[AccessClearCounts.PrefilterDropped] = 7;
            cc[AccessClearCounts.FallbackLanes] = 3; cc[AccessClearCounts.FallbackAccessBefore] = 2; cc[AccessClearCounts.FallbackStartNode] = 1; cc[AccessClearCounts.FallbackWayIn] = 1;
            string fmt = AccessClearCounts.Format(cc, true);
            Check(fmt.Contains("walker keys: planned 10 for 4 walkers, closed 2, prefilter dropped 7, fallback lanes 3 (start lost 0, access before 2, non-car before 0, start edge 0, start node 1, start other 0; way in 1)"),
                "step 0 counters on the log line: " + fmt);

            // the bound fuzzed against Core AccessCorridor.Entry: a mouth corridor (points within Reach of a centre inside the box, any
            // car half up to the prefab maximum, off-tracking from real bends) and a walker route (LookAhead in 0.5 m samples, bending)
            var rng = new Random(65001);
            int outsideCases = 0, enteredInside = 0, violations = 0, nearMiss = 0;
            float tightest = float.MaxValue;
            for (int it = 0; it < 40000; it++)
            {
                float maxPrefab = 0.4f + 2.2f * (float)rng.NextDouble();
                float carHalf = it % 7 == 0 ? 0f : Math.Max(0.05f, maxPrefab * (float)rng.NextDouble());   // 0 = unknown (CarHalfWidth)
                if (carHalf > 0f) carHalf = Math.Max(carHalf, 0.5f) > maxPrefab ? maxPrefab : Math.Max(carHalf, 0.5f);
                if (carHalf > 0f && carHalf < 0.5f) carHalf = 0.5f;
                // the access curve's box and the corridor centre At inside it
                float bx0 = -3f + 6f * (float)rng.NextDouble(), bz0 = -3f + 6f * (float)rng.NextDouble();
                float bx1 = bx0 + 8f * (float)rng.NextDouble(), bz1 = bz0 + 8f * (float)rng.NextDouble();
                float atX = bx0 + (bx1 - bx0) * (float)rng.NextDouble(), atZ = bz0 + (bz1 - bz0) * (float)rng.NextDouble();
                // the car's path: a bending polyline through the reach disc, points kept within Reach of At (AddPoint)
                var path = new List<(float, float)>();
                double ang = rng.NextDouble() * Math.PI * 2, turn = (rng.NextDouble() - 0.5) * 0.5;
                float px = atX - (float)Math.Cos(ang) * 14f, pz = atZ - (float)Math.Sin(ang) * 14f;
                for (int s = 0; s < 60 && path.Count < AccessCorridor.MaxPoints; s++)
                {
                    float dx = px - atX, dz = pz - atZ;
                    if (dx * dx + dz * dz <= AccessCorridor.Reach * AccessCorridor.Reach) path.Add((px, pz));
                    ang += turn + (rng.NextDouble() - 0.5) * 0.3;
                    px += (float)Math.Cos(ang) * AccessCorridor.SampleStep; pz += (float)Math.Sin(ang) * AccessCorridor.SampleStep;
                }
                if (path.Count < 2) continue;
                var cor = TPts.Of(path);
                AccessCorridor.Finish(ref cor, carHalf);
                // the walker's route: from a start anywhere within 40 m, LookAhead in RouteStep samples
                float wx = atX + (float)(rng.NextDouble() - 0.5) * 60f, wz = atZ + (float)(rng.NextDouble() - 0.5) * 60f;
                double wa = rng.NextDouble() * Math.PI * 2, wt = (rng.NextDouble() - 0.5) * 0.6;
                var route = new List<(float, float)> { (wx, wz) };
                for (float d = AccessCorridor.RouteStep; d <= AccessCorridor.LookAhead + 1e-3f; d += AccessCorridor.RouteStep)
                {
                    wa += wt * AccessCorridor.RouteStep;
                    wx += (float)Math.Cos(wa) * AccessCorridor.RouteStep; wz += (float)Math.Sin(wa) * AccessCorridor.RouteStep;
                    route.Add((wx, wz));
                }
                var r = TPts.Of(route);
                bool enters = AccessCorridor.Entry(ref cor, ref r, out bool insideNow, out bool inCore, out _, out _, out _, out _, out _);
                float radius = CorridorReach.Radius(maxPrefab);
                bool outside = route.All(q => CorridorReach.Outside(bx0, bz0, bx1, bz1, q.Item1, q.Item2, radius));
                if (outside)
                {
                    outsideCases++;
                    if (enters || insideNow || inCore) violations++;
                    // how close the bound is: the nearest route sample's clearance in this corridor
                    float minClear = float.MaxValue;
                    foreach (var q in route) minClear = Math.Min(minClear, AccessCorridor.Clearance(ref cor, q.Item1, q.Item2));
                    tightest = Math.Min(tightest, minClear);
                }
                else
                {
                    if (enters) enteredInside++;
                    else nearMiss++;
                }
            }
            Console.WriteLine($"  JR-T-065a fuzz: {outsideCases} routes beyond the radius (tightest clearance {tightest:0.00} m), {enteredInside} entered within it, {nearMiss} not entered within it");
            Check(violations == 0 && outsideCases > 5000, $"the reach bound: no route beyond CorridorReach.Radius of the access box ever enters a mouth corridor ({violations} of {outsideCases})");
            Check(enteredInside > 1000 && tightest < 4f, "the fuzz reaches entering routes and comes within a few metres of the corridor beyond the radius (the bound is exercised, not vacuous)");
        }

        /// <summary>
        /// JR-T-065a: the offline model (RouteRun) phased as 1.8.0 (ModePhased) and with the reach prefilter (ModePhasedFiltered, the
        /// system's AssembleJob.Prefilter through Core CorridorReach): every judgement, hold and event equal at route caps 1 / 2 / 96;
        /// the per-update numbers before / after (keys, keys per planned walker, closed share, the model's phase cost).
        /// </summary>
        private static void JrT065SceneTests()
        {
            var scenes = new (Func<RouteScene> Make, int Seed, int Ver, int Finder)[]
            {
                (() => LotAisleScene(15f, 2.5f, 2f, 0f, "lot aisle crossing"), 58000, VFixed, FinderIdeal),
                (DropOffScene, 58100, VFixed, FinderIdeal),
                (ExitQueueScene, 58200, VFixed, FinderIdeal),
                (() => LotAisleScene(15f, 3f, 3f, 1f, "pets in a lot"), 58300, VFixed, FinderIdeal),
                (PedStreetScene, 58400, VFixed, FinderIdeal),
                (PedStreetAisleScene, 58450, VFixed, FinderIdeal),
                (() => TwoBuildingStreetScene(3f), 58473, VFixed, FinderIdeal),
                (() => SchoolGateScene("school gate", 10f, 0.8f, 0f, 0.6f, 3f, 0.1f), 58500, VFixed, FinderIdeal),
                (() => LotAisleScene(15f, 2.5f, 2f, 0f, "lot aisle crossing (1.6.6 mouth only)"), 58000, V166, FinderIdeal),
                (() => BuildingStreetScene(2.5f, 3), 65100, VFixed, F170),
                (() => T61FastRoadScene(), 65200, VFixed, F170),
                (T61TwoFloorScene, 65300, VFixed, F170),
                (() => SchoolGateScene("school gate (1.7.0 finder)", 10f, 0.8f, 0f, 0.6f, 3f, 0.1f), 65400, VFixed, F170),
            };
            const int seeds = 2;
            const float seconds = 300f;
            int[] caps = { 1, 2, AccessCorridor.MaxRouteBuildsPerFrame };
            var allB = new RouteResult(); var allA = new RouteResult();
            bool anyDrop = false;
            foreach (var f in scenes)
            {
                RouteScene sc = f.Make();
                bool same = true;
                string firstDiff = null;
                var sumB = new RouteResult(); var sumA = new RouteResult();
                for (int s = 0; s < seeds; s++)
                {
                    int seed = f.Seed + s;
                    foreach (int cap in caps)
                    {
                        var tb = new List<string>(); var ta = new List<string>();
                        // the timed pair (the system's cap) runs one after the other on a quiet pool; caps 1 / 2 side by side
                        RouteResult b = null, a = null;
                        if (cap == AccessCorridor.MaxRouteBuildsPerFrame)
                        {
                            b = RouteRun(sc, seed, f.Ver, seconds, ModePhased, cap, tb, f.Finder);
                            a = RouteRun(sc, seed, f.Ver, seconds, ModePhasedFiltered, cap, ta, f.Finder);
                        }
                        else Parallel.Invoke(() => b = RouteRun(sc, seed, f.Ver, seconds, ModePhased, cap, tb, f.Finder), () => a = RouteRun(sc, seed, f.Ver, seconds, ModePhasedFiltered, cap, ta, f.Finder));
                        if (!tb.SequenceEqual(ta))
                        {
                            same = false;
                            int k = 0; while (k < tb.Count && k < ta.Count && tb[k] == ta[k]) k++;
                            firstDiff ??= $"cap {cap} seed {seed} line {k}: {(k < tb.Count ? tb[k] : "-")} | {(k < ta.Count ? ta[k] : "-")}";
                        }
                        // the behaviour part of the row and the route keys (count, cap hits: the cap order is untouched)
                        // (Judged = walkers with a corridor near them: a counter, like the system's CorridorJudged; it may fall)
                        if (T59Behaviour(b) != T59Behaviour(a) || b.RouteBuilds != a.RouteBuilds || b.RouteCapped != a.RouteCapped) { same = false; firstDiff ??= $"cap {cap} seed {seed}: row / route keys differ"; }
                        if (a.Dropped > 0) anyDrop = true;
                        if (cap == AccessCorridor.MaxRouteBuildsPerFrame) { sumB.Add(b); sumA.Add(a); }
                    }
                }
                Check(same, $"JR-T-065a {sc.Name}: the reach prefilter changes no judgement, hold or event (phased with == without, caps 1 / 2 / {AccessCorridor.MaxRouteBuildsPerFrame}){(firstDiff != null ? " first diff " + firstDiff : "")}");
                Check(sumA.KeysBuilt <= sumB.KeysBuilt && sumA.MouthBuilds <= sumB.MouthBuilds && sumA.PlannedKeys == sumB.PlannedKeys, $"JR-T-065a {sc.Name}: fewer or as many keys built (the same keys planned before the filter)");
                Console.WriteLine($"  NUMBERS {sc.Name}: {T65Numbers(sumB)} -> {T65Numbers(sumA)}");
                allB.Add(sumB); allA.Add(sumA);
            }
            Check(anyDrop && allA.KeysBuilt < allB.KeysBuilt, "the prefilter drops keys in the scenes (it is exercised)");
            Console.WriteLine($"  NUMBERS all scenes (before -> after): {T65Numbers(allB)} -> {T65Numbers(allA)}");
            Console.WriteLine("  NUMBERS note: model cost = Stopwatch over the model's collect + parallel build + parallel judge per update (C#, 4 workers), not Burst; fallbacks are not modelled (live counters only)");
        }

        private static string T65Numbers(RouteResult r)
        {
            double st = Math.Max(1, r.Steps);
            double us = r.PhaseTicks * 1e6 / Stopwatch.Frequency / st;
            return $"keys {r.KeysBuilt / st:0.00}/update (mouth {r.MouthBuilds / st:0.00}, route {r.RouteBuilds / st:0.00}), keys/walker {(r.PlannedWalkers > 0 ? (r.PlannedKeys - r.Dropped) / r.PlannedWalkers : 0):0.00}, "
                + $"closed share {(r.KeysBuilt > 0 ? r.Built / r.KeysBuilt : 0):0.000}, dropped {r.Dropped / st:0.00}/update, cost {us:0.0} us/update";
        }

        // C# mirrors of the system's corridor sizes (Systems/AccessClearSystem.cs): 1.8.0 Corridor = header + CorridorPts (two
        // FixedList512Bytes) + FixedList128Bytes lanes; 1.8.1 = the header alone in the per-key list, the payload in its own list
        [StructLayout(LayoutKind.Sequential, Size = 1280)] private struct T65Whole { public uint Frame; public byte Closed; public int Count; }
        [StructLayout(LayoutKind.Sequential, Size = 128)] private struct T65Header { public uint Frame; public byte Closed; }
        [StructLayout(LayoutKind.Sequential, Size = 1152)] private struct T65Body { public int Count; public int Lanes; }

        /// <summary>
        /// JR-T-065a steps 2 / 6: the per-key memory traffic of 1.8.0 vs 1.8.1 in a C# mirror (not Burst; relative numbers only).
        /// 1.8.0: KEYS adds a zeroed 1.28 KB corridor per key, BUILD builds one by value and copies it in, JUDGE copies each of a
        /// walker's corridors out twice. 1.8.1: KEYS sizes the lists uninitialised, BUILD writes the 128 B header in place (the
        /// payload only for a closed corridor), JUDGE reads by reference.
        /// </summary>
        private static void JrT065BenchTests()
        {
            const int keys = 160, walkers = 500, perWalker = 4, rounds = 3000;
            const double closedShare = 0.15;
            var rng = new Random(65002);
            var closed = new bool[keys];
            for (int i = 0; i < keys; i++) closed[i] = rng.NextDouble() < closedShare;
            var wk = new int[walkers * perWalker];
            for (int i = 0; i < wk.Length; i++) wk[i] = rng.Next(keys);
            var whole = new T65Whole[keys];
            var heads = new T65Header[keys];
            var bodies = new T65Body[keys];
            long sum0 = 0, sum1 = 0;
            T65Whole BuildWhole(int i) { var c = default(T65Whole); c.Frame = (uint)i; c.Closed = (byte)(closed[i] ? 1 : 0); c.Count = closed[i] ? 12 : 0; return c; }
            // warm up both
            for (int w = 0; w < 2; w++) { sum0 += Old(); sum1 += New(); }
            var sw = Stopwatch.StartNew();
            for (int n = 0; n < rounds; n++) sum0 += Old();
            double oldUs = sw.Elapsed.TotalMilliseconds * 1000.0 / rounds;
            sw.Restart();
            for (int n = 0; n < rounds; n++) sum1 += New();
            double newUs = sw.Elapsed.TotalMilliseconds * 1000.0 / rounds;
            Console.WriteLine($"  NUMBERS step 2/6 C# mirror ({keys} keys, {walkers} walkers x {perWalker} keys, closed share {closedShare:0.00}): per update 1.8.0 {oldUs:0.0} us -> 1.8.1 {newUs:0.0} us (corridor bytes moved per key {Marshal.SizeOf<T65Whole>() * (2 + 2.0 * walkers * perWalker / keys):0} -> {Marshal.SizeOf<T65Header>() + closedShare * Marshal.SizeOf<T65Body>():0})");
            Check(sum0 == sum1, "the mirror computes the same result both ways");
            Check(newUs < oldUs, $"the header / payload split with reference reads moves less memory per update than 1.8.0's copies ({newUs:0.0} < {oldUs:0.0} us)");

            long Old()
            {
                int count = 0;
                for (int i = 0; i < keys; i++) whole[count++] = default;   // KEYS: m_Built.Add(default)
                for (int i = 0; i < keys; i++) { T65Whole c = BuildWhole(i); whole[i] = c; }   // BUILD: return by value, stored
                long s = 0;
                for (int i = 0; i < wk.Length; i++)
                {
                    T65Whole a = whole[wk[i]];   // JUDGE: Get (anyClosed scan)
                    if (a.Closed != 0) { T65Whole b = whole[wk[i]]; s += b.Count + b.Frame; }   // Get again for the closed one
                }
                return s;
            }
            long New()
            {
                for (int i = 0; i < keys; i++)
                {
                    ref T65Header h = ref heads[i];
                    h = default;
                    h.Frame = (uint)i;
                    h.Closed = (byte)(closed[i] ? 1 : 0);
                    if (closed[i]) { ref T65Body b = ref bodies[i]; b.Count = 12; }
                }
                long s = 0;
                for (int i = 0; i < wk.Length; i++)
                {
                    ref T65Header h = ref heads[wk[i]];
                    if (h.Closed != 0) s += bodies[wk[i]].Count + h.Frame;
                }
                return s;
            }
        }

        private static void JrT065RepoTests()
        {
            string root = RepoRoot();
            string raw = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs"));
            string sys = T59Flat(raw);
            string core = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "CorridorReach.cs"));
            Check(!core.Contains("using Unity") && !core.Contains("unsafe") && !core.Contains("new "), "Core CorridorReach: pure C#, no Unity, no unsafe, no allocation");
            // step 2: header / payload
            int iCor = raw.IndexOf("private struct Corridor\n", StringComparison.Ordinal);
            if (iCor < 0) iCor = raw.IndexOf("private struct Corridor\r\n", StringComparison.Ordinal);
            int iCorEnd = iCor > 0 ? raw.IndexOf("\n        }\n", iCor, StringComparison.Ordinal) : -1;
            string corBody = iCor > 0 && iCorEnd > iCor ? raw.Substring(iCor, iCorEnd - iCor) : "";
            Check(corBody.Length > 0 && !corBody.Contains("CorridorPts") && !corBody.Contains("FixedList") && sys.Contains("private struct CorridorBody")
                && sys.Contains("public CorridorPts Pts;") && sys.Contains("public FixedList128Bytes<Entity> Lanes;"),
                "step 2: the corridor header holds no point / lane lists; the payload (points, heights, lanes) is its own struct");
            Check(!sys.Contains("m_Built.Add(default)") && !sys.Contains("m_Fresh.Add(default)") && !sys.Contains("m_FreshFlag.Add(0)") && sys.Contains("m_Built.ResizeUninitialized(n);")
                && sys.Contains("m_Bodies.ResizeUninitialized(n);") && sys.Contains("m_Fresh.ResizeUninitialized(n);") && sys.Contains("m_FreshFlag.ResizeUninitialized(n);"),
                "step 2: no Add(default) per key; the lists sized once, uninitialised");
            Check(sys.Contains("ref Corridor cor = ref At(m_Built, i);") && sys.Contains("ref CorridorBody body = ref At(m_Bodies, i);") && sys.Contains("m_FreshFlag[i] = 0;")
                && sys.Contains("public void BuildCorridor(Entity access, in MouthStatic s, bool track, ref WhySink why, ref Corridor cor, ref CorridorBody body)")
                && sys.Contains("public void BuildRoute(Entity car, ref Corridor cor, ref CorridorBody body)"),
                "step 2: BUILD writes every slot's header and fresh flag in place (no by-value corridor)");
            int iJ = sys.IndexOf("public Judgement Judge(ref WalkerPlan w", StringComparison.Ordinal);
            int iJe = iJ > 0 ? sys.IndexOf("public bool ReadAccesses(", iJ, StringComparison.Ordinal) : -1;
            string judge = iJ > 0 && iJe > iJ ? sys.Substring(iJ, iJe - iJ) : "";
            Check(judge.Length > 0 && judge.Contains("ref Corridor cor = ref At(built, x);") && judge.Contains("ref CorridorBody body = ref At(bodies, x);")
                && judge.IndexOf("ref CorridorBody body = ref At(bodies, x);", StringComparison.Ordinal) > judge.IndexOf("if (cor.Closed == 0)", StringComparison.Ordinal)
                && !judge.Contains("Get(") && judge.Split("keyIndex.TryGetValue(").Length - 1 == 1,
                "step 2: JUDGE reads each corridor by reference, the payload only for a closed one; one key-index probe per key");
            Check(sys.Contains("public static unsafe ref T At<T>(NativeArray<T> a, int x)") && sys.Contains("UnsafeUtility.ArrayElementAsRef<T>("), "ref access through UnsafeUtility.ArrayElementAsRef");
            Check(sys.Contains("body.Clear();") && sys.Split("cor = default;").Length - 1 >= 2, "a closed corridor's payload is cleared before it is sampled; the header zeroed per build");
            // step 1: the prefilter
            int iA = sys.IndexOf("private struct AssembleJob", StringComparison.Ordinal);
            int iAe = iA > 0 ? sys.IndexOf("private struct CacheJob", iA, StringComparison.Ordinal) : -1;
            string asm = iA > 0 && iAe > iA ? sys.Substring(iA, iAe - iA) : "";
            Check(asm.Contains("Prefilter(ref p)") && asm.Contains("CorridorReach.Radius(m_MaxHalf.Value)") && asm.Contains("CorridorReach.Drop(true, false, open, way, beyond)")
                && asm.Contains("bool isMouth = ((p.Mouth >> k) & 1ul) != 0;") && asm.Contains("kept.Add(a);"),
                "step 1: ASSEMBLE drops mouth keys through Core CorridorReach (route keys always kept, order kept)");
            Check(asm.Contains("if (mouth != 0 && w.Person != m_WhyWalker) Prefilter(ref p);"), "step 1: the tracked readout walker keeps every key");
            Check(sys.Contains("public bool WayClearOf(Entity walkLane, float x, float y, float len, bool walkerIsBlocker, in LaneAccs la, bool hasLa)") && sys.Contains("CorridorReach.WayClear(")
                && sys.Contains("public static bool Beyond(in Curve ac, ref RoutePts r, float radius)") && sys.Contains("CorridorReach.Outside("),
                "step 1: the stop span over every overlap of the walker's lane and the access curve's control-point box");
            Check(sys.Contains("private struct MaxHalfJob : IJobChunk") && sys.Contains("private struct BlockedJob : IJobChunk") && sys.Contains("ComponentType.ReadOnly<CarData>(), ComponentType.ReadOnly<ObjectGeometryData>()"),
                "step 1: the largest car prefab half and the walkers that are a car's blocker read per update");
            Check(sys.Contains("public void RouteOf(ref WalkerPlan w, out RoutePts r, out float tp, out float endRun)") && sys.Contains("RouteOf(ref w, out RoutePts r, out float tp, out float endRun);"),
                "the walker's route samples in one place (JUDGE and the prefilter; step 3's seam)");
            // step 6: serial phases
            int iK = sys.IndexOf("private struct KeyJob", StringComparison.Ordinal);
            int iKe = iK > 0 ? sys.IndexOf("private struct BuildJob", iK, StringComparison.Ordinal) : -1;
            string kj = iK > 0 && iKe > iK ? sys.Substring(iK, iKe - iK) : "";
            Check(kj.Length > 0 && kj.Contains("if (!m_KeyIndex.TryAdd(key, m_Keys.Length)) continue;") && !kj.Contains("HasComponent(") && !kj.Contains("Add(AccessClearCounts.")
                && kj.Contains("ref WalkerPlan p = ref At(plans, slot);"),
                "step 6: KEYS per key: one hash probe, the classification and two adds (no component read, no counter, no plan copy)");
            Check(sys.Contains("private struct PaveJob : IJobParallelForDefer") && sys.Contains("private bool PaveOf(int i, out Accesses acc)") && !sys.Contains("private bool PaveAccesses(")
                && sys.Contains("if (m_PaveClaim.TryAdd(pave, 1))") && sys.Contains("private struct PaveCacheJob : IJob"),
                "step 6: B2's pavement spans read in a parallel phase (the first claim per lane = 1.8.0's miss), APPLY only reads them");
            // step 0 counters, from the system
            Check(sys.Contains("Add(AccessClearCounts.PlannedWalkers, 1);") && sys.Contains("Add(AccessClearCounts.PlannedKeys, accs.Length);") && sys.Contains("Add(AccessClearCounts.KeysClosed, 1);")
                && sys.Contains("Add(AccessClearCounts.PrefilterDropped, dropped);") && sys.Contains("if (s.Route.Length == 0) CountFallback(access, hasLane, in al2, in s);"),
                "step 0: keys per planned walker, keys closed, prefilter drops and the static walk's fallbacks counted");
        }
    }
}
