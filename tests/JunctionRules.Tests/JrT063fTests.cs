// JR-T-063f (1.8.0, fix of the JR-T-063 review): the box ease engages at road speed whatever the arrival phase relative to
// the 16-frame car update (CanEase: the step down to the cap fits the comfortable rate over one update), the scans per approach stay near 1.7.0's (RunsTest),
// ease / carry-on records never crowd JR-T-057 records (ProvedBlocked.PutFor), and a read past 1.7.0's packed reach only
// looks for reasons (RoomScan.ReasonOnly: the 1.7.0 verdict is identical).
using System;
using System.IO;
using System.Text.RegularExpressions;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private const float T63fDt = 4f / 15f, T63fTau = 4f / 15f + 0.3f, T63fMargin = 0.9f, T63fStock = 15f;
        private static readonly float[] T63fKmh = { 30f, 50f, 60f, 80f };

        /// <summary>The game's GetBrakingDistance with stock braking (Classify's input; the car's update timeStep).</summary>
        private static float T63fStockBraking(float v) => 0.5f * v * v / T63fStock + v * T63fDt;

        /// <summary>
        /// One approach as the job sees it: the car cruises at <paramref name="v0"/> (= the lane's current limit) towards a box
        /// line, its front <paramref name="w0"/> m out at the first update; the room past the box is short from
        /// <paramref name="shortFrom"/> m out on (float.MaxValue: always). Each update: Classify (stock braking within wait +
        /// margin, else CannotStop: no test), the gate (RunsTest), then the ease (cap Cap(wait) when CanEase, else carries on).
        /// The speed follows the limit within the stock braking per update. Returns whether the first test eased, the
        /// deceleration it used, the tests run, and whether CanEase held on every update of an ease.
        /// </summary>
        private static void T63fApproach(float v0, float w0, float shortFrom, int rule, out bool firstEased, out bool anyTest, out float maxDecel, out int tests, out bool heldEase)
            => T63fApproach(v0, w0, shortFrom, rule, out firstEased, out anyTest, out maxDecel, out tests, out heldEase, out _, out _);

        private static void T63fApproach(float v0, float w0, float shortFrom, int rule, out bool firstEased, out bool anyTest, out float maxDecel, out int tests, out bool heldEase,
            out float firstW, out float firstV)
        {
            float w = w0, v = v0;
            firstW = float.NaN; firstV = float.NaN;
            firstEased = false; anyTest = false; maxDecel = 0f; tests = 0; heldEase = true;
            bool easing = false;
            for (int step = 0; step < 400 && w + T63fMargin > 0f && v > 0.05f; step++)
            {
                float limit = v0;
                bool check = T63fStockBraking(v) <= w + T63fMargin;   // BoxDriving.Classify
                if (check)
                {
                    float cap = BoxEase.Cap(w, T63fTau);
                    float hold = T63GameCap(T63fStock, Math.Max(0f, w), T63fTau);
                    bool holdOn = hold < v0, bites = cap < v0;
                    bool can = rule == 0 ? BoxEase.CanEase(v, w, T63fMargin, T63fTau) : BoxEase.StopDistance(v, T63fTau) <= w + T63fMargin && w + T63fMargin > 0f;
                    bool runs = rule == 2 ? holdOn : rule == 1 ? holdOn || bites : BoxEase.RunsTest(holdOn, bites, can);
                    if (runs)
                    {
                        tests++;
                        bool isShort = w <= shortFrom;
                        if (isShort && bites)
                        {
                            if (!anyTest) { anyTest = true; firstEased = can; firstW = w; firstV = v; }
                            if (easing && !can) heldEase = false;
                            if (can) { limit = cap; easing = true; }
                        }
                    }
                }
                float nv = Math.Max(Math.Min(v, limit), v - T63fStock * T63fDt);
                if (easing) maxDecel = Math.Max(maxDecel, (v - nv) / T63fDt);
                v = nv;
                w -= v * T63fDt;
            }
        }

        private static void JrT063fCoverageTests()
        {
            // ---- the sweep: arrival phase 0..v*dt at each road speed; first test of the approach must ease (>= 99 %)
            const int N = 1000;
            foreach (float kmh in T63fKmh)
            {
                float v0 = kmh / 3.6f, start = BoxEase.StopDistance(v0, T63fTau) + 20f;
                int eased = 0, easedOld = 0, held = 0;
                float maxDecel = 0f;
                for (int k = 0; k < N; k++)
                {
                    float w0 = start + (float)k / N * v0 * T63fDt;
                    T63fApproach(v0, w0, float.MaxValue, 0, out bool fe, out bool any, out float md, out _, out bool h);
                    if (any && fe) { eased++; maxDecel = Math.Max(maxDecel, md); if (h) held++; }
                    T63fApproach(v0, w0, float.MaxValue, 1, out bool feO, out bool anyO, out _, out _, out _);
                    if (anyO && feO) easedOld++;
                }
                float pct = 100f * eased / N, pctOld = 100f * easedOld / N;
                Console.WriteLine($"  JR-T-063f coverage {kmh:0} km/h ({N} arrival phases): eased {pct:0.0} % (f075c3f rule {pctOld:0.0} %), max decel {maxDecel:0.00} m/s2, CanEase held to the stop {held}/{eased}");
                Check(pct >= 99f, $"{kmh:0} km/h: the ease engages for >= 99 % of arrival phases ({pct:0.0} %)");
                Check(maxDecel <= BoxEase.ComfortDecel, $"{kmh:0} km/h: no eased car brakes harder than the comfortable 3.4 m/s2 ({maxDecel:0.00})");
                Check(held == eased, $"{kmh:0} km/h: CanEase stays true on every update of an ease without memory ({held}/{eased})");
                float doc = kmh == 30f ? 2.9f : kmh == 50f ? 3.1f : kmh == 60f ? 3.1f : 3.2f;
                Check(Math.Abs(maxDecel - doc) < 0.06f, $"{kmh:0} km/h: max decel matches the CanEase doc ({doc:0.0} m/s2)");
                Check(pctOld < 50f, $"{kmh:0} km/h: the f075c3f rule (margin only) missed most phases ({pctOld:0.0} %): the finding reproduced");
            }

            // ---- late short: the room turns short at a random point inside the comfortable stop distance; whoever eases stays gentle,
            // whoever carries on could not have stopped at 3.4 m/s2 from where it was
            var r = new Random(6301);
            foreach (float kmh in T63fKmh)
            {
                float v0 = kmh / 3.6f, sd = BoxEase.StopDistance(v0, T63fTau);
                int eased = 0, carried = 0, wrong = 0;
                float maxDecel = 0f;
                for (int k = 0; k < 2000; k++)
                {
                    float shortFrom = (float)r.NextDouble() * sd;
                    T63fApproach(v0, sd + 20f + (float)r.NextDouble() * v0 * T63fDt, shortFrom, 0, out bool fe, out bool any, out float md, out _, out _, out float fw, out float fv);
                    if (!any) continue;
                    if (fe) { eased++; maxDecel = Math.Max(maxDecel, md); }
                    else { carried++; if (BoxEase.StopDistance(fv, T63fTau) <= fw + T63fMargin) wrong++; }   // the f075c3f rule could not stop there either
                }
                Console.WriteLine($"  JR-T-063f late short {kmh:0} km/h: eased {eased}, carried on {carried} (too close to stop at 3.4 m/s2), max decel {maxDecel:0.00} m/s2");
                Check(maxDecel <= BoxEase.ComfortDecel && wrong == 0, $"late short {kmh:0} km/h: eases gentle ({maxDecel:0.00}), carry-ons only when too close");
            }
        }

        private static void JrT063fScanTests()
        {
            // ---- tests (room scans) per free-flow approach (room past the box: no ease), mean over arrival phases
            const int N = 400;
            double[] perRule = new double[3];
            string[] names = { "1.8.0 fixed (RunsTest)", "f075c3f (hold or ease bites)", "1.7.0 (hold only)" };
            double[,] by = new double[T63fKmh.Length, 3];
            for (int s = 0; s < T63fKmh.Length; s++)
            {
                float v0 = T63fKmh[s] / 3.6f, start = BoxEase.StopDistance(v0, T63fTau) + 20f;
                for (int rule = 0; rule < 3; rule++)
                {
                    long sum = 0;
                    for (int k = 0; k < N; k++)
                    {
                        T63fApproach(v0, start + (float)k / N * v0 * T63fDt, -1f, rule, out _, out _, out _, out int t, out _);
                        sum += t;
                    }
                    by[s, rule] = (double)sum / N;
                }
                Console.WriteLine($"  JR-T-063f scans per free-flow approach at {T63fKmh[s]:0} km/h: 1.7.0 {by[s, 2]:0.00}, f075c3f {by[s, 1]:0.00}, 1.8.0 {by[s, 0]:0.00}");
                Check(by[s, 0] <= by[s, 2] + 1.5 && by[s, 0] < by[s, 1], $"{T63fKmh[s]:0} km/h: 1.8.0 runs at most ~1.5 tests more than 1.7.0 per approach and fewer than f075c3f");
            }
            for (int rule = 0; rule < 3; rule++) { for (int s = 0; s < T63fKmh.Length; s++) perRule[rule] += by[s, rule]; perRule[rule] /= T63fKmh.Length; }

            // ---- cost per scan with the driver's eye: buildings (BoxLines) + a moving tree of 30 vehicles (ListMoving), reading on
            // while the scan is not Done (the could-stop rule reads past the packed reach while a candidate waits for a reason)
            var sw = new System.Diagnostics.Stopwatch();
            double[] ns = new double[2];
            long[] bq = new long[2], mq = new long[2], reads = new long[2];
            const int scans = 60000;
            for (int pass = 0; pass < 2; pass++)
                for (int mode = 0; mode <= 1; mode++)
                {
                    var rb = new Random(6302);
                    var lots = new BoxLines { Boxes = new[] { 6f, 25f, 9f, 40f, 0f, 1f, 0f, 1f, -9f, 30f, -6f, 50f, 0f, 1f, 0f, 1f } };
                    int sink = 0;
                    long b0 = 0, m0 = 0, rd = 0;
                    sw.Restart();
                    for (int n = 0; n < scans; n++)
                    {
                        var tree = new ListMoving { Boxes = new VehicleBox[30], Index = new int[30], Large = new bool[30] };
                        for (int i = 0; i < 30; i++)
                        {
                            tree.Boxes[i] = Veh((float)rb.NextDouble() * 30f - 15f, (float)rb.NextDouble() * 90f, 0f, 1f, 4.5f);
                            tree.Index[i] = 100 + i; tree.Large[i] = rb.NextDouble() < 0.15;
                        }
                        RoomScan sc = EyeScan(4.2f);
                        sc.SightLeft = RoomScan.LookPastSightMetres;
                        sc.CouldStop = mode == 1;
                        lots.Queries = 0;
                        float rear = 1f + (float)rb.NextDouble() * 3f;
                        for (int i = 0; i < 8; i++)
                        {
                            if (sc.Done(rear)) break;
                            float v = (float)rb.NextDouble() * 12f;
                            float stop = rb.NextDouble() < 0.2 ? 0f : StopPoint.CarriesOn;
                            bool large = rb.NextDouble() < 0.15;
                            float len = large ? 12f : 4.5f;
                            sc.AddSeen(rear, len, v * v / 30f + v * T63fTau, 20 + i, 1, stop, large, OnRoad(rear, len), ref lots, ref tree);
                            rd++;
                            rear += len + 2f + (float)rb.NextDouble() * 10f;
                        }
                        sc.FinishLookPast();
                        if (sc.EaseShort) sink++;
                        b0 += lots.Queries; m0 += tree.Queries;
                    }
                    sw.Stop();
                    if (pass == 1) { ns[mode] = sw.Elapsed.TotalMilliseconds * 1e6 / scans; bq[mode] = b0; mq[mode] = m0; reads[mode] = rd; }
                }
            double perOff = ns[0], perOn = ns[1];
            Console.WriteLine($"  JR-T-063f microbench (managed, eye + 2 building lots + a 30-vehicle moving tree, up to 8 reads while not Done; tree setup included): rule off {perOff:0} ns/scan"
                + $" ({(double)reads[0] / scans:0.00} reads, {(double)bq[0] / scans:0.0} building + {(double)mq[0] / scans:0.0} moving sight queries), on {perOn:0} ns/scan"
                + $" ({(double)reads[1] / scans:0.00} reads, {(double)bq[1] / scans:0.0} + {(double)mq[1] / scans:0.0} queries)");
            double c170 = perRule[2] * perOff, cF = perRule[1] * perOn, c180 = perRule[0] * perOn;
            Console.WriteLine($"  JR-T-063f cost per free-flow box approach (mean of 30/50/60/80 km/h, scans x ns/scan): 1.7.0 {perRule[2]:0.00} x {perOff:0} = {c170 / 1000:0.0} us;"
                + $" f075c3f {perRule[1]:0.00} x {perOn:0} = {cF / 1000:0.0} us; 1.8.0 {perRule[0]:0.00} x {perOn:0} = {c180 / 1000:0.0} us");
            Check(c180 < cF && c180 < c170 * 3.0, "1.8.0 costs less per approach than f075c3f and stays within 3x of 1.7.0");
        }

        private struct T63fWords : IAtomicWords
        {
            public long[] W;
            public int Length => W.Length;
            public long Read(int i) => W[i];
            public bool CompareExchange(int i, long value, long comparand) { if (W[i] != comparand) return false; W[i] = value; return true; }
            public void Write(int i, long value) => W[i] = value;
        }

        private static void JrT063fMemoryTests()
        {
            var t = new T63fWords { W = new long[ProvedBlocked.Records * ProvedBlocked.Words] };
            long box = ProvedBlocked.BoxKey(11, 22), ease = BoxEase.MemoryKey(box), note = BoxEase.CarryOnKey(ease);
            const uint now = 100000u;
            Check(ProvedBlocked.PutFor(ref t, 7, 1, ease, 5, 1, now, BoxEase.MemoryFrames), "PutFor stores an ease record");
            bool freshAtLife = ProvedBlocked.Find(ref t, 7, 1, ease, now + BoxEase.MemoryFrames, ProvedBlocked.ExpiryFrames, out int fi, out int fv);
            bool goneAfter = !ProvedBlocked.Find(ref t, 7, 1, ease, now + BoxEase.MemoryFrames + 1, ProvedBlocked.ExpiryFrames, out _, out _);
            Check(freshAtLife && fi == 5 && fv == 1 && goneAfter, "an ease record is fresh for MemoryFrames (48) for a reader with the table expiry, gone after");
            Check(note != ease && note != box && note < 0L, "the carry-on note key is neither an ease nor a proved key");

            // fill all probe slots of viewer 7 with short records (the viewer's own ease and notes for 8 boxes): a JR-T-057 Put for it
            // fails while they live and succeeds once they lapse (they never hold a slot longer than their life)
            var u = new T63fWords { W = new long[ProvedBlocked.Records * ProvedBlocked.Words] };
            for (int b = 0; b < ProvedBlocked.Probes; b++)
                Check(ProvedBlocked.PutFor(ref u, 7, 1, BoxEase.MemoryKey(ProvedBlocked.BoxKey(b, 1)), 3, 1, now, BoxEase.CarryOnFrames), $"short record {b} stored");
            bool fullNow = !ProvedBlocked.PutFor(ref u, 7, 1, ease, 5, 1, now, BoxEase.MemoryFrames);
            bool provedBlockedNow = !ProvedBlocked.Put(ref u, 7, 1, box, 9, 1, now + BoxEase.CarryOnFrames, ProvedBlocked.ExpiryFrames);
            bool provedAfter = ProvedBlocked.Put(ref u, 7, 1, box, 9, 1, now + BoxEase.CarryOnFrames + 1, ProvedBlocked.ExpiryFrames);
            bool provedFound = ProvedBlocked.Find(ref u, 7, 1, box, now + BoxEase.CarryOnFrames + 2 + ProvedBlocked.ExpiryFrames - 2, ProvedBlocked.ExpiryFrames, out int pi, out _);
            Check(fullNow && provedBlockedNow && provedAfter && provedFound && pi == 9,
                "a full probe range: PutFor false (counted as ease memory full); a JR-T-057 record takes a slot 1 frame after the short records' life (120) and lives its full 600");
            // refresh keeps one slot (no second record per box)
            var w = new T63fWords { W = new long[ProvedBlocked.Records * ProvedBlocked.Words] };
            for (uint f = 0; f < 10; f++) ProvedBlocked.PutFor(ref w, 7, 1, ease, 5, 1, now + 16u * f, BoxEase.MemoryFrames);
            int used = 0;
            for (int i = 0; i < ProvedBlocked.Records; i++) if (w.W[i * ProvedBlocked.Words] != 0L) used++;
            Check(used == 1, "refreshing an ease record every update keeps one slot");
        }

        /// <summary>One scene item for the identity fuzz (path order).</summary>
        private struct T63fItem
        {
            public byte Kind;   // 0 vehicle, 1 no-stop zone, 2 red stop line, 3 zebra extend
            public float Rear, Len, Credit, Stop;
            public int Index;
            public bool Large;
        }

        private static void T63fApply(ref RoomScan s, in T63fItem it)
        {
            switch (it.Kind)
            {
                case 0: s.AddSeen(it.Rear, it.Len, it.Credit, it.Index, 1, it.Stop, it.Large, default); break;
                case 1: s.NoStopZone(it.Rear, it.Rear + it.Len, 1); break;
                case 2: s.Add(it.Rear, 0f, 0f, 0, 0); break;
                default: s.ExtendPast(it.Rear + it.Len); break;
            }
        }

        private static void JrT063fIdentityTests()
        {
            // job-like reads: queued vehicles in the box first, then lane by lane (Done(read) before each lane), pending candidates,
            // a queue beyond the packed reach, no-stop zones / red lines / zebras beyond it, sometimes a proved vehicle
            var r = new Random(6303);
            const int scenes = 30000;
            int same = 0, reasonOnly = 0, clearedBeyond = 0, shortOn = 0, readsBeyond = 0;
            for (int n = 0; n < scenes; n++)
            {
                RoomScan off = T63Scan(false), on = T63Scan(true), trunc = T63Scan(true);
                off.BoxStart = on.BoxStart = trunc.BoxStart = -10f;
                int proved = r.NextDouble() < 0.25 ? 20 + r.Next(6) : 0;
                if (proved != 0) { off.SetProved(proved, 1); on.SetProved(proved, 1); trunc.SetProved(proved, 1); }
                int id = 20;
                // in-box queue
                for (int q = r.Next(0, 3); q > 0; q--)
                {
                    float rear = -9f + (float)r.NextDouble() * 6f, vq = (float)r.NextDouble() * 10f;
                    float stop = r.NextDouble() < 0.3 ? 0f : StopPoint.CarriesOn, credit = vq * vq / 30f + vq * T63fTau;
                    off.AddQueuedSeen(4.2f, rear, stop, id, 1, VehicleTier.Tiers(false), default, credit);
                    on.AddQueuedSeen(4.2f, rear, stop, id, 1, VehicleTier.Tiers(false), default, credit);
                    trunc.AddQueuedSeen(4.2f, rear, stop, id, 1, VehicleTier.Tiers(false), default, credit);
                    id++;
                }
                // lanes past the box
                float laneStart = 0f, pos = (float)r.NextDouble() * 4f;
                int lanes = r.Next(2, 6);
                bool offDone = false;
                for (int l = 0; l < lanes; l++)
                {
                    float laneLen = 10f + (float)r.NextDouble() * 30f, laneEnd = laneStart + laneLen;
                    bool doneOff = offDone || off.Done(laneStart), doneOn = on.Done(laneStart);
                    if (doneOff && !offDone) offDone = true;
                    if (doneOff && doneOn) break;
                    var items = new System.Collections.Generic.List<T63fItem>();
                    while (pos < laneEnd)
                    {
                        double k = r.NextDouble();
                        if (k < 0.12) { items.Add(new T63fItem { Kind = 1, Rear = pos, Len = 4f + (float)r.NextDouble() * 10f }); pos += 3f; continue; }
                        if (k < 0.16) { items.Add(new T63fItem { Kind = 2, Rear = pos }); pos += 2f; continue; }
                        if (k < 0.19) { items.Add(new T63fItem { Kind = 3, Rear = pos, Len = 3f }); pos += 4f; continue; }
                        bool large = r.NextDouble() < 0.15;
                        float len = large ? 12f : 4.2f, v = (float)r.NextDouble() * 13f;
                        double sk = r.NextDouble();
                        float stop = sk < 0.3 ? 0f : sk < 0.45 ? (float)r.NextDouble() * 10f : StopPoint.CarriesOn;
                        items.Add(new T63fItem { Kind = 0, Rear = pos, Len = len, Credit = v * v / 30f + v * T63fTau, Stop = stop, Index = id++, Large = large });
                        pos += len + 1f + (float)r.NextDouble() * (r.NextDouble() < 0.4 ? 2f : 14f);   // sometimes a packed queue
                    }
                    foreach (var it in items)
                    {
                        if (!doneOff) { T63fApply(ref off, it); T63fApply(ref trunc, it); }
                        if (!doneOn) { T63fApply(ref on, it); if (doneOff) readsBeyond++; }
                    }
                    laneStart = laneEnd;
                }
                off.FinishLookPast(); on.FinishLookPast(); trunc.FinishLookPast();
                bool eq = off.HasRoom == on.HasRoom && off.Blocked == on.Blocked && off.MinRoomPredicted == on.MinRoomPredicted && off.Refusal == on.Refusal
                    && off.ProvedOutcome == on.ProvedOutcome && off.EvidenceIndex == on.EvidenceIndex;
                if (eq) same++;
                if (on.ReasonOnly) reasonOnly++;
                if (on.EaseShort) shortOn++;
                if (trunc.EaseShort && !on.EaseShort) clearedBeyond++;
            }
            Console.WriteLine($"  JR-T-063f identity fuzz ({scenes} job-like scenes, queues / zones / red lines / zebras past the packed reach, a quarter with a proved vehicle): 1.7.0 verdict identical {same}/{scenes};"
                + $" read past the reach (reasons only) in {reasonOnly} scenes ({readsBeyond} items), could-stop short {shortOn}, cleared by a reason past the reach {clearedBeyond}");
            Check(same == scenes, $"HasRoom / Blocked / MinRoomPredicted / Refusal / ProvedOutcome identical with the rule on ({same}/{scenes})");
            Check(reasonOnly > 0 && clearedBeyond > 0, "the fuzz reaches the ReasonOnly read and reasons past the reach clear candidates (the owner rule: a reason further on)");
        }

        private static void JrT063fRepoTests()
        {
            string root = RepoRoot();
            if (root == null) return;
            string yb = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRYellowBox.cs"));
            string zs = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "ZebraSections.cs"));
            Check(Regex.Matches(yb, @"BoxEase\.RunsTest\(").Count == 3, "the gate (RunsTest) at the junction line, the band line and the spot re-check");
            Check(yb.Contains("m_WhyNote = keepNote; m_WhyRefusal = keepRefusal; m_WhyNoteDist = keepDist; m_WhyNoteExtra = keepExtra; m_WhyRoomShort = keepShort;")
                && yb.Contains("m_LastBlocker = result < float.MaxValue ? EaseAheadBlocker : keepBlocker;"), "BoxEaseAhead puts the why state back after its probes (review 4)");
            Check(Regex.Matches(yb, @"ProvedBlocked\.PutFor\(").Count == 2 && !Regex.IsMatch(yb, @"ProvedBlocked\.Put\(ref ew"), "ease and carry-on records only through PutFor (short life for every reader)");
            Check(zs.Contains("if (ReasonOnly) { ReasonRead(") && zs.Contains("if (CandidatePending()) { ReasonOnly = true; return false; }"), "past the packed reach: reasons only");
        }
    }
}
