using System;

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
        /// <summary>Look-up distance (the old global "Plan the zip from"). JR-T-084 (1.12.0): per zipper connection; the hidden
        /// global setting is only the value for links saved before 1.12.0 and the default for newly drawn zippers.</summary>
        public const float PlanFromDefault = 120f, PlanFromMin = 50f, PlanFromMax = 250f, PlanFromStep = 10f;
        /// <summary>JR-T-084: per-connection distance between two merge arrows on one lane (m); whole metres.</summary>
        public const float ArrowIntervalDefault = 25f, ArrowIntervalMin = 10f, ArrowIntervalMax = 100f, ArrowIntervalStep = 5f;
        /// <summary>JR-T-084: the fine step (Shift) of both per-connection fields (m).</summary>
        public const float FineStep = 1f;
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

        /// <summary>JR-T-084: a per-connection look-up distance as stored: clamped, whole metres.</summary>
        public static float LookAhead(float v) => (float)Math.Round(Clamp(v, PlanFromMin, PlanFromMax, PlanFromDefault));
        /// <summary>JR-T-084: a per-connection arrow interval as stored: clamped, whole metres.</summary>
        public static float ArrowInterval(float v) => (float)Math.Round(Clamp(v, ArrowIntervalMin, ArrowIntervalMax, ArrowIntervalDefault));

        /// <summary>Metres to the record's decimetres (clamped to ushort; 0 stays "not set" only for 0 m).</summary>
        public static ushort ToDm(float metres)
        {
            if (float.IsNaN(metres) || metres <= 0f) return 0;
            double dm = Math.Round(metres * 10.0);
            return dm >= ushort.MaxValue ? ushort.MaxValue : (ushort)dm;
        }

        public static float FromDm(ushort dm) => dm / 10f;

        /// <summary>The look-up distance a link uses: its own when set, else <paramref name="migration"/> (the hidden global
        /// setting, the pre-1.12.0 value), clamped to the range either way.</summary>
        public static float EffectiveLookAhead(ushort dm, float migration) => LookAhead(dm == 0 ? migration : FromDm(dm));

        /// <summary>The arrow interval a link uses: its own when set, else the 1.11.x constant 25 m.</summary>
        public static float EffectiveArrowInterval(ushort dm) => ArrowInterval(dm == 0 ? ArrowIntervalDefault : FromDm(dm));

        /// <summary>
        /// JR-T-084 UI step: <paramref name="v"/> moved by <paramref name="direction"/> (+1 up / -1 down) steps of
        /// <paramref name="step"/> (Shift: <see cref="FineStep"/>), snapped to that step's grid first (so 123 up by 10 is
        /// 130, down 120), then clamped.
        /// </summary>
        public static float Step(float v, int direction, float step, float min, float max)
        {
            if (direction == 0 || step <= 0f) return Clamp(v, min, max, min);
            double grid = direction > 0 ? Math.Floor(v / step + 1e-4) : Math.Ceiling(v / step - 1e-4);
            double next = (grid + direction) * step;
            return Clamp((float)Math.Round(next), min, max, min);
        }

        /// <summary>The panel's look-up distance step: 10 m, <paramref name="fine"/> (Shift) 1 m, within 50-250 m.</summary>
        public static float StepLookAhead(float v, int direction, bool fine) =>
            Step(LookAhead(v), direction, fine ? FineStep : PlanFromStep, PlanFromMin, PlanFromMax);

        /// <summary>The panel's arrow interval step: 5 m, <paramref name="fine"/> (Shift) 1 m, within 10-100 m.</summary>
        public static float StepArrowInterval(float v, int direction, bool fine) =>
            Step(ArrowInterval(v), direction, fine ? FineStep : ArrowIntervalStep, ArrowIntervalMin, ArrowIntervalMax);
    }
}
