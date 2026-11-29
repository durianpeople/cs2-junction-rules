using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Net;
using Game.Pathfind;
using Unity.Entities;
using Unity.Mathematics;

namespace JunctionRules.Zipper
{
    /// <summary>One source of a zipper connection, resolved against the junction's real node lanes.</summary>
    internal struct ZipperSource
    {
        public LaneEndId Id;
        public ulong Key;
        /// <summary>The real node lane from this source into the target, or Entity.Null (broken).</summary>
        public Entity RealLane;
        public SourceState State;
    }

    /// <summary>
    /// A zipper connection at a node: the saved links with one target lane end, resolved against the node's real node
    /// lanes (stock or Traffic-made; the mod never creates lanes). Rules: Core/ConnectionLogic.cs.
    /// </summary>
    internal sealed class ZipperConnection
    {
        public Entity Node;
        public LaneEndId Target;
        public ulong TargetKey;
        public bool TargetPresent;
        public bool Active;
        public int Matched;
        public readonly List<ZipperSource> Sources = new List<ZipperSource>(4);
        /// <summary>JR-T-084: stored values (decimetres; 0 = not set, a link saved before 1.12.0): the first link's.</summary>
        public ushort LookAheadDm, ArrowIntervalDm;
        /// <summary>JR-T-084: a later link of this connection stores different values (repaired by ZipperStore.RepairValues).</summary>
        public bool ValuesDisagree;
        /// <summary>JR-T-084: the look-up distance the planner and the arrows use (m): its own, else the hidden global value.</summary>
        public float LookAhead => ZipperLimits.EffectiveLookAhead(LookAheadDm, ZipperOptions.PlanFrom);
        /// <summary>JR-T-084: the arrow interval (m): its own, else 25 m.</summary>
        public float ArrowInterval => ZipperLimits.EffectiveArrowInterval(ArrowIntervalDm);

        /// <summary>The real node lanes that take turns (matched sources, in record order); empty when inactive.</summary>
        public void ActiveLanes(List<Entity> result)
        {
            result.Clear();
            if (!Active) return;
            for (int i = 0; i < Sources.Count; i++) if (Sources[i].RealLane != Entity.Null) result.Add(Sources[i].RealLane);
        }

        public override string ToString() => $"zipper node {Node.Index} -> {Target}";
    }

    /// <summary>A car lane end at the node's side of a connected edge (tool connector dot).</summary>
    internal struct LaneEnd
    {
        public LaneEndId Id;
        public ulong Key;
        /// <summary>True: cars leave the edge into the node here (a source). False: cars enter the edge here (a target).</summary>
        public bool IsSource;
        public float3 Position;
        /// <summary>Unit direction of travel at the lane end.</summary>
        public float3 Direction;
    }

    /// <summary>Builds zipper connections and lane ends from stock data, main thread only.</summary>
    internal static class ZipperConnections
    {
        // scratch for Build (main thread only, not re-entrant)
        private static readonly List<Entity> s_Lanes = new List<Entity>(32);
        private static readonly List<LaneLink> s_Links = new List<LaneLink>(32);

        internal static ulong KeyOf(LaneEndId id) => MergeGroups.Key(new PathNode(id.Edge, id.Lane, id.Segment));

        internal static LaneEndId IdOf(EntityManager em, Entity node, ulong key) =>
            new LaneEndId(MergeGroups.ConnectedEdgeByIndex(em, node, MergeGroups.OwnerIndex(key)), (byte)(key & 0xFF), (byte)((key >> 8) & 0xFF));

