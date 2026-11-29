using System;
using System.Collections.Generic;
using System.Globalization;
using JunctionRules.Zipper;

namespace JunctionRules.Tests.ZipSim
{
    /// <summary>
    /// JR-T-079 pass criteria: what a zipper implementation must achieve per scenario against the "zipper off" baseline of
    /// the same seed (stock merge give-way only). Evaluate returns the unmet criteria (empty = pass). Asserted only in gate
    /// mode (JR_ZIPSIM_GATE=1); the report mode prints them. Justification per criterion in the JR-T-079 digest.
    /// </summary>
    public static class ZipSimCriteria
    {
        /// <summary>Upstream stall allowed (vehicle-seconds; a handful of updates of sampling noise). Absolute for every
        /// scenario with a free downstream (the brief: NO upstream stall while the merge is free); only (h) stop-start
        /// compares with the baseline (+ this tolerance).</summary>
        public const double StallTolerance = 5.0;
        /// <summary>Throughput share of the baseline that must be kept (dense (a): the brief's ">= baseline", 1% noise).</summary>
        public const double ThroughputShare = 0.97, ThroughputShareDense = 0.99;
        /// <summary>Overtakes inside the zone (swaps beyond the 1 m tie) allowed per car through the merge.</summary>
        public const double OvertakesPerCar = 0.02;
        /// <summary>Lock churn (dropped + reversed) allowed per minute.</summary>
        public const double ChurnPerMinute = 2.0;
        /// <summary>Accel/decel sign flips: mean per car at most max(1, baseline); share of cars with more than 1 at most baseline + 5%.</summary>
        public const double FlipShareTolerance = 0.05;
        /// <summary>Mean spawn-to-merge time at most baseline * 1.1 + 1 s.</summary>
        public const double TravelFactor = 1.10, TravelSlack = 1.0;

        /// <summary>Follower-speed bins (m/s, lower bounds; the last is open) for the merge-gap criterion.</summary>
        public static readonly float[] SpeedBins = { 6f, 9f, 12f, 13.5f, 15f };
        /// <summary>Samples needed on BOTH sides (after pooling the seeds) for a bin to be compared.</summary>
        public const int MinBinSamples = 20;
        /// <summary>The zipper's cross-lane p10 may sit this far below stock same-lane p10.</summary>
        public const float MergeGapTolerance = 0.5f;
        /// <summary>Criterion change 11 (main decision 29 Nov, owner ruling G): speed loss p90 allowance (m/s) for the gentle
        /// drop-back that opens the game's following gap.</summary>
        public const float SpeedLossAllowance = 1.0f;

        /// <summary>Seed offsets whose merge events are pooled for the merge-gap criterion (base seed + 3 extra; the same
        /// offsets for the zipper and the zipper-off runs). Main decision 29 Nov (2).</summary>
        public static readonly int[] GapSeedOffsets = { 0, 100, 200, 300 };

        /// <summary>Criterion change 9 (owner O3): a zipper cross-lane merge sample may sit this far (m) below the crash-free
        /// minimum of its pair before it counts as below.</summary>
        public const float CrashFreeTolerance = 0.3f;
        /// <summary>Criterion change 9: share of pooled zipper cross-lane samples allowed below the crash-free minimum - tolerance (p1).</summary>
        public const double CrashFreeShare = 0.01;

