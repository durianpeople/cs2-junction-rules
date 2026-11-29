using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using JunctionRules.Zipper;

namespace JunctionRules.Tests.ZipSim
{
    /// <summary>
    /// JR-T-083: replays a zipper planner trace (game JR_ZIP_TRACE or simulator JR_ZIPSIM_TRACECSV; format Core/ZipTrace.cs):
    /// per group, a fresh ZipState / ZipEase fed every traced pass's inputs exactly (positions, speeds, lengths, braking, zone,
    /// limits, free speeds, anchor, passed / timed out, settings) through ZipState.Step and ZipPlanner.Plan, and compares
    /// the outputs line by line with the trace: merge order (slot), turn, lock (H), required gap, necessary speed, gap and
    /// published cap. An R row (state reset in the game) or G row (pass not written) starts that group afresh; passes after
    /// a G row are counted apart (state warm-up). A file cut in the middle of a pass (its last line is incomplete: the
    /// game's trace file was copied while the game was writing it, or the game stopped before its writer flushed; the
    /// writer, JunctionRules/Zipper/ZipperTrace.cs, buffers 64 KiB and flushes about once a second, so a flush can end
    /// mid-pass) has that last pass dropped and counted as a cut tail, not replayed: replaying it would order fewer cars
    /// than the game did. Also summarises the N rows (navigation side, S2-63) by distance band:
    /// whether the cap the planner published reached the car's navigation step and whether it bound.
    /// </summary>
    public sealed class ZipTraceReplay
    {
        public const float AbsTol = 1e-3f, RelTol = 1e-4f;
        public static readonly float[] Bands = { 0f, 10f, 20f, 40f, 60f, 80f, 120f, 1e9f };

        public sealed class FieldStat { public long Compared, Exact, Mismatch; }

        public readonly Dictionary<string, FieldStat> Fields = new Dictionary<string, FieldStat>();
        public long Passes, PassesAfterGap, Cars, Resets, Gaps, BadLines;
        /// <summary>Passes not replayed because the file ends inside them (the last line is cut off; see the class summary).</summary>
        public long CutTail;
        public readonly List<string> FirstMismatches = new List<string>();
        public int MaxReport = 20;
        public long MismatchTotal;

        // navigation side, per distance band
        public readonly long[] NavRows = new long[Bands.Length - 1], NavListed = new long[Bands.Length - 1], NavPublished = new long[Bands.Length - 1],
            NavApplied = new long[Bands.Length - 1], NavMissed = new long[Bands.Length - 1], NavBinding = new long[Bands.Length - 1];
        public long NavOffZone, NavOffZoneWithCap;

        private sealed class GroupState
        {
            public ZipState Zip = new ZipState();
            public ZipEase Ease = new ZipEase();
            public int N = -1;
            public int[] Work = new int[0];
            public bool AfterGap;
            public readonly Dictionary<string, float> LastCap = new Dictionary<string, float>();   // car -> last published cap (None = none)
            public readonly HashSet<string> Listed = new HashSet<string>();
        }

        private readonly Dictionary<string, GroupState> m_Groups = new Dictionary<string, GroupState>();

        private static int C(string name) => ZipTraceWriter.Col(name);
        private static readonly int cKind = C("kind"), cFrame = C("frame"), cGroup = C("group"), cLane = C("lane"), cK = C("k"), cCar = C("car"),
            cId = C("id"), cD = C("d"), cMoved = C("moved"), cV = C("v"), cLen = C("len"), cBrk = C("brk"), cSlot = C("slot"), cGap = C("gap"),
            cReq = C("req"), cNeed = C("need"), cCap = C("cap"), cFlags = C("flags"), cReach = C("reach"), cLimit = C("limit"), cFree = C("free"),
            cStock = C("stock"), cMinGap = C("mingap"), cRate = C("rate"), cDt = C("dt"), cPeriod = C("period"), cPassed = C("passed"),
            cTimedOut = C("timedout"), cTurn1 = C("turn1"), cNsrc = C("nsrc"), cNavMax = C("navmax");

