using System;
using System.Collections.Generic;
using Unity.Entities;

namespace JunctionRules.Zipper
{
    /// <summary>A lane end at a junction: (edge, PathNode lane index, segment) of the edge lane's node-side anchor.</summary>
    internal struct LaneEndId : IEquatable<LaneEndId>
    {
        public Entity Edge;
        public byte Lane, Segment;

        public LaneEndId(Entity edge, byte lane, byte segment) { Edge = edge; Lane = lane; Segment = segment; }

        public bool Equals(LaneEndId o) => Edge == o.Edge && Lane == o.Lane && Segment == o.Segment;
        public override bool Equals(object obj) => obj is LaneEndId o && Equals(o);
        public override int GetHashCode() => Edge.GetHashCode() * 397 ^ (Lane << 8 | Segment);
        public override string ToString() => $"edge {Edge.Index} lane {Lane}/{Segment}";
    }

    /// <summary>
    /// The one place that adds or removes saved zipper links (our own buffer on the node, nothing else; never adds Updated,
    /// so the junction is not rebuilt by an edit). Main thread only.
    /// </summary>
    internal static class ZipperStore
    {
        /// <summary>Raised after links were added or removed, or a connection's values changed (JR-T-084).</summary>
        internal static event Action Changed;

        /// <summary>JR-T-084: counts every change (links or values); part of the arrow system's rebuild key.</summary>
        internal static int Revision { get; private set; }

        internal static int IndexOfLink(EntityManager em, Entity node, LaneEndId target, LaneEndId source)
        {
            if (!HasAny(em, node)) return -1;
            DynamicBuffer<ZipperLink> buf = em.GetBuffer<ZipperLink>(node, true);
            for (int i = 0; i < buf.Length; i++)
            {
                ZipperLink g = buf[i];
                if (g.SameTarget(target.Edge, target.Lane, target.Segment) && g.SameSource(source.Edge, source.Lane, source.Segment)) return i;
            }
            return -1;
        }

        internal static bool HasAny(EntityManager em, Entity node) =>
            node != Entity.Null && em.Exists(node) && em.HasBuffer<ZipperLink>(node);

        /// <summary>Adds links from each source into the target (existing ones are skipped). Returns how many were added.</summary>
        internal static int AddLinks(EntityManager em, Entity node, LaneEndId target, IReadOnlyList<LaneEndId> sources)
        {
            if (node == Entity.Null || !em.Exists(node)) return 0;
            int added = 0;
            // JR-T-084: a new link carries its connection's values (the first existing link's, even "not set" from an old
            // save, so the connection stays consistent); a new connection gets the defaults (the hidden global look-up
            // distance, 25 m arrows).
            ValuesFor(em, node, target, out ushort look, out ushort interval);
            for (int i = 0; i < sources.Count; i++)
            {
                if (IndexOfLink(em, node, target, sources[i]) >= 0) continue;
                if (!em.HasBuffer<ZipperLink>(node)) em.AddBuffer<ZipperLink>(node);
                em.GetBuffer<ZipperLink>(node).Add(new ZipperLink
                {
                    m_Edge = target.Edge, m_LaneIndex = target.Lane, m_Segment = target.Segment, m_HasSource = 1,
                    m_SourceEdge = sources[i].Edge, m_SourceLane = sources[i].Lane, m_SourceSegment = sources[i].Segment,
                    m_LookAheadDm = look, m_ArrowIntervalDm = interval,
                });
                added++;
            }
            if (added > 0) RaiseChanged();
            return added;
        }

        internal static bool RemoveLink(EntityManager em, Entity node, LaneEndId target, LaneEndId source)
        {
            int i = IndexOfLink(em, node, target, source);
            if (i < 0) return false;
            RemoveAt(em, node, i);
            RaiseChanged();
            return true;
        }

        /// <summary>Removes every link (and any old target-only record) into the target. Returns how many were removed.</summary>
        internal static int RemoveTarget(EntityManager em, Entity node, LaneEndId target)
        {
            if (!HasAny(em, node)) return 0;
            int removed = 0;
            DynamicBuffer<ZipperLink> buf = em.GetBuffer<ZipperLink>(node);
            for (int i = buf.Length - 1; i >= 0; i--)
            {
                if (!buf[i].SameTarget(target.Edge, target.Lane, target.Segment)) continue;
                buf.RemoveAt(i);
                removed++;
            }
            if (buf.Length == 0) em.RemoveComponent<ZipperLink>(node);
            if (removed > 0) RaiseChanged();
            return removed;
        }