        /// <summary>
        /// Criterion change 9 (main decision 29 Nov, owner O3; replaces the merge-gap-vs-stock-following criterion of changes
        /// 1/2/4/5/6): per zipper CROSS-lane merge sample (follower speed vF, leader speed vL, bumper gap at the follower's
        /// crossing, seen basis), the gap must be >= the crash-free minimum ZipStock.CrashFreeGap(vF, vL) = stock standstill
        /// distance 1.4 m + max(0, (vF² - vL²) / (2 * 2.5)) less 0.3 m; at most 1% of the samples pooled over
        /// <see cref="GapSeedOffsets"/> may be below (p1). No samples = pass.
        /// </summary>
        public static List<string> MergeGapVsCrashFree(IList<Metrics> cur)
        {
            var f = new List<string>();
            int n = 0, below = 0;
            float worst = float.MaxValue;
            foreach (Metrics m in cur)
                foreach (var e in m.MergeSamples)
                {
                    if (e.Same) continue;
                    n++;
                    float d = e.Gap - ZipStock.CrashFreeGap(e.V, e.LeaderV);
                    worst = Math.Min(worst, d);
                    if (d < -CrashFreeTolerance) below++;
                }
            if (n > 0 && below > CrashFreeShare * n)
                f.Add(string.Format(CultureInfo.InvariantCulture, "merge gap below the crash-free minimum - 0.3 m in {0} of {1} cross-lane samples ({2:0.0%} > 1%; worst {3:0.00} m)",
                    below, n, (double)below / n, worst));
            return f;
        }

        /// <summary>Report (criterion change 9): pooled zipper cross-lane samples, share below the crash-free minimum - 0.3 m.</summary>
        public static string CrashFreeTable(IList<Metrics> cur)
        {
            int n = 0, below = 0;
            var d = new List<float>();
            foreach (Metrics m in cur)
                foreach (var e in m.MergeSamples)
                    if (!e.Same) { n++; float x = e.Gap - ZipStock.CrashFreeGap(e.V, e.LeaderV); d.Add(x); if (x < -CrashFreeTolerance) below++; }
            return n == 0 ? "crash-free: no cross-lane samples" : string.Format(CultureInfo.InvariantCulture,
                "crash-free: gap - minimum p1 {0:0.00} / p10 {1:0.00} / min {2:0.00} m; below-0.3 {3} of {4} ({5:0.0%})", Quantile(d, 0.01), Quantile(d, 0.1), Quantile(d, 0), below, n, (double)below / n);
        }

        /// <summary>Criterion change 8 (owner F1): other-lane cars allowed to cross the merge during one wait of a lane's front
        /// car (slow below ZipSimulator.StarveSpeed within ZipSimulator.StarveWithin): strict one for one.</summary>
        public const int StarvePassMax = 1;   // per other lane (change 8b)
        /// <summary>Criterion change 8 (owner O2): merge speed median and p10 may sit this far (m/s) below the zipper-off run's.</summary>
        public const float MergeSpeedTolerance = 0.5f;
        /// <summary>Criterion change 8 (owner O2): in the light scenario (c) the merge speed median is at least this share of the
        /// source lane limit.</summary>
        public const float LightMergeSpeedShare = 0.9f;

        /// <summary>Quantile q of a list (sorted copy; NaN when empty).</summary>
        public static float Quantile(IList<float> xs, double q)
        {
            if (xs.Count == 0) return float.NaN;
            var r = new List<float>(xs);
            r.Sort();
            return r[(int)(q * (r.Count - 1))];
        }

        public static float Mean(IList<float> xs)
        {
            if (xs.Count == 0) return float.NaN;
            double t = 0; foreach (float x in xs) t += x;
            return (float)(t / xs.Count);
        }

        /// <summary>Report line (criterion change 8): speed loss mean/p90 and merge speed median/p10, zipper vs zipper-off.</summary>
        public static string SpeedTable(Metrics cur, Metrics off) => string.Format(CultureInfo.InvariantCulture,
            "speed loss mean/p90 cur {0:0.00}/{1:0.00} off {2:0.00}/{3:0.00} | merge speed median/p10 cur {4:0.00}/{5:0.00} off {6:0.00}/{7:0.00}",
            Mean(cur.SpeedLoss), Quantile(cur.SpeedLoss, 0.9), Mean(off.SpeedLoss), Quantile(off.SpeedLoss, 0.9),
            Quantile(cur.MergeSpeeds, 0.5), Quantile(cur.MergeSpeeds, 0.1), Quantile(off.MergeSpeeds, 0.5), Quantile(off.MergeSpeeds, 0.1));

