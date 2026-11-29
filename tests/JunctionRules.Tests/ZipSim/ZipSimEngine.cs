using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using JunctionRules.Core;
using JunctionRules.Zipper;

// JR-T-079: offline zipper simulation harness. A deterministic, game-faithful merge simulator that drives the REAL zipper
// Core (ZipState / TurnLogic, ZipPlanner, ZipEase, ZipStock) exactly the way ZipperPlannerSystem does, with the cars moved
// by a line-by-line mirror of the game's per-update navigation maths (CarNavigationSystem / CarLaneSpeedIterator /
// VehicleUtils / CarMoveSystem). Mirrored constants are pinned by ZipSimRepoTests. Sources: see ZipSimGame below.
namespace JunctionRules.Tests.ZipSim
{
    /// <summary>A vehicle class: the prefab CarData values (JR_braking_research table, game prefabs) and a length.</summary>
    public sealed class CarType
    {
        public string Name;
        public float Length;       // bumper to bumper incl. trailers (m)
        public float MaxSpeed;     // CarData.m_MaxSpeed (m/s)
        public float Accel;        // CarData.m_Acceleration (m/s^2)
        public float Braking;      // CarData.m_Braking (m/s^2)

        public static readonly CarType Car = new CarType { Name = "car", Length = 4.5f, MaxSpeed = 250f / 3.6f, Accel = 8f, Braking = 15f };
        public static readonly CarType Van = new CarType { Name = "van", Length = 5.5f, MaxSpeed = 180f / 3.6f, Accel = 7f, Braking = 13f };
        public static readonly CarType Bus = new CarType { Name = "bus", Length = 12f, MaxSpeed = 150f / 3.6f, Accel = 6f, Braking = 12f };
        public static readonly CarType Truck = new CarType { Name = "truck", Length = 16f, MaxSpeed = 180f / 3.6f, Accel = 7f, Braking = 13f };
    }

    /// <summary>
    /// The game's per-update maths, mirrored line by line (file:line of the decomp yb-2026-11-13 / the JR nav copy; pinned in
    /// ZipSimRepoTests). Everything here is a pure function of its arguments.
    /// </summary>
    public static class ZipSimGame
    {
        /// <summary>CarNavigationSystem / CarMoveSystem timeStep (JRCarNavigationSystem.cs "float num = 4f / 15f").</summary>
        public const float TimeStep = 4f / 15f;
        /// <summary>One car is evaluated and moved once per 16 frames (UpdateFrame slice; 16 * 1/60 s = TimeStep).</summary>
        public const int Slices = 16;
        /// <summary>CheckCurrentLane: distance -= 0.9 (cars; bicycles 0.4).</summary>
        public const float FollowMargin = 0.9f;
        /// <summary>VehicleUtils.GetDrivingStyle: safetyTime = 0.3 + 0.2 * sin(x), x = (frame &amp; 0xFFF) * 0.0015339808 + phase.</summary>
        public const float SafetyMean = 0.3f, SafetyAmp = 0.2f, SafetyFreq = 0.0015339808f;
        /// <summary>CarLaneSpeedIterator: a lane is looked at while distance - 20 &lt; braking distance (IterateNextLane return).</summary>
        public const float LookBeyond = 20f;
        /// <summary>Overlap "ease off": only while the braking speed stays at or above half the limit.</summary>
        public const float EaseOffLimitShare = 0.5f;

        public static float Saturate(float x) => x < 0f ? 0f : x > 1f ? 1f : x;
        public static float Clamp(float x, float lo, float hi) => x < lo ? lo : x > hi ? hi : x;

        /// <summary>VehicleUtils.CalculateSpeedRange (CarData) :645, through the repo's own mirror
        /// <see cref="StockCarMotion"/> (JunctionRules/Core/ArrivalTime.cs, pinned by ArrivalRepoTests).</summary>
        public static void SpeedRange(CarType c, float v, float ts, out float min, out float max)
        {
            StockCarMotion m = StockCarMotion.Of(c.MaxSpeed, c.Accel, c.Braking);
            min = m.MinNextSpeed(v, ts);
            max = m.MaxNextSpeed(v, ts);
        }

        /// <summary>VehicleUtils.GetDrivingStyle :679 (cars).</summary>
        public static float SafetyTime(uint frame, float phase) => SafetyMean + SafetyAmp * (float)Math.Sin((frame & 0xFFFu) * SafetyFreq + phase);

        /// <summary>CarNavigationSystem: m_DistanceOffset = v &lt; 1.5 ? max(-0.5, -0.5 * (1.5 - v)^2) : 0.</summary>
        public static float DistanceOffset(float v) => v < 1.5f ? Math.Max(-0.5f, -0.5f * (1.5f - v) * (1.5f - v)) : 0f;

        /// <summary>
        /// CarLaneSpeedIterator.UpdateMaxSpeed :1433 for a Continuing car leader (distanceFactor 1): the follower's max
        /// speed behind a leader at bumper gap <paramref name="distance"/> (already minus the 0.9 margin and plus the
        /// distance offset). Uses the real <see cref="ZipStock"/> braking functions with the car's own safe time step.
        /// </summary>
        public static float FollowSpeed(float distance, float vLeader, float bLeader, float bFollower, float safeTimeStep)
        {
            if (vLeader > 0.001f)
            {
                float vl = Math.Max(0f, vLeader - bLeader * TimeStep * 2f);
                if (bFollower >= bLeader)
                    return ZipStock.BrakingSpeed(bFollower, distance + vl * safeTimeStep, vl, safeTimeStep);
                return ZipStock.BrakingSpeed(bFollower, distance + ZipStock.BrakingDistance(bLeader, vl, safeTimeStep), 0f, safeTimeStep);
            }
            return ZipStock.BrakingSpeed(bFollower, distance, 0f, safeTimeStep);
        }
    }

    /// <summary>One lane's spawn plan.</summary>
    public sealed class LaneSpec
    {
        public float Length = 200f;        // source lane length upstream of the merge point (spawn point)
        public float Limit = 13.89f;       // CarLane.m_SpeedLimit (m/s)
        public float Rate = 0.25f;         // spawns per second (Poisson) when Times is null
        public float SpawnSpeed = 13.89f;
        public List<float> Times;          // fixed spawn times (s), overrides Rate
        /// <summary>Replayed arrivals (calibration): spawn time (s), distance to the merge point (m), speed (m/s). Overrides
        /// Times / Rate / SpawnSpeed and spawns at that distance instead of the lane start.</summary>
        public List<(float T, float D, float V)> Arrivals;
        public int StockDelta;             // the stock overlap priority delta of this lane vs the others (0 = equal merge)
        public float SlowFrom = -1f, SlowTo = -1f, SlowLimit = 0f;  // optional slow stretch on this lane (d range, m)
    }

    public sealed class ScenarioSpec
    {
        public string Name;
        public string Description;
        public LaneSpec[] Lanes;
        public float Zone = 120f;          // zone length = min(plan from, distance to the first upstream junction)
        /// <summary>Distance (m) of the first upstream junction; below 0 none within the lane (the zone ends at plan from).
        /// The planner's scan (zone + ZipPlanner.PreZone lead-in) stops there, like ZipZone.Walk in the game.</summary>
        public float JunctionAt = -1f;
        public float Overlap = 10f;        // physical side-by-side merge area beyond the planner's merge point (m)
        public float TargetLimit = 13.89f;
        /// <summary>Distance before the merge point where the source NODE lanes start (the planner's MergeStart * node lane
        /// length). Below 0 the node lanes are not modelled: the source edge lane runs to the merge point and the target limit
        /// applies past it. When set, a car drives on the node lane from here to the end of the overlap with the node lane's own
        /// limit (IterateFirstLane), the planner reads the node lane's limit (ZipperPlannerSystem rt.Limit = the source node
        /// lane's CarLane.m_SpeedLimit) and the overlap check uses it.</summary>
        public float NodeFrom = -1f;
        /// <summary>The node lanes' speed limit (m/s). Below 0: the game's default, lerp(source edge, target edge, 0.5)
        /// (LaneSystem.CreateNodeLane, CarLane.m_DefaultSpeedLimit).</summary>
        public float NodeLimit = -1f;
        public float Exit = 250f;          // target lane length after the overlap
        public float Duration = 300f;      // s
        public float Warmup = 30f;         // s, metrics start after it
        public int Seed = 1;
        public double BusShare, TruckShare, VanShare;
        public float SignalAt = -1f;       // optional downstream stop line (m past the overlap end); < 0 none
        public float SignalCycle = 40f, SignalRed = 20f;
        // zipper settings (defaults = the game's)
        public bool StockGap = true;
        public float MinGap = ZipperLimits.MinGapDefault;
        public float Rate = ZipperLimits.EasingRateDefault;
        public float Timeout = ZipperLimits.TimeoutDefault;
    }

