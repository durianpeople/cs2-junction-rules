using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    // JR-T-091 (1.14.3): step 2 perf (the room scan's stretch map is only set up for carry-on cars) as repo checks; step 3
    // (JR-T-090 diagnostics) the give-way debug ring: pure ring / reader / book / args tests and repo checks of the hooks.
    internal static partial class Program
    {
        private static void JrT091RepoTests()
        {
            string root = RepoRoot();
            Check(root != null, "repo root found");
            if (root == null) return;
            string wj = StripComments(File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs")));
            string co = StripComments(File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRCarryOn.cs")));

            // --- step 2: no 4 KB zero-fill of the stretch map for cars not in carry-on mode
            Check(!wj.Contains("XMap xmap = default"), "the stretch map is no longer zero-filled for every room scan");
            Check(Regex.IsMatch(wj, @"\[Unity\.Burst\.CompilerServices\.SkipLocalsInit\]\s*private unsafe bool HasRoomPast\("), "Burst skips the room scan's local zero-fill (SkipLocalsInit on HasRoomPast)");
            Check(wj.Contains("XMap* xmap = scan.CarryOnDecides ? XMapBegin(&xmapStore) : null;"), "the map is set up only when CarryOn decides");
            Check(Regex.IsMatch(co, @"XMapBegin\(XMap\* m\)\s*\{\s*m->S\.Clear\(\);\s*return m;\s*\}"), "set-up writes only the list header (Clear), no full zero-fill");
            // every use of the map stays behind CarryOnDecides (null otherwise)
            Check(Regex.Matches(wj, @"AddXStretch\(ref \*xmap").Count == 2 && Regex.Matches(wj, @"scan\.CarryOnDecides\) AddXStretch\(ref \*xmap").Count == 2, "both stretch adds guarded by CarryOnDecides");
            Check(Regex.IsMatch(wj, @"if \(scan\.CarryOnDecides && !scan\.Blocked\) OwnPathControls\([\s\S]*?ref \*xmap\);"), "the map is read (OwnPathControls) only when CarryOn decides");
            // the other address-taken locals of HasRoomPast are still set explicitly (SkipLocalsInit leaves nothing implicit)
            Check(wj.Contains("SightWorld look = default;") && wj.Contains("StopFrames stopFrames = default;") && wj.Contains("PathGate gateData = default;"), "address-taken locals explicitly defaulted");
        }

        private static long Car(int i, int v) => JunctionWatch.Key(i, v);

        private static void JrT091DebugTests()
        {
            // --- layout
            Check(GwDebugLayout.RecordWords == 8 + 6 * 2 + 24 * 4 + 32 * 3, "record words = header + lanes + overlaps + vehicles (" + GwDebugLayout.RecordWords + ")");
            Check(GwDebugLayout.RingLength * 8 < 256 * 1024, "ring under 256 KiB (" + GwDebugLayout.RingLength * 8 + " bytes)");

            // --- one full record, written and read back
            var data = new long[GwDebugLayout.RingLength];
            var st = new GwArrayStore(data);
            long car = Car(878675, 1), lane = Car(5000, 1), other = Car(5001, 2), onc = Car(7000, 1), feeder = Car(7100, 3);
            int b = GwDebugWriter.Begin(ref st, 1234u, car);
            GwDebugWriter.Lane(ref st, b, lane, 4, 3, -1, true);
            int ov = GwDebugWriter.Overlap(ref st, b, lane, other, 1, 1, 2, -3, 7, true, 3);
            GwDebugWriter.Reservation(ref st, b, ov, 6, 9);
            GwDebugWriter.Feed(ref st, b, ov, GwFeed.NoneFound);
            GwDebugWriter.Branch(ref st, b, ov, GwBranch.JrChanged, float.MaxValue);
            int v0 = GwDebugWriter.Vehicle(ref st, b, onc, other, GwSource.Conflict, GwSight.HiddenByVehicle, GwOutcome.SkippedUnseen, true, 31.25f);
            int v1 = GwDebugWriter.Vehicle(ref st, b, feeder, other, GwSource.Conflict, GwSight.NotAsked, GwOutcome.Read, false, 4.5f);
            GwDebugWriter.VehicleOutcome(ref st, b, v1, GwOutcome.Limited);
            var fresh = new List<GwRecord>();
            long seen = GwDebugReader.ReadNew(ref st, 0, fresh, out int lost);
            Check(seen == 0 && fresh.Count == 0, "an unfinished record is not read");
            GwDebugWriter.Finish(ref st, b, WhyRule.StockGiveWay, 2.5f, 8.125f, lane, onc);
            seen = GwDebugReader.ReadNew(ref st, 0, fresh, out lost);
            Check(seen == 1 && fresh.Count == 1 && lost == 0, "the finished record is read once");
            GwRecord r = fresh[0];
            Check(r.Frame == 1234u && r.Car == car && r.Rule == WhyRule.StockGiveWay && Math.Abs(r.Limit - 2.5f) < 1e-3 && Math.Abs(r.Speed - 8.125f) < 1e-3 && r.Lane == lane && r.Blocker == onc, "header round-trips");
            Check(r.Lanes.Count == 1 && r.Lanes[0].Lane == lane && r.Lanes[0].Signal == 4 && r.Lanes[0].SignalFlags == 3 && r.Lanes[0].YieldOverride == -1 && r.Lanes[0].RequestSpace, "lane signal state round-trips");
            GwOverlap o = r.Overlaps.Count == 1 ? r.Overlaps[0] : null;
            Check(o != null && o.Lane == lane && o.Other == other && o.OtherSignal == 1 && o.YieldOverride == 1 && o.Delta == 2 && o.PriorityDelta == -3, "overlap ids and deltas round-trip");
            Check(o != null && o.OwnPriority == 6 && o.ReservationRead && o.ReservationPriority == 9 && o.InScope && o.Phase == 3, "own priority (final), reservation, scope, phase round-trip");
            Check(o != null && o.Branch == GwBranch.JrChanged && o.Feed == GwFeed.NoneFound && float.IsNaN(o.Limit), "branch, feed kept by the later branch write, out-of-range limit = NaN");
            Check(r.Vehicles.Count == 2 && r.Vehicles[0].Vehicle == onc && r.Vehicles[0].Sight == GwSight.HiddenByVehicle && r.Vehicles[0].Outcome == GwOutcome.SkippedUnseen && r.Vehicles[0].Projected && Math.Abs(r.Vehicles[0].Gap - 31.25f) < 0.01f,
                "vehicle: sight verdict, outcome, projected, gap");
            Check(r.Vehicles[1].Outcome == GwOutcome.Limited && r.Vehicles[1].Sight == GwSight.NotAsked && !r.Vehicles[1].Projected, "vehicle outcome updated to limited");
            fresh.Clear();
            Check(GwDebugReader.ReadNew(ref st, seen, fresh, out _) == 1 && fresh.Count == 0, "nothing new: nothing read");

            // --- a branch with no feed and an overlap whose reservation was never read; a lane without a signal
            b = GwDebugWriter.Begin(ref st, 1235u, car);
            GwDebugWriter.Lane(ref st, b, lane, -1, 0, 0, false);
            ov = GwDebugWriter.Overlap(ref st, b, lane, other, -1, 0, 0, 0, 3, false, 0);
            GwDebugWriter.Branch(ref st, b, ov, GwBranch.EaseOff, 4f);
            int ov2 = GwDebugWriter.Overlap(ref st, b, lane, other, 4, 0, 0, 0, 3, true, 1);
            GwDebugWriter.Reservation(ref st, b, ov2, 3, -1);
            GwDebugWriter.Finish(ref st, b, WhyRule.Free, float.NaN, 0f, 0, 0);
            fresh.Clear();
            seen = GwDebugReader.ReadNew(ref st, seen, fresh, out _);
            r = fresh[0];
            Check(r.Lanes[0].Signal == -1 && r.Overlaps[0].OtherSignal == -1 && !r.Overlaps[0].ReservationRead && r.Overlaps[0].ReservationPriority == -1, "no signal = -1, unread reservation");
            Check(r.Overlaps[0].Branch == GwBranch.EaseOff && Math.Abs(r.Overlaps[0].Limit - 4f) < 1e-3 && r.Overlaps[0].Feed == GwFeed.NotCalled, "ease-off branch with its limit");
            Check(r.Overlaps[1].ReservationRead && r.Overlaps[1].ReservationPriority == -1 && r.Overlaps[1].Branch == GwBranch.None, "read reservation, none on the lane");
            Check(r.Rule == WhyRule.Free && float.IsNaN(r.Limit), "free rule, no limit");

            // --- caps: extra entries are counted as dropped, later updates of a dropped entry are no-ops
            b = GwDebugWriter.Begin(ref st, 1236u, car);
            for (int i = 0; i < GwDebugLayout.MaxLanes + 2; i++) GwDebugWriter.Lane(ref st, b, lane + i, 4, 0, 0, false);
            int last = 0;
            for (int i = 0; i < GwDebugLayout.MaxOverlaps + 3; i++) last = GwDebugWriter.Overlap(ref st, b, lane, other + i, 4, 0, 0, 0, 1, true, 0);
            Check(last == -1, "overlap past the cap returns -1");
            GwDebugWriter.Branch(ref st, b, last, GwBranch.Space, 1f);
            GwDebugWriter.Reservation(ref st, b, last, 1, 1);
            for (int i = 0; i < GwDebugLayout.MaxVehicles + 5; i++) last = GwDebugWriter.Vehicle(ref st, b, onc + i, other, GwSource.Feeding, GwSight.Seen, GwOutcome.FeedHeld, true, 1f);
            GwDebugWriter.VehicleOutcome(ref st, b, last, GwOutcome.Limited);
            GwDebugWriter.Finish(ref st, b, WhyRule.Free, 1f, 1f, 0, 0);
            fresh.Clear();
            seen = GwDebugReader.ReadNew(ref st, seen, fresh, out _);
            r = fresh[0];
            Check(r.Lanes.Count == GwDebugLayout.MaxLanes && r.DroppedLanes == 2 && r.Overlaps.Count == GwDebugLayout.MaxOverlaps && r.DroppedOverlaps == 3 && r.Vehicles.Count == GwDebugLayout.MaxVehicles && r.DroppedVehicles == 5,
                "caps kept, extras counted as dropped");
            Check(r.Overlaps[GwDebugLayout.MaxOverlaps - 1].Branch == GwBranch.None && r.Vehicles[GwDebugLayout.MaxVehicles - 1].Outcome == GwOutcome.FeedHeld, "updates of dropped entries never land on kept ones");

            // --- Finish only publishes the record its Begin started; a restarted Begin reuses the slot
            b = GwDebugWriter.Begin(ref st, 1237u, car);
            GwDebugWriter.Finish(ref st, GwDebugLayout.Base(seen + 1), WhyRule.Free, 1f, 1f, 0, 0);
            Check(data[0] == seen, "Finish with another record's base publishes nothing");
            b = GwDebugWriter.Begin(ref st, 1238u, car);   // the previous update never finished
            GwDebugWriter.Finish(ref st, b, WhyRule.Free, 1f, 1f, 0, 0);
            fresh.Clear();
            seen = GwDebugReader.ReadNew(ref st, seen, fresh, out _);
            Check(fresh.Count == 1 && fresh[0].Frame == 1238u && fresh[0].Lanes.Count == 0, "an unfinished update is overwritten by the next (counts cleared)");

            // --- overrun: records overwritten before reading are counted lost; a torn record is dropped
            for (int i = 0; i < GwDebugLayout.Records + 10; i++)
            {
                b = GwDebugWriter.Begin(ref st, (uint)(2000 + i), car);
                GwDebugWriter.Finish(ref st, b, WhyRule.Free, 1f, 1f, 0, 0);
            }
            fresh.Clear();
            long seen2 = GwDebugReader.ReadNew(ref st, seen, fresh, out lost);
            Check(fresh.Count == GwDebugLayout.Records && lost == 10 && seen2 == seen + GwDebugLayout.Records + 10 && fresh[fresh.Count - 1].Frame == (uint)(2000 + GwDebugLayout.Records + 9), "overrun: newest ring kept, older counted lost");
            b = GwDebugWriter.Begin(ref st, 3000u, car);
            GwDebugWriter.Finish(ref st, b, WhyRule.Free, 1f, 1f, 0, 0);
            data[b + GwDebugLayout.Seq] = 12345;   // torn (a writer lapped the reader)
            fresh.Clear();
            GwDebugReader.ReadNew(ref st, seen2, fresh, out lost);
            Check(fresh.Count == 0 && lost == 1, "torn record dropped and counted");
            fresh.Clear();
            Check(GwDebugReader.ReadNew(ref st, seen2 + 100000, fresh, out _) == data[0], "a reader ahead of the head (ring re-created) restarts");

            // --- book: one car, newest last, reset on a car change, capped
            var book = new GwDebugBook();
            var recs = new List<GwRecord> { new GwRecord { Car = car, Frame = 1 }, new GwRecord { Car = Car(1, 1), Frame = 2 }, new GwRecord { Car = car, Frame = 3 } };
            book.Add(car, recs, 2);
            Check(book.Records.Count == 2 && book.Records[1].Frame == 3 && book.Lost == 2 && book.Car == car, "book keeps the tracked car's records only");
            book.Add(Car(9, 9), new List<GwRecord> { new GwRecord { Car = Car(9, 9), Frame = 4 } }, 0);
            Check(book.Records.Count == 1 && book.Lost == 0 && book.Car == Car(9, 9), "a new tracked car starts a new book");
            var many = new List<GwRecord>();
            for (int i = 0; i < GwDebugBook.MaxRecords + 50; i++) many.Add(new GwRecord { Car = Car(9, 9), Frame = (uint)(10 + i) });
            book.Add(Car(9, 9), many, 0);
            Check(book.Records.Count == GwDebugBook.MaxRecords && book.Records[book.Records.Count - 1].Frame == (uint)(10 + GwDebugBook.MaxRecords + 49), "book capped at " + GwDebugBook.MaxRecords + ", newest kept");

            // --- JSON: the why answer's "debug" field
            var gb = new GwDebugBook();
            var fresh2 = new List<GwRecord>();
            data = new long[GwDebugLayout.RingLength];
            st = new GwArrayStore(data);
            b = GwDebugWriter.Begin(ref st, 50u, car);
            GwDebugWriter.Lane(ref st, b, lane, 4, 0, 0, false);
            ov = GwDebugWriter.Overlap(ref st, b, lane, other, 4, 0, 0, 0, 2, true, 3);
            GwDebugWriter.Reservation(ref st, b, ov, 2, 5);
            GwDebugWriter.Branch(ref st, b, ov, GwBranch.JrChanged, float.MaxValue);
            GwDebugWriter.Vehicle(ref st, b, onc, other, GwSource.Conflict, GwSight.Beyond, GwOutcome.SkippedUnseen, true, 60f);
            GwDebugWriter.Finish(ref st, b, WhyRule.Free, float.NaN, 9f, 0, 0);
            b = GwDebugWriter.Begin(ref st, 51u, car);
            GwDebugWriter.Finish(ref st, b, WhyRule.StockGiveWay, 3f, 8f, lane, onc);
            GwDebugReader.ReadNew(ref st, 0, fresh2, out _);
            gb.Add(car, fresh2, 0);
            var wb = new WhyBook();
            string js = wb.Json("1.14.3", null, 0, gb, true, "file", 1);
            Check(Json.TryParse(js, out JsonValue jv, out string err), "why JSON with debug parses (" + err + ")");
            JsonValue dbg = jv?.Get("debug");
            Check(dbg != null && dbg.Get("on").Bool && dbg.Get("source").String == "file" && dbg.Get("car").String == "878675:1" && dbg.Get("kept").Number == 2, "debug: on, source, car, kept");
            Check(dbg != null && dbg.Get("records").Array.Count == 1 && dbg.Get("records").Array[0].Get("frame").Number == 51 && dbg.Get("records").Array[0].Get("rule").String == "stock_give_way", "debugCount limits records, newest first");
            js = wb.Json("1.14.3", null, 0, gb, true, "api", 0);
            Json.TryParse(js, out jv, out _);
            JsonValue r0 = jv.Get("debug").Get("records").Array[1];
            JsonValue jo = r0.Get("overlaps").Array[0], jl = r0.Get("lanes").Array[0], jveh = r0.Get("vehicles").Array[0];
            Check(r0.Get("rule").String == "free" && r0.Get("limit").Kind == JsonKind.Null, "record rule and null limit");
            Check(jl.Get("signal").String == "go" && jo.Get("otherSignal").String == "go" && jo.Get("phase").String == "crossing" && jo.Get("branch").String == "jr_changed" && jo.Get("reservationPriority").Number == 5 && jo.Get("ownPriority").Number == 2,
                "overlap JSON: signals, phase, branch, priorities");
            Check(jveh.Get("sight").String == "beyond_sight" && jveh.Get("outcome").String == "skipped_unseen" && jveh.Get("source").String == "conflict" && jveh.Get("car").String == "7000:1", "vehicle JSON: sight verdict and outcome");
            js = wb.Json("1.14.3", null);
            Json.TryParse(js, out jv, out _);
            Check(jv.Get("debug") != null && !jv.Get("debug").Get("on").Bool && jv.Get("debug").Get("source").String == "off" && jv.Get("debug").Get("records").Array.Count == 0, "old Json overload: debug off and empty");

            // --- args
            Check(WhyBook.ParseArgs("{}", out _, out _, out _, out int d0, out int c0, out _) && d0 == -2 && c0 == 0, "args: debug not given");
            Check(WhyBook.ParseArgs("{\"debug\":true,\"debugCount\":5}", out bool set1, out _, out _, out int d1, out int c1, out _) && d1 == 1 && c1 == 5 && !set1, "args: debug on, count, tracking untouched");
            Check(WhyBook.ParseArgs("{\"debug\":false}", out _, out _, out _, out int d2, out _, out _) && d2 == 0, "args: debug off");
            Check(WhyBook.ParseArgs("{\"debug\":null,\"car\":\"5:1\"}", out bool set3, out long car3, out _, out int d3, out _, out _) && d3 == -1 && set3 && car3 == Car(5, 1), "args: debug null (follow the file) with a car");
            Check(!WhyBook.ParseArgs("{\"debug\":1}", out _, out _, out _, out _, out _, out string e1) && e1.Contains("debug"), "args: debug must be a bool or null");
            Check(!WhyBook.ParseArgs("{\"debugCount\":0}", out _, out _, out _, out _, out _, out _) && !WhyBook.ParseArgs("{\"debugCount\":601}", out _, out _, out _, out _, out _, out _), "args: debugCount 1..600");
            Check(!WhyBook.ParseArgs("{\"debugs\":true}", out _, out _, out _, out _, out _, out string e2) && e2.Contains("unknown field"), "args: unknown fields still refused");

            // --- handoff: off by default, API overrides the file, null follows the file again
            int api0 = GwDebugHandoff.Api; bool file0 = GwDebugHandoff.File;
            GwDebugHandoff.Api = -1; GwDebugHandoff.File = false;
            Check(!GwDebugHandoff.On && GwDebugHandoff.Source == "off", "handoff: off by default");
            GwDebugHandoff.File = true;
            Check(GwDebugHandoff.On && GwDebugHandoff.Source == "file", "handoff: flag file switches it on");
            GwDebugHandoff.Api = 0;
            Check(!GwDebugHandoff.On && GwDebugHandoff.Source == "api", "handoff: API off overrides the file");
            GwDebugHandoff.Api = 1; GwDebugHandoff.File = false;
            Check(GwDebugHandoff.On, "handoff: API on without the file");
            GwDebugHandoff.Api = api0; GwDebugHandoff.File = file0;
        }

        private static void JrT091DebugRepoTests()
        {
            string root = RepoRoot();
            Check(root != null, "repo root found");
            if (root == null) return;
            string it = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarLaneSpeedIterator.cs"));
            string nav = File.ReadAllText(Path.Combine(root, "JunctionRules", "Vanilla", "JRCarNavigationSystem.cs"));
            string dbg = StripComments(File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRGiveWayDebug.cs")));
            string sight = StripComments(File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRSight.cs")));
            string wj = StripComments(File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs")));
            string br = StripComments(File.ReadAllText(Path.Combine(root, "JunctionRules", "Stage2", "JRStage2BridgeWhy.cs")));
            string api = StripComments(File.ReadAllText(Path.Combine(root, "JunctionRules", "Api", "JunctionRulesApi.cs")));

            // every iterator hook is behind DbgOn (zero cost when off: one pointer test)
            int hooks = Regex.Matches(it, @"m_JR\.Dbg(?!On)[A-Za-z]+\(").Count;
            int guarded = Regex.Matches(it, @"if \(m_JR\.DbgOn(?: && [^)]*)?\) m_JR\.Dbg[A-Za-z]+\(").Count;
            Check(hooks == 9 && guarded == hooks, "all 9 iterator hooks guarded by DbgOn (" + guarded + "/" + hooks + ")");
            foreach (string h in new[] { "DbgLane(", "DbgOverlap(", "DbgReservation(", "DbgVehicle(", "DbgVehicleLimited(" })
                Check(it.Contains("m_JR." + h), "iterator records " + h.TrimEnd('('));
            Check(Regex.Matches(it, @"m_JR\.DbgBranch\((?:[^;]*\? )?JunctionRules\.Core\.GwBranch\.(FeedHeld|EaseOff|Space|JrChanged)").Count == 4, "iterator records the feed / give-way / ease-off / space branches");
            // every hook sits inside a JR-STAGE2 block (vanilla copy rule)
            foreach (Match m in Regex.Matches(it, @"m_JR\.Dbg"))
            {
                int begin = it.LastIndexOf("// JR-STAGE2 BEGIN", m.Index, StringComparison.Ordinal), end = it.LastIndexOf("// JR-STAGE2 END", m.Index, StringComparison.Ordinal);
                Check(begin > end, "debug hook at " + m.Index + " inside a JR-STAGE2 block");
            }
            // the sight filter: same short-circuit (asked only when stock asked), no extra skip
            Check(it.Contains("bool jrSees = !jrAsks || m_JR.GiveWaySees(") && it.Contains("if (!jrSees) continue;"), "S2-10: the sight call keeps its short-circuit; the skip is unchanged");
            Check(!Regex.IsMatch(it, @"&& !m_JR\.GiveWaySees\("), "S2-10: the old inline form is gone (no double call)");
            // job: Begin only for the tracked car with the ring on; Finish after JRWhy.Write
            Check(Regex.IsMatch(nav, @"if \(m_JRDebugOn\) JunctionRules\.Stage2\.JRGiveWayDebug\.Begin\(m_JRDebugRing, m_SimulationFrame, entity, ref carLaneSpeedIterator\.m_JR\)"), "S2-21: Begin only when on (inside the why-tracked branch)");
            Check(Regex.IsMatch(nav, @"JRWhy\.Write\([^\n]*\n\s*if \(m_JRDebugOn\) JunctionRules\.Stage2\.JRGiveWayDebug\.Finish\("), "S2-59: Finish right after the why record");
            Check(nav.Contains("jobData.m_JRDebugOn = JunctionRules.Stage2.JRStage2Bridge.DebugOn;") && nav.Contains("jobData.m_JRDebugRing = JunctionRules.Stage2.JRStage2Bridge.DebugRing;"), "schedule passes the switch and the ring");
            Check(Regex.IsMatch(nav, @"\[NativeDisableParallelForRestriction\]\s*\[Unity\.Collections\.LowLevel\.Unsafe\.NativeDisableContainerSafetyRestriction\]\s*public NativeArray<long> m_JRDebugRing;"), "ring field: single-writer attributes like the why slot");
            // job side: every recorder returns at once when off; nothing writes outside the ring
            Check(Regex.Matches(dbg, @"if \(m_Dbg == null\) return").Count == 8 && dbg.Contains("if (m_Dbg != null) m_DbgSight"), "every recorder returns at once when off");
            Check(!Regex.IsMatch(dbg, @"m_MaxSpeed|m_Blocker|m_OvPhase\s*=|SetSpeed"), "recorders never write driving state");
            Check(dbg.Contains("Usable(ring)") && dbg.Contains("ring.Length >= GwDebugLayout.RingLength"), "the placeholder ring is never written");
            // sight reasons only while recording; the read itself is the same call
            Check(sight.Contains("if (m_Dbg == null) return GiveWaySight.Reads(ref m_GwSight, ref world.Buildings, ref world.Moving, box, target.Index, target.Version, targetTier, frontGap);"), "GiveWaySees: off = the unchanged read");
            // feeding projection: every float.MaxValue return names its feed outcome
            int fs = wj.IndexOf("public float FeedingLaneYield(", StringComparison.Ordinal), fe = wj.IndexOf("private void CapHit()", fs, StringComparison.Ordinal);
            string feed = fs >= 0 && fe > fs ? wj.Substring(fs, fe - fs) : "";
            Check(feed.Length > 0 && !feed.Contains("return float.MaxValue") && Regex.Matches(feed, @"return DbgFeed\(GwFeed\.").Count >= 12, "FeedingLaneYield: each return names its outcome (" + Regex.Matches(feed, @"return DbgFeed\(GwFeed\.").Count + ")");
            // main thread: flag file, off by default, ring allocated only on first use
            Check(br.Contains("GwDebugHandoff.FlagFileName") && br.Contains("\"ModsData\"") && br.Contains("\"JunctionRules\""), "flag file under ModsData/JunctionRules");
            Check(br.Contains("new NativeArray<long>(1, Allocator.Persistent") && br.Contains("if (on && (!s_DebugRing.IsCreated || s_DebugRing.Length < GwDebugLayout.RingLength))"), "1-long placeholder until first switched on");
            Check(br.Contains("DebugOn = on && car != 0;") && br.Contains("s_DebugRing.Dispose()"), "job flag needs a tracked car; ring disposed on release");
            Check(api.Contains("GwDebugHandoff.Api = debug") && api.Contains("GwDebugHandoff.Book, GwDebugHandoff.On, GwDebugHandoff.Source, GwDebugHandoff.Count"), "API switches the ring and returns the debug field");
        }
    }
}
