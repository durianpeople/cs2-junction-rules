using System;
using System.Collections.Generic;

namespace JunctionRules.Zipper
{
    /// <summary>A 3D point or vector (game-independent; x right, y up, z forward like the game's world).</summary>
    public struct P3
    {
        public float X, Y, Z;
        public P3(float x, float y, float z) { X = x; Y = y; Z = z; }
        public static P3 operator +(P3 a, P3 b) => new P3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static P3 operator -(P3 a, P3 b) => new P3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static P3 operator *(P3 a, float s) => new P3(a.X * s, a.Y * s, a.Z * s);
        public float Length => (float)Math.Sqrt(X * X + Y * Y + Z * Z);
        public P3 Normalized(P3 fallback)
        {
            float l = Length;
            return l > 1e-6f ? this * (1f / l) : fallback;
        }
        public override string ToString() => $"({X:0.##}, {Y:0.##}, {Z:0.##})";
    }

    /// <summary>A cubic bezier (the game's Bezier4x3 lane curve, copied field by field).</summary>
    public struct Bez3
    {
        public P3 A, B, C, D;
        public Bez3(P3 a, P3 b, P3 c, P3 d) { A = a; B = b; C = c; D = d; }

        public P3 Point(float t)
        {
            float u = 1f - t;
            return A * (u * u * u) + B * (3f * u * u * t) + C * (3f * u * t * t) + D * (t * t * t);
        }

        public P3 Derivative(float t)
        {
            float u = 1f - t;
            return (B - A) * (3f * u * u) + (C - B) * (6f * u * t) + (D - C) * (3f * t * t);
        }

        public static Bez3 Straight(P3 a, P3 d) => new Bez3(a, a + (d - a) * (1f / 3f), a + (d - a) * (2f / 3f), d);
    }

    /// <summary>Which stock merge arrow: curving left or right (relative to the direction of travel).</summary>
    public enum ArrowCurve : byte { Left = 0, Right = 1 }

    /// <summary>What a stretch of lane upstream of the merge is.</summary>
    public enum SpanKind : byte
    {
        /// <summary>A road piece (an edge lane): arrows may go here.</summary>
        Road = 0,
        /// <summary>A junction piece (a node lane, including the merging node lane itself): never arrows, and it blocks road spans it overlaps.</summary>
        Junction = 1,
        /// <summary>Not a road (no arrows).</summary>
        OffRoad = 2,
    }

    /// <summary>A stretch of a source's lanes, as distances to the merge point (Near &lt; Far). Piece = the caller's lane index.</summary>
    public struct ArrowSpan
    {
        public int Piece;
        public float Near, Far;
        public SpanKind Kind;
        public float Length => Far - Near;
        public ArrowSpan(int piece, float near, float far, SpanKind kind) { Piece = piece; Near = near; Far = far; Kind = kind; }
        public override string ToString() => $"{Kind} piece {Piece} [{Near:0.#}, {Far:0.#}]";
    }

    /// <summary>One merging (source) lane: its lateral offset from the target lane centre at the merge (m, + = right of it) and its stretches.</summary>
    public sealed class ArrowSource
    {
        public float Lateral;
        public readonly List<ArrowSpan> Spans = new List<ArrowSpan>();
        public ArrowSource(float lateral) { Lateral = lateral; }
        public ArrowSource Add(int piece, float near, float far, SpanKind kind = SpanKind.Road)
        {
            Spans.Add(new ArrowSpan(piece, near, far, kind));
            return this;
        }
    }

    /// <summary>One arrow: on source lane <see cref="Source"/>, on its piece <see cref="Piece"/>, centred <see cref="Distance"/> m before the merge point.</summary>
    public struct ArrowSpot
    {
        public int Source;
        public int Piece;
        public float Distance;
        public ArrowCurve Curve;
        public override string ToString() => $"source {Source} piece {Piece} at {Distance:0.#} m, curves {Curve}";
    }

