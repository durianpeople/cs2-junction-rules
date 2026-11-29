using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-083: the planner's per-slot record for the live trace (ZipPlanner.Plan fills it when one is passed; null = off,
    /// no work). Index = the order of Add calls (one per car slot the planner looked at).
    /// </summary>
    public sealed class ZipPlanTrace
    {
        public const int FlagHeld = 1, FlagFirm = 2, FlagSameLane = 4, FlagUnlocked = 8, FlagLeadIn = 16, FlagAnchor = 32,
            FlagWasEased = 64, FlagNoPass = 128;

        public int Count;
        public int[] Slot = new int[16], Lane = new int[16], K = new int[16], LeadLane = new int[16], LeadK = new int[16], Flags = new int[16];
        public float[] Req = new float[16], Need = new float[16];

        public void Begin() => Count = 0;

        /// <summary>Adds slot <paramref name="slot"/> (car k of lane); leadLane -1 = none (free first car), -2 = the anchor.</summary>
        public int Add(int slot, int lane, int k, int leadLane, int leadK)
        {
            if (Count == Slot.Length)
            {
                int m = Count * 2;
                Array.Resize(ref Slot, m); Array.Resize(ref Lane, m); Array.Resize(ref K, m); Array.Resize(ref LeadLane, m);
                Array.Resize(ref LeadK, m); Array.Resize(ref Flags, m); Array.Resize(ref Req, m); Array.Resize(ref Need, m);
            }
            int i = Count++;
            Slot[i] = slot; Lane[i] = lane; K[i] = k; LeadLane[i] = leadLane; LeadK[i] = leadK; Flags[i] = 0;
            Req[i] = float.NaN; Need[i] = float.NaN;
            return i;
        }

        /// <summary>The record index of car k of lane (-1 when the planner did not look at it).</summary>
        public int Find(int lane, int k)
        {
            for (int i = 0; i < Count; i++) if (Lane[i] == lane && K[i] == k) return i;
            return -1;
        }
    }

    /// <summary>
    /// JR-T-083: the zipper planner trace CSV, one format for the game (ZipperPlannerSystem, env JR_ZIP_TRACE) and the
    /// simulator (JR_ZIPSIM_TRACECSV), read back by the replay (tests ZipSim/ZipTraceReplay.cs). One header line, then rows
    /// of these kinds (unused columns empty; floats round-trip ("R"), so the replay sees the planner's exact inputs):
    /// <list type="bullet">
    /// <item>P: one planner pass of one group: frame, group, nsrc, stock, mingap, rate, dt, period, passed, timedout, turn0
    ///   (turn lane before), turn1 (after).</item>
    /// <item>L: per source lane of that pass: lane, car = lane entity, reach (zone, m), limit (m/s), free (ZipState.FreeSpeed).</item>
    /// <item>A: the anchor (if valid): lane, car, id, d, moved, v, len, brk.</item>
    /// <item>C: per car (lane, k = driving order on its lane): car, id, rawd (scanned distance to the merge point), d
    ///   (extrapolated to this frame), moved (frames since its last move), v (Moving speed), len, brk, slot (merge order index),
    ///   lead (leader car name, the anchor's for an anchor-led first car), gap (as the follower sees it), req (required gap now),
    ///   need (necessary speed), cap (published cap, empty = none), ve (eased speed set this pass), vsm (smoothed speed),
    ///   flags (letters, <see cref="FlagLetters"/>).</item>
    /// <item>N: the navigation side (S2-62/S2-63) of a traced car: frame of its nav step, group, lane (source index), car,
    ///   d (distance to the merge point at that step, empty = not on a zone lane), v, brk, cap (the verdict's cap, empty =
    ///   none), vkind (verdict kind, empty = no verdict), navmax (the car's final CarNavigation.m_MaxSpeed), curx, navlane.</item>
    /// <item>R: the group's planner state was reset (flags = why); G: a pass not written (line budget; flags = lines).</item>
    /// </list>
    /// </summary>
    public sealed class ZipTraceWriter
    {
        public const string Header = "kind,frame,group,lane,k,car,id,rawd,d,moved,v,len,brk,slot,lead,gap,req,need,cap,ve,vsm,flags," +
            "reach,limit,free,stock,mingap,rate,dt,period,passed,timedout,turn0,turn1,nsrc,vkind,navmax,curx,navlane";
        public const int Columns = 39;

        /// <summary>Flag letters of a C row: H pair-locked behind its leader (held), R firm (F1, leaves the slot), S same-lane
        /// follower (game following), U unlocked cross-lane pair (uncapped by design), P lead-in (before the zone), A anchor-led
        /// first car, E had an eased speed before this pass, N no-pass cap bound, W the waiting car (F1 WaitLeader), T my-turn
        /// (front car of the turn lane), F free first car (no anchor), C capped, X not looked at by the planner.</summary>
        public const string FlagLetters = "HRSUPAENWTFCX";

        private readonly TextWriter m_W;
        private readonly StringBuilder m_Sb = new StringBuilder(256);
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public ZipTraceWriter(TextWriter w, bool header = true)
        {
            m_W = w;
            if (header) m_W.WriteLine(Header);
        }

        public TextWriter Writer => m_W;

        public static string F(float x) => float.IsNaN(x) || x == TurnLogic.None || float.IsInfinity(x) ? "" : x.ToString("R", Inv);

        // column indices
        private const int cKind = 0, cFrame = 1, cGroup = 2, cLane = 3, cK = 4, cCar = 5, cId = 6, cRawD = 7, cD = 8, cMoved = 9, cV = 10,
            cLen = 11, cBrk = 12, cSlot = 13, cLead = 14, cGap = 15, cReq = 16, cNeed = 17, cCap = 18, cVe = 19, cVsm = 20, cFlags = 21,
            cReach = 22, cLimit = 23, cFree = 24, cStock = 25, cMinGap = 26, cRate = 27, cDt = 28, cPeriod = 29, cPassed = 30,
            cTimedOut = 31, cTurn0 = 32, cTurn1 = 33, cNsrc = 34, cVkind = 35, cNavMax = 36, cCurX = 37, cNavLane = 38;

        private readonly string[] m_Row = new string[Columns];

        private void Begin(string kind, uint frame, string group)
        {
            Array.Clear(m_Row, 0, Columns);
            m_Row[cKind] = kind;
            m_Row[cFrame] = frame.ToString(Inv);
            m_Row[cGroup] = group;
        }

        private void Emit()
        {
            m_Sb.Clear();
            for (int i = 0; i < Columns; i++)
            {
                if (i > 0) m_Sb.Append(',');
                if (m_Row[i] != null) m_Sb.Append(m_Row[i]);
            }
            m_W.WriteLine(m_Sb.ToString());
        }

        public void Reset(uint frame, string group, string why)
        {
            Begin("R", frame, group);
            m_Row[cFlags] = why;
            Emit();
        }

        public void Gap(uint frame, string group, int lines)
        {
            Begin("G", frame, group);
            m_Row[cFlags] = lines.ToString(Inv);
            Emit();
        }

        public void Nav(uint frame, string group, int lane, string car, float d, float v, float brk, float cap, int kind, float navMax,
            float curX, string navLane)
        {
            Begin("N", frame, group);
            m_Row[cLane] = lane >= 0 ? lane.ToString(Inv) : "";
            m_Row[cCar] = car;
            m_Row[cD] = F(d);
            m_Row[cV] = F(v);
            m_Row[cBrk] = F(brk);
            m_Row[cCap] = F(cap);
            m_Row[cVkind] = kind >= 0 ? kind.ToString(Inv) : "";
            m_Row[cNavMax] = F(navMax);
            m_Row[cCurX] = F(curX);
            m_Row[cNavLane] = navLane;
            Emit();
        }

        /// <summary>
        /// One planner pass of one group (P, L, A, C rows) from the planner's own inputs and outputs, right after
        /// ZipState.Step and ZipPlanner.Plan (with <paramref name="plan"/>). <paramref name="rawD"/> may be null (then = d).
        /// Returns the number of lines written.
        /// </summary>
        public int Pass(uint frame, string group, ZipState zip, ZipEase ease, ZipPlanTrace plan, int turn0, bool passed, bool timedOut,
            bool stockGap, float minGap, float rate, float dt, float period,
            string[] laneNames, float[] reach, float[] limit, float[] free,
            IList<string>[] names, IList<long>[] ids, IList<float>[] rawD, IList<float>[] dist, IList<int>[] moved, IList<float>[] speed,
            IList<float>[] length, IList<float>[] braking, List<float>[] caps, List<float>[] gaps, ZipAnchor anchor, string anchorName)
        {
            int n = dist.Length;
            int lines = 0;
            Begin("P", frame, group);
            m_Row[cNsrc] = n.ToString(Inv);
            m_Row[cStock] = stockGap ? "1" : "0";
            m_Row[cMinGap] = F(minGap);
            m_Row[cRate] = F(rate);
            m_Row[cDt] = F(dt);
            m_Row[cPeriod] = F(period);
            m_Row[cPassed] = passed ? "1" : "0";
            m_Row[cTimedOut] = timedOut ? "1" : "0";
            m_Row[cTurn0] = turn0.ToString(Inv);
            m_Row[cTurn1] = zip.Turn.ToString(Inv);
            Emit(); lines++;
            for (int i = 0; i < n; i++)
            {
                Begin("L", frame, group);
                m_Row[cLane] = i.ToString(Inv);
                m_Row[cCar] = laneNames != null && i < laneNames.Length ? laneNames[i] : i.ToString(Inv);
                m_Row[cReach] = F(reach != null && i < reach.Length ? reach[i] : 0f);
                m_Row[cLimit] = F(limit != null && i < limit.Length ? limit[i] : TurnLogic.None);
                m_Row[cFree] = F(free != null && i < free.Length ? free[i] : float.NaN);
                Emit(); lines++;
            }
            if (anchor.Valid)
            {
                Begin("A", frame, group);
                m_Row[cLane] = anchor.Lane.ToString(Inv);
                m_Row[cCar] = anchorName ?? anchor.Id.ToString(Inv);
                m_Row[cId] = anchor.Id.ToString(Inv);
                m_Row[cD] = F(anchor.Distance);
                m_Row[cMoved] = anchor.Moved.ToString(Inv);
                m_Row[cV] = F(anchor.Speed);
                m_Row[cLen] = F(anchor.Length);
                m_Row[cBrk] = F(anchor.Braking);
                Emit(); lines++;
            }
            // slot per car from the order
            List<int> order = zip.Order;
            for (int i = 0; i < n; i++)
            {
                for (int k = 0; k < dist[i].Count; k++)
                {
                    Begin("C", frame, group);
                    m_Row[cLane] = i.ToString(Inv);
                    m_Row[cK] = k.ToString(Inv);
                    long id = ids[i][k];
                    m_Row[cCar] = names != null ? names[i][k] : id.ToString(Inv);
                    m_Row[cId] = id.ToString(Inv);
                    m_Row[cRawD] = F(rawD != null && k < rawD[i].Count ? rawD[i][k] : dist[i][k]);
                    m_Row[cD] = F(dist[i][k]);
                    m_Row[cMoved] = (moved != null ? moved[i][k] : 0).ToString(Inv);
                    m_Row[cV] = F(speed[i][k]);
                    m_Row[cLen] = F(length[i][k]);
                    m_Row[cBrk] = F(braking != null ? braking[i][k] : 0f);
                    int slot = SlotOf(order, i, k);
                    m_Row[cSlot] = slot >= 0 ? slot.ToString(Inv) : "";
                    float cap = k < caps[i].Count ? caps[i][k] : TurnLogic.None;
                    m_Row[cGap] = F(k < gaps[i].Count ? gaps[i][k] : TurnLogic.None);
                    m_Row[cCap] = F(cap);
                    if (ease != null)
                    {
                        if (ease.TryGetEasedNow(id, out float ve)) m_Row[cVe] = F(ve);
                        m_Row[cVsm] = F(ease.Smoothed(id, float.NaN));
                    }
                    var fl = new StringBuilder(8);
                    int r = plan != null ? plan.Find(i, k) : -1;
                    if (r >= 0)
                    {
                        int f = plan.Flags[r];
                        if ((f & ZipPlanTrace.FlagHeld) != 0) fl.Append('H');
                        if ((f & ZipPlanTrace.FlagFirm) != 0) fl.Append('R');
                        if ((f & ZipPlanTrace.FlagSameLane) != 0) fl.Append('S');
                        if ((f & ZipPlanTrace.FlagUnlocked) != 0) fl.Append('U');
                        if ((f & ZipPlanTrace.FlagLeadIn) != 0) fl.Append('P');
                        if ((f & ZipPlanTrace.FlagAnchor) != 0) fl.Append('A');
                        if ((f & ZipPlanTrace.FlagWasEased) != 0) fl.Append('E');
                        if ((f & ZipPlanTrace.FlagNoPass) != 0) fl.Append('N');
                        if (plan.LeadLane[r] == -1) fl.Append('F');
                        m_Row[cReq] = F(plan.Req[r]);
                        m_Row[cNeed] = F(plan.Need[r]);
                        int ll = plan.LeadLane[r], lk = plan.LeadK[r];
                        if (ll == -2) m_Row[cLead] = anchorName ?? anchor.Id.ToString(Inv);
                        else if (ll >= 0 && lk >= 0 && lk < dist[ll].Count) m_Row[cLead] = names != null ? names[ll][lk] : ids[ll][lk].ToString(Inv);
                    }
                    else fl.Append('X');
                    if (zip.WaitLeader != 0 && id == zip.WaitLeader) fl.Append('W');
                    if (i == zip.Turn && k == 0) fl.Append('T');
                    if (cap != TurnLogic.None) fl.Append('C');
                    m_Row[cFlags] = fl.ToString();
                    Emit(); lines++;
                }
            }
            return lines;
        }

        private static int SlotOf(List<int> order, int lane, int k)
        {
            int seen = 0;
            for (int s = 0; s < order.Count; s++)
            {
                if (order[s] != lane) continue;
                if (seen == k) return s;
                seen++;
            }
            return -1;
        }

        /// <summary>Splits one trace line into its <see cref="Columns"/> fields (null when the line has a different count).</summary>
        public static string[] Split(string line)
        {
            string[] f = line.Split(',');
            return f.Length == Columns ? f : null;
        }

        /// <summary>Column index by header name (-1 unknown).</summary>
        public static int Col(string name) => Array.IndexOf(Header.Split(','), name);
    }
}
