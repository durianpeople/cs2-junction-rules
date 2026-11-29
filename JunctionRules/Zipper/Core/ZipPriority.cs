namespace JunctionRules.Zipper
{
    /// <summary>
    /// The zipper's turn-taking inside Junction Rules' driving copy (S2-61, JRCarLaneSpeedIterator.CheckOverlappingLanes),
    /// game-independent (unit-tested). It only acts on an overlap between two source lanes of one active zipper group,
    /// and only for a car the planner gave a verdict. It replaces the stock merge delta (LaneOverlap.m_PriorityDelta, the
    /// copy's num9) by the zipper's, exactly what ZipperMerge 0.4 did by writing that field, but without writing it:
    /// on my turn the delta is -1 (the other lane counts as lower priority), not my turn it is +1 (I yield). Stock rules
    /// kept: a traffic light or level crossing (the copy's signal override, num8 != 0) always wins and the zipper leaves
    /// the priority alone; a car already asking for space (requestSpace: it is inside the merge) never takes a positive
    /// delta (stock CheckOverlappingLanes zeroes those too).
    /// </summary>
    public static class ZipPriority
    {
        public const byte KindNone = 0;
        public const byte KindMyTurn = 1;
        public const byte KindYield = 2;

        /// <summary>The zipper's delta for a verdict kind (0 = none / leave stock).</summary>
        public static int Delta(byte kind, bool requestSpace)
        {
            if (kind == KindMyTurn) return -1;
            if (kind == KindYield) return requestSpace ? 0 : 1;
            return 0;
        }

        /// <summary>
        /// priority = the copy's num6 after the stock delta was taken off (num6 -= num9) and any rule ran (S2-13);
        /// stockDelta = that num9. Returns num6 with the stock delta swapped for the zipper's.
        /// </summary>
        public static int Adjust(int priority, byte kind, int signalOverride, int stockDelta, bool requestSpace)
        {
            if (signalOverride != 0 || (kind != KindMyTurn && kind != KindYield)) return priority;
            return priority + stockDelta - Delta(kind, requestSpace);
        }

        /// <summary>
        /// The overlap delta the stock "ease off" branch reads (CheckOverlappingLanes, after the reservation test: a
        /// positive delta brakes the car to half the limit), with the zipper's delta in place of the stock one between two
        /// linked source lanes, exactly as <see cref="Adjust"/> does on the main path: a signal override (num8 != 0) or no
        /// verdict leaves the stock delta. JR-T-067f (review F2).
        /// </summary>
        public static int EaseDelta(byte kind, int signalOverride, int stockDelta, bool requestSpace)
        {
            if (signalOverride != 0 || (kind != KindMyTurn && kind != KindYield)) return stockDelta;
            return Delta(kind, requestSpace);
        }
    }

    /// <summary>Ranges and defaults of the "Zipper merge" settings (unit-tested; read by the settings and the planner).</summary>
    public static class ZipperLimits
    {
        public const float PlanFromDefault = 120f, PlanFromMin = 50f, PlanFromMax = 250f, PlanFromStep = 10f;
        /// <summary>JR-T-068 (1.10.1): bumper-to-bumper gap (m) a follower is eased to behind the car ahead in merge order.
        /// JR-T-073 (owner 29 Nov): floor lowered from 2 m to 0.5 m (range 0.5-15 m, step 0.5).</summary>
        public const float MinGapDefault = 5f, MinGapMin = 0.5f, MinGapMax = 15f, MinGapStep = 0.5f;
        /// <summary>JR-T-068 (1.10.1): largest planned slow-down (m/s²) while easing a follower to its gap. JR-T-077d (owner
        /// approved 29 Nov, N1): "Strongest braking for merging", the ceiling of the necessary-speed planner's deceleration,
        /// below the 3 m/s² hard-brake line: default 2.5 (= ZipStock.FirmBrake), range 1-3. The key stays ZipperEasingRate.</summary>
        public const float EasingRateDefault = 2.5f, EasingRateMin = 1.0f, EasingRateMax = 3.0f, EasingRateStep = 0.1f;
        /// <summary>JR-T-077d: the 1.10.1-1.11.4 default "Easing rate"; a value saved before schema 3 equal to it was never chosen
        /// by the player and is migrated to the new default (ZipperSettingsMigration).</summary>
        public const float EasingRateOldDefault = 1.2f;
        public const float TimeoutDefault = 8f, TimeoutMin = 2f, TimeoutMax = 30f, TimeoutStep = 1f;

        public static float Clamp(float v, float min, float max, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return fallback;
            return v < min ? min : v > max ? max : v;
        }

        public static float PlanFrom(float v) => Clamp(v, PlanFromMin, PlanFromMax, PlanFromDefault);
        public static float MinGap(float v) => Clamp(v, MinGapMin, MinGapMax, MinGapDefault);
        public static float EasingRate(float v) => Clamp(v, EasingRateMin, EasingRateMax, EasingRateDefault);
        public static float Timeout(float v) => Clamp(v, TimeoutMin, TimeoutMax, TimeoutDefault);
    }
}