    /// <summary>
    /// JR-T-069 (1.11.0): where the zipper's merge arrow markings go (Singapore Highway Code §59 "Merging arrow markings":
    /// curved arrows on every merging lane, staggered so they alternate between the lanes, each curving toward the other
    /// lane(s)). Game-independent and unit-tested; the arrow system (Zipper/ZipperArrowSystem.cs) feeds it lane data
    /// and draws the stock arrow at the returned spots.
    /// Rules (owner 28 Nov, brief + addendum):
    /// - Zone: on each source lane, from <see cref="EndOffset"/> m before the merge point back to the connection's look-up distance (the former "Plan the zip from").
    ///   Only road pieces, never junction areas (a junction piece blocks the road spans it overlaps) or off-road pieces.
    /// - An arrow (<see cref="ArrowLength"/> m long) needs <see cref="ArrowMargin"/> m clear at each end inside a usable
    ///   stretch, so a stretch shorter than <see cref="MinFit"/> m gets none.
    /// - Spacing: arrows of one lane sit on a grid every period m (the connection's arrow interval, JR-T-084 1.12.0;
    ///   <see cref="Period"/> = 25 m before 1.12.0 and the default) (distance to the merge point), the lanes'
    ///   grids shifted by Period / N (N source lanes, ranked left to right), so neighbouring lanes alternate (two lanes:
    ///   half a period, the brief's stagger). A stretch of length L carries at most n = max(1, floor(L / Period)) arrows;
    ///   the stagger has priority, so a stretch may carry fewer than n when its grid points do not fit.
    /// - At least one arrow on a lane whose longest usable stretch fits one: when the grid put none there, one goes in
    ///   the middle of that stretch, moved if needed to stay <see cref="MinStagger"/> m from the other lanes' arrows
    ///   (never level with them); if no position keeps that, the one farthest from them.
    /// - Direction: right of the target lane centre the arrow curves left, left of it curves right; in line (|offset|
    ///   below <see cref="InLineTolerance"/>) it curves toward the other source lanes. Purely geometric (left/right of
    ///   the direction of travel), so it is the same rule for left- and right-hand traffic.
    /// </summary>
    public static class MergeArrowLayout
    {
        /// <summary>Default distance between two arrows on one lane (m); JR-T-084: each connection has its own (the period
        /// parameter of <see cref="Layout(IReadOnlyList{ArrowSource}, float, float, List{ArrowSpot})"/>).</summary>
        public const float Period = 25f;
        /// <summary>Clear distance between the merge point and the zone (m): no arrow ends closer than this + the margin.</summary>
        public const float EndOffset = 10f;
        /// <summary>The stock merge arrow's length (EU RoadArrow LeftMerge / RightMerge: mesh bounds 3 x 0.5 x 6 m).</summary>
        public const float ArrowLength = 6f;
        /// <summary>Clear road kept at each end of an arrow inside its stretch (m).</summary>
        public const float ArrowMargin = 1f;
        /// <summary>The shortest stretch that fits one arrow: arrow + a margin at each end (8 m).</summary>
        public const float MinFit = ArrowLength + 2f * ArrowMargin;
        /// <summary>Smallest distance (m, along the road) kept between arrows of different lanes when stretches are short.</summary>
        public const float MinStagger = 5f;
        /// <summary>A lane closer than this (m) to the target lane's centre line is in line with it.</summary>
        public const float InLineTolerance = 0.5f;
        /// <summary>Two lanes' grids differ by this (m) at the default period: half a period (the brief's stagger for two lanes;
        /// N lanes: period / N, of the connection's own period).</summary>
        public const float Stagger = Period / 2f;
        /// <summary>Arrow centre to its stretch end: half the arrow + the margin (4 m).</summary>
        public const float CentreInset = ArrowLength / 2f + ArrowMargin;
        /// <summary>The nearest grid position (m before the merge): the zone start + margin + half an arrow (14 m).</summary>
        public const float FirstCentre = EndOffset + CentreInset;

