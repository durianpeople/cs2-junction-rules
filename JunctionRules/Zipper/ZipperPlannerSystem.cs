using System;
using System.Collections.Generic;
using System.Text;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using JunctionRules.Core;
using Unity.Collections;
using Unity.Entities;
using UnityEngine.Scripting;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-067 (1.10.0), JR-T-068 (1.10.1): the zipper planner. The zipper never writes Game.Net.LaneOverlap: the
    /// turn-taking and the smooth approach act inside its own driving copy only. Every 4 simulation steps, on the main
    /// thread, ahead of car navigation (the copy runs after CarNavigationSystem.Actions), for every active zipper group it
    /// - finds the cars of all source lanes within the connection's look-up distance (JR-T-084; before 1.12.0 the global
    ///   "Plan from") (on the source lane and the lanes upstream of it,
    ///   MergeGroups.WalkBack), their distances to the merge point, speeds, ids and lengths with trailers (ScanCars);
    /// - builds the merge order and moves the turn on (Core/TurnLogic.cs ZipState.Step: closest to the merge point first,
    ///   no overtaking between cars both in the zone, ties alternate / round-robin, timeout, 15 m pass rule; Advance);
    /// - eases every car after the first to "Minimum gap" metres bumper to bumper behind the car in front of it in merge
    ///   order (either lane), slowing only to its necessary speed and never harder than "Strongest braking for merging"
    ///   (Core/ZipPlanner.cs);
    /// - hands the result to the copy through ZipperBridge (ZipperNative.cs): per car a verdict (the turn lane's front
    ///   car: my turn; cars on the other lanes while 2+ lanes have cars: yield; plus the cap) and the set of source-lane
    ///   pairs. The copy's lane speed iterator swaps the stock merge delta for the zipper's on those pairs (S2-61) and the
    ///   navigation job takes min(its max speed, cap) (S2-62).
    /// Off (master switch, the game's own driving, or no zippers in the city): the bridge is emptied once and the system
    /// returns at once without allocating.
    /// </summary>
    public partial class ZipperPlannerSystem : GameSystemBase
    {
        internal const int kInterval = 4;
        /// <summary>Re-find the group's lanes every this many updates even when nothing seems to have changed.</summary>
        private const int kResolveEvery = 64;
        /// <summary>Nav lanes looked at to see whether a car upstream is heading into the source lane (the stock
        /// navigation buffer holds up to 12 lanes ahead, CarNavigationSystem.FillNavigationPaths).</summary>
        private const int kNavLookAhead = 12;
        /// <summary>Upper bound of upstream lanes scanned per source lane.</summary>
        private const int kMaxScanLanes = 24;
        /// <summary>The turn lane's front car counts as having passed the merge point when it leaves the approach
        /// while it was at most this far (m) from it; farther (rerouted, changed lane upstream) it does not.</summary>
        private const float kPassNear = 15f;
        /// <summary>Below this speed (m/s) the turn lane's front car counts as standing (timeout runs).</summary>
        private const float kStandingSpeed = 1f;
        /// <summary>Car length (m) used when a car's prefab geometry cannot be read.</summary>
        private const float kDefaultCarLength = 4.5f;
        /// <summary>Merge order slots written to the turn-change log.</summary>
        private const int kLogSlots = 6;

        /// <summary>A zipper connection = node + target lane end.</summary>
        internal struct GroupKey : IEquatable<GroupKey>
        {
            public Entity Node;
            public LaneEndId Target;
            public bool Equals(GroupKey o) => Node == o.Node && Target.Equals(o.Target);
            public override bool Equals(object obj) => obj is GroupKey k && Equals(k);
            public override int GetHashCode() => Node.GetHashCode() * 397 ^ Target.GetHashCode();
        }

        private sealed class GroupRuntime
        {
            public readonly List<Entity> Sources = new List<Entity>(4);
            public List<MergeGroups.ScanLane>[] Upstream = new List<MergeGroups.ScanLane>[0];
            public float[] Reach = new float[0];
            /// <summary>JR-T-077b: per source, how far back cars are scanned: plan from + ZipPlanner.PreZone (the lead-in), the
            /// walk itself still stopping at the first upstream junction. Reach (the zone) stays min(walk, plan from).</summary>
            public float[] ScanTo = new float[0];
            public float ResolvedRate;
            public float[] MergeStart = new float[0];
            public float[] Length = new float[0];
            public bool Provisional;
            public float ResolvedLookAhead;
            /// <summary>Per source: approaching cars in driving order (nearest first), their distances (m), ids (for the
            /// no-overtaking lock), speeds (m/s), lengths with trailers (m), caps and gaps behind the car in front.</summary>
            public List<Entity>[] Cars = new List<Entity>[0];
            public List<float>[] Dist = new List<float>[0];
            public List<long>[] Ids = new List<long>[0];
            public List<float>[] Speeds = new List<float>[0];
            public List<float>[] Lengths = new List<float>[0];
            /// <summary>Per source: the cars' CarData braking (m/s², addendum C stock following distance).</summary>
            public List<float>[] Brakings = new List<float>[0];
            public List<float>[] Caps = new List<float>[0];
            public List<float>[] Gaps = new List<float>[0];
            /// <summary>JR-T-077: per source, frames since each car's last move (its UpdateFrame slice, ZipPlanner.FramesSinceMove).</summary>
            public List<int>[] Moved = new List<int>[0];
            /// <summary>JR-T-077: the anchor (last car past the merge point, ZipAnchorTrack) and the car entity it names.</summary>
            public readonly ZipAnchorTrack Anchor = new ZipAnchorTrack();
            public Entity AnchorCar;
            /// <summary>Per source: the lane's speed limit (m/s, Game.Net.CarLane.m_SpeedLimit).</summary>
            public float[] Limit = new float[0];
            public float[] FrontSpeed = new float[0];
            public bool[] Present = new bool[0];
            public int[] Rank = new int[0];
            /// <summary>ZipPlanner.Plan's per-lane scratch (reused every pass, JR-T-067f).</summary>
            public int[] PlanWork = new int[0];
            /// <summary>Cars ZipPlanner.Plan capped in this pass (Advance -> Publish).</summary>
            public int CappedThisPass;
            public Entity[] PrevFront = new Entity[0];
            public float[] PrevFrontDist = new float[0];
            public readonly ZipState Zip = new ZipState();
            /// <summary>JR-T-073 addendum A: the cars' easing state (memory only, never saved; dropped with the group).</summary>
            public readonly ZipEase Ease = new ZipEase();
            public uint TurnSince;
            public uint ResolvedTick;
            public bool Valid;
            public uint SeenTick;
            // JR-T-083 live trace (allocated only while the trace is on and this group is traced)
            public bool Traced;
            public string TraceGroup;
            public string[] TraceLaneNames;
            public List<string>[] TraceNames;
            public List<float>[] TraceRaw;
            public ZipPlanTrace PlanTrace;
        }

        private struct CarAt
        {
            public Entity Car;
            public float Dist, Speed;
            public int Moved;
        }

        private readonly Dictionary<GroupKey, GroupRuntime> m_Groups = new Dictionary<GroupKey, GroupRuntime>();
        private readonly List<Entity> m_TempSources = new List<Entity>(8);
        private readonly List<ZipperConnection> m_Conns = new List<ZipperConnection>(4);
        private readonly List<GroupKey> m_Gone = new List<GroupKey>();
        private bool m_StoreChanged;
        private readonly List<Entity> m_TempLanes = new List<Entity>(16);
        private readonly List<CarAt> m_TempCars = new List<CarAt>(16);
        private SimulationSystem m_Sim;
        private EntityQuery m_Query;
        private uint m_Tick;
        private bool m_LogFirstPass;

        /// <summary>For the Options status line: zipper connections active / saved.</summary>
        internal static int ActiveGroups, SavedGroups;
        internal static long Flips;
        /// <summary>Cars given a speed cap in the last pass (status line).</summary>
        internal static int CappedCars;
        /// <summary>JR-T-073: merge-order pair locks dropped (follower more than ZipState.BreakMetres ahead) and set in the
        /// reverse order (only the reverse was feasible) since the city loaded (status line, periodic log).</summary>
        internal static long LocksDropped, LocksReversed;
        private long m_LoggedDropped, m_LoggedReversed;
        private uint m_LastLockLogTick;
        /// <summary>Periodic lock-counter log: at most every this many updates (~1 min at 1x), only when they changed.</summary>
        private const uint kLockLogEvery = 900;

        public override int GetUpdateInterval(SystemUpdatePhase phase) => kInterval;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Sim = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_Query = GetEntityQuery(ComponentType.ReadOnly<ZipperLink>(), ComponentType.ReadOnly<Game.Net.Node>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            ZipperStore.Changed += OnStoreChanged;
        }

        [Preserve]
        protected override void OnDestroy()
        {
            ZipperStore.Changed -= OnStoreChanged;
            ZipperTrace.Close();
            ZipperBridge.Release();
            base.OnDestroy();
        }

        private void OnStoreChanged() => m_StoreChanged = true;

        protected override void OnGameLoaded(Context serializationContext)
        {
            base.OnGameLoaded(serializationContext);
            m_Groups.Clear();
            ZipperBridge.Clear();
            Flips = 0;
            LocksDropped = LocksReversed = 0;
            m_LoggedDropped = m_LoggedReversed = 0;
            m_LastLockLogTick = 0;
            ActiveGroups = 0;
            CappedCars = 0;
            int nodes = 0, links = 0, repaired = 0, unset = 0;
            using (NativeArray<Entity> all = m_Query.ToEntityArray(Allocator.Temp))
            {
                nodes = all.Length;
                for (int i = 0; i < all.Length; i++)
                {
                    // JR-T-084: links of one connection carry the same look-up distance / arrow interval; a damaged save is
                    // repaired to the first link's values (logged)
                    try { repaired += ZipperStore.RepairValues(EntityManager, all[i]); }
                    catch (Exception e) { LogThrottled(e, $"zipper: value repair failed at node {all[i].Index}"); }
                    DynamicBuffer<ZipperLink> buf = EntityManager.GetBuffer<ZipperLink>(all[i], true);
                    links += buf.Length;
                    for (int k = 0; k < buf.Length; k++) if (buf[k].m_LookAheadDm == 0) unset++;
                }
            }
            if (repaired > 0) Mod.log.Warn($"zipper: {repaired} saved link(s) had a look-up distance / arrow interval different from their connection's first link; set to the first link's");
            if (unset > 0) Mod.log.Info($"zipper: {unset} saved link(s) from before 1.12.0 without their own look-up distance: they use {ZipperOptions.PlanFrom:0} m (the former Plan the zip from setting) and 25 m arrow interval until edited");
            SavedGroups = links;   // links until the first pass counts connections
            m_LogFirstPass = true;
            ZipperTrace.Init();   // JR-T-083: off unless JR_ZIP_TRACE / the hidden ZipperTraceFile is set
            ZipperTrace.Flush();
            Mod.log.Info($"zipper: city loaded: {links} saved zipper link(s) on {nodes} node(s); zipper merge {(ZipperOptions.On ? "on" : "off (setting)")}");
        }

        [Preserve]
        protected override void OnUpdate()
        {
            m_Tick++;
            if (!ZipperOptions.On || !ZipperOptions.CopyDrives || m_Query.IsEmptyIgnoreFilter)
            {
                // off, the game's own driving, or no zippers in the city: nothing for the copy (emptied once), no allocation
                if (m_Groups.Count > 0) m_Groups.Clear();
                ActiveGroups = 0;
                CappedCars = 0;
                if (m_Query.IsEmptyIgnoreFilter) SavedGroups = 0;
                ZipperBridge.Clear();
                return;
            }
            int active = 0;
            try
            {
                ZipperBridge.BeginWrite();
                active = UpdateGroups();
            }
            catch (Exception e)
            {
                LogThrottled(e, "zipper update failed (cars drive as stock this step)");
                try { ZipperBridge.BeginWrite(); } catch { }
                active = 0;
            }
            ZipperBridge.EndWrite(active > 0);
        }

        // ------------------------------------------------------------------ groups

        private uint m_LastErrorTick;
        private void LogThrottled(Exception e, string what)
        {
            if (m_LastErrorTick != 0 && m_Tick - m_LastErrorTick < 900) return; // at most once a minute or so
            m_LastErrorTick = m_Tick;
            Mod.log.Error(e, what);
        }

        /// <summary>One planner pass over every saved zipper connection; returns the number of active groups.</summary>
        private int UpdateGroups()
        {
            EntityManager em = EntityManager;
            uint frame = m_Sim.frameIndex;
            float minGap = ZipperOptions.MinGap;
            float rate = ZipperOptions.EasingRate;
            bool stockGap = ZipperOptions.UseGameGap;
            uint timeoutFrames = (uint)(ZipperOptions.TimeoutSeconds * 60f);
            int active = 0, inactive = 0, saved = 0, capped = 0;
            bool storeChanged = m_StoreChanged;
            m_StoreChanged = false;
            if (ZipperTrace.On) DrainNavTrace(em);   // JR-T-083: last steps' navigation records (readers completed in BeginWrite)
            using (NativeArray<Entity> nodes = m_Query.ToEntityArray(Allocator.Temp))
            {
                for (int n = 0; n < nodes.Length; n++)
                {
                    Entity node = nodes[n];
                    try
                    {
                        // Saved links resolved against the node's real lanes (cheap: one pass over the node's sub-lanes).
                        ZipperConnections.Build(em, node, m_Conns);
                        for (int c = 0; c < m_Conns.Count; c++)
                        {
                            saved++;
                            ZipperConnection conn = m_Conns[c];
                            // JR-T-084: each connection's own look-up distance (its links' value; links saved before 1.12.0:
                            // the hidden former global "Plan the zip from"); a change re-resolves the group at once
                            float lookAhead = conn.LookAhead;
                            var key = new GroupKey { Node = node, Target = conn.Target };
                            bool created = false;
                            if (!m_Groups.TryGetValue(key, out GroupRuntime rt))
                            {
                                rt = new GroupRuntime { TurnSince = frame };
                                m_Groups.Add(key, rt);
                                created = true;
                            }
                            rt.SeenTick = m_Tick;
                            // JR-T-083: one bool per group pass when the trace is off
                            rt.Traced = ZipperTrace.On && ZipperTrace.Traces(node.Index);
                            if (rt.Traced && rt.TraceGroup == null) rt.TraceGroup = TraceGroupName(key);
                            if (rt.Traced && created) ZipperTrace.Reset(frame, rt.TraceGroup, "new");
                            conn.ActiveLanes(m_TempSources);
                            if (storeChanged || rt.ResolvedLookAhead != lookAhead || rt.ResolvedRate != rate || NeedsResolve(em, rt) || !SameLanes(rt.Sources, m_TempSources))
                                Resolve(em, node, key, rt, lookAhead, rate);
                            if (!rt.Valid)
                            {
                                inactive++;
                                continue;
                            }
                            active++;
                            ScanCars(em, rt, lookAhead, frame);
                            Advance(key, rt, frame, timeoutFrames, stockGap, minGap, rate);
                            capped += Publish(rt);
                        }
                    }
                    catch (Exception e)
                    {
                        // one bad node never stops the others (its cars drive as stock this step)
                        LogThrottled(e, $"zipper update failed at node {node.Index}");
                    }
                }
            }
            // forget runtimes of connections that are gone (removed, node deleted)
            m_Gone.Clear();
            foreach (var kv in m_Groups) if (kv.Value.SeenTick != m_Tick) m_Gone.Add(kv.Key);
            for (int i = 0; i < m_Gone.Count; i++) m_Groups.Remove(m_Gone[i]);
            ActiveGroups = active;
            SavedGroups = saved;
            CappedCars = capped;
            if ((LocksDropped != m_LoggedDropped || LocksReversed != m_LoggedReversed) && m_Tick - m_LastLockLogTick >= kLockLogEvery)
            {
                m_LastLockLogTick = m_Tick;
                Mod.log.Info($"zipper: locks dropped {LocksDropped}, reversed {LocksReversed} (+{LocksDropped - m_LoggedDropped}, +{LocksReversed - m_LoggedReversed} since the last line)");
                m_LoggedDropped = LocksDropped;
                m_LoggedReversed = LocksReversed;
            }
            if (ZipperTrace.On) ZipperTrace.MaybeFlush();
            if (m_LogFirstPass)
            {
                m_LogFirstPass = false;
                Mod.log.Info($"zipper: first update: {active} zipper connection(s) active, {inactive} not (broken: the junction's lanes do not connect 2 or more of their sources into the target; kept, never deleted)");
            }
            return active;
        }

        private static bool SameLanes(List<Entity> a, List<Entity> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private bool NeedsResolve(EntityManager em, GroupRuntime rt)
        {
            if (!rt.Valid || rt.Provisional || m_Tick - rt.ResolvedTick >= kResolveEvery) return true;
            for (int i = 0; i < rt.Sources.Count; i++) if (!em.Exists(rt.Sources[i])) return true;
            for (int i = 0; i < rt.Upstream.Length; i++)
                for (int k = 0; k < rt.Upstream[i].Count; k++) if (!em.Exists(rt.Upstream[i][k].Lane)) return true;
            return false;
        }

        /// <summary>Takes m_TempSources (the connection's active real lanes) as the group's lanes.</summary>
        private void Resolve(EntityManager em, Entity node, GroupKey key, GroupRuntime rt, float lookAhead, float rate)
        {
            rt.ResolvedTick = m_Tick;
            bool ok = m_TempSources.Count >= ConnectionLogic.MinSources;
            bool changed = !SameLanes(rt.Sources, m_TempSources);
            if (!ok)
            {
                if (rt.Valid && ZipperOptions.LogTurns) Mod.log.Info($"{Name(key)}: inactive (fewer than 2 of its sources are connected into the target by the junction's lanes); kept, shown broken in the tool");
                rt.Valid = false;
                rt.Sources.Clear();
                return;
            }
            int n = m_TempSources.Count;
            if (changed)
            {
                rt.Sources.Clear();
                rt.Sources.AddRange(m_TempSources);
                rt.Upstream = new List<MergeGroups.ScanLane>[n];
                rt.Reach = new float[n];
                rt.ScanTo = new float[n];
                rt.MergeStart = new float[n];
                rt.Length = new float[n];
                rt.Cars = new List<Entity>[n];
                rt.Dist = new List<float>[n];
                rt.Ids = new List<long>[n];
                rt.Speeds = new List<float>[n];
                rt.Lengths = new List<float>[n];
                rt.Brakings = new List<float>[n];
                rt.Caps = new List<float>[n];
                rt.Gaps = new List<float>[n];
                rt.Moved = new List<int>[n];
                rt.Limit = new float[n];
                rt.FrontSpeed = new float[n];
                rt.Present = new bool[n];
                rt.Rank = new int[n];
                rt.PlanWork = new int[n];
                rt.PrevFront = new Entity[n];
                rt.PrevFrontDist = new float[n];
                for (int i = 0; i < n; i++)
                {
                    rt.Upstream[i] = new List<MergeGroups.ScanLane>(8);
                    rt.Cars[i] = new List<Entity>(8);
                    rt.Dist[i] = new List<float>(8);
                    rt.Ids[i] = new List<long>(8);
                    rt.Speeds[i] = new List<float>(8);
                    rt.Lengths[i] = new List<float>(8);
                    rt.Brakings[i] = new List<float>(8);
                    rt.Caps[i] = new List<float>(8);
                    rt.Gaps[i] = new List<float>(8);
                    rt.Moved[i] = new List<int>(8);
                }
                rt.Zip.Reset(n);
                rt.Ease.Clear();
                rt.Anchor.Clear();
                rt.AnchorCar = Entity.Null;
                if (rt.Traced) ZipperTrace.Reset(m_Sim.frameIndex, rt.TraceGroup ?? TraceGroupName(key), "lanes");
            }
            rt.Provisional = false;
            for (int i = 0; i < n; i++)
            {
                rt.MergeStart[i] = MergeGroups.MergeStart(em, rt.Sources[i], rt.Sources, out bool found);
                if (!found) rt.Provisional = true;   // overlaps not built yet: resolve again next update
                rt.Length[i] = em.GetComponentData<Curve>(rt.Sources[i]).m_Length;
                rt.Limit[i] = em.HasComponent<Game.Net.CarLane>(rt.Sources[i]) ? em.GetComponentData<Game.Net.CarLane>(rt.Sources[i]).m_SpeedLimit : TurnLogic.None;
                // JR-T-077b lead-in: walk back to plan from + PreZone (still stopping at the first upstream junction); the zone
                // is that walk cut at plan from (the sim: scan min(zone + PreZone, junction), zone min(plan from, junction))
                rt.ScanTo[i] = lookAhead + ZipPlanner.PreZone(rt.Limit[i], ZipPlanner.GentleRate);
                float walked = MergeGroups.WalkBack(em, node, rt.Sources[i], rt.MergeStart[i] * rt.Length[i], rt.ScanTo[i], kMaxScanLanes, rt.Upstream[i], m_TempLanes);
                rt.Reach[i] = Math.Min(walked, lookAhead);
            }
            if (ZipperOptions.LogTurns && (changed || rt.ResolvedLookAhead != lookAhead))
            {
                var sb = new StringBuilder();
                for (int i = 0; i < n; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(rt.Sources[i].Index).Append(": ").Append(rt.Upstream[i].Count).Append(" lanes, ").Append(rt.Reach[i].ToString("0")).Append(" m");
                }
                Mod.log.Info($"{Name(key)}: {n} source lanes, scanned back [{sb}] (look-up distance {lookAhead:0} m)");
            }
            rt.ResolvedLookAhead = lookAhead;
            rt.ResolvedRate = rate;
            rt.Valid = true;
        }

        // ------------------------------------------------------------------ cars

        /// <summary>
        /// Per source: the cars before the merge point within the look-ahead, on the source node lane (its CarCurrentLane
        /// is the node lane and its position is before the merge start) or on a lane upstream of it (its next navigation
        /// lanes include the node lane), in driving order with their ids, speeds and lengths with trailers. The nearest is the
        /// front car.
        /// </summary>
        private void ScanCars(EntityManager em, GroupRuntime rt, float lookAhead, uint frame)
        {
            int n = rt.Sources.Count;
            for (int i = 0; i < n; i++)
            {
                Entity lane = rt.Sources[i];
                float s = rt.MergeStart[i], len = rt.Length[i];
                List<CarAt> cars = m_TempCars;
                cars.Clear();
                if (em.HasBuffer<LaneObject>(lane))
                {
                    DynamicBuffer<LaneObject> objs = em.GetBuffer<LaneObject>(lane, true);
                    for (int k = 0; k < objs.Length; k++)
                    {
                        Entity car = objs[k].m_LaneObject;
                        if (!em.HasComponent<CarCurrentLane>(car)) continue;
                        CarCurrentLane cl = em.GetComponentData<CarCurrentLane>(car);
                        if (cl.m_Lane != lane) continue;   // body overlap only (blocked lane entry)
                        float x = cl.m_CurvePosition.x;
                        if (x >= s) continue;               // already in / past the merge
                        cars.Add(new CarAt { Car = car, Dist = (s - x) * len, Speed = Speed(em, car), Moved = Moved(em, car, frame) });
                    }
                }
                List<MergeGroups.ScanLane> up = rt.Upstream[i];
                for (int f = 0; f < up.Count; f++)
                {
                    MergeGroups.ScanLane feed = up[f];
                    if (!em.HasBuffer<LaneObject>(feed.Lane)) continue;
                    DynamicBuffer<LaneObject> objs = em.GetBuffer<LaneObject>(feed.Lane, true);
                    for (int k = 0; k < objs.Length; k++)
                    {
                        Entity car = objs[k].m_LaneObject;
                        if (!em.HasComponent<CarCurrentLane>(car)) continue;
                        CarCurrentLane cl = em.GetComponentData<CarCurrentLane>(car);
                        if (cl.m_Lane != feed.Lane || cl.m_CurvePosition.z < cl.m_CurvePosition.x) continue;
                        float d = (1f - cl.m_CurvePosition.x) * feed.Length + feed.EndDistance;
                        if (d > rt.ScanTo[i] || !HeadsInto(em, car, lane)) continue;
                        cars.Add(new CarAt { Car = car, Dist = d, Speed = Speed(em, car), Moved = Moved(em, car, frame) });
                    }
                }
                cars.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                List<Entity> set = rt.Cars[i];
                List<float> dist = rt.Dist[i], speeds = rt.Speeds[i], lengths = rt.Lengths[i], brakings = rt.Brakings[i];
                List<long> ids = rt.Ids[i];
                List<int> moved = rt.Moved[i];
                Entity prevFront = set.Count > 0 ? set[0] : Entity.Null;
                rt.PrevFront[i] = prevFront;
                rt.PrevFrontDist[i] = dist.Count > 0 ? dist[0] : float.MaxValue;
                set.Clear();
                dist.Clear();
                ids.Clear();
                speeds.Clear();
                lengths.Clear();
                brakings.Clear();
                moved.Clear();
                for (int k = 0; k < cars.Count; k++)
                {
                    Entity car = cars[k].Car;
                    if (set.Contains(car)) continue;   // seen on two lanes (lane change)
                    set.Add(car);
                    // JR-T-077: the distance brought to this frame (cars move once per 16 frames in their own slice); JR-T-077b:
                    // without the 0 floor, so a leader that crossed the merge point since its last move keeps opening its follower's gap
                    dist.Add(ZipPlanner.Advance(cars[k].Dist, cars[k].Speed, cars[k].Moved));
                    moved.Add(cars[k].Moved);
                    ids.Add(((long)car.Version << 32) | (uint)car.Index);
                    speeds.Add(cars[k].Speed);
                    lengths.Add(CarLength(em, car));
                    brakings.Add(Braking(em, car));
                }
                if (rt.Traced)
                {
                    // JR-T-083: the scanned (not extrapolated) distances and the car names, for the trace's C rows
                    List<float> raw = TraceList(ref rt.TraceRaw, n, i);
                    List<string> names = TraceList(ref rt.TraceNames, n, i);
                    raw.Clear();
                    names.Clear();
                    for (int k = 0; k < cars.Count; k++)
                    {
                        if (names.Count >= set.Count) break;
                        if (set[names.Count] != cars[k].Car) continue;   // skipped duplicate (lane change)
                        raw.Add(cars[k].Dist);
                        names.Add(EntityName(cars[k].Car));
                    }
                }
                rt.FrontSpeed[i] = cars.Count > 0 ? cars[0].Speed : 0f;
                rt.Present[i] = set.Count > 0;
            }
        }

        /// <summary>JR-T-077: frames since the car last moved: it moves in the frame whose index mod 16 is its UpdateFrame
        /// (JRCarNavigationSystem / CarMoveSystem <c>frameIndex % 16</c>); this system runs before CarNavigationSystem.</summary>
        private static int Moved(EntityManager em, Entity car, uint frame)
        {
            if (!em.HasComponent<UpdateFrame>(car)) return 0;
            return ZipPlanner.FramesSinceMove(frame, em.GetSharedComponent<UpdateFrame>(car).m_Index);
        }

        /// <summary>
        /// JR-T-077: how far (m) car <paramref name="car"/> is past source <paramref name="i"/>'s merge point (&lt;= 0 past
        /// it): on the source lane beyond the merge start, or on the next lane (the source no longer among its next lanes).
        /// False when it is not past the merge point or cannot be read.
        /// </summary>
        private static bool PastMerge(EntityManager em, GroupRuntime rt, int i, Entity car, out float dist)
        {
            dist = 0f;
            if (car == Entity.Null || !em.Exists(car) || !em.HasComponent<CarCurrentLane>(car)) return false;
            CarCurrentLane cl = em.GetComponentData<CarCurrentLane>(car);
            Entity source = rt.Sources[i];
            float s = rt.MergeStart[i], len = rt.Length[i];
            if (cl.m_Lane == source)
            {
                if (cl.m_CurvePosition.x < s) return false;
                dist = -(cl.m_CurvePosition.x - s) * len;
                return true;
            }
            if (!em.HasComponent<Curve>(cl.m_Lane) || HeadsInto(em, car, source)) return false;
            // JR-T-077b (review A2): only on the lane that continues from the source's end (the target lane past the merge
            // point), not a car that changed lanes on the edge before it
            if (!em.HasComponent<Game.Net.Lane>(cl.m_Lane) || !em.HasComponent<Game.Net.Lane>(source)
                || !em.GetComponentData<Game.Net.Lane>(cl.m_Lane).m_StartNode.Equals(em.GetComponentData<Game.Net.Lane>(source).m_EndNode)) return false;
            dist = -((1f - s) * len + cl.m_CurvePosition.x * em.GetComponentData<Curve>(cl.m_Lane).m_Length);
            return true;
        }

        /// <summary>
        /// JR-T-077 anchor (mirrors the simulator's Anchor): the front car a source lane lost since the last pass that is now
        /// past the merge point (it was within the pass distance), kept while it stays readable past the merge point.
        /// </summary>
        private ZipAnchor Anchor(EntityManager em, GroupRuntime rt, uint frame)
        {
            int n = rt.Sources.Count;
            ZipAnchorTrack track = rt.Anchor;
            if (track.Valid)
            {
                if (!PastMerge(em, rt, track.Lane, rt.AnchorCar, out float d) || !track.Keep(d))
                {
                    track.Clear();
                    rt.AnchorCar = Entity.Null;
                }
            }
            for (int i = 0; i < n; i++)
            {
                Entity prev = rt.PrevFront[i];
                if (prev == Entity.Null || rt.PrevFrontDist[i] > kPassNear || InAnyLane(rt, prev)) continue;
                if (!PastMerge(em, rt, i, prev, out float d)) continue;
                if (track.Offer(((long)prev.Version << 32) | (uint)prev.Index, i, d)) rt.AnchorCar = prev;
            }
            if (!track.Valid) return default;
            Entity car = rt.AnchorCar;
            float v = Speed(em, car);
            int moved = Moved(em, car, frame);
            return new ZipAnchor { Valid = true, Lane = track.Lane, Id = track.Id, Distance = ZipPlanner.Advance(track.Distance, v, moved),
                Speed = v, Length = CarLength(em, car), Braking = Braking(em, car), Moved = moved };
        }

        private static bool InAnyLane(GroupRuntime rt, Entity car)
        {
            for (int i = 0; i < rt.Cars.Length && i < rt.Sources.Count; i++) if (rt.Cars[i].Contains(car)) return true;
            return false;
        }

        private static float Speed(EntityManager em, Entity car)
        {
            if (!em.HasComponent<Game.Objects.Moving>(car)) return 0f;
            return Unity.Mathematics.math.length(em.GetComponentData<Game.Objects.Moving>(car).m_Velocity);
        }

        /// <summary>
        /// The car's length (m) with its trailers, on the main thread: the same chain as the driving copy's
        /// Stage2/JRVehicleLength.WithTrailers (controller bounds, then each trailer through CarTractorData /
        /// CarTrailerData attach points, Core/VehicleLength.cs), read through the EntityManager.
        /// </summary>
        private static float CarLength(EntityManager em, Entity car)
        {
            if (!em.HasComponent<PrefabRef>(car)) return kDefaultCarLength;
            Entity prefab = em.GetComponentData<PrefabRef>(car).m_Prefab;
            if (!em.HasComponent<ObjectGeometryData>(prefab)) return kDefaultCarLength;
            ObjectGeometryData g0 = em.GetComponentData<ObjectGeometryData>(prefab);
            CombinedLength c = CombinedLength.Of(g0.m_Bounds.min.z, g0.m_Bounds.max.z);
            if (em.HasBuffer<LayoutElement>(car))
            {
                DynamicBuffer<LayoutElement> layout = em.GetBuffer<LayoutElement>(car, true);
                for (int i = 1; i < layout.Length; i++)
                {
                    Entity puller = layout[i - 1].m_Vehicle, trailerCar = layout[i].m_Vehicle;
                    if (!em.HasComponent<PrefabRef>(puller) || !em.HasComponent<PrefabRef>(trailerCar)) break;
                    Entity pp = em.GetComponentData<PrefabRef>(puller).m_Prefab;
                    Entity tp = em.GetComponentData<PrefabRef>(trailerCar).m_Prefab;
                    if (!em.HasComponent<CarTractorData>(pp) || !em.HasComponent<CarTrailerData>(tp) || !em.HasComponent<ObjectGeometryData>(tp)) break;
                    ObjectGeometryData g = em.GetComponentData<ObjectGeometryData>(tp);
                    c.AddTrailer(em.GetComponentData<CarTractorData>(pp).m_AttachPosition.z, em.GetComponentData<CarTrailerData>(tp).m_AttachPosition.z, g.m_Bounds.min.z, g.m_Bounds.max.z);
                }
            }
            float len = c.Length;
            return len > 0f && !float.IsNaN(len) ? len : kDefaultCarLength;
        }

        /// <summary>The car's CarData.m_Braking (m/s²; 0 = unknown, the planner then uses ZipStock.DefaultBraking).</summary>
        private static float Braking(EntityManager em, Entity car)
        {
            if (!em.HasComponent<PrefabRef>(car)) return 0f;
            Entity prefab = em.GetComponentData<PrefabRef>(car).m_Prefab;
            return em.HasComponent<CarData>(prefab) ? em.GetComponentData<CarData>(prefab).m_Braking : 0f;
        }

        private static bool HeadsInto(EntityManager em, Entity car, Entity lane)
        {
            if (!em.HasBuffer<CarNavigationLane>(car)) return false;
            DynamicBuffer<CarNavigationLane> nav = em.GetBuffer<CarNavigationLane>(car, true);
            int m = Math.Min(nav.Length, kNavLookAhead);
            for (int k = 0; k < m; k++) if (nav[k].m_Lane == lane) return true;
            return false;
        }

        // ------------------------------------------------------------------ turn

        private void Advance(GroupKey key, GroupRuntime rt, uint frame, uint timeoutFrames, bool stockGap, float minGap, float rate)
        {
            int n = rt.Sources.Count;
            int turn = rt.Zip.Turn;
            bool passed = false;
            if (turn >= 0 && turn < n)
            {
                // the turn lane's previous front car left the approach near the merge point: it passed
                Entity prev = rt.PrevFront[turn];
                passed = prev != Entity.Null && !rt.Cars[turn].Contains(prev) && rt.PrevFrontDist[turn] <= kPassNear;
                bool othersWaiting = false;
                for (int i = 0; i < n; i++) if (i != turn && rt.Present[i]) othersWaiting = true;
                // deadlock guard: runs only while the turn lane's front car stands and another lane waits
                if (!rt.Present[turn] || !othersWaiting || rt.FrontSpeed[turn] >= kStandingSpeed) rt.TurnSince = frame;
            }
            bool timedOut = timeoutFrames > 0 && turn >= 0 && frame - rt.TurnSince > timeoutFrames;
            // JR-T-073: pair locks only where the follower can stay behind at ZipPlanner.GentleRate (else reversed or none),
            // broken locks dropped; the same G as the plan below (stock following distance or "Minimum gap")
            // JR-T-077: with the zone (each source's scanned reach) for the ramped feasibility (rule 5)
            // JR-T-077c (main ruling 29 Nov): F1 "waiting" is slow for the car's own lane: the source lane's speed limit
            rt.Zip.FreeSpeed = rt.Limit;
            TurnReason reason = rt.Zip.Step(rt.Dist, rt.Ids, rt.Speeds, rt.Lengths, rt.Brakings, rt.Reach, stockGap, minGap, rate, passed, timedOut);
            LocksDropped += rt.Zip.DroppedThisStep;
            LocksReversed += rt.Zip.ReversedThisStep;
            int next = rt.Zip.Turn;
            if (next != turn || passed) rt.TurnSince = frame;
            List<int> order = rt.Zip.Order;
            TurnLogic.Ranks(order, rt.Rank);
            // the caps and gaps of this order (Publish hands them over; the log shows the gaps)
            // eased per car (addendum A, rt.Ease), at the stock following distance when stockGap (addendum C)
            // JR-T-077: ramped gap over each source's zone, pair-locked followers only, the anchor leads the first car, the
            // gap as each follower sees it at its own move (ZipPlanner.Plan, the full overload)
            ZipAnchor anchor = Anchor(EntityManager, rt, frame);
            ZipPlanTrace planTrace = null;
            if (rt.Traced)
            {
                if (rt.PlanTrace == null) rt.PlanTrace = new ZipPlanTrace();
                planTrace = rt.PlanTrace;
            }
            rt.CappedThisPass = ZipPlanner.Plan(order, rt.Dist, rt.Speeds, rt.Lengths, rt.Limit, rt.Reach, rt.Zip.Held, rt.Zip.Firm, anchor, rt.Moved, rt.Ids, rt.Brakings,
                rt.Ease, stockGap, kInterval / ZipPlanner.FramesPerSecond,
                minGap, rate, ZipPlanner.NavEvalPeriod, rt.Caps, rt.Gaps, ref rt.PlanWork, planTrace);
            if (rt.Traced) TracePass(rt, frame, turn, passed, timedOut, stockGap, minGap, rate, anchor);
            if (next != turn && turn >= 0 && next >= 0) Flips++;
            int present = 0;
            for (int i = 0; i < n; i++) if (rt.Present[i]) present++;
            bool lockNews = rt.Zip.DroppedThisStep > 0 || rt.Zip.ReversedThisStep > 0;
            if ((reason != TurnReason.None || lockNews) && ZipperOptions.LogTurns && (next != turn || present >= 2 || lockNews))
            {
                var sb = new StringBuilder();
                for (int k = 0; k < order.Count && k < kLogSlots; k++)
                {
                    int l = order[k];
                    int slot = 0;
                    for (int q = 0; q < k; q++) if (order[q] == l) slot++;
                    if (slot >= rt.Cars[l].Count) continue;
                    if (k > 0) sb.Append(" | ");
                    sb.Append(rt.Cars[l][slot].Index).Append(" d=").Append(rt.Dist[l][slot].ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
                    float g = slot < rt.Gaps[l].Count ? rt.Gaps[l][slot] : TurnLogic.None;
                    if (g != TurnLogic.None) sb.Append(" gap=").Append(g.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
                }
                if (order.Count > kLogSlots) sb.Append(" | +").Append(order.Count - kLogSlots);
                string from = turn >= 0 && turn < n ? rt.Sources[turn].Index.ToString() : "-";
                string to = next >= 0 ? rt.Sources[next].Index.ToString() : "-";
                string locks = rt.Zip.LockNote();
                Mod.log.Info($"{Name(key)}: turn {from} -> {to} ({reason}, {rt.Zip.Pick}); order [{sb}]{locks} frame {frame}");
            }
        }

        // ------------------------------------------------------------------ hand-over to the driving copy

        /// <summary>
        /// Writes the source-lane pairs and the cars' verdicts (Advance planned the caps from the merge order,
        /// Core/ZipPlanner.cs) to ZipperBridge (BeginWrite ran this pass). Returns the number of capped cars.
        /// </summary>
        private int Publish(GroupRuntime rt)
        {
            int n = rt.Sources.Count;
            int capped = rt.CappedThisPass;
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    if (i != j) ZipperBridge.AddPair(rt.Sources[i], rt.Sources[j]);
            int present = 0;
            for (int i = 0; i < n; i++) if (rt.Present[i]) present++;
            int turn = rt.Zip.Turn;
            for (int i = 0; i < n; i++)
            {
                List<Entity> cars = rt.Cars[i];
                List<float> caps = rt.Caps[i];
                for (int k = 0; k < cars.Count; k++)
                {
                    if (rt.Traced) ZipperBridge.AddTraceCar(cars[k]);   // JR-T-083: S2-63 records every listed car
                    byte kind = i == turn && k == 0 ? ZipPriority.KindMyTurn
                        : i != turn && present >= 2 ? ZipPriority.KindYield
                        : ZipPriority.KindNone;
                    float cap = k < caps.Count ? caps[k] : TurnLogic.None;
                    if (kind == ZipPriority.KindNone && cap == TurnLogic.None) continue;
                    ZipperBridge.AddVerdict(cars[k], new ZipVerdict { Lane = rt.Sources[i], Kind = kind, Cap = cap });
                }
            }
            return capped;
        }

        private static string Name(GroupKey k) => $"zipper node {k.Node.Index} -> {k.Target}";

        // ------------------------------------------------------------------ JR-T-083 live trace (only while ZipperTrace.On)

        private static string EntityName(Entity e) => e.Index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + e.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>The trace's group name: node index and target lane end (no commas).</summary>
        private static string TraceGroupName(GroupKey k) => (k.Node.Index + ">" + k.Target).Replace(',', ';').Replace(' ', '_');

        private static List<T> TraceList<T>(ref List<T>[] lists, int n, int i)
        {
            if (lists == null || lists.Length != n)
            {
                lists = new List<T>[n];
                for (int q = 0; q < n; q++) lists[q] = new List<T>(8);
            }
            return lists[i];
        }

        /// <summary>Writes this pass of a traced group (P, L, A, C rows; a G row when over the line budget).</summary>
        private void TracePass(GroupRuntime rt, uint frame, int turn0, bool passed, bool timedOut, bool stockGap, float minGap, float rate, ZipAnchor anchor)
        {
            if (!ZipperTrace.On) return;
            try
            {
                int n = rt.Sources.Count;
                int lines = 1 + n + (anchor.Valid ? 1 : 0);
                for (int i = 0; i < n; i++) lines += rt.Cars[i].Count;
                if (!ZipperTrace.Budget(lines))
                {
                    ZipperTrace.W.Gap(frame, rt.TraceGroup, lines);
                    return;
                }
                if (rt.TraceLaneNames == null || rt.TraceLaneNames.Length != n) rt.TraceLaneNames = new string[n];
                for (int i = 0; i < n; i++) rt.TraceLaneNames[i] = EntityName(rt.Sources[i]);
                TraceList(ref rt.TraceNames, n, 0);
                TraceList(ref rt.TraceRaw, n, 0);
                ZipperTrace.W.Pass(frame, rt.TraceGroup, rt.Zip, rt.Ease, rt.PlanTrace, turn0, passed, timedOut, stockGap, minGap, rate,
                    kInterval / ZipPlanner.FramesPerSecond, ZipPlanner.NavEvalPeriod, rt.TraceLaneNames, rt.Reach, rt.Limit, rt.Zip.FreeSpeed,
                    rt.TraceNames, rt.Ids, rt.TraceRaw, rt.Dist, rt.Moved, rt.Speeds, rt.Lengths, rt.Brakings, rt.Caps, rt.Gaps, anchor,
                    anchor.Valid ? EntityName(rt.AnchorCar) : null);
            }
            catch (Exception e)
            {
                ZipperTrace.Fail(e);
            }
        }

        /// <summary>
        /// Writes the navigation records S2-63 queued since the last pass (N rows): per record its group (by the verdict's
        /// source lane, else by the lane it is on), source index and distance to the merge point on the zone lanes (the
        /// source lane before its merge start, or a scanned upstream lane), as ScanCars measures it; empty off the zone.
        /// </summary>
        private void DrainNavTrace(EntityManager em)
        {
            try
            {
                while (ZipperBridge.TryDequeueTrace(out ZipNavRec r))
                {
                    string group = "";
                    int lane = -1;
                    float d = float.NaN;
                    foreach (var kv in m_Groups)
                    {
                        GroupRuntime rt = kv.Value;
                        if (!rt.Valid || rt.TraceGroup == null) continue;
                        int n = rt.Sources.Count;
                        for (int i = 0; i < n && lane < 0; i++)
                        {
                            if (r.Lane == rt.Sources[i])
                            {
                                lane = i;
                                d = (rt.MergeStart[i] - r.CurveX) * rt.Length[i];
                                break;
                            }
                            List<MergeGroups.ScanLane> up = rt.Upstream[i];
                            for (int f = 0; f < up.Count; f++)
                                if (up[f].Lane == r.Lane)
                                {
                                    lane = i;
                                    d = (1f - r.CurveX) * up[f].Length + up[f].EndDistance;
                                    break;
                                }
                        }
                        if (lane < 0 && r.Source != Entity.Null) lane = rt.Sources.IndexOf(r.Source);
                        if (lane >= 0) { group = rt.TraceGroup; break; }
                    }
                    ZipperTrace.W.Nav(r.Frame, group, lane, EntityName(r.Car), d, r.Speed, r.Braking, r.Cap >= float.MaxValue ? TurnLogic.None : r.Cap,
                        r.Kind == 255 ? -1 : r.Kind, r.NavMax, r.CurveX, EntityName(r.Lane));
                }
            }
            catch (Exception e)
            {
                ZipperTrace.Fail(e);
            }
        }
    }
}
