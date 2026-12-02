// JR-T-089 item 3c: a fed vehicle that leaves x's path, REJOINS it and leaves again has every stretch read. Own-path
// stretches carry own items (own scan m, continuing along its own path); while back on x's path it reads x's SHARED items
// (never fed twice), shifted into its own scan m by the rejoin offset (own m at the rejoin - x's scan m there), up to its
// next leave point. Game side: JRCarryOn.OwnPathControls (RoomScan.FeedRejoin / FeedLeaveAgain).
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>B (rear 0, 4.5 m, 8 m/s) leaves x's path at 4.5 m, rejoins it at own m 30 = x's scan m 20 (offset +10).</summary>
        private static RoomScan T89cScan(bool rejoin)
        {
            const int B = 41;
            RoomScan r = T88Scan();
            r.AddSeen(0f, 4.5f, 2f, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 8f);
            r.FeedLeave(B, 1, 4.5f);
            if (rejoin) r.FeedRejoin(B, 1, 30f, 20f);
            return r;
        }

        private static int T89cRangeHas(in CarryOnFeed f, int index, CarryOnItemKind kind, float a, float b)
        {
            CarryOnVehicle v = f.GetVehicle(T89Exposed(f, index));
            for (int k = v.ItemStart; k < v.ItemStart + v.ItemCount; k++)
            {
                CarryOnItem it = f.GetItem(k);
                if (it.Kind == kind && T88Near(it.A, a) && T88Near(it.B, b)) return k;
            }
            return -1;
        }

        private static void JrT089RejoinTests()
        {
            const int B = 41, C = 42, D = 43;

            // ---- a shared red light past the rejoin (x m 22) is read by B at own m 32; before 3c B read nothing past its leave
            RoomScan l1 = T89cScan(true);
            l1.FeedShared(CarryOnItem.Light(CarryOnSignal.Stop, 22f));
            l1.FinishLookPast();
            CarryOnAnswer a1 = l1.Feed.GetAnswer(T89Exposed(l1.Feed, B));
            Check(a1.Kind == CarryOnAnswerKind.NotYes && a1.Reason == CarryOnReason.RedLight && T88Near(a1.LineAt, 32f),
                $"JR-T-089 3c: rejoined B reads x's red light at x 22 = own 32 ({a1.Kind} {a1.Reason} {a1.LineAt})");
            RoomScan l0 = T89cScan(false);
            l0.FeedShared(CarryOnItem.Light(CarryOnSignal.Stop, 22f));
            l0.FinishLookPast();
            CarryOnAnswer a0 = l0.Feed.GetAnswer(T89Exposed(l0.Feed, B));
            Check(a0.Kind == CarryOnAnswerKind.Yes, $"JR-T-089 3c: without a rejoin B does not read x's light past its leave ({a0.Kind} {a0.Reason})");

            // ---- no double read: x's items between B's leave and its rejoin (x m 12) are not on B's path
            RoomScan nd = T89cScan(true);
            nd.FeedShared(CarryOnItem.Light(CarryOnSignal.Stop, 12f));
            nd.FinishLookPast();
            CarryOnAnswer an = nd.Feed.GetAnswer(T89Exposed(nd.Feed, B));
            Check(an.Kind == CarryOnAnswerKind.Yes && T89cRangeHas(nd.Feed, B, CarryOnItemKind.Signal, 22f, 22f) < 0 && T89cRangeHas(nd.Feed, B, CarryOnItemKind.Signal, 12f, 12f) < 0,
                $"JR-T-089 3c: x's light on the stretch B bypasses is not read by B ({an.Kind} {an.Reason})");

            // ---- a vehicle on x's path past the rejoin: B follows it, stop shifted into own m (same as that vehicle on B's own path)
            RoomScan sv = T89cScan(true);
            sv.AddSeen(25f, 4.5f, 0f, D, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 0f);
            sv.FinishLookPast();
            RoomScan rf = T88Scan();
            rf.AddSeen(0f, 4.5f, 2f, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 8f);
            rf.FeedLeave(B, 1, 4.5f);
            rf.FeedOwnCar(B, 1, 35f, 4.5f, 0f, 0f, true, C, 1);
            rf.FinishLookPast();
            CarryOnAnswer bs = sv.Feed.GetAnswer(T89Exposed(sv.Feed, B)), br = rf.Feed.GetAnswer(T89Exposed(rf.Feed, B));
            Check(bs.Kind == CarryOnAnswerKind.NotYes && bs.Reason == CarryOnReason.FollowsNotYes && bs.StopKnown && T88Near(bs.Stop, br.Stop)
                && bs.Via == T89Exposed(sv.Feed, D) && T89cRangeHas(sv.Feed, B, CarryOnItemKind.Vehicle, 35f, 25f) >= 0,
                $"JR-T-089 3c: standing vehicle on x's path at x 25 past B's rejoin -> B FollowsNotYes, stop {bs.Stop} as at own 35 ({br.Stop})");
            CarryOnAnswer ds = sv.Feed.GetAnswer(T89Exposed(sv.Feed, D));
            Check(ds.Kind == CarryOnAnswerKind.NotYes && ds.Reason == CarryOnReason.Standing && T88Near(ds.Stop, 25f),
                $"JR-T-089 3c: the shared vehicle's own answer stays in x's scan m ({ds.Reason} {ds.Stop})");

            // ---- shared hidden span across the rejoin is cut at it and shifted (x 15..25 -> own 30..35)
            RoomScan hs = T89cScan(true);
            hs.FeedShared(CarryOnItem.HiddenSpan(15f, 25f));
            hs.FinishLookPast();
            Check(T89cRangeHas(hs.Feed, B, CarryOnItemKind.Hidden, 30f, 35f) >= 0,
                "JR-T-089 3c: x's hidden span 15..25 across B's rejoin at x 20 -> B reads Hidden own 30..35");

            // ---- leaves again at own 40 (x 30): x's light at x 35 is past it (not read); own items after it are read
            RoomScan la = T89cScan(true);
            bool left = la.FeedLeaveAgain(B, 1, 40f);
            la.FeedShared(CarryOnItem.Light(CarryOnSignal.Stop, 35f));
            la.FinishLookPast();
            CarryOnAnswer al = la.Feed.GetAnswer(T89Exposed(la.Feed, B));
            Check(left && al.Kind == CarryOnAnswerKind.Yes && T89cRangeHas(la.Feed, B, CarryOnItemKind.Signal, 45f, 45f) < 0,
                $"JR-T-089 3c: x's light past B's second leave point is not read by B ({al.Kind} {al.Reason})");
            RoomScan lo = T89cScan(true);
            lo.FeedLeaveAgain(B, 1, 40f);
            lo.FeedOwn(B, 1, CarryOnItem.Light(CarryOnSignal.Stop, 45f));
            lo.FeedShared(CarryOnItem.Light(CarryOnSignal.Stop, 25f));
            lo.FinishLookPast();
            CarryOnAnswer ao = lo.Feed.GetAnswer(T89Exposed(lo.Feed, B));
            Check(ao.Kind == CarryOnAnswerKind.NotYes && ao.Reason == CarryOnReason.RedLight && T88Near(ao.LineAt, 35f)
                && T89cRangeHas(lo.Feed, B, CarryOnItemKind.Signal, 45f, 45f) >= 0,
                $"JR-T-089 3c: B reads x's light on the rejoined stretch (own 35) and its own light after leaving again (own 45) ({ao.Reason} {ao.LineAt})");

            // ---- a vehicle on B's second own stretch is fed (AddOwnCar still allowed) and B follows it
            RoomScan oc = T89cScan(true);
            oc.FeedLeaveAgain(B, 1, 40f);
            bool fedC = oc.FeedOwnCar(B, 1, 50f, 4.5f, 0f, 0f, true, C, 1);
            oc.FinishLookPast();
            CarryOnAnswer bc = oc.Feed.GetAnswer(T89Exposed(oc.Feed, B));
            Check(fedC && bc.Reason == CarryOnReason.FollowsNotYes && bc.Via == T89Exposed(oc.Feed, C),
                $"JR-T-089 3c: standing vehicle on B's second own stretch -> B FollowsNotYes ({bc.Reason})");

            // ---- bad calls: rejoin while on x's path / before the leave, leave again while not rejoined
            RoomScan bad = T88Scan();
            bad.AddSeen(0f, 4.5f, 2f, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 8f);
            bool r0 = bad.FeedRejoin(B, 1, 30f, 20f);   // not leaving
            bad.FeedLeave(B, 1, 4.5f);
            bool r1 = bad.FeedLeaveAgain(B, 1, 40f);    // not rejoined
            bool r2 = bad.FeedRejoin(B, 1, 3f, 20f);    // own m before its leave point
            Check(!r0 && !r1 && !r2 && bad.Feed.JoinCount == 0, "JR-T-089 3c: rejoin needs a leave first and lies past it; leave-again needs a rejoin");

            // ---- cap (F4): with every rejoin slot used, the rest of its path is hidden from the rejoin on; counted
            RoomScan cap = T89cScan(false);
            float at = 10f;
            for (int i = 0; i < CarryOnFeed.MaxJoins; i++) { cap.FeedRejoin(B, 1, at, at); cap.FeedLeaveAgain(B, 1, at + 1f); at += 2f; }
            int dropped = cap.Feed.OwnDropped;
            bool capFed = cap.FeedRejoin(B, 1, at, at);
            cap.FinishLookPast();
            Check(!capFed && cap.Feed.OwnDropped == dropped + 1
                && T89cHiddenFrom(cap.Feed, B, at),
                $"JR-T-089 3c: rejoin cap full -> not fed, OwnDropped counted, Hidden from own {at} (F4)");
        }

        private static bool T89cHiddenFrom(in CarryOnFeed f, int index, float a)
        {
            CarryOnVehicle v = f.GetVehicle(T89Exposed(f, index));
            for (int k = v.ItemStart; k < v.ItemStart + v.ItemCount; k++)
            {
                CarryOnItem it = f.GetItem(k);
                if (it.Kind == CarryOnItemKind.Hidden && T88Near(it.A, a) && it.B > a) return true;
            }
            return false;
        }
    }
}
