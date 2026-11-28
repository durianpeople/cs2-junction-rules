using System;
using System.Collections.Generic;
using System.Text;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using UnityEngine.Scripting;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-067 (1.10.0): the zipper planner. The zipper never writes Game.Net.LaneOverlap: the turn-taking and the
    /// smooth approach act inside its own driving copy only. Every 4 simulation steps, on the main thread, ahead of car
    /// navigation (the copy runs after CarNavigationSystem.Actions), for every active zipper group it
    /// - finds the cars of all source lanes within "Plan from" metres (on the source lane and the lanes upstream of it,
    ///   MergeGroups.WalkBack), their distances to the merge point and speeds (ScanCars);
    /// - moves the turn on in zip order (Core/TurnLogic.cs: rounds, strict alternation, timeout, 15 m pass rule; Advance);
    /// - plans each car's merge slot and, when the slot is later than the car would arrive, a speed cap that brings it
    ///   there on time instead of braking at the merge (Core/ZipPlanner.cs, "Gap" seconds between merging cars);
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
        /// <summary>Zip order slots written to the turn-change log.</summary>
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
            public float[] MergeStart = new float[0];
            public float[] Length = new float[0];
            public bool Provisional;
            public float ResolvedLookAhead;
            /// <summary>Per source: approaching cars in driving order (nearest first), their distances and arrival times.</summary>
            public List<Entity>[] Cars = new List<Entity>[0];
            public List<float>[] Dist = new List<float>[0];
            public List<float>[] Etas = new List<float>[0];
            public List<float>[] Speeds = new List<float>[0];
            public List<float>[] Caps = new List<float>[0];
            /// <summary>Per source: the lane's speed limit (m/s, Game.Net.CarLane.m_SpeedLimit).</summary>
            public float[] Limit = new float[0];
            public float[] FrontSpeed = new float[0];
            public float[] HeadEta = new float[0];
            public bool[] Present = new bool[0];
            public int[] Rank = new int[0];
            /// <summary>ZipPlanner.Plan's per-lane scratch (reused every pass, JR-T-067f).</summary>
            public int[] PlanWork = new int[0];
            public Entity[] PrevFront = new Entity[0];
            public float[] PrevFrontDist = new float[0];
            public readonly ZipState Zip = new ZipState();
            public uint TurnSince;
            public uint ResolvedTick;
            public bool Valid;
            public uint SeenTick;
        }

        private struct CarAt
        {
            public Entity Car;
            public float Dist, Speed;
        }

        private readonly Dictionary<GroupKey, GroupRuntime> m_Groups = new Dictionary<GroupKey, GroupRuntime>();
        private readonly List<Entity> m_TempSources = new List<Entity>(8);
        private readonly List<ZipperConnection> m_Conns = new List<ZipperConnection>(4);
        private readonly List<GroupKey> m_Gone = new List<GroupKey>();
        private bool m_StoreChanged;
        private readonly List<Entity> m_TempLanes = new List<Entity>(16);
        private readonly List<CarAt> m_TempCars = new List<CarAt>(16);
        private readonly List<int> m_Order = new List<int>(16);
        private SimulationSystem m_Sim;
        private EntityQuery m_Query;
        private uint m_Tick;
        private bool m_LogFirstPass;

        /// <summary>For the Options status line: zipper connections active / saved.</summary>
        internal static int ActiveGroups, SavedGroups;
        internal static long Flips;
        /// <summary>Cars given a speed cap in the last pass (status line).</summary>
        internal static int CappedCars;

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
            ActiveGroups = 0;
            CappedCars = 0;
            int nodes = 0, links = 0;
            using (NativeArray<Entity> all = m_Query.ToEntityArray(Allocator.Temp))
            {
                nodes = all.Length;
                for (int i = 0; i < all.Length; i++)
                {
                    DynamicBuffer<ZipperLink> buf = EntityManager.GetBuffer<ZipperLink>(all[i], true);
                    links += buf.Length;
                }
            }
            SavedGroups = links;   // links until the first pass counts connections
            m_LogFirstPass = true;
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
            float lookAhead = ZipperOptions.PlanFrom;
            float gap = ZipperOptions.Gap;
            uint timeoutFrames = (uint)(ZipperOptions.TimeoutSeconds * 60f);
            int active = 0, inactive = 0, saved = 0, capped = 0;
            bool storeChanged = m_StoreChanged;
            m_StoreChanged = false;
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
                            var key = new GroupKey { Node = node, Target = conn.Target };
                            if (!m_Groups.TryGetValue(key, out GroupRuntime rt))
                            {
                                rt = new GroupRuntime { TurnSince = frame };
                                m_Groups.Add(key, rt);
                            }
                            rt.SeenTick = m_Tick;
                            conn.ActiveLanes(m_TempSources);
                            if (storeChanged || rt.ResolvedLookAhead != lookAhead || NeedsResolve(em, rt) || !SameLanes(rt.Sources, m_TempSources))
                                Resolve(em, node, key, rt, lookAhead);
                            if (!rt.Valid)
                            {
                                inactive++;
                                continue;
                            }
                            active++;
                            ScanCars(em, rt, lookAhead);
                            Advance(key, rt, frame, timeoutFrames);
                            capped += Publish(rt, gap);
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
        private void Resolve(EntityManager em, Entity node, GroupKey key, GroupRuntime rt, float lookAhead)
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
                rt.MergeStart = new float[n];
                rt.Length = new float[n];
                rt.Cars = new List<Entity>[n];
                rt.Dist = new List<float>[n];
                rt.Etas = new List<float>[n];
                rt.Speeds = new List<float>[n];
                rt.Caps = new List<float>[n];
                rt.Limit = new float[n];
                rt.FrontSpeed = new float[n];
                rt.HeadEta = new float[n];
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
                    rt.Etas[i] = new List<float>(8);
                    rt.Speeds[i] = new List<float>(8);
                    rt.Caps[i] = new List<float>(8);
                }
                rt.Zip.Reset(n);
            }
            rt.Provisional = false;
            for (int i = 0; i < n; i++)
            {
                rt.MergeStart[i] = MergeGroups.MergeStart(em, rt.Sources[i], rt.Sources, out bool found);
                if (!found) rt.Provisional = true;   // overlaps not built yet: resolve again next update
                rt.Length[i] = em.GetComponentData<Curve>(rt.Sources[i]).m_Length;
                rt.Limit[i] = em.HasComponent<Game.Net.CarLane>(rt.Sources[i]) ? em.GetComponentData<Game.Net.CarLane>(rt.Sources[i]).m_SpeedLimit : TurnLogic.None;
                rt.Reach[i] = MergeGroups.WalkBack(em, node, rt.Sources[i], rt.MergeStart[i] * rt.Length[i], lookAhead, kMaxScanLanes, rt.Upstream[i], m_TempLanes);
            }
            if (ZipperOptions.LogTurns && (changed || rt.ResolvedLookAhead != lookAhead))
            {
                var sb = new StringBuilder();
                for (int i = 0; i < n; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(rt.Sources[i].Index).Append(": ").Append(rt.Upstream[i].Count).Append(" lanes, ").Append(rt.Reach[i].ToString("0")).Append(" m");
                }
                Mod.log.Info($"{Name(key)}: {n} source lanes, scanned back [{sb}] (plan from {lookAhead:0} m)");
            }
            rt.ResolvedLookAhead = lookAhead;
            rt.Valid = true;
        }

        // ------------------------------------------------------------------ cars

        /// <summary>
        /// Per source: the cars before the merge point within the look-ahead, on the source node lane (its CarCurrentLane
        /// is the node lane and its position is before the merge start) or on a lane upstream of it (its next navigation
        /// lanes include the node lane), in driving order with projected arrival times (an arrival never earlier than the
        /// car ahead's). The nearest is the front car.
        /// </summary>
        private void ScanCars(EntityManager em, GroupRuntime rt, float lookAhead)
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
                        cars.Add(new CarAt { Car = car, Dist = (s - x) * len, Speed = Speed(em, car) });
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
                        if (d > lookAhead || !HeadsInto(em, car, lane)) continue;
                        cars.Add(new CarAt { Car = car, Dist = d, Speed = Speed(em, car) });
                    }
                }
                cars.Sort((a, b) => a.Dist.CompareTo(b.Dist));
                List<Entity> set = rt.Cars[i];
                List<float> dist = rt.Dist[i], etas = rt.Etas[i], speeds = rt.Speeds[i];
                Entity prevFront = set.Count > 0 ? set[0] : Entity.Null;
                rt.PrevFront[i] = prevFront;
                rt.PrevFrontDist[i] = dist.Count > 0 ? dist[0] : float.MaxValue;
                set.Clear();
                dist.Clear();
                etas.Clear();
                speeds.Clear();
                float last = 0f;
                for (int k = 0; k < cars.Count; k++)
                {
                    if (set.Contains(cars[k].Car)) continue;   // seen on two lanes (lane change)
                    last = Math.Max(last, TurnLogic.Eta(cars[k].Dist, cars[k].Speed));
                    set.Add(cars[k].Car);
                    dist.Add(cars[k].Dist);
                    speeds.Add(cars[k].Speed);
                    etas.Add(last);
                }
                rt.FrontSpeed[i] = cars.Count > 0 ? cars[0].Speed : 0f;
                rt.HeadEta[i] = etas.Count > 0 ? etas[0] : TurnLogic.None;
                rt.Present[i] = set.Count > 0;
            }
        }

        private static float Speed(EntityManager em, Entity car)
        {
            if (!em.HasComponent<Game.Objects.Moving>(car)) return 0f;
            return Unity.Mathematics.math.length(em.GetComponentData<Game.Objects.Moving>(car).m_Velocity);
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

        private void Advance(GroupKey key, GroupRuntime rt, uint frame, uint timeoutFrames)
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
            TurnReason reason = rt.Zip.Step(rt.HeadEta, passed, timedOut);
            int next = rt.Zip.Turn;
            if (next != turn || passed) rt.TurnSince = frame;
            TurnLogic.ZipOrder(next, rt.Zip.Prev, rt.Zip.Served, rt.Etas, m_Order, 2 * n + 2);
            TurnLogic.Ranks(m_Order, rt.Rank);
            if (next != turn && turn >= 0 && next >= 0) Flips++;
            int present = 0;
            for (int i = 0; i < n; i++) if (rt.Present[i]) present++;
            if (reason != TurnReason.None && ZipperOptions.LogTurns && (next != turn || present >= 2))
            {
                var sb = new StringBuilder();
                for (int k = 0; k < m_Order.Count && k < kLogSlots; k++)
                {
                    int l = m_Order[k];
                    int slot = 0;
                    for (int q = 0; q < k; q++) if (m_Order[q] == l) slot++;
                    if (k > 0) sb.Append(' ');
                    sb.Append(rt.Sources[l].Index).Append('@').Append(rt.Etas[l][slot].ToString("0.0")).Append('s');
                }
                string from = turn >= 0 && turn < n ? rt.Sources[turn].Index.ToString() : "-";
                string to = next >= 0 ? rt.Sources[next].Index.ToString() : "-";
                Mod.log.Info($"{Name(key)}: turn {from} -> {to} ({reason}); zip order [{sb}] frame {frame}");
            }
        }

        // ------------------------------------------------------------------ hand-over to the driving copy

        /// <summary>
        /// Plans the group's slots and caps (Core/ZipPlanner.cs) and writes the source-lane pairs and the cars' verdicts to
        /// ZipperBridge (BeginWrite ran this pass). Returns the number of capped cars.
        /// </summary>
        private int Publish(GroupRuntime rt, float gap)
        {
            int n = rt.Sources.Count;
            int capped = ZipPlanner.Plan(m_Order, rt.Dist, rt.Speeds, rt.Limit, gap, ZipPlanner.NavEvalPeriod, rt.Caps, ref rt.PlanWork);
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
    }
}
