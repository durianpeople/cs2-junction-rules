// JR-T-088 step 3 (owner's carry-on rule, 1 Dec 2026): the box room scan (RoomScan) hands what it read to CarryOn.Decide
// (CarryOnFeed) when CarryOnDecides is set (the job: the could-stop box room tests, entry and spot re-check). Scan
// coordinates: metres past the box far edge; a 4.2 m car needs 5.2 m (T57Scan: box line at -10).
using System;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        private static RoomScan T88Scan(int proved = 0)
        {
            RoomScan r = T57Scan(proved);
            r.CouldStop = true;
            r.CarryOnDecides = true;
            return r;
        }

        private static bool T88Near(float a, float b) => Math.Abs(a - b) < 1e-3f;

        private static int T88Find(in CarryOnFeed f, CarryOnItemKind kind, float a, float b)
        {
            for (int k = 0; k < f.ItemCount; k++)
            {
                CarryOnItem it = f.GetItem(k);
                if (it.Kind == kind && T88Near(it.A, a) && T88Near(it.B, b)) return k;
            }
            return -1;
        }

        private static void JrT088FeedTests()
        {
            WaitingSpots none = default;
            // ---- ordering: read nearest first, exposed far to near; items sorted by position; each vehicle starts at the first item ahead
            CarryOnFeed f = default;
            f.AddCar(0f, 4.5f, 2f, 10f, true, 11, 1);
            f.AddCar(10f, 4.5f, 3f, 0f, true, 12, 1);
            f.AddLight(30f);
            f.Build(none, none, none, 50f);
            f.Name(0, out int i0, out _); f.Name(1, out int i1, out _);
            CarryOnVehicle far = f.GetVehicle(0), near = f.GetVehicle(1);
            bool sorted = true;
            for (int k = 1; k < f.ItemCount; k++) if (f.GetItem(k - 1).A > f.GetItem(k).A) sorted = false;
            Check(f.CarCount == 2 && i0 == 12 && i1 == 11 && T88Near(far.Rear, 10f) && T88Near(near.Rear, 0f) && sorted,
                "JR-T-088 3b feed: vehicles exposed far to near (index 0 = furthest), items sorted by position");
            CarryOnItem nearFirst = f.GetItem(near.ItemStart), farFirst = f.GetItem(far.ItemStart);
            Check(nearFirst.Kind == CarryOnItemKind.ClearTo && T88Near(nearFirst.A, 4.5f) && T88Near(nearFirst.B, 10f)
                && farFirst.Kind == CarryOnItemKind.ClearTo && T88Near(farFirst.A, 14.5f) && T88Near(farFirst.B, 30f),
                "JR-T-088 3b feed (owner ruling 1 Dec): each seen vehicle's first item is the seen-clear stretch in front of it (ClearTo to the next thing read)");
            Check(T88Find(f, CarryOnItemKind.Signal, 30f, 30f) >= 0 && T88Find(f, CarryOnItemKind.ClearTo, 30f, 50f) >= 0 && !f.Overflow,
                "JR-T-088 3b feed: the light is a Stop signal; the road past everything read to the sight end is clear");

            // ---- a hidden vehicle gets no seen-clear gap; the stretch in front of a seen one stops at the hidden one's rear
            CarryOnFeed h = default;
            h.AddCar(0f, 4.5f, 2f, 10f, true, 1, 1);
            h.AddCar(20f, 4.5f, 2f, 10f, false, 2, 1);
            h.Build(none, none, none, 60f);
            Check(T88Find(h, CarryOnItemKind.ClearTo, 4.5f, 20f) >= 0 && T88Find(h, CarryOnItemKind.ClearTo, 24.5f, 60f) >= 0 && h.ItemCount == 4,
                "JR-T-088 3b feed: a seen vehicle's clear stretch ends at the (hidden) vehicle ahead; no gap item for a hidden one beyond the tail");

            // ---- ExtendLast: the same vehicle stretches its front; another or an unnamed one does not
            CarryOnFeed e = default;
            e.AddCar(0f, 7f, 2f, 10f, true, 5, 1);
            e.ExtendLast(5, 1, 16f);
            e.ExtendLast(6, 1, 30f);
            CarryOnFeed z = default;
            z.AddCar(0f, 4f, 0f, 0f, true, 0, 0);
            z.ExtendLast(0, 0, 9f);
            e.Build(none, none, none, 40f); z.Build(none, none, none, 40f);
            Check(T88Near(e.GetVehicle(0).Front, 16f) && T88Near(e.GetVehicle(0).Length, 16f) && T88Near(z.GetVehicle(0).Front, 4f),
                "JR-T-088 3b feed: an artic's further element stretches the last vehicle (16 m); another name or an unnamed vehicle does not");

            // ---- overflow: the 17th vehicle sets Overflow and the road past the last kept one counts as hidden
            CarryOnFeed o = default;
            bool allIn = true;
            for (int c = 0; c < CarryOnFeed.MaxCars; c++) allIn &= o.AddCar(c * 6f, 4.5f, 1f, 5f, true, 100 + c, 1);
            bool extra = o.AddCar(200f, 4.5f, 1f, 5f, true, 999, 1);
            o.Build(none, none, none, 300f);
            float tailA = (CarryOnFeed.MaxCars - 1) * 6f + 4.5f;
            Check(allIn && !extra && o.Overflow && o.CarCount == CarryOnFeed.MaxCars && T88Find(o, CarryOnItemKind.Hidden, tailA, 300f) >= 0
                && o.ItemCount <= CarryOnFeed.MaxItems,
                $"JR-T-088 3b feed: {CarryOnFeed.MaxCars} vehicles kept, the next sets Overflow; the road past the last one kept is a Hidden span");

            // ---- zones: a zebra / box read becomes its item; the seen-clear stretch stops at it
            WaitingSpots zs = default, ze = default, zk = default;
            zs.Add(12f); ze.Add(16f); zk.Add(RoomScan.ZoneZebra);
            CarryOnFeed q = default;
            q.AddCar(0f, 4.5f, 2f, 10f, true, 1, 1);
            q.Build(zs, ze, zk, 40f);
            Check(T88Find(q, CarryOnItemKind.Zebra, 12f, 16f) >= 0 && T88Find(q, CarryOnItemKind.ClearTo, 4.5f, 12f) >= 0 && T88Find(q, CarryOnItemKind.ClearTo, 16f, 40f) >= 0,
                "JR-T-088 3b feed: a zebra zone is a Zebra item; the clear stretch in front of the vehicle ends at it");
        }

        private static void JrT088ScanTests()
        {
            const int A = 21, B = 22;
            int tiers = VehicleTier.Tiers(false);
            // nothing read: Go, room, no ease
            RoomScan s0 = T88Scan(); s0.FinishLookPast();
            Check(s0.CarryOnRan && s0.CarryOnVerdict == CarryOnVerdict.Go && s0.HasRoom && !s0.EaseShort,
                "JR-T-088 3b scan: nothing read: CarryOn says Go (room, no ease)");
            // the flag off: the 1.13.0 path (CarryOn never runs)
            RoomScan off = T57Scan(); off.CouldStop = true; off.FinishLookPast();
            Check(!off.CarryOnRan, "JR-T-088 3b scan: CarryOnDecides off = the 1.13.0 could-stop path, CarryOn never runs");

            // a moving vehicle at the exit, a standing one at 7 m: the moving one stops packed behind it, short of the room -> Ease
            // (the standing one alone leaves no room either, but CarryOn decides, not its predicted stop point)
            RoomScan s1 = T88Scan();
            s1.AddSeen(0f, 4.5f, 8f, A, 1, StopPoint.CarriesOn, tiers, default, 10f);
            s1.AddSeen(7f, 4.5f, 0f, B, 1, 0f, tiers, default, 0f);
            s1.FinishLookPast();
            Check(s1.CarryOnVerdict == CarryOnVerdict.Ease && s1.HasRoom && s1.EaseShort && s1.EaseIndex == A && s1.EaseRoom < 5.2f,
                $"JR-T-088 3b scan: a moving vehicle that stops short (behind a standing one: {s1.EaseRoom:0.0} m) -> Ease (EaseShort, its stop as EaseRoom); verdict {s1.CarryOnVerdict} ({s1.CarryOnReason})");

            // a standing vehicle 2 m past the exit, a red light at 20 m: Wait, CarryOnShort (stop known), blocker = it, room short readout
            RoomScan s2 = T88Scan();
            s2.AddSeen(2f, 4.5f, 0f, A, 1, 0f, tiers, default, 0f);
            s2.Add(20f, 0f, 0f, 0, 0);
            s2.FinishLookPast();
            Check(s2.CarryOnVerdict == CarryOnVerdict.Wait && !s2.HasRoom && s2.BlockerIndex == A && s2.Refusal == (byte)LookPastRefusal.CarryOnShort
                && T88Near(s2.MinRoomPredicted, s2.CarryOnStop),
                $"JR-T-088 3d scan: a standing vehicle short of the room with a red ahead -> Wait, carry_on_short (stop {s2.CarryOnStop:0.0} m, verdict {s2.CarryOnVerdict}, refusal {s2.Refusal}, reason {s2.CarryOnReason})");

            // a far moving vehicle with clear road to the sight end: Go (unlimited)
            RoomScan s3 = T88Scan();
            s3.AddSeen(20f, 4.5f, 8f, A, 1, StopPoint.CarriesOn, tiers, default, 10f);
            s3.FinishLookPast();
            Check(s3.CarryOnVerdict == CarryOnVerdict.Go && s3.HasRoom && !s3.EaseShort,
                $"JR-T-088 3b scan: a moving vehicle 20 m on with clear road ahead -> Go (verdict {s3.CarryOnVerdict}, reason {s3.CarryOnReason})");

            // the 1.13.0 brake-light prediction no longer decides: a moving vehicle predicted to stop at 2 m (stop travel 0.5 m)
            // behind which the seen road is clear carries on -> Go (1.13.0: FollowedStops / blocked)
            RoomScan old4 = T57Scan(); old4.CouldStop = true;
            old4.AddQueuedSeen(4.5f, -3f, 0.5f, A, 1, tiers, default, 2f, 6f); old4.FinishLookPast();
            RoomScan s4 = T88Scan();
            s4.AddQueuedSeen(4.5f, -3f, 0.5f, A, 1, tiers, default, 2f, 6f); s4.FinishLookPast();
            Check(!old4.HasRoom && s4.HasRoom && s4.CarryOnRan,
                $"JR-T-088 3b scan: brake lights no longer refuse: 1.13.0 blocked (refusal {old4.Refusal}), carry-on {s4.CarryOnVerdict} ({s4.CarryOnReason})");

            // ProvedBlocked stays on top: the remembered vehicle 2 m past the exit, moving, still counts where it is
            RoomScan s5 = T88Scan(A);
            s5.AddSeen(2f, 4.5f, 8f, A, 1, StopPoint.CarriesOn, tiers, default, 10f);
            s5.FinishLookPast();
            Check(!s5.HasRoom && s5.Refusal == (byte)LookPastRefusal.ProvedBlocked,
                $"JR-T-088 3b scan: proved blocked stays on top of CarryOn (refusal {s5.Refusal})");

            // a fixed red line inside the room still blocks directly (also with the queue packed behind it: car at 2, light at 8)
            RoomScan s6 = T88Scan();
            s6.Add(3f, 0f, 0f, 0, 0);
            s6.FinishLookPast();
            RoomScan s6b = T88Scan();
            s6b.AddSeen(2f, 4.5f, 8f, A, 1, StopPoint.CarriesOn, tiers, default, 10f);
            s6b.Add(8f, 0f, 0f, 0, 0);
            s6b.FinishLookPast();
            Check(!s6.HasRoom && !s6b.HasRoom, "JR-T-088 3b scan: a red stop line inside the room (or packing the queue into it) blocks directly");

            // a standing vehicle with nothing ahead of it: Wait (its stop is where it stands)
            RoomScan s7 = T88Scan();
            s7.AddSeen(1f, 4.5f, 0f, B, 1, 0f, tiers, default, 0f);
            s7.FinishLookPast();
            Check(s7.CarryOnVerdict == CarryOnVerdict.Wait && !s7.HasRoom && s7.BlockerIndex == B
                && (s7.Refusal == (byte)LookPastRefusal.CarryOnShort || s7.Refusal == (byte)LookPastRefusal.CarryOnUnknown),
                $"JR-T-088 3b scan: a standing vehicle 1 m past the exit -> Wait (refusal {s7.Refusal}, known {s7.CarryOnStopKnown}, reason {s7.CarryOnReason})");

            // why readout: refusals 12 / 13 have ids, rules 62 / 63 text + room-short extra
            Check((byte)WhyRule.JrBoxCarryOnShort == 62 && (byte)WhyRule.JrBoxCarryOnUnknown == 63
                && WhyRules.Id(WhyRule.JrBoxCarryOnShort) == "jr_box_carry_on_short" && WhyRules.Id(WhyRule.JrBoxCarryOnUnknown) == "jr_box_carry_on_unknown"
                && WhyRules.RefusalId(LookPastRefusal.CarryOnShort) == "carry_on_short" && WhyRules.RefusalId(LookPastRefusal.CarryOnUnknown) == "carry_on_unknown"
                && WhyRules.IsJr(WhyRule.JrBoxCarryOnShort) && WhyBook.ExtraText(WhyRule.JrBoxCarryOnUnknown, 1.5f).StartsWith("room short by"),
                "JR-T-088 3d why: codes 62 / 63, ids, refusal ids, room-short extra");
        }
    }
}
