using System.Runtime.CompilerServices;

namespace JunctionRules.Core
{
    /// <summary>1.0.1: has the car's front passed a point (driving coordinates)? Job: StretchState.FrontPast arithmetic.</summary>
    public interface IFrontPast
    {
        bool Past(float u);
    }

    /// <summary>
    /// 0.4.1 (JR-T-009): the overlaps of one car lane as path elements for the zebra sections, in driving coordinates
    /// (0 = where the car enters the lane). The job side wraps the game's LaneOverlap buffer (Stage2/JRWholeJunction.cs),
    /// the tests an array. Burst: generic constraint only.
    /// </summary>
    public interface IPathElements
    {
        int Count { get; }

        /// <summary>Element i: its <see cref="ZebraSections"/> kind bits (0 = not an element) and its range.</summary>
        void Get(int i, out int kind, out float start, out float end);
    }

    /// <summary>
    /// 0.4.1 (JR-T-009, owner rule 16 Nov 2026, "a car never stops ON a zebra"): zebras split a car's path through a node
    /// (a junction, or a mid-block crossing, which the game also builds as a node: Game.Net.LaneSystem
    /// CreateNodePedestrianLanes) into sections. A car enters a zebra only when the zebra is clear of people (the game's
    /// own pedestrian check, 0.3.2 never push), every vehicle conflict point from that zebra up to the next zebra or the
    /// end of the lane is clear (with the Whole junction rule: the section decision, taken before the zebra) and there is
    /// room for its whole length past the section (<see cref="RoomScan"/>). Vehicle points before the first zebra form
    /// section 0, decided at the entry spot W as before.
    ///
    /// Waiting spots: the start of each section (W, or a zebra's start). Owner rule (detail 2 + the ZCZ case, binding):
    /// a waiting spot is not a waiting spot if the whole vehicle (trailers included) does not fit there clear of
    /// everything behind it that it must not stand on: the zebras, and (Whole junction) the vehicle points. Such a zebra
    /// is merged into the section before it, chaining (Z C Z C Z with short gaps becomes one decision). The fit uses the
    /// game's stop point (the front a margin before the zebra), the same formula as 0.3.3 (Core/CrossingPoint.Fits).
    ///
    /// Pure arithmetic on plain values (Burst-compatible, no allocation).
    /// </summary>
    public static class ZebraSections
    {
        /// <summary>A vehicle point that places the entry spot W (WholePathRule.DefinesWaitingSpot: live road / track lane).</summary>
        public const int SpotPoint = 1;
        /// <summary>A vehicle point a waiting car must not stand on (Core/CrossingPoint.IsClearancePoint: red-held lanes too, end merges not).</summary>
        public const int Clearance = 2;
        /// <summary>A zebra: a crosswalk (PedestrianLaneFlags.Crosswalk) that is not Unsafe (a removed zebra leaves an Unsafe lane).</summary>
        public const int Zebra = 4;

        /// <summary>
        /// 1.0.1 (owner 19 Nov 2026): a signalised zebra whose people do not have green (light red or ending). It is road for
        /// the sections: no waiting spot before it, a car may stand on it while it gives way (e.g. a turner waiting for
        /// oncoming traffic). The room past still counts: the car does not move onto it while its exit is blocked
        /// (<see cref="SoftHoldSpot"/>). Build ignores this bit.
        /// </summary>
        public const int SoftZebra = 8;

        /// <summary>Most zebras one lane is read for (more are ignored: stock behaviour for them).</summary>
        public const int MaxZebras = 8;

        /// <summary>Game.Net.PedestrianLaneFlags values (mirrored; checked by a test against the decompile).</summary>
        public const int PedestrianUnsafe = 1;
        public const int PedestrianCrosswalk = 2;

        /// <summary>The pedestrian lane is a zebra (crosswalk, not the Unsafe lane a removed zebra leaves).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsZebra(int pedestrianLaneFlags) =>
            (pedestrianLaneFlags & PedestrianCrosswalk) != 0 && (pedestrianLaneFlags & PedestrianUnsafe) == 0;

        /// <summary>1.0.1: the zebra kind of a pedestrian lane: <see cref="Zebra"/>, <see cref="SoftZebra"/> (signalised, people
        /// not on green: LaneSignalType Stop / SafeStop) or 0. Unsignalised zebras are always <see cref="Zebra"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ZebraKind(int pedestrianLaneFlags, bool hasSignal, int signal) =>
            !IsZebra(pedestrianLaneFlags) ? 0 : hasSignal && (signal == WholePathRule.SignalStop || signal == WholePathRule.SignalSafeStop) ? SoftZebra : Zebra;

        /// <summary>
        /// JR-T-021C (G17): does the soft-zebra hold bind over the zebra-section hold (BeginZebras returns their minimum)? Only
        /// then is its blocker the hook's blocker; on a tie the section hold names it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool SoftHoldBinds(float sectionHold, float softHold) => softHold < sectionHold;

        /// <summary>
        /// 1.0.1: the room-past hold for soft zebras. The first soft zebra the car's front has not reached
        /// (<paramref name="frontPast"/>(start) false), returned as its start; <paramref name="roomFrom"/> = the end of
        /// everything on the lane (every zebra and vehicle point): the car must fit past all of it before it moves onto the
        /// zebra. False when there is no such zebra.
        /// </summary>
        public static bool SoftHoldSpot<T, F>(ref T list, ref F frontPast, out float zebraStart, out float roomFrom)
            where T : struct, IPathElements where F : struct, IFrontPast
        {
            zebraStart = 2f;
            roomFrom = 0f;
            for (int i = 0; i < list.Count; i++)
            {
                list.Get(i, out int kind, out float s, out float e);
                if (kind == 0) continue;
                if (e > roomFrom) roomFrom = e;
                if ((kind & SoftZebra) != 0 && s < zebraStart && !frontPast.Past(s)) zebraStart = s;
            }
            return zebraStart < 2f;
        }

        /// <summary>
        /// The sections of one lane. sections = the Whole junction rule is on (vehicle points split and fill sections);
        /// off (stock gap rule) only zebras count. atLine = the "wait at the stop line" variant (spot 0 at the lane start).
        /// laneLength / margin (the game's stop margin) / vehicleLength (whole vehicle) for the fit. Returns false when the
        /// lane has no zebra (nothing changes then).
        /// </summary>
        public static bool Build<T>(ref T list, bool sections, bool atLine, float laneLength, float margin, float vehicleLength, out ZebraLayout layout)
            where T : struct, IPathElements => Build(ref list, sections, atLine, laneLength, margin, vehicleLength, -1f, out layout);

        /// <summary>
        /// 0.4.2 (owner refinement of the 0.4.1 sections, 16 Nov 2026): as above; with <paramref name="sections"/> and
        /// <paramref name="gapMargin"/> &gt;= 0 (the room margin) a zebra followed by a gap O big enough for the whole
        /// vehicle plus the stop margin plus <paramref name="gapMargin"/> before the first vehicle point C after it (Z O C C)
        /// gets a waiting spot at O (the start of that C, a section without a zebra): the car crosses Z when Z is clear of
        /// people and O is free (room past Z), waits at O, and the Cs are decided at O (the normal whole-junction decision).
        /// A section therefore ends at the next WAITING SPOT (a point where the whole vehicle stands clear of every zebra
        /// behind it), which is not always the next zebra. No such gap (Z C C): the 0.4.1 layout. Only right after a zebra:
        /// 0.2.3 has no other mid-junction waiting spots. <paramref name="gapMargin"/> &lt; 0 = off (the 0.4.1 layout).
        /// </summary>
        public static bool Build<T>(ref T list, bool sections, bool atLine, float laneLength, float margin, float vehicleLength, float gapMargin, out ZebraLayout layout)
            where T : struct, IPathElements
        {
            layout = default;
            // Zebras in driving order (insertion sort into the fixed list).
            ZebraList z = default;
            float firstPoint = 2f;
            for (int i = 0; i < list.Count; i++)
            {
                list.Get(i, out int kind, out float s, out float e);
                if ((kind & Zebra) != 0) z.Insert(s, e);
                else if (sections && (kind & SpotPoint) != 0 && s < firstPoint) firstPoint = s;
            }
            if (z.Count == 0) return false;
            WaitingSpots spots = default;
            if (sections && firstPoint < z.Start(0) - WholePathRule.SpotEpsilon) spots.Add(firstPoint);
            for (int j = 0; j < z.Count; j++)
            {
                float zs = z.Start(j);
                if (spots.Count == 0)
                {
                    spots.Add(zs);
                    layout.SetZebra(0, zs);
                }
                else
                {
                    float prev = PreviousEnd(ref list, sections, zs);
                    if (CrossingPoint.Fits(laneLength, zs, prev, margin, vehicleLength) && spots.Add(zs))
                    {
                        layout.SetZebra(spots.Count - 1, zs);
                    }
                    else
                    {
                        // Detail 2 / ZCZ: no room to wait before this zebra clear of what lies behind: one decision with the section before.
                        layout.SetZebra(spots.Count - 1, zs);
                        layout.Merged++;
                    }
                }
                // 0.4.2 Z O C: a waiting gap after this zebra, before the next zebra.
                if (sections && gapMargin >= 0f)
                {
                    float o = NextPointAfter(ref list, zs);
                    float nextZebra = j + 1 < z.Count ? z.Start(j + 1) : 2f;
                    if (o < 1f && o < nextZebra - WholePathRule.SpotEpsilon && o > spots[spots.Count - 1] + WholePathRule.SpotEpsilon
                        && CrossingPoint.Fits(laneLength, o, PreviousEnd(ref list, true, o), margin + gapMargin, vehicleLength) && spots.Add(o))
                    {
                        layout.Gaps++;
                    }
                }
            }
            // The stop-line variant (the general "wait at the stop line" setting; 1.5.0: no longer forced for boxed lanes).
            if (atLine) spots[0] = 0f;
            // Section ends: the end of the last element (zebra, or with sections a vehicle point) of each section.
            for (int k = 0; k < spots.Count; k++) layout.SetEnd(k, spots[k]);
            for (int i = 0; i < list.Count; i++)
            {
                list.Get(i, out int kind, out float s, out float e);
                bool counts = (kind & Zebra) != 0 || (sections && (kind & (Clearance | SpotPoint)) != 0);
                if (!counts) continue;
                int k = spots.StretchOf(s);
                if (e > layout.SectionEnd(k)) layout.SetEnd(k, e);
            }
            layout.Spots = spots;
            layout.LastEnd = layout.SectionEnd(spots.Count - 1);
            return true;
        }

        /// <summary>0.4.2: start of the first vehicle point (not a zebra) that starts after <paramref name="u"/>; 2 = none.</summary>
        public static float NextPointAfter<T>(ref T list, float u) where T : struct, IPathElements
        {
            float next = 2f;
            for (int i = 0; i < list.Count; i++)
            {
                list.Get(i, out int kind, out float s, out _);
                if ((kind & SpotPoint) != 0 && (kind & Zebra) == 0 && s > u + WholePathRule.SpotEpsilon && s < next) next = s;
            }
            return next;
        }

        /// <summary>
        /// End of everything a car waiting before a zebra at <paramref name="zebraStart"/> must be clear of: every zebra and
        /// (sections) every vehicle clearance point that starts before it; 0 (the lane start) when there is none.
        /// </summary>
        public static float PreviousEnd<T>(ref T list, bool sections, float zebraStart) where T : struct, IPathElements
        {
            float prev = 0f;
            for (int i = 0; i < list.Count; i++)
            {
                list.Get(i, out int kind, out float s, out float e);
                bool counts = (kind & Zebra) != 0 || (sections && (kind & Clearance) != 0);
                if (counts && s < zebraStart - WholePathRule.SpotEpsilon && e > prev) prev = e;
            }
            return prev;
        }

        /// <summary>
        /// The room-past check is due for section <paramref name="next"/> (the next spot ahead of the car): the section
        /// holds a zebra and the car can still stop at its spot (the game's can-stop test). Room is measured from the
        /// section's end (<see cref="ZebraLayout.SectionEnd"/>): the car must fit past everything of the section.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool RoomCheckDue(in ZebraLayout layout, int next, bool canStopBefore) =>
            next >= 0 && next < layout.Spots.Count && layout.HasZebra(next) && canStopBefore;

        /// <summary>
        /// 0.4.1 (JR-T-009-r, review finding 1): the decision for a zebra section is taken at the last point where the car
        /// can still stop before it. The car is before spot <paramref name="next"/> (and can stop there). When it could
        /// not stop in normal braking between that spot and the following zebra spot (the game's braking distance at its
        /// current speed, <see cref="StretchState.Braking"/>, longer than the distance between the two spots: passing the
        /// first spot, the car's can-stop test for the zebra fails), the zebra section is merged into the section of
        /// <paramref name="next"/> for this car-step: people on that zebra, its vehicle points and the room past it hold the
        /// car at <paramref name="next"/>, exactly as the "does not fit" merge. Chains (the distance is taken from the
        /// merged zebra's own spot to the one after it). Returns how many sections were merged.
        /// </summary>
        public static int MergeUnstoppable(ref ZebraLayout layout, int next, float braking, float laneLength)
        {
            if (next < 0 || next >= layout.Spots.Count) return 0;
            int merged = 0;
            float prev = layout.Spots[next];
            // 0.4.2: every following spot, not only zebra ones (a Z O gap spot or the box turn spot the car cannot stop at
            // any more is decided at the earlier spot too). 0.4.1 layouts had no other spots after the first.
            while (next + 1 < layout.Spots.Count)
            {
                float s = layout.Spots[next + 1];
                if (!(braking > laneLength * (s - prev))) break;
                prev = s;
                layout.MergeIntoPrevious(next + 1);
                merged++;
            }
            layout.EarlyMerged += merged;
            return merged;
        }

        /// <summary>
        /// 0.4.1 (JR-T-009-r): the section whose room past it is checked this car-step, or -1. It is the first zebra
        /// section at or after the car's next spot (the car's own section when that holds a zebra, else the one after it,
        /// e.g. CCCZ before W), when the car can still stop before that section's spot; the hold is at that spot. Checking
        /// the zebra section already before W keeps the car's speed such that it can still stop before the zebra while
        /// there is no room past it (it never passes W too fast to stop for the zebra on a full exit).
        /// </summary>
        public static int RoomSection(in ZebraLayout layout, in StretchState stretch)
        {
            int k = stretch.Next;
            if (k < 0 || k >= layout.Spots.Count) return -1;
            int j = layout.HasZebra(k) ? k : k + 1;
            if (!RoomCheckDue(layout, j, true)) return -1;
            return stretch.CanStopBefore(layout.Spots[j]) ? j : -1;
        }

