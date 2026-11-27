namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-057 (1.6.7, owner ruling 26 Nov 2026: "benefit of the doubt until there is evidence the exit is blocked; none
    /// after"): the box look-past's memory of EVIDENCE. Evidence = a vehicle the deciding driver SEES standing (<see
    /// cref="StopPoint.Stands"/>: at or below the walking pace, or the 0.4.10 standing-queue block) inside the box, or past it
    /// inside the room the deciding car needs (its free-now room, as HasRoomPast measures it, is short of what the car needs).
    /// Once seen, that vehicle is PROVED BLOCKED for this box: while it is still in the box or in that room, the car counts it
    /// where it is NOW (no carry-on / stop-point credit), and the vehicles packed behind it with it (<see cref="RoomScan"/>:
    /// they are read before it and the proved vehicle, standing now, ends the room). It is an ordinary seen vehicle again
    /// (1.6.6) once it has left the box and the room, after <see cref="ExpirySeconds"/> without being read in the box / room,
    /// or when it is gone (despawned).
    ///
    /// Who remembers: the DECIDING vehicle (the viewer), one record per (viewer, box). "Seen" is the viewer's own sight
    /// (radius, view blockers, large-viewer addendum), so a record set by the standing vehicle itself would let a follower act
    /// on evidence it never saw (JR-T-054). Each record is written and read only by its viewer's own car update (the game updates
    /// a car once per step, on one thread), so the payload has a single writer; the slot itself is claimed / freed with an atomic
    /// compare-exchange of one 64-bit word that also holds the record's frame (others take a slot only when it is empty or
    /// stale, never a fresh one). Bounded: a fixed table (<see cref="Words"/> longs per record), bounded probing
    /// (<see cref="Probes"/>); a full probe range stores nothing (that viewer simply keeps the benefit of the doubt: 1.6.6).
    /// Pure, no allocation, Burst-safe (generic struct over <see cref="IAtomicWords"/>; the job wraps a persistent
    /// NativeArray&lt;long&gt;, the tests a long[]).
    /// </summary>
    public static class ProvedBlocked
    {
        /// <summary>Longs per record: [0] viewer key (index + 1) &lt;&lt; 32 | frame, [1] proved vehicle index &lt;&lt; 32 | version, [2] box key, [3] viewer version.</summary>
        public const int Words = 4;

        /// <summary>Records probed from a viewer's home slot.</summary>
        public const int Probes = 8;

        /// <summary>
        /// Records in the job's table (16384 x 32 B = 512 KiB). A record lives while its viewer waits at one box with evidence (plus
        /// <see cref="ExpirySeconds"/>): a few thousand at most in a large city.
        /// </summary>
        public const int Records = 16384;

        /// <summary>
        /// A record not refreshed for this long is gone (s, game time). It is refreshed every update in which the viewer reads the
        /// proved vehicle in the box / its room (or sees a vehicle standing there), so the expiry only ends a record whose vehicle
        /// the viewer no longer reads (hidden, beyond sight, path changed, the viewer went elsewhere). 10 s: about three times what
        /// a car needs to pull away from standing and clear a car length past the exit; longer would keep stale records of a box
        /// the viewer has long passed (it never asks there again).
        /// </summary>
        public const float ExpirySeconds = 10f;

        /// <summary>The expiry in simulation frames (the game runs 60 frames per game second; a car is updated every 16 frames).</summary>
        public const uint ExpiryFrames = (uint)(ExpirySeconds * 60f);

        /// <summary>RoomScan.ProvedOutcome: nothing to change (the proved vehicle was not read; the record just ages).</summary>
        public const byte Keep = 0;
        /// <summary>RoomScan.ProvedOutcome: remember (or refresh) RoomScan.EvidenceIndex / EvidenceVersion for this box.</summary>
        public const byte Set = 1;
        /// <summary>RoomScan.ProvedOutcome: the proved vehicle was read clear of the box and the room: forget it.</summary>
        public const byte Clear = 2;

        /// <summary>The key of a box for the table: the room test's lane and the box's node (Entity.Null = 0 for a band).</summary>
        public static long BoxKey(int laneIndex, int nodeIndex) => ((long)laneIndex << 32) | (uint)nodeIndex;

        private static int Home(int key, int records) => (int)(((uint)key * 2654435761u) % (uint)records);

        private static bool Fresh(long w0, uint now, uint expiry) => w0 != 0L && now - (uint)w0 <= expiry;

        /// <summary>
        /// The proved vehicle the viewer (<paramref name="self"/> / <paramref name="selfVersion"/>) remembers for box
        /// <paramref name="box"/> at frame <paramref name="now"/> (a record not older than <paramref name="expiry"/> frames).
        /// </summary>
        public static bool Find<T>(ref T t, int self, int selfVersion, long box, uint now, uint expiry, out int index, out int version) where T : struct, IAtomicWords
        {
            index = 0; version = 0;
            int slot = FindSlot(ref t, self, selfVersion, box, now, expiry, out _);
            if (slot < 0) return false;
            long w1 = t.Read(slot * Words + 1);
            index = (int)(w1 >> 32); version = (int)(uint)w1;
            return true;
        }

        private static int FindSlot<T>(ref T t, int self, int selfVersion, long box, uint now, uint expiry, out long w0) where T : struct, IAtomicWords
        {
            w0 = 0L;
            int records = t.Length / Words;
            if (records <= 0) return -1;
            int key = self + 1;
            int home = Home(key, records);
            int probes = Probes < records ? Probes : records;
            for (int i = 0; i < probes; i++)
            {
                int slot = (home + i) % records;
                long v = t.Read(slot * Words);
                if ((int)(v >> 32) != key || !Fresh(v, now, expiry)) continue;
                if (t.Read(slot * Words + 2) != box || t.Read(slot * Words + 3) != selfVersion) continue;
                w0 = v;
                return slot;
            }
            return -1;
        }

        /// <summary>
        /// Remembers (or refreshes) <paramref name="index"/> / <paramref name="version"/> as the viewer's proved vehicle at
        /// <paramref name="box"/>. False = no free slot in the probe range (nothing stored: the viewer keeps 1.6.6).
        /// </summary>
        public static bool Put<T>(ref T t, int self, int selfVersion, long box, int index, int version, uint now, uint expiry) where T : struct, IAtomicWords
            => Put(ref t, self, selfVersion, box, index, version, now, expiry, now);

        /// <summary>
        /// JR-T-063f (review 3 of JR-T-063): as <see cref="Put"/> for a record that lives only <paramref name="life"/> frames
        /// (&lt;= <see cref="ExpiryFrames"/>), for every reader: its frame is stamped <see cref="ExpiryFrames"/> - life frames
        /// in the past, so a reader with the table's expiry (every JR-T-057 lookup and slot claim, and the short record's own
        /// <see cref="Find"/> with <see cref="ExpiryFrames"/>) sees it fresh for <paramref name="life"/> frames and free after.
        /// The box anticipation's hysteresis and carry-on notes use it, so they never hold a slot a proved-blocked record could
        /// use for longer than their own life. False = no free slot in the probe range (nothing stored).
        /// </summary>
        public static bool PutFor<T>(ref T t, int self, int selfVersion, long box, int index, int version, uint now, uint life) where T : struct, IAtomicWords
        {
            uint back = life < ExpiryFrames ? ExpiryFrames - life : 0u;
            return Put(ref t, self, selfVersion, box, index, version, now - back, ExpiryFrames, now);
        }

        /// <summary><see cref="Put"/> with the record stamped <paramref name="stamp"/>; fresh / stale judged at <paramref name="now"/>.</summary>
        private static bool Put<T>(ref T t, int self, int selfVersion, long box, int index, int version, uint stamp, uint expiry, uint now) where T : struct, IAtomicWords
        {
            int records = t.Length / Words;
            if (records <= 0) return false;
            int key = self + 1;
            long mine = ((long)key << 32) | stamp;
            int slot = FindSlot(ref t, self, selfVersion, box, now, expiry, out long old);
            // refresh: the record is fresh, so nobody else may take it; the compare-exchange keeps that honest
            if (slot >= 0 && t.CompareExchange(slot * Words, mine, old))
            {
                t.Write(slot * Words + 1, ((long)index << 32) | (uint)version);
                return true;
            }
            int home = Home(key, records);
            int probes = Probes < records ? Probes : records;
            for (int i = 0; i < probes; i++)
            {
                int s = (home + i) % records;
                long v = t.Read(s * Words);
                if (Fresh(v, now, expiry)) continue;   // a live record (any viewer's): never taken
                if (!t.CompareExchange(s * Words, mine, v)) continue;   // another viewer took it first
                t.Write(s * Words + 1, ((long)index << 32) | (uint)version);
                t.Write(s * Words + 2, box);
                t.Write(s * Words + 3, selfVersion);
                return true;
            }
            return false;
        }

        /// <summary>Forgets the viewer's record for <paramref name="box"/> (the slot becomes free).</summary>
        public static void Remove<T>(ref T t, int self, int selfVersion, long box, uint now, uint expiry) where T : struct, IAtomicWords
        {
            int slot = FindSlot(ref t, self, selfVersion, box, now, expiry, out long old);
            if (slot >= 0) t.CompareExchange(slot * Words, 0L, old);
        }

        /// <summary>
        /// The offline sims' per-viewer memory (one box at a time: a sim vehicle asks only for the next box ahead) as the table
        /// keeps it: the record after a scan. <paramref name="age"/> = seconds since the record was last set (NaN = none).
        /// Returns whether a record is kept; <paramref name="id"/> = the proved vehicle.
        /// </summary>
        public static bool Next(byte outcome, int evidence, ref int id, bool sameBox, float age)
        {
            if (!sameBox || float.IsNaN(age) || age > ExpirySeconds) id = 0;
            if (outcome == Set) { id = evidence; return true; }
            if (outcome == Clear) { id = 0; return false; }
            return id != 0;
        }
    }

    /// <summary>JR-T-057: a word table for <see cref="ProvedBlocked"/> (the job: a persistent NativeArray&lt;long&gt; with Interlocked; tests: a long[]).</summary>
    public interface IAtomicWords
    {
        int Length { get; }
        long Read(int i);
        /// <summary>Sets word i to value if it holds comparand; true on success.</summary>
        bool CompareExchange(int i, long value, long comparand);
        /// <summary>Writes word i (the record's own payload: single writer).</summary>
        void Write(int i, long value);
    }
}
