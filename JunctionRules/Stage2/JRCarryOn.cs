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
    /// JR-T-088 step 3 (owner's carry-on rule, 1 Dec 2026), the job side: each vehicle's OWN path (its CarCurrentLane plus its
    /// CarNavigationLane buffer, read-only) decides whether it takes any of the car's exit room (Core PathFollow), and the
    /// vehicles the box room scan reads are handed to Core CarryOn. Pointers to the job's fields (valid while its Execute runs),
    /// fixed lists, no allocations: Burst-safe.
    /// Open point (digest): another worker may update a read car's lanes in the same job (torn read). The buffer keeps 12
    /// elements inline (InternalBufferCapacity 12) and at most <see cref="OtherLanes"/> are read; a torn read can only give a
    /// wrong Follows / Leaves for one update.
    /// </summary>
    public partial struct JRWholeJunction
    {
        /// <summary>JR-T-088: the most lanes of another vehicle's own path read (its current lane + this many navigation lanes).</summary>
        public const int OtherLanes = 10;
        /// <summary>JR-T-088: the most owner keys of the car's own path kept (current lane + path).</summary>
        public const int OwnKeys = 48;

        private unsafe ComponentLookup<CarCurrentLane>* m_FollowCurrent;
        private unsafe BufferLookup<CarNavigationLane>* m_FollowNav;
        private bool m_FollowLookups;
        /// <summary>JR-T-088 (why slowed / probe): queued vehicles left out of the last box room test because their own path leaves the car's before its exit room.</summary>
        private int m_BoxDiverged;

        /// <summary>JR-T-088 (block S2-26, every car the copy drives): the other vehicles' current lanes and navigation lanes, read-only.</summary>
        public unsafe void SetFollow(ref ComponentLookup<CarCurrentLane> currentLanes, ref BufferLookup<CarNavigationLane> navigationLanes)
        {
            m_FollowCurrent = (ComponentLookup<CarCurrentLane>*)UnsafeUtility.AddressOf(ref currentLanes);
            m_FollowNav = (BufferLookup<CarNavigationLane>*)UnsafeUtility.AddressOf(ref navigationLanes);
            m_FollowLookups = true;
        }

        /// <summary>A lane owner as one key (0 = none).</summary>
        private static long OwnerKey(Entity owner) => owner == Entity.Null ? 0L : ((long)owner.Index << 32) | (uint)owner.Version;

        private struct FixedKeys : IOwnerPath
        {
            public FixedList512Bytes<long> K;
            public int Count => K.Length;
            public long Get(int i) => K[i];
            public void Push(long k)
            {
                if (K.Length > 0 && K[K.Length - 1] == k) return;
                if (K.Length < K.Capacity) K.Add(k);
            }
        }

        /// <summary>
        /// JR-T-088 step 3a: the divergence gate of one box room test: the car's own path as owner keys and its exit index.
        /// <see cref="Leaves"/> = the queued vehicle's own path leaves the car's before its exit room (it takes none of it).
        /// </summary>
        private unsafe struct PathGate
        {
            public FixedKeys X;
            public int Exit;
            public ComponentLookup<CarCurrentLane>* Current;
            public BufferLookup<CarNavigationLane>* Nav;
            public ComponentLookup<Owner>* Owners;
            public int Diverged;

            public bool Leaves(Entity vehicle)
            {
                if (Exit < 0 || !Current->TryGetComponent(vehicle, out CarCurrentLane cl)) return false;
                FixedKeys o = default;
                o.Push(Key(cl.m_Lane));
                bool hasNav = Nav->TryGetBuffer(vehicle, out DynamicBuffer<CarNavigationLane> nav);
                int len = hasNav ? nav.Length : -1;
                if (hasNav)
                {
                    int n = len < OtherLanes ? len : OtherLanes;
                    for (int i = 0; i < n; i++) o.Push(Key(nav[i].m_Lane));
                }
                if (Torn(Current, Nav, vehicle, cl.m_Lane, len)) return false;   // review F3: a torn read follows
                if (PathFollow.Compare(ref X, Exit, ref o) != PathFollowKind.Leaves) return false;
                Diverged++;
                return true;
            }

            private long Key(Entity lane) => Owners->TryGetComponent(lane, out Owner ow) ? OwnerKey(ow.m_Owner) : 0L;
        }

        /// <summary>
        /// JR-T-088 review F3: the other vehicle's lanes are read while its own job may write them, so a torn read could give a
        /// FALSE leave (a car still on the car's path ignored for one update, the car may enter the box). Re-read after the nav
        /// loop: its current lane differs from <paramref name="lane"/> or its nav buffer length from <paramref name="navLength"/>
        /// (-1 = no buffer) = torn, the caller treats it as following. Cannot catch every write order; the consequence is one
        /// self-correcting update. Burst-safe: no managed allocations.
        /// </summary>
        private static unsafe bool Torn(ComponentLookup<CarCurrentLane>* current, BufferLookup<CarNavigationLane>* navs, Entity vehicle, Entity lane, int navLength)
        {
            if (!current->TryGetComponent(vehicle, out CarCurrentLane again) || again.m_Lane != lane) return true;
            int len = navs->TryGetBuffer(vehicle, out DynamicBuffer<CarNavigationLane> nav) ? nav.Length : -1;
            return len != navLength;
        }

        /// <summary>
        /// JR-T-088 step 3a: the gate for a box room test of <paramref name="lane"/> (box <paramref name="boxNode"/>; Entity.Null =
        /// a band on an edge lane, its exit room on the same lane). False = not known (no lookups / path, or the lane is not on
        /// the car's own path): every queued vehicle counts, as before.
        /// </summary>
        private unsafe bool MakeGate(Entity lane, Entity boxNode, out PathGate gate)
        {
            gate = default;
            gate.Exit = -1;
            if (!m_FollowLookups || !m_HasPath) return false;
            gate.Current = m_FollowCurrent;
            gate.Nav = m_FollowNav;
            gate.Owners = (ComponentLookup<Owner>*)UnsafeUtility.AddressOf(ref m_OwnerData);
            int laneIndex = -1;
            if (m_CurrentLane != Entity.Null)
            {
                gate.X.Push(gate.Owners->TryGetComponent(m_CurrentLane, out Owner co) ? OwnerKey(co.m_Owner) : 0L);
                if (m_CurrentLane == lane) laneIndex = gate.X.Count - 1;
            }
            for (int i = 0; i < m_Path.Length && gate.X.Count < OwnKeys; i++)
            {
                Entity l = m_Path[i].m_Lane;
                gate.X.Push(gate.Owners->TryGetComponent(l, out Owner po) ? OwnerKey(po.m_Owner) : 0L);
                if (laneIndex < 0 && l == lane) laneIndex = gate.X.Count - 1;
            }
            if (laneIndex < 0) return false;
            gate.Exit = PathFollow.ExitIndex(ref gate.X, laneIndex, OwnerKey(boxNode));
            return gate.Exit >= 0;
        }

        /// <summary>
        /// JR-T-088 step 4b: the car's own path as lane keys (every lane) and edge-owner keys (edge lanes only: a vehicle on a
        /// parallel lane of the same road is still on the car's path). The current lanes, then the path, at most OwnKeys each.
        /// </summary>
        private struct XLanes
        {
            public FixedList512Bytes<long> Lanes;
            public FixedList512Bytes<long> Edges;
            public static bool Has(in FixedList512Bytes<long> list, long k)
            {
                for (int i = 0; i < list.Length; i++) if (list[i] == k) return true;
                return false;
            }
        }

        private static long LaneKey(Entity lane) => ((long)lane.Index << 32) | (uint)lane.Version;

        private void AddXLane(ref XLanes x, Entity lane)
        {
            if (lane == Entity.Null) return;
            long k = LaneKey(lane);
            if (x.Lanes.Length < OwnKeys && !XLanes.Has(in x.Lanes, k)) x.Lanes.Add(k);
            if (!m_NodeLaneData.HasComponent(lane) && m_OwnerData.TryGetComponent(lane, out Owner o))
            {
                long e = OwnerKey(o.m_Owner);
                if (e != 0L && x.Edges.Length < OwnKeys && !XLanes.Has(in x.Edges, e)) x.Edges.Add(e);
            }
        }

        private bool OnXPath(ref XLanes x, Entity lane)
        {
            if (XLanes.Has(in x.Lanes, LaneKey(lane))) return true;
            return !m_NodeLaneData.HasComponent(lane) && m_OwnerData.TryGetComponent(lane, out Owner o) && XLanes.Has(in x.Edges, OwnerKey(o.m_Owner));
        }

        /// <summary>
        /// JR-T-089 item 3c: one stretch of the car's scanned path (the box lane, then each lane read past the box): lane key,
        /// edge-owner key (edge lanes only), scan m at its start, curve position at its start, driving direction, lane length
        /// and the metres read. Maps a vehicle's rejoin point on the car's path to the car's scan m (as ScanLane places
        /// objects: base + (t - t0) x length, reversed on an inverse lane).
        /// </summary>
        public struct XStretch
        {
            public long Key, Edge;
            public float Base, T0, Len, Span;
            public bool Inverse;
        }

        /// <summary>JR-T-089 item 3c: the car's scanned stretches in scan order (MaxLookLanes + the box lane fit; 40 B each).</summary>
        public struct XMap
        {
            public Unity.Collections.FixedList4096Bytes<XStretch> S;
        }

        /// <summary>JR-T-091: an empty stretch map in uninitialised storage (sets only the list length; no 4 KB zero-fill).</summary>
        private static unsafe XMap* XMapBegin(XMap* m)
        {
            m->S.Clear();
            return m;
        }

        private void AddXStretch(ref XMap m, Entity lane, float t0, bool inverse, float len, float span, float baseS)
        {
            if (lane == Entity.Null || m.S.Length >= m.S.Capacity) return;
            long e = !m_NodeLaneData.HasComponent(lane) && m_OwnerData.TryGetComponent(lane, out Owner o) ? OwnerKey(o.m_Owner) : 0L;
            m.S.Add(new XStretch { Key = LaneKey(lane), Edge = e, Base = baseS, T0 = t0, Len = len, Span = span, Inverse = inverse });
        }

        /// <summary>
        /// JR-T-089 item 3c: the car's scan m of curve position <paramref name="t"/> on <paramref name="lane"/> (the same lane read
        /// by the scan; else a parallel lane of a road stretch read, approximated with that stretch's lane: the edge-owner rule
        /// of OnXPath). False = not on a stretch the scan read (behind the box, past the read, inside the box).
        /// </summary>
        private bool XAt(ref XMap m, Entity lane, float t, out float xAt)
        {
            xAt = 0f;
            long k = LaneKey(lane);
            long e = !m_NodeLaneData.HasComponent(lane) && m_OwnerData.TryGetComponent(lane, out Owner o) ? OwnerKey(o.m_Owner) : 0L;
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < m.S.Length; i++)
                {
                    XStretch x = m.S[i];
                    if (pass == 0 ? x.Key != k : (e == 0L || x.Edge != e)) continue;
                    float d = (x.Inverse ? x.T0 - t : t - x.T0) * x.Len;
                    if (d < -0.5f || d > x.Span + 0.5f) continue;
                    xAt = x.Base + math.clamp(d, 0f, x.Span);
                    return true;
                }
            return false;
        }

        /// <summary>
        /// JR-T-088 step 4b (owner's carry-on rule, 1 Dec 2026): the controls along each read vehicle's OWN path once it leaves
        /// the car's. For every vehicle in the feed: its current lane and up to <see cref="OtherLanes"/> navigation lanes; the
        /// first lane not on the car's path is its leave point (scan m = its front + the road left before that lane:
        /// approximate, measured from its reference point on its current lane); from there each node lane gives its control at
        /// its start (Core OwnPathControl: red / amber light, stop / give-way sign, the give-way it must make turning across or
        /// merging, green / plain junction looked past), a yellow-box junction a Box over the node lane, and each zebra on it a
        /// Zebra (occupied = walkers on it). Reads stop at the scan's sight edge or when the own pool is full
        /// (<see cref="CarryOnFeed.OwnDropped"/>). Bounds: 16 vehicles x 11 lanes. Read-only.
        /// JR-T-089 item 3a: the vehicles standing / driving on each own-path lane past the leave point are read too
        /// (<see cref="OwnLaneVehicles"/>), within the feed's vehicle cap.
        /// JR-T-089 item 3c: a nav lane back on the car's path after the leave is a REJOIN (RoomScan.FeedRejoin, own scan m ->
        /// the car's scan m via <paramref name="xmap"/>): nothing is fed for it while it stays on the car's path (it reads the
        /// shared items there); the next lane off it is a further leave (FeedLeaveAgain) and own feeding resumes. A rejoin that
        /// cannot be mapped or fed (store full, F4) ends the walk with the rest of its path hidden.
        /// </summary>
        private unsafe void OwnPathControls(ref RoomScan scan, ref ComponentLookup<Game.Net.CarLane> carLanes, ref ComponentLookup<Curve> curves,
            ref BufferLookup<LaneOverlap> overlapData, ref ComponentLookup<Game.Net.PedestrianLane> pedestrianLanes, ref BufferLookup<LaneObject> laneObjects,
            ref ComponentLookup<Moving> moving, ref ComponentLookup<Controller> controllers, ref ComponentLookup<PrefabRef> prefabRefs,
            ref ComponentLookup<ObjectGeometryData> geometries, ref ComponentLookup<CarData> prefabCars, Entity self, float safeTimeStep, SightWorld* sight, ref XMap xmap)
        {
            if (!m_FollowLookups || !m_HasPath || !scan.CarryOnDecides) return;
            int ownLeft = HiddenRun.MaxOwnPoints;   // JR-T-088 step 4c: road points along all own paths together
            ref readonly CarryOnFeed feed = ref RoomScan.FeedOf(ref scan);   // JR-T-089 F6: by reference, no per-call copy
            if (feed.CarCount == 0) return;
            XLanes x = default;
            AddXLane(ref x, m_CurrentLane);
            AddXLane(ref x, m_CurrentLane2);
            for (int i = 0; i < m_Path.Length && x.Lanes.Length < OwnKeys; i++) AddXLane(ref x, m_Path[i].m_Lane);
            bool lht = (m_Mode & Stage2Mode.LeftHandTraffic) != 0;
            float sightEnd = scan.SightLeft;
            // JR-T-089 item 3a: by read slot over the vehicles read on x's path (own-path vehicles are appended meanwhile,
            // which shifts the exposed far-to-near index)
            int carsOnX = feed.CarCount;
            for (int s = 0; s < carsOnX; s++)
            {
                CarryOnFeedCar fc = feed.CarAt(s);
                if (fc.OwnPath != 0) continue;
                int vi = fc.Index, vv = fc.Version;
                Entity v = default;
                v.Index = vi; v.Version = vv;
                if (!m_FollowCurrent->TryGetComponent(v, out CarCurrentLane cl) || cl.m_Lane == Entity.Null) continue;
                float front = fc.V.Front;
                bool hasNav = m_FollowNav->TryGetBuffer(v, out DynamicBuffer<CarNavigationLane> nav);
                int navLen = hasNav ? nav.Length : -1;   // review F3: the length as first read
                int n = hasNav ? (navLen < OtherLanes ? navLen : OtherLanes) : 0;
                // its current lane: the road left on it
                float d = 0f;
                if (curves.TryGetComponent(cl.m_Lane, out Curve cc)) d = math.abs(cl.m_CurvePosition.z - cl.m_CurvePosition.x) * cc.m_Length;
                // already off the car's path (its current lane): its own road starts at its front, its controls past its current lane
                bool offNow = !OnXPath(ref x, cl.m_Lane);
                float leaveAt = front;
                int k = 0;
                if (!offNow)
                {
                    bool left = false;
                    for (; k < n; k++)
                    {
                        Entity l = nav[k].m_Lane;
                        if (!OnXPath(ref x, l)) { left = true; break; }
                        if (!curves.TryGetComponent(l, out Curve lc)) break;
                        d += math.abs(nav[k].m_CurvePosition.y - nav[k].m_CurvePosition.x) * lc.m_Length;
                    }
                    if (!left) continue;   // follows the car's path as far as it is read
                    leaveAt = front + d;
                }
                // JR-T-088 review F3: a torn read (lane or nav changed meanwhile) is not fed as leaving
                if (Torn(m_FollowCurrent, m_FollowNav, v, cl.m_Lane, navLen)) continue;
                float at = front + d;
                if (leaveAt > sightEnd || !scan.FeedLeave(vi, vv, leaveAt)) continue;
                bool full = false;
                // JR-T-088 step 4c: its own road from its leave point (off now: its front, the rest of its current lane)
                HiddenRun ownRun = HiddenRun.At(offNow ? front : at);
                if (offNow && d > 0f)   // JR-T-089 3a: vehicles first, so a point under one is known (RoomScan.RoadPoint)
                    OwnLaneVehicles(ref scan, cl.m_Lane, cl.m_CurvePosition.x, cl.m_CurvePosition.z, front, d, sightEnd, v, self, vi, vv, safeTimeStep,
                        ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, sight);
                if (offNow && d > 0f) HiddenAlong(ref scan, ref ownRun, ref ownLeft, cc.m_Bezier, cl.m_CurvePosition.x, cl.m_CurvePosition.z, front, d, sightEnd, sight, true, vi, vv);
                if (offNow && d > 0f && !OwnEdgeBands(ref scan, cl.m_Lane, cl.m_CurvePosition.x, cl.m_CurvePosition.z, front, sightEnd, vi, vv, ref carLanes, ref curves))
                    full = true;   // JR-T-089 3b
                bool onX = false, stopped = false;   // JR-T-089 3c: back on the car's path (reads the shared items there) / walk ended
                for (; k < n && at <= sightEnd && !full; k++)
                {
                    CarNavigationLane nl = nav[k];
                    if (!curves.TryGetComponent(nl.m_Lane, out Curve lc)) break;
                    float span = math.abs(nl.m_CurvePosition.y - nl.m_CurvePosition.x) * lc.m_Length;
                    bool laneOnX = OnXPath(ref x, nl.m_Lane);
                    if (laneOnX && !onX)   // JR-T-089 3c: rejoins the car's path
                    {
                        scan.RoadEnd(ref ownRun, math.min(at, sightEnd), true, vi, vv);
                        if (!XAt(ref xmap, nl.m_Lane, nl.m_CurvePosition.x, out float xAt) || !scan.FeedRejoin(vi, vv, at, xAt))
                        {
                            scan.FeedOwn(vi, vv, CarryOnItem.HiddenSpan(at, sightEnd > at ? sightEnd : at));   // F4: the rest not known
                            stopped = true;
                            break;
                        }
                        onX = true;
                    }
                    if (laneOnX) { at += span; continue; }   // shared items cover it: never fed twice
                    if (onX)   // JR-T-089 3c: leaves the car's path again
                    {
                        onX = false;
                        if (!scan.FeedLeaveAgain(vi, vv, at))
                        {
                            scan.FeedOwn(vi, vv, CarryOnItem.HiddenSpan(at, sightEnd > at ? sightEnd : at));   // F4
                            stopped = true;
                            break;
                        }
                        ownRun = HiddenRun.At(at);
                    }
                    OwnLaneVehicles(ref scan, nl.m_Lane, nl.m_CurvePosition.x, nl.m_CurvePosition.y, at, span, sightEnd, v, self, vi, vv, safeTimeStep,
                        ref laneObjects, ref curves, ref moving, ref controllers, ref prefabRefs, ref geometries, ref prefabCars, sight);   // JR-T-089 3a
                    HiddenAlong(ref scan, ref ownRun, ref ownLeft, lc.m_Bezier, nl.m_CurvePosition.x, nl.m_CurvePosition.y, at, span, sightEnd, sight, true, vi, vv);
                    if (!OwnEdgeBands(ref scan, nl.m_Lane, nl.m_CurvePosition.x, nl.m_CurvePosition.y, at, sightEnd, vi, vv, ref carLanes, ref curves)) full = true;   // JR-T-089 3b
                    if (m_NodeLaneData.HasComponent(nl.m_Lane) && carLanes.TryGetComponent(nl.m_Lane, out Game.Net.CarLane carLane))
                    {
                        LaneSignal sig = default;
                        bool hasSignal = m_BoxLookups && m_BoxSignalData.TryGetComponent(nl.m_Lane, out sig);
                        int signal = hasSignal ? (int)sig.m_Signal : 0;
                        bool merge = false;
                        if (overlapData.TryGetBuffer(nl.m_Lane, out DynamicBuffer<LaneOverlap> ovs))
                            for (int o = 0; o < ovs.Length && !merge; o++) merge = OwnPathControl.MergeGivesWay((int)ovs[o].m_Flags, ovs[o].m_PriorityDelta);
                        CarryOnItemKind kind = OwnPathControl.Classify((uint)carLane.m_Flags, hasSignal, signal, lht, merge, out CarryOnSignal state);
                        if (!scan.FeedOwn(vi, vv, OwnPathControl.Item(kind, state, at))) full = true;
                        if (!full && m_BoxJunctions && m_BoxLookups && m_OwnerData.TryGetComponent(nl.m_Lane, out Owner bo) && m_BoxJunctionData.HasComponent(bo.m_Owner)
                            && !scan.FeedOwn(vi, vv, CarryOnItem.BoxAt(at, at + span))) full = true;
                        if (!full && overlapData.TryGetBuffer(nl.m_Lane, out DynamicBuffer<LaneOverlap> zov))
                        {
                            bool inv = nl.m_CurvePosition.y < nl.m_CurvePosition.x;
                            float startD = StretchGeometry.ToDriving(nl.m_CurvePosition.x, inv), endD = StretchGeometry.ToDriving(nl.m_CurvePosition.y, inv);
                            for (int o = 0; o < zov.Length && !full; o++)
                            {
                                LaneOverlap z = zov[o];
                                int flags = (int)z.m_Flags;
                                if ((flags & WholePathRule.Water) != 0 || !pedestrianLanes.TryGetComponent(z.m_Other, out Game.Net.PedestrianLane ped)
                                    || !ZebraSections.IsZebra((int)ped.m_Flags)) continue;
                                StretchGeometry.ToConflict(flags, z.m_ThisStart, z.m_ThisEnd, inv, false, out float zs, out float ze);
                                if (ze <= startD || zs >= endD) continue;
                                bool people = laneObjects.TryGetBuffer(z.m_Other, out DynamicBuffer<LaneObject> walkers) && walkers.Length > 0;
                                if (!scan.FeedOwn(vi, vv, CarryOnItem.ZebraAt(at + (zs - startD) * lc.m_Length, at + (ze - startD) * lc.m_Length, people))) full = true;
                            }
                        }
                    }
                    at += span;
                }
                if (!onX && !stopped) scan.RoadEnd(ref ownRun, math.min(at, sightEnd), true, vi, vv);   // JR-T-088 step 4c
            }
        }

        /// <summary>
        /// JR-T-089 item 3b: the exit / entrance yellow box bands on one ROAD (edge) lane stretch of read vehicle
        /// <paramref name="oi"/>/<paramref name="ov"/>'s OWN path past its leave point (curve <paramref name="t0"/> ..
        /// <paramref name="t1"/>, starting at scan m <paramref name="baseS"/>), read exactly as x's path reads them
        /// (JRWholeJunction NoStopZones: same gates, LaneBands, the NoStopOnLane clip) and fed as Box items
        /// (RoomScan.FeedOwnBand). Nothing beyond the sight edge. False = the own pool is full (F4, as FeedOwn).
        /// </summary>
        private unsafe bool OwnEdgeBands(ref RoomScan scan, Entity lane, float t0, float t1, float baseS, float end, int oi, int ov,
            ref ComponentLookup<Game.Net.CarLane> carLanes, ref ComponentLookup<Curve> curves)
        {
            if (baseS > end || !m_BoxEntrances || m_BoxEdges == null || !m_EdgeLaneData.HasComponent(lane) || !m_OwnerData.TryGetComponent(lane, out Owner eo)
                || !carLanes.TryGetComponent(lane, out Game.Net.CarLane cl) || !curves.TryGetComponent(lane, out Curve c) || !(c.m_Length > 0f)) return true;
            bool inverse = t1 < t0;
            if (!LaneBands(lane, eo.m_Owner, c.m_Length, inverse, cl.m_CarriagewayGroup, ref curves, out FixedList128Bytes<float2> bands)) return true;
            float startD = StretchGeometry.ToDriving(t0, inverse), endD = StretchGeometry.ToDriving(t1, inverse);
            for (int i = 0; i < bands.Length; i++)
            {
                if (baseS + (bands[i].x - startD) * c.m_Length > end) continue;   // past the sight edge
                if (!scan.FeedOwnBand(oi, ov, bands[i].x, bands[i].y, startD, endD, c.m_Length, baseS)) return false;
            }
            return true;
        }

        /// <summary>
        /// JR-T-089 item 3a: the vehicles on one stretch of read vehicle <paramref name="owner"/>'s OWN path past its leave
        /// point: scan m <paramref name="baseS"/> .. baseS + <paramref name="span"/> is curve <paramref name="t0"/> ..
        /// <paramref name="t1"/> of <paramref name="lane"/>. Each lane object whose reference point lies on that stretch in the
        /// driving direction (oncoming ones skipped, as <see cref="LaneObjectKeys"/>) is placed as the shared scan places
        /// vehicles (<see cref="ScanLane"/>: rear = position + bounds min z, length = bounds size z, named by its controller),
        /// with its real forward speed (<see cref="ForwardSpeed"/>; RoomScan.FeedSpeed) and its braking distance as credit.
        /// Seen = the sight module sees its reference point (no eye: seen). Skipped: the owner and its parts, the car itself,
        /// anything past the sight edge <paramref name="end"/>. Fed with RoomScan.FeedOwnCar (the feed's vehicle cap, F4).
        /// </summary>
        private static unsafe void OwnLaneVehicles(ref RoomScan scan, Entity lane, float t0, float t1, float baseS, float span, float end, Entity owner, Entity self,
            int oi, int ov, float safeTimeStep, ref BufferLookup<LaneObject> laneObjects, ref ComponentLookup<Curve> curves, ref ComponentLookup<Moving> moving,
            ref ComponentLookup<Controller> controllers, ref ComponentLookup<PrefabRef> prefabRefs, ref ComponentLookup<ObjectGeometryData> geometries,
            ref ComponentLookup<CarData> prefabCars, SightWorld* sight)
        {
            if (!(span > 0f) || baseS > end || !laneObjects.TryGetBuffer(lane, out DynamicBuffer<LaneObject> objects) || objects.Length == 0) return;
            if (!curves.TryGetComponent(lane, out Curve curve) || !(curve.m_Length > 0f)) return;
            bool inverse = t1 < t0;
            for (int j = 0; j < objects.Length; j++)
            {
                LaneObject o = objects[j];
                float2 cp = o.m_CurvePosition;
                if (cp.y != cp.x && (cp.y < cp.x) != inverse) continue;   // oncoming
                float d = (inverse ? t0 - cp.x : cp.x - t0) * curve.m_Length;
                if (d < 0f || d > span) continue;   // its reference point on this stretch only (no double read across lanes)
                Entity e = o.m_LaneObject;
                Entity who = controllers.TryGetComponent(e, out Controller wc) && wc.m_Controller != Entity.Null ? wc.m_Controller : e;
                if (who == owner || who == self || e == self) continue;
                if (!prefabRefs.TryGetComponent(e, out PrefabRef pr) || !geometries.TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) continue;
                float rear = baseS + d + g.m_Bounds.min.z;
                if (rear > end) continue;
                float fwd = ForwardSpeed(e, cp.x, inverse, true, curve, ref moving);
                float credit = fwd > 0.001f && prefabCars.TryGetComponent(pr.m_Prefab, out CarData cd) ? VehicleUtils.GetBrakingDistance(cd, fwd, safeTimeStep) : 0f;
                bool seen = true;
                if (sight != null)
                {
                    float3 p = MathUtils.Position(curve.m_Bezier, cp.x);
                    seen = scan.Sight.PointSeen(ref sight->Buildings, ref sight->Moving, p.x, p.z, e.Index, e.Version) == SightView.Seen;
                }
                scan.FeedOwnCar(oi, ov, rear, MathUtils.Size(g.m_Bounds.z), credit, fwd, seen, who.Index, who.Version);
            }
        }

        /// <summary>
        /// JR-T-088 step 4c: sample the road of one lane stretch for the sight module: scan m <paramref name="baseS"/> ..
        /// baseS + <paramref name="span"/> is curve <paramref name="t0"/> .. <paramref name="t1"/> of <paramref name="b"/>
        /// (linear in t, as the scan's own placement). Points at <paramref name="run"/>.Next, then every HiddenRun.Step m, up
        /// to <paramref name="end"/> (the sight edge); each one SightView.PointSeen line (RoomScan.RoadPoint turns hidden runs
        /// into Hidden spans: shared, or on vehicle <paramref name="vi"/> / <paramref name="vv"/>'s own path). The budget
        /// <paramref name="left"/> spent: the rest of that road is hidden (RoomScan.RoadCut). No eye: nothing.
        /// </summary>
        private static unsafe void HiddenAlong(ref RoomScan scan, ref HiddenRun run, ref int left, Bezier4x3 b, float t0, float t1, float baseS, float span, float end,
            SightWorld* sight, bool own, int vi, int vv)
        {
            if (sight == null || run.Done || !(span > 0f)) return;
            if (run.Next < baseS) run.Next = baseS;
            float stop = baseS + span;
            if (stop > end) stop = end;
            while (!run.Done && run.Next < stop)
            {
                if (left <= 0) { scan.RoadCut(ref run, end, own, vi, vv); return; }
                left--;
                float t = t0 + (t1 - t0) * ((run.Next - baseS) / span);
                float3 p = MathUtils.Position(b, t);
                byte why = scan.Sight.PointSeen(ref sight->Buildings, ref sight->Moving, p.x, p.z, 0, 0);
                scan.RoadPoint(ref run, why, own, vi, vv);
            }
        }
    }
}
