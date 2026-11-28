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
        /// lanes of the edge's start or end node end at.
        /// </summary>
        internal static void Predecessors(EntityManager em, Entity lane, List<Entity> result)
        {
            result.Clear();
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
            AddEndingAt(em, edge.m_Start, start, result);
            if (edge.m_End != edge.m_Start) AddEndingAt(em, edge.m_End, start, result);
        }

        private static void AddEndingAt(EntityManager em, Entity owner, PathNode end, List<Entity> result)
        {
            if (owner == Entity.Null || !em.HasBuffer<SubLane>(owner)) return;
            DynamicBuffer<SubLane> subLanes = em.GetBuffer<SubLane>(owner, true);
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity l = subLanes[i].m_SubLane;
                if (IsCarLane(em, l) && em.GetComponentData<Lane>(l).m_EndNode.Equals(end)) result.Add(l);
            }
        }

        /// <summary>A lane upstream of a zipper source: cars on it reach the merge point after (1 - x) * Length + EndDistance metres.</summary>
        internal struct ScanLane
        {
            public Entity Lane;
            public float Length;
            /// <summary>Distance (m) from this lane's end to the merge point.</summary>
            public float EndDistance;
        }

        /// <summary>
        /// The lanes upstream of node lane <paramref name="source"/> that start less than <paramref name="limit"/> metres
        /// before its merge point (<paramref name="sourceEndDistance"/> = merge offset * source length): its feeding edge
        /// lanes, then the node lanes ending where those start (the previous junction), then their feeding edge lanes,
        /// and so on. Breadth-first, each lane once, at most <paramref name="maxLanes"/> lanes.
        /// Returns the farthest distance (m) from the merge point the lanes found cover.
        /// </summary>
        internal static float WalkBack(EntityManager em, Entity node, Entity source, float sourceEndDistance, float limit,
            int maxLanes, List<ScanLane> result, List<Entity> temp)
        {
            result.Clear();
            float reach = sourceEndDistance;
            Feeders(em, node, source, temp);
            var frontier = new List<ScanLane>();
            foreach (Entity f in temp) frontier.Add(new ScanLane { Lane = f, EndDistance = sourceEndDistance });
            for (int q = 0; q < frontier.Count && result.Count < maxLanes; q++)
            {
                ScanLane s = frontier[q];
                if (s.EndDistance >= limit || s.Lane == source || Contains(result, s.Lane)) continue;
                s.Length = em.GetComponentData<Curve>(s.Lane).m_Length;
                result.Add(s);
                float startDist = s.EndDistance + s.Length;
                if (startDist > reach) reach = startDist;
                if (startDist >= limit) continue;
                Predecessors(em, s.Lane, temp);
                foreach (Entity p in temp) frontier.Add(new ScanLane { Lane = p, EndDistance = startDist });
            }
            return System.Math.Min(reach, limit);
        }

        private static bool Contains(List<ScanLane> list, Entity lane)
        {
            for (int i = 0; i < list.Count; i++) if (list[i].Lane == lane) return true;
            return false;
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