        /// <summary>Fixed list of zebra ranges sorted by start.</summary>
        private struct ZebraList
        {
            private WaitingSpots m_S;
            private WaitingSpots m_E;
            public int Count => m_S.Count;

            public float Start(int i) => m_S[i];

            public void Insert(float s, float e)
            {
                if (m_S.Count >= MaxZebras) return;
                int n = m_S.Count;
                m_S.Add(s);
                m_E.Add(e);
                int i = n;
                while (i > 0 && m_S[i - 1] > s)
                {
                    m_S[i] = m_S[i - 1];
                    m_E[i] = m_E[i - 1];
                    i--;
                }
                m_S[i] = s;
                m_E[i] = e;
            }
        }
    }

    /// <summary>0.4.1: the sections of one lane (ZebraSections.Build). Fixed size, Burst-compatible.</summary>
    public struct ZebraLayout
    {
        /// <summary>The waiting spots (section starts), driving coordinates, nearest first.</summary>
        public WaitingSpots Spots;
        /// <summary>End (driving coordinates) of the last section: its last zebra or vehicle point. The room-past check measures from here.</summary>
        public float LastEnd;
        /// <summary>Zebras merged into the section before them (vehicle does not fit before them).</summary>
        public int Merged;
        /// <summary>0.4.2: Z O waiting gaps (sections without a zebra right after one).</summary>
        public int Gaps;
        /// <summary>0.4.1 (JR-T-009-r): zebra sections merged this car-step because the car cannot stop before them (<see cref="ZebraSections.MergeUnstoppable"/>).</summary>
        public int EarlyMerged;
        /// <summary>Bit k: section k holds a zebra.</summary>
        private int m_ZebraBits;
        /// <summary>First zebra start per section (8 sections; Capacity of WaitingSpots).</summary>
        private WaitingSpots m_FirstZebra;
        /// <summary>End per section (driving coordinates).</summary>
        private WaitingSpots m_End;

        /// <summary>End (driving coordinates) of section k: its last zebra or (sections) vehicle point; 2 when out of range.</summary>
        public readonly float SectionEnd(int section) => section >= 0 && section < m_End.Count ? m_End[section] : 2f;

        public void SetEnd(int section, float end)
        {
            if (section < 0 || section >= WaitingSpots.Capacity) return;
            while (m_End.Count <= section) m_End.Add(0f);
            m_End[section] = end;
        }

        public readonly bool HasZebra(int section) => section >= 0 && section < WaitingSpots.Capacity && (m_ZebraBits & (1 << section)) != 0;

        /// <summary>Start of the first zebra of section k (2 when it has none).</summary>
        public readonly float FirstZebra(int section) => HasZebra(section) ? m_FirstZebra[section] : 2f;

        public void SetZebra(int section, float start)
        {
            if (section < 0 || section >= WaitingSpots.Capacity || HasZebra(section)) return;
            m_ZebraBits |= 1 << section;
            WaitingSpots first = m_FirstZebra;
            first[section] = start;
            m_FirstZebra = first;
        }

        /// <summary>
        /// 0.4.1 (JR-T-009-r): section <paramref name="i"/> joins section i - 1 (its zebra, its end); later sections move
        /// down one place. Spots[i] is no longer a waiting spot.
        /// </summary>
        public void MergeIntoPrevious(int i)
        {
            if (i <= 0 || i >= Spots.Count) return;
            int k = i - 1;
            float end = SectionEnd(i);
            if (end > SectionEnd(k)) SetEnd(k, end);
            if (HasZebra(i)) SetZebra(k, FirstZebra(i));
            int n = Spots.Count;
            WaitingSpots spots = Spots, ends = m_End, first = m_FirstZebra;
            for (int t = i; t < n - 1; t++)
            {
                spots[t] = spots[t + 1];
                ends[t] = ends[t + 1];
                first[t] = first[t + 1];
            }
            spots.Count = n - 1;
            if (ends.Count > n - 1) ends.Count = n - 1;
            m_ZebraBits = (m_ZebraBits & ((1 << i) - 1)) | ((m_ZebraBits >> (i + 1)) << i);
            Spots = spots;
            m_End = ends;
            m_FirstZebra = first;
            LastEnd = SectionEnd(Spots.Count - 1);
        }

        /// <summary>A vehicle point at u (driving coordinates) lies after the first zebra of its section k: a "C after" the zebra.</summary>
        public readonly bool IsAfterZebra(int section, float u) => HasZebra(section) && u > FirstZebra(section) + WholePathRule.SpotEpsilon;
    }

    /// <summary>
    /// 0.4.1 (JR-T-009, owner detail 1): room past the last zebra section in the exit queue. Vehicles ahead on the car's own
    /// path are fed in path order with the distance from the section end to their rear, their length and their credit.
    ///
    /// Definition ("queue moving vs stuck"): room for obstacle i = rear_i + credit_i - (sum over the vehicles before it of
    /// length + <see cref="Spacing"/>), and there is room when every such value is at least the car's whole length
    /// (trailers included) plus the owner's margin. credit_i = the game's own braking distance of that vehicle at its
    /// current speed (VehicleUtils.GetBrakingDistance with the car's safe time step) when it moves forward, else 0. This is
    /// the stock measure of "space" (CarLaneSpeedIterator.CheckSpace / CheckOverlapSpace add exactly that braking
    /// distance for a moving car and count the cars ahead with +1 m each), so a queue that moves lets the next car in
    /// without waiting for a full car-length gap to open (no crawl), while a standing queue holds it. The credit is a
    /// guarantee, not a guess: a vehicle cannot stop sooner than its braking distance, so the room it promises exists
    /// by the time the car has crossed. The +length of the vehicles before i: a moving car close behind a standing
    /// one will queue behind it.
    /// </summary>
    public struct RoomScan
    {
        /// <summary>The game's spacing per queued car in CheckSpace (num4 += length + 1).</summary>
        public const float Spacing = 1f;
        /// <summary>Owner-tunable margin default (setting "Cars never stop on a zebra: room margin (m)").</summary>
        public const float DefaultMargin = 1f;
        public const float MinMargin = 0f;
        public const float MaxMargin = 10f;
        public const float StepMargin = 0.5f;

        public float Needed;
        public bool Blocked;
        public int Obstacles;
        /// <summary>0.4.1 (JR-T-009-r): further zebras (on later node lanes of the path) that extended the room needed.</summary>
        public int Extensions;
        private float m_Occupied;
        /// <summary>Whole length + margin (the room needed past one zebra).</summary>
        private float m_Base;
        /// <summary>Smallest room of the vehicles added so far (an extension re-judges them).</summary>
        private float m_MinRoom;
        /// <summary>0.4.9 (G17): the vehicle that took the room (entity index / version; 0 / 0 = none or unknown, e.g. people on a further zebra).</summary>
        public int BlockerIndex, BlockerVersion;
        private int m_MinIndex, m_MinVersion;

        /// <summary>
        /// 0.4.10 (JR-T-016, G19, owner 17 Nov 2026, UK yellow box: do not enter unless your exit is clear): only room that
        /// is FREE NOW counts: a vehicle ahead that moves gives no braking-distance credit (a creeping stop-and-go queue
        /// can stop again with the car in the box). Set for the yellow box room tests (junction and exit / entrance boxes,
        /// the right-turner's re-check at its turn spot, a vehicle leaving into a box); the zebra rule keeps the credit.
        /// </summary>
        public bool FreeNow;

        /// <summary>
        /// 0.4.10 (G19, probe): with <see cref="FreeNow"/>, the vehicle that blocked had room with its moving credit: the
        /// 0.4.9 rule would have let the car in (counted, to show what the free-now rule costs through traffic).
        /// </summary>
        public bool HeldForMovingQueue;

        /// <summary>
        /// JR-T-022 (owner 19 Nov 2026: "when humans drive over a box, they look over the cars in front of it, and if logically
        /// the human thinks it obviously has space, they don't like to jitter and pause behind the box for the car right in
        /// front to clear it first"), setting "Look past the car in front at a box" (default on), acts only with
        /// <see cref="FreeNow"/>. ONE rule: the car judges the whole stretch ahead (every vehicle the scan reads: before the
        /// line, in the box, past it), not only the room free now. JR-T-027 (1.2.0) / JR-T-040 (1.6.0, owner ruling 22 Nov 2026:
        /// every seen vehicle, any size, is judged alike): JR-T-055 (1.6.5, owner ruling 25 Nov 2026: no speed threshold) every
        /// seen vehicle counts at its predicted stop point (<see cref="StopPoint"/>): standing = where it is; visibly braking (brake
        /// lights) = its own stop distance from its observed deceleration (at most its braking rate); moving and not braking =
        /// carries on and stops only behind the back of a visible standing vehicle / queue or at a red stop line (the scan reads
        /// these where they are; the nearest stop point wins). JR-T-054 (1.6.4, owner ruling 25 Nov 2026: "unseen exit should not count
        /// as a block"): the carry-on credit is full whether or not the road past the vehicle is seen (the JR-T-042 cap is gone). JR-T-029 (1.3.0): the sight is <see cref="SightMetres"/> around the
        /// driver; a vehicle beyond it is not read; when nothing within sight is standing or slow the car goes; when it sees a
        /// standing / stopping vehicle or a red stop line, every vehicle between the box and that blocker is packed nose to tail
        /// behind its stop point, skipping the places nobody may stand in (<see cref="NoStopZone"/>). A vehicle the car follows
        /// through the box (queued ahead of it before / inside the box) is judged by the same rule from its real position
        /// (JR-T-055: no class split; view-blocking decides only what is hidden), and every other block (a red / amber light,
        /// people on a further zebra, a further box) holds as before. The decision runs again at every step while the car can still stop at the line. False = 1.0.1 behaviour bit
        /// for bit (every new path tests this flag first).
        /// JR-T-040 (1.6.0, owner rule B + rulings 3 / 4, 22 Nov 2026): the driver sees what a straight 2D line from its eye
        /// reaches. A vehicle past the box is read only when the segment from the eye (<see cref="SetEye"/>) to its rear crosses
        /// no blocking vehicle's footprint (<see cref="VehicleBox"/>: object bounds at its transform; SizeClass Large, or every
        /// vehicle with <see cref="AllVehiclesBlock"/>; up to <see cref="MaxBlockers"/> footprints, nearest first) and no
        /// building (the caller's test, <see cref="VehicleBox.BuildingHidden"/>). Hidden by anything = NOT READ AT ALL: no
        /// credit, no block, no room taken (counted in <see cref="HiddenByVehicle"/> / <see cref="HiddenByBuilding"/>, the
        /// first vehicle occluder named in <see cref="OccluderIndex"/>). The end of the room relied on needs no sight test
        /// (1.3.0 rule 2 everywhere). Blockers are themselves read when their own line is clear; vehicles queued ahead before /
        /// inside the box are always read (they are the queue the car follows) and block with their footprints. An articulated
        /// vehicle's elements (named by the same controller, JR-T-022c) never hide each other; the eye's own vehicle is never
        /// read. A red stop line is always seen. Driver position unknown: the 1.5.0 path order instead (every vehicle after a
        /// blocking one, queued or past the box, is not read; no view-end test).
        /// </summary>
        public bool LookPast;

        /// <summary>
        /// JR-T-056 (1.6.6, owner ruling 25 Nov 2026; setting "Walking pace"): a seen vehicle at or below this speed (m/s) counts
        /// as standing where it is, braking or not, any class, in the box, queued before / inside it or past it (one rule for
        /// every look-past read; <see cref="StopPoint.Stands"/>). 0 = off (1.6.5). <see cref="Begin"/> sets the default
        /// (<see cref="StopPoint.DefaultWalkingPace"/>); the job sets the setting's value. The speed-only Add / AddQueued calls
        /// apply it here; the job and the sims pass it into <see cref="StopPoint"/> themselves (AddSeen / AddQueuedSeen take the
        /// stop travel).
        /// </summary>
        public float WalkingPace;

        /// <summary>JR-T-040 / JR-T-045 (setting "Driver's sight distance", A1): the sight radius around the driver (m), the module's. Default <see cref="LookPastSightMetres"/>.</summary>
        public float SightMetres { readonly get => Sight.Radius; set => Sight.Radius = value; }

        /// <summary>JR-T-040 / JR-T-045 (setting "What blocks the view", A3): every vehicle blocks the view, not only SizeClass Large (the module's).</summary>
        public bool AllVehiclesBlock { readonly get => Sight.AllBlock; set => Sight.AllBlock = value; }

        /// <summary>JR-T-055 addendum (owner 25 Nov 2026): the deciding vehicle is large: only large vehicles block its view, whatever A3 says (the module's).</summary>
        public bool LargeViewer { readonly get => Sight.LargeViewer; set => Sight.LargeViewer = value; }

        /// <summary>
        /// JR-T-022b (owner sight rule 19 Nov 2026, replaces the 50 m along the path): the driver's line of sight is a RADIUS
        /// (m, straight line, not path length) around the driver: on a turn with a free corner it reaches the part of the
        /// road turned into that lies within it. The look-past accepts room only when the whole room the car needs (past the
        /// vehicles it follows) ends on road seen within this radius (<see cref="SightLeft"/>); beyond it nothing counts for
        /// the look-past, so the car falls back to the free-now rule. The one sight constant. JR-T-029 (1.3.0, owner rule 20 Nov 2026: driving manuals scan one to two city
        /// blocks; a car's motion at town speed is not perceptible beyond about 100 m): 100 m (was 50 m). A vehicle (or a red
        /// stop line) beyond it is not read at all; the room needed may run past it (nothing slow seen = the car goes).
        /// JR-T-088 step 5 (owner, 1 Dec 2026): default 200 m (was 100 m); a saved setting of 100 becomes 200 once
        /// (<see cref="SightSettingsMigration"/>).
        /// </summary>
        public const float LookPastSightMetres = 200f;

        /// <summary>
        /// JR-T-022b: how far past the window start (the box's far end), along the car's path in the scan's coordinates, the
        /// road is seen: where the path first leaves the <see cref="LookPastSightMetres"/> radius around the driver
        /// (<see cref="SightLine.FirstExit"/>), cut further by <see cref="LimitSight"/> (the end of the path read; the next
        /// junction only when the driver's position is unknown, JR-T-022d / JR-T-040: buildings are tested on the straight line
        /// to each vehicle instead: JR-T-045 the sight module, <see cref="SightView.Look{TB,TM}"/>). Set by the caller with the look-past;
        /// float.MaxValue = no cut found yet. JR-T-045: the radius is the module's (<see cref="SightView.Radius"/>, <see cref="SightView.LeavesSight"/>).
        /// </summary>
        public float SightLeft;

