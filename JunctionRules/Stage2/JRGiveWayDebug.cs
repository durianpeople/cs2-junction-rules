using System.Threading;
using Game.Net;
using JunctionRules.Core;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace JunctionRules.Stage2
{
    /// <summary>
    /// JR-T-091 (1.14.3, JR-T-090 diagnostics; dev-only, default OFF), job side of the give-way debug ring (layout and the
    /// main-thread side: Core/GiveWayDebug.cs). Only the car why slowed tracks, and only while the ring is switched on,
    /// gets a record pointer (S2-21); every other car (and every car while off) has m_Dbg == null and the hooks below are
    /// one pointer test. Recording only: nothing here changes a speed, blocker, lane or priority. Burst-safe (value types,
    /// a pointer store; single writer: the tracked car's worker).
    /// </summary>
    public static class JRGiveWayDebug
    {
        /// <summary>The ring through its pointer: plain writes, the seqlock words and the head with Interlocked (a full barrier).</summary>
        internal unsafe struct PtrStore : IGwRingStore
        {
            public long* p;
            public long Read(int i) => p[i];
            public void Write(int i, long v) => p[i] = v;
            public void WriteOrdered(int i, long v) => Interlocked.Exchange(ref p[i], v);
        }

        /// <summary>True when the ring is a real ring (the placeholder while never switched on has length 1).</summary>
        public static bool Usable(NativeArray<long> ring) => ring.IsCreated && ring.Length >= GwDebugLayout.RingLength;

        /// <summary>S2-21: starts the tracked car's record of this update and hands its pointer to the car's iterator.</summary>
        public static unsafe void Begin(NativeArray<long> ring, uint frame, Entity car, ref JRWholeJunction jr)
        {
            if (!Usable(ring)) return;
            PtrStore s = default;
            s.p = (long*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(ring);
            int b = GwDebugWriter.Begin(ref s, frame, JRWhy.Key(car));
            jr.DbgStart(s.p, b);
        }

        /// <summary>S2-59: ends the tracked car's record with why slowed's resolved rule and limit (after JRWhy.Write).</summary>
        public static unsafe void Finish(NativeArray<long> ring, NativeArray<WhyTrack> scratch, float finalLimit, float speed)
        {
            if (!Usable(ring) || !scratch.IsCreated || scratch.Length < 1) return;
            PtrStore s = default;
            s.p = (long*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(ring);
            ref WhyTrack t = ref JRWhy.Ref(scratch);
            int b = GwDebugLayout.Base(s.Read(0));
            GwDebugWriter.Finish(ref s, b, t.Bound.Rule, finalLimit, speed, t.Bound.Lane, t.Bound.Blocker);
        }
    }

    public partial struct JRWholeJunction
    {
        // JR-T-091: the tracked car's record in the debug ring (null = off: every hook below returns at once)
        private unsafe long* m_Dbg;
        private int m_DbgBase;
        private int m_DbgOv, m_DbgVeh;
        private byte m_DbgSight;

        /// <summary>JR-T-091: this car records its give-way decisions this update (tracked car, ring on).</summary>
        public unsafe bool DbgOn => m_Dbg != null;

        internal unsafe void DbgStart(long* ring, int b)
        {
            m_Dbg = ring;
            m_DbgBase = b;
            m_DbgOv = -1;
            m_DbgVeh = -1;
        }

        private unsafe JRGiveWayDebug.PtrStore DbgStore()
        {
            JRGiveWayDebug.PtrStore s = default;
            s.p = m_Dbg;
            return s;
        }

        /// <summary>S2-04: a lane whose overlaps the car checks: its LaneSignal (none = -1) and the yield override it gives.</summary>
        public unsafe void DbgLane(Entity lane, ref ComponentLookup<LaneSignal> signals, int yieldOverride, bool requestSpace)
        {
            if (m_Dbg == null) return;
            bool has = signals.TryGetComponent(lane, out LaneSignal ls);
            JRGiveWayDebug.PtrStore s = DbgStore();
            GwDebugWriter.Lane(ref s, m_DbgBase, JRWhy.Key(lane), has ? (int)ls.m_Signal : -1, has ? (int)ls.m_Flags : 0, yieldOverride, requestSpace);
        }

        /// <summary>S2-13: an overlap that reached the priority test (after the turn-across rule).</summary>
        public unsafe void DbgOverlap(Entity lane, Entity other, ref ComponentLookup<LaneSignal> signals, int num8, int num9, int priorityDelta, int ownPriority, bool inScope)
        {
            if (m_Dbg == null) return;
            bool has = signals.TryGetComponent(other, out LaneSignal ls);
            JRGiveWayDebug.PtrStore s = DbgStore();
            m_DbgOv = GwDebugWriter.Overlap(ref s, m_DbgBase, JRWhy.Key(lane), JRWhy.Key(other), has ? (int)ls.m_Signal : -1, num8, num9, priorityDelta, ownPriority, inScope, (int)m_OvPhase);
        }

        /// <summary>S2-12: the conflicting lane's reservation at the stock test and the final own priority (after the zipper).</summary>
        public unsafe void DbgReservation(int ownPriority, bool hasReservation, int reservationPriority)
        {
            if (m_Dbg == null) return;
            JRGiveWayDebug.PtrStore s = DbgStore();
            GwDebugWriter.Reservation(ref s, m_DbgBase, m_DbgOv, ownPriority, hasReservation ? reservationPriority : -1);
        }

        /// <summary>S2-06 / S2-07 / S2-12 / S2-56: the branch of the overlap's test that bound and its limit.</summary>
        public unsafe void DbgBranch(GwBranch branch, float limit)
        {
            if (m_Dbg == null) return;
            JRGiveWayDebug.PtrStore s = DbgStore();
            GwDebugWriter.Branch(ref s, m_DbgBase, m_DbgOv, branch, limit);
        }

        /// <summary>FeedingLaneYield: its outcome for the current overlap; returns <paramref name="value"/> (wraps the returns).</summary>
        private unsafe float DbgFeed(GwFeed feed, float value)
        {
            if (m_Dbg == null) return value;
            JRGiveWayDebug.PtrStore s = DbgStore();
            GwDebugWriter.Feed(ref s, m_DbgBase, m_DbgOv, feed);
            return value;
        }

        /// <summary>S2-10: a vehicle on a conflicting lane: the sight filter's verdict (when asked) and the stock window test.</summary>
        public unsafe void DbgVehicle(Entity lane, Entity vehicle, bool asked, bool seen, bool projected, bool clear, float gap)
        {
            if (m_Dbg == null) return;
            GwSight sight = asked ? (GwSight)m_DbgSight : GwSight.NotAsked;
            GwOutcome outcome = !seen ? GwOutcome.SkippedUnseen : clear ? GwOutcome.Clear : GwOutcome.Read;
            JRGiveWayDebug.PtrStore s = DbgStore();
            m_DbgVeh = GwDebugWriter.Vehicle(ref s, m_DbgBase, JRWhy.Key(vehicle), JRWhy.Key(lane), GwSource.Conflict, sight, outcome, projected, gap);
        }

        /// <summary>S2-11b: the vehicle just read lowered the car's limit.</summary>
        public unsafe void DbgVehicleLimited()
        {
            if (m_Dbg == null) return;
            JRGiveWayDebug.PtrStore s = DbgStore();
            GwDebugWriter.VehicleOutcome(ref s, m_DbgBase, m_DbgVeh, GwOutcome.Limited);
        }

        /// <summary>FeedingLaneYield: a feeding car the projection asked the sight filter about (held, or skipped unseen).</summary>
        private unsafe void DbgFeedVehicle(Entity lane, Entity vehicle, bool seen, float gap)
        {
            if (m_Dbg == null) return;
            JRGiveWayDebug.PtrStore s = DbgStore();
            GwDebugWriter.Vehicle(ref s, m_DbgBase, JRWhy.Key(vehicle), JRWhy.Key(lane), GwSource.Feeding, (GwSight)m_DbgSight, seen ? GwOutcome.FeedHeld : GwOutcome.SkippedUnseen, true, gap);
        }

        /// <summary>GiveWaySees: why it read or skipped the target (only while recording; counters diffed around the read).</summary>
        private unsafe void DbgSightNote(GwSight sight)
        {
            if (m_Dbg != null) m_DbgSight = (byte)sight;
        }
    }
}
