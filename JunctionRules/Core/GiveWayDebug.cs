using System.Collections.Generic;
using System.Globalization;

namespace JunctionRules.Core
{
    // JR-T-091 (1.14.3, JR-T-090 diagnostics; dev-only, default OFF): a per-update debug ring of the give-way decision for
    // the ONE car "why slowed" tracks. JR-T-090: right turners at a signalled junction crossed oncoming traffic with rule
    // "free" in some traces, and the why record logs only rule CHANGES, so the decisive update was never seen. With the ring
    // on, every driving update of the tracked car writes one record: the lanes whose overlaps it checked (each lane's
    // LaneSignal and the yield override it gives), every overlap that reached the priority test (the other lane's signal,
    // the deltas, own priority, the conflicting lane's reservation, the JR phase, which branch bound and the feeding-lane
    // projection's outcome), every vehicle on a conflicting lane (the sight filter's verdict: not asked / near / seen /
    // hidden by a vehicle / by a building / beyond sight, and what the car did with it), then the final rule and limit.
    // No driving effect: recording only. Off cost: the job tests one pointer per overlap and per vehicle (null = off).
    // Layout and decode here (pure, tested); job side Stage2/JRGiveWayDebug.cs; main thread Stage2/JRStage2BridgeWhy.cs;
    // API: the "debug" field of WhySlowed. Switch: ModsData/JunctionRules/why-debug.flag exists, or the why API's
    // {"debug":true|false} (overrides the file until {"debug":null}).

    /// <summary>JR-T-091: what the sight filter (JR-T-045 GiveWaySees) said about a conflicting vehicle.</summary>
    public enum GwSight : byte
    {
        /// <summary>Not asked: not a projected target, out of scope, or the rule off (the stock read applies).</summary>
        NotAsked = 0,
        /// <summary>Within the near band (10 m from its front to the conflict): always read (JR-T-049 F4).</summary>
        Near = 1,
        /// <summary>No sight lookups, no eye or no box for it: read (stock).</summary>
        NoView = 2,
        /// <summary>Asked and seen: read.</summary>
        Seen = 3,
        /// <summary>Asked, not seen: hidden by a vehicle (skipped, not waited for).</summary>
        HiddenByVehicle = 4,
        /// <summary>Asked, not seen: hidden by a building (skipped).</summary>
        HiddenByBuilding = 5,
        /// <summary>Asked, not seen: beyond the sight radius (skipped).</summary>
        Beyond = 6,
        /// <summary>Asked, not seen, no counter moved (skipped; reason not named).</summary>
        Unseen = 7,
    }

    /// <summary>JR-T-091: what the car did with a conflicting vehicle.</summary>
    public enum GwOutcome : byte
    {
        None = 0,
        /// <summary>Skipped: the driver does not see it (sight filter).</summary>
        SkippedUnseen = 1,
        /// <summary>Stock skip: not inside the conflict window (already past it, or not reaching it even projected).</summary>
        Clear = 2,
        /// <summary>Read by the stock vehicle check; it did not lower the limit.</summary>
        Read = 3,
        /// <summary>Read; it lowered the car's limit.</summary>
        Limited = 4,
        /// <summary>Feeding-lane projection: this car on a feeding lane held the car.</summary>
        FeedHeld = 5,
    }

    /// <summary>JR-T-091: where a vehicle entry comes from.</summary>
    public enum GwSource : byte { None = 0, Conflict = 1, Feeding = 2 }

    /// <summary>JR-T-091: which branch of the overlap's priority test bound (or not).</summary>
    public enum GwBranch : byte
    {
        /// <summary>The conflicting lane's reservation did not block (or no reservation): no give-way from this overlap.</summary>
        None = 0,
        /// <summary>Blocking reservation: the stock give-way limit applied.</summary>
        StockGiveWay = 1,
        /// <summary>Blocking reservation: Junction Rules changed the give-way (wait spot, or suppressed while crossing = free).</summary>
        JrChanged = 2,
        /// <summary>The stock ease-off at a priority overlap (half the lane limit).</summary>
        EaseOff = 3,
        /// <summary>The give-way to a vehicle asking for space.</summary>
        Space = 4,
        /// <summary>The feeding-lane projection held the car.</summary>
        FeedHeld = 5,
    }

