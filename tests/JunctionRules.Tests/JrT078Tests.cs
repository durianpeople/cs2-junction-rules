// JR-T-078 (1.11.4, PURE PERFORMANCE): B2 AccessClearSystem CPU work. Step 0: counters (updates on / off, walkers per update,
// phase times on sampled updates, planned / built / closed per sim frame) and a truthful setting label. Later steps: scheduling,
// the live-access gate (with its shadow check) and the dense lane table. Every hold, release and judgement must equal 1.11.2's.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static void JrT078CountTests()
        {
            Check(AccessClearCounts.UpdatesOn == AccessClearCounts.ReuseHits + 1 && AccessClearCounts.UpdatesOff == 68 && AccessClearCounts.UpdateWalkers == 69
                && AccessClearCounts.TimeSamples == 70 && AccessClearCounts.TimePre == 71 && AccessClearCounts.TimeTotal == 78,
                "JR-T-078 slots appended after ReuseHits (1.11.2's slots unchanged)");
            var d = new long[AccessClearCounts.Count];
            Check(AccessClearCounts.Format(d, true).EndsWith("(keep accesses clear: on)") && AccessClearCounts.Format(d, false).EndsWith("(keep accesses clear: off, counting only)"),
                "label: no update counted = the live setting");
            d[AccessClearCounts.UpdatesOff] = 5;
            Check(AccessClearCounts.Format(d, true).EndsWith("(keep accesses clear: off, counting only)"), "label: off updates only = off, whatever the setting at log time");
            d[AccessClearCounts.UpdatesOff] = 0; d[AccessClearCounts.UpdatesOn] = 5;
            Check(AccessClearCounts.Format(d, false).EndsWith("(keep accesses clear: on)"), "label: on updates only = on");
            d[AccessClearCounts.UpdatesOff] = 3;
            string mixed = AccessClearCounts.Format(d, true);
            Check(mixed.EndsWith("(keep accesses clear: on 5 / off 3 updates; off = counting only)") && mixed.Contains("counting only"), "label: a toggle inside the interval names both: " + mixed);
            Check(AccessClearCounts.Perf(new long[AccessClearCounts.Count], 600) == "", "perf: nothing without counted updates");
            var p = new long[AccessClearCounts.Count];
            p[AccessClearCounts.UpdatesOn] = 4; p[AccessClearCounts.UpdateWalkers] = 1000;
            p[AccessClearCounts.TimeSamples] = 2;
            for (int i = AccessClearCounts.TimePre; i <= AccessClearCounts.TimeTotal; i++) p[i] = 20 * (i - AccessClearCounts.TimePre + 1);
            p[AccessClearCounts.PlannedKeys] = 1500; p[AccessClearCounts.CorridorsBuilt] = 600; p[AccessClearCounts.KeysClosed] = 3;
            string perf = AccessClearCounts.Perf(p, 300);
            Check(perf == ", per update: walkers 250, us pre/asm/key/build/judge/apply/pave/total 10/20/30/40/50/60/70/80 (2 sampled), per frame: planned 5, built 2, closed 0.01",
                "perf segment: " + perf);
            Check(AccessClearCounts.Format(p, true, 300).Contains(perf + " (keep accesses clear: on)") && !AccessClearCounts.Format(p, true).Contains("per frame"),
                "the segment sits before the label on the one line; no frames = no per-frame part");
            p[AccessClearCounts.TimeSamples] = 0;
            Check(!AccessClearCounts.Perf(p, 0).Contains("us "), "no sampled update = no times");
        }

        private static void JrT078RepoTests()
        {
            string root = RepoRoot();
            string sys = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs"));
            Check(sys.Contains("Body.AddTo(s_Counts, on ? AccessClearCounts.UpdatesOn : AccessClearCounts.UpdatesOff, 1);")
                && sys.Contains("\"settings (B2): people keep building accesses clear changed to \"")
                && sys.Contains("AccessClearCounts.Format(t, LiveRuleOn()) + \" since load\"") && sys.Contains("if (!LiveRuleOn()) notes.Add("),
                "step 0: the label counts on / off updates, a toggle is logged, the summary and readout read the live setting");
            Check(sys.Contains("bool timing = ((frame >> 4) & 15u) == 0u;") && sys.Contains("private struct StampJob : IJob") && sys.Contains("private struct TallyJob : IJob")
                && sys.Contains("AccessClearCounts.Format(d, s_RuleOn, frames)"),
                "step 0: phase stamps on sampled updates, tallied after the chain; the interval's frames on the log line");
            Check(sys.Contains("private const int kBuildBatch = 16;") && sys.Contains("}.Schedule(m_Keys, kBuildBatch, JobHandle.CombineDependencies(h, carPass));"),
                "step 1: the build runs 16 keys a work item (was 1)");
            Check(sys.Contains("private struct LaneWork") && !sys.Contains("private struct LaneJob")
                && sys.Contains("if (w.Valid != 0) m_LaneWork.Run(ref m_B, in w);") && sys.Contains("public LaneWork m_LaneWork;"),
                "step 1: LANES fused into PRE (run per judged walker right after its read; claimed per lane as before)");
            Check(sys.Contains("bool chain = on && walkers > 0;") && sys.Contains("if (chain || whyWalker != Entity.Null)")
                && sys.Contains("m_NoPlans = !chain") && sys.Contains("int planned = m_NoPlans ? 0 : m_HasPlan.Length;"),
                "step 1: the corridor chain is skipped with the rule off or an empty slice; KEYS still clears the why readout (no plans read)");
            Check(sys.Contains("if (!map.IsEmpty) map.Clear();") && sys.Contains("if (!m_Blocked.IsEmpty) m_Blocked.Clear();"),
                "step 1: PrepareJob clears only maps that were used");
            int prep = sys.IndexOf("JobHandle prepared = h;"), pre = sys.IndexOf("h = new PreJob");
            Check(prep > 0 && pre > prep, "step 1: the prefilter inputs (MaxHalf, Blocked) start beside PRE, after PREPARE");
        }

        // ---- step 2: the live-access gate ----

        private static void JrT078GateTests()
        {
            Check(AccessClearCounts.GateSkipped == AccessClearCounts.TimeTotal + 1 && AccessClearCounts.GateWould == 80 && AccessClearCounts.GateMismatch == 81
                && AccessClearCounts.Count == 82, "step 2: gate slots appended after the step 0 slots");
            var d = new long[AccessClearCounts.Count];
            Check(!AccessClearCounts.Format(d, true).Contains("gate "), "no gate numbers = no gate segment (gate off: the 1.11.2 line)");
            d[AccessClearCounts.GateSkipped] = 7;
            Check(AccessClearCounts.Format(d, true).Contains(", gate skipped/would/mismatch 7/0/0"), "gate on: skipped counted on the one line");
            d[AccessClearCounts.GateSkipped] = 0; d[AccessClearCounts.GateWould] = 9; d[AccessClearCounts.GateMismatch] = 1;
            Check(AccessClearCounts.Format(d, true).Contains(", gate skipped/would/mismatch 0/9/1") && AccessClearCounts.Any(d), "shadow: would / mismatch counted; a mismatch alone is worth a log line");
            Check(CorridorPlan.GateModeOf(null) == CorridorPlan.GateOn && CorridorPlan.GateModeOf("") == CorridorPlan.GateOn && CorridorPlan.GateModeOf("1") == CorridorPlan.GateOn
                && CorridorPlan.GateModeOf(" OFF ") == CorridorPlan.GateOff && CorridorPlan.GateModeOf("0") == CorridorPlan.GateOff
                && CorridorPlan.GateModeOf("Shadow") == CorridorPlan.GateShadow, "JR_B2_GATE: off / 0 = off, shadow = shadow, anything else (or unset) = on");
            Check(CorridorPlan.GateName(CorridorPlan.GateOff) == "off" && CorridorPlan.GateName(CorridorPlan.GateOn) == "on" && CorridorPlan.GateName(CorridorPlan.GateShadow).StartsWith("shadow"), "gate names for the settings line");
            float w = 2f * AccessCorridor.OnCrossingSlack + 12f;
            Check(CorridorPlan.PullOutWindow(0f) && CorridorPlan.PullOutWindow(w) && !CorridorPlan.PullOutWindow(-1e-4f) && !CorridorPlan.PullOutWindow(w + 1e-3f)
                && !CorridorPlan.PullOutWindow(float.NaN), "pull-out window = FindPullingOut's bounds [0, 2 slack + 12] (NaN: outside, as its test)");
            int opens = 0;
            for (int m = 0; m < 64; m++)
            {
                bool tr = (m & 1) != 0, va = (m & 2) != 0, hr = (m & 4) != 0, tk = (m & 8) != 0, ob = (m & 16) != 0, po = (m & 32) != 0;
                bool open = CorridorPlan.GateOpen(tr, va, hr, tk, ob, po);
                if (open) opens++;
                if (open && (tr || !va || !hr || tk || ob || po)) { Check(false, "GateOpen opens only for an untracked valid key with route lanes that no car takes, nothing on the access lane, no pull-out"); return; }
            }
            Check(opens == 1, "GateOpen: exactly one of 64 input rows opens (every other input closes it)");
            Check(!CorridorPlan.GateMismatch(false, true, true) && !CorridorPlan.GateMismatch(true, false, false) && CorridorPlan.GateMismatch(true, true, false) && CorridorPlan.GateMismatch(true, false, true),
                "mismatch = an open gate against a closed corridor or a near car");
        }

        /// <summary>
        /// The car pass (marks) against the finder's car tests (TakesRoute, the access lane's objects, the pull-out window), mirrored
        /// from AccessClearSystem (pinned below): random cars with their index ranges at the boundaries (nav 7 / 8 / 9 lanes, the path
        /// element window ei .. ei + 12 at both ends, negative and past-the-end element indices, every path state), and positions at
        /// the reach bound (CorridorReach.Radius +- 1 cm). Every car a 1.11.2 build could find (close or near) keeps its access out of
        /// the gate, inside or outside the radius.
        /// </summary>
        private static void JrT078GateFuzzTests()
        {
            var rnd = new Random(78078);
            const int lanes = 40, access = 7;
            int cases = 0, takers = 0, takersOutside = 0, untaken = 0, opened = 0, wrong = 0, boundary = 0;
            float radius = CorridorReach.Radius(1.2f);
            for (int n = 0; n < 200000; n++)
            {
                // one car: current lane, nav lanes, path from an element index, path state
                int cur = rnd.Next(lanes);
                int navLen = rnd.Next(4) == 0 ? AccessClear.MaxNavLanes - 1 + rnd.Next(3) : rnd.Next(12);
                var nav = Enumerable.Range(0, navLen).Select(_ => rnd.Next(lanes)).ToArray();
                int pathLen = rnd.Next(30);
                var path = Enumerable.Range(0, pathLen).Select(_ => rnd.Next(lanes)).ToArray();
                int ei = rnd.Next(5) == 0 ? rnd.Next(-3, 0) : rnd.Next(5) == 0 ? pathLen + rnd.Next(3) : rnd.Next(Math.Max(1, pathLen));
                if (rnd.Next(3) == 0 && pathLen > 0)
                {
                    // put the access exactly at a window edge (ei + 11 in, ei + 12 out) or a nav edge
                    int edge = ei + PavementRoute.MaxPathElements - 1 + rnd.Next(2);
                    if (edge >= 0 && edge < pathLen) path[edge] = access;
                    if (navLen > 0) nav[Math.Min(navLen - 1, AccessClear.MaxNavLanes - 1 + rnd.Next(2))] = access;
                    boundary++;
                }
                bool pending = rnd.Next(4) == 0, failed = rnd.Next(6) == 0;
                bool hasPathOwner = rnd.Next(8) != 0, hasNav = rnd.Next(8) != 0;
                // its distance from the access box: at the reach bound +- 1 cm, or anywhere
                float dist = rnd.Next(2) == 0 ? radius + (rnd.Next(2) == 0 ? -0.01f : 0.01f) : (float)rnd.NextDouble() * 3f * radius;
                bool outside = dist > radius;
                // the system's TakesRoute (current lane, Takes over nav, path window when not Pending / Failed)
                bool takes = cur == access
                    || (hasNav && nav.Take(Math.Min(navLen, AccessClear.MaxNavLanes)).Contains(access))
                    || (hasPathOwner && !pending && !failed && T78PathHas(path, ei, access));
                // the car pass (CarPassJob): the same lanes, whatever the path state
                var marked = new HashSet<int> { cur };
                if (hasNav) foreach (int l in nav.Take(Math.Min(navLen, AccessClear.MaxNavLanes))) marked.Add(l);
                if (hasPathOwner) for (int k = Math.Max(0, ei); k < Math.Min(pathLen, ei + PavementRoute.MaxPathElements); k++) marked.Add(path[k]);
                bool taken = marked.Contains(access);
                // the access lane's objects and the pull-out window are read by the gate directly from the lanes (the same buffers)
                bool onAccess = cur == access;
                float past = (float)(rnd.NextDouble() * 60.0 - 10.0);
                bool onNext = rnd.Next(5) == 0;
                bool pullOut = onNext && CorridorPlan.PullOutWindow(past);
                bool open = CorridorPlan.GateOpen(false, true, true, taken, onAccess, pullOut);
                // what a 1.11.2 build could find: a taker on a route lane (close or near), anything on the access lane, a pull-out in the window
                bool findable = takes || onAccess || pullOut;
                cases++;
                if (takes) { takers++; if (outside) takersOutside++; }
                if (!taken) untaken++;
                if (open) opened++;
                if (open && findable) wrong++;
            }
            Console.WriteLine($"  JR-T-078 gate fuzz: {cases} cars, {takers} take the access ({takersOutside} beyond the reach radius), {boundary} with the access at an index edge, {untaken} untaken, {opened} gate-open; mismatches {wrong}");
            Check(wrong == 0, "the gate never opens for an access a car could close or stand near (superset), at the index edges and the reach bound");
            Check(takers > 10000 && takersOutside > 1000 && opened > 10000 && boundary > 10000, "the fuzz exercises takers on both sides of the reach bound, the index edges and open gates (not vacuous)");
        }

        private static bool T78PathHas(int[] path, int ei, int lane)
        {
            int end = Math.Min(path.Length, ei + PavementRoute.MaxPathElements);
            for (int k = Math.Max(0, ei); k < end; k++) if (path[k] == lane) return true;
            return false;
        }

        /// <summary>
        /// The offline model (RouteRun) with the gate (ModePhasedGated) against 1.11.2's phased + prefiltered build: every judgement,
        /// hold, event and the route keys equal at caps 1 / 2 / 96 over the JR-T-065 scene fixtures (2 seeds, 300 s each).
        /// </summary>
        private static void JrT078IdentityTests()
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
            int[] caps = { 1, 2, AccessCorridor.MaxRouteBuildsPerFrame };
            double skipped = 0, built = 0;
            int runs = 0;
            foreach (var f in scenes)
            {
                RouteScene sc = f.Make();
                string firstDiff = null;
                var jobs = new List<(int Seed, int Cap)>();
                for (int s = 0; s < 2; s++) foreach (int cap in caps) jobs.Add((f.Seed + s, cap));
                var results = new (List<string> Tb, List<string> Ta, RouteResult B, RouteResult A)[jobs.Count];
                Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = 3 }, j =>
                {
                    var tb = new List<string>(); var ta = new List<string>();
                    RouteResult b = RouteRun(sc, jobs[j].Seed, f.Ver, 300f, ModePhasedFiltered, jobs[j].Cap, tb, f.Finder);
                    RouteResult a = RouteRun(sc, jobs[j].Seed, f.Ver, 300f, ModePhasedGated, jobs[j].Cap, ta, f.Finder);
                    results[j] = (tb, ta, b, a);
                });
                for (int j = 0; j < jobs.Count; j++)
                {
                    var (tb, ta, b, a) = results[j];
                    runs++;
                    if (!tb.SequenceEqual(ta))
                    {
                        int k = 0; while (k < tb.Count && k < ta.Count && tb[k] == ta[k]) k++;
                        firstDiff ??= $"cap {jobs[j].Cap} seed {jobs[j].Seed} line {k}: {(k < tb.Count ? tb[k] : "-")} | {(k < ta.Count ? ta[k] : "-")}";
                    }
                    if (T59Behaviour(b) != T59Behaviour(a) || b.RouteBuilds != a.RouteBuilds || b.RouteCapped != a.RouteCapped || b.PlannedKeys != a.PlannedKeys
                        || b.KeysBuilt != a.KeysBuilt || b.MouthBuilds != a.MouthBuilds)
                        firstDiff ??= $"cap {jobs[j].Cap} seed {jobs[j].Seed}: row / keys differ";
                    if (jobs[j].Cap == AccessCorridor.MaxRouteBuildsPerFrame) { skipped += a.GateSkipped; built += a.MouthBuilds; }
                }
                Check(firstDiff == null, $"JR-T-078 {sc.Name}: the live-access gate changes no judgement, hold, event or key (caps 1 / 2 / {AccessCorridor.MaxRouteBuildsPerFrame}){(firstDiff != null ? " first diff " + firstDiff : "")}");
            }
            Console.WriteLine($"  JR-T-078 identity: {scenes.Length} scenes x 2 seeds x 3 caps = {runs} paired runs; gate skipped {skipped:0} of {built:0} mouth builds at cap {AccessCorridor.MaxRouteBuildsPerFrame}");
            Check(runs == scenes.Length * 6 && skipped > 0, "the gate is exercised in the scenes (it skips mouth searches)");
        }

        private static void JrT078GateRepoTests()
        {
            string root = RepoRoot();
            string sys = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs"));
            // the fuzz mirrors these (TakesRoute and the car pass must keep marking a superset)
            Check(sys.Contains("if (m_CarLaneObjData.TryGetComponent(car, out CarCurrentLane cl) && cl.m_Lane == access) return true;")
                && sys.Contains("int n = math.min(nav.Length, AccessClear.MaxNavLanes);")
                && sys.Contains("if (!m_PathOwnerData.TryGetComponent(car, out PathOwner po) || (po.m_State & (PathFlags.Pending | PathFlags.Failed)) != 0) return false;")
                && sys.Contains("int end = math.min(path.Length, po.m_ElementIndex + PavementRoute.MaxPathElements);"),
                "TakesRoute as mirrored by the fuzz (current lane, first MaxNavLanes nav lanes, path window when not Pending / Failed)");
            Check(sys.Contains("private struct CarPassJob : IJobChunk") && sys.Contains("for (int i = 0; i < lanes.Length; i++) Mark(lanes[i].m_Lane);")
                && sys.Contains("for (int k = 0; k < n; k++) Mark(nav[k].m_Lane);")
                && sys.Contains("int end = math.min(path.Length, ei + PavementRoute.MaxPathElements);") && sys.Contains("for (int k = math.max(0, ei); k < end; k++) Mark(path[k].m_Target);")
                && sys.Contains("All = new[] { ComponentType.ReadOnly<Car>() },"),
                "the car pass marks every car's current lane, nav window and path window (any path state), over every Car");
            Check(sys.Contains("private bool Taken(Entity key) => (uint)key.Index >= (uint)m_Taken.Length || m_Taken[key.Index] == m_TakenStamp;"),
                "an index past the map reads as taken (the gate stays shut)");
            Check(sys.Contains("if (!CorridorPlan.PullOutWindow(past)) continue;") && sys.Contains("if (CorridorPlan.PullOutWindow((no[k].m_CurvePosition.x - nl.TEnd) * nc.m_Length)) return true;"),
                "FindPullingOut and the gate share one window test");
            Check(sys.Contains("bool tracked = m_Track && m_WhyKeys.Contains(key);") && sys.Contains("open = CorridorPlan.GateOpen(tracked, valid, hasRoute, taken, objects, pull);")
                && sys.Contains("if (open && m_GateMode == CorridorPlan.GateOn)") && sys.Contains("m_B.Add(AccessClearCounts.GateWould, 1);")
                && sys.Contains("if (CorridorPlan.GateMismatch(open, cor.Closed != 0, cor.NearCar != Entity.Null)) m_B.Add(AccessClearCounts.GateMismatch, 1);"),
                "BUILD: the gate after reuse (tracked keys always built); shadow builds in full and counts mismatches");
            Check(sys.Contains("bool gate = chain && useStatic && gateMode != CorridorPlan.GateOff;") && sys.Contains("Environment.GetEnvironmentVariable(\"JR_B2_GATE\")")
                && sys.Contains("m_GateMode = gate ? gateMode : CorridorPlan.GateOff,"),
                "the gate runs only with the chain and the static caches; JR_B2_GATE switches it");
        }
    }
}
