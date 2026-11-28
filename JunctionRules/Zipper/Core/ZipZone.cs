using System;
using System.Collections.Generic;

namespace JunctionRules.Zipper
{
    /// <summary>The lanes and junction test the zone walk needs, from the game (MergeGroups) or from a test graph.</summary>
    public interface IZoneGraph<T>
    {
        /// <summary>The lanes that feed <paramref name="lane"/> (lanes ending where it starts). <paramref name="atJunction"/>:
        /// <paramref name="lane"/> is a road lane whose start node is a junction (<see cref="ZipZone.IsJunction"/>); the walk
        /// then stops there and never takes those lanes.</summary>
        void Predecessors(T lane, List<T> result, out bool atJunction);

        /// <summary>The lane's length (m).</summary>
        float Length(T lane);
    }

    /// <summary>A lane upstream of a zipper source: cars on it reach the merge point after (1 - x) * Length + EndDistance metres.</summary>
    public struct ZoneLane<T>
    {
        public T Lane;
        public float Length;
        /// <summary>Distance (m) from this lane's end to the merge point.</summary>
        public float EndDistance;
    }

    /// <summary>
    /// JR-T-073 addendum D (1.11.1, owner 29 Nov): the zipper zone stops at the first upstream junction, game-independent
    /// (unit-tested). Owner rule: "the look ahead 120 m should only apply from the merge junction up to the beginning of the
    /// road segment, not spill over." Read as: up to the previous junction. Each source lane is walked back from the merge
    /// along its own road only:
    /// - through plain mid-road nodes (2 road edges, no traffic lights: the same road split into segments);
    /// - never across a junction (<see cref="IsJunction"/>: 3+ road edges, or traffic lights), even when that is shorter
    ///   than "Plan the zip from". This replaces the 1.10.0 walk that went one junction back.
    /// The one walk serves the planner scan (which cars are in the zone, so the merge order, the locks and feasibility),
    /// and the merge arrows (their spans come from it), so both always cover the same stretch.
    /// </summary>
    public static class ZipZone
    {
        /// <summary>A node where 3 or more road edges meet, or one with traffic lights.</summary>
        public static bool IsJunction(int roadEdges, bool signalised) => signalised || roadEdges >= 3;

        /// <summary>
        /// The lanes upstream of a source lane (<paramref name="feeders"/>: its feeding lanes; <paramref name="source"/> is
        /// never taken again) that start less than <paramref name="limit"/> metres before its merge point
        /// (<paramref name="sourceEndDistance"/> = merge offset * source length), breadth-first, each lane once, at most
        /// <paramref name="maxLanes"/>, stopping at the first junction (see the class notes). Returns the zone length (m):
        /// the farthest distance from the merge point the lanes cover, at most <paramref name="limit"/>.
        /// </summary>
        public static float Walk<T>(IZoneGraph<T> graph, IList<T> feeders, T source, float sourceEndDistance, float limit,
            int maxLanes, List<ZoneLane<T>> result, List<T> temp) where T : IEquatable<T>
        {
            result.Clear();
            float reach = sourceEndDistance;
            var frontier = new List<ZoneLane<T>>();
            for (int i = 0; i < feeders.Count; i++) frontier.Add(new ZoneLane<T> { Lane = feeders[i], EndDistance = sourceEndDistance });
            for (int q = 0; q < frontier.Count && result.Count < maxLanes; q++)
            {
                ZoneLane<T> s = frontier[q];
                if (s.EndDistance >= limit || s.Lane.Equals(source) || Contains(result, s.Lane)) continue;
                s.Length = graph.Length(s.Lane);
                result.Add(s);
                float startDist = s.EndDistance + s.Length;
                if (startDist > reach) reach = startDist;
                if (startDist >= limit) continue;
                graph.Predecessors(s.Lane, temp, out bool atJunction);
                if (atJunction) continue;   // the zone ends where this road meets the previous junction
                for (int i = 0; i < temp.Count; i++) frontier.Add(new ZoneLane<T> { Lane = temp[i], EndDistance = startDist });
            }
            return Math.Min(reach, limit);
        }

        private static bool Contains<T>(List<ZoneLane<T>> list, T lane) where T : IEquatable<T>
        {
            for (int i = 0; i < list.Count; i++) if (list[i].Lane.Equals(lane)) return true;
            return false;
        }
    }
}