        /// <summary>Report line (criterion changes 13 + 14): late-braking share (share of a car's zone speed reduction made in the
        /// last 20 m; cars with a zone reduction >= 1.0 m/s only) mean/p90 and cars counted, zipper vs zipper-off, pooled over
        /// <see cref="GapSeedOffsets"/> when the pooled runs are given; says whether it is gated (>= 20 cars on both sides).</summary>
        public static string LateTable(Metrics cur, Metrics off, IList<Metrics> curGap = null, IList<Metrics> offGap = null)
        {
            List<float> c = PooledLate(cur, curGap), o = PooledLate(off, offGap);
            return string.Format(CultureInfo.InvariantCulture,
                "late braking share (last {0:0} m, zone reduction >= {7:0.0} m/s, seeds pooled) mean/p90 cur {1:0.00}/{2:0.00} (n{3}) off {4:0.00}/{5:0.00} (n{6}) ({8})",
                ZipSimulator.LateMetres, Mean(c), Quantile(c, 0.9), c.Count, Mean(o), Quantile(o, 0.9), o.Count, ZipSimulator.LateMinDrop,
                LateGated(c, o) ? "gated: cur mean <= off mean, criterion changes 13/14" : "report only: < " + ZipSimulator.LateMinCars + " cars counted, criterion change 14");
        }

        /// <summary>Criterion change 14: late-braking shares of the base run, or of all pooled runs when given.</summary>
        public static List<float> PooledLate(Metrics run, IList<Metrics> pooled)
        {
            var all = new List<float>();
            if (pooled == null || pooled.Count == 0) all.AddRange(run.LateBrakeShare);
            else foreach (Metrics m in pooled) all.AddRange(m.LateBrakeShare);
            return all;
        }

        /// <summary>Criterion change 14: gated only with >= <see cref="ZipSimulator.LateMinCars"/> counted cars on both sides.</summary>
        public static bool LateGated(List<float> cur, List<float> off) =>
            cur.Count >= ZipSimulator.LateMinCars && off.Count >= ZipSimulator.LateMinCars;

        /// <summary>Report line (JR-T-077d, main 29 Nov): per-car peak deceleration in the zone, p50/p90 (m/s^2), zipper vs
        /// zipper-off. Report only.</summary>
        public static string DecelTable(Metrics cur, Metrics off) => string.Format(CultureInfo.InvariantCulture,
            "peak decel per car p50/p90 cur {0:0.00}/{1:0.00} off {2:0.00}/{3:0.00} m/s2 (report only)",
            Quantile(cur.PeakDecel, 0.5), Quantile(cur.PeakDecel, 0.9), Quantile(off.PeakDecel, 0.5), Quantile(off.PeakDecel, 0.9));

        /// <summary>Dense scenarios, where at least one speed bin must be evaluated (no vacuous pass).</summary>
        public static bool NeedsGapBin(ScenarioSpec s) =>
            s.Name.StartsWith("a_") || s.Name.StartsWith("d_") || s.Name.StartsWith("e_") || s.Name.StartsWith("f_");

