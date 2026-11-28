using Colossal.Collections;
using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Creatures;
using Game.Net;
using Game.Objects;
using Game.Pathfind;
using Game.Prefabs;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using JunctionRules.Core;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine.Scripting;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace JunctionRules.Systems
{
    /// <summary>
    /// JR-T-047 (B2, owner 20/23 Nov 2026): people keep building accesses clear (Core/AccessClear.cs has the rule and the stock
    /// analysis with cites). Runs right after the game's HumanNavigationSystem on the same UpdateFrame slice (frameIndex % 16),
    /// like UnmarkedCrossingSystem and PeoplePassSystem, so it sees each person just after the game set their target. No game
    /// code is copied. For a person on an unmarked pavement lane that a building access lane (CarLaneFlags.SideConnection)
    /// crosses:
    /// <list type="bullet">
    /// <item>a waiter (path end, transit stop / taxi stand, queue follower) whose spot lies on an access (incl. the 0.6 m margin)
    ///   goes to the nearest free place just off it, either side, same lane (Core AccessClear.OffAccessPlace, JR-T-051 owner
    ///   ruling 23 Nov); every other waiter keeps the game's spot and bunching; group followers follow their leader, whose
    ///   place reserves room for them; a waiter kept at an edge 20 s waits on their own side (fix 3);</item>
    /// <item>still before the access with the game's target past its near edge: held at the edge (target pulled back as the
    ///   game's own clamp, speed capped to the braking speed) while a car could reach the access within the person's clear
    ///   time + 1 s (give-way, max 20 s; no max for waiters), or while there is no room past it for a person walking through who
    ///   would stop (room, 60 s guard). JR-T-051c: give-way is judged on the game's own car span (never trap = nobody on it is
    ///   held; in the widened strip but not on it = still judged, held at its edge); before the widened span they are held at
    ///   its edge, also while a moving car is on the car span.</item>
    /// </list>
    /// Always on, with the setting off too (counting only): people standing on an access overlap, car-updates held by such a
    /// person, holds, max-wait releases, spots moved. Read by the why API notes and a periodic log line.
    /// </summary>
    /// JR-T-052b (owner 19 Nov 2026): animals on pavement lanes keep accesses clear exactly like people (Core/Walker.cs), at their
    /// own move speed: the same job runs for them in <see cref="AnimalAccessClearSystem"/>, after the game's AnimalNavigationSystem,
    /// through Systems/Walkers.cs (also used for every other walker this rule reads: queue blockers, group followers, waiters).
    public class AccessClearSystem : GameSystemBase
    {
        /// <summary>JR-T-052b: this instance runs the rule for animals (AnimalAccessClearSystem), else for people.</summary>
        protected virtual bool ForAnimals => false;
        /// <summary>JR-T-052b: systems sharing s_Counts (people + animals); the last one destroyed frees it.</summary>
        private static int s_CountsUsers;

        private const uint kSweepEvery = 4096u;
        /// <summary>Frames between the log lines (when anything was counted): 10 simulation minutes at 60 frames/s.</summary>
        private const uint kLogEvery = 36000u;
        /// <summary>JR-T-062: keys per work item of the parallel build and walker slots per work item of the parallel per-walker phases.
        /// JR-T-078 step 1: 16 (was 1): ~300+ keys an update (1.11.1: 40.3M planned keys / 600 s), 87% of them dropped by the prefilter
        /// or a cache hit and cheap, so one key a work item paid the job system's per-item cost on every key; 16 still gives ~20 work
        /// items to share (JR-T-059's batch of 4 ran mostly on one worker live: tune here if the build phase shows that again).</summary>
        private const int kBuildBatch = 16;
        private const int kBatch = 8;
        /// <summary>JR-T-078 step 0: phase stamps per sampled update (start, pre, assemble, key, build, judge, apply, pave).</summary>
        private const int kStamps = 8;

        private static NativeArray<long> s_Counts;
        /// <summary>Guards s_Counts between the readers (main thread log, API thread Summary) and create/dispose (review F9).</summary>
        private static readonly object s_CountsLock = new object();
        private static bool s_RuleOn;
        /// <summary>JR-T-078 step 2: the live-access gate (Core CorridorPlan.GateOn / GateShadow / GateOff), from the environment
        /// variable JR_B2_GATE at create (off / 0, shadow, anything else or unset = on); a test may set it first (s_GateModeSet).</summary>
        internal static byte s_GateMode = CorridorPlan.GateOn;
        internal static bool s_GateModeSet;

        private SimulationSystem m_SimulationSystem;
        /// <summary>JR-T-052: the moving-object search tree, read only for cars on a lane feeding an access (way out: the lot's lane).</summary>
        private Game.Objects.SearchSystem m_ObjectSearchSystem;
        private EntityQuery m_HumanQuery;
        private NativeParallelHashMap<Entity, AccessClear.State> m_States;
        /// <summary>JR-T-053: per walker, the corridor hold episode and "entered" tracking (own map: its keys never flip with B2's).</summary>
        private NativeParallelHashMap<Entity, AccessCorridor.WalkerState> m_CorrStates;
        /// <summary>JR-T-053b (review F2): per walking lane, the accesses found near it by the proximity search this frame (once per lane and frame).</summary>
        private NativeParallelHashMap<Entity, NearAccesses> m_Near;
        /// <summary>JR-T-059: per access lane, the STATIC part of its mouth corridor (kept across updates; dropped on a net change,
        /// a load and the sweep: AccessLaneWatchSystem, Core CorridorPlan.Invalidate; per entry also when its curve changed).</summary>
        private NativeParallelHashMap<Entity, MouthStatic> m_Static;
        /// <summary>JR-T-059: per walking lane, the access lanes of its overlap buffer (corridor collect; same invalidation).</summary>
        private NativeParallelHashMap<Entity, LaneAccs> m_LaneAccs;
        /// <summary>JR-T-059: per pavement lane, B2's access spans (ReadAccesses; same invalidation + overlap count / length belt).</summary>
        private NativeParallelHashMap<Entity, PaveAccs> m_PaveAccs;
        // JR-T-059: one update's phases (collect -> build -> judge -> apply): the keys (access lanes and route cars) in first-encounter
        // order with their build kind, the corridors built
        private NativeList<Entity> m_Keys;
        private NativeList<byte> m_Kinds;
        private NativeParallelHashMap<Entity, int> m_KeyIndex;
        private NativeList<Corridor> m_Built;
        /// <summary>JR-T-065a (step 2): per key, the corridor payload (points, the car's lanes), written only when sampled.</summary>
        private NativeList<CorridorBody> m_Bodies;
        /// <summary>JR-T-065b (step 3, owner 28 Nov: the one behaviour change of 1.8.1): the LAST update's key index, headers and
        /// payloads (swapped with the current ones every update): a mouth corridor built at frame F is reused at F + 1 instead of
        /// rebuilt (Core CorridorPlan.Reusable, AccessCorridor.ReuseFrames), never across a net change, a load or the sweep.</summary>
        private NativeParallelHashMap<Entity, int> m_PrevKeyIndex;
        private NativeList<Corridor> m_PrevBuilt;
        private NativeList<CorridorBody> m_PrevBodies;
        /// <summary>JR-T-065a (step 1): the reach prefilter's per-update inputs: every car's blocker (a walker some car is stopped
        /// for keeps its stop-span keys) and the largest car prefab half width (the corridor's widest point), with their queries.</summary>
        private NativeParallelHashSet<Entity> m_Blocked;
        private NativeReference<float> m_MaxHalf;
        /// <summary>JR-T-065a (step 6): per walker slot, B2's pavement spans (PAVE); per pavement lane met with a cache miss, the claim and the new entry (written to m_PaveAccs after).</summary>
        private NativeList<PaveRes> m_PaveRes;
        private NativeParallelHashMap<Entity, byte> m_PaveClaim;
        private NativeParallelHashMap<Entity, PaveAccs> m_PaveNew;
        private EntityQuery m_CarBlockerQuery;
        private EntityQuery m_CarPrefabQuery;
        /// <summary>JR-T-062: per key, a mouth static read this update (the cache missed) and its flag: written to m_Static after BUILD.</summary>
        private NativeList<MouthStatic> m_Fresh;
        private NativeList<byte> m_FreshFlag;
        // JR-T-062: per walker SLOT (the update slice's walkers in the query's chunk order = 1.6.8 / 1.6.9's serial walker order):
        // the walker read once (PRE), its plan and judgement, its navigation and blocker (APPLY works on these and writes back)
        private NativeList<WalkerPre> m_Pre;
        private NativeList<HumanNavigation> m_Navs;
        private NativeList<Blocker> m_Blockers;
        private NativeList<WalkerPlan> m_Plans;
        private NativeList<byte> m_HasPlan;
        private NativeList<Judgement> m_Judged;
        // JR-T-062: per walking lane met this update, once (LANES claims a lane, reads it, adds the result): its access lanes (the
        // JR-T-059 lane cache, read or filled) and, for a walker's current lane, its proximity result (m_Near read or searched)
        private NativeParallelHashMap<Entity, byte> m_LaneClaim;
        private NativeParallelHashMap<Entity, LaneRes> m_LaneRes;
        private NativeParallelHashMap<Entity, byte> m_NearClaim;
        private NativeParallelHashMap<Entity, NearRes> m_NearRes;
        /// <summary>JR-T-059: the watcher generation seen last update, a drop due again this update (double drop), a load since.</summary>
        private uint m_SeenGeneration;
        private bool m_DropNext;
        private bool m_Loaded;
        /// <summary>A job with the rule on may have written m_States since the last clear (managed flag; review F7: no IsEmpty read on the main thread).</summary>
        private bool m_StatesUsed;
        /// <summary>
        /// JR-T-061: the walker readout (opt-in, one walker for both instances; <see cref="WhyWalkerJson"/>): the tracked walker's
        /// key (Core JunctionWatch.Key; 0 = nobody: no cost), its record (COLLECT starts it, JUDGE adds the corridors, APPLY the
        /// verdict), the keys it judges this update and the cars BUILD checked for them. Kept until the walker's next update.
        /// </summary>
        private static long s_WhyWalker;
        private NativeArray<WhyRec> m_WhyRec;
        private NativeParallelHashSet<Entity> m_WhyKeys;
        private NativeParallelMultiHashMap<Entity, WhyCar> m_WhyCars;
        /// <summary>The last update's job chain (the readout completes it before reading; never waited on otherwise).</summary>
        private JobHandle m_Last;
        private readonly long[] m_LogStart = new long[AccessClearCounts.Count];
        private readonly long[] m_LogNow = new long[AccessClearCounts.Count];
        private bool m_LogHasStart;
        private uint m_LogFrame;
        /// <summary>JR-T-078 step 0: the phase stamps of a sampled update (StampJob / TallyJob; the chain's jobs only).</summary>
        private NativeArray<long> m_Stamps;
        /// <summary>JR-T-078 step 0: the setting seen by the people instance's last update (a change gets one log line).</summary>
        private bool m_SeenOnKnown;
        private bool m_SeenOn;
        /// <summary>JR-T-078 step 2 (JR-T-076 item 3: the per-update car map, filled once): per entity index, the update stamp of the
        /// last car pass that saw a car take that lane (its current lane, first navigation lanes, next path elements); sized to
        /// the entity capacity, never cleared (a new stamp each update). An index past the array or a recycled index reads taken.</summary>
        private NativeArray<uint> m_Taken;
        private uint m_TakenStampNow, m_TakenSizeTick;
        private EntityQuery m_CarQuery;

        /// <summary>Running totals since load (main thread, never waits). False = the system is not running.</summary>
        public static unsafe bool Read(long[] totals)
        {
            if (totals == null || totals.Length < AccessClearCounts.Count) return false;
            lock (s_CountsLock)
            {
                if (!s_Counts.IsCreated) return false;
                long* p = (long*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(s_Counts);
                for (int i = 0; i < AccessClearCounts.Count; i++) totals[i] = System.Threading.Interlocked.Read(ref p[i]);
                return true;
            }
        }

        /// <summary>JR-T-078 step 0: the setting now (s_RuleOn is only the last update's copy and false before the first update).</summary>
        private static bool LiveRuleOn() => Mod.Settings != null ? Mod.Settings.PeopleKeepAccessesClear : AccessClear.DefaultOn;

        /// <summary>One line with the totals since load (the why API notes); null when the system is not running.</summary>
        public static string Summary()
        {
            var t = new long[AccessClearCounts.Count];
            if (!Read(t)) return null;
            return AccessClearCounts.Format(t, LiveRuleOn()) + " since load";
        }

        /// <summary>
        /// JR-T-061 (item 5): the walker readout, main thread only (JunctionRulesApi.WhyWalker). argsJson: null / "{}" = read the
        /// tracked walker's last record; {"walker":"index:version"} = track that walker (its record comes with its next update,
        /// within 16 frames); {"walker":null} / {"clear":true} = stop (no cost while nobody is tracked). Returns the readout JSON
        /// (Core PavementRoute.WalkerReadout.Json) as "current" (null before the first record) plus "tracking" and "notes";
        /// null + bad = argument error. Read-only: it completes the last update's jobs of the instance it reads (people or
        /// animals) and copies the record; it never writes game state.
        /// </summary>
        public static string WhyWalkerJson(string argsJson, out string bad)
        {
            if (!PavementRoute.ParseArgs(argsJson, out bool set, out long walker, out bad)) return null;
            if (set) s_WhyWalker = walker;
            long key = s_WhyWalker;
            var notes = new System.Collections.Generic.List<string>();
            string current = "null";
            World w = World.DefaultGameObjectInjectionWorld;
            if (key != 0 && w != null && w.IsCreated)
            {
                AccessClearSystem people = w.GetExistingSystemManaged<AccessClearSystem>();
                AccessClearSystem animals = w.GetExistingSystemManaged<AnimalAccessClearSystem>();
                PavementRoute.WalkerReadout r = people?.Readout(key) ?? animals?.Readout(key);
                if (r != null) { current = r.Json(); notes.AddRange(PavementRoute.Notes(r)); }
                else notes.Add(set ? "tracking: the first record comes with the walker's next update (within 16 frames) while they walk a pavement or building path" : "no record yet: the walker has not been updated on a walking lane since tracking started");
            }
            else if (key == 0) notes.Add("no walker tracked: pass {\"walker\":\"index:version\"}");
            if (!LiveRuleOn()) notes.Add("keep accesses clear is off: the corridors are not judged (counting only)");
            var sb = new System.Text.StringBuilder();
            sb.Append("\"tracking\":").Append(key == 0 ? "null" : "\"" + PavementRoute.Key(key) + "\"");
            sb.Append(",\"current\":").Append(current).Append(",\"notes\":[");
            for (int i = 0; i < notes.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(notes[i].Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
            }
            sb.Append(']');
            return sb.ToString();
        }

        /// <summary>JR-T-061: this instance's record of walker <paramref name="key"/> as plain data (null = none). Main thread.</summary>
        private PavementRoute.WalkerReadout Readout(long key)
        {
            if (!m_WhyRec.IsCreated) return null;
            m_Last.Complete();
            WhyRec rec = m_WhyRec[0];
            if (rec.Frame == 0 || rec.Walker == Entity.Null || JunctionWatch.Key(rec.Walker.Index, rec.Walker.Version) != key) return null;
            EntityManager em = EntityManager;
            PrefabSystem prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            var r = new PavementRoute.WalkerReadout
            {
                Walker = key, Frame = rec.Frame, X = rec.Position.x, Y = rec.Position.y, Z = rec.Position.z,
                Lane = KeyOf(rec.Lane), Held = rec.Held != 0, HeldSeconds = rec.HeldSeconds, Reason = (PavementRoute.Reason)rec.Reason,
                Verdict = rec.Verdict == 2 ? "hold" : rec.Verdict == 3 ? "released" : rec.Judged != 0 ? "go" : "not judged",
            };
            if (rec.Lane != Entity.Null && em.Exists(rec.Lane))
            {
                r.LanePrefab = PrefabName(em, prefabs, rec.Lane);
                if (em.HasComponent<Owner>(rec.Lane))
                {
                    Entity owner = em.GetComponentData<Owner>(rec.Lane).m_Owner;
                    r.LaneOwner = KeyOf(owner);
                    r.OwnerPrefab = PrefabName(em, prefabs, owner);
                }
            }
            for (int i = 0; i < rec.Cors.Length; i++)
            {
                WhyCor c = rec.Cors[i];
                var row = new PavementRoute.CorridorRow
                {
                    Kind = (PavementRoute.Kind)c.Kind, Access = KeyOf(c.Access), Building = KeyOf(c.Building), Car = KeyOf(c.Car),
                    CarLane = KeyOf(c.CarLane), Closed = c.Closed != 0, Gap = c.Gap, Speed = c.Speed, Lead = c.Lead,
                    Eta = c.Closed != 0 ? PavementRoute.Eta(c.Gap, c.Speed) : float.NaN,
                    Dy = float.IsNaN(c.CarY) ? float.NaN : c.CarY - rec.Position.y, Reason = (PavementRoute.Reason)c.Reason,
                    Walk = (PavementRoute.Walk)c.Walk, RouteLanes = c.RouteLanes, NextLanes = c.NextLanes,
                    CarsTruncated = c.WhySeen > c.WhyRows, CarsSeen = c.WhySeen,
                    BuiltFrame = c.Built, Reused = PavementRoute.ReusedRow(c.Built, rec.Frame),   // JR-T-065b
                };
                if (c.Access != Entity.Null && m_WhyCars.IsCreated && m_WhyCars.TryGetFirstValue(c.Access, out WhyCar wc, out var it))
                {
                    do
                    {
                        row.Cars.Add(new PavementRoute.CarRow
                        {
                            Car = KeyOf(wc.Car), Lane = KeyOf(wc.Lane), Gap = wc.Gap, Speed = wc.Speed, Lead = wc.Lead,
                            Eta = PavementRoute.Eta(wc.Gap, wc.Speed), Dy = float.IsNaN(wc.Y) ? float.NaN : wc.Y - rec.Position.y,
                            Takes = wc.Takes != 0, Closes = wc.Closes != 0,
                        });
                    } while (m_WhyCars.TryGetNextValue(out wc, ref it));
                    row.Cars.Sort((a, b) => a.Gap.CompareTo(b.Gap));
                    if (row.Cars.Count > 16) { row.Cars.RemoveRange(16, row.Cars.Count - 16); row.CarsTruncated = true; }   // bounded: the 16 nearest (JR-T-061f: noted)
                }
                r.Corridors.Add(row);
            }
            return r;
        }

        private static long KeyOf(Entity e) => e == Entity.Null ? 0 : JunctionWatch.Key(e.Index, e.Version);

        private static string PrefabName(EntityManager em, PrefabSystem prefabs, Entity e)
        {
            if (prefabs == null || !em.HasComponent<PrefabRef>(e)) return null;
            try { return prefabs.GetPrefabName(em.GetComponentData<PrefabRef>(e).m_Prefab); }
            catch { return null; }
        }

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_ObjectSearchSystem = World.GetOrCreateSystemManaged<Game.Objects.SearchSystem>();
            m_HumanQuery = ForAnimals
                ? GetEntityQuery(ComponentType.ReadOnly<Animal>(), ComponentType.ReadOnly<UpdateFrame>(),
                    ComponentType.ReadOnly<AnimalCurrentLane>(), ComponentType.ReadOnly<AnimalNavigation>(), ComponentType.ReadOnly<Blocker>(),
                    ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>())
                : GetEntityQuery(ComponentType.ReadOnly<Human>(), ComponentType.ReadOnly<UpdateFrame>(),
                    ComponentType.ReadOnly<HumanCurrentLane>(), ComponentType.ReadOnly<HumanNavigation>(), ComponentType.ReadOnly<Blocker>(),
                    ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.ReadOnly<PrefabRef>(),
                    ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_States = new NativeParallelHashMap<Entity, AccessClear.State>(256, Allocator.Persistent);
            m_CorrStates = new NativeParallelHashMap<Entity, AccessCorridor.WalkerState>(256, Allocator.Persistent);
            m_Near = new NativeParallelHashMap<Entity, NearAccesses>(64, Allocator.Persistent);
            m_Static = new NativeParallelHashMap<Entity, MouthStatic>(256, Allocator.Persistent);
            m_LaneAccs = new NativeParallelHashMap<Entity, LaneAccs>(1024, Allocator.Persistent);
            m_PaveAccs = new NativeParallelHashMap<Entity, PaveAccs>(1024, Allocator.Persistent);
            m_Keys = new NativeList<Entity>(256, Allocator.Persistent);
            m_Kinds = new NativeList<byte>(256, Allocator.Persistent);
            m_KeyIndex = new NativeParallelHashMap<Entity, int>(256, Allocator.Persistent);
            m_Built = new NativeList<Corridor>(256, Allocator.Persistent);
            m_Bodies = new NativeList<CorridorBody>(256, Allocator.Persistent);
            m_PrevKeyIndex = new NativeParallelHashMap<Entity, int>(256, Allocator.Persistent);
            m_PrevBuilt = new NativeList<Corridor>(256, Allocator.Persistent);
            m_PrevBodies = new NativeList<CorridorBody>(256, Allocator.Persistent);
            m_Blocked = new NativeParallelHashSet<Entity>(1024, Allocator.Persistent);
            m_PaveRes = new NativeList<PaveRes>(256, Allocator.Persistent);
            m_PaveClaim = new NativeParallelHashMap<Entity, byte>(256, Allocator.Persistent);
            m_PaveNew = new NativeParallelHashMap<Entity, PaveAccs>(256, Allocator.Persistent);
            m_MaxHalf = new NativeReference<float>(0f, Allocator.Persistent);
            m_CarBlockerQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Car>(), ComponentType.ReadOnly<Blocker>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            });
            m_CarPrefabQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CarData>(), ComponentType.ReadOnly<ObjectGeometryData>() },
                Options = EntityQueryOptions.IncludePrefab | EntityQueryOptions.IncludeDisabledEntities,
            });
            m_Fresh = new NativeList<MouthStatic>(256, Allocator.Persistent);
            m_FreshFlag = new NativeList<byte>(256, Allocator.Persistent);
            m_Pre = new NativeList<WalkerPre>(256, Allocator.Persistent);
            m_Navs = new NativeList<HumanNavigation>(256, Allocator.Persistent);
            m_Blockers = new NativeList<Blocker>(256, Allocator.Persistent);
            m_Plans = new NativeList<WalkerPlan>(256, Allocator.Persistent);
            m_HasPlan = new NativeList<byte>(256, Allocator.Persistent);
            m_Judged = new NativeList<Judgement>(256, Allocator.Persistent);
            m_LaneClaim = new NativeParallelHashMap<Entity, byte>(1024, Allocator.Persistent);
            m_LaneRes = new NativeParallelHashMap<Entity, LaneRes>(1024, Allocator.Persistent);
            m_NearClaim = new NativeParallelHashMap<Entity, byte>(256, Allocator.Persistent);
            m_NearRes = new NativeParallelHashMap<Entity, NearRes>(256, Allocator.Persistent);
            m_WhyRec = new NativeArray<WhyRec>(1, Allocator.Persistent, NativeArrayOptions.ClearMemory);
            m_WhyKeys = new NativeParallelHashSet<Entity>(16, Allocator.Persistent);
            m_WhyCars = new NativeParallelMultiHashMap<Entity, WhyCar>(16, Allocator.Persistent);
            m_Stamps = new NativeArray<long>(kStamps, Allocator.Persistent, NativeArrayOptions.ClearMemory);
            m_Taken = new NativeArray<uint>(1, Allocator.Persistent, NativeArrayOptions.ClearMemory);   // sized on the first gated update
            // JR-T-078 step 2: every car (Candidate needs Car), as the closing-car finders see them on the lanes
            m_CarQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Car>() },
                Options = EntityQueryOptions.IncludeDisabledEntities,
            });
            if (!s_GateModeSet)
            {
                s_GateMode = CorridorPlan.GateModeOf(System.Environment.GetEnvironmentVariable("JR_B2_GATE"));
                s_GateModeSet = true;
                if (!ForAnimals) Mod.log.Info("settings (B2): live-access gate " + CorridorPlan.GateName(s_GateMode));
            }
            lock (s_CountsLock)
            {
                if (!s_Counts.IsCreated) s_Counts = new NativeArray<long>(AccessClearCounts.Count, Allocator.Persistent, NativeArrayOptions.ClearMemory);
                s_CountsUsers++;
            }
        }

        [Preserve]
        protected override void OnDestroy()
        {
            Dependency.Complete();
            if (m_States.IsCreated) m_States.Dispose();
            if (m_CorrStates.IsCreated) m_CorrStates.Dispose();
            if (m_Near.IsCreated) m_Near.Dispose();
            if (m_Static.IsCreated) m_Static.Dispose();
            if (m_LaneAccs.IsCreated) m_LaneAccs.Dispose();
            if (m_PaveAccs.IsCreated) m_PaveAccs.Dispose();
            if (m_Keys.IsCreated) m_Keys.Dispose();
            if (m_Kinds.IsCreated) m_Kinds.Dispose();
            if (m_KeyIndex.IsCreated) m_KeyIndex.Dispose();
            if (m_Built.IsCreated) m_Built.Dispose();
            if (m_Bodies.IsCreated) m_Bodies.Dispose();
            if (m_PrevKeyIndex.IsCreated) m_PrevKeyIndex.Dispose();
            if (m_PrevBuilt.IsCreated) m_PrevBuilt.Dispose();
            if (m_PrevBodies.IsCreated) m_PrevBodies.Dispose();
            if (m_Blocked.IsCreated) m_Blocked.Dispose();
            if (m_PaveRes.IsCreated) m_PaveRes.Dispose();
            if (m_PaveClaim.IsCreated) m_PaveClaim.Dispose();
            if (m_PaveNew.IsCreated) m_PaveNew.Dispose();
            if (m_MaxHalf.IsCreated) m_MaxHalf.Dispose();
            if (m_Fresh.IsCreated) m_Fresh.Dispose();
            if (m_FreshFlag.IsCreated) m_FreshFlag.Dispose();
            if (m_Pre.IsCreated) m_Pre.Dispose();
            if (m_Navs.IsCreated) m_Navs.Dispose();
            if (m_Blockers.IsCreated) m_Blockers.Dispose();
            if (m_Plans.IsCreated) m_Plans.Dispose();
            if (m_HasPlan.IsCreated) m_HasPlan.Dispose();
            if (m_Judged.IsCreated) m_Judged.Dispose();
            if (m_LaneClaim.IsCreated) m_LaneClaim.Dispose();
            if (m_LaneRes.IsCreated) m_LaneRes.Dispose();
            if (m_NearClaim.IsCreated) m_NearClaim.Dispose();
            if (m_NearRes.IsCreated) m_NearRes.Dispose();
            if (m_WhyRec.IsCreated) m_WhyRec.Dispose();
            if (m_WhyKeys.IsCreated) m_WhyKeys.Dispose();
            if (m_WhyCars.IsCreated) m_WhyCars.Dispose();
            if (m_Stamps.IsCreated) m_Stamps.Dispose();
            if (m_Taken.IsCreated) m_Taken.Dispose();
            lock (s_CountsLock)
            {
                // the jobs are complete (above); a reader on the API thread holds the lock while it reads, so it never sees a freed buffer
                if (--s_CountsUsers <= 0)
                {
                    s_CountsUsers = 0;
                    if (s_Counts.IsCreated) s_Counts.Dispose();
                    s_Counts = default;
                }
            }
            base.OnDestroy();
        }

        /// <summary>JR-T-059: a loaded game: every cached key may name a new entity (the static caches are dropped next update).</summary>
        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_Loaded = true;
        }

        [Preserve]
        protected override void OnUpdate()
        {
            bool on = Mod.Settings != null ? Mod.Settings.PeopleKeepAccessesClear : AccessClear.DefaultOn;
            s_RuleOn = on;
            uint frame = m_SimulationSystem.frameIndex;
            if (!ForAnimals) LogInterval(frame);   // one log line for both instances (shared counters)
            if (!ForAnimals)
            {
                // JR-T-078 step 0: the label's source (updates on / off) and one line when the setting changes in game (the
                // "settings (B2)" line is written only at load)
                Body.AddTo(s_Counts, on ? AccessClearCounts.UpdatesOn : AccessClearCounts.UpdatesOff, 1);
                if (m_SeenOnKnown && m_SeenOn != on) Mod.log.Info("settings (B2): people keep building accesses clear changed to " + (on ? "on" : "off"));
                m_SeenOn = on;
                m_SeenOnKnown = true;
            }
            if (!on && m_StatesUsed)
            {
                Dependency.Complete();
                m_States.Clear();
                m_CorrStates.Clear();
                m_Near.Clear();
                m_StatesUsed = false;
            }
            if (on) m_StatesUsed = true;
            // JR-T-059: the static caches are kept across updates only while the watcher runs; dropped on a net change (and again
            // the update after), a load and the sweep
            bool useStatic = AccessLaneWatchSystem.Alive;
            uint generation = AccessLaneWatchSystem.Generation;
            bool moved = generation != m_SeenGeneration;
            bool sweep = frame % kSweepEvery == 0;
            bool drop = CorridorPlan.Invalidate(moved, m_DropNext, m_Loaded, sweep) || !useStatic;
            m_DropNext = moved;
            m_SeenGeneration = generation;
            m_Loaded = false;
            // JR-T-065b (step 3): last update's build lists become the reuse source, the older pair is refilled this update
            // (PrepareJob clears it); reuse only while the static caches are kept (same invalidation: net change, load, sweep)
            (m_KeyIndex, m_PrevKeyIndex) = (m_PrevKeyIndex, m_KeyIndex);
            (m_Built, m_PrevBuilt) = (m_PrevBuilt, m_Built);
            (m_Bodies, m_PrevBodies) = (m_PrevBodies, m_Bodies);
            bool reuse = CorridorPlan.ReuseAllowed(drop);
            long whyKey = s_WhyWalker;
            Entity whyWalker = whyKey != 0 ? new Entity { Index = JunctionWatch.KeyIndex(whyKey), Version = JunctionWatch.KeyVersion(whyKey) } : Entity.Null;
            var slice = new UpdateFrame(frame % 16);
            m_HumanQuery.ResetFilter();
            m_HumanQuery.SetSharedComponentFilter(slice);
            var body = new Body
            {
                m_PathOwnerData = GetComponentLookup<PathOwner>(true),
                m_PathElements = GetBufferLookup<PathElement>(true),
                m_PedestrianLaneData = GetComponentLookup<Game.Net.PedestrianLane>(true),
                m_CarLaneData = GetComponentLookup<Game.Net.CarLane>(true),
                m_CurveData = GetComponentLookup<Curve>(true),
                m_LaneData = GetComponentLookup<Lane>(true),
                m_OwnerData = GetComponentLookup<Owner>(true),
                m_BuildingData = GetComponentLookup<Game.Buildings.Building>(true),
                m_NodeLaneData = GetComponentLookup<NodeLane>(true),
                m_PrefabRefData = GetComponentLookup<PrefabRef>(true),
                m_NetLaneData = GetComponentLookup<NetLaneData>(true),
                m_NetData = GetComponentLookup<NetData>(true),   // JR-T-058b: a public-transport road is not a pedestrian street
                m_ParkingLaneData = GetComponentLookup<Game.Net.ParkingLane>(true),   // JR-T-058: the bay target of a car's route
                m_PrefabParkingLaneData = GetComponentLookup<ParkingLaneData>(true),
                m_ConnectionLaneData = GetComponentLookup<Game.Net.ConnectionLane>(true),
                m_Walkers = Walkers.Create(ref CheckedStateRef),   // JR-T-052b: people and animals (kind, lane, speeds)
                m_GeometryData = GetComponentLookup<ObjectGeometryData>(true),
                m_CarData = GetComponentLookup<Car>(true),
                m_VehicleData = GetComponentLookup<Vehicle>(true),
                m_PrefabCarData = GetComponentLookup<CarData>(true),
                m_ControllerData = GetComponentLookup<Controller>(true),
                m_MovingData = GetComponentLookup<Moving>(true),
                m_TransformData = GetComponentLookup<Game.Objects.Transform>(true),
                m_BlockerData = GetComponentLookup<Blocker>(true),
                m_GroupMemberData = GetComponentLookup<GroupMember>(true),
                m_GroupCreatures = GetBufferLookup<GroupCreature>(true),
                m_WaypointData = GetComponentLookup<Waypoint>(true),
                m_TaxiStandData = GetComponentLookup<TaxiStand>(true),
                m_LaneOverlaps = GetBufferLookup<LaneOverlap>(true),
                m_LaneObjects = GetBufferLookup<LaneObject>(true),
                m_SubLanes = GetBufferLookup<Game.Net.SubLane>(true),
                m_ConnectedNodes = GetBufferLookup<Game.Net.ConnectedNode>(true),   // JR-T-058n: the building of an access lane
                m_ConnectedEdges = GetBufferLookup<Game.Net.ConnectedEdge>(true),
                m_NavigationLanes = GetBufferLookup<CarNavigationLane>(true),
                m_CarLaneObjData = GetComponentLookup<CarCurrentLane>(true),
                m_EdgeData = GetComponentLookup<Game.Net.Edge>(true),   // JR-T-061
                m_ParkedCarData = GetComponentLookup<ParkedCar>(true),
                m_MovingTree = m_ObjectSearchSystem.GetMovingSearchTree(true, out JobHandle treeDeps),
                m_Counts = s_Counts,
            };
            // JR-T-062 phases. Only KEYS (route cap order) and APPLY (B2 reads walkers applied earlier) are serial, and they touch
            // only walkers with work; every per-walker read, per-lane read and corridor build runs on the worker threads.
            // The walker slots: the slice's walkers in the query's chunk order (the order 1.6.9's serial jobs walked them).
            int walkers = m_HumanQuery.CalculateEntityCount();
            int cars = m_CarBlockerQuery.CalculateEntityCount();   // JR-T-065a: room for every car's blocker
            NativeArray<int> baseIndex = m_HumanQuery.CalculateBaseEntityIndexArrayAsync(Allocator.TempJob, Dependency, out JobHandle baseDeps);
            if (!ForAnimals) Body.AddTo(s_Counts, AccessClearCounts.UpdateWalkers, walkers);
            // JR-T-078 step 0: phase timing on 16 consecutive updates in every 256 frames (stamp jobs beside the chain; no data)
            bool timing = ((frame >> 4) & 15u) == 0u;
            JobHandle start = JobHandle.CombineDependencies(JobHandle.CombineDependencies(Dependency, treeDeps, baseDeps), m_Last);
            JobHandle stamps = timing ? Stamp(0, start) : default;
            JobHandle h = new PrepareJob
            {
                m_Keys = m_Keys, m_Kinds = m_Kinds, m_KeyIndex = m_KeyIndex, m_Built = m_Built, m_Bodies = m_Bodies, m_Fresh = m_Fresh, m_FreshFlag = m_FreshFlag,
                m_Blocked = m_Blocked, m_MaxHalf = m_MaxHalf, m_CarCount = cars,
                m_PaveRes = m_PaveRes, m_PaveClaim = m_PaveClaim, m_PaveNew = m_PaveNew,
                m_Pre = m_Pre, m_Navs = m_Navs, m_Blockers = m_Blockers, m_Plans = m_Plans, m_HasPlan = m_HasPlan, m_Judged = m_Judged,
                m_LaneClaim = m_LaneClaim, m_LaneRes = m_LaneRes, m_NearClaim = m_NearClaim, m_NearRes = m_NearRes,
                m_Static = m_Static, m_LaneAccs = m_LaneAccs, m_PaveAccs = m_PaveAccs,
                m_Counts = s_Counts, m_Drop = drop, m_CountDrop = useStatic, m_Count = walkers,
            }.Schedule(start);   // JR-T-065b: the last chain read the lists swapped above
            // JR-T-078 step 1: the corridor chain (prefilter inputs, ASSEMBLE, CACHES, KEYS, BUILD, STATICS, JUDGE) runs only when the
            // rule is on and the slice has walkers. Off, PRE marks no walker judged (Valid needs the rule), so ASSEMBLE would only
            // zero HasPlan, the lane maps stay empty, KEYS would find no key and APPLY reads HasPlan / Judged only with the rule on:
            // skipping them changes nothing. KEYS still runs (no plans) for the why readout's per-update clear.
            bool chain = on && walkers > 0;
            // the prefilter's inputs read only cars and car prefabs: beside PRE (ASSEMBLE waits)
            JobHandle prepared = h;
            JobHandle reach = default;
            if (chain)
            {
                reach = new MaxHalfJob { m_GeometryType = GetComponentTypeHandle<ObjectGeometryData>(true), m_MaxHalf = m_MaxHalf }.Schedule(m_CarPrefabQuery, prepared);
                reach = new BlockedJob { m_BlockerType = GetComponentTypeHandle<Blocker>(true), m_Blocked = m_Blocked.AsParallelWriter() }.ScheduleParallel(m_CarBlockerQuery, reach);
            }
            // JR-T-078 step 2: the live-access gate's car pass (every car's taken lanes, stamped), beside PRE; BUILD waits for it.
            // Only with the static caches (the gate reads the cached mouth static) and the gate not off.
            byte gateMode = s_GateMode;
            bool gate = chain && useStatic && gateMode != CorridorPlan.GateOff;
            JobHandle carPass = default;
            if (gate)
            {
                // sized from the world's entity count (re-read every 256 gated updates; indices past the map read as taken: safe)
                if ((m_TakenSizeTick++ & 255u) == 0u)
                {
                    int count = EntityManager.UniversalQuery.CalculateEntityCountWithoutFiltering();
                    int want = count + count / 2 + 4096;
                    if (m_Taken.Length < count + count / 4)
                    {
                        m_Last.Complete();   // the last chain's BUILD read the old array
                        if (m_Taken.IsCreated) m_Taken.Dispose();
                        m_Taken = new NativeArray<uint>(want, Allocator.Persistent, NativeArrayOptions.ClearMemory);
                    }
                }
                if (++m_TakenStampNow == 0u) m_TakenStampNow = 1u;   // 0 = never stamped
                carPass = new CarPassJob
                {
                    m_LaneType = GetComponentTypeHandle<CarCurrentLane>(true),
                    m_NavType = GetBufferTypeHandle<CarNavigationLane>(true),
                    m_PathOwnerType = GetComponentTypeHandle<PathOwner>(true),
                    m_PathType = GetBufferTypeHandle<PathElement>(true),
                    m_Taken = m_Taken, m_Stamp = m_TakenStampNow,
                }.ScheduleParallel(m_CarQuery, start);
            }
            // 1. PRE (worker threads, read-only walker handles): every walker of the slice read once into its slot
            // 2. LANES, fused into PRE (JR-T-078 step 1): each walking lane met once: its access lanes (lane cache) and, for a current
            //    lane, its proximity result (m_Near: pre-gate, 16-frame search); the caches are only read here (written in CACHES)
            h = new PreJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_CurrentLaneType = GetComponentTypeHandle<HumanCurrentLane>(true),
                m_AnimalLaneType = GetComponentTypeHandle<AnimalCurrentLane>(true),
                m_NavigationType = GetComponentTypeHandle<HumanNavigation>(true),
                m_AnimalNavigationType = GetComponentTypeHandle<AnimalNavigation>(true),
                m_BlockerType = GetComponentTypeHandle<Blocker>(true),
                m_TransformType = GetComponentTypeHandle<Game.Objects.Transform>(true),
                m_PrefabRefType = GetComponentTypeHandle<PrefabRef>(true),
                m_BaseIndex = baseIndex,
                m_B = body,
                m_Pre = m_Pre.AsDeferredJobArray(), m_Navs = m_Navs.AsDeferredJobArray(), m_Blockers = m_Blockers.AsDeferredJobArray(),
                m_RuleOn = on,
                m_WhyWalker = whyWalker, m_WhyRec = m_WhyRec, m_Frame = frame,
                m_LaneWork = new LaneWork
                {
                    m_Near = m_Near, m_LaneAccs = m_LaneAccs,
                    m_LaneClaim = m_LaneClaim.AsParallelWriter(), m_LaneRes = m_LaneRes.AsParallelWriter(),
                    m_NearClaim = m_NearClaim.AsParallelWriter(), m_NearRes = m_NearRes.AsParallelWriter(),
                    m_Frame = frame, m_UseStatic = useStatic,
                },
            }.ScheduleParallel(m_HumanQuery, h);
            baseIndex.Dispose(h);
            if (timing) stamps = JobHandle.CombineDependencies(stamps, Stamp(1, h));
            // JR-T-065a (step 6): B2's pavement spans for APPLY, read on the worker threads beside the corridor phases (off the
            // serial path); the new cache entries written after (nothing later this update reads the cache)
            JobHandle pave = new PaveJob
            {
                m_B = body, m_Pre = m_Pre.AsDeferredJobArray(), m_PaveRes = m_PaveRes.AsDeferredJobArray(), m_PaveAccs = m_PaveAccs,
                m_PaveClaim = m_PaveClaim.AsParallelWriter(), m_PaveNew = m_PaveNew.AsParallelWriter(), m_UseStatic = useStatic,
            }.Schedule(m_Pre, kBatch, h);
            JobHandle paveCache = new PaveCacheJob { m_PaveNew = m_PaveNew, m_PaveAccs = m_PaveAccs }.Schedule(pave);
            JobHandle caches = default, statics = default;
            if (chain)
            {
                // 3. ASSEMBLE (worker threads): each walker's corridor keys from its lanes' results, in 1.6.8's order
                h = new AssembleJob
                {
                    m_B = body,
                    m_Pre = m_Pre.AsDeferredJobArray(), m_LaneRes = m_LaneRes, m_NearRes = m_NearRes,
                    m_Plans = m_Plans.AsDeferredJobArray(), m_HasPlan = m_HasPlan.AsDeferredJobArray(),
                    m_UseStatic = useStatic,
                    m_Blocked = m_Blocked, m_MaxHalf = m_MaxHalf, m_WhyWalker = whyWalker,
                }.Schedule(m_Pre, kBatch, JobHandle.CombineDependencies(h, reach));
            }
            if (timing) stamps = JobHandle.CombineDependencies(stamps, Stamp(2, h));
            // the lane results into the caches (serial, once per lane met; off the critical path: nothing later this update reads them)
            if (chain) caches = new CacheJob { m_LaneRes = m_LaneRes, m_NearRes = m_NearRes, m_LaneAccs = m_LaneAccs, m_Near = m_Near }.Schedule(h);
            // 4. KEYS (serial, walker slot order = 1.6.8's): every key once, classified on its first encounter (the route cap)
            if (chain || whyWalker != Entity.Null)
            {
                h = new KeyJob
                {
                    m_B = body,
                    m_Plans = m_Plans, m_HasPlan = m_HasPlan, m_NoPlans = !chain,
                    m_Keys = m_Keys, m_Kinds = m_Kinds, m_KeyIndex = m_KeyIndex, m_Built = m_Built, m_Bodies = m_Bodies, m_Fresh = m_Fresh, m_FreshFlag = m_FreshFlag,
                    m_WhyWalker = whyWalker, m_WhyRec = m_WhyRec, m_WhyKeys = m_WhyKeys, m_WhyCars = m_WhyCars, m_Frame = frame,
                }.Schedule(h);
            }
            if (timing) stamps = JobHandle.CombineDependencies(stamps, Stamp(3, h));
            if (chain)
            {
                // 5. BUILD every key once, on the worker threads (a corridor reads the net and the cars, never a walker this system writes)
                h = new BuildJob
                {
                    m_B = body,
                    m_Keys = m_Keys.AsDeferredJobArray(), m_Kinds = m_Kinds.AsDeferredJobArray(), m_Static = m_Static,
                    m_Fresh = m_Fresh.AsDeferredJobArray(), m_FreshFlag = m_FreshFlag.AsDeferredJobArray(),
                    m_Built = m_Built.AsDeferredJobArray(), m_Bodies = m_Bodies.AsDeferredJobArray(), m_Frame = frame, m_UseStatic = useStatic,
                    m_Reuse = reuse, m_PrevKeyIndex = m_PrevKeyIndex, m_PrevBuilt = m_PrevBuilt.AsDeferredJobArray(), m_PrevBodies = m_PrevBodies.AsDeferredJobArray(),
                    m_Track = whyWalker != Entity.Null, m_WhyKeys = m_WhyKeys, m_WhyCars = m_WhyCars.AsParallelWriter(),
                    m_GateMode = gate ? gateMode : CorridorPlan.GateOff, m_Taken = m_Taken, m_TakenStamp = m_TakenStampNow,
                }.Schedule(m_Keys, kBuildBatch, JobHandle.CombineDependencies(h, carPass));
            }
            if (timing) stamps = JobHandle.CombineDependencies(stamps, Stamp(4, h));
            if (chain)
            {
                // the mouth statics read this update into the cache (serial, per miss; off the critical path)
                statics = new StaticJob { m_Keys = m_Keys, m_Fresh = m_Fresh, m_FreshFlag = m_FreshFlag, m_Static = m_Static }.Schedule(h);
                // 6. JUDGE every planned walker, on the worker threads (a judgement reads the walker's own lane / path / position and the corridors)
                h = new JudgeJob
                {
                    m_B = body,
                    m_Plans = m_Plans.AsDeferredJobArray(), m_HasPlan = m_HasPlan.AsDeferredJobArray(), m_KeyIndex = m_KeyIndex, m_Built = m_Built.AsDeferredJobArray(),
                    m_Bodies = m_Bodies.AsDeferredJobArray(),
                    m_Judged = m_Judged.AsDeferredJobArray(),
                    m_WhyWalker = whyWalker, m_WhyRec = m_WhyRec,
                }.Schedule(m_Plans, kBatch, h);
            }
            if (timing) stamps = JobHandle.CombineDependencies(stamps, Stamp(5, JobHandle.CombineDependencies(h, statics)));
            // 7. APPLY (serial, walker slot order, only the walkers with work): B2 and the corridor holds, as 1.6.8; a changed walker is
            //    written through lookups (no chunk write handles over the slice)
            var job = new ClearJob
            {
                m_LaneW = GetComponentLookup<HumanCurrentLane>(false),
                m_NavW = GetComponentLookup<HumanNavigation>(false),
                m_AnimalLaneW = GetComponentLookup<AnimalCurrentLane>(false),   // JR-T-052b
                m_AnimalNavW = GetComponentLookup<AnimalNavigation>(false),
                m_BlockerW = GetComponentLookup<Blocker>(false),
                m_B = body,
                m_Pre = m_Pre, m_Navs = m_Navs, m_Blockers = m_Blockers,
                m_States = m_States,
                m_CorrStates = m_CorrStates,
                m_PaveRes = m_PaveRes,
                m_HasPlan = m_HasPlan,
                m_Judged = m_Judged,
                m_Frame = frame,
                m_RuleOn = on,
                m_UseStatic = useStatic,
                m_WhyWalker = whyWalker,
                m_WhyRec = m_WhyRec,
            };
            h = job.Schedule(JobHandle.CombineDependencies(h, pave));
            if (timing) stamps = JobHandle.CombineDependencies(stamps, Stamp(6, h), Stamp(7, paveCache));
            m_ObjectSearchSystem.AddMovingSearchTreeReader(h);
            h = JobHandle.CombineDependencies(h, caches, statics);
            h = JobHandle.CombineDependencies(h, paveCache);
            if (sweep) h = new SweepJob { m_States = m_States, m_CorrStates = m_CorrStates, m_Near = m_Near, m_Frame = frame }.Schedule(h);
            if (timing) h = new TallyJob { m_Stamps = m_Stamps, m_Counts = s_Counts, m_Frequency = Stopwatch.Frequency }.Schedule(JobHandle.CombineDependencies(h, stamps));
            Dependency = h;
            m_Last = h;
        }


        /// <summary>Main thread: a log line with the counts of the last interval, only when something was counted.</summary>
        private void LogInterval(uint frame)
        {
            if (!m_LogHasStart)
            {
                m_LogHasStart = Read(m_LogStart);
                m_LogFrame = frame;
                return;
            }
            uint frames = unchecked(frame - m_LogFrame);
            if (frames < kLogEvery) return;
            m_LogFrame = frame;
            if (!Read(m_LogNow)) return;
            var d = new long[AccessClearCounts.Count];
            for (int i = 0; i < d.Length; i++) { d[i] = m_LogNow[i] - m_LogStart[i]; m_LogStart[i] = m_LogNow[i]; }
            if (AccessClearCounts.Any(d)) Mod.log.Info(AccessClearCounts.Format(d, s_RuleOn, frames) + " in the last " + (kLogEvery / 60u) + " s");
        }

        /// <summary>JR-T-078 step 0: one phase stamp of a sampled update, after <paramref name="after"/>.</summary>
        private JobHandle Stamp(int index, JobHandle after) => new StampJob { m_Stamps = m_Stamps, m_Index = index }.Schedule(after);

        /// <summary>JR-T-078 step 0: the time stamp of one phase boundary (managed, not Burst: Stopwatch; reads and writes nothing else).</summary>
        private struct StampJob : IJob
        {
            [NativeDisableContainerSafetyRestriction] public NativeArray<long> m_Stamps;
            public int m_Index;

            public void Execute() => m_Stamps[m_Index] = Stopwatch.GetTimestamp();
        }

        /// <summary>JR-T-078 step 0: the sampled update's phase times (microseconds) into the counters, after the whole chain.</summary>
        private struct TallyJob : IJob
        {
            [NativeDisableContainerSafetyRestriction] public NativeArray<long> m_Stamps;
            [NativeDisableContainerSafetyRestriction] public NativeArray<long> m_Counts;
            public long m_Frequency;

            public void Execute()
            {
                long end = Stopwatch.GetTimestamp();
                Body.AddTo(m_Counts, AccessClearCounts.TimeSamples, 1);
                Add(AccessClearCounts.TimePre, m_Stamps[1] - m_Stamps[0]);
                Add(AccessClearCounts.TimeAssemble, m_Stamps[2] - m_Stamps[1]);
                Add(AccessClearCounts.TimeKey, m_Stamps[3] - m_Stamps[2]);
                Add(AccessClearCounts.TimeBuild, m_Stamps[4] - m_Stamps[3]);
                Add(AccessClearCounts.TimeJudge, m_Stamps[5] - m_Stamps[4]);
                Add(AccessClearCounts.TimeApply, m_Stamps[6] - m_Stamps[5]);
                Add(AccessClearCounts.TimePave, m_Stamps[7] - m_Stamps[1]);
                Add(AccessClearCounts.TimeTotal, end - m_Stamps[0]);
            }

            private void Add(int slot, long ticks) => Body.AddTo(m_Counts, slot, m_Frequency > 0 ? System.Math.Max(0L, ticks) * 1000000L / m_Frequency : 0L);
        }

        /// <summary>The access overlaps of one pavement lane, merged into spans (curve deltas). The car lanes of a span are read
        /// again from the overlap buffer (every lane over the span, review F8), so none are kept here.</summary>
        private struct Accesses
        {
            /// <summary>Widened spans (JR-T-051b): where people stand (places, standing counters, room).</summary>
            public AccessClear.Spans Spans;
            /// <summary>JR-T-051c: the game's own (unwidened) car spans, merged per drive: give-way is judged on these.</summary>
            public AccessClear.Spans Game;
            /// <summary>JR-T-051b: per span, half the widest access car lane width over it (m).</summary>
            public AccessClear.HalfWidths Half;

            /// <summary>Adds one access overlap; an overlap that meets an existing span widens it (the same access, other direction).</summary>
            public void Add(float lo, float hi, float halfWidth)
            {
                for (int i = 0; i < Spans.Count; i++)
                {
                    float l = Spans.Lo(i), h = Spans.Hi(i);
                    if (lo > h || hi < l) continue;
                    Spans.Set(i, math.min(lo, l), math.max(hi, h));
                    Half.Max(i, halfWidth);
                    return;
                }
                if (Spans.Add(lo, hi)) Half.Max(Spans.Count - 1, halfWidth);
            }
        }

        /// <summary>JR-T-053: corridor points (x, z, half width) of a car's path near an access (Core AccessCorridor.IPoints; 42 max).
        /// JR-T-061: Ys = each point's height (world y; added with the point, Core PavementRoute.HeightBand).</summary>
        private struct CorridorPts : AccessCorridor.IPoints
        {
            public FixedList512Bytes<float3> P;
            public FixedList512Bytes<float> Ys;
            public int Count => P.Length;
            public float X(int i) => P[i].x;
            public float Z(int i) => P[i].y;
            public float H(int i) => P[i].z;
            public void SetH(int i, float h) { float3 v = P[i]; v.z = h; P[i] = v; }
            public float Y(int i) => i < Ys.Length ? Ys[i] : float.NaN;
            /// <summary>JR-T-061: one point (world position: x, z and its height).</summary>
            public void Add(float3 q) { P.Add(new float3(q.xz, 0f)); Ys.Add(q.y); }
        }

        /// <summary>JR-T-053: a walker's route samples (x, z, lane slot: 0 = current lane, curve delta; 31 max). JR-T-061: Ys = heights.</summary>
        private struct RoutePts : AccessCorridor.IPoints
        {
            public FixedList512Bytes<float4> P;
            public FixedList128Bytes<float> Ys;
            public int Count => P.Length;
            public float X(int i) => P[i].x;
            public float Z(int i) => P[i].y;
            public float H(int i) => 0f;
            public void SetH(int i, float h) { }
            public float Y(int i) => i < Ys.Length ? Ys[i] : float.NaN;
            public void Add(float4 q, float y) { P.Add(q); Ys.Add(y); }
        }

        /// <summary>JR-T-061: one pavement route lane of an access lane (static): a car at curve delta x on it is (TEnd - x) * length + After route metres from the crossing (Core PavementRoute.Gap).</summary>
        private struct RouteLane
        {
            public Entity Lane;
            public float TEnd;
            public float After;
        }

        /// <summary>JR-T-061: one car the readout's tracked walker's corridor checked (BUILD, only for that walker's keys).</summary>
        private struct WhyCar
        {
            public Entity Car, Lane;
            public float Gap, Speed, Lead, Y;
            public byte Takes, Closes;
        }

        /// <summary>JR-T-061f (review F4): the readout's car-row writer of one key (BUILD: one key per work item), with the rows kept (at most Core PavementRoute.MaxWhyRowsPerKey) and seen.</summary>
        private struct WhySink
        {
            public NativeParallelMultiHashMap<Entity, WhyCar>.ParallelWriter W;
            public int Rows, Seen;
        }

        /// <summary>JR-T-061: the car FindCorridorCar found (closing) and the nearest one taking the access that does not close it.</summary>
        private struct CarFound
        {
            public Entity Car, Lane;
            public float Gap, Speed, Lead, Y;
            public byte Waiting, Pave;
            public Entity Near;
            public float NearGap;
        }

        /// <summary>JR-T-061: one corridor judged for the readout's walker (JUDGE).</summary>
        private struct WhyCor
        {
            public Entity Access, Car, CarLane, Building;
            public byte Kind, Closed, Reason;
            /// <summary>JR-T-061f: the route walk and its lane counts (mouth rows); the car rows seen and kept.</summary>
            public byte Walk, RouteLanes, NextLanes;
            public float Gap, Speed, Lead, CarY;
            public int WhySeen, WhyRows;
            /// <summary>JR-T-065b: the frame the corridor was built (an earlier frame = reused, AccessCorridor.ReuseFrames).</summary>
            public uint Built;
        }

        /// <summary>JR-T-061: the walker readout's record (one walker; JUDGE writes the corridors, APPLY the verdict).</summary>
        private struct WhyRec
        {
            public uint Frame;
            public Entity Walker, Lane;
            public float3 Position;
            public byte Judged, Held, Reason, Verdict;
            public float HeldSeconds;
            public FixedList4096Bytes<WhyCor> Cors;
        }

        /// <summary>
        /// JR-T-065a (step 2): a corridor's PAYLOAD, the car's path points and its own lanes (about 1.15 KB): written only when the
        /// corridor is sampled (a closed mouth corridor; a route corridor once its car is read), read only for a closed corridor.
        /// Kept apart from the small <see cref="Corridor"/> header so an open corridor is never copied or zeroed in full.
        /// </summary>
        private struct CorridorBody
        {
            public CorridorPts Pts;
            /// <summary>JR-T-053c (re-review R1): the car's own lanes (current + navigation, at most 15): its pedestrian test stops it for walkers in their overlap ranges.</summary>
            public FixedList128Bytes<Entity> Lanes;

            /// <summary>Empty points and lanes (lengths only: what default did for every read).</summary>
            public void Clear() { Pts.P.Clear(); Pts.Ys.Clear(); Lanes.Clear(); }
        }

        /// <summary>
        /// JR-T-053: one access lane's corridor this frame: closed by Car or open. JR-T-053b: ForWalkers = the car stands for
        /// walkers (its blocker is a walker: review F3 caps waiters otherwise; F7 replaces the unread Waiting field);
        /// CarBlocker = the car's own blocker (a walker it is stopped for is never held: review F1).
        /// </summary>
        private struct Corridor
        {
            public uint Frame;
            public Entity Car;
            public Entity CarBlocker;
            public byte Closed;
            public byte ForWalkers;
            /// <summary>JR-T-058: 1 = a ROUTE corridor (keyed by the car: its whole route road edge &lt;-&gt; spot; Closed = it has a car and
            /// points, closing is judged per walker along the route); 0 = the access mouth corridor (keyed by the access lane, JR-T-053).</summary>
            public byte Route;
            /// <summary>JR-T-058: Core AccessCorridor.Zone (mouth / lot / ped-street) for the counters.</summary>
            public byte Zone;
            /// <summary>JR-T-058 (route corridors): route metres from the car's front to Pts[0] (negative: behind the front), the car's speed along its path, braking distance, length.</summary>
            public float Lead, Speed, Braking, Length;
            /// <summary>JR-T-058 (route corridors): the hold episode key (Core AccessCorridor.RouteKey: JR-T-058b the route's building, else its access lane; never the car); 0 = the mouth key of the map entity.</summary>
            public uint Key;
            /// <summary>JR-T-058b (review F1): the building the corridor belongs to (Core AccessCorridor.BuildingFamily; 0 = the mouth key: no building read): holds at its keys are one episode.</summary>
            public uint Family;
            // JR-T-065a (step 2): the points and the car's lanes are the CorridorBody payload (same key index), filled only when sampled
            /// <summary>JR-T-061: 1 = closed by a car found on a pavement route lane (Core PavementRoute; not the access lane itself): the "pavement route" counters.</summary>
            public byte Pave;
            /// <summary>JR-T-061 (readout): the closing car's lane, along-route gap to the crossing, speed, lead and height; the access lane's building.</summary>
            public Entity CarLane, Building;
            public float Gap, CarSpeed, CarLead, CarY;
            /// <summary>JR-T-061 (readout): the nearest car on the route lanes that did not close it (open: "too slow / far"), its gap.</summary>
            public Entity NearCar;
            public float NearGap;
            /// <summary>JR-T-061f (readout): the mouth's route walk (MouthStatic.Walk), its route / next lane counts; the car rows seen and kept.</summary>
            public byte Walk, RouteLanes, NextLanes;
            public int WhySeen, WhyRows;
        }

        /// <summary>JR-T-053b (review F2): the accesses a proximity search found near one walking lane this frame (at most 7).</summary>
        private struct NearAccesses
        {
            /// <summary>JR-T-053c (re-review L1): the frame of the last search (Searched != 0); its result is reused for <see cref="AccessCorridor.NearCacheFrames"/> frames.</summary>
            public uint Frame;
            public byte Searched;
            /// <summary>JR-T-053c (re-review L1): pre-gate, static geometry kept until the sweep: 0 = not read, 1 = no access lane within reach of this walking lane (never searched), 2 = one is (search).</summary>
            public byte Gate;
            /// <summary>Access lanes found near the lane (at most 15; more: counted as a cap hit).</summary>
            public FixedList128Bytes<Entity> Accs;
            /// <summary>JR-T-058b (review F4): cars on a route found near the lane, their own list (at most 63 &gt; AccessCorridor.MaxRouteCars 24: never full; a full search is counted as a route cap hit).</summary>
            public FixedList512Bytes<Entity> Cars;
            /// <summary>JR-T-058b (review F3): the walking lane is a pedestrian street's own surface: 0 = not read, 1 = no, 2 = yes (static, kept until the sweep).</summary>
            public byte PedStreet;
        }

        /// <summary>JR-T-053: one walker against the closed corridors on their way.</summary>
        private struct Judgement
        {
            public AccessCorridor.Verdict Verdict;
            public uint Key;
            /// <summary>JR-T-058: the access of the corridor (one hold episode across its mouth and route corridors).</summary>
            public uint Family;
            public Entity Car;
            /// <summary>Hold point on the current lane (curve delta).</summary>
            public float Limit;
            /// <summary>JR-T-053b (F3): the closing car stands for walkers (a waiter's hold is uncapped only then).</summary>
            public bool ForWalkers;
            /// <summary>JR-T-058: the deciding corridor's Core AccessCorridor.Zone (counters).</summary>
            public byte Zone;
            /// <summary>JR-T-061: the deciding corridor was closed by a pavement-route car (counters).</summary>
            public byte Pave;
        }

        /// <summary>
        /// JR-T-059: the STATIC part of one access lane's mouth corridor (1.6.8 BuildCorridor / FindCorridorCar read it every frame):
        /// its curve, the crossing span lo / hi from its overlaps with walking lanes, the corridor centre and the feeder search
        /// point, whether it joins a pedestrian street, its building, and the road lane a car turns in from (the first non-access
        /// car lane of its owner whose middle node is the access lane's start). Net geometry only: no car, no walker. Kept across
        /// updates in m_Static (dropped on any net change, a load and the sweep; per entry used only while the curve is the same).
        /// </summary>
        private struct MouthStatic
        {
            public Curve Curve;
            public byte HasCurve;
            /// <summary>Curve read and longer than 0.01 m (else the corridor is open, as 1.6.8).</summary>
            public byte Valid;
            public float Lo, Hi;
            /// <summary>The corridor centre (curve point at the middle of the crossing span) and the feeder search point (at lo).</summary>
            public float2 At;
            public float3 Point;
            /// <summary>1 = the access lane joins a pedestrian street (PedStreetAccess).</summary>
            public byte Ped;
            /// <summary>The access lane's own building (AccessBuilding; Null = not found).</summary>
            public Entity Building;
            /// <summary>The road lane a car turns in from (Null = none), whether it has a curve, the curve, the turn-in curve position.</summary>
            public Entity Road;
            public byte RoadHasCurve;
            public Curve RoadCurve;
            public float T2;
            /// <summary>JR-T-061: the pavement route lanes (road side / lot side, backwards from where the access lane starts, within
            /// Core PavementRoute.Reach; at most PavementRoute.MaxLanes); none = the lane graph was not resolved (1.6.9's finder).</summary>
            public FixedList512Bytes<RouteLane> Route;
            /// <summary>JR-T-061: the lanes the access lane leads onto (TEnd = where they start from it: 0, or the middle join's
            /// curve position; at most <see cref="PavementRoute.MaxNextLanes"/>): a car pulling out / in whose front has left the
            /// access lane (the game lists a car on its front lane only) while its body still spans the crossing.</summary>
            public FixedList128Bytes<RouteLane> Next;
            /// <summary>JR-T-061: the crossing span's far end (its near end = Point, its centre = At; with Point's height).</summary>
            public float3 CrossHi;
            /// <summary>JR-T-061f (review F2): how the route walk ended (Core PavementRoute.Walk: full / partial / fallback and why), for the counters and the readout.</summary>
            public byte Walk;
        }

        /// <summary>JR-T-059: the access lanes of one walking lane's overlap buffer, distinct, in buffer order (AddAccesses replayed); Overflow = more than 15 (not cached).</summary>
        private struct LaneAccs
        {
            public FixedList128Bytes<Entity> Accs;
            /// <summary>Belt: the overlap buffer length it was read from (-1 = no buffer).</summary>
            public int Overlaps;
            public byte Overflow;
            /// <summary>JR-T-065b step 5: bit k = overlap k's other lane is a SideConnection car lane (Core CorridorPlan.MaskBit);
            /// MaskValid = every overlap read (at most CorridorPlan.MaskOverlaps).</summary>
            public ulong AccessMask;
            public byte MaskValid;
        }

        /// <summary>JR-T-059: B2's access spans of one pavement lane (ReadAccesses), with the overlap count and lane length they were read for (belt).</summary>
        private struct PaveAccs
        {
            public Accesses Acc;
            public int Overlaps;
            public float Length;
            public byte Any;
        }

        /// <summary>JR-T-059: one walker's COLLECT result (the first half of 1.6.8's JudgeCorridor): the walker's lane, position, the
        /// lane's curve, the path lanes ahead and the corridor keys on the way (access lanes, then route cars).</summary>
        private struct WalkerPlan
        {
            public Entity Person;
            public HumanCurrentLane Lane;
            public Game.Objects.Transform Transform;
            public Curve Curve;
            public int First, NextLanes;
            public FixedList512Bytes<Entity> Accs;
            /// <summary>JR-T-065a (step 6): bit k = Accs[k] is an access lane (a mouth key; the CarLane read moved from KEYS to ASSEMBLE).</summary>
            public ulong Mouth;
        }

        /// <summary>
        /// JR-T-059: every lookup and helper of the walker rules, shared by the phase jobs (all lookups read-only; the counters are
        /// added atomically). The helpers are 1.6.8's ClearJob methods, unchanged except the mouth corridor (static part from
        /// <see cref="MouthStatic"/>) and the per-lane caches.
        /// </summary>
        private struct Body
        {
            [ReadOnly] public ComponentLookup<PathOwner> m_PathOwnerData;
            [ReadOnly] public BufferLookup<PathElement> m_PathElements;
            [ReadOnly] public ComponentLookup<Game.Net.PedestrianLane> m_PedestrianLaneData;
            [ReadOnly] public ComponentLookup<Game.Net.CarLane> m_CarLaneData;
            [ReadOnly] public ComponentLookup<Curve> m_CurveData;
            [ReadOnly] public ComponentLookup<Lane> m_LaneData;
            [ReadOnly] public ComponentLookup<Owner> m_OwnerData;
            [ReadOnly] public ComponentLookup<Game.Buildings.Building> m_BuildingData;
            [ReadOnly] public ComponentLookup<NodeLane> m_NodeLaneData;
            [ReadOnly] public ComponentLookup<PrefabRef> m_PrefabRefData;
            [ReadOnly] public ComponentLookup<NetLaneData> m_NetLaneData;
            [ReadOnly] public ComponentLookup<NetData> m_NetData;
            [ReadOnly] public ComponentLookup<Game.Net.ParkingLane> m_ParkingLaneData;
            [ReadOnly] public ComponentLookup<ParkingLaneData> m_PrefabParkingLaneData;
            [ReadOnly] public ComponentLookup<Game.Net.ConnectionLane> m_ConnectionLaneData;
            public Walkers m_Walkers;   // JR-T-052b: every walker read (read-only lookups inside)
            [ReadOnly] public ComponentLookup<ObjectGeometryData> m_GeometryData;
            [ReadOnly] public ComponentLookup<Car> m_CarData;
            [ReadOnly] public ComponentLookup<Vehicle> m_VehicleData;
            [ReadOnly] public ComponentLookup<CarData> m_PrefabCarData;
            [ReadOnly] public ComponentLookup<Controller> m_ControllerData;
            [ReadOnly] public ComponentLookup<Moving> m_MovingData;
            [ReadOnly] [NativeDisableContainerSafetyRestriction] public ComponentLookup<Game.Objects.Transform> m_TransformData;
            [ReadOnly] [NativeDisableContainerSafetyRestriction] public ComponentLookup<Blocker> m_BlockerData;
            [ReadOnly] public ComponentLookup<GroupMember> m_GroupMemberData;
            [ReadOnly] public BufferLookup<GroupCreature> m_GroupCreatures;
            [ReadOnly] public ComponentLookup<Waypoint> m_WaypointData;
            [ReadOnly] public ComponentLookup<TaxiStand> m_TaxiStandData;
            [ReadOnly] public BufferLookup<LaneOverlap> m_LaneOverlaps;
            [ReadOnly] public BufferLookup<LaneObject> m_LaneObjects;
            [ReadOnly] public BufferLookup<Game.Net.SubLane> m_SubLanes;
            [ReadOnly] public BufferLookup<Game.Net.ConnectedNode> m_ConnectedNodes;
            [ReadOnly] public BufferLookup<Game.Net.ConnectedEdge> m_ConnectedEdges;
            [ReadOnly] public BufferLookup<CarNavigationLane> m_NavigationLanes;
            [ReadOnly] public ComponentLookup<CarCurrentLane> m_CarLaneObjData;
            /// <summary>JR-T-061: the pavement route's lane graph walk (an edge's nodes) and the parked-car check.</summary>
            [ReadOnly] public ComponentLookup<Game.Net.Edge> m_EdgeData;
            [ReadOnly] public ComponentLookup<ParkedCar> m_ParkedCarData;
            [ReadOnly] public NativeQuadTree<Entity, QuadTreeBoundsXZ> m_MovingTree;
            [NativeDisableContainerSafetyRestriction] public NativeArray<long> m_Counts;

            // B2 state of the person being judged (ClearJob only, serial; 1.6.8's ClearJob fields)
            public int m_CarsRead;
            public Entity m_HitCar;
            /// <summary>JR-T-052: the pavement lane of the person being judged (a waiting car's blocker must be on this crossing).</summary>
            public Entity m_Pavement;
            /// <summary>JR-T-052: the car that made the person busy waits at the access for people (counters).</summary>
            public bool m_WaitHit;

            /// <summary>JR-T-059: counters are added atomically (the build and judge phases run on several threads; sums only).</summary>
            public void Add(int slot, long v) => AddTo(m_Counts, slot, v);

            public static unsafe void AddTo(NativeArray<long> counts, int slot, long v)
            {
                long* p = (long*)NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(counts);
                System.Threading.Interlocked.Add(ref p[slot], v);
            }

            /// <summary>JR-T-059: the same curve (every control point and the length): a cached mouth static is used only then.</summary>
            public static bool SameCurve(in Curve a, in Curve b) =>
                a.m_Length == b.m_Length && math.all(a.m_Bezier.a == b.m_Bezier.a) && math.all(a.m_Bezier.b == b.m_Bezier.b)
                && math.all(a.m_Bezier.c == b.m_Bezier.c) && math.all(a.m_Bezier.d == b.m_Bezier.d);

            /// <summary>
            /// JR-T-059: the static part of an access lane's mouth corridor (the reads 1.6.8 made in BuildCorridor / FindCorridorCar
            /// that depend only on the net): the crossing span from the access lane's own overlaps with walking lanes (zebras
            /// excluded; none = the whole lane), its centre and feeder search point, the pedestrian-street flag, the building, and the
            /// road lane a car turns in from.
            /// </summary>
            public MouthStatic MouthStaticOf(Entity access, bool hasCurve, in Curve ac)
            {
                var s = default(MouthStatic);
                s.HasCurve = (byte)(hasCurve ? 1 : 0);
                s.Curve = ac;
                if (!hasCurve || !(ac.m_Length > 0.01f)) return s;
                s.Valid = 1;
                float lo = 1f, hi = 0f;
                if (m_LaneOverlaps.TryGetBuffer(access, out DynamicBuffer<LaneOverlap> aov))
                {
                    for (int k = 0; k < aov.Length; k++)
                    {
                        if (!m_PedestrianLaneData.TryGetComponent(aov[k].m_Other, out Game.Net.PedestrianLane pl) || !AccessCorridor.WalkingLane((int)pl.m_Flags)) continue;
                        lo = math.min(lo, math.min((float)aov[k].m_ThisStart, aov[k].m_ThisEnd) * (1f / 255f));
                        hi = math.max(hi, math.max((float)aov[k].m_ThisStart, aov[k].m_ThisEnd) * (1f / 255f));
                    }
                }
                if (hi < lo) { lo = 0f; hi = 1f; }
                s.Lo = lo;
                s.Hi = hi;
                s.At = MathUtils.Position(ac.m_Bezier, 0.5f * (lo + hi)).xz;
                s.Point = MathUtils.Position(ac.m_Bezier, lo);
                s.CrossHi = MathUtils.Position(ac.m_Bezier, hi);
                s.Ped = (byte)(PedStreetAccess(access) ? 1 : 0);
                s.Building = AccessBuilding(access);
                // the road lane a car turns in from (1.6.8 FindCorridorCar: the first matching sub-lane of the access lane's owner)
                if (m_LaneData.TryGetComponent(access, out Lane al) && m_OwnerData.TryGetComponent(access, out Owner owner)
                    && m_SubLanes.TryGetBuffer(owner.m_Owner, out DynamicBuffer<Game.Net.SubLane> subs))
                {
                    for (int k = 0; k < subs.Length; k++)
                    {
                        Entity road = subs[k].m_SubLane;
                        if (road == access || !m_CarLaneData.TryGetComponent(road, out Game.Net.CarLane rc) || AccessCrossing.IsAccessLane((uint)rc.m_Flags)) continue;
                        if (!m_LaneData.TryGetComponent(road, out Lane rl) || !rl.m_MiddleNode.EqualsIgnoreCurvePos(al.m_StartNode)) continue;
                        s.Road = road;
                        s.RoadHasCurve = (byte)(m_CurveData.TryGetComponent(road, out s.RoadCurve) ? 1 : 0);
                        s.T2 = al.m_StartNode.GetCurvePos();
                        break;
                    }
                }
                // JR-T-061: the pavement route lanes (static: the lane graph backwards from the access lane's start)
                bool hasLane = m_LaneData.TryGetComponent(access, out Lane al2);
                if (hasLane) RouteLanesOf(access, in al2, lo * ac.m_Length, ref s);
                if (s.Route.Length == 0) CountFallback(access, hasLane, in al2, in s);   // JR-T-065a step 0: which lanes fall back
                return s;
            }

            /// <summary>
            /// JR-T-065a step 0: an access lane whose route walk found no lane (once per static read: distinct lanes), classified by
            /// what is at its start node (Core CorridorReach.FallbackKind) and whether it has a road lane to turn in from.
            /// </summary>
            private void CountFallback(Entity access, bool hasLane, in Lane al, in MouthStatic s)
            {
                Add(AccessClearCounts.FallbackLanes, 1);
                if (s.Road != Entity.Null) Add(AccessClearCounts.FallbackWayIn, 1);
                Entity accessOwner = m_OwnerData.TryGetComponent(access, out Owner ao) ? ao.m_Owner : Entity.Null;
                Entity o = hasLane ? NodeOwner(al.m_StartNode, accessOwner) : Entity.Null;
                bool accessEnds = false, nonCarEnds = false;
                if (o != Entity.Null)
                {
                    ScanEnds(o, al.m_StartNode, access, ref accessEnds, ref nonCarEnds);
                    if (m_EdgeData.TryGetComponent(o, out Game.Net.Edge e))
                    {
                        ScanEnds(e.m_Start, al.m_StartNode, access, ref accessEnds, ref nonCarEnds);
                        ScanEnds(e.m_End, al.m_StartNode, access, ref accessEnds, ref nonCarEnds);
                    }
                }
                CorridorReach.FallbackKind k = CorridorReach.Classify(o != Entity.Null, accessEnds, nonCarEnds, o != Entity.Null && m_EdgeData.HasComponent(o), o != Entity.Null && m_ConnectedEdges.HasBuffer(o));
                Add(CorridorReach.Slot(k), 1);
            }

            /// <summary>JR-T-065a step 0: the lanes of an owner ending (or branching off) at p, by kind: an access lane, a non-car lane.</summary>
            private void ScanEnds(Entity owner, PathNode p, Entity from, ref bool accessEnds, ref bool nonCarEnds)
            {
                if (owner == Entity.Null || !m_SubLanes.TryGetBuffer(owner, out DynamicBuffer<Game.Net.SubLane> subs)) return;
                for (int k = 0; k < subs.Length; k++)
                {
                    Entity l = subs[k].m_SubLane;
                    if (l == from || !m_LaneData.TryGetComponent(l, out Lane ln)) continue;
                    if (!ln.m_EndNode.Equals(p) && !ln.m_MiddleNode.EqualsIgnoreCurvePos(p)) continue;
                    if (m_CarLaneData.TryGetComponent(l, out Game.Net.CarLane cl)) { if (AccessCrossing.IsAccessLane((uint)cl.m_Flags)) accessEnds = true; }
                    else nonCarEnds = true;
                }
            }

            /// <summary>
            /// JR-T-061: the PAVEMENT ROUTE lanes of an access lane (Core PavementRoute; static, cached in the mouth static): the car
            /// lanes that lead to where the access lane starts, backwards through the lane graph, each with its along-route metres
            /// to the crossing. Way in: the road lane it branches off (to the branch point) and that lane's parallel lanes of the same
            /// carriageway (a car may still change lanes), then the node lanes into them and the previous edge's lanes. Way out: the
            /// building / lot lanes ending where it starts, then theirs. The game's lane graph (LaneSystem): an edge lane runs
            /// PathNode(edge, lane, segment) -&gt; PathNode(edge, lane, next segment); a node lane PathNode(incoming edge, ...) -&gt;
            /// PathNode(outgoing edge, ...); an edge connection lane (the access lane) PathNode(road edge, lane, segment, t2) on the
            /// road lane's middle node &lt;-&gt; PathNode(the building side's connect position). A predecessor of a lane = a car lane
            /// whose end node is its start node (or whose middle node is, at that curve position: the branch point), among the
            /// sub-lanes of the start node's owner (found next to the lane's own owner: <see cref="NodeOwner"/>) and of that owner
            /// edge's two nodes. Bounded: PavementRoute.Reach metres, MaxLanes lanes, MaxOwnerScans owners (cap hits counted).
            /// </summary>
            public void RouteLanesOf(Entity access, in Lane al, float at, ref MouthStatic s)
            {
                int scans = 0;
                bool capped = false, lost = false;
                Entity accessOwner = m_OwnerData.TryGetComponent(access, out Owner ao) ? ao.m_Owner : Entity.Null;
                AddPredecessors(al.m_StartNode, accessOwner, access, at, ref s, ref scans, ref capped, ref lost);
                // the lanes it leads onto (one owner search at its end node, as the predecessors')
                Entity eo = NodeOwner(al.m_EndNode, accessOwner);
                if (eo != Entity.Null)
                {
                    ScanStarting(eo, al.m_EndNode, access, ref s, ref capped);
                    if (m_EdgeData.TryGetComponent(eo, out Game.Net.Edge ee)) { ScanStarting(ee.m_Start, al.m_EndNode, access, ref s, ref capped); ScanStarting(ee.m_End, al.m_EndNode, access, ref s, ref capped); }
                }
                else lost = true;
                for (int i = 0; i < s.Route.Length; i++)
                {
                    RouteLane rl = s.Route[i];
                    if (!m_LaneData.TryGetComponent(rl.Lane, out Lane l) || !m_CurveData.TryGetComponent(rl.Lane, out Curve c)) continue;
                    float after = PavementRoute.AfterOf(rl.TEnd, c.m_Length, rl.After);
                    if (!PavementRoute.Expand(after)) continue;
                    Entity owner = m_OwnerData.TryGetComponent(rl.Lane, out Owner o) ? o.m_Owner : Entity.Null;
                    AddPredecessors(l.m_StartNode, owner, rl.Lane, after, ref s, ref scans, ref capped, ref lost);
                }
                // JR-T-061f (review F2): how the walk ended, so a partial walk or a fallback is visible (counters, readout)
                bool roadIn = false;
                for (int i = 0; i < s.Route.Length; i++) roadIn |= s.Route[i].Lane == s.Road;
                s.Walk = (byte)PavementRoute.WalkOf(capped, lost, s.Road != Entity.Null, roadIn, s.Next.Length, s.Route.Length);
                Add(AccessClearCounts.PaveRouteLanes, s.Route.Length);
                if (capped) Add(AccessClearCounts.PaveRouteCapHits, 1);
            }

            /// <summary>JR-T-061: the lanes ending (or branching off) at path node <paramref name="p"/>, added with <paramref name="after"/> metres to the crossing.</summary>
            private void AddPredecessors(PathNode p, Entity ctx, Entity from, float after, ref MouthStatic s, ref int scans, ref bool capped, ref bool lost)
            {
                Entity o = NodeOwner(p, ctx);
                if (o == Entity.Null) { lost = true; return; }   // JR-T-061f: that branch ends unread (a partial walk)
                ScanEnding(o, p, from, after, ref s, ref scans, ref capped);
                // node lanes ending on an edge's path node are owned by the edge's nodes
                if (m_EdgeData.TryGetComponent(o, out Game.Net.Edge e))
                {
                    ScanEnding(e.m_Start, p, from, after, ref s, ref scans, ref capped);
                    ScanEnding(e.m_End, p, from, after, ref s, ref scans, ref capped);
                }
            }

            private static bool Owns(PathNode p, Entity e) => e != Entity.Null && p.OwnerEquals(new PathNode(e, (ushort)0));

            /// <summary>
            /// JR-T-061: the entity owning path node <paramref name="p"/> (a PathNode carries only the owner's index), searched next to
            /// <paramref name="ctx"/> (the lane's own owner): itself, an edge's two nodes and the edges through them (the previous edge),
            /// a node's edges, an edge's middle-connected nodes and their edges (a building's sub-net, as AccessBuilding), its owner.
            /// Null: not found (that branch of the walk ends).
            /// </summary>
            public Entity NodeOwner(PathNode p, Entity ctx)
            {
                if (ctx == Entity.Null) return Entity.Null;
                if (Owns(p, ctx)) return ctx;
                if (m_EdgeData.TryGetComponent(ctx, out Game.Net.Edge e))
                {
                    if (Owns(p, e.m_Start)) return e.m_Start;
                    if (Owns(p, e.m_End)) return e.m_End;
                    Entity f = OwnerAmongEdges(p, e.m_Start);
                    if (f != Entity.Null) return f;
                    f = OwnerAmongEdges(p, e.m_End);
                    if (f != Entity.Null) return f;
                }
                else
                {
                    Entity f = OwnerAmongEdges(p, ctx);
                    if (f != Entity.Null) return f;
                }
                if (m_ConnectedNodes.TryGetBuffer(ctx, out DynamicBuffer<Game.Net.ConnectedNode> nodes))
                {
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        Entity n = nodes[i].m_Node;
                        if (Owns(p, n)) return n;
                        Entity f = OwnerAmongEdges(p, n);
                        if (f != Entity.Null) return f;
                    }
                }
                if (m_OwnerData.TryGetComponent(ctx, out Owner ow) && Owns(p, ow.m_Owner)) return ow.m_Owner;
                return Entity.Null;
            }

            private Entity OwnerAmongEdges(PathNode p, Entity node)
            {
                if (node == Entity.Null || !m_ConnectedEdges.TryGetBuffer(node, out DynamicBuffer<Game.Net.ConnectedEdge> edges)) return Entity.Null;
                for (int i = 0; i < edges.Length; i++) if (Owns(p, edges[i].m_Edge)) return edges[i].m_Edge;
                return Entity.Null;
            }

            /// <summary>JR-T-061: an owner's car lanes ending at <paramref name="p"/> (tEnd 1) or branching off there (middle node; tEnd = its curve position), plus their parallel lanes.</summary>
            private void ScanEnding(Entity owner, PathNode p, Entity from, float after, ref MouthStatic s, ref int scans, ref bool capped)
            {
                if (owner == Entity.Null || !m_SubLanes.TryGetBuffer(owner, out DynamicBuffer<Game.Net.SubLane> subs)) return;
                if (scans >= PavementRoute.MaxOwnerScans) { capped = true; return; }
                scans++;
                bool edge = m_EdgeData.HasComponent(owner);
                for (int k = 0; k < subs.Length; k++)
                {
                    Entity l = subs[k].m_SubLane;
                    if (l == from || !m_CarLaneData.TryGetComponent(l, out Game.Net.CarLane cl) || AccessCrossing.IsAccessLane((uint)cl.m_Flags)) continue;
                    if (!m_LaneData.TryGetComponent(l, out Lane ln)) continue;
                    float tEnd;
                    if (ln.m_EndNode.Equals(p)) tEnd = 1f;
                    else if (ln.m_MiddleNode.EqualsIgnoreCurvePos(p)) tEnd = p.GetCurvePos();
                    else continue;
                    if (!AddRouteLane(ref s, l, tEnd, after)) { capped = true; return; }
                    // lane changes: the same carriageway's other lanes of this edge, ending at the same segment
                    if (!edge) continue;
                    int seg = (tEnd < 1f ? ln.m_MiddleNode : ln.m_EndNode).GetLaneIndex() >> 8;
                    for (int q = 0; q < subs.Length; q++)
                    {
                        Entity pl = subs[q].m_SubLane;
                        if (pl == l || pl == from || !m_CarLaneData.TryGetComponent(pl, out Game.Net.CarLane pcl) || AccessCrossing.IsAccessLane((uint)pcl.m_Flags)) continue;
                        if (pcl.m_CarriagewayGroup != cl.m_CarriagewayGroup || !m_LaneData.TryGetComponent(pl, out Lane pln)) continue;
                        if (((tEnd < 1f ? pln.m_MiddleNode : pln.m_EndNode).GetLaneIndex() >> 8) != seg) continue;
                        if (!AddRouteLane(ref s, pl, tEnd, after)) { capped = true; return; }
                    }
                }
            }

            /// <summary>JR-T-061: an owner's car lanes starting at <paramref name="p"/> (tEnd 0) or passing it (middle join; its curve position).</summary>
            private void ScanStarting(Entity owner, PathNode p, Entity from, ref MouthStatic s, ref bool capped)
            {
                if (owner == Entity.Null || !m_SubLanes.TryGetBuffer(owner, out DynamicBuffer<Game.Net.SubLane> subs)) return;
                for (int k = 0; k < subs.Length; k++)
                {
                    Entity l = subs[k].m_SubLane;
                    if (l == from || !m_CarLaneData.HasComponent(l) || !m_LaneData.TryGetComponent(l, out Lane ln)) continue;
                    float t0;
                    if (ln.m_StartNode.Equals(p)) t0 = 0f;
                    else if (ln.m_MiddleNode.EqualsIgnoreCurvePos(p)) t0 = p.GetCurvePos();
                    else continue;
                    bool dup = false;
                    for (int i = 0; i < s.Next.Length; i++) dup |= s.Next[i].Lane == l;
                    if (dup) continue;
                    if (s.Next.Length >= PavementRoute.MaxNextLanes) { capped = true; return; }   // JR-T-061f: a next lane left unread is a cap hit
                    s.Next.Add(new RouteLane { Lane = l, TEnd = t0, After = 0f });
                }
            }

            /// <summary>JR-T-061: a route lane once (the first, nearest, entry wins). False = the list is full.</summary>
            private static bool AddRouteLane(ref MouthStatic s, Entity lane, float tEnd, float after)
            {
                for (int i = 0; i < s.Route.Length; i++) if (s.Route[i].Lane == lane) return true;
                if (s.Route.Length >= PavementRoute.MaxLanes) return false;
                s.Route.Add(new RouteLane { Lane = lane, TEnd = tEnd, After = after });
                return true;
            }

            /// <summary>
            /// The corridor of one access lane: the car that closes it (Core AccessCorridor.CarCloses: on the access lane, a road car
            /// turning in, or a car on a lane feeding it, one moving-object search as FeederBusy) and the points of its path (its rear,
            /// its current lane, its navigation lanes up to the access lane + <see cref="AccessCorridor.Tail"/> m), within
            /// <see cref="AccessCorridor.Reach"/> of the crossing, widened by the car's half width + margin + off-tracking.
            /// JR-T-059: only the DYNAMIC part is read here (the cars); the static part comes from <paramref name="s"/>.
            /// </summary>
            public void BuildCorridor(Entity access, in MouthStatic s, bool track, ref WhySink why, ref Corridor cor, ref CorridorBody body)
            {
                cor = default;   // JR-T-065a: the header only (the payload is written once the corridor is closed)
                cor.Building = s.Building;
                cor.NearGap = float.PositiveInfinity;
                cor.Walk = s.Walk;
                cor.RouteLanes = (byte)s.Route.Length;
                cor.NextLanes = (byte)s.Next.Length;
                if (s.Valid == 0) return;
                Curve ac = s.Curve;
                bool any = FindCorridorCar(access, in s, out CarFound found, track, ref why);
                cor.WhySeen = why.Seen;
                cor.WhyRows = why.Rows;
                cor.NearCar = found.Near;
                cor.NearGap = found.NearGap;
                if (!any) return;
                Entity car = found.Car;
                cor.Car = car;
                cor.Closed = 1;
                body.Clear();   // JR-T-065a: the payload of a closed corridor (empty points and lanes, as default)
                // JR-T-061: the closing car (readout) and whether the pavement route found it (counters)
                cor.Pave = found.Pave;
                cor.CarLane = found.Lane;
                cor.Gap = found.Gap;
                cor.CarSpeed = found.Speed;
                cor.CarLead = found.Lead;
                cor.CarY = found.Y;
                if (found.Pave != 0) Add(AccessClearCounts.PaveRouteBuilt, 1);
                // JR-T-053b: whom the car stands for (F3: waiters uncapped only for a walker-bound car; F1: its own blocker is never held)
                // JR-T-059: the car's blocker read once (1.6.8 read it here and again in WalkerBound)
                bool hasBlocker = m_BlockerData.TryGetComponent(car, out Blocker cb);
                if (hasBlocker) cor.CarBlocker = cb.m_Blocker;
                cor.ForWalkers = (byte)(hasBlocker && cb.m_Blocker != Entity.Null && m_Walkers.IsWalker(cb.m_Blocker) ? 1 : 0);
                // JR-T-058 (main 26 Nov): on a pedestrian street only the route lanes (the access lane, the building's lanes) are sampled:
                // the street's own length stays walker space
                bool ped = s.Ped != 0;
                cor.Zone = (byte)AccessCorridor.ZoneOf(false, ped);
                float2 at = s.At;
                float carHalf = AccessCorridor.CarHalfWidth;
                float back = 0f;
                if (m_PrefabRefData.TryGetComponent(car, out PrefabRef pr) && m_GeometryData.TryGetComponent(pr.m_Prefab, out ObjectGeometryData g))
                {
                    carHalf = math.max(0.5f, (g.m_Bounds.max.x - g.m_Bounds.min.x) * 0.5f);
                    back = g.m_Bounds.min.z;
                }
                bool hasCl = m_CarLaneObjData.TryGetComponent(car, out CarCurrentLane cl);
                // JR-T-059: true = IsRouteLane skips its pedestrian-street read (its result was never used here: the flag is s.Ped)
                bool pr0 = true;
                // JR-T-058b (review F1): the building of the car's route lanes = the hold family (one episode with its route corridors)
                Entity accM = Entity.Null, bldM = Entity.Null;
                bool curSampled = hasCl && AccessCorridor.MouthSamples(ped, IsRouteLane(cl.m_Lane, ref pr0, ref accM, ref bldM));
                if (m_TransformData.TryGetComponent(car, out Game.Objects.Transform ct) && curSampled)
                    AddPoint(ref body.Pts, ct.m_Position + math.forward(ct.m_Rotation) * back, at);
                bool passed = false;
                float tail = 0f;
                if (hasCl)
                {
                    if (curSampled) SampleLane(cl.m_Lane, cl.m_CurvePosition.x, cl.m_CurvePosition.z, ref body.Pts, at, passed, ref tail);
                    passed = cl.m_Lane == access;
                    if (curSampled) AddCarLane(ref body.Lanes, cl.m_Lane);   // JR-T-058: on a pedestrian street the stop span only on route lanes
                }
                if (m_NavigationLanes.TryGetBuffer(car, out DynamicBuffer<CarNavigationLane> nav))
                {
                    int n = math.min(nav.Length, AccessClear.MaxNavLanes);
                    for (int k = 0; k < n && tail < AccessCorridor.Tail; k++)
                    {
                        bool prk = true;   // JR-T-059: as pr0
                        if (AccessCorridor.MouthSamples(ped, IsRouteLane(nav[k].m_Lane, ref prk, ref accM, ref bldM)))
                        {
                            SampleLane(nav[k].m_Lane, nav[k].m_CurvePosition.x, nav[k].m_CurvePosition.y, ref body.Pts, at, passed, ref tail);
                            AddCarLane(ref body.Lanes, nav[k].m_Lane);
                        }
                        if (nav[k].m_Lane == access) passed = true;
                    }
                }
                // JR-T-061: a pavement-route car far back (the access lane beyond its navigation lanes): the crossing itself is sampled
                if (!passed && body.Pts.Count >= 2)
                {
                    float tailP = 0f;
                    SampleLane(access, 0f, 1f, ref body.Pts, at, false, ref tailP);
                }
                AddCarLane(ref body.Lanes, access);
                // JR-T-058n (merge review F1): no building lane among the lanes read: the access lane's own building (its building end)
                if (bldM == Entity.Null) bldM = s.Building;
                if (bldM != Entity.Null) cor.Family = AccessCorridor.BuildingFamily(bldM.Index, bldM.Version);
                // fallback: the path was not read (no lanes): the access lane itself
                if (body.Pts.Count < 2)
                {
                    body.Pts.P.Clear();
                    body.Pts.Ys.Clear();
                    float tailA = 0f;
                    SampleLane(access, 0f, 1f, ref body.Pts, at, false, ref tailA);
                }
                AccessCorridor.Finish(ref body.Pts, carHalf);
            }

            /// <summary>
            /// The car that closes this access's corridor. JR-T-061 (JR 1.7.0): (a) a car on the access lane itself, then (r) the
            /// PAVEMENT ROUTE: the cars on the static route lanes (MouthStatic.Route: road side up to the branch point and back over
            /// the node into the previous edge, lot side behind the mouth; Core PavementRoute), each measured ALONG ITS ROUTE to the
            /// crossing (PavementRoute.Gap), counted only when its current / navigation lanes or path really take this access lane
            /// (<see cref="TakesRoute"/>: a car going straight past never closes it) and closing when the gap is within its lead
            /// v^2/(2b) + v*tau + v*(clear + margin) (PavementRoute.Closes, b = its prefab's CarData.m_Braking). Of the closing cars
            /// the nearest along its route closes it. Parked cars are never candidates. No route lanes resolved (a lane graph the
            /// walk cannot read): 1.6.9's road lane + 10 m feeder box with the same lead and the height band (counted as a fallback).
            /// </summary>
            public bool FindCorridorCar(Entity access, in MouthStatic s, out CarFound found, bool track, ref WhySink why)
            {
                found = default;
                found.NearGap = float.PositiveInfinity;
                Curve ac = s.Curve;
                float at = s.Lo * ac.m_Length, atEnd = s.Hi * ac.m_Length;
                int read = 0;
                // (a) on the access lane itself (gap from its own curve position)
                if (m_LaneObjects.TryGetBuffer(access, out DynamicBuffer<LaneObject> objects))
                {
                    // review F6: more objects than the car cap = a closing car may be unread: counted (the corridor stays open)
                    if (objects.Length > AccessClear.MaxCars) Add(AccessClearCounts.CorridorCapHits, 1);
                    for (int k = 0; k < objects.Length && read < AccessClear.MaxCars; k++)
                    {
                        LaneObject o = objects[k];
                        Entity e = o.m_LaneObject;
                        if (m_ParkedCarData.HasComponent(e) || !Candidate(e, out CarData data, out float front, out float back)) continue;
                        read++;
                        float speed = Speed(e, ac, o.m_CurvePosition.x);
                        float x = o.m_CurvePosition.x * ac.m_Length;
                        float gap = at - x - front;
                        bool closes = PavementRoute.Closes(gap, x + back > atEnd, speed, data.m_Braking, true, WalkerBound(e), front - back, out bool waiting);
                        if (track) WhyRow(ref why, access, e, access, gap, speed, data.m_Braking, true, closes);
                        if (!closes) continue;
                        Found(ref found, e, access, gap, speed, data.m_Braking, waiting, 0);
                        return true;
                    }
                }
                // (n) the lanes it leads onto: a car whose front has left the access lane while its body still spans the crossing
                if (FindPullingOut(access, in s, ref found, track, ref why)) return true;
                // JR-T-061f (review F2): a partial walk is counted (live: compare with built); the finder still reads only the lanes found
                if (PavementRoute.Partial((PavementRoute.Walk)s.Walk)) Add(AccessClearCounts.PaveRoutePartial, 1);
                if (s.Route.Length == 0)
                {
                    Add(AccessClearCounts.PaveRouteFallbacks, 1);
                    return FindFallback(access, in s, ref found, read, track, ref why);
                }
                // (r) the pavement route lanes: the nearest closing car along its route
                int carsChecked = 0;
                bool capped = false;
                float best = float.PositiveInfinity;
                for (int i = 0; i < s.Route.Length && !capped; i++)
                {
                    RouteLane rl = s.Route[i];
                    if (!m_LaneObjects.TryGetBuffer(rl.Lane, out DynamicBuffer<LaneObject> ro) || ro.Length == 0) continue;
                    if (!m_CurveData.TryGetComponent(rl.Lane, out Curve rc)) continue;
                    Add(AccessClearCounts.PaveRouteLanesRead, 1);
                    for (int k = 0; k < ro.Length; k++)
                    {
                        LaneObject o = ro[k];
                        if (PavementRoute.PastBranch(o.m_CurvePosition.x, rl.TEnd)) continue;
                        Entity e = o.m_LaneObject;
                        if (carsChecked >= PavementRoute.MaxCarsChecked) { capped = true; break; }
                        if (m_ParkedCarData.HasComponent(e) || !Candidate(e, out CarData data, out float front, out float back)) continue;
                        carsChecked++;
                        float gap = PavementRoute.Gap(rl.TEnd, o.m_CurvePosition.x, rc.m_Length, rl.After, front);
                        if (gap >= best) continue;   // a nearer closing car is known
                        float speed = Speed(e, rc, o.m_CurvePosition.x);
                        if (PavementRoute.TooFar(gap, speed, data.m_Braking))
                        {
                            // readout only: the nearest car that takes the access but is too slow / far (one path read per car, tracked walker only)
                            if (track)
                            {
                                bool tk = TakesRoute(e, access);
                                WhyRow(ref why, access, e, rl.Lane, gap, speed, data.m_Braking, tk, false);
                                if (tk && gap < found.NearGap) { found.Near = e; found.NearGap = gap; }
                            }
                            continue;
                        }
                        bool takes = TakesRoute(e, access);
                        bool waiting = false;
                        bool closes = takes && PavementRoute.Closes(gap, false, speed, data.m_Braking, true, WalkerBound(e), front - back, out waiting);
                        if (track) WhyRow(ref why, access, e, rl.Lane, gap, speed, data.m_Braking, takes, closes);
                        if (closes)
                        {
                            best = gap;
                            Found(ref found, e, rl.Lane, gap, speed, data.m_Braking, waiting, 1);
                        }
                        else if (takes && gap < found.NearGap) { found.Near = e; found.NearGap = gap; }
                    }
                }
                Add(AccessClearCounts.PaveRouteCarsChecked, carsChecked);
                if (capped) Add(AccessClearCounts.PaveRouteCapHits, 1);
                return found.Car != Entity.Null;
            }

            /// <summary>JR-T-078 step 2 (gate): any object on the access lane (FindCorridorCar (a) reads only these; cap hits need one).</summary>
            public bool AccessHasObjects(Entity access) => m_LaneObjects.TryGetBuffer(access, out DynamicBuffer<LaneObject> o) && o.Length > 0;

            /// <summary>JR-T-078 step 2 (gate): any object FindPullingOut would look at further (its lane loop up to the window test,
            /// Core CorridorPlan.PullOutWindow): a superset of the cars it can find.</summary>
            public bool PullOutAny(in MouthStatic s)
            {
                for (int i = 0; i < s.Next.Length; i++)
                {
                    RouteLane nl = s.Next[i];
                    if (!m_LaneObjects.TryGetBuffer(nl.Lane, out DynamicBuffer<LaneObject> no) || no.Length == 0 || !m_CurveData.TryGetComponent(nl.Lane, out Curve nc)) continue;
                    for (int k = 0; k < no.Length && k < AccessClear.MaxCars; k++)
                        if (CorridorPlan.PullOutWindow((no[k].m_CurvePosition.x - nl.TEnd) * nc.m_Length)) return true;
                }
                return false;
            }

            /// <summary>
            /// JR-T-061 (n): cars on the lanes the access lane leads onto, within 20 m past the join, whose body (rear to front,
            /// half width + 0.5 m) still covers the crossing span (its ends or centre) on the walker's level: the access lane's
            /// own test (a) continued along the route (gap = the crossing start - the front, negative; rear past = never here).
            /// A through car on the road lane never covers the pavement crossing.
            /// </summary>
            private bool FindPullingOut(Entity access, in MouthStatic s, ref CarFound found, bool track, ref WhySink why)
            {
                if (s.Next.Length == 0) return false;
                Curve ac = s.Curve;
                float at = s.Lo * ac.m_Length;
                float2 mid = s.At, cLo = s.Point.xz, cHi = s.CrossHi.xz;
                float my = 0.5f * (s.Point.y + s.CrossHi.y);
                for (int i = 0; i < s.Next.Length; i++)
                {
                    RouteLane nl = s.Next[i];
                    if (!m_LaneObjects.TryGetBuffer(nl.Lane, out DynamicBuffer<LaneObject> no) || no.Length == 0 || !m_CurveData.TryGetComponent(nl.Lane, out Curve nc)) continue;
                    for (int k = 0; k < no.Length && k < AccessClear.MaxCars; k++)
                    {
                        LaneObject o = no[k];
                        float past = (o.m_CurvePosition.x - nl.TEnd) * nc.m_Length;
                        if (!CorridorPlan.PullOutWindow(past)) continue;   // JR-T-078: the gate's window test (same bounds)
                        Entity e = o.m_LaneObject;
                        if (m_ParkedCarData.HasComponent(e) || !Candidate(e, out CarData data, out float front, out float back)) continue;
                        if (!m_TransformData.TryGetComponent(e, out Game.Objects.Transform t)) continue;
                        if (!PavementRoute.SameLevel(t.m_Position.y, my)) continue;
                        float3 fwd = math.forward(t.m_Rotation);
                        float2 a2 = (t.m_Position + fwd * back).xz, b2 = (t.m_Position + fwd * front).xz;
                        float half = m_PrefabRefData.TryGetComponent(e, out PrefabRef pr) && m_GeometryData.TryGetComponent(pr.m_Prefab, out ObjectGeometryData g) ? g.m_Bounds.max.x : 1f;
                        // JR-T-061f (review F3): only a car that came off the access lane (its rear nearer the access lane than the lane
                        // it is on: never a through car on the road lane) whose body still covers the crossing (Core PavementRoute.PullingAcross)
                        float toAccess = MathUtils.Distance(ac.m_Bezier.xz, a2, out _), toNext = MathUtils.Distance(nc.m_Bezier.xz, a2, out _);
                        if (!PavementRoute.PullingAcross(a2.x, a2.y, b2.x, b2.y, half, mid.x, mid.y, cLo.x, cLo.y, cHi.x, cHi.y, toAccess, toNext)) continue;
                        float speed = m_MovingData.TryGetComponent(e, out Moving mv) ? math.dot(mv.m_Velocity.xz, math.normalizesafe(fwd.xz)) : 0f;
                        float gap = at - (ac.m_Length + past) - front;
                        bool closes = PavementRoute.Closes(gap, false, speed, data.m_Braking, true, WalkerBound(e), front - back, out bool waiting);
                        if (track) WhyRow(ref why, access, e, nl.Lane, gap, speed, data.m_Braking, true, closes);
                        if (!closes) continue;
                        Found(ref found, e, nl.Lane, gap, speed, data.m_Braking, waiting, 0);
                        return true;
                    }
                }
                return false;
            }

            private void Found(ref CarFound f, Entity car, Entity lane, float gap, float speed, float braking, bool waiting, byte pave)
            {
                f.Car = car;
                f.Lane = lane;
                f.Gap = gap;
                f.Speed = speed;
                f.Lead = PavementRoute.Lead(math.max(0f, speed), braking);
                f.Waiting = (byte)(waiting ? 1 : 0);
                f.Pave = pave;
                f.Y = m_TransformData.TryGetComponent(car, out Game.Objects.Transform t) ? t.m_Position.y : float.NaN;
            }

            /// <summary>JR-T-061: one car row of the walker readout (tracked keys only).</summary>
            private void WhyRow(ref WhySink why, Entity access, Entity car, Entity lane, float gap, float speed, float braking, bool takes, bool closes)
            {
                // JR-T-061f (review F4): at most PavementRoute.MaxWhyRowsPerKey rows per key (KEYS sizes the map for that, so
                // ParallelWriter.Add never runs past its capacity); the rest are only counted and the readout row says truncated
                why.Seen++;
                if (why.Rows >= PavementRoute.MaxWhyRowsPerKey) return;
                why.Rows++;
                why.W.Add(access, new WhyCar
                {
                    Car = car, Lane = lane, Gap = gap, Speed = speed, Lead = PavementRoute.Lead(math.max(0f, speed), braking),
                    Y = m_TransformData.TryGetComponent(car, out Game.Objects.Transform t) ? t.m_Position.y : float.NaN,
                    Takes = (byte)(takes ? 1 : 0), Closes = (byte)(closes ? 1 : 0),
                });
            }

            /// <summary>
            /// JR-T-061: the car's path really takes this access lane: it is on it, or it is among its first navigation lanes
            /// (AccessClear.MaxNavLanes) or the next path elements (PavementRoute.MaxPathElements from PathOwner.m_ElementIndex; a
            /// car far back on the route has not put the access lane in its navigation lanes yet). A car going straight past never.
            /// </summary>
            public bool TakesRoute(Entity car, Entity access)
            {
                if (m_CarLaneObjData.TryGetComponent(car, out CarCurrentLane cl) && cl.m_Lane == access) return true;
                if (Takes(car, access)) return true;
                if (!m_PathOwnerData.TryGetComponent(car, out PathOwner po) || (po.m_State & (PathFlags.Pending | PathFlags.Failed)) != 0) return false;
                if (!m_PathElements.TryGetBuffer(car, out DynamicBuffer<PathElement> path)) return false;
                int end = math.min(path.Length, po.m_ElementIndex + PavementRoute.MaxPathElements);
                for (int k = math.max(0, po.m_ElementIndex); k < end; k++) if (path[k].m_Target == access) return true;
                return false;
            }

            /// <summary>
            /// JR-T-061: 1.6.9's finder for an access lane whose route lanes the static walk could not resolve: road cars turning in
            /// before the branch point (the static road lane), then cars near the crossing whose path takes the access (one 10 m
            /// moving-object search), with the pavement-route lead and the height band on the box cars.
            /// </summary>
            private bool FindFallback(Entity access, in MouthStatic s, ref CarFound found, int read, bool track, ref WhySink why)
            {
                Curve ac = s.Curve;
                float at = s.Lo * ac.m_Length;
                Entity roadRead = Entity.Null;
                if (s.Road != Entity.Null && s.RoadHasCurve != 0 && m_LaneObjects.TryGetBuffer(s.Road, out DynamicBuffer<LaneObject> roadObjects))
                {
                    Entity road = s.Road;
                    Curve rcv = s.RoadCurve;
                    roadRead = road;
                    float t2 = s.T2;
                    if (read + roadObjects.Length > AccessClear.MaxCars) Add(AccessClearCounts.CorridorCapHits, 1);
                    for (int k = 0; k < roadObjects.Length && read < AccessClear.MaxCars; k++)
                    {
                        LaneObject o = roadObjects[k];
                        if (o.m_CurvePosition.x >= t2) continue;
                        Entity e = o.m_LaneObject;
                        if (m_ParkedCarData.HasComponent(e) || !Candidate(e, out CarData data, out float front, out float back)) continue;
                        read++;
                        if (!Takes(e, access)) continue;
                        float speed = Speed(e, rcv, o.m_CurvePosition.x);
                        float gap = (t2 - o.m_CurvePosition.x) * rcv.m_Length + at - front;
                        bool closes = PavementRoute.Closes(gap, false, speed, data.m_Braking, true, WalkerBound(e), front - back, out bool waiting);
                        if (track) WhyRow(ref why, access, e, road, gap, speed, data.m_Braking, true, closes);
                        if (!closes) continue;
                        Found(ref found, e, road, gap, speed, data.m_Braking, waiting, 0);
                        return true;
                    }
                }
                // a lane feeding the access (the lot's own lane): one moving-object search around the crossing
                float3 point = s.Point;
                var it = new FeederIterator { m_Box = new Bounds2(point.xz - AccessClear.FeederSearch, point.xz + AccessClear.FeederSearch), m_Cars = m_CarLaneObjData };
                m_MovingTree.Iterate(ref it);
                if (it.m_Found.Length >= AccessClear.MaxFeeders) Add(AccessClearCounts.CorridorCapHits, 1);
                for (int k = 0; k < it.m_Found.Length; k++)
                {
                    Entity f = it.m_Found[k];
                    if (!m_CarLaneObjData.TryGetComponent(f, out CarCurrentLane fl) || fl.m_Lane == access || (roadRead != Entity.Null && fl.m_Lane == roadRead)) continue;
                    // JR-T-065b step 5: Takes first (one navigation-buffer read, rarely true) before ParkedCar / Candidate; all pure tests, no counter between
                    if (!Takes(f, access) || m_ParkedCarData.HasComponent(f) || !Candidate(f, out CarData data, out float front, out float back)) continue;
                    if (!m_TransformData.TryGetComponent(f, out Game.Objects.Transform t)) continue;
                    // JR-T-061: another level (a car-park deck above / below the crossing)
                    if (!PavementRoute.SameLevel(t.m_Position.y, point.y)) { Add(AccessClearCounts.HeightSkips, 1); continue; }
                    float3 fwd = math.forward(t.m_Rotation);
                    float2 d = point.xz - (t.m_Position + fwd * front).xz;
                    float gap = math.length(d) * (math.dot(d, fwd.xz) >= 0f ? 1f : -1f);
                    float speed = m_MovingData.TryGetComponent(f, out Moving mv) ? math.dot(mv.m_Velocity.xz, math.normalizesafe(fwd.xz)) : 0f;
                    bool closes = PavementRoute.Closes(gap, false, speed, data.m_Braking, true, WalkerBound(f), front - back, out bool waiting);
                    if (track) WhyRow(ref why, access, f, fl.m_Lane, gap, speed, data.m_Braking, true, closes);
                    if (!closes) continue;
                    Found(ref found, f, fl.m_Lane, gap, speed, data.m_Braking, waiting, 0);
                    return true;
                }
                return false;
            }

            /// <summary>JR-T-059: the access lanes of one walking lane's overlap buffer, distinct, in buffer order (what AddAccesses adds).</summary>
            public LaneAccs LaneAccessList(Entity walkLane)
            {
                var la = default(LaneAccs);
                la.Overlaps = -1;
                if (!m_LaneOverlaps.TryGetBuffer(walkLane, out DynamicBuffer<LaneOverlap> ov)) return la;
                la.Overlaps = ov.Length;
                // JR-T-065b step 5: the access flag of every overlap, once per lane read (WayClearOf's per-walker CarLane reads)
                if (ov.Length <= CorridorPlan.MaskOverlaps)
                {
                    for (int k = 0; k < ov.Length; k++)
                        la.AccessMask = CorridorPlan.WithBit(la.AccessMask, k, m_CarLaneData.TryGetComponent(ov[k].m_Other, out Game.Net.CarLane mcl) && AccessCrossing.IsAccessLane((uint)mcl.m_Flags));
                    la.MaskValid = 1;
                }
                for (int k = 0; k < ov.Length; k++)
                {
                    if (!IsAccess(ov[k], out _, out _, out _)) continue;
                    Entity a = ov[k].m_Other;
                    if (la.Accs.Contains(a)) continue;
                    if (la.Accs.Length >= la.Accs.Capacity) { la.Overflow = 1; return la; }
                    la.Accs.Add(a);
                }
                return la;
            }

            /// <summary>JR-T-065a (step 2): element x of a list built this update, by reference (no copy; JUDGE only reads it).</summary>
            public static unsafe ref T At<T>(NativeArray<T> a, int x) where T : struct =>
                ref UnsafeUtility.ArrayElementAsRef<T>(NativeArrayUnsafeUtility.GetUnsafeBufferPointerWithoutChecks(a), x);

            /// <summary>
            /// JR-T-065a (step 1 seam, step 3 reuse): the walker's route samples as Judge reads them: where they stand, then their
            /// current lane every <see cref="AccessCorridor.RouteStep"/> m up to <see cref="AccessCorridor.LookAhead"/>, then the
            /// path lanes ahead (1.8.0 Judge's code, moved here unchanged); tp = their curve position, endRun = route metres to
            /// the current lane's end.
            /// </summary>
            public void RouteOf(ref WalkerPlan w, out RoutePts r, out float tp, out float endRun)
            {
                Entity person = w.Person;
                HumanCurrentLane lane = w.Lane;
                Game.Objects.Transform t = w.Transform;
                Curve c = w.Curve;
                bool ended = (lane.m_Flags & CreatureLaneFlags.EndReached) != 0;
                int nextLanes = w.NextLanes, first = w.First;
                DynamicBuffer<PathElement> path = default;
                if (nextLanes > 0) path = m_PathElements[person];
                float len = c.m_Length;
                MathUtils.Distance(c.m_Bezier.xz, t.m_Position.xz, out tp);
                float y = lane.m_CurvePosition.y;
                // the walker's offset from the lane centre (kept along the current lane: parallel lanes beside a drive matter)
                float2 off = t.m_Position.xz - MathUtils.Position(c.m_Bezier, tp).xz;
                r = default;
                r.Add(new float4(t.m_Position.xz, 0f, tp), t.m_Position.y);   // JR-T-061: heights (the floor filter)
                float remain = ended ? 0f : math.abs(y - tp) * len;
                float dir = y >= tp ? 1f : -1f;
                float run = math.min(remain, AccessCorridor.LookAhead);
                int steps = math.min((int)math.ceil(run / AccessCorridor.RouteStep), AccessCorridor.MaxRoute - 1);
                for (int s = 1; s <= steps; s++)
                {
                    float d = s == steps && remain <= AccessCorridor.LookAhead ? y : tp + dir * math.min(s * AccessCorridor.RouteStep, remain) / len;
                    float3 cp = MathUtils.Position(c.m_Bezier, d);
                    r.Add(new float4(cp.xz + off, 0f, d), cp.y);
                }
                endRun = remain;   // route metres to the current lane's end
                float total = run;
                if (remain < AccessCorridor.LookAhead && nextLanes > 0)
                {
                    float2 prev = r.P[r.P.Length - 1].xy;
                    for (int n = 0; n < nextLanes && total < AccessCorridor.LookAhead; n++)
                    {
                        int idx = first + n;
                        Entity next = path[idx].m_Target;
                        if (!m_CurveData.TryGetComponent(next, out Curve nc) || !(nc.m_Length > 0.01f)) break;
                        float a = path[idx].m_TargetDelta.x, b = path[idx].m_TargetDelta.y;
                        float nl = math.abs(b - a) * nc.m_Length;
                        float nd = b >= a ? 1f : -1f;
                        for (float m = 0f; total < AccessCorridor.LookAhead && r.P.Length < AccessCorridor.MaxRoute; m += AccessCorridor.RouteStep)
                        {
                            float mm = math.min(m, nl);
                            float d = a + nd * mm / nc.m_Length;
                            float3 q3 = MathUtils.Position(nc.m_Bezier, d);
                            float2 q = q3.xz;
                            total += math.distance(prev, q);
                            prev = q;
                            r.Add(new float4(q, n + 1, d), q3.y);
                            if (mm >= nl) break;
                        }
                    }
                }
            }

            /// <summary>
            /// The second half of 1.6.8's JudgeCorridor (the walker's route against the closed corridors on their way; inside a closed
            /// corridor wins, never held; else the nearest edge ahead is where they are held). JR-T-059: the first half (the walker's
            /// keys) ran in COLLECT; this reads only the walker's own lane / path / position and the corridors built this update, so
            /// walkers are judged in parallel.
            /// </summary>
            public Judgement Judge(ref WalkerPlan w, in NativeParallelHashMap<Entity, int> keyIndex, in NativeArray<Corridor> built, in NativeArray<CorridorBody> bodies, bool track, NativeArray<WhyRec> why)
            {
                var j = default(Judgement);
                Entity person = w.Person;
                HumanCurrentLane lane = w.Lane;
                int nk = w.Accs.Length;
                // JR-T-065a (step 2): each key's index looked up once; the corridors read by reference (1.8.0 copied each twice)
                var idx = default(FixedList512Bytes<int>);
                // JR-T-053b (review F4): the corridors first; the walker's route is sampled only when one of them is closed
                bool anyClosed = false;
                for (int k = 0; k < nk; k++)
                {
                    int x = keyIndex.TryGetValue(w.Accs[k], out int xi) ? xi : -1;
                    idx.Add(x);
                    if (x >= 0 && At(built, x).Closed != 0) anyClosed = true;
                }
                if (!anyClosed)
                {
                    // JR-T-061 readout (the tracked walker only): every corridor open
                    if (track) for (int k = 0; k < nk; k++) if (idx[k] >= 0) WhyAdd(why, w.Accs[k], in At(built, idx[k]), PavementRoute.Reason.None);
                    return j;
                }

                float len = w.Curve.m_Length;
                float y = lane.m_CurvePosition.y;
                RouteOf(ref w, out RoutePts r, out float tp, out float endRun);
                // every closed corridor on the way (review F5: inside one corridor's margin, another's edge still holds them); the
                // car's path (core, or the car's own blocker) wins and ends the search: they clear it, never held
                AccessCorridor.Verdict best = AccessCorridor.Verdict.None;
                float bestD = float.MaxValue;
                for (int k = 0; k < nk; k++)
                {
                    Entity access = w.Accs[k];
                    int x = idx[k];
                    if (x < 0) continue;
                    ref Corridor cor = ref At(built, x);
                    if (cor.Closed == 0)
                    {
                        if (track) WhyAdd(why, access, in cor, PavementRoute.Reason.None);
                        continue;
                    }
                    ref CorridorBody body = ref At(bodies, x);
                    bool enters = AccessCorridor.Entry(ref body.Pts, ref r, out bool insideNow, out bool inCore, out float coreD, out int e, out float f, out float entryD, out _);
                    // JR-T-053c (re-review R1): the span the car's own pedestrian test stops it for on this lane: a walker in it is never
                    // held (the car waits for them), and nobody steps into it (held at its edge when that comes first)
                    float wayD = CarStopSpan(lane.m_Lane, lane.m_CurvePosition.x, y, len, ref body, out bool inWayNow, out float wayLimit);
                    if (!enters && !(wayD < float.PositiveInfinity))
                    {
                        if (track) WhyAdd(why, access, in cor, HeightOnly(ref body, in r) ? PavementRoute.Reason.Height : PavementRoute.Reason.NotOnWay);
                        continue;
                    }
                    // JR-T-058: a route corridor is closed per walker: their crossing point measured along the car's route
                    if (cor.Route != 0 && !RouteClosed(ref cor, ref body, ref r, enters, insideNow, e, f, entryD, wayD))
                    {
                        if (track) WhyAdd(why, access, in cor, PavementRoute.Reason.RouteNotClosing);
                        continue;
                    }
                    AccessCorridor.Verdict v = AccessCorridor.JudgeWay(true, enters, insideNow, inCore, coreD, entryD, cor.CarBlocker == person || inWayNow, wayD, out bool atWay);
                    if (inWayNow && v == AccessCorridor.Verdict.Inside) Add(AccessClearCounts.CorridorStopSpanFree, 1);
                    float limit = tp;
                    if (atWay) { limit = wayLimit; entryD = wayD; }
                    else if (v == AccessCorridor.Verdict.Hold)
                    {
                        if (r.P[e - 1].z == 0f && r.P[e].z == 0f) limit = math.lerp(r.P[e - 1].w, r.P[e].w, f);
                        else if (entryD - endRun <= AccessCorridor.NextLaneSlack) limit = y;   // the edge lies just into the next lane: their lane's end
                        else
                        {
                            if (track) WhyAdd(why, access, in cor, PavementRoute.Reason.Later);
                            continue;   // farther along the next lane: judged again once they are on it
                        }
                    }
                    if (track) WhyAdd(why, access, in cor, PavementRoute.FromVerdict(v, cor.CarBlocker == person, inWayNow));
                    AccessCorridor.Verdict before = best;
                    float beforeD = bestD;
                    bool stop = AccessCorridor.Merge(ref best, ref bestD, v, v == AccessCorridor.Verdict.Hold ? entryD : 0f);
                    if (best != before || bestD != beforeD)
                    {
                        j.Key = cor.Key != 0 ? cor.Key : AccessCorridor.Key(access.Index, access.Version);   // JR-T-058b: a route corridor keys by its building (else access lane)
                        j.Family = cor.Family != 0 ? cor.Family : j.Key;
                        j.Car = cor.Car;
                        j.Limit = limit;
                        j.ForWalkers = cor.ForWalkers != 0;
                        j.Zone = cor.Zone;
                        j.Pave = cor.Pave;
                    }
                    if (stop) break;
                }
                j.Verdict = best;
                if (best == AccessCorridor.Verdict.None) j = default;
                // JR-T-061: held at the DRIVE's edge: never on the other access lane of the same drive (in / out side by side)
                else if (best == AccessCorridor.Verdict.Hold && m_LaneOverlaps.TryGetBuffer(lane.m_Lane, out DynamicBuffer<LaneOverlap> dov) && ReadAccesses(dov, len, out Accesses drives))
                    j.Limit = PavementRoute.DriveEdge(tp, j.Limit, in drives.Spans);
                Add(AccessClearCounts.CorridorJudged, 1);
                return j;
            }

            /// <summary>
            /// The lane's access spans (curve deltas), each widened by half its car lane's width per side (JR-T-051b, main ruling
            /// 23 Nov: the drive itself is kept clear, Core AccessClear.Widened): places, standing counters, room and own-side places
            /// read these; give-way reads the game's own spans (acc.Game, JR-T-051c).
            /// </summary>
            public bool ReadAccesses(DynamicBuffer<LaneOverlap> ov, float len, out Accesses acc)
            {
                acc = default;
                for (int j = 0; j < ov.Length; j++)
                {
                    if (!IsAccess(ov[j], out float lo, out float hi, out _)) continue;
                    acc.Add(lo, hi, AccessHalfWidth(ov[j].m_Other));
                }
                acc.Game = acc.Spans;
                acc.Spans = AccessClear.Widened(acc.Spans, acc.Half, len, 1f);
                return acc.Spans.Count > 0;
            }

            /// <summary>Half the access car lane's own width (NetLaneData.m_Width of its prefab), 0 when unread.</summary>
            public float AccessHalfWidth(Entity carLane)
            {
                if (!m_PrefabRefData.TryGetComponent(carLane, out PrefabRef pr) || !m_NetLaneData.TryGetComponent(pr.m_Prefab, out NetLaneData nl)) return 0f;
                return math.max(0f, nl.m_Width) * 0.5f;
            }

            /// <summary>One overlap is a building access (road crossing of a SideConnection car lane): its range on this lane and the overlap start on the car lane (curve deltas).</summary>
            public bool IsAccess(LaneOverlap o, out float lo, out float hi, out float otherStart) => IsAccess(o, out lo, out hi, out otherStart, out _);

            /// <summary>As above, with the overlap end on the car lane (curve delta; JR-T-051c: a car on the span).</summary>
            public bool IsAccess(LaneOverlap o, out float lo, out float hi, out float otherStart, out float otherEnd)
            {
                lo = hi = otherStart = otherEnd = 0f;
                bool roadOrTrack = (o.m_Flags & (OverlapFlags.Road | OverlapFlags.Track)) != 0;
                bool merge = (o.m_Flags & (OverlapFlags.MergeStart | OverlapFlags.MergeEnd | OverlapFlags.MergeMiddleStart | OverlapFlags.MergeMiddleEnd)) != 0;
                if (!roadOrTrack || merge) return false;
                bool isCar = m_CarLaneData.TryGetComponent(o.m_Other, out Game.Net.CarLane cl);
                if (!AccessClear.AccessOverlap(roadOrTrack, merge, isCar, (uint)cl.m_Flags)) return false;
                lo = math.min((float)o.m_ThisStart, o.m_ThisEnd) * (1f / 255f);
                hi = math.max((float)o.m_ThisStart, o.m_ThisEnd) * (1f / 255f);
                otherStart = math.min((float)o.m_OtherStart, o.m_OtherEnd) * (1f / 255f);
                otherEnd = math.max((float)o.m_OtherStart, o.m_OtherEnd) * (1f / 255f);
                return true;
            }

            /// <summary>Overlap k of the buffer is an access over span idx (curve deltas): the car lane and where the overlap starts on it.</summary>
            public bool SpanLane(DynamicBuffer<LaneOverlap> ov, int k, in AccessClear.Spans spans, int idx, out Entity lane, out float otherStart) =>
                SpanLane(ov, k, spans, idx, out lane, out otherStart, out _);

            /// <summary>As above, with the overlap end on the car lane (curve delta).</summary>
            public bool SpanLane(DynamicBuffer<LaneOverlap> ov, int k, in AccessClear.Spans spans, int idx, out Entity lane, out float otherStart, out float otherEnd)
            {
                lane = Entity.Null;
                if (!IsAccess(ov[k], out float lo, out float hi, out otherStart, out otherEnd)) return false;
                if (lo > spans.Hi(idx) || hi < spans.Lo(idx)) return false;
                lane = ov[k].m_Other;
                return true;
            }


            /// <summary>
            /// JR-T-058b (review F3): the road edge / node is a pedestrian street by the game's own marker (Core AccessCorridor.PedStreetRoad):
            /// its through car lanes are all PublicOnly and its prefab is not a public-transport road. One pass over its sub-lanes.
            /// </summary>
            public bool PedStreetOwner(Entity owner)
            {
                if (m_BuildingData.HasComponent(owner) || !m_SubLanes.TryGetBuffer(owner, out DynamicBuffer<Game.Net.SubLane> subs)) return false;
                int cars = 0, publicOnly = 0;
                for (int k = 0; k < subs.Length; k++)
                {
                    if (!m_CarLaneData.TryGetComponent(subs[k].m_SubLane, out Game.Net.CarLane cl) || !AccessCorridor.PedStreetCounts((uint)cl.m_Flags)) continue;
                    cars++;
                    if (((uint)cl.m_Flags & AccessCorridor.CarLanePublicOnly) != 0) publicOnly++;
                }
                bool ptRoad = m_PrefabRefData.TryGetComponent(owner, out PrefabRef pr) && m_NetData.TryGetComponent(pr.m_Prefab, out NetData nd)
                    && (nd.m_RequiredLayers & Layer.PublicTransportRoad) != 0;
                return AccessCorridor.PedStreetRoad(cars, publicOnly, ptRoad);
            }

            /// <summary>JR-T-058: the access lane joins a pedestrian street (JR-T-058b: its owner edge is one by the game's marker).</summary>
            public bool PedStreetAccess(Entity access) => m_OwnerData.TryGetComponent(access, out Owner ow) && PedStreetOwner(ow.m_Owner);

            /// <summary>
            /// JR-T-058b (review F1): the building that owns a lane (directly or through its sub-nets / sub-objects, up to 4 owner
            /// levels; the TOP building: a lot or extension owned by a main building gives the main building). Null: none.
            /// </summary>
            public Entity OwnerBuilding(Entity lane)
            {
                Entity o = lane, top = Entity.Null;
                for (int n = 0; n < 4; n++)
                {
                    if (!m_OwnerData.TryGetComponent(o, out Owner ow)) break;
                    o = ow.m_Owner;
                    if (m_BuildingData.HasComponent(o)) top = o;
                }
                return top;
            }

            /// <summary>
            /// JR-T-058n (merge review F1): the building an access lane (SideConnection car lane, owned by the road edge) leads to. The
            /// game (LaneSystem CreateEdgeConnectionLane / middle connections) makes its building end PathNode from the building
            /// sub-net edge at a node connected to the road edge (ConnectPosition.m_Owner); that edge (or node) is found among the road
            /// edge's ConnectedNode / their ConnectedEdge and its top owner building is the answer. Null: not found (the access key
            /// stays the family).
            /// </summary>
            public Entity AccessBuilding(Entity access)
            {
                if (!m_LaneData.TryGetComponent(access, out Lane al) || !m_OwnerData.TryGetComponent(access, out Owner ow)) return Entity.Null;
                Entity road = ow.m_Owner;
                var roadNode = new PathNode(road, (ushort)0);
                PathNode far = !al.m_StartNode.OwnerEquals(roadNode) ? al.m_StartNode : al.m_EndNode;
                if (far.OwnerEquals(roadNode)) return Entity.Null;
                if (m_ConnectedNodes.HasBuffer(road)) return ConnectedBuilding(road, far);
                // an access lane of a road NODE (its middle connections come from the node's edges' connected nodes)
                if (!m_ConnectedEdges.TryGetBuffer(road, out DynamicBuffer<Game.Net.ConnectedEdge> roadEdges)) return Entity.Null;
                for (int i = 0; i < roadEdges.Length; i++)
                {
                    Entity b = ConnectedBuilding(roadEdges[i].m_Edge, far);
                    if (b != Entity.Null) return b;
                }
                return Entity.Null;
            }

            /// <summary>JR-T-058n: the top owner building of the node / edge connected to road edge <paramref name="edge"/> whose PathNode owner is <paramref name="far"/>'s.</summary>
            public Entity ConnectedBuilding(Entity edge, PathNode far)
            {
                if (!m_ConnectedNodes.TryGetBuffer(edge, out DynamicBuffer<Game.Net.ConnectedNode> nodes)) return Entity.Null;
                for (int i = 0; i < nodes.Length; i++)
                {
                    Entity node = nodes[i].m_Node;
                    if (far.OwnerEquals(new PathNode(node, (ushort)0))) return OwnerBuilding(node);
                    if (!m_ConnectedEdges.TryGetBuffer(node, out DynamicBuffer<Game.Net.ConnectedEdge> edges)) continue;
                    for (int k = 0; k < edges.Length; k++)
                        if (far.OwnerEquals(new PathNode(edges[k].m_Edge, (ushort)0))) return OwnerBuilding(edges[k].m_Edge);
                }
                return Entity.Null;
            }

            /// <summary>JR-T-058: Core AccessCorridor.RouteLane for a lane of a car's path; an access lane on a pedestrian street sets pedStreet.</summary>
            public bool IsRouteLane(Entity lane, ref bool pedStreet)
            {
                Entity acc = Entity.Null, bld = Entity.Null;
                return IsRouteLane(lane, ref pedStreet, ref acc, ref bld);
            }

            /// <summary>As above; accessLane = the first access lane met; building = the first building-owned route lane's building (JR-T-058b: the hold key / family).</summary>
            public bool IsRouteLane(Entity lane, ref bool pedStreet, ref Entity accessLane, ref Entity building)
            {
                if (lane == Entity.Null) return false;
                bool access = m_CarLaneData.TryGetComponent(lane, out Game.Net.CarLane cl) && AccessCrossing.IsAccessLane((uint)cl.m_Flags);
                if (access && !pedStreet) pedStreet = PedStreetAccess(lane);
                if (access && accessLane == Entity.Null) accessLane = lane;
                Entity owner = access ? Entity.Null : OwnerBuilding(lane);
                if (owner != Entity.Null && building == Entity.Null) building = owner;
                return AccessCorridor.RouteLane(access, owner != Entity.Null);
            }

            /// <summary>JR-T-058: the car is on a route road edge &lt;-&gt; spot: its current lane or one of its first navigation lanes is route.</summary>
            public bool RouteCar(Entity car, in CarCurrentLane cl)
            {
                bool ped = true;   // the pedestrian-street read is not needed here
                if (IsRouteLane(cl.m_Lane, ref ped)) return true;
                if (!m_NavigationLanes.TryGetBuffer(car, out DynamicBuffer<CarNavigationLane> nav)) return false;
                int n = math.min(nav.Length, AccessClear.MaxNavLanes);
                for (int q = 0; q < n; q++) if (IsRouteLane(nav[q].m_Lane, ref ped)) return true;
                return false;
            }


            /// <summary>JR-T-058b: the near access lanes then the near route cars into the walker's list (63: 15 overlap + 15 near accesses + 24 cars fit).</summary>
            public static void CopyNear(in NearAccesses na, ref FixedList512Bytes<Entity> accs)
            {
                for (int k = 0; k < na.Accs.Length && accs.Length < accs.Capacity; k++) if (!accs.Contains(na.Accs[k])) accs.Add(na.Accs[k]);
                for (int k = 0; k < na.Cars.Length && accs.Length < accs.Capacity; k++) if (!accs.Contains(na.Cars[k])) accs.Add(na.Cars[k]);
            }


            /// <summary>
            /// JR-T-053c (re-review L1): the pre-gate of the proximity search. The road edge the walking lane belongs to: the
            /// building's road (Building.m_RoadEdge) when a building owns it (up to 3 owner levels), else, for a side-connection
            /// walking lane, its own owner (the road edge). True when one of that edge's access lanes (SideConnection car lanes) has
            /// curve bounds meeting <paramref name="box"/>, or when no edge is known (then the search runs as before: F2 is kept).
            /// </summary>
            public bool AccessNear(Entity walkLane, int pedFlags, bool pedStreet, Bounds2 box)
            {
                Entity edge = Entity.Null, o = walkLane;
                bool building = false;
                for (int n = 0; n < 3; n++)
                {
                    if (!m_OwnerData.TryGetComponent(o, out Owner ow)) break;
                    o = ow.m_Owner;
                    if (n == 0 && ((pedFlags & AccessCorridor.PedestrianSideConnection) != 0 || pedStreet)) edge = o;
                    if (m_BuildingData.TryGetComponent(o, out Game.Buildings.Building bd)) { edge = bd.m_RoadEdge; building = true; break; }
                }
                if (!building && (pedFlags & AccessCorridor.PedestrianSideConnection) == 0 && !pedStreet) return true;
                // JR-T-058: a building with its own car lanes (lot bays, a garage connection) has car routes inside: always searched
                if (building && OwnsCarLanes(o)) return true;
                // 3bc573a review: a building with its own sub-net road has Building.m_RoadEdge = that OWN road (RoadConnectionSystem checks the
                // sub-net edges first), but its access lanes (SideConnection car lanes) are owned by the PUBLIC edge or node it joins, so the
                // owned road's sub-lanes never hold one: gating on them would skip exactly the school / lot buildings F2 is for. Owned road = search.
                if (building && edge != Entity.Null && m_OwnerData.HasComponent(edge)) return true;
                if (edge == Entity.Null || !m_SubLanes.TryGetBuffer(edge, out DynamicBuffer<Game.Net.SubLane> subs)) return true;
                for (int k = 0; k < subs.Length; k++)
                {
                    Entity l = subs[k].m_SubLane;
                    if (!m_CarLaneData.TryGetComponent(l, out Game.Net.CarLane cl) || !AccessCrossing.IsAccessLane((uint)cl.m_Flags)) continue;
                    if (!m_CurveData.TryGetComponent(l, out Curve lc)) continue;
                    if (MathUtils.Intersect(MathUtils.Bounds(lc.m_Bezier).xz, box)) return true;
                }
                return false;
            }

            /// <summary>JR-T-058: the building owns car lanes itself (parking bays, connection lanes to a garage / entry): car routes inside it.</summary>
            public bool OwnsCarLanes(Entity building)
            {
                if (!m_SubLanes.TryGetBuffer(building, out DynamicBuffer<Game.Net.SubLane> subs)) return false;
                for (int k = 0; k < subs.Length; k++)
                {
                    Entity l = subs[k].m_SubLane;
                    if (m_CarLaneData.HasComponent(l) || m_ParkingLaneData.HasComponent(l) || m_ConnectionLaneData.HasComponent(l)) return true;
                }
                return false;
            }

            /// <summary>Adds a car lane when it is an access lane (a SideConnection car lane with a curve), once. False = the list was full (JR-T-058 cap count).</summary>
            public bool AddAccessLane(Entity carLane, ref FixedList128Bytes<Entity> accs)
            {
                if (carLane == Entity.Null || accs.Contains(carLane)) return true;
                if (!m_CarLaneData.TryGetComponent(carLane, out Game.Net.CarLane cl) || !AccessCrossing.IsAccessLane((uint)cl.m_Flags)) return true;
                if (!m_CurveData.HasComponent(carLane)) return true;
                if (accs.Length >= accs.Capacity) return false;
                accs.Add(carLane);
                return true;
            }

            /// <summary>The access lanes (SideConnection car lanes) one walking lane overlaps, added once each (at most 15).</summary>
            public void AddAccesses(Entity walkLane, ref FixedList512Bytes<Entity> accs)
            {
                if (!m_LaneOverlaps.TryGetBuffer(walkLane, out DynamicBuffer<LaneOverlap> ov)) return;
                for (int k = 0; k < ov.Length; k++)
                {
                    if (!IsAccess(ov[k], out _, out _, out _)) continue;
                    Entity a = ov[k].m_Other;
                    if (accs.Contains(a)) continue;
                    if (accs.Length >= accs.Capacity) return;
                    accs.Add(a);
                }
            }


            /// <summary>
            /// JR-T-058: the ROUTE corridor of one car on a route road edge &lt;-&gt; spot (Core AccessCorridor.NextRouteStep): road lanes
            /// before the route count to its lead only; the route lanes (access lane, the building's lanes) are sampled from the car's
            /// rear (when it is already on the route) to the first spot element (ParkingSpace / Connection / Area / TransformTarget)
            /// or <see cref="AccessCorridor.RouteAhead"/> m ahead of its front; a bay ends with the bay target pose (the game's
            /// CalculateParkingSpaceTarget, off the lane curve). A road lane after the route (the car left) ends it. Closed = it has
            /// points; closing is judged per walker (RouteClosed).
            /// </summary>
            public void BuildRoute(Entity car, ref Corridor cor, ref CorridorBody body)
            {
                cor = default;   // JR-T-065a: the header only (the payload is written once the car is read)
                cor.Route = 1;
                cor.Zone = (byte)AccessCorridor.Zone.Lot;
                if (!Candidate(car, out CarData data, out float front, out float back) || !m_CarLaneObjData.TryGetComponent(car, out CarCurrentLane cl)
                    || !m_TransformData.TryGetComponent(car, out Game.Objects.Transform ct)) return;
                cor.Car = car;
                body.Clear();   // JR-T-065a: the payload starts empty (as default) before the route is sampled
                if (m_BlockerData.TryGetComponent(car, out Blocker cb)) cor.CarBlocker = cb.m_Blocker;
                cor.ForWalkers = (byte)(WalkerBound(car) ? 1 : 0);
                cor.Length = front - back;
                float3 fwd = math.forward(ct.m_Rotation);
                cor.Speed = m_MovingData.TryGetComponent(car, out Moving mv) ? math.dot(mv.m_Velocity.xz, math.normalizesafe(fwd.xz)) : 0f;
                cor.Braking = VehicleUtils.GetBrakingDistance(data, math.max(0f, cor.Speed), 4f / 15f);
                float carHalf = AccessCorridor.CarHalfWidth;
                ObjectGeometryData g = default;
                if (m_PrefabRefData.TryGetComponent(car, out PrefabRef pr) && m_GeometryData.TryGetComponent(pr.m_Prefab, out g))
                    carHalf = math.max(0.5f, (g.m_Bounds.max.x - g.m_Bounds.min.x) * 0.5f);
                bool ped = false;
                bool hasNav = m_NavigationLanes.TryGetBuffer(car, out DynamicBuffer<CarNavigationLane> nav);
                int n = hasNav ? math.min(nav.Length, AccessClear.MaxNavLanes) : 0;
                bool started = false, ended = false;
                float lead = 0f, sampled = 0f;
                Entity accessLane = Entity.Null, building = Entity.Null;
                // the car's stop span is read only on its ROUTE lanes (a pedestrian street's length stays walker space)
                if (IsRouteLane(cl.m_Lane, ref ped, ref accessLane, ref building))
                {
                    AddCarLane(ref body.Lanes, cl.m_Lane);
                    // on the route: from the car's rear (its body is car space too)
                    started = true;
                    lead = AccessCorridor.RearLead(back, front);
                    AddRoutePoint(ref body.Pts, ct.m_Position + fwd * back, ref sampled);
                    SampleRoute(cl.m_Lane, cl.m_CurvePosition.x, cl.m_CurvePosition.z, ref body.Pts, lead, ref sampled);
                    // the car is in its final manoeuvre (no lanes ahead, its lane is the spot): the bay pose
                    if (n == 0 && AccessCorridor.RouteEnd((uint)cl.m_LaneFlags)) { BayPose(cl.m_Lane, cl.m_CurvePosition.z, g, ref body.Pts, ref sampled); ended = true; }
                }
                else if (m_CurveData.TryGetComponent(cl.m_Lane, out Curve cc))
                    lead = math.abs(cl.m_CurvePosition.z - cl.m_CurvePosition.x) * cc.m_Length - front;
                for (int k = 0; k < n && !ended; k++)
                {
                    CarNavigationLane nl = nav[k];
                    AccessCorridor.RouteAction step = AccessCorridor.NextRouteStep(IsRouteLane(nl.m_Lane, ref ped, ref accessLane, ref building), started, ended);
                    if (step == AccessCorridor.RouteAction.Stop) break;
                    if (!m_CurveData.TryGetComponent(nl.m_Lane, out Curve nc)) break;
                    float l = math.abs(nl.m_CurvePosition.y - nl.m_CurvePosition.x) * nc.m_Length;
                    if (step == AccessCorridor.RouteAction.Lead)
                    {
                        lead += l;
                        if (lead > AccessCorridor.RouteAhead) break;   // the route starts too far ahead: open
                        continue;
                    }
                    started = true;
                    AddCarLane(ref body.Lanes, nl.m_Lane);
                    if (!SampleRoute(nl.m_Lane, nl.m_CurvePosition.x, nl.m_CurvePosition.y, ref body.Pts, lead, ref sampled)) break;
                    if (AccessCorridor.RouteEnd((uint)nl.m_Flags))
                    {
                        if ((nl.m_Flags & Game.Vehicles.CarLaneFlags.ParkingSpace) != 0) BayPose(nl.m_Lane, nl.m_CurvePosition.y, g, ref body.Pts, ref sampled);
                        ended = true;
                    }
                }
                if (body.Pts.Count >= AccessCorridor.MaxPoints) Add(AccessClearCounts.RouteCapHits, 1);
                cor.Lead = lead;
                cor.Zone = (byte)AccessCorridor.ZoneOf(true, ped);
                // JR-T-058b (review F1): keyed by the route's BUILDING (every car on it shares the key, also a car already past the
                // access), else by its access lane; never by the car (a new car must not restart a walker's 20 s)
                if (building == Entity.Null && accessLane != Entity.Null) building = AccessBuilding(accessLane);   // JR-T-058n: as the mouth corridor
                if (building != Entity.Null)
                {
                    cor.Key = AccessCorridor.RouteKey(building.Index, building.Version);
                    cor.Family = AccessCorridor.BuildingFamily(building.Index, building.Version);
                }
                else if (accessLane != Entity.Null)
                {
                    cor.Key = AccessCorridor.RouteKey(accessLane.Index, accessLane.Version);
                    cor.Family = AccessCorridor.Key(accessLane.Index, accessLane.Version);
                }
                if (body.Pts.Count < 2 || cor.Key == 0) { body.Pts.P.Clear(); body.Pts.Ys.Clear(); return; }
                cor.Closed = 1;
                AccessCorridor.Finish(ref body.Pts, carHalf);
                Add(AccessClearCounts.RouteBuilt, 1);
                Add(AccessClearCounts.RoutePoints, body.Pts.Count);
            }

            /// <summary>JR-T-058: samples a route lane from curve delta a to b (<see cref="AccessCorridor.RouteSampleStep"/>); false = the route is full (past RouteAhead or MaxPoints).</summary>
            public bool SampleRoute(Entity laneE, float a, float b, ref CorridorPts pts, float lead, ref float sampled)
            {
                if (!m_CurveData.TryGetComponent(laneE, out Curve c) || !(c.m_Length > 0.01f)) return true;
                float l = math.abs(b - a) * c.m_Length;
                float dir = b >= a ? 1f : -1f;
                for (float m = 0f; ; m += AccessCorridor.RouteSampleStep)
                {
                    float mm = math.min(m, l);
                    if (AccessCorridor.PastRouteAhead(lead, sampled) || pts.P.Length >= AccessCorridor.MaxPoints) return false;
                    AddRoutePoint(ref pts, MathUtils.Position(c.m_Bezier, a + dir * mm / c.m_Length), ref sampled);
                    if (mm >= l) break;
                }
                return true;
            }

            /// <summary>JR-T-058: one route point (not a duplicate of the last), counting the route metres sampled.</summary>
            public static void AddRoutePoint(ref CorridorPts pts, float3 q, ref float sampled)
            {
                if (pts.P.Length > 0)
                {
                    float d2 = math.distancesq(pts.P[pts.P.Length - 1].xy, q.xz);
                    if (d2 < 0.09f) return;
                    sampled += math.sqrt(d2);
                }
                if (pts.P.Length >= AccessCorridor.MaxPoints) return;
                pts.Add(q);
            }

            /// <summary>JR-T-058: the bay manoeuvre's end: the car body at the game's parking target pose (rear, front) on a parking lane.</summary>
            public void BayPose(Entity laneE, float curvePos, ObjectGeometryData g, ref CorridorPts pts, ref float sampled)
            {
                if (!m_ParkingLaneData.TryGetComponent(laneE, out Game.Net.ParkingLane pl) || !m_CurveData.TryGetComponent(laneE, out Curve c)
                    || !m_PrefabRefData.TryGetComponent(laneE, out PrefabRef lpr) || !m_PrefabParkingLaneData.TryGetComponent(lpr.m_Prefab, out ParkingLaneData pld)) return;
                Game.Objects.Transform owner = default;
                if (m_OwnerData.TryGetComponent(laneE, out Owner ow) && m_TransformData.TryGetComponent(ow.m_Owner, out Game.Objects.Transform ot)) owner = ot;
                VehicleUtils.CalculateParkingSpaceTarget(pl, pld, g, c, owner, curvePos, out float3 pos, out float3 f, out _);
                float3 fw = math.normalizesafe(f);
                AddRoutePoint(ref pts, pos + fw * g.m_Bounds.min.z, ref sampled);
                AddRoutePoint(ref pts, pos + fw * g.m_Bounds.max.z, ref sampled);
            }

            /// <summary>
            /// JR-T-058: a route corridor closes for THIS walker (Core AccessCorridor.RouteCloses): their crossing point (where they
            /// stand when inside, their entry point, else where they stand) measured along the car's route.
            /// </summary>
            public static bool RouteClosed(ref Corridor cor, ref CorridorBody body, ref RoutePts r, bool enters, bool insideNow, int e, float f, float entryD, float wayD)
            {
                float2 q = r.P[0].xy;
                float qy = r.Y(0);
                if (!insideNow && enters && e > 0) { q = math.lerp(r.P[e - 1].xy, r.P[e].xy, f); qy = PavementRoute.Lerp(r.Y(e - 1), r.Y(e), f); }
                // JR-T-061: the car's route segments on another floor are not measured (Core PavementRoute.HeightBand)
                float along = AccessCorridor.AlongRoute(ref body.Pts, q.x, qy, q.y);
                return AccessCorridor.RouteCloses(cor.Lead, along, cor.Speed, cor.Braking, AccessCorridor.ClearSeconds, cor.ForWalkers != 0, cor.Length, out _, out _);
            }

            /// <summary>JR-T-061 readout: the corridor would be entered if heights were ignored (its segments on the way are on another level).</summary>
            private static bool HeightOnly(ref CorridorBody body, in RoutePts r)
            {
                RoutePts flat = r;
                flat.Ys.Clear();   // unknown heights: never filtered
                CorridorPts pts = body.Pts;
                pts.Ys.Clear();
                return AccessCorridor.Entry(ref pts, ref flat, out _, out _, out _, out _, out _, out _, out _);
            }

            /// <summary>JR-T-061 readout: one judged corridor of the tracked walker (JUDGE writes only that walker's slot).</summary>
            private static void WhyAdd(NativeArray<WhyRec> why, Entity access, in Corridor cor, PavementRoute.Reason reason)
            {
                WhyRec rec = why[0];
                if (rec.Cors.Length >= rec.Cors.Capacity) return;
                PavementRoute.Kind kind = cor.Route != 0 ? PavementRoute.Kind.Route
                    : cor.Zone == (byte)AccessCorridor.Zone.PedStreet ? PavementRoute.Kind.PedStreet
                    : cor.Pave != 0 ? PavementRoute.Kind.PavementRoute : PavementRoute.Kind.Mouth;
                if (reason == PavementRoute.Reason.None) reason = cor.NearCar != Entity.Null ? PavementRoute.Reason.CarTooSlowOrFar : PavementRoute.Reason.NoCar;
                rec.Cors.Add(new WhyCor
                {
                    Access = cor.Route != 0 ? Entity.Null : access, Car = cor.Closed != 0 ? cor.Car : cor.NearCar, CarLane = cor.CarLane,
                    Building = cor.Building, Kind = (byte)kind, Closed = cor.Closed, Reason = (byte)reason,
                    Gap = cor.Closed != 0 ? cor.Gap : cor.NearGap, Speed = cor.CarSpeed, Lead = cor.CarLead, CarY = cor.CarY,
                    Walk = cor.Route != 0 ? (byte)0 : cor.Walk, RouteLanes = cor.RouteLanes, NextLanes = cor.NextLanes, WhySeen = cor.WhySeen, WhyRows = cor.WhyRows,
                    Built = cor.Frame,   // JR-T-065b: the build frame (earlier than the walker's update = reused)
                });
                why[0] = rec;
            }

            /// <summary>JR-T-053c: one of the closing car's lanes (once; at most 15).</summary>
            public static void AddCarLane(ref FixedList128Bytes<Entity> lanes, Entity lane)
            {
                if (lane == Entity.Null || lanes.Length >= lanes.Capacity || lanes.Contains(lane)) return;
                lanes.Add(lane);
            }

            /// <summary>
            /// JR-T-053c (re-review R1): the car's own pedestrian test on the walker's current lane, as the car side runs it
            /// (JRCarLaneSpeedIterator S2-08b NoPushPedestrian: the person's curve position against the overlap range of the car's
            /// lane on this walking lane; B1 PersonInWay on an access, G23 PersonInPath elsewhere = Core AccessCorridor.StopSpan).
            /// inWayNow = the walker stands in the span the car stops for; returns the route metres to that span's near edge when it
            /// lies ahead on this lane (+infinity otherwise) and wayLimit = where to hold them before it (curve delta).
            /// </summary>
            public float CarStopSpan(Entity walkLane, float x, float y, float len, ref CorridorBody cor, out bool inWayNow, out float wayLimit)
            {
                inWayNow = false;
                wayLimit = x;
                float best = float.PositiveInfinity;
                if (cor.Lanes.Length == 0 || !m_LaneOverlaps.TryGetBuffer(walkLane, out DynamicBuffer<LaneOverlap> ov)) return best;
                float p = x * len, target = y * len;
                for (int k = 0; k < ov.Length; k++)
                {
                    Entity other = ov[k].m_Other;
                    if (!cor.Lanes.Contains(other)) continue;
                    bool access = m_CarLaneData.TryGetComponent(other, out Game.Net.CarLane ocl) && AccessCrossing.IsAccessLane((uint)ocl.m_Flags);
                    AccessCorridor.StopSpan(ov[k].m_ThisStart * (1f / 255f), ov[k].m_ThisEnd * (1f / 255f), len, access, out float lo, out float hi);
                    float d = AccessCorridor.WayAhead(p, target, lo, hi, out bool inNow);
                    if (inNow) { inWayNow = true; return 0f; }
                    if (d < best)
                    {
                        best = d;
                        float edge = target >= p ? lo - AccessCorridor.BackOff : hi + AccessCorridor.BackOff;
                        wayLimit = math.saturate(edge / len);
                    }
                }
                return best;
            }

            /// <summary>
            /// JR-T-065a (step 1): <see cref="CarStopSpan"/> over EVERY overlap of the walker's current lane (a superset of any car's
            /// lanes): no corridor's stop span can decide (Core CorridorReach.WayClear). Same inputs and arithmetic as CarStopSpan.
            /// </summary>
            public bool WayClearOf(Entity walkLane, float x, float y, float len, bool walkerIsBlocker, in LaneAccs la, bool hasLa)
            {
                if (!m_LaneOverlaps.TryGetBuffer(walkLane, out DynamicBuffer<LaneOverlap> ov)) return true;
                float p = x * len, target = y * len;
                float nearest = float.PositiveInfinity;
                // JR-T-065b step 5: the lane cache's access flags when it was read from this buffer length (else one read per overlap)
                bool useMask = hasLa && CorridorPlan.MaskUsable(la.MaskValid != 0, la.Overlaps, ov.Length);
                for (int k = 0; k < ov.Length; k++)
                {
                    Entity other = ov[k].m_Other;
                    bool access = useMask ? CorridorPlan.MaskBit(la.AccessMask, k)
                        : m_CarLaneData.TryGetComponent(other, out Game.Net.CarLane ocl) && AccessCrossing.IsAccessLane((uint)ocl.m_Flags);
                    AccessCorridor.StopSpan(ov[k].m_ThisStart * (1f / 255f), ov[k].m_ThisEnd * (1f / 255f), len, access, out float lo, out float hi);
                    float d = AccessCorridor.WayAhead(p, target, lo, hi, out bool inNow);
                    if (inNow) return false;
                    if (d < nearest) nearest = d;
                }
                return CorridorReach.WayClear(false, nearest, walkerIsBlocker);
            }

            /// <summary>JR-T-065a (step 1): every route sample lies farther than radius from the 2-D box of the curve's control points (which holds the corridor centre).</summary>
            public static bool Beyond(in Curve ac, ref RoutePts r, float radius)
            {
                float2 a = ac.m_Bezier.a.xz, b = ac.m_Bezier.b.xz, c = ac.m_Bezier.c.xz, d = ac.m_Bezier.d.xz;
                // a NaN / infinite control point: the centre may be NaN and AddPoint's reach test never drops a point then: no bound
                if (!math.all(math.isfinite(a)) || !math.all(math.isfinite(b)) || !math.all(math.isfinite(c)) || !math.all(math.isfinite(d))) return false;
                float2 mn = math.min(math.min(a, b), math.min(c, d)), mx = math.max(math.max(a, b), math.max(c, d));
                for (int i = 0; i < r.P.Length; i++)
                    if (!CorridorReach.Outside(mn.x, mn.y, mx.x, mx.y, r.P[i].x, r.P[i].y, radius)) return false;
                return true;
            }

            /// <summary>Samples a car lane from curve delta a to b every <see cref="AccessCorridor.SampleStep"/> m (within reach of the crossing); after the access lane (passed) only <see cref="AccessCorridor.Tail"/> m.</summary>
            public void SampleLane(Entity laneE, float a, float b, ref CorridorPts pts, float2 at, bool passed, ref float tail)
            {
                if (!m_CurveData.TryGetComponent(laneE, out Curve c) || !(c.m_Length > 0.01f)) return;
                float l = math.abs(b - a) * c.m_Length;
                float dir = b >= a ? 1f : -1f;
                float step = math.max(AccessCorridor.SampleStep, l / 256f);
                for (float m = 0f; ; m += step)
                {
                    float mm = math.min(m, l);
                    if (passed && tail + mm > AccessCorridor.Tail) { tail = AccessCorridor.Tail; return; }
                    AddPoint(ref pts, MathUtils.Position(c.m_Bezier, a + dir * mm / c.m_Length), at);
                    if (mm >= l) break;
                }
                if (passed) tail += l;
            }

            /// <summary>Adds one path point within <see cref="AccessCorridor.Reach"/> of the crossing (not a duplicate of the last).</summary>
            public static void AddPoint(ref CorridorPts pts, float3 q, float2 at)
            {
                if (math.distancesq(q.xz, at) > AccessCorridor.Reach * AccessCorridor.Reach) return;
                if (pts.P.Length > 0 && math.distancesq(pts.P[pts.P.Length - 1].xy, q.xz) < 0.09f) return;
                if (pts.P.Length >= AccessCorridor.MaxPoints) return;
                pts.Add(q);
            }

            /// <summary>The car's own blocker is a walker (person or animal on foot): it stands for people.</summary>
            public bool WalkerBound(Entity car) =>
                m_BlockerData.TryGetComponent(car, out Blocker cb) && cb.m_Blocker != Entity.Null && m_Walkers.IsWalker(cb.m_Blocker);


            public static AccessClear.Spans Metres(AccessClear.Spans s, float len)
            {
                var m = default(AccessClear.Spans);
                for (int k = 0; k < s.Count; k++) m.Add(s.Lo(k) * len, s.Hi(k) * len);
                return m;
            }

            /// <summary>
            /// The person's current lane holds their final spot: the path has no further element, or the next one is not a lane
            /// (a transit stop's waypoint or a taxi stand: stopWaiter; a building or other target). stopAt = the game's own spot on
            /// this lane (curve delta): the end of the path element of the current lane (PathfindTargetSeeker 405-410: the stop's
            /// access point); a target that differs from it off an access while it lies on one = a place B2 gave (JR-T-051).
            /// </summary>
            public bool FinalSpot(Entity person, Entity lane, out bool stopWaiter, out float stopAt)
            {
                stopWaiter = false;
                stopAt = -1f;
                if (!m_PathOwnerData.TryGetComponent(person, out PathOwner po) || !m_PathElements.TryGetBuffer(person, out DynamicBuffer<PathElement> path)) return false;
                if ((po.m_State & (PathFlags.Pending | PathFlags.Obsolete | PathFlags.Failed)) != 0) return false;
                int idx = po.m_ElementIndex;
                if (idx > 0 && idx - 1 < path.Length && path[idx - 1].m_Target == lane) stopAt = path[idx - 1].m_TargetDelta.y;
                if (idx >= path.Length) return true;
                Entity next = path[idx].m_Target;
                if (m_CurveData.HasComponent(next)) return false;
                stopWaiter = m_WaypointData.HasComponent(next) || m_TaxiStandData.HasComponent(next);
                return true;
            }

            /// <summary>Most people read on one lane for a move off an access (more: counted as place cap hits, a place may look free).</summary>
            public const int kMaxPeopleRead = 256;

            /// <summary>
            /// The bodies a moved waiter must not be put on (m along the lane): waiters standing off every access (the game's own
            /// bunching, never moved, only stepped past) and other moved waiters' places. One entry per person, at most
            /// <see cref="kMaxPeopleRead"/> (FixedList4096Bytes holds 511).
            /// </summary>
            public struct Occupancy : AccessClear.IPlaceTaken
            {
                public FixedList4096Bytes<float2> Areas;
                public float Reach;
                /// <summary>The lane had more people than read (F3: counted, a place may look free).</summary>
                public bool Overflow;

                public void Add(float centre, float radius)
                {
                    if (Areas.Length < Areas.Capacity) Areas.Add(new float2(centre, radius));
                    else Overflow = true;
                }

                public bool Taken(float place, int dir, out float past)
                {
                    past = place;
                    bool hit = false;
                    for (int k = 0; k < Areas.Length; k++) hit |= AccessClear.MeetsPast(place, Reach, Areas[k].x, Areas[k].y, dir, ref past);
                    return hit;
                }
            }

            /// <summary>A group follower (GroupMember with a leader): the game moves it with its leader.</summary>
            public bool Follower(Entity e, out Entity leader)
            {
                leader = Entity.Null;
                if (!m_GroupMemberData.TryGetComponent(e, out GroupMember gm) || gm.m_Leader == Entity.Null || gm.m_Leader == e) return false;
                leader = gm.m_Leader;
                return true;
            }

            /// <summary>Walking followers of a group leader (GroupCreature buffer, on a lane), for the room its place reserves (F1).</summary>
            public int Followers(Entity e)
            {
                if (!m_GroupCreatures.TryGetBuffer(e, out DynamicBuffer<GroupCreature> group)) return 0;
                int n = 0;
                for (int k = 0; k < group.Length && n < AccessClear.MaxGroup; k++)
                    if (m_Walkers.HasLane(group[k].m_Creature)) n++;   // JR-T-052b: a pet on a lane takes room too
                return n;
            }

            /// <summary>
            /// What a moved waiter must not be put on (JR-T-051): every other waiter on this lane (final spot here) standing off
            /// every access (the game's own bunching: stepped past, never moved), and every other waiter whose target B2 moved
            /// (their target is off every access but their game spot, the end of their path element here, is not: their place),
            /// each with room for its group (F1: followers whose leader is on the lane are covered by the leader). This person's
            /// own reach includes their group.
            /// </summary>
            public Occupancy Others(Entity person, Entity laneE, Curve curve, in AccessClear.Spans m, ObjectGeometryData geometry)
            {
                float len = curve.m_Length;
                float halfWidth = (geometry.m_Bounds.max.x - geometry.m_Bounds.min.x) * 0.5f;
                float reach = AccessClear.QueueReach(halfWidth > 0f ? halfWidth : 0.25f);
                float gap = AccessClear.PlaceGap(reach);
                var occ = new Occupancy { Reach = AccessClear.GroupReach(reach, Followers(person), gap) };
                if (m_LaneObjects.TryGetBuffer(laneE, out DynamicBuffer<LaneObject> objects))
                {
                    int read = 0;
                    for (int k = 0; k < objects.Length; k++)
                    {
                        Entity o = objects[k].m_LaneObject;
                        if (o == person || !m_Walkers.IsWalker(o)) continue;   // JR-T-052b: people and animals
                        if (read >= kMaxPeopleRead) { occ.Overflow = true; break; }
                        read++;
                        // a follower whose leader is on this lane: covered by the leader's room
                        if (Follower(o, out Entity ol) && m_Walkers.TryLane(ol, out HumanCurrentLane oll) && oll.m_Lane == laneE) continue;
                        if (!FinalSpot(o, laneE, out _, out float oStop)) continue;
                        float oReach = AccessClear.GroupReach(reach, Followers(o), gap);
                        bool oStanding = !m_MovingData.TryGetComponent(o, out Moving om) || math.lengthsq(om.m_Velocity) < AccessClear.StandingSpeed * AccessClear.StandingSpeed;
                        if (oStanding && m_TransformData.TryGetComponent(o, out Game.Objects.Transform ot))
                        {
                            MathUtils.Distance(curve.m_Bezier.xz, ot.m_Position.xz, out float tq);
                            float q = tq * len;
                            if (AccessClear.IsPlace(q, m, len, AccessClear.SpotMargin)) { occ.Add(q, oReach); continue; }
                        }
                        // a moved waiter's place: their target off every access, their game spot on one
                        if (oStop >= 0f && m_Walkers.TryLane(o, out HumanCurrentLane ol2) && ol2.m_Lane == laneE)
                        {
                            float t = ol2.m_CurvePosition.y * len;
                            if (AccessClear.IsPlace(t, m, len, AccessClear.SpotMargin) && !AccessClear.IsPlace(oStop * len, m, len, AccessClear.SpotMargin)) occ.Add(t, oReach);
                        }
                    }
                }
                if (occ.Overflow) Add(AccessClearCounts.PlaceCapHits, 1);
                return occ;
            }

            /// <summary>Sets the waiter's target to a place (m); EndReached / ActivityDone cleared so they walk there.</summary>
            public static void SetPlace(ref HumanCurrentLane lane, float place, float len)
            {
                lane.m_Flags &= ~(CreatureLaneFlags.EndReached | CreatureLaneFlags.ActivityDone);
                lane.m_CurvePosition.y = math.saturate(place / len);
            }

            /// <summary>
            /// JR-T-051 (owner ruling 23 Nov 2026): moves a waiter ONLY when their spot lies on an access (incl. the margin): their
            /// target, or, standing (the game queued them or they reached it), where they stand. Anyone else: untouched (the
            /// game's spot and bunching). The move: Core AccessClear.OffAccessPlace (nearest free place just off it, either side,
            /// same lane, nearer the person). A waiter the game still queues on the access after B2 moved them (standing on it,
            /// target already off it, a standing person ahead) leaves by the other side when that has room (the old queue flip,
            /// now only as a fallback). Returns whether the target changed; noPlace = no free place on either side.
            /// </summary>
            public bool Place(Entity person, ref HumanCurrentLane lane, Blocker blocker, Curve curve, in AccessClear.Spans m, in AccessClear.Spans game, float p, float speed,
                ObjectGeometryData geometry, out bool noPlace)
            {
                noPlace = false;
                float len = curve.m_Length;
                float y = lane.m_CurvePosition.y * len;
                // where they come to rest: queued behind a standing person, or the game says they reached their spot (within
                // radius + 1 m, HumanNavigationSystem 1031-1065): where they stand; else their target. A person held at an edge
                // (give-way, the game's clamp) is not at their spot.
                bool standing = speed < AccessClear.StandingSpeed;
                float qb = 0f;
                bool queued = standing && AheadStanding(blocker, curve, out qb);
                float spot = queued || (standing && (lane.m_Flags & CreatureLaneFlags.EndReached) != 0) ? p : y;
                if (AccessClear.NearAccess(spot, m, AccessClear.SpotMargin) < 0) return false;
                // JR-T-051c: the flip only for one queued on the car span (in the widened strip: the nearer side)
                int closed = AccessClear.ClosedSide(queued, y, p, qb, m, game, len);
                Occupancy occ = Others(person, lane.m_Lane, curve, m, geometry);
                if (!AccessClear.OffAccessPlace(spot, p, m, len, AccessClear.SpotMargin, closed, ref occ, out float place, out bool free)) return false;
                noPlace = !free;
                if (math.abs(place - y) < 0.05f) return false;
                SetPlace(ref lane, place, len);
                return true;
            }

            /// <summary>F5: a waiter kept at the near edge of [lo, hi] (m) too long: a free place on their own side (never on or across the access).</summary>
            public bool OwnSide(Entity person, ref HumanCurrentLane lane, Curve curve, in AccessClear.Spans m, ObjectGeometryData geometry, float lo, float hi, bool forward)
            {
                float len = curve.m_Length;
                Occupancy occ = Others(person, lane.m_Lane, curve, m, geometry);
                if (!AccessClear.OwnSidePlace(lo, hi, forward, m, len, AccessClear.SpotMargin, ref occ, out float place)) return false;
                SetPlace(ref lane, place, len);
                Add(AccessClearCounts.OwnSidePlaces, 1);
                return true;
            }

            /// <summary>The game's crossing clamp this update: the blocker is a standing vehicle (PeoplePass.Standing; the people pass's hold).</summary>
            public bool StandingVehicle(Blocker b)
            {
                if (b.m_Type != BlockerType.Crossing || b.m_Blocker == Entity.Null || !m_VehicleData.HasComponent(b.m_Blocker)) return false;
                return PeoplePass.Standing(m_MovingData.TryGetComponent(b.m_Blocker, out Moving mv), math.lengthsq(mv.m_Velocity));
            }

            /// <summary>The game's queue blocker this update: a standing person (Continuing) and its position along this lane (m).</summary>
            public bool AheadStanding(Blocker b, Curve curve, out float ahead)
            {
                ahead = 0f;
                if (b.m_Type != BlockerType.Continuing || b.m_Blocker == Entity.Null || !m_Walkers.IsWalker(b.m_Blocker)) return false;   // JR-T-052b
                if (m_MovingData.TryGetComponent(b.m_Blocker, out Moving mv) && math.lengthsq(mv.m_Velocity) >= AccessClear.StandingSpeed * AccessClear.StandingSpeed) return false;
                if (!m_TransformData.TryGetComponent(b.m_Blocker, out Game.Objects.Transform t)) return false;
                float d = MathUtils.Distance(curve.m_Bezier.xz, t.m_Position.xz, out float tb);
                if (d > 4f) return false;
                ahead = tb * curve.m_Length;
                return true;
            }

            /// <summary>Car-updates held by this person on the access: a car on its lanes, standing, whose blocker is the person.</summary>
            public void CountCarsHeld(Entity person, DynamicBuffer<LaneOverlap> ov, in AccessClear.Spans spans, int idx)
            {
                for (int k = 0; k < ov.Length; k++)
                    if (SpanLane(ov, k, spans, idx, out Entity lane, out _) && !SeenBefore(ov, k, lane)) CountCarsHeldOn(person, lane);
            }

            /// <summary>The same car lane already came earlier in the buffer (each lane read once).</summary>
            public static bool SeenBefore(DynamicBuffer<LaneOverlap> ov, int k, Entity lane)
            {
                for (int q = 0; q < k; q++) if (ov[q].m_Other == lane) return true;
                return false;
            }

            public void CountCarsHeldOn(Entity person, Entity carLane)
            {
                if (carLane == Entity.Null || !m_LaneObjects.TryGetBuffer(carLane, out DynamicBuffer<LaneObject> objects)) return;
                for (int k = 0; k < objects.Length && k < AccessClear.MaxCars; k++)
                {
                    Entity car = objects[k].m_LaneObject;
                    if (!m_CarData.HasComponent(car) || !m_BlockerData.TryGetComponent(car, out Blocker cb) || cb.m_Blocker != person) continue;
                    if (m_MovingData.TryGetComponent(car, out Moving cm) && math.lengthsq(cm.m_Velocity) >= UnmarkedCrossing.StandingSpeed * UnmarkedCrossing.StandingSpeed) continue;
                    Add(AccessClearCounts.CarStepsHeld, 1);
                }
            }

            /// <summary>Any car that could reach the access before the person is across + 1 s (Core AccessClear.CarBlocks).</summary>
            public bool Busy(DynamicBuffer<LaneOverlap> ov, in AccessClear.Spans spans, int idx, float clear, bool onSpanCounts)
            {
                m_CarsRead = 0;
                for (int k = 0; k < ov.Length; k++)
                {
                    if (!SpanLane(ov, k, spans, idx, out Entity lane, out float start, out float end) || SeenBefore(ov, k, lane)) continue;
                    if (LaneBusy(lane, start, end, clear, onSpanCounts)) return true;
                }
                if (m_CarsRead > AccessClear.MaxCars)
                {
                    Add(AccessClearCounts.CapHits, 1);
                    return true;
                }
                return false;
            }

            /// <summary>
            /// Cars on the access lane before its overlap with the pavement, then (a way in) road cars that turn into it. onSpanCounts
            /// (JR-T-051c, person still before the widened span): a moving car on the overlap itself counts too.
            /// </summary>
            public bool LaneBusy(Entity accessLane, float otherStart, float otherEnd, float clear, bool onSpanCounts)
            {
                if (accessLane == Entity.Null || !m_CurveData.TryGetComponent(accessLane, out Curve ac)) return false;
                float at = otherStart * ac.m_Length, atEnd = otherEnd * ac.m_Length;
                if (m_LaneObjects.TryGetBuffer(accessLane, out DynamicBuffer<LaneObject> objects))
                {
                    for (int k = 0; k < objects.Length; k++)
                    {
                        LaneObject o = objects[k];
                        if (!Candidate(o.m_LaneObject, out CarData data, out float front, out float back)) continue;
                        if (++m_CarsRead > AccessClear.MaxCars) return false;
                        float speed = Speed(o.m_LaneObject, ac, o.m_CurvePosition.x);
                        float x = o.m_CurvePosition.x * ac.m_Length;
                        if (onSpanCounts && AccessClear.CarOnSpan(x + front, x + back, at, atEnd, speed))
                        {
                            m_HitCar = o.m_LaneObject;
                            return true;
                        }
                        float gap = at - x - front;
                        if (Blocks(o.m_LaneObject, data, gap, speed, clear)) return true;
                        // JR-T-052: standing before the pavement, waiting for people on this crossing
                        if (Waits(o.m_LaneObject, accessLane, gap, speed, true)) return true;
                    }
                }
                // a way in: the access lane starts on a road lane of its owner edge (LaneSystem: start node = that lane at t2)
                if (!m_LaneData.TryGetComponent(accessLane, out Lane al) || !m_OwnerData.TryGetComponent(accessLane, out Owner owner)
                    || !m_SubLanes.TryGetBuffer(owner.m_Owner, out DynamicBuffer<Game.Net.SubLane> subs))
                    return FeederBusy(accessLane, ac, otherStart, clear, Entity.Null);
                for (int s = 0; s < subs.Length; s++)
                {
                    Entity road = subs[s].m_SubLane;
                    if (road == accessLane || !m_CarLaneData.TryGetComponent(road, out Game.Net.CarLane rc) || AccessCrossing.IsAccessLane((uint)rc.m_Flags)) continue;
                    if (!m_LaneData.TryGetComponent(road, out Lane rl) || !rl.m_MiddleNode.EqualsIgnoreCurvePos(al.m_StartNode)) continue;
                    if (!m_CurveData.TryGetComponent(road, out Curve rcv) || !m_LaneObjects.TryGetBuffer(road, out DynamicBuffer<LaneObject> roadObjects))
                        return FeederBusy(accessLane, ac, otherStart, clear, Entity.Null);
                    float t2 = al.m_StartNode.GetCurvePos();
                    for (int k = 0; k < roadObjects.Length; k++)
                    {
                        LaneObject o = roadObjects[k];
                        if (o.m_CurvePosition.x >= t2) continue;
                        if (!Candidate(o.m_LaneObject, out CarData data, out float front, out _)) continue;
                        if (++m_CarsRead > AccessClear.MaxCars) return false;
                        if (!AccessClear.RoadCarCounts(Takes(o.m_LaneObject, accessLane))) continue;
                        float speed = Speed(o.m_LaneObject, rcv, o.m_CurvePosition.x);
                        float gap = (t2 - o.m_CurvePosition.x) * rcv.m_Length + at - front;
                        if (Blocks(o.m_LaneObject, data, gap, speed, clear)) return true;
                        // JR-T-052: a car turning in that waits on the road for people on this crossing
                        if (Waits(o.m_LaneObject, accessLane, gap, speed, true)) return true;
                    }
                    return FeederBusy(accessLane, ac, otherStart, clear, road);
                }
                return FeederBusy(accessLane, ac, otherStart, clear, Entity.Null);
            }

            /// <summary>JR-T-052: the car waits at the access for people on this crossing (Core AccessClear.CarWaiting).</summary>
            public bool Waits(Entity car, Entity accessLane, float gap, float speed, bool takes)
            {
                if (!AccessClear.CarWaiting(gap, speed, takes, HeldByCrossing(car, accessLane))) return false;
                m_HitCar = car;
                m_WaitHit = true;
                return true;
            }

            /// <summary>
            /// JR-T-052: the car's blocker is a person (JR-T-052b: or an animal on foot) on this crossing: on the judged pavement lane, or on another pedestrian lane
            /// over the same access lane (its LaneOverlap buffer).
            /// </summary>
            public bool HeldByCrossing(Entity car, Entity accessLane)
            {
                if (!m_BlockerData.TryGetComponent(car, out Blocker cb) || cb.m_Blocker == Entity.Null) return false;
                // JR-T-052b: a person or an animal on foot (one walker read): a dog on the crossing holds a waiting car like a person
                bool person = m_Walkers.TryLane(cb.m_Blocker, out HumanCurrentLane hl);
                if (!person) return false;
                bool here = hl.m_Lane == m_Pavement;
                if (!here && m_LaneOverlaps.TryGetBuffer(accessLane, out DynamicBuffer<LaneOverlap> aov))
                    for (int k = 0; k < aov.Length && !here; k++) here = aov[k].m_Other == hl.m_Lane;
                return AccessClear.HeldByPersonOnCrossing(person, here);
            }

            /// <summary>Collects moving objects whose bounds meet a box (JR-T-052 feeder search), at most AccessClear.MaxFeeders.</summary>
            public struct FeederIterator : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>, IUnsafeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
            {
                public Bounds2 m_Box;
                /// <summary>Review F1: the moving tree holds people and animals too (Creatures/ReferencesSystem); only cars may use up MaxFeeders.</summary>
                [ReadOnly] public ComponentLookup<CarCurrentLane> m_Cars;
                public FixedList512Bytes<Entity> m_Found;
                /// <summary>JR-T-058: most cars collected (0 = AccessClear.MaxFeeders; the route search uses AccessCorridor.MaxRouteCars).</summary>
                public int m_Cap;

                public bool Intersect(QuadTreeBoundsXZ bounds) => MathUtils.Intersect(m_Box, bounds.m_Bounds.xz);

                public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
                {
                    if (m_Found.Length >= (m_Cap > 0 ? m_Cap : AccessClear.MaxFeeders) || !MathUtils.Intersect(m_Box, bounds.m_Bounds.xz)) return;
                    if (!m_Cars.HasComponent(item)) return;
                    m_Found.Add(item);
                }
            }

            /// <summary>
            /// JR-T-052: cars on a lane FEEDING the access lane (way out: the lot's own lane; the game lists a car only on its current
            /// lane, so a car waiting in the lot is never on the access lane's objects). One moving-object search of the overlap
            /// point +- AccessClear.FeederSearch; a car counts when its path takes this access lane (first navigation lanes), its
            /// front is within AccessClear.WaitReach before the overlap, and it waits there for people on this crossing or pulls
            /// away (Core AccessClear.FeederCarCounts). Cars on the access lane itself and on the road lane already read are skipped.
            /// </summary>
            public bool FeederBusy(Entity accessLane, Curve ac, float otherStart, float clear, Entity roadRead)
            {
                Add(AccessClearCounts.FeederSearches, 1);
                float3 point = MathUtils.Position(ac.m_Bezier, otherStart);
                var it = new FeederIterator { m_Box = new Bounds2(point.xz - AccessClear.FeederSearch, point.xz + AccessClear.FeederSearch), m_Cars = m_CarLaneObjData };
                m_MovingTree.Iterate(ref it);
                for (int k = 0; k < it.m_Found.Length; k++)
                {
                    Entity car = it.m_Found[k];
                    if (!m_CarLaneObjData.TryGetComponent(car, out CarCurrentLane cl)) continue;
                    if (cl.m_Lane == accessLane || (roadRead != Entity.Null && cl.m_Lane == roadRead)) continue;
                    if (!Candidate(car, out CarData data, out float front, out _)) continue;
                    if (!Takes(car, accessLane)) continue;
                    if (!m_TransformData.TryGetComponent(car, out Game.Objects.Transform t)) continue;
                    // JR-T-061: another level (a car-park deck above / below the crossing; Core PavementRoute.HeightBand)
                    if (!PavementRoute.SameLevel(t.m_Position.y, point.y)) { Add(AccessClearCounts.HeightSkips, 1); continue; }
                    if (++m_CarsRead > AccessClear.MaxCars) return false;
                    float3 fwd = math.forward(t.m_Rotation);
                    float3 f = t.m_Position + fwd * front;
                    float2 d = point.xz - f.xz;
                    float gap = math.length(d) * (math.dot(d, fwd.xz) >= 0f ? 1f : -1f);
                    float speed = m_MovingData.TryGetComponent(car, out Moving mv) ? math.dot(mv.m_Velocity.xz, math.normalizesafe(fwd.xz)) : 0f;
                    float braking = VehicleUtils.GetBrakingDistance(data, math.max(0f, speed), 4f / 15f);
                    if (!AccessClear.FeederCarCounts(gap, speed, braking, clear, true, HeldByCrossing(car, accessLane), out bool waiting)) continue;
                    m_HitCar = car;
                    m_WaitHit = waiting;
                    return true;
                }
                return false;
            }

            public bool Takes(Entity car, Entity accessLane)
            {
                if (!m_NavigationLanes.TryGetBuffer(car, out DynamicBuffer<CarNavigationLane> nav)) return false;
                int n = math.min(nav.Length, AccessClear.MaxNavLanes);
                for (int k = 0; k < n; k++) if (nav[k].m_Lane == accessLane) return true;
                return false;
            }

            /// <summary>A car (its controller; trailers skipped) with its prefab data and front offset (as G11).</summary>
            public bool Candidate(Entity e, out CarData data, out float front, out float back)
            {
                data = default;
                front = back = 0f;
                if (m_ControllerData.TryGetComponent(e, out Controller c) && c.m_Controller != Entity.Null && c.m_Controller != e) return false;
                if (!m_CarData.HasComponent(e)) return false;
                if (!m_PrefabRefData.TryGetComponent(e, out PrefabRef pr) || !m_PrefabCarData.TryGetComponent(pr.m_Prefab, out data)) return false;
                if (m_GeometryData.TryGetComponent(pr.m_Prefab, out ObjectGeometryData g)) { front = g.m_Bounds.max.z; back = g.m_Bounds.min.z; }
                return true;
            }

            public float Speed(Entity car, Curve curve, float x)
            {
                if (!m_MovingData.TryGetComponent(car, out Moving m)) return 0f;
                return math.dot(m.m_Velocity, math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, x)));
            }

            public bool Blocks(Entity car, CarData data, float gap, float speed, float clear)
            {
                float braking = VehicleUtils.GetBrakingDistance(data, math.max(0f, speed), 4f / 15f);
                if (!AccessClear.CarBlocks(gap, speed, braking, clear)) return false;
                m_HitCar = car;
                return true;
            }

            /// <summary>Pull the target back to the near edge (the game's own clamp point), brake; blocker = the car or the person ahead.</summary>
            public void Hold(ref HumanCurrentLane lane, NativeArray<HumanNavigation> navs, NativeArray<Blocker> blockers, int i,
                Game.Objects.Transform transform, PrefabRef prefab, Curve curve, float limit, bool forward, HumanData hd,
                ObjectGeometryData geometry, float radius, Entity blocker, BlockerType type)
            {
                float laneOffset = 0f;
                if (m_PrefabRefData.TryGetComponent(lane.m_Lane, out PrefabRef lanePrefab) && m_NetLaneData.TryGetComponent(lanePrefab.m_Prefab, out NetLaneData netLane))
                {
                    m_NodeLaneData.TryGetComponent(lane.m_Lane, out NodeLane nodeLane);
                    laneOffset = CreatureUtils.GetLaneOffset(geometry, netLane, nodeLane, limit, lane.m_LanePosition);
                }
                float3 edge = CreatureUtils.GetLanePosition(curve.m_Bezier, limit, laneOffset);
                lane.m_CurvePosition.x = limit;
                HumanNavigation nav = navs[i];
                nav.m_TargetPosition = edge;
                nav.m_TargetDirection = default;
                float dist = math.max(0f, math.distance(transform.m_Position, edge) - radius);
                float brake = hd.m_Acceleration > 0f ? CreatureUtils.GetMaxBrakingSpeed(hd, dist, 4f / 15f) : 0f;
                nav.m_MaxSpeed = math.min(nav.m_MaxSpeed, brake);
                if (nav.m_MaxSpeed < 0.1f) nav.m_MaxSpeed = 0f;
                navs[i] = nav;
                Blocker b = blockers[i];
                b.m_Blocker = blocker;
                b.m_Type = type;
                blockers[i] = b;
            }
        }

        /// <summary>
        /// JR-T-062: one walker of the update slice, read once on the worker threads (PRE): everything COLLECT and APPLY of 1.6.9
        /// read from the walker's chunk, in the walker's slot (the query's chunk order = the order 1.6.9's serial jobs walked).
        /// </summary>
        private struct WalkerPre
        {
            public Entity Person;
            /// <summary>The walker's lane in HumanCurrentLane's shape (an animal's converted; an animal not on foot has none).</summary>
            public HumanCurrentLane Lane;
            public Game.Objects.Transform Transform;
            public PrefabRef Prefab;
            public Curve Curve;
            public int PedFlags;
            public int First, NextLanes;
            /// <summary>The walking lanes ahead on the path (at most MaxRouteLanes - 1 = 2).</summary>
            public FixedList32Bytes<Entity> Next;
            /// <summary>The walker's chunk (unfiltered index): an animal chunk's lanes and navigations were written back at its end.</summary>
            public int Chunk;
            public byte Animal;
            /// <summary>1.6.9 COLLECT judged this walker (rule on, walking lane, curve longer than 0.01 m).</summary>
            public byte Valid;
            /// <summary>1.6.9 APPLY had work for this walker (rule on and a walking lane, or a pavement lane with overlaps); else skipped.</summary>
            public byte Candidate;
        }

        /// <summary>JR-T-065a (step 6): one candidate walker's pavement access spans, read in PAVE (parallel) for APPLY (B2 ReadAccesses / its cache).</summary>
        private struct PaveRes
        {
            public Accesses Acc;
            /// <summary>1 = APPLY reads the spans (a pavement lane with overlaps and a curve longer than 0.01 m); Any = it has an access span.</summary>
            public byte Has, Any;
        }

        /// <summary>JR-T-062: one walking lane's access lanes this update (the lane cache read once; Miss = read now, written to the cache in CACHES).</summary>
        private struct LaneRes
        {
            public LaneAccs La;
            public byte Miss;
        }

        /// <summary>JR-T-062: one current walking lane's proximity result this update (1.6.9 NearLane + NearAccessLanes, once per lane).</summary>
        private struct NearRes
        {
            public NearAccesses Na;
            /// <summary>NearLane: the lane gets the proximity search.</summary>
            public byte IsNear;
            /// <summary>m_Near changed for this lane (written in CACHES).</summary>
            public byte Dirty;
        }

        /// <summary>
        /// JR-T-065a (step 1): the largest half width (geometry bounds width / 2) of any car prefab, the bound BuildCorridor's car
        /// half width never exceeds (a closing car is always a Candidate: its prefab has CarData). Serial over the few prefab chunks;
        /// a NaN stays NaN (Core CorridorReach.MaxHalf: no drop).
        /// </summary>
        [BurstCompile]
        private struct MaxHalfJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<ObjectGeometryData> m_GeometryType;
            public NativeReference<float> m_MaxHalf;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<ObjectGeometryData> g = chunk.GetNativeArray(ref m_GeometryType);
                float m = m_MaxHalf.Value;
                for (int i = 0; i < g.Length; i++)
                {
                    float h = (g[i].m_Bounds.max.x - g[i].m_Bounds.min.x) * 0.5f;
                    if (math.isnan(h) || math.isnan(m)) m = float.NaN;
                    else if (h > m) m = h;
                }
                m_MaxHalf.Value = m;
            }
        }

        /// <summary>
        /// JR-T-078 step 2 (live-access gate; JR-T-076 item 3): every car's lanes that TakesRoute / Takes can match, stamped with this
        /// update's stamp: its current lane, its first AccessClear.MaxNavLanes navigation lanes and the next PavementRoute.MaxPathElements
        /// path elements from PathOwner.m_ElementIndex (whatever the path state: a superset of TakesRoute). Parallel; a slot is only
        /// ever written with the same value this update, so concurrent writes agree.
        /// </summary>
        [BurstCompile]
        private struct CarPassJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<CarCurrentLane> m_LaneType;
            [ReadOnly] public BufferTypeHandle<CarNavigationLane> m_NavType;
            [ReadOnly] public ComponentTypeHandle<PathOwner> m_PathOwnerType;
            [ReadOnly] public BufferTypeHandle<PathElement> m_PathType;
            [NativeDisableParallelForRestriction] public NativeArray<uint> m_Taken;
            public uint m_Stamp;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (chunk.Has(ref m_LaneType))
                {
                    NativeArray<CarCurrentLane> lanes = chunk.GetNativeArray(ref m_LaneType);
                    for (int i = 0; i < lanes.Length; i++) Mark(lanes[i].m_Lane);
                }
                if (chunk.Has(ref m_NavType))
                {
                    BufferAccessor<CarNavigationLane> navs = chunk.GetBufferAccessor(ref m_NavType);
                    for (int i = 0; i < navs.Length; i++)
                    {
                        DynamicBuffer<CarNavigationLane> nav = navs[i];
                        int n = math.min(nav.Length, AccessClear.MaxNavLanes);
                        for (int k = 0; k < n; k++) Mark(nav[k].m_Lane);
                    }
                }
                if (chunk.Has(ref m_PathOwnerType) && chunk.Has(ref m_PathType))
                {
                    NativeArray<PathOwner> owners = chunk.GetNativeArray(ref m_PathOwnerType);
                    BufferAccessor<PathElement> paths = chunk.GetBufferAccessor(ref m_PathType);
                    for (int i = 0; i < paths.Length; i++)
                    {
                        DynamicBuffer<PathElement> path = paths[i];
                        int ei = owners[i].m_ElementIndex;
                        int end = math.min(path.Length, ei + PavementRoute.MaxPathElements);
                        for (int k = math.max(0, ei); k < end; k++) Mark(path[k].m_Target);
                    }
                }
            }

            private void Mark(Entity lane)
            {
                if (lane.Index >= 0 && lane.Index < m_Taken.Length) m_Taken[lane.Index] = m_Stamp;
            }
        }

        /// <summary>JR-T-065a (step 1): every car's blocker (a corridor's CarBlocker is its car's Blocker.m_Blocker; a walker in this set keeps its stop-span keys).</summary>
        [BurstCompile]
        private struct BlockedJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<Blocker> m_BlockerType;
            public NativeParallelHashSet<Entity>.ParallelWriter m_Blocked;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Blocker> b = chunk.GetNativeArray(ref m_BlockerType);
                for (int i = 0; i < b.Length; i++) if (b[i].m_Blocker != Entity.Null) m_Blocked.Add(b[i].m_Blocker);
            }
        }

        /// <summary>JR-T-059/062 phase 0: empties and sizes the update's lists and maps; drops the static caches when <see cref="CorridorPlan.Invalidate"/> says so.</summary>
        [BurstCompile]
        private struct PrepareJob : IJob
        {
            public NativeList<Entity> m_Keys;
            public NativeList<byte> m_Kinds;
            public NativeParallelHashMap<Entity, int> m_KeyIndex;
            public NativeList<Corridor> m_Built;
            public NativeList<CorridorBody> m_Bodies;
            public NativeList<MouthStatic> m_Fresh;
            public NativeList<byte> m_FreshFlag;
            /// <summary>JR-T-065a (step 1): the cars' blockers (filled by BlockedJob) and the largest car prefab half width (MaxHalfJob).</summary>
            public NativeParallelHashSet<Entity> m_Blocked;
            public NativeReference<float> m_MaxHalf;
            public int m_CarCount;
            public NativeList<PaveRes> m_PaveRes;
            public NativeParallelHashMap<Entity, byte> m_PaveClaim;
            public NativeParallelHashMap<Entity, PaveAccs> m_PaveNew;
            public NativeList<WalkerPre> m_Pre;
            public NativeList<HumanNavigation> m_Navs;
            public NativeList<Blocker> m_Blockers;
            public NativeList<WalkerPlan> m_Plans;
            public NativeList<byte> m_HasPlan;
            public NativeList<Judgement> m_Judged;
            public NativeParallelHashMap<Entity, byte> m_LaneClaim;
            public NativeParallelHashMap<Entity, LaneRes> m_LaneRes;
            public NativeParallelHashMap<Entity, byte> m_NearClaim;
            public NativeParallelHashMap<Entity, NearRes> m_NearRes;
            public NativeParallelHashMap<Entity, MouthStatic> m_Static;
            public NativeParallelHashMap<Entity, LaneAccs> m_LaneAccs;
            public NativeParallelHashMap<Entity, PaveAccs> m_PaveAccs;
            [NativeDisableContainerSafetyRestriction] public NativeArray<long> m_Counts;
            public bool m_Drop;
            /// <summary>Count the drop (the caches are kept across updates: the watcher runs).</summary>
            public bool m_CountDrop;
            /// <summary>The walkers in the update slice (main thread, CalculateEntityCount with the slice filter).</summary>
            public int m_Count;

            public void Execute()
            {
                m_Keys.Clear();
                m_Kinds.Clear();
                m_KeyIndex.Clear();
                m_Built.Clear();
                m_Bodies.Clear();
                m_Fresh.Clear();
                m_FreshFlag.Clear();
                if (!m_Blocked.IsEmpty) m_Blocked.Clear();   // JR-T-078 step 1: no memset over an unused map
                if (m_Blocked.Capacity < m_CarCount + 16) m_Blocked.Capacity = m_CarCount + 16;
                m_MaxHalf.Value = 0f;
                int n = m_Count;
                m_Pre.ResizeUninitialized(n);
                m_Navs.ResizeUninitialized(n);
                m_Blockers.ResizeUninitialized(n);
                m_Plans.ResizeUninitialized(n);
                m_HasPlan.ResizeUninitialized(n);
                m_Judged.ResizeUninitialized(n);
                m_PaveRes.ResizeUninitialized(n);   // JR-T-065a: every slot written in PAVE
                Reset(ref m_PaveClaim, n + 16);
                Reset(ref m_PaveNew, n + 16);
                // the parallel writers cannot grow: room for every lane a walker can meet (current + 2 ahead)
                int lanes = n * AccessCorridor.MaxRouteLanes + 16;
                Reset(ref m_LaneClaim, lanes);
                Reset(ref m_LaneRes, lanes);
                Reset(ref m_NearClaim, n + 16);
                Reset(ref m_NearRes, n + 16);
                if (!m_Drop) return;
                bool any = !m_Static.IsEmpty || !m_LaneAccs.IsEmpty || !m_PaveAccs.IsEmpty;
                m_Static.Clear();
                m_LaneAccs.Clear();
                m_PaveAccs.Clear();
                if (any && m_CountDrop) Body.AddTo(m_Counts, AccessClearCounts.StaticInvalidations, 1);
            }

            private static void Reset<T>(ref NativeParallelHashMap<Entity, T> map, int capacity) where T : unmanaged
            {
                // JR-T-078 step 1: Clear is a memset over the whole capacity; an empty map (off, an empty slice, no lanes met) skips it
                if (!map.IsEmpty) map.Clear();
                if (map.Capacity < capacity) map.Capacity = capacity;
            }
        }

        /// <summary>
        /// JR-T-062 phase 1, PRE (worker threads, read-only chunk handles): every walker of the slice into its slot, with 1.6.9's
        /// walker filter (COLLECT's and APPLY's) and COLLECT's path read. A walker without work is marked and never read again.
        /// </summary>
        [BurstCompile]
        private struct PreJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<HumanCurrentLane> m_CurrentLaneType;
            [ReadOnly] public ComponentTypeHandle<AnimalCurrentLane> m_AnimalLaneType;
            [ReadOnly] public ComponentTypeHandle<HumanNavigation> m_NavigationType;
            [ReadOnly] public ComponentTypeHandle<AnimalNavigation> m_AnimalNavigationType;
            [ReadOnly] public ComponentTypeHandle<Blocker> m_BlockerType;
            [ReadOnly] public ComponentTypeHandle<Game.Objects.Transform> m_TransformType;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabRefType;
            [ReadOnly] public NativeArray<int> m_BaseIndex;
            public Body m_B;
            [NativeDisableParallelForRestriction] public NativeArray<WalkerPre> m_Pre;
            [NativeDisableParallelForRestriction] public NativeArray<HumanNavigation> m_Navs;
            [NativeDisableParallelForRestriction] public NativeArray<Blocker> m_Blockers;
            public bool m_RuleOn;
            /// <summary>JR-T-061 readout: the tracked walker (Null = nobody) and its record (a fresh one when the walker is in this slice).</summary>
            public Entity m_WhyWalker;
            [NativeDisableParallelForRestriction] public NativeArray<WhyRec> m_WhyRec;
            public uint m_Frame;
            /// <summary>JR-T-078 step 1: phase 2 (LANES) fused in: run for each judged walker right after its read.</summary>
            public LaneWork m_LaneWork;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<HumanCurrentLane> lanes = Walkers.Lanes(chunk, ref m_CurrentLaneType, ref m_AnimalLaneType, out NativeArray<AnimalCurrentLane> animalLanes);
                NativeArray<HumanNavigation> navs = Walkers.Navigations(chunk, ref m_NavigationType, ref m_AnimalNavigationType, out NativeArray<AnimalNavigation> animalNavs);
                NativeArray<Blocker> blockers = chunk.GetNativeArray(ref m_BlockerType);
                NativeArray<Game.Objects.Transform> transforms = chunk.GetNativeArray(ref m_TransformType);
                NativeArray<PrefabRef> prefabs = chunk.GetNativeArray(ref m_PrefabRefType);
                int b = m_BaseIndex[unfilteredChunkIndex];
                byte animal = (byte)(animalLanes.IsCreated ? 1 : 0);
                for (int i = 0; i < entities.Length; i++)
                {
                    int slot = b + i;
                    if (m_WhyWalker != Entity.Null && entities[i] == m_WhyWalker) WhyStart(lanes[i], transforms[i]);
                    m_Navs[slot] = navs[i];
                    m_Blockers[slot] = blockers[i];
                    var w = new WalkerPre { Person = entities[i], Lane = lanes[i], Transform = transforms[i], Prefab = prefabs[i], Chunk = unfilteredChunkIndex, Animal = animal };
                    Read(ref w);
                    if (w.Valid != 0) m_LaneWork.Run(ref m_B, in w);   // JR-T-078 step 1: LANES fused (Valid needs the rule on)
                    m_Pre[slot] = w;
                }
                if (animalLanes.IsCreated) lanes.Dispose();   // an animal chunk's Temp copies
                if (animalNavs.IsCreated) navs.Dispose();
            }

            /// <summary>1.6.9's walker filter (ClearJob.Run / CollectJob.Execute) and the first lines of CollectJob.Collect.</summary>
            private void Read(ref WalkerPre w)
            {
                HumanCurrentLane lane = w.Lane;
                if (lane.m_Lane == Entity.Null) return;
                if ((lane.m_Flags & (CreatureLaneFlags.WaitSignal | CreatureLaneFlags.Connection | CreatureLaneFlags.TransformTarget
                    | CreatureLaneFlags.Area)) != 0) return;
                if (!m_B.m_PedestrianLaneData.TryGetComponent(lane.m_Lane, out Game.Net.PedestrianLane ped)) return;
                w.PedFlags = (int)ped.m_Flags;
                bool walking = AccessCorridor.WalkingLane(w.PedFlags);
                bool pave = AccessClear.PavementLane(w.PedFlags) && m_B.m_LaneOverlaps.TryGetBuffer(lane.m_Lane, out DynamicBuffer<LaneOverlap> ov) && ov.Length > 0;
                w.Candidate = (byte)((m_RuleOn && walking) || pave ? 1 : 0);
                if (!m_RuleOn || !walking) return;
                if (!m_B.m_CurveData.TryGetComponent(lane.m_Lane, out Curve c) || !(c.m_Length > 0.01f)) return;
                w.Valid = 1;
                w.Curve = c;
                bool ended = (lane.m_Flags & CreatureLaneFlags.EndReached) != 0;
                if (ended || !m_B.m_PathOwnerData.TryGetComponent(w.Person, out PathOwner po)
                    || (po.m_State & (PathFlags.Pending | PathFlags.Obsolete | PathFlags.Failed)) != 0
                    || !m_B.m_PathElements.TryGetBuffer(w.Person, out DynamicBuffer<PathElement> path)) return;
                // the current lane is the element before m_ElementIndex (as FinalSpot); the next ones follow
                w.First = po.m_ElementIndex;
                for (int n = 0; n < AccessCorridor.MaxRouteLanes - 1; n++)
                {
                    int idx = w.First + n;
                    if (idx < 0 || idx >= path.Length) break;
                    Entity next = path[idx].m_Target;
                    if (!m_B.m_PedestrianLaneData.TryGetComponent(next, out Game.Net.PedestrianLane np) || !AccessCorridor.WalkingLane((int)np.m_Flags)) break;
                    if (!m_B.m_CurveData.HasComponent(next)) break;
                    w.Next.Add(next);
                    w.NextLanes++;
                }
            }

            /// <summary>JR-T-061 readout: the tracked walker is in this update's slice: a fresh record (KEYS clears the last one's keys and car rows).</summary>
            private void WhyStart(in HumanCurrentLane lane, in Game.Objects.Transform t)
            {
                var rec = default(WhyRec);
                rec.Frame = m_Frame == 0 ? 1u : m_Frame;
                rec.Walker = m_WhyWalker;
                rec.Lane = lane.m_Lane;
                rec.Position = t.m_Position;
                m_WhyRec[0] = rec;
            }
        }

        /// <summary>
        /// JR-T-062 phase 2, LANES (worker threads): each walking lane met by a judged walker, ONCE per update (claimed): its access
        /// lanes through the JR-T-059 lane cache and, for a current lane, its proximity result (1.6.9 NearLane, PedStreetWalk and
        /// NearAccessLanes on m_Near). 1.6.9 ran these per walker in walker order; the first walker on a lane read / searched and
        /// wrote the caches, every later walker on the lane that update read that same result: computed once here, same value.
        /// The caches are only read here; CACHES writes the results after.
        /// </summary>
        /// <remarks>
        /// JR-T-078 step 1: no longer its own job: PRE runs it for each judged walker right after reading it (a lane is claimed, so
        /// the first walker on it computes the result whatever the thread order; the result depends only on the lane and the cars).
        /// </remarks>
        private struct LaneWork
        {
            [ReadOnly] public NativeParallelHashMap<Entity, NearAccesses> m_Near;
            [ReadOnly] public NativeParallelHashMap<Entity, LaneAccs> m_LaneAccs;
            public NativeParallelHashMap<Entity, byte>.ParallelWriter m_LaneClaim;
            public NativeParallelHashMap<Entity, LaneRes>.ParallelWriter m_LaneRes;
            public NativeParallelHashMap<Entity, byte>.ParallelWriter m_NearClaim;
            public NativeParallelHashMap<Entity, NearRes>.ParallelWriter m_NearRes;
            public uint m_Frame;
            public bool m_UseStatic;

            /// <summary>The walker's lanes (w.Valid != 0: a judged walker; the caller checks).</summary>
            public void Run(ref Body m_B, in WalkerPre w)
            {
                if (m_UseStatic)
                {
                    Lane(ref m_B, w.Lane.m_Lane);
                    for (int n = 0; n < w.NextLanes; n++) Lane(ref m_B, w.Next[n]);
                }
                if (m_NearClaim.TryAdd(w.Lane.m_Lane, 1)) Near(ref m_B, w.Lane.m_Lane, w.Curve, w.PedFlags);
            }

            /// <summary>1.6.9 LaneAccesses' cache read (the first call of the update on this lane): hit, or read now (a miss).</summary>
            private void Lane(ref Body m_B, Entity walkLane)
            {
                if (!m_LaneClaim.TryAdd(walkLane, 1)) return;
                int ovLen = m_B.m_LaneOverlaps.TryGetBuffer(walkLane, out DynamicBuffer<LaneOverlap> ov) ? ov.Length : -1;
                var r = default(LaneRes);
                if (m_LaneAccs.TryGetValue(walkLane, out LaneAccs la) && la.Overlaps == ovLen) r.La = la;
                else
                {
                    // 1.6.9 counted this call a miss (every later call a hit; ASSEMBLE counts each call a hit)
                    m_B.Add(AccessClearCounts.LaneCacheMisses, 1);
                    m_B.Add(AccessClearCounts.LaneCacheHits, -1);
                    r.La = m_B.LaneAccessList(walkLane);
                    r.Miss = 1;
                }
                m_LaneRes.TryAdd(walkLane, r);
            }

            /// <summary>1.6.9 NearLane + PedStreetWalk + NearAccessLanes for the first walker on the lane (the m_Near writes kept local).</summary>
            private void Near(ref Body m_B, Entity walkLane, Curve c, int pedFlags)
            {
                var r = default(NearRes);
                bool known = m_Near.TryGetValue(walkLane, out NearAccesses na);
                if (!known) na = default;
                bool near = false, pedStreet = false;
                if ((pedFlags & AccessCorridor.PedestrianSideConnection) != 0) near = true;
                else
                {
                    Entity o = walkLane;
                    for (int n = 0; n < 2; n++)
                    {
                        if (!m_B.m_OwnerData.TryGetComponent(o, out Owner ow)) break;
                        o = ow.m_Owner;
                        if (m_B.m_BuildingData.HasComponent(o)) { near = true; break; }
                    }
                    if (!near)
                    {
                        // PedStreetWalk (static, cached per lane until the sweep)
                        if (known && na.PedStreet != 0) pedStreet = na.PedStreet == 2;
                        else
                        {
                            pedStreet = m_B.m_OwnerData.TryGetComponent(walkLane, out Owner ow) && AccessCorridor.PedStreetLane(m_B.PedStreetOwner(ow.m_Owner), pedFlags);
                            na.PedStreet = (byte)(pedStreet ? 2 : 1);
                            known = true;
                            r.Dirty = 1;
                        }
                        near = pedStreet;
                    }
                }
                if (near)
                {
                    r.IsNear = 1;
                    Bounds3 b = MathUtils.Bounds(c.m_Bezier);
                    if (na.Gate == 0)
                    {
                        na.Gate = (byte)(m_B.AccessNear(walkLane, pedFlags, pedStreet, new Bounds2(b.min.xz - AccessCorridor.RouteSearch, b.max.xz + AccessCorridor.RouteSearch)) ? 2 : 1);
                        r.Dirty = 1;
                    }
                    if (na.Gate != 1 && !(na.Searched != 0 && unchecked(m_Frame - na.Frame) < AccessCorridor.NearCacheFrames))
                    {
                        na.Accs.Clear();
                        na.Cars.Clear();
                        na.Searched = 1;
                        na.Frame = m_Frame;
                        m_B.Add(AccessClearCounts.CorridorNearSearches, 1);
                        var it = new Body.FeederIterator { m_Box = new Bounds2(b.min.xz - AccessCorridor.RouteSearch, b.max.xz + AccessCorridor.RouteSearch), m_Cars = m_B.m_CarLaneObjData, m_Cap = AccessCorridor.MaxRouteCars };
                        m_B.m_MovingTree.Iterate(ref it);
                        if (it.m_Found.Length >= AccessCorridor.MaxRouteCars) { m_B.Add(AccessClearCounts.CorridorCapHits, 1); m_B.Add(AccessClearCounts.RouteCapHits, 1); }
                        bool full = false;
                        for (int k = 0; k < it.m_Found.Length; k++)
                        {
                            Entity car = it.m_Found[k];
                            if (!m_B.m_CarLaneObjData.TryGetComponent(car, out CarCurrentLane cl)) continue;
                            full |= !m_B.AddAccessLane(cl.m_Lane, ref na.Accs);
                            if (m_B.m_NavigationLanes.TryGetBuffer(car, out DynamicBuffer<CarNavigationLane> nav))
                            {
                                int n = math.min(nav.Length, AccessClear.MaxNavLanes);
                                for (int q = 0; q < n; q++) full |= !m_B.AddAccessLane(nav[q].m_Lane, ref na.Accs);
                            }
                            if (!m_B.Candidate(car, out _, out _, out _) || !m_B.RouteCar(car, cl)) continue;
                            m_B.Add(AccessClearCounts.RouteCars, 1);
                            if (na.Cars.Length >= na.Cars.Capacity) { full = true; continue; }
                            if (!na.Cars.Contains(car)) na.Cars.Add(car);
                        }
                        if (full) m_B.Add(AccessClearCounts.RouteCapHits, 1);
                        r.Dirty = 1;
                    }
                }
                r.Na = na;
                m_NearRes.TryAdd(walkLane, r);
            }
        }

        /// <summary>
        /// JR-T-062 phase 3, ASSEMBLE (worker threads): each judged walker's corridor keys from its lanes' results, in 1.6.9
        /// COLLECT's order (access lanes on the current lane, on the lanes ahead, then the near accesses and route cars), with its
        /// per-walker counters. No plan = no keys (as 1.6.9).
        /// </summary>
        [BurstCompile]
        private struct AssembleJob : IJobParallelForDefer
        {
            public Body m_B;
            [ReadOnly] public NativeArray<WalkerPre> m_Pre;
            [ReadOnly] public NativeParallelHashMap<Entity, LaneRes> m_LaneRes;
            [ReadOnly] public NativeParallelHashMap<Entity, NearRes> m_NearRes;
            public NativeArray<WalkerPlan> m_Plans;
            public NativeArray<byte> m_HasPlan;
            public bool m_UseStatic;
            /// <summary>JR-T-065a (step 1): the reach prefilter's inputs: the cars' blockers, the largest car prefab half width, the tracked walker (keeps every key).</summary>
            [ReadOnly] public NativeParallelHashSet<Entity> m_Blocked;
            [ReadOnly] public NativeReference<float> m_MaxHalf;
            public Entity m_WhyWalker;

            public void Execute(int slot)
            {
                m_HasPlan[slot] = 0;
                ref WalkerPre w = ref Body.At(m_Pre, slot);   // JR-T-065a: by reference (no copy)
                if (w.Valid == 0) return;
                // JR-T-058b (review F4): overlap accesses (15) + near accesses (15) + route cars (24 per search) fit (63)
                var accs = default(FixedList512Bytes<Entity>);
                LaneAccesses(w.Lane.m_Lane, ref accs);
                for (int n = 0; n < w.NextLanes; n++) LaneAccesses(w.Next[n], ref accs);
                bool hadAccs = accs.Length > 0;
                // JR-T-065b step 5: the overlap accesses are access lanes by construction (IsAccess: a SideConnection car lane)
                int laneAccs = accs.Length;
                if (m_NearRes.TryGetValue(w.Lane.m_Lane, out NearRes nr) && nr.IsNear != 0)
                {
                    if (nr.Na.Gate == 1) m_B.Add(AccessClearCounts.CorridorNearSkipped, 1);
                    else Body.CopyNear(in nr.Na, ref accs);
                    if (!hadAccs && accs.Length > 0) m_B.Add(AccessClearCounts.CorridorNearFound, 1);
                }
                if (accs.Length == 0) return;
                // JR-T-065a: the plan written in place (no temporary); the mouth bits (step 6: KEYS reads no lookup); the counters
                ref WalkerPlan p = ref Body.At(m_Plans, slot);
                p.Person = w.Person; p.Lane = w.Lane; p.Transform = w.Transform; p.Curve = w.Curve; p.First = w.First; p.NextLanes = w.NextLanes;
                p.Accs = accs;
                ulong mouth = 0;
                for (int k = 0; k < accs.Length; k++) if (k < laneAccs || m_B.m_CarLaneData.HasComponent(accs[k])) mouth |= 1ul << k;
                p.Mouth = mouth;
                m_B.Add(AccessClearCounts.PlannedWalkers, 1);
                m_B.Add(AccessClearCounts.PlannedKeys, accs.Length);
                if (mouth != 0 && w.Person != m_WhyWalker) Prefilter(ref p);
                if (p.Accs.Length == 0) return;   // every key left out: as a plan whose corridors all stay open (no judgement)
                m_HasPlan[slot] = 1;
            }

            /// <summary>
            /// JR-T-065a (step 1): the REACH PREFILTER (Core CorridorReach; the argument is there): a mouth key whose corridor cannot
            /// decide this walker's judgement is left out, the other keys keep their order. Open for sure (no curve), or every route
            /// sample (Body.RouteOf = Judge's samples) beyond Reach + the largest half width + slack of the access curve's box with no
            /// stop span on the walker's lane able to decide (Body.WayClearOf). Route keys are never left out (the route cap order).
            /// </summary>
            private void Prefilter(ref WalkerPlan p)
            {
                LaneRes lr = default;
                bool hasLa = m_UseStatic && m_LaneRes.TryGetValue(p.Lane.m_Lane, out lr);
                bool way = m_B.WayClearOf(p.Lane.m_Lane, p.Lane.m_CurvePosition.x, p.Lane.m_CurvePosition.y, p.Curve.m_Length, m_Blocked.Contains(p.Person), in lr.La, hasLa);
                float radius = CorridorReach.Radius(m_MaxHalf.Value);
                bool routeRead = false;
                RoutePts r = default;
                var kept = default(FixedList512Bytes<Entity>);
                ulong keptMouth = 0;
                int dropped = 0;
                for (int k = 0; k < p.Accs.Length; k++)
                {
                    Entity a = p.Accs[k];
                    bool isMouth = ((p.Mouth >> k) & 1ul) != 0;
                    if (isMouth)
                    {
                        bool hasCurve = m_B.m_CurveData.TryGetComponent(a, out Curve ac);
                        bool open = !hasCurve || !(ac.m_Length > 0.01f);   // BuildCorridor: MouthStatic.Valid 0 = open
                        bool beyond = false;
                        if (!open && way)
                        {
                            if (!routeRead) { m_B.RouteOf(ref p, out r, out _, out _); routeRead = true; }
                            beyond = Body.Beyond(in ac, ref r, radius);
                        }
                        if (CorridorReach.Drop(true, false, open, way, beyond)) { dropped++; continue; }
                        keptMouth |= 1ul << kept.Length;
                    }
                    kept.Add(a);
                }
                if (dropped == 0) return;
                p.Accs = kept;
                p.Mouth = keptMouth;
                m_B.Add(AccessClearCounts.PrefilterDropped, dropped);
            }

            /// <summary>1.6.9 LaneAccesses: the lane's cached list replayed (more than 15, or no cache: read directly).</summary>
            private void LaneAccesses(Entity walkLane, ref FixedList512Bytes<Entity> accs)
            {
                if (!m_UseStatic) { m_B.AddAccesses(walkLane, ref accs); return; }
                m_LaneRes.TryGetValue(walkLane, out LaneRes r);
                m_B.Add(AccessClearCounts.LaneCacheHits, 1);
                LaneAccs la = r.La;
                if (la.Overflow != 0) { m_B.AddAccesses(walkLane, ref accs); return; }
                for (int k = 0; k < la.Accs.Length; k++)
                {
                    Entity a = la.Accs[k];
                    if (accs.Contains(a)) continue;
                    if (accs.Length >= accs.Capacity) return;
                    accs.Add(a);
                }
            }
        }

        /// <summary>JR-T-062: the lane results into the lane cache and m_Near (serial, once per lane met; nothing later this update reads them).</summary>
        [BurstCompile]
        private struct CacheJob : IJob
        {
            [ReadOnly] public NativeParallelHashMap<Entity, LaneRes> m_LaneRes;
            [ReadOnly] public NativeParallelHashMap<Entity, NearRes> m_NearRes;
            public NativeParallelHashMap<Entity, LaneAccs> m_LaneAccs;
            public NativeParallelHashMap<Entity, NearAccesses> m_Near;

            public void Execute()
            {
                if (!m_LaneRes.IsEmpty)
                {
                    NativeKeyValueArrays<Entity, LaneRes> lr = m_LaneRes.GetKeyValueArrays(Allocator.Temp);
                    for (int i = 0; i < lr.Length; i++) if (lr.Values[i].Miss != 0) m_LaneAccs[lr.Keys[i]] = lr.Values[i].La;
                    lr.Dispose();
                }
                if (!m_NearRes.IsEmpty)
                {
                    NativeKeyValueArrays<Entity, NearRes> nr = m_NearRes.GetKeyValueArrays(Allocator.Temp);
                    for (int i = 0; i < nr.Length; i++) if (nr.Values[i].Dirty != 0) m_Near[nr.Keys[i]] = nr.Values[i].Na;
                    nr.Dispose();
                }
            }
        }

        /// <summary>
        /// JR-T-062 phase 4, KEYS (serial, slot order = 1.6.9 COLLECT's walker order; only planned walkers): every key once,
        /// classified on its first encounter (Core CorridorPlan.Classify: the route build cap as 1.6.8). The mouth static moved to BUILD.
        /// </summary>
        [BurstCompile]
        private struct KeyJob : IJob
        {
            public Body m_B;
            [ReadOnly] public NativeList<WalkerPlan> m_Plans;
            [ReadOnly] public NativeList<byte> m_HasPlan;
            /// <summary>JR-T-078 step 1: the chain is skipped (rule off or an empty slice): ASSEMBLE did not run, HasPlan is not written
            /// this update (no walker has a plan); only the why readout's clear runs.</summary>
            public bool m_NoPlans;
            public NativeList<Entity> m_Keys;
            public NativeList<byte> m_Kinds;
            public NativeParallelHashMap<Entity, int> m_KeyIndex;
            public NativeList<Corridor> m_Built;
            public NativeList<CorridorBody> m_Bodies;
            public NativeList<MouthStatic> m_Fresh;
            public NativeList<byte> m_FreshFlag;
            /// <summary>JR-T-061 readout: the tracked walker (Null = nobody), its record (PRE wrote a fresh one when the walker is in
            /// this slice: Frame = this update's tag), the keys that get car rows in BUILD (this update only) and the car rows.</summary>
            public Entity m_WhyWalker;
            public NativeArray<WhyRec> m_WhyRec;
            public NativeParallelHashSet<Entity> m_WhyKeys;
            public NativeParallelMultiHashMap<Entity, WhyCar> m_WhyCars;
            public uint m_Frame;

            public void Execute()
            {
                int routeBuilds = 0;
                bool track = false;
                if (m_WhyWalker != Entity.Null)
                {
                    m_WhyKeys.Clear();   // car rows are written only in the walker's own update; the last ones stay readable
                    track = m_WhyRec[0].Walker == m_WhyWalker && m_WhyRec[0].Frame == (m_Frame == 0 ? 1u : m_Frame);
                    if (track) m_WhyCars.Clear();
                }
                NativeArray<WalkerPlan> plans = m_Plans.AsArray();
                int planned = m_NoPlans ? 0 : m_HasPlan.Length;
                for (int slot = 0; slot < planned; slot++)
                {
                    if (m_HasPlan[slot] == 0) continue;
                    // 1.6.8 built every key of the walker (the anyClosed loop) before judging: same keys, same first-encounter order
                    // JR-T-065a: the plan by reference (1.8.0 copied its 512-byte key list per walker)
                    ref WalkerPlan p = ref Body.At(plans, slot);
                    if (track && p.Person == m_WhyWalker)
                    {
                        // JR-T-061 readout: this walker's keys get car rows in BUILD (room for every car a key may check)
                        for (int k = 0; k < p.Accs.Length; k++) m_WhyKeys.Add(p.Accs[k]);
                        int rows = p.Accs.Length * PavementRoute.MaxWhyRowsPerKey + 16;   // JR-T-061f (F4): WhyRow keeps at most this many per key
                        if (m_WhyCars.Capacity < rows) m_WhyCars.Capacity = rows;
                        WhyRec rec = m_WhyRec[0];
                        rec.Judged = 1;
                        m_WhyRec[0] = rec;
                    }
                    // JR-T-065a (step 6): per key only the first-encounter test (one hash probe), the classification (the route cap
                    // order) and the two list adds; the access-lane read came from ASSEMBLE (Mouth bits), the counters moved to BUILD
                    // (sums), the per-key zeroing of the corridor / static lists is gone (sized once below, every slot written in BUILD)
                    for (int k = 0; k < p.Accs.Length; k++)
                    {
                        Entity key = p.Accs[k];
                        if (!m_KeyIndex.TryAdd(key, m_Keys.Length)) continue;
                        byte kind = CorridorPlan.Classify(((p.Mouth >> k) & 1ul) != 0, ref routeBuilds);
                        m_Keys.Add(key);
                        m_Kinds.Add(kind);
                    }
                }
                int n = m_Keys.Length;
                m_Built.ResizeUninitialized(n);
                m_Bodies.ResizeUninitialized(n);
                m_Fresh.ResizeUninitialized(n);
                m_FreshFlag.ResizeUninitialized(n);
            }
        }

        /// <summary>
        /// JR-T-059/062 phase 5, BUILD (worker threads, one key a work item): every key's corridor once (a corridor reads the net
        /// and the cars, never a walker this system writes); a mouth's static part from the cache (1.6.9 EnsureStatic, once per key)
        /// or read now (written to the cache in STATICS).
        /// </summary>
        [BurstCompile]
        private struct BuildJob : IJobParallelForDefer
        {
            public Body m_B;
            [ReadOnly] public NativeArray<Entity> m_Keys;
            [ReadOnly] public NativeArray<byte> m_Kinds;
            [ReadOnly] public NativeParallelHashMap<Entity, MouthStatic> m_Static;
            public NativeArray<MouthStatic> m_Fresh;
            public NativeArray<byte> m_FreshFlag;
            public NativeArray<Corridor> m_Built;
            public NativeArray<CorridorBody> m_Bodies;
            public uint m_Frame;
            public bool m_UseStatic;
            /// <summary>JR-T-065b (step 3): reuse is allowed this update (CorridorPlan.ReuseAllowed); the last update's key index, headers and payloads.</summary>
            public bool m_Reuse;
            [ReadOnly] public NativeParallelHashMap<Entity, int> m_PrevKeyIndex;
            [ReadOnly] public NativeArray<Corridor> m_PrevBuilt;
            [ReadOnly] public NativeArray<CorridorBody> m_PrevBodies;
            /// <summary>JR-T-061 readout: a walker is tracked; its keys (written in KEYS) get car rows.</summary>
            public bool m_Track;
            [ReadOnly] public NativeParallelHashSet<Entity> m_WhyKeys;
            public NativeParallelMultiHashMap<Entity, WhyCar>.ParallelWriter m_WhyCars;
            /// <summary>JR-T-078 step 2: the live-access gate's mode this update (off when the car pass did not run) and the car pass's map and stamp.</summary>
            public byte m_GateMode;
            [ReadOnly] public NativeArray<uint> m_Taken;
            public uint m_TakenStamp;

            public void Execute(int i)
            {
                Entity key = m_Keys[i];
                byte kind = m_Kinds[i];
                // JR-T-065a (step 2): the header and payload written in place (1.8.0 built a 1.4 KB corridor and copied it in);
                // every slot's header and fresh flag is written here (KEYS sized the lists uninitialised), the payload only when sampled
                ref Corridor cor = ref Body.At(m_Built, i);
                ref CorridorBody body = ref Body.At(m_Bodies, i);
                m_FreshFlag[i] = 0;
                if (kind == CorridorPlan.Mouth)
                {
                    bool hasCurve = m_B.m_CurveData.TryGetComponent(key, out Curve ac);
                    MouthStatic s = default;
                    bool hit = m_UseStatic && m_Static.TryGetValue(key, out s)
                        && CorridorPlan.StaticFresh(s.HasCurve != 0, hasCurve, hasCurve && Body.SameCurve(s.Curve, ac));
                    if (hit) m_B.Add(AccessClearCounts.StaticHits, 1);
                    else
                    {
                        m_B.Add(AccessClearCounts.StaticMisses, 1);
                        s = m_B.MouthStaticOf(key, hasCurve, ac);
                        m_Fresh[i] = s;
                        m_FreshFlag[i] = 1;
                    }
                    // JR-T-065b (step 3): the last update's corridor of this key, reused when it was built 1 frame ago (age below
                    // AccessCorridor.ReuseFrames; 1 = never), the net unchanged since (reuse allowed, the cached static still fresh)
                    // and its closing car still there; it keeps its build frame (the readout states it)
                    if (hit && m_Reuse && Reused(key, ref cor, ref body)) return;
                    // JR-T-065a (step 6): KEYS' per-key counters, here (sums: order-free); JR-T-065b: built = really built
                    m_B.Add(AccessClearCounts.CorridorsBuilt, 1);
                    m_B.Add(AccessClearCounts.DynamicBuilds, 1);
                    bool tracked = m_Track && m_WhyKeys.Contains(key);
                    // JR-T-078 step 2: the live-access gate (Core CorridorPlan.GateOpen; cheapest test first, the rest only when needed)
                    bool open = false;
                    if (m_GateMode != CorridorPlan.GateOff)
                    {
                        bool valid = s.Valid != 0, hasRoute = s.Route.Length > 0, taken = Taken(key);
                        bool pre = !tracked && valid && hasRoute && !taken;
                        bool objects = !pre || m_B.AccessHasObjects(key);
                        bool pull = !pre || objects || m_B.PullOutAny(in s);
                        open = CorridorPlan.GateOpen(tracked, valid, hasRoute, taken, objects, pull);
                    }
                    if (open && m_GateMode == CorridorPlan.GateOn)
                    {
                        // BuildCorridor's header of a valid static whose finder found no car and no near car (the payload stays unwritten)
                        cor = default;
                        cor.Building = s.Building;
                        cor.NearGap = float.PositiveInfinity;
                        cor.Walk = s.Walk;
                        cor.RouteLanes = (byte)s.Route.Length;
                        cor.NextLanes = (byte)s.Next.Length;
                        if (PavementRoute.Partial((PavementRoute.Walk)s.Walk)) m_B.Add(AccessClearCounts.PaveRoutePartial, 1);
                        m_B.Add(AccessClearCounts.GateSkipped, 1);
                    }
                    else
                    {
                        var sink = new WhySink { W = m_WhyCars };
                        m_B.BuildCorridor(key, in s, tracked, ref sink, ref cor, ref body);
                        if (open)
                        {
                            // shadow: the full build ran; the gate's verdict counted against it (must stay 0)
                            m_B.Add(AccessClearCounts.GateWould, 1);
                            if (CorridorPlan.GateMismatch(open, cor.Closed != 0, cor.NearCar != Entity.Null)) m_B.Add(AccessClearCounts.GateMismatch, 1);
                        }
                    }
                }
                else if (kind == CorridorPlan.Route) { m_B.Add(AccessClearCounts.CorridorsBuilt, 1); m_B.BuildRoute(key, ref cor, ref body); }
                else { m_B.Add(AccessClearCounts.CorridorsBuilt, 1); cor = default; cor.Route = 1; m_B.Add(AccessClearCounts.RouteCapHits, 1); }   // over the route cap: open this update
                cor.Frame = m_Frame;
                if (cor.Closed != 0) m_B.Add(AccessClearCounts.KeysClosed, 1);
            }

            /// <summary>JR-T-078 step 2: some car's lanes named this key this update (an index past the map or a recycled index: taken).</summary>
            private bool Taken(Entity key) => (uint)key.Index >= (uint)m_Taken.Length || m_Taken[key.Index] == m_TakenStamp;

            /// <summary>
            /// JR-T-065b (step 3): the last update's corridor of this mouth key into this slot (header; payload only when closed) when
            /// Core CorridorPlan.Reusable says so (it was a mouth then, built at least 1 and fewer than AccessCorridor.ReuseFrames frames
            /// ago) and its closing car still exists (CorridorPlan.CarGone: one lookup, for a candidate only). Its verdict, car, points
            /// and lanes are the build's; its Frame stays the build frame; the readout's car-row counts are the build's own walker's.
            /// </summary>
            private bool Reused(Entity key, ref Corridor cor, ref CorridorBody body)
            {
                if (!m_PrevKeyIndex.TryGetValue(key, out int px)) return false;
                ref Corridor prev = ref Body.At(m_PrevBuilt, px);
                if (!CorridorPlan.Reusable(true, prev.Route == 0, true, m_Frame, prev.Frame, AccessCorridor.ReuseFrames)) return false;
                if (CorridorPlan.CarGone(prev.Closed != 0, prev.Closed == 0 || m_B.m_CarData.HasComponent(prev.Car))) return false;
                cor = prev;
                cor.WhySeen = 0;
                cor.WhyRows = 0;
                if (cor.Closed != 0)
                {
                    body = Body.At(m_PrevBodies, px);
                    m_B.Add(AccessClearCounts.KeysClosed, 1);
                }
                m_B.Add(AccessClearCounts.ReuseHits, 1);
                return true;
            }
        }

        /// <summary>JR-T-062: the mouth statics read this update into the cache (serial, per miss; nothing later this update reads them).</summary>
        [BurstCompile]
        private struct StaticJob : IJob
        {
            [ReadOnly] public NativeList<Entity> m_Keys;
            [ReadOnly] public NativeList<MouthStatic> m_Fresh;
            [ReadOnly] public NativeList<byte> m_FreshFlag;
            public NativeParallelHashMap<Entity, MouthStatic> m_Static;

            public void Execute()
            {
                for (int i = 0; i < m_Keys.Length; i++) if (m_FreshFlag[i] != 0) m_Static[m_Keys[i]] = m_Fresh[i];
            }
        }

        /// <summary>JR-T-059 phase 6, JUDGE (worker threads): every planned walker against the corridors built this update.</summary>
        [BurstCompile]
        private struct JudgeJob : IJobParallelForDefer
        {
            public Body m_B;
            [ReadOnly] public NativeArray<WalkerPlan> m_Plans;
            [ReadOnly] public NativeArray<byte> m_HasPlan;
            [ReadOnly] public NativeParallelHashMap<Entity, int> m_KeyIndex;
            [ReadOnly] public NativeArray<Corridor> m_Built;
            [ReadOnly] public NativeArray<CorridorBody> m_Bodies;
            public NativeArray<Judgement> m_Judged;
            /// <summary>JR-T-061 readout: only the tracked walker's judgement writes the record.</summary>
            public Entity m_WhyWalker;
            [NativeDisableParallelForRestriction] public NativeArray<WhyRec> m_WhyRec;

            public void Execute(int i)
            {
                if (m_HasPlan[i] == 0) return;
                ref WalkerPlan w = ref Body.At(m_Plans, i);   // JR-T-065a: by reference (no copy)
                m_Judged[i] = m_B.Judge(ref w, in m_KeyIndex, in m_Built, in m_Bodies, m_WhyWalker != Entity.Null && w.Person == m_WhyWalker, m_WhyRec);
            }
        }

        /// <summary>
        /// JR-T-065a (step 6), PAVE (worker threads): each candidate walker's B2 pavement access spans, 1.8.0 APPLY's PaveAccesses
        /// moved off the serial path. The spans are a pure function of the lane's overlaps and length (ReadAccesses), and in 1.8.0 the
        /// first walker on a lane with no fresh cache entry read them and wrote the cache while every later walker that update read
        /// that same entry: here the first claim counts the miss and keeps the entry for the cache (PaveCacheJob), the others count a
        /// hit; the same values and the same counter sums in any order.
        /// </summary>
        [BurstCompile]
        private struct PaveJob : IJobParallelForDefer
        {
            public Body m_B;
            [ReadOnly] public NativeArray<WalkerPre> m_Pre;
            public NativeArray<PaveRes> m_PaveRes;
            [ReadOnly] public NativeParallelHashMap<Entity, PaveAccs> m_PaveAccs;
            public NativeParallelHashMap<Entity, byte>.ParallelWriter m_PaveClaim;
            public NativeParallelHashMap<Entity, PaveAccs>.ParallelWriter m_PaveNew;
            public bool m_UseStatic;

            public void Execute(int slot)
            {
                ref WalkerPre w = ref Body.At(m_Pre, slot);
                ref PaveRes r = ref Body.At(m_PaveRes, slot);
                r.Has = 0;
                r.Any = 0;
                if (w.Candidate == 0 || !AccessClear.PavementLane(w.PedFlags)) return;
                Entity pave = w.Lane.m_Lane;
                if (!m_B.m_LaneOverlaps.TryGetBuffer(pave, out DynamicBuffer<LaneOverlap> ov) || ov.Length == 0) return;
                if (!m_B.m_CurveData.TryGetComponent(pave, out Curve curve) || !(curve.m_Length > 0.01f)) return;
                float len = curve.m_Length;
                r.Has = 1;
                if (m_UseStatic && m_PaveAccs.TryGetValue(pave, out PaveAccs pa) && CorridorPlan.PaveFresh(pa.Overlaps, ov.Length, pa.Length, len))
                {
                    m_B.Add(AccessClearCounts.LaneCacheHits, 1);
                    r.Acc = pa.Acc;
                    r.Any = pa.Any;
                    return;
                }
                bool any = m_B.ReadAccesses(ov, len, out r.Acc);
                r.Any = (byte)(any ? 1 : 0);
                if (!m_UseStatic) return;
                if (m_PaveClaim.TryAdd(pave, 1))
                {
                    m_B.Add(AccessClearCounts.LaneCacheMisses, 1);
                    m_PaveNew.TryAdd(pave, new PaveAccs { Acc = r.Acc, Overlaps = ov.Length, Length = len, Any = r.Any });
                }
                else m_B.Add(AccessClearCounts.LaneCacheHits, 1);   // 1.8.0: a later walker on the lane read the entry just written
            }
        }

        /// <summary>JR-T-065a (step 6): PAVE's new pavement span entries into the cache (serial, once per lane; nothing later this update reads it).</summary>
        [BurstCompile]
        private struct PaveCacheJob : IJob
        {
            [ReadOnly] public NativeParallelHashMap<Entity, PaveAccs> m_PaveNew;
            public NativeParallelHashMap<Entity, PaveAccs> m_PaveAccs;

            public void Execute()
            {
                if (m_PaveNew.IsEmpty) return;
                NativeKeyValueArrays<Entity, PaveAccs> kv = m_PaveNew.GetKeyValueArrays(Allocator.Temp);
                for (int i = 0; i < kv.Length; i++) m_PaveAccs[kv.Keys[i]] = kv.Values[i];
                kv.Dispose();
            }
        }

        /// <summary>
        /// JR-T-062 phase 7, APPLY (serial, slot order = 1.6.9's walker order; only the walkers with work): B2 and the corridor
        /// holds with this update's judgements, on the slot copies; a changed walker is written through lookups as 1.6.9 wrote its
        /// chunk: a person's lane, navigation and blocker after the walker; an animal's blocker after the walker, its lane and
        /// navigation at the end of its chunk (1.6.9's Temp copies). No chunk write handle over the slice.
        /// </summary>
        [BurstCompile]
        private struct ClearJob : IJob
        {
            [NativeDisableContainerSafetyRestriction] public ComponentLookup<HumanCurrentLane> m_LaneW;
            [NativeDisableContainerSafetyRestriction] public ComponentLookup<HumanNavigation> m_NavW;
            [NativeDisableContainerSafetyRestriction] public ComponentLookup<AnimalCurrentLane> m_AnimalLaneW;   // JR-T-052b: animals (Systems/Walkers.cs)
            [NativeDisableContainerSafetyRestriction] public ComponentLookup<AnimalNavigation> m_AnimalNavW;
            [NativeDisableContainerSafetyRestriction] public ComponentLookup<Blocker> m_BlockerW;
            public Body m_B;
            [ReadOnly] public NativeList<WalkerPre> m_Pre;
            public NativeList<HumanNavigation> m_Navs;
            public NativeList<Blocker> m_Blockers;
            public NativeParallelHashMap<Entity, AccessClear.State> m_States;
            public NativeParallelHashMap<Entity, AccessCorridor.WalkerState> m_CorrStates;
            [ReadOnly] public NativeList<PaveRes> m_PaveRes;
            [ReadOnly] public NativeList<byte> m_HasPlan;
            [ReadOnly] public NativeList<Judgement> m_Judged;
            public uint m_Frame;
            public bool m_RuleOn;
            public bool m_UseStatic;
            /// <summary>JR-T-061 readout: the tracked walker's verdict (hold / go / released, reason, held seconds).</summary>
            public Entity m_WhyWalker;
            public NativeArray<WhyRec> m_WhyRec;

            /// <summary>The walker being applied was held (Hold wrote its navigation and blocker).</summary>
            private bool m_Held;

            private struct AnimalWrite
            {
                public int Slot;
                public HumanCurrentLane Lane;
                public byte LaneChanged, Held;
            }

            public void Execute()
            {
                NativeArray<WalkerPre> pre = m_Pre.AsArray();
                NativeArray<HumanNavigation> navs = m_Navs.AsArray();
                NativeArray<Blocker> blockers = m_Blockers.AsArray();
                var pending = new NativeList<AnimalWrite>(8, Allocator.Temp);
                int chunk = -1;
                for (int s = 0; s < pre.Length; s++)
                {
                    if (pre[s].Candidate == 0) continue;
                    ref WalkerPre w = ref Body.At(pre, s);   // JR-T-065a: by reference (no copy)
                    if (w.Chunk != chunk) { Flush(ref pending, pre, navs); chunk = w.Chunk; }
                    HumanCurrentLane lane = w.Lane;
                    m_Held = false;
                    bool changed = Run(s, in w, ref lane, navs, blockers);
                    if (!changed && !m_Held) continue;
                    Entity e = w.Person;
                    if (m_Held) m_BlockerW[e] = blockers[s];
                    if (w.Animal != 0) { pending.Add(new AnimalWrite { Slot = s, Lane = lane, LaneChanged = (byte)(changed ? 1 : 0), Held = (byte)(m_Held ? 1 : 0) }); continue; }
                    if (m_Held) m_NavW[e] = navs[s];
                    if (changed) m_LaneW[e] = lane;
                }
                Flush(ref pending, pre, navs);
                pending.Dispose();
            }

            /// <summary>An animal chunk's changed lanes and navigations (1.6.9: written back from the Temp copies at the chunk's end; unchanged ones are no-ops).</summary>
            private void Flush(ref NativeList<AnimalWrite> pending, NativeArray<WalkerPre> pre, NativeArray<HumanNavigation> navs)
            {
                for (int k = 0; k < pending.Length; k++)
                {
                    AnimalWrite aw = pending[k];
                    Entity e = pre[aw.Slot].Person;
                    if (aw.Held != 0)
                    {
                        AnimalNavigation an = m_AnimalNavW[e];
                        Walkers.Apply(ref an, navs[aw.Slot]);
                        m_AnimalNavW[e] = an;
                    }
                    if (aw.LaneChanged != 0)
                    {
                        AnimalCurrentLane al = m_AnimalLaneW[e];
                        Walkers.Apply(ref al, aw.Lane);
                        m_AnimalLaneW[e] = al;
                    }
                }
                pending.Clear();
            }

            /// <summary>1.6.9 ClearJob.Run for one walker (the filter ran in PRE). Returns whether the lane was changed.</summary>
            private bool Run(int i, in WalkerPre w, ref HumanCurrentLane lane, NativeArray<HumanNavigation> navs, NativeArray<Blocker> blockers)
            {
                // JR-T-053: the corridor first (any walking lane: pavement, the building's own paths, unmarked crossings;
                // never a marked zebra / signal crossing); it decides give-way for a closed corridor on the walker's way
                // JR-T-059: judged in COLLECT / JUDGE (same inputs: nothing this job writes is read there)
                Judgement cj = default;
                bool corridorHolds = false;
                if (m_RuleOn && AccessCorridor.WalkingLane(w.PedFlags))
                {
                    if (m_HasPlan[i] != 0) cj = m_Judged[i];
                    corridorHolds = m_CorrStates.TryGetValue(w.Person, out AccessCorridor.WalkerState pw)
                        && pw.Hold.Kind != AccessClear.KindNone && AccessClear.Fresh(true, pw.Hold, m_Frame);
                }
                bool corridorDecides = cj.Verdict != AccessCorridor.Verdict.None || corridorHolds;
                bool changed = false;
                if (AccessClear.PavementLane(w.PedFlags) && m_B.m_LaneOverlaps.TryGetBuffer(lane.m_Lane, out DynamicBuffer<LaneOverlap> ov) && ov.Length > 0)
                {
                    m_B.Add(AccessClearCounts.OverlapReads, 1);
                    // JR-T-065a (step 6): the spans were read in PAVE (the same lane, overlaps and length; 1.8.0's PaveAccesses)
                    if (m_B.m_CurveData.TryGetComponent(lane.m_Lane, out Curve curve) && curve.m_Length > 0.01f && PaveOf(i, out Accesses acc))
                    {
                        m_B.Add(AccessClearCounts.PeopleOnAccessLanes, 1);
                        changed = Person(w.Person, ref lane, navs, blockers, i, w.Transform, w.Prefab, acc, ov, curve, corridorDecides);
                    }
                }
                bool held = false;
                AccessClear.Event cev = AccessClear.Event.None;
                if (corridorDecides)
                {
                    held = ApplyCorridor(w.Person, ref lane, navs, blockers, i, w.Transform, w.Prefab, cj, out cev);
                    changed |= held;
                }
                if (m_WhyWalker != Entity.Null && w.Person == m_WhyWalker) WhyVerdict(w.Person, in cj, corridorDecides, held, cev);   // JR-T-061 readout
                return changed;
            }

            /// <summary>
            /// JR-T-061 readout: the tracked walker's verdict this update: hold (the corridor holds them at its edge / where they
            /// stand), released (20 s per building, or the 21.5 s belt), go; the deciding corridor's reason, the seconds held.
            /// </summary>
            private void WhyVerdict(Entity person, in Judgement cj, bool decides, bool held, AccessClear.Event ev)
            {
                WhyRec rec = m_WhyRec[0];
                if (rec.Walker != person) return;
                bool hasW = m_CorrStates.TryGetValue(person, out AccessCorridor.WalkerState w);
                rec.Held = (byte)(held ? 1 : 0);
                if (ev == AccessClear.Event.MaxWait)
                {
                    rec.Verdict = 3;
                    bool belt = hasW && w.BeltStart != 0 && unchecked(m_Frame - w.BeltStart) >= AccessCorridor.BeltSeconds * AccessClear.FramesPerSecond - 0.5f;
                    rec.Reason = (byte)(belt ? PavementRoute.Reason.HardCap : PavementRoute.Reason.MaxWait);
                }
                else if (held)
                {
                    rec.Verdict = 2;
                    rec.Reason = (byte)(cj.Verdict == AccessCorridor.Verdict.HoldHere ? PavementRoute.Reason.HoldHere : PavementRoute.Reason.Hold);
                }
                else
                {
                    rec.Verdict = 1;
                    rec.Reason = (byte)(cj.Verdict == AccessCorridor.Verdict.Inside ? PavementRoute.Reason.InsideSpan
                        : cj.Verdict == AccessCorridor.Verdict.Leaving ? PavementRoute.Reason.Leaving
                        : decides ? PavementRoute.Reason.OtherCorridor : PavementRoute.Reason.None);
                }
                rec.HeldSeconds = held && hasW && w.Hold.Start != 0 ? unchecked(m_Frame - w.Hold.Start) / AccessClear.FramesPerSecond : 0f;
                m_WhyRec[0] = rec;
            }

            /// <summary>JR-T-065a (step 6): this walker's pavement spans as PAVE read them (1.8.0 PaveAccesses: the cache or ReadAccesses).</summary>
            private bool PaveOf(int i, out Accesses acc)
            {
                PaveRes r = m_PaveRes[i];
                acc = r.Acc;
                return r.Has != 0 && r.Any != 0;
            }

            /// <summary>Counters, spot move, hold. Returns whether the lane was changed.</summary>
            private bool Person(Entity person, ref HumanCurrentLane lane, NativeArray<HumanNavigation> navs, NativeArray<Blocker> blockers, int i,
                Game.Objects.Transform transform, PrefabRef prefab, Accesses acc, DynamicBuffer<LaneOverlap> ov, Curve curve, bool corridorDecides)
            {
                float len = curve.m_Length;
                MathUtils.Distance(curve.m_Bezier.xz, transform.m_Position.xz, out float tp);
                float p = tp * len;
                AccessClear.Spans m = Body.Metres(acc.Spans, len);
                float speed = m_B.m_MovingData.TryGetComponent(person, out Moving mv) ? math.length(mv.m_Velocity) : 0f;
                int onIdx = m.IndexOn(p);
                if (onIdx >= 0 && speed < AccessClear.StandingSpeed)
                {
                    m_B.Add(AccessClearCounts.PeopleStanding, 1);
                    m_B.CountCarsHeld(person, ov, acc.Spans, onIdx);
                }
                if (!m_RuleOn) return false;

                bool changed = false;
                HumanData hd = m_B.m_Walkers.Data(prefab.m_Prefab);   // JR-T-052b: an animal walks at its move speed
                m_B.m_GeometryData.TryGetComponent(prefab.m_Prefab, out ObjectGeometryData geometry);
                float radius = math.max(geometry.m_Bounds.max.z, (geometry.m_Bounds.max.x - geometry.m_Bounds.min.x) * 0.5f);
                // 1. JR-T-051 (owner ruling 23 Nov): only a waiter whose spot lies on an access (incl. the margin) moves, to the
                //    nearest free place just off it; everyone else keeps the game's spot and bunching
                //    fix 3 (F1): a group follower (GroupMember) is never placed: the game rebuilds its path to the leader's spot every
                //    update, and the leader's place reserves room for the group; it is judged as a waiter when its leader waits
                bool follower = m_B.Follower(person, out Entity leader);
                bool stopWaiter = false;
                bool final = follower
                    ? m_B.m_Walkers.TryLane(leader, out HumanCurrentLane ll) && m_B.FinalSpot(leader, ll.m_Lane, out _, out _)
                    : m_B.FinalSpot(person, lane.m_Lane, out stopWaiter, out _);
                float x = lane.m_CurvePosition.x, y = lane.m_CurvePosition.y;
                bool noPlace = false;
                if (final && !follower && m_B.Place(person, ref lane, blockers[i], curve, m, Body.Metres(acc.Game, len), p, speed, geometry, out noPlace))
                {
                    y = lane.m_CurvePosition.y;
                    changed = true;
                    m_B.Add(AccessClearCounts.SpotsMoved, 1);
                    if (stopWaiter) m_B.Add(AccessClearCounts.StopSpotsMoved, 1);
                }
                // review JR-T-051: counted whether or not the target changed (Place moves them to the nearer edge anyway when no
                // place is free, and returns true then; the counter must not depend on that result)
                if (noPlace)
                {
                    // F6: once per person, not per update
                    if (!m_States.TryGetValue(person, out AccessClear.State ns)) ns = default;
                    if (AccessClear.FirstNoPlace(ref ns, m_Frame)) m_B.Add(AccessClearCounts.NoPlace, 1);
                    m_States[person] = ns;
                }

                // 2. give way / room, only before the next access in the walking direction, target past its near edge.
                //    JR-T-051c: judged on the game's own car span (never trap = nobody on the car span is held); a person in the
                //    widened strip but not yet on the car span is judged like one before it. [lo, hi] = where they are held: the
                //    widened span while still before it, else the car span; [wlo, whi] = the widened span (room, own side).
                if (x == y || (lane.m_Flags & CreatureLaneFlags.EndReached) != 0) return changed;
                // JR-T-053: a closed corridor on the walker's way decides (ApplyCorridor): B2's span give-way would hold them at
                // the game span edge, inside the car's sweep (live cause (b)/(c))
                if (corridorDecides) return changed;
                bool forward = y > x;
                int j = AccessClear.GiveWaySpan(p, forward, Body.Metres(acc.Game, len), m, out float lo, out float hi, out float wlo, out float whi, out bool beforeWide);
                if (j < 0) return changed;
                uint key = AccessClear.EdgeKey(lane.m_Lane.Index, lane.m_Lane.Version, j, forward);
                Blocker b = blockers[i];
                // F6: held by a standing vehicle (the game's crossing clamp): the people pass (PeoplePassSystem, registered and
                // so run before this system) owns the person; B2 hands them over for the episode and never re-holds them
                if (m_B.StandingVehicle(b))
                {
                    bool hasD = m_States.TryGetValue(person, out AccessClear.State ds);
                    if (!hasD) ds = default;
                    AccessClear.Defer(ref ds, key, m_Frame);
                    m_States[person] = ds;
                    return changed;
                }
                if (!AccessClear.TargetPast(x * len, lo, hi, forward))
                {
                    // F2: the game's own clamp holds them at the edge (not judged): keep their episode at this edge alive
                    if (speed < AccessClear.StandingSpeed && m_States.TryGetValue(person, out AccessClear.State ts) && AccessClear.Touch(ref ts, key, m_Frame))
                    {
                        m_States[person] = ts;
                        // F5: a waiter kept at the edge too long waits on their own side instead
                        if (final && !follower && AccessClear.WaiterGivesUp(ts, m_Frame) && m_B.OwnSide(person, ref lane, curve, m, geometry, wlo, whi, forward))
                            return true;
                    }
                    return changed;
                }

                float clear = AccessClear.ClearTime(p, lo, hi, forward, hd.m_WalkSpeed);
                m_B.m_HitCar = Entity.Null;
                m_B.m_WaitHit = false;
                m_B.m_Pavement = lane.m_Lane;
                // JR-T-051c: still before the widened span: a moving car on the car span also holds them at the widened edge (the
                // game's own clamp would stop them at the car span's edge, inside the strip)
                bool busy = m_B.Busy(ov, acc.Game, j, clear, beforeWide);
                bool aheadStanding = m_B.AheadStanding(b, curve, out float ahead);
                // a waiter's place is free and off every access by construction: no room hold, and no max wait (they wait anyway);
                // people walking through keep the room hold and the 20 s / 60 s caps
                bool roomShort = !final && AccessClear.RoomShort(forward, wlo, whi, false, 0f, aheadStanding, ahead, radius);

                bool has = m_States.TryGetValue(person, out AccessClear.State st);
                bool hold = AccessClear.Step(ref st, AccessClear.Fresh(has, st, m_Frame), key, busy, roomShort, m_Frame, !final, out AccessClear.Event ev);
                m_States[person] = st;
                if (ev == AccessClear.Event.HoldStart) m_B.Add(st.Kind == AccessClear.KindGiveWay ? AccessClearCounts.GiveWayHolds : AccessClearCounts.RoomHolds, 1);
                if (ev == AccessClear.Event.MaxWait) m_B.Add(AccessClearCounts.MaxWaitReleases, 1);
                if (!hold) return changed;
                // JR-T-052: held for a car waiting at the access for the people on it
                if (st.Kind == AccessClear.KindGiveWay && m_B.m_WaitHit)
                {
                    m_B.Add(AccessClearCounts.WaitingCarUpdates, 1);
                    if (AccessClear.FirstWaitingCarHold(ref st)) { m_B.Add(AccessClearCounts.WaitingCarHolds, 1); m_States[person] = st; }
                }
                // F5: a waiter held at the near edge for WaiterEdgeSeconds (to cross to a place past the access) gets a place on
                // their own side instead: never onto the access; no hold now (their target is no longer past the edge)
                if (final && !follower && AccessClear.WaiterGivesUp(st, m_Frame) && m_B.OwnSide(person, ref lane, curve, m, geometry, wlo, whi, forward))
                    return true;

                m_B.Hold(ref lane, navs, blockers, i, transform, prefab, curve, (forward ? lo : hi) / len, forward, hd, geometry, radius,
                    st.Kind == AccessClear.KindGiveWay && m_B.m_HitCar != Entity.Null ? m_B.m_HitCar : b.m_Blocker,
                    st.Kind == AccessClear.KindGiveWay && m_B.m_HitCar != Entity.Null ? BlockerType.Crossing : BlockerType.Continuing);
                m_Held = true;
                m_B.Add(AccessClearCounts.HeldUpdates, 1);
                return true;
            }

            // ---- JR-T-053 (JR 1.6.3): the access corridor (Core/AccessCorridor.cs) ----


            /// <summary>
            /// The corridor step for one walker (Core AccessCorridor.Step): hold at the edge (blocker = the car, as the game's
            /// crossing clamp), hysteresis at the last edge, counters. Returns whether the lane was changed.
            /// </summary>
            private bool ApplyCorridor(Entity person, ref HumanCurrentLane lane, NativeArray<HumanNavigation> navs, NativeArray<Blocker> blockers, int i,
                Game.Objects.Transform transform, PrefabRef prefab, in Judgement cj, out AccessClear.Event evOut)
            {
                evOut = AccessClear.Event.None;
                bool has = m_CorrStates.TryGetValue(person, out AccessCorridor.WalkerState w);
                if (!has) w = default;
                bool final = m_B.Follower(person, out Entity leader)
                    ? m_B.m_Walkers.TryLane(leader, out HumanCurrentLane ll) && m_B.FinalSpot(leader, ll.m_Lane, out _, out _)
                    : m_B.FinalSpot(person, lane.m_Lane, out _, out _);
                // review F3: a waiter waits without a cap only for a car that stands for walkers (not for road traffic / a queue)
                bool hold = AccessCorridor.Step(ref w, has, cj.Verdict, cj.Key, m_Frame, AccessCorridor.Capped(final, cj.ForWalkers), out AccessClear.Event ev, out bool entered, cj.Family);
                if (AccessCorridor.Holds(cj.Verdict))
                {
                    w.HoldLaneIndex = lane.m_Lane.Index;
                    w.HoldLaneVersion = lane.m_Lane.Version;
                    w.HoldLimit = cj.Limit;
                }
                m_CorrStates[person] = w;
                if (ev == AccessClear.Event.HoldStart)
                {
                    m_B.Add(AccessClearCounts.CorridorHolds, 1);
                    // JR-T-058: split by zone (mouth = the rest)
                    if (cj.Zone == (byte)AccessCorridor.Zone.Lot) m_B.Add(AccessClearCounts.CorridorHoldsLot, 1);
                    else if (cj.Zone == (byte)AccessCorridor.Zone.PedStreet) m_B.Add(AccessClearCounts.CorridorHoldsPedStreet, 1);
                    if (cj.Pave != 0) m_B.Add(AccessClearCounts.PaveRouteHolds, 1);   // JR-T-061: a pavement-route car closed it
                }
                evOut = ev;
                if (ev == AccessClear.Event.MaxWait) m_B.Add(AccessClearCounts.CorridorMaxWaitReleases, 1);
                if (entered)
                {
                    m_B.Add(AccessClearCounts.CorridorEntered, 1);
                    if (cj.Zone == (byte)AccessCorridor.Zone.Lot) m_B.Add(AccessClearCounts.CorridorEnteredLot, 1);
                    else if (cj.Zone == (byte)AccessCorridor.Zone.PedStreet) m_B.Add(AccessClearCounts.CorridorEnteredPedStreet, 1);
                    if (cj.Pave != 0) m_B.Add(AccessClearCounts.PaveRouteEntered, 1);
                }
                if (cj.Verdict == AccessCorridor.Verdict.Inside) m_B.Add(AccessClearCounts.CorridorClearWaits, 1);
                if (!hold) return false;
                float limit = cj.Limit;
                if (!AccessCorridor.Holds(cj.Verdict))
                {
                    // hysteresis update: the last edge, on the same lane only
                    if (w.HoldLaneIndex != lane.m_Lane.Index || w.HoldLaneVersion != lane.m_Lane.Version) return false;
                    limit = w.HoldLimit;
                }
                if (!m_B.m_CurveData.TryGetComponent(lane.m_Lane, out Curve curve)) return false;
                float x = lane.m_CurvePosition.x, y = lane.m_CurvePosition.y;
                MathUtils.Distance(curve.m_Bezier.xz, transform.m_Position.xz, out float tp);
                bool forward = y >= tp;
                // never move them forward: the game's own target before the edge stays
                limit = forward ? math.min(limit, math.max(x, tp)) : math.max(limit, math.min(x, tp));
                HumanData hd = m_B.m_Walkers.Data(prefab.m_Prefab);
                m_B.m_GeometryData.TryGetComponent(prefab.m_Prefab, out ObjectGeometryData geometry);
                float radius = math.max(geometry.m_Bounds.max.z, (geometry.m_Bounds.max.x - geometry.m_Bounds.min.x) * 0.5f);
                Entity car = cj.Car != Entity.Null ? cj.Car : blockers[i].m_Blocker;
                m_B.Hold(ref lane, navs, blockers, i, transform, prefab, curve, limit, forward, hd, geometry, radius, car, BlockerType.Crossing);
                m_Held = true;
                m_B.Add(AccessClearCounts.CorridorHeldUpdates, 1);
                if (cj.Verdict == AccessCorridor.Verdict.HoldHere) m_B.Add(AccessClearCounts.CorridorMarginHolds, 1);
                return true;
            }
        }

        [BurstCompile]
        private struct SweepJob : IJob
        {
            public NativeParallelHashMap<Entity, AccessClear.State> m_States;
            public NativeParallelHashMap<Entity, AccessCorridor.WalkerState> m_CorrStates;
            public NativeParallelHashMap<Entity, NearAccesses> m_Near;
            public uint m_Frame;

            public void Execute()
            {
                // JR-T-053b/c: proximity results (reused 16 frames) and the static pre-gate; the map is emptied every sweep
                m_Near.Clear();
                // JR-T-053: corridor walker states (not judged nor outside-tracked for a sweep period)
                NativeArray<Entity> ck = m_CorrStates.GetKeyArray(Allocator.Temp);
                for (int i = 0; i < ck.Length; i++)
                {
                    if (m_CorrStates.TryGetValue(ck[i], out AccessCorridor.WalkerState w) && AccessClear.Stale(w.Hold, m_Frame, kSweepEvery)
                        && unchecked(m_Frame - w.OutsideFrame) > kSweepEvery) m_CorrStates.Remove(ck[i]);
                }
                ck.Dispose();
                // JR-T-059: the per-frame corridor map is gone (the corridors of an update live in its build list); the static caches are dropped by PrepareJob on the sweep frame
                NativeArray<Entity> keys = m_States.GetKeyArray(Allocator.Temp);
                for (int i = 0; i < keys.Length; i++)
                {
                    if (m_States.TryGetValue(keys[i], out AccessClear.State s) && AccessClear.Stale(s, m_Frame, kSweepEvery)) m_States.Remove(keys[i]);
                }
                keys.Dispose();
            }
        }

        [Preserve]
        public AccessClearSystem() { }
    }
}
