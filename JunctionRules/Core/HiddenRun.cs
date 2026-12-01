// JR-T-088 step 4c (owner's carry-on rule, 1 Dec 2026): road points sampled along a path at a fixed step, each seen or
// hidden (Core SightView.PointSeen), turned into CarryOn Hidden spans. Pure, Burst-compatible: no allocations, no recursion.
namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-088 step 4c: the sampling state along ONE path (the car's, or one vehicle's own path past its leave point).
    /// Points come at <see cref="Next"/>, <see cref="Next"/> + <see cref="Step"/>, ... (scan m). A run of hidden points is
    /// a Hidden span from the last KNOWN point before it (seen, or under a vehicle the scan read; none = the first hidden
    /// point) to the first known point after it, so the road between a known and a hidden point is never read as clear: a
    /// vehicle whose next point past its front is hidden reads "front not known" (owner ruling), one whose next point is
    /// seen reads a seen-clear front up to the span. Bounded by the caller's point budget (<see cref="Points"/>); a cut
    /// budget leaves the rest of the road hidden (<see cref="Cut"/>).
    /// </summary>
    public struct HiddenRun
    {
        /// <summary>Metres between two sampled road points.</summary>
        public const float Step = 5f;
        /// <summary>Most points along the car's path: the sight radius (<see cref="RoomScan.LookPastSightMetres"/>, 200 m) at
        /// <see cref="Step"/> + 2 (the first point at the box exit and one spare) = 42. Perf stays bounded: with
        /// <see cref="MaxOwnPoints"/> at most 84 PointSeen lines per decision, and only CarryOnDecides with an eye reads them.</summary>
        public const int MaxPathPoints = (int)(RoomScan.LookPastSightMetres / Step) + 2;
        /// <summary>Most points along all vehicles' own paths together (one decision), as <see cref="MaxPathPoints"/>.</summary>
        public const int MaxOwnPoints = MaxPathPoints;

        /// <summary>Where the next point is taken (scan m).</summary>
        public float Next;
        /// <summary>Points taken so far.</summary>
        public int Points;
        /// <summary>Of those, hidden.</summary>
        public int HiddenPoints;
        /// <summary>No more points along this path (past the sight radius, or the budget cut it).</summary>
        public bool Done;
        private bool m_Open;
        private bool m_HasKnown;
        private float m_A;
        private float m_Last;
        private float m_Known;

        /// <summary>A fresh run whose first point is at <paramref name="from"/> (scan m).</summary>
        public static HiddenRun At(float from)
        {
            HiddenRun r = default;
            r.Next = from;
            return r;
        }

        /// <summary>
        /// The point at <see cref="Next"/>: <paramref name="hidden"/> = not seen (hidden by a vehicle or a building), else
        /// known. Moves <see cref="Next"/> on one <see cref="Step"/>. True with <paramref name="span"/> = the Hidden span a
        /// known point closes.
        /// </summary>
        public bool Point(bool hidden, out CarryOnItem span)
        {
            span = default;
            float at = Next;
            Next += Step;
            Points++;
            if (hidden)
            {
                HiddenPoints++;
                if (!m_Open) { m_Open = true; m_A = m_HasKnown ? m_Known : at; }
                m_Last = at;
                return false;
            }
            m_Known = at; m_HasKnown = true;
            if (!m_Open) return false;
            m_Open = false;
            span = CarryOnItem.HiddenSpan(m_A, at);
            return true;
        }

        /// <summary>
        /// The budget is spent before <paramref name="end"/> (scan m, the sight end): the road from the last point on is not
        /// known. True with the span (an open run reaches <paramref name="end"/>; else last known point .. end).
        /// </summary>
        public bool Cut(float end, out CarryOnItem span)
        {
            span = default;
            Done = true;
            float a = m_Open ? m_A : (m_HasKnown ? m_Known : Next);
            m_Open = false;
            if (!(end > a)) return false;
            span = CarryOnItem.HiddenSpan(a, end);
            return true;
        }

        /// <summary>
        /// Sampling ends (sight edge or end of the road read): an open run closes one <see cref="Step"/> past its last hidden
        /// point, at most <paramref name="end"/> (and at least its last point). True with the span.
        /// </summary>
        public bool Close(float end, out CarryOnItem span)
        {
            span = default;
            Done = true;
            if (!m_Open) return false;
            m_Open = false;
            float b = m_Last + Step;
            if (b > end) b = end;
            if (b < m_Last) b = m_Last;
            span = CarryOnItem.HiddenSpan(m_A, b);
            return true;
        }

        /// <summary>A hidden run is open (its span is not fed yet).</summary>
        public readonly bool Open => m_Open;
    }
}
