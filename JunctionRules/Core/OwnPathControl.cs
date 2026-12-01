// JR-T-088 step 4b (owner's carry-on rule, 1 Dec 2026): what a junction (node) lane on another vehicle's OWN path holds
// for CarryOn. Pure, Burst-compatible: no allocations, no recursion.
namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-088 step 4b: the control a vehicle meets at the start of a node lane of its own path, as a CarryOn item kind.
    /// Signals first (red = Signal Stop, amber = Signal Amber, the game's protected "Go" = Signal Go: look past; the game's
    /// "Yield" green = a give-way it must make, case 12; no light shown = its turn / merge decides), then the lane's sign (Stop = StopLine, Yield = GiveWayExit), then the give-way it must make
    /// at a green or no-sign junction (case 12: turning across the oncoming flow for the traffic side, or merging into
    /// priority road traffic = GiveWayMust), else a plain junction (look past).
    /// </summary>
    public static class OwnPathControl
    {
        /// <summary>Game.Net.LaneSignalType.Yield (byte enum: None, Stop, SafeStop, Yield, Go; ArrivalTime mirrors it).</summary>
        public const int SignalYield = 3;
        /// <summary>Game.Net.LaneSignalType.Go (a protected green).</summary>
        public const int SignalGo = 4;

        /// <summary>
        /// The kind of control at a node lane. <paramref name="carLaneFlags"/> = Game.Net.CarLaneFlags;
        /// <paramref name="hasSignal"/> / <paramref name="signal"/> = its LaneSignal (LaneSignalType);
        /// <paramref name="mergeGivesWay"/> = a road merge overlap on the lane where this lane gives way (LaneOverlap
        /// m_PriorityDelta &gt; 0). Returns Signal (see <paramref name="state"/>), StopLine, GiveWayExit, GiveWayMust or Junction.
        /// </summary>
        public static CarryOnItemKind Classify(uint carLaneFlags, bool hasSignal, int signal, bool leftHandTraffic, bool mergeGivesWay, out CarryOnSignal state)
        {
            state = CarryOnSignal.Go;
            bool mustGiveWay = TurnAcross.IsTurnAcross(carLaneFlags, leftHandTraffic) || mergeGivesWay;
            if (hasSignal)
            {
                if (signal == WholePathRule.SignalStop) { state = CarryOnSignal.Stop; return CarryOnItemKind.Signal; }
                if (signal == WholePathRule.SignalSafeStop) { state = CarryOnSignal.Amber; return CarryOnItemKind.Signal; }
                if (signal == SignalYield) return CarryOnItemKind.GiveWayMust;    // green, give way (unprotected turn across)
                if (signal == SignalGo) return CarryOnItemKind.Signal;            // protected green: look past
                if (mustGiveWay) return CarryOnItemKind.GiveWayMust;              // no light shown for the lane (None)
                return CarryOnItemKind.Signal;
            }
            if ((carLaneFlags & TurnAcross.Stop) != 0) return CarryOnItemKind.StopLine;
            if ((carLaneFlags & TurnAcross.Yield) != 0) return CarryOnItemKind.GiveWayExit;
            if (mustGiveWay) return CarryOnItemKind.GiveWayMust;
            return CarryOnItemKind.Junction;
        }

        /// <summary>The item for <see cref="Classify"/>'s kind at <paramref name="at"/> (scan m along the vehicle's own path).</summary>
        public static CarryOnItem Item(CarryOnItemKind kind, CarryOnSignal state, float at)
        {
            CarryOnItem it = default;
            it.Kind = kind;
            it.State = state;
            it.Vehicle = -1;
            it.A = at;
            it.B = at;
            return it;
        }

        /// <summary>
        /// A road merge overlap where the lane gives way: LaneOverlap flags <paramref name="overlapFlags"/> (WholePathRule
        /// Merge* / Road mirrors) and <paramref name="priorityDelta"/> &gt; 0 (this lane yields, as JRRoundaboutEntry).
        /// </summary>
        public static bool MergeGivesWay(int overlapFlags, int priorityDelta) =>
            priorityDelta > 0 && (overlapFlags & WholePathRule.Road) != 0
            && (overlapFlags & (WholePathRule.MergeStart | WholePathRule.MergeEnd | WholePathRule.MergeMiddleStart | WholePathRule.MergeMiddleEnd)) != 0;
    }
}