    public sealed class SimCar
    {
        public long Id;
        public int Lane;
        public CarType Type;
        public float D;          // front bumper distance to the planner's merge point (m); < 0 past it
        public float V;
        public int Slice;
        public float Phase;
        public float SpawnT;
        public float EntryV = -1f;   // speed when first inside the zone (criterion change 8, speed loss)
        public float MinV = float.MaxValue;   // lowest speed inside the zone
        public float ZoneDrop;   // criterion change 13: total speed reduction inside the zone (m/s, sum of per-step drops)
        public float LateDrop;   // criterion change 13: the part of ZoneDrop in the last LateMetres before the merge point
        public float PeakDecel;  // JR-T-077d report: strongest deceleration inside the zone (m/s^2)
        public bool Crossed;     // passed d = 0
        public int LastSign;     // accel sign (deadband) for flip counting
        public int Flips;
        public int FlipsAfter;   // flips past the merge point (D <= 0), info
        public bool InHardBrake;
        public float Cap = float.MaxValue;
        public byte Kind;
    }

    public sealed class Metrics
    {
        public float Minutes;
        public int Through;            // cars past the merge point after warmup
        public int Overtakes;          // swaps beyond one car length (all: order violations + position passes)
        /// <summary>Main decision 29 Nov (7): swaps where the passed car was ahead of the passer in the merge order (or its
        /// locked leader) at that moment: the owner's no-overtaking rule. Zipper off: always 0 (no order).</summary>
        public int OrderViolations;
        /// <summary>Swaps where the passer was the ordered leader (a feasibility reversal): Overtakes - OrderViolations.</summary>
        public int PositionPasses => Overtakes - OrderViolations;
        public int OvertakesStrict;    // swaps beyond 1 m (info)
        public int TooClose;           // merge events below the stock-tightest gap - tolerance (info since 29 Nov, not gated)
        /// <summary>Every merge event: follower speed at the merge, bumper gap to the car that crossed before it, and whether
        /// both came from the same lane (stock following) or different lanes (a merge). Feeds the per-speed p10 criterion.
        /// Following: the stock following rule for that gap and leader speed, at the follower's own safety time, holds the
        /// follower below its free speed (lane limit / max speed), i.e. it is actually following, not arriving free (main
        /// decision 29 Nov, 4: only following pairs are the stock reference). RuleGap: the game's own following gap for the
        /// pair's speeds (ZipStock.StockGapFor: the planner's full-gap function at the follower's speed), the fallback reference
        /// (main decision 29 Nov, 5). Reach: the gap the follower can open from level over its zone at the easing rate
        /// (ZipPlanner.ZoneReach, the R3 opening, = ZoneGap with an unlimited full gap before the JR-T-077b floor), the short-zone cap on the reference (decision 6).
        /// LeaderV: the leader's speed at the sample (criterion change 9: crash-free minimum for the pair).</summary>
        public readonly List<(float V, float Gap, bool Same, bool Following, float RuleGap, float Reach, float LeaderV)> MergeSamples = new List<(float, float, bool, bool, float, float, float)>();
        public double StallVehSec;
        /// <summary>Criterion change 8 (owner O1): per car through the merge, entry speed into the zone minus its lowest speed in
        /// the zone (m/s).</summary>
        public readonly List<float> SpeedLoss = new List<float>();
        /// <summary>Criterion change 13 (main decision 29 Nov, owner N1 "shed speed sooner"): per car through the merge whose total
        /// speed reduction in the zone is at least <see cref="ZipSimulator.LateMinDrop"/>, the share of that reduction made in the
        /// last <see cref="ZipSimulator.LateMetres"/> before the merge point (0..1).</summary>
        public readonly List<float> LateBrakeShare = new List<float>();
        /// <summary>JR-T-077d (report only): per car through the merge, its strongest deceleration inside the zone (m/s^2).</summary>
        public readonly List<float> PeakDecel = new List<float>();
        /// <summary>Criterion change 8 (owner O2): per car, its speed when crossing the merge point (m/s).</summary>
        public readonly List<float> MergeSpeeds = new List<float>();
        public int HardBrakes;
        public double FlipsMean;
        /// <summary>Info: mean flips per car counted past the merge point (stock following on the target lane).</summary>
        public double FlipsAfterMean;
        public int FlipsMax;
        public double FlipsOver1Share;
        public float GapMin = float.MaxValue, GapP10;
        public int LocksDropped, LocksReversed;
        public int OrderPairs, NegPairs;
        public int Spawned, Backlog;
        public double MeanTravel;      // s from spawn to merge point
        /// <summary>Starvation (report only, main 29 Nov, Belmont->Hickory live finding): per lane, the longest time (s) one
        /// front car of that lane waits slow (ZipState.IsWaiting at its own free speed, change 11) within ZipSimulator.StarveWithin of the merge,
        /// and the most cars of other lanes that crossed the merge during one such wait. Not a gate criterion.</summary>
        public float[] StarveSec = new float[0];
        public int[] StarvePass = new int[0];
        /// <summary>JR-T-077c (main 29 Nov, crawl correction): per lane, the most other-lane cars that crossed the merge in a row
        /// (no car of this lane crossing in between) while this lane's front car waited (slow within StarveWithin); a crawling
        /// queue whose front car changes still counts as one slot. Report.</summary>
        public int[] StarveRun = new int[0];
        /// <summary>Criterion change 8b (main 29 Nov, round robin): per lane, the most cars of any ONE other lane that crossed
        /// during one wait of its front car (two lanes: = StarvePass).</summary>
        public int[] StarvePassPerLane = new int[0];
        /// <summary>Criterion change 10 (main 29 Nov, owner closest-first): cars of a lane without a slow stretch (a fast lane)
        /// that came to a stop (speed fell below 1 m/s) before the merge point while their leader in the merge order moved
        /// faster than 2 m/s (zipper runs only: the zipper-off run has no merge order).</summary>
        public int FastStopsBehindMoving;
        /// <summary>Per lane: sum and count of the waiting front car's speed samples (crawl speed while waiting).</summary>
        public double[] WaitSpeedSum = new double[0];
        public int[] WaitSpeedN = new int[0];

        public string StarveRow()
        {
            var parts = new List<string>();
            for (int i = 0; i < StarveSec.Length; i++)
                parts.Add(string.Format(CultureInfo.InvariantCulture, "L{0} {1:0.0}s/{2} per-lane{5} run{3} crawl{4:0.0}", i, StarveSec[i], StarvePass[i],
                    i < StarveRun.Length ? StarveRun[i] : 0, i < WaitSpeedN.Length && WaitSpeedN[i] > 0 ? WaitSpeedSum[i] / WaitSpeedN[i] : 0.0,
                    i < StarvePassPerLane.Length ? StarvePassPerLane[i] : 0));
            return string.Join("  ", parts);
        }
        public double Throughput => Minutes > 0 ? Through / Minutes : 0;
        public double NegShare => OrderPairs > 0 ? (double)NegPairs / OrderPairs : 0;