        /// <summary>The node's real car lanes (entities and their end keys, same order).</summary>
        internal static void RealLanes(EntityManager em, Entity node, List<Entity> lanes, List<LaneLink> links)
        {
            lanes.Clear();
            links.Clear();
            if (node == Entity.Null || !em.Exists(node) || !em.HasBuffer<SubLane>(node)) return;
            DynamicBuffer<SubLane> subLanes = em.GetBuffer<SubLane>(node, true);
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity lane = subLanes[i].m_SubLane;
                if (!MergeGroups.IsCarLane(em, lane) || !em.HasBuffer<LaneOverlap>(lane)) continue;
                Lane l = em.GetComponentData<Lane>(lane);
                lanes.Add(lane);
                links.Add(new LaneLink(MergeGroups.Key(l.m_StartNode), MergeGroups.Key(l.m_EndNode)));
            }
        }

        private static bool EdgeAtNode(EntityManager em, Entity node, Entity edge) =>
            edge != Entity.Null && em.Exists(edge) && MergeGroups.ConnectedEdgeByIndex(em, node, edge.Index) == edge;

        /// <summary>All zipper connections saved on the node, resolved.</summary>
        internal static void Build(EntityManager em, Entity node, List<ZipperConnection> result)
        {
            result.Clear();
            if (!ZipperStore.HasAny(em, node)) return;
            List<Entity> lanes = s_Lanes;
            List<LaneLink> links = s_Links;
            RealLanes(em, node, lanes, links);
            DynamicBuffer<ZipperLink> recs = em.GetBuffer<ZipperLink>(node, true);
            for (int r = 0; r < recs.Length; r++)
            {
                ZipperLink g = recs[r];
                var target = new LaneEndId(g.m_Edge, g.m_LaneIndex, g.m_Segment);
                ZipperConnection c = null;
                for (int k = 0; k < result.Count; k++) if (result[k].Target.Equals(target)) { c = result[k]; break; }
                if (c == null)
                {
                    c = new ZipperConnection
                    {
                        Node = node, Target = target, TargetKey = KeyOf(target), TargetPresent = EdgeAtNode(em, node, g.m_Edge),
                        LookAheadDm = g.m_LookAheadDm, ArrowIntervalDm = g.m_ArrowIntervalDm,
                    };
                    result.Add(c);
                }
                else if (g.m_LookAheadDm != c.LookAheadDm || g.m_ArrowIntervalDm != c.ArrowIntervalDm) c.ValuesDisagree = true;   // first link wins
                if (g.HasSource)
                {
                    var id = new LaneEndId(g.m_SourceEdge, g.m_SourceLane, g.m_SourceSegment);
                    AddSource(c, id, KeyOf(id));
                }
                // a record without a source (old target-only format) is kept and drawn broken, never migrated
            }
            for (int k = 0; k < result.Count; k++) Resolve(em, node, result[k], lanes, links);
        }

        private static void AddSource(ZipperConnection c, LaneEndId id, ulong key)
        {
            for (int i = 0; i < c.Sources.Count; i++) if (c.Sources[i].Key == key) return;
            c.Sources.Add(new ZipperSource { Id = id, Key = key });
        }

        private static void Resolve(EntityManager em, Entity node, ZipperConnection c, List<Entity> lanes, List<LaneLink> links)
        {
            int matched = 0;
            for (int i = 0; i < c.Sources.Count; i++)
            {
                ZipperSource s = c.Sources[i];
                int li = c.TargetPresent && EdgeAtNode(em, node, s.Id.Edge) ? ConnectionLogic.FindLane(links, s.Key, c.TargetKey) : -1;
                s.RealLane = li >= 0 ? lanes[li] : Entity.Null;
                if (li >= 0) matched++;
                c.Sources[i] = s;
            }
            c.Matched = matched;
            c.Active = ConnectionLogic.IsActive(c.TargetPresent, matched);
            for (int i = 0; i < c.Sources.Count; i++)
            {
                ZipperSource s = c.Sources[i];
                s.State = ConnectionLogic.StateOf(s.RealLane != Entity.Null, c.Active);
                c.Sources[i] = s;
            }
        }