        /// <summary>
        /// JR-T-022 (fallback when the driver's position is not known): the sight left past the window start along the path
        /// for a car whose front bumper is <paramref name="frontToWindowStart"/> path metres before it. Never longer than the
        /// radius rule allows (a path is never shorter than the straight line).
        /// </summary>
        public static float SightPast(float frontToWindowStart) => SightPast(frontToWindowStart, LookPastSightMetres);

        /// <summary>JR-T-040 (A1): as above for a sight radius of <paramref name="sightMetres"/>.</summary>
        public static float SightPast(float frontToWindowStart, float sightMetres) => sightMetres - (frontToWindowStart > 0f ? frontToWindowStart : 0f);

        /// <summary>
        /// JR-T-022b: the game's SizeClass of a LARGE vehicle (Game.Vehicles.SizeClass: Small 0, Medium 1, Large 2,
        /// Undefined 3; CarData.m_SizeClass from CarBasePrefab.m_SizeClass): lorries, buses, articulated tractors and their
        /// trailers (the class the game bars with heavy-traffic bans: VehicleUtils.GetIgnoredPathfindRules). Cars are Small,
        /// vans Medium. Such a vehicle blocks the driver's view (tall); smaller ones do not unless <see cref="AllVehiclesBlock"/>.
        /// JR-T-040 (owner ruling 22 Nov 2026): the class decides ONLY who blocks the view; a large vehicle is judged like any car.
        /// </summary>
        public const int LargeSizeClass = 2;

        /// <summary>JR-T-022b: a vehicle of this game SizeClass blocks the view (<see cref="LargeSizeClass"/>).</summary>
        public static bool BlocksView(int sizeClass) => sizeClass == LargeSizeClass;

        /// <summary>JR-T-022: the free-now rule alone would have held the car; the look-past found the room (probe).</summary>
        public bool LookPastUsed;

        /// <summary>
        /// JR-T-063 (1.8.0, owner 27 Nov 2026, yellow boxes only; Core <see cref="BoxEase"/>): the box anticipation rule is on for
        /// this scan (a box room test with the look-past, set by the job). A seen vehicle that carries on (StopPoint) with no
        /// visible reason to stop further ahead of it (no stop point read beyond its rear: <see cref="NoteReason"/>) could stop
        /// at any moment: it is a CANDIDATE whose room counts its own braking distance (the credit the scan is given) instead of
        /// the carry-on credit. Candidates never set <see cref="Blocked"/> (the 1.7.0 verdict is unchanged): after
        /// <see cref="FinishLookPast"/>, <see cref="EaseShort"/> says the could-stop room is short and the job eases the car off.
        /// Off (default) = 1.7.0 exactly.
        /// </summary>
        public bool CouldStop;
        /// <summary>JR-T-063 hysteresis (<see cref="BoxEase.LiftMargin"/>): added to <see cref="Needed"/> for the could-stop verdict while the car is easing for this box.</summary>
        public float EaseExtra;
        /// <summary>JR-T-063 (after <see cref="FinishLookPast"/>): the could-stop room is short: a candidate with no visible reason ahead of it stops too soon.</summary>
        public bool EaseShort;
        /// <summary>JR-T-063: the binding candidate (the leader the car eases for), its braking credit (m) and its could-stop room (m).</summary>
        public int EaseIndex, EaseVersion;
        public float EaseCredit, EaseRoom;
        /// <summary>
        /// JR-T-071 (owner-approved 28 Nov 2026): the follower's time to its box line (s, <see cref="BoxEase.TravelTime"/>; set by
        /// <see cref="SetEaseTravel"/>; 0 = none = 1.10.0). A candidate read with its speed keeps moving that long: its could-stop
        /// point is rear + braking credit + speed x this. Reasons (a stop point read) never get it: they are never candidates.
        /// </summary>
        public float EaseTravelTime;
        /// <summary>JR-T-071 (after <see cref="FinishLookPast"/>): the binding candidate's travel credit (m; 0 = none).</summary>
        public float EaseTravel;
        /// <summary>JR-T-063 (probe / tests): candidates read, and how many a visible reason further ahead cleared.</summary>
        public int EaseCandidates, EaseReasoned;
        /// <summary>JR-T-063: most candidates kept (the least binding one gives way to a more binding newcomer).</summary>
        public const int MaxCandidates = 4;
        private float m_C0Rear, m_C1Rear, m_C2Rear, m_C3Rear, m_C0Pred, m_C1Pred, m_C2Pred, m_C3Pred, m_C0Credit, m_C1Credit, m_C2Credit, m_C3Credit;
        private float m_C0Travel, m_C1Travel, m_C2Travel, m_C3Travel;   // JR-T-071
        private int m_C0Index, m_C1Index, m_C2Index, m_C3Index, m_C0Version, m_C1Version, m_C2Version, m_C3Version;
        private int m_CandN;
        /// <summary>
        /// JR-T-063f (review 5): the scan reads on past where 1.7.0 stopped (<see cref="Done"/>: the packed reach) only because a
        /// short could-stop candidate waits for a visible reason. From then on a read only looks for reasons (a stop point seen
        /// beyond the candidate) and keeps the sight blockers; the 1.7.0 verdict state (room, Blocked, the predicted room, the
        /// no-stop zones, the room need, the JR-T-057 evidence) is frozen as 1.7.0 left it, so nothing read past 1.7.0's reach
        /// can block (identity fuzz in JrT063fTests). Set by <see cref="Done"/>.
        /// </summary>
        public bool ReasonOnly;
        /// <summary>JR-T-063: the furthest rear (scan coordinates) of a visible reason read so far; candidates behind it have a reason.</summary>
        private float m_ReasonFar;
        private bool m_HasReason;

        /// <summary>
        /// JR-T-088 step 3b (owner's carry-on rule, 1 Dec 2026): with <see cref="CouldStop"/> (a box room test with the
        /// look-past: the entry decision and the spot re-check) Core <see cref="CarryOn.Decide{T}"/> replaces the brake-light
        /// prediction. The scan records every vehicle it reads (seen or hidden), the red / amber stop lines and the no-stop
        /// zones, reads on to the sight edge, and <see cref="FinishLookPast"/> decides: the car enters when nothing is seen,
        /// the nearest seen vehicle carries on, or its stop point leaves the room; else it eases (<see cref="EaseShort"/>) or
        /// waits (<see cref="LookPastRefusal.CarryOnShort"/> / <see cref="LookPastRefusal.CarryOnUnknown"/>). JR-T-057
        /// ProvedBlocked, a standing vehicle queued in the box (BlockByQueued), red stop lines inside the room and the
        /// zebra rules still block before it, as before. Off (default) = 1.13.x.
        /// </summary>
        public bool CarryOnDecides;
        /// <summary>JR-T-088 (after <see cref="FinishLookPast"/>, probe / why slowed): CarryOn decided, its verdict, reason and stop point.</summary>
        public bool CarryOnRan;
        public CarryOnVerdict CarryOnVerdict;
        public CarryOnReason CarryOnReason;
        public bool CarryOnStopKnown;
        public float CarryOnStop;
        /// <summary>JR-T-088: what the scan read for CarryOn.</summary>
        private CarryOnFeed m_Feed;
        /// <summary>JR-T-088: the end of the car's known path read (<see cref="ReadEnd"/>).</summary>
        private float m_ReadTo;
        private bool m_HasReadTo;

        /// <summary>JR-T-088: CarryOn decides this scan.</summary>
        private readonly bool CarryOnMode => CarryOnDecides && LookPastOn;

        /// <summary>JR-T-088: the scan read the car's path up to <paramref name="read"/> m past the window start (its known path ends there or the scan stopped).</summary>
        public void ReadEnd(float read)
        {
            m_ReadTo = read;
            m_HasReadTo = true;
        }

        private float m_MinPred;
        private int m_MinPredIndex, m_MinPredVersion;
        /// <summary>JR-T-055: the least predicted room comes from a vehicle the car follows through the box (its refusal on a re-judge).</summary>
        private bool m_MinPredQueued;
        /// <summary>
        /// JR-T-022b / 022d path order, JR-T-040: used only when the driver's position is unknown (no <see cref="SetEye"/>): a
        /// blocking vehicle was read (or queued ahead), so every vehicle after it in path order is NOT READ AT ALL. JR-T-022c:
        /// never the hiding vehicle's own other elements (<see cref="m_HiderIndex"/>).
        /// </summary>
        private bool m_Hidden;
        private int m_HiderIndex, m_HiderVersion;
        /// <summary>
        /// JR-T-022c: the vehicle the last <see cref="AddLook"/> judged (by name), its rear and front in the scan's
        /// coordinates and the occupied length before it. A further element of the same vehicle read straight after it
        /// (an articulated vehicle's tractor after its trailer) is part of that one object: it only stretches the object's
        /// length; the object is judged once, by its leading element in path order (the one nearest the car: its rear).
        /// </summary>
        private bool m_GroupOpen;
        private int m_GroupIndex, m_GroupVersion;
        private float m_GroupRear, m_GroupFront, m_GroupOccupied;
        /// <summary>JR-T-040 (tests / probe / why slowed): vehicles not read because something hides them (vehicles + buildings).</summary>
        public int HiddenSeen;
        /// <summary>JR-T-040 (probe / why slowed): vehicles not read because a blocking vehicle hides them.</summary>
        public int HiddenByVehicle;
        /// <summary>JR-T-040 (probe / why slowed): vehicles not read because a building hides them.</summary>
        public int HiddenByBuilding;
        /// <summary>JR-T-040 (why slowed): the vehicle that hid the first vehicle hidden by a vehicle (0 / 0 = none).</summary>
        public int OccluderIndex, OccluderVersion;
        /// <summary>JR-T-025 (why slowed): why a look-past gave no room (Core LookPastRefusal code; 0 = not refused by the look-past).</summary>
        public byte Refusal;
        /// <summary>JR-T-025 (why slowed): the least room seen (m; float.MaxValue = none read). Room short by = Needed - this.</summary>
        public readonly float MinRoomNow => m_MinRoom;
        /// <summary>
        /// JR-T-027 (why slowed): the least PREDICTED room with the look-past (m; float.MaxValue = none): vehicles that carry on
        /// do not count, a standing vehicle / a light counts where it is (less the vehicles queued before it). Predicted room
        /// short by = Needed - this.
        /// </summary>
        public readonly float MinRoomPredicted => m_MinPred;

        /// <summary>JR-T-022c (tests / probe): further elements of a vehicle just read, taken as part of it (artic tractors).</summary>
        public int ElementsJoined;

        // ---- JR-T-057 (1.6.7, owner ruling 26 Nov 2026): once a box has proved blocked, only real room counts (Core ProvedBlocked) ----
        /// <summary>
        /// JR-T-057: where the box starts (its entry line) in the scan's coordinates (negative: metres before the window start,
        /// the box's far end). A vehicle queued ahead of the car is IN the box when its front is past it (position not known:
        /// in the box, as <see cref="AddQueuedSeen"/> places it). <see cref="Begin"/>: -infinity (every queued vehicle in the box).
        /// </summary>
        public float BoxStart;
        /// <summary>
        /// JR-T-057 (review F3 of JR-T-056, main decided: one rule): a zebra room in credit mode (no <see cref="FreeNow"/>): a seen
        /// vehicle at or below <see cref="WalkingPace"/> gets no braking-distance credit (<see cref="StopPoint.ZebraCredit"/>,
        /// applied by the caller where it knows the speed). False = the 1.6.6 credit. JR-T-058m (review F3 of JR-T-057, main
        /// 26 Nov: uniform): set for the building exit join rooms in credit mode as well (HasRoomPast joinRoom).
        /// </summary>
        public bool ZebraWalkingPace;
        private bool m_HasProved;
        private int m_ProvedIndex, m_ProvedVersion;
        /// <summary>JR-T-057: what the caller does with its memory after the scan (<see cref="ProvedBlocked.Keep"/> / Set / Clear).</summary>
        public byte ProvedOutcome;
        /// <summary>JR-T-057: with <see cref="ProvedOutcome"/> Set: the vehicle to remember (the nearest seen standing in the box / room, or the proved one again).</summary>
        public int EvidenceIndex, EvidenceVersion;
        /// <summary>JR-T-057 (probe / tests): the proved vehicle held the car where the 1.6.6 look-past would have let it in.</summary>
        public bool ProvedHeld;
        /// <summary>
        /// JR-T-057 offline split only (never set by the job): the stricter reading "a proved vehicle still in the box holds the
        /// car until it has left the box and the room" (it stands where it is). False (the rule): it goes first and takes its
        /// length past the exit, and from it on only the room free now counts (<see cref="ProvedFreeNow"/>).
        /// </summary>
        public bool ProvedHoldsInBox;
        private bool m_ProvedFreeNow;
        /// <summary>JR-T-057: the proved vehicle was read still in the box: the rest of the scan counts only room free now.</summary>
        public readonly bool ProvedFreeNow => m_ProvedFreeNow;

        /// <summary>
        /// JR-T-057: the car remembers this vehicle as proved blocked for this box (seen standing in it or in its room past the
        /// exit on an earlier update; Core <see cref="ProvedBlocked"/>). Call after <see cref="Begin"/>, before the vehicles.
        /// Unnamed (0 / 0) = none.
        /// </summary>
        public void SetProved(int index, int version)
        {
            if (index == 0 && version == 0) return;
            m_HasProved = true; m_ProvedIndex = index; m_ProvedVersion = version;
        }

        /// <summary>JR-T-057: a vehicle is remembered as proved blocked for this scan.</summary>
        public readonly bool HasProved => m_HasProved;

        /// <summary>JR-T-057: the vehicle named is the proved one.</summary>
        private readonly bool IsProved(int index, int version) => m_HasProved && SameVehicle(index, version, m_ProvedIndex, m_ProvedVersion);

        /// <summary>
        /// JR-T-057: evidence: a named vehicle seen standing in the box or in the room (or the proved one still there). The
        /// nearest in path order is kept (it ends the room first; a further one can only be clear when it is).
        /// </summary>
        private void NoteEvidence(int index, int version)
        {
            if ((index == 0 && version == 0) || ProvedOutcome == ProvedBlocked.Set) return;
            ProvedOutcome = ProvedBlocked.Set; EvidenceIndex = index; EvidenceVersion = version;
        }

        /// <summary>JR-T-057: the proved vehicle was read clear of the box and the room (forgotten unless new evidence is seen).</summary>
        private void NoteClear()
        {
            if (ProvedOutcome == ProvedBlocked.Keep) ProvedOutcome = ProvedBlocked.Clear;
        }

        /// <summary>JR-T-057: a queued vehicle (rear in the scan's coordinates, NaN = not known) is in the box.</summary>
        private readonly bool QueuedInBox(float rear, float length)
            => float.IsNaN(rear) || rear + (length > 0f ? length : 0f) > BoxStart + WholePathRule.SpotEpsilon;