        /// <summary>Signed lateral offset (m) of <paramref name="p"/> from the line through <paramref name="target"/> along <paramref name="dir"/>, in the ground plane: + = right of the direction of travel.</summary>
        public static float Lateral(P3 p, P3 target, P3 dir)
        {
            float l = (float)Math.Sqrt(dir.X * dir.X + dir.Z * dir.Z);
            if (l < 1e-6f) return 0f;
            float rx = dir.Z / l, rz = -dir.X / l;   // right of (x, z) facing +z is +x
            return (p.X - target.X) * rx + (p.Z - target.Z) * rz;
        }

        /// <summary>
        /// 1.11.0 (JR-T-069 nit 4): the lateral offset of a merging source node lane taken at its MERGE POINT (curve offset
        /// <paramref name="mergeStart"/>, where it meets the other sources, clamped 0..1), not at its upstream end (bezier.a),
        /// so a lane that swings in from a bend is judged by the side it actually merges from.
        /// </summary>
        public static float LateralAtMerge(Bez3 nodeLane, float mergeStart, P3 target, P3 dir)
        {
            float t = float.IsNaN(mergeStart) ? 0.5f : Math.Min(1f, Math.Max(0f, mergeStart));
            return Lateral(nodeLane.Point(t), target, dir);
        }

        /// <summary>Arrow direction for each source lane from the lateral offsets (+ = right of the target lane centre).</summary>
        public static ArrowCurve[] Curves(IReadOnlyList<float> laterals)
        {
            var result = new ArrowCurve[laterals.Count];
            for (int i = 0; i < laterals.Count; i++) result[i] = CurveFor(laterals, i);
            return result;
        }

        private static ArrowCurve CurveFor(IReadOnlyList<float> laterals, int i)
        {
            float me = laterals[i];
            if (me > InLineTolerance) return ArrowCurve.Left;
            if (me < -InLineTolerance) return ArrowCurve.Right;
            // in line: toward the other source lanes (their mean side); alone or balanced: left (an arbitrary but fixed choice)
            double sum = 0;
            int n = 0;
            for (int k = 0; k < laterals.Count; k++)
            {
                if (k == i) continue;
                sum += laterals[k] - me;
                n++;
            }
            if (n == 0 || Math.Abs(sum) < 1e-6) return ArrowCurve.Left;
            return sum > 0 ? ArrowCurve.Right : ArrowCurve.Left;
        }

        /// <summary>Rank of each lane from left (0) to right by lateral offset (ties: input order).</summary>
        public static int[] Ranks(IReadOnlyList<float> laterals)
        {
            var order = new int[laterals.Count];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            Array.Sort(order, (a, b) => laterals[a] != laterals[b] ? laterals[a].CompareTo(laterals[b]) : a.CompareTo(b));
            var rank = new int[order.Length];
            for (int r = 0; r < order.Length; r++) rank[order[r]] = r;
            return rank;
        }

        /// <summary>Grid shift (m) of the lane with this rank among <paramref name="count"/> lanes: phases spread evenly over a period.</summary>
        public static float Phase(int rank, int count) => Phase(rank, count, Period);

        /// <summary>JR-T-084: <see cref="Phase(int, int)"/> for a connection's own period.</summary>
        public static float Phase(int rank, int count, float period) => count <= 0 ? 0f : rank * period / count;

        /// <summary>Most arrows a usable stretch of this length carries: 0 below <see cref="MinFit"/>, else max(1, floor(L / Period)).</summary>
        public static int CountFor(float length) => CountFor(length, Period);

        /// <summary>JR-T-084: <see cref="CountFor(float)"/> for a connection's own period: max(1, floor(L / period)).</summary>
        public static int CountFor(float length, float period) =>
            length < MinFit ? 0 : Math.Max(1, (int)Math.Floor(length / (period > 0f ? period : Period)));