        public static string Header =>
            "throughput/min | overtakes >len(order viol)/>1m | stall veh-s | hard brakes | flips mean/max/>1 | gap min/p10 too-close | locks drop/rev | neg-gap pairs | travel s | backlog";

        public string Row() => string.Format(CultureInfo.InvariantCulture,
            "{0,6:0.0} | {1,4}({17}v)/{15,4} | {2,7:0.0} | {3,4} | {4:0.00}/{5}/{6:0%} | {7:0.0}/{8:0.0} tc{16} | {9}/{10} | {11:0.0%} of {12} | {13:0.0} | {14}",
            Throughput, Overtakes, StallVehSec, HardBrakes, FlipsMean, FlipsMax, FlipsOver1Share,
            GapMin == float.MaxValue ? 0f : GapMin, GapP10, LocksDropped, LocksReversed, NegShare, OrderPairs, MeanTravel, Backlog, OvertakesStrict, TooClose, OrderViolations);
    }

    /// <summary>
    /// The simulator. Frame loop at 60 fps; each car is evaluated (navigation) and moved once per 16 frames in its own
    /// slice; the zipper planner runs every 4 frames (ZipperPlannerSystem.kInterval) and hands per-car verdicts (kind + cap)
    /// to the cars' next evaluations, as ZipperBridge does.
    /// </summary>
    public sealed class ZipSimulator
    {
        public const int PlannerInterval = 4;          // ZipperPlannerSystem.kInterval
        public const float PassNear = 15f;             // ZipperPlannerSystem.kPassNear
        public const float StandingSpeed = 1f;         // ZipperPlannerSystem.kStandingSpeed
        /// <summary>m: an order swap counts as an overtake only beyond one car length (JR-T-077 rule 4: level within a car
        /// length keeps order), so level-car jitter is not counted. <see cref="OvertakeTieStrict"/> = the info-only count.</summary>
        public const float OvertakeTie = ZipState.DefaultLength;
        public const float OvertakeTieStrict = 1f;
        /// <summary>Stock-tightest following: the least careful driver's safety time (GetDrivingStyle 0.3 - 0.2).</summary>
        public const float TightestSafety = 0.1f;
        /// <summary>m: a merge gap counts as too close only this far below the stock-tightest gap.</summary>
        public const float TightTolerance = 0.5f;
        /// <summary>Criterion change 8 (owner O1, main 29 Nov): stall = a car below StallSpeed ANYWHERE before the merge point (was:
        /// more than 20 m before it) while the merge area is free.</summary>
        public const float StallSpeed = 1f, StallBeyond = 0f;
        /// <summary>Criterion change 13: "late" = within this many metres before the merge point (main decision 29 Nov).</summary>
        public const float LateMetres = 20f;
        /// <summary>Criterion change 14 (main decision 29 Nov, was 0.3 in change 13): a car counts for the late-braking share
        /// only with at least this total speed reduction (m/s) in the zone, i.e. a real slowdown. Under N1 most cars lose ~0.01 m/s,
        /// so a lower threshold measured stock give-way dips instead of the zipper's braking.</summary>
        public const float LateMinDrop = 1.0f;
        /// <summary>Criterion change 14: the late-braking share is gated only when at least this many cars count, pooled over the
        /// gap seed offsets, on both sides (zipper and zipper-off); otherwise it is reported only.</summary>
        public const int LateMinCars = 20;
        public const float HardDecel = 3f;
        public const float FlipDeadband = 0.3f;        // m/s^2

        private readonly ScenarioSpec m_S;
        private readonly bool m_Zipper;
        private readonly Random m_Rng;
        private readonly List<SimCar> m_Cars = new List<SimCar>();
        private readonly List<SimCar> m_Gone = new List<SimCar>();
        private readonly Queue<float>[] m_Pending;
        private readonly Queue<(float D, float V)>[] m_PendingAt;

        /// <summary>Calibration sampling: at these frames every car is written to <see cref="SampleOut"/> (simulator CSV
        /// format), so the simulator is sampled at the recording's own cadence.</summary>
        public HashSet<uint> SampleAt;
        public TextWriter SampleOut;
        private long m_NextId = 1;
        private uint m_Frame;
        private TextWriter m_Csv;

        // planner state (one group), as GroupRuntime
        private readonly ZipState m_Zip = new ZipState();
        private readonly ZipEase m_Ease = new ZipEase();
        private readonly List<float>[] m_Dist, m_Speed, m_Len, m_Brk, m_Caps, m_Gaps;
        private readonly List<long>[] m_Ids;
        private readonly List<int>[] m_Moved;
        private readonly List<SimCar>[] m_LaneCars;
        private readonly float[] m_Limit;
        private readonly long[] m_PrevFront;
        private readonly float[] m_PrevFrontDist;
        private int[] m_Work;
        private uint m_TurnSince;
        private readonly Dictionary<long, (byte Kind, float Cap)> m_Verdicts = new Dictionary<long, (byte, float)>();

        // metrics
        public readonly Metrics M = new Metrics();
        private readonly List<float> m_MergeGaps = new List<float>();
        private readonly Dictionary<(long, long), int> m_PairSign = new Dictionary<(long, long), int>();
        private readonly Dictionary<(long, long), int> m_PairSignStrict = new Dictionary<(long, long), int>();
        private SimCar m_LastCrosser;
        private double m_TravelSum;
        private int m_TravelN;
        /// <summary>Starvation metric bounds (report only): a lane's front car within this distance of the merge, below this speed.</summary>
        public const float StarveWithin = 30f, StarveSpeed = 3f;
        private int[] m_Run;
        private int[,] m_WaitPassBy;
        private long[] m_WaitCar;
        private float[] m_WaitStart;
        private int[] m_WaitPass;

        public ZipSimulator(ScenarioSpec s, bool zipper, TextWriter csv = null)
        {
            m_S = s;
            m_Zipper = zipper;
            m_Rng = new Random(s.Seed);
            m_Csv = csv;
            int n = s.Lanes.Length;
            m_WaitCar = new long[n]; m_WaitStart = new float[n]; m_WaitPass = new int[n];
            for (int i = 0; i < n; i++) m_WaitCar[i] = -1;
            M.StarveSec = new float[n]; M.StarvePass = new int[n]; M.StarveRun = new int[n]; M.StarvePassPerLane = new int[n]; m_WaitPassBy = new int[n, n]; M.WaitSpeedSum = new double[n]; M.WaitSpeedN = new int[n]; m_Run = new int[n];
            m_Pending = new Queue<float>[n];
            m_PendingAt = new Queue<(float, float)>[n];
            m_Dist = New<float>(n); m_Speed = New<float>(n); m_Len = New<float>(n); m_Brk = New<float>(n);
            m_Caps = New<float>(n); m_Gaps = New<float>(n); m_Ids = New<long>(n); m_Moved = New<int>(n);
            m_LaneCars = new List<SimCar>[n];
            m_Limit = new float[n];
            m_PrevFront = new long[n];
            m_PrevFrontDist = new float[n];
            for (int i = 0; i < n; i++)
            {
                m_LaneCars[i] = new List<SimCar>();
                m_Limit[i] = s.NodeFrom >= 0f ? NodeLimitOf(i) : s.Lanes[i].Limit;
                m_Pending[i] = new Queue<float>(SpawnTimes(s.Lanes[i], s.Duration));
                m_PendingAt[i] = new Queue<(float, float)>();
                if (s.Lanes[i].Arrivals != null)
                {
                    var arr = new List<(float T, float D, float V)>(s.Lanes[i].Arrivals);
                    arr.Sort((a, b) => a.T.CompareTo(b.T));
                    m_Pending[i].Clear();
                    foreach (var a in arr) { m_Pending[i].Enqueue(a.T); m_PendingAt[i].Enqueue((a.D, a.V)); }
                }
                m_PrevFrontDist[i] = float.MaxValue;
            }
            m_Zip.Reset(n);
            m_Csv?.WriteLine("t,id,lane,type,d,v,cap,kind");
        }

