using System;

namespace JunctionRules.Core
{
    /// <summary>
    /// 1.9.0 (JR-T-064f, review finding 3): paces a "rebuild every box" pass so it never freezes the game. Up to 1.9.0 a
    /// slider move (kerb clearance, marking margin) rebuilt all boxes on the main thread in one frame: 1.9.0 shapes take
    /// 15-50 ms each on real nodes, so a city of 58 boxes stalled for 1-3 s, once per slider tick while dragging.
    /// Two parts, both here so they are testable without the game:
    /// - Settle (debounce): a slider request starts the pass only after SettleSeconds without another request, so a drag
    ///   gives one pass when the slider stops. Other requests (paint mode, city load, list change) start at once.
    /// - Spread: a running pass rebuilds boxes in order until BudgetMs is spent in this frame (always at least one box, so
    ///   it always progresses); the rest follow next frames. The worst frame is one box plus less than the budget.
    /// A request while a pass runs restarts it from the first box when it falls due (the boxes already rebuilt used the
    /// old values). The caller keeps the old paint on screen until Step reports the pass finished, then redraws once.
    /// </summary>
    public sealed class PacedRebuild
    {
        /// <summary>Quiet time (s) after the last slider request before the pass starts.</summary>
        public const double DefaultSettleSeconds = 0.35;
        /// <summary>Main-thread time (ms) a pass may take per frame before it yields (one box always runs).</summary>
        public const double DefaultBudgetMs = 6.0;

        public readonly double SettleSeconds, BudgetMs;
        private double m_DueAt = double.NaN;
        private int m_Next = -1;
        private int m_Passes;

        public PacedRebuild(double settleSeconds = DefaultSettleSeconds, double budgetMs = DefaultBudgetMs)
        {
            SettleSeconds = double.IsNaN(settleSeconds) || settleSeconds < 0 ? DefaultSettleSeconds : settleSeconds;
            BudgetMs = double.IsNaN(budgetMs) || budgetMs <= 0 ? DefaultBudgetMs : budgetMs;
        }

        /// <summary>A pass is requested and not started yet.</summary>
        public bool Waiting => !double.IsNaN(m_DueAt);
        /// <summary>A pass is under way (Step rebuilds its next boxes).</summary>
        public bool Running => m_Next >= 0;
        /// <summary>Index of the next box the running pass rebuilds (-1 = none running).</summary>
        public int Next => m_Next;
        /// <summary>Passes finished so far.</summary>
        public int Passes => m_Passes;

        /// <summary>
        /// Asks for a pass at time 'now' (s). settle = true (a slider): due SettleSeconds after this request, and every
        /// later settle request pushes it back. settle = false: due at once (an earlier due time is kept).
        /// </summary>
        public void Request(double now, bool settle)
        {
            // a slider request also defers an immediate one still pending: one pass, at the slider's final value
            if (settle) m_DueAt = now + SettleSeconds;
            else m_DueAt = Waiting ? Math.Min(m_DueAt, now) : now;
        }

        /// <summary>Starts the requested pass if it is due at 'now' (restarting a running one); true when a pass started.</summary>
        public bool Begin(double now)
        {
            if (!Waiting || now < m_DueAt) return false;
            m_DueAt = double.NaN;
            m_Next = 0;
            return true;
        }

        /// <summary>
        /// One frame of the running pass over 'count' boxes: rebuild(i) for the next boxes in order until elapsedMs()
        /// (ms spent in this call so far) reaches BudgetMs; at least one box per call. True when the pass finished in this
        /// call (the caller redraws then). No pass running = false.
        /// </summary>
        public bool Step(int count, Func<double> elapsedMs, Action<int> rebuild)
        {
            if (m_Next < 0) return false;
            if (count < 0) count = 0;
            while (m_Next < count)
            {
                int i = m_Next++;
                rebuild(i);
                if (m_Next < count && elapsedMs() >= BudgetMs) return false;
            }
            m_Next = -1;
            m_Passes++;
            return true;
        }

        /// <summary>Drops any pending or running pass (painting switched off).</summary>
        public void Cancel()
        {
            m_DueAt = double.NaN;
            m_Next = -1;
        }

        /// <summary>
        /// Offline estimate: the frames a pass over boxes taking 'boxMs' each needs, and its worst frame (ms), under this
        /// budget (the same greedy order as Step: a frame stops after the box that reaches the budget).
        /// </summary>
        public void Estimate(double[] boxMs, out int frames, out double worstFrameMs)
        {
            frames = 0;
            worstFrameMs = 0;
            if (boxMs == null || boxMs.Length == 0) return;
            double spent = 0;
            bool open = false;
            for (int i = 0; i < boxMs.Length; i++)
            {
                if (!open) { frames++; spent = 0; open = true; }
                spent += Math.Max(0, boxMs[i]);
                worstFrameMs = Math.Max(worstFrameMs, spent);
                if (spent >= BudgetMs) open = false;
            }
        }
    }
}