        /// <summary>
        /// The road stretches arrows may use: road spans clipped to the zone [<see cref="EndOffset"/>, planFrom], minus
        /// every junction span of the same source (a node area never gets an arrow). Off-road spans are dropped.
        /// </summary>
        public static void UsableSpans(IReadOnlyList<ArrowSpan> spans, float planFrom, List<ArrowSpan> result)
        {
            result.Clear();
            var work = new List<ArrowSpan>();
            for (int i = 0; i < spans.Count; i++)
            {
                ArrowSpan s = spans[i];
                if (s.Kind != SpanKind.Road) continue;
                float near = Math.Max(s.Near, EndOffset), far = Math.Min(s.Far, planFrom);
                if (far > near) work.Add(new ArrowSpan(s.Piece, near, far, SpanKind.Road));
            }
            for (int j = 0; j < spans.Count; j++)
            {
                ArrowSpan b = spans[j];
                if (b.Kind != SpanKind.Junction) continue;
                for (int w = work.Count - 1; w >= 0; w--)
                {
                    ArrowSpan s = work[w];
                    if (b.Far <= s.Near || b.Near >= s.Far) continue;
                    work.RemoveAt(w);
                    if (b.Near > s.Near) work.Add(new ArrowSpan(s.Piece, s.Near, b.Near, SpanKind.Road));
                    if (b.Far < s.Far) work.Add(new ArrowSpan(s.Piece, b.Far, s.Far, SpanKind.Road));
                }
            }
            work.Sort((a, b) => a.Near != b.Near ? a.Near.CompareTo(b.Near) : a.Piece.CompareTo(b.Piece));
            result.AddRange(work);
        }

        /// <summary>All arrows for one zipper group (every source lane into one target), at the default 25 m period.</summary>
        public static void Layout(IReadOnlyList<ArrowSource> sources, float planFrom, List<ArrowSpot> result) =>
            Layout(sources, planFrom, Period, result);

        /// <summary>JR-T-084: all arrows for one zipper group with the connection's own arrow interval
        /// <paramref name="period"/> (m; not positive = the default) and zone length <paramref name="planFrom"/> (its
        /// look-up distance). The lanes' grids are shifted by period / N.</summary>
        public static void Layout(IReadOnlyList<ArrowSource> sources, float planFrom, float period, List<ArrowSpot> result)
        {
            result.Clear();
            if (!(period > 0f) || float.IsInfinity(period)) period = Period;
            int n = sources.Count;
            if (n == 0) return;
            var laterals = new float[n];
            for (int i = 0; i < n; i++) laterals[i] = sources[i].Lateral;
            ArrowCurve[] curves = Curves(laterals);
            int[] ranks = Ranks(laterals);
            var usable = new List<ArrowSpan>[n];
            var placed = new int[n];
            var candidates = new List<float>();

            // 1. the staggered grid
            for (int i = 0; i < n; i++)
            {
                usable[i] = new List<ArrowSpan>();
                UsableSpans(sources[i].Spans, planFrom, usable[i]);
                float phase = Phase(ranks[i], n, period);
                foreach (ArrowSpan s in usable[i])
                {
                    int max = CountFor(s.Length, period);
                    if (max == 0) continue;
                    float lo = s.Near + CentreInset, hi = s.Far - CentreInset;
                    int k = (int)Math.Ceiling((lo - FirstCentre - phase) / period - 1e-4);
                    if (k < 0) k = 0;
                    int count = 0;
                    for (float d = FirstCentre + phase + k * period; d <= hi + 1e-4f && count < max; d += period, count++)
                        result.Add(new ArrowSpot { Source = i, Piece = s.Piece, Distance = d, Curve = curves[i] });
                    placed[i] += count;
                }
            }

            // 2. one arrow on each lane the grid missed but where one fits (left to right)
            var byRank = new int[n];
            for (int i = 0; i < n; i++) byRank[ranks[i]] = i;
            foreach (int i in byRank)
            {
                if (placed[i] > 0) continue;
                ArrowSpan best = default;
                bool any = false;
                foreach (ArrowSpan s in usable[i])
                {
                    if (s.Length < MinFit) continue;
                    if (!any || s.Length > best.Length) { best = s; any = true; }
                }
                if (!any) continue;
                float lo = best.Near + CentreInset, hi = best.Far - CentreInset;
                float mid = 0.5f * (lo + hi);
                candidates.Clear();
                candidates.Add(mid);
                candidates.Add(lo);
                candidates.Add(hi);
                foreach (ArrowSpot o in result)
                {
                    if (o.Source == i) continue;
                    candidates.Add(o.Distance - MinStagger);
                    candidates.Add(o.Distance + MinStagger);
                }
                float pick = mid, pickScore = float.NegativeInfinity;
                bool pickValid = false;
                foreach (float raw in candidates)
                {
                    float c = Math.Min(hi, Math.Max(lo, raw));
                    float minGap = MinGapToOthers(result, i, c);
                    bool valid = minGap >= MinStagger - 1e-4f;
                    if (valid)
                    {
                        // nearest the middle; tie: farther from the merge
                        float score = -Math.Abs(c - mid);
                        if (!pickValid || score > pickScore + 1e-4f || (Math.Abs(score - pickScore) <= 1e-4f && c > pick))
                        {
                            pick = c; pickScore = score; pickValid = true;
                        }
                    }
                    else if (!pickValid && (minGap > pickScore + 1e-4f || (Math.Abs(minGap - pickScore) <= 1e-4f && c > pick)))
                    {
                        pick = c; pickScore = minGap;
                    }
                }
                result.Add(new ArrowSpot { Source = i, Piece = best.Piece, Distance = pick, Curve = curves[i] });
                placed[i] = 1;
            }
            result.Sort((a, b) => a.Source != b.Source ? a.Source.CompareTo(b.Source) : a.Distance.CompareTo(b.Distance));
        }

