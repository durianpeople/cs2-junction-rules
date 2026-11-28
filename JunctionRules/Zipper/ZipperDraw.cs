using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Rendering;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace JunctionRules.Zipper
{
    /// <summary>Shared drawing of zipper links (tool and city-wide overlay). Solid magenta = link of an active zipper (2 or more
    /// matched links into the target); thin dim magenta dashed = a link alone into its target (needs a second lane); dim red
    /// dashed = broken (the junction has no lane from that source into the target).</summary>
    internal static class ZipperDraw
    {
        internal static readonly Color kZipper = new Color(1f, 0.1f, 0.85f, 0.95f);
        internal static readonly Color kLone = new Color(1f, 0.1f, 0.85f, 0.5f);
        internal static readonly Color kBroken = new Color(0.85f, 0.12f, 0.12f, 0.6f);
        internal static readonly Color kRemove = new Color(1f, 0.4f, 0.2f, 1f);
        internal const float kWidth = 0.9f;
        internal const float kLoneWidth = 0.6f;
        internal const float kDash = 1.6f, kGap = 1.2f;

        /// <summary>Marker drawn at the junction centre for a zipper part that cannot be drawn (its edge was replaced or removed);
        /// clicking it in the tool removes that zipper (ZipperToolSystem, highlight -2).</summary>
        internal const int kMarker = -2;
        internal const float kMarkerSize = 3f;

        /// <summary>Lane ends are looked up only when a source needs a fitted curve (no real node lane).</summary>
        internal static void Connection(EntityManager em, OverlayRenderSystem.Buffer buffer, ZipperConnection c, List<LaneEnd> ends,
            bool endsReady, int highlight = -1)
        {
            bool missing = false;
            for (int i = 0; i < c.Sources.Count; i++)
            {
                ZipperSource s = c.Sources[i];
                if (s.RealLane == Entity.Null && !endsReady)
                {
                    ZipperConnections.FindLaneEnds(em, c.Node, ends);
                    endsReady = true;
                }
                if (!ZipperConnections.CurveFor(em, s, ends, c.TargetKey, out Bezier4x3 curve)) { missing = true; continue; }
                if (i == highlight) buffer.DrawCurve(kRemove, curve, kWidth * 1.5f, new float2(1f, 1f));
                else if (s.State == SourceState.Active) buffer.DrawCurve(kZipper, curve, kWidth, new float2(1f, 1f));
                else if (s.State == SourceState.Inactive) buffer.DrawDashedCurve(kLone, curve, kLoneWidth, kDash, kGap);
                else buffer.DrawDashedCurve(kBroken, curve, kWidth, kDash, kGap);
            }
            if (c.Sources.Count == 0) missing = true;   // a record without sources (old target-only format)
            if (missing && em.HasComponent<Game.Net.Node>(c.Node))
                buffer.DrawCircle(highlight == kMarker ? kRemove : kBroken, em.GetComponentData<Game.Net.Node>(c.Node).m_Position,
                    highlight == kMarker ? kMarkerSize * 1.2f : kMarkerSize);
        }

        /// <summary>True when some part of the connection has no curve to draw (the marker is shown).</summary>
        internal static bool HasMissing(EntityManager em, ZipperConnection c, List<LaneEnd> ends)
        {
            if (c.Sources.Count == 0) return true;
            for (int i = 0; i < c.Sources.Count; i++)
                if (!ZipperConnections.CurveFor(em, c.Sources[i], ends, c.TargetKey, out _)) return true;
            return false;
        }
    }
}