        /// <summary>
        /// Main decision 29 Nov (2): per follower-speed bin, zipper CROSS-lane merge-gap p10 >= zipper-off SAME-lane
        /// following-gap p10 - 0.5 m, samples pooled over <see cref="GapSeedOffsets"/>. Bins with fewer than 20 samples on
        /// either side are skipped; there is no all-speeds fallback (different speed mixes on the two sides). In the dense
        /// scenarios no evaluated bin is a failure ("insufficient data").
        /// Main decision 29 Nov (4): a stock same-lane sample counts only when the follower is actually following (the stock
        /// following rule holds it below its free speed, Metrics.MergeSamples.Following); free-arriving pairs are arrival
        /// spacing, not following distance. The zipper cross-lane side is unchanged.
        /// Main decision 29 Nov (5, final): a bin with 20+ zipper cross-lane samples but fewer than 20 stock following samples
        /// compares against the game's own following rule instead: p10 of the per-sample rule gaps (ZipStock.StockGapFor at the
        /// pair's speeds: the planner's full-gap function, same seen-gap basis) - 0.5 m. Such a bin counts as evaluated for the dense guard.
        /// Main decision 29 Nov (6): per sample the reference is min(stock reference, reachable gap ZipPlanner.ZoneGap), so a
        /// zone too short to open the stock gap at the easing rate is judged against what it can open (general, any scenario).
        /// </summary>
        public static List<string> MergeGapVsStock(ScenarioSpec s, IList<Metrics> cur, IList<Metrics> off)
        {
            var f = new List<string>();
            CultureInfo ci = CultureInfo.InvariantCulture;
            int evaluated = 0;
            for (int b = 0; b < SpeedBins.Length; b++)
            {
                float lo = SpeedBins[b], hi = b + 1 < SpeedBins.Length ? SpeedBins[b + 1] : float.MaxValue;
                List<float> z = Gaps(cur, false, lo, hi), st = Gaps(off, true, lo, hi);
                if (z.Count < MinBinSamples) continue;
                bool rule = st.Count < MinBinSamples;
                evaluated++;
                float zp = P10(z), sp = Reference(cur, lo, hi, rule ? float.NaN : P10(st));
                if (zp < sp - MergeGapTolerance)
                    f.Add(string.Format(ci, "merge gap p10 at {0}-{1} m/s: zipper cross-lane {2:0.00} m < {3} {4:0.00} m - 0.5 (n {5}/{6})",
                        lo, hi == float.MaxValue ? "" : hi.ToString(ci), zp, rule ? "game following rule ref" : "stock same-lane ref", sp, z.Count, st.Count));
            }
            if (evaluated == 0 && NeedsGapBin(s))
                f.Add("merge gap vs stock following: insufficient data (no speed bin with 20+ samples on both sides)");
            return f;
        }

        /// <summary>One line per speed bin for the report: zipper cross p10 (n) vs stock same p10 (n), pooled seeds.</summary>
        public static string MergeGapTable(IList<Metrics> cur, IList<Metrics> off)
        {
            var sb = new System.Text.StringBuilder();
            CultureInfo ci = CultureInfo.InvariantCulture;
            int evaluated = 0;
            for (int b = 0; b < SpeedBins.Length; b++)
            {
                float lo = SpeedBins[b], hi = b + 1 < SpeedBins.Length ? SpeedBins[b + 1] : float.MaxValue;
                List<float> z = Gaps(cur, false, lo, hi), st = Gaps(off, true, lo, hi);
                bool ok = z.Count >= MinBinSamples;
                bool rule = ok && st.Count < MinBinSamples;
                if (ok) evaluated++;
                sb.AppendFormat(ci, "{0}{1}+: x {2} (n{3}) / s {4} (n{5}){6}", b == 0 ? "" : " | ", lo,
                    z.Count > 0 ? P10(z).ToString("0.00", ci) : "-", z.Count, st.Count > 0 ? P10(st).ToString("0.00", ci) : "-", st.Count,
                    !ok ? " skip" : (rule ? " / rule " : " (rule ") + P10(RuleGaps(cur, lo, hi)).ToString("0.00", ci) + (rule ? "" : " info)")
                    + (ok ? " ref " + Reference(cur, lo, hi, rule ? float.NaN : P10(st)).ToString("0.00", ci) : ""));
            }
            if (evaluated == 0) sb.Append(" | no bin evaluated");
            return sb.ToString();
        }

        private static List<float> Gaps(IList<Metrics> ms, bool same, float lo, float hi)
        {
            var r = new List<float>();
            foreach (Metrics m in ms)
                foreach (var e in m.MergeSamples) if (e.Same == same && (!same || e.Following) && e.V >= lo && e.V < hi) r.Add(e.Gap);
            r.Sort();
            return r;
        }