        private static float MinGapToOthers(List<ArrowSpot> spots, int source, float d)
        {
            float g = float.PositiveInfinity;
            foreach (ArrowSpot o in spots) if (o.Source != source) g = Math.Min(g, Math.Abs(o.Distance - d));
            return g;
        }

        /// <summary>
        /// The point and unit direction of travel on <paramref name="lane"/> <paramref name="fromEnd"/> metres before its
        /// end (arc length along the 3D curve: follows curves, and the point keeps the curve's own height on a bridge or
        /// in a tunnel). False when the lane is shorter than that.
        /// </summary>
        public static bool AtDistanceFromEnd(Bez3 lane, float fromEnd, out P3 position, out P3 direction)
        {
            const int Steps = 32;
            Span<float> cum = stackalloc float[Steps + 1];   // arc length from the END back to sample k (t = 1 - k / Steps)
            cum[0] = 0f;
            P3 prev = lane.Point(1f);
            for (int k = 1; k <= Steps; k++)
            {
                P3 p = lane.Point(1f - (float)k / Steps);
                cum[k] = cum[k - 1] + (p - prev).Length;
                prev = p;
            }
            position = default;
            direction = default;
            if (fromEnd < -1e-3f || fromEnd > cum[Steps] + 1e-3f) return false;
            float t = 0f;
            for (int k = 1; k <= Steps; k++)
            {
                if (fromEnd <= cum[k] || k == Steps)
                {
                    float seg = cum[k] - cum[k - 1];
                    float f = seg > 1e-6f ? Math.Max(0f, Math.Min(1f, (fromEnd - cum[k - 1]) / seg)) : 0f;
                    t = 1f - (k - 1 + f) / Steps;
                    break;
                }
            }
            position = lane.Point(t);
            direction = lane.Derivative(t).Normalized((lane.D - lane.A).Normalized(new P3(0f, 0f, 1f)));
            return true;
        }

        /// <summary>Arc length of a lane curve (same sampling as <see cref="AtDistanceFromEnd"/>).</summary>
        public static float Length(Bez3 lane)
        {
            const int Steps = 32;
            float len = 0f;
            P3 prev = lane.Point(0f);
            for (int k = 1; k <= Steps; k++)
            {
                P3 p = lane.Point((float)k / Steps);
                len += (p - prev).Length;
                prev = p;
            }
            return len;
        }
    }
}
