namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-065a (JR 1.8.1, performance only: every judgement as 1.8.0). The walker corridor REACH PREFILTER: a mouth key (an
    /// access lane) is left out of a walker's keys when its corridor cannot change the walker's judgement this update, so it is
    /// not built for that walker. The bound comes from the system's code (Systems/AccessClearSystem.cs):
    /// <list type="bullet">
    /// <item>Every mouth corridor point is added by AddPoint, which drops a point farther than <see cref="AccessCorridor.Reach"/>
    ///   (2-D) from the corridor centre At (MouthStatic.At, a point of the access lane's curve, so inside the 2-D box of its four
    ///   control points). A segment between two such points stays within Reach of At (a disc is convex).</item>
    /// <item>A point's half width is HalfAt = car half + <see cref="AccessCorridor.Margin"/> + off-tracking (at most
    ///   <see cref="AccessCorridor.MaxOffTrack"/>), car half = max(0.5, prefab width / 2) or <see cref="AccessCorridor.CarHalfWidth"/>:
    ///   at most <see cref="MaxHalf"/> of the largest car prefab half width.</item>
    /// <item>So Clearance(q) &gt;= dist(q, box) - Reach - MaxHalf (a segment on another level only raises it), and Entry is true only
    ///   when some route sample has Clearance &lt;= 0: every sample farther than <see cref="Radius"/> from the box = never entered.</item>
    /// <item>Not entered, the corridor can still decide through the car's stop span (CarStopSpan over the walker's current lane
    ///   overlaps with the car's lanes): <see cref="WayClear"/> over EVERY overlap of that lane (a superset of the car's lanes) says
    ///   JudgeWay returns None for it, so Merge leaves the walker's verdict as it was.</item>
    /// <item>An open corridor never decides (the tracked readout walker keeps every key: its rows list open corridors too).</item>
    /// </list>
    /// Pure C# (no Unity): the system and the offline model call the same code.
    /// </summary>
    public static class CorridorReach
    {
        /// <summary>Extra metres on the bound (float rounding of the samples; the bound itself is exact).</summary>
        public const float Slack = 1f;

        /// <summary>The largest half width a mouth corridor point can have, given the largest car prefab half width (NaN: +infinity, no drop).</summary>
        public static float MaxHalf(float maxPrefabHalf)
        {
            if (float.IsNaN(maxPrefabHalf)) return float.PositiveInfinity;
            float car = maxPrefabHalf > 0.5f ? maxPrefabHalf : 0.5f;
            if (car < AccessCorridor.CarHalfWidth) car = AccessCorridor.CarHalfWidth;
            return car + AccessCorridor.Margin + AccessCorridor.MaxOffTrack;
        }

        /// <summary>A route sample farther than this from the box around the corridor centre never meets the corridor (m).</summary>
        public static float Radius(float maxPrefabHalf) => AccessCorridor.Reach + MaxHalf(maxPrefabHalf) + Slack;

        /// <summary>Point (x, z) is farther than <paramref name="radius"/> from the box [minX, maxX] x [minZ, maxZ] (NaN in any input: false).</summary>
        public static bool Outside(float minX, float minZ, float maxX, float maxZ, float x, float z, float radius)
        {
            if (float.IsNaN(minX + minZ + maxX + maxZ + x + z)) return false;   // NaN (or +inf and -inf) anywhere: never outside
            float dx = x < minX ? minX - x : x > maxX ? x - maxX : 0f;
            float dz = z < minZ ? minZ - z : z > maxZ ? z - maxZ : 0f;
            float d2 = dx * dx + dz * dz;
            return d2 > radius * radius && radius >= 0f;
        }

        /// <summary>
        /// The car stop span of no corridor can decide: over every overlap of the walker's current lane, the walker stands in none
        /// (inNowAny false) and the nearest one ahead (nearestWay, route metres; +infinity none) is past
        /// <see cref="AccessCorridor.LookAhead"/> (JudgeWay: None), or there is none ahead at all when the walker is some car's own
        /// blocker (a car stopped for them: JudgeWay would say Inside for any span ahead).
        /// </summary>
        public static bool WayClear(bool inNowAny, float nearestWay, bool walkerIsBlocker)
        {
            if (inNowAny) return false;
            if (walkerIsBlocker) return !(nearestWay < float.PositiveInfinity);
            return !(nearestWay <= AccessCorridor.LookAhead);
        }

        /// <summary>A key is left out for this walker: a mouth key, not the tracked readout walker, and its corridor is open for
        /// sure (no curve) or beyond reach of every route sample with the stop spans clear.</summary>
        public static bool Drop(bool mouthKey, bool tracked, bool open, bool wayClear, bool beyond) =>
            mouthKey && !tracked && (open || (wayClear && beyond));

        /// <summary>
        /// JR-T-065a step 0: why an access lane's static route walk found no lane (MouthStatic.Route empty: the finder falls back to
        /// 1.6.9's feeding lane + box), by what is at the access lane's start node. Counted once per static read (distinct access lanes).
        /// </summary>
        public enum FallbackKind : byte
        {
            /// <summary>The start node's owner was not found next to the access lane's owner (NodeOwner: Null).</summary>
            StartLost = 0,
            /// <summary>Lanes end there, but only access lanes (an access lane fed by another access lane).</summary>
            AccessBefore = 1,
            /// <summary>Lanes end there, but none is a car lane (parking, connection or pedestrian lanes).</summary>
            NonCarBefore = 2,
            /// <summary>Nothing ends there; the start owner is a road edge.</summary>
            StartEdge = 3,
            /// <summary>Nothing ends there; the start owner is a net node.</summary>
            StartNode = 4,
            /// <summary>Nothing ends there; the start owner is something else (a building, an area, a lot).</summary>
            StartOther = 5,
        }

        /// <summary>The class from what the first predecessor scan saw.</summary>
        public static FallbackKind Classify(bool ownerFound, bool accessEnds, bool nonCarEnds, bool ownerEdge, bool ownerNode)
        {
            if (!ownerFound) return FallbackKind.StartLost;
            if (accessEnds) return FallbackKind.AccessBefore;
            if (nonCarEnds) return FallbackKind.NonCarBefore;
            if (ownerEdge) return FallbackKind.StartEdge;
            if (ownerNode) return FallbackKind.StartNode;
            return FallbackKind.StartOther;
        }

        /// <summary>The counter slot of a fallback class (<see cref="AccessClearCounts.FallbackStartLost"/> + kind).</summary>
        public static int Slot(FallbackKind k) => AccessClearCounts.FallbackStartLost + (int)k;
    }
}
