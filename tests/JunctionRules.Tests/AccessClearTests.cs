using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-047 item B2 (owner 20/23 Nov 2026): people keep building accesses clear (give way to a car about to use the access,
    /// never stop on it, waiting spots moved off it). Core/AccessClear.cs; system Systems/AccessClearSystem.cs (repo greps).
    /// </summary>
    internal static partial class Program
    {
        private const float F = AccessClear.FramesPerSecond;

        private static void AccessClearCoreTests()
        {
            // classification
            Check(AccessClear.AccessOverlap(true, false, true, 0x8u) && AccessClear.AccessOverlap(true, false, true, 0x8u | 0x400u),
                "access overlap: road crossing of a SideConnection lane (way in and way out)");
            Check(!AccessClear.AccessOverlap(true, false, true, 0x400u) && !AccessClear.AccessOverlap(true, true, true, 0x8u) && !AccessClear.AccessOverlap(false, false, true, 0x8u)
                && !AccessClear.AccessOverlap(true, false, false, 0x8u), "not an access: plain road lane, merge, no road flag, not a car lane");
            Check(AccessClear.PavementLane(0) && AccessClear.PavementLane(0x10) && !AccessClear.PavementLane(ZebraSections.PedestrianCrosswalk)
                && !AccessClear.PavementLane(ZebraSections.PedestrianCrosswalk | ZebraSections.PedestrianUnsafe),
                "pavement = no Crosswalk flag (a door lane counts); zebras / unmarked crossings are not (JR-T-035, G11)");

            // give way: hold / no hold (G11 CarBlocks at walking speed)
            float clear = AccessClear.ClearTime(10f, 11f, 17f, true, 1.3f);   // 7 m to the far edge at 1.3 m/s = 5.4 s
            Check(Math.Abs(clear - 7f / 1.3f) < 1e-4f && AccessClear.ClearTime(18f, 11f, 17f, false, 1.3f) == 7f / 1.3f, "clear time: to the far edge in the walking direction");
            Check(AccessClear.CarBlocks(10f, 8f, 6.4f, clear), "car 10 m off at 8 m/s: the person waits");
            Check(!AccessClear.CarBlocks(80f, 8f, 6.4f, clear), "car 80 m off at 8 m/s: the person goes");
            Check(!AccessClear.CarBlocks(3f, 0.2f, 0f, clear), "a standing car never holds people (the G7 exit car waiting before the pavement)");
            Check(!AccessClear.CarBlocks(-1f, 8f, 6.4f, clear), "a car already on the overlap: the game's own clamp decides");
            Check(AccessClear.RoadCarCounts(true) && !AccessClear.RoadCarCounts(false), "road cars count only when their route takes the access");

            // never trap: only before the near edge
            Check(AccessClear.BeforeAccess(10.9f, 11f, 17f, true) && AccessClear.BeforeAccess(11.4f, 11f, 17f, true) && !AccessClear.BeforeAccess(11.6f, 11f, 17f, true),
                "forward: before the near edge (0.5 m tolerance); further in = never held");
            Check(AccessClear.BeforeAccess(17.2f, 11f, 17f, false) && !AccessClear.BeforeAccess(15f, 11f, 17f, false) && !AccessClear.BeforeAccess(5f, 11f, 17f, false),
                "backward: mirror (a person past it is not held either)");
            Check(AccessClear.TargetPast(11.5f, 11f, 17f, true) && !AccessClear.TargetPast(11f, 11f, 17f, true) && AccessClear.TargetPast(16f, 11f, 17f, false),
                "target past the near edge (exactly at the edge = the game already holds them)");

            // state: hold, max wait, hysteresis, commit, stale
            const uint K = 7u, K2 = 9u;
            var s = default(AccessClear.State);
            uint fr = 1000;
            Check(AccessClear.Step(ref s, false, K, true, false, fr, out var ev) && ev == AccessClear.Event.HoldStart && s.Kind == AccessClear.KindGiveWay, "busy: hold starts (give-way)");
            Check(AccessClear.Step(ref s, true, K, true, false, fr + 16, out ev) && ev == AccessClear.Event.None, "busy: hold goes on");
            Check(AccessClear.Step(ref s, true, K, false, false, fr + 32, out ev) && ev == AccessClear.Event.None, "hysteresis: one clear judgement still holds");
            Check(AccessClear.Step(ref s, true, K, true, false, fr + 48, out ev), "busy again: streak reset");
            Check(AccessClear.Step(ref s, true, K, false, false, fr + 64, out _) && !AccessClear.Step(ref s, true, K, false, false, fr + 80, out ev) && ev == AccessClear.Event.Cleared,
                "two clear judgements in a row: hold ends");
            Check(!AccessClear.Step(ref s, true, K, true, false, fr + 96, out ev) && ev == AccessClear.Event.None, "committed: no new hold within the commit time (no stop-go)");
            uint after = fr + 80 + (uint)(AccessClear.CommitSeconds * F) + 16;
            Check(AccessClear.Step(ref s, true, K, true, false, after, out ev) && ev == AccessClear.Event.None && s.Start == fr,
                "after the commit time a new car holds again, in the same episode (start kept: the wait is per person at this edge)");

            s = default;
            uint f0 = 5000, f = f0;
            AccessClear.Step(ref s, false, K, true, false, f, out _);
            bool held = true;
            while (held && f < f0 + 40 * 60)
            {
                f += 16;
                held = AccessClear.Step(ref s, true, K, true, false, f, out ev);
            }
            float waited = (f - f0) / F;
            Check(!held && ev == AccessClear.Event.MaxWait && waited >= AccessClear.MaxWaitSeconds - 0.3f && waited <= AccessClear.MaxWaitSeconds + 0.3f,
                $"give-way max wait {AccessClear.MaxWaitSeconds} s then stock (released after {waited:0.0} s)");
            Check(!AccessClear.Step(ref s, true, K, true, true, f + 16, out ev) && ev == AccessClear.Event.None, "released: no hold while the person is still before it (stock until passed)");
            uint fs = f + 16 + AccessClear.StaleFrames + 1;
            Check(!AccessClear.Step(ref s, AccessClear.Fresh(true, s, fs), K, true, false, fs, out ev) && ev == AccessClear.Event.None,
                "released, then a stale gap at the same edge (game clamp): still released (F2)");
            Check(AccessClear.Step(ref s, AccessClear.Fresh(true, s, fs + 16), K2, true, false, fs + 16, out ev) && ev == AccessClear.Event.HoldStart && s.Start == fs + 16,
                "another access edge (key): a new episode");

            s = default; f = f0;
            AccessClear.Step(ref s, false, K, false, true, f, out ev);
            Check(ev == AccessClear.Event.HoldStart && s.Kind == AccessClear.KindRoom, "no room past: hold starts (room)");
            held = true;
            while (held && f < f0 + 90 * 60) { f += 16; held = AccessClear.Step(ref s, true, K, false, true, f, out ev); }
            waited = (f - f0) / F;
            Check(ev == AccessClear.Event.MaxWait && Math.Abs(waited - AccessClear.RoomMaxWaitSeconds) < 0.3f, $"room hold: {AccessClear.RoomMaxWaitSeconds} s stuck guard ({waited:0.0} s)");
            Check(AccessClear.Fresh(true, new AccessClear.State { Last = 100 }, 164) && !AccessClear.Fresh(true, new AccessClear.State { Last = 100 }, 165) && !AccessClear.Fresh(false, default, 100),
                "fresh = judged within 64 frames");
            Check(AccessClear.Fresh(true, new AccessClear.State { Last = uint.MaxValue - 10 }, 20), "frame wrap: unsigned difference");

            // F2: the max wait is per person at an access edge, not per hold
            // a. kind change: 25 s of room, then a car: give-way counts from its own first judgement, overall cap 60 s from the first hold
            s = default; f = f0;
            Check(AccessClear.Step(ref s, false, K, false, true, f, out ev) && ev == AccessClear.Event.HoldStart, "F2a: room hold starts");
            while (f < f0 + 25 * 60) { f += 16; AccessClear.Step(ref s, true, K, false, true, f, out _); }
            uint gw0 = f + 16;
            Check(AccessClear.Step(ref s, true, K, true, false, gw0, out ev) && ev == AccessClear.Event.None && s.Kind == AccessClear.KindGiveWay && s.Start == f0 && s.GiveWayStart == gw0,
                "F2a: a car after 25 s of room: give-way hold (not released at once), episode start kept");
            held = true; f = gw0;
            while (held && f < f0 + 120 * 60) { f += 16; held = AccessClear.Step(ref s, true, K, true, false, f, out ev); }
            waited = (f - gw0) / F;
            Check(ev == AccessClear.Event.MaxWait && Math.Abs(waited - AccessClear.MaxWaitSeconds) < 0.3f, $"F2a: give-way part ends after {AccessClear.MaxWaitSeconds} s ({waited:0.0} s)");
            s = default; f = f0;
            AccessClear.Step(ref s, false, K, false, true, f, out _);
            while (f < f0 + 50 * 60) { f += 16; AccessClear.Step(ref s, true, K, false, true, f, out _); }
            held = true;
            while (held && f < f0 + 120 * 60) { f += 16; held = AccessClear.Step(ref s, true, K, true, false, f, out ev); }
            waited = (f - f0) / F;
            Check(ev == AccessClear.Event.MaxWait && Math.Abs(waited - AccessClear.RoomMaxWaitSeconds) < 0.3f, $"F2a: 50 s room then a car: released at the {AccessClear.RoomMaxWaitSeconds} s overall cap ({waited:0.0} s)");
            // b. stale resets at the same edge (the game's clamp holds them between B2 holds): one episode, total <= 20 s give-way
            s = default; f = f0;
            float heldFor = 0f;
            bool released = false;
            uint fRel = 0;
            for (int round = 0; round < 10 && !released; round++)
            {
                for (int k = 0; k < 30; k++)   // 8 s judged busy
                {
                    bool h = AccessClear.Step(ref s, AccessClear.Fresh(round + k > 0, s, f), K, true, false, f, out ev);
                    if (ev == AccessClear.Event.MaxWait) { released = true; fRel = f; break; }
                    if (h) heldFor += 16f / F;
                    f += 16;
                }
                f += 200;   // the game's clamp: not judged for 200 frames (stale)
            }
            Check(released && heldFor <= AccessClear.MaxWaitSeconds + 0.3f && (fRel - f0) / F <= AccessClear.MaxWaitSeconds + 200f / F + 0.3f,
                $"F2b: holds split by stale gaps share one give-way limit (held {heldFor:0.0} s, released at the first judgement past 20 s: {(fRel - f0) / F:0.0} s)");
            var ts = s;
            Check(!AccessClear.Step(ref ts, false, K, true, true, f + 999, out ev) && ev == AccessClear.Event.None, "F2b: still released at the same edge after a long gap");
            var tc = new AccessClear.State { Key = K, Episode = 1, Last = 10 };
            var tn = new AccessClear.State { Key = K, Last = 10 };
            Check(AccessClear.Touch(ref tc, K, 500) && tc.Last == 500 && !AccessClear.Touch(ref tc, K2, 600) && tc.Last == 500
                && !AccessClear.Touch(ref tn, K, 600), "touch: keeps a live episode at the same edge fresh only");
            // F6: a person held by a standing vehicle is handed to the people pass: never re-held at that edge
            var dfr = default(AccessClear.State);
            AccessClear.Defer(ref dfr, K, 100);
            Check(dfr.Released == 1 && !AccessClear.Step(ref dfr, true, K, true, true, 116, out ev) && ev == AccessClear.Event.None
                && !AccessClear.Step(ref dfr, false, K, true, true, 2000, out _), "F6: deferred to the people pass: no B2 hold at that edge, also after a gap");
            Check(AccessClear.Step(ref dfr, true, K2, true, false, 2016, out ev) && ev == AccessClear.Event.HoldStart, "F6: the next access holds again");
            Check(AccessClear.EdgeKey(5, 1, 0, true) != AccessClear.EdgeKey(5, 1, 0, false) && AccessClear.EdgeKey(5, 1, 0, true) != AccessClear.EdgeKey(5, 1, 1, true)
                && AccessClear.EdgeKey(0, 0, 0, false) != 0u, "edge key: lane, span and direction; never 0");

            // room past (keep it clear), r = 0.3 m
            const float lo = 11f, hi = 17f, r = 0.3f;
            Check(AccessClear.RoomShort(true, lo, hi, false, 0f, true, 13f, r), "the person ahead stands on the access: no room");
            Check(AccessClear.RoomShort(true, lo, hi, false, 0f, true, 17.5f, r), "the person ahead stands 0.5 m past the far edge: no room (needs body + gap)");
            Check(!AccessClear.RoomShort(true, lo, hi, false, 0f, true, 17.9f, r), "0.9 m past the far edge: room");
            Check(!AccessClear.RoomShort(true, lo, hi, false, 0f, true, 10.5f, r), "the person ahead stands before the access: they queue before it anyway");
            Check(!AccessClear.RoomShort(true, lo, hi, false, 0f, false, 13f, r), "the person ahead walks: no hold (stock collision / queue)");
            Check(AccessClear.RoomShort(true, lo, hi, true, 14f, false, 0f, r) && AccessClear.RoomShort(true, lo, hi, true, 17.2f, false, 0f, r) && !AccessClear.RoomShort(true, lo, hi, true, 17.4f, false, 0f, r),
                "own final spot on the access (or within the body past it): no room");
            Check(AccessClear.RoomShort(false, lo, hi, false, 0f, true, 10.6f, r) && !AccessClear.RoomShort(false, lo, hi, false, 0f, true, 10.0f, r) && AccessClear.RoomShort(false, lo, hi, true, 12f, false, 0f, r),
                "walking back: mirrored");

            // waiting spot moves, both sides, never off the lane
            Check(AccessClear.MoveSpot(13f, 5f, lo, hi, 40f, AccessClear.SpotMargin, out float ns) && Math.Abs(ns - (lo - AccessClear.SpotMargin)) < 1e-5f, "spot on the access, person before it: just before the near edge (never enters)");
            Check(AccessClear.MoveSpot(13f, 30f, lo, hi, 40f, AccessClear.SpotMargin, out ns) && Math.Abs(ns - (hi + AccessClear.SpotMargin)) < 1e-5f, "person on the other side: just past the far edge");
            Check(AccessClear.MoveSpot(13f, 13.5f, lo, hi, 40f, AccessClear.SpotMargin, out ns) && ns < lo, "person standing on it: the nearer edge (shortest way off)");
            Check(AccessClear.MoveSpot(13f, 16f, lo, hi, 40f, AccessClear.SpotMargin, out ns) && ns > hi, "person standing nearer the far edge: off that side");
            Check(AccessClear.MoveSpot(1f, 0.2f, 0.3f, 6f, 40f, AccessClear.SpotMargin, out ns) && ns > 6f, "the near side is off the lane: the other side");
            Check(!AccessClear.MoveSpot(1f, 0.2f, 0.3f, 6f, 6.2f, AccessClear.SpotMargin, out ns) && ns == 1f, "no side fits on the lane: spot kept");
            Check(!AccessClear.MoveSpot(20f, 5f, lo, hi, 40f, AccessClear.SpotMargin, out ns) && ns == 20f, "a spot off the access is never moved");
            var spans = default(AccessClear.Spans);
            spans.Add(10f, 14f); spans.Add(14.3f, 18f);
            Check(AccessClear.MoveSpot(12f, 30f, spans, 40f, AccessClear.SpotMargin, out ns) && Math.Abs(ns - 18.6f) < 1e-4f, "two drives side by side: the moved spot skips the second one too");
            Check(AccessClear.MoveSpot(16f, 2f, spans, 40f, AccessClear.SpotMargin, out ns) && Math.Abs(ns - 9.4f) < 1e-4f, "and the other way");
            Check(spans.IndexOn(14.15f) < 0 && spans.IndexOn(14.3f) == 1 && spans.NextAhead(9f, true, 0.5f) == 0 && spans.NextAhead(12f, true, 0.5f) == 1
                && spans.NextAhead(16f, false, 0.5f) == 0 && spans.NextAhead(20f, false, 0.5f) == 1 && spans.NextAhead(30f, true, 0.5f) == -1, "spans: on / next ahead both ways");
            var full = default(AccessClear.Spans);
            for (int k = 0; k < 6; k++) full.Add(k * 2f, k * 2f + 1f);
            Check(full.Count == AccessClear.MaxAccesses && !full.Add(1f, 0.5f), "spans: capacity 4, empty span refused");

            // stop-waiter spot: the Fernbrook stop (fixture below)
            Check(AccessClear.MoveSpot(FbStop, FbStop - 15f, FbLo, FbHi, FbLane, AccessClear.SpotMargin, out ns) && ns < FbLo && FbLo - ns < 1f,
                "Fernbrook stop waiter from the west: waiting point just west of the drive");
            Check(AccessClear.MoveSpot(FbStop, FbStop + 15f, FbLo, FbHi, FbLane, AccessClear.SpotMargin, out ns) && ns > FbHi && ns - FbHi < 1f,
                "Fernbrook stop waiter from the east: just east of the drive (either side allowed)");
            Check(AccessClear.MoveSpot(FbStop, FbChild, FbLo, FbHi, FbLane, AccessClear.SpotMargin, out ns) && ns < FbLo, "the child standing on the drive at the stop: walks the short way off (west)");

            // waiting places (fix 2): a waiting queue never occupies a car access
            {
                float R = AccessClear.QueueReach(0.25f), G = AccessClear.PlaceGap(R), M = AccessClear.SpotMargin;
                Check(Math.Abs(R - 0.5f) < 1e-5f && Math.Abs(G - 1.1f) < 1e-5f, "place gap: two game queue areas (half width + 0.25 m) + 0.1 m");
                var sp = FbSpans();
                var oc = new B2Occ { Areas = new List<(float, float)>(), Reach = R };
                // the Fernbrook stop point lies on the drive: first places just off both edges, nearer the stop first
                var got = new List<float>();
                for (int k = 0; k < 12; k++)
                {
                    Check(AccessClear.WaitingPlace(FbStop, FbStop - 10f, sp, FbLane, M, G, ref oc, out float pl), $"place {k + 1} of 12 found");
                    got.Add(pl); oc.Areas.Add((pl, R));
                }
                Check(Math.Abs(got[0] - (FbLo - M)) < 1e-4f, $"first place: just west of the drive ({got[0]:0.00})");
                Check(got.All(g => AccessClear.IsPlace(g, sp, FbLane, M)) && !got.Any(g => g > FbLo - M && g < FbHi + M), "no place on the drive or within the margin: the queue skips it");
                Check(got.Contains(FbHi + M) && got.Count(g => g > FbHi) >= 3 && got.Count(g => g < FbLo) >= 6, $"both sides used (west {got.Count(g => g < FbLo)}, east {got.Count(g => g > FbHi)}): a gap in the queue the width of the drive + margins");
                var west = got.Where(g => g < FbLo).OrderByDescending(g => g).ToList();
                Check(Enumerable.Range(1, west.Count - 1).All(k => Math.Abs(west[k - 1] - west[k] - G) < 1e-3f), "places one gap apart (neighbours' queue areas never meet)");
                Check(Enumerable.Range(1, got.Count - 1).All(k => Math.Abs(got[k] - FbStop) >= Math.Abs(got[k - 1] - FbStop) - 1e-4f), "nearer the stop first");
                // stop point off the drive: the stop itself first, then the queue grows both ways and jumps the drive
                oc.Areas.Clear();
                Check(AccessClear.WaitingPlace(27.5f, 35f, sp, FbLane, M, G, ref oc, out float q0) && q0 == 27.5f, "a free stop point off the drive is the first place");
                oc.Areas.Add((27.5f, R));
                Check(AccessClear.WaitingPlace(27.5f, 35f, sp, FbLane, M, G, ref oc, out float q1) && Math.Abs(q1 - 28.6f) < 1e-3f, "tie-free: the next place 1.1 m on the nearer side");
                Check(AccessClear.WaitingPlace(27.5f, 10f, sp, FbLane, M, G, ref oc, out float q2) && Math.Abs(q2 - 28.6f) < 1e-3f, "the place below would be on the drive margin: the queue continues on the far side");
                for (float z = 28.6f; z < 36f; z += G) oc.Areas.Add((z, R));
                Check(AccessClear.WaitingPlace(27.5f, 10f, sp, FbLane, M, G, ref oc, out float q3) && Math.Abs(q3 - (FbLo - M)) < 1e-3f, $"once the east side is longer than the jump, the queue continues just west of the drive ({q3:0.00})");
                // pavement ends: one side off the lane = the other side; neither = no place
                var sp2 = default(AccessClear.Spans); sp2.Add(0.3f, 6f);
                oc.Areas.Clear();
                Check(AccessClear.WaitingPlace(1f, 0.2f, sp2, 40f, M, G, ref oc, out float e1) && Math.Abs(e1 - 6.6f) < 1e-4f, "lane start before the drive: the place is on the far side (never off the pavement, never into the road)");
                Check(!AccessClear.WaitingPlace(1f, 0.2f, sp2, 6.2f, M, G, ref oc, out float e2) && e2 == 1f, "drive covers the lane: no place on either side (reported, spot kept)");
                var full2 = new B2Occ { Areas = new List<(float, float)> { (20f, 100f) }, Reach = R };
                Check(!AccessClear.WaitingPlace(FbStop, 0f, sp, FbLane, M, G, ref full2, out _), "every place taken: no place (counted as 'no waiting place')");
                // a waiter already on the drive: walks off the short way when free; behind a standing queue its side is closed
                oc.Areas.Clear();
                Check(AccessClear.WaitingPlace(FbStop, 21f, sp, FbLane, M, G, ref oc, out float w1) && w1 < FbLo, "a waiter standing on the drive gets the nearest free place off it");
                oc.Areas.Add((21f - 1e4f, 1e4f));   // a standing person ahead to the west: everything past them is closed (the old queue flip)
                Check(AccessClear.WaitingPlace(FbStop, 21f, sp, FbLane, M, G, ref oc, out float w2) && Math.Abs(w2 - (FbHi + M)) < 1e-4f, "behind a queue on the drive: leaves by the other edge");
                // fix 3 (F2): a waiter inside the drive takes the free place nearest to THEM (shortest way off), not nearest the stop
                oc.Areas.Clear();
                Check(AccessClear.WaitingPlace(FbStop, 26f, sp, FbLane, M, G, ref oc, out float w3) && Math.Abs(w3 - (FbHi + M)) < 1e-4f,
                    $"F2: a waiter standing at the east end of the drive leaves east (0.5 m), not west to the stop-nearest place ({w3:0.00})");
                for (float z = FbHi + M; z <= FbLane; z += G) oc.Areas.Add((z, R));
                Check(AccessClear.WaitingPlace(FbStop, 26f, sp, FbLane, M, G, ref oc, out float w4) && Math.Abs(w4 - (FbLo - M)) < 1e-4f,
                    "F2: that side has no free place: the stop-nearest free place (west)");
                oc.Areas.Clear(); oc.Areas.Add((FbHi + M, R));
                Check(AccessClear.WaitingPlace(FbStop, 26f, sp, FbLane, M, G, ref oc, out float w5) && Math.Abs(w5 - (FbHi + M + G)) < 1e-3f,
                    "F2: the nearest free place on the person's side (one gap further), still the short way off");
                // fix 3 (F5): a waiter kept at the near edge too long waits on their own side (never on or across the drive)
                oc.Areas.Clear();
                Check(AccessClear.OwnSidePlace(FbLo, FbHi, true, 15f, sp, FbLane, M, G, ref oc, out float o1) && Math.Abs(o1 - (FbLo - M)) < 1e-4f, "F5: walking east, own side = just west of the drive");
                Check(AccessClear.OwnSidePlace(FbLo, FbHi, false, 30f, sp, FbLane, M, G, ref oc, out float o2) && Math.Abs(o2 - (FbHi + M)) < 1e-4f, "F5: walking west, own side = just east of it");
                oc.Areas.Add((FbLo - M, R));
                Check(AccessClear.OwnSidePlace(FbLo, FbHi, true, 15f, sp, FbLane, M, G, ref oc, out float o3) && Math.Abs(o3 - (FbLo - M - G)) < 1e-3f, "F5: the edge place taken: the next one back on the same side");
                oc.Areas.Clear(); oc.Areas.Add((10f, 100f));
                Check(!AccessClear.OwnSidePlace(FbLo, FbHi, true, 15f, sp, FbLane, M, G, ref oc, out _), "F5: own side full: no place (keeps waiting, never across)");
                var gu = default(AccessClear.State);
                uint gf = 1000; AccessClear.Step(ref gu, false, K, true, false, gf, false, out _);
                Check(!AccessClear.WaiterGivesUp(gu, gf + (uint)(19.9f * F)) && AccessClear.WaiterGivesUp(gu, gf + (uint)(20f * F)) && !AccessClear.WaiterGivesUp(default, gf + 5000),
                    $"F5: a waiter gives up crossing after {AccessClear.WaiterEdgeSeconds} s held at the edge (no episode = never)");
                // fix 3 (F1): a group leader's place reserves room for its followers
                Check(Math.Abs(AccessClear.GroupReach(R, 0, G) - R) < 1e-6f && Math.Abs(AccessClear.GroupReach(R, 2, G) - (R + G)) < 1e-5f
                    && Math.Abs(AccessClear.GroupReach(R, 99, G) - (R + AccessClear.MaxGroup * 0.5f * G)) < 1e-4f, "F1: group reach = reach + half a gap per follower (capped)");
                oc.Areas.Clear(); oc.Areas.Add((FbLo - M, AccessClear.GroupReach(R, 2, G)));
                Check(AccessClear.WaitingPlace(FbStop, 10f, sp, FbLane, M, G, ref oc, out float gp1) && Math.Abs(gp1 - (FbLo - M - 2f * G)) < 1e-3f,
                    $"F1: a family of 3 at the west place: the next waiter skips the place next to it (reserved for the family, {gp1:0.00})");
                var oc1 = new B2Occ { Areas = new List<(float, float)> { (FbLo - M, R) }, Reach = AccessClear.GroupReach(R, 2, G) };
                Check(AccessClear.WaitingPlace(FbStop, 10f, sp, FbLane, M, G, ref oc1, out float gp2) && Math.Abs(gp2 - (FbLo - M - 2f * G)) < 1e-3f,
                    $"F1: a family leader needs room for its group: not next to a waiter ({gp2:0.00})");
                // fix 3 (F6): "no waiting place" once per person
                var npS = default(AccessClear.State);
                Check(AccessClear.FirstNoPlace(ref npS, 100) && !AccessClear.FirstNoPlace(ref npS, 116) && npS.Seen == 116, "F6: no waiting place counted once per person");
                AccessClear.Step(ref npS, false, K2, true, false, 200, out _);
                Check(npS.NoPlaceCounted == 1 && npS.Seen == 116 && !AccessClear.FirstNoPlace(ref npS, 216), "F6: kept across a new hold episode");
                Check(!AccessClear.Stale(npS, 216 + 4000, 4096) && AccessClear.Stale(new AccessClear.State { Last = 10, Seen = 10 }, 5000, 4096)
                    && !AccessClear.Stale(new AccessClear.State { Last = 10, Seen = 4000 }, 5000, 4096), "F6: the sweep keeps a person seen without a place");
                // chained drives: a place never lands between them when the gap is under the margins
                var sp3 = default(AccessClear.Spans); sp3.Add(10f, 14f); sp3.Add(14.8f, 18f);
                oc.Areas.Clear();
                Check(AccessClear.WaitingPlace(12f, 30f, sp3, 40f, M, G, ref oc, out float c1) && Math.Abs(c1 - 9.4f) < 1e-4f, "two drives side by side: the nearer free place, never between them");
                oc.Areas.Add((9.4f, R));
                Check(AccessClear.WaitingPlace(12f, 30f, sp3, 40f, M, G, ref oc, out float c2) && Math.Abs(c2 - 8.3f) < 1e-3f, "next: 8.3 m (west, 3.7 m) before 18.6 m (east, 6.6 m)");
                // claims: a standing waiter keeps their place against a walker
                Check(AccessClear.ClaimHolds(18.9f, 18.9f, 25f) && !AccessClear.ClaimHolds(18.9f, 30f, 19.5f), "a claim holds unless the other person is nearer to the place");
                // boarding reach: places stay on the stop's lane (RouteUtils.GetBoardingVehicle needs the stop's edge only)
                Check(!AccessClear.IsPlace(-0.1f, sp, FbLane, M) && !AccessClear.IsPlace(FbLane + 0.1f, sp, FbLane, M) && AccessClear.IsPlace(0f, sp, FbLane, M),
                    "boarding reach: a place is always on the stop's lane");
                // no max wait for waiters
                var wsS = default(AccessClear.State);
                uint wf = 1000; bool wh = AccessClear.Step(ref wsS, false, K, true, false, wf, false, out ev);
                for (int k = 0; k < 400 && wh; k++) { wf += 16; wh = AccessClear.Step(ref wsS, true, K, true, false, wf, false, out ev); }
                Check(wh && ev == AccessClear.Event.None, "waiter: give-way hold without max wait (100 s and still waiting, off the drive)");
            }

            // counters text
            var d = new long[AccessClearCounts.Count];
            Check(!AccessClearCounts.Any(d) && AccessClearCounts.Format(d, false).Contains("counting only"), "counters: nothing counted = no log line; off = counting only");
            d[AccessClearCounts.PeopleStanding] = 12; d[AccessClearCounts.CarStepsHeld] = 3; d[AccessClearCounts.StopSpotsMoved] = 2; d[AccessClearCounts.SpotsMoved] = 2;
            string t = AccessClearCounts.Format(d, true);
            Check(AccessClearCounts.Any(d) && t.Contains("standing 12") && t.Contains("car-steps held by a person 3") && t.Contains("(stop waiters 2)") && t.Contains("on)"), "counters text");
            Check(AccessClearCounts.Format(new long[2], true).Contains("n/a"), "counters text: short array = n/a");
            var d2 = new long[AccessClearCounts.Count];
            d2[AccessClearCounts.PlaceCapHits] = 4; d2[AccessClearCounts.OwnSidePlaces] = 2;
            string t2 = AccessClearCounts.Format(d2, true);
            Check(AccessClearCounts.Any(d2) && t2.Contains("place cap hits 4") && t2.Contains("own-side places 2") && !AccessClearCounts.Format(d, true).Contains("place cap hits"),
                "F3 / F5 counters: place cap hits and own-side places shown when counted");
            Check(!AccessClear.DefaultOn, "default off (research JR-T-034: on after a live check)");
        }

        // ---- Fernbrook fixture (owner screenshot 23 Nov, brief coordinates; metres along the Fernbrook pavement) ----
        // Stop 1201920:1 waiting point (983.4, 755.0), the drive of 298 Fernbrook Street at (987, 753), child 299781:3 at
        // (983.5, 753.7) in the SUV's way (B1 floor, jr_access_person_in_way). The live overlap bounds could not be read (no
        // lane reader in the bridge; the game closed during the job): ESTIMATE = the turning SUV's sweep over the 3.5 m pavement
        // plus lane widths, 7 m, with the stop point 0.5 m inside its west end (the child, at the stop, was in the car's way).
        private const float FbLane = 40f, FbLo = 19.5f, FbHi = 26.5f, FbStop = 20.0f, FbChild = 20.1f;
        private const float FbWayA = 19.9f, FbWayB = 26.1f;   // the SUV's range on the pavement (PersonInWay range)

        internal enum B2Policy { Off, V150, B2 }

        internal struct B2Result
        {
            public int StandInner, Cars, StandSteps, StandFirst10, StandLast30, CarHeldSteps, PushedInWay, TrappedHolds, Boarded, SpotsMoved, NoPlace, GiveWayHolds, RoomHolds, MaxWaits, StopGo, PeoplePasses, Queued;
            public int LeftWaiting, OwnSide, FamilyMovesMax, FamilyMovesMin, FamilyStandInner;
            public float FreeFirst, PersonWait, MaxHold, MaxHoldWaiter, CarWait, ClearedAt, FreeAt, FirstCarAt;
            public override string ToString() =>
                $"cars {Cars}, standing on the drive {StandSteps} (of it past the edge tolerance {StandInner}), car held by a person {CarHeldSteps}, car wait {CarWait:0}s, people wait {PersonWait:0}s, boarded {Boarded} (left waiting at the end {LeftWaiting}), " +
                $"places given {SpotsMoved}, no place {NoPlace}, queued stops {Queued}, holds give-way {GiveWayHolds} / room {RoomHolds}, max-wait releases {MaxWaits}, longest hold walking {MaxHold:0.0}s / waiting {MaxHoldWaiter:0.0}s, " +
                $"stop-go {StopGo}, people passes {PeoplePasses}, into a person in the way {PushedInWay}, held inside {TrappedHolds}, own-side places {OwnSide}";
        }

        private sealed class B2Person
        {
            public float Pos, Dir, Spot, Stop, HeldFor, HoldRun, LastClear = -99f, AreaLo = 1f, AreaHi = -1f;
            public bool Waiter, Standing, Done, StockHeld, QueuedBehind, NoPlaceCounted;
            /// <summary>Group follower (GroupMember): never placed by B2, follows the leader's spot (the game's group job).</summary>
            public B2Person Leader;
            public int Followers, Moves;
            public AccessClear.State St;
            public bool HasSt;
            public uint HoldKey;
        }

        private const float B2Dt = 16f / 60f;   // one person / car update (16 frames), as the game's slices
        private const float B2Walk = 1.3f, B2QueueGap = 0.8f, B2Radius = 0.3f, B2Pass = 0.5f;
        /// <summary>The game's queue area radius for a 0.5 m wide body (CreatureUtils.GetQueueArea: half width + 0.25).</summary>
        private static readonly float B2Reach = AccessClear.QueueReach(0.25f);

        /// <summary>Test view of the other waiters' areas (centre, radius) for AccessClear.WaitingPlace.</summary>
        internal struct B2Occ : AccessClear.IPlaceTaken
        {
            public List<(float c, float r)> Areas;
            public float Reach;
            public bool Taken(float place)
            {
                foreach (var a in Areas) if (AccessClear.Meets(place, Reach, a.c, a.r)) return true;
                return false;
            }
        }

        private static AccessClear.Spans FbSpans()
        {
            var sp = default(AccessClear.Spans);
            sp.Add(FbLo, FbHi);
            return sp;
        }

        /// <summary>
        /// 1-D model of the Fernbrook stop: bus stop waiters (arrive either side, walk to their spot, board every busGap s),
        /// through walkers (weave past standing people as the game's Limit push), and cars turning into the drive (one at a
        /// time). Game parts: the waiter queue as the game builds it (CreatureCollisionIterator.ShouldQueue: a walker stops
        /// behind a standing waiter in its path only when that waiter's queue area meets the walker's target area; a waiter
        /// who reached their spot has an area at their position, one who queued the union up to their target), else they pass
        /// at the game's minimum speed; people wait at the drive edge for a car covering it (CheckOverlapLane); the car brakes
        /// for a walking person in its range, creeps past a standing one in stock, JR 1.5.0 full-stops for a standing person in
        /// its way (B1 floor) and passes people after 2 s. B2 = Core AccessClear (waiting places, give-way, room, state).
        /// crowd = waiters already standing at their spots around the stop point at t = 0 (the live case).
        /// </summary>
        internal static B2Result B2Run(int seed, B2Policy pol, float seconds, float waiterGap, float walkerGap, float carGap, float busGap, int crowd, float stop = FbStop, bool westOnly = false, int family = 0)
        {
            var rng = new Random(seed);
            var people = new List<B2Person>();
            var res = default(B2Result);
            res.ClearedAt = -1f; res.FreeAt = -1f; res.FirstCarAt = -1f; res.FreeFirst = -1f;
            float nextWaiter = waiterGap * (float)rng.NextDouble(), nextWalker = walkerGap * (float)rng.NextDouble(), nextCar = crowd > 0 ? 0f : carGap * (float)rng.NextDouble(), nextBus = busGap;
            float carX = 0f, carV = 0f, carStood = 0f;
            bool car = false;
            const float carLen = 4.5f, pave = 3.5f;
            AccessClear.Spans spans = FbSpans();
            float gap = AccessClear.PlaceGap(B2Reach), R = B2Reach;
            for (int c = 0; c < crowd; c++)
            {
                float at = stop + (c % 2 == 0 ? 1 : -1) * 0.4f * (c / 2) + 0.1f;
                people.Add(new B2Person { Pos = at, Dir = 1f, Spot = at, Stop = stop, Waiter = true, Standing = true, AreaLo = at - R, AreaHi = at + R });   // already waiting (F1)
            }
            // a family (leader + followers) standing together on the drive at the stop (F1)
            var fam = new List<B2Person>();
            for (int c = 0; c < family; c++)
            {
                float at = stop + 0.15f;
                var fp = new B2Person { Pos = at, Dir = 1f, Spot = at, Stop = stop, Waiter = true, Standing = true, AreaLo = at - R, AreaHi = at + R };
                if (c > 0) { fp.Leader = fam[0]; fam[0].Followers++; }
                fam.Add(fp); people.Add(fp);
            }
            float lastStand = -1f, lastAny = -1f;
            uint frame = 100000;
            var occ = new B2Occ { Areas = new List<(float, float)>(), Reach = R };
            // the other waiters' places (as the system's Others): a follower with its leader is covered by the leader's room (F1)
            void BuildOcc(B2Person p)
            {
                occ.Areas.Clear();
                occ.Reach = AccessClear.GroupReach(R, p.Followers, gap);
                if (p.Standing && p.QueuedBehind && AccessClear.On(p.Pos, FbLo, FbHi))
                    occ.Areas.Add(p.Dir > 0f ? (p.Pos + 1e4f, 1e4f) : (p.Pos - 1e4f, 1e4f));
                foreach (var o in people)
                {
                    if (o == p || o.Done || !o.Waiter) continue;
                    if (o.Leader != null && !o.Leader.Done) continue;
                    float oR = AccessClear.GroupReach(R, o.Followers, gap);
                    if (AccessClear.IsPlace(o.Spot, spans, FbLane, AccessClear.SpotMargin) && AccessClear.ClaimHolds(o.Spot, o.Pos, p.Pos)) occ.Areas.Add((o.Spot, oR));
                    if (o.Standing && AccessClear.IsPlace(o.Pos, spans, FbLane, AccessClear.SpotMargin)) occ.Areas.Add((o.Pos, oR));
                }
            }
            // F5: a waiter kept at the near edge too long gets a place on their own side
            bool GiveUp(B2Person p, bool forward)
            {
                if (p.Leader != null || !AccessClear.WaiterGivesUp(p.St, frame)) return false;
                BuildOcc(p);
                if (!AccessClear.OwnSidePlace(FbLo, FbHi, forward, p.Pos, spans, FbLane, AccessClear.SpotMargin, gap, ref occ, out float own)) return false;
                p.Spot = own; p.Moves++; res.OwnSide++;
                return true;
            }
            for (float t = 0f; t < seconds; t += B2Dt, frame += 16)
            {
                if (t >= nextWaiter)
                {
                    bool west = westOnly || rng.NextDouble() < 0.5;
                    people.Add(new B2Person { Pos = west ? 0f : FbLane, Dir = west ? 1f : -1f, Spot = stop, Stop = stop, Waiter = true });
                    nextWaiter = t + waiterGap * (0.5f + (float)rng.NextDouble());
                }
                if (t >= nextWalker)
                {
                    bool west = rng.NextDouble() < 0.5;
                    people.Add(new B2Person { Pos = west ? 0f : FbLane, Dir = west ? 1f : -1f, Spot = west ? FbLane + 1f : -1f });
                    nextWalker = t + walkerGap * (0.5f + (float)rng.NextDouble());
                }
                if (t >= nextBus)
                {
                    foreach (var p in people) if (!p.Done && p.Waiter && p.Standing && Math.Abs(p.Pos - stop) < 15f) { p.Done = true; res.Boarded++; }
                    nextBus = t + busGap;
                }
                if (!car && t >= nextCar) { car = true; carX = -40f; carV = 10f; carStood = 0f; }
                bool carOn = car && carX >= 0f && carX - carLen < pave;
                float carReach = carV * carV / 10f + carV * 0.5f;
                bool carCovering = car && (carOn || (carV > 0.5f && -carX <= carReach + 1f));

                foreach (var p in people)
                {
                    if (p.Done) continue;
                    float before = p.Pos;
                    // B2: a waiting queue never occupies the drive: the waiter's place = first free place nearest the stop off it
                    float spotBefore = p.Spot;
                    // F1: a group follower follows the leader's spot (the game rebuilds its path every update); B2 never places it
                    if (p.Leader != null && !p.Leader.Done) p.Spot = p.Leader.Spot;
                    else if (pol == B2Policy.B2 && p.Waiter)
                    {
                        BuildOcc(p);
                        if (!AccessClear.IsPlace(p.Spot, spans, FbLane, AccessClear.SpotMargin) || occ.Taken(p.Spot))
                        {
                            if (AccessClear.WaitingPlace(p.Stop, p.Pos, spans, FbLane, AccessClear.SpotMargin, gap, ref occ, out float place))
                            {
                                if (Math.Abs(place - p.Spot) >= 0.05f) { p.Spot = place; res.SpotsMoved++; }
                            }
                            else
                            {
                                if (!p.NoPlaceCounted) { p.NoPlaceCounted = true; res.NoPlace++; }   // F6: once per person
                                if (AccessClear.MoveSpot(p.Spot, p.Pos, FbLo, FbHi, FbLane, AccessClear.SpotMargin, out float ms)) p.Spot = ms;
                            }
                        }
                    }
                    if (Math.Abs(p.Spot - spotBefore) >= 0.05f) p.Moves++;
                    float target = p.Spot;
                    if (Math.Abs(target - p.Pos) < 0.05f)
                    {
                        p.Standing = true; p.QueuedBehind = false;
                        p.AreaLo = p.Pos - R; p.AreaHi = p.Pos + R;   // SetQueuePosition: the area at their own position
                        if (!p.Waiter) { p.Done = true; }
                        continue;
                    }
                    float dir = target > p.Pos ? 1f : -1f;
                    p.Dir = dir;
                    bool forward = dir > 0f;
                    float next = p.Pos + dir * B2Walk * B2Dt;
                    if (forward ? next > target : next < target) next = target;
                    // the game's waiter queue: the nearest standing waiter ahead in the path; queue behind them only when their
                    // queue area meets this person's target area, else pass at the game's minimum speed
                    bool aheadStanding = false, queued = false;
                    float ahead = 0f;
                    if (p.Waiter)
                    {
                        float best = float.MaxValue;
                        B2Person blk = null;
                        foreach (var o in people)
                        {
                            if (o == p || o.Done || !o.Waiter || !o.Standing) continue;
                            if ((p.Leader ?? p) == (o.Leader ?? o)) continue;   // a group does not queue behind itself
                            float rel = (o.Pos - p.Pos) * dir;
                            if (rel > 0.01f && rel < best) { best = rel; ahead = o.Pos; blk = o; }
                        }
                        if (blk != null && (target - p.Pos) * dir > best - B2QueueGap)
                        {
                            aheadStanding = true;
                            bool meets = blk.AreaHi >= blk.AreaLo && blk.AreaHi > target - R && blk.AreaLo < target + R;
                            float stopAt = ahead - dir * B2QueueGap;
                            if (meets)
                            {
                                queued = true;
                                if (forward ? next > stopAt : next < stopAt) next = forward ? Math.Max(p.Pos, stopAt) : Math.Min(p.Pos, stopAt);
                                if (Math.Abs(next - p.Pos) < 0.01f)
                                {
                                    // stopped in the queue: the union area up to their target (CreatureUtils.SetQueue)
                                    p.AreaLo = Math.Min(blk.AreaLo, Math.Min(p.Pos, target) - R);
                                    p.AreaHi = Math.Max(blk.AreaHi, Math.Max(p.Pos, target) + R);
                                }
                            }
                            else if (best < B2QueueGap)
                            {
                                float slow = p.Pos + dir * B2Pass * B2Dt;
                                if (forward ? next > slow : next < slow) next = slow;
                            }
                        }
                    }
                    p.QueuedBehind = queued;
                    float edge = forward ? FbLo : FbHi;
                    bool before0 = AccessClear.BeforeAccess(p.Pos, FbLo, FbHi, forward);
                    bool entering = before0 && (forward ? next > edge : next < edge);
                    // stock: the game's clamp at the drive edge while a car covers it; JR people pass after 2 s of a standing car on it
                    uint key = AccessClear.EdgeKey(0, 0, 0, forward);
                    if (entering && carCovering)
                    {
                        bool standingCar = carOn && carV < 0.5f;
                        // F6: held by a standing car = the people pass's hold: B2 hands the person over (AccessClear.Defer)
                        if (pol == B2Policy.B2 && standingCar) { if (!p.HasSt) p.St = default; AccessClear.Defer(ref p.St, key, frame); p.HasSt = true; }
                        // F2: the game's clamp holds them at the edge for a moving car: the episode stays alive (AccessClear.Touch)
                        else if (pol == B2Policy.B2 && p.HasSt && AccessClear.Touch(ref p.St, key, frame) && p.Waiter) GiveUp(p, forward);
                        if (pol != B2Policy.Off && standingCar && p.HeldFor >= 2f) { res.PeoplePasses++; p.HeldFor = 0f; }
                        else { next = edge; p.HeldFor += B2Dt; res.PersonWait += B2Dt; p.StockHeld = true; }
                    }
                    else { p.HeldFor = 0f; p.StockHeld = false; }
                    // B2: give way / room, only before the near edge with the target past it
                    if (pol == B2Policy.B2 && before0 && AccessClear.TargetPast(next + dir * 1f, FbLo, FbHi, forward) && !p.StockHeld)
                    {
                        float clear = AccessClear.ClearTime(p.Pos, FbLo, FbHi, forward, B2Walk);
                        bool busy = car && !carOn && carX < 0f && AccessClear.CarBlocks(-carX, carV, carV * carV / 10f, clear);
                        bool room = !p.Waiter && AccessClear.RoomShort(forward, FbLo, FbHi, false, 0f, aheadStanding, ahead, B2Radius);
                        bool fresh = AccessClear.Fresh(p.HasSt, p.St, frame);
                        bool hold = AccessClear.Step(ref p.St, fresh, key, busy, room, frame, !p.Waiter, out var ev);
                        p.HasSt = true;
                        if (ev == AccessClear.Event.HoldStart)
                        {
                            if (p.St.Kind == AccessClear.KindGiveWay) res.GiveWayHolds++; else res.RoomHolds++;
                            if (t - p.LastClear < AccessClear.CommitSeconds + 0.01f) res.StopGo++;
                        }
                        if (ev == AccessClear.Event.Cleared) p.LastClear = t;
                        if (ev == AccessClear.Event.MaxWait) res.MaxWaits++;
                        if (hold && p.Waiter) GiveUp(p, forward);   // F5: still kept at the edge this step, never onto the drive
                        if (hold)
                        {
                            if (AccessClear.On(p.Pos, FbLo + AccessClear.EdgeTolerance, FbHi - AccessClear.EdgeTolerance)) res.TrappedHolds++;
                            if (forward ? next > edge : next < edge) next = forward ? Math.Max(p.Pos, Math.Min(next, edge)) : Math.Min(p.Pos, Math.Max(next, edge));
                            // longest hold = the person's TOTAL B2 hold at this access edge (all holds of the episode, F2)
                            if (p.HoldKey != key) { p.HoldKey = key; p.HoldRun = 0f; }
                            p.HoldRun += B2Dt; res.PersonWait += B2Dt;
                            if (p.Waiter) { if (p.HoldRun > res.MaxHoldWaiter) res.MaxHoldWaiter = p.HoldRun; }
                            else if (p.HoldRun > res.MaxHold) res.MaxHold = p.HoldRun;
                        }
                    }
                    p.Pos = next;
                    bool wasStanding = p.Standing;
                    p.Standing = Math.Abs(p.Pos - before) < 0.01f;
                    if (p.Standing && !wasStanding && queued) res.Queued++;
                    if (p.Standing && !queued) { p.AreaLo = 1f; p.AreaHi = -1f; }   // held at the edge: the crossing's queue, not the stop's
                    if (!p.Standing) { p.AreaLo = 1f; p.AreaHi = -1f; }
                    if (!p.Waiter && (p.Pos < 0f || p.Pos > FbLane)) p.Done = true;
                }
                people.RemoveAll(q => q.Done);

                int onDrive = 0, anyOnDrive = 0, inner = 0;
                foreach (var p in people)
                {
                    // in the SUV's way (walking or standing): the drive is not free
                    if (AccessCrossing.PersonInWay(p.Pos / FbLane, FbWayA / FbLane, FbWayB / FbLane, FbLane)) anyOnDrive++;
                    if (!AccessClear.On(p.Pos, FbLo, FbHi) || !p.Standing) continue;
                    onDrive++;
                    if (AccessClear.On(p.Pos, FbLo + AccessClear.EdgeTolerance, FbHi - AccessClear.EdgeTolerance)) { inner++; if (fam.Contains(p) && t > 5f) res.FamilyStandInner++; }
                }
                res.StandSteps += onDrive;
                res.StandInner += inner;
                if (t < 10f) res.StandFirst10 += onDrive;
                if (t >= seconds - 30f) res.StandLast30 += onDrive;
                if (inner > 0) lastStand = t;
                if (anyOnDrive > 0) lastAny = t;
                else if (res.FreeFirst < 0f) res.FreeFirst = t;
                if (!car) continue;

                // the car: brakes for a walking person in its range, creeps past a standing one (stock) / full stop for one in its way (JR)
                float limit = 10f, turn = 4f;
                if (carX < -5f) limit = Math.Max(turn, (float)Math.Sqrt(turn * turn + 2f * 3f * (-5f - carX)));
                else limit = turn;
                bool byPerson = false, standingInWay = false;
                if (carX - carLen < pave)
                {
                    foreach (var p in people)
                    {
                        bool inWay = AccessCrossing.PersonInWay(p.Pos / FbLane, FbWayA / FbLane, FbWayB / FbLane, FbLane);
                        bool beside = AccessClear.On(p.Pos, FbLo - 0.5f, FbHi + 0.5f);
                        if (!inWay && !beside) continue;
                        if (-carX > 25f) continue;
                        float vStop = carX < -0.5f ? (float)Math.Sqrt(2f * 5f * Math.Max(0f, -0.5f - carX)) : 0f;
                        float v;
                        if (!p.Standing) v = inWay ? vStop : limit;
                        else
                        {
                            if (inWay) standingInWay = true;
                            bool full = pol != B2Policy.Off && inWay;
                            v = full ? vStop : CrossingPush.CreepSpeed;
                        }
                        if (v < limit) { limit = v; if (v < CrossingPush.CreepSpeed) byPerson = true; }
                    }
                }
                if (carOn && carV >= 0.5f && standingInWay) res.PushedInWay++;
                carV = limit < carV ? Math.Max(limit, carV - 8f * B2Dt) : Math.Min(limit, carV + 3f * B2Dt);
                if (carV < 0.5f) { carStood += B2Dt; res.CarWait += B2Dt; if (byPerson) res.CarHeldSteps++; }
                else carStood = 0f;
                carX += carV * B2Dt;
                if (carX - carLen > pave + 2f)
                {
                    car = false; res.Cars++;
                    if (res.FirstCarAt < 0f) res.FirstCarAt = t;
                    nextCar = t + carGap * (0.5f + (float)rng.NextDouble());
                }
            }
            // cleared for good: after the last step with anyone standing on the drive past the edge tolerance (ClearedAt) / anyone
            // at all in the SUV's way (FreeAt); -1 = still occupied at the end
            res.ClearedAt = lastStand < 0f ? 0f : lastStand + B2Dt >= seconds - 0.01f ? -1f : lastStand + B2Dt;
            foreach (var p in people) if (p.Waiter && !p.Done) res.LeftWaiting++;
            if (fam.Count > 0) { res.FamilyMovesMax = fam.Max(q => q.Moves); res.FamilyMovesMin = fam.Min(q => q.Moves); }
            res.FreeAt = lastAny < 0f ? 0f : lastAny + B2Dt >= seconds - 0.01f ? -1f : lastAny + B2Dt;
            return res;
        }

        private static B2Result B2Sum(B2Result a, B2Result b) => new B2Result
        {
            Cars = a.Cars + b.Cars, OwnSide = a.OwnSide + b.OwnSide, StandInner = a.StandInner + b.StandInner, LeftWaiting = a.LeftWaiting + b.LeftWaiting, NoPlace = a.NoPlace + b.NoPlace, Queued = a.Queued + b.Queued, StandSteps = a.StandSteps + b.StandSteps, CarHeldSteps = a.CarHeldSteps + b.CarHeldSteps, PushedInWay = a.PushedInWay + b.PushedInWay,
            TrappedHolds = a.TrappedHolds + b.TrappedHolds, Boarded = a.Boarded + b.Boarded, SpotsMoved = a.SpotsMoved + b.SpotsMoved, GiveWayHolds = a.GiveWayHolds + b.GiveWayHolds,
            RoomHolds = a.RoomHolds + b.RoomHolds, MaxWaits = a.MaxWaits + b.MaxWaits, StopGo = a.StopGo + b.StopGo, PeoplePasses = a.PeoplePasses + b.PeoplePasses,
            PersonWait = a.PersonWait + b.PersonWait, CarWait = a.CarWait + b.CarWait, MaxHold = Math.Max(a.MaxHold, b.MaxHold), MaxHoldWaiter = Math.Max(a.MaxHoldWaiter, b.MaxHoldWaiter),
        };

        private static string B2T(float t) => t < 0f ? "never" : t.ToString("0.0") + " s";

        private static void AccessClearSceneTests()
        {
            // 1. the live case: a crowd of 12 standing at the Fernbrook stop (spread over the drive), an SUV turning in at once,
            //    the bus at 60 s
            B2Result o = B2Run(7, B2Policy.Off, 90f, 1e9f, 1e9f, 1e9f, 60f, 12), v = B2Run(7, B2Policy.V150, 90f, 1e9f, 1e9f, 1e9f, 60f, 12), b = B2Run(7, B2Policy.B2, 90f, 1e9f, 1e9f, 1e9f, 60f, 12);
            Console.WriteLine($"  Fernbrook crowd (12 waiting over the drive, SUV turning in at 0 s, bus at 60 s, 90 s): off [{o}] | 1.5.0 [{v}] | B2 [{b}]");
            Console.WriteLine($"  crowd: standing-on-drive person-steps off {o.StandSteps}, 1.5.0 {v.StandSteps}, B2 {b.StandSteps} (past the edge tolerance: 1.5.0 {v.StandInner}, B2 {b.StandInner});"
                + $" nobody standing on the drive from: 1.5.0 {B2T(v.ClearedAt)}, B2 {B2T(b.ClearedAt)}; nobody in the SUV's way first at: 1.5.0 {B2T(v.FreeFirst)}, B2 {B2T(b.FreeFirst)};"
                + $" SUV in at: off {B2T(o.FirstCarAt)}, 1.5.0 {B2T(v.FirstCarAt)}, B2 {B2T(b.FirstCarAt)}");
            Check(o.PushedInWay > 0, "stock: the SUV creeps into people standing in its way");
            Check(v.FirstCarAt >= 59f && v.CarHeldSteps > 150, "1.5.0: the SUV is held by the crowd until the bus takes them (the live case: jr_access_person_in_way)");
            Check(b.ClearedAt >= 0f && b.ClearedAt <= 3f && b.FreeFirst >= 0f && b.FreeFirst <= 6f && b.StandInner == 0,
                $"B2 crowd: the drive clears within a few seconds (nobody standing on it {B2T(b.ClearedAt)}, nobody in the SUV's way {B2T(b.FreeFirst)})");
            Check(b.CarWait < 0.5f && b.CarHeldSteps == 0 && b.FirstCarAt <= o.FirstCarAt + 0.3f, "B2 crowd: the SUV is not slowed by the crowd at all (as with nobody there)");
            Check(b.FirstCarAt >= 0f && b.FirstCarAt <= 15f && b.Cars == 1, $"B2 crowd: the SUV gets in ({B2T(b.FirstCarAt)})");
            Check(b.PushedInWay == 0 && v.PushedInWay == 0 && b.TrappedHolds == 0, "B2 safety: never into a person in the way, nobody held on the drive");
            Check(b.Boarded == 12 && v.Boarded == 12, $"crowd: everyone boards the bus (B2 {b.Boarded}, 1.5.0 {v.Boarded})");
            Check(b.SpotsMoved >= 8 && b.NoPlace == 0, $"B2 crowd: the waiters on or near the drive got free places off it ({b.SpotsMoved}), no 'no place'");

            // 1b. fix 3 (F1): a family of 3 (leader + 2 GroupMember followers) waiting at the stop on the drive: the leader is
            //     placed once, the followers follow it (one move each), no shuffling; alone and inside the crowd of 12
            B2Result fa = B2Run(7, B2Policy.B2, 90f, 1e9f, 1e9f, 1e9f, 60f, 0, family: 3);
            B2Result fc = B2Run(7, B2Policy.B2, 90f, 1e9f, 1e9f, 1e9f, 60f, 12, family: 3);
            B2Result fcLong = B2Run(7, B2Policy.B2, 300f, 1e9f, 1e9f, 1e9f, 1e9f, 12, family: 3);
            B2Result fcShort = B2Run(7, B2Policy.B2, 90f, 1e9f, 1e9f, 1e9f, 1e9f, 12, family: 3);
            Console.WriteLine($"  family of 3 at the stop: alone [{fa}] family moves {fa.FamilyMovesMin}..{fa.FamilyMovesMax}; with the crowd of 12 [{fc}] family moves {fc.FamilyMovesMin}..{fc.FamilyMovesMax}; no bus 90 s / 300 s places given {fcShort.SpotsMoved} / {fcLong.SpotsMoved}");
            Check(fa.FamilyMovesMin == 1 && fa.FamilyMovesMax == 1 && fa.SpotsMoved == 1, $"F1: a family of 3 waiting on the drive: one move each (the leader placed once, followers follow), no shuffling ({fa.FamilyMovesMin}..{fa.FamilyMovesMax})");
            Check(fa.FamilyStandInner == 0 && fa.StandInner == 0 && fa.Boarded == 3 && fa.NoPlace == 0, "F1: the family leaves the drive together and boards");
            // in the crowd the leader's first place can be claimed by a nearer waiter (the general claim rule), so it may move once
            // more; the followers move exactly with it and the places converge (no ping-pong)
            Check(fc.FamilyMovesMin == fc.FamilyMovesMax && fc.FamilyMovesMax <= 2 && fc.FamilyStandInner == 0 && fc.StandInner == 0 && fc.NoPlace == 0
                && fc.Boarded + fc.LeftWaiting == 15 && fc.Boarded >= 14,
                $"F1: inside the crowd: the family moves together ({fc.FamilyMovesMin}..{fc.FamilyMovesMax}), nobody on the drive, boarded {fc.Boarded} (+{fc.LeftWaiting} at a place past the scene's 15 m boarding reach)");
            Check(fcLong.SpotsMoved == fcShort.SpotsMoved, $"F1: places converge with a family in the crowd (90 s {fcShort.SpotsMoved} = 300 s {fcLong.SpotsMoved}: no ping-pong)");

            // 1c. fix 3 (F5): waiters whose place lies across a busy drive (stop east of it, arrivals from the west, cars one after
            //     another) give up crossing after 20 s at the edge and wait on their own side; never onto the drive
            B2Result busy = default;
            for (int sd = 0; sd < 5; sd++) busy = B2Sum(busy, B2Run(1300 + sd, B2Policy.B2, 600f, 15f, 1e9f, 0.2f, 90f, 0, 27.5f, true));
            Console.WriteLine($"  busy drive, stop across it (5 x 600 s): B2 [{busy}]");
            Check(busy.OwnSide > 0 && busy.StandInner == 0 && busy.TrappedHolds == 0 && busy.PushedInWay == 0,
                $"F5: waiters held at the edge get own-side places ({busy.OwnSide}); nobody stands on the drive, never trapped");
            Check(busy.MaxHoldWaiter <= AccessClear.WaiterEdgeSeconds + 1f, $"F5: no waiter is held at the edge much past {AccessClear.WaiterEdgeSeconds} s ({busy.MaxHoldWaiter:0.0} s)");

            // 2. random hour-long runs: waiters every ~12 s, walkers every ~5 s, a car turning in every ~25 s, a bus every 120 s
            B2Result ot = default, vt = default, bt = default;
            int seeds = 30;
            for (int sd = 0; sd < seeds; sd++)
            {
                ot = B2Sum(ot, B2Run(500 + sd, B2Policy.Off, 1800f, 12f, 5f, 25f, 120f, 0));
                vt = B2Sum(vt, B2Run(500 + sd, B2Policy.V150, 1800f, 12f, 5f, 25f, 120f, 0));
                bt = B2Sum(bt, B2Run(500 + sd, B2Policy.B2, 1800f, 12f, 5f, 25f, 120f, 0));
            }
            Console.WriteLine($"  Fernbrook random ({seeds} x 1800 s): off [{ot}]");
            Console.WriteLine($"                                    1.5.0 [{vt}]");
            Console.WriteLine($"                                    B2 [{bt}]");
            Check(bt.StandInner == 0 && bt.StandSteps * 100 < vt.StandSteps * 15, $"B2: nobody stands on the drive past the edge tolerance (1.5.0 {vt.StandInner}); standing at its edge too: cut by > 85%");
            Check(bt.CarHeldSteps * 10 < vt.CarHeldSteps, "B2: car-steps held by a person at the drive cut by > 90% vs 1.5.0");
            Check(bt.Cars >= vt.Cars, "B2: at least as many cars into the drive as 1.5.0");
            Check(bt.PushedInWay == 0 && vt.PushedInWay == 0, "safety floor kept: no car moves over a person standing in its way (1.5.0 and B2)");
            Check(bt.TrappedHolds == 0, "never trap: no B2 hold on a person already on the drive");
            Check(bt.Boarded * 1000 >= vt.Boarded * 995 && bt.Boarded + bt.LeftWaiting >= vt.Boarded, $"B2: boarding not worse than 1.5.0 ({bt.Boarded} + {bt.LeftWaiting} still waiting at the end vs {vt.Boarded})");
            Check(bt.MaxHold <= AccessClear.MaxWaitSeconds + 0.3f, $"F2 random: total hold per person walking through within the give-way cap ({bt.MaxHold:0.0} s)");
            Check(bt.StopGo == 0, "hysteresis: no hold restarted within the commit time");
            Check(bt.GiveWayHolds > 0, "give-way holds occur in the scene");

            // 3. queue: the stop point just past the drive (27.5 m), arrivals from the west only (the stock queue grows back onto the drive)
            B2Result vr = default, br = default;
            for (int sd = 0; sd < 10; sd++)
            {
                vr = B2Sum(vr, B2Run(900 + sd, B2Policy.V150, 1800f, 15f, 1e9f, 25f, 90f, 0, 27.5f, true));
                br = B2Sum(br, B2Run(900 + sd, B2Policy.B2, 1800f, 15f, 1e9f, 25f, 90f, 0, 27.5f, true));
            }
            Console.WriteLine($"  queue past the drive (10 x 1800 s): 1.5.0 [{vr}]");
            Console.WriteLine($"                                      B2 [{br}]");
            Check(br.StandInner == 0 && br.StandSteps * 10 < vr.StandSteps, "B2 queue: nobody stands on the drive past the edge tolerance, all standing cut by > 90% (the queue skips the drive)");
            Check(br.CarHeldSteps * 2 < vr.CarHeldSteps && br.Cars >= vr.Cars, "B2 queue: car-steps held by a person more than halved, cars not fewer");
            Check(br.PushedInWay == 0 && br.TrappedHolds == 0 && br.Boarded * 100 >= vr.Boarded * 99 && br.Boarded + br.LeftWaiting >= vr.Boarded,
                $"B2 queue: safety floor, never trap, boarding not worse ({br.Boarded} + {br.LeftWaiting} still waiting at the end vs {vr.Boarded} + {vr.LeftWaiting})");
        }

        private static void AccessClearBenchTests()
        {
            // micro-benchmark of the Core work one person costs per update (judgement + spot + room + state step)
            var spans = default(AccessClear.Spans);
            spans.Add(FbLo, FbHi); spans.Add(30f, 33f);
            var st = default(AccessClear.State);
            int n = 2_000_000, holds = 0;
            float acc = 0f;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < n; i++)
            {
                float p = (i % 400) * 0.1f;
                bool fwd = (i & 1) == 0;
                int j = spans.NextAhead(p, fwd, AccessClear.EdgeTolerance);
                if (j >= 0)
                {
                    float lo = spans.Lo(j), hi = spans.Hi(j);
                    float clr = AccessClear.ClearTime(p, lo, hi, fwd, 1.3f);
                    bool busy = AccessClear.CarBlocks(5f + (i % 50), 8f, 6.4f, clr);
                    bool room = AccessClear.RoomShort(fwd, lo, hi, true, FbStop, (i & 2) != 0, hi + 0.4f, 0.3f);
                    if (AccessClear.Step(ref st, true, (uint)(j + 1), busy, room, (uint)(i * 16), out _)) holds++;
                }
                if (AccessClear.MoveSpot(FbStop + (i % 7), p, spans, FbLane, AccessClear.SpotMargin, out float ns)) acc += ns;
            }
            sw.Stop();
            double ns1 = sw.Elapsed.TotalMilliseconds * 1e6 / n;
            Console.WriteLine($"  AccessClear core: {ns1:0.0} ns per person-update ({n} judgements, {holds} holds, checksum {acc:0})");
            Check(ns1 < 2000.0, "core judgement well under 2 us per person-update (managed, unoptimised by Burst)");
        }

        private static void AccessClearRepoTests()
        {
            string root = RepoRoot();
            string sys = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs"));
            string mod = File.ReadAllText(Path.Combine(root, "JunctionRules", "Mod.cs"));
            string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            string api = File.ReadAllText(Path.Combine(root, "JunctionRules", "Api", "JunctionRulesApi.cs"));
            string dev = File.ReadAllText(Path.Combine(root, "DEVIATIONS.md"));
            Check(mod.Contains("updateSystem.UpdateAfter<AccessClearSystem, HumanNavigationSystem>(SystemUpdatePhase.GameSimulation);"), "registered after the game's HumanNavigationSystem (post-pass)");
            Check(!Directory.GetFiles(Path.Combine(root, "JunctionRules", "Vanilla")).Any(f2 => Path.GetFileName(f2).Contains("Human")), "no copy of HumanNavigationSystem");
            Check(sys.Contains("if (!AccessClear.PavementLane((int)ped.m_Flags)) continue;"), "zebras / crosswalks untouched (pavement lanes only)");
            Check(sys.Contains("if (!AccessClear.BeforeAccess(p, lo, hi, forward)) return changed;") && sys.Contains("if (!AccessClear.TargetPast(x * len, lo, hi, forward))")
                && sys.IndexOf("if (!AccessClear.BeforeAccess(p, lo, hi, forward)) return changed;") < sys.IndexOf("AccessClear.Step(ref st"), "holds only before the near edge (never trap)");
            // F6: defined order after HumanNavigationSystem = registration order (UpdateSystem sorts the reference list by add index): people pass, G11, B2
            int iPass = mod.IndexOf("UpdateAfter<PeoplePassSystem, HumanNavigationSystem>"), iG11 = mod.IndexOf("UpdateAfter<UnmarkedCrossingSystem, HumanNavigationSystem>"),
                iB2 = mod.IndexOf("UpdateAfter<AccessClearSystem, HumanNavigationSystem>");
            Check(iPass > 0 && iPass < iG11 && iG11 < iB2, "F6: B2 registered after the people pass and G11 (runs after them)");
            Check(sys.Contains("if (StandingVehicle(b))") && sys.Contains("AccessClear.Defer(ref ds, key, m_Frame);")
                && sys.IndexOf("if (StandingVehicle(b))") < sys.IndexOf("AccessClear.Step(ref st"), "F6: a person held by a standing vehicle is handed to the people pass before any B2 hold");
            Check(!sys.Contains("m_States.IsEmpty") && sys.Contains("if (!on && m_StatesUsed)"), "F7: no main-thread IsEmpty read (managed flag)");
            Check(sys.Contains("lock (s_CountsLock)") && sys.Split("lock (s_CountsLock)").Length - 1 == 3, "F9: counters create / read / dispose under one lock");
            Check(!sys.Contains("acc.Lanes(") && sys.Contains("SpanLane(ov, k, spans, idx"), "F8: every car lane over the access span is read");
            Check(sys.Contains("if (!m_RuleOn) return false;") && sys.IndexOf("Add(AccessClearCounts.PeopleStanding, 1);") < sys.IndexOf("if (!m_RuleOn) return false;"),
                "counters run with the setting off (before the rule gate)");
            Check(sys.Contains("AccessClear.WaitingPlace(stop, p, m, len, AccessClear.SpotMargin, gap, ref occ, out float place)") && sys.Contains("m_WaypointData.HasComponent(next) || m_TaxiStandData.HasComponent(next)"),
                "fix 2: waiters (incl. transit stop / taxi stand) get a free waiting place off every access (Core WaitingPlace)");
            Check(sys.Contains("stopAt = path[idx - 1].m_TargetDelta.y") && sys.Contains("if (valid && !occ.Taken(y)) return false;"),
                "fix 2: places measured from the game's stop point; a waiter on a free place keeps it (no churn)");
            Check(sys.Contains("AccessClear.Step(ref st, AccessClear.Fresh(has, st, m_Frame), key, busy, roomShort, m_Frame, !final, out AccessClear.Event ev)")
                && sys.Contains("bool roomShort = !final && AccessClear.RoomShort("), "fix 2: no max wait and no room hold for waiters; caps kept for people walking through");
            Check(!sys.Contains("QueueFlip") && !File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "AccessClear.cs")).Contains("QueueFlip"), "fix 2: the queue flip is folded into the place rule (one general rule)");
            Check(set.Contains("PeopleKeepAccessesClear = AccessClear.DefaultOn;") && set.Contains("\"People keep building accesses clear\""), "own setting, default from Core, locale");
            Check(api.Contains("AccessClearSystem.Summary()"), "counters readable through the why API notes");
            Check(dev.Contains("JR-T-047 B2"), "DEVIATIONS documents B2");
            // fix 3 (re-review F1/F3/F5/F6/F8)
            Check(sys.Contains("GetComponentLookup<GroupMember>(true)") && sys.Contains("if (final && !follower && Place(") && sys.Contains("AccessClear.GroupReach(reach, Followers(o), gap)"),
                "F1: group followers are never placed; their leader's place reserves room for them");
            Check(sys.Contains("Add(AccessClearCounts.PlaceCapHits, 1);") && sys.Contains("else Overflow = true;"), "F3: occupancy overflow counted");
            Check(sys.IndexOf("if (qb > p) occ.Add(qb + 1e4f") < sys.IndexOf("m_LaneObjects.TryGetBuffer(laneE"), "F3: the closed-side sentinel is added before the other waiters (never dropped)");
            Check(sys.Split("AccessClear.WaiterGivesUp(").Length - 1 == 2 && sys.Contains("AccessClear.OwnSidePlace("), "F5: a waiter kept at the edge gets an own-side place (judged hold and game clamp)");
            Check(sys.Contains("if (AccessClear.FirstNoPlace(ref ns, m_Frame)) Add(AccessClearCounts.NoPlace, 1);") && sys.Contains("AccessClear.Stale(s, m_Frame, kSweepEvery)"), "F6: no waiting place counted once per person");
            Check(set.Contains("only when the version check passed at game start"), "F8: locale names the version gate");
        }
    }
}
