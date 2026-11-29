using System;
using System.Collections.Generic;
using System.Globalization;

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
        /// <summary>Samples needed on BOTH sides for a bin to be compared.</summary>
        public const int MinBinSamples = 20;
        /// <summary>The zipper's cross-lane p10 may sit this far below stock same-lane p10.</summary>
        public const float MergeGapTolerance = 0.5f;

        /// <summary>
        /// Main decision 29 Nov: per follower-speed bin, zipper CROSS-lane merge-gap p10 >= zipper-off SAME-lane following-gap
        /// p10 - 0.5 m (same seed). Bins with fewer than 20 samples on either side are skipped; when a bin has enough zipper
        /// samples but too little stock data, the pooled all-speed p10s are compared once instead.
        /// </summary>
        public static List<string> MergeGapVsStock(Metrics cur, Metrics off)
        {
            var f = new List<string>();
            CultureInfo ci = CultureInfo.InvariantCulture;
            bool pooled = false;
            for (int b = 0; b < SpeedBins.Length; b++)
            {
                float lo = SpeedBins[b], hi = b + 1 < SpeedBins.Length ? SpeedBins[b + 1] : float.MaxValue;
                List<float> z = Gaps(cur, false, lo, hi), st = Gaps(off, true, lo, hi);
                if (z.Count < MinBinSamples) continue;
                if (st.Count < MinBinSamples) { pooled = true; continue; }
                float zp = P10(z), sp = P10(st);
                if (zp < sp - MergeGapTolerance)
                    f.Add(string.Format(ci, "merge gap p10 at {0}-{1} m/s: zipper cross-lane {2:0.00} m < stock same-lane {3:0.00} m - 0.5 (n {4}/{5})",
                        lo, hi == float.MaxValue ? "" : hi.ToString(ci), zp, sp, z.Count, st.Count));
            }
            if (pooled)
            {
                List<float> z = Gaps(cur, false, 0f, float.MaxValue), st = Gaps(off, true, 0f, float.MaxValue);
                if (z.Count >= MinBinSamples && st.Count >= MinBinSamples && P10(z) < P10(st) - MergeGapTolerance)
                    f.Add(string.Format(ci, "merge gap p10 pooled: zipper cross-lane {0:0.00} m < stock same-lane {1:0.00} m - 0.5 (n {2}/{3})",
                        P10(z), P10(st), z.Count, st.Count));
            }
            return f;
        }

        /// <summary>One line per speed bin for the report: zipper cross p10 (n) vs stock same p10 (n).</summary>
        public static string MergeGapTable(Metrics cur, Metrics off)
        {
            var sb = new System.Text.StringBuilder();
            CultureInfo ci = CultureInfo.InvariantCulture;
            for (int b = 0; b < SpeedBins.Length; b++)
            {
                float lo = SpeedBins[b], hi = b + 1 < SpeedBins.Length ? SpeedBins[b + 1] : float.MaxValue;
                List<float> z = Gaps(cur, false, lo, hi), st = Gaps(off, true, lo, hi);
                sb.AppendFormat(ci, "{0}{1}+: x {2} (n{3}) / s {4} (n{5})", b == 0 ? "" : " | ", lo,
                    z.Count > 0 ? P10(z).ToString("0.00", ci) : "-", z.Count, st.Count > 0 ? P10(st).ToString("0.00", ci) : "-", st.Count);
            }
            return sb.ToString();
        }

        private static List<float> Gaps(Metrics m, bool same, float lo, float hi)
        {
            var r = new List<float>();
            foreach (var e in m.MergeSamples) if (e.Same == same && e.V >= lo && e.V < hi) r.Add(e.Gap);
            r.Sort();
            return r;
        }

        private static float P10(List<float> sorted) => sorted[(int)(0.1 * (sorted.Count - 1))];

        public static List<string> Evaluate(ScenarioSpec s, Metrics cur, Metrics off)
        {
            var f = new List<string>();
            CultureInfo ci = CultureInfo.InvariantCulture;
            bool dense = s.Name.StartsWith("a_");
            bool fastBesideSlow = s.Name.StartsWith("b_");
            bool stopStart = s.SignalAt >= 0f;
            double stallMax = stopStart ? off.StallVehSec + StallTolerance : StallTolerance;
            if (cur.StallVehSec > stallMax)
                f.Add(string.Format(ci, "upstream stall {0:0.0} veh-s while the merge is free > {1:0.0}", cur.StallVehSec, stallMax));
            double share = dense ? ThroughputShareDense : ThroughputShare;
            if (cur.Throughput < off.Throughput * share)
                f.Add(string.Format(ci, "throughput {0:0.0}/min < {1:0%} of baseline {2:0.0}", cur.Throughput, share, off.Throughput));
            // (b): the fast lane legitimately passes crawling cars far behind in order; there only "no more than stock"
            double maxOvertakes = fastBesideSlow ? off.Overtakes : Math.Max(1.0, OvertakesPerCar * cur.Through);
            if (cur.Overtakes > maxOvertakes)
                f.Add(string.Format(ci, "overtakes in zone {0} > {1:0}", cur.Overtakes, maxOvertakes));
            if (cur.HardBrakes > off.HardBrakes)
                f.Add(string.Format(ci, "hard brakes {0} > baseline {1}", cur.HardBrakes, off.HardBrakes));
            double flipMean = Math.Max(1.0, off.FlipsMean);
            if (cur.FlipsMean > flipMean)
                f.Add(string.Format(ci, "sign flips {0:0.00}/car > {1:0.00}", cur.FlipsMean, flipMean));
            if (cur.FlipsOver1Share > off.FlipsOver1Share + FlipShareTolerance)
                f.Add(string.Format(ci, "cars with >1 flip {0:0%} > baseline {1:0%} + 5%", cur.FlipsOver1Share, off.FlipsOver1Share));
            // as close as the game allows, never closer (main decision 29 Nov, replaces "too-close events <= baseline"): per
            // follower-speed bin the zipper's cross-lane merge-gap p10 is at least the zipper-off run's same-lane following-gap
            // p10 - 0.5 m. The stock-tightest formula (tc) stays a reported column only: stock following itself scores below it.
            f.AddRange(MergeGapVsStock(cur, off));
            // never side by side at the merge
            if (cur.GapMin != float.MaxValue && cur.GapMin < 0f)
                f.Add(string.Format(ci, "min merge gap {0:0.00} m < 0 (side by side at the merge)", cur.GapMin));
            double churn = cur.Minutes > 0 ? (cur.LocksDropped + cur.LocksReversed) / cur.Minutes : 0;
            if (churn > ChurnPerMinute)
                f.Add(string.Format(ci, "lock churn {0:0.0}/min (dropped {1}, reversed {2}) > {3}", churn, cur.LocksDropped, cur.LocksReversed, ChurnPerMinute));
            if (cur.MeanTravel > off.MeanTravel * TravelFactor + TravelSlack)
                f.Add(string.Format(ci, "mean time to merge {0:0.0} s > baseline {1:0.0} s * 1.1 + 1", cur.MeanTravel, off.MeanTravel));
            if (cur.Backlog > off.Backlog + 2)
                f.Add(string.Format(ci, "spawn backlog {0} > baseline {1} + 2 (queue reached the lane start)", cur.Backlog, off.Backlog));
            return f;
        }
    }
}