    /// <summary>JR-T-091: the feeding-lane projection's outcome for an overlap (FeedingLaneYield).</summary>
    public enum GwFeed : byte
    {
        NotCalled = 0, NotProjecting = 1, UnsafeLane = 2, CannotWin = 3, NotHarder = 4, NoScan = 5, NoSource = 6, Memo = 7,
        Cap = 8, NoneFound = 9, Held = 10,
    }

    /// <summary>
    /// JR-T-091: the ring layout (longs). Word 0 = records completed (head). Record k sits at 1 + (k % Records) * RecordWords.
    /// Per record: header (H words), lanes, overlaps, vehicles. Seqlock per record: Seq = 2k+1 while written, 2k+2 when done.
    /// </summary>
    public static class GwDebugLayout
    {
        public const int Records = 128;
        public const int MaxLanes = 6, MaxOverlaps = 24, MaxVehicles = 32;
        public const int LaneWords = 2, OverlapWords = 4, VehicleWords = 3;
        public const int Seq = 0, Frame = 1, Car = 2, RuleLimit = 3, Speed = 4, Lane = 5, Blocker = 6, Counts = 7, H = 8;
        public const int LanesAt = H;
        public const int OverlapsAt = LanesAt + MaxLanes * LaneWords;
        public const int VehiclesAt = OverlapsAt + MaxOverlaps * OverlapWords;
        public const int RecordWords = VehiclesAt + MaxVehicles * VehicleWords;
        public const int RingLength = 1 + Records * RecordWords;

        public static int Base(long k) => 1 + (int)(k % Records) * RecordWords;

        // counts word: lanes, overlaps, vehicles, dropped lanes, dropped overlaps, dropped vehicles (8 bits each, saturating)
        public static int CountOf(long counts, int field) => (int)((counts >> (field * 8)) & 0xFF);
        public static long WithCount(long counts, int field, int value)
        {
            if (value > 255) value = 255;
            if (value < 0) value = 0;
            return (counts & ~(0xFFL << (field * 8))) | ((long)value << (field * 8));
        }
        public const int CLanes = 0, COverlaps = 1, CVehicles = 2, CDropLanes = 3, CDropOverlaps = 4, CDropVehicles = 5;

        public static long Byte(int v, int shift) => ((long)(v & 0xFF)) << shift;
        public static int GetByte(long w, int shift) => (int)((w >> shift) & 0xFF);
        public static int GetSByte(long w, int shift) => (sbyte)(byte)((w >> shift) & 0xFF);
    }

    /// <summary>JR-T-091: access to the ring (job: a pointer; tests: an array). Burst-safe as a struct generic.</summary>
    public interface IGwRingStore
    {
        long Read(int i);
        void Write(int i, long v);
        /// <summary>An ordered write (the job: Interlocked; a full barrier) for the seqlock words and the head.</summary>
        void WriteOrdered(int i, long v);
    }

    /// <summary>JR-T-091: the writer (job side, single writer: the tracked car's worker). Every call is a no-op past a cap (counted as dropped).</summary>
    public static class GwDebugWriter
    {
        /// <summary>Starts the record of this update; returns its base index (the job keeps it while the car's step runs).</summary>
        public static int Begin<S>(ref S s, uint frame, long car) where S : struct, IGwRingStore
        {
            long k = s.Read(0);
            int b = GwDebugLayout.Base(k);
            s.WriteOrdered(b + GwDebugLayout.Seq, 2 * k + 1);
            s.Write(b + GwDebugLayout.Frame, frame);
            s.Write(b + GwDebugLayout.Car, car);
            s.Write(b + GwDebugLayout.RuleLimit, 0);
            s.Write(b + GwDebugLayout.Speed, 0);
            s.Write(b + GwDebugLayout.Lane, 0);
            s.Write(b + GwDebugLayout.Blocker, 0);
            s.Write(b + GwDebugLayout.Counts, 0);
            return b;
        }

        private static int Add<S>(ref S s, int b, int field, int dropField, int max) where S : struct, IGwRingStore
        {
            long c = s.Read(b + GwDebugLayout.Counts);
            int n = GwDebugLayout.CountOf(c, field);
            if (n >= max)
            {
                s.Write(b + GwDebugLayout.Counts, GwDebugLayout.WithCount(c, dropField, GwDebugLayout.CountOf(c, dropField) + 1));
                return -1;
            }
            s.Write(b + GwDebugLayout.Counts, GwDebugLayout.WithCount(c, field, n + 1));
            return n;
        }

