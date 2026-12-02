// JR-T-089 item 3b: exit / entrance yellow box bands on ROAD (edge) lanes of another fed vehicle's own path past its leave
// point are read as Box items (looked past like any box), clipped as x's own bands are (RoomScan.FeedOwnBand mirrors
// NoStopOnLane); the game side is JRCarryOn.OwnEdgeBands (current-lane rest + each nav edge lane).
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>B leaves x's path at 4.5 m; optional band on B's own lane; optional standing C at <paramref name="cRear"/>.</summary>
        private static RoomScan T89bCase(bool band, float s, float e, float cRear, out bool fed)
        {
            const int B = 41, C = 42;
            RoomScan r = T88Scan();
            r.AddSeen(0f, 4.5f, 2f, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 8f);
            r.FeedLeave(B, 1, 4.5f);
            // B's own road lane: 100 m long, stretch 0.1 .. 0.6 starts at scan m 10
            fed = !band || r.FeedOwnBand(B, 1, s, e, 0.1f, 0.6f, 100f, 10f);
            if (!float.IsNaN(cRear)) r.FeedOwnCar(B, 1, cRear, 4.5f, 0f, 0f, true, C, 1);
            r.FinishLookPast();
            return r;
        }

        private static void JrT089BoxBandTests()
        {
            const int B = 41, C = 42;

            // ---- a band on B's own road lane is fed as a Box item (one own item), the clip as NoStopOnLane
            RoomScan one = T89bCase(true, 0.2f, 0.28f, float.NaN, out bool fed1);
            Check(fed1 && one.Feed.OwnCount == 1, $"JR-T-089 3b: an edge-lane box band on B's own path is fed ({one.Feed.OwnCount} own items)");
            bool boxAt = false;
            CarryOnFeed f1 = one.Feed;
            for (int k = 0; k < f1.ItemCount; k++)
            {
                CarryOnItem it = f1.GetItem(k);
                if (it.Kind == CarryOnItemKind.Box && T88Near(it.A, 20f) && T88Near(it.B, 28f)) boxAt = true;
            }
            Check(boxAt, "JR-T-089 3b: band 0.2..0.28 of a 100 m lane, stretch from 0.1 at scan m 10 -> Box 20..28 m");
            // clipped to the stretch (a band starting before it / ending after it), nothing for a band off the stretch
            RoomScan cl = T89bCase(true, 0.05f, 0.7f, float.NaN, out bool fedCl);
            bool clipped = false;
            for (int k = 0; k < cl.Feed.ItemCount; k++)
            {
                CarryOnItem it = cl.Feed.GetItem(k);
                if (it.Kind == CarryOnItemKind.Box && T88Near(it.A, 10f) && T88Near(it.B, 60f)) clipped = true;
            }
            RoomScan off = T89bCase(true, 0.65f, 0.8f, float.NaN, out bool fedOff);
            Check(fedCl && clipped && fedOff && off.Feed.OwnCount == 0,
                "JR-T-089 3b: a band is clipped to the stretch (10..60 m) and a band off the stretch feeds nothing (true)");

            // ---- looked past like any box: B Yes with clear road, x Goes (as a node-lane BoxAt, JR-T-088 4d)
            CarryOnAnswer a1 = one.Feed.GetAnswer(0);
            Check(a1.Kind == CarryOnAnswerKind.Yes && one.CarryOnVerdict == CarryOnVerdict.Go,
                $"JR-T-089 3b: an edge-lane box on B's own path is looked past -> B Yes, x Go ({a1.Kind} {a1.Reason}, {one.CarryOnVerdict})");

            // ---- a standing vehicle past the band: B cannot pack into the band; same packed stop as a node-lane box there
            RoomScan pk = T89bCase(true, 0.2f, 0.28f, 30f, out _);
            RoomScan pn = T89bCase(false, 0f, 0f, 30f, out _);
            RoomScan pr = T88Scan();
            pr.AddSeen(0f, 4.5f, 2f, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 8f);
            pr.FeedLeave(B, 1, 4.5f);
            pr.FeedOwn(B, 1, CarryOnItem.BoxAt(20f, 28f));
            pr.FeedOwnCar(B, 1, 30f, 4.5f, 0f, 0f, true, C, 1);
            pr.FinishLookPast();
            CarryOnAnswer bk = pk.Feed.GetAnswer(T89Exposed(pk.Feed, B)), bn = pn.Feed.GetAnswer(T89Exposed(pn.Feed, B)),
                br = pr.Feed.GetAnswer(T89Exposed(pr.Feed, B));
            Check(bk.Kind == CarryOnAnswerKind.NotYes && bk.StopKnown && T88Near(bk.Stop, br.Stop) && bk.Reason == br.Reason,
                $"JR-T-089 3b: standing vehicle past an edge-lane band on B's own path -> B as with a node-lane box there ({bk.Reason} {bk.Stop} vs {br.Reason} {br.Stop})");
            Check(T88Near(bn.Stop, 24.5f) && !T88Near(bk.Stop, bn.Stop),
                $"JR-T-089 3b: without the band B packs at 24.5 (inside it); with it B stands before the band ({bn.Stop} -> {bk.Stop})");

            // ---- not fed: not carry-on mode / owner not read; own pool full -> false, counted (F4)
            RoomScan nr = T88Scan();
            bool notRead = nr.FeedOwnBand(B, 1, 0.2f, 0.28f, 0.1f, 0.6f, 100f, 10f);
            RoomScan full = T88Scan();
            full.AddSeen(0f, 4.5f, 2f, B, 1, StopPoint.CarriesOn, VehicleTier.Tiers(false), default, 8f);
            full.FeedLeave(B, 1, 4.5f);
            for (int i = 0; i < CarryOnFeed.MaxOwn; i++) full.FeedOwn(B, 1, CarryOnItem.ZebraAt(10f + i, 10.5f + i, false));
            bool fullFed = full.FeedOwnBand(B, 1, 0.2f, 0.28f, 0.1f, 0.6f, 100f, 10f);
            Check(!notRead && !fullFed && full.Feed.OwnDropped == 1,
                $"JR-T-089 3b: not fed for an unread vehicle; own pool full -> false and counted (OwnDropped {full.Feed.OwnDropped}, F4)");
        }
    }
}
