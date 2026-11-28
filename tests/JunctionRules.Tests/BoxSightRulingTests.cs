using System;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-022d / JR-T-040 (1.6.0, owner rule B + rulings 22 Nov 2026, binding): (1) every SEEN vehicle, any size, is judged
    /// like an ordinary car (no large-vehicle margin or guaranteed-travel credit); (B) vehicles block the view by straight-line
    /// geometry: a vehicle past the box is read only when the 2D segment from the driver's eye to its rear crosses no blocking
    /// vehicle's footprint (SizeClass Large, or every vehicle with "All vehicles"); (3) the end of the room relied on needs no
    /// sight test; (4) anything hidden, by a building or a blocking vehicle, is NOT READ AT ALL (no credit, no block, no hold).
    /// Driver position unknown: path order (everything after a blocking vehicle is not read).
    /// </summary>
    internal static partial class Program
    {
        /// <summary>
        /// The tests' building test: a list of building footprints (cx, cz, fx, fz, minX, maxX, minZ, maxZ each), tested with the
        /// same Core geometry as the job (SightLine.SightBlocked: a footprint containing the eye does not block). Counts queries.
        /// </summary>
        private struct BoxLines : ISightTest
        {
            public float[] Boxes;
            public int Queries;

            public bool LineClear(float ax, float az, float bx, float bz, float inset)
            {
                Queries++;
                for (int b = 0; Boxes != null && b + 7 < Boxes.Length; b += 8)
                    if (SightView.BuildingShadow(ax, az, bx, bz, Boxes[b], Boxes[b + 1], Boxes[b + 2], Boxes[b + 3], Boxes[b + 4], Boxes[b + 5], Boxes[b + 6], Boxes[b + 7], inset))
                        return false;
                return true;
            }
        }

        // The straight test road: the eye at (0, 0), the car's path runs north (+z); the window start (the box's far end) is at
        // z = Window, so a vehicle whose rear is r path metres past it has its rear at z = Window + r.
        private const float Window = 10f;

        /// <summary>A vehicle on the straight road: rear r past the window start, length len, width 2.5 m (x -1.25..1.25), facing north.</summary>
        private static VehicleBox OnRoad(float rear, float len, float x = 0f)
            => VehicleBox.At(x, Window + rear + 0.5f * len, 0f, 1f, -1.25f, 1.25f, -0.5f * len, 0.5f * len);

        private static RoomScan EyeScan(float vehicleLength, bool eye = true, bool allBlock = false)
        {
            RoomScan r = RoomScan.Begin(vehicleLength, 1f);
            r.FreeNow = true; r.LookPast = true; r.SightLeft = float.MaxValue;
            r.AllVehiclesBlock = allBlock;
            if (eye) r.SetEye(0f, 0f);
            return r;
        }

        private static void BoxSightOwnerRulingTests()
        {
            // ======== ruling 1 (owner, 22 Nov 2026): a seen large vehicle is judged like any car, by its own speed
            RoomScan Judge(bool large, float speed, float need, bool braking = false)
            {
                RoomScan r = EyeScan(need - 1f);
                // JR-T-055: braking = brake lights on, observed 3 m/s2 (under either class's braking rate)
                r.AddSeen(1f, 12f, speed, 3, 1, braking ? StopPoint.Travel(speed, true, 3f, large ? 13f : 15f) : StopPoint.Steady(speed), large, OnRoad(1f, 12f));
                r.FinishLookPast();
                return r;
            }
            RoomScan fastTruck = Judge(true, 12f, 17.5f), fastCar = Judge(false, 12f, 17.5f);
            RoomScan slowTruck = Judge(true, 2f, 5.2f, true), slowCar = Judge(false, 2f, 5.2f, true);
            Check(fastTruck.HasRoom && fastTruck.AdmittedByLookPast && fastCar.HasRoom && fastTruck.HiddenSeen == 0,
                "ruling 1: a fast lorry past the box carries on exactly as a fast car (no margin, no guaranteed-travel cap): an artic goes behind it");
            Check(!slowTruck.HasRoom && slowTruck.BlockerIndex == 3 && !slowCar.HasRoom && slowCar.BlockerIndex == 3,
                "ruling 1 / JR-T-055: a lorry braking to a stop as a car (held at its stop point, naming it)");
            RoomScan crawlTruck = Judge(true, 2f, 5.2f);
            Check(crawlTruck.HasRoom, "JR-T-055: a lorry at 2 m/s not braking carries on (no clearly moving speed any more; 1.6.4: held)");

            // ======== rule B: straight road + truck ahead hides the queue behind it
            // X (a car, needs 5.2 + 1) behind a lorry 12 m long past the box (rear 1, moving 10 m/s); a car standing right behind
            // the lorry (rear 14): in a straight line behind the lorry -> not read -> X goes (owner accepts the misjudgement)
            RoomScan Straight(bool large, bool allBlock, bool eye)
            {
                RoomScan r = EyeScan(4.2f, eye, allBlock);
                r.Add(1f, 12f, 10f, 3, 1, 10f, large, OnRoad(1f, 12f));
                r.Add(14f, 4.2f, 0f, 4, 1, 0f, false, OnRoad(14f, 4.2f));
                r.ExtendPast(10f);   // the room X needs ends 15.2 m past the window start: behind the standing car's rear
                r.FinishLookPast();
                return r;
            }
            RoomScan hid = Straight(true, false, true), seen = Straight(false, false, true);
            Check(hid.HasRoom && hid.HiddenSeen == 1 && hid.HiddenByVehicle == 1 && hid.OccluderIndex == 3 && hid.Refusal == 0,
                "rule B: straight road, a lorry ahead hides the standing car behind it: not read (no hold), occluder named");
            Check(!seen.HasRoom && seen.BlockerIndex == 4 && seen.HiddenSeen == 0,
                "rule B: the same 12 m vehicle that does not block the view: the standing car is seen and holds X");
            // A3 "All vehicles": an ordinary car ahead on a straight hides too
            RoomScan allHide = Straight(false, true, true);
            Check(allHide.HasRoom && allHide.HiddenByVehicle == 1 && allHide.OccluderIndex == 3,
                "A3 All vehicles: a car ahead on a straight hides the vehicle behind it");
            // an offset lane: the lorry is in the next lane (x = 3.5), the car behind on X's lane is seen beside it
            RoomScan beside = EyeScan(4.2f);
            beside.Add(1f, 12f, 10f, 3, 1, 10f, true, OnRoad(1f, 12f, 3.5f));
            beside.Add(14f, 4.2f, 0f, 4, 1, 0f, false, OnRoad(14f, 4.2f));
            beside.ExtendPast(10f);
            beside.FinishLookPast();
            Check(!beside.HasRoom && beside.BlockerIndex == 4 && beside.HiddenSeen == 0, "rule B: a lorry beside the line of sight hides nothing");

            // ======== rule B: bend + truck ahead: the lead car beyond is seen
            // the road bends right after the lorry: the lead car stands at (15, 32) facing east (rear at x 12.9); the line from
            // the eye passes x 4.4..9.3 where the lorry is (z 11..23, x -1.25..1.25): clear -> seen -> it holds X
            RoomScan bend = EyeScan(4.2f);
            bend.Add(1f, 12f, 10f, 3, 1, 10f, true, OnRoad(1f, 12f));
            bend.Add(14f, 4.2f, 0f, 4, 1, 0f, false, VehicleBox.At(15f, 32f, 1f, 0f, -1.25f, 1.25f, -2.1f, 2.1f));
            bend.ExtendPast(10f);
            bend.FinishLookPast();
            Check(!bend.HasRoom && bend.BlockerIndex == 4 && bend.HiddenSeen == 0, "rule B: on a bend X sees past the lorry to the standing lead car (held by it)");

            // ======== rule B: an articulated vehicle never hides itself
            RoomScan artic = EyeScan(4.2f);
            artic.Add(1f, 9f, 10f, 5, 1, 10f, true, OnRoad(1f, 9f));     // trailer
            artic.Add(10.2f, 6f, 10f, 5, 1, 10f, true, OnRoad(10.2f, 6f)); // tractor (same controller), straight ahead of it
            artic.FinishLookPast();
            Check(artic.HiddenSeen == 0 && artic.ElementsJoined == 1 && artic.Blockers == 2, "rule B: the artic's tractor straight ahead of its trailer is not hidden by it (one object)");
            RoomScan articB = EyeScan(4.2f);
            articB.Add(1f, 9f, 10f, 5, 1, 10f, true, OnRoad(1f, 9f));
            articB.Add(14f, 6f, 10f, 5, 1, 10f, true, OnRoad(14f, 6f));    // not coupled (gap): read alone, still not hidden by itself
            Check(articB.HiddenSeen == 0 && articB.ElementsJoined == 0 && articB.Obstacles == 2, "rule B: elements of one vehicle never hide each other, coupled or not");

            // ======== item 2: the red stop line is seen behind a truck
            RoomScan Red(bool large)
            {
                RoomScan r = EyeScan(19f);
                r.Add(1f, 12f, 10f, 3, 1, 10f, large, OnRoad(1f, 12f));
                r.Add(30f, 0f, 0f, 0, 0);   // a red light's stop line 30 m past the window start (fixed obstacle)
                r.FinishLookPast();
                return r;
            }
            RoomScan redT = Red(true), redC = Red(false);
            Check(!redT.HasRoom && redT.HiddenSeen == 0 && !redC.HasRoom && redT.BlockerIndex == 0,
                "item 2: a red stop line behind a lorry is always seen (the lorry packs at it: 17 m left < 20 m needed)");

            // ======== ruling 3: the room relied on may end behind a truck or a building: no hold
            RoomScan endTruck = EyeScan(19f);
            endTruck.Add(1f, 12f, 10f, 3, 1, 10f, true, OnRoad(1f, 12f));
            endTruck.FinishLookPast();
            Check(endTruck.HasRoom && endTruck.AdmittedByLookPast && endTruck.Refusal == 0, "ruling 3: the room's end behind a lorry needs no sight: X goes");
            var allWalls = new BoxLines { Boxes = new[] { 0f, 30f, 0f, 1f, -20f, 20f, -2f, 2f } };   // a building across the road at z 28..32
            RoomScan endBuilding = EyeScan(30f);
            VehicleBox fast = OnRoad(1f, 4.2f);
            fast.BuildingHidden = endBuilding.BuildingHides(ref allWalls, fast);
            endBuilding.Add(1f, 4.2f, 10f, 3, 1, 10f, false, fast);
            endBuilding.FinishLookPast();
            Check(!fast.BuildingHidden && endBuilding.HasRoom && endBuilding.AdmittedByLookPast && allWalls.Queries == 1,
                "ruling 3: the room's end behind a building needs no sight test either (only the vehicle read is tested: one query)");

            // ======== ruling 4: buildings hide exactly as blocking vehicles do: not read, no hold
            var kiosk = new BoxLines { Boxes = new[] { 0f, 20f, 0f, 1f, -1f, 1f, -1f, 1f } };   // a kiosk on the line at z 19..21
            RoomScan Behind(bool building)
            {
                RoomScan r = EyeScan(4.2f);
                VehicleBox b = OnRoad(14f, 4.2f);
                if (building) b.BuildingHidden = r.BuildingHides(ref kiosk, b);
                r.Add(14f, 4.2f, 0f, 4, 1, 0f, false, b);   // standing car, rear 24 m from the eye
                r.ExtendPast(10f);
                r.FinishLookPast();
                return r;
            }
            RoomScan bHid = Behind(true), bSeen = Behind(false);
            Check(bHid.HasRoom && bHid.HiddenByBuilding == 1 && bHid.HiddenByVehicle == 0 && bHid.Refusal == 0 && bHid.Obstacles == 0,
                "ruling 4: a standing car hidden by a building is NOT READ (no credit, no block, no hold, no room taken)");
            Check(!bSeen.HasRoom && bSeen.BlockerIndex == 4, "ruling 4: without the building the standing car holds X");
            // a building-hidden vehicle takes no room either: the car behind it on the road is read where it is (room before it)
            RoomScan noRoom = EyeScan(4.2f);
            VehicleBox hb = OnRoad(10f, 4.2f); hb.BuildingHidden = true;
            noRoom.Add(10f, 4.2f, 0f, 4, 1, 0f, false, hb);
            noRoom.Add(20f, 4.2f, 0f, 6, 1, 0f, false, OnRoad(20f, 4.2f, 1.5f));
            noRoom.FinishLookPast();
            Check(noRoom.HasRoom && noRoom.MinRoomNow == 20f, "ruling 4: a hidden vehicle takes no room (the next one read counts from 20 m, not 20 - 5.2)");
            // one occlusion path: the building test is not asked for a vehicle already hidden by a vehicle (the job's order)
            RoomScan order = EyeScan(4.2f);
            order.Add(1f, 12f, 10f, 3, 1, 10f, true, OnRoad(1f, 12f));
            VehicleBox behindTruck = OnRoad(14f, 4.2f);
            bool vehHides = order.VehicleHides(behindTruck, 4, 1, out int occI, out _);
            Check(vehHides && occI == 3 && !order.VehicleHides(OnRoad(14f, 4.2f, 3.5f), 4, 1, out _, out _),
                "one occlusion path: VehicleHides names the lorry; a vehicle off the line is not hidden");

            // ======== queued vehicles block with their footprints (replaces JR-T-022f)
            RoomScan Queued(bool large, bool eye)
            {
                RoomScan r = EyeScan(4.2f, eye);
                r.AddQueued(12f, 10f, 5, 1, large, VehicleBox.At(0f, 7f, 0f, 1f, -1.25f, 1.25f, -5f, 5f));   // a lorry queued in the box (z 2..12)
                r.Add(8f, 4.2f, 0f, 7, 1, 0f, false, OnRoad(8f, 4.2f));
                r.ExtendPast(10f);
                r.FinishLookPast();
                return r;
            }
            RoomScan qL = Queued(true, true), qC = Queued(false, true), qPath = Queued(true, false);
            Check(qL.HasRoom && qL.HiddenByVehicle == 1 && qL.OccluderIndex == 5 && qL.Refusal == 0,
                "queued: a lorry queued ahead in the box hides the standing car behind it in a straight line");
            Check(!qC.HasRoom && qC.BlockerIndex == 7, "queued: a car queued ahead does not block the view (default): the standing car holds X");
            // JR-T-054 (1.6.4; 1.6.3 JR-T-042 held it): no eye, the moving queued lorry hides the standing car (path order): not read, X goes
            Check(qPath.HasRoom && qPath.HiddenByVehicle == 1 && qPath.OccluderIndex == 5, "queued, driver position unknown: path order, the moving queued lorry hides the standing car behind it (not read): X goes");
            Check(qL.LookPastOn, "queued: the look-past stays on with a lorry queued ahead (JR-T-022f removed)");

            // ======== no eye: the 1.5.0 path order for vehicles (no view-end test)
            RoomScan p = EyeScan(4.2f, false);
            p.Add(1f, 12f, 10f, 3, 1, 10f, true);
            p.Add(14f, 4.2f, 0f, 4, 1, 0f, false);
            p.Add(40f, 4.2f, 0f, 6, 1, 0f, false);
            p.FinishLookPast();
            // JR-T-054 (1.6.4; 1.6.3 JR-T-042 held it): X goes on the lorry's full carry-on; the two cars behind it are not read
            Check(p.HasRoom && p.AdmittedByLookPast && p.HiddenSeen == 2 && !p.HasEye, "no eye: path order, X goes on the moving lorry's carry-on; what it hides is not read");
            RoomScan p2 = EyeScan(4.2f, false);
            p2.Add(10f, 12f, 10f, 3, 1, 10f, true);   // the lorry 10 m past the box: standing there leaves the room
            p2.Add(23f, 4.2f, 0f, 4, 1, 0f, false);
            p2.Add(40f, 4.2f, 0f, 6, 1, 0f, false);
            p2.FinishLookPast();
            Check(p2.HasRoom && p2.HiddenSeen == 2 && p2.OccluderIndex == 3, "no eye: path order, every vehicle after a blocking one is not read");
            RoomScan pArtic = EyeScan(4.2f, false);
            pArtic.Add(10f, 9f, 10f, 5, 1, 10f, true);
            pArtic.Add(19.2f, 6f, 10f, 5, 1, 10f, true);
            Check(pArtic.HiddenSeen == 0 && pArtic.ElementsJoined == 1 && pArtic.HasRoom, "no eye: an artic never hides its own elements");

            // ======== the blocker buffer: at most 8; JR-T-045 (ruling 4): the NEAREST the eye kept (a nearer one replaces the farthest)
            RoomScan cap = EyeScan(4.2f);
            for (int i = 0; i < 10; i++) cap.AddQueued(12f, 10f, 10 + i, 1, true, VehicleBox.At(-30f + 6f * i, 5f, 0f, 1f, -1f, 1f, -1f, 1f));
            Check(cap.Blockers == RoomScan.MaxBlockers && RoomScan.MaxBlockers == 8, "blockers: at most 8 footprints kept per scan");
            RoomScan beyondCap = EyeScan(4.2f);
            for (int i = 0; i < 8; i++) beyondCap.AddQueued(4.2f, 10f, 10 + i, 1, true, VehicleBox.At(-30f, 5f + i, 0f, 1f, -1f, 1f, -0.4f, 0.4f));
            beyondCap.AddQueued(4.2f, 10f, 30, 1, true, VehicleBox.At(0f, 5f, 0f, 1f, -1.25f, 1.25f, -2f, 2f));   // the 9th: on the line, nearer than all
            Check(beyondCap.VehicleHides(OnRoad(14f, 4.2f), 4, 1, out int capOcc, out _) && capOcc == 30 && beyondCap.Blockers == 8 && beyondCap.Sight.BlockerCapHits == 1,
                "JR-T-045 blockers: a 9th blocking vehicle nearer the eye replaces the farthest kept (bounded: still 8; the cap hit counted)");
            RoomScan firstCap = EyeScan(4.2f);
            firstCap.Sight.KeepFirst = true;   // the 1.6.0-cap switch: the first 8 read are kept
            for (int i = 0; i < 8; i++) firstCap.AddQueued(4.2f, 10f, 10 + i, 1, true, VehicleBox.At(-30f, 5f + i, 0f, 1f, -1f, 1f, -0.4f, 0.4f));
            firstCap.AddQueued(4.2f, 10f, 30, 1, true, VehicleBox.At(0f, 5f, 0f, 1f, -1.25f, 1.25f, -2f, 2f));
            Check(!firstCap.VehicleHides(OnRoad(14f, 4.2f), 4, 1, out _, out _), "JR-T-045 switch KeepFirst (1.6.0-cap): a 9th blocking vehicle is not kept");
            RoomScan farCap = EyeScan(4.2f);
            for (int i = 0; i < 8; i++) farCap.AddQueued(4.2f, 10f, 10 + i, 1, true, VehicleBox.At(-3f, 5f + i, 0f, 1f, -1f, 1f, -0.4f, 0.4f));
            farCap.AddQueued(4.2f, 10f, 30, 1, true, VehicleBox.At(60f, 50f, 0f, 1f, -1.25f, 1.25f, -2f, 2f));   // the 9th: farther than all: refused
            Check(farCap.Blockers == 8 && farCap.Sight.BlockerCapHits == 1 && !farCap.VehicleHides(VehicleBox.At(80f, 90f, 0f, 1f, -1f, 1f, -2f, 2f), 4, 1, out _, out _),
                "JR-T-045 blockers: a 9th farther than every kept one is refused");

            // ======== setting off / lookPast off: no geometry at all
            RoomScan off = RoomScan.Begin(4.2f, 1f);
            off.FreeNow = true; off.SetEye(0f, 0f);
            off.Add(1f, 12f, 10f, 3, 1, 10f, true, OnRoad(1f, 12f));
            off.Add(14f, 4.2f, 0f, 4, 1, 0f, false, OnRoad(14f, 4.2f));
            Check(!off.HasRoom && off.HiddenSeen == 0, "look-past off: nothing is hidden (the 1.0.1 free-now scan)");

            // ======== geometry (unchanged Core SightLine)
            bool Hit(float ax, float az, float bx, float bz, float fx = 0f, float fz = 1f, float cx = 0f, float cz = 0f, float minX = -1f, float maxX = 1f, float minZ = -1f, float maxZ = 1f)
                => SightLine.SegmentHitsBox(ax, az, bx, bz, cx, cz, fx, fz, minX, maxX, minZ, maxZ);
            Check(Hit(-5f, 0f, 5f, 0f) && Hit(0f, -5f, 0f, 5f) && !Hit(-5f, 2f, 5f, 2f) && Hit(-5f, 1f, 5f, 1f) && !Hit(-5f, 0f, -2f, 0f) && Hit(-0.5f, 0f, 0.5f, 0f)
                && Hit(0f, 0f, 0f, 0f) && !Hit(3f, 3f, 3f, 3f) && Hit(-3f, -2.5f, 3f, 2.5f) && !Hit(-3f, 0f, 0f, 3f),
                "sight geometry: a segment through / along the edge / inside the box hits; one passing by, ending short or a point outside does not");
            float r45 = (float)Math.Sqrt(0.5);
            Check(Hit(-5f, 1.2f, 5f, 1.2f, r45, r45) && !Hit(0.9f, 0.9f, 3f, 3f, r45, r45) && Hit(0.9f, 0.9f, 3f, 3f) && !Hit(-5f, 1.2f, 5f, 1.2f),
                "sight geometry: the footprint turns with the object (45 degrees: its corner reaches 1.41 m, its side does not)");
            Check(Hit(0f, 0f, 20f, 0f, 0f, 1f, 10f, 0f, 0f, 4f, -1f, 1f) && !Hit(0f, 0f, 9f, 0f, 0f, 1f, 10f, 0f, 0f, 4f, -1f, 1f) && !Hit(0f, 0f, 20f, 0f, 0f, 0f, 10f, 3f, -1f, 1f, -1f, 1f),
                "sight geometry: off-centre bounds are placed by the object's position; a zero rotation axis is taken as unrotated");
            bool Blk(float ax, float az, float bx, float bz, float fx = 0f, float fz = 1f, float cx = 0f, float cz = 0f, float minX = -1f, float maxX = 1f, float minZ = -1f, float maxZ = 1f)
                => SightLine.SightBlocked(ax, az, bx, bz, cx, cz, fx, fz, minX, maxX, minZ, maxZ);
            Check(!Blk(0f, 0f, 5f, 0f) && !Blk(0.9f, 0.9f, 5f, 5f) && !Blk(1f, 0f, 5f, 0f) && !Blk(0f, 0f, 0f, 0f)
                && Blk(-5f, 0f, 5f, 0f) && Blk(-5f, 0f, 0f, 0f) && !Blk(-5f, 2f, 5f, 2f),
                "F2: the eye inside (or on the edge of) a footprint: that footprint does not block; from outside it blocks as before, also when the target is inside it");
            var rng = new Random(2219);
            int frameMismatch = 0, aabbMismatch = 0, aabbTrue = 0, eyeInBlocked = 0;
            for (int i = 0; i < 200000; i++)
            {
                float px = (float)(rng.NextDouble() * 40 - 20), pz = (float)(rng.NextDouble() * 40 - 20);
                float qx = (float)(rng.NextDouble() * 40 - 20), qz = (float)(rng.NextDouble() * 40 - 20);
                double ang = rng.NextDouble() * 2 * Math.PI;
                float fx = (float)Math.Sin(ang), fz = (float)Math.Cos(ang), cx = (float)(rng.NextDouble() * 10 - 5), cz = (float)(rng.NextDouble() * 10 - 5);
                float x0 = (float)(rng.NextDouble() * -8), x1 = (float)(rng.NextDouble() * 8), z0 = (float)(rng.NextDouble() * -8), z1 = (float)(rng.NextDouble() * 8);
                bool inside = SightLine.PointInBox(px, pz, cx, cz, fx, fz, x0, x1, z0, z1);
                if (inside != SightLine.SegmentHitsBox(px, pz, px, pz, cx, cz, fx, fz, x0, x1, z0, z1)) frameMismatch++;
                if (inside && SightLine.SightBlocked(px, pz, qx, qz, cx, cz, fx, fz, x0, x1, z0, z1)) eyeInBlocked++;
                bool a = SightLine.SegmentHitsAabb(px, pz, qx, qz, cx + x0, cx + x1, cz + z0, cz + z1);
                if (a) aabbTrue++;
                if (a != SightLine.SegmentHitsBox(px, pz, qx, qz, cx, cz, 0f, 1f, x0, x1, z0, z1)) aabbMismatch++;
            }
            Check(frameMismatch == 0 && eyeInBlocked == 0, $"F2: PointInBox uses SegmentHitsBox's frame (200000 random rotated boxes: {frameMismatch} mismatches); an eye inside never blocks ({eyeInBlocked})");
            Check(aabbMismatch <= 2 && aabbTrue > 20000, $"F5: SegmentHitsAabb = SegmentHitsBox unrotated (200000 cases, {aabbTrue} hits, {aabbMismatch} float-edge mismatches)");
            // VehicleBox.Rear: the middle of the rear edge in the same frame as SegmentHitsBox (rotated and off-centre)
            VehicleBox vr = VehicleBox.At(10f, 20f, 1f, 0f, -1f, 3f, -4f, 2f);   // facing east; local +x = (fz, -fx) = (0, -1)
            vr.Rear(out float rx, out float rz);
            Check(Math.Abs(rx - 6f) < 1e-4f && Math.Abs(rz - 19f) < 1e-4f && SightLine.PointInBox(rx, rz, 10f, 20f, 1f, 0f, -1f, 3f, -4f, 2f),
                "VehicleBox.Rear: rear edge middle, turned with the vehicle, on its own footprint");
            // F2 for vehicles: a car whose eye is inside a blocker's footprint (overlapping) is not blinded by it
            RoomScan inside2 = RoomScan.Begin(4.2f, 1f);
            inside2.FreeNow = true; inside2.LookPast = true; inside2.SightLeft = float.MaxValue; inside2.SetEye(0f, 3f);
            inside2.AddQueued(12f, 10f, 5, 1, true, VehicleBox.At(0f, 4f, 0f, 1f, -1.25f, 1.25f, -6f, 6f));
            Check(!inside2.VehicleHides(OnRoad(14f, 4.2f), 4, 1, out _, out _), "F2: a footprint holding the eye does not block (SightLine.SightBlocked)");

            // ======== the job wiring (source)
            string root = RepoRoot();
            string js = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRSight.cs"));
            string wj = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string nav = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            Check(js.Contains("Tree->Iterate(ref it);") && js.Contains("!Buildings->HasComponent(item)") && js.Contains("SightLine.SightBlocked(A.x, A.y, B.x, B.y, tr.m_Position.x, tr.m_Position.z, f.x, f.z,")
                && js.Contains("g.m_Bounds.min.x, g.m_Bounds.max.x, g.m_Bounds.min.z, g.m_Bounds.max.z") && js.Contains("public bool Intersect(QuadTreeBoundsXZ bounds) => !Hit && SightOnLine(bounds, A, B, Box);")
                && js.Contains("if (Hit || !SightOnLine(bounds, A, B, Box) || !Buildings->HasComponent(item)) return;")
                && js.Contains("&& SightLine.SegmentHitsAabb(a.x, a.y, b.x, b.y, c.min.x - pad, c.max.x + pad, c.min.z - pad, c.max.z + pad);")
                && js.Contains("public bool LineClear(float ax, float az, float bx, float bz, float inset)") && !js.Contains("if (!m_BoxLookPast) return;")
                && !js.Contains("FinishSight") && !js.Contains("NoteSpan"),
                "job: buildings from the static object search tree near the line only, Building entities only, footprint = prefab bounds placed by the Transform; one line test per vehicle read");
            Check(wj.Contains("if (hasEye) scan.SetEye(eye.x, eye.y);") && wj.Contains("m_SightEye = hasEye && m_SightLookups;")
                && wj.Contains("if (sight != null) scan.AddSeen(rear, MathUtils.Size(g.m_Bounds.z), credit, who.Index, who.Version, stop, tiers, in vb,")   // JR-T-061s: size tiers
                && wj.Contains("ref sight->Buildings, ref sight->Moving, fwd);") && !wj.Contains("scan.BuildingHides(") && !wj.Contains("scan.VehicleHides(")
                && wj.Contains("SightTiers(e, lw, pr.m_Prefab, g, ref prefabCars, sight), in qb, qCredit, qv);")
                && !wj.Contains("BuildingSightCheck") && !wj.Contains("GuaranteedTravel"),
                "job: the eye set on the scan, each vehicle past the box gets its footprint and the sight module decides at read time (JR-T-045: one Add with both sources); queued vehicles pass their footprints");
            Check(nav.Contains("carLaneSpeedIterator.m_JR.SetSight(ref m_StaticObjectSearchTree, ref m_MovingObjectSearchTree, ref m_TransformData, ref m_JRExitBuildings,")
                && nav.Contains("ref m_PrefabRefData, ref m_PrefabObjectGeometryData, ref m_PrefabCarData, ref m_ControllerData, ref m_JRFrames, ref m_BicycleData, ref m_JRLayoutData);")   // JR-T-061s
                && nav.Contains("jobData.m_StaticObjectSearchTree = m_ObjectSearchSystem.GetStaticSearchTree(readOnly: true, out var dependencies3);")
                && nav.Contains("m_ObjectSearchSystem.AddStaticSearchTreeReader(jobHandle);"),
                "job: the stock static and moving search trees (read-only, the stock system's reader dependencies) are handed to the iterator in block S2-26 (JR-T-045: every car)");
        }
    }
}
