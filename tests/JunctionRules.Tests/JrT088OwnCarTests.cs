// JR-T-089 item 3a: vehicles standing / driving on ANOTHER fed vehicle's own path past its leave point (off x's path) are
// read as Vehicle items in that vehicle's own range (CarryOnFeed.AddOwnCar, RoomScan.FeedOwnCar).
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>Exposed (far-to-near) index of the vehicle named <paramref name="index"/> / 1.</summary>
        private static int T89Exposed(in CarryOnFeed f, int index) => f.CarCount - 1 - f.FindCar(index, 1);

        /// <summary>
        /// B in front of x (rear 0, 4.5 m, 8 m/s) leaves x's path at 4.5 m; C (4.5 m long) stands / drives on B's own path
        /// with its rear at <paramref name="cRear"/> (<paramref name="seen"/> by x's eye). The scan as the job runs it.
        /// </summary>
        private static RoomScan T89Case(float cRear, float cSpeed, float cCredit, bool seen, out bool fed)
        {
            const int B = 41, C = 42;
            RoomScan s = T88Scan();
            s.AddSeen(0f, 4.5f, 2f, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 8f);
            s.FeedLeave(B, 1, 4.5f);
            fed = s.FeedOwnCar(B, 1, cRear, 4.5f, cCredit, cSpeed, seen, C, 1);
            s.FinishLookPast();
            return s;
        }

        private static void JrT088OwnCarTests()
        {
            const int B = 41, C = 42;

            // ---- a STANDING vehicle on B's own path past its leave point: B NOT YES (packed behind it); x reads only its path
            RoomScan st = T89Case(30f, 0f, 0f, true, out bool fedSt);
            CarryOnFeed fs = st.Feed;
            CarryOnAnswer bs = fs.GetAnswer(T89Exposed(fs, B)), cs = fs.GetAnswer(T89Exposed(fs, C));
            bool cInShared = false;
            for (int k = 0; k < fs.SharedCount; k++)
                if (fs.GetItem(k).Kind == CarryOnItemKind.Vehicle && fs.GetItem(k).Vehicle == T89Exposed(fs, C)) cInShared = true;
            Check(fedSt && fs.CarCount == 2 && fs.CarAt(fs.FindCar(C, 1)).OwnPath == fs.FindCar(B, 1) + 1 && !cInShared,
                "JR-T-089 3a feed: a vehicle on B's own path is read (OwnPath = B's slot + 1), not in x's shared items");
            Check(cs.Kind == CarryOnAnswerKind.NotYes && cs.Reason == CarryOnReason.Standing
                && bs.Kind == CarryOnAnswerKind.NotYes && bs.Reason == CarryOnReason.FollowsNotYes && bs.StopKnown && T88Near(bs.Stop, 24.5f),
                $"JR-T-089 3a: standing vehicle on B's own path past its leave point -> B NOT YES, packed P 30 - 1 - 4.5 ({bs.Kind} {bs.Reason} {bs.Stop})");
            Check(st.CarryOnVerdict == CarryOnVerdict.Go && st.CarryOnStopKnown,
                $"JR-T-089 3a: x behind B: B stops 24.5 m on -> x still has its room (Go) with a known stop ({st.CarryOnVerdict})");
            RoomScan stNear = T89Case(8f, 0f, 0f, true, out _);
            Check(stNear.CarryOnVerdict != CarryOnVerdict.Go,
                $"JR-T-089 3a: a standing vehicle 8 m on, on B's own path -> B packs at 2.5 m < x's room -> x does not Go ({stNear.CarryOnVerdict})");

            // ---- a MOVING vehicle there gives its answer like any other: clear road in front of it -> Yes -> B follows Yes
            RoomScan mv = T89Case(30f, 10f, 5f, true, out bool fedMv);
            CarryOnFeed fm = mv.Feed;
            CarryOnAnswer bm = fm.GetAnswer(T89Exposed(fm, B)), cm = fm.GetAnswer(T89Exposed(fm, C));
            Check(fedMv && cm.Kind == CarryOnAnswerKind.Yes && bm.Kind == CarryOnAnswerKind.Yes && bm.Reason == CarryOnReason.FollowsYes
                && mv.CarryOnVerdict == CarryOnVerdict.Go,
                $"JR-T-089 3a: moving vehicle on B's own path with clear road -> its answer Yes, B follows Yes, x Go ({cm.Kind} {bm.Reason})");
            // the same at walking pace -> its own NotYes (4e speed handling: real current speed)
            RoomScan wp = T89Case(30f, 0.5f, 0f, true, out _);
            CarryOnAnswer cw = wp.Feed.GetAnswer(T89Exposed(wp.Feed, C));
            Check(cw.Kind == CarryOnAnswerKind.NotYes && cw.Reason == CarryOnReason.WalkingPace
                && wp.Feed.GetAnswer(T89Exposed(wp.Feed, B)).Kind == CarryOnAnswerKind.NotYes,
                $"JR-T-089 3a: at walking pace on B's own path -> NotYes (WalkingPace), B NOT YES ({cw.Reason})");
            // NaN speed -> 0 -> standing
            RoomScan nn = T89Case(30f, float.NaN, 0f, true, out _);
            Check(nn.Feed.GetAnswer(T89Exposed(nn.Feed, C)).Reason == CarryOnReason.Standing,
                "JR-T-089 3a: no speed (NaN) on an own-path vehicle -> 0 -> standing (RoomScan.FeedSpeed)");
            RoomScan hd = T89Case(30f, 10f, 5f, false, out _);
            // a hidden one (not seen by x) is an unseen Vehicle item like any other: skipped (ViaHidden); with B's seen clear
            // front before it the owner ruling of 1 Dec ("seen clear front") applies -> Yes ClearFrontPastHidden
            CarryOnAnswer bh = hd.Feed.GetAnswer(T89Exposed(hd.Feed, B));
            Check(bh.Kind == CarryOnAnswerKind.Yes && bh.Reason == CarryOnReason.ClearFrontPastHidden && bh.ViaHidden && bh.Via == -1,
                $"JR-T-089 3a: a hidden vehicle on B's own path is skipped as unseen (B: seen clear front -> Yes past hidden) ({bh.Kind} {bh.Reason})");

            // ---- not fed: owner not leaving, past the sight edge, the car's path vehicle again
            RoomScan nl = T88Scan();
            nl.AddSeen(0f, 4.5f, 2f, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 8f);
            bool noLeave = nl.FeedOwnCar(B, 1, 30f, 4.5f, 0f, 0f, true, C, 1);
            nl.FeedLeave(B, 1, 4.5f);
            bool self = nl.FeedOwnCar(B, 1, 30f, 4.5f, 0f, 0f, true, B, 1);
            bool beyond = nl.FeedOwnCar(B, 1, nl.SightLeft + 1f, 4.5f, 0f, 0f, true, C, 1);
            Check(!noLeave && !self && !beyond && nl.Feed.CarCount == 1,
                "JR-T-089 3a: not fed when the owner does not leave, for an already read vehicle, or past the sight edge");

            // ---- an artic's second part stretches the last own-path vehicle
            RoomScan ar = T88Scan();
            ar.AddSeen(0f, 4.5f, 2f, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 8f);
            ar.FeedLeave(B, 1, 4.5f);
            ar.FeedOwnCar(B, 1, 20f, 10f, 0f, 0f, true, C, 1);
            ar.FeedOwnCar(B, 1, 30.5f, 6f, 0f, 0f, true, C, 1);
            CarryOnVehicle av = ar.Feed.CarAt(ar.Feed.FindCar(C, 1)).V;
            Check(ar.Feed.CarCount == 2 && T88Near(av.Front, 36.5f),
                $"JR-T-089 3a: a further part of the same own-path vehicle stretches it, not a second vehicle ({av.Front})");

            // ---- cap full (F4): the own-path vehicle is dropped, counted, and the road counts as hidden (Overflow)
            WaitingSpots none = default;
            CarryOnFeed cap = default;
            for (int i = 0; i < CarryOnFeed.MaxCars; i++) cap.AddCar(i * 6f, 4.5f, 0f, 8f, true, 100 + i, 1);
            cap.SetLeave(0, 4.5f);
            bool capFed = cap.AddOwnCar(0, 30f, 4.5f, 0f, 0f, true, C, 1);
            cap.Build(none, none, none, 150f);
            Check(!capFed && cap.CarsDropped == 1 && cap.Overflow && cap.CapHit && cap.FindCar(C, 1) == -1,
                "JR-T-089 3a: vehicle cap full -> the own-path vehicle is dropped and counted (CarsDropped, Overflow: hidden, F4)");

            // ---- own-path Covers: a point under it on B's own path is known; x's path is not covered by it
            CarryOnFeed cv = default;
            cv.AddCar(0f, 4.5f, 2f, 8f, true, B, 1);
            cv.SetLeave(0, 4.5f);
            cv.AddOwnCar(0, 30f, 4.5f, 0f, 0f, true, C, 1);
            Check(cv.CoversOwn(0, 32f) && !cv.CoversOwn(0, 40f) && !cv.Covers(32f) && cv.Covers(2f),
                "JR-T-089 3a: CoversOwn: a point under an own-path vehicle is known on that path only");
            RoomScan rp = T88Scan();
            rp.AddSeen(0f, 4.5f, 2f, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 8f);
            rp.FeedLeave(B, 1, 4.5f);
            rp.FeedOwnCar(B, 1, 30f, 4.5f, 0f, 0f, true, C, 1);
            HiddenRun run = HiddenRun.At(30f);
            rp.RoadPoint(ref run, SightView.HiddenByVehicle, true, B, 1);
            rp.RoadEnd(ref run, 35f, true, B, 1);
            Check(rp.RoadSpansFed == 0 && rp.Feed.OwnCount == 0,
                "JR-T-089 3a scan: a hidden point under a vehicle on B's own path is known (no Hidden span)");
        }
    }
}