        private static List<T>[] New<T>(int n) { var a = new List<T>[n]; for (int i = 0; i < n; i++) a[i] = new List<T>(); return a; }

        private List<float> SpawnTimes(LaneSpec l, float duration)
        {
            if (l.Times != null) return new List<float>(l.Times);
            var t = new List<float>();
            if (l.Rate <= 0f) return t;
            double x = 0;
            while (true)
            {
                x += -Math.Log(1.0 - m_Rng.NextDouble()) / l.Rate;
                if (x >= duration) break;
                t.Add((float)x);
            }
            return t;
        }

        private CarType PickType()
        {
            double r = m_Rng.NextDouble();
            if (r < m_S.BusShare) return CarType.Bus;
            r -= m_S.BusShare;
            if (r < m_S.TruckShare) return CarType.Truck;
            r -= m_S.TruckShare;
            if (r < m_S.VanShare) return CarType.Van;
            return CarType.Car;
        }

        public float Time => m_Frame / ZipPlanner.FramesPerSecond;

        public Metrics Run()
        {
            int frames = (int)(m_S.Duration * ZipPlanner.FramesPerSecond);
            for (int f = 0; f < frames; f++) StepFrame();
            Finish();
            return M;
        }

        public void StepFrame()
        {
            Spawn();
            if (m_Zipper && m_Frame % PlannerInterval == 0) Planner();
            int slice = (int)(m_Frame % ZipSimGame.Slices);
            // navigation of this slice reads one snapshot (the job runs in parallel), then the move system moves them
            var batch = new List<(SimCar Car, float V)>();
            foreach (SimCar c in m_Cars) if (c.Slice == slice) batch.Add((c, Navigate(c)));
            if (TraceCsv != null) foreach (var (c, v) in batch) TraceNav(c, v);   // JR-T-083: before the move (as S2-63)
            foreach (var (c, v) in batch) Move(c, v);
            if (m_Frame % PlannerInterval == 0) Observe();
            if (SampleOut != null && SampleAt != null && SampleAt.Contains(m_Frame))
                foreach (SimCar c in m_Cars)
                    SampleOut.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:0.000},{1},{2},{3},{4:0.00},{5:0.00},,",
                        Time, c.Id, c.Lane, c.Type.Name, c.D, c.V));
            m_Cars.RemoveAll(c => c.D < -(m_S.Overlap + m_S.Exit));
            m_Frame++;
        }

        // ------------------------------------------------------------------ spawning

        private void Spawn()
        {
            float t = Time;
            for (int i = 0; i < m_Pending.Length; i++)
            {
                LaneSpec l = m_S.Lanes[i];
                if (m_Pending[i].Count == 0 || m_Pending[i].Peek() > t) continue;
                bool replay = m_PendingAt[i].Count > 0;
                float at = replay ? m_PendingAt[i].Peek().D : l.Length;
                SimCar last = null;   // the nearest car ahead of the spawn point on this lane
                foreach (SimCar c in m_Cars) if (c.Lane == i && c.D > 0f && c.D <= at && (last == null || c.D > last.D)) last = c;
                CarType type = PickType();
                float room = last == null ? float.MaxValue : at - last.D - last.Type.Length;
                if (room < 2f) { continue; }   // lane full at the spawn point: stays pending (backlog)
                m_Pending[i].Dequeue();
                float v = replay ? m_PendingAt[i].Dequeue().V : l.SpawnSpeed;
                if (last != null)
                {
                    float safe = ZipSimGame.FollowSpeed(room - ZipSimGame.FollowMargin, last.V, last.Type.Braking, type.Braking, ZipSimGame.TimeStep + 0.3f);
                    v = Math.Min(v, safe);
                }
                var car = new SimCar
                {
                    Id = m_NextId++, Lane = i, Type = type, D = at, V = Math.Max(0f, v),
                    Slice = m_Rng.Next(ZipSimGame.Slices), Phase = (float)(m_Rng.NextDouble() * Math.PI * 2), SpawnT = t
                };
                m_Cars.Add(car);
                if (t >= m_S.Warmup) M.Spawned++;
            }
        }

        // ------------------------------------------------------------------ the planner (ZipperPlannerSystem.Advance)

        private float[] m_ZoneArr;

        /// <summary>Per-lane zone length (the planner system's rt.Reach): the scenario's zone on every lane.</summary>
        private float[] ZoneArr()
        {
            int n = m_S.Lanes.Length;
            if (m_ZoneArr == null || m_ZoneArr.Length != n) m_ZoneArr = new float[n];
            for (int i = 0; i < n; i++) m_ZoneArr[i] = m_S.Zone;
            return m_ZoneArr;
        }

        private ZipAnchor m_LastAnchor;
        private readonly ZipAnchorTrack m_Anchor = new ZipAnchorTrack();

        /// <summary>JR-T-077 anchor (mirrors ZipperPlannerSystem.Anchor): the last front car that left a source lane's zone
        /// across the merge point (ZipAnchorTrack); dropped when it is gone.</summary>
        private ZipAnchor Anchor()
        {
            int n = m_S.Lanes.Length;
            if (m_Anchor.Valid)
            {
                SimCar cur = m_Cars.Find(c => c.Id == m_Anchor.Id);
                if (cur == null || !m_Anchor.Keep(cur.D)) m_Anchor.Clear();
            }
            for (int i = 0; i < n; i++)
            {
                long prev = m_PrevFront[i];
                if (prev == 0 || m_PrevFrontDist[i] > PassNear || m_Ids[i].Contains(prev)) continue;
                SimCar c = m_Cars.Find(x => x.Id == prev);
                if (c == null) continue;
                m_Anchor.Offer(c.Id, i, c.D);
            }
            if (!m_Anchor.Valid) return default;
            SimCar best = m_Cars.Find(c => c.Id == m_Anchor.Id);
            int moved = ZipPlanner.FramesSinceMove(m_Frame, (uint)best.Slice);
            return new ZipAnchor { Valid = true, Lane = m_Anchor.Lane, Id = best.Id, Distance = ZipPlanner.Advance(best.D, best.V, moved), Speed = best.V,
                Length = best.Type.Length, Braking = best.Type.Braking, Moved = moved };
        }

        /// <summary>JR-T-077b: lane i's scan reach (mirrors ZipperPlannerSystem: ZipZone.Walk to plan from + PreZone at the
        /// source lane's limit, stopped at the first upstream junction); the zone itself stays m_S.Zone.</summary>
        private float ScanReach(int i)
        {
            float r = m_S.Zone + ZipPlanner.PreZone(m_Limit[i], ZipPlanner.GentleRate);
            if (m_S.JunctionAt >= 0f) r = Math.Min(r, m_S.JunctionAt);
            return Math.Max(r, m_S.Zone);
        }

        private void Planner()
        {
            int n = m_S.Lanes.Length;
            for (int i = 0; i < n; i++)
            {
                m_LaneCars[i].Clear();
                float scan = ScanReach(i);
                foreach (SimCar c in m_Cars) if (c.Lane == i && c.D > 0f && c.D <= scan) m_LaneCars[i].Add(c);
                m_LaneCars[i].Sort((a, b) => a.D.CompareTo(b.D));
                m_PrevFrontDist[i] = m_Dist[i].Count > 0 ? m_Dist[i][0] : float.MaxValue;
                m_PrevFront[i] = m_Ids[i].Count > 0 ? m_Ids[i][0] : 0;
                m_Dist[i].Clear(); m_Speed[i].Clear(); m_Len[i].Clear(); m_Brk[i].Clear(); m_Ids[i].Clear(); m_Moved[i].Clear();
                foreach (SimCar c in m_LaneCars[i])
                {
                    // JR-T-077: distances brought to this frame (cars move once per 16 frames in their own slice)
                    int moved = ZipPlanner.FramesSinceMove(m_Frame, (uint)c.Slice);
                    m_Dist[i].Add(ZipPlanner.Advance(c.D, c.V, moved)); m_Speed[i].Add(c.V); m_Len[i].Add(c.Type.Length); m_Brk[i].Add(c.Type.Braking); m_Ids[i].Add(c.Id);
                    m_Moved[i].Add(moved);
                }
            }
            int turn = m_Zip.Turn;
            bool passed = false;
            uint timeoutFrames = (uint)(m_S.Timeout * 60f);
            if (turn >= 0 && turn < n)
            {
                long prev = m_PrevFront[turn];
                passed = prev != 0 && !m_Ids[turn].Contains(prev) && m_PrevFrontDist[turn] <= PassNear;
                bool othersWaiting = false;
                for (int i = 0; i < n; i++) if (i != turn && m_Ids[i].Count > 0) othersWaiting = true;
                float frontSpeed = m_Speed[turn].Count > 0 ? m_Speed[turn][0] : 0f;
                if (m_Ids[turn].Count == 0 || !othersWaiting || frontSpeed >= StandingSpeed) m_TurnSince = m_Frame;
            }
            bool timedOut = timeoutFrames > 0 && turn >= 0 && m_Frame - m_TurnSince > timeoutFrames;
            // JR-T-077c (main ruling 29 Nov): F1 waiting = slow for its own lane: the limit at each lane's front car
            m_Zip.FreeSpeed = FrontFree();
            m_Zip.Step(m_Dist, m_Ids, m_Speed, m_Len, m_Brk, ZoneArr(), m_S.StockGap, m_S.MinGap, m_S.Rate, passed, timedOut);
            bool measuring = Time >= m_S.Warmup;
            if (measuring) { M.LocksDropped += m_Zip.DroppedThisStep; M.LocksReversed += m_Zip.ReversedThisStep; }
            int next = m_Zip.Turn;
            if (next != turn || passed) m_TurnSince = m_Frame;
            ZipPlanner.Plan(m_Zip.Order, m_Dist, m_Speed, m_Len, m_Limit, ZoneArr(), m_Zip.Held, m_Zip.Firm, m_LastAnchor = Anchor(), m_Moved, m_Ids, m_Brk, m_Ease, m_S.StockGap,
                PlannerInterval / ZipPlanner.FramesPerSecond, m_S.MinGap, m_S.Rate, ZipPlanner.NavEvalPeriod, m_Caps, m_Gaps, ref m_Work,
                TraceCsv != null ? m_PlanTrace : null);
            if (TraceCsv != null) TracePass(turn, passed, timedOut);
            // order pairs with a negative gap (side by side): consecutive cars of different lanes in the merge order
            if (measuring)
            {
                int[] idx = new int[n];
                int prevLane = -1;
                foreach (int lane in m_Zip.Order)
                {
                    int k = idx[lane]++;
                    if (k >= m_Gaps[lane].Count) continue;
                    if (prevLane >= 0 && prevLane != lane && m_Gaps[lane][k] != TurnLogic.None)
                    {
                        M.OrderPairs++;
                        if (m_Gaps[lane][k] < 0f) M.NegPairs++;
                    }
                    prevLane = lane;
                }
            }
            if (Trace != null && m_Frame % (uint)(60 * TraceEvery) == 0) TraceOrder(next);
            // Publish: verdicts (kind + cap) replace the previous pass's
            m_Verdicts.Clear();
            int present = 0;
            for (int i = 0; i < n; i++) if (m_Ids[i].Count > 0) present++;
            for (int i = 0; i < n; i++)
                for (int k = 0; k < m_Ids[i].Count; k++)
                {
                    byte kind = i == next && k == 0 ? ZipPriority.KindMyTurn
                        : i != next && present >= 2 ? ZipPriority.KindYield
                        : ZipPriority.KindNone;
                    float cap = k < m_Caps[i].Count ? m_Caps[i][k] : TurnLogic.None;
                    if (kind == ZipPriority.KindNone && cap == TurnLogic.None) continue;
                    m_Verdicts[m_Ids[i][k]] = (kind, cap);
                }
        }

        // ------------------------------------------------------------------ JR-T-083: the live trace's CSV from the simulator

        /// <summary>JR-T-083 (JR_ZIPSIM_TRACECSV): the planner trace in the game's format (Core/ZipTrace.cs): P/L/A/C rows per
        /// planner pass, N rows per navigation step of a listed car (or one with a verdict). Null = off.</summary>
        public ZipTraceWriter TraceCsv;
        /// <summary>The group name written to the trace.</summary>
        public string TraceGroup = "sim";
        private readonly ZipPlanTrace m_PlanTrace = new ZipPlanTrace();
        private readonly HashSet<long> m_Listed = new HashSet<long>();
        private List<float>[] m_TraceRaw;
        private List<string>[] m_TraceNames;

        private void TracePass(int turn0, bool passed, bool timedOut)
        {
            int n = m_S.Lanes.Length;
            if (m_TraceRaw == null)
            {
                m_TraceRaw = new List<float>[n];
                m_TraceNames = new List<string>[n];
                for (int i = 0; i < n; i++) { m_TraceRaw[i] = new List<float>(); m_TraceNames[i] = new List<string>(); }
            }
            m_Listed.Clear();
            for (int i = 0; i < n; i++)
            {
                m_TraceRaw[i].Clear();
                m_TraceNames[i].Clear();
                foreach (SimCar c in m_LaneCars[i])
                {
                    m_TraceRaw[i].Add(c.D);
                    m_TraceNames[i].Add(c.Id.ToString(CultureInfo.InvariantCulture));
                    m_Listed.Add(c.Id);
                }
            }
            TraceCsv.Pass(m_Frame, TraceGroup, m_Zip, m_Ease, m_PlanTrace, turn0, passed, timedOut, m_S.StockGap, m_S.MinGap, m_S.Rate,
                PlannerInterval / ZipPlanner.FramesPerSecond, ZipPlanner.NavEvalPeriod, null, ZoneArr(), m_Limit, m_Zip.FreeSpeed,
                m_TraceNames, m_Ids, m_TraceRaw, m_Dist, m_Moved, m_Speed, m_Len, m_Brk, m_Caps, m_Gaps, m_LastAnchor,
                m_LastAnchor.Valid ? m_LastAnchor.Id.ToString(CultureInfo.InvariantCulture) : null);
        }

        private void TraceNav(SimCar c, float navMax)
        {
            bool has = m_Zipper && m_Verdicts.TryGetValue(c.Id, out var verdict);
            if (!has && !m_Listed.Contains(c.Id)) return;
            m_Verdicts.TryGetValue(c.Id, out verdict);
            TraceCsv.Nav(m_Frame, TraceGroup, c.Lane, c.Id.ToString(CultureInfo.InvariantCulture), c.D, c.V, c.Type.Braking,
                has ? verdict.Cap : TurnLogic.None, has ? verdict.Kind : -1, navMax, float.NaN, "");
        }

        /// <summary>Optional planner trace (JR_ZIPSIM_TRACE): the merge order with d / v / gap / cap every TraceEvery s.</summary>
        public TextWriter Trace;
        public float TraceEvery = 5f;

        private void TraceOrder(int turn)
        {
            var sb = new StringBuilder();
            sb.Append(string.Format(CultureInfo.InvariantCulture, "t={0:0.0} turn={1} locks={2} anchor={3} order:", Time, turn, m_Zip.LockedCount,
                m_LastAnchor.Valid ? string.Format(CultureInfo.InvariantCulture, "L{0} d={1:0.0} v={2:0.0}", m_LastAnchor.Lane, m_LastAnchor.Distance, m_LastAnchor.Speed) : "-"));
            int[] idx = new int[m_S.Lanes.Length];
            foreach (int lane in m_Zip.Order)
            {
                int k = idx[lane]++;
                if (k >= m_Dist[lane].Count) continue;
                float g = m_Gaps[lane][k], cap = m_Caps[lane][k];
                sb.Append(string.Format(CultureInfo.InvariantCulture, " | #{5} L{0} d={1:0.0} v={2:0.00}{3}{4}", lane, m_Dist[lane][k], m_Speed[lane][k],
                    g == TurnLogic.None ? "" : string.Format(CultureInfo.InvariantCulture, " gap={0:0.0}", g),
                    cap == TurnLogic.None ? "" : string.Format(CultureInfo.InvariantCulture, " cap={0:0.00}", cap), m_Ids[lane][k]));
            }
            Trace.WriteLine(sb.ToString());
        }

        // ------------------------------------------------------------------ navigation (CarNavigationSystem.UpdateNavigationTarget)

        /// <summary>The car's new speed for this update (navigation.m_MaxSpeed).</summary>
        private float Navigate(SimCar c)
        {
            float ts = ZipSimGame.TimeStep;
            float v = Math.Min(c.V, c.Type.MaxSpeed);
            float safeTs = ts + ZipSimGame.SafetyTime(m_Frame, c.Phase);
            ZipSimGame.SpeedRange(c.Type, v, ts, out float lo, out float hi);
            float max = hi;
            float distOffset = ZipSimGame.DistanceOffset(v);
            c.Cap = float.MaxValue; c.Kind = ZipPriority.KindNone;
            // S2-62: the planner's cap as an upper bound, never below the car's own minimum
            if (m_Zipper && m_Verdicts.TryGetValue(c.Id, out var verdict))
            {
                c.Kind = verdict.Kind;
                c.Cap = verdict.Cap;
                if (verdict.Cap < float.MaxValue) max = Math.Min(max, Math.Max(verdict.Cap, lo));
            }
            // lane speed limit (IterateFirstLane: if driveSpeed < max: max = Clamp(driveSpeed, range))
            bool node = m_S.NodeFrom >= 0f;
            float limit = c.D > 0f && (!node || c.D > m_S.NodeFrom) ? LaneLimit(c)
                : node && c.D > -m_S.Overlap ? NodeLimitOf(c.Lane) : m_S.TargetLimit;
            float drive = Math.Min(limit, c.Type.MaxSpeed);
            if (drive < max) max = ZipSimGame.Clamp(drive, lo, hi);
            // a lower limit on the next lane (IterateNextLane: num3 = max(driveSpeed, GetMaxBrakingSpeed(distance, driveSpeed,
            // m_TimeStep)); a higher one has no effect until the car is on that lane)
            if (node && c.D > m_S.NodeFrom)
            {
                float nextDrive = Math.Min(NodeLimitOf(c.Lane), c.Type.MaxSpeed);
                float vn = Math.Max(nextDrive, ZipStock.BrakingSpeed(c.Type.Braking, c.D - m_S.NodeFrom, nextDrive, ZipSimGame.TimeStep));
                if (vn < max) max = ZipSimGame.Clamp(vn, lo, hi);
            }
            // the overlaps belong to the node lane: CheckOverlappingLanes gets that lane's limit
            float overlapLimit = node ? NodeLimitOf(c.Lane) : limit;
            // the car ahead on its path (CheckCurrentLane -> UpdateMaxSpeed)
            SimCar lead = Leader(c);
            if (lead != null)
            {
                float gap = c.D - lead.D - lead.Type.Length;
                float vf = ZipSimGame.FollowSpeed(gap - ZipSimGame.FollowMargin + distOffset, lead.V, lead.Type.Braking, c.Type.Braking, safeTs);
                vf = ZipSimGame.Clamp(vf, lo, hi);
                if (vf < max) max = vf;
            }
            // downstream stop line (scenario h)
            if (m_S.SignalAt >= 0f && (Time % m_S.SignalCycle) < m_S.SignalRed)
            {
                float stopD = -(m_S.Overlap + m_S.SignalAt);
                float toStop = c.D - stopD;
                float brakingDist = ZipStock.BrakingDistance(c.Type.Braking, v, safeTs);
                if (toStop > 0f && toStop <= brakingDist + ZipSimGame.LookBeyond + 50f)
                {
                    float vs = ZipSimGame.Clamp(ZipStock.BrakingSpeed(c.Type.Braking, toStop - ZipSimGame.FollowMargin + distOffset, 0f, safeTs), lo, hi);
                    // a car that can no longer stop runs the amber (the game's signal check does the same)
                    if (vs < max && brakingDist < toStop) max = vs;
                }
            }
            // the merge (CheckOverlappingLanes on the overlap of the source lanes)
            if (c.D > 0f) max = MergeCheck(c, v, lo, hi, safeTs, overlapLimit, max, distOffset);
            return max;
        }

        /// <summary>
        /// Main decision 29 Nov (4): a merge sample is a following pair when the stock following rule (the same call as
        /// <see cref="Navigate"/>: FollowSpeed on gap - margin + distance offset, the follower's own safety time this frame)
        /// for the sampled gap and the leader's speed is below the follower's free speed (its lane limit at <paramref name="d"/>,
        /// capped by its max speed). Free-arriving pairs are arrival spacing, not following distance.
        /// </summary>
        private bool IsFollowing(SimCar c, SimCar lead, float gap, float v, float d)
        {
            float safeTs = ZipSimGame.TimeStep + ZipSimGame.SafetyTime(m_Frame, c.Phase);
            float vf = ZipSimGame.FollowSpeed(gap - ZipSimGame.FollowMargin + ZipSimGame.DistanceOffset(v), lead.V, lead.Type.Braking, c.Type.Braking, safeTs);
            return vf < FreeSpeed(c, d);
        }

        /// <summary>The car's free speed at distance-to-merge d: the lane limit Navigate applies there, capped by its max speed.</summary>
        private float FreeSpeed(SimCar c, float d)
        {
            bool node = m_S.NodeFrom >= 0f;
            float limit = d > 0f && (!node || d > m_S.NodeFrom) ? LaneLimit(c)
                : node && d > -m_S.Overlap ? NodeLimitOf(c.Lane) : m_S.TargetLimit;
            return Math.Min(limit, c.Type.MaxSpeed);
        }

        private float[] m_FrontFree;

        /// <summary>Per lane, the free speed at its front car before the merge point (limit there, capped by the car's max speed); 0 = no car.</summary>
        private float[] FrontFree()
        {
            int n = m_LaneCars.Length;
            if (m_FrontFree == null || m_FrontFree.Length != n) m_FrontFree = new float[n];
            for (int i = 0; i < n; i++)
            {
                SimCar f = null;
                foreach (SimCar c in m_Cars) if (c.Lane == i && c.D > 0f && (f == null || c.D < f.D)) f = c;
                m_FrontFree[i] = f == null ? 0f : FreeOf(f);
            }
            return m_FrontFree;
        }

        /// <summary>Free speed of a car before the merge point: its lane's limit at its position, capped by its max speed.</summary>
        private float FreeOf(SimCar c) => Math.Min(LaneLimit(c), c.Type.MaxSpeed);

        private float NodeLimitOf(int lane) =>
            m_S.NodeLimit >= 0f ? m_S.NodeLimit : 0.5f * (m_S.Lanes[lane].Limit + m_S.TargetLimit);

        private float LaneLimit(SimCar c)
        {
            LaneSpec l = m_S.Lanes[c.Lane];
            if (l.SlowFrom >= 0f && c.D <= l.SlowFrom && c.D >= l.SlowTo) return Math.Min(l.Limit, l.SlowLimit);
            return l.Limit;
        }

        /// <summary>The nearest car ahead on the car's path: own lane before the merge point, then every car past it.</summary>
        private SimCar Leader(SimCar c)
        {
            SimCar best = null;
            foreach (SimCar o in m_Cars)
            {
                if (o == c || o.D >= c.D) continue;
                bool onPath = o.D <= 0f || o.Lane == c.Lane;
                if (!onPath) continue;
                if (best == null || o.D > best.D) best = o;
            }
            return best;
        }

        /// <summary>
        /// The merge conflict (CheckOverlappingLanes, simplified, see the digest): the source lanes overlap past the planner's
        /// merge point. priority num6 = 100 - stock delta, swapped by S2-61 (ZipPriority.Adjust) for the car's zipper verdict.
        /// A car on another source lane that already reserved the overlap (committed: cannot stop before it, or nearer with
        /// at least the same priority) or has a higher priority makes this car stop at the overlap (GetMaxBrakingSpeed to it);
        /// otherwise a positive overlap delta (stock or ZipPriority.EaseDelta) eases the car toward half the limit.
        /// </summary>
        private float MergeCheck(SimCar c, float v, float lo, float hi, float safeTs, float limit, float max, float distOffset)
        {
            float brakingDist = ZipStock.BrakingDistance(c.Type.Braking, v, safeTs);
            float dist = c.D + distOffset;   // to the start of the overlap, front bumper (num5)
            if (dist - ZipSimGame.LookBeyond >= brakingDist && !(max == lo)) return max;   // the iterator stopped before the overlap
            int stockDelta = m_S.Lanes[c.Lane].StockDelta;
            int myPrio = Priority(c, stockDelta, out int easeDelta);
            // front car of each other source lane that holds a reservation (committed to the overlap)
            bool blocked = false;
            foreach (SimCar o in m_Cars)
            {
                if (o == c || o.Lane == c.Lane || o.D <= 0f) continue;
                if (!IsFront(o)) continue;
                float oBrake = ZipStock.BrakingDistance(o.Type.Braking, o.V, ZipSimGame.TimeStep + 0.3f);
                bool committed = o.D < oBrake;          // cannot stop before the overlap any more: it reserved it
                if (!committed && o.D - ZipSimGame.LookBeyond >= oBrake) continue;   // not yet requesting the overlap
                int oPrio = Priority(o, m_S.Lanes[o.Lane].StockDelta, out _);
                bool ahead = o.D < c.D || (o.D == c.D && o.Id < c.Id);   // exact tie: the earlier reservation (lower id) wins
                if (committed && ahead) { blocked = true; break; }
                if (oPrio > myPrio || (oPrio == myPrio && ahead)) { blocked = true; break; }
            }
            if (blocked && IsFront(c))
            {
                float vs = ZipSimGame.Clamp(ZipStock.BrakingSpeed(c.Type.Braking, dist, 0f, safeTs), lo, hi);
                if (vs < max) max = vs;
            }
            else if (easeDelta > 0)
            {
                float v2 = ZipStock.BrakingSpeed(c.Type.Braking, dist, 0f, safeTs);
                if (v2 >= limit * ZipSimGame.EaseOffLimitShare && v2 < max) max = v2;
            }
            return max;
        }

        /// <summary>Starvation bookkeeping: a wait runs while one front car of the lane is within StarveWithin of the merge
        /// and waiting (ZipState.IsWaiting: below min(StarveSpeed, 0.5 x its free speed) or stopped); it ends when that car speeds up, crosses or stops being the front car.</summary>
        private void TrackStarve(SimCar c, float vNew)
        {
            int l = c.Lane;
            // criterion change 11 (main ruling 29 Nov): waiting = slow for its own lane (ZipState.IsWaiting: < min(3 m/s, 0.5 x free speed) or stopped)
            bool waiting = c.D > 0f && c.D <= StarveWithin && ZipState.IsWaiting(vNew, FreeOf(c)) && IsFront(c);
            if (waiting)
            {
                if (m_WaitCar[l] != c.Id) { m_WaitCar[l] = c.Id; m_WaitStart[l] = Time; m_WaitPass[l] = 0; for (int j = 0; j < m_WaitPassBy.GetLength(1); j++) m_WaitPassBy[l, j] = 0; }
                M.WaitSpeedSum[l] += vNew; M.WaitSpeedN[l]++;
                StarveMax(l);
            }
            else if (m_WaitCar[l] == c.Id) { StarveMax(l); m_WaitCar[l] = -1; }
        }

        private void StarveMax(int l)
        {
            M.StarveSec[l] = Math.Max(M.StarveSec[l], Time - m_WaitStart[l]);
            M.StarvePass[l] = Math.Max(M.StarvePass[l], m_WaitPass[l]);
        }

        private bool IsFront(SimCar c)
        {
            foreach (SimCar o in m_Cars) if (o != c && o.Lane == c.Lane && o.D > 0f && o.D < c.D) return false;
            return true;
        }

        /// <summary>num6 for the car's overlap (100 - stock delta), S2-61-swapped; easeDelta = the overlap delta the ease-off reads.</summary>
        private int Priority(SimCar c, int stockDelta, out int easeDelta)
        {
            int num6 = 100 - stockDelta;
            easeDelta = stockDelta;
            if (m_Zipper && m_Verdicts.TryGetValue(c.Id, out var v))
            {
                num6 = ZipPriority.Adjust(num6, v.Kind, 0, stockDelta, false);
                easeDelta = ZipPriority.EaseDelta(v.Kind, 0, stockDelta, false);
            }
            return num6;
        }

        // ------------------------------------------------------------------ moving (CarMoveSystem: v = max speed, pos += v * ts)

        private void Move(SimCar c, float vNew)
        {
            float ts = ZipSimGame.TimeStep;
            float a = (vNew - c.V) / ts;
            bool measuring = Time >= m_S.Warmup;
            if (measuring)
            {
                int sign = a > FlipDeadband ? 1 : a < -FlipDeadband ? -1 : 0;
                if (sign != 0)
                {
                    if (c.LastSign != 0 && sign != c.LastSign) { c.Flips++; if (c.D <= 0f) c.FlipsAfter++; }
                    c.LastSign = sign;
                }
                bool hard = -a > HardDecel;
                if (hard && !c.InHardBrake) { M.HardBrakes++; }
                c.InHardBrake = hard;
                if (c.V < StallSpeed && c.D > StallBeyond && MergeFree()) M.StallVehSec += ts;
                if (c.D > 0f && c.D <= m_S.Zone)
                {
                    if (c.EntryV < 0f) c.EntryV = c.V;
                    c.MinV = Math.Min(c.MinV, Math.Min(c.V, vNew));
                    float drop = Math.Max(0f, c.V - vNew);
                    c.ZoneDrop += drop;
                    if (c.D <= LateMetres) c.LateDrop += drop;
                    c.PeakDecel = Math.Max(c.PeakDecel, -a);
                }
                TrackStarve(c, vNew);
                // criterion change 10: a fast-lane car stopping while its ordered leader still moves
                if (m_Zipper && c.D > 0f && c.V >= FastStopSpeed && vNew < FastStopSpeed && !(m_S.Lanes[c.Lane].SlowLimit > 0f))
                {
                    SimCar leader = OrderedLeader(c.Id);
                    if (leader != null && leader.V > FastStopLeaderSpeed) M.FastStopsBehindMoving++;
                }
            }
            float before = c.D;
            c.V = vNew;
            c.D -= vNew * ts;
            if (before > 0f && c.D <= 0f && !c.Crossed)
            {
                c.Crossed = true;
                if (measuring)
                {
                    M.Through++;
                    M.MergeSpeeds.Add(vNew);
                    if (c.EntryV >= 0f) M.SpeedLoss.Add(Math.Max(0f, c.EntryV - c.MinV));
                    if (c.ZoneDrop >= LateMinDrop) M.LateBrakeShare.Add(c.LateDrop / c.ZoneDrop);
                    if (c.EntryV >= 0f) M.PeakDecel.Add(c.PeakDecel);
                    for (int l = 0; l < m_WaitCar.Length; l++)
                    {
                        if (l == c.Lane) { m_Run[l] = 0; continue; }
                        if (m_WaitCar[l] >= 0) { m_WaitPass[l]++; m_Run[l]++; M.StarvePassPerLane[l] = Math.Max(M.StarvePassPerLane[l], ++m_WaitPassBy[l, c.Lane]); M.StarveRun[l] = Math.Max(M.StarveRun[l], m_Run[l]); StarveMax(l); }
                    }
                    m_TravelSum += Time - c.SpawnT; m_TravelN++;
                    if (m_LastCrosser != null && m_Cars.Contains(m_LastCrosser))
                    {
                        SimCar l = m_LastCrosser;
                        float gap = -l.D - l.Type.Length + c.D;
                        m_MergeGaps.Add(gap);
                        M.MergeSamples.Add((vNew, gap, l.Lane == c.Lane, IsFollowing(c, l, gap, vNew, before), ZipStock.StockGapFor(vNew, l.V, l.Type.Braking, c.Type.Braking),
                            ZipPlanner.ZoneReach(m_S.Zone, vNew, l.Type.Length, ZipPlanner.GentleRate), l.V));   // the planner judges short-zone reach at GentleRate (ZipPlanner.Required)
                        if (gap < TightestGap(l.V, l.Type.Braking, vNew, c.Type.Braking) - TightTolerance) { M.TooClose++; }
                    }
                }
                m_LastCrosser = c;
            }
            m_Csv?.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:0.000},{1},{2},{3},{4:0.00},{5:0.00},{6},{7}",
                Time, c.Id, c.Lane, c.Type.Name, c.D, c.V, c.Cap == float.MaxValue ? "" : c.Cap.ToString("0.00", CultureInfo.InvariantCulture), c.Kind));
            if (c.D < -(m_S.Overlap + m_S.Exit)) m_Gone.Add(c);
        }

        /// <summary>
        /// The stock-tightest bumper gap behind a leader: the smallest gap at which the stock following rule
        /// (<see cref="ZipSimGame.FollowSpeed"/>, least careful safety time 0.1 s) still allows the follower its speed.
        /// </summary>
        public static float TightestGap(float vLeader, float bLeader, float vFollower, float bFollower)
        {
            float safeTs = ZipSimGame.TimeStep + TightestSafety;
            float lo = 0f, hi = 200f;
            if (ZipSimGame.FollowSpeed(lo - ZipSimGame.FollowMargin, vLeader, bLeader, bFollower, safeTs) >= vFollower) return 0f;
            for (int i = 0; i < 40; i++)
            {
                float mid = 0.5f * (lo + hi);
                if (ZipSimGame.FollowSpeed(mid - ZipSimGame.FollowMargin, vLeader, bLeader, bFollower, safeTs) >= vFollower) hi = mid; else lo = mid;
            }
            return hi;
        }

        /// <summary>The merge area is free: no car in the overlap or the first 10 m past it, none within 2 m before it.</summary>
        private bool MergeFree()
        {
            foreach (SimCar o in m_Cars) if (o.D <= 2f && o.D >= -(m_S.Overlap + 10f)) return false;
            return true;
        }

        /// <summary>Main decision 29 Nov (7): car <paramref name="a"/> is ahead of car <paramref name="b"/> in the current merge
        /// order (the planner's last order over its lane lists), or is b's locked leader. Zipper off: false.</summary>
        /// <summary>Criterion change 10 thresholds: a stop is below 1 m/s; the ordered leader counts as moving above 2 m/s.</summary>
        public const float FastStopSpeed = 1f, FastStopLeaderSpeed = 2f;

        /// <summary>The car just before <paramref name="id"/> in the current merge order (null: first in order, not in it, or zipper off).</summary>
        private SimCar OrderedLeader(long id)
        {
            if (!m_Zipper) return null;
            int n = m_Ids.Length;
            int[] idx = new int[n];
            long prev = 0;
            for (int s = 0; s < m_Zip.Order.Count; s++)
            {
                int lane = m_Zip.Order[s];
                if (lane < 0 || lane >= n) continue;
                int k = idx[lane]++;
                if (k >= m_Ids[lane].Count) continue;
                long cur = m_Ids[lane][k];
                if (cur == id)
                {
                    if (prev == 0) return null;
                    foreach (SimCar c in m_Cars) if (c.Id == prev) return c;
                    return null;
                }
                prev = cur;
            }
            return null;
        }

        private bool OrderedBefore(long a, long b)
        {
            if (!m_Zipper) return false;
            if (m_Zip.LockedLeader(a, b) == a) return true;
            int n = m_Ids.Length, ra = -1, rb = -1;
            int[] idx = new int[n];
            for (int s = 0; s < m_Zip.Order.Count; s++)
            {
                int lane = m_Zip.Order[s];
                if (lane < 0 || lane >= n) continue;
                int k = idx[lane]++;
                if (k >= m_Ids[lane].Count) continue;
                long id = m_Ids[lane][k];
                if (id == a) ra = s;
                if (id == b) rb = s;
            }
            return ra >= 0 && rb >= 0 && ra < rb;
        }

        /// <summary>Overtakes inside the zone: two cars of different lanes swap order by more than the tie.</summary>
        private void Observe()
        {
            if (Time < m_S.Warmup) return;
            var zone = new List<SimCar>();
            foreach (SimCar c in m_Cars) if (c.D > 0f && c.D <= m_S.Zone) zone.Add(c);
            for (int a = 0; a < zone.Count; a++)
                for (int b = a + 1; b < zone.Count; b++)
                {
                    SimCar x = zone[a], y = zone[b];
                    if (x.Lane == y.Lane) continue;
                    if (x.Id > y.Id) { SimCar t = x; x = y; y = t; }
                    float diff = x.D - y.D;
                    var key = (x.Id, y.Id);
                    int sign = diff > OvertakeTie ? 1 : diff < -OvertakeTie ? -1 : 0;
                    if (sign != 0)
                    {
                        if (m_PairSign.TryGetValue(key, out int old) && old != sign)
                        {
                            // sign 1: x is now behind y by more than the tie, so y passed x
                            SimCar passer = sign == 1 ? y : x, passed = sign == 1 ? x : y;
                            if (OrderedBefore(passed.Id, passer.Id)) M.OrderViolations++;
                        }
                        if (m_PairSign.TryGetValue(key, out old) && old != sign) { M.Overtakes++; }
                        m_PairSign[key] = sign;
                    }
                    int strict = diff > OvertakeTieStrict ? 1 : diff < -OvertakeTieStrict ? -1 : 0;
                    if (strict != 0)
                    {
                        if (m_PairSignStrict.TryGetValue(key, out int olds) && olds != strict) M.OvertakesStrict++;
                        m_PairSignStrict[key] = strict;
                    }
                }
        }

        private void Finish()
        {
            M.Minutes = (m_S.Duration - m_S.Warmup) / 60f;
            var all = new List<SimCar>(m_Cars);
            all.AddRange(m_Gone);
            int n = 0, over1 = 0; long sum = 0, after = 0;
            foreach (SimCar c in all)
            {
                if (c.SpawnT + 5f > m_S.Duration) continue;
                n++; sum += c.Flips; after += c.FlipsAfter;
                if (c.Flips > M.FlipsMax) M.FlipsMax = c.Flips;
                if (c.Flips > 1) over1++;
            }
            M.FlipsMean = n > 0 ? (double)sum / n : 0;
            M.FlipsAfterMean = n > 0 ? (double)after / n : 0;
            M.FlipsOver1Share = n > 0 ? (double)over1 / n : 0;
            if (m_MergeGaps.Count > 0)
            {
                m_MergeGaps.Sort();
                M.GapMin = m_MergeGaps[0];
                M.GapP10 = m_MergeGaps[(int)(0.1 * (m_MergeGaps.Count - 1))];
            }
            foreach (var q in m_Pending) M.Backlog += q.Count;
            M.MeanTravel = m_TravelN > 0 ? m_TravelSum / m_TravelN : 0;
            m_Csv?.Flush();
        }
    }
}
