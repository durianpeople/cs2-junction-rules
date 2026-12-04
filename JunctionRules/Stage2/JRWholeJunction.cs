using System.Runtime.CompilerServices;
using System.Threading;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Pathfind;
using Game.Prefabs;
using Game.Vehicles;
using JunctionRules.Core;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;

namespace JunctionRules.Stage2
{
    /// <summary>
    /// Stage 2, job side: the whole-junction rule as the copy's lane-speed iterator (Vanilla/JRCarLaneSpeedIterator.cs)
    /// calls it from its JR-STAGE2 blocks. One value lives in each iterator (one per car and step, a local of the
    /// navigation job), so all state here is per car; nothing is shared between threads except the debug counters and
    /// the safety-event table (Interlocked, debug only). Burst-compatible: blittable fields, no managed allocations.
    ///
    /// Per junction lane (BeginLane, once per CheckOverlappingLanes call): find the entry spot W (0.2.3: the only spot;
    /// the whole path is one decision), where the car is and the first uncrossed point. Per overlap (InScope): classify
    /// it (Core/StretchRule.cs: Deciding / Safety / Crossing / Stock) and, when Deciding or Safety, the car's own arrival
    /// time at it (0.2.3, Core/ArrivalTime.cs, the game's own motion). Per stock yield demand: leave the game's value
    /// (Stock), stop at W or before the first uncrossed point (StopAtSpot) or drop the give-way (Suppress). 0.2.3 also
    /// projects the other cars to that arrival time: the stock 2 s look-ahead becomes 2 s + arrival time
    /// (AfterProjection) and cars on the lanes feeding a conflicting lane count as virtual reservations
    /// (FeedingLaneYield). With m_Mode == 0 every entry point returns at its first test.
    /// </summary>
    public partial struct JRWholeJunction
    {
        /// <summary>The stock reservation time step (CarNavigationSystem.ReserveNavigationLanes: timeStep = 4f / 15f).</summary>
        public const float ReservationTimeStep = 4f / 15f;

        public ComponentLookup<NodeLane> m_NodeLaneData;
        // 0.2.3: read-only stock lookups for the feeding lanes of a conflicting junction lane (the job's own read-only
        // m_OwnerData / m_LaneData / m_Lanes, plus the S2-20 ConnectedEdge lookup).
        public ComponentLookup<Owner> m_OwnerData;
        public ComponentLookup<Lane> m_LaneData;
        public BufferLookup<Game.Net.SubLane> m_SubLanes;
        public BufferLookup<ConnectedEdge> m_ConnectedEdges;
        /// <summary>Debug counters (created only when counting; the job's persistent array).</summary>
        public NativeArray<long> m_Counters;
        /// <summary>Stage2Mode bits; 0 = off. Never holds Stage2Mode.NoPushPeople (stripped in Create, see m_NoPushPeople).</summary>
        public int m_Mode;
        /// <summary>
        /// 0.3.2 (JR-T-004): setting "Cars never push through people on crossings" (Stage2Mode.NoPushPeople, kept out of
        /// m_Mode so the 0.2.x code's "m_Mode == 0" exits are unchanged). Read only by blocks S2-08 / S2-08b / S2-11.
        /// </summary>
        public bool m_NoPushPeople;
        /// <summary>
        /// 0.3.3 (JR-T-006): the whole vehicle's length, trailers included (Stage2/JRVehicleLength.cs, the JR-T-002d
        /// length), handed in by S2-21 as a per-car local (never a job field). Used only for the crossing fit test.
        /// </summary>
        public float m_VehicleLength;

        /// <summary>Set by IterateFirstLane (S2-02): the car's current lane(s); feeding lanes equal to them are its own approach.</summary>
        public Entity m_CurrentLane;
        public Entity m_CurrentLane2;

        // ---- state of the junction lane being checked (BeginLane) ----
        public bool m_LaneActive;
        /// <summary>The car's front is past the entry spot W (0.2.0 "committed").</summary>
        public bool m_Committed;
        public bool m_Inverse;
        /// <summary>Entry spot W in the game's lane offsets (as 0.2.0).</summary>
        public float m_Spot;
        /// <summary>Spot, stretch and the car's place in it (Core/StretchRule.cs; one stretch since 0.2.3).</summary>
        public StretchState m_Stretch;
        /// <summary>Set by IterateFirstLane, cleared by IterateNextLane: the lane being checked is the car's current lane.</summary>
        public bool m_FirstLane;
        /// <summary>The car's front is past the entry spot of its current lane (it is inside the junction's paths).</summary>
        public bool m_Inside;
        private Entity m_LaneEntity;
        /// <summary>0.3.3: the lane's overlap buffer (BeginLane), for the crossing fit test (Core/CrossingPoint.cs).</summary>
        private DynamicBuffer<LaneOverlap> m_LaneOverlaps;

        // ---- 0.2.3: the car's own motion for the arrival time (BeginLane) ----
        private CarData m_Car;
        private float m_Speed;
        private float m_TimeStep;
        /// <summary>The junction lane's stock drive speed (GetMaxDriveSpeed: speed limit and turn cap, lane wear).</summary>
        private float m_DriveSpeed;
        /// <summary>Metres from the car's front to the start of the junction lane (0 when on it).</summary>
        private float m_DriveFrom;
        private float m_DeltaU;
        private float m_DeltaValue;
        private bool m_OwnStartRead;
        private bool m_HasOwnStart;
        private PathNode m_OwnStart;
        /// <summary>Diagnostics: the car stands at its entry spot (points are sampled for the timing log).</summary>
        private bool m_AtSpot;

        // ---- the overlap being checked (InScope, once per overlap before the game's yield and object checks) ----
        public PointPhase m_OvPhase;
        public float m_OvStopWait;
        public float m_OvStart;
        /// <summary>0.2.3: the car's own arrival time at this overlap (Deciding / Safety), else 0.</summary>
        public float m_OvDelta;

        // ---- per-car results for the debug counters ----
        public bool m_Decision;
        public bool m_HasLater;
        public float m_LaterSpeed;
        public bool m_HasInsideYield;
        public float m_InsideYieldSpeed;
        public bool m_HasInsideCrossing;
        public float m_InsideCrossingSpeed;
        public bool m_HasSafety;
        public float m_SafetySpeed;
        public bool m_ProjectedLaneHit;
        public bool m_FeedingLaneHit;

        // ---- 0.2.4: cheap feeding scan (per car-update; Core/FeedingScan.cs) ----
        private FeedScanMemo<PathNode> m_FeedMemo;
        private int m_FeedCarsRead;
        private bool m_AheadRead;
        private bool m_HasAhead;
        // ---- 0.2.4: turning across oncoming gives way (Core/TurnAcross.cs) ----
        /// <summary>This overlap: the other lane is a turner that gives way to the car and its reservation alone does not hold it.</summary>
        private bool m_OvDiscountReservation;
        private bool m_OwnTurnRead;
        private uint m_OwnFlags;
        private PathNode m_OwnTurnStart;
        private PathNode m_OwnTurnEnd;
        private int m_TurnOverrides;
        private int m_TurnDiscounts;
        // diagnostics (counted only when counting)
        private int m_FeedScans;
        // JR-T-055b (review F1): moving seen vehicles whose frame ring was matched / not matched (brake lights read / not read)
        private int m_StopFramesMatched;
        private int m_StopFramesUnmatched;
        private int m_FeedFollowerSkips;
        private int m_FeedMemoSkips;
        private int m_FeedCapHits;
        // ---- 0.3.2: crossing give-ups refused this car-step (counted only when counting) ----
        private bool m_RefusedTimer;
        private bool m_RefusedStanding;
        private bool m_RefusedCyclist;
        // ---- 0.3.3: unsafe-lane feeding skips; crossings judged at the crossing / kept at W (counted only when counting) ----
        private bool m_FeedUnsafeSkip;
        private bool m_CrossingAtCrossing;
        private bool m_CrossingNoFit;

        // ---- 0.4.1 (JR-T-009): cars never stop on a zebra (Core/ZebraSections.cs) ----
        /// <summary>Setting "Cars never stop on a zebra" (Stage2Mode.ZebraClear, stripped from m_Mode in Create).</summary>
        public bool m_ZebraRule;
        /// <summary>The owner's room margin past a zebra (m).</summary>
        public float m_RoomMargin;
        /// <summary>The car's navigation lanes (S2-26), for the room-past scan beyond the junction lane.</summary>
        private DynamicBuffer<CarNavigationLane> m_Path;
        private bool m_HasPath;
        /// <summary>The lane being checked has zebras and its spots are the zebra sections (BeginZebras).</summary>
        public bool m_ZebraActive;
        private ZebraLayout m_ZebraLayout;
        /// <summary>Zebra starts of the active lane (driving coordinates).</summary>
        private WaitingSpots m_ZebraStarts;
        /// <summary>The overlap being checked is a zebra of the active lane.</summary>
        private bool m_OvZebra;
        private bool m_HasZebraPeople;
        private float m_ZebraPeopleSpeed;
        private bool m_HasZebraCs;
        private float m_ZebraCsSpeed;
        private bool m_HasZebraRoom;
        private float m_ZebraRoomSpeed;
        private bool m_ZebraMergedSeen;
        /// <summary>0.4.1 (JR-T-009-r): this car-step a zebra section was decided early at the previous spot (cannot stop before it).</summary>
        private bool m_ZebraEarlySeen;
        /// <summary>0.4.1 (JR-T-009-r): this car-step the room scan met a further zebra (another node) inside its window.</summary>
        private bool m_ZebraFurtherSeen;
        /// <summary>0.4.1 (JR-T-009-r, probe): this car-step the room scan read a LaneObject buffer not in curve order.</summary>
        private bool m_ZebraUnsortedSeen;

        // ---- JR-T-033 (1.4.0): wait for a zebra right before the zebra (Core/ZebraDriveUp.cs; methods in Stage2/JRZebraDriveUp.cs) ----
        /// <summary>A drive-up is on for this lane: people on zebra m_DriveUpStart of section m_DriveUpSection hold the car right before it.</summary>
        private bool m_DriveUp;
        private int m_DriveUpSection;
        private float m_DriveUpStart;
        /// <summary>The car's arrival time at the target zebra (s).</summary>
        private float m_DriveUpDeltaZebra;
        /// <summary>The people's estimated wait plus the clear time (s) added to the gap window of the section's points.</summary>
        private float m_DriveUpWait, m_DriveUpClear;
        /// <summary>Why people on a merged zebra hold the car at its spot (ZebraDriveUp.Reason; None = no such hold).</summary>
        private byte m_DriveUpReason;
        /// <summary>The section being crossed (front past its spot): its first zebra still ahead that the car can stop before (2 = none).</summary>
        private int m_CrossSection;
        private float m_CrossZebra;
        /// <summary>Bit i: m_ZebraStarts[i] lies after m_CrossZebra in the crossing section and the car would not fit clear of the zebras before it.</summary>
        private int m_CrossNoFit;
        /// <summary>The overlap being checked is a vehicle point of the drive-up section: its gap is judged over the drive-up window.</summary>
        public bool m_OvDriveUp;
        /// <summary>The overlap being checked is a zebra whose people hold the car right before the target zebra (drive-up).</summary>
        private bool m_OvDriveUpZebra;

        // ---- 0.4.2 (JR-T-010): cars obey yellow boxes (Core/BoxDriving.cs; methods in Stage2/JRYellowBox.cs) ----
        /// <summary>Setting "Cars obey yellow boxes" (Stage2Mode.BoxObey, stripped from m_Mode in Create).</summary>
        public bool m_BoxRule;
        private bool m_BoxJunctions;
        private bool m_BoxEntrances;
        /// <summary>JR-T-022: setting "Look past the car in front at a box" (Stage2Mode.BoxLookPast; RoomScan.LookPast in box room tests).</summary>
        private bool m_BoxLookPast;
        /// <summary>JR-T-022 (probe): this car-step a box room test let the car go only because it looked past the car in front.</summary>
        private bool m_LookPastAdmitted;
        // ---- JR-T-022d: the look-past's building test (Stage2/JRSight.cs) ----
        /// <summary>JR-T-022d: SetSight ran (the pointers below are valid inside the job's Execute).</summary>
        private bool m_SightLookups;
        private unsafe Colossal.Collections.NativeQuadTree<Entity, QuadTreeBoundsXZ>* m_SightTree;
        private unsafe ComponentLookup<Transform>* m_SightTransforms;
        private unsafe ComponentLookup<Game.Buildings.Building>* m_SightBuildings;
        /// <summary>
        /// JR-T-022d: the current look-past room scan knows the driver's position, so buildings are tested on the straight line
        /// and the next junction no longer ends the sight (FurtherBoxes); without it the next-junction cut stays (conservative).
        /// </summary>
        private bool m_SightEye;
        /// <summary>
        /// JR-T-040 (1.6.0): the look-ahead settings (Core LookTuning: sight radius, who blocks the view (1.6.5: the "clearly moving" speed is gone, JR-T-055),
        /// give-way look-ahead time); 0 = every default (exactly 1.5.0). Handed over next to the mode (S2-23 m_JRTuning).
        /// </summary>
        private int m_Tuning;
        /// <summary>JR-T-040 (why slowed, tracked car only): the last look-past scan's hidden vehicles (by a vehicle / a building) and the first occluder.</summary>
        private int m_WhyHidV, m_WhyHidB;
        private long m_WhyOcc;
        public int WhyHiddenVehicles => m_WhyHidV;
        public int WhyHiddenBuildings => m_WhyHidB;
        public long WhyOccluder => m_WhyOcc;
        /// <summary>JR-T-088 step 4e: vehicles / lights the carry-on feed dropped at its caps in the last look-past (why-note).</summary>
        private int m_WhyFeedCap;
        public int WhyFeedCapHits => m_WhyFeedCap;
        /// <summary>JR-T-089 F2(d): metres the last look-past read along the car's path (read end, cut by the sight; 0 = none; why-note).</summary>
        private float m_WhyReadM;
        public float WhySightReadMetres => m_WhyReadM;

        // 0.4.10 (G18): m_BoxEntranceLength removed: bands are the painted windows (JRBoxEdges), not t + the box length.
        /// <summary>SetBoxes ran (the box lookups below are valid).</summary>
        private bool m_BoxLookups;
        private ComponentLookup<JunctionRules.Boxes.YellowBoxJunction> m_BoxJunctionData;
        private ComponentLookup<Game.Net.EdgeLane> m_EdgeLaneData;
        /// <summary>
        /// 0.4.3: the boxed car exits (Stage2/JRBoxEdges.cs). A POINTER to the navigation job's single copy (its field
        /// m_JRBoxEdges, S2-26), so the ~1 KB list is not zeroed / copied with every car's iterator. Valid only inside the
        /// job's Execute (the job struct does not move while it runs); null until SetBoxes (m_BoxLookups guards every read).
        /// </summary>
        private unsafe JRBoxEdges* m_BoxEdges;
        /// <summary>JR-T-030 (review F1): SetRoadArms ran; the road and edge lookups for counting a node's road arms (RoadArms).</summary>
        private bool m_ArmLookups;
        private ComponentLookup<Game.Net.Road> m_ArmRoadData;
        private ComponentLookup<Game.Net.Edge> m_ArmEdgeData;
        /// <summary>0.4.10 (sweep): the lane signals, for "a light inside the room window past a box" (SetBoxes).</summary>
        private ComponentLookup<LaneSignal> m_BoxSignalData;
        /// <summary>0.4.10 (review R1): the signal lane whose red / amber blocked the last box room scan (Entity.Null = none).</summary>
        private Entity m_LastLightLane;
        /// <summary>0.4.10 (review R1): the light the car's binding box hold waits for, and that hold's speed (block S2-52 petitions it).</summary>
        private Entity m_LightPetitionLane;
        private float m_LightPetitionSpeed;
        /// <summary>The lane being checked (BeginLane, Whole junction) is a lane of a boxed junction. 1.5.0 (JR-T-038): its decision is
        /// no longer moved to the stop line; it marks the lane for the spot room re-check (S2-37) and the box counters.</summary>
        private bool m_BoxLane;
        private bool m_HasBoxRoom;
        private float m_BoxRoomSpeed;
        /// <summary>1.5.0 (JR-T-038): this car-step a car was held at its whole-junction spot inside a box (before its first live conflict).</summary>
        private bool m_HasBoxSpotWait;
        private float m_BoxSpotWaitSpeed;
        /// <summary>JR-T-013b (G3; 1.5.0 every boxed lane): this car-step a car was held at its spot in the box because its exit had no room (S2-37).</summary>
        private bool m_HasBoxSpotRoom;
        // JR-T-063: the last box room test's could-stop verdict (HasRoomPast with couldStop), for the ease in JRYellowBox
        private bool m_BoxEaseShort;
        private bool m_BoxEaseRemembered;
        private Entity m_BoxEaseLeader;
        private float m_BoxEaseCredit;
        // JR-T-071: the binding leader's travel credit (m; 0 = none)
        private float m_BoxEaseTravel;
        private long m_BoxEaseKey;
        // JR-T-063 (probe): counted this update: an ease starts / could-stop short but too close or too fast to ease (carries on; once per approach)
        private bool m_HasBoxEase;
        private bool m_HasBoxEaseCarryOn;
        // JR-T-063f (review 3, probe): an ease hysteresis record / carry-on note found no free slot this update
        private bool m_HasBoxEaseMemoryFull;
        private float m_BoxSpotRoomSpeed;
        private bool m_HasEntranceMain;
        private float m_EntranceMainSpeed;
        private bool m_HasEntranceLeaving;
        private float m_EntranceLeavingSpeed;
        /// <summary>JR-T-014c (G9): this car-step a vehicle turning into a building was held before the box (no room on its way in).</summary>
        private bool m_HasEntranceEntering;
        private float m_EntranceEnteringSpeed;

