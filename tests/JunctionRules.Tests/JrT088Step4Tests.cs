// JR-T-088 step 4 (owner's carry-on rule, 1 Dec 2026): other vehicles' own paths (controls past the point they leave x's
// path) and hidden spans along the road. 4a: the pure feed support (per-vehicle own ranges) and SightView.PointSeen.
using System;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static CarryOnScene T88S4Scene(in CarryOnFeed f, float sightEnd = 100f)
        {
            CarryOnScene s = default;
            s.SightEnd = sightEnd;
            s.WalkingPace = StopPoint.DefaultWalkingPace;
            s.Margin = RoomScan.DefaultMargin;
            s.XLength = 4.2f;
            s.XItemStart = 0;
            s.XItemCount = f.SharedCount;
            return s;
        }

        private static void JrT088Step4FeedTests()
        {
            WaitingSpots none = default;
            // ---- a car that leaves x's path at 20 m: its own red at 40 m stops it (packed P), x reads only the shared items
            CarryOnFeed f = default;
            f.AddCar(0f, 4.5f, 2f, 8f, true, 11, 1);
            int slot = f.FindCar(11, 1);
            f.SetLeave(slot, 20f);
            bool own = f.AddOwn(slot, CarryOnItem.Light(CarryOnSignal.Stop, 40f));
            f.Build(none, none, none, 100f);
            Check(slot == 0 && own && f.FindCar(12, 1) == -1 && f.FindCar(0, 0) == -1 && f.OwnCount == 1 && f.OwnDropped == 0,
                "JR-T-088 4a feed: FindCar names the read slot (-1 = not read), AddOwn keeps an own-path item");
            bool xOnlyShared = true;
            for (int k = 0; k < f.SharedCount; k++) if (f.GetItem(k).Kind == CarryOnItemKind.Signal) xOnlyShared = false;
            CarryOnVehicle v = f.GetVehicle(0);
            bool redInOwn = false;
            for (int k = v.ItemStart; k < v.ItemStart + v.ItemCount; k++)
                if (f.GetItem(k).Kind == CarryOnItemKind.Signal && T88Near(f.GetItem(k).A, 40f)) redInOwn = true;
            Check(xOnlyShared && redInOwn && v.ItemStart >= f.SharedCount && f.ItemCount > f.SharedCount,
                "JR-T-088 4a feed: own items sit in the leaving car's own range after the shared list; x's range (0..SharedCount) has none");
            CarryOnScene sc = T88S4Scene(f);
            CarryOnResult r = CarryOn.Decide(in sc, ref f);
            CarryOnAnswer a = f.GetAnswer(0);
            Check(a.Kind == CarryOnAnswerKind.NotYes && a.Reason == CarryOnReason.RedLight && a.StopKnown && T88Near(a.Stop, 35.5f)
                && r.Verdict == CarryOnVerdict.Go && !r.Unlimited && T88Near(r.Stop, 35.5f),
                "JR-T-088 4a: red on its own path after leaving x's path -> NotYes with packed P (40 - 4.5); x has the room -> Go");

            // ---- the same car not leaving: the own item is not read (x's path is clear to the sight end -> Yes)
            CarryOnFeed g = default;
            g.AddCar(0f, 4.5f, 2f, 8f, true, 11, 1);
            g.AddOwn(0, CarryOnItem.Light(CarryOnSignal.Stop, 40f));
            g.Build(none, none, none, 100f);
            CarryOnScene sg = T88S4Scene(g);
            CarryOnResult rg = CarryOn.Decide(in sg, ref g);
            Check(g.GetAnswer(0).Kind == CarryOnAnswerKind.Yes && rg.Verdict == CarryOnVerdict.Go && rg.Unlimited,
                "JR-T-088 4a: own items count only past a leave point (no SetLeave -> x's path decides)");

            // ---- shared extras reach every follower; a hidden span right in front -> NotYes (nothing known)
            CarryOnFeed h = default;
            h.AddCar(0f, 4.5f, 2f, 8f, true, 11, 1);
            bool sh = h.AddShared(CarryOnItem.HiddenSpan(4.5f, 30f));
            h.Build(none, none, none, 100f);
            CarryOnScene sh2 = T88S4Scene(h);
            h.Name(0, out _, out _);
            CarryOn.Decide(in sh2, ref h);
            Check(sh && h.GetAnswer(0).Kind == CarryOnAnswerKind.NotYes,
                "JR-T-088 4a: AddShared hidden span directly in front -> NotYes");

            // ---- pools: bad kinds / slots refused, full pools counted
            CarryOnFeed p = default;
            p.AddCar(0f, 4.5f, 2f, 8f, true, 11, 1);
            bool refusedVeh = !p.AddOwn(0, CarryOnItem.Car(3, 10f)) && !p.AddOwn(5, CarryOnItem.Stop(10f)) && !p.AddShared(CarryOnItem.Car(3, 10f));
            int okOwn = 0, okShared = 0;
            for (int k = 0; k < CarryOnFeed.MaxOwn + 2; k++) { if (p.AddOwn(0, CarryOnItem.Stop(30f + k))) okOwn++; if (p.AddShared(CarryOnItem.JunctionAt(10f + k))) okShared++; }
            Check(refusedVeh && okOwn == CarryOnFeed.MaxOwn && p.OwnDropped == 2 && okShared == CarryOnFeed.MaxOwn,
                "JR-T-088 4a feed: Vehicle items / bad slots refused; own pool full -> OwnDropped counts; shared extras capped at " + CarryOnFeed.MaxOwn);
        }

        private static void JrT088Step4ControlTests()
        {
            // left-hand traffic (Bevy Valley): a right turn crosses the oncoming flow
            const bool lht = true;
            CarryOnItemKind k;
            CarryOnSignal st;
            k = OwnPathControl.Classify(TurnAcross.TurnRight, true, WholePathRule.SignalStop, lht, false, out st);
            Check(k == CarryOnItemKind.Signal && st == CarryOnSignal.Stop, "JR-T-088 4b control: red light -> Signal Stop");
            k = OwnPathControl.Classify(0u, true, WholePathRule.SignalSafeStop, lht, false, out st);
            Check(k == CarryOnItemKind.Signal && st == CarryOnSignal.Amber, "JR-T-088 4b control: amber light -> Signal Amber");
            k = OwnPathControl.Classify(TurnAcross.TurnRight, true, OwnPathControl.SignalYield, lht, false, out st);
            Check(k == CarryOnItemKind.GiveWayMust, "JR-T-088 4b control (case 12): green with give-way (Yield signal) turning across -> GiveWayMust");
            k = OwnPathControl.Classify(TurnAcross.TurnRight, true, OwnPathControl.SignalGo, lht, false, out st);
            Check(k == CarryOnItemKind.Signal && st == CarryOnSignal.Go, "JR-T-088 4b control: protected green (Go) -> Signal Go (look past)");
            k = OwnPathControl.Classify(TurnAcross.TurnRight, true, 0, lht, false, out st);
            Check(k == CarryOnItemKind.GiveWayMust, "JR-T-088 4b control: light shows nothing, turning across -> GiveWayMust");
            k = OwnPathControl.Classify(TurnAcross.TurnLeft, true, 0, lht, false, out st);
            Check(k == CarryOnItemKind.Signal && st == CarryOnSignal.Go, "JR-T-088 4b control: light shows nothing, kerbside turn -> look past");
            k = OwnPathControl.Classify(TurnAcross.Stop | TurnAcross.TurnLeft, false, 0, lht, false, out st);
            Check(k == CarryOnItemKind.StopLine, "JR-T-088 4b control: STOP sign -> StopLine");
            k = OwnPathControl.Classify(TurnAcross.Yield | TurnAcross.Approach, false, 0, lht, false, out st);
            Check(k == CarryOnItemKind.GiveWayExit, "JR-T-088 4b control: GIVE WAY sign (raw flags, Approach kept) -> GiveWayExit");
            k = OwnPathControl.Classify(TurnAcross.TurnRight, false, 0, lht, false, out st);
            Check(k == CarryOnItemKind.GiveWayMust, "JR-T-088 4b control (case 12): no sign, turning across -> GiveWayMust");
            Check(OwnPathControl.Classify(TurnAcross.TurnRight, false, 0, false, false, out st) == CarryOnItemKind.Junction,
                "JR-T-088 4b control: right-hand traffic, right turn is kerbside -> Junction (look past)");
            Check(OwnPathControl.Classify(0u, false, 0, lht, true, out st) == CarryOnItemKind.GiveWayMust
                && OwnPathControl.Classify(0u, false, 0, lht, false, out st) == CarryOnItemKind.Junction,
                "JR-T-088 4b control: merging into priority traffic -> GiveWayMust; straight on, no sign -> Junction");
            Check(OwnPathControl.MergeGivesWay(WholePathRule.Road | WholePathRule.MergeEnd, 1)
                && !OwnPathControl.MergeGivesWay(WholePathRule.Road | WholePathRule.MergeEnd, 0)
                && !OwnPathControl.MergeGivesWay(WholePathRule.Road | WholePathRule.MergeEnd, -1)
                && !OwnPathControl.MergeGivesWay(WholePathRule.Road, 1)
                && !OwnPathControl.MergeGivesWay(WholePathRule.MergeStart, 1),
                "JR-T-088 4b control: MergeGivesWay = road merge overlap where this lane yields (priority delta > 0)");
            CarryOnItem it = OwnPathControl.Item(CarryOnItemKind.Signal, CarryOnSignal.Stop, 42f);
            Check(it.Kind == CarryOnItemKind.Signal && it.State == CarryOnSignal.Stop && it.A == 42f && it.B == 42f && it.Vehicle == -1,
                "JR-T-088 4b control: Item places the control at its lane start");
        }

        private static void JrT088Step4SightTests()
        {
            var noB = default(FlagBuildings);
            var noM = default(NoMovingSight);
            SightView eye = SightView.Begin(100f, false);
            Check(eye.PointSeen(ref noB, ref noM, 0f, 40f, 0, 0) == SightView.Seen && eye.PointsAsked == 0,
                "JR-T-088 4a PointSeen: no eye -> Seen (stock reading), not counted");
            eye.SetEye(0f, 0f);
            Check(eye.PointSeen(ref noB, ref noM, 0f, 40f, 0, 0) == SightView.Seen
                && eye.PointSeen(ref noB, ref noM, 0f, 150f, 0, 0) == SightView.Beyond && eye.PointsAsked == 2,
                "JR-T-088 4a PointSeen: open road point -> Seen, past the radius -> Beyond; each ask counted");
            SightView kept = SightView.Begin(100f, false);
            kept.SetEye(0f, 0f);
            kept.AddBlocker(Veh(0f, 20f, 0f, 1f, 12f), 5, 1);
            Check(kept.PointSeen(ref noB, ref noM, 0f, 40f, 0, 0) == SightView.HiddenByVehicle
                && kept.PointSeen(ref noB, ref noM, 30f, 0f, 0, 0) == SightView.Seen,
                "JR-T-088 4a PointSeen: a point behind a kept lorry -> HiddenByVehicle; off its shadow -> Seen");
            var lorry = ListMoving.Of((Veh(0f, 20f, 0f, 1f, 12f), 5, true));
            Check(eye.PointSeen(ref noB, ref lorry, 0f, 40f, 0, 0) == SightView.HiddenByVehicle
                && eye.PointSeen(ref noB, ref lorry, 0f, 40f, 5, 1) == SightView.Seen,
                "JR-T-088 4a PointSeen: the moving tree hides a point; the ignored vehicle does not");
            var walls = new FlagBuildings { AllHidden = true };
            Check(eye.PointSeen(ref walls, ref noM, 0f, 40f, 0, 0) == SightView.HiddenByBuilding,
                "JR-T-088 4a PointSeen: a building line -> HiddenByBuilding");
            var spent = ListMoving.Of((Veh(50f, 50f, 0f, 1f, 12f), 5, true));
            spent.Budget = 1; spent.Tested = 1;
            Check(eye.PointSeen(ref noB, ref spent, 0f, 40f, 0, 0) == SightView.HiddenByVehicle,
                "JR-T-088 4a PointSeen: a cut moving-tree walk (budget spent) -> hidden (cautious)");
        }
            private static void JrT088Step4HiddenTests()
        {
            const byte S = SightView.Seen, V = SightView.HiddenByVehicle, Bd = SightView.HiddenByBuilding;
            // ---- HiddenRun: a hidden run spans from the last known point to the first known point after it
            HiddenRun r = HiddenRun.At(0f);
            bool o0 = r.Point(false, out _);                     // 0 seen
            bool o1 = r.Point(true, out _);                      // 5 hidden
            bool o2 = r.Point(true, out _);                      // 10 hidden
            bool o3 = r.Point(false, out CarryOnItem sp);        // 15 seen: closes 0..15
            Check(!o0 && !o1 && !o2 && o3 && sp.Kind == CarryOnItemKind.Hidden && T88Near(sp.A, 0f) && T88Near(sp.B, 15f)
                && r.Points == 4 && r.HiddenPoints == 2 && T88Near(r.Next, 20f),
                "JR-T-088 4c HiddenRun: hidden points 5, 10 between seen 0 and 15 -> Hidden 0..15 (road between known and hidden never clear)");
            HiddenRun f = HiddenRun.At(10f);
            f.Point(true, out _);
            f.Point(true, out _);
            bool c = f.Close(100f, out CarryOnItem cs);
            HiddenRun g = HiddenRun.At(10f);
            g.Point(true, out _);
            bool c2 = g.Close(12f, out CarryOnItem cs2);
            Check(c && T88Near(cs.A, 10f) && T88Near(cs.B, 20f) && f.Done && c2 && T88Near(cs2.A, 10f) && T88Near(cs2.B, 12f),
                "JR-T-088 4c HiddenRun: no known point yet -> the run starts at the first hidden one; Close ends one step past the last (capped by the end)");
            HiddenRun k = HiddenRun.At(0f);
            k.Point(false, out _); k.Point(false, out _);
            bool cut = k.Cut(100f, out CarryOnItem ks);
            HiddenRun n = HiddenRun.At(0f);
            n.Point(false, out _);
            bool none = n.Close(100f, out _);
            Check(cut && T88Near(ks.A, 5f) && T88Near(ks.B, 100f) && k.Done && !none && n.Done,
                "JR-T-088 4c HiddenRun: a spent budget hides the road from the last known point to the end; nothing hidden -> no span");

            // ---- CarryOnFeed.Covers: a point under a read vehicle
            CarryOnFeed cf = default;
            cf.AddCar(10f, 4.5f, 2f, 8f, true, 1, 1);
            Check(cf.Covers(10f) && cf.Covers(14.5f) && cf.Covers(12f) && !cf.Covers(9.9f) && !cf.Covers(15f),
                "JR-T-088 4c feed: Covers = the point lies on a read vehicle (rear..front)");

            // ---- the scan: road points along x's path become Hidden spans in the feed
            const int A = 31;
            int tiers = VehicleTier.Tiers(false);
            // hidden directly in front of a moving vehicle (its 0 m point is under it, 5 and 10 hidden, 15 seen) -> NotYes, x eases
            RoomScan h1 = T88Scan();
            h1.AddSeen(0f, 4.5f, 2f, A, 1, StopPoint.CarriesOn, tiers, default, 10f);   // braking credit 2 m: stops short of the 5.2 m room
            HiddenRun hr = HiddenRun.At(0f);
            h1.RoadPoint(ref hr, V, false, 0, 0);   // 0: under the vehicle read -> known
            h1.RoadPoint(ref hr, V, false, 0, 0);   // 5
            h1.RoadPoint(ref hr, Bd, false, 0, 0);  // 10
            h1.RoadPoint(ref hr, S, false, 0, 0);   // 15
            h1.RoadEnd(ref hr, 100f, false, 0, 0);
            int fed1 = h1.RoadSpansFed;
            h1.FinishLookPast();
            CarryOnFeed f1 = h1.Feed;
            Check(fed1 == 1 && T88Find(f1, CarryOnItemKind.Hidden, 0f, 15f) >= 0 && f1.GetAnswer(0).Kind == CarryOnAnswerKind.NotYes
                && T88Near(f1.GetAnswer(0).Stop, 2f) && h1.CarryOnVerdict != CarryOnVerdict.Go,
                $"JR-T-088 4c scan: hidden road directly in front of a moving vehicle -> NotYes (stop = rear + braking 2 m); x does not Go (verdict {h1.CarryOnVerdict}, reason {h1.CarryOnReason})");
            // seen-clear stretch in front, then hidden (15..25) -> Yes (clear front past hidden), x Goes
            RoomScan h2 = T88Scan();
            h2.AddSeen(0f, 4.5f, 8f, A, 1, StopPoint.CarriesOn, tiers, default, 10f);
            HiddenRun hr2 = HiddenRun.At(0f);
            h2.RoadPoint(ref hr2, V, false, 0, 0);  // 0 under it
            h2.RoadPoint(ref hr2, S, false, 0, 0);  // 5
            h2.RoadPoint(ref hr2, S, false, 0, 0);  // 10
            h2.RoadPoint(ref hr2, V, false, 0, 0);  // 15
            h2.RoadPoint(ref hr2, V, false, 0, 0);  // 20
            h2.RoadPoint(ref hr2, S, false, 0, 0);  // 25: closes 10..25
            h2.RoadEnd(ref hr2, 100f, false, 0, 0);
            h2.FinishLookPast();
            CarryOnFeed f2 = h2.Feed;
            Check(T88Find(f2, CarryOnItemKind.Hidden, 10f, 25f) >= 0 && f2.GetAnswer(0).Kind == CarryOnAnswerKind.Yes && h2.CarryOnVerdict == CarryOnVerdict.Go,
                $"JR-T-088 4c scan: seen-clear front then a hidden stretch -> Yes, x Goes (verdict {h2.CarryOnVerdict}, reason {h2.CarryOnReason})");
            // Beyond ends the run; a cut budget hides the rest
            RoomScan h3 = T88Scan();
            HiddenRun hr3 = HiddenRun.At(0f);
            h3.RoadPoint(ref hr3, S, false, 0, 0);
            h3.RoadPoint(ref hr3, SightView.Beyond, false, 0, 0);
            HiddenRun hr4 = HiddenRun.At(0f);
            h3.RoadPoint(ref hr4, S, false, 0, 0);
            h3.RoadCut(ref hr4, 100f, false, 0, 0);
            h3.FinishLookPast();
            Check(hr3.Done && hr4.Done && h3.RoadPointsCut == 1 && h3.RoadSpansFed == 1 && T88Find(h3.Feed, CarryOnItemKind.Hidden, 0f, 100f) >= 0,
                "JR-T-088 4c scan: Beyond ends a run (no span); a spent point budget feeds the rest of the road as Hidden");
            // own path: hidden points on a leaving vehicle's own road go to its own range
            RoomScan h4 = T88Scan();
            h4.AddSeen(0f, 4.5f, 8f, A, 1, StopPoint.CarriesOn, tiers, default, 10f);
            bool left = h4.FeedLeave(A, 1, 4.5f);
            HiddenRun or = HiddenRun.At(4.5f);
            h4.RoadPoint(ref or, V, true, A, 1);
            h4.RoadPoint(ref or, S, true, A, 1);
            Check(left && h4.RoadSpansFed == 1 && h4.Feed.OwnCount == 1,
                "JR-T-088 4c scan: a hidden point on a vehicle's own road (not covered by itself) -> one own Hidden item");
        }

        /// <summary>
        /// JR-T-088 step 4d: one vehicle B in front of x (rear 0, 4.5 m long, moving) leaves x's path at its front (4.5 m) and
        /// meets <paramref name="own"/> on its own path; <paramref name="hidden"/> = its own road points from its front (5 m step;
        /// null = none sampled). The scan as the job runs it (FeedLeave / FeedOwn / RoadPoint, FinishLookPast).
        /// </summary>
        private static RoomScan T88Case(CarryOnItem own, bool hasOwn, float speed, float credit, byte[] points = null)
        {
            const int B = 41;
            RoomScan s = T88Scan();
            s.AddSeen(0f, 4.5f, credit, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, speed);
            s.FeedLeave(B, 1, 4.5f);
            if (hasOwn) s.FeedOwn(B, 1, own);
            if (points != null)
            {
                HiddenRun run = HiddenRun.At(4.5f);
                for (int k = 0; k < points.Length; k++) s.RoadPoint(ref run, points[k], true, B, 1);
                s.RoadEnd(ref run, 100f, true, B, 1);
            }
            s.FinishLookPast();
            return s;
        }

        private static void JrT088Step4CaseTests()
        {
            const byte S = SightView.Seen, V = SightView.HiddenByVehicle;
            const bool lht = true;   // Bevy Valley / Sirater: left-hand traffic, a right turn crosses the oncoming flow
            CarryOnSignal st;

            // case 12: B turns across the oncoming flow at a green ("Yield" green) 10 m on: it must wait there -> NotYes at a known stop
            CarryOnItemKind k12 = OwnPathControl.Classify(TurnAcross.TurnRight, true, OwnPathControl.SignalYield, lht, false, out st);
            RoomScan c12 = T88Case(OwnPathControl.Item(k12, st, 30f), true, 8f, 2f);
            CarryOnAnswer a12 = c12.Feed.GetAnswer(0);
            Check(k12 == CarryOnItemKind.GiveWayMust && a12.Kind == CarryOnAnswerKind.NotYes && a12.Reason == CarryOnReason.GiveWayMust
                && a12.StopKnown && T88Near(a12.Stop, 25.5f) && c12.CarryOnVerdict == CarryOnVerdict.Go && T88Near(c12.CarryOnStop, 25.5f),
                $"JR-T-088 4d case 12: turn across at a green on its own path -> NotYes, packed P 30 - 4.5 = 25.5; x has room -> Go ({a12.Kind} {a12.Reason} {a12.Stop}, {c12.CarryOnVerdict})");
            RoomScan c12s = T88Case(OwnPathControl.Item(k12, st, 8f), true, 8f, 2f);
            Check(c12s.Feed.GetAnswer(0).Kind == CarryOnAnswerKind.NotYes && c12s.CarryOnVerdict != CarryOnVerdict.Go,
                $"JR-T-088 4d case 12: the same wait 8 m on (packed P 3.5 m < 5.2 m room) -> x does not Go ({c12s.CarryOnVerdict})");

            // red on its own path -> NotYes with packed P
            CarryOnItemKind kr = OwnPathControl.Classify(0u, true, WholePathRule.SignalStop, lht, false, out st);
            RoomScan cr = T88Case(OwnPathControl.Item(kr, st, 40f), true, 8f, 2f);
            CarryOnAnswer ar = cr.Feed.GetAnswer(0);
            Check(ar.Kind == CarryOnAnswerKind.NotYes && ar.Reason == CarryOnReason.RedLight && ar.StopKnown && T88Near(ar.Stop, 35.5f)
                && cr.CarryOnVerdict == CarryOnVerdict.Go,
                $"JR-T-088 4d: red on its own path -> NotYes, packed P 35.5 ({ar.Reason} {ar.Stop}, x {cr.CarryOnVerdict})");

            // occupied zebra -> NotYes; empty zebra / protected green / another box -> Yes
            RoomScan cz = T88Case(CarryOnItem.ZebraAt(20f, 24f, true), true, 8f, 2f);
            CarryOnAnswer az = cz.Feed.GetAnswer(0);
            Check(az.Kind == CarryOnAnswerKind.NotYes && az.Reason == CarryOnReason.ZebraPeople && T88Near(az.Stop, 15.5f),
                $"JR-T-088 4d: people on a zebra on its own path -> NotYes, packed P 20 - 4.5 ({az.Reason} {az.Stop})");
            CarryOnItemKind kg = OwnPathControl.Classify(TurnAcross.TurnRight, true, OwnPathControl.SignalGo, lht, false, out st);
            RoomScan ce = T88Case(CarryOnItem.ZebraAt(20f, 24f, false), true, 8f, 2f);
            RoomScan cg = T88Case(OwnPathControl.Item(kg, st, 20f), true, 8f, 2f);
            RoomScan cb = T88Case(CarryOnItem.BoxAt(20f, 35f), true, 8f, 2f);
            Check(ce.Feed.GetAnswer(0).Kind == CarryOnAnswerKind.Yes && cg.Feed.GetAnswer(0).Kind == CarryOnAnswerKind.Yes
                && cb.Feed.GetAnswer(0).Kind == CarryOnAnswerKind.Yes
                && ce.CarryOnVerdict == CarryOnVerdict.Go && cg.CarryOnVerdict == CarryOnVerdict.Go && cb.CarryOnVerdict == CarryOnVerdict.Go,
                $"JR-T-088 4d: empty zebra / protected green / another box on its own path -> Yes, x Goes ({ce.Feed.GetAnswer(0).Kind} {cg.Feed.GetAnswer(0).Kind} {cb.Feed.GetAnswer(0).Kind})");

            // hidden directly in front of it on its own road -> NotYes (front not known); stop = braking 2 m short of the room -> x eases / waits
            RoomScan ch = T88Case(default, false, 8f, 2f, new byte[] { V, V, S });
            CarryOnAnswer ah = ch.Feed.GetAnswer(0);
            Check(ch.RoadSpansFed == 1 && ah.Kind == CarryOnAnswerKind.NotYes && T88Near(ah.Stop, 2f) && ch.CarryOnVerdict != CarryOnVerdict.Go,
                $"JR-T-088 4d: hidden road directly in front on its own path -> NotYes (stop 2), x does not Go ({ah.Kind} {ah.Reason} {ah.Stop}, {ch.CarryOnVerdict})");
            // seen-clear front then hidden -> Yes (owner ruling 1 Dec)
            RoomScan cs = T88Case(default, false, 8f, 2f, new byte[] { S, S, V, V, S });
            Check(cs.RoadSpansFed == 1 && cs.Feed.GetAnswer(0).Kind == CarryOnAnswerKind.Yes && cs.CarryOnVerdict == CarryOnVerdict.Go,
                $"JR-T-088 4d: seen-clear front then a hidden stretch on its own path -> Yes, x Goes ({cs.Feed.GetAnswer(0).Kind}, {cs.CarryOnVerdict})");

            // Fernbrook-like: the vehicle in front slows to turn off x's path (diverging turner, above walking pace, braking
            // credit short of x's room), its own road past the turn is a plain junction then seen clear -> Yes: x Goes
            RoomScan cf = T88Case(CarryOnItem.JunctionAt(12f), true, 3f, 1f, new byte[] { S, S, S, S });
            CarryOnAnswer af = cf.Feed.GetAnswer(0);
            Check(af.Kind == CarryOnAnswerKind.Yes && cf.CarryOnVerdict == CarryOnVerdict.Go,
                $"JR-T-088 4d Fernbrook: diverging turner slowing off x's path, its own road clear -> Yes, x Goes ({af.Kind} {af.Reason}, {cf.CarryOnVerdict})");
            // the same turner NOT leaving x's path with a red 10 m on x's path would hold x: control (shared red at 10 -> Wait/Ease)
            RoomScan cn = T88Scan();
            cn.AddSeen(0f, 4.5f, 1f, 41, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 3f);
            cn.FeedShared(CarryOnItem.Light(CarryOnSignal.Stop, 8f));
            cn.FinishLookPast();
            Check(cn.Feed.GetAnswer(0).Kind == CarryOnAnswerKind.NotYes && cn.CarryOnVerdict != CarryOnVerdict.Go,
                $"JR-T-088 4d Fernbrook control: the same vehicle staying on x's path before a red 8 m on -> NotYes, x does not Go ({cn.CarryOnVerdict})");
        }

        /// <summary>JR-T-088 step 4e: review fixes (speed fed without history, feed cap why-note, capped carry-on hysteresis).</summary>
        static void JrT088Step4FixTests()
        {
            const int A = 41, B = 42;
            int tiers = VehicleTier.Tiers(false);
            float wp = StopPoint.DefaultWalkingPace;
            // ---- 1. the real current speed; no history = not speeding up; only no speed at all = standing
            Check(T88Near(RoomScan.FeedSpeed(7.5f), 7.5f) && T88Near(RoomScan.FeedSpeed(0.4f), 0.4f) && RoomScan.FeedSpeed(float.NaN) == 0f,
                "JR-T-088 4e FeedSpeed: the vehicle's real speed is fed; no speed at all (NaN) = standing 0 (no nominal 100 any more)");
            RoomScan p1 = T88Scan();
            p1.AddSeen(10f, 4.5f, 0f, A, 1, StopPoint.CarriesOn, tiers, default, 0.5f * wp);   // creeping, carries on, no history
            p1.FinishLookPast();
            CarryOnAnswer a1 = p1.Feed.GetAnswer(0);
            Check(a1.Kind == CarryOnAnswerKind.NotYes && a1.Reason == CarryOnReason.WalkingPace && T88Near(p1.Feed.GetVehicle(0).Speed, 0.5f * wp),
                $"JR-T-088 4e speed: at or below walking pace with no speed history -> NOT YES (walking pace), even with a carry-on stop prediction ({a1.Kind}, {a1.Reason})");
            RoomScan p2 = T88Scan();
            p2.AddSeen(10f, 4.5f, 0f, A, 1, StopPoint.CarriesOn, tiers, default, 3f * wp);   // above walking pace, clear front
            p2.FinishLookPast();
            CarryOnAnswer a2 = p2.Feed.GetAnswer(0);
            Check(a2.Kind == CarryOnAnswerKind.Yes && p2.CarryOnVerdict == CarryOnVerdict.Go,
                $"JR-T-088 4e speed: above walking pace with no history -> its front decides (clear: YES, x Goes) ({a2.Kind}, {p2.CarryOnVerdict})");
            RoomScan p3 = T88Scan();
            p3.AddSeen(10f, 4.5f, 0f, A, 1, StopPoint.CarriesOn, tiers, default);   // no speed at all (offline call)
            p3.FinishLookPast();
            CarryOnAnswer a3 = p3.Feed.GetAnswer(0);
            Check(a3.Kind == CarryOnAnswerKind.NotYes && a3.Reason == CarryOnReason.Standing && p3.Feed.GetVehicle(0).Speed == 0f,
                $"JR-T-088 4e speed: a call with no speed counts as standing (was a nominal 100 when its stop prediction carried on) ({a3.Kind}, {a3.Reason})");
            RoomScan p4 = T88Scan();
            p4.Add(10f, 4.5f, 0f, A, 1, 3f * wp, false, default);   // the speed-only footprint call now feeds its speed
            p4.FinishLookPast();
            Check(T88Near(p4.Feed.GetVehicle(0).Speed, 3f * wp) && p4.Feed.GetAnswer(0).Kind == CarryOnAnswerKind.Yes,
                "JR-T-088 4e speed: the speed-only Add passes the speed into the feed");

            // ---- 2. feed caps: counted for the why-note
            RoomScan c1 = T88Scan();
            for (int i = 0; i < CarryOnFeed.MaxCars + 2; i++) c1.AddSeen(5f + 5f * i, 4.5f, 0f, 100 + i, 1, StopPoint.CarriesOn, tiers, default, 10f);
            CarryOnFeed lf = default;
            for (int i = 0; i < CarryOnFeed.MaxLights + 1; i++) lf.AddLight(20f + i);
            Check(c1.FeedCapHits == 2 && c1.Feed.Overflow && lf.LightsDropped == 1 && lf.CapHit,
                $"JR-T-088 4e cap: vehicles past the 16 cap and lights past the 4 cap are counted (scan {c1.FeedCapHits}, lights {lf.LightsDropped})");
            WhyTrack wt = default; wt.Begin(10f);
            wt.NoteFeedCap(2); wt.NoteFeedCap(1);
            var store = new WhyArrayStore(new long[WhySlot.Length]);
            WhySlot.Write(ref store, 5u, 1L, in wt.Bound, 1f, 0f, 0f, 1f, 0L, 0, 0, 0, 0L, 0, 0, 0, 0L, 0, wt.FeedCapHits);
            Check(wt.FeedCapHits == 2 && WhySlot.FeedCapHits == 18 && WhySlot.Length == 20 && WhySlot.TryRead(ref store, out WhySample ws) && ws.FeedCapHits == 2,
                "JR-T-088 4e cap: the why-note keeps the step's largest feed-cap count and the slot carries it (feedCapHits)");
            // JR-T-089 F2(d): the metres the look-past read along the path (last look-past that read wins; 0 / no read keeps it)
            WhyTrack wr = default; wr.Begin(10f);
            wr.NoteSightRead(200f); wr.NoteSightRead(118.25f); wr.NoteSightRead(0f); wr.NoteSightRead(float.PositiveInfinity);
            var store2 = new WhyArrayStore(new long[WhySlot.Length]);
            WhySlot.Write(ref store2, 6u, 1L, in wr.Bound, 1f, 0f, 0f, 1f, 0L, 0, 0, 0, 0L, 0, 0, 0, 0L, 0, 0, wr.SightReadMetres);
            Check(wr.SightReadMetres == 118.25f && WhySlot.SightRead == 19 && WhySlot.TryRead(ref store2, out WhySample wsr) && Math.Abs(wsr.SightReadMetres - 118.25f) < 1e-3f,
                "JR-T-089 F2(d): the why-note keeps the last look-past's read metres (a no-read hook keeps it) and the slot carries it (sightReadMetres)");
            wr.Begin(10f);
            WhySlot.Write(ref store2, 7u, 1L, in wr.Bound, 1f, 0f, 0f, 1f, 0L, 0, 0, 0, 0L, 0, 0, 0, 0L, 0, 3);
            Check(wr.SightReadMetres == 0f && WhySlot.TryRead(ref store2, out WhySample wsr0) && wsr0.SightReadMetres == 0f && wsr0.FeedCapHits == 3,
                "JR-T-089 F2(d): a new step starts at 0 m (none) and the older Write overload stores 0");

            // ---- 5. the carry-on hysteresis that turns Go into Ease is at most BoxEase.LiftMargin
            Check(RoomScan.CarryOnEaseExtra(5f) == BoxEase.LiftMargin && T88Near(RoomScan.CarryOnEaseExtra(1f), 1f) && RoomScan.CarryOnEaseExtra(-1f) == 0f
                && RoomScan.CarryOnEaseExtra(float.NaN) == 0f, "JR-T-088 4e hysteresis: CarryOnEaseExtra clamps to 0..LiftMargin (2 m)");
            // a slow (walking pace) vehicle 8 m past the exit: NotYes, stop 8 >= 5.2 room -> Go; easing before with EaseExtra 5:
            // uncapped 8 < 5.2 + 5 would keep Ease; capped 8 >= 5.2 + 2 -> Go
            RoomScan e1 = T88Scan(); e1.EaseExtra = 5f;
            e1.AddSeen(8f, 4.5f, 0f, B, 1, StopPoint.CarriesOn, tiers, default, 0.5f * wp);
            e1.FinishLookPast();
            RoomScan e2 = T88Scan(); e2.EaseExtra = 5f;
            e2.AddSeen(6.5f, 4.5f, 0f, B, 1, StopPoint.CarriesOn, tiers, default, 0.5f * wp);   // 6.5 < 7.2: still easing
            e2.FinishLookPast();
            Check(e1.CarryOnVerdict == CarryOnVerdict.Go && T88Near(e1.CarryOnStop, 8f) && e2.CarryOnVerdict == CarryOnVerdict.Ease,
                $"JR-T-088 4e hysteresis: EaseExtra 5 counts as 2 m: stop 8 m -> Go ({e1.CarryOnVerdict}), stop 6.5 m -> Ease ({e2.CarryOnVerdict})");
            // item 7: with an eye (SightLeft unlimited) the sight end is the player's sight setting, not the fixed 100 m
            RoomScan s1 = T88Scan(); s1.SightMetres = 150f; s1.SightLeft = float.MaxValue;   // with an eye (JRWholeJunction)
            s1.AddSeen(10f, 4.5f, 0f, A, 1, StopPoint.CarriesOn, tiers, default, 3f * wp);
            s1.FinishLookPast();
            RoomScan s2 = T88Scan(); s2.SightLeft = float.MaxValue;
            s2.AddSeen(10f, 4.5f, 0f, A, 1, StopPoint.CarriesOn, tiers, default, 3f * wp);
            s2.FinishLookPast();
            int k1 = T88Find(s1.Feed, CarryOnItemKind.ClearTo, 14.5f, 150f), k2 = T88Find(s2.Feed, CarryOnItemKind.ClearTo, 14.5f, RoomScan.LookPastSightMetres);
            Check(s1.SightLeft == float.MaxValue && k1 >= 0 && k2 >= 0,
                $"JR-T-088 4e item 7: eye sight end follows SightMetres (150 m -> ClearTo to 150: {k1}; default -> {RoomScan.LookPastSightMetres}: {k2})");
        }
    }
}
