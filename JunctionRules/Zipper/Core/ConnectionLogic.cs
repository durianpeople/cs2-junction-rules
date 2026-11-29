using System.Collections.Generic;

namespace JunctionRules.Zipper
{
    /// <summary>A real node lane of the junction (stock or Traffic-made), by its lane end keys (masked PathNodes).</summary>
    public struct LaneLink
    {
        public ulong Start, End;
        public LaneLink(ulong start, ulong end) { Start = start; End = end; }
    }

    /// <summary>How one source of a zipper connection is drawn / used.</summary>
    public enum SourceState
    {
        /// <summary>A real node lane connects it into the target and the connection is active: it takes turns.</summary>
        Active,
        /// <summary>No real node lane connects it into the target (or the target is gone): ignored, drawn broken.</summary>
        Broken,
        /// <summary>A real node lane exists, but fewer than 2 sources match, so the connection is inactive: drawn broken.</summary>
        Inactive,
    }

    /// <summary>What a click on a target does to the link from the picked source.</summary>
    public enum LinkToggle { Add, Remove }

    /// <summary>
    /// Game-independent rules of a zipper connection (unit-tested). The mod never creates lanes: a connection takes effect
    /// only on the junction's real node lanes. Partial match: the connection is active on the sources that still have a
    /// real node lane into the target as long as at least 2 do; the others are drawn broken and left out of turn-taking.
    /// With fewer than 2 matching sources the whole connection is inactive (kept, drawn broken). Nothing is ever deleted
    /// automatically.
    /// </summary>
    public static class ConnectionLogic
    {
        public const int MinSources = 2;

        /// <summary>Index into <paramref name="lanes"/> of the first real lane from <paramref name="source"/> into
        /// <paramref name="target"/>, or -1.</summary>
        public static int FindLane(IReadOnlyList<LaneLink> lanes, ulong source, ulong target)
        {
            for (int i = 0; i < lanes.Count; i++)
                if (lanes[i].Start == source && lanes[i].End == target) return i;
            return -1;
        }

        /// <summary>Real lane per source (-1 = none); returns how many sources match.</summary>
        public static int Match(IReadOnlyList<LaneLink> lanes, IReadOnlyList<ulong> sources, ulong target, int[] laneForSource)
        {
            int matched = 0;
            for (int i = 0; i < sources.Count; i++)
            {
                laneForSource[i] = FindLane(lanes, sources[i], target);
                if (laneForSource[i] >= 0) matched++;
            }
            return matched;
        }

        public static bool IsActive(bool targetPresent, int matched) => targetPresent && matched >= MinSources;

        public static SourceState StateOf(bool matched, bool active) =>
            !matched ? SourceState.Broken : active ? SourceState.Active : SourceState.Inactive;

        /// <summary>
        /// Tool (Traffic-style toggle): a click on a target with a source picked adds the link source -> target when it is
        /// not saved, and removes it when it is. One link alone is saved too; it takes effect once 2 or more links into the
        /// same target match real lanes (IsActive).
        /// </summary>
        public static LinkToggle Toggle(IReadOnlyList<ulong> sourcesIntoTarget, ulong source) =>
            Contains(sourcesIntoTarget, source) ? LinkToggle.Remove : LinkToggle.Add;

        /// <summary>Tool hint: is the target's zipper active after the toggle? <paramref name="matched"/> = sources into the
        /// target with a real lane now; <paramref name="sourceMatched"/> = the toggled source has a real lane into it.</summary>
        public static bool ActiveAfter(bool targetPresent, int matched, bool sourceMatched, LinkToggle toggle)
        {
            int after = matched + (sourceMatched ? (toggle == LinkToggle.Add ? 1 : -1) : 0);
            return IsActive(targetPresent, after < 0 ? 0 : after);
        }

        /// <summary>
        /// JR-T-084: a connection's stored look-up distance and arrow interval (decimetres, 0 = not set) from its links in
        /// record order: the first link's values. Returns false when a later link carries different values (a repair
        /// writes the first link's values to all of them).
        /// </summary>
        public static bool ConnectionValues(IReadOnlyList<ushort> lookDm, IReadOnlyList<ushort> intervalDm, out ushort look, out ushort interval)
        {
            look = lookDm.Count > 0 ? lookDm[0] : (ushort)0;
            interval = intervalDm.Count > 0 ? intervalDm[0] : (ushort)0;
            for (int i = 1; i < lookDm.Count; i++) if (lookDm[i] != look) return false;
            for (int i = 1; i < intervalDm.Count; i++) if (intervalDm[i] != interval) return false;
            return true;
        }

        private static bool Contains(IReadOnlyList<ulong> list, ulong v)
        {
            for (int i = 0; i < list.Count; i++) if (list[i] == v) return true;
            return false;
        }
    }
}