        /// <summary>A lane whose overlaps the car checks: its LaneSignal (signal -1 = none) and the yield override it gives (+1 yield, -1 stop).</summary>
        public static void Lane<S>(ref S s, int b, long lane, int signal, int signalFlags, int yieldOverride, bool requestSpace) where S : struct, IGwRingStore
        {
            int i = Add(ref s, b, GwDebugLayout.CLanes, GwDebugLayout.CDropLanes, GwDebugLayout.MaxLanes);
            if (i < 0) return;
            int w = b + GwDebugLayout.LanesAt + i * GwDebugLayout.LaneWords;
            s.Write(w, lane);
            s.Write(w + 1, GwDebugLayout.Byte(signal, 0) | GwDebugLayout.Byte(signalFlags, 8) | GwDebugLayout.Byte(yieldOverride, 16) | GwDebugLayout.Byte(requestSpace ? 1 : 0, 24));
        }

        /// <summary>An overlap that reached the priority test; returns its index (-1 = dropped) for the later updates.</summary>
        public static int Overlap<S>(ref S s, int b, long lane, long other, int otherSignal, int num8, int num9, int priorityDelta, int ownPriority, bool inScope, int phase)
            where S : struct, IGwRingStore
        {
            int i = Add(ref s, b, GwDebugLayout.COverlaps, GwDebugLayout.CDropOverlaps, GwDebugLayout.MaxOverlaps);
            if (i < 0) return -1;
            int w = b + GwDebugLayout.OverlapsAt + i * GwDebugLayout.OverlapWords;
            s.Write(w, lane);
            s.Write(w + 1, other);
            s.Write(w + 2, GwDebugLayout.Byte(otherSignal, 0) | GwDebugLayout.Byte(num8, 8) | GwDebugLayout.Byte(num9, 16) | GwDebugLayout.Byte(priorityDelta, 24)
                | ((long)(ownPriority & 0xFFFF) << 32) | ((long)ResUnread << 48));
            s.Write(w + 3, GwDebugLayout.Byte(inScope ? 1 : 0, 0) | GwDebugLayout.Byte(phase, 8) | ((long)unchecked((uint)WhySlot.NaNFixed) << 32));
            return i;
        }

        /// <summary>Reservation word values: not read yet / the conflicting lane has no reservation.</summary>
        public const int ResUnread = 0xFFFF, ResNone = 0xFFFE;

        /// <summary>The conflicting lane's reservation as read at the stock test (priority &lt; 0 = none) and the final own priority.</summary>
        public static void Reservation<S>(ref S s, int b, int i, int ownPriority, int reservationPriority) where S : struct, IGwRingStore
        {
            if (i < 0) return;
            int w = b + GwDebugLayout.OverlapsAt + i * GwDebugLayout.OverlapWords + 2;
            long v = s.Read(w) & 0xFFFFFFFFL;
            int res = reservationPriority < 0 ? ResNone : System.Math.Min(reservationPriority, 0xFFFD);
            s.Write(w, v | ((long)(ownPriority & 0xFFFF) << 32) | ((long)res << 48));
        }

        /// <summary>The branch that bound and the limit it gave (NaN = none).</summary>
        public static void Branch<S>(ref S s, int b, int i, GwBranch branch, float limit) where S : struct, IGwRingStore
        {
            if (i < 0) return;
            int w = b + GwDebugLayout.OverlapsAt + i * GwDebugLayout.OverlapWords + 3;
            long keep = s.Read(w) & 0xFF00FFFFL;   // in scope, phase, feed kept
            s.Write(w, keep | GwDebugLayout.Byte((int)branch, 16) | ((long)(uint)WhySlot.ToFixed(limit, WhySlot.MilliScale) << 32));
        }

        /// <summary>The feeding-lane projection's outcome for this overlap.</summary>
        public static void Feed<S>(ref S s, int b, int i, GwFeed feed) where S : struct, IGwRingStore
        {
            if (i < 0) return;
            int w = b + GwDebugLayout.OverlapsAt + i * GwDebugLayout.OverlapWords + 3;
            s.Write(w, (s.Read(w) & ~0xFF000000L) | GwDebugLayout.Byte((int)feed, 24));
        }