        /// <summary>
        /// The bin's reference p10 over the zipper cross-lane samples: per sample min(stock reference, reach), where the stock
        /// reference is the empirical stock following p10 <paramref name="stock"/> (NaN = fallback to the sample's rule gap,
        /// decision 5) and reach is the gap the follower can open over its zone at the easing rate (ZipPlanner.ZoneGap, R3;
        /// main decision 29 Nov, 6: short zones are judged against the reachable gap). Long zones: reach exceeds the reference.
        /// </summary>
        private static float Reference(IList<Metrics> ms, float lo, float hi, float stock)
        {
            var r = new List<float>();
            foreach (Metrics m in ms)
                foreach (var e in m.MergeSamples)
                    if (!e.Same && e.V >= lo && e.V < hi) r.Add(Math.Min(float.IsNaN(stock) ? e.RuleGap : stock, e.Reach));
            r.Sort();
            return P10(r);
        }

        /// <summary>Main decision 29 Nov (5): the game's own following gap per zipper cross-lane sample (fallback reference).</summary>
        private static List<float> RuleGaps(IList<Metrics> ms, float lo, float hi)
        {
            var r = new List<float>();
            foreach (Metrics m in ms)
                foreach (var e in m.MergeSamples) if (!e.Same && e.V >= lo && e.V < hi) r.Add(e.RuleGap);
            r.Sort();
            return r;
        }

        private static float P10(List<float> sorted) => sorted[(int)(0.1 * (sorted.Count - 1))];