        // ---- JR-T-040 / JR-T-045: the driver's eye and what blocks the view = the Core sight module (SightView) ----
        /// <summary>JR-T-040 / JR-T-045: most footprints kept per scan (nearest the eye first, Core SightView).</summary>
        public const int MaxBlockers = SightView.MaxBlockers;

        /// <summary>
        /// JR-T-045 (1.6.0-gap, owner ruling 1): the look-past's sight: the ONE module every give-way uses too. Holds the eye,
        /// the radius (A1), who blocks (A3) and the kept footprints; the look-past asks it whether a vehicle is seen
        /// (<see cref="SightView.Look{TB,TM}"/>).
        /// </summary>
        public SightView Sight;

        /// <summary>JR-T-040: the driver's position is known: vehicles hide by straight-line geometry (else path order).</summary>
        public readonly bool HasEye => Sight.HasEye;
        /// <summary>JR-T-040 (tests / probe): blocking footprints kept.</summary>
        public readonly int Blockers => Sight.Blockers;

        /// <summary>
        /// JR-T-040: the driver's eye (x / z, the game's horizontal plane; JR-T-045: the front tip of the car): from now on a
        /// vehicle past the box is read only when the sight module sees it. Call right after <see cref="Begin"/>.
        /// </summary>
        public void SetEye(float x, float z) => Sight.SetEye(x, z);

        /// <summary>
        /// JR-T-040 (tests; JR-T-045 a wrapper over the module): the footprints kept so far hide <paramref name="box"/> (not
        /// the same vehicle: an artic never hides itself): its rear line is blocked and, unless <see cref="SightView.RearOnly"/>,
        /// its front line too. Names the rear line's blocker.
        /// </summary>
        public readonly bool VehicleHides(in VehicleBox box, int index, int version, out int occluderIndex, out int occluderVersion)
        {
            occluderIndex = 0; occluderVersion = 0;
            if (!HasEye || !box.Valid) return false;
            box.Rear(out float rx, out float rz);
            if (!Sight.KeptHides(rx, rz, index, version, out occluderIndex, out occluderVersion)) return false;
            if (Sight.RearOnly) return true;
            box.Front(out float fx, out float fz);
            if (Sight.KeptHides(fx, fz, index, version, out _, out _)) return true;
            occluderIndex = 0; occluderVersion = 0;
            return false;
        }

        /// <summary>
        /// JR-T-040 (tests; JR-T-045 either end): the building test alone for <paramref name="box"/>: the line to its rear is
        /// blocked and (unless <see cref="SightView.RearOnly"/>) the line to its front too.
        /// </summary>
        public readonly bool BuildingHides<T>(ref T buildings, in VehicleBox box) where T : struct, ISightTest
        {
            if (!HasEye || !box.Valid) return false;
            box.Rear(out float rx, out float rz);
            if (buildings.LineClear(Sight.EyeX, Sight.EyeZ, rx, rz, Sight.BuildingInset)) return false;
            if (Sight.RearOnly) return true;
            box.Front(out float fx, out float fz);
            return !buildings.LineClear(Sight.EyeX, Sight.EyeZ, fx, fz, Sight.BuildingInset);
        }

        /// <summary>JR-T-061s: a part of this size tier can hide something from this viewer (A3 and the tier rule; Core VehicleTier).</summary>
        private readonly bool Blocks(int tier) => Sight.Blocks(tier);

        /// <summary>JR-T-029 (tests / probe): vehicles / stop lines beyond the sight (<see cref="SightLeft"/>), not read.</summary>
        public int BeyondSightSkipped;

        /// <summary>
        /// JR-T-029 (owner rule 4, 20 Nov 2026): the kinds of place nobody may stand in that the look-past's queue packing skips
        /// (<see cref="NoStopZone"/>). Refusal codes: <see cref="LookPastRefusal.QueuePushedByZebra"/> + kind - 1.
        /// </summary>
        public const byte ZoneZebra = 1, ZoneBox = 2, ZoneJunction = 3;

        /// <summary>
        /// JR-T-030 (review F1): "another junction" for rule 4 = a node where at least this many ROAD arms meet. A footpath,
        /// track or other non-road edge joined to a road (the mid-block path split that adds a zebra) does not make a junction.
        /// </summary>
        public const int JunctionRoadArms = 3;

        /// <summary>
        /// JR-T-030 (review F1): one ConnectedEdge entry of a node counts as a road arm when it is a road (Game.Net.Road) and
        /// starts or ends at the node (the filter of Boxes.BoxShapes.ArmEdges; the buffer can list edges that do neither).
        /// </summary>
        public static bool IsRoadArm(bool isRoad, bool startsHere, bool endsHere) => isRoad && (startsHere || endsHere);

        /// <summary>
        /// JR-T-031: Game.Net.CarLaneFlags.LevelCrossing (0x40), which the game puts on the car lanes of a node where the road
        /// crosses a track (the node composition's LevelCrossing).
        /// </summary>
        public const uint LevelCrossingLaneFlag = 0x40u;

        /// <summary>JR-T-031: the car lane's flags mark a level crossing (the lane crosses a track at its node).</summary>
        public static bool IsLevelCrossingLane(uint carLaneFlags) => (carLaneFlags & LevelCrossingLaneFlag) != 0;

        /// <summary>
        /// JR-T-030 (review F1) / JR-T-031: the no-stop zone a whole (not boxed) node lane is: <see cref="ZoneJunction"/> with
        /// <see cref="JunctionRoadArms"/> or more road arms, or when the lane crosses a track (a level crossing, also with only
        /// 2 road arms: a junction interior, nobody may stand on the track); else 0 (a mid-block node, also with a footpath
        /// joined: only its zebras, <see cref="ZebraZone"/>).
        /// </summary>
        public static byte NodeZone(int roadArms, bool levelCrossing) => roadArms >= JunctionRoadArms || levelCrossing ? ZoneJunction : (byte)0;

        /// <summary>
        /// JR-T-030: the no-stop zone a crosswalk on a mid-block node lane is (ZebraSections.ZebraKind): a true zebra =
        /// <see cref="ZoneZebra"/>; the soft zebra (signalised, people on red: waiting allowed, 1.0.1) or no zebra = 0.
        /// </summary>
        public static byte ZebraZone(int zebraKind) => zebraKind == ZebraSections.Zebra ? ZoneZebra : (byte)0;

        /// <summary>JR-T-029: most no-stop zones kept per scan (path order: the nearest; further ones are ignored).</summary>
        public const int MaxZones = WaitingSpots.Capacity;

        /// <summary>JR-T-029: most packed vehicles kept one by one (more: the furthest absorbs the rest as one block).</summary>
        public const int MaxPacked = 2 * WaitingSpots.Capacity;

        /// <summary>JR-T-029: the no-stop zones (metres past the window start, sorted by start) and their kinds.</summary>
        private WaitingSpots m_ZoneS, m_ZoneE, m_ZoneK;
        /// <summary>JR-T-029: the vehicles read so far that occupy room (path order): length + <see cref="Spacing"/> each.</summary>
        private WaitingSpots m_PackA, m_PackB;
        private int m_PackN;

        /// <summary>JR-T-029 (tests / probe): no-stop zones recorded.</summary>
        public readonly int Zones => m_ZoneS.Count;

        private readonly float PackBlock(int i) => i < WaitingSpots.Capacity ? m_PackA[i] : m_PackB[i - WaitingSpots.Capacity];

        private void SetPackBlock(int i, float size)
        {
            if (i < WaitingSpots.Capacity) { WaitingSpots a = m_PackA; a[i] = size; if (a.Count <= i) a.Count = i + 1; m_PackA = a; }
            else { WaitingSpots b = m_PackB; b[i - WaitingSpots.Capacity] = size; if (b.Count <= i - WaitingSpots.Capacity) b.Count = i - WaitingSpots.Capacity + 1; m_PackB = b; }
        }

        /// <summary>JR-T-029: one more vehicle occupies room (its length + spacing), in path order; full = joins the last block.</summary>
        private void PushPack(float size)
        {
            if (m_PackN < MaxPacked) SetPackBlock(m_PackN++, size);
            else SetPackBlock(MaxPacked - 1, PackBlock(MaxPacked - 1) + size);
        }

        /// <summary>
        /// JR-T-029 (owner rule 4): a stretch of the car's path past the box (metres past the window start, path order) where
        /// nobody may stand: another yellow box (junction, exit / entrance band), a zebra (not the soft zebra of a signal whose
        /// people have red: waiting is allowed there) or another junction's interior. With the look-past only (else ignored:
        /// 1.0.1 unchanged); it never changes the car's own room need (<see cref="ExtendPast"/> does that, unchanged), only where
        /// the vehicles ahead can be packed (<see cref="PackedRoom"/>). Kept sorted by start; at most <see cref="MaxZones"/>.
        /// </summary>
        public void NoStopZone(float start, float end, byte kind)
        {
            if (ReasonOnly || !LookPastOn || !(end > start) || !(end > 0f) || m_ZoneS.Count >= MaxZones) return;
            WaitingSpots s = m_ZoneS, e = m_ZoneE, k = m_ZoneK;
            int i = s.Count;
            s.Add(start); e.Add(end); k.Add(kind);
            while (i > 0 && s[i - 1] > start)
            {
                s[i] = s[i - 1]; e[i] = e[i - 1]; k[i] = k[i - 1];
                i--;
            }
            s[i] = start; e[i] = end; k[i] = kind;
            m_ZoneS = s; m_ZoneE = e; m_ZoneK = k;
        }

        /// <summary>
        /// JR-T-029: as <see cref="NoStopZone"/> for the range [<paramref name="s"/>, <paramref name="e"/>] of a lane in driving
        /// coordinates (0..1), the path covering [<paramref name="startD"/>, <paramref name="endD"/>] of it and starting
        /// <paramref name="read"/> metres past the window start (clipped to that span).
        /// </summary>
        public void NoStopOnLane(float s, float e, float startD, float endD, float laneLength, float read, byte kind)
        {
            if (!(e > startD) || !(s < endD)) return;
            float a = read + ((s > startD ? s : startD) - startD) * laneLength;
            float b = read + ((e < endD ? e : endD) - startD) * laneLength;
            NoStopZone(a, b, kind);
        }

        /// <summary>
        /// JR-T-029 (owner rule 3 + 4): the room left for the car when every vehicle read so far is packed nose to tail behind a
        /// blocker whose rear is at <paramref name="rear"/> (the nearest-to-the-blocker first, each its length + spacing), a
        /// vehicle whose body would overlap a no-stop zone moving back to stand before it. Without zones exactly
        /// rear - (sum of length + spacing). <paramref name="pushKind"/> = the kind of the last zone that pushed a vehicle back (0 = none).
        /// </summary>
        public readonly float PackedRoom(float rear, out byte pushKind)
        {
            pushKind = 0;
            float x = rear;
            int nz = m_ZoneS.Count;
            for (int i = m_PackN - 1; i >= 0; i--)
            {
                float size = PackBlock(i);
                float body = size - Spacing;
                float front = x - Spacing;
                if (body > 0f)
                {
                    for (int j = nz - 1; j >= 0; j--)
                    {
                        if (!(m_ZoneS[j] < front)) continue;            // the zone lies ahead of this body
                        if (!(m_ZoneE[j] > front - body)) continue;     // the zone lies behind it
                        front = m_ZoneS[j];                             // stands before the zone
                        pushKind = (byte)m_ZoneK[j];
                    }
                }
                x = front - (body > 0f ? body : 0f);
            }
            return x;
        }

        /// <summary>
        /// JR-T-029: the least rear a blocker past the box must have for the packed queue to leave the car its room
        /// (<see cref="Needed"/>): the vehicles read so far packed forward from the car's room, skipping the no-stop zones.
        /// A vehicle further on (its rear at least here) cannot take the room. Without zones exactly Needed + occupied.
        /// </summary>
        public readonly float PackedReach()
        {
            float r = Needed;
            int nz = m_ZoneS.Count;
            for (int i = 0; i < m_PackN; i++)
            {
                float size = PackBlock(i);
                float body = size - Spacing;
                if (body > 0f)
                {
                    for (int j = 0; j < nz; j++)
                    {
                        if (!(m_ZoneE[j] > r)) continue;               // behind
                        if (!(m_ZoneS[j] < r + body)) break;           // ahead (sorted by start)
                        r = m_ZoneE[j];                                // stands past the zone
                    }
                }
                r += size;
            }
            return r;
        }

        /// <summary>JR-T-022c: two names (index / version as passed to Add) are the same vehicle; the unnamed 0 / 0 never is.</summary>
        private static bool SameVehicle(int index, int version, int otherIndex, int otherVersion)
            => (index != 0 || version != 0) && index == otherIndex && version == otherVersion;

        /// <summary>JR-T-022c: hidden behind a large vehicle that is not this vehicle itself. JR-T-061s: and only by the tier rule (target of size tier <paramref name="targetTier"/>).</summary>
        private readonly bool HiddenFor(int index, int version, int targetTier)
            => m_Hidden && !SameVehicle(index, version, m_HiderIndex, m_HiderVersion)
               && VehicleTier.Hides(m_HiderTier, Sight.ViewerTier, VehicleTier.AsTarget(targetTier), Sight.AllBlock);

        /// <summary>
        /// JR-T-022c: from here on the view is blocked by the vehicle named (the first such vehicle is kept). JR-T-061s: with its
        /// part's size tier; a later part of a higher tier replaces it (it hides everything the lower one did, and more).
        /// </summary>
        private void Hide(int index, int version, int tier)
        {
            if (m_Hidden && tier <= m_HiderTier) return;
            m_Hidden = true; m_HiderIndex = index; m_HiderVersion = version; m_HiderTier = (byte)tier;
        }

        /// <summary>JR-T-061s: the path-order hider's size tier (no eye: <see cref="Hide"/>).</summary>
        private byte m_HiderTier;

        public static RoomScan Begin(float vehicleLength, float margin)
        {
            RoomScan r = default;
            r.Needed = vehicleLength + (margin > 0f ? margin : 0f);
            r.m_Base = r.Needed;
            r.m_MinRoom = float.MaxValue;
            r.m_MinPred = float.MaxValue;
            r.SightLeft = float.MaxValue;
            r.Sight = SightView.Begin(LookPastSightMetres, false);   // JR-T-045: the sight module (radius A1, A3 set by the caller)
            r.WalkingPace = StopPoint.DefaultWalkingPace;          // JR-T-056: the default; the job sets the setting's value
            r.BoxStart = float.NegativeInfinity;                   // JR-T-057: queued vehicles are in the box unless the caller says where it starts
            r.EaseRoom = float.MaxValue;                           // JR-T-063
            return r;
        }

        /// <summary>JR-T-022: the look-past acts (setting on, a box room test).</summary>
        public readonly bool LookPastOn => LookPast && FreeNow;

