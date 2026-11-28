// JR-T-059 (1.6.9, PURE PERFORMANCE): the walker corridor work of AccessClearSystem runs in phases (collect serial -> build
// parallel -> judge parallel -> apply serial) and keeps the static part of each access mouth corridor across updates. Every
// hold, release and judgement must equal 1.6.8's. These tests: Core CorridorPlan (the route cap order, the invalidation), the
// offline model run three ways (eager 2-D model, serial lazy = 1.6.8, phased = 1.6.9) with identical traces, the numbers, and
// repo pins on the system's new structure.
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
        private static void JrT059CoreTests()
        {
            // the route cap: 1.6.8 GetCorridor's branch, in first-encounter order
            int rb = 0;
            Check(CorridorPlan.Classify(true, ref rb, 1) == CorridorPlan.Mouth && rb == 0, "an access lane = its mouth corridor (never counts to the route cap)");
            Check(CorridorPlan.Classify(false, ref rb, 1) == CorridorPlan.Route && rb == 1 && CorridorPlan.Classify(false, ref rb, 1) == CorridorPlan.RouteCapped && rb == 1,
                "a car = its route corridor while under the cap, then capped (open, counted)");
            rb = 0;
            for (int i = 0; i < AccessCorridor.MaxRouteBuildsPerFrame; i++) CorridorPlan.Classify(false, ref rb);
            Check(CorridorPlan.Classify(false, ref rb) == CorridorPlan.RouteCapped, "the system's cap = AccessCorridor.MaxRouteBuildsPerFrame");
            // Plan: walker order x key order, each key once, the cap on first encounter
            var walkers = new List<IReadOnlyList<int>> { new[] { 101, 1, 102 }, new[] { 102, 2, 103, 1 }, new[] { 104, 103 } };
            var keys = new List<int>();
            var kinds = new List<byte>();
            int n = CorridorPlan.Plan(walkers, k => k < 100, 2, keys, kinds);
            Check(n == 6 && keys.SequenceEqual(new[] { 101, 1, 102, 2, 103, 104 })
                && kinds.SequenceEqual(new[] { CorridorPlan.Route, CorridorPlan.Mouth, CorridorPlan.Route, CorridorPlan.Mouth, CorridorPlan.RouteCapped, CorridorPlan.RouteCapped }),
                "Plan: keys in first-encounter order; the first two cars built, later ones capped (the serial order of 1.6.8)");
            // the same plan as a serial lazy walk (1.6.8 GetCorridor) for random inputs
            var rnd = new Random(5901);
            bool same = true;
            for (int t = 0; t < 2000 && same; t++)
            {
                var ws = new List<IReadOnlyList<int>>();
                int wn = rnd.Next(0, 12);
                for (int w = 0; w < wn; w++) { var l = new List<int>(); int kn = rnd.Next(0, 8); for (int q = 0; q < kn; q++) { int k = rnd.Next(0, 40); if (!l.Contains(k)) l.Add(k); } ws.Add(l); }
                int cap = rnd.Next(0, 6);
                var pk = new List<int>(); var pd = new List<byte>();
                CorridorPlan.Plan(ws, k => k % 3 == 0, cap, pk, pd);
                var lazy = new Dictionary<int, byte>(); var order = new List<int>(); int r = 0;
                foreach (var ks in ws) foreach (int k in ks) if (!lazy.ContainsKey(k)) { lazy[k] = CorridorPlan.Classify(k % 3 == 0, ref r, cap); order.Add(k); }
                same = pk.SequenceEqual(order) && pk.Select(k => lazy[k]).SequenceEqual(pd);
            }
            Check(same, "Plan == the serial lazy walk (1.6.8 GetCorridor) on 2000 random walker / key sets and caps 0-5");
            // invalidation: a net change (this update or the one before), a load, the sweep
            Check(!CorridorPlan.Invalidate(false, false, false, false), "no change: the static caches are kept");
            Check(CorridorPlan.Invalidate(true, false, false, false) && CorridorPlan.Invalidate(false, true, false, false)
                && CorridorPlan.Invalidate(false, false, true, false) && CorridorPlan.Invalidate(false, false, false, true),
                "dropped on a net change, again the update after (double drop), on a load and on the sweep");
            Check(CorridorPlan.StaticFresh(true, true, true) && !CorridorPlan.StaticFresh(true, true, false) && !CorridorPlan.StaticFresh(true, false, false)
                && !CorridorPlan.StaticFresh(false, true, false) && CorridorPlan.StaticFresh(false, false, false),
                "a cached mouth static is used only for the same curve (belt)");
            Check(CorridorPlan.PaveFresh(4, 4, 12.5f, 12.5f) && !CorridorPlan.PaveFresh(4, 5, 12.5f, 12.5f) && !CorridorPlan.PaveFresh(4, 4, 12.5f, 12.6f),
                "B2's cached access spans only for the same overlap count and lane length (belt)");
            // B2 log line: the new counters, and they alone make no line
            var d = new long[AccessClearCounts.Count];
            d[AccessClearCounts.StaticHits] = 900; d[AccessClearCounts.StaticMisses] = 12; d[AccessClearCounts.StaticInvalidations] = 3; d[AccessClearCounts.DynamicBuilds] = 912;
            d[AccessClearCounts.LaneCacheHits] = 400; d[AccessClearCounts.LaneCacheMisses] = 20;
            string tx = AccessClearCounts.Format(d, true);
            Check(tx.Contains("static: hits 900, misses 12, invalidations 3, dynamic rebuilds 912, lane cache 400/20"), "B2 line: static cache counters: " + tx);
            Check(!AccessClearCounts.Any(d), "cache counters alone make no log line");
            Check(AccessClearCounts.ReuseHits == 66 && AccessClearCounts.Count > AccessClearCounts.ReuseHits && AccessClearCounts.LaneCacheMisses == 43, "67 counters (JR-T-059's 6 then JR-T-061's 9, JR-T-061f's 1, JR-T-065a's 12 and JR-T-065b's 1 at the end: the slots of 1.6.8 unchanged)");
        }

        /// <summary>
        /// JR-T-059: AccessClearSystem.cs with the phase split's member prefixes removed ("m_B." = the shared Body of lookups and
        /// helpers, "Body." = its statics), so the older repo pins (JR-T-047 .. JR-T-058) keep reading the same code lines.
        /// </summary>
        internal static string T59Flat(string sys) => System.Text.RegularExpressions.Regex.Replace(sys, @"(?<![\w.])(m_B|Body)\.", "");

        /// <summary>The behaviour part of a RouteRow (the per-update cost suffix differs by mode: eager builds every corridor).</summary>
        private static string T59Behaviour(RouteResult r)
        {
            string row = RouteRow(r);
            int i = row.IndexOf(" | per update:", StringComparison.Ordinal);
            return i > 0 ? row.Substring(0, i) : row;
        }

        private static void JrT059SceneTests()
        {
            var scenes = new (Func<RouteScene> Make, int Seed, int Ver)[]
            {
                (() => LotAisleScene(15f, 2.5f, 2f, 0f, "lot aisle crossing"), 58000, VFixed),
                (DropOffScene, 58100, VFixed),
                (ExitQueueScene, 58200, VFixed),
                (() => LotAisleScene(15f, 3f, 3f, 1f, "pets in a lot"), 58300, VFixed),
                (PedStreetScene, 58400, VFixed),
                (PedStreetAisleScene, 58450, VFixed),
                (() => TwoBuildingStreetScene(3f), 58473, VFixed),
                (() => SchoolGateScene("school gate", 10f, 0.8f, 0f, 0.6f, 3f, 0.1f), 58500, VFixed),
                (() => LotAisleScene(15f, 2.5f, 2f, 0f, "lot aisle crossing (1.6.6 mouth only)"), 58000, V166),
            };
            const int seeds = 2;
            const float seconds = 300f;
            int[] caps = { 1, 2, AccessCorridor.MaxRouteBuildsPerFrame };
            var stats = new List<string>();
            double keysAll = 0, eagerAll = 0, mouthAll = 0, routeAll = 0, cappedAll = 0, judgedAll = 0, stepsAll = 0;
            foreach (var f in scenes)
            {
                RouteScene sc = f.Make();
                bool traceSame = true, rowSame = true, capBinds = false;
                string firstDiff = null;
                var sumE = new RouteResult(); var sumP = new RouteResult();
                for (int s = 0; s < seeds; s++)
                {
                    int seed = f.Seed + s;
                    RouteResult e = RouteRun(sc, seed, f.Ver, seconds, ModeEager);
                    sumE.Add(e);
                    foreach (int cap in caps)
                    {
                        var tl = new List<string>(); var tp = new List<string>();
                        RouteResult l = null, p = null;
                        Parallel.Invoke(() => l = RouteRun(sc, seed, f.Ver, seconds, ModeSerialLazy, cap, tl), () => p = RouteRun(sc, seed, f.Ver, seconds, ModePhased, cap, tp));
                        if (!tl.SequenceEqual(tp))
                        {
                            traceSame = false;
                            int k = 0; while (k < tl.Count && k < tp.Count && tl[k] == tp[k]) k++;
                            firstDiff ??= $"cap {cap} seed {seed} line {k}: {(k < tl.Count ? tl[k] : "-")} | {(k < tp.Count ? tp[k] : "-")}";
                        }
                        if (T59Behaviour(l) != T59Behaviour(p) || l.KeysBuilt != p.KeysBuilt || l.RouteCapped != p.RouteCapped) traceSame = false;
                        if (p.RouteCapped > 0) capBinds = true;
                        if (cap == AccessCorridor.MaxRouteBuildsPerFrame)
                        {
                            sumP.Add(p);
                            if (T59Behaviour(e) != T59Behaviour(p)) rowSame = false;
                        }
                    }
                }
                Check(traceSame, $"JR-T-059 {sc.Name}: phased (collect / parallel build / parallel judge / apply) == serial lazy (1.6.8 order), every judgement, hold and event, caps 1 / 2 / {AccessCorridor.MaxRouteBuildsPerFrame}{(firstDiff != null ? " first diff " + firstDiff : "")}");
                Check(rowSame, $"JR-T-059 {sc.Name}: the 2-D model's eager rows == phased rows at the system's cap (behaviour part)");
                if (f.Ver == VFixed && sc.Accesses.Count > 0 && sumP.RouteBuilds > 0) Check(capBinds, $"JR-T-059 {sc.Name}: a cap of 1-2 route builds binds (the cap order is exercised)");
                double st = sumP.Steps;
                Console.WriteLine($"  NUMBERS {sc.Name} ({(f.Ver == V166 ? "1.6.6 mouth only" : "1.6.8 rules")}): per update: eager corridors {sumE.Built / sumE.Steps:0.00}; keys built {sumP.KeysBuilt / st:0.00} (mouth {sumP.MouthBuilds / st:0.00}, route {sumP.RouteBuilds / st:0.00}, capped {sumP.RouteCapped / st:0.00}); walkers judged {sumP.Judged / st:0.0}");
                keysAll += sumP.KeysBuilt; eagerAll += sumE.Built; mouthAll += sumP.MouthBuilds; routeAll += sumP.RouteBuilds; cappedAll += sumP.RouteCapped; judgedAll += sumP.Judged; stepsAll += st;
            }
            Console.WriteLine($"  NUMBERS all scenes: per update: keys {keysAll / stepsAll:0.00} (mouth {mouthAll / stepsAll:0.00}, route {routeAll / stepsAll:0.00}, capped {cappedAll / stepsAll:0.00}), eager model {eagerAll / stepsAll:0.00}, judged {judgedAll / stepsAll:0.0}");
        }

        private static void JrT059RepoTests()
        {
            string root = RepoRoot();
            string sys = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs"));
            string watch = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessLaneWatchSystem.cs"));
            string mod = File.ReadAllText(Path.Combine(root, "JunctionRules", "Mod.cs"));
            string plan = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "CorridorPlan.cs"));
            // phases and threads
            // JR-T-062: COLLECT split into PRE / LANES / ASSEMBLE (parallel) and KEYS (serial over planned walkers only)
            Check(sys.Contains("private struct PreJob : IJobChunk") && sys.Contains("private struct LaneWork") && sys.Contains("private struct AssembleJob : IJobParallelForDefer")
                && sys.Contains("private struct KeyJob : IJob") && sys.Contains("private struct BuildJob : IJobParallelForDefer")
                && sys.Contains("private struct JudgeJob : IJobParallelForDefer") && sys.Contains("private struct ClearJob : IJob") && sys.Contains("private struct PrepareJob : IJob"),
                "phases: prepare, collect (JR-T-062: parallel pre / lanes / assemble, serial keys), build and judge (parallel, IJobParallelForDefer), apply (serial)");
            Check(sys.Contains("}.Schedule(m_Keys, kBuildBatch, JobHandle.CombineDependencies(h, carPass));") && sys.Contains("}.Schedule(m_Plans, kBatch, h);") && sys.Contains("m_Keys.AsDeferredJobArray()") && sys.Contains("m_Plans.AsDeferredJobArray()"),
                "build and judge scheduled in parallel over the collected keys / walkers");
            int iChain = sys.IndexOf("JobHandle h = new PrepareJob", StringComparison.Ordinal);
            int iTree = sys.IndexOf("m_ObjectSearchSystem.AddMovingSearchTreeReader(h);", StringComparison.Ordinal);
            int iClear = sys.IndexOf("h = job.Schedule(JobHandle.CombineDependencies(h, pave));", StringComparison.Ordinal);
            int iSweep = sys.IndexOf("if (sweep) h = new SweepJob", StringComparison.Ordinal);
            Check(iChain > 0 && iClear > iChain && iTree > iClear && iSweep > iTree && sys.Contains("JobHandle.CombineDependencies(Dependency, treeDeps, baseDeps)"),
                "one chain: the moving tree reader handle = the end of every phase that reads it; the sweep after it");
            Check(sys.Contains("byte kind = CorridorPlan.Classify(((p.Mouth >> k) & 1ul) != 0, ref routeBuilds);") && sys.Contains("for (int slot = 0; slot < planned; slot++)")
                && sys.Contains("for (int k = 0; k < accs.Length; k++)"),
                "the route build cap is applied in KEYS on each key's first encounter, walker x key order (1.6.8's serial semantics)");
            Check(!sys.Contains("GetCorridor(") && !sys.Contains("m_Corridors") && !sys.Contains("cor.Frame == m_Frame"),
                "no per-frame corridor map: each key is built once per update into the build list");
            Check(sys.Contains("public Judgement Judge(ref WalkerPlan w, in NativeParallelHashMap<Entity, int> keyIndex, in NativeArray<Corridor> built, in NativeArray<CorridorBody> bodies, bool track, NativeArray<WhyRec> why)")
                && sys.Contains("if (m_HasPlan[i] != 0) cj = m_Judged[i];"),
                "the judgement is made in JUDGE and applied in walker order in ClearJob");
            Check(sys.Contains("System.Threading.Interlocked.Add(ref p[slot], v);") && !sys.Contains("m_Counts[slot] = m_Counts[slot] + v"), "counters added atomically (threads)");
            // static cache + invalidation
            Check(sys.Contains("public void BuildCorridor(Entity access, in MouthStatic s, bool track,") && sys.Contains("public MouthStatic MouthStaticOf(Entity access, bool hasCurve, in Curve ac)")
                && sys.Contains("bool hit = m_UseStatic && m_Static.TryGetValue(key, out s)") && sys.Contains("bool tracked = m_Track && m_WhyKeys.Contains(key);") && sys.Contains("m_B.BuildCorridor(key, in s, tracked, ref sink, ref cor, ref body);"), "the mouth corridor is built from the cached static part (only cars read per update)");
            int iBc = sys.IndexOf("public void BuildCorridor(Entity access, in MouthStatic s", StringComparison.Ordinal);
            int iFc = sys.IndexOf("public bool FindCorridorCar(Entity access, in MouthStatic s", StringComparison.Ordinal);
            int iEnd = sys.IndexOf("public LaneAccs LaneAccessList(", StringComparison.Ordinal);
            string dyn = iBc > 0 && iEnd > iBc ? sys.Substring(iBc, iEnd - iBc) : "";
            Check(iFc > iBc && dyn.Length > 0 && !dyn.Contains("m_LaneOverlaps.TryGetBuffer(access") && !dyn.Contains("PedStreetAccess(") && !dyn.Contains("AccessBuilding(")
                && !dyn.Contains("m_SubLanes") && !dyn.Contains("MathUtils.Position(ac.m_Bezier"),
                "no per-update rebuild of the static part: the dynamic build reads no overlap span, pedestrian street, building or road sub-lane scan");
            Check(sys.Contains("bool drop = CorridorPlan.Invalidate(moved, m_DropNext, m_Loaded, sweep) || !useStatic;") && sys.Contains("bool useStatic = AccessLaneWatchSystem.Alive;")
                && sys.Contains("CorridorPlan.StaticFresh(s.HasCurve != 0, hasCurve, hasCurve && Body.SameCurve(s.Curve, ac))")
                && sys.Contains("CorridorPlan.PaveFresh(pa.Overlaps, ov.Length, pa.Length, len)") && sys.Contains("m_LaneAccs.TryGetValue(walkLane, out LaneAccs la) && la.Overlaps == ovLen"),
                "invalidation: watcher generation (twice), load, sweep, no watcher = fresh every update; per entry belts (curve, overlap count, length)");
            Check(sys.Contains("protected override void OnGameLoadingComplete(") && sys.Contains("m_Loaded = true;"), "a load drops the caches");
            Check(watch.Contains("ComponentType.ReadOnly<Updated>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Created>()") && watch.Contains("Changed(ComponentType.ReadOnly<Lane>())")
                && watch.Contains("Changed(ComponentType.ReadOnly<Edge>())") && watch.Contains("Changed(ComponentType.ReadOnly<Node>())") && watch.Contains("ComponentType.ReadOnly<Game.Buildings.Building>()")
                && watch.Contains("None = new[] { ComponentType.ReadOnly<Temp>() }") && watch.Contains("Interlocked.Increment(ref s_Generation);"),
                "watcher: any lane / edge / node Updated, Deleted or Created and any building Created / Deleted (not Temp) bumps the generation");
            Check(mod.Contains("updateSystem.UpdateAt<AccessLaneWatchSystem>(SystemUpdatePhase.ModificationEnd);"), "watcher at ModificationEnd (after the net modification, before the same frame's simulation)");
            Check(!plan.Contains("using Unity") && !plan.Contains("unsafe"), "Core CorridorPlan: pure C# (the offline model calls the same code)");
            // the cached reads keep 1.6.8's results
            Check(sys.Contains("bool pr0 = true;") && sys.Contains("bool prk = true;   // JR-T-059: as pr0") && sys.Contains("if (bldM == Entity.Null) bldM = s.Building;"),
                "lookups cut: IsRouteLane's unused pedestrian-street read skipped in the mouth build; the building from the static part");
            Check(sys.Contains("if (la.Overflow != 0) { m_B.AddAccesses(walkLane, ref accs); return; }") && sys.Contains("if (!m_UseStatic) { m_B.AddAccesses(walkLane, ref accs); return; }"),
                "walking lane access lists: more than 15, or no watcher: read directly (1.6.8)");
        }
    }
}
