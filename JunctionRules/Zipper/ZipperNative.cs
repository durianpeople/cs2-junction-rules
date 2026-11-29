using System;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace JunctionRules.Zipper
{
    /// <summary>One car's zipper verdict for this planner pass (written on the main thread, read in the navigation job).</summary>
    public struct ZipVerdict
    {
        /// <summary>The source lane (node lane) of the zipper group the car approaches.</summary>
        public Entity Lane;
        /// <summary><see cref="ZipPriority.KindNone"/>, <see cref="ZipPriority.KindMyTurn"/> or <see cref="ZipPriority.KindYield"/>.</summary>
        public byte Kind;
        /// <summary>Planned speed cap (m/s), <see cref="TurnLogic.None"/> = none.</summary>
        public float Cap;
    }

    /// <summary>JR-T-083: one car's navigation step as the driving copy saw it (S2-63, only while the trace is on).</summary>
    public struct ZipNavRec
    {
        public Entity Car;
        public Entity Lane;
        /// <summary>The verdict's source lane (Entity.Null = no verdict).</summary>
        public Entity Source;
        public uint Frame;
        public float CurveX, Speed, Braking;
        /// <summary>The verdict's cap (float.MaxValue = none or no verdict).</summary>
        public float Cap;
        /// <summary>The verdict's kind (255 = no verdict).</summary>
        public byte Kind;
        /// <summary>The car's final CarNavigation.m_MaxSpeed of this step.</summary>
        public float NavMax;
    }

    /// <summary>An ordered pair of source lanes of one active zipper group (both directions are stored).</summary>
    public struct LanePair : IEquatable<LanePair>
    {
        public Entity A, B;
        public bool Equals(LanePair o) => A == o.A && B == o.B;
        public override bool Equals(object obj) => obj is LanePair p && Equals(p);
        public override int GetHashCode() => A.GetHashCode() * 397 ^ B.GetHashCode();
    }

    /// <summary>
    /// The zipper's hand-over to Junction Rules' driving copy. Two persistent native containers: per car its verdict,
    /// and the set of source-lane pairs of the active groups. The planner (main thread, before car navigation) is the
    /// only writer and first completes every navigation job that read them (<see cref="Readers"/>); the copy's
    /// navigation job reads them [ReadOnly] (S2-62) and adds its handle to <see cref="Readers"/> right after scheduling.
    /// The containers are created once (always created, so the job never holds an unallocated container), only grow,
    /// and are disposed when the planner is destroyed. No per-frame allocation, no structural change of entities.
    /// </summary>
    public static class ZipperBridge
    {
        private static NativeParallelHashMap<Entity, ZipVerdict> s_Verdicts;
        private static NativeParallelHashSet<LanePair> s_Pairs;
        private static bool s_Created;
        // JR-T-083 live trace: created once with the other containers (a job never holds an unallocated container); filled
        // only while the trace is on
        private static NativeParallelHashSet<Entity> s_TraceCars;
        private static NativeQueue<ZipNavRec> s_TraceQueue;

        /// <summary>JR-T-083: the live trace is on (S2-63 records the traced cars' navigation steps).</summary>
        public static bool TraceOn;

        public static NativeParallelHashSet<Entity> TraceCars { get { Ensure(); return s_TraceCars; } }
        public static NativeQueue<ZipNavRec>.ParallelWriter TraceWriter { get { Ensure(); return s_TraceQueue.AsParallelWriter(); } }

        /// <summary>JR-T-083: a car the planner listed this pass (main thread, between BeginWrite and EndWrite).</summary>
        public static void AddTraceCar(Entity car) => s_TraceCars.Add(car);

        /// <summary>JR-T-083: takes the next navigation record (main thread, after BeginWrite completed the readers).</summary>
        public static bool TryDequeueTrace(out ZipNavRec rec)
        {
            if (!s_Created) { rec = default; return false; }
            return s_TraceQueue.TryDequeue(out rec);
        }

        /// <summary>Navigation jobs that read the containers (combined; completed before every write).</summary>
        public static JobHandle Readers;

        /// <summary>True while at least one zipper group is active and the master switch is on (read by S2-62).</summary>
        public static bool On { get; private set; }

        public static NativeParallelHashMap<Entity, ZipVerdict> Verdicts { get { Ensure(); return s_Verdicts; } }
        public static NativeParallelHashSet<LanePair> Pairs { get { Ensure(); return s_Pairs; } }

        private static void Ensure()
        {
            if (s_Created) return;
            s_Verdicts = new NativeParallelHashMap<Entity, ZipVerdict>(64, Allocator.Persistent);
            s_Pairs = new NativeParallelHashSet<LanePair>(16, Allocator.Persistent);
            s_TraceCars = new NativeParallelHashSet<Entity>(4, Allocator.Persistent);
            s_TraceQueue = new NativeQueue<ZipNavRec>(Allocator.Persistent);
            s_Created = true;
        }

        /// <summary>Completes the readers and empties both containers (main thread). Call before writing.</summary>
        public static void BeginWrite()
        {
            Readers.Complete();
            Readers = default;
            Ensure();
            s_Verdicts.Clear();
            s_Pairs.Clear();
            if (!s_TraceCars.IsEmpty) s_TraceCars.Clear();
        }

        /// <summary>Ends a planner pass: what the next navigation steps see. (The containers grow by themselves when a pass
        /// adds more than they hold, main thread, single writer; they never shrink.)</summary>
        public static void EndWrite(bool on) => On = on && s_Created;

        public static void AddPair(Entity a, Entity b)
        {
            s_Pairs.Add(new LanePair { A = a, B = b });
        }

        /// <summary>First verdict wins (a car approaching two groups at once keeps the nearer group's, which is planned first).</summary>
        public static void AddVerdict(Entity car, ZipVerdict v)
        {
            s_Verdicts.TryAdd(car, v);
        }

        /// <summary>Switches the zipper off for the driving copy (containers emptied once, kept allocated).</summary>
        public static void Clear()
        {
            if (!s_Created) { On = false; return; }
            if (!On && s_Verdicts.IsEmpty && s_Pairs.IsEmpty && s_TraceCars.IsEmpty) return;
            BeginWrite();
            On = false;
        }

        /// <summary>Completes the readers and frees the containers (planner OnDestroy).</summary>
        public static void Release()
        {
            Readers.Complete();
            Readers = default;
            On = false;
            if (!s_Created) return;
            s_Verdicts.Dispose();
            s_Pairs.Dispose();
            s_TraceCars.Dispose();
            s_TraceQueue.Dispose();
            s_Created = false;
        }
    }

    /// <summary>
    /// What one car's lane speed iterator carries (S2-61): the pair set and the car's verdict. Default (m_On false) = no
    /// zipper; the containers are then never touched.
    /// </summary>
    public struct ZipperView
    {
        public NativeParallelHashSet<LanePair> m_Pairs;
        public ZipVerdict m_Verdict;
        public bool m_On;

        /// <summary>
        /// num6 for the overlap of <paramref name="lane"/> (the lane the car is iterating) with <paramref name="other"/>,
        /// with the stock merge delta swapped for the zipper's (Core/ZipPriority.cs) when both are source lanes of one
        /// active group and the car's verdict is for <paramref name="lane"/>; otherwise num6 unchanged.
        /// </summary>
        public int Priority(Entity lane, Entity other, int num6, int num8, int num9, bool requestSpace)
        {
            if (!m_On || m_Verdict.Kind == ZipPriority.KindNone || m_Verdict.Lane != lane) return num6;
            if (!m_Pairs.Contains(new LanePair { A = lane, B = other })) return num6;
            return ZipPriority.Adjust(num6, m_Verdict.Kind, num8, num9, requestSpace);
        }

        /// <summary>
        /// The priority delta of the overlap of <paramref name="lane"/> with <paramref name="other"/> as the stock ease-off
        /// branch should read it (S2-61): the zipper's delta (Core/ZipPriority.EaseDelta) for the same pairs and verdicts
        /// as <see cref="Priority"/>, otherwise <paramref name="stockDelta"/> unchanged.
        /// </summary>
        public int EaseDelta(Entity lane, Entity other, int num8, int stockDelta, bool requestSpace)
        {
            if (!m_On || m_Verdict.Kind == ZipPriority.KindNone || m_Verdict.Lane != lane) return stockDelta;
            if (!m_Pairs.Contains(new LanePair { A = lane, B = other })) return stockDelta;
            return ZipPriority.EaseDelta(m_Verdict.Kind, num8, stockDelta, requestSpace);
        }
    }
}