        /// <summary>A vehicle on a conflicting / feeding lane; returns its index (-1 = dropped).</summary>
        public static int Vehicle<S>(ref S s, int b, long vehicle, long lane, GwSource source, GwSight sight, GwOutcome outcome, bool projected, float gap)
            where S : struct, IGwRingStore
        {
            int i = Add(ref s, b, GwDebugLayout.CVehicles, GwDebugLayout.CDropVehicles, GwDebugLayout.MaxVehicles);
            if (i < 0) return -1;
            int w = b + GwDebugLayout.VehiclesAt + i * GwDebugLayout.VehicleWords;
            s.Write(w, vehicle);
            s.Write(w + 1, lane);
            s.Write(w + 2, GwDebugLayout.Byte((int)source, 0) | GwDebugLayout.Byte((int)sight, 8) | GwDebugLayout.Byte((int)outcome, 16) | GwDebugLayout.Byte(projected ? 1 : 0, 24)
                | ((long)(uint)WhySlot.ToFixed(gap, WhySlot.PosScale) << 32));
            return i;
        }

        /// <summary>The vehicle's outcome after the stock check (Read / Limited).</summary>
        public static void VehicleOutcome<S>(ref S s, int b, int i, GwOutcome outcome) where S : struct, IGwRingStore
        {
            if (i < 0) return;
            int w = b + GwDebugLayout.VehiclesAt + i * GwDebugLayout.VehicleWords + 2;
            s.Write(w, (s.Read(w) & ~0xFF0000L) | GwDebugLayout.Byte((int)outcome, 16));
        }

        /// <summary>Ends the record: the final rule and limit (why slowed's resolved record), then publishes it (seqlock, head).</summary>
        public static void Finish<S>(ref S s, int b, WhyRule rule, float limit, float speed, long lane, long blocker) where S : struct, IGwRingStore
        {
            long k = s.Read(0);
            if (b != GwDebugLayout.Base(k) || s.Read(b + GwDebugLayout.Seq) != 2 * k + 1) return;   // not this update's record
            s.Write(b + GwDebugLayout.RuleLimit, ((long)(byte)rule << 32) | (uint)WhySlot.ToFixed(limit, WhySlot.MilliScale));
            s.Write(b + GwDebugLayout.Speed, (uint)WhySlot.ToFixed(speed, WhySlot.MilliScale));
            s.Write(b + GwDebugLayout.Lane, lane);
            s.Write(b + GwDebugLayout.Blocker, blocker);
            s.WriteOrdered(b + GwDebugLayout.Seq, 2 * k + 2);
            s.WriteOrdered(0, k + 1);
        }
    }

    /// <summary>JR-T-091: test store (an array).</summary>
    public struct GwArrayStore : IGwRingStore
    {
        public long[] Data;
        public GwArrayStore(long[] data) { Data = data; }
        public long Read(int i) => Data[i];
        public void Write(int i, long v) => Data[i] = v;
        public void WriteOrdered(int i, long v) => Data[i] = v;
    }

    public sealed class GwLane { public long Lane; public int Signal, SignalFlags, YieldOverride; public bool RequestSpace; }

    public sealed class GwOverlap
    {
        public long Lane, Other;
        public int OtherSignal, YieldOverride, Delta, PriorityDelta, OwnPriority, ReservationPriority, Phase;
        public bool InScope, ReservationRead;
        public GwBranch Branch;
        public GwFeed Feed;
        public float Limit;
    }

    public sealed class GwVehicle { public long Vehicle, Lane; public GwSource Source; public GwSight Sight; public GwOutcome Outcome; public bool Projected; public float Gap; }

    /// <summary>JR-T-091: one decoded update of the tracked car.</summary>
    public sealed class GwRecord
    {
        public long Index;
        public uint Frame;
        public long Car, Lane, Blocker;
        public WhyRule Rule;
        public float Limit, Speed;
        public readonly List<GwLane> Lanes = new List<GwLane>();
        public readonly List<GwOverlap> Overlaps = new List<GwOverlap>();
        public readonly List<GwVehicle> Vehicles = new List<GwVehicle>();
        public int DroppedLanes, DroppedOverlaps, DroppedVehicles;
    }

    /// <summary>JR-T-091: the reader (main thread): the new complete records since the last read, torn ones dropped.</summary>
    public static class GwDebugReader
    {
        [System.ThreadStatic] private static long[] s_Words;