        /// <summary>Car lane ends at the node's side of each connected edge (Traffic's connector rule: EdgeLane.m_EdgeDelta
        /// at the node end; GenerateConnectorsSystem.GetNodeConnectors).</summary>
        internal static void FindLaneEnds(EntityManager em, Entity node, List<LaneEnd> result)
        {
            result.Clear();
            if (node == Entity.Null || !em.Exists(node) || !em.HasBuffer<ConnectedEdge>(node)) return;
            DynamicBuffer<ConnectedEdge> edges = em.GetBuffer<ConnectedEdge>(node, true);
            for (int e = 0; e < edges.Length; e++)
            {
                Entity edge = edges[e].m_Edge;
                if (!em.HasComponent<Game.Net.Edge>(edge) || !em.HasBuffer<SubLane>(edge)) continue;
                Game.Net.Edge ed = em.GetComponentData<Game.Net.Edge>(edge);
                if (ed.m_Start != node && ed.m_End != node) continue;   // connected in the middle, no lane ends here
                float atNode = ed.m_End == node ? 1f : 0f;
                DynamicBuffer<SubLane> subLanes = em.GetBuffer<SubLane>(edge, true);
                for (int i = 0; i < subLanes.Length; i++)
                {
                    Entity lane = subLanes[i].m_SubLane;
                    if (!em.HasComponent<EdgeLane>(lane) || em.HasComponent<SecondaryLane>(lane) || !MergeGroups.IsCarLane(em, lane)) continue;
                    float2 delta = em.GetComponentData<EdgeLane>(lane).m_EdgeDelta;
                    Lane l = em.GetComponentData<Lane>(lane);
                    Bezier4x3 c = em.GetComponentData<Curve>(lane).m_Bezier;
                    if (delta.y == atNode) Add(em, node, edge, result, MergeGroups.Key(l.m_EndNode), true, c.d, MathUtils.EndTangent(c));
                    if (delta.x == atNode) Add(em, node, edge, result, MergeGroups.Key(l.m_StartNode), false, c.a, MathUtils.StartTangent(c));
                }
            }
        }

        private static void Add(EntityManager em, Entity node, Entity edge, List<LaneEnd> result, ulong key, bool isSource, float3 pos, float3 tangent)
        {
            if (MergeGroups.OwnerIndex(key) != edge.Index) return;
            for (int i = 0; i < result.Count; i++) if (result[i].Key == key && result[i].IsSource == isSource) return;
            float3 dir = math.normalizesafe(tangent, new float3(0f, 0f, 1f));
            result.Add(new LaneEnd { Id = new LaneEndId(edge, (byte)(key & 0xFF), (byte)((key >> 8) & 0xFF)), Key = key, IsSource = isSource, Position = pos, Direction = dir });
        }

        /// <summary>The curve to draw for a source -> target: the real node lane when it exists, else a fitted curve.</summary>
        internal static bool CurveFor(EntityManager em, ZipperSource s, List<LaneEnd> ends, ulong targetKey, out Bezier4x3 curve)
        {
            if (s.RealLane != Entity.Null && em.Exists(s.RealLane) && em.HasComponent<Curve>(s.RealLane))
            {
                curve = em.GetComponentData<Curve>(s.RealLane).m_Bezier;
                return true;
            }
            curve = default;
            int si = -1, ti = -1;
            for (int i = 0; i < ends.Count; i++)
            {
                if (ends[i].IsSource && ends[i].Key == s.Key) si = i;
                else if (!ends[i].IsSource && ends[i].Key == targetKey) ti = i;
            }
            if (si < 0 || ti < 0) return false;
            curve = Fit(ends[si], ends[ti]);
            return true;
        }

        internal static Bezier4x3 Fit(LaneEnd from, LaneEnd to)
        {
            if (math.distance(from.Position.xz, to.Position.xz) < 0.5f) return NetUtils.StraightCurve(from.Position, to.Position);
            return NetUtils.FitCurve(from.Position, from.Direction, to.Direction, to.Position);
        }
    }
}
