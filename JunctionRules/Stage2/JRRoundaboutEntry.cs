using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Vehicles;
using JunctionRules.Core;
using Unity.Entities;
using Unity.Mathematics;

namespace JunctionRules.Stage2
{
    /// <summary>
    /// JR-T-087 (1.13.0, owner fix request 30 Nov 2026: "JR-T-087 adds the entry hold on roundabout entries"), job side of
    /// Core/RoundaboutEntry.cs. Block S2-64 of the iterator asks <see cref="RbEntryHold"/> for every car lane it reads; only a
    /// roundabout ENTRY node lane (Roundabout flag, no Approach, start node on the incoming edge, not the roundabout node) is
    /// judged, at its waiting spot (the first ring merge / crossing still ahead, the ring having priority) and only before
    /// the car commits (it can still stop there):
    /// (B) ring cars approaching the merge are judged with the whole-junction gap (ConflictBusy, an entrant's scan) and
    /// (A) the ring piece(s) just past the merge must have room for the car's whole length (HasRoomPast, the jr_box_room
    /// room test in credit mode, at most MaxRoomLanes path lanes: never a look round the ring).
    /// Block S2-65 then skips the stock ease-off for the lane JR judged this step (JR's gap judgement replaces it); past
    /// the spot the stock committed skip stands. Ring and exit lanes, on-duty emergency vehicles and cars released by the
    /// 60 s safety clock are untouched. Option C (ring priority change) is NOT part of this rule.
    /// </summary>
    public partial struct JRWholeJunction
    {
        /// <summary>S2-65: JR judged this lane at its roundabout entry spot this step (the stock ease-off is replaced).</summary>
        public bool RbEntryJudged(Entity lane) => m_RbEntryRule && lane != Entity.Null && m_RbJudgedLane == lane;

