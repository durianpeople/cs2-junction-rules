// JR-T-062 (1.6.10, PURE PERFORMANCE): AccessClearSystem's walker COLLECT (1.6.9: one serial chunk pass over the update slice,
// every walker reading and filling the lane / near caches in walker order) is split into PRE (parallel, read-only chunk
// handles), LANES (parallel, each walking lane read ONCE per update, caches read-only), ASSEMBLE (parallel, each walker's keys
// from its lanes' results) and KEYS (serial over planned walkers only: the route cap order); the caches are written after,
// off the critical path; APPLY visits only walkers with work and writes changed walkers through lookups. Every hold, release,
// judgement and counter total must equal 1.6.9's. These tests: a pure C# mirror of 1.6.9's serial collect against the phased
// one on random lane graphs over many updates (plans, key order, counters, caches identical), the chain microbench, and repo
// pins on the new structure.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        // ---------------------------------------------------------------- mirror of the collect (both orders)

        private const int T62AccCap = 63, T62LaneCap = 15, T62NearCap = 15, T62CarBase = 100000;

        private sealed class T62World
        {
            public int Lanes;
            public List<int>[] Ov;          // overlap buffer per walking lane: access ids (repeats allowed), null = no buffer
            public bool[] Side;              // side connection / building path: NearLane without the pedestrian street read
            public bool[] PedGeo;            // the pedestrian street read (PedStreetWalk)
            public bool[] GateGeo;           // AccessNear (the pre-gate)
            public int Seed;
            public int SearchSpin;           // bench: synthetic cost of one moving-tree search
            public int KeySpin;              // bench: synthetic cost of one key build (static + corridor)
            public int RouteCap = AccessCorridor.MaxRouteBuildsPerFrame;   // the mirror uses a small cap so the cap order is exercised

            public int OvLen(int lane) => Ov[lane] == null ? -1 : Ov[lane].Count;

            /// <summary>The moving-tree search: deterministic in (lane, frame): access ids and route cars.</summary>
            public (List<int> Accs, List<int> Cars) Search(int lane, uint frame)
            {
                Spin(SearchSpin);
                var r = new Random(unchecked(Seed * 7919 + lane * 31 + (int)frame));
                var accs = new List<int>();
                var cars = new List<int>();
                int n = r.Next(0, 6);
                for (int i = 0; i < n; i++)
                {
                    int a = r.Next(0, 40);
                    if (accs.Count < T62NearCap && !accs.Contains(a)) accs.Add(a);
                    int c = T62CarBase + r.Next(0, 60);
                    if (!cars.Contains(c)) cars.Add(c);   // route cars (several per search: the route cap binds)
                }
                return (accs, cars);
            }
        }

        private static void Spin(int iterations)
        {
            if (iterations <= 0) return;
            double x = 1.0;
            for (int i = 0; i < iterations; i++) x = x * 1.0000001 + 1e-9;
            if (x < 0) Console.Write("");
        }

        private sealed class T62LaneAccs { public int[] Accs; public int Overlaps; public bool Overflow; }

        private struct T62Near
        {
            public uint Frame; public byte Searched, Gate, PedStreet;
            public int[] Accs, Cars;
            public string Key() => $"{Frame}/{Searched}/{Gate}/{PedStreet}/{string.Join(",", Accs ?? Array.Empty<int>())}/{string.Join(",", Cars ?? Array.Empty<int>())}";
        }

        private sealed class T62Caches
        {
            public Dictionary<int, T62LaneAccs> LaneAccs = new Dictionary<int, T62LaneAccs>();
            public Dictionary<int, T62Near> Near = new Dictionary<int, T62Near>();

            public string Dump()
            {
                var sb = new System.Text.StringBuilder();
                foreach (var kv in LaneAccs.OrderBy(k => k.Key)) sb.Append($"L{kv.Key}:{kv.Value.Overlaps}:{(kv.Value.Overflow ? 1 : 0)}:{string.Join(",", kv.Value.Accs)};");
                foreach (var kv in Near.OrderBy(k => k.Key)) sb.Append($"N{kv.Key}:{kv.Value.Key()};");
                return sb.ToString();
            }
        }

        private struct T62Walker { public bool Valid; public int Cur; public int[] Next; }

        private sealed class T62Out
        {
            public List<(int Slot, int[] Accs)> Plans = new List<(int, int[])>();
            public List<int> Keys = new List<int>();
            public List<byte> Kinds = new List<byte>();
            public long[] Counts = new long[8];   // hits, misses, searches, skipped, found, built, routeCap, mouth
            public string Dump() => string.Join("|", Plans.Select(p => p.Slot + ":" + string.Join(",", p.Accs))) + "#" + string.Join(",", Keys) + "#" + string.Join(",", Kinds) + "#" + string.Join(",", Counts);
        }

        private static T62LaneAccs T62List(T62World w, int lane)
        {
            var la = new T62LaneAccs { Overlaps = w.OvLen(lane) };
            var l = new List<int>();
            if (w.Ov[lane] != null)
                foreach (int a in w.Ov[lane])
                {
                    if (l.Contains(a)) continue;
                    if (l.Count >= T62LaneCap) { la.Overflow = true; break; }
                    l.Add(a);
                }
            la.Accs = l.ToArray();
            return la;
        }

        private static void T62Direct(T62World w, int lane, List<int> accs)
        {
            if (w.Ov[lane] == null) return;
            foreach (int a in w.Ov[lane]) { if (accs.Contains(a)) continue; if (accs.Count >= T62AccCap) return; accs.Add(a); }
        }

        private static void T62Replay(T62LaneAccs la, T62World w, int lane, List<int> accs)
        {
            if (la.Overflow) { T62Direct(w, lane, accs); return; }
            foreach (int a in la.Accs) { if (accs.Contains(a)) continue; if (accs.Count >= T62AccCap) return; accs.Add(a); }
        }

        private static void T62CopyNear(in T62Near na, List<int> accs)
        {
            foreach (int a in na.Accs ?? Array.Empty<int>()) { if (accs.Contains(a)) continue; if (accs.Count >= T62AccCap) return; accs.Add(a); }
            foreach (int c in na.Cars ?? Array.Empty<int>()) { if (accs.Contains(c)) continue; if (accs.Count >= T62AccCap) return; accs.Add(c); }
        }

        /// <summary>NearLane + PedStreetWalk + NearAccessLanes on one lane's state (1.6.9's sequence; returns IsNear, na updated in place).</summary>
        private static bool T62NearStep(T62World w, int lane, uint frame, ref T62Near na, ref bool known, long[] counts, Action<int, long> add)
        {
            bool near;
            if (w.Side[lane]) near = true;
            else
            {
                if (known && na.PedStreet != 0) near = na.PedStreet == 2;
                else
                {
                    if (!known) na = default;
                    near = w.PedGeo[lane];
                    na.PedStreet = (byte)(near ? 2 : 1);
                    known = true;
                }
            }
            if (!near) return false;
            if (!known) na = default;
            if (na.Gate == 0) { na.Gate = (byte)(w.GateGeo[lane] ? 2 : 1); known = true; }
            if (na.Gate == 1) return true;
            if (na.Searched != 0 && unchecked(frame - na.Frame) < AccessCorridor.NearCacheFrames) return true;
            na.Searched = 1;
            na.Frame = frame;
            add(2, 1);
            var (a, c) = w.Search(lane, frame);
            na.Accs = a.ToArray();
            na.Cars = c.ToArray();
            known = true;
            return true;
        }

        private static void T62Need(int key, Dictionary<int, int> index, T62Out o, ref int routeBuilds, T62World w)
        {
            if (index.ContainsKey(key)) return;
            byte kind = CorridorPlan.Classify(key < T62CarBase, ref routeBuilds, w.RouteCap);
            if (kind == CorridorPlan.RouteCapped) o.Counts[6]++;
            else if (kind == CorridorPlan.Mouth) o.Counts[7]++;
            o.Counts[5]++;
            index[key] = o.Keys.Count;
            o.Keys.Add(key);
            o.Kinds.Add(kind);
        }

        /// <summary>1.6.9 COLLECT: one serial pass, walker order; each walker reads and fills the caches (the next walker sees the fill).</summary>
        private static T62Out T62Serial(T62World w, T62Walker[] walkers, T62Caches c, uint frame, bool useStatic, int buildWorkers = 1)
        {
            var o = new T62Out();
            var index = new Dictionary<int, int>();
            int routeBuilds = 0;
            Action<int, long> add = (k, v) => o.Counts[k] += v;
            for (int s = 0; s < walkers.Length; s++)
            {
                T62Walker wk = walkers[s];
                if (!wk.Valid) continue;
                var accs = new List<int>();
                for (int q = 0; q <= wk.Next.Length; q++)
                {
                    int lane = T62LaneAt(wk, q);
                    if (!useStatic) { T62Direct(w, lane, accs); continue; }
                    if (c.LaneAccs.TryGetValue(lane, out T62LaneAccs la) && la.Overlaps == w.OvLen(lane)) o.Counts[0]++;
                    else { o.Counts[1]++; la = T62List(w, lane); c.LaneAccs[lane] = la; }
                    T62Replay(la, w, lane, accs);
                }
                bool had = accs.Count > 0;
                bool known = c.Near.TryGetValue(wk.Cur, out T62Near na);
                bool near = T62NearStep(w, wk.Cur, frame, ref na, ref known, o.Counts, add);
                if (known) c.Near[wk.Cur] = na;
                if (near)
                {
                    if (na.Gate == 1) o.Counts[3]++;
                    else T62CopyNear(na, accs);
                    if (!had && accs.Count > 0) o.Counts[4]++;
                }
                if (accs.Count == 0) continue;
                foreach (int k in accs) { T62Need(k, index, o, ref routeBuilds, w); }
                o.Plans.Add((s, accs.ToArray()));
            }
            // BUILD: one worker (as profiled live: 65% of 1.6.9's build samples on one thread) or 1.6.9's design (batches of 4 keys)
            if (buildWorkers <= 1) foreach (int k in o.Keys) Spin(w.KeySpin);
            else Parallel.For(0, (o.Keys.Count + 3) / 4, new ParallelOptions { MaxDegreeOfParallelism = buildWorkers }, b => { for (int k = b * 4; k < Math.Min(o.Keys.Count, b * 4 + 4); k++) Spin(w.KeySpin); });
            return o;
        }

        /// <summary>The walker's lanes in COLLECT's order: the current one, then the ones ahead.</summary>
        private static int T62LaneAt(in T62Walker wk, int k) => k == 0 ? wk.Cur : wk.Next[k - 1];

        /// <summary>1.6.10: LANES (parallel, each lane once, caches read-only), ASSEMBLE (parallel), KEYS (serial), caches written after.</summary>
        private static T62Out T62Phased(T62World w, T62Walker[] walkers, T62Caches c, uint frame, bool useStatic, int workers, Stopwatch critical = null)
        {
            var o = new T62Out();
            long[] counts = new long[8];
            Action<int, long> add = (k, v) => Interlocked.Add(ref counts[k], v);
            var po = new ParallelOptions { MaxDegreeOfParallelism = workers };
            // the per-update claim / result maps (the system's NativeParallelHashMaps; here arrays by lane id)
            int[] laneClaim = new int[w.Lanes], nearClaim = new int[w.Lanes];
            var laneRes = new T62LaneAccs[w.Lanes];
            bool[] laneMiss = new bool[w.Lanes];
            var nearRes = new T62Near[w.Lanes];
            bool[] nearIs = new bool[w.Lanes], nearDirty = new bool[w.Lanes];
            int n = walkers.Length;
            var ranges = System.Collections.Concurrent.Partitioner.Create(0, Math.Max(1, n), 8);   // kBatch
            critical?.Start();
            // LANES
            if (n > 0) Parallel.ForEach(ranges, po, range =>
            {
                for (int s = range.Item1; s < range.Item2; s++)
                {
                    T62Walker wk = walkers[s];
                    if (!wk.Valid) continue;
                    if (useStatic)
                        for (int k = 0; k <= wk.Next.Length; k++)
                        {
                            int lane = T62LaneAt(wk, k);
                            if (Interlocked.Exchange(ref laneClaim[lane], 1) != 0) continue;
                            bool miss = !(c.LaneAccs.TryGetValue(lane, out T62LaneAccs la) && la.Overlaps == w.OvLen(lane));
                            if (miss) { add(1, 1); add(0, -1); la = T62List(w, lane); }
                            laneRes[lane] = la;
                            laneMiss[lane] = miss;
                        }
                    if (Interlocked.Exchange(ref nearClaim[wk.Cur], 1) != 0) continue;
                    bool known = c.Near.TryGetValue(wk.Cur, out T62Near na);
                    bool known0 = known;
                    T62Near before = na;
                    nearIs[wk.Cur] = T62NearStep(w, wk.Cur, frame, ref na, ref known, counts, add);
                    nearRes[wk.Cur] = na;
                    nearDirty[wk.Cur] = known && (!known0 || before.Frame != na.Frame || before.Searched != na.Searched || before.Gate != na.Gate
                        || before.PedStreet != na.PedStreet || !ReferenceEquals(before.Accs, na.Accs) || !ReferenceEquals(before.Cars, na.Cars));
                }
            });
            // ASSEMBLE
            var plans = new int[n][];
            if (n > 0) Parallel.ForEach(ranges, po, range =>
            {
                var accs = new List<int>(T62AccCap);
                for (int s = range.Item1; s < range.Item2; s++)
                {
                    T62Walker wk = walkers[s];
                    if (!wk.Valid) continue;
                    accs.Clear();
                    for (int k = 0; k <= wk.Next.Length; k++)
                    {
                        int lane = T62LaneAt(wk, k);
                        if (!useStatic) { T62Direct(w, lane, accs); continue; }
                        add(0, 1);
                        T62Replay(laneRes[lane], w, lane, accs);
                    }
                    bool had = accs.Count > 0;
                    if (nearIs[wk.Cur])
                    {
                        if (nearRes[wk.Cur].Gate == 1) add(3, 1);
                        else T62CopyNear(nearRes[wk.Cur], accs);
                        if (!had && accs.Count > 0) add(4, 1);
                    }
                    if (accs.Count > 0) plans[s] = accs.ToArray();
                }
            });
            // KEYS (serial, slot order, planned walkers only)
            var index = new Dictionary<int, int>();
            int routeBuilds = 0;
            for (int s = 0; s < n; s++)
            {
                if (plans[s] == null) continue;
                foreach (int k in plans[s]) T62Need(k, index, o, ref routeBuilds, w);
                o.Plans.Add((s, plans[s]));
            }
            // BUILD (parallel, one key a work item)
            if (o.Keys.Count > 0) Parallel.For(0, o.Keys.Count, po, i => Spin(w.KeySpin));
            critical?.Stop();
            // CACHES (after; off the critical path)
            for (int l = 0; l < w.Lanes; l++)
            {
                if (laneClaim[l] != 0 && laneMiss[l]) c.LaneAccs[l] = laneRes[l];
                if (nearClaim[l] != 0 && nearDirty[l]) c.Near[l] = nearRes[l];
            }
            for (int k = 0; k < 8; k++) o.Counts[k] += counts[k];
            return o;
        }

        private static T62World T62MakeWorld(int seed, int lanes, int accesses, double overlapShare)
        {
            var r = new Random(seed);
            var w = new T62World { Lanes = lanes, Ov = new List<int>[lanes], Side = new bool[lanes], PedGeo = new bool[lanes], GateGeo = new bool[lanes], Seed = seed };
            for (int l = 0; l < lanes; l++)
            {
                if (r.NextDouble() < overlapShare)
                {
                    var ov = new List<int>();
                    int n = r.Next(1, r.Next(4) == 0 ? 24 : 5);   // some lanes overflow the 15-entry list
                    for (int i = 0; i < n; i++) ov.Add(r.Next(0, accesses));
                    w.Ov[l] = ov;
                }
                else if (r.Next(3) == 0) w.Ov[l] = new List<int>();
                w.Side[l] = r.Next(6) == 0;
                w.PedGeo[l] = r.Next(8) == 0;
                w.GateGeo[l] = r.Next(2) == 0;
            }
            return w;
        }

        private static T62Walker[] T62MakeWalkers(Random r, int n, int lanes, int hot)
        {
            var ws = new T62Walker[n];
            for (int i = 0; i < n; i++)
            {
                // walkers bunch on a few lanes (several walkers per lane: the case the per-lane claim must keep identical)
                int cur = r.Next(3) == 0 ? r.Next(0, Math.Min(hot, lanes)) : r.Next(0, lanes);
                int nn = r.Next(0, AccessCorridor.MaxRouteLanes);
                var next = new int[nn];
                for (int k = 0; k < nn; k++) next[k] = r.Next(4) == 0 ? cur : r.Next(0, lanes);
                ws[i] = new T62Walker { Valid = r.Next(5) != 0, Cur = cur, Next = next };
            }
            return ws;
        }

        private static void JrT062ModelTests()
        {
            int runs = 0, same = 0;
            string firstDiff = null;
            long[] totals = new long[8];
            foreach (int seed in new[] { 1, 7, 62, 1610, 4242 })
            foreach (bool useStatic in new[] { true, false })
            {
                var r = new Random(seed * 3 + (useStatic ? 1 : 0));
                T62World w = T62MakeWorld(seed, 120, 40, 0.5);
                w.RouteCap = 1 + seed % 5;
                var cs = new T62Caches();
                var cp = new T62Caches();
                uint frame = 1000;
                for (int tick = 0; tick < 60; tick++)
                {
                    frame += (uint)r.Next(1, 6);
                    // the net changes: same overlap count (a stale hit in both orders) or a new count (a miss)
                    if (r.Next(4) == 0)
                    {
                        int l = r.Next(w.Lanes);
                        if (w.Ov[l] != null && w.Ov[l].Count > 0) { if (r.Next(2) == 0) w.Ov[l][0] = r.Next(40); else w.Ov[l].Add(r.Next(40)); }
                    }
                    if (r.Next(15) == 0) { cs.LaneAccs.Clear(); cp.LaneAccs.Clear(); }   // the static drop
                    if (r.Next(25) == 0) { cs.Near.Clear(); cp.Near.Clear(); }           // the sweep
                    if (!useStatic) { cs.LaneAccs.Clear(); cp.LaneAccs.Clear(); }
                    T62Walker[] ws = T62MakeWalkers(r, r.Next(0, 80), w.Lanes, 12);
                    T62Out a = T62Serial(w, ws, cs, frame, useStatic);
                    T62Out b = T62Phased(w, ws, cp, frame, useStatic, 4);
                    runs++;
                    bool eq = a.Dump() == b.Dump() && cs.Dump() == cp.Dump();
                    if (eq) same++;
                    else if (firstDiff == null) firstDiff = $"seed {seed} static {useStatic} tick {tick}: {(a.Dump() == b.Dump() ? "caches" : "plans/keys/counters")}";
                    for (int k = 0; k < 8; k++) totals[k] += a.Counts[k];
                }
            }
            Check(same == runs, $"JR-T-062 mirror: phased collect (lanes once per update, caches read-only, written after; keys serial) == 1.6.9 serial collect: plans, key order, kinds, counters and caches identical ({same}/{runs} updates){(firstDiff != null ? " first diff " + firstDiff : "")}");
            Check(totals[0] > 0 && totals[1] > 0 && totals[2] > 0 && totals[3] > 0 && totals[4] > 0 && totals[6] > 0,
                $"JR-T-062 mirror exercises cache hits {totals[0]}, misses {totals[1]}, near searches {totals[2]}, pre-gate skips {totals[3]}, near finds {totals[4]}, route cap hits {totals[6]}");
            // the claim: a lane met by several walkers is read once; every walker sees that one result
            var w1 = T62MakeWorld(5, 4, 10, 1.0);
            var ws1 = new[] { new T62Walker { Valid = true, Cur = 0, Next = new[] { 1 } }, new T62Walker { Valid = true, Cur = 0, Next = new[] { 0 } }, new T62Walker { Valid = true, Cur = 1, Next = Array.Empty<int>() } };
            var c1 = new T62Caches();
            T62Out o1 = T62Phased(w1, ws1, c1, 7, true, 2);
            Check(o1.Counts[1] == 2 && o1.Counts[0] == 3, $"per-lane claim: 5 lane reads on 2 lanes = 2 misses + 3 hits, as 1.6.9's walker order counts them ({o1.Counts[1]} / {o1.Counts[0]})");
        }

        // ---------------------------------------------------------------- chain microbench

        private static void JrT062BenchTests()
        {
            // realistic counts: 20k humans (slice 1/16 = 1250 per update), 200 accesses, ~3000 walking lanes (600 with access overlaps)
            const int humans = 20000, slice = humans / 16, accesses = 200, lanes = 3000, updates = 40;
            int workers = Math.Max(2, Math.Min(6, Environment.ProcessorCount - 1));
            T62World w = T62MakeWorld(62, lanes, accesses, 0.2);
            // synthetic costs: a key build (static read + corridor + feeder search) and a near search, scaled so the serial chain
            // splits like the live profile (1.6.9, 4x: build ~ collect)
            w.KeySpin = 1500;
            w.SearchSpin = 4000;
            var r = new Random(9);
            var walkers = new T62Walker[updates][];
            for (int u = 0; u < updates; u++) walkers[u] = T62MakeWalkers(r, slice, lanes, 200);
            // warm up
            var cw = new T62Caches();
            T62Serial(w, walkers[0], cw, 1, true);
            T62Phased(w, walkers[0], new T62Caches(), 1, true, workers);
            var cs = new T62Caches();
            var cp = new T62Caches();
            var serial = new Stopwatch();
            var designed = new Stopwatch();
            var crit = new Stopwatch();
            var cd = new T62Caches();
            long keys = 0;
            bool same = true;
            for (int u = 0; u < updates; u++)
            {
                uint frame = (uint)(100 + u);
                serial.Start();
                T62Out a = T62Serial(w, walkers[u], cs, frame, true);
                serial.Stop();
                designed.Start();
                T62Serial(w, walkers[u], cd, frame, true, workers);
                designed.Stop();
                T62Out b = T62Phased(w, walkers[u], cp, frame, true, workers, crit);
                keys += a.Keys.Count;
                same &= a.Dump() == b.Dump();
            }
            double sMs = serial.Elapsed.TotalMilliseconds / updates, dMs = designed.Elapsed.TotalMilliseconds / updates, pMs = crit.Elapsed.TotalMilliseconds / updates;
            Check(same, "bench: phased == serial on every update");
            Console.WriteLine($"  NUMBERS JR-T-062 bench ({humans} humans, slice {slice}, {accesses} accesses, {lanes} lanes, {keys / (double)updates:0} keys per update, {workers} workers): " +
                $"chain per update 1.6.9 as profiled (serial collect, build on one worker) {sMs:0.000} ms, 1.6.9 as designed (build in batches of 4) {dMs:0.000} ms -> 1.6.10 {pMs:0.000} ms " +
                $"({sMs / Math.Max(pMs, 1e-6):0.0}x / {dMs / Math.Max(pMs, 1e-6):0.0}x); per frame at 4x (4.5 updates) {sMs * 4.5:0.00} / {dMs * 4.5:0.00} -> {pMs * 4.5:0.00} ms");
            // JR-T-061 (1.7.0): the same keys (per access, unchanged), each key's car read changes: 1.6.10 = access lane + road lane +
            // one moving-tree search (10 m box); 1.7.0 = access lane + the lanes it leads onto (<= 4) + the cached route lanes'
            // LaneObjects (non-empty only) + a path read per candidate car (<= 48), no tree search. Priced at the bench's key cost
            // x 1.0 (tree search ~ the lane reads it replaces) and x 1.5 (pessimistic: busy route lanes); live: the log's
            // "pavement route: built, lanes read, cars checked" per update
            double base7 = 0;
            foreach (double f in new[] { 1.0, 1.5 })
            {
                w.KeySpin = (int)(1500 * f);
                var c7 = new T62Caches();
                var crit7 = new Stopwatch();
                for (int u = 0; u < updates; u++) T62Phased(w, walkers[u], c7, (uint)(100 + u), true, workers, crit7);
                double p7 = crit7.Elapsed.TotalMilliseconds / updates;
                if (f == 1.0) base7 = p7;
                Console.WriteLine($"  NUMBERS JR-T-061 bench (phased alone): key cost x {f:0.0}{(f == 1.0 ? " (= 1.6.10)" : "")}: chain per update {p7:0.000} ms ({p7 / Math.Max(base7, 1e-6) - 1:+0%;-0%;0%} vs 1.6.10), per frame at 4x {p7 * 4.5:0.00} ms (1.6.9 profiled {sMs * 4.5:0.00} ms)");
                if (f == 1.5) Check(p7 < sMs, $"bench: 1.7.0 with a 1.5x key cost stays below the 1.6.9 profiled chain ({p7:0.000} < {sMs:0.000} ms per update)");
            }
            w.KeySpin = 1500;
        }

        // ---------------------------------------------------------------- repo pins

        private static void JrT062RepoTests()
        {
            string root = RepoRoot();
            string sys = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs"));
            int iCreate = sys.IndexOf("protected override void OnCreate()", StringComparison.Ordinal);
            int iUpdate = sys.IndexOf("protected override void OnUpdate()", StringComparison.Ordinal);
            string create = iCreate > 0 && iUpdate > iCreate ? sys.Substring(iCreate, iUpdate - iCreate) : "";
            int iLog = sys.IndexOf("private void LogInterval(uint frame)", StringComparison.Ordinal);
            string update = iUpdate > 0 && iLog > iUpdate ? sys.Substring(iUpdate, iLog - iUpdate) : "";
            // no full-human serial pass, no write handles over all humans
            Check(create.Contains("ComponentType.ReadOnly<HumanCurrentLane>(), ComponentType.ReadOnly<HumanNavigation>(), ComponentType.ReadOnly<Blocker>()")
                && create.Contains("ComponentType.ReadOnly<AnimalCurrentLane>(), ComponentType.ReadOnly<AnimalNavigation>(), ComponentType.ReadOnly<Blocker>()")
                && !create.Contains("ComponentType.ReadWrite<"), "the walker query is read-only (no write access over the slice)");
            Check(update.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(update, @"GetComponentTypeHandle<[^>]+>\(false\)") && !update.Contains("GetComponentTypeHandle<HumanCurrentLane>()")
                && update.Contains("}.ScheduleParallel(m_HumanQuery, h);") && !update.Contains(".Schedule(m_HumanQuery"),
                "no chunk write handle; the only chunk pass over the slice (PRE) runs on the worker threads");
            Check(sys.Split(": IJobChunk").Length - 1 == 4 && sys.Contains("private struct CarPassJob : IJobChunk") && sys.Contains("private struct PreJob : IJobChunk") && !sys.Contains("private struct CollectJob")
                && sys.Contains("private struct MaxHalfJob : IJobChunk") && sys.Contains("private struct BlockedJob : IJobChunk"),
                "one chunk job over the walkers (PRE; JR-T-065a: plus the two reach reads over car prefabs / cars); 1.6.9's serial COLLECT chunk pass is gone (JR-T-078: plus the car pass)");
            Check(update.Contains("m_LaneW = GetComponentLookup<HumanCurrentLane>(false),") && update.Contains("m_BlockerW = GetComponentLookup<Blocker>(false),")
                && sys.Contains("if (m_Held) m_BlockerW[e] = blockers[s];") && sys.Contains("if (changed) m_LaneW[e] = lane;") && sys.Contains("if (!changed && !m_Held) continue;"),
                "APPLY writes only the walkers it changed, through lookups");
            // early-out
            Check(sys.Contains("if (pre[s].Candidate == 0) continue;") && sys.Contains("w.Candidate = (byte)((m_RuleOn && walking) || pave ? 1 : 0);")
                && sys.Split("if (w.Valid == 0) return;").Length - 1 == 1 && sys.Contains("if (w.Valid != 0) m_LaneWork.Run(ref m_B, in w);") && sys.Contains("if (m_HasPlan[slot] == 0) continue;") && sys.Contains("if (m_HasPlan[i] == 0) return;"),
                "early-out: a walker without work is read once in PRE and skipped by every later phase");
            // each lane once per update, caches off the critical path
            Check(sys.Contains("if (!m_LaneClaim.TryAdd(walkLane, 1)) return;") && sys.Contains("if (m_NearClaim.TryAdd(w.Lane.m_Lane, 1)) Near(ref m_B, w.Lane.m_Lane, w.Curve, w.PedFlags);")
                && sys.Contains("[ReadOnly] public NativeParallelHashMap<Entity, NearAccesses> m_Near;") && sys.Contains("[ReadOnly] public NativeParallelHashMap<Entity, LaneAccs> m_LaneAccs;"),
                "LANES: each walking lane read once per update (claimed), the caches only read");
            int iCache = update.IndexOf("if (chain) caches = new CacheJob", StringComparison.Ordinal);
            int iStatic = update.IndexOf("statics = new StaticJob", StringComparison.Ordinal);
            int iClear = update.IndexOf("h = job.Schedule(JobHandle.CombineDependencies(h, pave));", StringComparison.Ordinal);
            int iTree = update.IndexOf("m_ObjectSearchSystem.AddMovingSearchTreeReader(h);", StringComparison.Ordinal);
            int iComb = update.IndexOf("h = JobHandle.CombineDependencies(h, caches, statics);", StringComparison.Ordinal);
            Check(iCache > 0 && iStatic > iCache && iClear > iStatic && iTree > iClear && iComb > iTree && !update.Contains("}.Schedule(caches") && !update.Contains("}.Schedule(statics"),
                "cache writes (lane lists, near results, mouth statics) run beside the chain, joined only at its end (the moving-tree reader = the apply)");
            Check(sys.Contains("private const int kBuildBatch = 16;") && update.Contains("}.Schedule(m_Keys, kBuildBatch, JobHandle.CombineDependencies(h, carPass));"), "BUILD: 16 keys per work item (JR-T-078 step 1; was 1)");
            Check(sys.Contains("NativeArray<int> baseIndex = m_HumanQuery.CalculateBaseEntityIndexArrayAsync(Allocator.TempJob, Dependency, out JobHandle baseDeps);")
                && sys.Contains("int slot = b + i;") && sys.Contains("baseIndex.Dispose(h);"), "deterministic walker slots = the query's chunk order (1.6.9's serial walker order)");
            Check(sys.Contains("for (int slot = 0; slot < planned; slot++)") && sys.Contains("ref routeBuilds);"), "KEYS: the route cap in slot order (1.6.9's walker x key order)");
            Check(sys.Contains("m_B.Add(AccessClearCounts.LaneCacheMisses, 1);\n                    m_B.Add(AccessClearCounts.LaneCacheHits, -1);") || sys.Contains("m_B.Add(AccessClearCounts.LaneCacheMisses, 1);\r\n                    m_B.Add(AccessClearCounts.LaneCacheHits, -1);"),
                "lane cache counters: one miss per lane read, every other call a hit (1.6.9's totals)");
            // animals: lanes and navigations at the chunk end (1.6.9's Temp copies), blockers at once
            Check(sys.Contains("if (w.Chunk != chunk) { Flush(ref pending, pre, navs); chunk = w.Chunk; }") && sys.Contains("if (w.Animal != 0) { pending.Add(")
                && sys.IndexOf("if (m_Held) m_BlockerW[e] = blockers[s];", StringComparison.Ordinal) < sys.IndexOf("if (w.Animal != 0) { pending.Add(", StringComparison.Ordinal),
                "animal write-back timing kept: blocker at once, lane and navigation at the end of the chunk");
            Check(!sys.Contains("m_PlanIndex") && !sys.Contains("Walkers.WriteBack("), "no per-entity plan map; no Temp chunk copies in APPLY");
        }
    }
}