        /// <param name="curGap">zipper runs over <see cref="GapSeedOffsets"/> for the merge-gap criterion (null = just cur)</param>
        /// <param name="offGap">zipper-off runs over the same offsets (null = just off)</param>
        public static List<string> Evaluate(ScenarioSpec s, Metrics cur, Metrics off, IList<Metrics> curGap = null, IList<Metrics> offGap = null)
        {
            var f = new List<string>();
            CultureInfo ci = CultureInfo.InvariantCulture;
            bool dense = s.Name.StartsWith("a_");
            bool stopStart = s.SignalAt >= 0f;
            // criterion change 10 (main decision 29 Nov, owner ruling 2: always closest-first): in (b) the owner accepts the fast
            // lane slowing behind crawlers, so throughput, speed loss, stall and time to merge vs stock are report-only there; (b)
            // is judged on order (0 violations), fairness (starvation), safety (crash-free, min gap, hard brakes) and gentleness
            // (flips) plus: no fast-lane car stops while its ordered leader still moves (> 2 m/s)
            bool closestFirstOnly = s.Name.StartsWith("b_");
            double stallMax = stopStart ? off.StallVehSec + StallTolerance : StallTolerance;
            if (!closestFirstOnly && cur.StallVehSec > stallMax)
                f.Add(string.Format(ci, "upstream stall {0:0.0} veh-s while the merge is free > {1:0.0}", cur.StallVehSec, stallMax));
            double share = dense ? ThroughputShareDense : ThroughputShare;
            if (!closestFirstOnly && cur.Throughput < off.Throughput * share)
                f.Add(string.Format(ci, "throughput {0:0.0}/min < {1:0%} of baseline {2:0.0}", cur.Throughput, share, off.Throughput));
            // main decision 29 Nov (7): overtakes split. Order violations (a car passes one ahead of it in the merge order or
            // its locked leader: the owner's no-overtaking rule) <= max(1, 2% of cars) everywhere; position passes (the passer
            // was the ordered leader: a feasibility reversal) <= the zipper-off baseline's overtakes everywhere.
            double maxViolations = closestFirstOnly ? 0.0 : Math.Max(1.0, OvertakesPerCar * cur.Through);
            if (cur.OrderViolations > maxViolations)
                f.Add(string.Format(ci, "overtakes in zone (order violations) {0} > {1:0}", cur.OrderViolations, maxViolations));
            if (cur.PositionPasses > off.Overtakes)
                f.Add(string.Format(ci, "position passes in zone {0} > baseline overtakes {1}", cur.PositionPasses, off.Overtakes));
            if (cur.HardBrakes > off.HardBrakes)
                f.Add(string.Format(ci, "hard brakes {0} > baseline {1}", cur.HardBrakes, off.HardBrakes));
            double flipMean = Math.Max(1.0, off.FlipsMean);
            if (cur.FlipsMean > flipMean)
                f.Add(string.Format(ci, "sign flips {0:0.00}/car > {1:0.00}", cur.FlipsMean, flipMean));
            if (cur.FlipsOver1Share > off.FlipsOver1Share + FlipShareTolerance)
                f.Add(string.Format(ci, "cars with >1 flip {0:0%} > baseline {1:0%} + 5%", cur.FlipsOver1Share, off.FlipsOver1Share));
            // as close as the game allows, never closer (main decision 29 Nov, replaces "too-close events <= baseline"): per
            // follower-speed bin the zipper's cross-lane merge-gap p10 is at least the zipper-off run's same-lane following-gap
            // p10 - 0.5 m, seeds pooled (decision 2). The stock-tightest formula (tc) stays a reported column only: stock following itself scores below it.
            // criterion change 9 (main decision 29 Nov, owner O3) replaces it: cross-lane merge gaps vs the crash-free minimum
            // (MergeGapVsStock stays for the report table only)
            f.AddRange(MergeGapVsCrashFree(curGap ?? new[] { cur }));
            // never side by side at the merge, on every pooled seed (main decision 29 Nov, 3)
            IList<Metrics> all = curGap ?? new[] { cur };
            for (int i = 0; i < all.Count; i++)
                if (all[i].GapMin != float.MaxValue && all[i].GapMin < 0f)
                    f.Add(string.Format(ci, "min merge gap {0:0.00} m < 0 at seed offset {1} (side by side at the merge)", all[i].GapMin,
                        curGap == null ? 0 : GapSeedOffsets[i]));
            double churn = cur.Minutes > 0 ? (cur.LocksDropped + cur.LocksReversed) / cur.Minutes : 0;
            if (churn > ChurnPerMinute)
                f.Add(string.Format(ci, "lock churn {0:0.0}/min (dropped {1}, reversed {2}) > {3}", churn, cur.LocksDropped, cur.LocksReversed, ChurnPerMinute));
            if (!closestFirstOnly && cur.MeanTravel > off.MeanTravel * TravelFactor + TravelSlack)
                f.Add(string.Format(ci, "mean time to merge {0:0.0} s > baseline {1:0.0} s * 1.1 + 1", cur.MeanTravel, off.MeanTravel));
            // criterion change 8 (main decision 29 Nov, owner F1 + O1 + O2):
            // (1) starvation: during one wait of a lane's front car (slow < 3 m/s within 30 m), at most 1 other-lane car crosses
            //     the merge, every lane, every pooled seed (the report's pooled maximum). Working-vehicle blocks: none modelled yet.
            //     Change 8b (main decision 29 Nov, round robin): at most 1 car from EACH other lane (n lanes: <= n - 1 in total,
            //     never 2 from the same lane); two lanes unchanged.
            for (int l = 0; l < cur.StarvePass.Length; l++)
            {
                int worst = 0, seeds = 0;
                foreach (Metrics m in all)
                    if (l < m.StarvePassPerLane.Length && m.StarvePassPerLane[l] > StarvePassMax) { worst = Math.Max(worst, m.StarvePassPerLane[l]); seeds++; }
                if (seeds > 0)
                    f.Add(string.Format(ci, "starvation: lane {0} front car waited while {1} cars of one other lane crossed > {2} ({3} of {4} pooled seeds)", l, worst, StarvePassMax, seeds, all.Count));
            }
            // (O1 a) the stall check above counts cars anywhere before the merge point (ZipSimulator.StallBeyond = 0)
            // (O1 b) per-car speed loss in the zone (entry speed - lowest speed): zipper p90 <= zipper-off p90
            // criterion change 11 (main decision 29 Nov, owner ruling G): a gentle drop-back to open the game's gap is allowed:
            // zipper mean <= zipper-off mean AND zipper p90 <= max(zipper-off p90, SpeedLossAllowance)
            float lossCur = Quantile(cur.SpeedLoss, 0.9), lossOff = Quantile(off.SpeedLoss, 0.9);
            float meanCur = Mean(cur.SpeedLoss), meanOff = Mean(off.SpeedLoss);
            // criterion change 12 (main decision 29 Nov, owner F1): in (i) the fast lane slows to give the queue its turns while
            // stock starves the queue (low entry speeds, small losses): speed loss mean/p90 are report-only there
            bool lossReportOnly = closestFirstOnly || s.Name.StartsWith("i_");
            if (!lossReportOnly && meanCur > meanOff)
                f.Add(string.Format(ci, "speed loss mean {0:0.00} m/s > baseline {1:0.00}", meanCur, meanOff));
            if (!lossReportOnly && lossCur > Math.Max(lossOff, SpeedLossAllowance))
                f.Add(string.Format(ci, "speed loss p90 {0:0.00} m/s > max(baseline {1:0.00}, {2:0.0})", lossCur, lossOff, SpeedLossAllowance));
            // (O2) merge speed median and p10 >= zipper-off - 0.5 m/s; light (c): median >= 90% of the source lane limit
            float medCur = Quantile(cur.MergeSpeeds, 0.5), medOff = Quantile(off.MergeSpeeds, 0.5);
            float p10Cur = Quantile(cur.MergeSpeeds, 0.1), p10Off = Quantile(off.MergeSpeeds, 0.1);
            if (medCur < medOff - MergeSpeedTolerance)
                f.Add(string.Format(ci, "merge speed median {0:0.00} m/s < baseline {1:0.00} - 0.5", medCur, medOff));
            if (p10Cur < p10Off - MergeSpeedTolerance)
                f.Add(string.Format(ci, "merge speed p10 {0:0.00} m/s < baseline {1:0.00} - 0.5", p10Cur, p10Off));
            if (s.Name.StartsWith("c_") && medCur < LightMergeSpeedShare * s.Lanes[0].Limit)
                f.Add(string.Format(ci, "light traffic merge speed median {0:0.00} m/s < 90% of the lane limit {1:0.00}", medCur, s.Lanes[0].Limit));
            if (closestFirstOnly && cur.FastStopsBehindMoving > 0)
                f.Add(string.Format(ci, "fast-lane stops while the ordered leader moves > 2 m/s: {0} > 0", cur.FastStopsBehindMoving));
            // criterion change 13 (main decision 29 Nov, owner N1 "shed speed sooner"): per car, the share of its zone speed
            // reduction made in the last 20 m before the merge point; zipper mean <= zipper-off mean in every scenario (p90
            // reported). Criterion change 14 (main decision 29 Nov): only real slowdowns count (zone reduction >= 1.0 m/s), the
            // shares are pooled over the gap seed offsets, and the comparison is gated only with >= 20 counted cars on both
            // sides (fewer = report only: under N1 the few counted cars were stock give-way dips, not zipper braking).
            List<float> lateCur = PooledLate(cur, curGap), lateOff = PooledLate(off, offGap);
            if (LateGated(lateCur, lateOff) && Mean(lateCur) > Mean(lateOff))
                f.Add(string.Format(ci, "late braking share mean {0:0.00} > baseline {1:0.00} (share of zone speed reduction in the last {2:0} m, n{3}/n{4} pooled)",
                    Mean(lateCur), Mean(lateOff), ZipSimulator.LateMetres, lateCur.Count, lateOff.Count));
            if (cur.Backlog > off.Backlog + 2)
                f.Add(string.Format(ci, "spawn backlog {0} > baseline {1} + 2 (queue reached the lane start)", cur.Backlog, off.Backlog));
            return f;
        }
    }
}
