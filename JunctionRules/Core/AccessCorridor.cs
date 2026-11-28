using System.Runtime.CompilerServices;

namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-053 (JR 1.6.3, owner 24 Nov 2026: "make a virtual corridor between exit/entrance of buildings and make sure
    /// pedestrians don't cross there"): the access CORRIDOR. One general rule for every building access (a SideConnection
    /// car lane: drive, lot entrance, depot gate; way out and way in):
    /// <list type="bullet">
    /// <item>The corridor is the area the car's path sweeps over the walking lanes: the car's own lanes (its current lane from its
    ///   rear, its navigation lanes up to the access lane and a few metres past it), each point widened by the car's half width +
    ///   <see cref="Margin"/>, plus the off-tracking of the car's outer front corner where the path turns
    ///   (<see cref="OffTrack"/>). Built from the car's path, not from the pavement overlap span.</item>
    /// <item>While a car is COMING to the access (G11's CarBlocks reach) or WAITING at it (standing, front within
    ///   <see cref="AccessClear.WaitReach"/> before the crossing, any binding reason), or standing ON the crossing for walkers (its
    ///   own blocker is a walker), no walker (person, pet, animal) ENTERS the corridor: they are held at its edge on whatever
    ///   walking lane they are on (pavement, the building's own paths, unmarked crossings). The car goes as soon as the
    ///   corridor is clear.</item>
    /// <item>JR-T-053b (review F1): the corridor has a CORE (the car's body path: half width + off-tracking, no margin) and a
    ///   MARGIN (the <see cref="Margin"/> each side). A walker in the core is never held (they are in the car's path: they clear
    ///   it; never trapped). A walker in the margin whose route runs on into the core within <see cref="LookAhead"/> is held
    ///   where they stand (never moved forward, never pushed into the car); one whose route leaves goes on. A walker the car
    ///   itself is stopped for (its blocker) is never held either (it waits for them); JR-T-053c (re-review R1): nor is any walker
    ///   in the span the car's own pedestrian test stops it for (<see cref="StopSpan"/>, <see cref="JudgeWay"/>), and walkers
    ///   before that span are held at its edge when it comes before the corridor's. Live school gate (JR-T-053b probe, 1.6.2):
    ///   the cars' tracked path gives a core of 1.0-1.2 m half width on the straight lot lane and 1.5-1.95 m at the pavement
    ///   (the left turn's off-tracking); 70 % of the walkers who stopped a car stood in the core, 19 % in the margin only.</item>
    /// <item>Hysteresis, commit, max wait: as B2 (<see cref="AccessClear.Step(ref AccessClear.State,bool,uint,bool,bool,uint,bool,out AccessClear.Event)"/>):
    ///   20 s per walker, then the game's behaviour.</item>
    /// <item>Never: a marked zebra or signal crossing (JR-T-035, G23), the car side (B1: a walker in the car's way still stops it),
    ///   a car standing on the crossing for anything else (queued, road traffic on the crossing: the game's clamp + the people
    ///   pass 0.3.6 decide).</item>
    /// </list>
    /// Live cause (JR-T-053, school gate Lowrite Avenue, 1.6.2): 96 walkers stepped in front of waiting gate cars in 135 s; 46 on
    /// the school's own gate path (B2 judged only pavement lanes with an access overlap), 18 while the car stood on the crossing
    /// still on its lot lane (no game clamp, B2's gap &lt; 0), 5 while it waited for road traffic, 27 pavement walkers at the game
    /// span edge (B2's hold place, inside the car's real sweep) or released by max wait.
    ///
    /// JR-T-058 (1.6.7-lot, owner 26 Nov 2026): the car's WHOLE route from the road edge to where it stops at / enters the
    /// building is car space: the access lane, the building's / lot's own sub-net car lanes and aisles, up to the parking bay
    /// (its target pose off the lane curve), drop-off, garage / connection entry or area connection; and back out from the bay
    /// to the road. A ROUTE corridor per car on it (<see cref="RouteAhead"/> m along its path ahead, key per building
    /// <see cref="RouteKey"/>, JR-T-058b) closes like the mouth corridor, the reach measured along the route (<see cref="RouteCloses"/>).
    /// JR-T-058b: every corridor of one building is one hold episode per walker (<see cref="BuildingFamily"/>), so the 20 s max
    /// wait holds whichever car or corridor holds them.
    /// Walkers on the building's own paths and the pedestrian street find it by the cached, capped proximity search.
    /// A pedestrian-street access is an access like any other, but the street's own length is not car route
    /// (<see cref="MouthSamples"/>: a mouth corridor on a pedestrian street keeps only the route lanes).
    ///
    /// Pure logic, Burst-compatible (generic over <see cref="IPoints"/>, no allocation); tests/JunctionRules.Tests/AccessCorridorTests.cs,
    /// AccessRouteTests.cs.
    /// </summary>
    public static class AccessCorridor
    {
        /// <summary>Half a car's width when its prefab bounds are unread (m).</summary>
        public const float CarHalfWidth = 0.95f;

        /// <summary>Metres added each side of the car's body: the walker's body (~0.3 m) + a step.</summary>
        public const float Margin = 0.5f;

        /// <summary>Metres from a car's rear axle to its front corner (off-tracking of the outer front corner in a turn).</summary>
        public const float FrontOverhang = 3.0f;

        /// <summary>Most off-tracking added to the half width (m).</summary>
        public const float MaxOffTrack = 1.0f;

        /// <summary>Path vertices either side whose turn widens a vertex (the corner swings out before and after the bend).</summary>
        public const int TurnWindow = 1;

        /// <summary>Metres between corridor samples along the car's lanes.</summary>
        public const float SampleStep = 1.0f;

        /// <summary>Most corridor points kept (more: the rest of the path is not read).</summary>
        public const int MaxPoints = 40;

        /// <summary>Corridor points are kept within this many metres of the access point (the rest of a long lane is irrelevant).</summary>
        public const float Reach = 12f;

        /// <summary>Metres of the car's path kept past the access lane (a way in: the lot lane over the pavement).</summary>
        public const float Tail = 6f;

        /// <summary>Metres of a walker's route judged ahead (their current lane, then the next path lanes).</summary>
        public const float LookAhead = 8f;

        /// <summary>Metres between walker route samples.</summary>
        public const float RouteStep = 0.5f;

        /// <summary>Most walker route samples.</summary>
        public const int MaxRoute = 24;

        /// <summary>JR-T-053b (review F2): metres around a building's own walking lane searched for cars whose path takes an access.</summary>
        public const float NearReach = 8f;

        /// <summary>
        /// JR-T-053c (re-review L1): frames a proximity search result (accesses near one building path / side-connection lane, or
        /// none) is reused. The walkers of one lane update in up to 16 slices: one search per lane per 16 frames instead of one per
        /// frame; a car closing in is seen within 16 frames (0.27 s; the search reaches <see cref="NearReach"/> m beyond the lane).
        /// </summary>
        public const uint NearCacheFrames = 16u;

        /// <summary>
        /// JR-T-065b (JR 1.8.1, owner 28 Nov 2026: the ONE behaviour change of 1.8.1; a constant, not a setting): a built mouth
        /// corridor may be used for this many simulation frames. A corridor built at frame F is reused at F + 1 (age 1 &lt; 2) by the
        /// next update slice's walkers instead of being rebuilt, then rebuilt at F + 2. 1 = reuse off (every update builds every key,
        /// byte-identical to 1.8.0). Never across a net change, a load or the sweep (Core <see cref="CorridorPlan.Reusable"/>).
        /// </summary>
        public const int ReuseFrames = 2;

        /// <summary>Game.Net.PedestrianLaneFlags.SideConnection (mirrored): the link lane between a building's paths and the pavement.</summary>
        public const int PedestrianSideConnection = 0x10;

        /// <summary>Most lanes of a walker's route read (current + next path lanes).</summary>
        public const int MaxRouteLanes = 3;

        /// <summary>A walker is held this far before the corridor edge along their route (m; their braking may overshoot a little).</summary>
        public const float BackOff = 0.15f;

        /// <summary>
        /// An edge on the walker's NEXT lane: held at the end of their current lane only when that end is at most this far
        /// before the edge (m); farther: judged again once they are on that lane.
        /// </summary>
        public const float NextLaneSlack = 1.5f;

        /// <summary>
        /// The walker's time across the corridor for G11's CarBlocks (s): a corridor is ~3 m wide (car + margins) at 1.3 m/s;
        /// CarBlocks adds its own 1 s. One value per access (the corridor is shared by every walker on it).
        /// </summary>
        public const float ClearSeconds = 2.5f;

        /// <summary>Per walker: the corridor hold episode (<see cref="AccessClear.State"/>, its own map: keys never flip with B2's) and the "entered" tracking.</summary>
        public struct WalkerState
        {
            public AccessClear.State Hold;
            /// <summary>Key of the closed corridor the walker was last judged OUTSIDE of (0: none).</summary>
            public uint OutsideKey;
            public uint OutsideFrame;
            /// <summary>Where the last hold put them (lane entity index / version, curve delta): the hysteresis updates hold them there.</summary>
            public int HoldLaneIndex;
            public int HoldLaneVersion;
            public float HoldLimit;
            /// <summary>JR-T-053c (re-review L3): the hold's max-wait cap, decided when the hold starts and kept for it (0 = no hold yet, 1 = capped, 2 = uncapped).</summary>
            public byte CapLatch;
            /// <summary>
            /// JR-T-058: the episode's FAMILY (<see cref="Step"/>'s family; 0 = none). JR-T-058b (review F1): the building the
            /// corridor's route belongs to (<see cref="BuildingFamily"/>; the access lane's key when no building is read). A hold
            /// at another key of the same family goes on with the same episode (same start, same max wait, same release), however
            /// long ago the last judgement was (<see cref="ContinuesEpisode"/>). JR-T-058n (merge review F1): another family (another
            /// building) never continues it: the 20 s are per walker PER BUILDING.
            /// </summary>
            public uint Family;
            /// <summary>
            /// JR-T-058n / JR-T-058p (re-check F1): the episodes of the walker's OTHER buildings (families), parked when a hold at
            /// another building starts; one is restored when that building holds the walker again within <see cref="RejoinSeconds"/>
            /// of its last judgement. <see cref="ParkedSlots"/> fixed slots (Burst: plain fields, no buffer): with the running
            /// episode, a walker held in turn by up to 5 buildings keeps each building's clock (058n kept one: 3 buildings in turn
            /// restarted every return, 57.7 s per visit in the reviewer's fuzz). A sixth live building fails open (not held there
            /// while the 4 parked ones are live; <see cref="Step"/>).
            /// </summary>
            public ParkedEpisode Parked0, Parked1, Parked2, Parked3;
            /// <summary>
            /// JR-T-058p (re-check F1): the hard belt, kept apart from the episodes: the walker's current CONTINUOUS hold (held
            /// judgements no more than <see cref="AccessClear.StaleFrames"/> apart) started at <see cref="BeltStart"/>; it never
            /// runs past <see cref="BeltSeconds"/> (released, fails open). A hold at another building that starts its own episode
            /// starts the belt again (the 20 s are per building); another episode at the same building, a restored building or a
            /// corridor / car switch never does.
            /// </summary>
            public uint BeltStart, BeltLast, BeltFamily;
        }

        /// <summary>JR-T-058p: one parked building episode (<see cref="WalkerState.Parked0"/>..3): the episode, its family (0 = free slot) and its cap latch.</summary>
        public struct ParkedEpisode
        {
            public AccessClear.State Hold;
            public uint Family;
            public byte Cap;
        }

        /// <summary>JR-T-058p (re-check F1): parked building episodes per walker (<see cref="WalkerState.Parked0"/>..3).</summary>
        public const int ParkedSlots = 4;

        /// <summary>
        /// JR-T-058p (re-check F1, owner: a walker is held at most 20 s per building, never more, whatever the pattern): the hard
        /// belt on one continuous capped hold, the max wait plus one commit window (21.5 s). The episodes release at 20 s from
        /// their first give-way; the belt only fires when their bookkeeping restarted a clock (it releases the walker).
        /// </summary>
        public const float BeltSeconds = AccessClear.MaxWaitSeconds + AccessClear.CommitSeconds;

        /// <summary>JR-T-058p: parked slot i (0..3) of a walker (Burst: a switch over plain fields).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ParkedEpisode GetParked(in WalkerState w, int i) => i == 0 ? w.Parked0 : i == 1 ? w.Parked1 : i == 2 ? w.Parked2 : w.Parked3;

        /// <summary>JR-T-058p: sets parked slot i (0..3).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SetParked(ref WalkerState w, int i, in ParkedEpisode p)
        {
            if (i == 0) w.Parked0 = p;
            else if (i == 1) w.Parked1 = p;
            else if (i == 2) w.Parked2 = p;
            else w.Parked3 = p;
        }

        /// <summary>JR-T-058p: a parked slot is live: a family whose episode was judged within <see cref="RejoinSeconds"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool LiveParked(in ParkedEpisode p, uint frame) =>
            p.Family != 0 && unchecked(frame - p.Hold.Last) <= RejoinSeconds * AccessClear.FramesPerSecond;

        /// <summary>JR-T-058p: the live parked slot of <paramref name="family"/> (-1: none).</summary>
        public static int FindParked(in WalkerState w, uint family, uint frame)
        {
            for (int i = 0; i < ParkedSlots; i++)
            {
                ParkedEpisode p = GetParked(w, i);
                if (p.Family == family && LiveParked(p, frame)) return i;
            }
            return -1;
        }

        /// <summary>JR-T-058p: a free parked slot (never used, or no longer live: that building starts afresh next time); -1 when all 4 are live.</summary>
        public static int FreeParked(in WalkerState w, uint frame)
        {
            for (int i = 0; i < ParkedSlots; i++) if (!LiveParked(GetParked(w, i), frame)) return i;
            return -1;
        }

        /// <summary>
        /// JR-T-058n (merge review F1): a parked building episode (<see cref="WalkerState.Parked0"/>..3) is restored when the walker is
        /// held at that building again within this many seconds of its last judgement; later, that building starts a fresh
        /// episode (another visit). History: JR-T-058 / 058b continued the running episode at ANY other family within 5 s / 20 s,
        /// so a walker released by the max wait at building A was never held at building B (reviewer repro: gap 5 s, held at B
        /// 0.0 s). Live-like drop-off model (JR-T-058): a walker at the margin of a queue switched between corridors 135 times in
        /// 189 s; one building is one family since 058b, and two alternating buildings keep their own clocks by the parked slot.
        /// </summary>
        public const float RejoinSeconds = 20f;

        /// <summary>JR-T-058b: the episode key slot of a building family (<see cref="BuildingFamily"/>).</summary>
        public const int FamilySlot = 10;

        /// <summary>
        /// JR-T-058b (review F1): the hold episode FAMILY of every corridor of one building (its accesses' mouth corridors and
        /// every car's route corridor to / from it): the building entity (top owner building of the route lanes). Never equal to
        /// a corridor key.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint BuildingFamily(int buildingIndex, int buildingVersion) => AccessClear.EdgeKey(buildingIndex, buildingVersion, FamilySlot, true);

        /// <summary>The corridor episode key of one access lane (entity index, version); never 0.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Key(int accessLaneIndex, int accessLaneVersion) => AccessClear.EdgeKey(accessLaneIndex, accessLaneVersion, KeySlot, true);

        /// <summary>A car standing with its front this far past the crossing start still stands ON it (m, plus its length).</summary>
        public const float OnCrossingSlack = 4f;

        /// <summary>The episode key's span slot for corridor holds (B2 span keys use 0..3).</summary>
        public const int KeySlot = 8;

        /// <summary>
        /// Points of a polyline (x, z in metres) with a half width per point (the corridor; 0 for a walker's route), read by index.
        /// JR-T-061: Y = the point's height (world y, m; NaN = unknown: never filtered). A corridor segment and a walker point
        /// further apart in height than <see cref="PavementRoute.HeightBand"/> never meet (another floor of a car park, a road above).
        /// </summary>
        public interface IPoints
        {
            int Count { get; }
            float X(int i);
            float Z(int i);
            float H(int i);
            void SetH(int i, float h);
            float Y(int i);
        }

        /// <summary>Sets every point's half width (<see cref="HalfAt"/>) once the car's path is read: the corridor is ready.</summary>
        public static void Finish<T>(ref T pts, float carHalf) where T : struct, IPoints
        {
            int n = pts.Count;
            for (int i = 0; i < n; i++) pts.SetH(i, HalfAt(ref pts, i, carHalf));
        }

        /// <summary>
        /// The off-tracking of a car's outer front corner on a bend of radius R (m): sqrt(R^2 + overhang^2) - R, at most
        /// <see cref="MaxOffTrack"/>. R &lt;= 0 (unknown) or infinite: 0.
        /// </summary>
        public static float OffTrack(float radius, float overhang)
        {
            if (!(radius > 0f) || float.IsInfinity(radius)) return 0f;
            float o = overhang > 0f ? overhang : 0f;
            float off = (float)System.Math.Sqrt(radius * radius + o * o) - radius;
            return off < 0f ? 0f : off > MaxOffTrack ? MaxOffTrack : off;
        }

        /// <summary>The turn radius at vertex i (m) from its neighbours: mean segment length / turning angle; infinity when straight or an end.</summary>
        public static float RadiusAt<T>(ref T pts, int i) where T : struct, IPoints
        {
            int n = pts.Count;
            if (i <= 0 || i >= n - 1) return float.PositiveInfinity;
            float ax = pts.X(i) - pts.X(i - 1), az = pts.Z(i) - pts.Z(i - 1);
            float bx = pts.X(i + 1) - pts.X(i), bz = pts.Z(i + 1) - pts.Z(i);
            float la = (float)System.Math.Sqrt(ax * ax + az * az), lb = (float)System.Math.Sqrt(bx * bx + bz * bz);
            if (!(la > 1e-4f) || !(lb > 1e-4f)) return float.PositiveInfinity;
            float c = (ax * bx + az * bz) / (la * lb);
            c = c > 1f ? 1f : c < -1f ? -1f : c;
            float ang = (float)System.Math.Acos(c);
            if (!(ang > 1e-3f)) return float.PositiveInfinity;
            return 0.5f * (la + lb) / ang;
        }

        /// <summary>The corridor half width at vertex i: car half width + <see cref="Margin"/> + the largest off-tracking within <see cref="TurnWindow"/> vertices.</summary>
        public static float HalfAt<T>(ref T pts, int i, float carHalf) where T : struct, IPoints
        {
            float off = 0f;
            for (int k = i - TurnWindow; k <= i + TurnWindow; k++)
            {
                float o = OffTrack(RadiusAt(ref pts, k), FrontOverhang);
                if (o > off) off = o;
            }
            return (carHalf > 0f ? carHalf : CarHalfWidth) + Margin + off;
        }

        /// <summary>
        /// Clearance of point (x, z) from a finished corridor (<see cref="Finish"/>): distance to the car's path minus the half
        /// width there (interpolated along each segment; m; &lt;= 0 = inside). No path (fewer than 2 points): +infinity.
        /// </summary>
        public static float Clearance<T>(ref T pts, float x, float z) where T : struct, IPoints => Clearance(ref pts, x, float.NaN, z);

        /// <summary>
        /// JR-T-061: <see cref="Clearance{T}(ref T, float, float)"/> for a point at height <paramref name="y"/> (NaN = unknown):
        /// segments whose height there differs from y by more than <see cref="PavementRoute.HeightBand"/> are not car space for
        /// this point (Core PavementRoute.SameLevel). No segment on the point's level: +infinity.
        /// </summary>
        public static float Clearance<T>(ref T pts, float x, float y, float z) where T : struct, IPoints
        {
            int n = pts.Count;
            if (n < 2) return float.PositiveInfinity;
            float best = float.PositiveInfinity;
            float hPrev = pts.H(0);
            for (int i = 0; i < n - 1; i++)
            {
                float hNext = pts.H(i + 1);
                float ax = pts.X(i), az = pts.Z(i), dx = pts.X(i + 1) - ax, dz = pts.Z(i + 1) - az;
                float l2 = dx * dx + dz * dz;
                float t = l2 > 1e-8f ? ((x - ax) * dx + (z - az) * dz) / l2 : 0f;
                t = t < 0f ? 0f : t > 1f ? 1f : t;
                if (!PavementRoute.SameLevel(pts.Y(i), pts.Y(i + 1), t, y)) { hPrev = hNext; continue; }
                float px = ax + dx * t - x, pz = az + dz * t - z;
                float d = (float)System.Math.Sqrt(px * px + pz * pz) - (hPrev + (hNext - hPrev) * t);
                if (d < best) best = d;
                hPrev = hNext;
            }
            return best;
        }

        /// <summary>(x, z) lies inside the corridor (clearance &lt;= 0).</summary>
        public static bool Inside<T>(ref T pts, float x, float z) where T : struct, IPoints => Clearance(ref pts, x, z) <= 0f;

        /// <summary>JR-T-053b: clearance from the CORE (the car's body path: the corridor less <see cref="Margin"/> each side; m, &lt;= 0 = inside).</summary>
        public static float CoreClearance<T>(ref T pts, float x, float z) where T : struct, IPoints => Clearance(ref pts, x, z) + Margin;

        /// <summary>JR-T-053b: (x, z) lies in the car's body path (the core).</summary>
        public static bool InsideCore<T>(ref T pts, float x, float z) where T : struct, IPoints => CoreClearance(ref pts, x, z) <= 0f;

        /// <summary>What the corridor says about one walker this update.</summary>
        public enum Verdict
        {
            /// <summary>No closed corridor on the walker's way (or the route never enters it within <see cref="LookAhead"/>).</summary>
            None = 0,
            /// <summary>The walker would enter a closed corridor: hold at its edge.</summary>
            Hold = 1,
            /// <summary>The walker is in the car's path (the core, or the car is stopped for them): never held, they clear it (the car waits for them).</summary>
            Inside = 2,
            /// <summary>JR-T-053b: in the margin with their route running on into the core: held where they stand (never moved forward).</summary>
            HoldHere = 3,
            /// <summary>JR-T-053b: in the margin with their route not running into the core: not held by this corridor (they leave it; other corridors still judged).</summary>
            Leaving = 4,
        }

        /// <summary>
        /// A walker's route (route[0] = where they are, then samples along their lanes) against one corridor. insideNow: route[0]
        /// is inside; then inCore = route[0] is in the core, and (not in the core) coreDist = route metres to the first sample in
        /// the core (+infinity: the route never reaches it). Otherwise the first sample inside is k (k &gt;= 1) and the edge lies on
        /// the segment k-1 -&gt; k at fraction f (bisection, <see cref="BackOff"/> before the edge); entryDist = route metres to that
        /// point; exitDist = route metres to the first sample past it that is outside again (the route's end when none: the
        /// walker's time across). False = the route never enters it.
        /// </summary>
        public static bool Entry<TC, TR>(ref TC corridor, ref TR route, out bool insideNow, out bool inCore, out float coreDist, out int k, out float f, out float entryDist, out float exitDist)
            where TC : struct, IPoints where TR : struct, IPoints
        {
            insideNow = inCore = false;
            coreDist = float.PositiveInfinity;
            k = -1;
            f = 0f;
            entryDist = exitDist = 0f;
            int n = route.Count;
            if (n < 1 || corridor.Count < 2) return false;
            // JR-T-061: every route point is judged at its own height (route.Y; NaN = unknown): another floor never meets it
            float c0 = Clearance(ref corridor, route.X(0), route.Y(0), route.Z(0));
            if (c0 <= 0f)
            {
                insideNow = true;
                inCore = c0 + Margin <= 0f;
                if (inCore) { coreDist = 0f; return true; }
                float run0 = 0f;
                for (int i = 1; i < n; i++)
                {
                    float sx = route.X(i) - route.X(i - 1), sz = route.Z(i) - route.Z(i - 1);
                    run0 += (float)System.Math.Sqrt(sx * sx + sz * sz);
                    if (Clearance(ref corridor, route.X(i), route.Y(i), route.Z(i)) + Margin <= 0f) { coreDist = run0; break; }
                }
                return true;
            }
            float run = 0f;
            for (int i = 1; i < n; i++)
            {
                float sx = route.X(i) - route.X(i - 1), sz = route.Z(i) - route.Z(i - 1);
                float sl = (float)System.Math.Sqrt(sx * sx + sz * sz);
                if (Clearance(ref corridor, route.X(i), route.Y(i), route.Z(i)) > 0f) { run += sl; continue; }
                // the edge lies on segment i-1 -> i: bisection for the last outside fraction
                float lo = 0f, hi = 1f;
                for (int it = 0; it < 10; it++)
                {
                    float m = 0.5f * (lo + hi);
                    if (Clearance(ref corridor, route.X(i - 1) + sx * m, PavementRoute.Lerp(route.Y(i - 1), route.Y(i), m), route.Z(i - 1) + sz * m) > 0f) lo = m; else hi = m;
                }
                float back = sl > 1e-4f ? BackOff / sl : 0f;
                f = lo - back < 0f ? 0f : lo - back;
                k = i;
                entryDist = run + sl * f;
                // exit: the first later sample outside again
                float r2 = run + sl;
                exitDist = r2;
                for (int j = i + 1; j < n; j++)
                {
                    float ex = route.X(j) - route.X(j - 1), ez = route.Z(j) - route.Z(j - 1);
                    r2 += (float)System.Math.Sqrt(ex * ex + ez * ez);
                    exitDist = r2;
                    if (Clearance(ref corridor, route.X(j), route.Y(j), route.Z(j)) > 0f) break;
                }
                return true;
            }
            return false;
        }

        /// <summary>
        /// The corridor is CLOSED by this car (Core decision, all distances along the car's path, m):
        /// <list type="bullet">
        /// <item>moving before the crossing (gap &gt; 0): G11's CarBlocks (it reaches the crossing before the walker is across + 1 s);</item>
        /// <item>moving on the crossing (front past its start, rear not past its end): closed;</item>
        /// <item>standing before it within <see cref="AccessClear.WaitReach"/> (waiting at the access, any binding reason: exit give-way,
        ///   people, room): closed (waiting = true);</item>
        /// <item>standing ON it: closed only when its own blocker is a walker (it waits for people; walkerBound); otherwise the
        ///   game's clamp and the people pass (0.3.6) decide.</item>
        /// </list>
        /// takes = the car's path takes this access lane (its current or navigation lanes); otherwise never.
        /// </summary>
        public static bool CarCloses(float gap, bool rearPast, float speed, float braking, float clearTime, bool takes, bool walkerBound, float carLength, out bool waiting)
        {
            waiting = false;
            if (!takes || rearPast) return false;
            bool standing = speed < UnmarkedCrossing.StandingSpeed && speed > -UnmarkedCrossing.StandingSpeed;
            if (gap > 0f)
            {
                if (!standing) return AccessClear.CarBlocks(gap, speed, braking, clearTime);
                if (gap > AccessClear.WaitReach) return false;
                waiting = true;
                return true;
            }
            if (gap == 0f && standing) { waiting = true; return true; }
            if (!(gap >= -((carLength > 0f ? carLength : 0f) + OnCrossingSlack))) return false;
            if (!standing) return true;
            waiting = walkerBound;
            return walkerBound;
        }

        /// <summary>
        /// The verdict for one walker and one closed corridor (see <see cref="Entry"/>). JR-T-053b (review F1): in the core, or the
        /// car's own blocker (it is stopped for them) = Inside (never held: never trapped); in the margin with the core ahead within
        /// <see cref="LookAhead"/> = HoldHere (held where they stand); in the margin otherwise = Leaving; outside with the edge
        /// within <see cref="LookAhead"/> = Hold (at the edge).
        /// </summary>
        public static Verdict Judge(bool closed, bool enters, bool insideNow, bool inCore, float coreDist, float entryDist, bool carsBlocker) =>
            JudgeWay(closed, enters, insideNow, inCore, coreDist, entryDist, carsBlocker, float.PositiveInfinity, out _);

        /// <summary>
        /// JR-T-053c (re-review R1): <see cref="Judge"/> with the span the car itself stops for. The car's B1 / G23 test stops it for
        /// a walker anywhere in its overlap range on their lane (<see cref="StopSpan"/>), and that range is wider than the core (the
        /// access lane's width over the pavement; live school gate: 24 of 79 B1 blockers stood outside the core, q95 0.9 m beyond
        /// it). A walker in that span must never be held there (the car waits for them while they wait for the car: one walker
        /// served per max wait), and nobody else should step into it. So:
        /// <list type="bullet">
        /// <item>carStopsFor (the car's own blocker, or the walker stands in the car's stop span now) = Inside: never held, they clear it;</item>
        /// <item>in the margin: HoldHere when the core OR the stop span lies ahead within <see cref="LookAhead"/>, else Leaving;</item>
        /// <item>outside: held at the NEARER of the corridor edge and the stop span edge (wayDist: route metres to the span, +infinity
        ///   when it is not ahead); holdAtWay = the span edge is the hold place.</item>
        /// </list>
        /// </summary>
        public static Verdict JudgeWay(bool closed, bool enters, bool insideNow, bool inCore, float coreDist, float entryDist, bool carStopsFor, float wayDist, out bool holdAtWay)
        {
            holdAtWay = false;
            if (!closed) return Verdict.None;
            if (carStopsFor) return (enters || wayDist < float.PositiveInfinity) ? Verdict.Inside : Verdict.None;
            if (enters && insideNow)
            {
                if (inCore) return Verdict.Inside;
                float ahead = coreDist < wayDist ? coreDist : wayDist;
                return ahead <= LookAhead ? Verdict.HoldHere : Verdict.Leaving;
            }
            float e = enters ? entryDist : float.PositiveInfinity;
            if (wayDist < e)
            {
                if (!(wayDist <= LookAhead)) return Verdict.None;
                holdAtWay = true;
                return Verdict.Hold;
            }
            return e <= LookAhead ? Verdict.Hold : Verdict.None;
        }

        /// <summary>
        /// JR-T-053c (re-review R1): the span of a walking lane (metres from its start) in which the car's own pedestrian test fully
        /// stops it for a standing walker, from the car lane's overlap range on that lane (rangeA / rangeB, curve deltas): on a
        /// building access B1's <see cref="AccessCrossing.PersonInWay"/> (the range shrunk by
        /// <see cref="AccessCrossing.InWayShrinkMetres"/>, a narrow range its middle point), elsewhere G23's
        /// <see cref="CrossingPush.PersonInPath"/> (widened by its tolerance): exactly <see cref="AccessCrossing.FullStopApplies"/>.
        /// </summary>
        public static void StopSpan(float rangeA, float rangeB, float laneLength, bool accessLane, out float lo, out float hi)
        {
            float a = (rangeA < rangeB ? rangeA : rangeB) * laneLength, b = (rangeA < rangeB ? rangeB : rangeA) * laneLength;
            if (accessLane)
            {
                lo = a + AccessCrossing.InWayShrinkMetres;
                hi = b - AccessCrossing.InWayShrinkMetres;
                if (hi < lo) { float mid = (lo + hi) * 0.5f; lo = mid; hi = mid; }
            }
            else
            {
                lo = a - CrossingPush.InPathToleranceMetres;
                hi = b + CrossingPush.InPathToleranceMetres;
            }
        }

        /// <summary>
        /// JR-T-053c: a walker at p (m) walking toward target (m) on a lane with the car's stop span [lo, hi] (m): inNow = in it now;
        /// returns the route metres to its near edge when it lies ahead (the target reaches it), else +infinity.
        /// </summary>
        public static float WayAhead(float p, float target, float lo, float hi, out bool inNow)
        {
            inNow = p >= lo && p <= hi;
            if (inNow) return 0f;
            if (target >= p) return p < lo && target >= lo ? lo - p : float.PositiveInfinity;
            return p > hi && target <= hi ? p - hi : float.PositiveInfinity;
        }

        /// <summary>A verdict that holds the walker (at the edge, or where they stand in the margin).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Holds(Verdict v) => v == Verdict.Hold || v == Verdict.HoldHere;

        /// <summary>
        /// JR-T-053b (review F5): one corridor's verdict folded into the walker's verdict over every closed corridor on their way.
        /// Inside (the car's path) wins and ends the search (never held: holding them at another corridor would trap them in this
        /// one); else the nearest hold (HoldHere = distance 0); Leaving only when nothing holds. Returns true = stop the search.
        /// </summary>
        public static bool Merge(ref Verdict best, ref float bestDist, Verdict v, float dist)
        {
            if (v == Verdict.Inside) { best = Verdict.Inside; bestDist = 0f; return true; }
            if (Holds(v))
            {
                if (!Holds(best) || dist < bestDist) { best = v; bestDist = dist; }
                return false;
            }
            if (v == Verdict.Leaving && best == Verdict.None) { best = Verdict.Leaving; bestDist = 0f; }
            return false;
        }

        /// <summary>
        /// JR-T-053b (review F3): the walker's hold is capped by the 20 s / 60 s max waits unless they are a waiter (path end on the
        /// lane) AND the car that closes the corridor stands for walkers. A car standing for road traffic (exit give-way, a queue)
        /// closes the corridor too, but nobody waits longer than the max wait for it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Capped(bool waiter, bool carForWalkers) => !waiter || !carForWalkers;

        /// <summary>The walker's lane is one the corridor judges: a pavement / path lane or an UNMARKED crossing (Crosswalk + Unsafe); never a marked zebra or signal crossing (JR-T-035, G23).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WalkingLane(int pedestrianLaneFlags) =>
            (pedestrianLaneFlags & ZebraSections.PedestrianCrosswalk) == 0 || (pedestrianLaneFlags & ZebraSections.PedestrianUnsafe) != 0;

        /// <summary>
        /// "Entered an occupied corridor" (the failure counter): the walker was judged outside this closed corridor (same key) within
        /// <see cref="AccessClear.StaleFrames"/> and is inside it now while it is still closed.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Entered(bool wasOutside, uint lastKey, uint lastFrame, uint key, uint frame, bool closed, bool insideNow) =>
            closed && insideNow && wasOutside && lastKey == key && unchecked(frame - lastFrame) <= AccessClear.StaleFrames;

        /// <summary>
        /// One judgement of a walker against the closed corridors on their way (the system's per-walker step; pure). verdict: as
        /// <see cref="Judge"/>, key = the corridor's key (0 when none). Updates the walker state; returns whether to hold now
        /// (hysteresis, commit and max wait from <see cref="AccessClear.Step(ref AccessClear.State,bool,uint,bool,bool,uint,bool,out AccessClear.Event)"/>).
        /// capped = <see cref="Capped"/> (false only for a waiter while the car stands for walkers). entered = the walker just entered an occupied corridor (counter).
        /// </summary>
        public static bool Step(ref WalkerState w, bool has, Verdict verdict, uint key, uint frame, bool capped, out AccessClear.Event ev, out bool entered, uint family = 0)
        {
            ev = AccessClear.Event.None;
            entered = false;
            bool fresh = AccessClear.Fresh(has, w.Hold, frame);
            if (verdict == Verdict.Inside || verdict == Verdict.Leaving)
            {
                entered = Entered(w.OutsideKey != 0, w.OutsideKey, w.OutsideFrame, key, frame, true, true);
                w.OutsideKey = 0;
                // never held inside; the episode at this key is over (they clear it)
                if (w.Hold.Key == key) { w.Hold.Kind = AccessClear.KindNone; w.Hold.Clear = 0; }
                w.Hold.Last = frame;
                w.BeltLast = 0;
                return false;
            }
            if (Holds(verdict))
            {
                w.OutsideKey = key;
                w.OutsideFrame = frame;
                // JR-T-058n / 058p (re-check F1): another building: park this building's episode, restore that building's parked
                // one (judged within RejoinSeconds), else it starts its own (AccessClear.Step: another key starts one)
                if (family != 0 && w.Family != family)
                {
                    bool parkCur = w.Family != 0 && w.Hold.Key != 0 && w.Hold.Episode != 0;
                    ParkedEpisode cur;
                    cur.Hold = w.Hold;
                    cur.Family = w.Family;
                    cur.Cap = w.CapLatch;
                    int j = FindParked(w, family, frame);
                    if (j >= 0)
                    {
                        // that building's clock comes back; this one's takes its slot
                        ParkedEpisode back = GetParked(w, j);
                        SetParked(ref w, j, parkCur ? cur : default);
                        w.Hold = back.Hold;
                        w.CapLatch = back.Cap;
                        fresh = AccessClear.Fresh(has, w.Hold, frame);
                    }
                    else
                    {
                        if (parkCur)
                        {
                            int free = FreeParked(w, frame);
                            // all 4 slots hold live buildings: fail open (not held here now), never drop a live building's clock
                            if (free < 0) { w.BeltLast = 0; return false; }
                            SetParked(ref w, free, cur);
                        }
                        // this building starts its own episode (even should its key equal the parked one's)
                        w.Hold.Key = 0;
                    }
                    w.Family = family;
                }
                // JR-T-058: another corridor of the same building goes on with the episode (start, max wait, release)
                if (ContinuesEpisode(w, key, family, frame)) w.Hold.Key = key;
                w.Family = family;
                // re-review L3: the cap is latched per hold (the car's blocker flips while it creeps; the max wait must not fire
                // mid-wait for that): a starting hold (none running at this key) decides it, a running hold keeps it
                if (w.CapLatch == 0 || w.Hold.Key != key || w.Hold.Kind == AccessClear.KindNone || !fresh) w.CapLatch = (byte)(capped ? 1 : 2);
                bool h = AccessClear.Step(ref w.Hold, fresh, key, true, false, frame, w.CapLatch == 1, out ev);
                return Belt(ref w, h, family, frame, ev == AccessClear.Event.HoldStart, ref ev);
            }
            // no closed corridor ahead: an episode still holding them clears over ClearUpdates (hysteresis), then commits
            if (has && w.Hold.Key != 0 && w.Hold.Kind != AccessClear.KindNone && fresh)
            {
                bool h = AccessClear.Step(ref w.Hold, true, w.Hold.Key, false, false, frame, capped, out ev);
                return Belt(ref w, h, w.Family, frame, false, ref ev);
            }
            w.BeltLast = 0;
            return false;
        }

        /// <summary>
        /// JR-T-058p (re-check F1): the hard belt on one continuous hold (<see cref="WalkerState.BeltStart"/>), whatever the episode
        /// bookkeeping says: a capped hold running past <see cref="BeltSeconds"/> releases the walker for the running episode
        /// (Released, event MaxWait; fails open). The belt starts over on a judgement that does not hold, a gap of more than
        /// <see cref="AccessClear.StaleFrames"/>, an uncapped hold (a waiter while the car stands for walkers: no max wait,
        /// Technical ruling 23 Nov), or a NEW episode at another building (each building its own 20 s; a release at A never
        /// exempts the walker at B).
        /// </summary>
        public static bool Belt(ref WalkerState w, bool hold, uint family, uint frame, bool started, ref AccessClear.Event ev)
        {
            if (!hold) { w.BeltLast = 0; return false; }
            bool cont = w.BeltLast != 0 && unchecked(frame - w.BeltLast) <= AccessClear.StaleFrames && w.CapLatch == 1
                && !(started && family != w.BeltFamily);
            if (!cont) w.BeltStart = frame;
            w.BeltLast = frame == 0 ? 1u : frame;
            w.BeltFamily = family;
            if (unchecked(frame - w.BeltStart) >= BeltSeconds * AccessClear.FramesPerSecond - 0.5f)
            {
                w.Hold.Released = 1;
                w.Hold.Kind = AccessClear.KindNone;
                w.Hold.Clear = 0;
                w.BeltLast = 0;
                ev = AccessClear.Event.MaxWait;
                return false;
            }
            return true;
        }

        /// <summary>
        /// JR-T-058 / JR-T-058b (review F1) / JR-T-058n (merge review F1): a hold at <paramref name="key"/> continues the walker's
        /// running episode (another key) only when both belong to the same family (<paramref name="family"/> != 0: one building,
        /// whichever car or corridor holds them), with no time limit. Another family (another building) never continues it: the
        /// release, the start and the max wait are per building (<see cref="SwitchesBuilding"/> parks / restores instead). Family 0
        /// (no family read) never continues: each key is its own episode (1.6.6).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ContinuesEpisode(in WalkerState w, uint key, uint family, uint frame) =>
            family != 0 && w.Family == family && w.Hold.Key != 0 && w.Hold.Key != key && w.Hold.Episode != 0;

        // ---- JR-T-058 (JR 1.6.7-lot, owner 26 Nov 2026): the car's WHOLE route between the road edge and the spot ----
        //
        // Owner: "the whole corridor between the road and the building entry should be treated like the whole road: pedestrians
        // give way there." The car route from the road edge to where the car stops at / enters the building (the access lane, the
        // building's / lot's own sub-net car lanes and aisles, up to the parking bay, drop-off, garage / connection entry, area
        // connection) is car space. A ROUTE corridor per car on such a route: its own lanes from its rear to the route's end (or
        // RouteAhead m ahead), plus the final bay manoeuvre (the bay target pose, off the lane curve). JR-T-053's width model,
        // core / margin, stop span and closing tests are kept; the crossing point is measured ALONG the car's route
        // (RouteCloses). Both ways: a car leaving its spot for the road (route = its current lane .. the access lane's end) and a
        // car coming in from the road (route = the access lane .. the spot; road metres before it count to the gap only).
        // Main 26 Nov: an access onto a PEDESTRIAN STREET is an access like any other; the pedestrian street's own length is NOT
        // car route (walkers keep their street): the corridor there is only the access lane and the building's lanes.

        /// <summary>JR-T-058: metres of the car's route kept ahead of its front (lot speeds ~5-8 m/s: G11's reach for 2.5 s + 1 s at 7 m/s plus braking is ~28 m).</summary>
        public const float RouteAhead = 30f;

        /// <summary>JR-T-058: route corridor sample step (m): 30 m ahead + a 12 m truck stays within <see cref="MaxPoints"/>.</summary>
        public const float RouteSampleStep = 1.25f;

        /// <summary>JR-T-058: metres around a walking lane searched for cars on a route (more than <see cref="NearReach"/>: a lot car closes from farther along its route).</summary>
        public const float RouteSearch = 16f;

        /// <summary>JR-T-058: most cars read from one route search (more: counted as a route cap hit, those cars unread).</summary>
        public const int MaxRouteCars = 24;

        /// <summary>JR-T-058: most route corridors built in one frame (per walker system; more: the corridor stays open, counted).</summary>
        public const int MaxRouteBuildsPerFrame = 96;

        /// <summary>
        /// Game.Net.CarLaneFlags.PublicOnly (mirrored): the game's "no private traffic" car lane (PathUtils: RuleFlags.ForbidPrivateTraffic;
        /// private cars use it only to reach their start / end, as on a bus lane).
        /// </summary>
        public const uint CarLanePublicOnly = 0x8000u;

        /// <summary>Game.Net.CarLaneFlags.SideConnection (mirrored): a building access car lane.</summary>
        public const uint CarLaneSideConnection = 0x8u;

        /// <summary>Game.Vehicles.CarLaneFlags mirrored (navigation lane flags; decompile CarNavigationSystem 1004-1047): the element where the car stops / enters.</summary>
        public const uint NavTransformTarget = 0x8u, NavParkingSpace = 0x10u, NavConnection = 0x1000000u, NavArea = 0x4000000u;

        /// <summary>JR-T-058: where a corridor lies, for the counters (B2 line: mouth / lot / ped-street).</summary>
        public enum Zone : byte
        {
            /// <summary>The access mouth on a road (JR-T-053's corridor).</summary>
            Mouth = 0,
            /// <summary>The car's route inside the lot / building (route corridor of an access on a road).</summary>
            Lot = 1,
            /// <summary>Any corridor of an access on a pedestrian street.</summary>
            PedStreet = 2,
        }

        /// <summary>JR-T-058: the episode key slot of ROUTE corridors (mouth corridors use <see cref="KeySlot"/>).</summary>
        public const int RouteKeySlot = 9;

        /// <summary>
        /// JR-T-058: the hold episode key of a route corridor. JR-T-058b (review F1): the BUILDING the route belongs to (every car
        /// on its routes shares it, wherever the car is: a car already past the access has no access lane in its current + next 8
        /// lanes and was keyed by itself, so each next car restarted the walker's 20 s); the access lane only when no building lane
        /// is read (a drive straight into a building). Never the car. Never equal to the mouth key of the same lane.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint RouteKey(int laneOrCarIndex, int version) => AccessClear.EdgeKey(laneOrCarIndex, version, RouteKeySlot, true);

        /// <summary>JR-T-058: the zone of a corridor (an access on a pedestrian street wins).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Zone ZoneOf(bool route, bool pedStreet) => pedStreet ? Zone.PedStreet : route ? Zone.Lot : Zone.Mouth;

        /// <summary>
        /// JR-T-058: a lane of the car's path is CAR ROUTE between the road edge and the spot: the access lane (a SideConnection
        /// car lane) or a lane owned by a building (directly or through its sub-nets: lot roads and aisles, its parking lanes, its
        /// connection lanes to a garage / entry / area). Public road lanes (a pedestrian street's own lanes, kerbside parking on a
        /// public road) are not.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool RouteLane(bool accessLane, bool buildingOwned) => accessLane || buildingOwned;

        /// <summary>JR-T-058: the navigation element ends the route (the car parks, enters a connection / area, or stops at a spawn location: drop-off, service).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool RouteEnd(uint navFlags) => (navFlags & (NavParkingSpace | NavConnection | NavArea | NavTransformTarget)) != 0;

        /// <summary>What the route builder does with the next lane of the car's path.</summary>
        public enum RouteAction : byte
        {
            /// <summary>Not route yet (a road lane before the access): its metres count to the lead (gap), no points.</summary>
            Lead = 0,
            /// <summary>Route: sample its points.</summary>
            Sample = 1,
            /// <summary>The route is over (a road lane after it: the car left onto the road; or the route ended at the spot): stop.</summary>
            Stop = 2,
        }

        /// <summary>
        /// JR-T-058: the route builder's step for the next lane of the car's path: started = route points were already sampled;
        /// ended = the previous element ended the route (<see cref="RouteEnd"/>); routeLane = <see cref="RouteLane"/>.
        /// </summary>
        public static RouteAction NextRouteStep(bool routeLane, bool started, bool ended)
        {
            if (ended) return RouteAction.Stop;
            if (routeLane) return RouteAction.Sample;
            return started ? RouteAction.Stop : RouteAction.Lead;
        }

        /// <summary>
        /// JR-T-058: the mouth corridor (JR-T-053) samples a lane of the car's path: always on a road; on a pedestrian street only
        /// route lanes (the access lane and the building's lanes), never the street's own length (walker space, main 26 Nov).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MouthSamples(bool pedStreet, bool routeLane) => !pedStreet || routeLane;

        /// <summary>
        /// JR-T-058b (review F3): the road edge / node is a PEDESTRIAN STREET by the game's own marker: it has through car lanes (not
        /// building accesses) and every one of them is PublicOnly (the game's "no private traffic" lane: only service vehicles
        /// drive it, private cars only to reach a building on it), and its prefab is not a public-transport road
        /// (RoadPrefab.m_RoadType PublicTransport = Layer.PublicTransportRoad: a bus-only road keeps its pavements). A road with
        /// wide pavements, or with bus lanes beside normal lanes, is not one, whatever its walking lanes' width.
        /// </summary>
        public static bool PedStreetRoad(int carLanes, int publicOnlyCarLanes, bool publicTransportRoad) =>
            carLanes > 0 && publicOnlyCarLanes == carLanes && !publicTransportRoad;

        /// <summary>JR-T-058b: one car lane of an edge / node counted for <see cref="PedStreetRoad"/>: a through car lane (not an access).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool PedStreetCounts(uint carLaneFlags) => (carLaneFlags & CarLaneSideConnection) == 0;

        /// <summary>JR-T-058b: a walking lane of a pedestrian street (<see cref="PedStreetRoad"/>) is its own surface unless it is a crossing or a side connection.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool PedStreetLane(bool ownerPedStreet, int pedestrianLaneFlags) =>
            ownerPedStreet && (pedestrianLaneFlags & (ZebraSections.PedestrianCrosswalk | PedestrianSideConnection)) == 0;

        /// <summary>
        /// JR-T-058: the route metres (from point 0) of the point of the car's path nearest (x, z) by clearance (the same
        /// measure as <see cref="Clearance"/>: the segment where the walker is deepest in / nearest to the corridor). Fewer than 2
        /// points: 0.
        /// </summary>
        public static float AlongRoute<T>(ref T pts, float x, float z) where T : struct, IPoints => AlongRoute(ref pts, x, float.NaN, z);

        /// <summary>JR-T-061: <see cref="AlongRoute{T}(ref T, float, float)"/> for a point at height y (segments on another level skipped, as <see cref="Clearance{T}(ref T, float, float, float)"/>).</summary>
        public static float AlongRoute<T>(ref T pts, float x, float y, float z) where T : struct, IPoints
        {
            int n = pts.Count;
            if (n < 2) return 0f;
            float best = float.PositiveInfinity, bestS = 0f, run = 0f;
            float hPrev = pts.H(0);
            for (int i = 0; i < n - 1; i++)
            {
                float hNext = pts.H(i + 1);
                float ax = pts.X(i), az = pts.Z(i), dx = pts.X(i + 1) - ax, dz = pts.Z(i + 1) - az;
                float l2 = dx * dx + dz * dz;
                float l = (float)System.Math.Sqrt(l2);
                float t = l2 > 1e-8f ? ((x - ax) * dx + (z - az) * dz) / l2 : 0f;
                t = t < 0f ? 0f : t > 1f ? 1f : t;
                if (!PavementRoute.SameLevel(pts.Y(i), pts.Y(i + 1), t, y)) { run += l; hPrev = hNext; continue; }
                float px = ax + dx * t - x, pz = az + dz * t - z;
                float d = (float)System.Math.Sqrt(px * px + pz * pz) - (hPrev + (hNext - hPrev) * t);
                if (d < best) { best = d; bestS = run + l * t; }
                run += l;
                hPrev = hNext;
            }
            return bestS;
        }

        /// <summary>JR-T-058: the route metres of the whole polyline.</summary>
        public static float RouteLength<T>(ref T pts) where T : struct, IPoints
        {
            float run = 0f;
            for (int i = 0; i < pts.Count - 1; i++)
            {
                float dx = pts.X(i + 1) - pts.X(i), dz = pts.Z(i + 1) - pts.Z(i);
                run += (float)System.Math.Sqrt(dx * dx + dz * dz);
            }
            return run;
        }

        /// <summary>
        /// JR-T-058: the ROUTE corridor is closed by its car for a walker crossing at route metres <paramref name="along"/> from
        /// point 0: gap = lead (route metres from the car's front to point 0; negative when point 0 is behind the front, e.g. the
        /// car's rear) + along. Then JR-T-053's <see cref="CarCloses"/> unchanged, generalised along the route: coming (G11's
        /// CarBlocks reach within the walker's clear time + 1 s), waiting (standing, crossing within
        /// <see cref="AccessClear.WaitReach"/> ahead of its front, any binding reason), standing beside / on it only when its own
        /// blocker is a walker; past its rear (gap below -(length + <see cref="OnCrossingSlack"/>)): never.
        /// </summary>
        public static bool RouteCloses(float lead, float along, float speed, float braking, float clearTime, bool walkerBound, float carLength, out bool waiting, out float gap)
        {
            gap = lead + along;
            return CarCloses(gap, false, speed, braking, clearTime, true, walkerBound, carLength, out waiting);
        }

        /// <summary>
        /// JR-T-058: the lead of a route corridor whose first point is the car's rear: rear (bounds min z, &lt;= 0) minus front
        /// (bounds max z): minus the car's length.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float RearLead(float back, float front) => (back < 0f ? back : 0f) - (front > 0f ? front : 0f);

        /// <summary>JR-T-058: the route reaches past <see cref="RouteAhead"/> m ahead of the car's front: sample no more.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool PastRouteAhead(float lead, float sampled) => lead + sampled > RouteAhead;
    }
}