        private static float Fl(string s) => string.IsNullOrEmpty(s) ? TurnLogic.None : float.Parse(s, CultureInfo.InvariantCulture);
        private static float FlNaN(string s) => string.IsNullOrEmpty(s) ? float.NaN : float.Parse(s, CultureInfo.InvariantCulture);
        private static int In(string s, int dflt = -1) => string.IsNullOrEmpty(s) ? dflt : int.Parse(s, CultureInfo.InvariantCulture);

        public static ZipTraceReplay Run(TextReader r)
        {
            var rep = new ZipTraceReplay();
            var block = new List<string[]>();
            string line, next = r.ReadLine();
            bool header = true;
            while ((line = next) != null)
            {
                next = r.ReadLine();
                if (line.Length == 0) continue;
                if (header && line.StartsWith("kind,", StringComparison.Ordinal)) { header = false; continue; }
                header = false;
                if (line.StartsWith("kind,", StringComparison.Ordinal)) continue;   // appended file: a second header
                string[] f = ZipTraceWriter.Split(line);
                if (f == null)
                {
                    rep.BadLines++;
                    // the file's last line cut off inside the pass being read: that pass is incomplete, drop it
                    if (next == null && block.Count > 0 && CutInBlock(line, block[0])) { rep.CutTail++; block.Clear(); }
                    continue;
                }
                string kind = f[cKind];
                bool inBlock = block.Count > 0 && (kind == "L" || kind == "A" || kind == "C") && f[cGroup] == block[0][cGroup] && f[cFrame] == block[0][cFrame];
                if (!inBlock && block.Count > 0) { rep.Pass(block); block.Clear(); }
                switch (kind)
                {
                    case "P": block.Add(f); break;
                    case "L": case "A": case "C": if (inBlock) block.Add(f); else rep.BadLines++; break;
                    case "R": rep.Resets++; rep.m_Groups[f[cGroup]] = new GroupState(); break;
                    case "G":
                        rep.Gaps++;
                        var g = new GroupState { AfterGap = true };
                        rep.m_Groups[f[cGroup]] = g;
                        break;
                    case "N": rep.Nav(f); break;
                    default: rep.BadLines++; break;
                }
            }
            if (block.Count > 0) rep.Pass(block);
            return rep;
        }

        /// <summary>True when the cut line <paramref name="line"/> is an L, A or C row of the pass that starts with
        /// <paramref name="p"/> (same frame and group, as far as the cut line goes).</summary>
        private static bool CutInBlock(string line, string[] p)
        {
            if (line.Length < 2 || line[1] != ',' || (line[0] != 'L' && line[0] != 'A' && line[0] != 'C')) return false;
            string prefix = line[0] + "," + p[cFrame] + "," + p[cGroup] + ",";
            return line.Length >= prefix.Length ? line.StartsWith(prefix, StringComparison.Ordinal) : prefix.StartsWith(line, StringComparison.Ordinal);
        }

        private GroupState State(string group)
        {
            if (!m_Groups.TryGetValue(group, out GroupState g)) m_Groups[group] = g = new GroupState();
            return g;
        }

