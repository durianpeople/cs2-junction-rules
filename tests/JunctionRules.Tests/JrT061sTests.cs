using System;
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-061s (owner addenda 1-4, 26 Nov 2026): vehicle size tiers decide sight shadows (Core VehicleTier), one rule in the
    /// sight module for every caller: B hides T from V only if tier(B) &gt;= tier(V) and tier(B) &gt;= tier(T); tier 0 never
    /// hides; A3 Large only = tier 3 only, All vehicles = tiers 1-3; every part (tractor, trailer) casts its own shadow.
    /// </summary>
    internal static partial class Program
    {
        private const byte T0 = VehicleTier.TwoWheeler, T1 = VehicleTier.Car, T2 = VehicleTier.Van, T3 = VehicleTier.Large;

        /// <summary>Live prefab data (cs2_prefab_components, 26 Nov 2026): SizeClass, width, length, height (m).</summary>
        private static void JrT061sMappingTests()
        {
            Check(VehicleTier.Of(0, false, 2.0047f, 1.4807f) == T1, "Car06 (Small, 2.00 x 4.55 x 1.48 m): tier 1");
            Check(VehicleTier.Of(0, false, 2.30f, 1.98f) == T2, "Van01 (personal van, Small, 1.98 m tall): tier 2");
            Check(VehicleTier.Of(0, false, 0.7122f, 1.2247f) == T0, "Motorbike01 (CarPrefab, Small, 0.71 m wide): tier 0");
            Check(VehicleTier.Of(0, true, 0.64f, 1.05f) == T0 && VehicleTier.Of(0, true, 0.50f, 1.09f) == T0,
                "Bicycle02 / ElectricScooter01 (BicyclePrefab: the Bicycle flag): tier 0");
            Check(VehicleTier.Of(0, true, 2f, 1.5f) == T0, "the bicycle flag alone is enough (isBicycle)");
            Check(VehicleTier.Of(2, false, 2.55f, 3.2f) == T3 && VehicleTier.Of(2, false, 2.53f, 3.4f) == T3,
                "SizeClass Large (Bus01, EU_TruckTractor01: today's A3 class): tier 3");
            Check(VehicleTier.Of(1, false, 2.1f, 2.6f) == T2, "SizeClass Medium (delivery van): tier 2");
            Check(VehicleTier.Of(1, false, 2.5f, 3.3f) == T3 && VehicleTier.Of(0, false, 2.5f, 3.0f) == T3,
                "3 m tall (snowplow, box lorry) is tier 3 whatever its SizeClass");
            Check(VehicleTier.Of(0, false, 2.2f, 2.4f) == T2 && VehicleTier.Of(0, false, 2.0f, 1.2f) == T1,
                "trailers by size: a tall enclosed trailer / caravan tier 2; a low open trailer tier 1");
            Check(VehicleTier.Of(3, false, 0f, 0f) == T1, "unknown sizes, SizeClass Undefined: tier 1");
            // the measured table (cs2_prefab_components, game 1.6.x, 26 Nov 2026): SizeClass, width, height
            Check(VehicleTier.Of(0, false, 2.22f, 1.93f) == T1 && VehicleTier.Of(0, false, 2.47f, 1.86f) == T1, "Car04 (1.93 m, the tallest car) and Car08: tier 1");
            Check(VehicleTier.Of(0, false, 2.76f, 2.81f) == T2 && VehicleTier.Of(0, false, 1.85f, 0.80f) == T1,
                "CamperTrailer01 (caravan, 9.6 m long, 2.81 m): tier 2, length never promotes; CarTrailer01 (open, 0.80 m): tier 1");
            Check(VehicleTier.Of(1, false, 2.77f, 2.84f) == T2 && VehicleTier.Of(1, false, 2.42f, 2.34f) == T2 && VehicleTier.Of(1, false, 2.13f, 1.89f) == T2,
                "NA_Ambulance01 (Medium, 9.1 m), EU_Ambulance01, Hearse01 (Medium): tier 2");
            Check(VehicleTier.Of(1, false, 3.03f, 3.89f) == T3 && VehicleTier.Of(1, false, 2.94f, 3.20f) == T3, "EU/NA_Snowplow01 (Medium, over 3 m tall): tier 3");
            Check(VehicleTier.Of(2, false, 2.46f, 1.20f) == T3 && VehicleTier.Of(2, false, 2.42f, 2.80f) == T3,
                "SizeClass Large always tier 3 (TruckTrailer02 flatbed 1.2 m, PrisonVan01 6.5 m)");
            Check(VehicleTier.Of(0, false, 1.96f, 1.58f) == T1 && VehicleTier.Of(0, false, 2.18f, 1.60f) == T1, "EU_PoliceVehicle01, Taxi01: tier 1");
            // the rule
            Check(VehicleTier.Hides(T2, T1, T1, true) && !VehicleTier.Hides(T2, T3, T1, true) && !VehicleTier.Hides(T1, T1, T2, true)
                && !VehicleTier.Hides(T0, T0, T0, true) && !VehicleTier.Hides(T2, T1, T1, false) && VehicleTier.Hides(T3, T3, T3, false)
                && !VehicleTier.Hides(VehicleTier.None, T1, T1, true),
                "rule: van hides car from car, nothing from a bus; car never hides a van; tier 0 / none never; Large only = tier 3 only");
            int bad = 0;
            for (int b = 0; b <= 3; b++) for (int v = 0; v <= 3; v++) for (int t = 0; t <= 3; t++) foreach (bool all in new[] { false, true })
                    {
                        bool want = b != 0 && b >= v && b >= t && (all || b == 3);
                        if (VehicleTier.Hides(b, v, t, all) != want) bad++;
                    }
            Check(bad == 0, $"rule: all 128 cases follow B >= V, B >= T, tier 0 never, A3 ({bad} wrong)");
            Check(VehicleTier.PartOf(VehicleTier.Pack(T2, T3)) == T2 && VehicleTier.WholeOf(VehicleTier.Pack(T2, T3)) == T3
                && VehicleTier.Tiers(true) == VehicleTier.Pack(T3, T3) && VehicleTier.Max(VehicleTier.None, T1) == T1 && VehicleTier.Max(T2, T1) == T2,
                "packing: part / whole tiers round-trip; the class flag = 3 / 3 or 1 / 1");
            SightView sv = SightView.Begin(100f, false);
            Check(sv.ViewerTier == T1 && !sv.LargeViewer, "a new view: a car viewer");
            sv.SetViewer(true);
            Check(sv.ViewerTier == T3, "SetViewer(large) = tier 3 (JR-T-055 addendum = the case viewer 3)");
            sv.SetViewerTier(VehicleTier.None);
            Check(sv.ViewerTier == T1, "unknown viewer = a car");
        }

        /// <summary>A view from (0, 0) facing north with the viewer's tier and A3.</summary>
        private static SightView TierView(byte viewer, bool allBlock)
        {
            SightView v = EyeAt(0f, 0f, allBlock: allBlock);
            v.SetViewerTier(viewer);
            return v;
        }

        /// <summary>The module, all three sources alike: the moving tree, kept footprints and give-way reads.</summary>
        private static bool TierSees(byte viewer, bool allBlock, (VehicleBox box, int index, byte tier)[] blockers, VehicleBox target, int targetIndex, byte targetTier, string what)
        {
            var noB = new BoxLines();
            var mv = ListMoving.Tiered(blockers);
            SightView a = TierView(viewer, allBlock);
            bool tree = a.Look(ref noB, ref mv, target, targetIndex, 1, targetTier, out _, out _) == SightView.Seen;
            SightView k = TierView(viewer, allBlock);
            var none = new ListMoving();
            foreach (var b in blockers) if (k.Blocks(b.tier)) k.AddBlocker(b.box, b.index, 1, b.tier);
            bool kept = k.Look(ref noB, ref none, target, targetIndex, 1, targetTier, out _, out _) == SightView.Seen;
            SightView g = TierView(viewer, allBlock);
            var mv2 = ListMoving.Tiered(blockers);
            bool gw = GiveWaySight.Reads(ref g, ref noB, ref mv2, target, targetIndex, 1, targetTier, 35f);
            Check(tree == kept && kept == gw, $"{what}: moving tree, kept footprints and give-way agree ({tree} / {kept} / {gw})");
            return tree;
        }

        private static void JrT061sRuleTests()
        {
            VehicleBox target = Veh(0f, 35f, 0f, 1f, 4.2f);
            VehicleBox bike = Veh(0f, 15f, 0f, 1f, 1.9f, 0.64f), moto = Veh(0f, 15f, 0f, 1f, 2.3f, 0.71f);
            VehicleBox car = Veh(0f, 15f, 0f, 1f, 4.5f), van = Veh(0f, 15f, 0f, 1f, 6f), bus = Veh(0f, 15f, 0f, 1f, 12f);
            // addendum 1: two-wheelers never hide
            Check(TierSees(T1, true, new[] { (bike, 5, T0) }, target, 9, T1, "car behind a bicycle (All vehicles)"), "a car behind a bicycle sees past it (All vehicles)");
            Check(TierSees(T3, true, new[] { (moto, 5, T0) }, target, 9, T1, "bus behind a motorbike"), "a bus behind a motorbike sees past it");
            Check(TierSees(T0, true, new[] { (moto, 5, T0) }, target, 9, T1, "bicycle behind a motorbike"), "a cyclist behind a motorbike sees past it");
            // addenda 2-3
            Check(TierSees(T1, true, new[] { (car, 5, T1) }, Veh(0f, 35f, 0f, 1f, 12f), 9, T3, "car viewer, car then bus"), "car viewer, car then bus ahead: the bus is seen");
            Check(!TierSees(T1, true, new[] { (bus, 5, T3) }, target, 9, T1, "car viewer, bus then car"), "car viewer, bus then car ahead: the car is hidden");
            Check(!TierSees(T1, false, new[] { (bus, 5, T3) }, target, 9, T1, "car viewer, bus then car, Large only"), "... and with Large only");
            Check(TierSees(T3, true, new[] { (car, 5, T1) }, target, 9, T1, "bus viewer behind a car"), "a bus behind a car sees past it");
            Check(!TierSees(T1, true, new[] { (car, 5, T1) }, target, 9, T1, "car / car / car"), "car / car / car: the middle car hides the far car (All vehicles)");
            Check(TierSees(T1, false, new[] { (car, 5, T1) }, target, 9, T1, "car / car / car, Large only"), "car / car / car with Large only: seen");
            Check(!TierSees(T1, true, new[] { (van, 5, T2) }, target, 9, T1, "van hides car from car"), "a van hides a car from a car (All vehicles)");
            Check(TierSees(T3, true, new[] { (van, 5, T2) }, target, 9, T1, "van, bus viewer"), "a van never hides from a bus");
            Check(TierSees(T1, false, new[] { (van, 5, T2) }, target, 9, T1, "van, Large only"), "a van hides nothing with Large only");
            Check(TierSees(T1, true, new[] { (car, 5, T1) }, Veh(0f, 35f, 0f, 1f, 6f), 9, T2, "car never hides a van"), "a car never hides a van");
            Check(!TierSees(T2, true, new[] { (van, 5, T2) }, Veh(0f, 35f, 0f, 1f, 6f), 9, T2, "van / van / van"), "van viewer: a van hides a van");
            Check(TierSees(T2, true, new[] { (car, 5, T1) }, target, 9, T1, "van viewer behind a car"), "a van driver sees past a car");
            // addendum 4: trailers. Car (z 9.5..14) towing a caravan (z 15..19.5, tier 2), both named by the car's controller 5
            VehicleBox towCar = Veh(0f, 11.75f, 0f, 1f, 4.5f), caravan = Veh(0f, 17.25f, 0f, 1f, 4.5f, 2.2f);
            var rig = new[] { (towCar, 5, T1), (caravan, 5, T2) };
            Check(!TierSees(T1, true, rig, target, 9, T1, "car viewer behind car + caravan"), "car viewer behind a car + caravan with a car beyond: the caravan hides it (All vehicles)");
            Check(TierSees(T3, true, rig, target, 9, T1, "bus viewer behind car + caravan"), "bus viewer behind the same: sees past");
            Check(TierSees(T1, false, rig, target, 9, T1, "car + caravan, Large only"), "car + caravan with Large only: hides nothing");
            // the target's tier is its whole vehicle's: a car towing a caravan behind a car is seen over it
            Check(TierSees(T1, true, new[] { (car, 5, T1) }, target, 9, T2, "target car + caravan behind a car"), "a car + caravan target (tier 2) is seen over a car");
            // own trailer: a part named by the viewer itself never hides anything (viewer = controller 1, eye's own layout)
            Check(TierSees(T1, true, new[] { (caravan, 1, T2), (Veh(0f, 25f, 0f, 1f, 4.5f, 2.2f), 1, T3) }, target, 9, T1, "own trailer"), "the viewer's own trailer never hides anything from itself");
            // the target's own parts never hide it
            Check(TierSees(T1, true, new[] { (caravan, 9, T2) }, target, 9, T1, "target's own trailer"), "a target's own trailer never hides it");
            // JR-T-061m (review F2): a trailer target (open, tier 1) behind its own lorry tractor (tier 3, controller 9) on the line.
            // Named by its own index (12, the old feeding / exit call) the tractor hid it; named by its controller (9, what
            // GiveWaySees now resolves) its own tractor never hides it, and it is judged at the whole vehicle's tier 3
            VehicleBox tractor = Veh(0f, 15f, 0f, 1f, 6f, 2.5f), flatbed = Veh(0f, 35f, 0f, 1f, 8f, 2.5f);
            Check(!TierSees(T1, true, new[] { (tractor, 9, T3) }, flatbed, 12, T1, "trailer named by itself"), "F2 before: a trailer named by its own index is hidden by its own tractor");
            Check(TierSees(T1, true, new[] { (tractor, 9, T3) }, flatbed, 9, T3, "trailer named by its controller"), "F2 after: a trailer named by its controller is never hidden by its own tractor");
            Check(TierSees(T1, true, new[] { (van, 5, T2) }, flatbed, 9, T3, "trailer whole tier behind a van"), "F2 after: a lorry's trailer (whole tier 3) is seen over a van");
            Check(!TierSees(T1, true, new[] { (van, 5, T2) }, flatbed, 12, T1, "trailer own tier behind a van"), "F2 before: judged at its own tier 1 the van hid it");
        }

        /// <summary>The box (RoomScan with the eye, and the no-eye path order): seen vehicles are judged as today.</summary>
        private static void JrT061sBoxTests()
        {
            // X behind the box: a vehicle ahead (rear 1 m past the window) that carries on, then a standing car right behind it
            RoomScan Box(byte viewer, bool all, byte aheadTier, float aheadLen, float aheadWidth, bool eye = true)
            {
                RoomScan r = EyeScan(viewer == T3 ? 12f : 4.2f, eye, all);
                r.Sight.SetViewerTier(viewer);
                VehicleBox ab = eye ? VehicleBox.At(0f, Window + 1f + 0.5f * aheadLen, 0f, 1f, -0.5f * aheadWidth, 0.5f * aheadWidth, -0.5f * aheadLen, 0.5f * aheadLen) : default;
                r.AddSeen(1f, aheadLen, 0f, 3, 1, StopPoint.CarriesOn, VehicleTier.Pack(aheadTier, aheadTier), ab);
                r.AddSeen(1f + aheadLen + 1f, 4.2f, 0f, 4, 1, 0f, VehicleTier.Pack(T1, T1), eye ? OnRoad(1f + aheadLen + 1f, 4.2f) : default);
                r.FinishLookPast();
                return r;
            }
            RoomScan bk = Box(T1, true, T0, 1.9f, 0.64f), cc = Box(T1, true, T1, 4.5f, 2.5f), bc = Box(T3, true, T1, 4.5f, 2.5f), vc = Box(T1, true, T2, 6f, 2.3f);
            Check(!bk.HasRoom && bk.BlockerIndex == 4 && bk.HiddenSeen == 0, "box (All vehicles): a car behind a bicycle sees the standing car past it (held)");
            Check(cc.HasRoom && cc.HiddenSeen == 1 && cc.OccluderIndex == 3, "box (All vehicles): a car behind a car does not see it (free)");
            Check(!bc.HasRoom && bc.BlockerIndex == 4, "box (All vehicles): a bus behind a car sees past it");
            Check(vc.HasRoom && vc.OccluderIndex == 3, "box (All vehicles): a van hides the car from a car");
            // path order (no eye): the same rule
            RoomScan pk = Box(T1, true, T0, 1.9f, 0.64f, false), pc = Box(T1, true, T1, 4.5f, 2.5f, false), pb = Box(T3, true, T2, 6f, 2.3f, false);
            Check(!pk.HasRoom && pk.BlockerIndex == 4 && pc.HasRoom && pc.HiddenSeen == 1 && !pb.HasRoom,
                "box, no eye (path order): a bicycle hides nothing, a car hides a car from a car, a van nothing from a bus");
            // path order: a later part of a higher tier takes over as the hider (car, then a van that carries on, then a standing van)
            RoomScan up = EyeScan(4.2f, false, true);
            up.Sight.SetViewerTier(T1);
            up.AddSeen(1f, 4.5f, 0f, 3, 1, StopPoint.CarriesOn, VehicleTier.Pack(T1, T1), default);
            up.AddSeen(6.5f, 6f, 0f, 4, 1, StopPoint.CarriesOn, VehicleTier.Pack(T2, T2), default);
            up.AddSeen(13.5f, 6f, 0f, 5, 1, 0f, VehicleTier.Pack(T2, T2), default);
            up.FinishLookPast();
            Check(up.HiddenSeen == 1 && up.HasRoom, $"box, no eye: the van behind a car is read, the van behind it is hidden by it (hidden {up.HiddenSeen}, room {up.HasRoom})");
            // a bicycle is still a vehicle in the box: a standing bicycle past the box takes the room (seen vehicles judged as today)
            RoomScan sb = EyeScan(4.2f, true, true);
            sb.AddSeen(1f, 1.9f, 0f, 7, 1, 0f, VehicleTier.Pack(T0, T0), VehicleBox.At(0f, Window + 1.95f, 0f, 1f, -0.32f, 0.32f, -0.95f, 0.95f));
            sb.FinishLookPast();
            RoomScan sc = EyeScan(4.2f, true, true);
            sc.AddSeen(1f, 1.9f, 0f, 7, 1, 0f, VehicleTier.Pack(T1, T1), VehicleBox.At(0f, Window + 1.95f, 0f, 1f, -0.32f, 0.32f, -0.95f, 0.95f));
            sc.FinishLookPast();
            Check(!sb.HasRoom && sb.BlockerIndex == 7 && sb.HasRoom == sc.HasRoom && sb.BlockerIndex == sc.BlockerIndex,
                "box: a standing bicycle still counts as a vehicle (holds the car exactly as a car there would)");
            // caravan: car (tier 1) + caravan (tier 2) ahead, one controller; a car beyond is hidden from a car, seen by a bus
            RoomScan Rig(byte viewer)
            {
                RoomScan r = EyeScan(viewer == T3 ? 12f : 4.2f, true, true);
                r.Sight.SetViewerTier(viewer);
                r.AddSeen(1f, 4.5f, 0f, 3, 1, StopPoint.CarriesOn, VehicleTier.Pack(T2, T2), VehicleBox.At(0f, Window + 3.25f, 0f, 1f, -1.1f, 1.1f, -2.25f, 2.25f));   // caravan (rear part first)
                r.AddSeen(6f, 4.5f, 0f, 3, 1, StopPoint.CarriesOn, VehicleTier.Pack(T1, T2), OnRoad(6f, 4.5f));                                                    // its car
                r.AddSeen(12f, 4.2f, 0f, 4, 1, 0f, VehicleTier.Pack(T1, T1), OnRoad(12f, 4.2f));
                r.FinishLookPast();
                return r;
            }
            RoomScan rc = Rig(T1), rb = Rig(T3);
            Check(rc.HasRoom && rc.OccluderIndex == 3 && !rb.HasRoom && rb.BlockerIndex == 4,
                "box: car viewer behind car + caravan does not see the car beyond (caravan hides it); a bus does");
        }

        /// <summary>
        /// Offline counts vs 1.6.9 (the class flag: tier 3 = SizeClass Large hides; All vehicles = every vehicle hides an ordinary
        /// viewer) on random scenes with a realistic mix (bicycles / motorbikes 10%, cars 55%, vans 20%, buses / lorries 15%;
        /// a quarter of the cars tow a caravan, tier 2): give-way reads (one blocker between eye and target) and box eye scans.
        /// </summary>
        private static void JrT061sNumbersTests()
        {
            byte Draw(Random r) { int k = r.Next(100); return k < 10 ? T0 : k < 65 ? T1 : k < 85 ? T2 : T3; }
            float Len(byte t, Random r) => t == T0 ? 2f : t == T1 ? 4.5f : t == T2 ? 6f : 12f;
            float Wid(byte t) => t == T0 ? 0.7f : 2.2f;
            foreach (bool all in new[] { false, true })
            {
                // give-way: 40000 scenes, eye at (0, 0) facing north, 1-3 vehicles between, a target 30-90 m away
                var r = new Random(6100 + (all ? 1 : 0));
                var noB = new BoxLines();
                int seenOld = 0, seenNew = 0, more = 0, less = 0;
                for (int i = 0; i < 40000; i++)
                {
                    byte viewer = Draw(r), tt = Draw(r);
                    int n = r.Next(1, 4);
                    var newB = new (VehicleBox, int, byte)[n];
                    var oldB = new (VehicleBox, int, bool)[n];
                    for (int k = 0; k < n; k++)
                    {
                        byte bt = Draw(r);
                        float z = 8f + (float)r.NextDouble() * 20f, x = (float)r.NextDouble() * 4f - 2f, l = Len(bt, r);
                        VehicleBox b = Veh(x, z, 0f, 1f, l, Wid(bt));
                        newB[k] = (b, 10 + k, bt);
                        oldB[k] = (b, 10 + k, bt == T3);
                    }
                    float tz = 30f + (float)r.NextDouble() * 60f, tx = (float)r.NextDouble() * 4f - 2f;
                    VehicleBox t = Veh(tx, tz, 0f, 1f, Len(tt, r), Wid(tt));
                    var mvNew = ListMoving.Tiered(newB);
                    var mvOld = ListMoving.Of(oldB);
                    SightView vn = TierView(viewer, all);
                    SightView vo = EyeAt(0f, 0f, allBlock: all); vo.SetViewer(viewer == T3);
                    // 1.6.9: the moving walk filtered by the class flag (ListMoving.Of: Large -> 3, else 1) and the viewer's class
                    bool sNew = vn.Look(ref noB, ref mvNew, t, 9, 1, tt, out _, out _) == SightView.Seen;
                    bool sOld = vo.Look(ref noB, ref mvOld, t, 9, 1, out _, out _) == SightView.Seen;
                    if (sNew) seenNew++;
                    if (sOld) seenOld++;
                    if (sNew && !sOld) more++;
                    if (!sNew && sOld) less++;
                }
                Console.WriteLine($"  JR-T-061s give-way reads, {(all ? "All vehicles" : "Large only")} (40000 scenes, 1-3 vehicles between, mixed sizes): seen 1.6.10 {seenOld}, tiers {seenNew}; newly seen {more}, newly hidden {less}");
                if (!all) Check(more == 0 && less == 0, "Large only: the tier rule reads exactly what 1.6.9 read (tier 3 = the large class)");
                else Check(less == 0 && more > 0, "All vehicles: the tier rule only lets drivers see more than 1.6.9 (never hides more)");

                // box: 20000 random eye scans, 1-8 vehicles past the box (some tows), verdict flips vs 1.6.9
                var rb = new Random(6200 + (all ? 1 : 0));
                int flips = 0, admit = 0, refuse = 0, hidOld = 0, hidNew = 0;
                for (int i = 0; i < 20000; i++)
                {
                    byte viewer = Draw(rb);
                    RoomScan sn = EyeScan(Len(viewer, rb), true, all), so = sn;
                    sn.Sight.SetViewerTier(viewer);
                    so.Sight.SetViewer(viewer == T3);
                    sn.SightLeft = so.SightLeft = 30f + (float)rb.NextDouble() * 70f;
                    float pos = (float)rb.NextDouble() * 10f - 2f;
                    int id = 20;
                    for (int k = rb.Next(1, 9); k > 0; k--)
                    {
                        byte bt = Draw(rb);
                        float l = Len(bt, rb), sp = (float)rb.NextDouble() * 10f, x = (float)rb.NextDouble() * 4f - 2f;
                        bool tow = bt == T1 && rb.Next(4) == 0;
                        byte whole = tow ? T2 : bt;
                        float stop = sp < 1f ? 0f : StopPoint.CarriesOn;
                        if (tow)
                        {
                            VehicleBox cb = VehicleBox.At(x, Window + pos + 2.25f, 0f, 1f, -1.1f, 1.1f, -2.25f, 2.25f);
                            sn.AddSeen(pos, 4.5f, 0f, id, 1, stop, VehicleTier.Pack(T2, whole), cb);
                            so.AddSeen(pos, 4.5f, 0f, id, 1, stop, false, cb);
                            pos += 5f;
                        }
                        VehicleBox vb = VehicleBox.At(x, Window + pos + 0.5f * l, 0f, 1f, -0.5f * Wid(bt), 0.5f * Wid(bt), -0.5f * l, 0.5f * l);
                        sn.AddSeen(pos, l, 0f, id, 1, stop, VehicleTier.Pack(bt, whole), vb);
                        so.AddSeen(pos, l, 0f, id, 1, stop, bt == T3, vb);
                        id++;
                        pos += l + 1f + (float)rb.NextDouble() * 8f;
                    }
                    sn.FinishLookPast(); so.FinishLookPast();
                    hidNew += sn.HiddenByVehicle; hidOld += so.HiddenByVehicle;
                    if (sn.HasRoom != so.HasRoom) { flips++; if (sn.HasRoom) admit++; else refuse++; }
                }
                Console.WriteLine($"  JR-T-061s box eye scans, {(all ? "All vehicles" : "Large only")} (20000 scans, 1-8 vehicles, mixed sizes, a quarter of the cars towing a caravan): hidden by a vehicle 1.6.10 {hidOld}, tiers {hidNew}; verdict flips {flips} (admits {admit}, refuses {refuse})");
                if (!all) Check(flips == 0 && hidNew == hidOld, "box, Large only: the same verdicts as 1.6.9");
                else Check(hidNew < hidOld, "box, All vehicles: fewer vehicles hidden than 1.6.9");
            }
        }

        private static void JrT061sRepoTests()
        {
            string root = RepoRoot();
            string sight = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRSight.cs"));
            string wj = File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            string core = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "Sight.cs"));
            Check(sight.Contains("if (PartTier(cd, g, Bicycles != null && Bicycles->HasComponent(item)) < MinTier) return;")
                && !sight.Contains("RoomScan.BlocksView"), "moving tree: each part filtered by its own tier against the rule's least tier");
            Check(sight.Contains("m_GwSight.SetViewerTier(PartTierOf(self));") && wj.Contains("scan.Sight.SetViewerTier(ViewerTier(self, ref prefabRefs, ref geometries, ref prefabCars));"),
                "the give-way view and the box view both take the viewer's size tier");
            Check(sight.Contains("GiveWaySight.Reads(ref m_GwSight, ref world.Buildings, ref world.Moving, box, target.Index, target.Version, targetTier, frontGap)")
                && wj.Contains("SightTiers(e, who, pr.m_Prefab, g, ref prefabCars, sight)") && wj.Contains("SightTiers(e, lw, pr.m_Prefab, g, ref prefabCars, sight)"),
                "give-way and box targets carry their whole vehicle's tier");
            int resolve = sight.IndexOf("m_SightControllers->TryGetComponent(target, out Controller tc) && tc.m_Controller != Entity.Null) target = tc.m_Controller;");
            int tierAt = sight.IndexOf("int targetTier = VehicleTier.Max(VehicleTierOf(target), PartTierOf(element));");
            Check(resolve > 0 && tierAt > resolve, "F2: GiveWaySees resolves the target's controller before its tier and exclusion (feeding / exit pass the lane object)");
            Check(nav.Contains("ref m_JRFrames, ref m_BicycleData, ref m_JRLayoutData);   // JR-T-061s: size tiers"), "copy: the bicycle flag and the layouts handed to the sight module");
            Check(!sight.Contains("EntityQuery") && !sight.Contains("ToEntityArray") && sight.Contains("int n = layout.Length < 8 ? layout.Length : 8;"),
                "performance: no prefab scans, component reads only; the layout read is bounded");
            Check(sight.Contains("=> VehicleTier.Of((int)cd.m_SizeClass, bicycle, g.m_Size.x, g.m_Size.y);"),
                "sizes from ObjectGeometryData.m_Size (the numbers the tier table was read from: width, height above ground)");
            Check(core.Contains("public static bool Hides(int blocker, int viewer, int target, bool allBlock)") && core.Contains("int minTier = VehicleTier.MinHider(ViewerTier, VehicleTier.AsTarget(targetTier), AllBlock);"),
                "one rule in Core (VehicleTier.Hides / MinHider) used by every line test");
            Check(set.Contains("bicycles, scooters and motorbikes never hide anything") && set.Contains("a vehicle's own trailer never hides anything from its driver")
                && set.Contains("Large vehicles only (default): only buses and big trucks hide anything"), "A3 option text describes the tier rule");
        }
    }
}
