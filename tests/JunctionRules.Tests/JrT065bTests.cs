// JR-T-065b (1.8.1): the walker corridor work of AccessClearSystem, part B. Step 3 (the ONE behaviour change of 1.8.1, owner
// 28 Nov): a mouth corridor built at frame F is served from that build at F + 1 (AccessCorridor.ReuseFrames = 2) instead of being
// rebuilt; never across a net change, a load or the sweep (the static caches' drop); ReuseFrames = 1 is 1.8.0. Steps 4 / 5 (pure
// performance): one feeder search per access per update, cached car-lane flags, cheapest filters first. These tests: Core
// CorridorPlan reuse rules (age cap, invalidation), the offline model sliced like the system (16 update slices, cars stepping one
// frame) with and without reuse, the readout's build frame, and repo pins.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static void JrT065bCoreTests()
        {
            Check(AccessCorridor.ReuseFrames == 2, "AccessCorridor.ReuseFrames = 2 (a constant, owner 28 Nov: a corridor serves at most 2 frames)");
            // the age cap: built at F, reused at F + 1 only
            Check(!CorridorPlan.Reusable(true, true, true, 1000u, 1000u, 2), "age 0 (the same frame) never reuses (the key is built once per update anyway)");
            Check(CorridorPlan.Reusable(true, true, true, 1001u, 1000u, 2), "age 1 reuses at ReuseFrames 2");
            Check(!CorridorPlan.Reusable(true, true, true, 1002u, 1000u, 2) && !CorridorPlan.Reusable(true, true, true, 1016u, 1000u, 2), "age 2 and more never reuse at ReuseFrames 2");
            Check(!CorridorPlan.Reusable(true, true, true, 999u, 1000u, 2), "a build frame after the update (frame counter reset) never reuses");
            Check(CorridorPlan.Reusable(true, true, true, 0u, uint.MaxValue, 2), "the age wraps with the frame counter (unsigned difference)");
            bool r1 = true;
            for (uint age = 0; age < 40; age++) r1 &= !CorridorPlan.Reusable(true, true, true, 5000u + age, 5000u, 1) && !CorridorPlan.Reusable(true, true, true, 5000u + age, 5000u, 0);
            Check(r1, "ReuseFrames 1 (or less) never reuses at any age: 1.8.0's path");
            Check(CorridorPlan.Reusable(true, true, true, 1002u, 1000u, 3) && !CorridorPlan.Reusable(true, true, true, 1003u, 1000u, 3), "the cap is ReuseFrames - 1 frames of age (3 would allow age 2)");
            Check(!CorridorPlan.Reusable(true, false, true, 1001u, 1000u, 2) && !CorridorPlan.Reusable(true, true, false, 1001u, 1000u, 2),
                "route keys (a car's own corridor, the route cap's order) are never reused, either side");
            Check(!CorridorPlan.Reusable(false, true, true, 1001u, 1000u, 2), "never when reuse is not allowed this update");
            Check(CorridorPlan.CarGone(true, false) && !CorridorPlan.CarGone(true, true) && !CorridorPlan.CarGone(false, false) && !CorridorPlan.CarGone(false, true),
                "a closed corridor whose car no longer exists is rebuilt; an open one has no car to lose");
            // invalidation: reuse is allowed exactly when the static caches are kept (net change: this update and the next, load, sweep)
            bool inv = true;
            for (int b = 0; b < 32; b++)
            {
                bool moved = (b & 1) != 0, dropNext = (b & 2) != 0, loaded = (b & 4) != 0, sweep = (b & 8) != 0, alive = (b & 16) != 0;
                bool drop = CorridorPlan.Invalidate(moved, dropNext, loaded, sweep) || !alive;
                bool allowed = CorridorPlan.ReuseAllowed(drop);
                inv &= allowed == (!moved && !dropNext && !loaded && !sweep && alive);
            }
            Check(inv, "reuse allowed <=> no generation change this or last update, no load, no sweep, watcher alive (the static caches' own drop)");
            // a net change between F and F + 1: the watcher bumps the generation at ModificationEnd before F + 1's simulation, so F + 1
            // sees moved = true and drops; F + 2 drops again (dropNext) and its age to F would be 2 anyway
            uint gen = 7; uint seen = 7; bool dn = false;
            bool AllowedAt(uint g, ref uint s, ref bool d) { bool m = g != s; bool drop = CorridorPlan.Invalidate(m, d, false, false); d = m; s = g; return CorridorPlan.ReuseAllowed(drop); }
            bool f0 = AllowedAt(gen, ref seen, ref dn);
            gen++;   // a net change after F's update
            bool f1 = AllowedAt(gen, ref seen, ref dn), f2 = AllowedAt(gen, ref seen, ref dn), f3 = AllowedAt(gen, ref seen, ref dn);
            Check(f0 && !f1 && !f2 && f3, "never across a net change: the update after a generation bump and the one after that rebuild every key");
            // the readout's reuse flag
            Check(!PavementRoute.ReusedRow(1000u, 1000u) && PavementRoute.ReusedRow(999u, 1000u) && !PavementRoute.ReusedRow(0u, 1u) && PavementRoute.ReusedRow(0u, 2u),
                "readout: a corridor built before the walker's update is reused (frame 0 is recorded as 1)");
            var ro = new PavementRoute.WalkerReadout { Walker = 1, Frame = 1001 };
            ro.Corridors.Add(new PavementRoute.CorridorRow { Kind = PavementRoute.Kind.Mouth, Access = 5, BuiltFrame = 1000, Reused = true });
            ro.Corridors.Add(new PavementRoute.CorridorRow { Kind = PavementRoute.Kind.Mouth, Access = 6, BuiltFrame = 1001 });
            string json = ro.Json();
            Check(json.Contains("\"builtFrame\":1000,\"reused\":true") && json.Contains("\"builtFrame\":1001") && json.Split("\"reused\"").Length == 2,
                "readout JSON: every corridor states its build frame, a reused one says so");
            Check(PavementRoute.Notes(ro).Any(n => n.Contains("reused from frame 1000")), "readout notes: the reused corridor named with its build frame");
            var cc = new long[AccessClearCounts.Count];
            cc[AccessClearCounts.ReuseHits] = 9;
            Check(AccessClearCounts.Format(cc, true).Contains(", reused 9"), "the log line counts reused corridors");
        }

        /// <summary>
        /// JR-T-065b step 3: the offline model sliced like the system (one model step per frame, the walkers of slice frame % 16
        /// updated). Unsliced, ReuseFrames 2 never reuses (16 frames between updates): every earlier row stays. Sliced: ReuseFrames 1
        /// and ReuseFrames 2 with a net change every frame have the same trace; ReuseFrames 2 differs from 1 only after a judgement a
        /// reused corridor decided (differs from a fresh build of the same frame); the per-update numbers before / after.
        /// </summary>
        private static void JrT065bSceneTests()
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
            const float seconds = 120f;
            const int cap = AccessCorridor.MaxRouteBuildsPerFrame;
            var all1 = new RouteResult(); var all2 = new RouteResult();
            int scenesDiff = 0, decidedAll = 0;
            var results = new (string Name, RouteResult R1, RouteResult R2, List<string> T1, List<string> T2, List<string> T2Drop, List<string> Decided, List<string> U0, List<string> U2, RouteResult Shift)[scenes.Length];
            Parallel.For(0, scenes.Length, new ParallelOptions { MaxDegreeOfParallelism = 3 }, si =>
            {
                var f = scenes[si];
                RouteScene sc = f.Make();
                var t1 = new List<string>(); var t2 = new List<string>(); var t2d = new List<string>(); var dec = new List<string>();
                var u0 = new List<string>(); var u2 = new List<string>();
                RouteResult r1 = RouteRun(sc, f.Seed, f.Ver, seconds, ModePhasedFiltered, cap, t1, f.Finder, 16, 1);
                RouteResult r2 = RouteRun(sc, f.Seed, f.Ver, seconds, ModePhasedFiltered, cap, t2, f.Finder, 16, AccessCorridor.ReuseFrames, null, x => { lock (dec) dec.Add(x); });
                RouteRun(sc, f.Seed, f.Ver, seconds, ModePhasedFiltered, cap, t2d, f.Finder, 16, AccessCorridor.ReuseFrames, _ => true);
                // unsliced (every earlier row): ReuseFrames 2 = the default path (16 frames between updates, age never 1)
                RouteRun(sc, f.Seed, f.Ver, 60f, ModePhasedFiltered, cap, u0, f.Finder);
                RouteRun(sc, f.Seed, f.Ver, 60f, ModePhasedFiltered, cap, u2, f.Finder, 1, AccessCorridor.ReuseFrames);
                // the timing reference: ReuseFrames 1 with every walker one update slice later (the same kind of 1-frame shift)
                RouteResult rs = RouteRun(sc, f.Seed, f.Ver, seconds, ModePhasedFiltered, cap, null, f.Finder, 16, 1, null, null, 1);
                results[si] = (sc.Name, r1, r2, t1, t2, t2d, dec, u0, u2, rs);
            });
            bool anyHit = false;
            double dEnt = 0, dEntShift = 0, dHold = 0, dHoldShift = 0;
            int kVerdict = 0, kKey = 0, kLimit = 0, kOther = 0;
            foreach (var x in results)
            {
                Check(x.U0.SequenceEqual(x.U2), $"JR-T-065b {x.Name}: unsliced runs (all earlier rows) never reuse: ReuseFrames 2 trace = default trace");
                Check(x.T1.SequenceEqual(x.T2Drop), $"JR-T-065b {x.Name}: sliced, a net change every frame (the static caches dropped) = no reuse: trace equals ReuseFrames 1");
                if (x.R2.ReuseHits > 0) anyHit = true;
                int k = 0; while (k < x.T1.Count && k < x.T2.Count && x.T1[k] == x.T2[k]) k++;
                bool same = k == x.T1.Count && k == x.T2.Count;
                string firstDiff = same ? "-" : $"line {k}: {(k < x.T1.Count ? x.T1[k] : "-")} | {(k < x.T2.Count ? x.T2[k] : "-")}";
                // the first diff's step never precedes the first reuse-decided judgement's step
                int Step(string line) { int i = line.IndexOfAny(new[] { '/', ':' }); return i > 0 && int.TryParse(line.Substring(0, i), out int v) ? v : -1; }
                int firstDecided = x.Decided.Count > 0 ? x.Decided.Select(Step).Min() : int.MaxValue;
                int diffStep = same ? int.MaxValue : Step(k < x.T1.Count ? x.T1[k] : x.T2[k]);
                Check(same || (x.Decided.Count > 0 && diffStep >= firstDecided),
                    $"JR-T-065b {x.Name}: ReuseFrames 2 differs from 1 only after a judgement a reused corridor decided (first diff step {(same ? "-" : diffStep.ToString())}, first decided step {(x.Decided.Count > 0 ? firstDecided.ToString() : "-")})");
                if (!same) scenesDiff++;
                decidedAll += x.Decided.Count;
                // what each reuse-decided judgement changed: the verdict (a hold starts / ends one walker update later or earlier),
                // which closing corridor wins (key), or only the hold edge (the car 1 frame back: centimetres)
                int sv = 0, sk = 0, sl = 0, so = 0;
                foreach (string d in x.Decided)
                {
                    string[] h = d.Split('|');
                    string[] a = h[0].Split(' '), b = h[1].Trim().Split(' ');
                    // a: "<step>:", "fresh", verdict, "key", key, "limit", l ; b: "reused", verdict, "key", key, "limit", l
                    if (a[2] != b[1]) sv++;
                    else if (a[4] != b[3]) sk++;
                    else if (a[6] != b[5]) sl++;
                    else so++;
                }
                kVerdict += sv; kKey += sk; kLimit += sl; kOther += so;
                dEnt += Math.Abs(x.R2.EnteredAll - x.R1.EnteredAll); dEntShift += Math.Abs(x.Shift.EnteredAll - x.R1.EnteredAll);
                dHold += Math.Abs(x.R2.Holds.Sum() - x.R1.Holds.Sum()); dHoldShift += Math.Abs(x.Shift.Holds.Sum() - x.R1.Holds.Sum());
                string b1 = T59Behaviour(x.R1), b2 = T59Behaviour(x.R2);
                Console.WriteLine($"  REUSE {x.Name}: hits {x.R2.ReuseHits / x.R2.Steps:0.00}/update ({x.R2.ReusedClosed} closed), reuse-decided judgements {x.Decided.Count}, trace {(same ? "identical" : "first diff " + firstDiff)}");
                if (b1 != b2) Console.WriteLine($"    R1 {b1}\n    R2 {b2}\n    R1 one slice later {T59Behaviour(x.Shift)}");
                Console.WriteLine($"    reuse-decided: verdict {sv}, key {sk}, hold edge only {sl}, other {so}");
                foreach (var d in x.Decided.Take(3)) Console.WriteLine($"    decided {d}");
                Console.WriteLine($"  NUMBERS65b {x.Name}: R1 {T65bNumbers(x.R1)} -> R2 {T65bNumbers(x.R2)}");
                all1.Add(x.R1); all2.Add(x.R2);
            }
            Check(anyHit && all2.KeysBuilt < all1.KeysBuilt,
                "ReuseFrames 2 reuses mouth keys in the sliced scenes and builds fewer keys");
            Check(all2.RouteBuilds > 0 || all1.RouteBuilds == 0, "route keys are still built (never reused)");
            Console.WriteLine($"  REUSE all scenes: reuse-decided judgements: verdict {kVerdict}, key {kKey}, hold edge only {kLimit}, other {kOther}; |entered occupied| change R2 vs R1 {dEnt} (timing reference, R1 one slice later: {dEntShift}), |holds| {dHold} ({dHoldShift})");
            Check(dEnt <= 2 * dEntShift + 10 && dHold <= 2 * dHoldShift + 10,
                $"ReuseFrames 2 moves the safety rows (entered occupied, holds) no more than shifting every walker by one update slice does (x2 + 10): {dEnt} vs {dEntShift}, {dHold} vs {dHoldShift}");
            Console.WriteLine($"  NUMBERS65b all scenes sliced (ReuseFrames 1 -> 2): {T65bNumbers(all1)} -> {T65bNumbers(all2)}; {scenesDiff} of {scenes.Length} scenes' traces differ, {decidedAll} reuse-decided judgements");
            Console.WriteLine("  NUMBERS65b note: per update = per frame (one slice of walkers); cost = Stopwatch over collect + build + judge (C#, 4 workers), not Burst; fallbacks are not modelled (live counters only)");
        }

        private static string T65bNumbers(RouteResult r)
        {
            double st = Math.Max(1, r.Steps);
            double us = r.PhaseTicks * 1e6 / Stopwatch.Frequency / st;
            return $"built {r.KeysBuilt / st:0.000}/update (mouth {r.MouthBuilds / st:0.000}, route {r.RouteBuilds / st:0.000}), keys/walker {(r.PlannedWalkers > 0 ? (r.PlannedKeys - r.Dropped) / r.PlannedWalkers : 0):0.00}, "
                + $"closed share {(r.KeysBuilt + r.ReuseHits > 0 ? (r.Built + r.ReusedClosed) / (r.KeysBuilt + r.ReuseHits) : 0):0.000}, reuse {r.ReuseHits / st:0.000}/update, cost {us:0.0} us/update";
        }

        /// <summary>JR-T-065b steps 4 + 5: the identical cuts (fallback sharing, lookup order, cached access flags).</summary>
        private static void JrT065bLookupTests()
        {
            // step 5 (b): the cached access-overlap mask equals the per-overlap read for every buffer it is usable on
            var rng = new Random(65_005);
            bool maskOk = true, beltOk = true;
            for (int t = 0; t < 4000; t++)
            {
                int len = rng.Next(0, 90);
                var flags = new bool[len];
                for (int k = 0; k < len; k++) flags[k] = rng.Next(4) == 0;
                ulong mask = 0; bool valid = len <= CorridorPlan.MaskOverlaps;
                if (valid) for (int k = 0; k < len; k++) mask = CorridorPlan.WithBit(mask, k, flags[k]);
                bool usable = CorridorPlan.MaskUsable(valid, len, len);
                if (usable != (len <= 64)) maskOk = false;
                if (usable) for (int k = 0; k < len; k++) if (CorridorPlan.MaskBit(mask, k) != flags[k]) maskOk = false;
                int live = len + rng.Next(1, 3) * (rng.Next(2) == 0 ? -1 : 1);
                if (CorridorPlan.MaskUsable(valid, len, live)) beltOk = false;   // buffer length changed: read the lanes
                if (CorridorPlan.MaskUsable(false, len, len)) beltOk = false;    // no mask read (no buffer / not computed)
            }
            Check(maskOk, "step 5: LaneAccs.AccessMask bit k = overlap k is a SideConnection car lane, for every buffer of at most 64 overlaps");
            Check(beltOk, "step 5: the mask is used only when it was complete and the live overlap buffer has the length it was read from");
            Check(!CorridorPlan.MaskBit(ulong.MaxValue, 64) && !CorridorPlan.MaskBit(ulong.MaxValue, -1) && CorridorPlan.WithBit(0, 64, true) == 0, "step 5: out-of-range bits never read or written");

            // step 5 (a): an overlap access (IsAccess = AccessOverlap) is always a car lane, so its mouth bit needs no CarLane lookup
            bool impl = true;
            foreach (bool road in new[] { false, true }) foreach (bool merge in new[] { false, true }) foreach (bool car in new[] { false, true })
                foreach (uint f in new uint[] { 0u, AccessCrossing.SideConnection, ~0u, ~AccessCrossing.SideConnection })
                    if (AccessClear.AccessOverlap(road, merge, car, f) && !(car && AccessCrossing.IsAccessLane(f))) impl = false;
            Check(impl, "step 5: AccessOverlap => car lane with SideConnection (the lane-cache accesses' mouth bit is the old lookup's answer)");

            // step 5 (c): FindFallback's box test is a pure conjunction; any order of its three tests keeps every decision
            bool order = true;
            for (int m = 0; m < 8; m++)
            {
                bool parked = (m & 1) != 0, cand = (m & 2) != 0, takes = (m & 4) != 0;
                bool oldSkip = parked || !cand || !takes, newSkip = !takes || parked || !cand;
                if (oldSkip != newSkip) order = false;
            }
            Check(order, "step 5: Takes first in the fallback box loop = same skip decision for every car");
        }

        private static void JrT065bRepoTests()
        {
            string root = RepoRoot();
            string raw = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs"));
            string sys = T59Flat(raw);
            string plan = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "CorridorPlan.cs"));
            Check(plan.Contains("public static bool Reusable(bool allowed, bool wasMouth, bool isMouth, uint frame, uint built, int reuseFrames)")
                && plan.Contains("public static bool ReuseAllowed(bool drop) => !drop;") && plan.Contains("public static bool CarGone(bool closed, bool carExists) => closed && !carExists;"),
                "Core CorridorPlan: the reuse rules (age cap, allowed, car gone)");
            Check(sys.Contains("bool drop = CorridorPlan.Invalidate(moved, m_DropNext, m_Loaded, sweep) || !useStatic;") && sys.Contains("bool reuse = CorridorPlan.ReuseAllowed(drop);"),
                "step 3: reuse allowed by the static caches' own drop (generation, load, sweep, watcher dead)");
            Check(sys.Contains("(m_KeyIndex, m_PrevKeyIndex) = (m_PrevKeyIndex, m_KeyIndex);") && sys.Contains("(m_Built, m_PrevBuilt) = (m_PrevBuilt, m_Built);") && sys.Contains("(m_Bodies, m_PrevBodies) = (m_PrevBodies, m_Bodies);"),
                "step 3: the last update's build lists are the reuse source (swapped, not copied)");
            Check(sys.Contains("if (hit && m_Reuse && Reused(key, ref cor, ref body)) return;"), "step 3: only a mouth key with a fresh static entry (curve bit-equal) may be reused");
            Check(sys.Contains("CorridorPlan.Reusable(true, prev.Route == 0, true, m_Frame, prev.Frame, AccessCorridor.ReuseFrames)") && sys.Contains("CorridorPlan.CarGone(prev.Closed != 0, prev.Closed == 0 || m_CarData.HasComponent(prev.Car))"),
                "step 3: the age cap and the car-exists check on the previous build");
            Check(sys.Contains("Add(AccessClearCounts.ReuseHits, 1);") && sys.Contains("Built = cor.Frame,") && sys.Contains("BuiltFrame = c.Built, Reused = PavementRoute.ReusedRow(c.Built, rec.Frame),"),
                "step 3: reuse counted; the readout states each corridor's build frame");
            string dev = File.ReadAllText(Path.Combine(root, "DEVIATIONS.md"));
            Check(dev.Contains("JR-T-065b") && dev.Contains("ReuseFrames"), "DEVIATIONS.md: the 1.8.1 reuse documented");
            // step 4: one feeder search per access per update, shared by every walker (KEYS dedup; FindFallback only from the mouth finder)
            Check(sys.Contains("if (!m_KeyIndex.TryAdd(key, m_Keys.Length)) continue;") && System.Text.RegularExpressions.Regex.Matches(raw, @"FindFallback\(").Count == 2,
                "step 4: each access key is built once per update for all its walkers, so its fallback feeder search runs once");
            Check(sys.Contains("if (s.Route.Length == 0)") && sys.Contains("return FindFallback(access, in s, ref found, read, track, ref why);"),
                "step 4: the route walk itself is unchanged (a correct walk would change behaviour: owner ruling needed)");
            // step 5
            Check(sys.Contains("if (!Takes(f, access) || m_ParkedCarData.HasComponent(f) || !Candidate(f, out CarData data, out float front, out float back)) continue;"),
                "step 5: fallback box loop tests Takes before ParkedCar / Candidate (no counter between)");
            Check(sys.Contains("int laneAccs = accs.Length;") && sys.Contains("if (k < laneAccs || m_CarLaneData.HasComponent(accs[k])) mouth |= 1ul << k;"),
                "step 5: mouth bits of the lane-cache accesses without a lookup; near accesses keep it");
            Check(sys.Contains("bool useMask = hasLa && CorridorPlan.MaskUsable(la.MaskValid != 0, la.Overlaps, ov.Length);") && sys.Contains("bool access = useMask ? CorridorPlan.MaskBit(la.AccessMask, k)"),
                "step 5: WayClearOf reads the lane cache's access mask when it matches the live buffer");
            Check(sys.Contains("if (ov.Length <= CorridorPlan.MaskOverlaps)") && sys.Contains("la.MaskValid = 1;"), "step 5: the mask is computed in the lane read for buffers of at most 64 overlaps");
        }
    }
}