        // ---- 0.4.4 (JR-T-012): vehicles leaving buildings give way (Core/ExitGiveWay.cs; methods in Stage2/JRExitGiveWay.cs) ----
        /// <summary>Setting "Vehicles leaving buildings give way" (Stage2Mode.ExitGiveWay, stripped from m_Mode in Create).</summary>
        public bool m_ExitRule;
        /// <summary>JR-T-087 (1.13.0): setting "Roundabout entries give way and need room" (LookTuning bit 25 clear; Stage2/JRRoundaboutEntry.cs).</summary>
        public bool m_RbEntryRule;
        /// <summary>JR-T-087 (S2-64 -> S2-65): the roundabout entry lane JR judged at its spot in the current lane read (Entity.Null = none).</summary>
        private Entity m_RbJudgedLane;
        /// <summary>SetExits ran (the exit lookups below are valid).</summary>
        private bool m_ExitLookups;
        /// <summary>The game's traffic side (navigation job m_LeftHandTraffic); labels crossing holds only.</summary>
        private bool m_ExitLeftHand;
        private ComponentLookup<Game.Buildings.Building> m_ExitBuildingData;
        private ComponentLookup<Game.Net.Edge> m_ExitEdgeData;
        /// <summary>S2-30 -> S2-31: held on its building Connection lane this update.</summary>
        private bool m_ExitWaiting;
        private bool m_HasExitHold;
        private float m_ExitHoldSpeed;
        private bool m_HasExitBox;
        private float m_ExitBoxSpeed;
        private bool m_ExitAcross;
        private bool m_ExitSpawn;
        private bool m_ExitGo;
        private bool m_ExitEmergency;
        private bool m_ExitCapHit;
        // ---- 0.4.7 (JR-T-013a, G1): every way out judged; decision facts for the hand-over counters and the exit trace ----
        /// <summary>An exit decision (gap / box) was taken for this vehicle in this update (any hook but S2-29).</summary>
        private bool m_ExitDecided;
        private ExitGiveWay.Decision m_ExitDecision;
        private bool m_ExitBoxed;
        private bool m_ExitLaneCap;
        private bool m_ExitVehicleCap;
        /// <summary>The joined road lane belongs to a junction node (conflicts from its LaneOverlaps).</summary>
        private bool m_ExitNodeJoin;
        /// <summary>The lane / object the decision was for, its navigation flags and the joined road lane's owner (trace).</summary>
        private Entity m_ExitFrom;
        private uint m_ExitFromFlags;
        private Entity m_ExitRoadOwner;
        /// <summary>Review F6: the building road joins a signalled arm (the signal decides; trace reason).</summary>
        private bool m_ExitSignalArm;
        // ---- 0.4.8 (JR-T-014, G7): driveway exits decide everything before the sidewalk (S2-29) ----
        /// <summary>S2-29 took the full decision (gap + room / box) this update while the vehicle could still stop before the sidewalk.</summary>
        private bool m_DriveJudged;
        private ExitGiveWay.Decision m_DriveDecision;
        private bool m_DriveBoxed;
        /// <summary>The drive lane that decision was for.</summary>
        private Entity m_DriveLane;
        /// <summary>The S2-29 hold this update (speed), for the "held before the sidewalk" counters.</summary>
        private bool m_HasDriveHold;
        private float m_DriveHoldSpeed;
        private bool m_DriveRoomHold;
        /// <summary>Review F4: the decision was taken at the first road lane, the vehicle could no longer stop before the sidewalk.</summary>
        private bool m_DriveLate;
        // ---- 0.4.9 (JR-T-015): G12 crossings counted where the front passes the sidewalk spot; commit after a Go; G15 entrants ----
        /// <summary>S2-26 SetEvents: the shared event table (JRStage2Bridge.SafetyEvents, always created) and this step's frame.
        /// 0.4.9 reads it for DRIVING (a standing Go commits a driveway exit; an entrant held for room is not "present" at an
        /// exit), so it is handed in whenever the exit or box rule is on, not only while counting.</summary>
        private bool m_HasEvents;
        private NativeArray<long> m_Events;
        private uint m_EventFrame;
        /// <summary>
        /// JR-T-057 (S2-26 SetEvents): the proved-blocked memory (JRStage2Bridge.ProvedBlockedTable, Core ProvedBlocked; always
        /// created). Each car reads and writes only its own records (keyed by its entity), on its own update.
        /// </summary>
        private bool m_HasProvedTable;
        private NativeArray<long> m_ProvedTable;
        /// <summary>G12: this update the vehicle's front is past its driveway exit's sidewalk spot (or past every road conflict).</summary>
        private bool m_DrivePast;
        /// <summary>G12: of those, past the spot while its exit's lanes are still ahead (a crossing in progress: counted once per episode).</summary>
        private bool m_DriveCrossing;
        /// <summary>G12: a Go judgement still stood when the front passed the spot (the crossing was judged).</summary>
        private bool m_DriveGoStood;
        /// <summary>G12 (review F3): this update the vehicle crossed committed (Go standing, moving): NoteExit refreshes its Go.</summary>
        private bool m_DriveCommitted;
        /// <summary>G15: this update the vehicle was held before a box because its way INTO a building is full (recorded for exits nearby).</summary>
        private bool m_EnteringHeld;
        /// <summary>G15 (counting): this update an exit did not wait for a standing vehicle that waits for room into a building.</summary>
        private bool m_ExitEntrantIgnored;
        // ---- 0.4.11 (JR-T-017, G21): vehicles turning INTO a building give way (JRExitGiveWay.EntryRoadHold) ----
        /// <summary>G21: the running gap scan is an entrant's (VehiclesBlock also skips standing vehicles that wait for a gap to turn in).</summary>
        private bool m_EntryScan;
        /// <summary>G21: this update's entry gap hold is already recorded in the event table.</summary>
        private bool m_EntryGapNoted;
        /// <summary>G21 (counting): this car-step a turn into a building was judged for a gap.</summary>
        private bool m_EntryJudged;
        /// <summary>G21 (counting): the entry gap hold (before the box line or at the drive start).</summary>
        private bool m_HasEntryGap;
        private float m_EntryGapSpeed;
        /// <summary>G21 review 2 F3: the boxed way in BeginLane left out this car-step (BeginZebras leaves it out too).</summary>
        private Entity m_SkippedWayIn;
        /// <summary>G25 (counting): this car-step the game's room hold at an unboxed junction was skipped (crossings clear).</summary>
        private bool m_StockRoomSkipped;
        /// <summary>G23 (owner): the last person S2-53 classified (true = waiting, not crossing); skipped persons never reach S2-08b,
        /// so a true here at S2-08b means the G11 floor kept the check (guard counter).</summary>
        private bool m_PersonWaitingNow;
        /// <summary>G23 (counting): a waiting person was skipped this car-step; the guard: held for a waiting person (must be 0).</summary>
        private bool m_PeopleWaitingSkipped, m_HeldForWaitingPerson;
        /// <summary>G23 (counting): this car-step a standing person beside (not on) the car's way over a crossing got the game's creep, not a full stop.</summary>
        private bool m_PeopleBesideCreep;
        /// <summary>JR-T-033 (B1, 1.4.0): the car lane being checked is a building access (Core/AccessCrossing.cs): its pavement is no
        /// zebra and no whole-junction crossing; set by BeginLane / BeginZebras. m_LastNoPushAccess: the last NoPushPedestrian ran
        /// on an access (why id). m_AccessStanding / m_AccessHeld: counters (Counting only).</summary>
        private bool m_LaneAccess, m_LastNoPushAccess, m_AccessStanding, m_AccessHeld;
        /// <summary>G23 (counting): a gap scan did not count a vehicle standing in a queue held by a red light as present.</summary>
        private bool m_RedQueueIgnored;
        /// <summary>G22 (counting): this car-step the same-exit-lane exception let the car into / on through a junction box without exit room; standing in a box under it.</summary>
        private bool m_BoxSameExitEntry, m_BoxSameExitStanding;
        /// <summary>G21 review 1 (counting): the turn-in spot moved back to keep another drive's crossing clear; committed without a hold (could not stop before its spot).</summary>
        private bool m_EntryKeptClear, m_EntryCommitted;
        /// <summary>G21 box rule: the curve lookup kept by BoxHold (S2-28) for BeginLane's WayInBoxed.</summary>
        private ComponentLookup<Curve> m_BoxCurves;
        private bool m_HasBoxCurves;
        /// <summary>G21 box rule (counting): this car-step the whole-path decision on a boxed way in was left out (decided at the box line).</summary>
        private bool m_EntryWholePathSkipped;
        /// <summary>G21 (counting, owner: every access): of the judged / held, at an UNBOXED access; judged at a gate / lot / parking way in.</summary>
        private bool m_EntryJudgedUnboxed, m_EntryGapUnboxed, m_EntryJudgedOther;
        /// <summary>G21 (counting): an entrant's scan did not wait for a standing vehicle that itself waits to turn in.</summary>
        private bool m_EntryEntrantIgnored;
        /// <summary>G17: the vehicle the current hook's hold waits for (HoldBlocker).</summary>
        private Entity m_LastBlocker;
        /// <summary>0.4.12 (G27, trace only): the exit gap scan's blocker was standing (Core ExitTrace.Standing); per judgement.</summary>
        private bool m_LastBlockerStanding, m_DriveBlockerStanding, m_ExitBlockerStanding;
        /// <summary>0.4.12 (G28): the road lane a same-exit-lane exiter joins (Null = no exception this update); scanning its merge; exception used.</summary>
        private Entity m_G28JoinLane, m_G28Latched;
        private bool m_G28Scan, m_G28Used, m_G28Queue;
        /// <summary>0.4.12 owner decision revised (counter only): the ENTERED footprint has a zebra under it; the last G22 admission's / G28 check's footprint had one.</summary>
        private bool m_SameExitZebraTail, m_LastAdmitZebra, m_G28ZebraTail;
        /// <summary>0.4.12 (G29): the pedestrian lookup BoxHold received this update (for SkipStockRoomHold's G22 test).</summary>
        private ComponentLookup<Game.Net.PedestrianLane> m_BoxPedestrians;
        private bool m_HasBoxPedestrians, m_StockSkipBoxed, m_BoxNoseLight;
        /// <summary>0.4.12 (G29 nose trace): the box (node, or the road edge of an exit band) and how far the front stood past its line.</summary>
        private Entity m_NoseOwner;
        private float m_NoseFront;
        /// <summary>JR-T-024 (Stage2/JRExitZebraWait.cs): the box lane whose exit zebra (start, driving coordinates) the car may wait
        /// before this car-step (people walking, room free now); set by BoxHold, read by PedestrianDistance; Null = none.</summary>
        private Entity m_ZebraGoLane;
        /// <summary>JR-T-024b (SetBoxes): the creature lookup (the game's people test, O2) and the car's own blocker of its last
        /// step (the game's Blocker component, O3: counting only).</summary>
        private ComponentLookup<Game.Creatures.Creature> m_BoxCreatures;
        private Entity m_CarBlocker;
        private float m_ZebraGoStart;
        /// <summary>JR-T-024 (counters): standing in a box at its exit zebra while people are on it; held at the line for the exit zebra.</summary>
        private bool m_BoxZebraWait, m_HasBoxZebraLine;
        private float m_BoxZebraLineSpeed;
        /// <summary>G15b (final review): this car-step a room scan was blocked by a vehicle standing across the lane from a driveway.</summary>
        private bool m_SideHeld;
        /// <summary>0.4.10 (G19, probe): the last HasRoomPast with freeNow found no room only because a moving queue no longer counts.</summary>
        private bool m_FreeNowHeld;
        /// <summary>0.4.10 (G19, probe): a box hold that bound this car-step was due to the free-now rule only (counter BoxHeldFreeNow).</summary>
        private bool m_HasBoxFreeNow;
        private float m_BoxFreeNowSpeed;
        /// <summary>0.4.10 (owner nose rule, probe): a box hold that bound with the front bumper past its line (counter BoxNosePast, must be 0).</summary>
        private bool m_BoxNose;
        /// <summary>0.4.10 (probe): standing with a part of the body inside a box (counter BoxStoodInside; not at the right-turn spot).</summary>
        private bool m_BoxStoodInside;

        /// <summary>0.4.8 trace: the exit's position (drive lane start / join point) of this update's decision.</summary>
        private float2 m_ExitPoint;
        /// <summary>Setting "Exit trace (log)": the ring (Stage2/JRStage2Bridge.cs TraceRing) handed in by S2-26 SetTrace.</summary>
        private bool m_TraceOn;
        private NativeArray<long> m_TraceRing;

        // ---- JR-T-013b (G4): watch one junction (Core/JunctionWatch.cs; methods in Stage2/JRJunctionWatch.cs) ----
        /// <summary>The watched node (S2-21 SetWatch; Entity.Null = off, nothing recorded).</summary>
        private Entity m_WatchNode;
        /// <summary>This car-step the iterator checked a lane of the watched node (BeginLane).</summary>
        private bool m_WatchSeen;

        // JR-T-014d (G11) BEGIN: people give way at unmarked crossings (methods in Stage2/JRUnmarkedCrossing.cs)
        /// <summary>Setting "People give way at unmarked crossings" (Stage2Mode.UnmarkedGiveWay, stripped from m_Mode in Create).</summary>
        public bool m_UnmarkedRule;
        /// <summary>This car-step already counted a "not held for people" (always-on counter, once per car-step).</summary>
        private bool m_UnmarkedSkipCounted;
        /// <summary>This car-step already counted / recorded a safety-floor brake for a person already crossing.</summary>
        private bool m_UnmarkedFloorCounted;
        // JR-T-014d (G11) END

        public bool RuleOn
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (m_Mode & Stage2Mode.Rule) != 0;
        }