        /// <summary>Reads records [<paramref name="seen"/>, head) still in the ring; returns the new head (the next call's seen). Lost = records overwritten or torn.</summary>
        public static long ReadNew<S>(ref S s, long seen, List<GwRecord> into, out int lost) where S : struct, IGwRingStore
        {
            lost = 0;
            long head = s.Read(0);
            if (head < seen) seen = 0;   // ring re-created
            long from = seen;
            if (head - from > GwDebugLayout.Records) { lost += (int)(head - GwDebugLayout.Records - from); from = head - GwDebugLayout.Records; }
            if (from >= head) return head;
            long[] words = s_Words ?? (s_Words = new long[GwDebugLayout.RecordWords]);   // reused (main thread only)
            for (long k = from; k < head; k++)
            {
                int b = GwDebugLayout.Base(k);
                long seq = s.Read(b + GwDebugLayout.Seq);
                if (seq != 2 * k + 2) { lost++; continue; }
                for (int i = 0; i < words.Length; i++) words[i] = s.Read(b + i);
                if (s.Read(b + GwDebugLayout.Seq) != seq) { lost++; continue; }
                into.Add(Decode(words, k));
            }
            return head;
        }

        public static GwRecord Decode(long[] w, long index)
        {
            var r = new GwRecord { Index = index, Frame = (uint)w[GwDebugLayout.Frame], Car = w[GwDebugLayout.Car], Lane = w[GwDebugLayout.Lane], Blocker = w[GwDebugLayout.Blocker] };
            r.Rule = (WhyRule)(byte)(w[GwDebugLayout.RuleLimit] >> 32);
            r.Limit = WhySlot.FromFixed((int)(w[GwDebugLayout.RuleLimit] & 0xFFFFFFFFL), WhySlot.MilliScale);
            r.Speed = WhySlot.FromFixed((int)(w[GwDebugLayout.Speed] & 0xFFFFFFFFL), WhySlot.MilliScale);
            long c = w[GwDebugLayout.Counts];
            int nl = System.Math.Min(GwDebugLayout.CountOf(c, GwDebugLayout.CLanes), GwDebugLayout.MaxLanes);
            int no = System.Math.Min(GwDebugLayout.CountOf(c, GwDebugLayout.COverlaps), GwDebugLayout.MaxOverlaps);
            int nv = System.Math.Min(GwDebugLayout.CountOf(c, GwDebugLayout.CVehicles), GwDebugLayout.MaxVehicles);
            r.DroppedLanes = GwDebugLayout.CountOf(c, GwDebugLayout.CDropLanes);
            r.DroppedOverlaps = GwDebugLayout.CountOf(c, GwDebugLayout.CDropOverlaps);
            r.DroppedVehicles = GwDebugLayout.CountOf(c, GwDebugLayout.CDropVehicles);
            for (int i = 0; i < nl; i++)
            {
                int a = GwDebugLayout.LanesAt + i * GwDebugLayout.LaneWords;
                long p = w[a + 1];
                r.Lanes.Add(new GwLane { Lane = w[a], Signal = GwDebugLayout.GetSByte(p, 0), SignalFlags = GwDebugLayout.GetByte(p, 8), YieldOverride = GwDebugLayout.GetSByte(p, 16), RequestSpace = GwDebugLayout.GetByte(p, 24) != 0 });
            }
            for (int i = 0; i < no; i++)
            {
                int a = GwDebugLayout.OverlapsAt + i * GwDebugLayout.OverlapWords;
                long p = w[a + 2], q = w[a + 3];
                int res = (int)((p >> 48) & 0xFFFF);
                r.Overlaps.Add(new GwOverlap
                {
                    Lane = w[a], Other = w[a + 1],
                    OtherSignal = GwDebugLayout.GetSByte(p, 0), YieldOverride = GwDebugLayout.GetSByte(p, 8), Delta = GwDebugLayout.GetSByte(p, 16), PriorityDelta = GwDebugLayout.GetSByte(p, 24),
                    OwnPriority = (short)(ushort)((p >> 32) & 0xFFFF),
                    ReservationRead = res != GwDebugWriter.ResUnread, ReservationPriority = res >= GwDebugWriter.ResNone ? -1 : res,
                    InScope = GwDebugLayout.GetByte(q, 0) != 0, Phase = GwDebugLayout.GetByte(q, 8), Branch = (GwBranch)GwDebugLayout.GetByte(q, 16), Feed = (GwFeed)GwDebugLayout.GetByte(q, 24),
                    Limit = WhySlot.FromFixed((int)(q >> 32), WhySlot.MilliScale),
                });
            }
            for (int i = 0; i < nv; i++)
            {
                int a = GwDebugLayout.VehiclesAt + i * GwDebugLayout.VehicleWords;
                long p = w[a + 2];
                r.Vehicles.Add(new GwVehicle
                {
                    Vehicle = w[a], Lane = w[a + 1], Source = (GwSource)GwDebugLayout.GetByte(p, 0), Sight = (GwSight)GwDebugLayout.GetByte(p, 8), Outcome = (GwOutcome)GwDebugLayout.GetByte(p, 16),
                    Projected = GwDebugLayout.GetByte(p, 24) != 0, Gap = WhySlot.FromFixed((int)(p >> 32), WhySlot.PosScale),
                });
            }
            return r;
        }
    }