        /// <summary>
        /// S2-64: the roundabout entry hold (max speed) for <paramref name="lane"/>, float.MaxValue = no hold. Same inputs as
        /// <see cref="ExitDrivewayHold"/> (the iterator's lane read).
        /// </summary>
        public float RbEntryHold(Entity lane, DynamicBuffer<LaneOverlap> overlaps, float curveX, float length, float origDistance, float margin, bool inverse,
            int priority, CarData car, float currentSpeed, float timeStep, float safeTimeStep, Bounds1 speedRange, float currentMax, float speedLimit, Entity self,
            ref ComponentLookup<Game.Net.CarLane> carLanes, ref ComponentLookup<LaneCondition> laneConditions, ref ComponentLookup<LaneSignal> signals,
            ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving, ref ComponentLookup<Car> cars,
            ref ComponentLookup<Controller> controllers, ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<CarData> prefabCars,
            ref ComponentLookup<ObjectGeometryData> geometries, ref BufferLookup<LaneOverlap> overlapData, ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes)
        {
            BeginHoldBlocker();
            m_RbJudgedLane = Entity.Null;
            if (!m_RbEntryRule || !m_ExitLookups || !m_HasProvedTable) return float.MaxValue;
            if (!carLanes.TryGetComponent(lane, out Game.Net.CarLane own)) return float.MaxValue;
            bool roundabout = (own.m_Flags & Game.Net.CarLaneFlags.Roundabout) != 0;
            bool approach = (own.m_Flags & Game.Net.CarLaneFlags.Approach) != 0;
            if (!roundabout || approach) return float.MaxValue;   // cheap reject: every non-roundabout lane leaves here
            bool nodeLane = m_NodeLaneData.HasComponent(lane);
            if (!nodeLane || !m_OwnerData.TryGetComponent(lane, out Owner owner) || !m_LaneData.TryGetComponent(lane, out Lane laneData)) return float.MaxValue;
            bool startsOnNode = laneData.m_StartNode.OwnerEquals(new Game.Pathfind.PathNode(owner.m_Owner, 0));
            if (!RoundaboutEntry.IsEntryLane(roundabout, approach, nodeLane, startsOnNode)) return float.MaxValue;   // ring / exit pieces: untouched
            if (ExitGiveWay.IsEmergency(priority)) return float.MaxValue;   // on-duty emergency vehicles are exempt
            float start = StretchGeometry.ToDriving(curveX, inverse);
            // The waiting spot: the first ring conflict still ahead (a road car lane with priority over this one).
            float spot = 2f;
            for (int i = 0; i < overlaps.Length; i++)
            {
                LaneOverlap o = overlaps[i];
                if (!RingConflict(o, inverse, start, ref carLanes, out float s, out _)) continue;
                if (s < spot) spot = s;
            }
            if (spot > 1f) return float.MaxValue;
            float wait = origDistance + length * (spot - start);
            float braking = VehicleUtils.GetBrakingDistance(car, currentSpeed, timeStep);
            // Past the spot (or unable to stop before it): committed, the stock committed skip stands.
            if (!ExitGiveWay.CanHold(wait + ExitGiveWay.SpotSlack, margin, braking)) return float.MaxValue;
            float hold = MathUtils.Clamp(VehicleUtils.GetMaxBrakingSpeed(car, wait > 0f ? wait : 0f, safeTimeStep), speedRange);
            // Far back and held harder by something else: not judged yet (the stock ease-off still applies to it).
            if (!ExitGiveWay.MustJudge(hold, currentMax, wait)) return float.MaxValue;
            float drive;
            {
                Game.Net.CarLane limited = own;
                limited.m_SpeedLimit = speedLimit;
                drive = VehicleUtils.GetMaxDriveSpeed(car, limited);
                if (laneConditions.TryGetComponent(lane, out LaneCondition condition)) VehicleUtils.ModifyDriveSpeed(ref drive, condition);
            }
            ExitReads reads = default;
            reads.m_Self = self;
            reads.m_OwnLane = lane;
            reads.m_CarLanes = carLanes;
            reads.m_Signals = signals;
            reads.m_LaneObjects = laneObjects;
            reads.m_Curves = curves;
            reads.m_Moving = moving;
            reads.m_Cars = cars;
            reads.m_Controllers = controllers;
            reads.m_PrefabRefs = prefabRefs;
            reads.m_PrefabCars = prefabCars;
            reads.m_Geometries = geometries;
            ExitBudget budget = default;
            GameMotion motion = default;
            motion.m_Car = car;
            float ownLength = m_VehicleLength > 0f ? m_VehicleLength : 4f;
            // (B) the give-way: ring cars approaching each ring conflict within the car's own time to it (merge: to reach it;
            // crossed ring lane: to clear it with the whole car). An entrant's scan (G21): only the nearest standing car counts.
            bool busy = false;
            int judged = 0;
            bool savedEntryScan = m_EntryScan;
            m_EntryScan = true;
            for (int i = 0; i < overlaps.Length && !busy && !budget.m_CapHit; i++)
            {
                LaneOverlap o = overlaps[i];
                if (!RingConflict(o, inverse, start, ref carLanes, out float s, out float e)) continue;
                if (++judged > ExitGiveWay.MaxConflictLanes) break;
                if (!curves.TryGetComponent(o.m_Other, out Curve otherCurve)) continue;
                float a = o.m_OtherStart * WholePathRule.ByteToOffset, b = o.m_OtherEnd * WholePathRule.ByteToOffset;
                float oS = math.min(a, b) * otherCurve.m_Length, oE = math.max(a, b) * otherCurve.m_Length;
                float toConflict = origDistance + margin + length * (s - start);
                bool merge = inverse
                    ? (o.m_Flags & (OverlapFlags.MergeStart | OverlapFlags.MergeMiddleStart)) != 0
                    : (o.m_Flags & (OverlapFlags.MergeEnd | OverlapFlags.MergeMiddleEnd)) != 0;
                float dist = merge ? toConflict : ExitGiveWay.ClearMetres(toConflict, length * (e - s), ownLength);
                float delta = ArrivalTime.Compute(ref motion, dist, currentSpeed, drive, 0f, timeStep);
                busy = ConflictBusy(o.m_Other, otherCurve, oS, oE, delta, ref reads, ref budget);
            }
            m_EntryScan = savedEntryScan;
            if (Counting && budget.m_CapHit) m_ExitCapHit = true;
            NoteBudget(budget);
            // (A) the room: the ring piece(s) just past the merge (the car's path after this lane, at most MaxRoomLanes) hold
            // its whole length. Credit mode, no look-past: never a look round the ring.
            bool room = busy || (m_HasPath && HasRoomPast(lane, 1f, inverse, length, -1f, Entity.Null, self, safeTimeStep, ref carLanes, ref laneObjects, ref curves,
                ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, ref overlapData, ref pedestrianLanes, joinRoom: true));
            // No path handed in: the room cannot be judged; the give-way alone decides (never a hold on an unknown).
            if (!busy && !m_HasPath) room = true;
            RoundaboutEntry.Decision d = RoundaboutEntry.Decide(busy, room);
            // The safety release: 60 s of continuous waiting at this entry -> stock behaviour until the record ages out.
            TableWords w = ProvedWords();
            if (RoundaboutEntry.Clock(ref w, self.Index, self.Version, RoundaboutEntry.Key(lane.Index, owner.m_Owner.Index), m_EventFrame, d != RoundaboutEntry.Decision.Go))
                return float.MaxValue;
            m_RbJudgedLane = lane;
            if (d == RoundaboutEntry.Decision.Go) return float.MaxValue;
            if (d == RoundaboutEntry.Decision.WaitGap) WhyNote(WhyRule.JrRbEntryGiveway, wait, float.NaN);
            else WhyNoteRoom(WhyRule.JrRbEntryRoom, wait);
            return hold;
        }

        /// <summary>A ring conflict of a roundabout entry lane: a road car lane overlap (the game's Road flag) with priority over this lane, not yet passed.</summary>
        private static bool RingConflict(LaneOverlap o, bool inverse, float start, ref ComponentLookup<Game.Net.CarLane> carLanes, out float s, out float e)
        {
            s = e = 0f;
            if (o.m_PriorityDelta <= 0 || (o.m_Flags & OverlapFlags.Road) == 0) return false;
            return ExitConflict(o, inverse, start, ref carLanes, out s, out e);
        }
    }
}