        /// <summary>JR-T-084: the values a new link into the target gets: its connection's first link's, else the defaults.</summary>
        internal static void ValuesFor(EntityManager em, Entity node, LaneEndId target, out ushort look, out ushort interval)
        {
            if (HasAny(em, node))
            {
                DynamicBuffer<ZipperLink> buf = em.GetBuffer<ZipperLink>(node, true);
                for (int i = 0; i < buf.Length; i++)
                {
                    if (!buf[i].SameTarget(target.Edge, target.Lane, target.Segment)) continue;
                    look = buf[i].m_LookAheadDm;
                    interval = buf[i].m_ArrowIntervalDm;
                    return;
                }
            }
            look = ZipperLimits.ToDm(ZipperLimits.LookAhead(ZipperOptions.PlanFrom));
            interval = ZipperLimits.ToDm(ZipperLimits.ArrowIntervalDefault);
        }

        /// <summary>
        /// JR-T-084: writes the look-up distance and/or arrow interval (metres, null = keep) to every link into the target
        /// (clamped, whole metres). A value "not set" (an old save) that is kept stays not set. Returns false when the
        /// node has no link into the target. Raises Changed when anything changed (the planner and arrows rebuild).
        /// </summary>
        internal static bool SetValues(EntityManager em, Entity node, LaneEndId target, float? lookAhead, float? arrowInterval)
        {
            if (!HasAny(em, node)) return false;
            DynamicBuffer<ZipperLink> buf = em.GetBuffer<ZipperLink>(node);
            bool any = false, changed = false;
            ushort look = lookAhead.HasValue ? ZipperLimits.ToDm(ZipperLimits.LookAhead(lookAhead.Value)) : (ushort)0;
            ushort interval = arrowInterval.HasValue ? ZipperLimits.ToDm(ZipperLimits.ArrowInterval(arrowInterval.Value)) : (ushort)0;
            for (int i = 0; i < buf.Length; i++)
            {
                ZipperLink g = buf[i];
                if (!g.SameTarget(target.Edge, target.Lane, target.Segment)) continue;
                any = true;
                if (lookAhead.HasValue && g.m_LookAheadDm != look) { g.m_LookAheadDm = look; changed = true; }
                if (arrowInterval.HasValue && g.m_ArrowIntervalDm != interval) { g.m_ArrowIntervalDm = interval; changed = true; }
                buf[i] = g;
            }
            if (changed) RaiseChanged();
            return any;
        }

        /// <summary>
        /// JR-T-084: every connection on the node whose links store different values gets its first link's values on all
        /// of them (they are written together, so this only repairs a damaged save). Returns the links rewritten.
        /// </summary>
        internal static int RepairValues(EntityManager em, Entity node)
        {
            if (!HasAny(em, node)) return 0;
            DynamicBuffer<ZipperLink> buf = em.GetBuffer<ZipperLink>(node);
            int fixedLinks = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                ZipperLink first = buf[i];
                bool seenBefore = false;
                for (int k = 0; k < i; k++) if (buf[k].SameTarget(first.m_Edge, first.m_LaneIndex, first.m_Segment)) { seenBefore = true; break; }
                if (seenBefore) continue;
                for (int k = i + 1; k < buf.Length; k++)
                {
                    ZipperLink g = buf[k];
                    if (!g.SameTarget(first.m_Edge, first.m_LaneIndex, first.m_Segment)) continue;
                    if (g.m_LookAheadDm == first.m_LookAheadDm && g.m_ArrowIntervalDm == first.m_ArrowIntervalDm) continue;
                    g.m_LookAheadDm = first.m_LookAheadDm;
                    g.m_ArrowIntervalDm = first.m_ArrowIntervalDm;
                    buf[k] = g;
                    fixedLinks++;
                }
            }
            if (fixedLinks > 0) RaiseChanged();
            return fixedLinks;
        }

        /// <summary>Removes element i; the buffer itself goes when it is empty (the node is as before the mod).</summary>
        internal static void RemoveAt(EntityManager em, Entity node, int i)
        {
            DynamicBuffer<ZipperLink> buf = em.GetBuffer<ZipperLink>(node);
            if (i < 0 || i >= buf.Length) return;
            buf.RemoveAt(i);
            if (buf.Length == 0) em.RemoveComponent<ZipperLink>(node);
        }

        private static void RaiseChanged()
        {
            Revision++;
            try { Changed?.Invoke(); }
            catch (Exception ex) { Mod.log.Error(ex, "zipper links: change notification failed"); }
        }
    }
}