    /// <summary>JR-T-091: the main thread's kept records of the tracked car (newest last), reset on a car change or a city load.</summary>
    public sealed class GwDebugBook
    {
        public const int MaxRecords = 600;
        public const int DefaultCount = 40;
        private readonly List<GwRecord> m_Records = new List<GwRecord>();
        public long Car { get; private set; }
        public long Lost { get; private set; }
        public IReadOnlyList<GwRecord> Records => m_Records;

        /// <summary>Keeps <paramref name="fresh"/> records of <paramref name="car"/> (others ignored); a new car starts a new book.</summary>
        public void Add(long car, List<GwRecord> fresh, int lost)
        {
            if (car != Car) { m_Records.Clear(); Car = car; Lost = 0; }
            Lost += lost;
            foreach (GwRecord r in fresh)
                if (r.Car == car && car != 0) m_Records.Add(r);
            if (m_Records.Count > MaxRecords) m_Records.RemoveRange(0, m_Records.Count - MaxRecords);
        }

        public void Clear() { m_Records.Clear(); Car = 0; Lost = 0; }

        public static string SignalId(int s)
        {
            switch (s) { case -1: return null; case 0: return "none"; case 1: return "stop"; case 2: return "safe_stop"; case 3: return "yield"; case 4: return "go"; default: return s.ToString(CultureInfo.InvariantCulture); }
        }

        public static string SightId(GwSight s)
        {
            switch (s)
            {
                case GwSight.NotAsked: return "not_asked";
                case GwSight.Near: return "near";
                case GwSight.NoView: return "no_view";
                case GwSight.Seen: return "seen";
                case GwSight.HiddenByVehicle: return "hidden_by_vehicle";
                case GwSight.HiddenByBuilding: return "hidden_by_building";
                case GwSight.Beyond: return "beyond_sight";
                case GwSight.Unseen: return "unseen";
                default: return ((int)s).ToString(CultureInfo.InvariantCulture);
            }
        }

        public static string OutcomeId(GwOutcome o)
        {
            switch (o)
            {
                case GwOutcome.SkippedUnseen: return "skipped_unseen";
                case GwOutcome.Clear: return "clear";
                case GwOutcome.Read: return "read";
                case GwOutcome.Limited: return "limited";
                case GwOutcome.FeedHeld: return "feed_held";
                default: return "none";
            }
        }

        public static string BranchId(GwBranch b)
        {
            switch (b)
            {
                case GwBranch.StockGiveWay: return "stock_give_way";
                case GwBranch.JrChanged: return "jr_changed";
                case GwBranch.EaseOff: return "ease_off";
                case GwBranch.Space: return "space";
                case GwBranch.FeedHeld: return "feed_held";
                default: return "none";
            }
        }

        public static string FeedId(GwFeed f)
        {
            switch (f)
            {
                case GwFeed.NotCalled: return "not_called";
                case GwFeed.NotProjecting: return "not_projecting";
                case GwFeed.UnsafeLane: return "unsafe_lane";
                case GwFeed.CannotWin: return "cannot_win";
                case GwFeed.NotHarder: return "not_harder";
                case GwFeed.NoScan: return "no_scan";
                case GwFeed.NoSource: return "no_source";
                case GwFeed.Memo: return "memo";
                case GwFeed.Cap: return "cap";
                case GwFeed.NoneFound: return "none_found";
                case GwFeed.Held: return "held";
                default: return ((int)f).ToString(CultureInfo.InvariantCulture);
            }
        }

