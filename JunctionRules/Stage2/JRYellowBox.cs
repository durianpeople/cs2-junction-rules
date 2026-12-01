using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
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
    /// 0.4.2 (JR-T-010), job side of "Cars obey yellow boxes" (Core/BoxDriving.cs). Fields live in JRWholeJunction.cs (one
    /// declaration holds every field, so the struct layout stays defined). Read-only lookups handed in by the copy's
    /// navigation job (S2-26 SetBoxes); nothing shared is written except the debug counters (AddCounts).
    /// </summary>
    public partial struct JRWholeJunction
    {
        /// <summary>
        /// 0.4.2 (block S2-26, only with m_BoxRule): the read-only box lookups. Junction boxes are YellowBoxJunction on the
        /// node (the Owner of its node lanes; 0.4.3: also where a building's own access road meets a public road, and
        /// 0.4.0-0.4.2 boxes migrated there). 0.4.3: exit boxes come as bands in 'boxEdges' (one per boxed car exit: road
        /// edge + curve position, resolved on the main thread), handed in by reference: the iterator keeps a pointer to the
        /// navigation job's single copy (0.4.3 review F1: no ~1 KB copy per car). No building is read (no
        /// one-box-per-building assumption; the 0.4.2 entrance / building / ConnectedBuilding lookups are gone).
        /// </summary>
        public unsafe void SetBoxes(ComponentLookup<JunctionRules.Boxes.YellowBoxJunction> junctions, ComponentLookup<Game.Net.EdgeLane> edgeLanes, ref JRBoxEdges boxEdges,
            ComponentLookup<LaneSignal> signals, ComponentLookup<Game.Creatures.Creature> creatures, Entity carBlocker)
        {
            m_BoxCreatures = creatures;   // JR-T-024b (O2): the game's people test for the exit zebra
            m_CarBlocker = carBlocker;    // JR-T-024b (O3, counting only): what the car waited for last step
            m_BoxJunctionData = junctions;
            m_EdgeLaneData = edgeLanes;
            m_BoxSignalData = signals;   // 0.4.10 (sweep): a red / amber light inside a box's room window = no room
            m_BoxEdges = (JRBoxEdges*)UnsafeUtility.AddressOf(ref boxEdges);
            m_BoxLookups = true;
        }

        /// <summary>
        /// JR-T-030 (review F1, S2-26): the job's read-only road and edge lookups, so the look-past's no-stop zones count a
        /// node's ROAD arms (RoadArms) instead of every connected edge (footpaths, tracks).
        /// </summary>
        public void SetRoadArms(ComponentLookup<Game.Net.Road> roads, ComponentLookup<Game.Net.Edge> edges)
        {
            m_ArmRoadData = roads;
            m_ArmEdgeData = edges;
            m_ArmLookups = true;
        }

        /// <summary>The lane is a node lane of a boxed junction (setting on, junction boxes exist).</summary>
        private bool IsBoxedJunctionLane(Entity lane) =>
            m_BoxRule && m_BoxJunctions && m_BoxLookups && m_NodeLaneData.HasComponent(lane)
            && m_OwnerData.TryGetComponent(lane, out Owner owner) && m_BoxJunctionData.HasComponent(owner.m_Owner);

        /// <summary>
        /// 0.4.4 (JR-T-011): the boxed junction node the car's path enters right after 'lane' (the next path lane is a node
        /// lane of a node with YellowBoxJunction); Entity.Null when none or no path.
        /// </summary>
        private Entity NextBoxedJunction(Entity lane)
        {
            if (!m_BoxJunctions || !m_HasPath) return Entity.Null;
            int next = -1;
            for (int i = 0; i < m_Path.Length; i++)
            {
                if (m_Path[i].m_Lane == lane) { next = i + 1; break; }
            }
            if (next < 0 && (lane == m_CurrentLane || lane == m_CurrentLane2)) next = 0;
            if (next < 0 || next >= m_Path.Length) return Entity.Null;
            Entity nl = m_Path[next].m_Lane;
            if (m_NodeLaneData.HasComponent(nl) && m_OwnerData.TryGetComponent(nl, out Owner o) && m_BoxJunctionData.HasComponent(o.m_Owner)) return o.m_Owner;
            return Entity.Null;
        }

        private bool OnNode(Entity lane, Entity node) =>
            lane != Entity.Null && m_NodeLaneData.HasComponent(lane) && m_OwnerData.TryGetComponent(lane, out Owner o) && o.m_Owner == node;

        /// <summary>
        /// 0.4.2 (blocks S2-28 / S2-28b, top of both CheckCurrentLane overloads, only with m_BoxRule): the hold for the lane
        /// being iterated (m_Lane, its curve length, m_CurveOffset in game offsets, the game's distance from the car's front
        /// to the point at m_CurveOffset.x before its stop margin). Returns the speed limit (clamped) or float.MaxValue.
        /// Junction box: the lane is a node lane of a boxed node, the entry is the lane start (the stop line). Exit band
        /// (0.4.3): the lane is an edge lane of a road with boxed car exits; every exit on it is its own band. The hold is the game's own stop at the entry,
        /// GetMaxBrakingSpeed(car, distance, safe time step), as the zebra hold.
        /// </summary>
        public unsafe float BoxHold(Entity lane, float laneLength, float2 curveOffset, float distance, float margin, bool inverse, CarData car, float currentSpeed,
            float timeStep, float safeTimeStep, Bounds1 speedRange, float currentMax, Entity self, ref ComponentLookup<Game.Net.CarLane> carLanes,
            ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving, ref ComponentLookup<Controller> controllers,
            ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<CarData> prefabCars,
            ref BufferLookup<LaneOverlap> overlapData, ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes)
        {
            BeginHoldBlocker();   // 0.4.9 (G17)
            m_ZebraGoLane = Entity.Null;   // JR-T-024: set again below for this lane only
            // 0.4.11 (G21 box rule): BoxHold runs at the top of every lane's CheckCurrentLane, before that lane's BeginLane (S2-04):
            // keep the curve lookup for BeginLane's "is this way in boxed" test (WayInBoxed).
            m_BoxCurves = curves;
            m_HasBoxCurves = true;
            m_BoxPedestrians = pedestrianLanes;   // 0.4.12 (G29): for SkipStockRoomHold's G22 test (S2-54)
            m_HasBoxPedestrians = true;
            float start = StretchGeometry.ToDriving(curveOffset.x, inverse);
            float end = StretchGeometry.ToDriving(curveOffset.y, inverse);
            if (!m_EaseProbing)
            {
                // JR-T-063: the last lane the iteration reached and the game distance to the end of its span (S2-60 reads on from there)
                m_EaseSeenLane = lane;
                m_EaseSeenEnd = distance + laneLength * (end - start);
            }
            if (!m_BoxLookups || !carLanes.HasComponent(lane)) return float.MaxValue;
            // The game's num5 formula: stop distance to driving coordinate u = (distance - margin) + length * (u - start).
            float wait0 = distance - margin;
            if (m_NodeLaneData.HasComponent(lane))
            {
                if (!m_BoxJunctions || !m_OwnerData.TryGetComponent(lane, out Owner owner) || !m_BoxJunctionData.HasComponent(owner.m_Owner)) return float.MaxValue;
                bool inBox = m_FirstLane || OnNode(m_CurrentLane, owner.m_Owner) || OnNode(m_CurrentLane2, owner.m_Owner);
                float wait = wait0 - laneLength * start;
                if (Counting && currentSpeed < Stage2Counters.StandingSpeed)
                {
                    // 0.4.10 probes (not counted at the right-turn spot, AddCounts): standing on the box's lanes, and a nose in the
                    // box (front bumper past the stop line, rear still before it). 0.4.11 (G22): a car standing in the box under
                    // the same-exit-lane exception is counted apart (allowed by the owner rule).
                    // JR-T-024 (look-past setting only): waiting at this lane's exit zebra while people are on it is the owner's
                    // short wait: counted apart, neither as standing inside the box nor as a nose
                    bool zebraWait = inBox && m_BoxLookPast && StandingAtExitZebra(lane, laneLength, inverse, wait0, margin, start, ref overlapData,
                        ref pedestrianLanes, ref laneObjects, ref moving, ref curves);
                    if (zebraWait) m_BoxZebraWait = true;
                    bool sameExitChecked = false, sameExitOk = false;
                    if (inBox && !zebraWait)
                    {
                        sameExitChecked = true;
                        sameExitOk = SameExitAdmits(lane, owner.m_Owner, laneLength, inverse, start, self, ref carLanes, ref laneObjects, ref curves, ref controllers, ref prefabRefs, ref geometries, ref overlapData, ref pedestrianLanes, ref moving);
                        if (sameExitOk) m_BoxSameExitStanding = true;
                        else m_BoxStoodInside = true;
                    }
                    float fl = BoxDriving.FrontToLine(wait, margin);
                    // Review 3 F3: a car admitted by the G22 exception is counted apart, never as a nose in the box.
                    if (BoxDriving.NoseIn(fl, m_VehicleLength) && !m_BoxSameExitStanding && !zebraWait
                        && !(sameExitChecked ? sameExitOk : SameExitAdmits(lane, owner.m_Owner, laneLength, inverse, start, self, ref carLanes, ref laneObjects, ref curves, ref controllers, ref prefabRefs, ref geometries, ref overlapData, ref pedestrianLanes, ref moving)))
                    {
                        m_BoxStoodInside = true;
                        // 0.4.12 (G29): stopped past the line by the lane's own red / amber light (the game's amber rule) is counted
                        // apart; every other nose is a violation (must be 0) and gets one trace line naming it
                        if (m_BoxSignalData.TryGetComponent(lane, out LaneSignal noseSig) && BoxDriving.LightStopsInWindow((int)noseSig.m_Signal)) m_BoxNoseLight = true;
                        else
                        {
                            m_BoxNose = true;
                            m_NoseOwner = owner.m_Owner;
                            m_NoseFront = -fl;
                        }
                    }
                }
                BoxDriving.Approach a = BoxDriving.Classify(inBox, wait, margin, VehicleUtils.GetBrakingDistance(car, currentSpeed, timeStep));
                if (a != BoxDriving.Approach.Check) return float.MaxValue;
                float hold = MathUtils.Clamp(VehicleUtils.GetMaxBrakingSpeed(car, wait, safeTimeStep), speedRange);
                // JR-T-063 (owner 27 Nov 2026, rule 2): the comfortable-stop cap at the line; the room test runs once either limit bites
                float ease = BoxEaseCap(wait, margin, safeTimeStep, speedRange);
                bool holdOn = hold < currentMax;
                // JR-T-063f (review 2): an ease-only test the car cannot act on (too close / too fast to ease) is not run
                if (!BoxEase.RunsTest(holdOn, ease < currentMax, BoxEase.CanEase(currentSpeed, wait, margin, safeTimeStep))) return float.MaxValue;
                // 0.4.10 (G19): room free NOW past the box (no credit for a moving queue). 1.5.0 (JR-T-038): no turner exception for
                // vehicles standing ahead on its path in the box (the 0.4.10 Highway Code 174 chain went with the turn spot).
                // JR-T-063: an ease-only test (the 1.7.0 hold not yet biting) never touches the JR-T-057 memory (proved: holdOn).
                Entity keepJ = m_LastBlocker;
                bool room = HasRoomPast(lane, 1f, inverse, laneLength, 0f, owner.m_Owner, self, safeTimeStep, ref carLanes, ref laneObjects, ref curves,
                    ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref overlapData, ref pedestrianLanes, freeNow: true,
                    frontToStart: wait0 + margin + laneLength * (1f - start), proved: holdOn, couldStop: true, easeDistance: wait, easeSpeed: currentSpeed);   // JR-T-022 sight: front bumper to the box's far end; JR-T-057 box entry
                bool roomToday = !BoxDriving.Holds(a, room);
                if (roomToday && !m_BoxEaseShort)
                {
                    // JR-T-024 (look-past setting only): the box lets the car in; people on its exit zebra may still hold it at the line
                    if (!holdOn) return float.MaxValue;
                    return m_BoxLookPast ? ExitZebraHold(lane, laneLength, inverse, hold, margin, owner.m_Owner, wait0 + margin + laneLength * (1f - start),
                        self, safeTimeStep, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars,
                        ref overlapData, ref pedestrianLanes) : float.MaxValue;
                }
                // 0.4.11 (G22, owner): a car from the lowest-priority approach may enter although its exit lane is full when the
                // spot where it would wait (whole body) crosses only paths into that same exit lane (Core/SameExitException.cs).
                // JR-T-063: it admits an easing car too (kept: the same test; counted only where 1.7.0 found no room)
                if (SameExitAdmits(lane, owner.m_Owner, laneLength, inverse, start, self, ref carLanes, ref laneObjects, ref curves, ref controllers, ref prefabRefs, ref geometries, ref overlapData, ref pedestrianLanes, ref moving))
                {
                    if (roomToday) { m_LastBlocker = keepJ; return float.MaxValue; }
                    m_BoxSameExitEntry = true;
                    if (m_LastAdmitZebra) m_SameExitZebraTail = true;   // 0.4.12 owner decision revised (counter)
                    return float.MaxValue;
                }
                // JR-T-063 (rule 2): not enough room (could-stop short, or no room) -> ease off when it still can, else carry on
                float eased = BoxEaseApply(roomToday, ease, currentMax, currentSpeed, wait, margin, safeTimeStep, self, WhyRule.JrBoxRoom, wait);
                if (roomToday)
                {
                    if (!(eased < float.MaxValue)) { m_LastBlocker = keepJ; return holdOn && m_BoxLookPast ? ExitZebraHold(lane, laneLength, inverse, hold, margin, owner.m_Owner,
                        wait0 + margin + laneLength * (1f - start), self, safeTimeStep, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs,
                        ref geometries, ref prefabCars, ref overlapData, ref pedestrianLanes) : float.MaxValue; }
                    if (holdOn && m_BoxLookPast)
                    {
                        // people on its exit zebra hold it at the line (the lower limit binds, its own why)
                        Entity easeLeader = m_LastBlocker;
                        float zh = ExitZebraHold(lane, laneLength, inverse, hold, margin, owner.m_Owner, wait0 + margin + laneLength * (1f - start),
                            self, safeTimeStep, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars,
                            ref overlapData, ref pedestrianLanes);
                        if (zh < eased) return zh;
                        m_LastBlocker = easeLeader;
                        WhyNote(WhyRule.JrBoxEased, wait, BoxEase.PackCredit(m_BoxEaseCredit, m_BoxEaseTravel));   // JR-T-071
                    }
                    return eased;
                }
                if (!holdOn)
                {
                    // no room by today's prediction (a visible reason) before the 1.7.0 hold bites: ease off now (it would stop at the line anyway)
                    if (!(eased < float.MaxValue)) { m_LastBlocker = keepJ; return float.MaxValue; }
                    if (Counting) Min(ref m_HasBoxRoom, ref m_BoxRoomSpeed, eased);
                    return eased;
                }
                if (eased < hold) hold = eased;   // no room: the gentler, earlier of the two (the same stop line)
                // review R1; JR-T-063f (review 4, kept): the petition gets the binding limit, so an easing car held by the light past
                // the box asks for green from further back (it is held by that light from there; R1: ask when the box hold binds)
                NoteLightPetition(hold);
                WhyNoteRoom(WhyRule.JrBoxRoom, wait);   // JR-T-025
                if (Counting)
                {
                    Min(ref m_HasBoxRoom, ref m_BoxRoomSpeed, hold);
                    if (m_FreeNowHeld) Min(ref m_HasBoxFreeNow, ref m_BoxFreeNowSpeed, hold);
                }
                return hold;
            }
            // 0.4.3: the boxed CAR EXITS on this road (JRBoxEdges: edge key + curve position per exit, resolved on the main
            // thread from the saved exit keys); one binary search finds the edge's first band. Buildings are not read here.
            if (!m_BoxEntrances || !m_EdgeLaneData.HasComponent(lane) || !m_OwnerData.TryGetComponent(lane, out Owner edgeOwner))
                return float.MaxValue;
            if (!LaneBands(lane, edgeOwner.m_Owner, laneLength, inverse, carLanes[lane].m_CarriagewayGroup, ref curves, out FixedList128Bytes<float2> merged)) return float.MaxValue;
            float braking = -1f;
            float result = float.MaxValue;
            for (int m = 0; m < merged.Length; m++)
            {
                float b0 = merged[m].x, b1 = merged[m].y;
                // 0.4.10 probe: a standing car with any part of its body inside this box (front past the line, rear not yet past the far edge)
                if (Counting && currentSpeed < Stage2Counters.StandingSpeed && G28Standing(self))
                {
                    // review F4 (G28): an exiter that entered this box under the same-exit-lane exception (episode still running)
                    // waits there by the owner's rule: counted as same-exit standing, not as a box violation
                    m_BoxSameExitStanding = true;
                    m_BoxSameExitEntry = true;   // keeps the episode running (one entry counted)
                }
                else if (Counting && currentSpeed < Stage2Counters.StandingSpeed)
                {
                    float f0 = BoxDriving.FrontToLine(wait0 + laneLength * (b0 - start), margin);
                    if (BoxDriving.BodyInside(f0, f0 + (b1 - b0) * laneLength, m_VehicleLength)) m_BoxStoodInside = true;
                    if (BoxDriving.NoseIn(f0, m_VehicleLength))   // review 3 F1: the nose counter measures standing cars, not holds
                    {
                        m_BoxNose = true;
                        m_NoseOwner = edgeOwner.m_Owner;   // 0.4.12 (G29 trace): the road edge of the exit / entrance box
                        m_NoseFront = -f0;
                    }
                }
                BoxDriving.EntranceRole role = BoxDriving.Role(start, end, b0, b1, out float entry);
                if (role == BoxDriving.EntranceRole.Entering)
                {
                    // JR-T-014c (G9): turning INTO the building inside this band: held before the band while its way in is full.
                    Entity keepEnter = m_LastBlocker;   // review 2 (G17): only the binding hold names its blocker
                    float enterHold = EnteringHold(lane, edgeOwner.m_Owner, start, b0, laneLength, wait0, margin, car, currentSpeed, timeStep, safeTimeStep, speedRange,
                        currentMax < result ? currentMax : result, self, ref braking, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs,
                        ref geometries, ref prefabCars);
                    if (enterHold < result) { result = enterHold; WhyNote(WhyRule.JrBoxEntering, float.NaN, m_WhyRoomShort); }   // JR-T-025
                    else m_LastBlocker = keepEnter;
                    continue;
                }
                if (role != BoxDriving.EntranceRole.Main && role != BoxDriving.EntranceRole.Leaving) continue;
                bool inBand = m_FirstLane && start >= b0 - WholePathRule.SpotEpsilon;
                float wait = wait0 + laneLength * (entry - start);
                if (braking < 0f) braking = VehicleUtils.GetBrakingDistance(car, currentSpeed, timeStep);
                BoxDriving.Approach a = BoxDriving.Classify(inBand, wait, margin, braking);
                if (a != BoxDriving.Approach.Check) continue;
                float hold = MathUtils.Clamp(VehicleUtils.GetMaxBrakingSpeed(car, wait, safeTimeStep), speedRange);
                // JR-T-063 (rule 2): the comfortable-stop cap at the band line; the room test runs once either limit bites
                float easeB = BoxEaseCap(wait, margin, safeTimeStep, speedRange);
                float limitB = currentMax < result ? currentMax : result;
                bool holdOnB = hold < limitB;
                if (!BoxEase.RunsTest(holdOnB, easeB < limitB, BoxEase.CanEase(currentSpeed, wait, margin, safeTimeStep))) continue;   // JR-T-063f (review 2)
                // 0.4.4: a band reaching the lane end where the path enters a boxed junction is one box with it (the paint
                // bridges that gap): room is then needed past the junction box (its lanes count as inside the box).
                Entity joined = (1f - b1) * laneLength <= ExitBands.JunctionJoinMetres ? NextBoxedJunction(lane) : Entity.Null;
                // 0.4.9 (G15b, review 1): vehicles standing across the lane from a driveway count only for traffic driving THROUGH the
                // band (Main); a vehicle leaving the drive (Leaving) never waits for one (it could be the entrant that waits for it).
                Entity keepBand = m_LastBlocker;
                m_SideHeld = false;
                // 0.4.10 (G19): room free NOW past the band, for through traffic and for a vehicle leaving into it alike.
                bool room = HasRoomPast(lane, b1, inverse, laneLength, entry, joined, self, safeTimeStep, ref carLanes, ref laneObjects, ref curves,
                    ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref overlapData, ref pedestrianLanes, role == BoxDriving.EntranceRole.Main,
                    freeNow: true, frontToStart: wait0 + margin + laneLength * (b1 - start), proved: holdOnB, couldStop: true, easeDistance: wait, easeSpeed: currentSpeed);   // JR-T-022 sight: front bumper to the band end; JR-T-057 box entry
                bool roomTodayB = !BoxDriving.Holds(a, room);
                if (roomTodayB && !m_BoxEaseShort) { m_LastBlocker = keepBand; continue; }
                // 0.4.12 (G28): a vehicle leaving a drive into this band under the same-exit-lane exception (S2-29 G28Check this
                // update: near-side merge, footprint over only this lane's own traffic) waits in the box at the back of the queue.
                if (role == BoxDriving.EntranceRole.Leaving && lane != Entity.Null && (m_G28JoinLane == lane || m_G28Latched == lane))
                {
                    // review F4: counted where the exit judgement lets it go (S2-29), not here (it may still be held for a gap there)
                    m_LastBlocker = keepBand;
                    continue;
                }
                // JR-T-063 (rule 2): not enough room (could-stop short, or no room) -> ease off when it still can, else carry on
                WhyRule roomRule = role == BoxDriving.EntranceRole.Leaving ? WhyRule.JrExitBoxRoom : WhyRule.JrBoxRoom;
                float easedB = BoxEaseApply(roomTodayB, easeB, limitB, currentSpeed, wait, margin, safeTimeStep, self, roomRule, wait);
                if (roomTodayB || !holdOnB)
                {
                    if (!(easedB < float.MaxValue)) { m_LastBlocker = keepBand; continue; }
                    result = easedB;
                    continue;
                }
                if (easedB < hold) hold = easedB;   // no room: the gentler, earlier of the two (the same band line)
                result = hold;
                NoteLightPetition(hold);   // review R1
                WhyNoteRoom(roomRule, wait);   // JR-T-025
                if (Counting && m_FreeNowHeld) Min(ref m_HasBoxFreeNow, ref m_BoxFreeNowSpeed, hold);
                // 0.4.9 (G15b, final review): held only because a vehicle turning into (or out of) a driveway stands across the
                // lane: it waits for that building like an entrant, so an exit within 10 m does not wait for it (no
                // through car -> entrant -> yard -> exit -> through car loop). On the exit's conflict it still blocks.
                if (m_SideHeld) NoteEnteringHeld(self);
                if (Counting)
                {
                    if (role == BoxDriving.EntranceRole.Leaving) Min(ref m_HasEntranceLeaving, ref m_EntranceLeavingSpeed, hold);
                    else Min(ref m_HasEntranceMain, ref m_EntranceMainSpeed, hold);
                }
            }
            return result;
        }

        /// <summary>
        /// The boxed exit / entrance bands on one road lane (driving coordinates), shared by BoxHold (S2-28) and the exit
        /// rule's ExitBandBlocks (JRExitGiveWay.cs). 0.4.4 (JR-T-011): only the bands of this lane's carriageway (a divided
        /// road: the exit's side of the median, CarLane.m_CarriagewayGroup low byte = NetCompositionLane.m_Carriageway,
        /// LaneSystem.cs 4153), and bands that overlap or touch on this lane are ONE band. 0.4.9 (G14 / G15): bands closer
        /// than this vehicle's whole length + room margin are one band for its hold (UK yellow box: no part of it may stop
        /// in a box), at least the 2 m the paint merges (Core ExitBands.HoldTouchMetres).
        /// 0.4.10 (JR-T-016, G18 / G19): each band is the PAINTED window (joint windows included) projected onto this lane's
        /// own curve (Core/LaneWindow.cs), not the edge curve position mapped through EdgeLane.m_EdgeDelta plus the box
        /// length: lanes are built on the edge's cut geometry (mouth to mouth), so that mapping put the bands metres off the
        /// paint (12-13 m at Alderbrook Street's 843726 exit). Bands come sorted by t on the edge and each window lies
        /// around its t, so neighbours in this order are neighbours on the lane. False = no band on this lane.
        /// </summary>
        private unsafe bool LaneBands(Entity lane, Entity edge, float laneLength, bool inverse, int carriageway, ref ComponentLookup<Curve> curves,
            out FixedList128Bytes<float2> merged)
        {
            merged = default;
            JRBoxEdges* bands = m_BoxEdges;
            int first = bands->First(edge);
            if (first < 0 || !(laneLength > 0f) || !curves.TryGetComponent(lane, out Curve curve)) return false;
            long edgeKey = bands->Key(first);
            Bezier4x3 bz = curve.m_Bezier;
            float touch = ExitBands.HoldTouchMetres(m_VehicleLength, m_RoomMargin) / laneLength;
            for (int i = first; i < bands->Count && bands->Key(i) == edgeKey; i++)
            {
                if (!MedianSplit.InMask(bands->Mask(i), carriageway) || !bands->HasWindow(i)) continue;
                if (!LaneWindow.OnLane(bz.a.x, bz.a.z, bz.b.x, bz.b.z, bz.c.x, bz.c.z, bz.d.x, bz.d.z, laneLength, inverse,
                    bands->m_X0[i], bands->m_Z0[i], bands->m_X1[i], bands->m_Z1[i], out float b0, out float b1)) continue;
                int last = merged.Length - 1;
                if (last >= 0 && ExitBands.Touch(merged[last].x, merged[last].y, b0, b1, touch))
                {
                    merged[last] = math.float2(math.min(merged[last].x, b0), math.max(merged[last].y, b1));
                    continue;
                }
                if (merged.Length >= merged.Capacity) break;
                merged.Add(math.float2(b0, b1));
            }
            return merged.Length > 0;
        }

        /// <summary>
        /// JR-T-014c (G9, owner 17 Nov 2026): a vehicle whose path leaves the road lane inside an exit / entrance band into a
        /// building (BoxDriving.EntranceRole.Entering; 0.4.2-0.4.7 exempt) does not enter the band unless there is room for its
        /// whole length (trailers included, m_VehicleLength) plus the room margin on its way in: the path lanes after this
        /// road lane (the drive's connection lane, the drive / building lanes; up to MaxRoomLanes), read by the same RoomScan as
        /// boxes and zebras (moving vehicles credit their braking distance, standing ones do not; the unknown rest and a path
        /// that ends inside the building count as free). A lane change inside the band is not an entry (BoxDriving
        /// .EnteringApplies). 0.4.8-0.4.10: a car turning across oncoming traffic that had room entered and waited for the
        /// oncoming gap inside the box at the game's own give-way of its connection lane. 0.4.11 (G21, owner): it waits BEFORE
        /// the box in its own lane until the traffic its turn crosses leaves a gap (JRExitGiveWay.EntryRoadHold, same road
        /// lane, same step, after this hook); this hook keeps the room test. Returns the speed limit or float.MaxValue.
        /// </summary>
        private float EnteringHold(Entity lane, Entity road, float start, float b0, float laneLength, float wait0, float margin, CarData car, float currentSpeed,
            float timeStep, float safeTimeStep, Bounds1 speedRange, float currentMax, Entity self, ref float braking, ref ComponentLookup<Game.Net.CarLane> carLanes,
            ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving, ref ComponentLookup<Controller> controllers,
            ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<CarData> prefabCars)
        {
            int next = NextPathIndex(lane);
            bool hasNext = next >= 0 && next < m_Path.Length;
            // A lane change stays on an EDGE lane of the same road. The drive's way in starts on an edge CONNECTION lane, which
            // the game also owns by the road edge but builds as a NodeLane, not an EdgeLane (LaneSystem.cs 645-653 owner = the
            // edge; CreateCarEdgeConnections adds NodeLane): so only an EdgeLane of this road counts as staying on it.
            Entity nextLane = hasNext ? m_Path[next].m_Lane : Entity.Null;
            bool sameRoad = hasNext && m_EdgeLaneData.HasComponent(nextLane) && m_OwnerData.TryGetComponent(nextLane, out Owner nextOwner) && nextOwner.m_Owner == road;
            if (!BoxDriving.EnteringApplies(hasNext, sameRoad)) return float.MaxValue;
            float entry = BoxDriving.EnteringEntry(start, b0);
            bool inBand = m_FirstLane && start >= b0 - WholePathRule.SpotEpsilon;
            float wait = wait0 + laneLength * (entry - start);
            if (braking < 0f) braking = VehicleUtils.GetBrakingDistance(car, currentSpeed, timeStep);
            BoxDriving.Approach a = BoxDriving.Classify(inBand, wait, margin, braking);
            if (a != BoxDriving.Approach.Check)
            {
                // Always-on entrance log (owner rule 0.4.8): in the box (or too close to stop): carries on; the room read
                // here is for the log only (did it go in without room, does it stand in the box).
                Entity keepLog = m_LastBlocker;
                bool roomNow = HasRoomInto(next, self, safeTimeStep, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars);
                m_LastBlocker = keepLog;   // review 2: a log-only read names nobody
                EntranceWrite(self, road, EntranceLog.Pack(EntranceLog.Event.InBox, roomNow, currentSpeed, b0));
                return float.MaxValue;
            }
            float hold = MathUtils.Clamp(VehicleUtils.GetMaxBrakingSpeed(car, wait, safeTimeStep), speedRange);
            if (!(hold < currentMax))
            {
                // 0.4.9 review F1 (G15): a STANDING entrant held harder by something else (in practice the entrant ahead of it in
                // the same queue for the full building) would also be held by this rule: record it too, so an exit within 10 m
                // does not wait for the second van of the queue either. Read only while it stands (one room read per update).
                Entity keepF1 = m_LastBlocker;
                if (currentSpeed < ExitGiveWay.EnteringStandSpeed
                    && !HasRoomInto(next, self, safeTimeStep, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars))
                    NoteEnteringHeld(self);
                m_LastBlocker = keepF1;   // review 2: not this hook's binding hold
                return float.MaxValue;
            }
            bool room = HasRoomInto(next, self, safeTimeStep, ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars);
            bool holds = BoxDriving.EnteringHolds(a, room);
            EntranceWrite(self, road, EntranceLog.Pack(holds ? EntranceLog.Event.Held : EntranceLog.Event.Go, room, currentSpeed, b0));
            if (!holds) return float.MaxValue;
            // 0.4.9 (G15): exits nearby do not wait for a vehicle that waits for room INTO a building (JRExitGiveWay.EnteringHeld).
            NoteEnteringHeld(self);
            if (Counting) Min(ref m_HasEntranceEntering, ref m_EntranceEnteringSpeed, hold);
            return hold;
        }

        /// <summary>
        /// JR-T-014c (G9): one always-on entrance log record (Core/EntranceLog.cs layout) into the fixed ring the job's band
        /// set carries (JRBoxEdges.m_EntranceLog): an atomic sequence number, four plain stores, the stamp last. Nothing else.
        /// </summary>
        private unsafe void EntranceWrite(Entity self, Entity road, long facts)
        {
            JRBoxEdges* bands = m_BoxEdges;
            if (bands == null || !bands->m_EntranceLog.IsCreated || bands->m_EntranceLog.Length < EntranceLog.RingLength) return;
            long* p = (long*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(bands->m_EntranceLog);
            long seq = System.Threading.Interlocked.Increment(ref p[0]);
            int b = EntranceLog.SlotBase(seq);
            System.Threading.Interlocked.Exchange(ref p[b], 0L);
            p[b + 1] = EntranceLog.PackEntity(self.Index, self.Version);
            p[b + 2] = EntranceLog.PackEntity(road.Index, road.Version);
            p[b + 3] = facts;
            p[b + 4] = bands->m_Frame;
            System.Threading.Interlocked.Exchange(ref p[b], seq);
        }

        /// <summary>JR-T-014c: index in the car's navigation lanes of the lane after 'lane' (-1 = no path / not on it).</summary>
        private int NextPathIndex(Entity lane)
        {
            if (!m_HasPath) return -1;
            for (int i = 0; i < m_Path.Length; i++) if (m_Path[i].m_Lane == lane) return i + 1;
            return lane == m_CurrentLane || lane == m_CurrentLane2 ? 0 : -1;
        }

        /// <summary>
        /// JR-T-013b (G3, block S2-37 in CheckOverlappingLanes after BeginLane / BeginZebras, only with m_BoxRule); 1.5.0
        /// (JR-T-038) for every lane of a boxed junction. BoxHold tests the exit room at the stop line; past the line the car
        /// drives as at any junction up to just before its first live conflict (its whole-junction spot) and waits there.
        /// Its exit can fill meanwhile, so while that spot is its next spot (inside the box, still ahead) and it can stop
        /// before it, the box room test runs again: no room = it stays at the spot, clear of the conflicting lane, instead of
        /// crossing and stopping across it (the owner's G3, before only at the UK right-turn spot). The G22 same-exit
        /// exception admits it as at the line. The room scan reads only its own path (rest of this lane from its front,
        /// then its exit lanes), never the conflicting lanes: no new wait on other traffic. Returns the speed limit
        /// (clamped) or float.MaxValue.
        /// </summary>
        public float BoxSpotRoomHold(Entity lane, float length, bool inverse, CarData car, float safeTimeStep, Bounds1 speedRange, float currentMax, Entity self,
            ref ComponentLookup<Game.Net.CarLane> carLanes, ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves,
            ref ComponentLookup<Moving> moving, ref ComponentLookup<Controller> controllers, ref ComponentLookup<PrefabRef> prefabRefs,
            ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<CarData> prefabCars,
            ref BufferLookup<LaneOverlap> overlapData, ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes)
        {
            BeginHoldBlocker();   // 0.4.9 (G17)
            if (!RuleOn || !m_BoxLane || !m_LaneActive || m_LaneEntity != lane || !m_BoxLookups) return float.MaxValue;
            int next = m_Stretch.Next;
            bool ahead = next < m_Stretch.Spots.Count;
            float spot = ahead ? m_Stretch.Spots[next] : 2f;
            // the line test ran this step (BoxHold): the car is before the line and can stop there
            bool lineChecked = !m_Stretch.FrontPast(0f) && m_Stretch.CanStopBefore(0f);
            if (!BoxDriving.SpotRoomCheck(true, spot, ahead, lineChecked, ahead && m_Stretch.CanStopBefore(spot))) return float.MaxValue;
            float spotWait = m_Stretch.Wait(spot);
            float hold = MathUtils.Clamp(VehicleUtils.GetMaxBrakingSpeed(car, spotWait, safeTimeStep), speedRange);
            // JR-T-063 (rule 2, every box room test incl. this re-check): the comfortable-stop cap at the spot
            float ease = BoxEaseCap(spotWait, m_Stretch.Margin, safeTimeStep, speedRange);
            bool holdOn = hold < currentMax;
            if (!BoxEase.RunsTest(holdOn, ease < currentMax, BoxEase.CanEase(m_Speed, spotWait, m_Stretch.Margin, safeTimeStep))) return float.MaxValue;   // JR-T-063f (review 2)
            if (!m_OwnerData.TryGetComponent(lane, out Owner owner)) return float.MaxValue;
            // 0.4.10 (G19): room free NOW past the box, as at the line. JR-T-088 step 3c: couldStop true = CarryOn.Decide
            // (RoomScan.CarryOnDecides) replaces the brake-light prediction here too, as at the entry (BoxHold node / band).
            Entity keepS = m_LastBlocker;
            bool room = HasRoomPast(lane, 1f, inverse, length, math.max(0f, m_Stretch.CurveX), owner.m_Owner, self, safeTimeStep, ref carLanes, ref laneObjects, ref curves,
                ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref overlapData, ref pedestrianLanes, freeNow: true,
                frontToStart: m_Stretch.Wait(1f) + m_Stretch.Margin, couldStop: true, easeDistance: spotWait, easeSpeed: m_Speed);   // JR-T-022 sight: front bumper to the box lane's end
            if (room && !m_BoxEaseShort) return float.MaxValue;
            // 0.4.11 (G22): the same-exit-lane exception also at the spot in the box (a car that entered under it is not stopped
            // there, on a footprint the exception did not check; it still gives way by the gap rule).
            if (SameExitAdmits(lane, owner.m_Owner, length, inverse, math.max(0f, m_Stretch.CurveX), self, ref carLanes, ref laneObjects, ref curves, ref controllers, ref prefabRefs, ref geometries, ref overlapData, ref pedestrianLanes, ref moving))
            {
                if (room) { m_LastBlocker = keepS; return float.MaxValue; }   // JR-T-063: an easing car admitted, counted only without 1.7.0 room
                m_BoxSameExitEntry = true;
                if (m_LastAdmitZebra) m_SameExitZebraTail = true;   // 0.4.12 owner decision revised (counter)
                return float.MaxValue;
            }
            // JR-T-063 (rule 2): not enough room -> ease off when it still can, else carry on
            float eased = BoxEaseApply(room, ease, currentMax, m_Speed, spotWait, m_Stretch.Margin, safeTimeStep, self, WhyRule.JrBoxSpotRoom, spotWait);
            if (room || !holdOn)
            {
                if (!(eased < float.MaxValue)) { m_LastBlocker = keepS; return float.MaxValue; }
                return eased;
            }
            if (eased < hold) hold = eased;   // no room: the gentler, earlier of the two (the same spot)
            NoteLightPetition(hold);   // review R1
            WhyNoteRoom(WhyRule.JrBoxSpotRoom, spotWait);   // JR-T-025; 1.5.0 JR-T-038
            if (Counting)
            {
                Min(ref m_HasBoxSpotRoom, ref m_BoxSpotRoomSpeed, hold);
                if (m_FreeNowHeld) Min(ref m_HasBoxFreeNow, ref m_BoxFreeNowSpeed, hold);
            }
            return hold;
        }
            // ---- JR-T-063 (1.8.0, owner 27 Nov 2026, yellow boxes only): box anticipation, ease off ----

        /// <summary>JR-T-063: S2-60 is reading on past the iterated lanes (BoxHold then keeps the iteration's last lane).</summary>
        private bool m_EaseProbing;
        /// <summary>JR-T-063: the iteration's last lane through BoxHold and the game distance (front, before the stop margin) to the end of its span.</summary>
        private Entity m_EaseSeenLane;
        private float m_EaseSeenEnd;
        /// <summary>JR-T-063 (S2-60): the binding look-ahead ease's blocker and why (BoxHold resets them per lane).</summary>
        public Entity EaseAheadBlocker;
        public WhyRule EaseAheadRule;
        public float EaseAheadDistance, EaseAheadExtra;
        /// <summary>JR-T-063: most path lanes S2-60 reads on past the iteration (as the look-past's MaxLookLanes; the look-ahead is ~98 m at 80 km/h).</summary>
        public const int MaxEaseLanes = MaxLookLanes;

        /// <summary>
        /// JR-T-063 (rule 2): the comfortable-stop cap (Core BoxEase.Cap, clamped) for a stop <paramref name="wait"/> m ahead;
        /// float.MaxValue when the rule is off (it rides on the look-past setting: its reasons are the look-past's StopPoint reads)
        /// or the line is already behind the front.
        /// </summary>
        private float BoxEaseCap(float wait, float margin, float safeTimeStep, Bounds1 speedRange)
        {
            if (!m_BoxLookPast || !(wait + margin > 0f)) return float.MaxValue;
            return MathUtils.Clamp(BoxEase.Cap(wait, safeTimeStep), speedRange);
        }

        /// <summary>
        /// JR-T-063 (rules 2 + 3), after a box room test with couldStop (no G22 admission): the room is short (no room by today's
        /// prediction, or the could-stop room: <see cref="m_BoxEaseShort"/>) -> the car eases off (returns the cap
        /// <paramref name="ease"/>, remembers it for the hysteresis, names the leader and the why) when it can still stop at the line
        /// at the comfortable rate (Core BoxEase.CanEase), else it carries on as 1.7.0 (float.MaxValue, counted). Room by both
        /// rules, or the cap not below <paramref name="currentMax"/>: float.MaxValue.
        /// </summary>
        private float BoxEaseApply(bool roomToday, float ease, float currentMax, float currentSpeed, float wait, float margin, float safeTimeStep, Entity self,
            WhyRule roomRule, float distance)
        {
            if (roomToday && !m_BoxEaseShort) return float.MaxValue;
            if (!(ease < currentMax)) return float.MaxValue;
            if (!BoxEase.CanEase(currentSpeed, wait, margin, safeTimeStep))
            {
                // could-stop short, too close / too fast: carries on (never a hard stop); JR-T-063f: counted once per approach
                if (Counting && roomToday && CarryOnNote(self)) m_HasBoxEaseCarryOn = true;
                return float.MaxValue;
            }
            if (roomToday)
            {
                m_LastBlocker = m_BoxEaseLeader;
                WhyNote(WhyRule.JrBoxEased, distance, BoxEase.PackCredit(m_BoxEaseCredit, m_BoxEaseTravel));   // JR-T-071: credit + travel in one extra
            }
            else WhyNoteRoom(roomRule, distance);
            if (m_BoxEaseKey != 0L && m_HasProvedTable)
            {
                // JR-T-063f (review 3): the hysteresis record lives MemoryFrames for every reader (never crowds JR-T-057 records);
                // a full probe range only loses the lift margin (CanEase needs no memory), counted
                TableWords ew = ProvedWords();
                if (!ProvedBlocked.PutFor(ref ew, self.Index, self.Version, m_BoxEaseKey, m_BoxEaseLeader.Index, m_BoxEaseLeader.Version, m_EventFrame, BoxEase.MemoryFrames)
                    && Counting) m_HasBoxEaseMemoryFull = true;
            }
            if (Counting && !m_BoxEaseRemembered) m_HasBoxEase = true;   // JR-T-063f: one count per ease (its first update)
            return ease;
        }

        /// <summary>
        /// JR-T-063f: a carry-on (could-stop short, cannot ease) is counted once per approach to a box: true the first time,
        /// then false while the note lives (<see cref="BoxEase.CarryOnFrames"/>, refreshed by each carry-on update). No table:
        /// every update counts.
        /// </summary>
        private bool CarryOnNote(Entity self)
        {
            if (m_BoxEaseKey == 0L || !m_HasProvedTable) return true;
            long key = BoxEase.CarryOnKey(m_BoxEaseKey);
            TableWords ew = ProvedWords();
            bool seen = ProvedBlocked.Find(ref ew, self.Index, self.Version, key, m_EventFrame, ProvedBlocked.ExpiryFrames, out _, out _);
            if (!ProvedBlocked.PutFor(ref ew, self.Index, self.Version, key, 0, 0, m_EventFrame, BoxEase.CarryOnFrames)) m_HasBoxEaseMemoryFull = true;
            return !seen;
        }

        /// <summary>
        /// JR-T-063 (block S2-60, after the lane iteration): the game's look-ahead ends about 20 m past the car's own braking
        /// distance (stock braking 15 m/s^2: ~34 m at 50 km/h), too short to ease at the comfortable rate from road speed. This
        /// reads on along the navigation lanes past the last lane the iteration reached, up to <see cref="BoxEase.LookAhead"/>
        /// (typical safe time step 0.567 s: 50 km/h 44 m, 60 km/h 60 m, 80 km/h 98 m) and at most <see cref="MaxEaseLanes"/> lanes, and runs the same box test
        /// (BoxHold) on each: the ease, or the 1.7.0 hold if it already bites. Box lanes only cost a room test (one scan per box
        /// lane, bounded like every box test); other lanes cost a lookup. Returns the lowest limit (float.MaxValue = none) with
        /// its blocker and why in EaseAhead*.
        /// </summary>
        public float BoxEaseAhead(CarData car, float currentSpeed, float timeStep, float safeTimeStep, Bounds1 speedRange, float currentMax, float margin, Entity self,
            ref ComponentLookup<Game.Net.CarLane> carLanes, ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving,
            ref ComponentLookup<Controller> controllers, ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries,
            ref ComponentLookup<CarData> prefabCars, ref BufferLookup<LaneOverlap> overlapData, ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes)
        {
            EaseAheadBlocker = Entity.Null;
            EaseAheadRule = WhyRule.JrBoxEased;
            EaseAheadDistance = float.NaN; EaseAheadExtra = float.NaN;
            if (!m_BoxLookPast || !m_BoxLookups || !m_HasPath || m_EaseSeenLane == Entity.Null) return float.MaxValue;
            float reach = BoxEase.LookAhead(currentSpeed, safeTimeStep);
            float dist = m_EaseSeenEnd;
            if (!(dist - margin < reach)) return float.MaxValue;
            int start = -1;
            for (int i = 0; i < m_Path.Length; i++)
            {
                if (m_Path[i].m_Lane == m_EaseSeenLane) { start = i + 1; break; }
            }
            if (start < 0 && (m_EaseSeenLane == m_CurrentLane || m_EaseSeenLane == m_CurrentLane2)) start = 0;
            if (start < 0 || start >= m_Path.Length) return float.MaxValue;
            bool keepFirst = m_FirstLane;
            m_FirstLane = false;   // every lane read here lies ahead of the car's own lane
            m_EaseProbing = true;
            // JR-T-063f (review 4): the probes are not the iteration's hooks: the why state they write is put back afterwards
            Entity keepBlocker = m_LastBlocker;
            byte keepNote = m_WhyNote, keepRefusal = m_WhyRefusal;
            float keepDist = m_WhyNoteDist, keepExtra = m_WhyNoteExtra, keepShort = m_WhyRoomShort;
            int keepHidV = m_WhyHidV, keepHidB = m_WhyHidB;
            long keepOcc = m_WhyOcc;
            float result = float.MaxValue;
            for (int i = start, cap = 0; i < m_Path.Length && cap < MaxEaseLanes && dist - margin < reach; i++, cap++)
            {
                CarNavigationLane nav = m_Path[i];
                if (!carLanes.HasComponent(nav.m_Lane) || !curves.TryGetComponent(nav.m_Lane, out Curve c)) break;
                bool inv = nav.m_CurvePosition.y < nav.m_CurvePosition.x;
                float lim = currentMax < result ? currentMax : result;
                float h = BoxHold(nav.m_Lane, c.m_Length, nav.m_CurvePosition, dist, margin, inv, car, currentSpeed, timeStep, safeTimeStep, speedRange, lim, self,
                    ref carLanes, ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref overlapData, ref pedestrianLanes);
                if (h < result)
                {
                    result = h;
                    EaseAheadBlocker = m_LastBlocker;
                    EaseAheadRule = WhyRuleOr(WhyRule.JrBoxEased);
                    EaseAheadDistance = WhyDistance; EaseAheadExtra = WhyExtra;
                }
                dist += math.abs(nav.m_CurvePosition.y - nav.m_CurvePosition.x) * c.m_Length;
            }
            m_EaseProbing = false;
            m_FirstLane = keepFirst;
            m_WhyNote = keepNote; m_WhyRefusal = keepRefusal; m_WhyNoteDist = keepDist; m_WhyNoteExtra = keepExtra; m_WhyRoomShort = keepShort;
            m_WhyHidV = keepHidV; m_WhyHidB = keepHidB; m_WhyOcc = keepOcc;
            m_LastBlocker = result < float.MaxValue ? EaseAheadBlocker : keepBlocker;
            return result;
        }
    }
}
