using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// Lane helpers from stock data only, main thread. Stock merge rule (Game.Net/LaneOverlapSystem.cs 1219-1223):
    /// two lanes get MergeEnd overlaps when their Lane.m_EndNode PathNodes are equal. A node lane that enters an edge ends
    /// at that edge lane's node-side anchor PathNode(edge, composition lane index, segment 0|4) (Game.Net/LaneSystem.cs
    /// 2614-2619 anchors, 3852-3860 node lanes), so "node lanes of this node grouped by end PathNode, owner = a connected
    /// edge" is exactly the stock set of merging lanes, and (edge, lane index, segment) names the target lane.
    /// </summary>
    internal static class MergeGroups
    {
        /// <summary>PathNode bits without the curve position (PathNode.EqualsIgnoreCurvePos mask).</summary>
        private const ulong kIgnoreCurvePos = 0xFFFFFFFF8000FFFFul;

        internal static ulong Key(PathNode p) => UnsafeUtility.As<PathNode, ulong>(ref p) & kIgnoreCurvePos;

        internal static int OwnerIndex(ulong key) => (int)(uint)(key >> 32);

        /// <summary>A lane cars drive on that can take part in a stock merge (not a master lane, has overlaps).</summary>
        internal static bool IsCarLane(EntityManager em, Entity lane)
        {
            return em.HasComponent<Game.Net.CarLane>(lane) && em.HasComponent<Lane>(lane) && em.HasComponent<Curve>(lane)
                && !em.HasComponent<MasterLane>(lane);
        }

        internal static Entity ConnectedEdgeByIndex(EntityManager em, Entity node, int index)
        {
            if (!em.HasBuffer<ConnectedEdge>(node)) return Entity.Null;
            DynamicBuffer<ConnectedEdge> edges = em.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < edges.Length; i++)
            {
                if (edges[i].m_Edge.Index == index) return edges[i].m_Edge;
            }
            return Entity.Null;
        }

        /// <summary>
        /// Lanes that feed node lane <paramref name="source"/>: car lanes of the connected edge its start PathNode names
        /// whose Lane.m_EndNode equals its m_StartNode (the stock test, Game.Simulation/TrafficLightSystem CheckNextLane).
        /// </summary>
        internal static void Feeders(EntityManager em, Entity node, Entity source, List<Entity> feeders)
        {
            feeders.Clear();
            PathNode start = em.GetComponentData<Lane>(source).m_StartNode;
            Entity edge = ConnectedEdgeByIndex(em, node, OwnerIndex(Key(start)));
            if (edge == Entity.Null || !em.HasBuffer<SubLane>(edge)) return;
            DynamicBuffer<SubLane> subLanes = em.GetBuffer<SubLane>(edge, true);
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity lane = subLanes[i].m_SubLane;
                if (!IsCarLane(em, lane)) continue;
                if (em.GetComponentData<Lane>(lane).m_EndNode.Equals(start)) feeders.Add(lane);
            }
        }

        /// <summary>
        /// Lanes that feed <paramref name="lane"/> (car lanes whose Lane.m_EndNode equals its m_StartNode, the stock
        /// continuity test). A node lane starts at an edge lane's node-side anchor, so its feeders are lanes of the
        /// connected edge that anchor names (<see cref="Feeders"/>); an edge lane starts at its own anchor, which the node
        /// lanes of the edge's start or end node end at. <paramref name="startNode"/>: for an edge lane, the node those
        /// lanes belong to (its start node; Entity.Null when none or for a node lane).
        /// </summary>
        internal static void Predecessors(EntityManager em, Entity lane, List<Entity> result, out Entity startNode)
        {
            result.Clear();
            startNode = Entity.Null;
            if (!em.HasComponent<Owner>(lane)) return;
            Entity owner = em.GetComponentData<Owner>(lane).m_Owner;
            if (em.HasComponent<Node>(owner))
            {
                Feeders(em, owner, lane, result);
                return;
            }
            if (!em.HasComponent<Game.Net.Edge>(owner)) return;
            PathNode start = em.GetComponentData<Lane>(lane).m_StartNode;
            Game.Net.Edge edge = em.GetComponentData<Game.Net.Edge>(owner);
            if (AddEndingAt(em, edge.m_Start, start, result)) startNode = edge.m_Start;
            if (edge.m_End != edge.m_Start && AddEndingAt(em, edge.m_End, start, result)) startNode = edge.m_End;
        }

        internal static void Predecessors(EntityManager em, Entity lane, List<Entity> result) => Predecessors(em, lane, result, out _);

        private static bool AddEndingAt(EntityManager em, Entity owner, PathNode end, List<Entity> result)
        {
            if (owner == Entity.Null || !em.HasBuffer<SubLane>(owner)) return false;
            bool any = false;
            DynamicBuffer<SubLane> subLanes = em.GetBuffer<SubLane>(owner, true);
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity l = subLanes[i].m_SubLane;
                if (IsCarLane(em, l) && em.GetComponentData<Lane>(l).m_EndNode.Equals(end))
                {
                    result.Add(l);
                    any = true;
                }
            }
            return any;
        }

        /// <summary>
        /// JR-T-073 addendum D: a junction for the zipper zone (<see cref="ZipZone.IsJunction"/>): 3+ road edges
        /// (edges with Game.Net.Road; footpaths do not count), or traffic lights (the node's TrafficLights component, or
        /// any of its car lanes flagged CarLaneFlags.TrafficLights).
        /// </summary>
        internal static bool IsJunction(EntityManager em, Entity node)
        {
            if (node == Entity.Null || !em.Exists(node)) return false;
            int roads = 0;
            if (em.HasBuffer<ConnectedEdge>(node))
            {
                DynamicBuffer<ConnectedEdge> edges = em.GetBuffer<ConnectedEdge>(node, true);
                for (int i = 0; i < edges.Length; i++) if (em.HasComponent<Road>(edges[i].m_Edge)) roads++;
            }
            bool signals = em.HasComponent<TrafficLights>(node);
            if (!signals && em.HasBuffer<SubLane>(node))
            {
                DynamicBuffer<SubLane> subLanes = em.GetBuffer<SubLane>(node, true);
                for (int i = 0; i < subLanes.Length && !signals; i++)
                {
                    Entity l = subLanes[i].m_SubLane;
                    if (em.HasComponent<Game.Net.CarLane>(l) && (em.GetComponentData<Game.Net.CarLane>(l).m_Flags & CarLaneFlags.TrafficLights) != 0)
                        signals = true;
                }
            }
            return ZipZone.IsJunction(roads, signals);
        }

        /// <summary>A lane upstream of a zipper source: cars on it reach the merge point after (1 - x) * Length + EndDistance metres.</summary>
        internal struct ScanLane
        {
            public Entity Lane;
            public float Length;
            /// <summary>Distance (m) from this lane's end to the merge point.</summary>
            public float EndDistance;
        }

        /// <summary>The game side of the zone walk (Core/ZipZone.cs).</summary>
        private sealed class Graph : IZoneGraph<Entity>
        {
            public EntityManager Em;
            public void Predecessors(Entity lane, List<Entity> result, out bool atJunction)
            {
                MergeGroups.Predecessors(Em, lane, result, out Entity startNode);
                atJunction = startNode != Entity.Null && IsJunction(Em, startNode);
            }
            public float Length(Entity lane) => Em.GetComponentData<Curve>(lane).m_Length;
        }

        private static readonly Graph s_Graph = new Graph();
        private static readonly List<ZoneLane<Entity>> s_Zone = new List<ZoneLane<Entity>>();
        private static readonly List<Entity> s_Feeders = new List<Entity>();

        /// <summary>
        /// The zipper zone of node lane <paramref name="source"/> (JR-T-073 addendum D, Core/ZipZone.Walk): its feeding
        /// lanes and the lanes upstream of them along its own road, through mid-road nodes, up to the first junction
        /// (<see cref="IsJunction"/>), that start less than <paramref name="limit"/> metres before its merge point
        /// (<paramref name="sourceEndDistance"/> = merge offset * source length). Breadth-first, each lane once, at most
        /// <paramref name="maxLanes"/> lanes. The planner scan and the merge arrows both use it. Main thread only.
        /// Returns the zone length (m): the farthest distance from the merge point the lanes found cover.
        /// </summary>
        internal static float WalkBack(EntityManager em, Entity node, Entity source, float sourceEndDistance, float limit,
            int maxLanes, List<ScanLane> result, List<Entity> temp)
        {
            result.Clear();
            Feeders(em, node, source, s_Feeders);
            s_Graph.Em = em;
            float reach = ZipZone.Walk(s_Graph, s_Feeders, source, sourceEndDistance, limit, maxLanes, s_Zone, temp);
            for (int i = 0; i < s_Zone.Count; i++)
                result.Add(new ScanLane { Lane = s_Zone[i].Lane, Length = s_Zone[i].Length, EndDistance = s_Zone[i].EndDistance });
            return reach;
        }

        /// <summary>
        /// Where on <paramref name="source"/> (curve offset 0..1) the merge with the other sources begins: the smallest
        /// m_ThisStart of its MergeEnd overlaps naming another source (stock: t.y = 1 for MergeEnd, t.x = where the
        /// curves meet, LaneOverlapSystem.cs 1341-1349). 0.5 with <paramref name="found"/> false when none is found yet
        /// (the overlaps are not built yet): the caller re-resolves on its next update.
        /// </summary>
        internal static float MergeStart(EntityManager em, Entity source, List<Entity> sources, out bool found)
        {
            found = false;
            if (!em.HasBuffer<LaneOverlap>(source)) return 0.5f;
            DynamicBuffer<LaneOverlap> overlaps = em.GetBuffer<LaneOverlap>(source, true);
            int best = 256;
            for (int i = 0; i < overlaps.Length; i++)
            {
                LaneOverlap o = overlaps[i];
                if ((o.m_Flags & OverlapFlags.MergeEnd) == 0 || !sources.Contains(o.m_Other)) continue;
                if (o.m_ThisStart < best) best = o.m_ThisStart;
            }
            found = best != 256;
            return found ? best / 255f : 0.5f;
        }
    }
}