        /// <summary>
        /// JR-T-071: the follower is <paramref name="distance"/> m (front bumper) from its box line at <paramref name="speed"/> m/s:
        /// could-stop candidates read with their speed get a travel credit for that time (<see cref="BoxEase.TravelTime"/>).
        /// </summary>
        public void SetEaseTravel(float distance, float speed) => EaseTravelTime = BoxEase.TravelTime(distance, speed);

        /// <summary>The next vehicle ahead on the path (in path order).</summary>
        public void Add(float rear, float length, float credit) => Add(rear, length, credit, 0, 0);

        /// <summary>
        /// 0.4.9 (G17): as above, naming the vehicle (entity index / version), so a hold for want of room can name the vehicle
        /// it waits for in the game's Blocker (stock does that for a car it stops behind; 0.4.8 wrote none, which hid every
        /// Junction Rules hold from blocker-chain deadlock finders such as the No Vehicle Despawn mod).
        /// </summary>
        public void Add(float rear, float length, float credit, int index, int version)
        {
            // JR-T-022: with the look-past on, a vehicle given without its speed (a light's stop line, an unnamed obstacle) is
            // a standing one: judged free now, as before. JR-T-045 (rulings item 4): never asked to the sight module.
            if (LookPastOn) { FlagBuildings nb = default; NoMovingSight nm = default; AddLook(rear, length, credit, index, version, 0f, VehicleTier.Tiers(false), true, default, ref nb, ref nm, float.NaN); return; }
            if (Blocked) return;
            float c = credit > 0f ? credit : 0f;
            float room = rear + (FreeNow ? 0f : c) - m_Occupied;
            if (room < m_MinRoom) { m_MinRoom = room; m_MinIndex = index; m_MinVersion = version; }
            if (!(room >= Needed))
            {
                Blocked = true; BlockerIndex = index; BlockerVersion = version;
                if (FreeNow && room + c >= Needed) HeldForMovingQueue = true;
            }
            m_Occupied += (length > 0f ? length : 0f) + Spacing;
            Obstacles++;
        }

        /// <summary>
        /// JR-T-022: as <see cref="Add(float, float, float, int, int)"/> with the vehicle's forward speed (m/s). With
        /// <see cref="LookPast"/> off exactly that call. Not a blocking vehicle (unless every vehicle blocks), no footprint.
        /// </summary>
        public void Add(float rear, float length, float credit, int index, int version, float speed)
            => Add(rear, length, credit, index, version, speed, false, default);

        // JR-T-055: the speed-only calls below see no brake lights (StopPoint.Steady: stands at 0, else carries on); the job and
        // the sims give the predicted stop travel itself (AddSeen / AddQueuedSeen). JR-T-056: at or below WalkingPace = stands.

        /// <summary>JR-T-022b: as above; <paramref name="large"/> = the game's SizeClass Large (<see cref="BlocksView"/>).</summary>
        public void Add(float rear, float length, float credit, int index, int version, float speed, bool large)
            => Add(rear, length, credit, index, version, speed, large, default);

        /// <summary>
        /// JR-T-040: as above with the vehicle's footprint (<see cref="VehicleBox"/>): with the eye known it is read only when
        /// the straight line to its rear is clear (<see cref="AddLook"/>), and blocks the view itself when it is a blocking vehicle.
        /// </summary>
        public void Add(float rear, float length, float credit, int index, int version, float speed, bool large, in VehicleBox box)
            => AddSeen(rear, length, credit, index, version, StopPoint.Steady(speed, WalkingPace), VehicleTier.Tiers(large), box, speed);   // JR-T-088 4e: speed fed

        /// <summary>
        /// JR-T-055: as above with the vehicle's predicted stop travel (<see cref="StopPoint.Travel(float, bool, float, float)"/>:
        /// metres it still travels before it stands; 0 = stands; <see cref="StopPoint.CarriesOn"/> = carries on).
        /// </summary>
        public void AddSeen(float rear, float length, float credit, int index, int version, float stop, bool large, in VehicleBox box)
            => AddSeen(rear, length, credit, index, version, stop, VehicleTier.Tiers(large), box);

        /// <summary>
        /// JR-T-061s: as above with the size tiers (<see cref="VehicleTier.Pack"/>: this part's own tier, which decides what it
        /// hides, and its whole vehicle's, which decides what hides it).
        /// </summary>
        public void AddSeen(float rear, float length, float credit, int index, int version, float stop, int tiers, in VehicleBox box)
            => AddSeen(rear, length, credit, index, version, stop, tiers, box, float.NaN);

        /// <summary>
        /// JR-T-071: as above with the vehicle's forward speed (m/s; NaN = not known: no travel credit). Used only if it becomes a
        /// could-stop candidate (<see cref="EaseTravelTime"/>).
        /// </summary>
        public void AddSeen(float rear, float length, float credit, int index, int version, float stop, int tiers, in VehicleBox box, float speed)
        {
            // JR-T-045: offline scans: no vehicles beyond the footprints given; box.BuildingHidden = the caller's building verdict
            FlagBuildings b = default; b.AllHidden = box.BuildingHidden;
            NoMovingSight m = default;
            AddSeen(rear, length, credit, index, version, stop, tiers, box, ref b, ref m, speed);
        }

        /// <summary>
        /// JR-T-045: as above with the sight module's sources: <paramref name="buildings"/> (the job: the static search tree) and
        /// <paramref name="moving"/> (the job: every blocking vehicle around the eye, the moving search tree; ruling 4).
        /// </summary>
        public void Add<TB, TM>(float rear, float length, float credit, int index, int version, float speed, bool large, in VehicleBox box, ref TB buildings, ref TM moving)
            where TB : struct, ISightTest where TM : struct, IMovingSight
            => AddSeen(rear, length, credit, index, version, StopPoint.Steady(speed, WalkingPace), VehicleTier.Tiers(large), box, ref buildings, ref moving, speed);

        /// <summary>JR-T-055: as above with the predicted stop travel (<see cref="AddSeen(float, float, float, int, int, float, bool, in VehicleBox)"/>).</summary>
        public void AddSeen<TB, TM>(float rear, float length, float credit, int index, int version, float stop, bool large, in VehicleBox box, ref TB buildings, ref TM moving)
            where TB : struct, ISightTest where TM : struct, IMovingSight
            => AddSeen(rear, length, credit, index, version, stop, VehicleTier.Tiers(large), box, ref buildings, ref moving);

        /// <summary>JR-T-061s: as above with the size tiers (<see cref="VehicleTier.Pack"/>).</summary>
        public void AddSeen<TB, TM>(float rear, float length, float credit, int index, int version, float stop, int tiers, in VehicleBox box, ref TB buildings, ref TM moving)
            where TB : struct, ISightTest where TM : struct, IMovingSight
            => AddSeen(rear, length, credit, index, version, stop, tiers, box, ref buildings, ref moving, float.NaN);

        /// <summary>JR-T-071: as above with the vehicle's forward speed (m/s; NaN = not known: no travel credit as a could-stop candidate).</summary>
        public void AddSeen<TB, TM>(float rear, float length, float credit, int index, int version, float stop, int tiers, in VehicleBox box, ref TB buildings, ref TM moving,
            float speed) where TB : struct, ISightTest where TM : struct, IMovingSight
        {
            if (!LookPastOn) { Add(rear, length, credit, index, version); return; }
            AddLook(rear, length, credit, index, version, stop, tiers, false, box, ref buildings, ref moving, speed);
        }

        /// <summary>
        /// JR-T-022 / 022b / 040 look-past core. <paramref name="fixedObstacle"/> = a call without a speed (a red / amber light's
        /// stop line): never hidden, standing. JR-T-055: <paramref name="stop"/> = the metres it still travels before it stands
        /// (<see cref="StopPoint"/>).
        /// </summary>
        private void AddLook<TB, TM>(float rear, float length, float credit, int index, int version, float stop, int tiers, bool fixedObstacle, in VehicleBox box,
            ref TB buildings, ref TM moving, float speed) where TB : struct, ISightTest where TM : struct, IMovingSight
        {
            if (Blocked) return;
            float len = length > 0f ? length : 0f;
            int part = VehicleTier.PartOf(tiers), whole = VehicleTier.WholeOf(tiers);   // JR-T-061s: own shadow / judged as
            bool blocks = !fixedObstacle && Blocks(part);
            if (ReasonOnly) { ReasonRead(rear, index, version, stop, part, whole, blocks, fixedObstacle, box, ref buildings, ref moving); return; }
            // JR-T-022c: a further element of the vehicle just judged (an artic's tractor after its trailer): one object,
            // already judged by its leading element; it only stretches the object's length (no spacing inside a vehicle).
            // Coupled only (it starts within Spacing of the object's front): the joined object never occupies more than the
            // two elements read apart would, so joining can only relax the verdict.
            if (!fixedObstacle && m_GroupOpen && SameVehicle(index, version, m_GroupIndex, m_GroupVersion) && rear >= m_GroupRear && rear <= m_GroupFront + Spacing)
            {
                if (rear + len > m_GroupFront)
                {
                    m_GroupFront = rear + len;
                    m_Occupied = m_GroupOccupied + (m_GroupFront - m_GroupRear) + Spacing;
                    if (m_PackN > 0) SetPackBlock(m_PackN - 1, (m_GroupFront - m_GroupRear) + Spacing);   // JR-T-029: one packed body
                    if (CarryOnMode) m_Feed.ExtendLast(index, version, m_GroupFront);                       // JR-T-088: one vehicle
                }
                ElementsJoined++;
                if (blocks) { if (HasEye) Sight.AddBlocker(box, index, version, part); else Hide(index, version, part); }
                return;
            }
            if (!fixedObstacle)
            {
                if (HasEye)
                {
                    // JR-T-029 (owner rule 1): beyond the sight nothing is read (and nothing further blocks)
                    if (rear > SightLeft) { BeyondSightSkipped++; m_GroupOpen = false; return; }
                    // JR-T-040 / JR-T-045: the sight module: seen when the line to its front or its rear (within the radius) is
                    // clear of the footprints kept so far, every blocking vehicle around and buildings
                    byte why = Sight.Look(ref buildings, ref moving, box, index, version, whole, out int oi, out int ov);
                    if (blocks) Sight.AddBlocker(box, index, version, part);   // a hidden blocker still blocks (it is there)
                    if (why == SightView.HiddenByVehicle)
                    {
                        HiddenSeen++; HiddenByVehicle++;
                        if (OccluderIndex == 0 && OccluderVersion == 0) { OccluderIndex = oi; OccluderVersion = ov; }
                        m_GroupOpen = false;
                        FeedHidden(rear, len, credit, speed, stop, index, version);
                        return;
                    }
                    // JR-T-040 (owner ruling 4): hidden by a building = not read either
                    if (why == SightView.HiddenByBuilding) { HiddenSeen++; HiddenByBuilding++; m_GroupOpen = false; FeedHidden(rear, len, credit, speed, stop, index, version); return; }
                    // JR-T-045: both ends beyond the radius (straight line from the eye)
                    if (why == SightView.Beyond) { BeyondSightSkipped++; m_GroupOpen = false; FeedHidden(rear, len, credit, speed, stop, index, version); return; }
                }
                else if (HiddenFor(index, version, whole))
                {
                    // path order (no eye): behind a blocking vehicle nothing is read; JR-T-022c: never hidden by itself
                    HiddenSeen++; HiddenByVehicle++;
                    if (OccluderIndex == 0 && OccluderVersion == 0) { OccluderIndex = m_HiderIndex; OccluderVersion = m_HiderVersion; }
                    FeedHidden(rear, len, credit, speed, stop, index, version);
                    return;
                }
            }
            // JR-T-029 (owner rule 1): the driver sees at most SightMetres: a vehicle or stop line beyond it is not read
            if (rear > SightLeft) { BeyondSightSkipped++; m_GroupOpen = false; return; }
            m_GroupOpen = !fixedObstacle;
            m_GroupIndex = index; m_GroupVersion = version;
            m_GroupRear = rear; m_GroupFront = rear + len; m_GroupOccupied = m_Occupied;
            float c = credit > 0f ? credit : 0f;
            // JR-T-088: CarryOn decides (FinishLookPast); a red / amber stop line still blocks inside the room directly (below)
            bool carry = CarryOnMode;
            if (carry)
            {
                if (fixedObstacle) m_Feed.AddLight(rear);
                else m_Feed.AddCar(rear, len, c, FeedSpeed(speed), true, index, version);
            }
            float now = rear - m_Occupied;
            // JR-T-055 (1.6.5, owner ruling 25 Nov 2026, replaces the JR-T-027 / JR-T-040 moving-speed test): every seen vehicle
            // counts at its predicted stop point. Standing (a light's stop line too): where it is. Visibly braking: its rear
            // after its own stop distance. Moving and not braking: it carries on (JR-T-054: full credit, seen road past it or
            // not) and stops only at the back of a visible standing queue / vehicle or a red stop line, which the scan reads
            // itself: the least predicted room over every vehicle read = the nearest stop point.
            bool carriesOn = !fixedObstacle && !(stop < StopPoint.CarriesOn);
            bool stands = fixedObstacle || !(stop > 0f);
            float at = stands ? rear : rear + stop;   // its rear where it stands
            float atFree = at - m_Occupied;
            // JR-T-063 (owner 27 Nov 2026): a stop point read here is a visible reason for every vehicle behind it; a vehicle that
            // carries on is a could-stop candidate (its own braking distance) unless a reason is read beyond it
            if (CouldStop && !carry)
            {
                if (!carriesOn) NoteReason(rear);
                else AddCandidate(rear, c, speed, index, version);   // JR-T-071: + its travel while the car drives up
            }
            // JR-T-029 (owner rule 3 + 4): a vehicle that stops the queue (standing / stopping, a red stop line): the vehicles
            // before it pack nose to tail behind its stop point, never in a no-stop zone (zebra, other box, junction)
            byte push = 0;
            float pred = carriesOn ? float.MaxValue : atFree;
            // JR-T-088: a seen vehicle no longer blocks by its predicted stop point (CarryOn does); only a proved one below
            if (carry && !fixedObstacle) pred = float.MaxValue;
            else if (!carriesOn && m_ZoneS.Count > 0)
            {
                float packed = PackedRoom(at, out push);
                if (packed < pred) pred = packed; else push = 0;
            }
            if (!carriesOn && stands && !(carry && !fixedObstacle)) now = pred;   // standing: its packed room is the room now (as 1.6.4)
            // JR-T-057 (owner ruling 26 Nov 2026): evidence = a seen vehicle standing in the box or in the room the car needs past
            // the exit (its room free now, rear - the vehicles before it, is short of Needed). While the proved vehicle is still
            // there the car counts only the room free NOW past the exit (G19): the proved vehicle past the exit counts where it is
            // (no carry-on / stop-point credit; the vehicles read before it, packed behind it, get none through it); with the
            // proved vehicle still in the box (m_ProvedFreeNow) every vehicle read past the exit counts where it is. Clear of the
            // box and the room: 1.6.6 again.
            bool provedHold = false;
            if (!fixedObstacle)
            {
                bool inRoom = !(rear - m_Occupied >= Needed);
                bool named = index != 0 || version != 0;
                bool proved = named && IsProved(index, version);
                if (proved && !inRoom) NoteClear();
                else if (proved) NoteEvidence(index, version);
                else if (named && stands && inRoom) NoteEvidence(index, version);
                if (inRoom && (proved || m_ProvedFreeNow))
                {
                    float held = rear - m_Occupied;
                    if (m_ZoneS.Count > 0)
                    {
                        float packedNow = PackedRoom(rear, out _);
                        if (packedNow < held) held = packedNow;
                    }
                    provedHold = pred >= Needed;   // 1.6.6 would have let the car in
                    if (held < pred) pred = held;
                    if (held < now) now = held;
                }
            }
            if (now < m_MinRoom) { m_MinRoom = now; m_MinIndex = index; m_MinVersion = version; }
            if (pred < m_MinPred) { m_MinPred = pred; m_MinPredIndex = index; m_MinPredVersion = version; m_MinPredQueued = false; }
            if (!(pred >= Needed))
            {
                Blocked = true; BlockerIndex = index; BlockerVersion = version;
                if (now + c >= Needed) HeldForMovingQueue = true;
                // JR-T-029 (why slowed): held only because the packed queue skipped a no-stop zone: say which kind
                if (provedHold) { Refusal = (byte)LookPastRefusal.ProvedBlocked; ProvedHeld = true; }
                else if (push != 0 && atFree >= Needed) Refusal = (byte)((byte)LookPastRefusal.QueuePushedByZebra + push - 1);
            }
            // JR-T-027: behind a vehicle that carries on (or stops further on), X counts on it moving clear of X's room;
            // JR-T-029 / JR-T-040 (rulings 2 / 3): the road up to its predicted front need not be seen.
            else if (!(now >= Needed)) LookPastUsed = true;
            m_Occupied += len + Spacing;
            PushPack(len + Spacing);   // JR-T-029: packed behind a blocker further on
            Obstacles++;
            // no eye: path order, everything after a blocking vehicle is not read (stretched to its other elements)
            if (blocks && !HasEye) Hide(index, version, part);
        }

