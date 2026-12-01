// JR-T-088 step 1 (characterisation only, no mod change): what 1.13.0 does with a vehicle whose own path leaves x's path
// (the Fernbrook / node 212067 right-turner). The room scan reads only x's own lanes (JRWholeJunction.HasRoomPast), so the
// turner counts as "queued through the box into x's exit" while it is still on a shared lane ahead of x (AheadFirst ->
// RoomScan.AddQueuedSeen), and not at all once it is on its own turn lane. These checks pin 1.13.0 so step 2 can flip them.
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static void JrT088CharacterisationTests()
        {
            float window = 8f;   // box line -> box far edge (rear positions are metres past the far edge)
            float v = 20f / 3.6f;
            // (a) turner still on x's approach lane, 4 m ahead of the box line, braking for its turn (two-update lights, 3 m/s2):
            RoomScan a = T63Scan(true);
            float stopA = StopPoint.Travel(v, true, 3f, 15f, StopPoint.DefaultWalkingPace);
            a.AddQueuedSeen(4.2f, -(window + 4f), stopA, 7, 1, VehicleTier.Tiers(false), default, 2f, v);
            a.FinishLookPast();
            Check(!a.HasRoom && a.Refusal == (byte)LookPastRefusal.FollowedStops,
                $"JR-T-088 item 4 (1.13.0): a braking turner ahead on the shared lane is read as stopping in x's exit (stop {stopA:0.0} m): no room, FollowedStops");
            // (b) same turner, not braking (carries on): could-stop candidate at rear + credit, no reason ahead -> x eases
            RoomScan b = T63Scan(true);
            b.AddQueuedSeen(4.2f, -(window + 4f), StopPoint.CarriesOn, 7, 1, VehicleTier.Tiers(false), default, 2f, v);
            b.FinishLookPast();
            Check(b.HasRoom && b.EaseShort,
                "JR-T-088 item 4 (1.13.0): a turner carrying on ahead on the shared lane is a could-stop candidate with no reason: room, but EaseShort (x eases)");
            // (c) once on its own turn lane it is never fed: clear box, nothing seen -> room, no ease
            RoomScan c = T63Scan(true);
            c.FinishLookPast();
            Check(c.HasRoom && !c.EaseShort, "JR-T-088 item 4 (1.13.0): a turner on its own lane is not read at all: room, no ease");

            // JR-T-088 step 3 (owner's carry-on rule): the same three with CarryOn deciding (RoomScan.CarryOnDecides, the job's
            // could-stop box room tests). (a) / (b): brake lights no longer refuse; the turner is judged by what is ahead of it.
            RoomScan a3 = T63Scan(true); a3.CarryOnDecides = true;
            a3.AddQueuedSeen(4.2f, -(window + 4f), stopA, 7, 1, VehicleTier.Tiers(false), default, 2f, v);
            a3.FinishLookPast();
            Check(a3.CarryOnRan && a3.CarryOnVerdict == CarryOnVerdict.Go && a3.HasRoom && !a3.EaseShort && a3.Refusal == 0,
                $"JR-T-088 step 3 (flips a): the braking turner with seen clear road ahead of it carries on: Go, room, no ease ({a3.CarryOnReason})");
            RoomScan b3 = T63Scan(true); b3.CarryOnDecides = true;
            b3.AddQueuedSeen(4.2f, -(window + 4f), StopPoint.CarriesOn, 7, 1, VehicleTier.Tiers(false), default, 2f, v);
            b3.FinishLookPast();
            Check(b3.CarryOnRan && b3.CarryOnVerdict == CarryOnVerdict.Go && b3.HasRoom && !b3.EaseShort,
                $"JR-T-088 step 3 (flips b): the turner carrying on with seen clear road ahead: Go, no ease (1.13.0 eased) ({b3.CarryOnReason})");
            RoomScan c3 = T63Scan(true); c3.CarryOnDecides = true;
            c3.FinishLookPast();
            Check(c3.CarryOnRan && c3.CarryOnVerdict == CarryOnVerdict.Go && c3.HasRoom && !c3.EaseShort,
                "JR-T-088 step 3 (c): nothing read: CarryOn runs and says Go, room, no ease");
        }
    }
}
