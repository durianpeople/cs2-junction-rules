using System;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-042 (1.6.0-cap, main 23 Nov 2026, wording binding): "A vehicle ahead is assumed to carry on only through road the
    /// driver can see is free; road hidden behind it gives it no credit." One uniform sight rule (no lorry exception): a vehicle
    /// that hides road (setting A3: large only by default, every vehicle with All vehicles) and is credited to carry on is credited
    /// only up to where the driver's view of the road past it ends (RoomScan.PathPoint: its footprint, any other blocker, a
    /// building); a vehicle that hides nothing keeps the full 1.6.0 carry-on; the room's end still needs no sight (rule 3);
    /// hidden vehicles are still not read (ruling 4). The straight test road of BoxSightOwnerRulingTests: the eye at (0, 0), the
    /// car's path runs north, the window start at z = Window (10).
    /// </summary>
    internal static partial class Program
    {
        /// <summary>The tests' path: s path metres past the window start -> a point (straight north by default).</summary>
        private delegate void PathAt(float s, out float x, out float z);

        private static void North(float s, out float x, out float z) { x = 0f; z = Window + s; }

        /// <summary>Feeds the path points from..to every RoomScan.CapSampleStep (and to), as the job's CapPoints does.</summary>
        private static void Feed(ref RoomScan r, ref BoxLines buildings, float from, float to, PathAt at = null)
        {
            at ??= North;
            for (float s = from; ; s += RoomScan.CapSampleStep)
            {
                float t = s > to ? to : s;
                at(t, out float x, out float z);
                r.PathPoint(ref buildings, t, x, z);
                if (t >= to || !r.CapsPending) break;
            }
        }

        private static void BoxCapTests()
        {
            var none = new BoxLines();

            // ======== straight road + a lorry carrying on ahead: no credit past the lorry's front
            // X = an artic (needs 16.5 + 1); the lorry 12 m long, rear 1 m past the window start, 10 m/s (1.6.0: carries on -> X goes)
            RoomScan Straight(float vehicleLength, float lorryRear, bool cap = true, bool feed = true)
            {
                RoomScan r = EyeScan(vehicleLength);
                r.CapCarryOn = cap;
                r.Add(lorryRear, 12f, 10f, 3, 1, 10f, true, OnRoad(lorryRear, 12f));
                if (feed) Feed(ref r, ref none, 0f, 100f);
                r.FinishLookPast();
                return r;
            }
            RoomScan st = Straight(16.5f, 1f), stOff = Straight(16.5f, 1f, cap: false);
            Check(stOff.HasRoom && stOff.AdmittedByLookPast, "1.6.0 (cap off): the fast lorry ahead carries on: X goes behind it into road it cannot see");
            Check(!st.HasRoom && st.BlockerIndex == 3 && st.Refusal == (byte)LookPastRefusal.HiddenPastCarryOn && st.CapsMade == 1 && st.CapsHeld == 1 && st.CapsJudged == 1,
                "cap, straight road: the road past the lorry's front is hidden by the lorry: it is credited only to its front (counts where it is): X held, naming it, road_hidden_past_vehicle");
            Check(st.CapPoints == 1 && st.CapBuildingTests == 0,
                "cap, straight road: decided by the first path point past the lorry's front (hidden by the lorry itself: no building query)");
            Check(Math.Abs(st.MinRoomPredicted - 1f) < 1e-4f, "cap: the predicted room is the lorry's rear (1 m): its front stays where the view ends");
            RoomScan stCar = Straight(4.2f, 6f), stCarClose = Straight(4.2f, 4f);
            Check(stCar.HasRoom && !stCarClose.HasRoom && stCarClose.BlockerIndex == 3,
                "cap, straight road: a car X (needs 5.2) goes when the lorry standing where it is leaves the room (rear 6), not at rear 4");
            RoomScan stNoFeed = Straight(16.5f, 1f, feed: false);
            Check(stNoFeed.HasRoom && stNoFeed.CapsJudged == 0, "cap with the eye: no path point fed past the lorry (path ended / beyond the sight) = nothing seen hidden: the full carry-on");

            // hidden vehicles are still not read (ruling 4): the standing car right behind the lorry is not read; X is held by the lorry's cap
            RoomScan hid = EyeScan(4.2f);
            hid.Add(4f, 12f, 10f, 3, 1, 10f, true, OnRoad(4f, 12f));
            hid.Add(17f, 4.2f, 0f, 4, 1, 0f, false, OnRoad(17f, 4.2f));
            Feed(ref hid, ref none, 0f, 100f);
            hid.FinishLookPast();
            Check(!hid.HasRoom && hid.BlockerIndex == 3 && hid.HiddenByVehicle == 1 && hid.OccluderIndex == 3,
                "cap + ruling 4: the car hidden behind the lorry is still not read; the lorry itself (no credit past its front) holds X");

            // ======== no blocker ahead: the cap does nothing (= 1.6.0)
            // a fast car ahead (not a blocker by default) with a building hiding the road past it: no cap (road hidden behind IT only counts)
            var wall = new BoxLines { Boxes = new[] { 0f, 30f, 0f, 1f, -20f, 20f, -2f, 2f } };
            RoomScan car = EyeScan(16.5f);
            car.Add(1f, 4.2f, 10f, 3, 1, 10f, false, OnRoad(1f, 4.2f));
            Feed(ref car, ref wall, 0f, 100f);
            car.FinishLookPast();
            Check(car.HasRoom && car.AdmittedByLookPast && car.CapsMade == 0 && car.CapPoints == 0 && wall.Queries == 0,
                "no blocker: a fast car ahead hides nothing (default A3): full 1.6.0 carry-on, no path point tested, no building query (rule 3: the room's end needs no sight)");
            var rng = new Random(4242);
            int diff = 0, made = 0;
            for (int i = 0; i < 20000; i++)
            {
                RoomScan a = EyeScan(4.2f + (float)rng.NextDouble() * 12f);
                RoomScan b = a; b.CapCarryOn = false;
                float pos = (float)rng.NextDouble() * 6f - 2f;
                if (rng.Next(3) == 0) { float ql = 4f + (float)rng.NextDouble() * 3f, qs = (float)rng.NextDouble() * 12f; a.AddQueued(ql, qs, 30, 1, false, default); b.AddQueued(ql, qs, 30, 1, false, default); }
                for (int k = rng.Next(1, 6); k > 0; k--)
                {
                    float l = 4f + (float)rng.NextDouble() * 3f, sp = (float)rng.NextDouble() * 12f, cr = (float)rng.NextDouble() * 15f;
                    VehicleBox vb = OnRoad(pos, l, (float)rng.NextDouble() * 4f - 2f);
                    a.Add(pos, l, cr, 10 + k, 1, sp, false, vb); b.Add(pos, l, cr, 10 + k, 1, sp, false, vb);
                    pos += l + (float)rng.NextDouble() * 8f;
                }
                Feed(ref a, ref none, 0f, 100f); Feed(ref b, ref none, 0f, 100f);
                a.FinishLookPast(); b.FinishLookPast();
                if (a.HasRoom != b.HasRoom || a.BlockerIndex != b.BlockerIndex || a.MinRoomPredicted != b.MinRoomPredicted) diff++;
                made += a.CapsMade;
            }
            Check(diff == 0 && made == 0, $"no blocker ahead (cars and vans only, default A3): the cap changes nothing (20000 random scans with the eye, {diff} differences)");

            // ======== bend: the road past the lorry is visible -> credit through the visible free road
            // the car's path bends right: the lorry ahead faces east at (10, 21) (x 4..16, z 19.75..22.25, rear 1 m / front 13 m past
            // the window start); the road past its front runs on east along z = 20, seen past the lorry's side from the eye
            void East(float s, out float x, out float z) { x = 16f + (s - 13f); z = 20f; }
            RoomScan Bend(BoxLines buildings, out BoxLines used)
            {
                RoomScan r = EyeScan(16.5f);
                r.Add(1f, 12f, 10f, 3, 1, 10f, true, VehicleBox.At(10f, 21f, 1f, 0f, -1.25f, 1.25f, -6f, 6f));
                Feed(ref r, ref buildings, 14f, 100f, East);
                r.FinishLookPast();
                used = buildings;
                return r;
            }
            RoomScan open = Bend(new BoxLines(), out _);
            Check(open.HasRoom && open.AdmittedByLookPast && open.CapsMade == 1 && open.CapsJudged == 0,
                "cap, bend: the road past the lorry is seen free to the sight edge: the full carry-on (X goes)");
            // a building (x 33..37, z 13..17) hides the road from x = 39 (s = 36): credit through the visible stretch only
            RoomScan farWall = Bend(new BoxLines { Boxes = new[] { 35f, 15f, 0f, 1f, -2f, 2f, -2f, 2f } }, out BoxLines fwUsed);
            Check(farWall.HasRoom && farWall.CapsJudged == 1 && farWall.MinRoomPredicted >= 17.5f && fwUsed.Queries == farWall.CapBuildingTests && fwUsed.Queries > 0,
                $"cap, bend: a building hides the road further on: the lorry is credited through the visible free road only (predicted room {farWall.MinRoomPredicted:0.0} m >= 17.5: X goes)");
            RoomScan nearWall = Bend(new BoxLines { Boxes = new[] { 16.15f, 17f, 0f, 1f, -0.65f, 0.65f, -0.5f, 0.5f } }, out _);
            Check(!nearWall.HasRoom && nearWall.BlockerIndex == 3 && nearWall.Refusal == (byte)LookPastRefusal.HiddenPastCarryOn && nearWall.MinRoomPredicted < 17.5f,
                $"cap, bend: a building hides the road soon past the lorry: too little visible road for X (predicted room {nearWall.MinRoomPredicted:0.0} m): held, naming the lorry");

            // ======== A3 All vehicles: the same behind an ordinary car
            RoomScan Behind(bool allBlock)
            {
                RoomScan r = EyeScan(16.5f, true, allBlock);
                r.Add(1f, 4.2f, 10f, 3, 1, 10f, false, OnRoad(1f, 4.2f));
                Feed(ref r, ref none, 0f, 100f);
                r.FinishLookPast();
                return r;
            }
            RoomScan allCar = Behind(true), largeOnly = Behind(false);
            Check(!allCar.HasRoom && allCar.BlockerIndex == 3 && allCar.Refusal == (byte)LookPastRefusal.HiddenPastCarryOn && largeOnly.HasRoom && largeOnly.CapsMade == 0,
                "cap, A3 All vehicles: a fast car ahead on a straight hides the road past it: no credit past its front (held); large only: full carry-on");

            // ======== an artic is one object (trailer + tractor, same controller): the view is taken past the whole vehicle
            RoomScan Artic(float rear0, bool vehicleLong)
            {
                RoomScan r = EyeScan(vehicleLong ? 16.5f : 4.2f);
                r.Add(rear0, 9f, 10f, 5, 1, 10f, true, OnRoad(rear0, 9f));                // trailer
                r.Add(rear0 + 9.2f, 6f, 10f, 5, 1, 10f, true, OnRoad(rear0 + 9.2f, 6f));   // tractor (coupled)
                Feed(ref r, ref none, 0f, 100f);
                r.FinishLookPast();
                return r;
            }
            RoomScan a1 = Artic(1f, false), a6 = Artic(6f, false);
            Check(!a1.HasRoom && a1.BlockerIndex == 5 && a1.CapsMade == 1 && a1.ElementsJoined == 1 && a1.CapsJudged == 1 && a6.HasRoom && a6.CapsMade == 1,
                "cap: an artic is one capped object (one cap, the tractor joins it): credited to the tractor's front, judged at the trailer's rear (1 m: held; 6 m: room)");
            Check(Math.Abs(a1.MinRoomPredicted - 1f) < 1e-4f, "cap: the artic's view end is past the tractor, not the trailer (predicted room = the trailer's rear)");
            // the road under the tractor (past the trailer's front, before the tractor's) never ends the view: bend past the artic
            void EastA(float s, out float x, out float z) { x = 16f + (s - 16.2f); z = 20f; }
            RoomScan ab = EyeScan(16.5f);
            ab.Add(1f, 9f, 10f, 5, 1, 10f, true, VehicleBox.At(8.5f, 21.5f, 1f, 0f, -1.25f, 1.25f, -4.5f, 4.5f));
            ab.Add(10.2f, 6f, 10f, 5, 1, 10f, true, VehicleBox.At(13f, 21.5f, 1f, 0f, -1.25f, 1.25f, -3f, 3f));
            Feed(ref ab, ref none, 10.5f, 100f, EastA);
            ab.FinishLookPast();
            Check(ab.HasRoom && ab.CapsJudged == 0 && ab.ElementsJoined == 1, "cap, bend: path points under the artic's own tractor are not past it: the road past the whole artic is seen -> full carry-on");

            // ======== a vehicle the car follows through the box (queued): credited only through the road seen past it
            RoomScan Queued(bool large, VehicleBox qb, PathAt at, float from)
            {
                RoomScan r = EyeScan(4.2f);
                r.AddQueued(12f, 10f, 5, 1, large, qb);
                Feed(ref r, ref none, from, 100f, at);
                r.FinishLookPast();
                return r;
            }
            RoomScan qStraight = Queued(true, VehicleBox.At(0f, 7f, 0f, 1f, -1.25f, 1.25f, -5f, 5f), null, 0f);
            RoomScan qCar = Queued(false, VehicleBox.At(0f, 7f, 0f, 1f, -1.25f, 1.25f, -5f, 5f), null, 0f);
            Check(!qStraight.HasRoom && qStraight.BlockerIndex == 5 && qStraight.Refusal == (byte)LookPastRefusal.HiddenPastCarryOn && qCar.HasRoom && qCar.CapsMade == 0,
                "cap, queued: a lorry ahead in the box on a straight hides the road past the box: no credit (held, naming it); a queued car (default A3): as 1.6.0");
            // the lorry in the box seen side-on (a turn): the road past the box runs east, clear of it -> it carries on
            void EastQ(float s, out float x, out float z) { x = 8f + s; z = 14f; }
            RoomScan qBend = Queued(true, VehicleBox.At(-6f, 8f, 1f, 0f, -1.25f, 1.25f, -6f, 6f), EastQ, 0f);
            Check(qBend.HasRoom && qBend.CapsMade == 1 && qBend.CapsJudged == 0, "cap, queued on a turn: the road past the box is seen free: the full carry-on");
            // a queued artic (trailer + tractor queued one after the other) is one capped object
            RoomScan qa = EyeScan(4.2f);
            qa.AddQueued(9f, 10f, 5, 1, true, VehicleBox.At(0f, 4.5f, 0f, 1f, -1.25f, 1.25f, -4.5f, 4.5f));
            qa.AddQueued(6f, 10f, 5, 1, true, VehicleBox.At(0f, 12.2f, 0f, 1f, -1.25f, 1.25f, -3f, 3f));
            Check(qa.CapsMade == 1 && qa.CapsPending, "cap, queued: an artic's queued trailer and tractor are one capped object");

            // ======== JR-T-044 (review JR-T-043 F2): a capped vehicle whose own footprint was NOT kept (no valid box / the blocker cap
            // full) hides nothing from itself: it takes the no-eye path (counts where it is; queued = standing in the box)
            RoomScan BendBox(VehicleBox lorry)
            {
                RoomScan r = EyeScan(16.5f);
                r.Add(1f, 12f, 10f, 3, 1, 10f, true, lorry);
                Feed(ref r, ref none, 14f, 100f, East);
                r.FinishLookPast();
                return r;
            }
            RoomScan bendBad = BendBox(default);
            Check(!bendBad.HasRoom && bendBad.BlockerIndex == 3 && bendBad.Refusal == (byte)LookPastRefusal.HiddenPastCarryOn && bendBad.CapsMade == 1 && bendBad.CapsHeld == 1 && bendBad.CapsJudged == 0 && bendBad.CapPoints == 0,
                "JR-T-044: a lorry carrying on with no valid footprint (bend): it hides nothing from itself, so no view past it is found: capped as no-eye (held where it is, no path point)");
            RoomScan qBendBad = Queued(true, default, EastQ, 0f);
            Check(!qBendBad.HasRoom && qBendBad.BlockerIndex == 5 && qBendBad.Refusal == (byte)LookPastRefusal.HiddenPastCarryOn && qBendBad.CapsMade == 1 && qBendBad.CapsJudged == 0,
                "JR-T-044: a queued lorry with no valid footprint (turn): capped as no-eye (standing in the box: held)");
            // the blocker cap: an 8-element queued object off to the west (fills the 8 footprint slots, one cap, seen carrying on),
            // then the lorry on the bend (rear 14: standing there leaves too little room past the queued 12 m). JR-T-044 had the 9th
            // blocker no-eye; JR-T-045 (rulings item 5): a capped vehicle's own footprint travels with its cap (outside the kept
            // cap): the 9th sees the road past it on the bend exactly as the 8th
            RoomScan NinthBend(int queuedElements)
            {
                RoomScan r = EyeScan(4.2f);
                for (int e = 0; e < queuedElements; e++) r.AddQueued(0.5f, 10f, 7, 1, true, VehicleBox.At(-40f, 2f + e, 1f, 0f, -0.25f, 0.25f, -0.25f, 0.25f));
                r.Add(14f, 12f, 10f, 3, 1, 10f, true, VehicleBox.At(10f, 21f, 1f, 0f, -1.25f, 1.25f, -6f, 6f));
                Feed(ref r, ref none, 14f, 100f, East);
                r.FinishLookPast();
                return r;
            }
            RoomScan ninth = NinthBend(8), eighth = NinthBend(7);
            Check(ninth.CapsMade == 2 && ninth.HasRoom && ninth.CapsJudged == 0
                && eighth.CapsMade == 2 && eighth.HasRoom && eighth.CapsJudged == 0,
                "JR-T-045 (was JR-T-044): a capped lorry that is the 9th blocker keeps its own footprint with the cap: the road past it is seen on the bend, full carry-on as the 8th");
            // JR-T-044 (F5): a capped vehicle judged with the eye sets HeldForMovingQueue as the no-eye path does
            Check(stCarClose.HeldForMovingQueue && !st.HeldForMovingQueue,
                "JR-T-044: held by a capped lorry's view end: HeldForMovingQueue when its moving credit where it is would have given the room (car X), not when even that is short (artic X)");

            // ======== the cap only takes credit away: never admits what the uncapped 1.6.0 scan refuses (random scans, eye and no
            // eye, cars / vans / lorries / artics, queued vehicles, further zebras, sight cuts, path points fed on a straight road)
            var rc = new Random(4243);
            int more = 0, capHeld = 0, judged = 0;
            for (int i = 0; i < 40000; i++)
            {
                bool eye = rc.Next(2) == 0, allBlock = rc.Next(4) == 0;
                RoomScan on = EyeScan(4.2f + (float)rc.NextDouble() * 12f, eye, allBlock);
                on.SightLeft = 20f + (float)rc.NextDouble() * 80f;
                RoomScan off = on; off.CapCarryOn = false;
                for (int k = rc.Next(0, 3); k > 0; k--)
                {
                    float ql = 4f + (float)rc.NextDouble() * 14f, qs = (float)rc.NextDouble() * 12f; bool qlg = rc.Next(3) == 0;
                    VehicleBox qb = VehicleBox.At((float)rc.NextDouble() * 3f - 1.5f, 2f + (float)rc.NextDouble() * 6f, 0f, 1f, -1.25f, 1.25f, -0.5f * ql, 0.5f * ql);
                    on.AddQueued(ql, qs, 30 + k, 1, qlg, qb); off.AddQueued(ql, qs, 30 + k, 1, qlg, qb);
                }
                float pos = (float)rc.NextDouble() * 20f - 2f;
                for (int k = rc.Next(1, 6); k > 0; k--)
                {
                    int kind = rc.Next(6);
                    float sp = (float)rc.NextDouble() * 12f, cr = (float)rc.NextDouble() * 15f, x = (float)rc.NextDouble() * 4f - 2f;
                    if (kind == 0)
                    {
                        float tl = 8f + (float)rc.NextDouble() * 6f, cl = 4f + (float)rc.NextDouble() * 3f;
                        on.Add(pos, tl, cr, 10 + k, 1, sp, true, OnRoad(pos, tl, x)); off.Add(pos, tl, cr, 10 + k, 1, sp, true, OnRoad(pos, tl, x));
                        on.Add(pos + tl, cl, cr, 10 + k, 1, sp, true, OnRoad(pos + tl, cl, x)); off.Add(pos + tl, cl, cr, 10 + k, 1, sp, true, OnRoad(pos + tl, cl, x));
                        pos += tl + cl + (float)rc.NextDouble() * 8f;
                    }
                    else if (kind == 1) { float ze = (float)rc.NextDouble() * 10f; on.ExtendPast(ze); off.ExtendPast(ze); }
                    else
                    {
                        float l = 4f + (float)rc.NextDouble() * 12f; bool lg = rc.Next(3) == 0;
                        on.Add(pos, l, cr, 10 + k, 1, sp, lg, OnRoad(pos, l, x)); off.Add(pos, l, cr, 10 + k, 1, sp, lg, OnRoad(pos, l, x));
                        pos += l + (float)rc.NextDouble() * 8f;
                    }
                }
                Feed(ref on, ref none, 0f, 100f); Feed(ref off, ref none, 0f, 100f);
                on.FinishLookPast(); off.FinishLookPast();
                if (on.HasRoom && !off.HasRoom) more++;
                capHeld += on.CapsHeld > 0 ? 1 : 0;
                judged += on.CapsJudged;
            }
            Check(more == 0 && capHeld > 2000 && judged > 1000, $"the cap only takes credit away (40000 random scans: {more} admitted that 1.6.0 refused; {capHeld} held by the cap, {judged} view ends found)");

            // ======== the job wiring (source)
            string wj = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            Check(wj.Contains("capSpan = PathSpan.Of(boxCurve, StretchGeometry.ToDriving(fromDriving, inverse), inverse ? 0f : 1f, length, 0f);")
                && wj.Contains("CapPoints(ref scan, capSpan, sight);   // JR-T-042: the previous span, now that this lane's vehicles are read")
                && wj.Contains("capSpan = PathSpan.Of(navCurve, nav.m_CurvePosition.x, nav.m_CurvePosition.y, navCurve.m_Length, read);")
                && wj.Contains("if (hasEye) CapPoints(ref scan, capSpan, sight);   // JR-T-042: the last span read")
                && wj.Contains("for (int k = 0; k <= n && scan.CapsPending; k++)") && wj.Contains("scan.PathPoint(ref sight->Buildings, ref sight->Moving, sAt, p.x, p.z);"),
                "job: with the eye, the path points of each span read (box lane, then each path lane one lane behind) are fed to the cap while a capped vehicle waits; the last span before the verdict");
        }
    }
}
