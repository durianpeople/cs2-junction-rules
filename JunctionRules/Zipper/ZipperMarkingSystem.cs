using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Tools;
using JunctionRules.Core;
using JunctionRules.Paint;
using Unity.Collections;
using Unity.Entities;
using UnityEngine.Scripting;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-080 (1.11.4, owner 28 Nov 2026): no dashed lane line between the merging lanes inside a zipper merge.
    /// Which lines: the junction's own marking lanes (secondary lanes owned by the zipper's node: the game makes one between
    /// two neighbouring car lanes, also at nodes, SecondaryLaneSystem.cs 336 / 818-826) where they run between two source
    /// lanes of the same zipper (Zipper/Core/ZipDivider.cs, by geometry: lateral position between the source lane curves).
    /// Road segments are never touched; edge, centre and kerb lines and the line next to a lane that does not merge stay.
    /// How: the yellow boxes' marking hide (Paint/MarkingHider.cs, owner MarkingOwner.Zipper, reached through PaintControl): the stock CutRange on the
    /// decal-only marking lane, render only, taken off before every save by the save guard and put back after.
    /// - rebuilt when zipper links change (ZipperStore.Changed), when a zipper node is updated (road edit), when the
    ///   settings change, on load, and on a slow recheck (lanes re-created by an edit nearby); never per frame.
    /// - off (zipper switch, "Hide the lane line in zipper merges", not in a city): every line shown again.
    /// - plan geometry only, so bridges, elevated roads and tunnels are handled like the yellow boxes.
    /// Reads lanes and curves only; writes nothing itself (the hider writes the render-side cut).
    /// </summary>
    public partial class ZipperMarkingSystem : GameSystemBase
    {
        private const int kRecheckFrames = 120;

        private EntityQuery m_Query;
        private EntityQuery m_UpdatedQuery;
        private bool m_InCity;
        private bool m_Dirty = true;
        private int m_Countdown;
        private string m_Key = "";
        /// <summary>What was last handed to the hider (null / empty = nothing hidden).</summary>
        private Dictionary<Entity, List<MarkingMask.Range>> m_Posted;
        private bool m_NoHiderLogged;
        private long m_Signature;

        // scratch (main thread)
        private readonly List<ZipperConnection> m_Conns = new List<ZipperConnection>();
        private readonly List<ZipDivider.Lane> m_Lanes = new List<ZipDivider.Lane>();
        private readonly List<ulong> m_LaneKeys = new List<ulong>();
        private readonly List<MarkingMask.Curve> m_CarCurves = new List<MarkingMask.Curve>();
        private readonly List<Entity> m_Markings = new List<Entity>();
        private readonly HashSet<ulong> m_SourceKeys = new HashSet<ulong>();

        public static int HiddenLanes { get; private set; }

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Query = GetEntityQuery(ComponentType.ReadOnly<ZipperLink>(), ComponentType.ReadOnly<Node>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            m_UpdatedQuery = GetEntityQuery(ComponentType.ReadOnly<ZipperLink>(), ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<Updated>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            ZipperStore.Changed += OnStoreChanged;
        }

        [Preserve]
        protected override void OnDestroy()
        {
            ZipperStore.Changed -= OnStoreChanged;
            try { Post(null); } catch { }
            base.OnDestroy();
        }

        private void OnStoreChanged() => m_Dirty = true;

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_InCity = mode.IsGameOrEditor();
            m_Posted = null;   // the hider forgot the old city's lanes at load (YellowBoxPaintSystem: m_Hider.Forget)
            HiddenLanes = 0;
            m_Dirty = true;
        }

        private static bool Wanted(bool inCity) => inCity && ZipperOptions.On && Mod.Settings != null && Mod.Settings.ZipperHideMergeLine;

        [Preserve]
        protected override void OnUpdate()
        {
            try
            {
                bool want = Wanted(m_InCity);
                string key = want ? "on" : "off";
                if (key != m_Key) { m_Key = key; m_Dirty = true; }
                if (!want)
                {
                    if (m_Posted != null && m_Posted.Count > 0) Post(null);
                    return;
                }
                if (!m_UpdatedQuery.IsEmptyIgnoreFilter) m_Dirty = true;
                if (!m_Dirty && --m_Countdown > 0) return;
                bool recheck = !m_Dirty;
                m_Dirty = false;
                m_Countdown = kRecheckFrames;
                // review fix: the slow recheck costs ~12 ms per zipper node (sampling every marking against every lane), so
                // it only runs the full pick when the node's lanes (entities / curve ends) changed since the last one
                long sig = Signature();
                if (recheck && sig == m_Signature) return;
                m_Signature = sig;
                Dictionary<Entity, List<MarkingMask.Range>> want2 = Build();
                if (!Same(want2, m_Posted)) Post(want2);
            }
            catch (Exception e)
            {
                try { Mod.log.Error(e, "zipper merges: picking the lane lines to hide failed; showing them again"); } catch { }
                try { Post(null); } catch { }
                m_Countdown = kRecheckFrames * 10;   // do not spam the log: try again much later
            }
        }

        private void Post(Dictionary<Entity, List<MarkingMask.Range>> lanes)
        {
            bool ok = PaintControl.RequestZipperMarkings(lanes);
            if (!ok && lanes != null && lanes.Count > 0 && !m_NoHiderLogged)
            {
                m_NoHiderLogged = true;
                Mod.log.Warn("zipper merges: the road marking hide is unavailable (yellow box paint module not registered); the lane line stays");
            }
            m_Posted = lanes;
            HiddenLanes = lanes?.Count ?? 0;
        }

        private static bool Same(Dictionary<Entity, List<MarkingMask.Range>> a, Dictionary<Entity, List<MarkingMask.Range>> b)
        {
            int ca = a?.Count ?? 0, cb = b?.Count ?? 0;
            if (ca != cb) return false;
            if (ca == 0) return true;
            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out var r) || !MarkingMask.SameRanges(kv.Value, r)) return false;
            }
            return true;
        }

        /// <summary>Cheap hash of every zipper node's sub lanes (entity ids and the plan ends of their curves); read only.</summary>
        private long Signature()
        {
            EntityManager em = EntityManager;
            unchecked
            {
                long h = 17;
                using (NativeArray<Entity> nodes = m_Query.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity node in nodes)
                    {
                        h = h * 31 + node.Index; h = h * 31 + node.Version;
                        if (!em.HasBuffer<SubLane>(node)) continue;
                        DynamicBuffer<SubLane> sl = em.GetBuffer<SubLane>(node, true);
                        for (int i = 0; i < sl.Length; i++)
                        {
                            Entity lane = sl[i].m_SubLane;
                            h = h * 31 + lane.Index; h = h * 31 + lane.Version;
                            if (!em.Exists(lane) || !em.HasComponent<Curve>(lane)) continue;
                            Bezier4x3 b = em.GetComponentData<Curve>(lane).m_Bezier;
                            h = h * 31 + (long)Math.Round(b.a.x * 100.0); h = h * 31 + (long)Math.Round(b.a.z * 100.0);
                            h = h * 31 + (long)Math.Round(b.d.x * 100.0); h = h * 31 + (long)Math.Round(b.d.z * 100.0);
                        }
                    }
                }
                return h;
            }
        }

        // ------------------------------------------------------------------ build (read only)

        /// <summary>Every zipper node: its marking lanes' ranges between merging source lanes (ZipDivider).</summary>
        private Dictionary<Entity, List<MarkingMask.Range>> Build()
        {
            EntityManager em = EntityManager;
            var result = new Dictionary<Entity, List<MarkingMask.Range>>();
            using (NativeArray<Entity> nodes = m_Query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity node in nodes)
                {
                    ZipperConnections.Build(em, node, m_Conns);
                    if (m_Conns.Count == 0 || !em.HasBuffer<SubLane>(node)) continue;
                    NodeLanes(em, node);
                    if (m_Markings.Count == 0 || m_CarCurves.Count < 2) continue;
                    foreach (ZipperConnection conn in m_Conns)
                    {
                        if (!conn.Active) continue;
                        m_SourceKeys.Clear();
                        foreach (ZipperSource s in conn.Sources) if (s.RealLane != Entity.Null) m_SourceKeys.Add(s.Key);
                        if (m_SourceKeys.Count < 2) continue;
                        m_Lanes.Clear();
                        for (int i = 0; i < m_CarCurves.Count; i++)
                        {
                            bool src = m_SourceKeys.Contains(m_LaneKeys[i]);
                            m_Lanes.Add(new ZipDivider.Lane(m_CarCurves[i], src, src ? (long)m_LaneKeys[i] : -1));
                        }
                        foreach (Entity mark in m_Markings)
                        {
                            List<MarkingMask.Range> r = ZipDivider.Ranges(ToCurve(em.GetComponentData<Curve>(mark).m_Bezier), m_Lanes);
                            if (r.Count == 0) continue;
                            result[mark] = result.TryGetValue(mark, out var had) ? MarkingMask.Union(new List<IList<MarkingMask.Range>> { had, r }) : r;
                        }
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// The node's car lanes (curves + start lane-end keys) and its marking lane candidates (secondary lanes with a curve;
        /// the hider keeps only decal-only marking prefabs and skips lanes cut by someone else).
        /// </summary>
        private void NodeLanes(EntityManager em, Entity node)
        {
            m_CarCurves.Clear();
            m_LaneKeys.Clear();
            m_Markings.Clear();
            DynamicBuffer<SubLane> subLanes = em.GetBuffer<SubLane>(node, true);
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity lane = subLanes[i].m_SubLane;
                if (!em.Exists(lane) || em.HasComponent<Deleted>(lane) || em.HasComponent<Temp>(lane) || !em.HasComponent<Curve>(lane)) continue;
                if (MergeGroups.IsCarLane(em, lane))
                {
                    m_CarCurves.Add(ToCurve(em.GetComponentData<Curve>(lane).m_Bezier));
                    m_LaneKeys.Add(MergeGroups.Key(em.GetComponentData<Lane>(lane).m_StartNode));
                }
                else if (em.HasComponent<Game.Net.SecondaryLane>(lane) && !em.HasComponent<Game.Net.CarLane>(lane))
                {
                    m_Markings.Add(lane);
                }
            }
        }

        private static MarkingMask.Curve ToCurve(Bezier4x3 b) =>
            new MarkingMask.Curve(new V3(b.a.x, b.a.y, b.a.z), new V3(b.b.x, b.b.y, b.b.z), new V3(b.c.x, b.c.y, b.c.z), new V3(b.d.x, b.d.y, b.d.z));
    }
}
