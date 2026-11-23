namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-045 (1.6.0-gap, owner rulings 23 Nov 2026): the ONE sight module. Every reader of other vehicles that the driver
    /// has to SEE asks it one question: "is this target seen from this eye?" The yellow box look-past (Core RoomScan) and every
    /// give-way decision (the whole-junction gap on conflicting and feeding lanes, building exits / entries) use it; no caller
    /// keeps sight, radius or occlusion code of its own ("don't make each discretion for each case").
    ///
    /// The rule, the same for every caller:
    /// - The eye is the deciding vehicle's FRONT TIP (owner, 23 Nov: the front centre of its own footprint, <see cref="FrontTip"/>).
    /// - The driver sees <see cref="Radius"/> metres around the eye (setting A1 "Driver's sight distance", straight line, x / z).
    /// - A target vehicle is tested with sight lines to its FRONT and to its REAR (ruling 5): SEEN when some end lies within
    ///   the radius and its line is clear; HIDDEN only when every end within the radius is blocked; BEYOND SIGHT when no end
    ///   lies within it. Hidden or beyond = not read at all (ruling 3).
    /// - What blocks a line (ruling 4, "gap"): every vehicle of the blocking class (setting A3: SizeClass Large, or every vehicle)
    ///   anywhere around the eye, on the car's route or not (the caller's <see cref="IMovingSight"/>: the game's moving-object
    ///   search tree in the job), the footprints the caller keeps (<see cref="AddBlocker"/>, nearest first) and buildings (the
    ///   caller's <see cref="ISightTest"/>: the game's static search tree, lot boxes, each inset by the setting "Building shadow
    ///   inset" by <see cref="BuildingShadow"/>, JR-T-049). The eye's own vehicle and the target's own
    ///   elements (an articulated vehicle, named by one controller) never block; a footprint that holds the eye never blocks
    ///   (<see cref="SightLine.SightBlocked"/>).
    /// - Signal-blind (ruling 6): the module knows nothing about lights; callers keep the existing signal facts.
    /// - No eye: every target counts as seen (the stock reading); the box keeps its path-order fallback (a caller fallback).
    ///
    /// Test order per line, cheapest first, stopping at the first hit: kept footprints, the moving tree, buildings. Burst-safe:
    /// fixed fields, no allocation, generic struct sources.
    /// </summary>
    public struct SightView
    {
        /// <summary>Most footprints kept per view (nearest the eye first; a farther one is replaced by a nearer one).</summary>
        public const int MaxBlockers = 8;

        /// <summary>Verdicts (also the why-slowed "hidden" kinds).</summary>
        public const byte Seen = 0, Beyond = 1, HiddenByVehicle = 2, HiddenByBuilding = 3;

        /// <summary>
        /// JR-T-049 (review F1): a road POINT whose moving-vehicle walk ran out of the car-update's budget (the moving search
        /// was cut short and found nothing): not known to be clear, so <see cref="PointLook{TB,TM,TE}"/> treats it as hidden (the
        /// cautious side for the box cap: the carry-on credit ends there). A target VEHICLE's line cut short reads clear (the
        /// cautious side for give-way and box targets: the target is read, as stock).
        /// </summary>
        public const byte HiddenUnread = 4;

        /// <summary>
        /// Test switch (no setting): true = the 1.6.0-cap reading, one sight line to the target's REAR only. The digest's "either
        /// end" verdict flips are measured against it. Default false (ruling 5: front and rear).
        /// </summary>
        public bool RearOnly;

        /// <summary>
        /// Test switch (no setting): true = the 1.6.0-cap footprint cap, the FIRST <see cref="MaxBlockers"/> footprints offered
        /// are kept (path order); false (default) = the nearest to the eye.
        /// </summary>
        public bool KeepFirst;

        /// <summary>The sight radius (m) around the eye (setting A1).</summary>
        public float Radius;

        /// <summary>Setting A3: every vehicle blocks the view (false = SizeClass Large only).</summary>
        public bool AllBlock;

        /// <summary>
        /// JR-T-049 (owner ruling 23 Nov 2026, setting "Building shadow inset"): every building footprint used for sight is
        /// inset by this many metres on every side (<see cref="BuildingShadow"/>); 0 = the full lot. Box and give-way alike.
        /// </summary>
        public float BuildingInset;

        private bool m_Eye;
        private float m_EyeX, m_EyeZ;
        private int m_SelfIndex, m_SelfVersion;
        private BlockerSet m_Blockers;

        // ---- counters (profile, tests, why slowed) ----
        /// <summary>Targets asked (<see cref="Look{TB,TM}"/>).</summary>
        public int Asked;
        /// <summary>Sight lines tested (one per target end within the radius, until one is clear; one per point).</summary>
        public int Lines;
        /// <summary>Building line tests asked (only for lines no vehicle blocks).</summary>
        public int BuildingTests;
        /// <summary>Moving-object line tests asked (only for lines no kept footprint blocks).</summary>
        public int MovingTests;
        /// <summary>Verdicts: not seen because beyond the radius / hidden by a vehicle / hidden by a building.</summary>
        public int BeyondCount, HiddenVehicleCount, HiddenBuildingCount;
        /// <summary>Footprints offered with every slot full (the cap acted: one was refused or replaced).</summary>
        public int BlockerCapHits;
        /// <summary>JR-T-049 (review F1): lines whose moving-vehicle walk ran out of budget without a hit (target lines: read as clear; points: hidden).</summary>
        public int BudgetCuts;
        /// <summary>The vehicle that hid the first target hidden by a vehicle (0 / 0 = none).</summary>
        public int FirstOccluderIndex, FirstOccluderVersion;

        /// <summary>A view with the radius and the blocking class; no eye yet (everything seen).</summary>
        public static SightView Begin(float radius, bool allBlock)
        {
            SightView v = default;
            v.Radius = radius;
            v.AllBlock = allBlock;
            return v;
        }

        /// <summary>
        /// JR-T-049: a view with the job's tuning (Core LookTuning: A1 radius, A3 blocking class, the building shadow inset);
        /// the one constructor of the box view and the give-way view.
        /// </summary>
        public static SightView Begin(int tuning)
        {
            SightView v = Begin(LookTuning.SightMetres(tuning), LookTuning.AllVehiclesBlock(tuning));
            v.BuildingInset = LookTuning.BuildingInset(tuning);
            return v;
        }

        /// <summary>
        /// JR-T-049 (owner ruling 23 Nov 2026): THE building rule for sight. A building footprint (bounds minX..maxX / minZ..maxZ
        /// placed at (cx, cz) facing (fx, fz): the lot box for growables, the mesh bounds for standing buildings) is inset by
        /// <paramref name="inset"/> m on every side; a footprint no larger than twice the inset (either side) casts no shadow
        /// (never inset below a zero-size box). Then the line (ax, az) -> (bx, bz) is blocked when it crosses the inset box and the
        /// eye (ax, az) is not inside it (<see cref="SightLine.SightBlocked"/>). Inset 0 = the footprint as given (1.6.0-gap).
        /// </summary>
        public static bool BuildingShadow(float ax, float az, float bx, float bz, float cx, float cz, float fx, float fz,
            float minX, float maxX, float minZ, float maxZ, float inset)
        {
            if (inset > 0f)
            {
                if (!(maxX - minX > 2f * inset) || !(maxZ - minZ > 2f * inset)) return false;
                minX += inset; maxX -= inset; minZ += inset; maxZ -= inset;
            }
            return SightLine.SightBlocked(ax, az, bx, bz, cx, cz, fx, fz, minX, maxX, minZ, maxZ);
        }

        /// <summary>The eye (x / z, the deciding vehicle's front tip). From now on targets are judged by sight.</summary>
        public void SetEye(float x, float z)
        {
            m_Eye = true; m_EyeX = x; m_EyeZ = z;
        }

        /// <summary>The deciding vehicle's name (its controller): it never blocks its own eye.</summary>
        public void SetSelf(int index, int version)
        {
            m_SelfIndex = index; m_SelfVersion = version;
        }

        public readonly bool HasEye => m_Eye;
        public readonly float EyeX => m_EyeX;
        public readonly float EyeZ => m_EyeZ;
        public readonly int SelfIndex => m_SelfIndex;
        public readonly int SelfVersion => m_SelfVersion;
        /// <summary>Footprints kept.</summary>
        public readonly int Blockers => m_Blockers.Count;

        /// <summary>A vehicle of this class blocks the view (setting A3: SizeClass Large, or every vehicle).</summary>
        public readonly bool Blocks(bool large) => large || AllBlock;

        /// <summary>
        /// Owner ruling 23 Nov 2026: the eye = the front tip of the deciding vehicle's own footprint (its Transform position plus
        /// its forward axis times the front bound of its ObjectGeometryData: the middle of the box's front edge). False = no box.
        /// </summary>
        public static bool FrontTip(in VehicleBox own, out float x, out float z)
        {
            x = 0f; z = 0f;
            if (!own.Valid) return false;
            own.Front(out x, out z);
            return true;
        }

        /// <summary>The point lies within the radius of the eye.</summary>
        public readonly bool Within(float x, float z)
        {
            float dx = x - m_EyeX, dz = z - m_EyeZ;
            return dx * dx + dz * dz <= Radius * Radius;
        }

        /// <summary>
        /// Keeps a footprint that blocks lines (the caller decides the class with <see cref="Blocks"/>): while there is room,
        /// else it replaces the farthest kept one when it is nearer the eye (<see cref="KeepFirst"/>: refused). False = not kept.
        /// </summary>
        public bool AddBlocker(in VehicleBox box, int index, int version)
        {
            if (!box.Valid) return false;
            if (m_Blockers.Count < MaxBlockers) { m_Blockers.Add(box, index, version); return true; }
            BlockerCapHits++;
            if (KeepFirst || !m_Eye) return false;
            float d = Dist2(box.X, box.Z);
            int far = -1;
            float farD = d;
            for (int k = 0; k < m_Blockers.Count; k++)
            {
                m_Blockers.Get(k, out VehicleBox b, out _, out _);
                float bd = Dist2(b.X, b.Z);
                if (bd > farD) { farD = bd; far = k; }
            }
            if (far < 0) return false;
            m_Blockers.Set(far, box, index, version);
            return true;
        }

        /// <summary>
        /// THE question: is the target (footprint <paramref name="target"/>, named <paramref name="index"/> / <paramref name="version"/>:
        /// its controller) seen from the eye? Returns <see cref="Seen"/>, <see cref="Beyond"/>, <see cref="HiddenByVehicle"/>
        /// (the occluder named) or <see cref="HiddenByBuilding"/>. No eye or no footprint: <see cref="Seen"/> (read as stock).
        /// </summary>
        public byte Look<TB, TM>(ref TB buildings, ref TM moving, in VehicleBox target, int index, int version, out int occluderIndex, out int occluderVersion)
            where TB : struct, ISightTest where TM : struct, IMovingSight
        {
            occluderIndex = 0; occluderVersion = 0;
            if (!m_Eye || !target.Valid) return Seen;
            Asked++;
            target.Rear(out float rx, out float rz);
            target.Front(out float fx, out float fz);
            bool rearIn = Within(rx, rz), frontIn = !RearOnly && Within(fx, fz);
            if (!rearIn && !frontIn) { BeyondCount++; return Beyond; }
            byte why = Seen;
            if (rearIn)
            {
                why = Line(ref buildings, ref moving, rx, rz, index, version, false, out occluderIndex, out occluderVersion);
                if (why == Seen) return Seen;
            }
            if (frontIn)
            {
                byte w2 = Line(ref buildings, ref moving, fx, fz, index, version, false, out int oi, out int ov);
                if (w2 == Seen) { occluderIndex = 0; occluderVersion = 0; return Seen; }
                // both hidden: a vehicle on either line is the one named (a vehicle hides "more" than a wall, for the readout)
                if (why != HiddenByVehicle) { why = w2; occluderIndex = oi; occluderVersion = ov; }
            }
            if (why == HiddenByVehicle)
            {
                HiddenVehicleCount++;
                if (FirstOccluderIndex == 0 && FirstOccluderVersion == 0) { FirstOccluderIndex = occluderIndex; FirstOccluderVersion = occluderVersion; }
            }
            else HiddenBuildingCount++;
            return why;
        }

        /// <summary>As <see cref="Look{TB,TM}"/> without the occluder: true = seen.</summary>
        public bool Sees<TB, TM>(ref TB buildings, ref TM moving, in VehicleBox target, int index, int version)
            where TB : struct, ISightTest where TM : struct, IMovingSight
            => Look(ref buildings, ref moving, target, index, version, out _, out _) == Seen;

        /// <summary>
        /// A point of the road (not a vehicle: no own elements to skip): is it hidden from the eye by a vehicle (kept
        /// footprints, the moving tree) or, only when no vehicle hides it, a building? First tests the <paramref name="extra"/>
        /// footprints the caller holds outside the kept cap (JR-T-045 rulings item 5: the capped vehicles' own; JR-T-049 review
        /// F3: passed here, no caller tests footprints itself). A point whose moving walk ran out of budget is
        /// <see cref="HiddenUnread"/> (JR-T-049 review F1: the cautious side for a point). The radius is the caller's (the box
        /// cuts points by path metres). No eye: never hidden.
        /// </summary>
        public byte PointLook<TB, TM, TE>(ref TB buildings, ref TM moving, float x, float z, ref TE extra)
            where TB : struct, ISightTest where TM : struct, IMovingSight where TE : struct, IFootprints
        {
            if (!m_Eye) return Seen;
            int n = extra.FootprintCount;
            for (int k = 0; k < n; k++)
            {
                VehicleBox b = extra.Footprint(k);
                if (b.Valid && SightLine.SightBlocked(m_EyeX, m_EyeZ, x, z, b.X, b.Z, b.Fx, b.Fz, b.MinX, b.MaxX, b.MinZ, b.MaxZ))
                    return HiddenByVehicle;
            }
            return Line(ref buildings, ref moving, x, z, 0, 0, true, out _, out _);
        }

        /// <summary>As above with no extra footprints.</summary>
        public byte PointLook<TB, TM>(ref TB buildings, ref TM moving, float x, float z)
            where TB : struct, ISightTest where TM : struct, IMovingSight
        {
            NoFootprints none = default;
            return PointLook(ref buildings, ref moving, x, z, ref none);
        }

        /// <summary>
        /// One sight line eye -> (tx, tz): kept footprints (not the target's own, not the eye's own), then the moving tree
        /// (likewise), then buildings. Stops at the first hit. JR-T-049 (review F1): a moving walk cut short by the budget without
        /// a hit = <see cref="HiddenUnread"/> when <paramref name="cutHides"/> (a road point), else the line goes on as clear of
        /// vehicles (a target: read).
        /// </summary>
        private byte Line<TB, TM>(ref TB buildings, ref TM moving, float tx, float tz, int index, int version, bool cutHides, out int occluderIndex, out int occluderVersion)
            where TB : struct, ISightTest where TM : struct, IMovingSight
        {
            occluderIndex = 0; occluderVersion = 0;
            Lines++;
            for (int k = 0; k < m_Blockers.Count; k++)
            {
                m_Blockers.Get(k, out VehicleBox b, out int bi, out int bv);
                if (SameVehicle(index, version, bi, bv) || SameVehicle(m_SelfIndex, m_SelfVersion, bi, bv)) continue;
                if (SightLine.SightBlocked(m_EyeX, m_EyeZ, tx, tz, b.X, b.Z, b.Fx, b.Fz, b.MinX, b.MaxX, b.MinZ, b.MaxZ))
                {
                    occluderIndex = bi; occluderVersion = bv;
                    return HiddenByVehicle;
                }
            }
            MovingTests++;
            if (moving.LineHit(m_EyeX, m_EyeZ, tx, tz, m_SelfIndex, m_SelfVersion, index, version, AllBlock, out occluderIndex, out occluderVersion, out bool cut))
                return HiddenByVehicle;
            if (cut)
            {
                BudgetCuts++;
                if (cutHides) return HiddenUnread;
            }
            BuildingTests++;
            if (!buildings.LineClear(m_EyeX, m_EyeZ, tx, tz, BuildingInset)) return HiddenByBuilding;
            return Seen;
        }

        /// <summary>Some kept footprint (not the target's own, not the eye's own) blocks the line eye -> (tx, tz) (tests / the 1.6.0 wrappers).</summary>
        public readonly bool KeptHides(float tx, float tz, int index, int version, out int occluderIndex, out int occluderVersion)
        {
            occluderIndex = 0; occluderVersion = 0;
            if (!m_Eye) return false;
            for (int k = 0; k < m_Blockers.Count; k++)
            {
                m_Blockers.Get(k, out VehicleBox b, out int bi, out int bv);
                if (SameVehicle(index, version, bi, bv) || SameVehicle(m_SelfIndex, m_SelfVersion, bi, bv)) continue;
                if (SightLine.SightBlocked(m_EyeX, m_EyeZ, tx, tz, b.X, b.Z, b.Fx, b.Fz, b.MinX, b.MaxX, b.MinZ, b.MaxZ))
                {
                    occluderIndex = bi; occluderVersion = bv;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Where a lane span (cubic Bezier a-b-c-d, x / z, curve offsets t0..t1) first leaves the radius around the eye
        /// (<see cref="SightLine.FirstExit"/>); false = it stays within it. The box's path cut (JR-T-022b).
        /// </summary>
        public readonly bool LeavesSight(float ax, float az, float bx, float bz, float cx, float cz, float dx, float dz, float t0, float t1, out float t)
            => SightLine.FirstExit(ax, az, bx, bz, cx, cz, dx, dz, m_EyeX, m_EyeZ, Radius, t0, t1, out t);

        private readonly float Dist2(float x, float z)
        {
            float dx = x - m_EyeX, dz = z - m_EyeZ;
            return dx * dx + dz * dz;
        }

        /// <summary>JR-T-022c: two names are the same vehicle; the unnamed 0 / 0 never is.</summary>
        public static bool SameVehicle(int index, int version, int otherIndex, int otherVersion)
            => (index != 0 || version != 0) && index == otherIndex && version == otherVersion;
    }

    /// <summary>
    /// JR-T-045 (ruling 4): the vehicles around the eye that block sight lines, wherever they drive (the job: a walk of the
    /// game's moving-object search tree along the line; tests: a list). A vehicle named <paramref name="selfIndex"/> /
    /// <paramref name="selfVersion"/> (the eye's own, by controller) or <paramref name="targetIndex"/> / <paramref name="targetVersion"/>
    /// (the target's own elements) never blocks; <paramref name="allBlock"/> = setting A3 (else SizeClass Large only).
    /// <paramref name="cut"/> (JR-T-049, review F1): the walk ran out of its budget before it was complete and found no
    /// blocker (the line is not known to be clear; the module decides which side that errs to).
    /// Burst: used only as a generic struct constraint.
    /// </summary>
    public interface IMovingSight
    {
        bool LineHit(float ax, float az, float bx, float bz, int selfIndex, int selfVersion, int targetIndex, int targetVersion, bool allBlock,
            out int occluderIndex, out int occluderVersion, out bool cut);
    }

    /// <summary>No vehicles beyond the kept footprints (offline scans, the box without the job's tree).</summary>
    public struct NoMovingSight : IMovingSight
    {
        public bool LineHit(float ax, float az, float bx, float bz, int selfIndex, int selfVersion, int targetIndex, int targetVersion, bool allBlock,
            out int occluderIndex, out int occluderVersion, out bool cut)
        {
            occluderIndex = 0; occluderVersion = 0; cut = false;
            return false;
        }
    }

    /// <summary>
    /// JR-T-049 (review F3): footprints a caller holds outside the kept cap that hide road points (the box: each capped
    /// vehicle's own, Core RoomScan CapSet). Burst: used only as a generic struct constraint.
    /// </summary>
    public interface IFootprints
    {
        int FootprintCount { get; }
        /// <summary>Footprint k (0 .. FootprintCount - 1); an invalid box is skipped.</summary>
        VehicleBox Footprint(int k);
    }

    /// <summary>No extra footprints.</summary>
    public struct NoFootprints : IFootprints
    {
        public int FootprintCount => 0;
        public VehicleBox Footprint(int k) => default;
    }

    /// <summary>No buildings (every line clear), or every line blocked (<see cref="AllHidden"/>: a caller's precomputed verdict).</summary>
    public struct FlagBuildings : ISightTest
    {
        public bool AllHidden;
        public bool LineClear(float ax, float az, float bx, float bz, float inset) => !AllHidden;
    }

    /// <summary>
    /// JR-T-045 (rulings 6-10 / 15): which give-way reads ask the sight module (one line flips one site; tests read these).
    /// Physical presence is never asked (a car at / in the conflict, an exit target occupying it, queued / ahead-first
    /// vehicles, collision braking), nor trains / trams, nor anything on a pedestrian crossing lane, nor a lane's reservation
    /// (item 7). JR-T-049 (main ruling F4, 23 Nov 2026, "add floor"): ONE near band for every give-way site alike (S2-10
    /// conflicting lanes, S2-12 feeding lanes, building exits / entries): a target whose front is within <see cref="NearMetres"/>
    /// of the conflict is always read and never asked (<see cref="Reads{TB,TM}"/>; the job's GiveWaySees applies it). No caller
    /// keeps a floor of its own; callers only measure the gap (<see cref="ConflictGap"/>, <see cref="FeedingGap"/>, the exit
    /// scan's own front gap).
    /// </summary>
    public static class GiveWaySight
    {
        /// <summary>JR-T-049 (F4): the never-filter band (m, front to the conflict start) = ExitGiveWay.PresentMetres (10 m).</summary>
        public const float NearMetres = ExitGiveWay.PresentMetres;

        /// <summary>JR-T-049 (F4): the target's front is within the near band (or on / past the conflict start; NaN = near): always read.</summary>
        public static bool Near(float frontGap) => !(frontGap > NearMetres);

        /// <summary>
        /// JR-T-049 (F4): THE give-way read: a target within the near band is read without asking; any other is read only when
        /// the deciding driver sees it (<see cref="SightView.Sees{TB,TM}"/>). The job's GiveWaySees is exactly this.
        /// </summary>
        public static bool Reads<TB, TM>(ref SightView view, ref TB buildings, ref TM moving, in VehicleBox target, int index, int version, float frontGap)
            where TB : struct, ISightTest where TM : struct, IMovingSight
            => Near(frontGap) || view.Sees(ref buildings, ref moving, target, index, version);

        /// <summary>
        /// JR-T-049 (F4): S2-10, a car on the conflicting lane at curve offset <paramref name="x"/> (its LaneObject reference
        /// point): metres from its front (<paramref name="frontBound"/>, ObjectGeometryData max z) to the conflict, which spans
        /// the lane's offsets <paramref name="otherStart"/>..<paramref name="otherEnd"/>; <paramref name="againstCurve"/> = the car
        /// drives the lane from its end (the conflict starts at <paramref name="otherEnd"/>).
        /// </summary>
        public static float ConflictGap(float x, float otherStart, float otherEnd, bool againstCurve, float laneLength, float frontBound)
            => (againstCurve ? x - otherEnd : otherStart - x) * laneLength - frontBound;

        /// <summary>
        /// JR-T-049 (F4): S2-12, a car on a lane feeding the conflicting junction lane: the rest of its feeding lane
        /// (<paramref name="remaining"/>, from its reference point) less its front bound, plus the junction lane up to the
        /// conflict (<paramref name="conflictOffset"/> x <paramref name="junctionLaneLength"/>).
        /// </summary>
        public static float FeedingGap(float remaining, float frontBound, float conflictOffset, float junctionLaneLength)
            => remaining - frontBound + conflictOffset * junctionLaneLength;

        /// <summary>S2-10: a car on a conflicting lane counted only because of where it is projected to be (stock 2 s + JR delta).</summary>
        public const bool ConflictLanes = true;
        /// <summary>S2-12 FeedingLaneYield: a car on a feeding lane (always a projection).</summary>
        public const bool FeedingLanes = true;
        /// <summary>Exit / entry give-way VehiclesBlock: a target not occupying the conflict (the near band is the module's, <see cref="Reads{TB,TM}"/>).</summary>
        public const bool ExitTargets = true;

        /// <summary>The exit / entry scan asks the module about this target (not occupying the conflict: item 8; JR-T-049 the near band is the module's).</summary>
        public static bool ExitAsks(bool occupies) => ExitTargets && !occupies;

        /// <summary>S2-10 asks the module about this conflict-lane car: counted only because of its projection.</summary>
        public static bool ConflictAsks(bool projected, bool counts, bool train, bool crossingLane) => ConflictLanes && projected && counts && !train && !crossingLane;
    }
}
