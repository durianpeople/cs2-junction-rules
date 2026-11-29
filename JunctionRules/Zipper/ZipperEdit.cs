using System.Collections.Generic;
using Unity.Entities;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// JR-T-081: one zipper link edit and its report, shared by the Ctrl+M tool (ZipperToolSystem.ToggleLink) and the API
    /// (JunctionRulesApi.ZipperAdd / ZipperRemove): the same store writes (ZipperStore), the same log line, the same
    /// result read from the saved state (ZipperConnections.Build) and the same texts (Core/ZipperApiLogic.cs
    /// ZipperMessages). Main thread only.
    /// </summary>
    internal static class ZipperEdit
    {
        /// <summary>Adds or removes the link source -> target at the node (ZipperStore); logs with the caller's prefix.</summary>
        internal static bool Apply(EntityManager em, Entity node, LaneEndId target, LaneEndId source, LinkToggle t, string who)
        {
            bool changed;
            if (t == LinkToggle.Remove)
            {
                changed = ZipperStore.RemoveLink(em, node, target, source);
                Mod.log.Info($"{who}: node {node.Index} link {source} -> {target} removed");
            }
            else
            {
                changed = ZipperStore.AddLinks(em, node, target, new[] { source }) > 0;
                Mod.log.Info($"{who}: node {node.Index} link {source} -> {target} added");
            }
            return changed;
        }

        /// <summary>The node's zipper connection into the target key from the saved state now, or null.</summary>
        internal static ZipperConnection ConnectionInto(EntityManager em, Entity node, ulong targetKey)
        {
            var conns = new List<ZipperConnection>();
            ZipperConnections.Build(em, node, conns);
            foreach (ZipperConnection x in conns) if (x.TargetKey == targetKey) return x;
            return null;
        }

        /// <summary>The tool's text after the edit (warn = shown as a warning), from the saved connection now.</summary>
        internal static string Message(LinkToggle t, ZipperConnection now, ulong sourceKey, out bool warn)
        {
            warn = false;
            if (t == LinkToggle.Remove) return ZipperMessages.AfterRemove(now != null, now != null && now.Active, now?.Matched ?? 0);
            bool real = false;
            if (now != null) foreach (ZipperSource s in now.Sources) if (s.Key == sourceKey) real = s.RealLane != Entity.Null;
            return ZipperMessages.AfterAdd(real, now != null && now.Active, now?.Matched ?? 0, out warn);
        }
    }
}
