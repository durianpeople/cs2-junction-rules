namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-087 (1.13.0, owner fix request 30 Nov 2026: "JR-T-087 adds the entry hold on roundabout entries"): the pure part
    /// of the roundabout entry rule. An entrant on a roundabout ENTRY node lane (the node lane that starts on the incoming
    /// edge; ring and exit pieces start on the node itself) makes one decision at its waiting spot (the first ring merge
    /// ahead, before it commits):
    /// (B) it gives way to ring cars approaching the merge (the whole-junction gap; replaces the stock ease-off), and
    /// (A) it does not pass the spot unless the ring lane piece just past its merge has room for its whole length
    /// (the yellow box room test; never a look round the ring).
    /// A car that has waited <see cref="MaxWaitSeconds"/> in a row at one entry is released (stock behaviour) so the rule can
    /// never make its own lock. Option C (ring priority change) is NOT part of this rule. Pure arithmetic: Burst-safe.
    /// </summary>
    public static class RoundaboutEntry
    {
        /// <summary>Safety release: after this many seconds of continuous waiting at one entry the car is let go (stock).</summary>
        public const float MaxWaitSeconds = 60f;
        /// <summary><see cref="MaxWaitSeconds"/> in simulation frames (60 per second).</summary>
        public const uint MaxWaitFrames = (uint)(MaxWaitSeconds * 60f);
        /// <summary>The key bit that keeps the entry clocks apart from the box records in the proved-blocked table.</summary>
        public const long KeyBit = 1L << 62;

        public enum Decision : byte
        {
            /// <summary>A gap in the ring and room past the merge: the car may pass its spot.</summary>
            Go = 0,
            /// <summary>A ring car is approaching the merge: give way (jr_rb_entry_giveway).</summary>
            WaitGap = 1,
            /// <summary>No room on the ring piece past the merge for the whole car (jr_rb_entry_room).</summary>
            WaitRoom = 2,
        }

        /// <summary>The decision at the waiting spot: the give-way first (a busy ring is the plainer reason), then the room.</summary>
        public static Decision Decide(bool ringBusy, bool roomPastMerge)
            => ringBusy ? Decision.WaitGap : roomPastMerge ? Decision.Go : Decision.WaitRoom;

        /// <summary>
        /// A roundabout entry lane: a node lane flagged roundabout (and not approach: approach lanes are the edge lanes
        /// before the node) that does not start on the roundabout node (it starts on the incoming edge).
        /// </summary>
        public static bool IsEntryLane(bool roundabout, bool approach, bool nodeLane, bool startsOnNode)
            => roundabout && !approach && nodeLane && !startsOnNode;

        /// <summary>The proved-blocked table key of one car's clock at one entry lane of one roundabout node.</summary>
        public static long Key(int laneIndex, int nodeIndex) => ProvedBlocked.BoxKey(laneIndex, nodeIndex) | KeyBit;

        /// <summary>
        /// The safety release clock, in the proved-blocked table (record index = the frame waiting started, version 1 =
        /// released). <paramref name="waiting"/> = the rule would hold the car this step. Returns true when the car is
        /// released (the rule must not hold it). A record lives <see cref="ProvedBlocked.ExpiryFrames"/> (10 s) after its
        /// last refresh, so a brief go between two waits keeps the clock, and a released car stays released while it
        /// drives through. Without a free slot the clock cannot run, so the car is released (never a lock).
        /// </summary>
        public static bool Clock<T>(ref T t, int self, int selfVersion, long key, uint now, bool waiting) where T : struct, IAtomicWords
        {
            uint expiry = ProvedBlocked.ExpiryFrames;
            bool has = ProvedBlocked.Find(ref t, self, selfVersion, key, now, expiry, out int start, out int released);
            if (has && released != 0)
            {
                ProvedBlocked.Put(ref t, self, selfVersion, key, start, 1, now, expiry);
                return true;
            }
            if (!waiting) return false;
            if (!has)
                return !ProvedBlocked.Put(ref t, self, selfVersion, key, (int)now, 0, now, expiry);
            if (now - (uint)start >= MaxWaitFrames)
            {
                ProvedBlocked.Put(ref t, self, selfVersion, key, start, 1, now, expiry);
                return true;
            }
            return !ProvedBlocked.Put(ref t, self, selfVersion, key, start, 0, now, expiry);
        }

        /// <summary>Seconds the car has waited at the entry (NaN = no clock running), for the readout.</summary>
        public static float Waited<T>(ref T t, int self, int selfVersion, long key, uint now) where T : struct, IAtomicWords
        {
            if (!ProvedBlocked.Find(ref t, self, selfVersion, key, now, ProvedBlocked.ExpiryFrames, out int start, out _)) return float.NaN;
            return (now - (uint)start) / 60f;
        }
    }
}