        /// <summary>
        /// JR-T-022: as <see cref="AddQueued(float)"/>, with the vehicle's forward speed (m/s), seen without brake lights
        /// (<see cref="StopPoint.Steady"/>) and without a position (<see cref="AddQueuedSeen"/>). With <see cref="LookPast"/> off exactly AddQueued(length).
        /// </summary>
        public void AddQueued(float length, float speed, int index, int version) => AddQueued(length, speed, index, version, false, default);

        /// <summary>JR-T-022b: as above; <paramref name="large"/> = the game's SizeClass Large.</summary>
        public void AddQueued(float length, float speed, int index, int version, bool large) => AddQueued(length, speed, index, version, large, default);

        /// <summary>JR-T-040: as above with its footprint (<see cref="AddQueuedSeen"/>, position not known).</summary>
        public void AddQueued(float length, float speed, int index, int version, bool large, in VehicleBox box)
            => AddQueuedSeen(length, float.NaN, StopPoint.Steady(speed, WalkingPace), index, version, large, box);

        /// <summary>
        /// JR-T-040 (owner rule B, replaces JR-T-022f): a vehicle queued ahead of the car (before / inside the box) is always read
        /// (the queue the car follows) and, when it blocks the view, it blocks with its footprint (<paramref name="box"/>): the
        /// vehicles past the box behind it in a straight line are not read. No eye: every later vehicle in path order is hidden.
        /// JR-T-055 (1.6.5, owner ruling 25 Nov 2026; main: one rule for every seen vehicle, no class split): it counts at its
        /// predicted stop point like any seen vehicle. <paramref name="rear"/> = its rear in the scan's coordinates (metres past
        /// the window start, the box's far end: negative while it is in / before the box; NaN = not known: it stops in the box);
        /// <paramref name="stop"/> = the metres it still travels before it stands (<see cref="StopPoint"/>). Standing or braking
        /// so that the car, packed behind it, has no room past the box: the car is held (refusal
        /// <see cref="LookPastRefusal.FollowedStops"/>). Carrying on: it goes first and takes its length past the box (as before).
        /// JR-T-056 (1.6.6): at or below <see cref="WalkingPace"/> it stands (stop 0), braking or not.
        /// </summary>
        public void AddQueuedSeen(float length, float rear, float stop, int index, int version, bool large, in VehicleBox box)
            => AddQueuedSeen(length, rear, stop, index, version, VehicleTier.Tiers(large), box);

        /// <summary>JR-T-061s: as above with the size tiers (<see cref="VehicleTier.Pack"/>; the part's own tier decides what it hides).</summary>
        public void AddQueuedSeen(float length, float rear, float stop, int index, int version, int tiers, in VehicleBox box)
            => AddQueuedSeen(length, rear, stop, index, version, tiers, box, float.NaN);

        /// <summary>
        /// JR-T-063: as above with its braking credit (m, its own braking distance at its speed: CarData.m_Braking,
        /// GetBrakingDistance; NaN = not known: never a could-stop candidate). With <see cref="CouldStop"/>, a followed vehicle that
        /// carries on with no visible reason further ahead could stop at its rear + credit (<see cref="EaseShort"/>).
        /// </summary>
        public void AddQueuedSeen(float length, float rear, float stop, int index, int version, int tiers, in VehicleBox box, float credit)
            => AddQueuedSeen(length, rear, stop, index, version, tiers, box, credit, float.NaN);

        /// <summary>JR-T-071: as above with its forward speed (m/s; NaN = not known: no travel credit as a could-stop candidate).</summary>
        public void AddQueuedSeen(float length, float rear, float stop, int index, int version, int tiers, in VehicleBox box, float credit, float speed)
        {
            if (ReasonOnly) return;   // JR-T-063f: never past 1.7.0's reach (queued vehicles are fed first); frozen if so
            bool carry = CarryOnMode;
            if (carry && !Blocked)
            {
                // JR-T-088: a followed vehicle is read like any seen one (position not known: at the window start)
                m_Feed.AddCar(float.IsNaN(rear) ? 0f : rear, length, float.IsNaN(credit) ? 0f : credit, FeedSpeed(speed), true, index, version);
            }
            if (LookPastOn && !Blocked && CouldStop && !carry)
            {
                float qr = float.IsNaN(rear) ? 0f : rear;
                if (stop < StopPoint.CarriesOn) NoteReason(qr);
                else if (!float.IsNaN(credit)) AddCandidate(qr, credit, speed, index, version);
            }
            if (LookPastOn && !Blocked)
            {
                int part = VehicleTier.PartOf(tiers);
                if (Blocks(part)) { if (HasEye) Sight.AddBlocker(box, index, version, part); else Hide(index, version, part); }
                m_GroupOpen = false;   // JR-T-022c: a queued element has no position: nothing joins it
                // JR-T-057: a followed vehicle standing in the box is evidence; the proved one, still in the box, stands where it is
                // now (held until it has left the box and the room, read then past the box)
                bool provedHold = false, provedInBox = false;
                if (index != 0 || version != 0)
                {
                    bool inBox = QueuedInBox(rear, length);
                    if (IsProved(index, version))
                    {
                        if (inBox && !ProvedHoldsInBox)
                        {
                            // only the room free now past the exit counts from here on (G19: it goes first and takes its
                            // length; the vehicles past the exit count where they are)
                            NoteEvidence(index, version);
                            m_ProvedFreeNow = true;
                        }
                        else if (inBox)
                        {
                            NoteEvidence(index, version);
                            float at0 = float.IsNaN(rear) ? 0f : rear + (stop > 0f && stop < StopPoint.CarriesOn ? stop : 0f);
                            float pred0 = at0 - m_Occupied;
                            if (m_ZoneS.Count > 0 && at0 > 0f) { float pk = PackedRoom(at0, out _); if (pk < pred0) pred0 = pk; }
                            provedHold = !(stop < StopPoint.CarriesOn) || pred0 >= Needed;   // 1.6.6 would have let the car in
                            if (carry) provedHold = true;   // JR-T-088: JR-T-057 stays on top of CarryOn
                            provedInBox = true;
                            stop = 0f;
                        }
                        else NoteClear();
                    }
                    else if (inBox && !(stop > 0f)) NoteEvidence(index, version);
                }
                // JR-T-088: with CarryOn deciding, only the proved vehicle still in the box blocks here (CarryOn judges the rest)
                if (stop < StopPoint.CarriesOn && (!carry || provedInBox))
                {
                    // its rear where it stands; position not known: it stands in the box (at most at the window start)
                    float at = float.IsNaN(rear) ? 0f : rear + (stop > 0f ? stop : 0f);
                    float pred = at - m_Occupied;
                    if (m_ZoneS.Count > 0 && at > 0f)
                    {
                        float packed = PackedRoom(at, out _);
                        if (packed < pred) pred = packed;
                    }
                    if (pred < m_MinPred) { m_MinPred = pred; m_MinPredIndex = index; m_MinPredVersion = version; m_MinPredQueued = true; }
                    if (!(pred >= Needed))
                    {
                        Blocked = true; BlockerIndex = index; BlockerVersion = version;
                        Refusal = provedHold ? (byte)LookPastRefusal.ProvedBlocked : (byte)LookPastRefusal.FollowedStops;
                        if (provedHold) ProvedHeld = true;
                        return;
                    }
                }
            }
            AddQueued(length);
        }

        /// <summary>
        /// JR-T-022: the look-past verdict, after the whole stretch is read. JR-T-055 (1.6.5): nothing is left to decide here (every
        /// seen vehicle, queued ones too, was judged by its stop point when it was read; the 1.6.4 slow-vehicle refusal is gone).
        /// Kept as the one place a caller ends the look-past. JR-T-040 (rulings 3 / 4): no view-end or room-end test, no building
        /// hold (hidden = not read, at read time).
        /// </summary>
        public void FinishLookPast()
        {
            // JR-T-063: the could-stop verdict over the candidates no visible reason cleared (a reason read beyond their rear)
            EaseShort = false;
            if (CarryOnMode) { FinishCarryOn(); return; }
            if (!CouldStop || !LookPastOn || Blocked) return;
            float need = Needed + (EaseExtra > 0f ? EaseExtra : 0f);
            for (int k = 0; k < m_CandN; k++)
            {
                GetCandidate(k, out float r, out float p, out float cr, out int ci, out int cv, out float tr);
                if (m_HasReason && r < m_ReasonFar) { EaseReasoned++; continue; }
                if (p < EaseRoom) { EaseRoom = p; EaseIndex = ci; EaseVersion = cv; EaseCredit = cr; EaseTravel = tr; }
            }
            EaseShort = EaseRoom < need;
        }

        /// <summary>
        /// JR-T-088 step 3b: the carry-on verdict (Core <see cref="CarryOn.Decide{T}"/> over what the scan read, up to the sight
        /// edge or the end of the known path read). Go: room (<see cref="HasRoom"/>). Ease: <see cref="EaseShort"/> with the
        /// deciding vehicle as the leader (BoxEase, the 3.4 cap). Wait: blocked by the deciding vehicle
        /// (<see cref="LookPastRefusal.CarryOnShort"/> when its stop point is packed from known facts, else
        /// <see cref="LookPastRefusal.CarryOnUnknown"/>). <see cref="EaseExtra"/> (the car is easing for this box) keeps it
        /// easing while the stop point is short of Needed + EaseExtra (hysteresis, as JR-T-063; JR-T-088 4e: EaseExtra capped
        /// at <see cref="BoxEase.LiftMargin"/>, <see cref="CarryOnEaseExtra"/>).
        /// </summary>
        private void FinishCarryOn()
        {
            if (Blocked) return;
            float sightEnd = SightLeft;
            if (m_HasReadTo && m_ReadTo < sightEnd) sightEnd = m_ReadTo > 0f ? m_ReadTo : 0f;
            if (sightEnd == float.MaxValue) sightEnd = SightMetres;   // JR-T-088 4e item 7: the player's sight setting, not the fixed default
            m_Feed.Build(m_ZoneS, m_ZoneE, m_ZoneK, sightEnd);
            CarryOnScene scene = default;   // the ZebraSections lint: no 'new' in this file
            scene.SightEnd = sightEnd; scene.WalkingPace = WalkingPace; scene.Margin = 0f; scene.XLength = Needed;
            scene.XItemStart = 0; scene.XItemCount = m_Feed.SharedCount;   // JR-T-088 step 4a: x reads only the shared items
            CarryOnResult r = CarryOn.Decide(in scene, ref m_Feed);
            CarryOnVerdict verdict = r.Verdict;
            float extra = CarryOnEaseExtra(EaseExtra);   // JR-T-088 4e: the hysteresis is at most BoxEase.LiftMargin
            if (verdict == CarryOnVerdict.Go && !r.Unlimited && r.Decider >= 0 && extra > 0f && r.Stop < Needed + extra
                && m_Feed.GetVehicle(r.Decider).Speed > StopPoint.StandingSpeed)
                verdict = CarryOnVerdict.Ease;
            CarryOnRan = true; CarryOnVerdict = verdict; CarryOnReason = r.Reason; CarryOnStopKnown = r.StopKnown; CarryOnStop = r.Stop;
            if (verdict == CarryOnVerdict.Go) return;
            m_Feed.Name(r.Decider, out int di, out int dv);
            if (verdict == CarryOnVerdict.Ease)
            {
                EaseShort = true;
                EaseIndex = di; EaseVersion = dv;
                EaseCredit = m_Feed.GetVehicle(r.Decider).BrakingCredit;
                EaseRoom = r.Stop;
                EaseTravel = 0f;
                return;
            }
            Blocked = true; BlockerIndex = di; BlockerVersion = dv;
            Refusal = (byte)(r.StopKnown ? LookPastRefusal.CarryOnShort : LookPastRefusal.CarryOnUnknown);
            // JR-T-088 step 3d: the why readout's room short by (MinRoomPredicted) is the decider's stop point
            if (r.Stop < m_MinPred) { m_MinPred = r.Stop; m_MinPredIndex = di; m_MinPredVersion = dv; m_MinPredQueued = false; }
        }