        private void Pass(List<string[]> rows)
        {
            string[] p = rows[0];
            string group = p[cGroup];
            GroupState g = State(group);
            int n = In(p[cNsrc]);
            if (n != g.N)
            {
                if (g.N >= 0) { g.Zip = new ZipState(); g.Ease = new ZipEase(); }
                g.N = n;
            }
            var dist = new List<float>[n]; var speed = new List<float>[n]; var len = new List<float>[n]; var brk = new List<float>[n];
            var ids = new List<long>[n]; var moved = new List<int>[n]; var caps = new List<float>[n]; var gaps = new List<float>[n];
            var rowsOf = new List<string[]>[n];
            var reach = new float[n]; var limit = new float[n]; var free = new float[n];
            for (int i = 0; i < n; i++)
            {
                dist[i] = new List<float>(); speed[i] = new List<float>(); len[i] = new List<float>(); brk[i] = new List<float>();
                ids[i] = new List<long>(); moved[i] = new List<int>(); caps[i] = new List<float>(); gaps[i] = new List<float>(); rowsOf[i] = new List<string[]>();
            }
            ZipAnchor anchor = default;
            for (int q = 1; q < rows.Count; q++)
            {
                string[] f = rows[q];
                int i = In(f[cLane]);
                switch (f[cKind])
                {
                    case "L":
                        reach[i] = Fl(f[cReach]); limit[i] = Fl(f[cLimit]); free[i] = Fl(f[cFree]);
                        break;
                    case "A":
                        anchor = new ZipAnchor { Valid = true, Lane = i, Id = long.Parse(f[cId], CultureInfo.InvariantCulture), Distance = Fl(f[cD]),
                            Moved = In(f[cMoved], 0), Speed = Fl(f[cV]), Length = Fl(f[cLen]), Braking = Fl(f[cBrk]) };
                        break;
                    case "C":
                        // rows come in lane / k order (the writer's)
                        dist[i].Add(Fl(f[cD])); speed[i].Add(Fl(f[cV])); len[i].Add(Fl(f[cLen])); brk[i].Add(Fl(f[cBrk]));
                        ids[i].Add(long.Parse(f[cId], CultureInfo.InvariantCulture)); moved[i].Add(In(f[cMoved], 0));
                        rowsOf[i].Add(f);
                        break;
                }
            }
            bool stock = p[cStock] == "1";
            float minGap = Fl(p[cMinGap]), rate = Fl(p[cRate]), dt = Fl(p[cDt]), period = Fl(p[cPeriod]);
            bool passed = p[cPassed] == "1", timedOut = p[cTimedOut] == "1";
            ZipState zip = g.Zip;
            zip.FreeSpeed = free;
            zip.Step(dist, ids, speed, len, brk, reach, stock, minGap, rate, passed, timedOut);
            var plan = new ZipPlanTrace();
            ZipPlanner.Plan(zip.Order, dist, speed, len, limit, reach, zip.Held, zip.Firm, anchor, moved, ids, brk, g.Ease, stock, dt, minGap, rate, period,
                caps, gaps, ref g.Work, plan);
            Passes++;
            if (g.AfterGap) PassesAfterGap++;
            string frame = p[cFrame];
            Compare("turn", group, frame, "-", zip.Turn, In(p[cTurn1]), g.AfterGap);
            g.Listed.Clear();
            for (int i = 0; i < n; i++)
            {
                for (int k = 0; k < rowsOf[i].Count; k++)
                {
                    string[] f = rowsOf[i][k];
                    string car = f[cCar];
                    Cars++;
                    int slot = -1, seen = 0;
                    for (int s = 0; s < zip.Order.Count; s++) if (zip.Order[s] == i) { if (seen == k) { slot = s; break; } seen++; }
                    Compare("slot", group, frame, car, slot, In(f[cSlot]), g.AfterGap);
                    int r = plan.Find(i, k);
                    bool heldSim = r >= 0 && (plan.Flags[r] & ZipPlanTrace.FlagHeld) != 0;
                    bool heldGame = f[cFlags].IndexOf('H') >= 0;
                    Compare("lock", group, frame, car, heldSim ? 1 : 0, heldGame ? 1 : 0, g.AfterGap);
                    Compare("gap", group, frame, car, k < gaps[i].Count ? gaps[i][k] : TurnLogic.None, Fl(f[cGap]), g.AfterGap);
                    Compare("req", group, frame, car, r >= 0 ? plan.Req[r] : float.NaN, FlNaN(f[cReq]), g.AfterGap);
                    Compare("need", group, frame, car, r >= 0 ? plan.Need[r] : float.NaN, FlNaN(f[cNeed]), g.AfterGap);
                    float capGame = Fl(f[cCap]);
                    Compare("cap", group, frame, car, k < caps[i].Count ? caps[i][k] : TurnLogic.None, capGame, g.AfterGap);
                    g.LastCap[car] = capGame;
                    g.Listed.Add(car);
                }
            }
        }

        private FieldStat Field(string name)
        {
            if (!Fields.TryGetValue(name, out FieldStat s)) Fields[name] = s = new FieldStat();
            return s;
        }

        private void Compare(string field, string group, string frame, string car, int sim, int game, bool afterGap)
        {
            FieldStat s = Field(afterGap ? field + "*" : field);
            s.Compared++;
            if (sim == game) { s.Exact++; return; }
            s.Mismatch++;
            Report(field, group, frame, car, sim.ToString(CultureInfo.InvariantCulture), game.ToString(CultureInfo.InvariantCulture), afterGap);
        }