        public static string PhaseId(int p)
        {
            switch (p) { case 0: return "stock"; case 1: return "deciding"; case 2: return "safety"; case 3: return "crossing"; default: return p.ToString(CultureInfo.InvariantCulture); }
        }

        private static string Key(long k) => k == 0 ? null : WhyBook.KeyText(k);

        /// <summary>The API's "debug" object: on/off, the switch's source, and the newest <paramref name="count"/> records (newest first).</summary>
        public void Write(JsonOut j, bool on, string source, int count)
        {
            if (count <= 0) count = DefaultCount;
            j.BeginObject().Prop("on", on).Prop("source", source).Prop("car", Key(Car)).Prop("kept", (double)m_Records.Count, 0).Prop("lost", (double)Lost, 0);
            j.Name("records").BeginArray();
            for (int n = 0, i = m_Records.Count - 1; i >= 0 && n < count; i--, n++)
            {
                GwRecord r = m_Records[i];
                j.BeginObject().Prop("frame", (double)r.Frame, 0).Prop("rule", WhyRules.Id(r.Rule)).Prop("limit", r.Limit, 3).Prop("speed", r.Speed, 3)
                    .Prop("lane", Key(r.Lane)).Prop("blocker", Key(r.Blocker));
                j.Name("lanes").BeginArray();
                foreach (GwLane l in r.Lanes)
                    j.BeginObject().Prop("lane", Key(l.Lane)).Prop("signal", SignalId(l.Signal)).Prop("signalFlags", l.SignalFlags).Prop("yieldOverride", l.YieldOverride).Prop("requestSpace", l.RequestSpace).EndObject();
                j.EndArray();
                j.Name("overlaps").BeginArray();
                foreach (GwOverlap o in r.Overlaps)
                {
                    j.BeginObject().Prop("lane", Key(o.Lane)).Prop("other", Key(o.Other)).Prop("otherSignal", SignalId(o.OtherSignal)).Prop("yieldOverride", o.YieldOverride)
                        .Prop("delta", o.Delta).Prop("priorityDelta", o.PriorityDelta).Prop("ownPriority", o.OwnPriority);
                    j.Name("reservationPriority");
                    if (o.ReservationRead && o.ReservationPriority >= 0) j.Value(o.ReservationPriority); else j.Null();
                    j.Prop("inScope", o.InScope).Prop("phase", PhaseId(o.Phase)).Prop("branch", BranchId(o.Branch)).Prop("feed", FeedId(o.Feed));
                    j.Name("limit").Value(o.Limit, 3);
                    j.EndObject();
                }
                j.EndArray();
                j.Name("vehicles").BeginArray();
                foreach (GwVehicle v in r.Vehicles)
                {
                    j.BeginObject().Prop("car", Key(v.Vehicle)).Prop("lane", Key(v.Lane)).Prop("source", v.Source == GwSource.Feeding ? "feeding" : "conflict")
                        .Prop("sight", SightId(v.Sight)).Prop("outcome", OutcomeId(v.Outcome)).Prop("projected", v.Projected);
                    j.Name("gap").Value(v.Gap, 2);
                    j.EndObject();
                }
                j.EndArray();
                j.Name("dropped").BeginObject().Prop("lanes", r.DroppedLanes).Prop("overlaps", r.DroppedOverlaps).Prop("vehicles", r.DroppedVehicles).EndObject();
                j.EndObject();
            }
            j.EndArray();
            j.EndObject();
        }
    }

    /// <summary>
    /// JR-T-091: main thread switch of the ring. On when the API said so ({"debug":true}), else when the flag file exists
    /// (checked about once a second by the bridge). Off by default. Records only for the car why slowed tracks.
    /// </summary>
    public static class GwDebugHandoff
    {
        public const string FlagFileName = "why-debug.flag";
        /// <summary>-1 = follow the file, 0 = off, 1 = on (the API's {"debug":...}).</summary>
        public static int Api = -1;
        public static bool File;
        public static int Count = GwDebugBook.DefaultCount;
        public static GwDebugBook Book { get; private set; } = new GwDebugBook();
        public static bool On => Api >= 0 ? Api == 1 : File;
        public static string Source => Api >= 0 ? "api" : File ? "file" : "off";

        public static void Reset()
        {
            Book = new GwDebugBook();
        }
    }
}
