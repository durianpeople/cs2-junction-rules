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
            // as close as the game allows, never closer: merge events below the stock-tightest gap (safety 0.1 s, the pair's
            // speeds) - 0.5 m at most as many as stock itself produces
            if (cur.TooClose > off.TooClose)
                f.Add(string.Format(ci, "merge gaps below the stock-tightest gap: {0} > baseline {1} (min {2:0.0} m, p10 {3:0.0} m)", cur.TooClose, off.TooClose, cur.GapMin, cur.GapP10));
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