        /// <summary>
        /// JR-T-088 step 4 (Systems feed): the vehicle named <paramref name="index"/> / <paramref name="version"/> (already read)
        /// leaves the car's path at <paramref name="leaveAt"/> (scan m); its own-path items follow (<see cref="FeedOwn"/>). False =
        /// not read / not carry-on mode.
        /// </summary>
        public bool FeedLeave(int index, int version, float leaveAt)
        {
            if (!CarryOnMode) return false;
            int slot = m_Feed.FindCar(index, version);
            if (slot < 0) return false;
            m_Feed.SetLeave(slot, leaveAt);
            return true;
        }

        /// <summary>
        /// JR-T-089 item 3c (Systems feed): that leaving vehicle's own path comes back onto the car's path at own scan m
        /// <paramref name="ownAt"/> = the car's scan m <paramref name="xAt"/>; it reads the car's shared items from there (never
        /// fed twice) until <see cref="FeedLeaveAgain"/>. False = not fed (not carry-on mode, not read / not leaving, bad order,
        /// or the rejoin store full: F4, its path from ownAt counts as hidden; the caller stops its walk).
        /// </summary>
        public bool FeedRejoin(int index, int version, float ownAt, float xAt)
        {
            if (!CarryOnMode) return false;
            int slot = m_Feed.FindCar(index, version);
            return slot >= 0 && m_Feed.AddRejoin(slot, ownAt, xAt);
        }

        /// <summary>JR-T-089 item 3c: that rejoined vehicle leaves the car's path again at own scan m <paramref name="ownAt"/>; own items follow.</summary>
        public bool FeedLeaveAgain(int index, int version, float ownAt)
        {
            if (!CarryOnMode) return false;
            int slot = m_Feed.FindCar(index, version);
            return slot >= 0 && m_Feed.LeaveAgain(slot, ownAt);
        }

        /// <summary>JR-T-088 step 4: an item on that vehicle's own path past its leave point (scan m along its own path).</summary>
        public bool FeedOwn(int index, int version, CarryOnItem item)
        {
            if (!CarryOnMode) return false;
            int slot = m_Feed.FindCar(index, version);
            return slot >= 0 && m_Feed.AddOwn(slot, item);
        }

        /// <summary>
        /// JR-T-089 item 3b: an exit / entrance yellow box band on a ROAD lane of that vehicle's own path past its leave point,
        /// clipped to the stretch exactly as <see cref="NoStopOnLane"/> clips x's bands: band <paramref name="s"/> ..
        /// <paramref name="e"/> and stretch <paramref name="startD"/> .. <paramref name="endD"/> in driving offsets of a lane of
        /// <paramref name="laneLength"/> m whose stretch starts at scan m <paramref name="baseS"/> along the own path. Fed as a
        /// Box item (looked past like any box). True = fed or nothing to feed (the band lies off the stretch); false = not fed
        /// (not carry-on mode, the vehicle not read, the own pool full: F4, counted).
        /// </summary>
        public bool FeedOwnBand(int index, int version, float s, float e, float startD, float endD, float laneLength, float baseS)
        {
            if (!(e > startD) || !(s < endD)) return true;
            float a = baseS + ((s > startD ? s : startD) - startD) * laneLength;
            float b = baseS + ((e < endD ? e : endD) - startD) * laneLength;
            return FeedOwn(index, version, CarryOnItem.BoxAt(a, b));
        }

        /// <summary>
        /// JR-T-089 item 3a (Systems feed): a vehicle standing / driving on the OWN path of the leaving vehicle named
        /// <paramref name="ownerIndex"/> / <paramref name="ownerVersion"/>, past its leave point (<paramref name="rear"/> in scan m
        /// along that path, placed as the shared scan places vehicles). Its speed is its real current speed (NaN -> 0, as
        /// <see cref="FeedSpeed"/>). Within the feed's vehicle cap (F4: a cap hit counts as hidden). False = not fed (not carry-on
        /// mode, owner not leaving, beyond the sight edge, already read, cap full).
        /// </summary>
        public bool FeedOwnCar(int ownerIndex, int ownerVersion, float rear, float len, float credit, float speed, bool seen, int index, int version)
        {
            if (!CarryOnMode || rear > SightLeft) return false;
            int slot = m_Feed.FindCar(ownerIndex, ownerVersion);
            if (slot < 0) return false;
            int had = m_Feed.FindCar(index, version);
            if (had >= 0)   // read already: a further part of the last own-path vehicle (an artic) stretches it
            {
                if (had == m_Feed.CarCount - 1 && m_Feed.CarAt(had).OwnPath == slot + 1) m_Feed.ExtendLast(index, version, rear + len);
                return false;
            }
            return m_Feed.AddOwnCar(slot, rear, len, credit, FeedSpeed(speed), seen, index, version);
        }

        /// <summary>JR-T-088 step 4: an item on the car's own path every vehicle following it reads (a hidden span).</summary>
        public bool FeedShared(CarryOnItem item) => CarryOnMode && m_Feed.AddShared(item);

        /// <summary>
        /// JR-T-088 step 4c: the road point at <paramref name="run"/>.Next read by the sight module (<paramref name="why"/> =
        /// SightView.PointSeen). A point under a vehicle read so far on the same path (the car's, or JR-T-089 3a the vehicle's
        /// own path) is known (it stands there); a run of hidden points goes to the feed as a Hidden span (shared, or on the vehicle
        /// <paramref name="index"/> / <paramref name="version"/>'s own path). Beyond the radius: the run ends there.
        /// </summary>
        public void RoadPoint(ref HiddenRun run, byte why, bool own, int index, int version)
        {
            if (why == SightView.Beyond) { RoadEnd(ref run, run.Next, own, index, version); return; }
            bool hidden = why == SightView.HiddenByVehicle || why == SightView.HiddenByBuilding;
            if (hidden && (own ? m_Feed.CoversOwn(m_Feed.FindCar(index, version), run.Next) : m_Feed.Covers(run.Next))) hidden = false;   // JR-T-089 3a: own path too
            if (run.Point(hidden, out CarryOnItem span)) FeedSpan(span, own, index, version);
        }

        /// <summary>JR-T-088 step 4c: sampling along <paramref name="run"/>'s path ends at <paramref name="end"/> (scan m): an open hidden run is fed.</summary>
        public void RoadEnd(ref HiddenRun run, float end, bool own, int index, int version)
        {
            if (run.Close(end, out CarryOnItem span)) FeedSpan(span, own, index, version);
        }

        /// <summary>JR-T-088 step 4c: the point budget ran out before <paramref name="end"/>: the rest of that road is hidden.</summary>
        public void RoadCut(ref HiddenRun run, float end, bool own, int index, int version)
        {
            RoadPointsCut++;
            if (run.Cut(end, out CarryOnItem span)) FeedSpan(span, own, index, version);
        }

        /// <summary>JR-T-088 step 4c (probe): hidden spans fed (shared + own) and point budgets cut.</summary>
        public int RoadSpansFed, RoadPointsCut;

        private void FeedSpan(CarryOnItem span, bool own, int index, int version)
        {
            if (own ? FeedOwn(index, version, span) : FeedShared(span)) RoadSpansFed++;
        }

        /// <summary>JR-T-088 step 4 (tests / probe): the carry-on feed as read so far.</summary>
        public readonly CarryOnFeed Feed => m_Feed;
        /// <summary>JR-T-089: the feed by reference (no copy of the large struct; read-only).</summary>
        public static ref readonly CarryOnFeed FeedOf(ref RoomScan scan) => ref scan.m_Feed;

        /// <summary>JR-T-088: a vehicle the sight tests hid (not seen by the car), still on its path within the sight distance: CarryOn reads it for the vehicles behind it.</summary>
        private void FeedHidden(float rear, float len, float credit, float speed, float stop, int index, int version)
        {
            if (!CarryOnMode || rear > SightLeft) return;
            m_Feed.AddCar(rear, len, credit, FeedSpeed(speed), false, index, version);
        }

        /// <summary>JR-T-088 step 4e (why-note): vehicles and lights the carry-on feed dropped at its caps (16 vehicles: the rest read as hidden; 4 lights).</summary>
        public readonly int FeedCapHits => m_Feed.CarsDropped + m_Feed.LightsDropped;

        /// <summary>JR-T-088 step 4e: the carry-on hysteresis that may turn Go into Ease: <paramref name="easeExtra"/>, 0 .. <see cref="BoxEase.LiftMargin"/>.</summary>
        public static float CarryOnEaseExtra(float easeExtra) => !(easeExtra > 0f) ? 0f : (easeExtra < BoxEase.LiftMargin ? easeExtra : BoxEase.LiftMargin);

        /// <summary>
        /// JR-T-088 step 4e (owner ruling): the speed CarryOn reads (m/s) is the vehicle's real current speed (Stage2: its
        /// Moving forward speed). The feed carries no speed history (Speed1 / Speed2 NaN), so it never counts as speeding up:
        /// at or below walking pace -> NOT YES, above -> its front decides (CarryOn.SlowSelf). Only a call with no speed at all
        /// (NaN: a light's stop line, a speed-less offline call) counts as standing (0); the predicted stop travel is not used.
        /// </summary>
        public static float FeedSpeed(float speed) => !float.IsNaN(speed) ? speed : 0f;

        /// <summary>JR-T-063: a stop point (standing / braking vehicle or queue, red stop line) read at <paramref name="rear"/>: a visible reason for every vehicle behind it.</summary>
        private void NoteReason(float rear)
        {
            if (!m_HasReason || rear > m_ReasonFar) m_ReasonFar = rear;
            m_HasReason = true;
        }

        /// <summary>
        /// JR-T-063: a vehicle that carries on, read at <paramref name="rear"/> with braking credit <paramref name="credit"/>: if no
        /// reason is read beyond it, it could stop at rear + credit; the vehicles read before it pack behind that point.
        /// JR-T-071: moving at <paramref name="speed"/>, it also travels speed x <see cref="EaseTravelTime"/> while the car drives up
        /// to its line (<see cref="BoxEase.TravelCredit"/>; NaN speed or no travel time = 1.10.0).
        /// </summary>
        private void AddCandidate(float rear, float credit, float speed, int index, int version)
        {
            EaseCandidates++;
            float travel = BoxEase.TravelCredit(speed, EaseTravelTime);
            float at = rear + (credit > 0f ? credit : 0f) + travel;
            float pred = at - m_Occupied;
            if (m_ZoneS.Count > 0)
            {
                float packed = PackedRoom(at, out _);
                if (packed < pred) pred = packed;
            }
            int slot = m_CandN;
            if (slot >= MaxCandidates)
            {
                // full: the least binding candidate gives way
                slot = -1;
                float worst = pred;
                for (int k = 0; k < MaxCandidates; k++)
                {
                    GetCandidate(k, out _, out float p, out _, out _, out _, out _);
                    if (p > worst) { worst = p; slot = k; }
                }
                if (slot < 0) return;
            }
            else m_CandN++;
            switch (slot)
            {
                case 0: m_C0Rear = rear; m_C0Pred = pred; m_C0Credit = credit; m_C0Index = index; m_C0Version = version; m_C0Travel = travel; break;
                case 1: m_C1Rear = rear; m_C1Pred = pred; m_C1Credit = credit; m_C1Index = index; m_C1Version = version; m_C1Travel = travel; break;
                case 2: m_C2Rear = rear; m_C2Pred = pred; m_C2Credit = credit; m_C2Index = index; m_C2Version = version; m_C2Travel = travel; break;
                default: m_C3Rear = rear; m_C3Pred = pred; m_C3Credit = credit; m_C3Index = index; m_C3Version = version; m_C3Travel = travel; break;
            }
        }

        private readonly void GetCandidate(int k, out float rear, out float pred, out float credit, out int index, out int version, out float travel)
        {
            switch (k)
            {
                case 0: rear = m_C0Rear; pred = m_C0Pred; credit = m_C0Credit; index = m_C0Index; version = m_C0Version; travel = m_C0Travel; return;
                case 1: rear = m_C1Rear; pred = m_C1Pred; credit = m_C1Credit; index = m_C1Index; version = m_C1Version; travel = m_C1Travel; return;
                case 2: rear = m_C2Rear; pred = m_C2Pred; credit = m_C2Credit; index = m_C2Index; version = m_C2Version; travel = m_C2Travel; return;
                default: rear = m_C3Rear; pred = m_C3Pred; credit = m_C3Credit; index = m_C3Index; version = m_C3Version; travel = m_C3Travel; return;
            }
        }

        /// <summary>
        /// JR-T-063f (review 5): a read past 1.7.0's reach (<see cref="ReasonOnly"/>): a vehicle the driver sees (the same sight
        /// tests as a full read: beyond the sight edge, hidden by a vehicle or a building = not read) that stands / stops, or a
        /// red stop line, is a visible reason for the candidates behind it; a blocking vehicle keeps blocking the view. Nothing
        /// else is touched (no room, no packing, no evidence, no counters).
        /// </summary>
        private void ReasonRead<TB, TM>(float rear, int index, int version, float stop, int part, int whole, bool blocks, bool fixedObstacle, in VehicleBox box,
            ref TB buildings, ref TM moving) where TB : struct, ISightTest where TM : struct, IMovingSight
        {
            m_GroupOpen = false;
            if (rear > SightLeft) return;
            if (!fixedObstacle)
            {
                if (HasEye)
                {
                    byte why = Sight.Look(ref buildings, ref moving, box, index, version, whole, out _, out _);
                    if (blocks) Sight.AddBlocker(box, index, version, part);
                    if (why != SightView.Seen) return;
                }
                else if (HiddenFor(index, version, whole)) return;
                else if (blocks) Hide(index, version, part);
            }
            if (fixedObstacle || stop < StopPoint.CarriesOn) NoteReason(rear);
        }

        /// <summary>
        /// JR-T-063: a candidate with no reason read beyond it yet is short of the room: the scan must read on to the sight edge
        /// (a reason further on would clear it), not stop at the packed reach.
        /// </summary>
        private readonly bool CandidatePending()
        {
            if (!CouldStop || CarryOnMode) return false;
            float need = Needed + (EaseExtra > 0f ? EaseExtra : 0f);
            for (int k = 0; k < m_CandN; k++)
            {
                GetCandidate(k, out float r, out float p, out _, out _, out _, out _);
                if (p < need && !(m_HasReason && r < m_ReasonFar)) return true;
            }
            return false;
        }

        /// <summary>
        /// JR-T-022: a cut of the sight <paramref name="at"/> metres past the window start (along the path): where the path
        /// leaves the sight radius (JR-T-022b) or the end of the path read; the next junction on the path only when the
        /// driver's position is not known (JR-T-022d / JR-T-040: otherwise buildings are tested on the straight line to each
        /// vehicle by the sight module, <see cref="SightView.Look{TB,TM}"/>). The
        /// look-past does not count on room beyond it.
        /// </summary>
        public void LimitSight(float at)
        {
            if (LookPastOn && at < SightLeft) SightLeft = at > 0f ? at : 0f;
        }

