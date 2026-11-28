using System;
using System.Collections.Generic;

namespace JunctionRules.Core
{
    // 0.4.2-probe (JR-T-007b, owner 16 Nov 2026: "I want the Ctrl+Y highlight to look like [Traffic's Priorities Tool
    // hover], not the yellow blob"): the yellow box tool's hover is a thin outline of the box itself (the same outline the
    // paint uses: junction carriageway shape or entrance band), drawn with the game's overlay lines, like Traffic.
    //
    // What Traffic 0.2.13 does (decompile of the installed Traffic.dll, pdx_mods/80095_29, ilspycmd 8.2):
    // - Traffic.Rendering/OverlayRenderingHelpers.cs 12-179 DrawNodeOutline: for each connected edge, a straight
    //   OverlayRenderSystem.Buffer.DrawLine across the edge's mouth (line 168: EdgeGeometry segment m_Left.a/d to
    //   m_Right.a/d) and DrawCurve along the node slice's two outer curves (lines 171-172: EdgeNodeGeometry
    //   m_Left.m_Left and m_Right.m_Right; plus the inner pair on roundabouts, 173-177). Every call: outline colour =
    //   fill colour = the colour, outlineWidth 0, StyleFlags 0, the given lineWidth, roundness float2(1).
    // - Traffic.Rendering/ToolOverlaySystem.cs 912 (HighlightIntersectionJob): colour = Color.red when the action is
    //   blocked (ToolActionBlocked), Color.white for the hovered node (Temp entity: PriorityToolSystem.cs 211-221 makes a
    //   Temp EditIntersection under the cursor), else new Color(0, 0.83, 1) (cyan) for the selected node; offsetLength 0
    //   in the Priorities tool (EditPriorities), 2 m in the lane connector.
    // - ToolOverlaySystem.cs 1646: lineWidth = feedbackLinesWidth * 0.75; Traffic/ModSettings.cs 303: FeedbackOutlineWidth
    //   default 0.3 -> 0.225 m.
    // - Orange new Color(1, 0.65, 0) (ToolOverlaySystem.cs 833, 843): Traffic's warning outline when a click would reset
    //   something (forbidden turn / priorities / roundabout resets). Traffic has no "remove" colour; we use this one for
    //   "click removes the box" (a click that takes something away), white for "click adds".
    // Ours: the box outline (not the whole node area: the box is what the click adds), every ring segment one DrawLine
    // with Traffic's arguments.

    public static class BoxHover
    {
        /// <summary>Traffic's default hover line width: FeedbackOutlineWidth 0.3 x 0.75 (metres).</summary>
        public const float LineWidth = 0.225f;

        /// <summary>RGBA: white = click adds a box (Traffic's hover colour).</summary>
        public static readonly float[] AddColour = { 1f, 1f, 1f, 1f };

        /// <summary>RGBA: orange = the target has a box, click removes it (Traffic's warning outline colour).</summary>
        public static readonly float[] RemoveColour = { 1f, 0.65f, 0f, 1f };

        public static float[] Colour(bool hasBox) => hasBox ? RemoveColour : AddColour;

        /// <summary>
        /// 1.10.0 (JR-T-066b, owner 28 Nov 2026): RGBA red = no box can go here (hover still shows the junction, the
        /// tooltip says why, a click does nothing). Traffic's blocked-action colour (ToolOverlaySystem.cs 912: Color.red).
        /// </summary>
        public static readonly float[] NoBoxColour = { 1f, 0f, 0f, 1f };

        /// <summary>Radius (m) of the no-box marker when the junction's own outline is not known.</summary>
        public const double NoBoxMarkerRadius = 3.0;

        /// <summary>
        /// 1.10.0 (JR-T-066b): the no-box highlight: the convex hull (XZ, counter-clockwise) of the given points, e.g. each
        /// arm's two road-edge mouth points (BoxShapes.Junction). Non-finite points are skipped; Y is kept per point.
        /// Fewer than 3 distinct points (or a flat hull) = a NoBoxMarkerRadius circle around their mean (null if none).
        /// </summary>
        public static List<V3> NoBoxRing(IList<V3> points)
        {
            var pts = new List<V3>();
            if (points != null) foreach (V3 p in points) if (CarriagewayOutline.IsFinite(p)) pts.Add(p);
            if (pts.Count == 0) return null;
            pts.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Z.CompareTo(b.Z));
            var hull = new List<V3>();
            for (int pass = 0; pass < 2; pass++)
            {
                int start = hull.Count;
                for (int k = 0; k < pts.Count; k++)
                {
                    V3 p = pass == 0 ? pts[k] : pts[pts.Count - 1 - k];
                    while (hull.Count >= start + 2 && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 1e-9) hull.RemoveAt(hull.Count - 1);
                    hull.Add(p);
                }
                hull.RemoveAt(hull.Count - 1);
            }
            if (hull.Count >= 3 && Math.Abs(BoxPaintGeometry.SignedArea(hull)) > 0.5) return hull;
            double x = 0, y = 0, z = 0;
            foreach (V3 p in pts) { x += p.X; y += p.Y; z += p.Z; }
            return Circle(new V3(x / pts.Count, y / pts.Count, z / pts.Count), NoBoxMarkerRadius);
        }

        /// <summary>
        /// 1.9.1 (JR-T-066c F4): the hover's no-box highlight for a failed shape: its own hint ring, else a marker circle at
        /// its position, else null (nothing drawn; e.g. an exit whose road is gone has no position, and a circle at the
        /// default position would sit at the world origin). A non-finite position counts as none.
        /// </summary>
        public static List<V3> NoBoxHint(List<V3> hint, V3? position)
        {
            if (hint != null) return hint;
            if (!position.HasValue || !CarriagewayOutline.IsFinite(position.Value)) return null;
            return Circle(position.Value, NoBoxMarkerRadius);
        }

        /// <summary>A closed ring of n points (counter-clockwise in XZ) at radius r around c, all at c's height.</summary>
        public static List<V3> Circle(V3 c, double r, int n = 24)
        {
            var ring = new List<V3>(n);
            for (int i = 0; i < n; i++)
            {
                double a = 2 * Math.PI * i / n;
                ring.Add(new V3(c.X + r * Math.Cos(a), c.Y, c.Z + r * Math.Sin(a)));
            }
            return ring;
        }

        private static double Cross(V3 o, V3 a, V3 b) => (a.X - o.X) * (b.Z - o.Z) - (a.Z - o.Z) * (b.X - o.X);

        /// <summary>
        /// The closed ring as line segments (last point back to the first), skipping segments shorter than minLength and
        /// non-finite points. Empty for fewer than 2 usable points.
        /// </summary>
        public static List<(V3 A, V3 B)> Segments(IList<V3> ring, double minLength = 0.01)
        {
            var r = new List<(V3, V3)>();
            if (ring == null) return r;
            var pts = new List<V3>(ring.Count);
            foreach (V3 p in ring) if (CarriagewayOutline.IsFinite(p)) pts.Add(p);
            if (pts.Count < 2) return r;
            int n = pts.Count;
            for (int i = 0; i < n; i++)
            {
                V3 a = pts[i], b = pts[(i + 1) % n];
                if (n == 2 && i == 1) break;   // two points: one segment, not there and back
                if (V2.Distance(a.XZ, b.XZ) < minLength) continue;
                r.Add((a, b));
            }
            return r;
        }
    }
}