        private void Compare(string field, string group, string frame, string car, float sim, float game, bool afterGap)
        {
            FieldStat s = Field(afterGap ? field + "*" : field);
            s.Compared++;
            bool simNone = float.IsNaN(sim) || sim == TurnLogic.None, gameNone = float.IsNaN(game) || game == TurnLogic.None;
            if (simNone && gameNone) { s.Exact++; return; }
            if (!simNone && !gameNone)
            {
                if (sim == game) { s.Exact++; return; }
                if (Math.Abs(sim - game) <= AbsTol + RelTol * Math.Abs(game)) return;   // within tolerance (not exact)
            }
            s.Mismatch++;
            Report(field, group, frame, car, ZipTraceWriter.F(sim), ZipTraceWriter.F(game), afterGap);
        }

        private void Report(string field, string group, string frame, string car, string sim, string game, bool afterGap)
        {
            if (!afterGap) MismatchTotal++;
            if (FirstMismatches.Count < MaxReport)
                FirstMismatches.Add($"{field}{(afterGap ? "*" : "")} group {group} frame {frame} car {car}: replay {(sim == "" ? "none" : sim)} trace {(game == "" ? "none" : game)}");
        }

        private static int Band(float d)
        {
            for (int b = 0; b + 1 < Bands.Length; b++) if (d < Bands[b + 1]) return b;
            return Bands.Length - 2;
        }

        private void Nav(string[] f)
        {
            float d = FlNaN(f[cD]);
            float cap = Fl(f[cCap]);
            bool hasCap = cap != TurnLogic.None;
            if (float.IsNaN(d) || d < 0f)
            {
                NavOffZone++;
                if (hasCap) NavOffZoneWithCap++;
                return;
            }
            int b = Band(d);
            NavRows[b]++;
            string group = f[cGroup];
            string car = f[cCar];
            float published = TurnLogic.None;
            bool listed = false;
            if (m_Groups.TryGetValue(group, out GroupState g))
            {
                listed = g.Listed.Contains(car);
                if (g.LastCap.TryGetValue(car, out float lc)) published = lc;
            }
            if (listed) NavListed[b]++;
            if (published != TurnLogic.None)
            {
                NavPublished[b]++;
                if (hasCap) NavApplied[b]++; else NavMissed[b]++;
            }
            float navMax = FlNaN(f[cNavMax]);
            if (hasCap && !float.IsNaN(navMax) && navMax <= cap + 0.01f) NavBinding[b]++;
        }

        public string Summary()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"zip replay: passes {Passes} (after a gap {PassesAfterGap}), cars {Cars}, resets {Resets}, gaps {Gaps}, bad lines {BadLines}, cut tail passes dropped {CutTail}, mismatches {MismatchTotal}");
            var keys = new List<string>(Fields.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (string k in keys)
            {
                FieldStat s = Fields[k];
                sb.AppendLine($"zip replay: {k,-6} compared {s.Compared} exact {s.Exact} within-tol {s.Compared - s.Exact - s.Mismatch} mismatch {s.Mismatch}");
            }
            foreach (string m in FirstMismatches) sb.AppendLine("zip replay mismatch: " + m);
            sb.AppendLine("zip replay nav (S2-63) by distance to the merge: band | nav steps | listed | planner cap published | cap seen in nav | published but not seen | nav max at cap (binding)");
            for (int b = 0; b + 1 < Bands.Length; b++)
            {
                string band = Bands[b + 1] >= 1e8f ? $"{Bands[b]:0}+ m" : $"{Bands[b]:0}-{Bands[b + 1]:0} m";
                sb.AppendLine($"zip replay nav: {band,-10} {NavRows[b],7} {NavListed[b],7} {NavPublished[b],7} {NavApplied[b],7} {NavMissed[b],7} {NavBinding[b],7}");
            }
            sb.AppendLine($"zip replay nav: off the zone / past the merge {NavOffZone} (with a cap {NavOffZoneWithCap})");
            return sb.ToString();
        }
    }
}