        /// <summary>JR-T-022: the car has room only thanks to the look-past (after <see cref="FinishLookPast"/>; probe counter).</summary>
        public readonly bool AdmittedByLookPast => LookPastOn && !Blocked && LookPastUsed;

        /// <summary>
        /// 0.4.2 (JR-T-010): a vehicle that is ahead of the car INSIDE the box (or entrance band) it wants to clear, on its
        /// own path: it leaves the box into the same exit, so it takes exit room first (its length + <see cref="Spacing"/>)
        /// and can never give room itself (no block test, no credit: it has not left the box yet).
        /// </summary>
        public void AddQueued(float length)
        {
            if (Blocked || ReasonOnly) return;
            m_Occupied += (length > 0f ? length : 0f) + Spacing;
            m_Queued += (length > 0f ? length : 0f) + Spacing;
            if (LookPastOn) PushPack((length > 0f ? length : 0f) + Spacing);   // JR-T-029: it packs behind a blocker too
            Obstacles++;
        }

        /// <summary>
        /// 0.4.1 (JR-T-009-r, review finding 2): a further zebra (another node, e.g. a mid-block crossing after a short
        /// edge) starts inside the room window: the car must not stop on it either, so the room is needed past its end
        /// (<paramref name="zebraEnd"/>, metres from the section end): Needed = zebraEnd + whole length + margin. Vehicles
        /// already added are judged again against the new need (their room does not depend on it).
        /// </summary>
        public void ExtendPast(float zebraEnd)
        {
            if (ReasonOnly) return;   // JR-T-063f: past 1.7.0's reach the room need is frozen
            float n = zebraEnd + m_Base;
            if (!(n > Needed)) return;
            Needed = n;
            Extensions++;
            if (LookPastOn)
            {
                // JR-T-022: the vehicles read so far are judged again on their look-past room
                if (Blocked) return;
                if (m_MinPred < Needed)
                {
                    Blocked = true; BlockerIndex = m_MinPredIndex; BlockerVersion = m_MinPredVersion;
                    if (m_MinPredQueued) Refusal = (byte)LookPastRefusal.FollowedStops;   // JR-T-055: a followed vehicle stops short of the further box's end
                }
                // JR-T-029 (owner rule 2): no sight test on the room's end (nothing slow within sight = unblocked)
                else if (m_MinRoom < Needed) LookPastUsed = true;
                return;
            }
            if (m_MinRoom < Needed && !Blocked) { Blocked = true; BlockerIndex = m_MinIndex; BlockerVersion = m_MinVersion; }
        }

        /// <summary>0.4.1 (JR-T-009-r): a further zebra inside the room window has people on it: no room.</summary>
        public void Block() => Blocked = true;

        /// <summary>0.4.9 (G15b): a vehicle standing across the path (turning into / out of a driveway): no room, naming it.</summary>
        public void BlockBy(int index, int version)
        {
            if (Blocked) return;
            Blocked = true;
            BlockerIndex = index;
            BlockerVersion = version;
        }

        /// <summary>
        /// 0.4.10 (owner, chains of boxes) with JR-T-057: a vehicle queued ahead STANDING (under 0.5 m/s) in a box room test:
        /// no room now, naming it (<see cref="BlockBy"/>). With the look-past on and the vehicle in the box (<see cref="BoxStart"/>;
        /// <paramref name="rear"/> NaN = not known: in the box) it is also evidence (Core <see cref="ProvedBlocked"/>).
        /// </summary>
        public void BlockByQueued(int index, int version, float rear, float length)
        {
            if (Blocked || ReasonOnly) return;
            if (LookPastOn && QueuedInBox(rear, length)) NoteEvidence(index, version);
            BlockBy(index, version);
        }

        /// <summary>
        /// 0.4.1 (JR-T-009-r): a further zebra on the path from <paramref name="start"/> to <paramref name="end"/> (metres
        /// from the section end). Inside the window (it starts before the room needed so far ends): people on it block,
        /// else the room is needed past it. Returns true when it was inside the window.
        /// </summary>
        public bool FurtherZebra(float start, float end, bool people)
        {
            if (Blocked || ReasonOnly || !(start < Needed)) return false;
            if (people) Block();
            else ExtendPast(end);
            return true;
        }

        /// <summary>
        /// The scan can stop: blocked, or the path read so far (from the section end) is long enough that no vehicle
        /// further on can take the room (rear &gt;= this length means room &gt;= Needed).
        /// </summary>
        /// <summary>
        /// 0.4.10 (sweep): how far past the window start the car may end up standing when it has room: the vehicles queued
        /// ahead of it (inside the box / before its line) plus its own room. 0.4.10 chains fix: vehicles PAST the box do not
        /// widen it (the car stops behind them, never beyond their current rear: they only move on). Further boxes / lights starting before this matter (JRWholeJunction
        /// .FurtherBoxes).
        /// </summary>
        public readonly float Reach => Needed + m_Queued;

        /// <summary>0.4.10 (chains): the length + spacing of the vehicles queued ahead INSIDE the box (AddQueued) only; vehicles
        /// past the box are judged by their position (Add) and never widen the reach.</summary>
        private float m_Queued;

        public bool Done(float pathRead)
        {
            if (Blocked) return true;
            if (!LookPastOn) return pathRead >= Needed + m_Occupied;
            // JR-T-029: nothing beyond the sight is read; a blocker past the packed reach (no-stop zones skipped) leaves the room
            if (pathRead >= SightLeft) return true;
            // JR-T-088: CarryOn reads on to the sight edge (a stop point far ahead decides the vehicles behind it); a full feed ends it
            if (CarryOnMode) return m_Feed.Overflow;
            if (!ReasonOnly && pathRead < PackedReach()) return false;
            // JR-T-063: while a short could-stop candidate waits for a visible reason, read on to the sight edge; JR-T-063f (review
            // 5): reasons only from here (ReasonOnly: what 1.7.0 never read cannot change its verdict)
            if (CandidatePending()) { ReasonOnly = true; return false; }
            return true;
        }

        /// <summary>
        /// The verdict. When the car's known path ends before the scan is done (no more navigation lanes, a non-road
        /// lane such as a parking or building entrance, or the lane cap) the unknown rest counts as free: the car's own
        /// destination lies there and holding for it could hold forever.
        /// </summary>
        public readonly bool HasRoom => !Blocked;
    }

    /// <summary>
    /// JR-T-022d / JR-T-040: the straight 2D line from (ax, az) (the driver's eye) to (bx, bz) crosses no building footprint
    /// (a footprint holding the eye does not count). The job tests the game's buildings (Stage2/JRSight.cs), the tests a list
    /// of boxes. JR-T-049: each footprint inset by <paramref name="inset"/> m on every side by the module's one rule
    /// (Core SightView.BuildingShadow). Burst: used only as a generic struct constraint.
    /// </summary>
    public interface ISightTest
    {
        bool LineClear(float ax, float az, float bx, float bz, float inset);
    }

    /// <summary>
    /// JR-T-040: a vehicle's footprint in the horizontal plane: its object bounds (the prefab's ObjectGeometryData, x / z)
    /// placed at (X, Z) with its local +z axis along (Fx, Fz) (the Transform), as SightLine.SegmentHitsBox takes a building's.
    /// Valid = known (a default box never blocks and is never tested). BuildingHidden = offline tests' stand-in for a building
    /// on the sight lines (the non-generic RoomScan.Add; the job asks the sight module with the static search tree instead).
    /// </summary>
    public struct VehicleBox
    {
        public float X, Z, Fx, Fz, MinX, MaxX, MinZ, MaxZ;
        public bool Valid;
        public bool BuildingHidden;

        public static VehicleBox At(float x, float z, float fx, float fz, float minX, float maxX, float minZ, float maxZ)
        {
            VehicleBox b = default;
            b.X = x; b.Z = z; b.Fx = fx; b.Fz = fz; b.MinX = minX; b.MaxX = maxX; b.MinZ = minZ; b.MaxZ = maxZ; b.Valid = true;
            return b;
        }

        /// <summary>The middle of its rear edge (the point the sight line goes to: the part nearest the driver following it).</summary>
        public readonly void Rear(out float x, out float z)
        {
            float fx = Fx, fz = Fz, n = fx * fx + fz * fz;
            if (n > 1e-12f) { n = 1f / (float)System.Math.Sqrt(n); fx *= n; fz *= n; }
            else { fx = 0f; fz = 1f; }
            float cx = 0.5f * (MinX + MaxX);
            // local +x (right) of a yaw rotation in the game's left-handed frame: (fz, -fx), as SightLine.SegmentHitsBox
            x = X + fx * MinZ + fz * cx;
            z = Z + fz * MinZ - fx * cx;
        }

        /// <summary>JR-T-045 (ruling 5): the middle of its front edge (the other end a sight line may reach; also the eye of the deciding vehicle).</summary>
        public readonly void Front(out float x, out float z)
        {
            float fx = Fx, fz = Fz, n = fx * fx + fz * fz;
            if (n > 1e-12f) { n = 1f / (float)System.Math.Sqrt(n); fx *= n; fz *= n; }
            else { fx = 0f; fz = 1f; }
            float cx = 0.5f * (MinX + MaxX);
            x = X + fx * MaxZ + fz * cx;
            z = Z + fz * MaxZ - fx * cx;
        }
    }

    /// <summary>JR-T-040: up to <see cref="RoomScan.MaxBlockers"/> blocking footprints with their names (fixed fields, no allocation).</summary>
    public struct BlockerSet
    {
        private VehicleBox m_B0, m_B1, m_B2, m_B3, m_B4, m_B5, m_B6, m_B7;
        private int m_I0, m_I1, m_I2, m_I3, m_I4, m_I5, m_I6, m_I7;
        private int m_V0, m_V1, m_V2, m_V3, m_V4, m_V5, m_V6, m_V7;
        /// <summary>JR-T-061s: each slot's size tier (Core VehicleTier), 8 bits per slot.</summary>
        private ulong m_Tiers;
        public int Count;

        public void Add(in VehicleBox b, int index, int version) => Add(b, index, version, VehicleTier.Large);

        /// <summary>JR-T-061s: with the footprint's size tier.</summary>
        public void Add(in VehicleBox b, int index, int version, int tier)
        {
            if (Count >= 8) return;
            Set(Count, b, index, version, tier);
            Count++;
        }

        /// <summary>JR-T-045: replaces slot <paramref name="k"/> (nearest-first cap, Core SightView.AddBlocker).</summary>
        public void Set(int k, in VehicleBox b, int index, int version) => Set(k, b, index, version, VehicleTier.Large);

        /// <summary>JR-T-061s: with the footprint's size tier.</summary>
        public void Set(int k, in VehicleBox b, int index, int version, int tier)
        {
            switch (k)
            {
                case 0: m_B0 = b; m_I0 = index; m_V0 = version; break;
                case 1: m_B1 = b; m_I1 = index; m_V1 = version; break;
                case 2: m_B2 = b; m_I2 = index; m_V2 = version; break;
                case 3: m_B3 = b; m_I3 = index; m_V3 = version; break;
                case 4: m_B4 = b; m_I4 = index; m_V4 = version; break;
                case 5: m_B5 = b; m_I5 = index; m_V5 = version; break;
                case 6: m_B6 = b; m_I6 = index; m_V6 = version; break;
                case 7: m_B7 = b; m_I7 = index; m_V7 = version; break;
                default: return;
            }
            int sh = 8 * k;
            m_Tiers = (m_Tiers & ~(0xFFUL << sh)) | ((ulong)(byte)tier << sh);
        }

        public readonly void Get(int k, out VehicleBox b, out int index, out int version) => Get(k, out b, out index, out version, out _);

        /// <summary>JR-T-061s: with the footprint's size tier.</summary>
        public readonly void Get(int k, out VehicleBox b, out int index, out int version, out int tier)
        {
            tier = (int)((m_Tiers >> (8 * (k & 7))) & 0xFF);
            switch (k)
            {
                case 0: b = m_B0; index = m_I0; version = m_V0; return;
                case 1: b = m_B1; index = m_I1; version = m_V1; return;
                case 2: b = m_B2; index = m_I2; version = m_V2; return;
                case 3: b = m_B3; index = m_I3; version = m_V3; return;
                case 4: b = m_B4; index = m_I4; version = m_V4; return;
                case 5: b = m_B5; index = m_I5; version = m_V5; return;
                case 6: b = m_B6; index = m_I6; version = m_V6; return;
                default: b = m_B7; index = m_I7; version = m_V7; return;
            }
        }
    }

    /// <summary>0.4.2: order keys of a list read in an order of its own (float.MaxValue = skip the entry).</summary>
    public interface IOrderKeys
    {
        int Count { get; }
        float Key(int i);
    }

    /// <summary>
    /// 0.4.2 (JR-T-010, after the live 0.4.1 probe: "lane objects out of curve order" 2-4 per window): reads a list in
    /// ascending key order whatever its storage order, without allocation (selection: each call one pass over the list;
    /// the room scan stops after a few vehicles). The game sorts a lane's LaneObject buffer by m_CurvePosition.y, which
    /// for a driving car is its reservation look-ahead (position + braking distance, capped at its target), not where it
    /// is (m_CurvePosition.x), so the buffer is not in path order when a faster car follows a slower one or a car's
    /// target lies short of the lane end; <see cref="RoomScan"/> needs path order (Stage2/JRWholeJunction.cs ScanLane).
    /// </summary>
    public static class ScanOrder
    {
        /// <summary>
        /// The index with the smallest key after (<paramref name="lastKey"/>, <paramref name="lastIndex"/>) (ties by
        /// index); -1 when none is left. Start with float.MinValue, -1.
        /// </summary>
        public static int Next<T>(ref T keys, float lastKey, int lastIndex) where T : struct, IOrderKeys
        {
            int best = -1;
            float bestKey = float.MaxValue;
            for (int i = 0; i < keys.Count; i++)
            {
                float k = keys.Key(i);
                if (!(k < float.MaxValue)) continue;
                if (k < lastKey || (k == lastKey && i <= lastIndex)) continue;
                if (k < bestKey) { best = i; bestKey = k; }
            }
            return best;
        }

        /// <summary>The list is stored in ascending key order (skipped entries ignored): the probe counter.</summary>
        public static bool InOrder<T>(ref T keys, bool reversed = false) where T : struct, IOrderKeys
        {
            // JR-T-010-r: a lane driven inverse reads the buffer from its end (the game keeps it ascending by curve offset).
            float prev = float.MinValue;
            for (int n = 0; n < keys.Count; n++)
            {
                int i = reversed ? keys.Count - 1 - n : n;
                float k = keys.Key(i);
                if (!(k < float.MaxValue)) continue;
                if (k < prev) return false;
                prev = k;
            }
            return true;
        }
    }
}