        public bool Counting
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (m_Mode & Stage2Mode.Count) != 0;
        }

        /// <summary>The overlap being checked gets the arrival-time projection (rule on, Deciding or Safety).</summary>
        public bool Projecting
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => RuleOn && (m_OvPhase == PointPhase.Deciding || m_OvPhase == PointPhase.Safety);
        }

        public static JRWholeJunction Create(int mode, ComponentLookup<NodeLane> nodeLaneData, ComponentLookup<Owner> ownerData,
            ComponentLookup<Lane> laneData, BufferLookup<Game.Net.SubLane> subLanes, BufferLookup<ConnectedEdge> connectedEdges,
            NativeArray<long> counters, float vehicleLength = 0f, int tuning = 0)
        {
            JRWholeJunction j = default;
            j.m_Tuning = tuning;   // JR-T-040 (0 = defaults)
            // 0.3.2: the no-push setting travels in the same handed-over int but is not part of the stage 2 mode.
            j.m_NoPushPeople = (mode & Stage2Mode.NoPushPeople) != 0;
            // 0.4.1: so does the zebra rule with its room margin.
            j.m_ZebraRule = (mode & Stage2Mode.ZebraClear) != 0;
            j.m_RoomMargin = Stage2Mode.ZebraMargin(mode);
            // 0.4.2: and the yellow box rule (the margin bits are shared).
            j.m_BoxRule = (mode & Stage2Mode.BoxObey) != 0;
            j.m_BoxJunctions = (mode & Stage2Mode.BoxJunctions) != 0;
            j.m_BoxEntrances = (mode & Stage2Mode.BoxEntrances) != 0;
            j.m_BoxLookPast = (mode & Stage2Mode.BoxLookPast) != 0;   // JR-T-022
            j.m_LightPetitionSpeed = float.MaxValue;   // 0.4.10 (review R1): no light to ask for
            // 0.4.4: and the exit give-way rule.
            j.m_ExitRule = (mode & Stage2Mode.ExitGiveWay) != 0;
            // JR-T-014d (G11): and people give way at unmarked crossings.
            j.m_UnmarkedRule = (mode & Stage2Mode.UnmarkedGiveWay) != 0;
            // JR-T-087 (1.13.0): the roundabout entry rule travels in the tuning int (bit 25 = off; default on)
            j.m_RbEntryRule = !LookTuning.RoundaboutEntryOff(tuning);
            mode &= ~Stage2Mode.Stripped;
            j.m_Mode = mode;
            j.m_VehicleLength = vehicleLength;
            if (mode != 0 || j.m_ZebraRule || j.m_BoxRule || j.m_ExitRule || j.m_RbEntryRule)
            {
                j.m_NodeLaneData = nodeLaneData;
                j.m_OwnerData = ownerData;
                j.m_LaneData = laneData;
                j.m_SubLanes = subLanes;
                j.m_ConnectedEdges = connectedEdges;
                if ((mode & Stage2Mode.Count) != 0) j.m_Counters = counters;
            }
            return j;
        }

        /// <summary>The lane's overlaps as conflict points in driving coordinates (red-held road lanes are not live).</summary>
        private struct OverlapConflicts : IConflictList
        {
            public DynamicBuffer<LaneOverlap> m_Overlaps;
            public bool m_Inverse;
            /// <summary>Bit i = overlap i is held by red (first 64 overlaps; the rest are looked up).</summary>
            public ulong m_Held;
            public ComponentLookup<LaneSignal> m_Signals;

            public int Count => m_Overlaps.Length;

            public bool Conflict(int i, out float start, out float end)
            {
                LaneOverlap o = m_Overlaps[i];
                bool held = i < 64 ? (m_Held & (1UL << i)) != 0 : HeldByRed(o, ref m_Signals);
                return StretchGeometry.ToConflict((int)o.m_Flags, o.m_ThisStart, o.m_ThisEnd, m_Inverse, held, out start, out end);
            }
        }

        /// <summary>0.3.3: the lane's overlaps with their raw flags in driving coordinates (Core/CrossingPoint.cs).</summary>
        private struct OverlapRanges : IOverlapRanges
        {
            public DynamicBuffer<LaneOverlap> m_Overlaps;
            public bool m_Inverse;

            public int Count => m_Overlaps.Length;

            public void Get(int i, out int flags, out float start, out float end)
            {
                LaneOverlap o = m_Overlaps[i];
                flags = (int)o.m_Flags;
                StretchGeometry.ToConflict(flags, o.m_ThisStart, o.m_ThisEnd, m_Inverse, false, out start, out end);
            }
        }

        /// <summary>The game's own motion functions on the car's prefab data (Core/ArrivalTime.cs ICarMotion).</summary>
        private struct GameMotion : ICarMotion
        {
            public CarData m_Car;

            public float MaxNextSpeed(float speed, float timeStep) => VehicleUtils.CalculateSpeedRange(m_Car, speed, timeStep).max;

            public float MinNextSpeed(float speed, float timeStep) => VehicleUtils.CalculateSpeedRange(m_Car, speed, timeStep).min;

            public float BrakingSpeed(float distance, float maxResultSpeed, float timeStep) =>
                VehicleUtils.GetMaxBrakingSpeed(m_Car, distance, maxResultSpeed, timeStep);
        }

        private static bool HeldByRed(LaneOverlap o, ref ComponentLookup<LaneSignal> signals)
        {
            int flags = (int)o.m_Flags;
            // Only red holds a lane; amber (SafeStop) is live (owner ruling 14 Nov 2026). Track lanes are always live.
            return (flags & WholePathRule.Road) != 0 && (flags & WholePathRule.Track) == 0
                && signals.TryGetComponent(o.m_Other, out LaneSignal s) && WholePathRule.IsHeldByRed((int)s.m_Signal);
        }

        /// <summary>
        /// Start of CheckOverlappingLanes for one lane: decide whether the rule covers this lane (a node lane with at
        /// least one conflict point), find its entry spot W, where the car is and the first uncrossed point of its path.
        /// origDistance is the game's value after its own "- margin". The car, its speed, the time step and the lane's
        /// speed limit (the value the game passes to CheckOverlappingLanes, speed-limit factor applied) feed the game's
        /// can-stop test and, 0.2.3, the arrival time: drive speed = VehicleUtils.GetMaxDriveSpeed(car, lane) with that
        /// limit, reduced by lane wear (ModifyDriveSpeed) exactly as IterateFirstLane / IterateNextLane do.
        /// </summary>
        public void BeginLane(Entity lane, DynamicBuffer<LaneOverlap> overlaps, ref ComponentLookup<LaneSignal> signals,
            ref ComponentLookup<Game.Net.CarLane> carLanes, ref ComponentLookup<LaneCondition> laneConditions,
            float curveX, float length, float origDistance, float margin, bool inverse, CarData car, float currentSpeed,
            float timeStep, float speedLimit)
        {
            m_LaneActive = false;
            m_Committed = false;
            m_Inside = false;
            m_BoxLane = false;
            m_LaneAccess = IsAccess(lane, ref carLanes);   // JR-T-033 (B1)
            if (!m_NodeLaneData.HasComponent(lane)) return;
            // 0.4.11 (G21, owner 17 Nov: a vehicle turning into a building never waits in the box; the UK in-box turn spot does
            // not apply to turning into buildings): a drive's way in that leaves its road inside a painted box is decided at the
            // box line by the entry rule (JRExitGiveWay.EntryRoadHold, oncoming gap) and the G9 room hold, both on the road lane
            // before it; no second whole-path decision with its spot inside the box (0.4.8-0.4.10 waited there, nose at the
            // oncoming lane). The game's own checks on the way in stay (a vehicle physically in its path).
            if (m_ExitRule && m_BoxRule && carLanes.TryGetComponent(lane, out Game.Net.CarLane wayIn) && EntryGiveWay.IsDrivewayEntryLane((uint)wayIn.m_Flags) && WayInBoxed(lane, ref carLanes))
            {
                if (Counting) m_EntryWholePathSkipped = true;
                m_SkippedWayIn = lane;   // review 2 F3: BeginZebras must not bring the in-box spot back on it
                return;
            }
            // JR-T-013b (G4): the car checks a lane of the watched junction (debug log only; no driving effect).
            if (m_WatchNode != Entity.Null && !m_WatchSeen && m_OwnerData.TryGetComponent(lane, out Owner watchOwner) && watchOwner.m_Owner == m_WatchNode) m_WatchSeen = true;
            OverlapConflicts list = default;
            list.m_Overlaps = overlaps;
            list.m_Inverse = inverse;
            list.m_Signals = signals;
            int n = overlaps.Length < 64 ? overlaps.Length : 64;
            for (int i = 0; i < n; i++)
            {
                if (HeldByRed(overlaps[i], ref signals)) list.m_Held |= 1UL << i;
            }
            float braking = VehicleUtils.GetBrakingDistance(car, currentSpeed, timeStep);
            // 1.5.0 (JR-T-038, owner 21 Nov 2026): a lane of a boxed junction is decided as at any junction (its entry spot is
            // its first live conflict; the box itself decides entry only, BoxHold at the line). 0.4.2-1.4.1 moved the decision
            // to the stop line and gave turners across oncoming traffic a second spot (removed).
            if (!m_Stretch.Begin(ref list, origDistance, length, StretchGeometry.ToDriving(curveX, inverse), margin, braking,
                    (m_Mode & Stage2Mode.AtLine) != 0))
            {
                return;
            }
            m_BoxLane = RuleOn && IsBoxedJunctionLane(lane);
            m_Inverse = inverse;
            m_Spot = StretchGeometry.ToDriving(m_Stretch.Spots[0], inverse);
            m_Committed = m_Stretch.PastEntry;
            m_Inside = m_FirstLane && m_Committed;
            m_LaneActive = true;
            m_LaneEntity = lane;
            m_LaneOverlaps = overlaps;
            m_OwnStartRead = false;
            m_OwnTurnRead = false;
            if (RuleOn) SetMotion(lane, ref carLanes, ref laneConditions, margin, car, currentSpeed, timeStep, speedLimit);
        }

        /// <summary>0.2.3 motion for the arrival time (BeginLane; 0.4.1 also BeginZebras), after m_Stretch is set.</summary>
        private void SetMotion(Entity lane, ref ComponentLookup<Game.Net.CarLane> carLanes, ref ComponentLookup<LaneCondition> laneConditions,
            float margin, CarData car, float currentSpeed, float timeStep, float speedLimit)
        {
            {
                if (m_Stretch.Next < m_Stretch.Spots.Count) m_Decision = true;
                m_Car = car;
                m_Speed = currentSpeed;
                m_TimeStep = timeStep;
                float drive = speedLimit;
                if (carLanes.TryGetComponent(lane, out Game.Net.CarLane carLane))
                {
                    carLane.m_SpeedLimit = speedLimit;
                    drive = VehicleUtils.GetMaxDriveSpeed(car, carLane);
                    if (laneConditions.TryGetComponent(lane, out LaneCondition condition)) VehicleUtils.ModifyDriveSpeed(ref drive, condition);
                }
                m_DriveSpeed = drive;
                float toStart = m_Stretch.Wait(0f) + margin;
                m_DriveFrom = toStart > 0f ? toStart : 0f;
                m_DeltaU = -1f;
                m_AtSpot = Counting && !m_Stretch.PastEntry && currentSpeed < Stage2Counters.StandingSpeed
                    && m_Stretch.Wait(m_Stretch.Spots[0]) <= margin;
            }
        }

        /// <summary>
        /// The overlap starting at <paramref name="start"/> (game lane offset) is part of the rule (yield-checked, at or
        /// after the entry spot). Also classifies it for the checks that follow and, 0.2.3, computes the car's own
        /// arrival time at it when it is being decided or re-checked. 0.3.3 (JR-T-006): <paramref name="isCrossing"/> =
        /// the other lane is a pedestrian lane (a crossing); with the rule on and the whole vehicle fitting before it
        /// (Core/CrossingPoint.cs) it is out of the rule: the game's own pedestrian / cyclist check at the crossing.
        /// </summary>
        public bool InScope(float start, bool yieldChecked, bool isCrossing = false, int pedestrianFlags = 0)
        {
            m_OvDelta = 0f;
            m_OvDiscountReservation = false;
            m_OvZebra = false;
            m_OvDriveUp = false;   // JR-T-033
            m_OvDriveUpZebra = false;
            if ((m_Mode == 0 && !m_ZebraActive) || !m_LaneActive || !yieldChecked || !WholePathRule.AtOrAfterSpot(start, m_Spot, m_Inverse))
            {
                m_OvPhase = PointPhase.Stock;
                return false;
            }
            float u = StretchGeometry.ToDriving(start, m_Inverse);
            // 0.4.1: a zebra of the zebra sections is decided at its section's spot (never judged at the crossing).
            m_OvZebra = isCrossing && m_ZebraActive && IsZebraStart(u);
            // JR-T-033 (B1, owner 20 Nov): the pavement over a building access is no crossing of the rule (no wait at the spot for
            // people there): the game's own check at the crossing, as for a crossing judged there. JR-T-035 (F3): unmarked
            // pavement only (pedestrianFlags: the crossing's PedestrianLaneFlags); a marked zebra over an access stays a crossing.
            if (isCrossing && !m_OvZebra && !AccessCrossing.CrossingInRule(m_LaneAccess, pedestrianFlags))
            {
                m_OvPhase = PointPhase.Stock;
                return false;
            }
            if (m_OvZebra && !RuleOn)
            {
                // Stock gap rule: only the zebras are ours, and only before their section (the hold at the section's spot).
                m_OvStart = u;
                m_OvPhase = m_Stretch.Classify(true, u, out m_OvStopWait);
                if (m_OvPhase != PointPhase.Deciding) m_OvPhase = PointPhase.Stock;
                return true;
            }
            if (isCrossing && RuleOn && !m_OvZebra)
            {
                OverlapRanges ranges = default;
                ranges.m_Overlaps = m_LaneOverlaps;
                ranges.m_Inverse = m_Inverse;
                float previous = CrossingPoint.PreviousEnd(ref ranges, u, m_Inverse);
                bool fits = CrossingPoint.Fits(m_Stretch.Length, u, previous, m_Stretch.Margin, m_VehicleLength);
                if (CrossingPoint.JudgedAtCrossing(true, true, fits))
                {
                    if (Counting) m_CrossingAtCrossing = true;
                    m_OvPhase = PointPhase.Stock;
                    return false;
                }
                if (Counting) m_CrossingNoFit = true;
            }
            m_OvStart = u;
            m_OvPhase = m_Stretch.Classify(RuleOn, u, out m_OvStopWait);
            if (Projecting)
            {
                m_OvDelta = Delta(u);
                if (m_AtSpot && m_OvPhase == PointPhase.Deciding) Sample(u, m_OvDelta);
                // JR-T-033 (safeguard): a drive-up pending: the section's vehicle points are judged over the time the car stands there
                if (m_DriveUp && !isCrossing && m_OvPhase == PointPhase.Deciding && m_Stretch.Spots.StretchOf(u) == m_DriveUpSection)
                {
                    m_OvDelta = ZebraDriveUp.Window(m_OvDelta, m_DriveUpDeltaZebra, m_DriveUpWait, m_DriveUpClear);
                    m_OvDriveUp = true;
                }
            }
            return true;
        }

        private readonly bool IsZebraStart(float u)
        {
            for (int i = 0; i < m_ZebraStarts.Count; i++)
            {
                float d = m_ZebraStarts[i] - u;
                if (d < WholePathRule.SpotEpsilon && d > -WholePathRule.SpotEpsilon) return true;
            }
            return false;
        }

        /// <summary>0.4.1 (S2-26): the car's navigation lanes for the room-past scan.</summary>
        public void SetPath(DynamicBuffer<CarNavigationLane> path)
        {
            m_Path = path;
            m_HasPath = true;
        }

        /// <summary>0.4.1: the lane's overlaps as zebra-section elements (Core/ZebraSections.cs), driving coordinates.</summary>
        private struct ZebraElements : IPathElements
        {
            public DynamicBuffer<LaneOverlap> m_Overlaps;
            public bool m_Inverse;
            public ComponentLookup<LaneSignal> m_Signals;
            public ComponentLookup<Game.Net.PedestrianLane> m_Pedestrian;
            /// <summary>JR-T-033 (B1, 1.4.0, owner 20 Nov): the lane is a building access (driveway out or way in): the pavement it
            /// crosses is no zebra (no section, no soft zebra). 0.4.8-1.3.0 (G7) made a leaving driveway's pavement a hard zebra Z;
            /// the exit give-way still stops before the pavement for the road (S2-29).</summary>
            public bool m_AccessLane;

            public int Count => m_Overlaps.Length;

            public void Get(int i, out int kind, out float start, out float end)
            {
                LaneOverlap o = m_Overlaps[i];
                int flags = (int)o.m_Flags;
                kind = 0;
                if (m_Pedestrian.TryGetComponent(o.m_Other, out Game.Net.PedestrianLane ped))
                {
                    StretchGeometry.ToConflict(flags, o.m_ThisStart, o.m_ThisEnd, m_Inverse, false, out start, out end);
                    // 1.0.1: a signalised zebra whose people do not have green is a SoftZebra (no section; room past only).
                    if ((flags & WholePathRule.Water) == 0)
                    {
                        bool pedSignal = m_Signals.TryGetComponent(o.m_Other, out LaneSignal pedLight);
                        kind = AccessCrossing.SectionKind(m_AccessLane, (int)ped.m_Flags, ZebraSections.ZebraKind((int)ped.m_Flags, pedSignal, (int)pedLight.m_Signal));
                    }
                    return;
                }
                if (StretchGeometry.ToConflict(flags, o.m_ThisStart, o.m_ThisEnd, m_Inverse, HeldByRed(o, ref m_Signals), out start, out end)) kind |= ZebraSections.SpotPoint;
                if (CrossingPoint.IsClearancePoint(flags, m_Inverse)) kind |= ZebraSections.Clearance;
            }
        }

        /// <summary>
        /// 0.4.1 (JR-T-009, block S2-25, only with m_ZebraRule; right after BeginLane): when the node lane (a junction or
        /// a mid-block crossing node) has zebras, its waiting spots become the zebra sections (Core/ZebraSections.cs):
        /// every later overlap is classified against them, so people on a zebra (and, Whole junction, vehicle points up to
        /// the next zebra) hold the car at its section's spot through the existing StopAtSpot paths. Returns the speed of
        /// the room-past hold (Core RoomScan) for the next section, or float.MaxValue. Lanes without a zebra keep
        /// BeginLane's state (the 0.4.0 behaviour).
        /// </summary>
        public float BeginZebras(Entity lane, DynamicBuffer<LaneOverlap> overlaps, ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes,
            ref ComponentLookup<LaneSignal> signals, ref ComponentLookup<Game.Net.CarLane> carLanes, ref ComponentLookup<LaneCondition> laneConditions,
            float curveX, float length, float origDistance, float margin, bool inverse, CarData car, float currentSpeed, float timeStep,
            float speedLimit, float safeTimeStep, Bounds1 speedRange, float currentMax, Entity self, ref BufferLookup<LaneObject> laneObjects,
            ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving, ref ComponentLookup<Controller> controllers,
            ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<CarData> prefabCars,
            ref BufferLookup<LaneOverlap> overlapData, ref ComponentLookup<Game.Creatures.Creature> creatures)
        {
            BeginHoldBlocker();   // 0.4.9 (G17)
            m_ZebraActive = false;
            DriveUpReset();   // JR-T-033
            if (m_Mode == 0)
            {
                m_LaneActive = false;
                m_Committed = false;
                m_Inside = false;
            }
            if (!m_NodeLaneData.HasComponent(lane)) return float.MaxValue;
            // 0.4.11 review 2 F3: a boxed way in (whole-path decision left out by BeginLane, owner box rule) gets no zebra
            // sections either: their first vehicle conflict point is the old in-box spot; the G9 room hold covers its way in.
            if (lane == m_SkippedWayIn && lane != Entity.Null) return float.MaxValue;
            ZebraElements elements = default;
            elements.m_Overlaps = overlaps;
            elements.m_Inverse = inverse;
            elements.m_Signals = signals;
            elements.m_Pedestrian = pedestrianLanes;
            m_LaneAccess = IsAccess(lane, ref carLanes);   // JR-T-033 (B1)
            elements.m_AccessLane = m_LaneAccess;
            bool atLine = RuleOn && (m_Mode & Stage2Mode.AtLine) != 0;
            // 1.5.0 (JR-T-038): a boxed junction lane gets the same sections as any lane (no stop-line decision, no turn spot;
            // Z O gaps, a waiting spot right after a zebra, everywhere).
            // 1.0.1 (owner 19 Nov 2026): soft zebras (signalised, people not on green) may be stood on while giving way, but
            // the car does not move onto one while there is no room past everything it crosses on this lane (exit blocked).
            float softHold = SoftZebraHold(lane, ref elements, overlaps, curveX, length, origDistance, margin, inverse, car, currentSpeed, timeStep,
                safeTimeStep, speedRange, currentMax, self, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs,
                ref geometries, ref prefabCars, ref overlapData, ref pedestrianLanes);
            // JR-T-021C (G17): the soft hold's blocker. The section scan below may overwrite m_LastBlocker; every return keeps
            // the blocker of the hold actually returned (the smaller one; a hold-free return names nobody).
            Entity softBlocker = softHold < float.MaxValue ? m_LastBlocker : Entity.Null;
            if (!ZebraSections.Build(ref elements, RuleOn, atLine, length, margin, m_VehicleLength, m_RoomMargin,
                    out ZebraLayout layout)) return SoftOnly(softHold, softBlocker);
            m_ZebraStarts = default;
            for (int i = 0; i < overlaps.Length; i++)
            {
                elements.Get(i, out int kind, out float s, out _);
                if ((kind & ZebraSections.Zebra) != 0) m_ZebraStarts.Add(s);
            }
            OverlapConflicts list = default;
            list.m_Overlaps = overlaps;
            list.m_Inverse = inverse;
            list.m_Signals = signals;
            int n = overlaps.Length < 64 ? overlaps.Length : 64;
            for (int i = 0; i < n; i++)
            {
                if (HeldByRed(overlaps[i], ref signals)) list.m_Held |= 1UL << i;
            }
            float braking = VehicleUtils.GetBrakingDistance(car, currentSpeed, timeStep);
            m_Stretch.BeginWithSpots(ref list, layout.Spots, origDistance, length, StretchGeometry.ToDriving(curveX, inverse), margin, braking);
            // JR-T-009-r (finding 1): a zebra section the car could not stop for after its spot is decided at that spot.
            if (m_Stretch.Next < m_Stretch.Spots.Count && m_Stretch.CanStopBefore(m_Stretch.Spots[m_Stretch.Next])
                && ZebraSections.MergeUnstoppable(ref layout, m_Stretch.Next, braking, length) > 0)
            {
                m_Stretch.Spots = layout.Spots;
                if (Counting) m_ZebraEarlySeen = true;
            }
            m_ZebraLayout = layout;
            m_ZebraActive = true;
            m_Inverse = inverse;
            m_Spot = StretchGeometry.ToDriving(m_Stretch.Spots[0], inverse);
            m_Committed = m_Stretch.PastEntry;
            m_Inside = m_FirstLane && m_Committed;
            m_LaneActive = true;
            m_LaneEntity = lane;
            m_LaneOverlaps = overlaps;
            m_OwnStartRead = false;
            m_OwnTurnRead = false;
            if (RuleOn) SetMotion(lane, ref carLanes, ref laneConditions, margin, car, currentSpeed, timeStep, speedLimit);
            if (Counting && layout.Merged > 0 && m_Stretch.Next < m_Stretch.Spots.Count) m_ZebraMergedSeen = true;
            // JR-T-033 (1.4.0): people on a merged zebra: drive up and wait right before it (or say why not); after a drive-up the
            // room past is asked again before the car moves onto the zebra. Its hold joins the soft hold (the smaller one binds).
            float upHold = DriveUpZebras(lane, overlaps, ref elements, layout, length, margin, inverse, car, currentSpeed, safeTimeStep, speedRange,
                currentMax, self, ref creatures, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries,
                ref prefabCars, ref overlapData, ref pedestrianLanes);
            if (upHold < softHold)
            {
                softHold = upHold;
                softBlocker = m_LastBlocker;
            }
            int k = ZebraSections.RoomSection(layout, m_Stretch);
            if (k < 0) return SoftOnly(softHold, softBlocker);
            float hold = MathUtils.Clamp(VehicleUtils.GetMaxBrakingSpeed(car, m_Stretch.Wait(m_Stretch.Spots[k]), safeTimeStep), speedRange);
            if (!(hold < currentMax)) return SoftOnly(softHold, softBlocker);
            if (HasRoomPast(lane, layout.SectionEnd(k), inverse, length, -1f, Entity.Null, self, safeTimeStep, ref carLanes, ref laneObjects, ref curves,
                    ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref overlapData, ref pedestrianLanes, zebraRoom: true))
            {
                return SoftOnly(softHold, softBlocker);
            }
            // 0.4.12 OWNER DECISION REVISED ("it can block ANY pedestrian paths for the yielding exit at the box"): a vehicle admitted
            // under the same-exit-lane exception may stand on a zebra: no "never stop on a zebra" room hold for it. Junction box: G22
            // on this junction lane (car before it: start 0). Drive exit: G28 on this leaving lane. People ON the crossing still stop
            // it (stock pedestrian check / "Cars never push through people"); people pass a blocking car after 2 s (setting).
            if (m_BoxRule && SameExitZebraExempt(lane, overlaps, curveX, length, inverse, self, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers,
                    ref prefabRefs, ref geometries, ref overlapData, ref pedestrianLanes))
            {
                return SoftOnly(softHold, softBlocker);
            }
            if (Counting) Min(ref m_HasZebraRoom, ref m_ZebraRoomSpeed, hold);
            if (ZebraSections.SoftHoldBinds(hold, softHold)) m_LastBlocker = softBlocker;
            else WhyNoteRoom(WhyRule.JrZebraSection, m_Stretch.Wait(m_Stretch.Spots[k]));   // JR-T-025 (the soft hold noted itself)
            return math.min(hold, softHold);
        }

        /// <summary>JR-T-021C (G17): a return of the soft hold alone names its blocker (Entity.Null when it does not hold).</summary>
        private float SoftOnly(float softHold, Entity softBlocker)
        {
            m_LastBlocker = softBlocker;
            return softHold;
        }

        /// <summary>1.0.1: StretchState.FrontPast arithmetic for one lane (BeginZebras' values).</summary>
        private struct FrontPastAt : IFrontPast
        {
            public StretchState m_S;
            public bool Past(float u) => m_S.FrontPast(u);
        }

        /// <summary>
        /// 1.0.1 (owner 19 Nov 2026): the room-past hold before a soft zebra (signalised, people not on green; Core
        /// ZebraSections.SoftHoldSpot). The car's front has not reached it and it can still stop before it: no room past the
        /// end of everything on the lane = hold before the zebra (same scan and same same-exit exception as the zebra
        /// sections). float.MaxValue = no hold.
        /// </summary>
        private float SoftZebraHold(Entity lane, ref ZebraElements elements, DynamicBuffer<LaneOverlap> overlaps, float curveX, float length,
            float origDistance, float margin, bool inverse, CarData car, float currentSpeed, float timeStep, float safeTimeStep, Bounds1 speedRange,
            float currentMax, Entity self, ref ComponentLookup<Game.Net.CarLane> carLanes, ref BufferLookup<LaneObject> laneObjects,
            ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving, ref ComponentLookup<Controller> controllers,
            ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<CarData> prefabCars,
            ref BufferLookup<LaneOverlap> overlapData, ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes)
        {
            FrontPastAt front = default;
            front.m_S.OrigDistance = origDistance;
            front.m_S.Length = length;
            front.m_S.CurveX = StretchGeometry.ToDriving(curveX, inverse);
            front.m_S.Margin = margin;
            front.m_S.Braking = VehicleUtils.GetBrakingDistance(car, currentSpeed, timeStep);
            if (!ZebraSections.SoftHoldSpot(ref elements, ref front, out float zebraStart, out float roomFrom)) return float.MaxValue;
            if (!front.m_S.CanStopBefore(zebraStart)) return float.MaxValue;
            float hold = MathUtils.Clamp(VehicleUtils.GetMaxBrakingSpeed(car, front.m_S.Wait(zebraStart), safeTimeStep), speedRange);
            if (!(hold < currentMax)) return float.MaxValue;
            if (HasRoomPast(lane, roomFrom, inverse, length, -1f, Entity.Null, self, safeTimeStep, ref carLanes, ref laneObjects, ref curves,
                    ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref overlapData, ref pedestrianLanes, zebraRoom: true))
            {
                return float.MaxValue;
            }
            if (m_BoxRule && SameExitZebraExempt(lane, overlaps, curveX, length, inverse, self, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers,
                    ref prefabRefs, ref geometries, ref overlapData, ref pedestrianLanes))
            {
                m_LastBlocker = Entity.Null;   // JR-T-021C: exempt = no hold, names nobody (HasRoomPast above noted one)
                return float.MaxValue;
            }
            if (Counting) Min(ref m_HasZebraRoom, ref m_ZebraRoomSpeed, hold);
            WhyNote(WhyRule.JrSoftZebra, front.m_S.Wait(zebraStart), m_WhyRoomShort);   // JR-T-025
            return hold;
        }

        /// <summary>
        /// 0.4.1 room past (Core RoomScan), shared since 0.4.2 by the zebra rule and the yellow boxes (one mechanism): is there
        /// room for the whole vehicle plus the margin on the car's own path beyond <paramref name="fromDriving"/> (driving
        /// coordinates of <paramref name="lane"/>)? Vehicles ahead on the rest of this lane and on up to MaxRoomLanes of the
        /// car's next navigation lanes are fed in path order (moving: their braking distance counts as room). 0.4.2:
        /// <paramref name="queueFrom"/> &gt;= 0 = the vehicles on this lane between queueFrom and fromDriving are inside the
        /// box / band ahead of the car and take exit room first (RoomScan.AddQueued); path lanes owned by
        /// <paramref name="boxNode"/> (further lanes of the same boxed junction) likewise. The zebra rule passes -1 /
        /// Entity.Null: exactly the 0.4.1 scan. JR-T-022e: <paramref name="lookPast"/> false = never the look-past (the free-now
        /// rule alone, also with the setting on). JR-T-057 / JR-T-058m: <paramref name="zebraRoom"/> (zebra rooms) and
        /// <paramref name="joinRoom"/> (building exit join rooms): in credit mode a vehicle at or below the walking pace gets no
        /// braking-distance credit (StopPoint.ZebraCredit).
        /// JR-T-091 (1.14.3, perf): Burst skips the zero-fill of this method's locals (SkipLocalsInit), so the 4 KB stretch
        /// map (XMap) costs nothing for cars not in carry-on mode; it is set up (list header only) when CarryOnDecides. Every
        /// other local is assigned before use (C# definite assignment; the address-taken ones are set to default explicitly).
        /// </summary>
        [Unity.Burst.CompilerServices.SkipLocalsInit]
        private unsafe bool HasRoomPast(Entity lane, float fromDriving, bool inverse, float length, float queueFrom, Entity boxNode, Entity self, float safeTimeStep,
            ref ComponentLookup<Game.Net.CarLane> carLanes, ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves,
            ref ComponentLookup<Moving> moving, ref ComponentLookup<Controller> controllers, ref ComponentLookup<PrefabRef> prefabRefs,
            ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<CarData> prefabCars,
            ref BufferLookup<LaneOverlap> overlapData, ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes, bool sideObstacles = false, bool freeNow = false,
            float frontToStart = -1f, bool lookPast = true, bool proved = false, bool zebraRoom = false, bool joinRoom = false, bool couldStop = false,
            float easeDistance = -1f, float easeSpeed = 0f)
        {
            RoomScan scan = RoomScan.Begin(m_VehicleLength, m_RoomMargin);
            m_BoxEaseShort = false;
            // 0.4.10 (G19): yellow boxes count only room that is free now (no credit for a moving queue); zebras keep the credit.
            scan.FreeNow = freeNow;
            // JR-T-022: box room tests look past the car in front (setting); off = exactly the 1.0.1 scan. JR-T-022e: lookPast
            // false = a pure free-now verdict with the setting on (the exit zebra wait's re-ask): no credit, no sight test, no
            // building query, no hidden-vehicle hold.
            scan.LookPast = freeNow && m_BoxLookPast && lookPast;
            // JR-T-063 (owner 27 Nov 2026, yellow boxes only): the box room tests (junction / entrance boxes, the spot re-check)
            // ask of each leader read with no visible reason ahead of it whether it could stop (RoomScan.CouldStop)
            scan.CouldStop = couldStop && scan.LookPast;
            scan.CarryOnDecides = scan.CouldStop;   // JR-T-088 step 3b: CarryOn.Decide replaces the brake-light prediction (entry + spot re-check)
            // JR-T-071 (owner-approved 28 Nov 2026): the car's time to its box line (front bumper distance, speed): a could-stop
            // leader keeps moving that long (Core BoxEase.TravelTime / RoomScan.EaseTravelTime); no distance given = 1.10.0
            if (scan.CouldStop) scan.SetEaseTravel(easeDistance, easeSpeed);
            long easeKey = 0L;
            bool easeMemory = scan.CouldStop && m_HasProvedTable;
            if (easeMemory)
            {
                // JR-T-063 (rule 3): hysteresis: easing for this box last update -> the could-stop room must clear the need by the lift margin
                easeKey = BoxEase.MemoryKey(ProvedBlocked.BoxKey(lane.Index, boxNode.Index));
                TableWords ew = ProvedWords();
                // JR-T-063f: written with ProvedBlocked.PutFor (fresh BoxEase.MemoryFrames for every reader with the table's expiry)
                m_BoxEaseRemembered = ProvedBlocked.Find(ref ew, self.Index, self.Version, easeKey, m_EventFrame, ProvedBlocked.ExpiryFrames, out _, out _);
                if (m_BoxEaseRemembered) scan.EaseExtra = BoxEase.LiftMargin;
            }
            else m_BoxEaseRemembered = false;
            // JR-T-040: the settings (defaults = the 1.5.0 constants)
            scan.Sight = SightView.Begin(m_Tuning);   // JR-T-045: the one sight module; JR-T-049: with the building shadow inset
            scan.Sight.SetSelf(self.Index, self.Version);
            scan.Sight.SetViewerTier(ViewerTier(self, ref prefabRefs, ref geometries, ref prefabCars));   // JR-T-061s: the viewer's size tier (JR-T-055 addendum = tier 3)
            scan.WalkingPace = LookTuning.WalkingPace(m_Tuning);   // JR-T-056: a seen vehicle this slow or slower stands (0 = off)
            // JR-T-057 (review F3 of JR-T-056): a zebra room in credit mode gives a vehicle at or below the walking pace no credit.
            // JR-T-058m (review F3 of JR-T-057, main 26 Nov: uniform): the exit join rooms (JRExitGiveWay) in credit mode too.
            scan.ZebraWalkingPace = (zebraRoom || joinRoom) && !freeNow;
            // JR-T-022b (sight = a radius around the driver): cut where the path first leaves it, lane by lane below. Driver's
            // position unknown: the 50 m along the path fallback (never longer than the radius allows); no distance = nothing seen.
            float2 eye = default;
            bool hasEye = false;
            if (scan.LookPast)
            {
                // JR-T-045 (owner ruling 23 Nov 2026): the eye = the car's front tip (FrontTipEye); its lane point (Eye) only without it
                hasEye = frontToStart >= 0f && (FrontTipEye(self, out eye) || Eye(self, ref laneObjects, ref curves, out eye));
                scan.SightLeft = hasEye ? float.MaxValue : frontToStart >= 0f ? RoomScan.SightPast(frontToStart, scan.SightMetres) : 0f;
                // JR-T-040 (owner rule B): vehicles hide by straight-line geometry from the eye (else path order)
                if (hasEye) scan.SetEye(eye.x, eye.y);
                // JR-T-022d: buildings are tested on the straight line to each target (JRSight.cs) with the lookups and the eye
                // (JR-T-022e: set only here; FurtherBoxes reads it only when scan.LookPast)
                m_SightEye = hasEye && m_SightLookups;
            }
            // JR-T-040 / JR-T-045: the look-past's view (vehicle transforms, building + moving-vehicle tests) with the eye; null =
            // vehicles in path order
            SightWorld look = default;
            if (hasEye) LookSight(ref look);
            SightWorld* sight = hasEye ? &look : null;
            // JR-T-055: every seen vehicle's brake lights and last two speeds (its frame ring), with or without the eye
            StopFrames stopFrames = default;
            stopFrames.Lookup = m_SightFrames;
            stopFrames.Matched = (int*)UnsafeUtility.AddressOf(ref m_StopFramesMatched);   // JR-T-055b (review F1)
            stopFrames.Unmatched = (int*)UnsafeUtility.AddressOf(ref m_StopFramesUnmatched);
            StopFrames* frames = scan.LookPast && m_SightLookups ? &stopFrames : null;
            // JR-T-055: the box's own path lanes right after this lane (still inside the box; the scan's coordinates skip them),
            // so a vehicle the car follows through the box is placed where it really is
            float boxAfter = scan.LookPast ? BoxAfter(lane, boxNode, ref curves) : 0f;
            m_FreeNowHeld = false;
            m_LastLightLane = Entity.Null;
            bool unsorted = false;
            // 0.4.10 (owner: "if the car can't clear the whole thing, the car should not enter the box"): vehicles AHEAD of the
            // car that have not reached the box yet go through it first and take the room past it first. Without them a car
            // following another into a box was judged with the leader's room and could be past its braking point when the
            // leader took it (it then rolled in unable to stop).
            float boxEntry = queueFrom >= 0f && queueFrom < fromDriving ? queueFrom : fromDriving;
            // JR-T-057 (owner ruling 26 Nov 2026): at a box ENTRY (the caller says so) the car's memory of a vehicle it saw standing
            // in this box / its room past the exit (Core ProvedBlocked; its own record, keyed by itself and the box). A remembered
            // vehicle that no longer exists (despawned) is forgotten.
            bool useProved = proved && scan.LookPast && m_HasProvedTable;
            long provedBox = 0L;
            if (useProved)
            {
                scan.BoxStart = -((fromDriving - boxEntry) * length + boxAfter);
                provedBox = ProvedBlocked.BoxKey(lane.Index, boxNode.Index);
                TableWords words = ProvedWords();
                if (ProvedBlocked.Find(ref words, self.Index, self.Version, provedBox, m_EventFrame, ProvedBlocked.ExpiryFrames, out int pIndex, out int pVersion))
                {
                    Entity provedEntity = default;
                    provedEntity.Index = pIndex; provedEntity.Version = pVersion;
                    if (prefabRefs.HasComponent(provedEntity)) scan.SetProved(pIndex, pVersion);
                    else ProvedBlocked.Remove(ref words, self.Index, self.Version, provedBox, m_EventFrame, ProvedBlocked.ExpiryFrames);
                }
            }
            // JR-T-088 step 3a: in a box room test the queued vehicles are read on their OWN paths (a diverging one takes none of the room)
            PathGate gateData = default;
            PathGate* gate = scan.CouldStop && MakeGate(lane, boxNode, out gateData) ? &gateData : null;
            if (freeNow) AheadFirst(ref scan, lane, inverse, length, boxEntry, (fromDriving - boxEntry) * length + boxAfter, self, safeTimeStep,
                ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref unsorted, sight, frames, gate);
            if (queueFrom >= 0f && fromDriving > queueFrom)
            {
                // JR-T-055: a queued vehicle's rear in the scan's coordinates (negative: before the box's far end)
                ScanLane(ref scan, lane, StretchGeometry.ToDriving(queueFrom, inverse), inverse, length, (fromDriving - queueFrom) * length, -((fromDriving - queueFrom) * length + boxAfter),
                    true, self, safeTimeStep, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref unsorted, sight: sight, frames: frames,
                    gate: gate);
            }
            float read = (1f - fromDriving) * length;
            // 0.4.10 (sweep): a further box on this same lane inside the reach (the car's own band merge covers its length +
            // margin; vehicles queued in the box push its waiting spot further): room needed past it too
            if (freeNow && m_BoxEntrances && m_BoxEdges != null && m_EdgeLaneData.HasComponent(lane) && m_OwnerData.TryGetComponent(lane, out Owner laneOwner)
                && carLanes.TryGetComponent(lane, out Game.Net.CarLane laneCar)
                && LaneBands(lane, laneOwner.m_Owner, length, inverse, laneCar.m_CarriagewayGroup, ref curves, out FixedList128Bytes<float2> sameBands))
            {
                for (int i = 0; i < sameBands.Length; i++)
                {
                    if (!(sameBands[i].x > fromDriving + WholePathRule.SpotEpsilon)) continue;   // the box itself / boxes behind
                    if (BoxDriving.BandInWindow(sameBands[i].x, sameBands[i].y, fromDriving, 1f, length, 0f, scan.Reach, out float pastEnd)) scan.ExtendPast(pastEnd);
                    // JR-T-029 (owner rule 4): the queue ahead cannot be packed into a further band either (look-past only)
                    if (scan.LookPastOn) scan.NoStopOnLane(sameBands[i].x, sameBands[i].y, fromDriving, 1f, length, 0f, RoomScan.ZoneBox);
                }
            }
            if (hasEye && curves.TryGetComponent(lane, out Curve boxCurve))
                SightCut(ref scan, boxCurve, StretchGeometry.ToDriving(fromDriving, inverse), inverse ? 0f : 1f, length, 0f);   // JR-T-022b
            // JR-T-089 3c: the car's scanned stretches (own-path rejoins map onto them). JR-T-091: only carry-on cars use it,
            // so only they set it up (header only: entries past Length are never read); others leave the 4 KB untouched.
            XMap xmapStore;
            XMap* xmap = scan.CarryOnDecides ? XMapBegin(&xmapStore) : null;
            if (scan.CarryOnDecides) AddXStretch(ref *xmap, lane, StretchGeometry.ToDriving(fromDriving, inverse), inverse, length, read, 0f);
            ScanLane(ref scan, lane, StretchGeometry.ToDriving(fromDriving, inverse), inverse, length, read, 0f, false, self, safeTimeStep, ref laneObjects, ref curves,
                ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref unsorted, sight: sight, frames: frames);
            // JR-T-088 step 4c: road points along the car's path (sight point tests -> Hidden spans in the feed; CarryOn only)
            bool sampleRoad = hasEye && scan.LookPast && scan.CarryOnDecides;
            HiddenRun pathRun = HiddenRun.At(0f);
            int pathLeft = HiddenRun.MaxPathPoints;
            if (sampleRoad && curves.TryGetComponent(lane, out Curve runCurve))
                HiddenAlong(ref scan, ref pathRun, ref pathLeft, runCurve.m_Bezier, StretchGeometry.ToDriving(fromDriving, inverse), inverse ? 0f : 1f, 0f, read, scan.SightLeft,
                    sight, false, 0, 0);
            if (!scan.Done(read) && m_HasPath)
            {
                int start = -1;
                for (int i = 0; i < m_Path.Length; i++)
                {
                    if (m_Path[i].m_Lane == lane) { start = i + 1; break; }
                }
                if (start < 0 && (lane == m_CurrentLane || lane == m_CurrentLane2)) start = 0;
                // JR-T-029: with the look-past the path is read up to the sight radius (RoomScan.LookPastSightMetres, 200 m since JR-T-088; MaxLookLanes; Done stops at the sight edge)
                int maxLanes = scan.LookPastOn ? MaxLookLanes : MaxRoomLanes;
                float boxLeft = boxAfter;   // JR-T-055: box path still ahead (inside the box)
                for (int i = start < 0 ? m_Path.Length : start, cap = 0; i < m_Path.Length && cap < maxLanes && !scan.Done(read); i++, cap++)
                {
                    CarNavigationLane nav = m_Path[i];
                    if (!carLanes.HasComponent(nav.m_Lane) || !curves.TryGetComponent(nav.m_Lane, out Curve navCurve)) break;
                    bool navInverse = nav.m_CurvePosition.y < nav.m_CurvePosition.x;
                    float span = math.abs(nav.m_CurvePosition.y - nav.m_CurvePosition.x) * navCurve.m_Length;
                    // 0.4.2: a later lane of the same boxed junction is still inside the box: its vehicles queue for the exit.
                    bool inBox = boxNode != Entity.Null && m_OwnerData.TryGetComponent(nav.m_Lane, out Owner navOwner) && navOwner.m_Owner == boxNode;
                    if (!inBox && FurtherZebras(ref scan, nav.m_Lane, nav.m_CurvePosition, navInverse, navCurve.m_Length, read, ref overlapData, ref pedestrianLanes, ref laneObjects)
                        && Counting) m_ZebraFurtherSeen = true;
                    // 0.4.10 (sweep, UK yellow box: no part of a waiting vehicle in any box): where the car would wait after
                    // this box must not be inside another box or before a red light
                    if (freeNow && !inBox && m_BoxLookups) FurtherBoxes(ref scan, nav, navInverse, navCurve, read, ref carLanes, ref curves);
                    if (scan.Blocked) break;
                    if (hasEye && !inBox) SightCut(ref scan, navCurve, nav.m_CurvePosition.x, nav.m_CurvePosition.y, navCurve.m_Length, read);   // JR-T-022b
                    // JR-T-029 (owner rule 4): where on this lane the queue ahead cannot stand (look-past only)
                    if (!inBox && scan.LookPastOn) NoStopZones(ref scan, nav, navInverse, navCurve, read, span, ref carLanes, ref curves, ref overlapData, ref pedestrianLanes);
                    // JR-T-055: a vehicle on a later box lane is queued; its rear lies before the box's far end (read in the scan's coordinates)
                    float inBoxBase = read - (boxLeft > span ? boxLeft : span);
                    if (inBox) boxLeft = boxLeft > span ? boxLeft - span : 0f;
                    ScanLane(ref scan, nav.m_Lane, nav.m_CurvePosition.x, navInverse, navCurve.m_Length, span, inBox ? inBoxBase : read, inBox, self, safeTimeStep, ref laneObjects,
                        ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref unsorted, sight: sight, frames: frames, gate: inBox ? gate : null);
                    if (sampleRoad && !inBox)
                        HiddenAlong(ref scan, ref pathRun, ref pathLeft, navCurve.m_Bezier, nav.m_CurvePosition.x, nav.m_CurvePosition.y, read, span, scan.SightLeft,
                            sight, false, 0, 0);
                    if (!inBox && scan.CarryOnDecides) AddXStretch(ref *xmap, nav.m_Lane, nav.m_CurvePosition.x, navInverse, navCurve.m_Length, span, read);
                    if (!inBox) read += span;
                }
            }
            if (unsorted && Counting) m_ZebraUnsortedSeen = true;
            // JR-T-022: the look-past verdict once the whole stretch is read (a slow vehicle ahead refuses it). JR-T-022b: road
            // past what was read is not seen (the radius cut is found only on the lanes read).
            if (scan.LookPast)
            {
                if (hasEye) scan.LimitSight(read);
                scan.ReadEnd(read);   // JR-T-088: CarryOn's known road ends where the read did
                // JR-T-088 step 4b: the controls along the read vehicles' own paths once they leave the car's
                if (sampleRoad) scan.RoadEnd(ref pathRun, math.min(read, scan.SightLeft), false, 0, 0);   // JR-T-088 step 4c
                if (scan.CarryOnDecides && !scan.Blocked) OwnPathControls(ref scan, ref carLanes, ref curves, ref overlapData, ref pedestrianLanes, ref laneObjects,
                    ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, self, safeTimeStep, sampleRoad ? sight : null, ref *xmap);
                // JR-T-040 (rulings 3 / 4): no building or vehicle test of the room's end; hidden vehicles were not read at all
                scan.FinishLookPast();
                if (m_WhyOn) { m_WhyHidV = scan.HiddenByVehicle; m_WhyHidB = scan.HiddenByBuilding; m_WhyOcc = JunctionWatch.Key(scan.OccluderIndex, scan.OccluderVersion); m_WhyFeedCap = scan.FeedCapHits; m_WhyReadM = math.min(read, scan.SightLeft); }
            }
            // 0.4.9 (G15b): a vehicle turning into (or out of) a driveway whose body still lies across this lane is not one of
            // this lane's objects (the game lists a car only on its current lane), so the scan above did not see it.
            if (sideObstacles && scan.HasRoom) SideObstacles(ref scan, lane, queueFrom >= 0f && queueFrom < fromDriving ? queueFrom : fromDriving, fromDriving, inverse, length, self,
                ref carLanes, ref laneObjects, ref controllers, ref prefabRefs, ref geometries, ref curves, ref overlapData);
            if (useProved)
            {
                // JR-T-057: remember (refresh) the evidence, or forget the proved vehicle once read clear of the box and the room
                TableWords words = ProvedWords();
                if (scan.ProvedOutcome == ProvedBlocked.Set)
                    ProvedBlocked.Put(ref words, self.Index, self.Version, provedBox, scan.EvidenceIndex, scan.EvidenceVersion, m_EventFrame, ProvedBlocked.ExpiryFrames);
                else if (scan.ProvedOutcome == ProvedBlocked.Clear)
                    ProvedBlocked.Remove(ref words, self.Index, self.Version, provedBox, m_EventFrame, ProvedBlocked.ExpiryFrames);
            }
            if (scan.CouldStop)
            {
                // JR-T-063: the could-stop verdict (only where the 1.7.0 rule found room; the caller decides ease / carry on)
                m_BoxEaseShort = scan.HasRoom && scan.EaseShort;
                m_BoxEaseLeader = default;
                m_BoxEaseLeader.Index = scan.EaseIndex; m_BoxEaseLeader.Version = scan.EaseVersion;
                m_BoxEaseCredit = scan.EaseCredit;
                m_BoxEaseTravel = scan.EaseTravel;
                m_BoxEaseKey = easeKey;
                m_BoxDiverged = gate != null ? gate->Diverged : 0;   // JR-T-088 step 3a
                if (easeMemory && !m_BoxEaseShort && m_BoxEaseRemembered)
                {
                    TableWords ew = ProvedWords();
                    ProvedBlocked.Remove(ref ew, self.Index, self.Version, easeKey, m_EventFrame, ProvedBlocked.ExpiryFrames);   // lifted: room opened
                }
            }
            NoteRoomBlocker(scan);
            m_FreeNowHeld = scan.HeldForMovingQueue;
            if (scan.LookPast && Counting && scan.AdmittedByLookPast) m_LookPastAdmitted = true;   // JR-T-022 (probe)
            return scan.HasRoom;
        }

        /// <summary>
        /// 0.4.10 (ahead-first, owner nose rule): the vehicles on the car's own path between its front and the box line
        /// (driving coordinate <paramref name="boxEntryD"/> on <paramref name="lane"/>) count as queued for the room past the
        /// box (RoomScan.AddQueued: their length + spacing, no credit): the rest of the car's current lane ahead of it, the
        /// path lanes before <paramref name="lane"/>, and <paramref name="lane"/> from where the path enters it up to the line.
        /// Only vehicles ahead on the same path (downstream): no new wait points back up the road.
        /// </summary>
        private unsafe void AheadFirst(ref RoomScan scan, Entity lane, bool inverse, float length, float boxEntryD, float lineToStart, Entity self, float safeTimeStep,
            ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving,
            ref ComponentLookup<Controller> controllers, ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries,
            ref ComponentLookup<CarData> prefabCars, ref bool unsorted, SightWorld* sight = null, StopFrames* frames = null, PathGate* gate = null)
        {
            // JR-T-055: each span's queued vehicles are placed in the scan's coordinates: base = -(span + path from its end to
            // the box's far end); lineToStart = the box line to the box's far end
            if (lane == m_CurrentLane || lane == m_CurrentLane2)
            {
                if (OwnPosition(lane, self, ref laneObjects, out float own, out _))
                {
                    float ownD = StretchGeometry.ToDriving(own, inverse);
                    float span0 = (boxEntryD - ownD) * length;
                    if (boxEntryD > ownD) ScanLane(ref scan, lane, own, inverse, length, span0, -(span0 + lineToStart), true, self, safeTimeStep, ref laneObjects, ref curves,
                        ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref unsorted, wholeBefore: true, sight: sight, frames: frames, gate: gate);
                }
                return;
            }
            if (!m_HasPath) return;
            int idx = -1;
            for (int i = 0; i < m_Path.Length; i++) if (m_Path[i].m_Lane == lane) { idx = i; break; }
            if (idx < 0 || idx > MaxRoomLanes) return;   // not on the known path (or far ahead): nothing to add
            float enterGame = m_Path[idx].m_CurvePosition.x, enterD = StretchGeometry.ToDriving(enterGame, inverse);
            float toStart = lineToStart;
            if (boxEntryD > enterD)
            {
                float spanL = (boxEntryD - enterD) * length;
                ScanLane(ref scan, lane, enterGame, inverse, length, spanL, -(spanL + toStart), true, self, safeTimeStep, ref laneObjects, ref curves,
                    ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref unsorted, wholeBefore: true, sight: sight, frames: frames, gate: gate);
                toStart += spanL;
            }
            // JR-T-055: the earlier path lanes, nearest the box first for the distances (read in the same order as before)
            float before = 0f;
            for (int j = 0; j < idx; j++)
            {
                CarNavigationLane nav = m_Path[j];
                if (curves.TryGetComponent(nav.m_Lane, out Curve nc0)) before += math.abs(nav.m_CurvePosition.y - nav.m_CurvePosition.x) * nc0.m_Length;
            }
            float after = before;   // path metres from the start of lane j to the box lane's entry
            for (int j = 0; j < idx; j++)
            {
                CarNavigationLane nav = m_Path[j];
                if (!curves.TryGetComponent(nav.m_Lane, out Curve nc)) continue;
                bool ni = nav.m_CurvePosition.y < nav.m_CurvePosition.x;
                float spanJ = math.abs(nav.m_CurvePosition.y - nav.m_CurvePosition.x) * nc.m_Length;
                ScanLane(ref scan, nav.m_Lane, nav.m_CurvePosition.x, ni, nc.m_Length, spanJ, -(after + toStart), true, self,
                    safeTimeStep, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref unsorted, wholeBefore: true, sight: sight,
                    frames: frames, gate: gate);
                after -= spanJ;
            }
            if (m_CurrentLane != Entity.Null && curves.TryGetComponent(m_CurrentLane, out Curve cc) && OwnPosition(m_CurrentLane, self, ref laneObjects, out float cur, out bool curInverse))
            {
                float rest = curInverse ? cur : 1f - cur;
                ScanLane(ref scan, m_CurrentLane, cur, curInverse, cc.m_Length, rest * cc.m_Length, -(rest * cc.m_Length + before + toStart), true, self, safeTimeStep, ref laneObjects, ref curves,
                    ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref unsorted, wholeBefore: true, sight: sight, frames: frames, gate: gate);
            }
        }

        /// <summary>
        /// JR-T-055: the path metres of the box's own lanes right after <paramref name="lane"/> (owned by <paramref name="boxNode"/>,
        /// consecutive on the path, at most <see cref="MaxLookLanes"/>): still inside the box, skipped by the scan's coordinates.
        /// </summary>
        private float BoxAfter(Entity lane, Entity boxNode, ref ComponentLookup<Curve> curves)
        {
            if (boxNode == Entity.Null || !m_HasPath) return 0f;
            int start = -1;
            for (int i = 0; i < m_Path.Length; i++) if (m_Path[i].m_Lane == lane) { start = i + 1; break; }
            if (start < 0 && (lane == m_CurrentLane || lane == m_CurrentLane2)) start = 0;
            if (start < 0) return 0f;
            float sum = 0f;
            for (int i = start, cap = 0; i < m_Path.Length && cap < MaxLookLanes; i++, cap++)
            {
                CarNavigationLane nav = m_Path[i];
                if (!m_OwnerData.TryGetComponent(nav.m_Lane, out Owner o) || o.m_Owner != boxNode || !curves.TryGetComponent(nav.m_Lane, out Curve c)) break;
                sum += math.abs(nav.m_CurvePosition.y - nav.m_CurvePosition.x) * c.m_Length;
            }
            return sum;
        }

        /// <summary>
        /// 0.4.10 (review R1): a box hold of speed <paramref name="hold"/> binds because a light inside the room window is red /
        /// amber: remember that light, so the car asks it for green (block S2-52). A signal changes only to a group a car has
        /// asked for, and a car asks only when its look-ahead reaches the signal's lane, which a car held before the box never
        /// does (the iteration ends at its hold): without this a quiet approach would never get green.
        /// </summary>
        private void NoteLightPetition(float hold)
        {
            if (m_LastLightLane == Entity.Null || !(hold < m_LightPetitionSpeed)) return;
            m_LightPetitionLane = m_LastLightLane;
            m_LightPetitionSpeed = hold;
        }

        /// <summary>0.4.10 (review R1, block S2-52): the light to ask for green, when the box hold that waits for it is the car's binding limit.</summary>
        public bool LightPetition(float finalMaxSpeed, out Entity lane)
        {
            lane = m_LightPetitionLane;
            return lane != Entity.Null && m_LightPetitionSpeed <= finalMaxSpeed + Stage2Counters.BindingTolerance;
        }

        /// <summary>The car's own position on a lane (its LaneObject's current curve position; inverse = it drives against the curve).</summary>
        private static bool OwnPosition(Entity lane, Entity self, ref BufferLookup<LaneObject> laneObjects, out float position, out bool inverse)
        {
            position = 0f;
            inverse = false;
            if (!laneObjects.TryGetBuffer(lane, out DynamicBuffer<LaneObject> objects)) return false;
            for (int i = 0; i < objects.Length; i++)
            {
                if (objects[i].m_LaneObject != self) continue;
                position = objects[i].m_CurvePosition.x;
                inverse = objects[i].m_CurvePosition.y < objects[i].m_CurvePosition.x;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 0.4.10 (JR-T-016 sweep, owner: "no part of a waiting vehicle inside any painted box"): a yellow box room test reads
        /// the room window (whole vehicle + margin past the box). A car that has room there drives on and may then have to
        /// wait at the far end of that window; it must not wait in another box or with its tail in this one:
        /// - a later lane of a BOXED junction starting inside the window (an exit box near a boxed junction, or a box right
        ///   after a junction box): the room is needed past that junction box too (RoomScan.ExtendPast);
        /// - an exit / entrance box on a later road lane starting inside the window: the room is needed past it too (the
        ///   painted window, JRYellowBox.LaneBands);
        /// - a later junction lane held by a red or amber light, starting inside the window: the car would stand at the
        ///   light with part of it in the box: no room now (RoomScan.Block; no vehicle named). A light that turns green
        ///   frees it (no loop: lights cycle).
        /// A give-way / STOP line inside the window is not treated as a stop (the car would wait forever before the box: that
        /// geometry is the paint's mouth margin, PROBE 20.5). Only for box room tests (freeNow).
        /// </summary>
        private unsafe void FurtherBoxes(ref RoomScan scan, CarNavigationLane nav, bool navInverse, Curve navCurve, float read,
            ref ComponentLookup<Game.Net.CarLane> carLanes, ref ComponentLookup<Curve> curves)
        {
            if (scan.Blocked) return;
            // JR-T-022: with the look-past, the next junction on the path ends what the car counts on (JR-T-022b: the interim
            // stand-in for corner buildings). JR-T-022d (owner ruling 2): replaced by the building test on the straight line
            // (JRSight.cs), which covers corners; kept only when that test cannot run (the driver's position unknown)
            if (scan.LookPast && !m_SightEye && m_NodeLaneData.HasComponent(nav.m_Lane)) scan.LimitSight(read);
            // 0.4.10 (chains): a red / amber light is a standing obstacle at its stop line (where the path enters its lane, 'read'
            // metres from the window start): the vehicles between the box and the light (already added, in path order) will
            // queue at it, so the room is the space before the line minus them (RoomScan.Add at the line, zero length).
            if (m_NodeLaneData.HasComponent(nav.m_Lane) && m_BoxSignalData.TryGetComponent(nav.m_Lane, out LaneSignal sig)
                && BoxDriving.LightStopsInWindow((int)sig.m_Signal))
            {
                scan.Add(read, 0f, 0f, 0, 0);
                if (scan.Blocked) m_LastLightLane = nav.m_Lane;   // review R1: the car must ask this light for green (S2-52)
                return;
            }
            if (!(read < scan.Reach)) return;
            // review R3: Reach is read as it stands when the path reaches this lane (vehicles on later lanes are not added yet,
            // earlier lanes are not re-tested when it grows later): an approximation in path order, as FurtherZebras.
            float len = navCurve.m_Length;
            float span = math.abs(nav.m_CurvePosition.y - nav.m_CurvePosition.x) * len;
            if (m_NodeLaneData.HasComponent(nav.m_Lane))
            {
                if (m_BoxJunctions && m_OwnerData.TryGetComponent(nav.m_Lane, out Owner o) && m_BoxJunctionData.HasComponent(o.m_Owner))
                    scan.ExtendPast(read + span);
                return;
            }
            if (!m_BoxEntrances || m_BoxEdges == null || !m_EdgeLaneData.HasComponent(nav.m_Lane) || !m_OwnerData.TryGetComponent(nav.m_Lane, out Owner eo)
                || !carLanes.TryGetComponent(nav.m_Lane, out Game.Net.CarLane cl)) return;
            if (!LaneBands(nav.m_Lane, eo.m_Owner, len, navInverse, cl.m_CarriagewayGroup, ref curves, out FixedList128Bytes<float2> bands)) return;
            float startD = StretchGeometry.ToDriving(nav.m_CurvePosition.x, navInverse);
            float endD = StretchGeometry.ToDriving(nav.m_CurvePosition.y, navInverse);
            for (int i = 0; i < bands.Length && !scan.Blocked; i++)
            {
                float b0 = bands[i].x, b1 = bands[i].y;
                if (!BoxDriving.BandInWindow(b0, b1, startD, endD, len, read, scan.Reach, out float pastEnd)) continue;
                scan.ExtendPast(pastEnd);
            }
        }

        /// <summary>
        /// 0.4.9 (G15b, owner shot 5d341726, Alderwood No. 40, the loop No Vehicle Despawn finally flagged): a van turning
        /// into No. 40's entrance stood angled across the near lane (its pivot already on the drive's entering lane, its rear
        /// on the road), and a van behind it entered No. 40's EXIT box because the room-past scan reads only the road lane's
        /// own objects (CarNavigationSystem registers a car on its current lane only: CheckChanges is passed no blocked
        /// lanes). Only for traffic driving THROUGH a band (BoxHold Main role; review 1: never for an exit's own room checks, where
        /// the vehicle across the lane may be the entrant waiting for that exit, nor for zebras / junction boxes). Here: every
        /// driveway lane (SideConnection, in or out) that overlaps this lane; a vehicle on it whose body
        /// still covers the overlap stands across this lane at the overlap: inside the band (from 'queueFrom') or within the
        /// room needed past it (from 'fromDriving') it leaves no room (conservative: Block, naming it). Not the car itself.
        /// </summary>
        private void SideObstacles(ref RoomScan scan, Entity lane, float queueFrom, float fromDriving, bool inverse, float length, Entity self,
            ref ComponentLookup<Game.Net.CarLane> carLanes, ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Controller> controllers,
            ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<Curve> curves,
            ref BufferLookup<LaneOverlap> overlapData)
        {
            if (!overlapData.TryGetBuffer(lane, out DynamicBuffer<LaneOverlap> overlaps) || !(length > 0f)) return;
            float windowEnd = fromDriving + scan.Needed / length;
            for (int i = 0; i < overlaps.Length && scan.HasRoom; i++)
            {
                LaneOverlap o = overlaps[i];
                if (!carLanes.TryGetComponent(o.m_Other, out Game.Net.CarLane other) || (other.m_Flags & Game.Net.CarLaneFlags.SideConnection) == 0) continue;
                float a = o.m_ThisStart * WholePathRule.ByteToOffset, b = o.m_ThisEnd * WholePathRule.ByteToOffset;
                float t0 = inverse ? 1f - math.max(a, b) : math.min(a, b), t1 = inverse ? 1f - math.min(a, b) : math.max(a, b);
                if (!BoxDriving.SideOverlapInWindow(t0, t1, queueFrom, windowEnd)) continue;
                if (!laneObjects.TryGetBuffer(o.m_Other, out DynamicBuffer<LaneObject> objects) || objects.Length == 0) continue;
                if (!curves.TryGetComponent(o.m_Other, out Curve oc)) continue;
                float oa = o.m_OtherStart * WholePathRule.ByteToOffset * oc.m_Length, ob = o.m_OtherEnd * WholePathRule.ByteToOffset * oc.m_Length;
                float oS = math.min(oa, ob), oE = math.max(oa, ob);
                for (int j = 0; j < objects.Length; j++)
                {
                    LaneObject lo = objects[j];
                    Entity e = lo.m_LaneObject;
                    Entity who = controllers.TryGetComponent(e, out Controller c) && c.m_Controller != Entity.Null ? c.m_Controller : e;
                    if (who == self) continue;
                    if (!prefabRefs.TryGetComponent(e, out PrefabRef pr) || !geometries.TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) continue;
                    float x = lo.m_CurvePosition.x * oc.m_Length;
                    // review 5: on a two-way lane a vehicle driving against the curve (y < x) faces the other way
                    bool against = lo.m_CurvePosition.y < lo.m_CurvePosition.x;
                    float rear = against ? x - g.m_Bounds.max.z : x + g.m_Bounds.min.z, front = against ? x - g.m_Bounds.min.z : x + g.m_Bounds.max.z;
                    if (!BoxDriving.SideBodyCovers(rear, front, oS, oE)) continue;
                    scan.BlockBy(who.Index, who.Version);
                    m_SideHeld = true;   // final review: held behind a vehicle turning in / out across the lane
                    break;
                }
            }
        }

        /// <summary>
        /// 0.4.9 (G17): a room scan that found no room names the vehicle that took it (RoomScan.BlockerIndex) as this
        /// hook's blocker (<see cref="HoldBlocker"/>); people on a further zebra name nobody.
        /// </summary>
        private void NoteRoomBlocker(RoomScan scan)
        {
            if (scan.HasRoom) return;
            Entity b = default;   // review 2: an unknown blocker (people on a further zebra) names nobody, never an older one
            b.Index = scan.BlockerIndex;
            b.Version = scan.BlockerVersion;
            m_LastBlocker = b;
            WhyNoteScan(in scan);   // JR-T-025: room short by / look-past refusal (tracked car only)
        }

        /// <summary>
        /// 0.4.9 (G17): the vehicle the latest Junction Rules hold of this car-step waits for (the vehicle that took the room
        /// it needs, or the road vehicle an exit gives way to), written into the game's Blocker by the hold blocks (S2-25,
        /// S2-28, S2-28b, S2-29, S2-30, S2-32, S2-35, S2-36, S2-37) where 0.4.8 wrote Entity.Null. Stock names the car it stops
        /// behind the same way; with Entity.Null blocker-chain deadlock finders (the No Vehicle Despawn mod, the game's own
        /// StuckMovingObjectSystem, the cs2 bridge) stop at every Junction Rules hold and never see a loop through one.
        /// Each hook clears it first (<see cref="BeginHoldBlocker"/>), so it never carries over from another hook.
        /// </summary>
        public Entity HoldBlocker => m_LastBlocker;

        private void BeginHoldBlocker()
        {
            m_LastBlocker = Entity.Null;
            if (m_WhyOn) WhyReset();   // JR-T-025: the hook's why note, only for the tracked car
        }

        /// <summary>
        /// 0.4.9 (G15b): no braking-distance credit for vehicles moving ahead on the way IN: a yard queue that moves can stop
        /// (the yard empties only through its exit), and a vehicle that turned in on that credit stood across the road
        /// (owner shot 5d341726). Only room that is free now counts.
        /// JR-T-014c (G9): RoomScan over the car's path lanes from index 'from' (its way into the building), as the path part of
        /// HasRoomPast: vehicles on each lane ahead of where the path enters it, in path order, up to MaxRoomLanes lanes; a
        /// lane that is not a car lane (parking space, spawn location) ends the read (the rest counts as free).
        /// </summary>
        private unsafe bool HasRoomInto(int from, Entity self, float safeTimeStep, ref ComponentLookup<Game.Net.CarLane> carLanes, ref BufferLookup<LaneObject> laneObjects,
            ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving, ref ComponentLookup<Controller> controllers, ref ComponentLookup<PrefabRef> prefabRefs,
            ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<CarData> prefabCars)
        {
            RoomScan scan = RoomScan.Begin(m_VehicleLength, m_RoomMargin);
            bool unsorted = false;
            float read = 0f;
            for (int i = from, cap = 0; i >= 0 && i < m_Path.Length && cap < MaxRoomLanes && !scan.Done(read); i++, cap++)
            {
                CarNavigationLane nav = m_Path[i];
                if (!carLanes.HasComponent(nav.m_Lane) || !curves.TryGetComponent(nav.m_Lane, out Curve navCurve)) break;
                bool navInverse = nav.m_CurvePosition.y < nav.m_CurvePosition.x;
                float span = math.abs(nav.m_CurvePosition.y - nav.m_CurvePosition.x) * navCurve.m_Length;
                ScanLane(ref scan, nav.m_Lane, nav.m_CurvePosition.x, navInverse, navCurve.m_Length, span, read, false, self, safeTimeStep, ref laneObjects,
                    ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref unsorted, noCredit: true);
                read += span;
            }
            if (unsorted && Counting) m_ZebraUnsortedSeen = true;
            NoteRoomBlocker(scan);
            return scan.HasRoom;
        }

        /// <summary>Most path lanes past the junction lane read for the room-past scan (the unknown rest counts as free).</summary>
        public const int MaxRoomLanes = 3;

        /// <summary>
        /// JR-T-029 (owner rule 1: the driver sees the sight radius, RoomScan.LookPastSightMetres, 200 m since JR-T-088): most path
        /// lanes past the box lane a LOOK-PAST room scan reads. JR-T-088 review F2: 12 = the navigation buffer's inline capacity
        /// (CarNavigationSystem FillNavigationPaths holds about 12 lanes ahead), so short town lanes no longer cut the walk
        /// before 200 m: the scan stops on metres at the sight edge or once no vehicle further on can take the room (RoomScan.Done).
        /// </summary>
        public const int MaxLookLanes = 12;

        /// <summary>
        /// JR-T-029 (owner rule 4, 20 Nov 2026): the places on a path lane past the box where the queue ahead cannot stand,
        /// for the look-past's packing (RoomScan.NoStopZone, metres past the window start): a node lane of another junction
        /// (3 or more ROAD arms, JR-T-030: RoadArms), of a level crossing (its car lane crosses a track, JR-T-031) or of a boxed junction = its whole span (a junction interior / a box); a
        /// node lane of any other node (a mid-block crossing, also with a footpath joined) = its zebras, except the soft zebra (a signalised zebra whose people do not have
        /// green: waiting is allowed there, 1.0.1); a road lane = its exit / entrance boxes (LaneBands). Nothing beyond the sight.
        /// </summary>
        private unsafe void NoStopZones(ref RoomScan scan, CarNavigationLane nav, bool navInverse, Curve navCurve, float read, float span,
            ref ComponentLookup<Game.Net.CarLane> carLanes, ref ComponentLookup<Curve> curves, ref BufferLookup<LaneOverlap> overlapData,
            ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes)
        {
            if (scan.Blocked || !(read < scan.SightLeft) || !m_OwnerData.TryGetComponent(nav.m_Lane, out Owner owner)) return;
            float len = navCurve.m_Length;
            float startD = StretchGeometry.ToDriving(nav.m_CurvePosition.x, navInverse), endD = StretchGeometry.ToDriving(nav.m_CurvePosition.y, navInverse);
            if (m_NodeLaneData.HasComponent(nav.m_Lane))
            {
                if (m_BoxJunctions && m_BoxJunctionData.HasComponent(owner.m_Owner)) { scan.NoStopZone(read, read + span, RoomScan.ZoneBox); return; }
                bool levelCrossing = carLanes.TryGetComponent(nav.m_Lane, out Game.Net.CarLane nodeCar) && RoomScan.IsLevelCrossingLane((uint)nodeCar.m_Flags);   // JR-T-031
                if (RoomScan.NodeZone(RoadArms(owner.m_Owner), levelCrossing) == RoomScan.ZoneJunction) { scan.NoStopZone(read, read + span, RoomScan.ZoneJunction); return; }
                if (!overlapData.TryGetBuffer(nav.m_Lane, out DynamicBuffer<LaneOverlap> overlaps)) return;
                for (int i = 0; i < overlaps.Length; i++)
                {
                    LaneOverlap o = overlaps[i];
                    int flags = (int)o.m_Flags;
                    if ((flags & WholePathRule.Water) != 0 || !pedestrianLanes.TryGetComponent(o.m_Other, out Game.Net.PedestrianLane ped)) continue;
                    bool pedSignal = m_BoxSignalData.TryGetComponent(o.m_Other, out LaneSignal pedLight);
                    if (RoomScan.ZebraZone(ZebraSections.ZebraKind((int)ped.m_Flags, pedSignal, (int)pedLight.m_Signal)) != RoomScan.ZoneZebra) continue;   // not a zebra, or the soft zebra
                    StretchGeometry.ToConflict(flags, o.m_ThisStart, o.m_ThisEnd, navInverse, false, out float zs, out float ze);
                    scan.NoStopOnLane(zs, ze, startD, endD, len, read, RoomScan.ZoneZebra);
                }
                return;
            }
            if (!m_BoxEntrances || m_BoxEdges == null || !m_EdgeLaneData.HasComponent(nav.m_Lane) || !carLanes.TryGetComponent(nav.m_Lane, out Game.Net.CarLane cl)) return;
            if (!LaneBands(nav.m_Lane, owner.m_Owner, len, navInverse, cl.m_CarriagewayGroup, ref curves, out FixedList128Bytes<float2> bands)) return;
            for (int i = 0; i < bands.Length; i++) scan.NoStopOnLane(bands[i].x, bands[i].y, startD, endD, len, read, RoomScan.ZoneBox);
        }

        /// <summary>
        /// JR-T-030 (review F1): the road arms of a node: its ConnectedEdge entries that are roads (Game.Net.Road) and start or
        /// end at it (RoomScan.IsRoadArm, the filter of Boxes.BoxShapes.ArmEdges). Footpaths, tracks and other edges do not
        /// count. Bounded by the buffer; 0 without the lookups (SetRoadArms) or the buffer.
        /// </summary>
        private int RoadArms(Entity node)
        {
            if (!m_ArmLookups || !m_ConnectedEdges.TryGetBuffer(node, out DynamicBuffer<ConnectedEdge> edges)) return 0;
            int arms = 0;
            for (int i = 0; i < edges.Length; i++)
            {
                Entity e = edges[i].m_Edge;
                if (!m_ArmEdgeData.TryGetComponent(e, out Game.Net.Edge edge)) continue;
                if (RoomScan.IsRoadArm(m_ArmRoadData.HasComponent(e), edge.m_Start == node, edge.m_End == node)) arms++;
            }
            return arms;
        }

        /// <summary>
        /// 0.4.1 (JR-T-009-r, review finding 2): zebras of a later node lane of the path (another node, e.g. a mid-block
        /// crossing after an edge shorter than the vehicle) that start inside the room window (the room needed so far,
        /// metres from the section end). The car must not stop on them either: people on one = no room
        /// (<see cref="RoomScan.Block"/>); else the room is needed past its end (<see cref="RoomScan.ExtendPast"/>, which
        /// can bring a further zebra of the lane into the window: re-read until nothing changes, at most a few passes).
        /// People = any object on the crosswalk lane (the game puts walkers and cyclists on the zebra there); people still
        /// on the pavement are not seen (PROBE section 10). Returns true when a zebra was inside the window.
        /// </summary>
        private bool FurtherZebras(ref RoomScan scan, Entity navLane, float2 curvePosition, bool navInverse, float navLength, float baseDistance,
            ref BufferLookup<LaneOverlap> overlapData, ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes, ref BufferLookup<LaneObject> laneObjects)
        {
            if (!m_NodeLaneData.HasComponent(navLane) || !overlapData.TryGetBuffer(navLane, out DynamicBuffer<LaneOverlap> overlaps)) return false;
            float startD = StretchGeometry.ToDriving(curvePosition.x, navInverse), endD = StretchGeometry.ToDriving(curvePosition.y, navInverse);
            bool hit = false;
            for (int pass = 0, extensions = -1; pass < 3 && extensions != scan.Extensions && !scan.Blocked; pass++)
            {
                extensions = scan.Extensions;
                for (int i = 0; i < overlaps.Length && !scan.Blocked; i++)
                {
                    LaneOverlap o = overlaps[i];
                    int flags = (int)o.m_Flags;
                    if ((flags & WholePathRule.Water) != 0 || !pedestrianLanes.TryGetComponent(o.m_Other, out Game.Net.PedestrianLane ped)
                        || !ZebraSections.IsZebra((int)ped.m_Flags)) continue;
                    StretchGeometry.ToConflict(flags, o.m_ThisStart, o.m_ThisEnd, navInverse, false, out float zs, out float ze);
                    if (ze <= startD || zs >= endD) continue;
                    bool people = laneObjects.TryGetBuffer(o.m_Other, out DynamicBuffer<LaneObject> walkers) && walkers.Length > 0;
                    if (scan.FurtherZebra(baseDistance + (zs - startD) * navLength, baseDistance + (ze - startD) * navLength, people)) hit = true;
                }
            }
            return hit;
        }

        /// <summary>
        /// 0.4.2: the order keys of a LaneObject buffer for the room scan (Core ScanOrder): the object's current curve
        /// position ahead of <see cref="m_From"/> in driving direction (lane offsets); oncoming objects are skipped.
        /// </summary>
        private struct LaneObjectKeys : IOrderKeys
        {
            public DynamicBuffer<LaneObject> m_Objects;
            public float m_From;
            public bool m_Inverse;
            public int Count => m_Objects.Length;

            public float Key(int i)
            {
                float2 cp = m_Objects[i].m_CurvePosition;
                if (cp.y != cp.x && (cp.y < cp.x) != m_Inverse) return float.MaxValue;
                return m_Inverse ? m_From - cp.x : cp.x - m_From;
            }
        }

        /// <summary>Longest rear extent behind a lane object's reference point the scan allows for (an articulated vehicle).</summary>
        private const float MaxRearReach = 30f;

        /// <summary>
        /// 0.4.1: feeds the vehicles on <paramref name="lane"/> ahead of <paramref name="from"/> (game offset; driving
        /// direction <paramref name="inverse"/>) up to <paramref name="span"/> metres into the scan, nearest first, as the
        /// stock CheckSpace measures them: rear from the object's reference point minus its rear extent (here along the
        /// lane: curve offset times lane length), credit = its own braking distance (its prefab CarData, safe time step)
        /// when it moves forward. Oncoming objects, the car itself and its own trailers are skipped.
        /// 0.4.2: nearest first by the objects' CURRENT curve position (Core ScanOrder), not by buffer order. The game keeps
        /// a LaneObject buffer sorted by m_CurvePosition.y (Game.Net NetUtils.AddLaneObject / UpdateLaneObject, 435-487,
        /// insert by .y; Game.Simulation CarNavigationHelpers CurrentLaneCache 185/198/228 write
        /// CarCurrentLane.m_CurvePosition.xy). For a driving car .y is its reservation look-ahead, set in
        /// CarNavigationSystem.ReserveNavigationLanes (~2263-2269): current position x + its braking distance at its max
        /// speed, capped at the lane target z. So the buffer is in look-ahead order, not position order: a faster car
        /// close behind a slower one (longer braking distance) sorts after it, and a car whose target lies short of the
        /// lane end sorts early (the 0.4.1 probe counter "lane objects out of curve order" &gt; 0). The stock loops read the
        /// whole buffer without relying on its order (CarLaneSpeedIterator.CheckCurrentLane 1059); RoomScan relies on
        /// path order. JR-T-010-r: a buffer already in reading order is read straight; objects more than MaxRearReach
        /// behind <paramref name="from"/> are never selected.
        /// </summary>
        private static unsafe void ScanLane(ref RoomScan scan, Entity lane, float from, bool inverse, float laneLength, float span, float baseDistance,
            bool queued, Entity self, float safeTimeStep, ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving,
            ref ComponentLookup<Controller> controllers, ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries,
            ref ComponentLookup<CarData> prefabCars, ref bool unsorted, bool noCredit = false, bool wholeBefore = false, SightWorld* sight = null,
            StopFrames* frames = null, PathGate* gate = null)
        {
            if (!laneObjects.TryGetBuffer(lane, out DynamicBuffer<LaneObject> objects) || objects.Length == 0) return;
            bool hasCurve = curves.TryGetComponent(lane, out Curve curve);
            LaneObjectKeys keys = default;
            keys.m_Objects = objects;
            keys.m_From = from;
            keys.m_Inverse = inverse;
            // JR-T-010-r: a buffer already in reading order is read straight (no selection); else nearest first by selection.
            bool ordered = ScanOrder.InOrder(ref keys, inverse);
            if (!ordered) unsorted = true;
            // Objects further back than MaxRearReach behind `from` cannot reach past it: start the order there.
            float lastKey = -MaxRearReach / math.max(laneLength, 0.001f);
            int lastIndex = -1;
            for (int n = 0; n < objects.Length && !scan.Blocked; n++)
            {
                int jj;
                float key;
                if (ordered)
                {
                    jj = inverse ? objects.Length - 1 - n : n;
                    key = keys.Key(jj);
                    if (!(key < float.MaxValue) || key < lastKey) continue;
                }
                else
                {
                    jj = ScanOrder.Next(ref keys, lastKey, lastIndex);
                    if (jj < 0) break;
                    key = keys.Key(jj);
                    lastKey = key;
                    lastIndex = jj;
                }
                float d = key * laneLength;
                if (d - MaxRearReach > span) break;
                LaneObject o = objects[jj];
                Entity e = o.m_LaneObject;
                if (e == self) continue;
                if (controllers.TryGetComponent(e, out Controller c) && c.m_Controller == self) continue;
                if (!prefabRefs.TryGetComponent(e, out PrefabRef pr) || !geometries.TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) continue;
                if (d + g.m_Bounds.max.z < 0f || d + g.m_Bounds.min.z > span) continue;
                // 0.4.10 (ahead-first): only vehicles whose front is not yet past the end of the span (the box line): one
                // straddling the line is read by the box part of the scan, not twice
                if (wholeBefore && d + g.m_Bounds.max.z > span) continue;
                // 0.4.2: inside the box / band ahead of the car: takes exit room first (RoomScan.AddQueued).
                if (queued)
                {
                    // JR-T-088 step 3a (owner, 1 Dec 2026): a vehicle whose OWN path leaves the car's before its exit room takes
                    // none of that room: not queued, not standing evidence, no predicted stop
                    if (gate != null && gate->Leaves(controllers.TryGetComponent(e, out Controller gc) && gc.m_Controller != Entity.Null ? gc.m_Controller : e)) continue;
                    // 0.4.10 (owner, chains of boxes): in a box room test (free now) a vehicle STANDING ahead inside the box /
                    // chain or before its line is not going to make room: no room now (named). A moving one goes first and
                    // takes its length past the box (RoomScan.AddQueued).
                    if (scan.FreeNow && !(moving.TryGetComponent(e, out Moving qm) && math.lengthsq(qm.m_Velocity) >= Stage2Counters.StandingSpeed * Stage2Counters.StandingSpeed))
                    {
                        Entity qw = controllers.TryGetComponent(e, out Controller qc) && qc.m_Controller != Entity.Null ? qc.m_Controller : e;
                        // JR-T-057: standing in the box = evidence (look-past on); before the line it only blocks, as before
                        scan.BlockByQueued(qw.Index, qw.Version, baseDistance + d + g.m_Bounds.min.z, MathUtils.Size(g.m_Bounds.z));
                        continue;
                    }
                    if (scan.LookPast)
                    {
                        // JR-T-022 / JR-T-055: a vehicle the car follows through the box counts at its predicted stop point, from where it is
                        Entity lw = controllers.TryGetComponent(e, out Controller lc) && lc.m_Controller != Entity.Null ? lc.m_Controller : e;
                        // JR-T-040 (owner rule B, replaces JR-T-022f): a blocking vehicle queued ahead blocks the view with its footprint
                        VehicleBox qb = sight != null && scan.HasEye ? Footprint(e, o.m_CurvePosition.x, inverse, hasCurve, curve, g, sight) : default;
                        float qv = ForwardSpeed(e, o.m_CurvePosition.x, inverse, hasCurve, curve, ref moving);
                        // JR-T-063: its own braking distance at its speed (stock braking, CarData) = its credit if no visible reason is read beyond it
                        float qCredit = float.NaN;
                        if (scan.CouldStop && qv > 0.001f && prefabRefs.TryGetComponent(lw, out PrefabRef lpr) && prefabCars.TryGetComponent(lpr.m_Prefab, out CarData lcd))
                            qCredit = VehicleUtils.GetBrakingDistance(lcd, qv, safeTimeStep);
                        scan.AddQueuedSeen(MathUtils.Size(g.m_Bounds.z), baseDistance + d + g.m_Bounds.min.z, StopTravel(lw, qv, scan.WalkingPace, ref moving, ref prefabRefs, ref prefabCars, frames),
                            lw.Index, lw.Version, SightTiers(e, lw, pr.m_Prefab, g, ref prefabCars, sight), in qb, qCredit, qv);   // JR-T-061s: size tiers; JR-T-071: its speed
                        continue;
                    }
                    scan.AddQueued(MathUtils.Size(g.m_Bounds.z));
                    continue;
                }
                float credit = 0f;
                if (!noCredit && hasCurve && moving.TryGetComponent(e, out Moving m) && prefabCars.TryGetComponent(pr.m_Prefab, out CarData cd))
                {
                    float3 dir = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, o.m_CurvePosition.x));
                    float v = math.dot(m.m_Velocity, inverse ? -dir : dir);
                    if (v > 0.001f) credit = VehicleUtils.GetBrakingDistance(cd, v, safeTimeStep);
                    // JR-T-057 (review F3 of JR-T-056): zebra room, credit mode: at or below the walking pace = no credit
                    if (scan.ZebraWalkingPace) credit = StopPoint.ZebraCredit(v, credit, scan.WalkingPace);
                }
                // 0.4.9 (G17): the vehicle (its controller for a trailer) is named, for the hold's Blocker.
                Entity who = controllers.TryGetComponent(e, out Controller wc) && wc.m_Controller != Entity.Null ? wc.m_Controller : e;
                if (scan.LookPast)
                {
                    // JR-T-022: its forward speed (JR-T-040: every size judged alike)
                    float fwd = noCredit ? 0f : ForwardSpeed(e, o.m_CurvePosition.x, inverse, hasCurve, curve, ref moving);
                    float rear = baseDistance + d + g.m_Bounds.min.z;
                    VehicleBox vb = default;
                    if (sight != null && scan.HasEye)
                    {
                        // JR-T-040 (owner rule B + ruling 4): its footprint
                        vb = Footprint(e, o.m_CurvePosition.x, inverse, hasCurve, curve, g, sight);
                    }
                    // JR-T-055: where it will stop (stands / brakes to a stop / carries on), from its speed and brake lights
                    float stop = noCredit ? 0f : StopTravel(who, fwd, scan.WalkingPace, ref moving, ref prefabRefs, ref prefabCars, frames);
                    // JR-T-045: the sight module decides (kept footprints, every blocking vehicle around, buildings; either end)
                    int tiers = SightTiers(e, who, pr.m_Prefab, g, ref prefabCars, sight);   // JR-T-061s: its own part's tier and its whole vehicle's
                    // JR-T-071: its forward speed too (a could-stop candidate's travel credit)
                    if (sight != null) scan.AddSeen(rear, MathUtils.Size(g.m_Bounds.z), credit, who.Index, who.Version, stop, tiers, in vb,
                        ref sight->Buildings, ref sight->Moving, fwd);
                    else scan.AddSeen(rear, MathUtils.Size(g.m_Bounds.z), credit, who.Index, who.Version, stop, tiers, in vb, fwd);
                    continue;
                }
                scan.Add(baseDistance + d + g.m_Bounds.min.z, MathUtils.Size(g.m_Bounds.z), credit, who.Index, who.Version);
            }
        }

        /// <summary>
        /// JR-T-040: a lane object's footprint for the sight lines (Core VehicleBox): its object bounds at its Transform (the
        /// job's transform lookup, SetSight), else at its point on the lane curve facing the driving direction. Not known =
        /// default (never blocks, never hidden).
        /// </summary>
        private static unsafe VehicleBox Footprint(Entity e, float curvePosition, bool inverse, bool hasCurve, Curve curve, ObjectGeometryData g, SightWorld* sight)
        {
            float3 p, f;
            if (sight != null && sight->Transforms != null && sight->Transforms->TryGetComponent(e, out Transform tr))
            {
                p = tr.m_Position;
                f = math.forward(tr.m_Rotation);
            }
            else if (hasCurve)
            {
                p = MathUtils.Position(curve.m_Bezier, curvePosition);
                f = MathUtils.Tangent(curve.m_Bezier, curvePosition);
                if (inverse) f = -f;
            }
            else return default;
            return VehicleBox.At(p.x, p.z, f.x, f.z, g.m_Bounds.min.x, g.m_Bounds.max.x, g.m_Bounds.min.z, g.m_Bounds.max.z);
        }

        /// <summary>
        /// JR-T-022b: the driver's position (x / z) for the sight radius: the car's own point on its current lane (its LaneObject
        /// curve position, the vehicle's reference point; a little behind the driver: conservative). False = not known.
        /// JR-T-045: the fallback only (no Transform / geometry): the eye is the front tip (JRSight FrontTipEye, owner 23 Nov).
        /// </summary>
        private bool Eye(Entity self, ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves, out float2 eye)
        {
            eye = default;
            if (m_CurrentLane == Entity.Null || !curves.TryGetComponent(m_CurrentLane, out Curve c)
                || !OwnPosition(m_CurrentLane, self, ref laneObjects, out float t, out _)) return false;
            eye = MathUtils.Position(c.m_Bezier, t).xz;
            return true;
        }

        /// <summary>
        /// JR-T-022b: where the path span of <paramref name="c"/> from <paramref name="tFrom"/> to <paramref name="tTo"/> (game
        /// curve offsets; it starts <paramref name="baseDistance"/> metres past the window start) first leaves the sight radius
        /// around the eye (Core SightView.LeavesSight), cut the scan's sight there. Nothing to do past an earlier cut.
        /// </summary>
        private static void SightCut(ref RoomScan scan, Curve c, float tFrom, float tTo, float length, float baseDistance)
        {
            if (!(scan.SightLeft > baseDistance)) return;
            Bezier4x3 b = c.m_Bezier;
            if (scan.Sight.LeavesSight(b.a.x, b.a.z, b.b.x, b.b.z, b.c.x, b.c.z, b.d.x, b.d.z, tFrom, tTo, out float t))   // JR-T-045: the module's radius
                scan.LimitSight(baseDistance + math.abs(t - tFrom) * length);
        }

        /// <summary>
        /// JR-T-055 (1.6.5, owner ruling 25 Nov 2026): the metres a seen vehicle still travels before it stands (Core StopPoint):
        /// 0 = stands (forward speed at most StopPoint.StandingSpeed), its own stop distance when its brake lights are on and its
        /// speed fell since its update before (observed deceleration, at most its CarData.m_Braking), else StopPoint.CarriesOn.
        /// <paramref name="who"/> = the vehicle (its controller for a trailer: the controller's frames carry the brake lights);
        /// <paramref name="speed"/> = the forward speed of the element read. The frame ring (TransformFrame) holds one frame per
        /// update: the newest is the one whose velocity equals Moving.m_Velocity (CarMoveSystem writes both). No frames (no
        /// SetSight) or no match: no brake lights seen (carries on). Read-only, Burst-safe. JR-T-055b: the decision is Core
        /// StopPoint.FromFrames; this only adapts the ring and counts matched / unmatched reads (review F1).
        /// JR-T-056 (1.6.6): <paramref name="walkingPace"/> (m/s, setting "Walking pace"; 0 = off): at or below it the vehicle
        /// stands (no ring read); brake lights count only over the last two updates (Core StopPoint.FromFrames).
        /// </summary>
        private static unsafe float StopTravel(Entity who, float speed, float walkingPace, ref ComponentLookup<Moving> moving, ref ComponentLookup<PrefabRef> prefabRefs,
            ref ComponentLookup<CarData> prefabCars, StopFrames* frames)
        {
            if (StopPoint.Stands(speed, walkingPace)) return 0f;
            if (frames == null || frames->Lookup == null) return StopPoint.CarriesOn;
            float travel = StopPoint.CarriesOn;
            FrameRead read = FrameRead.Unmatched;
            if (moving.TryGetComponent(who, out Moving m) && frames->Lookup->TryGetBuffer(who, out DynamicBuffer<TransformFrame> ring))
            {
                float maxBraking = prefabRefs.TryGetComponent(who, out PrefabRef pr) && prefabCars.TryGetComponent(pr.m_Prefab, out CarData cd) ? cd.m_Braking : 0f;
                FrameRing view = default;
                view.m_Ring = ring;
                travel = StopPoint.FromFrames(speed, ref view, m.m_Velocity.x, m.m_Velocity.y, m.m_Velocity.z, maxBraking, StopPoint.GameStep, walkingPace, out read);
            }
            // JR-T-055b (review F1): matched vs unmatched reads of moving seen vehicles, for the timing log
            if (read == FrameRead.Matched) { if (frames->Matched != null) (*frames->Matched)++; }
            else if (read == FrameRead.Unmatched && frames->Unmatched != null) (*frames->Unmatched)++;
            return travel;
        }

        /// <summary>JR-T-055b: the game's frame ring as Core's IFrameRing (velocity + TransformFlags.Braking per frame).</summary>
        private struct FrameRing : IFrameRing
        {
            public DynamicBuffer<TransformFrame> m_Ring;

            public int Count => m_Ring.Length;

            public void Velocity(int j, out float x, out float y, out float z)
            {
                float3 v = m_Ring[j].m_Velocity;
                x = v.x; y = v.y; z = v.z;
            }

            public bool BrakeLights(int j) => (m_Ring[j].m_Flags & TransformFlags.Braking) != 0;
        }

        /// <summary>
        /// JR-T-055b (review F1): the frame lookup (null = no brake lights read) and this car-update's read counters
        /// (m_StopFramesMatched / m_StopFramesUnmatched; the timing log's Stage2Counters.StopFramesMatched / StopFramesUnmatched).
        /// </summary>
        private unsafe struct StopFrames
        {
            public BufferLookup<TransformFrame>* Lookup;
            public int* Matched;
            public int* Unmatched;
        }

        /// <summary>
        /// JR-T-022: a lane object's speed along the lane in the driving direction (m/s; 0 when it does not move or the lane has
        /// no curve), the same projection as the room credit above.
        /// </summary>
        private static float ForwardSpeed(Entity e, float curvePosition, bool inverse, bool hasCurve, Curve curve, ref ComponentLookup<Moving> moving)
        {
            if (!hasCurve || !moving.TryGetComponent(e, out Moving m)) return 0f;
            float3 dir = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, curvePosition));
            float v = math.dot(m.m_Velocity, inverse ? -dir : dir);
            return v > 0f ? v : 0f;
        }

        /// <summary>
        /// 0.4.1 (block S2-27, counters only): after the game's pedestrian check on an overlap in scope; the car's limit
        /// went from <paramref name="before"/> to <paramref name="after"/>. A zebra decided at its section's spot counts as
        /// "zebra entry held: people".
        /// </summary>
        public void AfterPedestrian(float before, float after)
        {
            if (!Counting || !m_OvZebra || m_OvDriveUpZebra || m_OvPhase != PointPhase.Deciding || !(after < before)) return;
            Min(ref m_HasZebraPeople, ref m_ZebraPeopleSpeed, after);
        }

        /// <summary>The car's own arrival time at the point u (driving coordinates), cached for repeated starts.</summary>
        private float Delta(float u)
        {
            if (u == m_DeltaU) return m_DeltaValue;
            GameMotion motion = default;
            motion.m_Car = m_Car;
            float distance = m_Stretch.Wait(u) + m_Stretch.Margin;
            m_DeltaValue = ArrivalTime.Compute(ref motion, distance, m_Speed, m_DriveSpeed, m_DriveFrom, m_TimeStep);
            m_DeltaU = u;
            return m_DeltaValue;
        }

        /// <summary>
        /// A stock give-way demand from a blocking reservation (a prediction): stockSpeed is the game's
        /// GetMaxBrakingSpeed(car, distance to this conflict, safe time step). Returns the speed the game then uses.
        /// </summary>
        public float Yield(bool inScope, float stockSpeed, float start, CarData car, float safeTimeStep, Bounds1 speedRange)
        {
            if (!inScope) return stockSpeed;
            // 0.2.4: a turner across oncoming that gives way to this car does not hold it by its reservation alone.
            if (m_OvDiscountReservation)
            {
                if (Counting) m_TurnDiscounts++;
                return float.MaxValue;
            }
            return Apply(StretchState.ForPrediction(m_OvPhase), stockSpeed, car, safeTimeStep, speedRange);
        }

        /// <summary>A car asking for space (reservation priority 96): held at the spot before it, dropped while crossing.</summary>
        public float SpaceYield(bool inScope, float stockSpeed, float start, CarData car, float safeTimeStep, Bounds1 speedRange)
        {
            if (!inScope) return stockSpeed;
            return Apply(StretchState.ForSpaceRequest(m_OvPhase), stockSpeed, car, safeTimeStep, speedRange);
        }

        private float Apply(WholePathRule.YieldAction a, float stockSpeed, CarData car, float safeTimeStep, Bounds1 speedRange)
        {
            float result = a == WholePathRule.YieldAction.StopAtSpot ? VehicleUtils.GetMaxBrakingSpeed(car, m_OvStopWait, safeTimeStep)
                : a == WholePathRule.YieldAction.Suppress ? float.MaxValue : stockSpeed;
            if (Counting && a != WholePathRule.YieldAction.Suppress)
            {
                Record(MathUtils.Clamp(result, speedRange), a, false);
            }
            return result;
        }

        /// <summary>Distance for the game's pedestrian check on a crossing of the path.</summary>
        public float PedestrianDistance(bool inScope, float stockDistance)
        {
            if (!inScope) return stockDistance;
            float today = WholePathRule.Distance(StretchState.ForPedestrian(m_OvPhase), stockDistance, m_OvStopWait);
            // JR-T-033 (1.4.0): people on a merged zebra hold the car right before it (drive-up), or, crossing its section, before
            // the first zebra still ahead when it would not fit clear of it (Stage2/JRZebraDriveUp.cs)
            if (m_OvZebra && (m_DriveUp || m_CrossNoFit != 0)) today = DriveUpPedestrianDistance(today);
            // JR-T-024 (look-past setting only): people walking on the box's exit zebra, room free now: the game's own stop just
            // before that zebra instead of the section's spot (the box line)
            if (m_ZebraGoLane == Entity.Null) return today;
            float d = m_OvStart - m_ZebraGoStart;
            return ExitZebraWait.PedestrianDistance(m_ZebraGoLane == m_LaneEntity, d < WholePathRule.SpotEpsilon && d > -WholePathRule.SpotEpsilon,
                stockDistance, today);
        }

        /// <summary>JR-T-033 (B1): the car lane is a building access (CarLaneFlags.SideConnection, Core/AccessCrossing.cs).</summary>
        public static bool IsAccess(Entity lane, ref ComponentLookup<Game.Net.CarLane> carLanes) =>
            carLanes.TryGetComponent(lane, out Game.Net.CarLane carLane) && AccessCrossing.IsAccessLane((uint)carLane.m_Flags);

        /// <summary>
        /// JR-T-035 (review F3): the car lane is a building access and the pedestrian lane it crosses is its unmarked pavement
        /// (no Crosswalk flag; a lane that is not a pedestrian lane counts as pavement, as before). A marked zebra over an
        /// access is not: the 0.3.2 / G23 full stop applies there as at any zebra.
        /// </summary>
        public static bool IsAccessPavement(Entity lane, Entity pedestrianLane, ref ComponentLookup<Game.Net.CarLane> carLanes,
            ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes) =>
            IsAccess(lane, ref carLanes) && (!pedestrianLanes.TryGetComponent(pedestrianLane, out Game.Net.PedestrianLane ped)
                || AccessCrossing.AccessPavement(true, (int)ped.m_Flags));

        /// <summary>JR-T-033 (B1): the why id of a 0.3.2 full stop (S2-08b): at a building access only a person in the car's way.</summary>
        public readonly WhyRule WhyNoPush() => m_LastNoPushAccess ? WhyRule.JrAccessPersonInWay : WhyRule.JrNeverPushPeople;

        /// <summary>
        /// 0.3.2 (JR-T-004, block S2-08b; only called with m_NoPushPeople): the game's CheckPedestrian has just run for
        /// person <paramref name="obj"/> against an open limit (S2-08 saved the iterator's limit, blocker and blocker type
        /// and set the limit to float.MaxValue), so maxSpeed &lt; float.MaxValue exactly when the game's own gate counted
        /// this person, and then maxSpeed is the game's own speed for them (creep or stop). With a push reason
        /// (Core/CrossingPush.cs: the car's 5 s PushBlockers timer, or a standing person) the car brakes to a full stop
        /// instead, the game's walking-person value <c>GetMaxBrakingSpeed(car, distance, safeTimeStep)</c> clamped to the
        /// speed range. Then the saved state is restored and the result applied exactly as CheckPedestrian applies its own
        /// (lower than the limit: limit, blocker = the person, type Temporary). Without a push reason, or when the gate did
        /// not count the person, the outcome equals the game's. distance = the value the game's check got (S2-08's
        /// waiting-spot distance before commit, else the game's), so the stop lands where stage 2 put it.
        /// </summary>
        public void NoPushPedestrian(ref float maxSpeed, ref Entity blocker, ref BlockerType blockerType, float savedMax, Entity savedBlocker,
            BlockerType savedType, Entity obj, float distance, bool pushBlockers, ref ComponentLookup<Moving> movingData, CarData car,
            float safeTimeStep, Bounds1 speedRange, float personPos, float2 carRange, float crossingLength, bool accessLane)
        {
            float result = float.MaxValue;
            m_LastNoPushAccess = accessLane;   // JR-T-033 (B1)
            if (maxSpeed < float.MaxValue)
            {
                float stock = maxSpeed;
                bool hasMoving = movingData.TryGetComponent(obj, out Moving moving);
                CrossingPush.PushReason reason = CrossingPush.Pedestrian(pushBlockers, hasMoving, hasMoving ? math.lengthsq(moving.m_Velocity) : 0f);
                float fullStop = reason == CrossingPush.PushReason.None ? stock
                    : MathUtils.Clamp(VehicleUtils.GetMaxBrakingSpeed(car, distance, safeTimeStep), speedRange);
                // 0.4.11 (G23): the full stop only for a person on the car's way over the crossing (not one waiting beside it at the kerb).
                bool inPath = CrossingPush.PersonInPath(personPos, carRange.x, carRange.y, crossingLength);
                // JR-T-033 (B1): at a building access only a person in the car's way (no 0.5 m widening) gets the full stop.
                if (accessLane) inPath = AccessCrossing.FullStopApplies(true, inPath, AccessCrossing.PersonInWay(personPos, carRange.x, carRange.y, crossingLength));
                result = CrossingPush.PedestrianSpeedInPath(true, reason, inPath, stock, fullStop);
                if (Counting && accessLane)
                {
                    if (reason == CrossingPush.PushReason.Standing) m_AccessStanding = true;
                    if (result < CrossingPush.CreepSpeed && result < savedMax) m_AccessHeld = true;
                }
                if (Counting && reason != CrossingPush.PushReason.None && !inPath) m_PeopleBesideCreep = true;
                // G23 guard (must stay 0): held (below the creep speed) for a person classified as waiting, not crossing.
                if (Counting && m_PersonWaitingNow && result < CrossingPush.CreepSpeed && result < savedMax) m_HeldForWaitingPerson = true;
                if (Counting && result < stock && result < savedMax)
                {
                    if (reason == CrossingPush.PushReason.Timer) m_RefusedTimer = true;
                    else m_RefusedStanding = true;
                }
            }
            maxSpeed = savedMax;
            blocker = savedBlocker;
            blockerType = savedType;
            if (result < maxSpeed)
            {
                maxSpeed = result;
                blocker = obj;
                blockerType = BlockerType.Temporary;
            }
        }

        /// <summary>
        /// 0.4.11 (G23, block S2-53, only with m_NoPushPeople): the person <paramref name="person"/> on the pedestrian lane
        /// <paramref name="crossing"/> (position <paramref name="personPos"/>, game offset) is not crossing (Core
        /// CrossingPush.NotCrossing): standing in the waiting area at its end or at a red / amber walk signal. Such a person
        /// never holds the car (the caller skips the game's pedestrian check). Remembers the classification for the guard
        /// counter of the next NoPushPedestrian call.
        /// </summary>
        public bool PersonNotCrossing(Entity crossing, Entity person, float personPos, float crossingLength, ref ComponentLookup<Moving> movingData,
            ref ComponentLookup<LaneSignal> signals, bool unmarkedFloor)
        {
            // Final review F4: the G11 floor (a person already on an unmarked crossing) keeps the game's check: never skipped, not counted.
            if (unmarkedFloor) { m_PersonWaitingNow = false; return false; }
            bool hasMoving = movingData.TryGetComponent(person, out Moving moving);
            bool standing = CrossingPush.Pedestrian(false, hasMoving, hasMoving ? math.lengthsq(moving.m_Velocity) : 0f) == CrossingPush.PushReason.Standing;
            // Final review F1: no "red walk signal anywhere on the crossing" term: a person waiting for a red walk signal stays on the
            // PREVIOUS lane (HumanNavigationSystem 779-796 / 1160-1171; ReferencesSystem 128-130 registers the lane object on it) at its
            // end, i.e. in the waiting zone; a person standing out on a signalled crossing is crossing (never pushed through).
            bool notCrossing = CrossingPush.NotCrossing(standing, CrossingPush.InWaitZone(personPos, crossingLength), false);
            m_PersonWaitingNow = notCrossing;
            if (notCrossing && Counting) m_PeopleWaitingSkipped = true;
            return notCrossing;
        }

        /// <summary>
        /// 0.3.2 (JR-T-004, block S2-11; only called with m_NoPushPeople): the m_Ignore entity for the game's
        /// UpdateMaxSpeed call on object <paramref name="obj"/> of the overlapping lane <paramref name="lane"/>: Entity.Null
        /// when obj is the car's ignored blocker (IgnoreBlocker creep) and a bicycle on a pedestrian lane (a cyclist on a
        /// crossing), else unchanged. S2-11b restores the field after the call.
        /// </summary>
        public Entity CrossingIgnore(Entity ignore, Entity obj, Entity lane, ref ComponentLookup<Game.Vehicles.Bicycle> bicycles,
            ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes)
        {
            if (ignore == Entity.Null || obj != ignore) return ignore;
            if (!CrossingPush.RefuseIgnore(true, true, bicycles.HasComponent(obj), pedestrianLanes.HasComponent(lane))) return ignore;
            if (Counting) m_RefusedCyclist = true;
            return Entity.Null;
        }

        /// <summary>
        /// After the game's priority look-ahead: returns the curve position the game goes on with. Crossing: undone
        /// (0.2.0 committed semantics). 0.2.3, Deciding / Safety: the stock y + v * 2 / len becomes y + v * (2 + arrival
        /// time) / len (only where stock applied its own). threshold = the stock skip limit (otherStart + num3, or
        /// otherEnd - num3 when the other car drives its lane inverted, flag2), for the diagnostics only.
        /// </summary>
        public float AfterProjection(bool inScope, float originalY, float projectedY, bool objectPastStart, bool flag2, float threshold)
        {
            if (!inScope || projectedY == originalY) return projectedY;
            if (StretchState.UndoProjection(m_OvPhase, objectPastStart)) return originalY;
            if (!Projecting) return projectedY;
            float extended = ArrivalProjection.ExtendLookAhead(originalY, projectedY, m_OvDelta, LookTuning.LookAhead(m_Tuning));   // JR-T-040 (A4)
            if (Counting)
            {
                bool stockCounts = flag2 ? projectedY < threshold : projectedY > threshold;
                bool extendedCounts = flag2 ? extended < threshold : extended > threshold;
                if (!stockCounts && extendedCounts) m_ProjectedLaneHit = true;
            }
            return extended;
        }

        /// <summary>
        /// 0.2.4 (JR-STAGE2 block S2-13, owner ruling 14 Nov 2026, setting "Turning across oncoming traffic gives way"):
        /// called right after the stock <c>num6 -= num9</c> for a yield-checked overlap with junction lane
        /// <paramref name="other"/>; returns num6 with the rule's priority delta in place of the stock one when the pair
        /// is a turn across the oncoming flow and that oncoming straight with equal signs (Core/TurnAcross.cs), else
        /// num6 unchanged. num8 = the stock sign / signal override (any override keeps stock), num9 = the delta stock just
        /// subtracted. For the straight car it also marks the overlap so the turner's reservation alone does not hold it
        /// (S2-06, Yield). Every later use of num6 for this overlap (stock look-ahead and reservation tests, S2-10, S2-12
        /// feeding cars, the safety re-check) sees the result. Read-only lookups; nothing shared is written.
        /// </summary>
        public int TurnAcrossPriority(bool inScope, Entity other, int num6, int num8, int num9, bool requestSpace,
            ref ComponentLookup<Game.Net.CarLane> carLanes, ref ComponentLookup<LaneReservation> reservations)
        {
            if (!inScope || !RuleOn || (m_Mode & Stage2Mode.TurnGivesWay) == 0 || num8 != 0) return num6;
            if (!m_OwnTurnRead)
            {
                m_OwnTurnRead = true;
                m_OwnFlags = 0u;
                if (carLanes.TryGetComponent(m_LaneEntity, out Game.Net.CarLane ownCarLane) && m_LaneData.TryGetComponent(m_LaneEntity, out Lane ownLane))
                {
                    m_OwnFlags = (uint)ownCarLane.m_Flags;
                    m_OwnTurnStart = ownLane.m_StartNode;
                    m_OwnTurnEnd = ownLane.m_EndNode;
                }
            }
            if (m_OwnFlags == 0u) return num6;
            if (!carLanes.TryGetComponent(other, out Game.Net.CarLane otherCarLane) || !m_LaneData.TryGetComponent(other, out Lane otherLane)) return num6;
            uint otherFlags = (uint)otherCarLane.m_Flags;
            bool lht = (m_Mode & Stage2Mode.LeftHandTraffic) != 0;
            int delta = TurnAcross.Delta(m_OwnFlags, otherFlags, m_OwnTurnStart.OwnerEquals(otherLane.m_EndNode),
                otherLane.m_StartNode.OwnerEquals(m_OwnTurnEnd), num8, lht);
            if (delta == 0) return num6;
            int result = TurnAcross.ApplyNum6(num6, num9, delta, requestSpace);
            if (Counting && result != num6) m_TurnOverrides++;
            int reservationPriority = reservations.TryGetComponent(other, out LaneReservation reservation) ? reservation.GetPriority() : 0;
            m_OvDiscountReservation = TurnAcross.DiscountReservation(delta, reservationPriority, result);
            return result;
        }

        /// <summary>
        /// 0.2.3 (owner ruling 14 Nov 2026): cars on the lanes feeding the conflicting junction lane <paramref name="other"/>,
        /// as virtual reservations on it, through the unchanged stock reservation test. Every car on a feeding lane counts
        /// (its route is not read: owner choice, the stricter option), but ONLY when it would win the stock priority test
        /// against the deciding car (JR-T-002g, owner ruling 14 Nov 2026): VehicleUtils.GetPriority(car) - num6 &gt; 0,
        /// the same test and the same priority source stock uses for a car on (and a reservation of) the conflicting lane,
        /// and the condition S2-10 projects under (ArrivalProjection.FeedingCarBlocks). num10 / num6 = the stock test's
        /// values for this overlap. Returns the speed limit this adds (already clamped to the speed range), or float.MaxValue.
        ///
        /// Feeding lanes, from stock data only: a node lane starts at PathNode(source edge, lane index, segment) of the
        /// edge lane that ends there (Game.Net.LaneSystem node-lane creation; edge lanes end at PathNode(edge, ...)), so
        /// the source is the connected edge of the lane's owner node whose index the start node carries
        /// (PathNode.OwnerEquals), or the node itself for a lane chained inside the node; its sub-lanes whose
        /// Lane.m_EndNode equals the junction lane's m_StartNode are the feeding lanes (the same test as
        /// Game.Simulation.TrafficLightSystem.CheckNextLane). One level upstream only, as stock reservations.
        ///
        /// 0.2.4 (JR-T-002h, owner rulings 14 Nov 2026, binding): a feeding car its own signal stops is skipped
        /// (Core FeedingSignal): <paramref name="otherSignal"/> is the conflicting junction lane's LaneSignal exactly as
        /// stock CheckOverlappingLanes just read it for this overlap (componentData2, default = None when the lane has
        /// none); that lane is the one the feeding car would enter, so it is the signal facing that car. Red skips,
        /// amber skips when the stock amber test (GetBrakingDistance(car, speed, 0f) &lt;= distance from its front to
        /// the junction lane start) says it stops; emergency vehicles ignore a non-physical signal as in stock.
        /// carLanes / geometries: the iterator's read-only stock lookups (CarLane flags of the junction and feeding
        /// lanes, the feeding car's ObjectGeometryData front offset).
        /// </summary>
        public float FeedingLaneYield(Entity other, float otherLength, float num10, int num6, LaneSignal otherSignal, Entity self,
            ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving,
            ref ComponentLookup<Car> cars, ref ComponentLookup<Controller> controllers, ref ComponentLookup<PrefabRef> prefabRefs,
            ref ComponentLookup<CarData> prefabCars, ref ComponentLookup<Game.Net.CarLane> carLanes,
            ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<LaneReservation> reservations,
            CarData car, float safeTimeStep, Bounds1 speedRange, float currentMax)
        {
            if (!Projecting) return DbgFeed(GwFeed.NotProjecting, float.MaxValue);
            // 0.3.3 (JR-T-005): never for an Unsafe conflicting lane (unsafe U-turn etc.): its feeding cars are not taking it.
            if (carLanes.TryGetComponent(other, out Game.Net.CarLane unsafeTest) && FeedingScan.SkipsConflictingLane((uint)unsafeTest.m_Flags))
            {
                if (Counting) m_FeedUnsafeSkip = true;
                return DbgFeed(GwFeed.UnsafeLane, float.MaxValue);
            }
            // JR-T-002g: no stock car priority can win against num6 (e.g. a main-road car): nothing on a feeding lane counts.
            if (!ArrivalProjection.WinsPriority(ArrivalProjection.MaxCarPriority, num6)) return DbgFeed(GwFeed.CannotWin, float.MaxValue);
            // 0.2.4 cheap scan: only the deciding car (not a follower) or the crossing car's own re-check; not when it is
            // already held as hard (also every car further from W than its braking distance); not when the conflicting
            // lane's own reservation already makes stock hold it the same way (the stock test right after this block).
            float hold = MathUtils.Clamp(VehicleUtils.GetMaxBrakingSpeed(car, m_OvStopWait, safeTimeStep), speedRange);
            if (!(hold < currentMax)) return DbgFeed(GwFeed.NotHarder, float.MaxValue);
            bool reservationBlocks = reservations.TryGetComponent(other, out LaneReservation reservation)
                && ArrivalProjection.ReservationBlocks(reservation.GetOffset(), num10, reservation.GetPriority(), num6);
            bool ahead = m_OvPhase == PointPhase.Deciding && HasCarAhead(ref laneObjects, ref controllers, ref cars, self);
            if (!FeedingScan.ShouldScan(m_OvPhase, ahead, hold, currentMax, reservationBlocks))
            {
                if (Counting && ahead) m_FeedFollowerSkips++;
                return DbgFeed(GwFeed.NoScan, float.MaxValue);
            }
            if (!m_LaneData.TryGetComponent(other, out Lane otherLane) || !m_OwnerData.TryGetComponent(other, out Owner owner)) return DbgFeed(GwFeed.NoSource, float.MaxValue);
            PathNode start = otherLane.m_StartNode;
            if (!m_OwnStartRead)
            {
                m_OwnStartRead = true;
                m_HasOwnStart = m_LaneData.TryGetComponent(m_LaneEntity, out Lane ownLane);
                m_OwnStart = ownLane.m_StartNode;
            }
            // Fed from the car's own approach (a sibling lane): cars there are behind it (stock queueing).
            if (m_HasOwnStart && start.Equals(m_OwnStart)) return DbgFeed(GwFeed.NoSource, float.MaxValue);
            // 0.2.4: a finished scan of the same source in this car-update bounds what any car there could do.
            if (m_FeedMemo.TryGet(start, out int memoPriority, out float memoReach, out float memoSpeed))
            {
                if (FeedingScan.NothingCanCount(memoPriority, memoReach, memoSpeed, num6, m_OvDelta))
                {
                    if (Counting) m_FeedMemoSkips++;
                    return DbgFeed(GwFeed.Memo, float.MaxValue);
                }
            }
            if (m_FeedCarsRead >= FeedingScan.MaxCarsPerUpdate) return DbgFeed(GwFeed.Cap, float.MaxValue);
            Entity source = Entity.Null;
            if (m_ConnectedEdges.TryGetBuffer(owner.m_Owner, out DynamicBuffer<ConnectedEdge> edges))
            {
                for (int i = 0; i < edges.Length; i++)
                {
                    Entity e = edges[i].m_Edge;
                    if (new PathNode(e, 0).OwnerEquals(start)) { source = e; break; }
                }
            }
            if (source == Entity.Null && new PathNode(owner.m_Owner, 0).OwnerEquals(start)) source = owner.m_Owner;
            if (source == Entity.Null || !m_SubLanes.TryGetBuffer(source, out DynamicBuffer<Game.Net.SubLane> subLanes)) return DbgFeed(GwFeed.NoSource, float.MaxValue);
            if (Counting) m_FeedScans++;
            // 0.2.4: the junction lane's signal as the feeding cars see it (stock reads it only on a signalled lane).
            int signal = (int)otherSignal.m_Signal;
            int signalFlags = (int)otherSignal.m_Flags;
            bool junctionSignalled = false, junctionApproach = false;
            if (FeedingSignal.CanSkip(signal) && carLanes.TryGetComponent(other, out Game.Net.CarLane otherCarLane))
            {
                junctionSignalled = (otherCarLane.m_Flags & (Game.Net.CarLaneFlags.LevelCrossing | Game.Net.CarLaneFlags.TrafficLights)) != 0;
                junctionApproach = (otherCarLane.m_Flags & Game.Net.CarLaneFlags.Approach) != 0;
            }
            int maxPriority = -1, lanes = 0;
            float maxReach = float.NegativeInfinity, maxSpeed = 0f;
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity feed = subLanes[i].m_SubLane;
                if (feed == other || feed == m_CurrentLane || feed == m_CurrentLane2) continue;
                if (!m_LaneData.TryGetComponent(feed, out Lane feedLane) || !feedLane.m_EndNode.Equals(start)) continue;
                if (++lanes > FeedingScan.MaxLanesPerScan) { CapHit(); return DbgFeed(GwFeed.Cap, float.MaxValue); }
                if (!laneObjects.TryGetBuffer(feed, out DynamicBuffer<LaneObject> objects) || objects.Length == 0 || !curves.TryGetComponent(feed, out Curve feedCurve)) continue;
                bool applies = false;
                if (junctionSignalled)
                {
                    bool feedApproach = carLanes.TryGetComponent(feed, out Game.Net.CarLane feedCarLane) && (feedCarLane.m_Flags & Game.Net.CarLaneFlags.Approach) != 0;
                    applies = FeedingSignal.Applies(true, junctionApproach, feedApproach);
                }
                for (int j = 0; j < objects.Length; j++)
                {
                    LaneObject o = objects[j];
                    Entity e = o.m_LaneObject;
                    if (e == self) continue;
                    // A trailer (or anything driven by another controller, incl. the car's own trailers): its controller is counted.
                    if (controllers.TryGetComponent(e, out Controller c) && c.m_Controller != Entity.Null && c.m_Controller != e) continue;
                    if (!cars.TryGetComponent(e, out Car otherCar)) continue;
                    float x = o.m_CurvePosition.x;
                    if (o.m_CurvePosition.y < x) continue;   // driving this lane inverted (two-way lane): not towards its end
                    if (!moving.TryGetComponent(e, out Moving m)) continue;
                    float speed = math.dot(m.m_Velocity, math.normalizesafe(MathUtils.Tangent(feedCurve.m_Bezier, x)));
                    if (!(speed > 0f)) continue;
                    if (!prefabRefs.TryGetComponent(e, out PrefabRef pr) || !prefabCars.TryGetComponent(pr.m_Prefab, out CarData otherData)) continue;
                    if (++m_FeedCarsRead > FeedingScan.MaxCarsPerUpdate) { CapHit(); return DbgFeed(GwFeed.Cap, float.MaxValue); }
                    int otherPriority = VehicleUtils.GetPriority(otherCar);
                    float bd = VehicleUtils.GetBrakingDistance(otherData, speed, ReservationTimeStep);
                    float remaining = (1f - x) * feedCurve.m_Length;
                    // Memo bound over every candidate car (before the priority and signal tests, so it stays an upper bound).
                    maxPriority = math.max(maxPriority, otherPriority);
                    maxReach = math.max(maxReach, bd - 0.01f - remaining);
                    maxSpeed = math.max(maxSpeed, speed);
                    // JR-T-002g: only a car that would win the stock priority test against the deciding car counts.
                    if (!ArrivalProjection.WinsPriority(otherPriority, num6)) continue;
                    // 0.2.4: red skips; amber skips when the stock amber test says it stops (emergency: stock ignores a non-physical signal).
                    if (applies && FeedingSignal.Obeys(otherPriority, signalFlags))
                    {
                        float stockSpeed = math.min(math.length(m.m_Velocity), otherData.m_MaxSpeed);
                        float front = geometries.TryGetComponent(pr.m_Prefab, out ObjectGeometryData geometry) ? geometry.m_Bounds.max.z : 0f;
                        float toStop = FeedingSignal.RestOfLane(math.distance(MathUtils.Position(feedCurve.m_Bezier, x), feedCurve.m_Bezier.d), feedCurve.m_Length, x) - front;
                        if (FeedingSignal.Skips(true, signal, signalFlags, otherPriority, VehicleUtils.GetBrakingDistance(otherData, stockSpeed, 0f), toStop)) continue;
                    }
                    float offset = ArrivalProjection.VirtualOffset(remaining, bd, speed, m_OvDelta, otherLength);
                    if (offset < 0f || !ArrivalProjection.FeedingCarBlocks(offset, num10, otherPriority, num6)) continue;
                    // JR-T-045 (ruling 6): a feeding car is always a projection: read only when the driver sees it (Core SightView);
                    // JR-T-049 (F4): within the module's near band (10 m from its front to the conflict) always read
                    if (GiveWaySight.FeedingLanes)
                    {
                        float gwGap = GiveWaySight.FeedingGap(remaining, geometries.TryGetComponent(pr.m_Prefab, out ObjectGeometryData gwGeometry) ? gwGeometry.m_Bounds.max.z : 0f, num10, otherLength);
                        bool gwSees = GiveWaySees(self, e, e, gwGap);
                        DbgFeedVehicle(feed, e, gwSees, gwGap);   // JR-T-091 (debug ring only)
                        if (!gwSees) continue;
                    }
                    if (Counting) m_FeedingLaneHit = true;
                    return DbgFeed(GwFeed.Held, MathUtils.Clamp(Apply(StretchState.ForPrediction(m_OvPhase), float.MaxValue, car, safeTimeStep, speedRange), speedRange));
                }
            }
            m_FeedMemo.Put(start, maxPriority, maxReach, maxSpeed);
            return DbgFeed(GwFeed.NoneFound, float.MaxValue);
        }

        private void CapHit()
        {
            if (Counting) m_FeedCapHits++;
        }

        /// <summary>
        /// 0.2.4: the car is a follower: another car is ahead of it on its own (edge) approach lane, so before its entry
        /// spot W (W lies on the junction lane). Read once per car-update from the lane's LaneObject buffer (same
        /// direction only; trailers belong to their controller). On a node lane the test is not made (no skip).
        /// </summary>
        private bool HasCarAhead(ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Controller> controllers, ref ComponentLookup<Car> cars, Entity self)
        {
            if (m_AheadRead) return m_HasAhead;
            m_AheadRead = true;
            m_HasAhead = false;
            if (m_CurrentLane == Entity.Null || m_NodeLaneData.HasComponent(m_CurrentLane)) return false;
            if (!laneObjects.TryGetBuffer(m_CurrentLane, out DynamicBuffer<LaneObject> objects) || objects.Length < 2) return false;
            float2 own = default;
            bool found = false;
            for (int j = 0; j < objects.Length; j++)
            {
                if (objects[j].m_LaneObject == self) { own = objects[j].m_CurvePosition; found = true; break; }
            }
            if (!found) return false;
            bool forward = own.y >= own.x;
            for (int j = 0; j < objects.Length; j++)
            {
                LaneObject o = objects[j];
                Entity e = o.m_LaneObject;
                if (e == self) continue;
                if (controllers.TryGetComponent(e, out Controller c) && c.m_Controller != Entity.Null && c.m_Controller != e) continue;
                if (!cars.TryGetComponent(e, out Car _)) continue;
                bool sameWay = (o.m_CurvePosition.y >= o.m_CurvePosition.x) == forward;
                if (!sameWay) continue;
                if (forward ? o.m_CurvePosition.x > own.x : o.m_CurvePosition.x < own.x) { m_HasAhead = true; break; }
            }
            return m_HasAhead;
        }

        /// <summary>Distance for the game's vehicle braking (UpdateMaxSpeed) on a conflicting lane.</summary>
        public float VehicleDistance(bool inScope, float stockDistance, bool projected, bool merge)
        {
            if (!inScope) return stockDistance;
            return WholePathRule.Distance(StretchState.ForVehicle(m_OvPhase, projected, merge), stockDistance, m_OvStopWait);
        }

        /// <summary>Counters only: after the game's vehicle braking, note what limited the car.</summary>
        public void AfterVehicle(bool inScope, float maxSpeedBefore, float maxSpeedAfter, bool projected, bool merge, float start)
        {
            if (!inScope || !Counting || !(maxSpeedAfter < maxSpeedBefore)) return;
            if (merge && !projected) return;
            Record(maxSpeedAfter, StretchState.ForVehicle(m_OvPhase, projected, merge), !projected);
        }

        private void Record(float speed, WholePathRule.YieldAction a, bool physical)
        {
            if (a == WholePathRule.YieldAction.StopAtSpot)
            {
                // 0.4.1: a vehicle point after the zebra of its section, decided before that zebra ("Cs after").
                if (m_ZebraActive && !m_OvZebra && m_OvPhase == PointPhase.Deciding
                    && m_ZebraLayout.IsAfterZebra(m_Stretch.Spots.StretchOf(m_OvStart), m_OvStart))
                {
                    Min(ref m_HasZebraCs, ref m_ZebraCsSpeed, speed);
                }
                // 1.5.0 (JR-T-038): a car standing at its whole-junction spot inside a box (the spot past the line).
                if (m_BoxLane && (m_OvPhase == PointPhase.Safety || (m_OvPhase == PointPhase.Deciding
                    && m_Stretch.Spots[m_Stretch.Spots.StretchOf(m_OvStart)] > WholePathRule.SpotEpsilon)))
                {
                    Min(ref m_HasBoxSpotWait, ref m_BoxSpotWaitSpeed, speed);
                }
                if (m_OvPhase == PointPhase.Safety) Min(ref m_HasSafety, ref m_SafetySpeed, speed);
                else if (m_Stretch.Spots.Count > 0 && m_OvStart > m_Stretch.Spots[0] + WholePathRule.SpotEpsilon) Min(ref m_HasLater, ref m_LaterSpeed, speed);
            }
            else if (a == WholePathRule.YieldAction.Stock && m_Inside)
            {
                if (physical) Min(ref m_HasInsideCrossing, ref m_InsideCrossingSpeed, speed);
                else Min(ref m_HasInsideYield, ref m_InsideYieldSpeed, speed);
            }
        }

        private static void Min(ref bool has, ref float value, float speed)
        {
            value = has ? (speed < value ? speed : value) : speed;
            has = true;
        }

        /// <summary>Diagnostics (b1): one conflict point seen from the car standing at W: its distance from W and the projected own arrival time.</summary>
        private void Sample(float u, float delta)
        {
            if (!m_Counters.IsCreated) return;
            float d = m_Stretch.Length * (u - m_Stretch.Spots[0]);
            if (d < 0f) d = 0f;
            Add(m_Counters, Stage2Counters.PointSamples, 1);
            Add(m_Counters, Stage2Counters.PointDistanceSumCm, (long)(d * 100f));
            Add(m_Counters, Stage2Counters.ArrivalSumMs, (long)(delta * 1000f));
            Add(m_Counters, Stage2Counters.DistanceHistogram + PointBuckets.Distance(d), 1);
            Add(m_Counters, Stage2Counters.ArrivalHistogram + PointBuckets.Arrival(delta), 1);
        }

        /// <summary>JR-T-057: the proved-blocked table as Core's atomic words.</summary>
        private unsafe TableWords ProvedWords()
        {
            TableWords w = default;
            w.m_P = (long*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(m_ProvedTable);
            w.m_N = m_ProvedTable.Length;
            return w;
        }

        /// <summary>JR-T-057: the proved-blocked table (a persistent NativeArray&lt;long&gt;) as atomic words (Core ProvedBlocked).</summary>
        private unsafe struct TableWords : IAtomicWords
        {
            public long* m_P;
            public int m_N;

            public int Length => m_N;

            public long Read(int i) => Interlocked.Read(ref m_P[i]);

            public bool CompareExchange(int i, long value, long comparand) => Interlocked.CompareExchange(ref m_P[i], value, comparand) == comparand;

            public void Write(int i, long value) => Interlocked.Exchange(ref m_P[i], value);
        }

        /// <summary>The safety-event table (a persistent NativeArray&lt;long&gt;) as atomic slots.</summary>
        private unsafe struct TableSlots : IAtomicSlots
        {
            public long* m_P;
            public int m_N;

            public int Length => m_N;

            public long Read(int i) => Interlocked.Read(ref m_P[i]);

            public bool CompareExchange(int i, long value, long comparand) => Interlocked.CompareExchange(ref m_P[i], value, comparand) == comparand;
        }

        /// <summary>
        /// Called once per car and step by the navigation job (JR-STAGE2 block S2-22) when counting: adds this car's
        /// events to the shared counters. finalMaxSpeed is the iterator's result, currentSpeed the car's speed;
        /// eventTable / entity / frame: 0.2.3 safety-stop events (a car's transition into a safety stop counted once).
        /// </summary>
        public unsafe void AddCounts(NativeArray<long> counters, NativeArray<long> eventTable, Entity entity, uint frame, float finalMaxSpeed, float currentSpeed)
        {
            if (!Counting || !counters.IsCreated) return;
            if (m_Decision) Add(counters, Stage2Counters.Decisions, 1);
            if (Stage2Counters.IsStandingOn(m_HasLater, m_LaterSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.WaitedForLater, 1);
            if (Stage2Counters.IsStandingOn(m_HasInsideYield, m_InsideYieldSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.StoppedInsideYield, 1);
            if (Stage2Counters.IsStandingOn(m_HasInsideCrossing, m_InsideCrossingSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.StoppedInsideCrossing, 1);
            if (m_ProjectedLaneHit) Add(counters, Stage2Counters.ProjectedLaneHits, 1);
            if (m_FeedingLaneHit) Add(counters, Stage2Counters.FeedingLaneHits, 1);
            if (m_FeedScans != 0) Add(counters, Stage2Counters.FeedingScans, m_FeedScans);
            if (m_FeedFollowerSkips != 0) Add(counters, Stage2Counters.FeedingFollowerSkips, m_FeedFollowerSkips);
            if (m_FeedMemoSkips != 0) Add(counters, Stage2Counters.FeedingMemoSkips, m_FeedMemoSkips);
            if (m_FeedCapHits != 0) Add(counters, Stage2Counters.FeedingCapHits, m_FeedCapHits);
            if (SightBudgetHits != 0) Add(counters, Stage2Counters.SightBudgetHits, SightBudgetHits);   // JR-T-049 (review F1)
            if (m_StopFramesMatched != 0) Add(counters, Stage2Counters.StopFramesMatched, m_StopFramesMatched);   // JR-T-055b (review F1)
            if (m_StopFramesUnmatched != 0) Add(counters, Stage2Counters.StopFramesUnmatched, m_StopFramesUnmatched);
            if (m_TurnOverrides != 0) Add(counters, Stage2Counters.TurnOverrides, m_TurnOverrides);
            if (m_TurnDiscounts != 0) Add(counters, Stage2Counters.TurnReservationDiscounts, m_TurnDiscounts);
            if (m_RefusedTimer || m_RefusedStanding || m_RefusedCyclist)
            {
                Add(counters, Stage2Counters.CrossingRefused, 1);
                if (m_RefusedTimer) Add(counters, Stage2Counters.CrossingRefusedTimer, 1);
                if (m_RefusedStanding) Add(counters, Stage2Counters.CrossingRefusedStanding, 1);
                if (m_RefusedCyclist) Add(counters, Stage2Counters.CrossingRefusedCyclist, 1);
            }
            if (m_FeedUnsafeSkip) Add(counters, Stage2Counters.FeedingUnsafeSkips, 1);
            if (m_CrossingAtCrossing) Add(counters, Stage2Counters.CrossingsAtCrossing, 1);
            if (m_CrossingNoFit) Add(counters, Stage2Counters.CrossingsNoFit, 1);
            if (Stage2Counters.IsStandingOn(m_HasZebraPeople, m_ZebraPeopleSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.ZebraHeldPeople, 1);
            if (Stage2Counters.IsStandingOn(m_HasZebraCs, m_ZebraCsSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.ZebraHeldCs, 1);
            if (Stage2Counters.IsStandingOn(m_HasZebraRoom, m_ZebraRoomSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.ZebraHeldRoom, 1);
            if (m_ZebraMergedSeen && currentSpeed < Stage2Counters.StandingSpeed) Add(counters, Stage2Counters.ZebraMerged, 1);
            if (m_ZebraEarlySeen) Add(counters, Stage2Counters.ZebraEarly, 1);
            if (m_ZebraFurtherSeen) Add(counters, Stage2Counters.ZebraFurther, 1);
            if (m_ZebraUnsortedSeen) Add(counters, Stage2Counters.ZebraScanUnsorted, 1);
            if (Stage2Counters.IsStandingOn(m_HasBoxRoom, m_BoxRoomSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.BoxHeldRoom, 1);
            if (Stage2Counters.IsStandingOn(m_HasBoxSpotWait, m_BoxSpotWaitSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.BoxSpotWaits, 1);
            if (Stage2Counters.IsStandingOn(m_HasBoxSpotRoom, m_BoxSpotRoomSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.BoxSpotRoomWaits, 1);
            if (Stage2Counters.IsStandingOn(m_HasEntranceMain, m_EntranceMainSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.EntranceHeldMain, 1);
            if (Stage2Counters.IsStandingOn(m_HasEntranceLeaving, m_EntranceLeavingSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.EntranceHeldLeaving, 1);
            if (Stage2Counters.IsStandingOn(m_HasEntranceEntering, m_EntranceEnteringSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.EntranceHeldEntering, 1);   // JR-T-014c (G9)
            // 0.4.4: vehicles leaving buildings give way. 0.4.6: counted once per vehicle episode (consecutive updates of one vehicle
            // are one event, per kind; 0.4.4 / 0.4.5 added one per car-step, so a single waiting truck made dozens).
            if (Stage2Counters.IsStandingOn(m_HasExitHold, m_ExitHoldSpeed, finalMaxSpeed, currentSpeed) && ExitEvent(eventTable, entity, frame, 1))
            {
                Add(counters, Stage2Counters.ExitHeld, 1);
                if (m_ExitAcross) Add(counters, Stage2Counters.ExitHeldAcross, 1);
                if (m_ExitSpawn) Add(counters, Stage2Counters.ExitHeldSpawn, 1);
            }
            if (Stage2Counters.IsStandingOn(m_HasExitBox, m_ExitBoxSpeed, finalMaxSpeed, currentSpeed) && ExitEvent(eventTable, entity, frame, 2)) Add(counters, Stage2Counters.ExitSpawnBoxHeld, 1);
            if (m_ExitGo && ExitEvent(eventTable, entity, frame, 3)) Add(counters, Stage2Counters.ExitGo, 1);
            // 0.4.8 (G7): every exit hold now stands before the sidewalk (drive: S2-29 spot; lot: the sidewalk line; spawn point /
            // gate / parking: inside the building or the space; building road: before the junction); one per vehicle episode.
            bool exitStanding = Stage2Counters.IsStandingOn(m_HasDriveHold, m_DriveHoldSpeed, finalMaxSpeed, currentSpeed)
                || Stage2Counters.IsStandingOn(m_HasExitHold, m_ExitHoldSpeed, finalMaxSpeed, currentSpeed)
                || Stage2Counters.IsStandingOn(m_HasExitBox, m_ExitBoxSpeed, finalMaxSpeed, currentSpeed);
            if (exitStanding && ExitEvent(eventTable, entity, frame, ExitGiveWay.SidewalkHoldKind))
            {
                Add(counters, Stage2Counters.ExitHeldBeforeSidewalk, 1);
            }
            if (exitStanding && m_DriveRoomHold && ExitEvent(eventTable, entity, frame, ExitGiveWay.RoomHoldKind)) Add(counters, Stage2Counters.ExitHeldRoom, 1);
            if (m_ExitEmergency && ExitEvent(eventTable, entity, frame, 4)) Add(counters, Stage2Counters.ExitEmergencyPass, 1);
            if (m_ExitCapHit) Add(counters, Stage2Counters.ExitCapHits, 1);
            if (m_ExitEntrantIgnored) Add(counters, Stage2Counters.ExitEntrantIgnored, 1);   // 0.4.9 (G15)
            // 0.4.11 (G21): turning into a building gives way (car-steps; the event table's EntryGapHeldKind is the driving record)
            if (m_EntryJudged) Add(counters, Stage2Counters.EntryJudged, 1);
            if (m_EntryJudgedUnboxed) Add(counters, Stage2Counters.EntryJudgedUnboxed, 1);
            if (m_EntryJudgedOther) Add(counters, Stage2Counters.EntryJudgedOther, 1);
            if (m_EntryWholePathSkipped) Add(counters, Stage2Counters.EntryBoxedWayWholePathSkipped, 1);
            if (m_EntryKeptClear) Add(counters, Stage2Counters.EntryKeptClear, 1);
            if (m_PeopleBesideCreep) Add(counters, Stage2Counters.PeopleBesideCrossingCreep, 1);   // 0.4.11 (G23)
            if (m_PeopleWaitingSkipped) Add(counters, Stage2Counters.PeopleWaitingNotCrossing, 1);
            if (m_StockRoomSkipped) Add(counters, m_StockSkipBoxed ? Stage2Counters.StockRoomHoldSkippedBoxed : Stage2Counters.StockRoomHoldSkipped, 1);   // 0.4.11 (G25), 0.4.12 (G29 boxed)
            if (m_HeldForWaitingPerson && currentSpeed < Stage2Counters.StandingSpeed) Add(counters, Stage2Counters.HeldForWaitingPerson, 1);
            if (m_AccessStanding) Add(counters, Stage2Counters.AccessPeopleStanding, 1);   // JR-T-033 (B1)
            if (m_AccessHeld && currentSpeed < Stage2Counters.StandingSpeed) Add(counters, Stage2Counters.AccessCarsHeld, 1);
            if (m_RedQueueIgnored) Add(counters, Stage2Counters.RedQueueNotPresent, 1);   // 0.4.11 (G23)
            // 0.4.11 (G22): entries under the same-exit-lane exception (one per vehicle episode), standing in a box under it (car-steps)
            if (m_BoxSameExitEntry && ExitEvent(eventTable, entity, frame, ExitGiveWay.SameExitEntryKind))
            {
                Add(counters, Stage2Counters.BoxSameExitEntries, 1);
                if (m_SameExitZebraTail) Add(counters, Stage2Counters.BoxSameExitZebraTail, 1);   // 0.4.12 owner decision revised
            }
            if (m_BoxSameExitStanding && currentSpeed < Stage2Counters.StandingSpeed) Add(counters, Stage2Counters.BoxSameExitStanding, 1);
            if (m_EntryCommitted) Add(counters, Stage2Counters.EntryCommitted, 1);
            if (Stage2Counters.IsStandingOn(m_HasEntryGap, m_EntryGapSpeed, finalMaxSpeed, currentSpeed))
            {
                Add(counters, Stage2Counters.EntryGapHeld, 1);
                if (m_EntryGapUnboxed) Add(counters, Stage2Counters.EntryGapHeldUnboxed, 1);
            }
            if (m_EntryEntrantIgnored) Add(counters, Stage2Counters.EntryEntrantIgnored, 1);
            if (Stage2Counters.IsBinding(m_HasBoxFreeNow, m_BoxFreeNowSpeed, finalMaxSpeed)) Add(counters, Stage2Counters.BoxHeldFreeNow, 1);   // 0.4.10 (G19)
            if (m_LookPastAdmitted) Add(counters, Stage2Counters.BoxLookPastAdmitted, 1);   // JR-T-022 (probe)
            if (m_BoxZebraWait && currentSpeed < Stage2Counters.StandingSpeed) Add(counters, Stage2Counters.BoxExitZebraWait, 1);   // JR-T-024
            if (Stage2Counters.IsStandingOn(m_HasBoxZebraLine, m_BoxZebraLineSpeed, finalMaxSpeed, currentSpeed)) Add(counters, Stage2Counters.BoxExitZebraLine, 1);
            // 0.4.10 probes; 1.5.0 (JR-T-038): a car standing at its whole-junction spot in the box (waiting for a live conflict,
            // for exit room at that spot, or for people on a zebra of its path) is the owner rule, not a violation: excluded
            // (was: the UK right-turn spot only)
            bool turnSpot = Stage2Counters.IsStandingOn(m_HasBoxSpotWait, m_BoxSpotWaitSpeed, finalMaxSpeed, currentSpeed)
                || Stage2Counters.IsStandingOn(m_HasBoxSpotRoom, m_BoxSpotRoomSpeed, finalMaxSpeed, currentSpeed)
                || (m_BoxLane && Stage2Counters.IsStandingOn(m_HasZebraPeople, m_ZebraPeopleSpeed, finalMaxSpeed, currentSpeed));
            if (m_BoxNose && !turnSpot && currentSpeed < Stage2Counters.StandingSpeed)
            {
                Add(counters, Stage2Counters.BoxNosePast, 1);   // owner nose rule: must be 0
                // 0.4.12 (G29): one NOTABLE trace line per nose episode naming the car, the box and what holds it
                // (review F3: only with the exit trace on; "waits for" = the vehicle's binding hold's blocker this update, if any)
                if (m_TraceOn && ExitEvent(eventTable, entity, frame, ExitGiveWay.BoxNoseKind))
                    TraceWrite(m_TraceRing, entity, m_LastBlocker, ExitTrace.Pack(ExitTrace.Event.BoxNose, ExitPaths.Path.Drive, ExitPaths.LaneKind.DriveLane, ExitGiveWay.Decision.Go,
                        0, true), frame, m_NoseOwner, math.float2(m_NoseFront, 0f));
            }
            if (m_BoxNoseLight && !turnSpot && currentSpeed < Stage2Counters.StandingSpeed) Add(counters, Stage2Counters.BoxNoseAtLight, 1);   // 0.4.12 (G29): game's amber rule, apart
            // JR-T-063 / JR-T-063f: box anticipation, one count per episode (an ease's first update; a carry-on once per approach)
            if (m_HasBoxEase) Add(counters, Stage2Counters.BoxEases, 1);
            if (m_HasBoxEaseCarryOn) Add(counters, Stage2Counters.BoxEaseCarryOns, 1);
            if (m_HasBoxEaseMemoryFull) Add(counters, Stage2Counters.BoxEaseMemoryFull, 1);   // JR-T-063f (review 3): table probe range full
            if (m_BoxStoodInside && !turnSpot && currentSpeed < Stage2Counters.StandingSpeed) Add(counters, Stage2Counters.BoxStoodInside, 1);
            // 0.4.7: the cap hits by kind (lane cap: go; vehicle cap: wait).
            if (m_ExitLaneCap) Add(counters, Stage2Counters.ExitCapLanes, 1);
            if (m_ExitVehicleCap) Add(counters, Stage2Counters.ExitCapVehicles, 1);
            if (Stage2Counters.IsBinding(m_HasSafety, m_SafetySpeed, finalMaxSpeed))
            {
                Add(counters, Stage2Counters.SafetyStops, 1);
                bool isNew = true;
                if (eventTable.IsCreated)
                {
                    TableSlots slots = default;
                    slots.m_P = (long*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(eventTable);
                    slots.m_N = eventTable.Length;
                    isNew = SafetyStopEvents.Record(ref slots, entity.Index, frame);
                }
                if (isNew) Add(counters, Stage2Counters.SafetyStopEvents, 1);
            }
        }

        /// <summary>
        /// 0.4.6: true when this update starts a new event of the given kind (1 wait, 2 box wait, 3 go, 4 emergency, 5 hand-over) for
        /// the vehicle, false when it continues one (the shared event table, keys in a per-kind range: Core ExitGiveWay.EventKey).
        /// Without a table every update counts (as before).
        /// </summary>
        private static unsafe bool ExitEvent(NativeArray<long> eventTable, Entity entity, uint frame, int kind)
        {
            if (!eventTable.IsCreated) return true;
            TableSlots slots = default;
            slots.m_P = (long*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(eventTable);
            slots.m_N = eventTable.Length;
            return SafetyStopEvents.Record(ref slots, ExitGiveWay.EventKey(entity.Index, kind), frame);
        }

        private static unsafe void Add(NativeArray<long> counters, int index, long value)
        {
            long* p = (long*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(counters);
            Interlocked.Add(ref p[index], value);
        }
    }
}
