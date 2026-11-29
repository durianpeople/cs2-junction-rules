using System;
using System.Collections.Generic;
using JunctionRules.Core;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-080 (owner 28 Nov 2026, zipper item 3): which part of a road marking lane is the lane line BETWEEN the merging
    /// lanes of a zipper merge, so it can be hidden (the taper stays empty like stock paint without a divider; edge lines,
    /// centre lines and the line to a lane that does not take part stay). Game-free; Zipper/ZipperMarkingSystem.cs feeds
    /// the junction's marking lanes and car lanes and hands the ranges to the marking hide (Paint/MarkingHider.cs).
    ///
    /// The test, at sample points along the marking curve (plan, X/Z):
    /// - For every car lane of the junction, the nearest point q of its curve. The lane counts at this sample only when it
    ///   runs ALONGSIDE the marking there: q lies across the marking (q inside the lane's curve, or at its end but at most
    ///   <see cref="AlongTolerance"/> along the marking, so a lane that has ended or not begun yet does not count), within <see cref="MaxOffset"/> sideways, and its direction
    ///   at q is within <see cref="MaxAngleDeg"/> of the marking's (either way round: oncoming lanes count, crossing turns
    ///   do not). Its side is the sign of the sideways offset.
    /// - The sample is "between" when the nearest lane on the left and the nearest lane on the right are both source lanes of
    ///   this zipper (node lanes starting at one of its source lane ends) and start at DIFFERENT source lane ends. A lane
    ///   within <see cref="ConvergeTolerance"/> of the marking counts on both sides (where the merging lanes meet).
    ///   So: an edge line has no lane on one side (kept); a centre line has an oncoming lane on one side (kept); the line
    ///   between a source lane and a lane that does not merge has that lane as nearest neighbour (kept); in a 3-lane merge
    ///   both dividers are between two sources (both hidden).
    /// - Runs of "between" samples become curve-delta ranges (gaps shorter than <see cref="GapFill"/> closed, runs shorter
    ///   than <see cref="MinRun"/> dropped, ends snapped to 0 / 1).
    /// </summary>
    public static class ZipDivider
    {
        /// <summary>A lane counts only within this sideways distance of the marking (m): half of a wide lane plus margin.</summary>
        public const double MaxOffset = 4.0;
        /// <summary>The lane's nearest point must lie across the marking: at most this far along it (m).</summary>
        public const double AlongTolerance = 0.5;
        /// <summary>A lane this close to the marking (m) counts on both sides (merging lanes meeting).</summary>
        public const double ConvergeTolerance = 0.25;
        /// <summary>Lane and marking directions within this angle (either way round) count as alongside.</summary>
        public const double MaxAngleDeg = 30;
        /// <summary>Plan step between samples along the marking (m).</summary>
        public const double SampleStep = 0.25;
        public const int MaxSamples = 400;
        /// <summary>Gaps between hidden runs shorter than this (m) are hidden too (one odd sample does not leave a dash).</summary>
        public const double GapFill = 1.0;
        /// <summary>A hidden run shorter than this (m) is dropped.</summary>
        public const double MinRun = 0.5;

        /// <summary>A car lane of the junction for the test.</summary>
        public struct Lane
        {
            public MarkingMask.Curve Curve;
            /// <summary>True: the lane starts at one of this zipper's source lane ends.</summary>
            public bool Source;
            /// <summary>Which source lane end it starts at (any id; equal = same source lane).</summary>
            public long Group;

            public Lane(MarkingMask.Curve curve, bool source, long group) { Curve = curve; Source = source; Group = group; }
        }

        /// <summary>The curve-delta ranges of <paramref name="marking"/> that lie between two merging lanes; empty when none.</summary>
        public static List<MarkingMask.Range> Ranges(MarkingMask.Curve marking, IList<Lane> lanes)
        {
            var result = new List<MarkingMask.Range>();
            double length = MarkingMask.PlanLength(marking, 0, 1);
            if (length < 1e-3 || lanes == null || lanes.Count < 2) return result;
            int n = Math.Max(2, Math.Min(MaxSamples, (int)Math.Ceiling(length / SampleStep)));
            var between = new bool[n];
            for (int i = 0; i < n; i++) between[i] = Between(marking, (i + 0.5) / n, lanes);

            // runs -> cell ranges [i/n, (j+1)/n]
            double cell = length / n;
            var runs = new List<(int A, int B)>();
            for (int i = 0; i < n; i++)
            {
                if (!between[i]) continue;
                int j = i;
                while (j + 1 < n && between[j + 1]) j++;
                if (runs.Count > 0 && (i - runs[runs.Count - 1].B - 1) * cell < GapFill) runs[runs.Count - 1] = (runs[runs.Count - 1].A, j);
                else runs.Add((i, j));
                i = j;
            }
            foreach (var r in runs)
            {
                if ((r.B - r.A + 1) * cell < MinRun) continue;
                result.Add(new MarkingMask.Range(r.A == 0 ? 0.0 : (double)r.A / n, r.B == n - 1 ? 1.0 : (double)(r.B + 1) / n));
            }
            return result;
        }

        /// <summary>The test at one point of the marking (curve delta <paramref name="t"/>); see the class summary.</summary>
        public static bool Between(MarkingMask.Curve marking, double t, IList<Lane> lanes)
        {
            V2 p = marking.PositionXZ(t);
            V2 dir = Tangent(marking, t);
            if (dir.Length < 1e-9) return false;
            V2 left = dir.Left;
            double cosMax = Math.Cos(MaxAngleDeg * Math.PI / 180);
            int negBest = -1, posBest = -1;
            double negS = double.NegativeInfinity, posS = double.PositiveInfinity;
            for (int k = 0; k < lanes.Count; k++)
            {
                double u = Nearest(lanes[k].Curve, p);
                V2 d = lanes[k].Curve.PositionXZ(u) - p;
                bool interior = u > 1e-3 && u < 1 - 1e-3;   // an interior nearest point is square to the lane: alongside
                if (!interior && Math.Abs(V2.Dot(d, dir)) > AlongTolerance) continue;
                double s = V2.Dot(d, left);
                if (Math.Abs(s) > MaxOffset) continue;
                V2 ld = Tangent(lanes[k].Curve, u);
                if (ld.Length < 1e-9 || Math.Abs(V2.Dot(ld, dir)) < cosMax) continue;
                // nearest on the right (s < 0; a converged lane counts here too) and on the left (s > 0, or converged)
                if (s < ConvergeTolerance && s > negS) { negS = s; negBest = k; }
                if (s > -ConvergeTolerance && s < posS) { posS = s; posBest = k; }
            }
            if (negBest < 0 || posBest < 0 || negBest == posBest) return false;
            Lane a = lanes[negBest], b = lanes[posBest];
            return a.Source && b.Source && a.Group != b.Group;
        }

        /// <summary>Unit plan direction of the curve at <paramref name="t"/> (central difference).</summary>
        public static V2 Tangent(MarkingMask.Curve c, double t)
        {
            const double h = 1e-3;
            double a = Math.Max(0, t - h), b = Math.Min(1, t + h);
            return (c.PositionXZ(b) - c.PositionXZ(a)).Normalized;
        }

        /// <summary>Curve delta of the plan point of <paramref name="c"/> nearest to <paramref name="p"/> (32 samples, then refined).</summary>
        public static double Nearest(MarkingMask.Curve c, V2 p)
        {
            const int k = 32;
            int best = 0;
            double bestD = double.PositiveInfinity;
            for (int i = 0; i <= k; i++)
            {
                double d = V2.Distance(c.PositionXZ((double)i / k), p);
                if (d < bestD) { bestD = d; best = i; }
            }
            double lo = Math.Max(0, (best - 1.0) / k), hi = Math.Min(1, (best + 1.0) / k);
            for (int it = 0; it < 40; it++)
            {
                double m1 = lo + (hi - lo) / 3, m2 = hi - (hi - lo) / 3;
                if (V2.Distance(c.PositionXZ(m1), p) <= V2.Distance(c.PositionXZ(m2), p)) hi = m2; else lo = m1;
            }
            return 0.5 * (lo + hi);
        }
    }
}
