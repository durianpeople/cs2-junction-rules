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
        /// <summary>Raised after links were added or removed.</summary>
        internal static event Action Changed;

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
            for (int i = 0; i < sources.Count; i++)
            {
                if (IndexOfLink(em, node, target, sources[i]) >= 0) continue;
                if (!em.HasBuffer<ZipperLink>(node)) em.AddBuffer<ZipperLink>(node);
                em.GetBuffer<ZipperLink>(node).Add(new ZipperLink
                {
                    m_Edge = target.Edge, m_LaneIndex = target.Lane, m_Segment = target.Segment, m_HasSource = 1,
                    m_SourceEdge = sources[i].Edge, m_SourceLane = sources[i].Lane, m_SourceSegment = sources[i].Segment,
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
            try { Changed?.Invoke(); }
            catch (Exception ex) { Mod.log.Error(ex, "zipper links: change notification failed"); }
        }
    }
}
