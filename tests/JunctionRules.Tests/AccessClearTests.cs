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

            // spans
            var spans = default(AccessClear.Spans);
            spans.Add(10f, 14f); spans.Add(14.3f, 18f);
            Check(spans.IndexOn(14.15f) < 0 && spans.IndexOn(14.3f) == 1 && spans.NextAhead(9f, true, 0.5f) == 0 && spans.NextAhead(12f, true, 0.5f) == 1
                && spans.NextAhead(16f, false, 0.5f) == 0 && spans.NextAhead(20f, false, 0.5f) == 1 && spans.NextAhead(30f, true, 0.5f) == -1, "spans: on / next ahead both ways");
            var full = default(AccessClear.Spans);
            for (int k = 0; k < 6; k++) full.Add(k * 2f, k * 2f + 1f);
            Check(full.Count == AccessClear.MaxAccesses && !full.Add(1f, 0.5f), "spans: capacity 4, empty span refused");

            // JR-T-051b (main ruling 23 Nov): every access span widened by half its car lane width per side, clamped, unioned
            {
                var one = default(AccessClear.Spans); one.Add(10f, 12.7f);
                var hw = default(AccessClear.HalfWidths); hw.Max(0, 1.5f);
                var w1 = AccessClear.Widened(one, hw, 1f, 40f);
                Check(w1.Count == 1 && Math.Abs(w1.Lo(0) - 8.5f) < 1e-5f && Math.Abs(w1.Hi(0) - 14.2f) < 1e-5f, "widen: a 3 m drive lane = +1.5 m each side (Fernbrook A1: 2.7 m -> 5.7 m)");
                // curve deltas: the same in lane fractions (lane 40 m)
                var d1 = default(AccessClear.Spans); d1.Add(10f / 40f, 12.7f / 40f);
                var wd = AccessClear.Widened(d1, hw, 40f, 1f);
                Check(Math.Abs(wd.Lo(0) * 40f - 8.5f) < 1e-4f && Math.Abs(wd.Hi(0) * 40f - 14.2f) < 1e-4f, "widen: curve deltas (metres per unit = lane length)");
                // clamp at the lane ends
                var ends = default(AccessClear.Spans); ends.Add(0.5f, 2f); ends.Add(38f, 39.4f);
                var he = default(AccessClear.HalfWidths); he.Max(0, 1.5f); he.Max(1, 1.5f);
                var we = AccessClear.Widened(ends, he, 1f, 40f);
                Check(we.Count == 2 && we.Lo(0) == 0f && Math.Abs(we.Hi(0) - 3.5f) < 1e-5f && Math.Abs(we.Lo(1) - 36.5f) < 1e-5f && we.Hi(1) == 40f,
                    "widen: clamped to the pavement lane [0, len]");
                // two neighbouring drives 2.5 m apart: after widening they touch / overlap and merge into one span (union)
                var two = default(AccessClear.Spans); two.Add(10f, 12.7f); two.Add(15.2f, 17.9f);
                var h2 = default(AccessClear.HalfWidths); h2.Max(0, 1.5f); h2.Max(1, 1.5f);
                var w2 = AccessClear.Widened(two, h2, 1f, 40f);
                Check(w2.Count == 1 && Math.Abs(w2.Lo(0) - 8.5f) < 1e-5f && Math.Abs(w2.Hi(0) - 19.4f) < 1e-5f, "widen: two neighbouring drives merge into one span");
                // far apart drives stay two; a third span bridging two earlier ones merges all three
                var apart = default(AccessClear.Spans); apart.Add(5f, 7f); apart.Add(20f, 22f);
                Check(AccessClear.Widened(apart, h2, 1f, 40f).Count == 2, "widen: drives far apart stay separate");
                var bridge = default(AccessClear.Spans); bridge.Add(5f, 7f); bridge.Add(12f, 14f); bridge.Add(8f, 11f);
                var h3 = default(AccessClear.HalfWidths); h3.Max(0, 1.5f); h3.Max(1, 1.5f); h3.Max(2, 0.5f);
                var w3 = AccessClear.Widened(bridge, h3, 1f, 40f);
                Check(w3.Count == 1 && Math.Abs(w3.Lo(0) - 3.5f) < 1e-5f && Math.Abs(w3.Hi(0) - 15.5f) < 1e-5f, "widen: a span bridging two widened spans unions all three");
                // per access width: the wider lane of one drive, unread width = unchanged, half widths never shrink
                var hm = default(AccessClear.HalfWidths); hm.Max(0, 1.5f); hm.Max(0, 1.0f);
                Check(hm.Get(0) == 1.5f && hm.Get(1) == 0f, "widen: the in and out lanes of one drive use the wider");
                var w0 = AccessClear.Widened(one, default, 1f, 40f);
                Check(w0.Count == 1 && w0.Lo(0) == 10f && w0.Hi(0) == 12.7f, "widen: width unread (0) = the game's span");
                var rm = default(AccessClear.Spans); rm.Add(1f, 2f); rm.Add(3f, 4f); rm.Add(5f, 6f); rm.RemoveAt(1);
                Check(rm.Count == 2 && rm.Lo(1) == 5f && rm.Hi(1) == 6f, "spans: remove moves the later ones down");
            }

            // JR-T-051c: give-way judged on the game's car span; the widened span is where people stand
            {
                var g = default(AccessClear.Spans); g.Add(10f, 12.7f);
                var hw = default(AccessClear.HalfWidths); hw.Max(0, 1.5f);
                var w = AccessClear.Widened(g, hw, 1f, 40f);   // 8.5 .. 14.2
                float gLo, gHi, wlo, whi; bool bw;
                int j = AccessClear.GiveWaySpan(5f, true, g, w, out gLo, out gHi, out wlo, out whi, out bw);
                Check(j == 0 && bw && gLo == 8.5f && gHi == 14.2f && wlo == 8.5f && whi == 14.2f, "give-way: before the widened span: held at its edge, judged across it");
                j = AccessClear.GiveWaySpan(9.2f, true, g, w, out gLo, out gHi, out wlo, out whi, out bw);
                Check(j == 0 && !bw && gLo == 10f && gHi == 12.7f && wlo == 8.5f && whi == 14.2f, "give-way: in the widened strip, not yet on the car span: still judged, held at the car span's edge");
                j = AccessClear.GiveWaySpan(10.2f, true, g, w, out gLo, out gHi, out _, out _, out _);
                Check(j == 0 && gLo == 10f, "give-way: within the edge tolerance of the car span: still held at its edge");
                Check(AccessClear.GiveWaySpan(11f, true, g, w, out _, out _, out _, out _, out _) < 0 && AccessClear.GiveWaySpan(13.5f, true, g, w, out _, out _, out _, out _, out _) < 0,
                    "give-way: never trap: on the car span or past it (in the far strip) = not held");
                j = AccessClear.GiveWaySpan(13.5f, false, g, w, out gLo, out gHi, out _, out _, out bw);
                Check(j == 0 && !bw && gLo == 10f && gHi == 12.7f, "give-way: walking back from the far strip: held at the car span's far edge");
                Check(AccessClear.GiveWaySpan(15f, false, g, w, out gLo, out gHi, out _, out _, out bw) == 0 && bw && gHi == 14.2f, "give-way: walking back from past the widened span: held at its edge");
                // two drives merged by the widening: judged per car span, held at the merged span's edge while before it
                var g2 = default(AccessClear.Spans); g2.Add(10f, 12.7f); g2.Add(15.2f, 17.9f);
                var h2 = default(AccessClear.HalfWidths); h2.Max(0, 1.5f); h2.Max(1, 1.5f);
                var w2 = AccessClear.Widened(g2, h2, 1f, 40f);
                j = AccessClear.GiveWaySpan(5f, true, g2, w2, out gLo, out gHi, out wlo, out whi, out bw);
                Check(w2.Count == 1 && j == 0 && bw && gLo == 8.5f && gHi == 19.4f, "give-way: merged drives, before them: the first car span, held at the merged edge");
                j = AccessClear.GiveWaySpan(14f, true, g2, w2, out gLo, out gHi, out _, out _, out bw);
                Check(j == 1 && !bw && gLo == 15.2f && gHi == 17.9f, "give-way: between merged drives: the next car span, held at its own edge");
                // width unread: widened = game span, same as before the widening
                j = AccessClear.GiveWaySpan(5f, true, g, g, out gLo, out gHi, out _, out _, out bw);
                Check(j == 0 && bw && gLo == 10f && gHi == 12.7f, "give-way: no widening: the game's span");
                // a car on the span (front past the overlap start, rear not past its end, moving)
                Check(AccessClear.CarOnSpan(5f, 0.5f, 4f, 6f, 3f) && AccessClear.CarOnSpan(7f, 2.5f, 4f, 6f, -2f) && !AccessClear.CarOnSpan(3.9f, -0.6f, 4f, 6f, 3f)
                    && !AccessClear.CarOnSpan(11f, 6.5f, 4f, 6f, 3f) && !AccessClear.CarOnSpan(5f, 0.5f, 4f, 6f, 0.05f),
                    "car on the span: moving with its body over the overlap (not before it, not past it, not standing)");
                // the queue flip only on the car span
                Check(AccessClear.ClosedSide(true, 7f, 11f, 10.5f, w, g, 40f) == -1 && AccessClear.ClosedSide(true, 15f, 11f, 11.5f, w, g, 40f) == 1,
                    "flip: queued on the car span after a move: that side closed");
                Check(AccessClear.ClosedSide(true, 7f, 9.2f, 8.9f, w, g, 40f) == 0, "flip: queued in the widened strip: no flip (the nearer side)");
                Check(AccessClear.ClosedSide(false, 7f, 11f, 10.5f, w, g, 40f) == 0 && AccessClear.ClosedSide(true, 11f, 11f, 10.5f, w, g, 40f) == 0,
                    "flip: not queued, or target still on the drive: none");
            }

            // JR-T-051 (owner ruling 23 Nov): only a waiter whose spot lies on an access (incl. the margin) moves, to the nearest
            // free place just off it, either side, same lane; nobody else
            {
                float R = AccessClear.QueueReach(0.25f), G = AccessClear.PlaceGap(R), M = AccessClear.SpotMargin;
                Check(Math.Abs(R - 0.5f) < 1e-5f && Math.Abs(G - 1.1f) < 1e-5f, "spacing: two game queue areas (half width + 0.25 m) + 0.1 m = the game's queue density + 0.1");
                var sp = FbSpans();
                var oc = new B2Occ { Areas = new List<(float, float)>(), Reach = R };
                float pl; bool fre;
                // a spot off every access (beyond the margin) is never moved, whoever stands near it
                Check(!AccessClear.OffAccessPlace(FbLo - M - 0.01f, 10f, sp, FbLane, M, 0, ref oc, out pl, out fre) && pl == FbLo - M - 0.01f
                    && !AccessClear.OffAccessPlace(30f, 35f, sp, FbLane, M, 0, ref oc, out pl, out _) && pl == 30f, "a spot off the access (past the 0.6 m margin) is never moved");
                Check(!AccessClear.OffAccessPlace(5f, 5f, default, FbLane, M, 0, ref oc, out _, out _), "no access on the lane: nothing moves");
                Check(AccessClear.NearAccess(FbLo - 0.5f, sp, M) == 0 && AccessClear.NearAccess(FbHi + 0.59f, sp, M) == 0 && AccessClear.NearAccess(FbHi + 0.61f, sp, M) < 0,
                    "on the access incl. the 0.6 m margin");
                // the nearer side to the person, just off the edge (+ margin)
                Check(AccessClear.OffAccessPlace(FbStop, FbStop - 15f, sp, FbLane, M, 0, ref oc, out pl, out fre) && fre && Math.Abs(pl - (FbLo - M)) < 1e-4f,
                    "Fernbrook stop on the drive, waiter from the west: just west of the drive");
                Check(AccessClear.OffAccessPlace(FbStop, FbStop + 15f, sp, FbLane, M, 0, ref oc, out pl, out fre) && fre && Math.Abs(pl - (FbHi + M)) < 1e-4f,
                    "waiter from the east: just east of the drive (either side, no crossing just to wait)");
                Check(AccessClear.OffAccessPlace(FbChild, FbChild, sp, FbLane, M, 0, ref oc, out pl, out _) && Math.Abs(pl - (FbLo - M)) < 1e-4f
                    && AccessClear.OffAccessPlace(26f, 26f, sp, FbLane, M, 0, ref oc, out float pe, out _) && Math.Abs(pe - (FbHi + M)) < 1e-4f,
                    "standing on the drive: the shortest way off (west edge for the child, east edge from 26 m)");
                Check(AccessClear.OffAccessPlace(FbLo - 0.3f, FbLo - 0.3f, sp, FbLane, M, 0, ref oc, out pl, out _) && Math.Abs(pl - (FbLo - M)) < 1e-4f,
                    "standing in the margin: 0.3 m out to the edge + margin");
                // dense: past the people standing there (the game's bunching, never moved), not a grid
                oc.Areas.Add((FbLo - M - 0.4f, R)); oc.Areas.Add((FbLo - M - 1.3f, R));
                Check(AccessClear.OffAccessPlace(FbChild, FbChild, sp, FbLane, M, 0, ref oc, out pl, out _) && Math.Abs(pl - (FbLo - M - 1.3f - G)) < 1e-3f,
                    $"two people stand just west: the next free place right past them ({pl:0.00} = their area + one queue spacing)");
                Check(AccessClear.OffAccessPlace(FbChild, 23.5f, sp, FbLane, M, 0, ref oc, out pl, out _) && Math.Abs(pl - (FbHi + M)) < 1e-4f,
                    "the person nearer the free east edge (3.6 m) than the free west place (7.0 m): east");
                // a full side falls to the other side; the lane end / another access ends a side
                oc.Areas.Clear(); oc.Areas.Add((10f, 9.5f));
                Check(AccessClear.OffAccessPlace(FbChild, FbChild, sp, FbLane, M, 0, ref oc, out pl, out fre) && fre && Math.Abs(pl - (FbHi + M)) < 1e-4f, "west side full to the lane start: east");
                oc.Areas.Clear();
                var sp2 = default(AccessClear.Spans); sp2.Add(0.3f, 6f);
                Check(AccessClear.OffAccessPlace(1f, 0.2f, sp2, 40f, M, 0, ref oc, out pl, out _) && Math.Abs(pl - 6.6f) < 1e-4f, "lane start before the drive: the far side (never off the pavement, never into the road)");
                Check(AccessClear.OffAccessPlace(1f, 0.2f, sp2, 6.2f, M, 0, ref oc, out pl, out fre) && !fre && pl == 1f, "drive covers the lane: no place (counted), spot kept");
                var sp4 = default(AccessClear.Spans); sp4.Add(FbLo, FbHi); sp4.Add(30f, 34f);
                oc.Areas.Add((FbHi + M, R)); oc.Areas.Add((FbHi + M + G, R));
                for (float z = FbLo - M; z >= 0f; z -= G) oc.Areas.Add((z, R));
                Check(AccessClear.OffAccessPlace(26f, 26f, sp4, FbLane, M, 0, ref oc, out pl, out fre) && fre && Math.Abs(pl - (FbHi + M + 2f * G)) < 1e-3f && AccessClear.IsPlace(pl, sp4, FbLane, M),
                    $"east of the drive up to the next access: the free place before it ({pl:0.00})");
                for (float z = FbHi + M + 2f * G; z < 30f; z += 0.5f) oc.Areas.Add((z, R));
                Check(AccessClear.OffAccessPlace(26f, 26f, sp4, FbLane, M, 0, ref oc, out pl, out fre) && !fre && Math.Abs(pl - (FbHi + M)) < 1e-4f,
                    "both sides full (the east side ends at the next access, never on it): the nearer edge anyway, counted as no place");
                var full2 = new B2Occ { Areas = new List<(float, float)> { (20f, 100f) }, Reach = R };
                Check(AccessClear.OffAccessPlace(FbStop, 0f, sp, FbLane, M, 0, ref full2, out pl, out fre) && !fre && Math.Abs(pl - (FbLo - M)) < 1e-4f, "every place taken: the nearer edge, counted as 'no waiting place'");
                // chained drives (margins touch): left as one, never between them
                var sp3 = default(AccessClear.Spans); sp3.Add(10f, 14f); sp3.Add(14.8f, 18f);
                oc.Areas.Clear();
                Check(AccessClear.OffAccessPlace(12f, 30f, sp3, 40f, M, 0, ref oc, out pl, out _) && Math.Abs(pl - 18.6f) < 1e-4f
                    && AccessClear.OffAccessPlace(16f, 2f, sp3, 40f, M, 0, ref oc, out float pc, out _) && Math.Abs(pc - 9.4f) < 1e-4f, "two drives side by side: never between them, both ways");
                // closed side (the game still queues a moved waiter on the access): the other side when it has room
                Check(AccessClear.OffAccessPlace(21f, 21f, sp, FbLane, M, -1, ref oc, out pl, out _) && Math.Abs(pl - (FbHi + M)) < 1e-4f, "queued towards the west after a move: leaves east");
                oc.Areas.Add((40f, 12.5f));   // the east side full up to the lane end
                Check(AccessClear.OffAccessPlace(21f, 21f, sp, FbLane, M, -1, ref oc, out pl, out fre) && fre && Math.Abs(pl - (FbLo - M)) < 1e-4f, "...the closed side only when the other has no room");
                // F5: own side
                oc.Areas.Clear();
                Check(AccessClear.OwnSidePlace(FbLo, FbHi, true, sp, FbLane, M, ref oc, out float o1) && Math.Abs(o1 - (FbLo - M)) < 1e-4f, "F5: walking east, own side = just west of the drive");
                Check(AccessClear.OwnSidePlace(FbLo, FbHi, false, sp, FbLane, M, ref oc, out float o2) && Math.Abs(o2 - (FbHi + M)) < 1e-4f, "F5: walking west, own side = just east of it");
                oc.Areas.Add((FbLo - M, R));
                Check(AccessClear.OwnSidePlace(FbLo, FbHi, true, sp, FbLane, M, ref oc, out float o3) && Math.Abs(o3 - (FbLo - M - G)) < 1e-3f, "F5: someone at the edge: right past them on the same side");
                oc.Areas.Clear(); oc.Areas.Add((10f, 100f));
                Check(!AccessClear.OwnSidePlace(FbLo, FbHi, true, sp, FbLane, M, ref oc, out _), "F5: own side full: no place (keeps waiting, never across)");
                var gu = default(AccessClear.State);
                uint gf = 1000; AccessClear.Step(ref gu, false, K, true, false, gf, false, out _);
                Check(!AccessClear.WaiterGivesUp(gu, gf + (uint)(19.9f * F)) && AccessClear.WaiterGivesUp(gu, gf + (uint)(20f * F)) && !AccessClear.WaiterGivesUp(default, gf + 5000),
                    $"F5: a waiter gives up crossing after {AccessClear.WaiterEdgeSeconds} s held at the edge (no episode = never)");
                // F1: a group leader's place reserves room for its followers
                Check(Math.Abs(AccessClear.GroupReach(R, 0, G) - R) < 1e-6f && Math.Abs(AccessClear.GroupReach(R, 2, G) - (R + G)) < 1e-5f
                    && Math.Abs(AccessClear.GroupReach(R, 99, G) - (R + AccessClear.MaxGroup * 0.5f * G)) < 1e-4f, "F1: group reach = reach + half a gap per follower (capped)");
                oc.Areas.Clear(); oc.Areas.Add((FbLo - M, AccessClear.GroupReach(R, 2, G)));
                Check(AccessClear.OffAccessPlace(FbStop, 10f, sp, FbLane, M, 0, ref oc, out float gp1, out _) && Math.Abs(gp1 - (FbLo - M - 2f * G)) < 1e-3f,
                    $"F1: a family of 3 at the west edge: the next moved waiter keeps clear of its room ({gp1:0.00})");
                var oc1 = new B2Occ { Areas = new List<(float, float)> { (FbLo - M, R) }, Reach = AccessClear.GroupReach(R, 2, G) };
                Check(AccessClear.OffAccessPlace(FbStop, 10f, sp, FbLane, M, 0, ref oc1, out float gp2, out _) && Math.Abs(gp2 - (FbLo - M - 2f * G)) < 1e-3f,
                    $"F1: a family leader needs room for its group: not next to a waiter ({gp2:0.00})");
                // F6: "no waiting place" once per person
                var npS = default(AccessClear.State);
                Check(AccessClear.FirstNoPlace(ref npS, 100) && !AccessClear.FirstNoPlace(ref npS, 116) && npS.Seen == 116, "F6: no waiting place counted once per person");
                AccessClear.Step(ref npS, false, K2, true, false, 200, out _);
                Check(npS.NoPlaceCounted == 1 && npS.Seen == 116 && !AccessClear.FirstNoPlace(ref npS, 216), "F6: kept across a new hold episode");
                Check(!AccessClear.Stale(npS, 216 + 4000, 4096) && AccessClear.Stale(new AccessClear.State { Last = 10, Seen = 10 }, 5000, 4096)
                    && !AccessClear.Stale(new AccessClear.State { Last = 10, Seen = 4000 }, 5000, 4096), "F6: the sweep keeps a person seen without a place");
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
            Check(AccessClear.DefaultOn, "default on (owner ruling 23 Nov 2026, JR-T-050)");
        }

        // ---- Fernbrook fixture (owner screenshot 23 Nov, brief coordinates; metres along the Fernbrook pavement) ----
        // Stop 1201920:1 waiting point (983.4, 755.0), the drive of 298 Fernbrook Street at (987, 753), child 299781:3 at
        // (983.5, 753.7) in the SUV's way (B1 floor, jr_access_person_in_way). The live overlap bounds could not be read (no
        // lane reader in the bridge; the game closed during the job): ESTIMATE = the turning SUV's sweep over the 3.5 m pavement
        // plus lane widths, 7 m, with the stop point 0.5 m inside its west end (the child, at the stop, was in the car's way).
        // FbLo / FbHi: the old 7 m estimate, kept as the core checks' fixture span and as the scenes' "7 m" geometry (JR-T-051c).
        private const float FbLane = 40f, FbLo = 19.5f, FbHi = 26.5f, FbStop = 20.0f, FbChild = 20.1f;
        /// <summary>JR-T-051b: half the drive's car lane width ("Invisible Car Twoway Lane 3", NetLaneData.m_Width 3 m, live check 23 Nov).</summary>
        private const float FbHalf = 1.5f;

        /// <summary>
        /// The drive's car span on the Fernbrook pavement (the game's LaneOverlap range, m) as the model's geometry. The SUV's own
        /// range (B1 PersonInWay) = the span less 0.4 m per side (the car body inside the overlap tube, as the 7 m estimate had).
        /// </summary>
        internal sealed class FbGeo
        {
            public readonly string Name;
            public readonly float Lo, Hi;
            public FbGeo(string name, float lo, float hi) { Name = name; Lo = lo; Hi = hi; }
            public float WayA => Lo + 0.4f;
            public float WayB => Hi - 0.4f;
            /// <summary>Stop 1 m / 2 m past the game span's east edge (the 7 m geometry's 27.5 / 28.5 m).</summary>
            public float PastGame => Hi + 1f;
            public float BesideGame => Hi + 2f;
            /// <summary>Stops placed relative to B2's widened span (JR-T-051b): 1 m past its east edge, 1.4 m past its east margin.</summary>
            public float Past => Hi + FbHalf + 1f;
            public float Beside => Hi + FbHalf + AccessClear.SpotMargin + 1.4f;
        }

        /// <summary>The old estimate: the turning SUV's sweep, 7 m, stop point 0.5 m inside its west end (JR-T-051 / 051b numbers).</summary>
        internal static readonly FbGeo Fb7m = new FbGeo("7 m estimate", FbLo, FbHi);
        /// <summary>
        /// JR-T-051c: the live geometry (JR-T-051_width_check.md, JR-T-051_span_model.py): a 3 m access lane over the 2 m pavement
        /// makes a ~2.7 m game span (+-1.36 m about the drive centre), the stop point 0.66 m from the drive centre; widened by
        /// half the lane (1.5 m per side) = ~5.7 m.
        /// </summary>
        internal static readonly FbGeo FbLive = new FbGeo("live 2.7 m", FbStop + 0.66f - 1.36f, FbStop + 0.66f + 1.36f);
        private static readonly float FbPast = FbLive.Past, FbBeside = FbLive.Beside;

        internal enum B2Policy { Off, V150, B2 }

        internal struct B2Result
        {
            public int StandInner, Cars, StandSteps, StandFirst10, StandLast30, CarHeldSteps, PushedInWay, TrappedHolds, Boarded, SpotsMoved, NoPlace, GiveWayHolds, RoomHolds, MaxWaits, StopGo, PeoplePasses, Queued;
            public int LeftWaiting, OwnSide, FamilyMovesMax, FamilyMovesMin, FamilyStandInner, CapHits, StandWide;
            /// <summary>Every person's last position (creation order; crowd first) and whether B2 ever moved their spot.</summary>
            public List<float> Final;
            public List<bool> Moved;
            /// <summary>JR-T-052: hold episodes for a waiting car, person-steps held for one, people spawned, people B2 held at all, B2 hold seconds (all kinds), per-car standing seconds.</summary>
            public int WaitCarHolds, WaitCarSteps, People, PeopleHeld;
            public float B2HoldSeconds, MaxB2Hold;
            public List<float> CarWaits;
            public float FreeFirst, PersonWait, MaxHold, MaxHoldWaiter, CarWait, ClearedAt, FreeAt, FirstCarAt;
            /// <summary>
            /// JR-T-053 (measured the same way under every policy, with the 1.6.3 corridor geometry): walkers who ENTERED the corridor
            /// while a car closed it; corridor hold episodes / walkers held at its edge / corridor max-wait releases; per-walker added
            /// wait (game clamp + B2 + corridor holds) max; walkers on the gate path spawned; pets spawned.
            /// </summary>
            public int CorrEntered, CorrHolds, CorrHeld, CorrMaxWaits, GateWalkers, Pets;
            public float WalkerWaitMax;
            /// <summary>
            /// JR-T-053b (review F1 acceptance): cars still on the access at the end of the run (front past 1 m before the pavement)
            /// that stood longer than <see cref="StuckSeconds"/> in all (StuckCars), the longest standing time of any car still there
            /// (EndStandMax), margin holds (walker-steps held where they stand in the margin).
            /// </summary>
            public int StuckCars, MarginHolds;
            public float EndStandMax;
            public override string ToString() =>
                $"cars {Cars}, standing on the drive {StandSteps} (of it past the edge tolerance {StandInner}), car held by a person {CarHeldSteps}, car wait {CarWait:0}s, people wait {PersonWait:0}s, boarded {Boarded} (left waiting at the end {LeftWaiting}), " +
                $"places given {SpotsMoved}, no place {NoPlace}, place cap hits {CapHits}, queued stops {Queued}, holds give-way {GiveWayHolds} / room {RoomHolds}, max-wait releases {MaxWaits}, longest hold walking {MaxHold:0.0}s / waiting {MaxHoldWaiter:0.0}s, " +
                $"stop-go {StopGo}, people passes {PeoplePasses}, into a person in the way {PushedInWay}, held inside {TrappedHolds}, own-side places {OwnSide}";
        }

        private sealed class B2Person
        {
            public float Pos, Dir, Spot, Stop, HeldFor, HoldRun, LastClear = -99f, AreaLo = 1f, AreaHi = -1f, QueueAhead;
            public bool Waiter, Standing, Done, StockHeld, QueuedBehind, NoPlaceCounted, Moved;
            /// <summary>Group follower (GroupMember): never placed by B2, follows the leader's spot (the game's group job).</summary>
            public B2Person Leader;
            public int Followers, Moves;
            public AccessClear.State St;
            public bool HasSt;
            public uint HoldKey;
            /// <summary>JR-T-053: walking speed (people 1.3 m/s, pets faster); on the building's own gate path (GateS m before the pavement); corridor state.</summary>
            public float Speed = B2Walk, GateS, Waited;
            public bool Gate, Pet, CHas, MOutside, CHeldOnce;
            public AccessCorridor.WalkerState CSt;
            /// <summary>JR-T-053c: the last corridor hold place (pavement m / gate path s), kept for the hysteresis updates (as the system's HoldLimit).</summary>
            public float HoldEdgeP = float.NaN, HoldEdgeG = float.NaN;
        }

        private const float B2Dt = 16f / 60f;   // one person / car update (16 frames), as the game's slices
        private const float B2Walk = 1.3f, B2QueueGap = 0.8f, B2Radius = 0.3f, B2Pass = 0.5f;
        /// <summary>The game's queue area radius for a 0.5 m wide body (CreatureUtils.GetQueueArea: half width + 0.25).</summary>
        private static readonly float B2Reach = AccessClear.QueueReach(0.25f);

        /// <summary>Test view of the bodies a moved waiter must not be put on (centre, radius) for AccessClear.OffAccessPlace.</summary>
        internal struct B2Occ : AccessClear.IPlaceTaken
        {
            public List<(float c, float r)> Areas;
            public float Reach;
            public bool Taken(float place, int dir, out float past)
            {
                past = place;
                bool hit = false;
                foreach (var a in Areas) hit |= AccessClear.MeetsPast(place, Reach, a.c, a.r, dir, ref past);
                return hit;
            }
        }

        private static AccessClear.Spans FbSpans(FbGeo geo = null)
        {
            var sp = default(AccessClear.Spans);
            if (geo == null) sp.Add(FbLo, FbHi);
            else sp.Add(geo.Lo, geo.Hi);
            return sp;
        }

        /// <summary>The Fernbrook drive span as B2 reads it (JR-T-051b: widened by <paramref name="half"/> per side, Core Widened).</summary>
        private static AccessClear.Spans FbWide(float half = FbHalf, FbGeo geo = null)
        {
            var hw = default(AccessClear.HalfWidths);
            hw.Max(0, half);
            return AccessClear.Widened(FbSpans(geo ?? FbLive), hw, 1f, FbLane);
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
        /// drive = false: the same pavement with no access at all (no drive, no car).
        /// widen = JR-T-051b: B2 reads the drive span widened by this per side (half the car lane width; 0 = the game's span, 1.6.1 before
        /// the widening). The game's own clamp, the car and the "standing on the drive" counts keep the game's span.
        /// geo = the drive's game span (default the live 2.7 m, JR-T-051c); gateOnWide = the 21889af give-way gate (judged on the
        /// widened span; comparison only).
        /// JR-T-052: carOut = share of cars LEAVING the lot (start standing 6 m before the pavement, the lot's lane; the rest turn in from
        /// the road); waitCar = the 1.6.2 waiting-car rule (false = ba726f2); outSeen = metres of the access lane before the overlap (a
        /// leaving car is on the access lane, so seen by ba726f2, only from there; the school gate ~1.5 m); roadHold = seconds a leaving
        /// car waits at the pavement edge for road traffic (G7: binding reason a vehicle, not people).
        internal static B2Result B2Run(int seed, B2Policy pol, float seconds, float waiterGap, float walkerGap, float carGap, float busGap, int crowd, float stop = FbStop, bool westOnly = false, int family = 0, bool drive = true, float widen = FbHalf, FbGeo geo = null, bool gateOnWide = false,
            float carOut = 0f, bool waitCar = true, float outSeen = 1.5f, float roadHold = 0f,
            bool corridor = false, float gateGap = 0f, float petShare = 0f, float lotOver = 0f, float wayHalf = 0f, bool corrCore = true,
            float b1Extra = 0f, bool wayFix = false)
        {
            geo ??= FbLive;
            float gLo = geo.Lo, gHi = geo.Hi, wayA = geo.WayA, wayB = geo.WayB;   // the game's car span, the SUV's range
            // JR-T-053 wayHalf: the car's real sweep over the pavement (B1 in its way), half about the drive centre; live school gate
            // ~1.95 m (walkers B2 held 0.35 m before the game span edge were the cars' blockers); 0 = the span less 0.4 m per side
            if (wayHalf > 0f) { float c0 = (gLo + gHi) * 0.5f; wayA = c0 - wayHalf; wayB = c0 + wayHalf; }
            var rng = new Random(seed);
            var people = new List<B2Person>();
            var res = default(B2Result);
            res.ClearedAt = -1f; res.FreeAt = -1f; res.FirstCarAt = -1f; res.FreeFirst = -1f;
            float nextWaiter = waiterGap * (float)rng.NextDouble(), nextWalker = walkerGap * (float)rng.NextDouble(), nextCar = !drive ? float.MaxValue : crowd > 0 ? 0f : carGap * (float)rng.NextDouble(), nextBus = busGap;
            // JR-T-053: its own random stream (the older scenes' draws stay identical): gate-path walkers, pets
            var rng2 = new Random(seed * 7919 + 13);
            float nextGate = gateGap > 0f ? gateGap * (float)rng2.NextDouble() : float.MaxValue;
            CorrGeo cg = Corr;
            float cc = (geo.Lo + geo.Hi) * 0.5f;   // the drive centre on the pavement
            float cLo = cc + cg.PaveLo, cHi = cc + cg.PaveHi, gJoin = cc + CorrGateOffset;
            // JR-T-053b: the core (the car's body path) on the pavement; corrCore = false: the 6420abb first cut (the whole corridor is "inside")
            float kLo = cc + cg.CoreLo, kHi = cc + cg.CoreHi;
            B2Person carBlocker = null;
            // JR-T-053c (re-review R1) b1Extra: the car's B1 full stop also takes any walker within the core + b1Extra m (pavement AND
            // gate path; live school gate: 24 of 79 B1 blockers stood outside the core, q95 +0.90 m); 0 = the span less 0.4 m only.
            // The car's test (InWayP / InWayG) is the one the 1.6.3c corridor reads (wayFix: never held in it, held before it).
            WayGeo wg = b1Extra > 0f ? CorrWay(b1Extra) : null;
            float vLo = wg != null ? cc + wg.PaveLo : 0f, vHi = wg != null ? cc + wg.PaveHi : -1f;
            float sLo = wayA + AccessCrossing.InWayShrinkMetres, sHi = wayB - AccessCrossing.InWayShrinkMetres;   // PersonInWay's own span
            float bLo = vHi >= vLo ? Math.Min(sLo, vLo) : sLo, bHi = vHi >= vLo ? Math.Max(sHi, vHi) : sHi;
            bool InWayP(float pos) => AccessCrossing.PersonInWay(pos / FbLane, wayA / FbLane, wayB / FbLane, FbLane) || (vHi >= vLo && pos >= vLo && pos <= vHi);
            bool InWayG(float s) => wg != null && wg.GateLo >= 0f && s >= wg.GateLo && s <= wg.GateHi;
            uint corrKey = AccessCorridor.Key(1, 1);
            float carX = 0f, carV = 0f, carStood = 0f, roadLeft = 0f;
            bool car = false, leaving = false, carHeldByPerson = false;
            res.CarWaits = new List<float>();
            var heldSet = new HashSet<B2Person>();
            const float carLen = 4.5f, pave = 3.5f;
            AccessClear.Spans spans = drive ? FbWide(widen, geo) : default, game = drive ? FbSpans(geo) : default;
            float wLo = drive ? spans.Lo(0) : gLo, wHi = drive ? spans.Hi(0) : gHi;   // B2's span (widened)
            float gap = AccessClear.PlaceGap(B2Reach), R = B2Reach;
            var all = new List<B2Person>();
            for (int c = 0; c < crowd; c++)
            {
                float at = stop + (c % 2 == 0 ? 1 : -1) * 0.4f * (c / 2) + 0.1f;
                people.Add(new B2Person { Pos = at, Dir = 1f, Spot = at, Stop = at, Waiter = true, Standing = true, AreaLo = at - R, AreaHi = at + R });   // already waiting at their game spots (F1)
            }
            // a family (leader + followers) standing together on the drive at the stop (F1)
            var fam = new List<B2Person>();
            for (int c = 0; c < family; c++)
            {
                float at = stop + 0.15f;
                var fp = new B2Person { Pos = at, Dir = 1f, Spot = at, Stop = at, Waiter = true, Standing = true, AreaLo = at - R, AreaHi = at + R };
                if (c > 0) { fp.Leader = fam[0]; fam[0].Followers++; }
                fam.Add(fp); people.Add(fp);
            }
            float lastStand = -1f, lastAny = -1f;
            uint frame = 100000;
            people.ForEach(all.Add);
            var occ = new B2Occ { Areas = new List<(float, float)>(), Reach = R };
            // as the system's Others (JR-T-051): waiters standing off every access (the game's bunching, stepped past, never
            // moved) and other moved waiters' places (target off the access, game spot on it); a follower with its leader is
            // covered by the leader's room (F1). The system reads at most 256 people per lane (place cap hits).
            void BuildOcc(B2Person p)
            {
                occ.Areas.Clear();
                occ.Reach = AccessClear.GroupReach(R, p.Followers, gap);
                int read = 0;
                foreach (var o in people)
                {
                    if (o == p || o.Done) continue;
                    if (++read > 256) { res.CapHits++; break; }
                    if (!o.Waiter || (o.Leader != null && !o.Leader.Done)) continue;
                    float oR = AccessClear.GroupReach(R, o.Followers, gap);
                    if (o.Standing && AccessClear.IsPlace(o.Pos, spans, FbLane, AccessClear.SpotMargin)) occ.Areas.Add((o.Pos, oR));
                    else if (AccessClear.IsPlace(o.Spot, spans, FbLane, AccessClear.SpotMargin) && !AccessClear.IsPlace(o.Stop, spans, FbLane, AccessClear.SpotMargin)) occ.Areas.Add((o.Spot, oR));
                }
            }
            // F5: a waiter kept at the near edge too long gets a place on their own side
            bool GiveUp(B2Person p, bool forward)
            {
                if (p.Leader != null || !AccessClear.WaiterGivesUp(p.St, frame)) return false;
                BuildOcc(p);
                if (!AccessClear.OwnSidePlace(wLo, wHi, forward, spans, FbLane, AccessClear.SpotMargin, ref occ, out float own)) return false;
                p.Spot = own; p.Moves++; res.OwnSide++;
                return true;
            }
            for (float t = 0f; t < seconds; t += B2Dt, frame += 16)
            {
                if (t >= nextWaiter)
                {
                    bool west = westOnly || rng.NextDouble() < 0.5;
                    var nw = new B2Person { Pos = west ? 0f : FbLane, Dir = west ? 1f : -1f, Spot = stop, Stop = stop, Waiter = true };
                    people.Add(nw); all.Add(nw); res.People++;
                    nextWaiter = t + waiterGap * (0.5f + (float)rng.NextDouble());
                }
                if (t >= nextWalker)
                {
                    bool west = rng.NextDouble() < 0.5;
                    var nk = new B2Person { Pos = west ? 0f : FbLane, Dir = west ? 1f : -1f, Spot = west ? FbLane + 1f : -1f };
                    if (petShare > 0f && rng2.NextDouble() < petShare) { nk.Pet = true; nk.Speed = CorrPetSpeed; res.Pets++; }
                    people.Add(nk); all.Add(nk); res.People++;
                    nextWalker = t + walkerGap * (0.5f + (float)rng.NextDouble());
                }
                if (t >= nextGate)
                {
                    // JR-T-053: out of the building's own gate path beside the car (live: the school's lot path), then along the pavement either way
                    bool north = rng2.NextDouble() < 0.5;
                    var ng = new B2Person { Pos = gJoin, Dir = north ? 1f : -1f, Spot = north ? FbLane + 1f : -1f, Gate = true, GateS = CorrGateLength };
                    if (petShare > 0f && rng2.NextDouble() < petShare) { ng.Pet = true; ng.Speed = CorrPetSpeed; res.Pets++; }
                    people.Add(ng); all.Add(ng); res.People++; res.GateWalkers++;
                    nextGate = t + gateGap * (0.5f + (float)rng2.NextDouble());
                }
                if (t >= nextBus)
                {
                    foreach (var p in people) if (!p.Done && p.Waiter && p.Standing && Math.Abs(p.Pos - stop) < 15f) { p.Done = true; res.Boarded++; }
                    nextBus = t + busGap;
                }
                if (!car && t >= nextCar)
                {
                    car = true; carStood = 0f; carHeldByPerson = false; carBlocker = null;
                    leaving = carOut > 0f && rng.NextDouble() < carOut;
                    if (leaving) { carX = -6f; carV = 0f; roadLeft = roadHold; } else { carX = -40f; carV = 10f; roadLeft = 0f; }
                }
                bool carOn = car && carX >= 0f && carX - carLen < pave;
                float carReach = carV * carV / 10f + carV * 0.5f;
                // the game's clamp (CheckOverlapLane) needs the car's lane object on the ACCESS lane: a leaving car in the lot (on the
                // lot's own lane until outSeen m before the overlap) clamps nobody (JR-T-052)
                bool carCovering = car && (carOn || (carV > 0.5f && -carX <= carReach + 1f && (!leaving || -carX <= outSeen)));
                // JR-T-053 lotOver: a leaving car stays on the lot's own lane until its front is this far past the pavement start (live
                // school gate ~1.8 m): no game clamp for it until then (CheckOverlapLane reads the access lane's objects)
                if (leaving && lotOver > 0f && carX < lotOver && carX >= 0f) carCovering = false;
                // JR-T-053: the corridor is closed by the car (Core AccessCorridor.CarCloses; the same in every policy, for the metrics)
                bool corrClosed = car && AccessCorridor.CarCloses(-carX, carX - carLen > pave, carV, carV * carV / 10f, AccessCorridor.ClearSeconds, true, carHeldByPerson, carLen, out _);

                foreach (var p in people)
                {
                    if (p.Done) continue;
                    if (p.Gate)
                    {
                        // JR-T-053: on the gate path (not a pavement lane: B2 never judged it); the corridor covers its last GateIn m
                        bool insideG = p.GateS <= cg.GateIn;
                        float gNext = Math.Max(0f, p.GateS - p.Speed * B2Dt);
                        if (insideG) { if (corrClosed && p.MOutside) res.CorrEntered++; p.MOutside = false; }
                        else p.MOutside = corrClosed;
                        if (corridor && pol == B2Policy.B2)
                        {
                            float gEdge = cg.GateIn + AccessCorridor.BackOff;
                            float entry = p.GateS - cg.GateIn;
                            // JR-T-053b: the core on the gate path (GateCoreLo .. GateCoreHi m before the pavement), else on the pavement
                            // ahead when they turn toward the drive centre (north), never when they turn away
                            bool coreG = corrCore ? cg.GateCoreLo >= 0f && p.GateS >= cg.GateCoreLo && p.GateS <= cg.GateCoreHi : insideG;
                            float coreDist = cg.GateCoreLo >= 0f && p.GateS > cg.GateCoreHi ? p.GateS - cg.GateCoreHi
                                : p.Dir > 0f ? p.GateS + Math.Max(0f, kLo - gJoin) : float.PositiveInfinity;
                            bool blk = corrCore && carHeldByPerson && carBlocker == p;
                            // JR-T-053c: the car's own stop span on the gate path (wayFix): in it = never held, else held before it
                            bool inWayG = wayFix && InWayG(p.GateS);
                            float wayDist = wayFix && wg != null && wg.GateLo >= 0f && p.GateS > wg.GateHi ? p.GateS - wg.GateHi : float.PositiveInfinity;
                            bool atWayG = false;
                            var v = !corrClosed ? AccessCorridor.Verdict.None : AccessCorridor.JudgeWay(true, true, insideG, coreG, coreDist, entry, blk || inWayG, wayDist, out atWayG);
                            bool hold = CorrStep(p, v, corrKey, frame, ref res, corrCore, carHeldByPerson);
                            if (hold && v == AccessCorridor.Verdict.HoldHere) res.MarginHolds++;
                            if (atWayG) gEdge = wg.GateHi + AccessCorridor.BackOff;
                            if (v == AccessCorridor.Verdict.Hold) p.HoldEdgeG = gEdge;
                            else if (v == AccessCorridor.Verdict.None && wayFix && !float.IsNaN(p.HoldEdgeG)) gEdge = p.HoldEdgeG;
                            // held: in the margin where they stand, else at the edge; never moved forward
                            if (hold) gNext = insideG ? p.GateS : Math.Max(gNext, Math.Min(p.GateS, gEdge));
                        }
                        float moved = p.GateS - gNext;
                        p.Standing = moved < 0.01f;   // JR-T-053c: the car's B1 reads it (b1Extra)
                        if (moved < 0.01f) { p.Waited += B2Dt; res.PersonWait += B2Dt; }
                        p.GateS = gNext;
                        if (p.GateS <= 0f) p.Gate = false;   // on the pavement at the join point next step
                        continue;
                    }
                    float before = p.Pos;
                    // B2 (JR-T-051): only a waiter whose spot lies on the drive (incl. the margin) moves, to the nearest free place
                    // just off it; the spot = where they come to rest (queued / reached: where they stand), else their target
                    float spotBefore = p.Spot;
                    // F1: a group follower follows the leader's spot (the game rebuilds its path every update); B2 never places it
                    if (p.Leader != null && !p.Leader.Done) p.Spot = p.Leader.Spot;
                    else if (pol == B2Policy.B2 && p.Waiter)
                    {
                        bool queuedNow = p.Standing && p.QueuedBehind;
                        float spot = queuedNow || (p.Standing && Math.Abs(p.Spot - p.Pos) < 0.05f) ? p.Pos : p.Spot;
                        if (AccessClear.NearAccess(spot, spans, AccessClear.SpotMargin) >= 0)
                        {
                            BuildOcc(p);
                            // JR-T-051c: the flip only for one queued on the car span (gateOnWide: the 21889af flip, comparison only)
                            int closed = gateOnWide
                                ? (queuedNow && AccessClear.IsPlace(p.Spot, spans, FbLane, AccessClear.SpotMargin) ? (p.QueueAhead > p.Pos ? 1 : -1) : 0)
                                : AccessClear.ClosedSide(queuedNow, p.Spot, p.Pos, p.QueueAhead, spans, game, FbLane);
                            if (AccessClear.OffAccessPlace(spot, p.Pos, spans, FbLane, AccessClear.SpotMargin, closed, ref occ, out float place, out bool free))
                            {
                                if (!free && !p.NoPlaceCounted) { p.NoPlaceCounted = true; res.NoPlace++; }   // F6: once per person
                                if (Math.Abs(place - p.Spot) >= 0.05f) { p.Spot = place; res.SpotsMoved++; p.Moved = true; }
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
                    float next = p.Pos + dir * p.Speed * B2Dt;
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
                            if (o == p || o.Done || !o.Waiter || !o.Standing || o.Gate) continue;
                            if ((p.Leader ?? p) == (o.Leader ?? o)) continue;   // a group does not queue behind itself
                            float rel = (o.Pos - p.Pos) * dir;
                            if (rel > 0.01f && rel < best) { best = rel; ahead = o.Pos; blk = o; }
                        }
                        if (blk != null && (target - p.Pos) * dir > best - B2QueueGap)
                        {
                            aheadStanding = true;
                            p.QueueAhead = ahead;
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
                    float edge = forward ? gLo : gHi;
                    bool before0 = AccessClear.BeforeAccess(p.Pos, gLo, gHi, forward);
                    bool entering = before0 && (forward ? next > edge : next < edge);
                    // stock: the game's clamp at the drive edge while a car covers it; JR people pass after 2 s of a standing car on it
                    uint key = AccessClear.EdgeKey(0, 0, 0, forward);
                    if (drive && entering && carCovering)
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
                    // JR-T-053: the corridor on the pavement ([cLo, cHi]); decides give-way while a car closes it (B2's span give-way skipped)
                    bool corrDecides = false;
                    if (drive)
                    {
                        bool insideP = AccessClear.On(p.Pos, cLo, cHi);
                        if (insideP) { if (corrClosed && p.MOutside) res.CorrEntered++; p.MOutside = false; }
                        else p.MOutside = corrClosed;
                        if (corridor && pol == B2Policy.B2)
                        {
                            float cEdge = forward ? cLo - AccessCorridor.BackOff : cHi + AccessCorridor.BackOff;
                            bool ahead2 = forward ? p.Pos < cLo && target > cLo : p.Pos > cHi && target < cHi;
                            float entry = forward ? cLo - p.Pos : p.Pos - cHi;
                            // JR-T-053b: in the core / in the margin with the core ahead on their way (route metres) / leaving
                            bool coreP = corrCore ? AccessClear.On(p.Pos, kLo, kHi) : insideP;
                            bool toCore = forward ? p.Pos < kLo && target > kLo : p.Pos > kHi && target < kHi;
                            float coreDist = toCore ? (forward ? kLo - p.Pos : p.Pos - kHi) : float.PositiveInfinity;
                            bool blk = corrCore && carHeldByPerson && carBlocker == p;
                            // JR-T-053c (wayFix): the car's own stop span (B1, as InWayP): in it = never held; ahead = held before it
                            bool inWayP = false;
                            float wayDist = wayFix ? AccessCorridor.WayAhead(p.Pos, target, bLo, bHi, out inWayP) : float.PositiveInfinity;
                            if (wayFix) inWayP = InWayP(p.Pos);
                            bool atWayP = false;
                            var v = !corrClosed ? AccessCorridor.Verdict.None
                                : insideP || ahead2 || wayDist < float.PositiveInfinity
                                    ? AccessCorridor.JudgeWay(true, insideP || ahead2, insideP, coreP, coreDist, entry, blk || inWayP, wayDist, out atWayP) : AccessCorridor.Verdict.None;
                            if (atWayP) { cEdge = forward ? bLo - AccessCorridor.BackOff : bHi + AccessCorridor.BackOff; }
                            if (v == AccessCorridor.Verdict.Hold) p.HoldEdgeP = cEdge;
                            else if (v == AccessCorridor.Verdict.None && wayFix && !float.IsNaN(p.HoldEdgeP)) cEdge = p.HoldEdgeP;
                            bool active = p.CHas && p.CSt.Hold.Kind != AccessClear.KindNone && AccessClear.Fresh(true, p.CSt.Hold, frame);
                            corrDecides = v != AccessCorridor.Verdict.None || active;
                            if (corrDecides && CorrStep(p, v, corrKey, frame, ref res, corrCore, carHeldByPerson))
                            {
                                if (v == AccessCorridor.Verdict.HoldHere) res.MarginHolds++;
                                if (insideP) { if (next != p.Pos) { next = p.Pos; res.PersonWait += B2Dt; } }   // in the margin: where they stand
                                else if (forward ? next > cEdge : next < cEdge)
                                {
                                    next = forward ? Math.Max(p.Pos, Math.Min(next, cEdge)) : Math.Min(p.Pos, Math.Max(next, cEdge));
                                    res.PersonWait += B2Dt;
                                }
                            }
                        }
                    }
                    // B2: give way / room, only before the near edge with the target past it. JR-T-051c: judged on the game's car span
                    // (never trap = nobody on it is held); in the widened strip but not yet on it = judged like before it; [jLo, jHi] =
                    // where they are held (the widened span while still before it, else the car span), [rLo, rHi] = widened (room)
                    float jLo = 0f, jHi = 0f, rLo = 0f, rHi = 0f;
                    bool beforeW = false;
                    int gj = drive ? AccessClear.GiveWaySpan(p.Pos, forward, game, spans, out jLo, out jHi, out rLo, out rHi, out beforeW) : -1;
                    // gateOnWide = the 21889af gate (comparison only): judged on the widened span, nobody inside it judged
                    if (gateOnWide && drive) { gj = AccessClear.BeforeAccess(p.Pos, wLo, wHi, forward) ? 0 : -1; jLo = rLo = wLo; jHi = rHi = wHi; beforeW = false; }
                    float wEdge = forward ? jLo : jHi;
                    if (pol == B2Policy.B2 && !corrDecides && gj >= 0 && AccessClear.TargetPast(next + dir * 1f, jLo, jHi, forward) && !p.StockHeld)
                    {
                        float clear = AccessClear.ClearTime(p.Pos, jLo, jHi, forward, p.Speed);
                        // a leaving car is on the lot's lane (not the access lane) until outSeen metres before the overlap: ba726f2 sees it only then
                        bool seen = !leaving || -carX <= outSeen;
                        bool busy = car && !carOn && carX < 0f && seen && AccessClear.CarBlocks(-carX, carV, carV * carV / 10f, clear);
                        bool waitHit = false;
                        if (waitCar && car && !busy && !carOn && carX <= 0f)
                        {
                            // JR-T-052: a car waiting at the access for people on it (on the access lane, the road, or the lot's lane: the
                            // feeder search), or one pulling away within WaitReach of the overlap on the lot's lane
                            if (AccessClear.CarWaiting(-carX, carV, true, carHeldByPerson)) { busy = true; waitHit = true; }
                            else if (!seen && AccessClear.FeederCarCounts(-carX, carV, carV * carV / 10f, clear, true, carHeldByPerson, out waitHit)) busy = true;
                        }
                        // JR-T-051c: still before the widened span: a moving car on the drive holds them at the widened edge (the game's
                        // clamp would stop them at the car span's edge, inside the strip); the car's front past the pavement start,
                        // its rear not past the pavement end (Core CarOnSpan, the car lane in m from the pavement's near side)
                        if (beforeW && car && AccessClear.CarOnSpan(carX, carX - carLen, 0f, pave, carV)) busy = true;
                        bool room = !p.Waiter && AccessClear.RoomShort(forward, rLo, rHi, false, 0f, aheadStanding, ahead, B2Radius);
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
                        if (hold && waitHit && p.St.Kind == AccessClear.KindGiveWay)
                        {
                            res.WaitCarSteps++;
                            if (AccessClear.FirstWaitingCarHold(ref p.St)) res.WaitCarHolds++;
                        }
                        if (hold)
                        {
                            heldSet.Add(p); res.B2HoldSeconds += B2Dt;
                            // never trap (JR-T-051c): a B2 hold on a person already on the game's car span
                            if (AccessClear.On(p.Pos, gLo + AccessClear.EdgeTolerance, gHi - AccessClear.EdgeTolerance)) res.TrappedHolds++;
                            if (forward ? next > wEdge : next < wEdge) next = forward ? Math.Max(p.Pos, Math.Min(next, wEdge)) : Math.Min(p.Pos, Math.Max(next, wEdge));
                            // longest hold = the person's TOTAL B2 hold at this access edge (all holds of the episode, F2)
                            if (p.HoldKey != key) { p.HoldKey = key; p.HoldRun = 0f; }
                            p.HoldRun += B2Dt; res.PersonWait += B2Dt;
                            if (p.HoldRun > res.MaxB2Hold) res.MaxB2Hold = p.HoldRun;
                            if (p.Waiter) { if (p.HoldRun > res.MaxHoldWaiter) res.MaxHoldWaiter = p.HoldRun; }
                            else if (p.HoldRun > res.MaxHold) res.MaxHold = p.HoldRun;
                        }
                    }
                    if (Math.Abs(next - p.Pos) < 0.01f && Math.Abs(target - p.Pos) >= 0.05f) p.Waited += B2Dt;
                    if (p.Waited > res.WalkerWaitMax) res.WalkerWaitMax = p.Waited;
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
                    if (p.Gate) continue;
                    // in the SUV's way (walking or standing): the drive is not free
                    if (AccessCrossing.PersonInWay(p.Pos / FbLane, wayA / FbLane, wayB / FbLane, FbLane)) anyOnDrive++;
                    if (drive && p.Standing && !p.StockHeld && AccessClear.On(p.Pos, wLo + AccessClear.EdgeTolerance, wHi - AccessClear.EdgeTolerance)) res.StandWide++;
                    if (!AccessClear.On(p.Pos, gLo, gHi) || !p.Standing) continue;
                    onDrive++;
                    if (AccessClear.On(p.Pos, gLo + AccessClear.EdgeTolerance, gHi - AccessClear.EdgeTolerance)) { inner++; if (fam.Contains(p) && t > 5f) res.FamilyStandInner++; }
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
                // JR-T-052: a leaving car waits at the pavement edge for road traffic first (G7: its binding reason is a vehicle)
                float roadLimit = float.MaxValue;
                if (leaving && roadLeft > 0f)
                {
                    roadLimit = carX < -0.5f ? (float)Math.Sqrt(2f * 5f * Math.Max(0f, -0.5f - carX)) : 0f;
                    if (carX >= -1f && carV < 0.5f) roadLeft -= B2Dt;
                    if (roadLimit < limit) limit = roadLimit;
                }
                bool byPerson = false, standingInWay = false;
                B2Person blockerNow = null;
                if (carX - carLen < pave)
                {
                    foreach (var p in people)
                    {
                        // JR-T-053: beside the car on the gate path, not in its way (JR-T-053c b1Extra: within the core + b1Extra it is)
                        if (p.Gate && !InWayG(p.GateS)) continue;
                        bool inWay = p.Gate || InWayP(p.Pos);
                        bool beside = !p.Gate && AccessClear.On(p.Pos, gLo - 0.5f, gHi + 0.5f);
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
                        if (v < limit) { limit = v; if (v < CrossingPush.CreepSpeed) { byPerson = true; blockerNow = p; } }
                    }
                }
                if (carOn && carV >= 0.5f && standingInWay) res.PushedInWay++;
                carV = limit < carV ? Math.Max(limit, carV - 8f * B2Dt) : Math.Min(limit, carV + 3f * B2Dt);
                if (carV < 0.5f) { carStood += B2Dt; res.CarWait += B2Dt; if (byPerson) res.CarHeldSteps++; }
                // the car's Blocker as the game keeps it: a person while a person binds it (read by the people's next judgement)
                carHeldByPerson = byPerson && carV < 0.5f;
                carBlocker = carHeldByPerson ? blockerNow : null;
                carX += carV * B2Dt;
                if (carX - carLen > pave + 2f)
                {
                    car = false; res.Cars++; res.CarWaits.Add(carStood);
                    if (res.FirstCarAt < 0f) res.FirstCarAt = t;
                    nextCar = t + carGap * (0.5f + (float)rng.NextDouble());
                }
            }
            // cleared for good: after the last step with anyone standing on the drive past the edge tolerance (ClearedAt) / anyone
            // at all in the SUV's way (FreeAt); -1 = still occupied at the end
            // JR-T-053b (review F1 acceptance): a car still on the access at the end, and how long it has stood there in all
            if (drive && car && carX >= -1f)
            {
                res.EndStandMax = carStood;
                if (carStood > StuckSeconds) res.StuckCars++;
            }
            res.ClearedAt = lastStand < 0f ? 0f : lastStand + B2Dt >= seconds - 0.01f ? -1f : lastStand + B2Dt;
            foreach (var p in people) if (p.Waiter && !p.Done) res.LeftWaiting++;
            if (fam.Count > 0) { res.FamilyMovesMax = fam.Max(q => q.Moves); res.FamilyMovesMin = fam.Min(q => q.Moves); }
            res.FreeAt = lastAny < 0f ? 0f : lastAny + B2Dt >= seconds - 0.01f ? -1f : lastAny + B2Dt;
            res.Final = all.Select(q => q.Pos).ToList();
            res.Moved = all.Select(q => q.Moved).ToList();
            res.PeopleHeld = heldSet.Count;
            return res;
        }

        private static B2Result B2Sum(B2Result a, B2Result b) => new B2Result
        {
            Cars = a.Cars + b.Cars, CapHits = a.CapHits + b.CapHits, StandWide = a.StandWide + b.StandWide, OwnSide = a.OwnSide + b.OwnSide, StandInner = a.StandInner + b.StandInner, LeftWaiting = a.LeftWaiting + b.LeftWaiting, NoPlace = a.NoPlace + b.NoPlace, Queued = a.Queued + b.Queued, StandSteps = a.StandSteps + b.StandSteps, CarHeldSteps = a.CarHeldSteps + b.CarHeldSteps, PushedInWay = a.PushedInWay + b.PushedInWay,
            TrappedHolds = a.TrappedHolds + b.TrappedHolds, Boarded = a.Boarded + b.Boarded, SpotsMoved = a.SpotsMoved + b.SpotsMoved, GiveWayHolds = a.GiveWayHolds + b.GiveWayHolds,
            RoomHolds = a.RoomHolds + b.RoomHolds, MaxWaits = a.MaxWaits + b.MaxWaits, StopGo = a.StopGo + b.StopGo, PeoplePasses = a.PeoplePasses + b.PeoplePasses,
            WaitCarHolds = a.WaitCarHolds + b.WaitCarHolds, WaitCarSteps = a.WaitCarSteps + b.WaitCarSteps, People = a.People + b.People, PeopleHeld = a.PeopleHeld + b.PeopleHeld,
            B2HoldSeconds = a.B2HoldSeconds + b.B2HoldSeconds, MaxB2Hold = Math.Max(a.MaxB2Hold, b.MaxB2Hold),
            CarWaits = (a.CarWaits ?? new List<float>()).Concat(b.CarWaits ?? new List<float>()).ToList(),
            PersonWait = a.PersonWait + b.PersonWait, CarWait = a.CarWait + b.CarWait, MaxHold = Math.Max(a.MaxHold, b.MaxHold), MaxHoldWaiter = Math.Max(a.MaxHoldWaiter, b.MaxHoldWaiter),
            CorrEntered = a.CorrEntered + b.CorrEntered, CorrHolds = a.CorrHolds + b.CorrHolds, CorrHeld = a.CorrHeld + b.CorrHeld, CorrMaxWaits = a.CorrMaxWaits + b.CorrMaxWaits,
            GateWalkers = a.GateWalkers + b.GateWalkers, Pets = a.Pets + b.Pets, WalkerWaitMax = Math.Max(a.WalkerWaitMax, b.WalkerWaitMax),
            StuckCars = a.StuckCars + b.StuckCars, MarginHolds = a.MarginHolds + b.MarginHolds, EndStandMax = Math.Max(a.EndStandMax, b.EndStandMax),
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
            {
                // JR-T-051: only the waiters standing on the drive (incl. the 0.6 m margin) move; the others keep their spots
                B2Result o0 = B2Run(7, B2Policy.Off, 90f, 1e9f, 1e9f, 1e9f, 1e9f, 12), b0 = B2Run(7, B2Policy.B2, 90f, 1e9f, 1e9f, 1e9f, 1e9f, 12);
                var sp = FbWide();
                int onDrive = 0, ok = 0;
                for (int k = 0; k < 12; k++)
                {
                    float at = FbStop + (k % 2 == 0 ? 1 : -1) * 0.4f * (k / 2) + 0.1f;
                    bool on = AccessClear.NearAccess(at, sp, AccessClear.SpotMargin) >= 0;
                    if (on) onDrive++;
                    // at their place within the model's arrival tolerance (0.05 m: a waiter stands once that close to the target)
                    if (on ? b0.Moved[k] && AccessClear.IsPlace(b0.Final[k], sp, FbLane, AccessClear.SpotMargin - 0.05f) : !b0.Moved[k] && b0.Final[k] == o0.Final[k]) ok++;
                }
                Check(ok == 12 && onDrive >= 8 && onDrive <= 12 && b0.SpotsMoved <= 2 * onDrive && b0.NoPlace == 0 && b0.CapHits == 0,
                    $"JR-T-051 crowd: the {onDrive} on the drive move off it, the {12 - onDrive} beside it keep their stock spots exactly (moves {b0.SpotsMoved}, ok {ok}/12, no place {b0.NoPlace})");
                Check(b.SpotsMoved <= 2 * onDrive && b.NoPlace == 0 && b.CapHits == 0, $"B2 crowd: places given only to the {onDrive} on the drive ({b.SpotsMoved} moves), no 'no place', no cap hit");
            }

            // 1a. JR-T-051: a crowd at a stop BESIDE the drive (stop 1.4 m past the east margin of B2's widened span, JR-T-051b: 30.0 m):
            //     only the people whose spot lies on the drive or its margin move (2); everyone else stands exactly where stock puts them
            {
                B2Result os = B2Run(11, B2Policy.Off, 120f, 1e9f, 1e9f, 1e9f, 1e9f, 12, FbBeside), bs = B2Run(11, B2Policy.B2, 120f, 1e9f, 1e9f, 1e9f, 1e9f, 12, FbBeside);
                var sp = FbWide();
                int on = 0, same = 0, off = 0;
                for (int k = 0; k < 12; k++)
                {
                    bool was = AccessClear.NearAccess(os.Final[k], sp, AccessClear.SpotMargin) >= 0;
                    if (was) { on++; if (bs.Moved[k] && AccessClear.IsPlace(bs.Final[k], sp, FbLane, AccessClear.SpotMargin)) off++; }
                    else if (!bs.Moved[k] && bs.Final[k] == os.Final[k]) same++;
                }
                Console.WriteLine($"  crowd beside the drive (stop {FbBeside} m): stock on the drive / margin {on}, B2 moved {bs.SpotsMoved} (all off it: {off}), untouched and identical {same}; B2 [{bs}]");
                Check(on == 2 && off == on && same == 12 - on && bs.SpotsMoved == on && bs.StandInner == 0 && bs.NoPlace == 0 && bs.CapHits == 0,
                    $"JR-T-051 beside: {on} on the drive move off it, the other {same} keep the stock position exactly");
            }

            // 1b0. JR-T-051: a crowd at a stop with NO drive (plus arrivals for 10 min, no bus): every position identical to stock
            {
                B2Result on = B2Run(13, B2Policy.Off, 600f, 12f, 1e9f, 1e9f, 1e9f, 12, drive: false), bn = B2Run(13, B2Policy.B2, 600f, 12f, 1e9f, 1e9f, 1e9f, 12, drive: false);
                bool same = on.Final.Count == bn.Final.Count && Enumerable.Range(0, on.Final.Count).All(k => on.Final[k] == bn.Final[k]);
                Console.WriteLine($"  crowd with no drive (12 + arrivals, 600 s): people {bn.Final.Count}, identical to stock {same}, moves {bn.SpotsMoved}, cap hits {bn.CapHits}, no place {bn.NoPlace}");
                Check(same && bn.Final.Count > 40 && bn.SpotsMoved == 0 && bn.CapHits == 0 && bn.NoPlace == 0 && bn.OwnSide == 0,
                    "JR-T-051 no drive: all positions identical to stock (zero moves, zero cap hits, zero no-place)");
            }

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
            // JR-T-051b/c: the F5 mechanism is checked on the game's span of the 7 m geometry (widen 0, stop 1 m past it): with the live
            // 2.7 m span (5.7 m widened) no waiter in this scene is kept at an edge for 20 s, so F5 never fires there (longest waiter
            // hold printed below; AccessClearWidenTests: 0 own-side places in every live scene)
            for (int sd = 0; sd < 5; sd++) busy = B2Sum(busy, B2Run(1300 + sd, B2Policy.B2, 600f, 15f, 1e9f, 0.2f, 90f, 0, Fb7m.PastGame, true, widen: 0f, geo: Fb7m));
            B2Result busyLive = default;
            for (int sd = 0; sd < 5; sd++) busyLive = B2Sum(busyLive, B2Run(1300 + sd, B2Policy.B2, 600f, 15f, 1e9f, 0.2f, 90f, 0, FbLive.PastGame, true));
            Console.WriteLine($"  busy drive, live geometry widened: longest waiter hold {busyLive.MaxHoldWaiter:0.0} s, own-side places {busyLive.OwnSide}");
            Check(busyLive.OwnSide == 0 && busyLive.MaxHoldWaiter < AccessClear.WaiterEdgeSeconds && busyLive.CarHeldSteps == 0 && busyLive.StandInner == 0,
                $"F5 live: no waiter kept at an edge for {AccessClear.WaiterEdgeSeconds} s with the widened live span ({busyLive.MaxHoldWaiter:0.0} s), no car held, nobody on the drive");
            Console.WriteLine($"  busy drive, stop across it (5 x 600 s): B2 [{busy}]");
            Check(busy.OwnSide > 0 && busy.StandInner == 0 && busy.TrappedHolds == 0 && busy.PushedInWay == 0,
                $"F5: waiters held at the edge get own-side places ({busy.OwnSide}); nobody stands on the drive, never trapped");
            Check(busy.MaxHoldWaiter <= AccessClear.WaiterEdgeSeconds + 1f, $"F5: no waiter is held at the edge much past {AccessClear.WaiterEdgeSeconds} s ({busy.MaxHoldWaiter:0.0} s)");

            // 2. random hour-long runs: waiters every ~12 s, walkers every ~5 s, a car turning in every ~25 s, a bus every 120 s
            B2Result ot = default, vt = default, bt = default, bt0 = default;
            int seeds = 30;
            for (int sd = 0; sd < seeds; sd++)
            {
                ot = B2Sum(ot, B2Run(500 + sd, B2Policy.Off, 1800f, 12f, 5f, 25f, 120f, 0));
                vt = B2Sum(vt, B2Run(500 + sd, B2Policy.V150, 1800f, 12f, 5f, 25f, 120f, 0));
                bt = B2Sum(bt, B2Run(500 + sd, B2Policy.B2, 1800f, 12f, 5f, 25f, 120f, 0));
                bt0 = B2Sum(bt0, B2Run(500 + sd, B2Policy.B2, 1800f, 12f, 5f, 25f, 120f, 0, widen: 0f, gateOnWide: true));
            }
            Console.WriteLine($"  Fernbrook random ({seeds} x 1800 s): off [{ot}]");
            Console.WriteLine($"                                    1.5.0 [{vt}]");
            Console.WriteLine($"                                    B2 [{bt}]");
            Check(bt.StandInner == 0 && bt.StandSteps * 100 < vt.StandSteps * 15, $"B2: nobody stands on the drive past the edge tolerance (1.5.0 {vt.StandInner}); standing at its edge too: cut by > 85%");
            Check(bt.CarHeldSteps * 10 < vt.CarHeldSteps, "B2: car-steps held by a person at the drive cut by > 90% vs 1.5.0");
            Check(bt.Cars >= vt.Cars, "B2: at least as many cars into the drive as 1.5.0");
            Check(bt.PushedInWay == 0 && vt.PushedInWay == 0, "safety floor kept: no car moves over a person standing in its way (1.5.0 and B2)");
            Check(bt.TrappedHolds == 0, "never trap: no B2 hold on a person already on the drive");
            // JR-T-051: compared as the share of all waiters who boarded (the car timings draw from the arrivals' random stream, so
            // each policy sees a slightly different number of waiters: 1.5.0 {vt.Boarded + vt.LeftWaiting}, B2 {bt.Boarded + bt.LeftWaiting})
            // JR-T-051c: checked on the real (widened) build at the live drive width again (JR-T-051b had moved it to the game span)
            double shareV = vt.Boarded / (double)(vt.Boarded + vt.LeftWaiting), shareB = bt0.Boarded / (double)(bt0.Boarded + bt0.LeftWaiting), shareW = bt.Boarded / (double)(bt.Boarded + bt.LeftWaiting);
            Console.WriteLine($"  boarding share: 1.5.0 {shareV:P2}, B2 game span (c4e7000) {shareB:P2}, B2 widened {shareW:P2}");
            Check(shareW >= shareV * 0.995, $"B2: boarding share not worse than 1.5.0 ({shareW:P2} of {bt.Boarded + bt.LeftWaiting} vs {shareV:P2} of {vt.Boarded + vt.LeftWaiting})");
            Check(bt.CarHeldSteps == 0, $"JR-T-051c random: no car-step held by a person ({bt.CarHeldSteps})");
            Check(bt.MaxHold <= AccessClear.MaxWaitSeconds + 0.3f, $"F2 random: total hold per person walking through within the give-way cap ({bt.MaxHold:0.0} s)");
            Check(bt.StopGo == 0, "hysteresis: no hold restarted within the commit time");
            Check(bt.GiveWayHolds > 0, "give-way holds occur in the scene");

            // 3. queue: the stop point just past the drive (1 m past B2's widened span, FbPast), arrivals from the west only (the stock queue grows back onto the drive)
            B2Result vr = default, br = default;
            for (int sd = 0; sd < 10; sd++)
            {
                vr = B2Sum(vr, B2Run(900 + sd, B2Policy.V150, 1800f, 15f, 1e9f, 25f, 90f, 0, FbPast, true));
                br = B2Sum(br, B2Run(900 + sd, B2Policy.B2, 1800f, 15f, 1e9f, 25f, 90f, 0, FbPast, true));
            }
            Console.WriteLine($"  queue past the drive (10 x 1800 s): 1.5.0 [{vr}]");
            Console.WriteLine($"                                      B2 [{br}]");
            Check(br.StandInner == 0 && br.StandSteps * 10 < vr.StandSteps, "B2 queue: nobody stands on the drive past the edge tolerance, all standing cut by > 90% (the queue skips the drive)");
            Check(br.CarHeldSteps * 2 < vr.CarHeldSteps && br.Cars >= vr.Cars, "B2 queue: car-steps held by a person more than halved, cars not fewer");
            Check(br.PushedInWay == 0 && br.TrappedHolds == 0 && br.CarHeldSteps == 0,
                $"B2 queue (widened): safety floor, never trap, no car-step held by a person ({br.CarHeldSteps})");
            // JR-T-051c: boarding checked on the real (widened) build at the live drive width again
            Check(br.Boarded * 100 >= vr.Boarded * 99 && br.Boarded + br.LeftWaiting >= vr.Boarded,
                $"B2 queue (widened): boarding not worse ({br.Boarded} + {br.LeftWaiting} vs {vr.Boarded} + {vr.LeftWaiting})");
        }

        /// <summary>
        /// JR-T-051b: the Fernbrook scenes before (B2 on the game's span, widen 0) and after the widening (half the 3 m drive lane per
        /// side). "standing on drive" = the game's span (incl. the edge tolerance; inner = past it), "B2-placed on widened" = standing
        /// past the edge tolerance inside B2's widened span, not held by the game's own clamp (which stays at the game's span edge).
        /// </summary>
        private static void AccessClearWidenTests()
        {
            B2Result Sum(int n, Func<int, float, FbGeo, bool, B2Result> run, float w, FbGeo g, bool gate) { B2Result r = default; for (int k = 0; k < n; k++) r = B2Sum(r, run(k, w, g, gate)); return r; }
            string Row(B2Result r) => $"moved {r.SpotsMoved} (+{r.OwnSide} own-side) | cap {r.CapHits} | no place {r.NoPlace} | on drive {r.StandSteps} ({r.StandInner}) | B2-placed on widened {r.StandWide} | car-steps held {r.CarHeldSteps} | into in-way {r.PushedInWay} | held inside {r.TrappedHolds} | cars {r.Cars} | give-way {r.GiveWayHolds} | wait {r.PersonWait:0} s | boarded {r.Boarded} (+{r.LeftWaiting})";
            // stops relative to the geometry: PastGame / BesideGame = the 7 m geometry's 27.5 / 28.5 m; Past / Beside = off the widened span
            var scenes = new (string Name, int N, Func<int, float, FbGeo, bool, B2Result> Run)[]
            {
                ("crowd 12 over the drive", 1, (k, w, g, x) => B2Run(7, B2Policy.B2, 90f, 1e9f, 1e9f, 1e9f, 60f, 12, widen: w, geo: g, gateOnWide: x)),
                ("family of 3 alone", 1, (k, w, g, x) => B2Run(7, B2Policy.B2, 90f, 1e9f, 1e9f, 1e9f, 60f, 0, family: 3, widen: w, geo: g, gateOnWide: x)),
                ("family in crowd", 1, (k, w, g, x) => B2Run(7, B2Policy.B2, 90f, 1e9f, 1e9f, 1e9f, 60f, 12, family: 3, widen: w, geo: g, gateOnWide: x)),
                ("busy drive 5x600 s, stop past game span", 5, (k, w, g, x) => B2Run(1300 + k, B2Policy.B2, 600f, 15f, 1e9f, 0.2f, 90f, 0, g.PastGame, true, widen: w, geo: g, gateOnWide: x)),
                ("busy drive 5x600 s, stop past widened", 5, (k, w, g, x) => B2Run(1300 + k, B2Policy.B2, 600f, 15f, 1e9f, 0.2f, 90f, 0, g.Past, true, widen: w, geo: g, gateOnWide: x)),
                ("random 30x1800 s", 30, (k, w, g, x) => B2Run(500 + k, B2Policy.B2, 1800f, 12f, 5f, 25f, 120f, 0, widen: w, geo: g, gateOnWide: x)),
                ("queue 10x1800 s, stop past game span", 10, (k, w, g, x) => B2Run(900 + k, B2Policy.B2, 1800f, 15f, 1e9f, 25f, 90f, 0, g.PastGame, true, widen: w, geo: g, gateOnWide: x)),
                ("queue 10x1800 s, stop past widened", 10, (k, w, g, x) => B2Run(900 + k, B2Policy.B2, 1800f, 15f, 1e9f, 25f, 90f, 0, g.Past, true, widen: w, geo: g, gateOnWide: x)),
                ("crowd beside game span", 1, (k, w, g, x) => B2Run(11, B2Policy.B2, 120f, 1e9f, 1e9f, 1e9f, 1e9f, 12, g.BesideGame, widen: w, geo: g, gateOnWide: x)),
                ("crowd beside widened", 1, (k, w, g, x) => B2Run(11, B2Policy.B2, 120f, 1e9f, 1e9f, 1e9f, 1e9f, 12, g.Beside, widen: w, geo: g, gateOnWide: x)),
            };
            foreach (var geo in new[] { FbLive, Fb7m })
            {
                foreach (var sc in scenes)
                {
                    // c4e7000 = B2 on the game span (widen 0); 21889af = widened, give-way gate on the widened span; 051c = widened, give-way on the game span
                    B2Result before = Sum(sc.N, sc.Run, 0f, geo, true), old = Sum(sc.N, sc.Run, FbHalf, geo, true), after = Sum(sc.N, sc.Run, FbHalf, geo, false);
                    Console.WriteLine($"  WIDEN [{geo.Name}] {sc.Name}: c4e7000 [{Row(before)}]");
                    Console.WriteLine($"  WIDEN [{geo.Name}] {sc.Name}: 21889af [{Row(old)}]");
                    Console.WriteLine($"  WIDEN [{geo.Name}] {sc.Name}: 051c    [{Row(after)}]");
                    Check(after.StandInner == 0 && after.PushedInWay == 0 && after.TrappedHolds == 0 && after.CapHits == 0 && after.NoPlace == 0,
                        $"JR-T-051c [{geo.Name}] {sc.Name}: nobody stands on the car span, never into a person in the way, never trapped, no cap hit, no 'no place'");
                    if (geo != FbLive) continue;   // the 7 m estimate: printed for comparison (digest), safety checked above
                    Check(after.CarHeldSteps == 0, $"JR-T-051c [{geo.Name}] {sc.Name}: no car-step held by a person (21889af {old.CarHeldSteps}, now {after.CarHeldSteps})");
                    // standing on the drive: near the 21889af numbers (at most one short hold of one person, 30 person-steps = 8 s, above the
                    // larger of c4e7000 / 21889af: a waiter held at the car span's edge for the SUV instead of walking in front of it)
                    Check(after.StandSteps <= Math.Max(before.StandSteps, old.StandSteps) + 30,
                        $"JR-T-051c [{geo.Name}] {sc.Name}: standing at the drive near c4e7000 / 21889af ({before.StandSteps} / {old.StandSteps} -> {after.StandSteps})");
                }
            }
            // no drive: still identical to stock with the widening on
            B2Result on = B2Run(13, B2Policy.Off, 600f, 12f, 1e9f, 1e9f, 1e9f, 12, drive: false), bn = B2Run(13, B2Policy.B2, 600f, 12f, 1e9f, 1e9f, 1e9f, 12, drive: false, widen: FbHalf);
            bool same = on.Final.Count == bn.Final.Count && Enumerable.Range(0, on.Final.Count).All(k => on.Final[k] == bn.Final[k]);
            Console.WriteLine($"  WIDEN no drive (12 + arrivals, 600 s): people {bn.Final.Count}, identical to stock {same}, moves {bn.SpotsMoved}");
            Check(same && bn.SpotsMoved == 0 && bn.OwnSide == 0, "JR-T-051b no drive: positions identical to stock with the widening on");
        }

        /// <summary>JR-T-052 core: the waiting-car judgement (Core AccessClear.CarWaiting / FeederCarCounts / FirstWaitingCarHold).</summary>
        private static void AccessClearWaitingCarCoreTests()
        {
            // a standing car, front 0.5 m before the overlap, path takes the access, blocker a person on this crossing: waits
            Check(AccessClear.CarWaiting(0.5f, 0f, true, true), "JR-T-052: a standing car before the pavement, held by people on it, waits at the access");
            Check(AccessClear.CarWaiting(0f, 0.2f, true, true) && AccessClear.CarWaiting(AccessClear.WaitReach, 0.49f, true, true), "JR-T-052: near-standing (< 0.5 m/s), front at the overlap start or 4 m before it: waits");
            Check(!AccessClear.CarWaiting(-0.1f, 0f, true, true), "JR-T-052: a car standing ON the crossing is not a waiting car (the game's clamp + the people pass, 0.3.6)");
            Check(!AccessClear.CarWaiting(AccessClear.WaitReach + 0.1f, 0f, true, true), "JR-T-052: a car farther back (queued behind) does not count");
            Check(!AccessClear.CarWaiting(0.5f, 0.5f, true, true) && !AccessClear.CarWaiting(0.5f, -0.6f, true, true), "JR-T-052: a moving car is G11's CarBlocks, not a waiting car");
            Check(!AccessClear.CarWaiting(0.5f, 0f, true, false), "JR-T-052: binding reason not people on this crossing (exit give-way, box room, car ahead): people not held");
            Check(!AccessClear.CarWaiting(0.5f, 0f, false, true), "JR-T-052: a car whose path does not take this access: no hold");
            Check(AccessClear.HeldByPersonOnCrossing(true, true) && !AccessClear.HeldByPersonOnCrossing(true, false) && !AccessClear.HeldByPersonOnCrossing(false, true),
                "JR-T-052: held by a person on THIS crossing only");
            // feeder (the lot's own lane, way out): waiting, or pulling away within WaitReach
            Check(AccessClear.FeederCarCounts(1f, 0f, 0f, 2f, true, true, out bool w1) && w1, "JR-T-052 feeder: a car waiting in the lot counts (waiting)");
            Check(AccessClear.FeederCarCounts(2f, 2f, 0.4f, 2f, true, false, out bool w2) && !w2, "JR-T-052 feeder: the waiting car pulling away (2 m/s, 2 m) counts as a moving car");
            Check(!AccessClear.FeederCarCounts(AccessClear.WaitReach + 1f, 8f, 6f, 3f, true, false, out _), "JR-T-052 feeder: lot traffic farther than WaitReach is not read");
            Check(!AccessClear.FeederCarCounts(1f, 0f, 0f, 2f, true, false, out _), "JR-T-052 feeder: a standing car held by something else does not count");
            Check(!AccessClear.FeederCarCounts(1f, 2f, 0.4f, 2f, false, true, out _), "JR-T-052 feeder: a car whose path does not take the access does not count");
            Check(!AccessClear.FeederCarCounts(-0.5f, 0f, 0f, 2f, true, true, out _), "JR-T-052 feeder: front past the overlap start: not a waiting car");
            // moving car path unchanged: CarWaiting never fires for a moving car, so busy for a moving car = CarBlocks exactly
            bool same = true;
            for (float gap = 0.5f; gap < 40f; gap += 1.3f)
                for (float v = 0.5f; v < 15f; v += 0.7f)
                    for (float clr = 0f; clr < 6f; clr += 1.1f)
                    {
                        bool before = AccessClear.CarBlocks(gap, v, v * v / 10f, clr);
                        bool after = before || AccessClear.CarWaiting(gap, v, true, true);
                        if (before != after) same = false;
                    }
            Check(same, "JR-T-052: moving cars judged exactly as before (CarBlocks)");
            // per person and edge: the max wait stays (walking through 20 s; a waiter has none), counted once per episode
            var st = default(AccessClear.State);
            uint f0 = 1000, key = AccessClear.EdgeKey(5, 1, 0, true);
            bool held = AccessClear.Step(ref st, false, key, true, false, f0, out var ev0);
            Check(held && ev0 == AccessClear.Event.HoldStart && st.Kind == AccessClear.KindGiveWay, "JR-T-052: a person before the edge is held (give-way) for a waiting car");
            Check(AccessClear.FirstWaitingCarHold(ref st) && !AccessClear.FirstWaitingCarHold(ref st), "JR-T-052: 'people held for a waiting car' counts once per episode");
            AccessClear.Event evm = AccessClear.Event.None;
            uint f;
            for (f = f0 + 16; f < f0 + 40 * 60; f += 16)
            {
                if (!AccessClear.Step(ref st, true, key, true, false, f, out evm)) break;
            }
            Check(evm == AccessClear.Event.MaxWait && Math.Abs((f - f0) / 60f - AccessClear.MaxWaitSeconds) < 0.3f,
                $"JR-T-052: a car that never moves: the held person goes after the {AccessClear.MaxWaitSeconds} s max wait ({(f - f0) / 60f:0.0} s)");
            var st2 = default(AccessClear.State);
            AccessClear.Step(ref st2, false, AccessClear.EdgeKey(6, 1, 0, true), true, false, 5000, out _);
            AccessClear.FirstWaitingCarHold(ref st2);
            AccessClear.Step(ref st2, false, AccessClear.EdgeKey(6, 1, 1, true), true, false, 5016, out _);
            Check(AccessClear.FirstWaitingCarHold(ref st2), "JR-T-052: a new access edge = a new episode (counted again)");
            // never trap: a person on the car span is not judged at all
            var game = default(AccessClear.Spans); game.Add(19.3f, 22.0f);
            var wide = default(AccessClear.Spans); wide.Add(17.8f, 23.5f);
            Check(AccessClear.GiveWaySpan(20.5f, true, game, wide, out _, out _, out _, out _, out _) < 0 && AccessClear.GiveWaySpan(17f, true, game, wide, out _, out _, out _, out _, out _) == 0,
                "JR-T-052: never trap: someone on the crossing is never held (only people still before it)");
            var d = new long[AccessClearCounts.Count];
            d[AccessClearCounts.WaitingCarHolds] = 7; d[AccessClearCounts.WaitingCarUpdates] = 40; d[AccessClearCounts.FeederSearches] = 9;
            string t = AccessClearCounts.Format(d, true);
            Check(AccessClearCounts.Any(d) && t.Contains("held for a waiting car 7 (updates 40)") && t.Contains("feeder searches 9"), "JR-T-052 counters text");
        }

        private static string Pct(List<float> xs, double q)
        {
            if (xs == null || xs.Count == 0) return "-";
            var o = xs.OrderBy(v => v).ToList();
            return o[Math.Min(o.Count - 1, (int)Math.Ceiling(q * o.Count) - 1)].ToString("0.0");
        }

        private static string StreamRow(B2Result r) =>
            $"cars {r.Cars} | car-steps held by a person {r.CarHeldSteps} | car wait mean/max/p95 {(r.CarWaits.Count > 0 ? r.CarWaits.Average() : 0):0.0} / {(r.CarWaits.Count > 0 ? r.CarWaits.Max() : 0):0.0} / {Pct(r.CarWaits, 0.95)} s"
            + $" | held for a waiting car {r.WaitCarHolds} ({r.WaitCarSteps} steps) | max-wait releases {r.MaxWaits} | people held {r.PeopleHeld}/{r.People}, B2 wait mean/max {(r.PeopleHeld > 0 ? r.B2HoldSeconds / r.PeopleHeld : 0):0.0} / {r.MaxB2Hold:0.0} s"
            + $" | standing on drive {r.StandSteps} ({r.StandInner}) | into in-way {r.PushedInWay} | held inside {r.TrappedHolds} | stop-go {r.StopGo}";

        /// <summary>
        /// JR-T-052: school out at a gate: a stream of people both ways along the pavement (one every ~0.6 s), cars leaving the lot
        /// and turning in (one every ~10 s, half each), 30 x 600 s. Before = ba726f2 (no waiting-car rule; a leaving car seen only on
        /// the access lane, 1.5 m before the pavement), after = 1.6.2.
        /// </summary>
        private static void AccessClearWaitingCarSceneTests()
        {
            B2Result Sum(int n, Func<int, B2Result> run) { B2Result r = default; for (int k = 0; k < n; k++) r = B2Sum(r, run(k)); return r; }
            var scenes = new (string Name, int N, Func<int, bool, B2Policy, B2Result> Run)[]
            {
                ("school out: stream 0.6 s, cars 10 s (half leaving)", 30, (k, w, pol) => B2Run(2000 + k, pol, 600f, 1e9f, 0.6f, 10f, 1e9f, 0, carOut: 0.5f, waitCar: w)),
                ("school out, leaving only", 30, (k, w, pol) => B2Run(2100 + k, pol, 600f, 1e9f, 0.6f, 10f, 1e9f, 0, carOut: 1f, waitCar: w)),
                ("school out, turning in only", 30, (k, w, pol) => B2Run(2200 + k, pol, 600f, 1e9f, 0.6f, 10f, 1e9f, 0, carOut: 0f, waitCar: w)),
                ("busy pavement: stream 2 s, cars 20 s (half leaving)", 30, (k, w, pol) => B2Run(2300 + k, pol, 600f, 1e9f, 2f, 20f, 1e9f, 0, carOut: 0.5f, waitCar: w)),
                ("stream + exit give-way 8 s (road traffic) per leaving car", 30, (k, w, pol) => B2Run(2400 + k, pol, 600f, 1e9f, 0.6f, 15f, 1e9f, 0, carOut: 1f, waitCar: w, roadHold: 8f)),
                ("stream + waiters (stop on the drive), cars 10 s", 30, (k, w, pol) => B2Run(2500 + k, pol, 600f, 12f, 0.6f, 10f, 120f, 0, carOut: 0.5f, waitCar: w)),
            };
            foreach (var sc in scenes)
            {
                B2Result off = Sum(sc.N, k => sc.Run(k, false, B2Policy.Off)), before = Sum(sc.N, k => sc.Run(k, false, B2Policy.B2)), after = Sum(sc.N, k => sc.Run(k, true, B2Policy.B2));
                Console.WriteLine($"  WAITCAR {sc.Name}: off     [{StreamRow(off)}]");
                Console.WriteLine($"  WAITCAR {sc.Name}: ba726f2 [{StreamRow(before)}]");
                Console.WriteLine($"  WAITCAR {sc.Name}: 1.6.2   [{StreamRow(after)}]");
                Check(after.PushedInWay == 0 && after.TrappedHolds == 0 && after.StandInner == 0, $"JR-T-052 {sc.Name}: never into a person in the way, never trapped, nobody standing on the drive");
                Check(before.WaitCarHolds == 0, $"JR-T-052 {sc.Name}: ba726f2 has no waiting-car holds");
                Check(after.MaxB2Hold <= AccessClear.MaxWaitSeconds + 0.6f || after.MaxHoldWaiter > 0f, $"JR-T-052 {sc.Name}: total hold per person within the max wait ({after.MaxB2Hold:0.0} s)");
                Check(after.CarHeldSteps <= before.CarHeldSteps, $"JR-T-052 {sc.Name}: no more car-steps held by a person than ba726f2 ({after.CarHeldSteps} vs {before.CarHeldSteps})");
                Check(after.CarWait <= before.CarWait * 1.02f + 1f, $"JR-T-052 {sc.Name}: cars wait no longer in total than with ba726f2 ({after.CarWait:0} vs {before.CarWait:0} s)");
                Check(after.Cars >= before.Cars, $"JR-T-052 {sc.Name}: at least as many cars through as ba726f2 ({after.Cars} vs {before.Cars})");
                if (sc.Name.StartsWith("stream + exit give-way"))
                {
                    // the waiting-car rule proper: the car waits at the pavement for road traffic, people step in front of it, then it
                    // stands for them; 1.6.2 holds the stream for it, so it leaves when the road clears
                    Check(after.WaitCarHolds > 0 && after.CarWaits.Max() < before.CarWaits.Max(), $"JR-T-052 {sc.Name}: people held for the waiting car, longest car wait down ({after.CarWaits.Max():0.0} vs {before.CarWaits.Max():0.0} s)");
                }
                if (sc.Name.StartsWith("school out:")) Check(after.CarHeldSteps < before.CarHeldSteps / 2, $"JR-T-052 {sc.Name}: car-steps held by a person at least halved");
            }
        }

        private static void AccessClearBenchTests()
        {
            // micro-benchmark of the Core work one person costs per update (judgement + spot + room + state step)
            var spans = default(AccessClear.Spans);
            spans.Add(FbLo, FbHi); spans.Add(30f, 33f);
            var st = default(AccessClear.State);
            var none = new B2Occ { Areas = new List<(float, float)>(), Reach = B2Reach };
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
                if (AccessClear.OffAccessPlace(FbStop + (i % 7), p, spans, FbLane, AccessClear.SpotMargin, 0, ref none, out float ns, out _)) acc += ns;
            }
            sw.Stop();
            double ns1 = sw.Elapsed.TotalMilliseconds * 1e6 / n;
            Console.WriteLine($"  AccessClear core: {ns1:0.0} ns per person-update ({n} judgements, {holds} holds, checksum {acc:0})");
            Check(ns1 < 2000.0, "core judgement well under 2 us per person-update (managed, unoptimised by Burst)");
        }

        private static void AccessClearRepoTests()
        {
            string root = RepoRoot();
            string sys = T59Flat(File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs")));
            string mod = File.ReadAllText(Path.Combine(root, "JunctionRules", "Mod.cs"));
            string set = File.ReadAllText(Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            string api = File.ReadAllText(Path.Combine(root, "JunctionRules", "Api", "JunctionRulesApi.cs"));
            string dev = File.ReadAllText(Path.Combine(root, "DEVIATIONS.md"));
            Check(mod.Contains("updateSystem.UpdateAfter<AccessClearSystem, HumanNavigationSystem>(SystemUpdatePhase.GameSimulation);"), "registered after the game's HumanNavigationSystem (post-pass)");
            Check(!Directory.GetFiles(Path.Combine(root, "JunctionRules", "Vanilla")).Any(f2 => Path.GetFileName(f2).Contains("Human")), "no copy of HumanNavigationSystem");
            // JR-T-062: the walker's pedestrian flags are read once in PRE (w.PedFlags = the lane's PedestrianLane flags)
            Check(sys.Contains("if (AccessClear.PavementLane(w.PedFlags) && m_LaneOverlaps.TryGetBuffer(lane.m_Lane, out DynamicBuffer<LaneOverlap> ov)")
                && sys.Contains("if (m_RuleOn && AccessCorridor.WalkingLane(w.PedFlags))") && sys.Contains("w.PedFlags = (int)ped.m_Flags;") && sys.Contains("!AccessCorridor.WalkingLane((int)np.m_Flags)) break;"),
                "zebras / signal crossings untouched (B2 pavement lanes only; JR-T-053 corridor: walking lanes = pavement, paths, unmarked crossings)");
            // JR-T-051c: judged on the game's own car span (Core GiveWaySpan: -1 once the person is past its near edge)
            string giveWay = "int j = AccessClear.GiveWaySpan(p, forward, Metres(acc.Game, len), m, out float lo, out float hi, out float wlo, out float whi, out bool beforeWide);";
            Check(sys.Contains(giveWay) && sys.Contains("if (j < 0) return changed;") && sys.Contains("if (!AccessClear.TargetPast(x * len, lo, hi, forward))")
                && sys.IndexOf(giveWay) < sys.IndexOf("AccessClear.Step(ref st"), "holds only before the near edge of the game's car span (never trap)");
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
            string core = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "AccessClear.cs"));
            // JR-T-052: a car waiting at the access for people on that crossing holds the people still before it
            Check(sys.Contains("m_MovingTree = m_ObjectSearchSystem.GetMovingSearchTree(true, out JobHandle treeDeps)") && sys.Contains("m_ObjectSearchSystem.AddMovingSearchTreeReader(h);"),
                "JR-T-052: the moving-object search tree is read with its dependency and the reader registered");
            Check(sys.Split("if (Waits(o.m_LaneObject, accessLane, gap, speed, true)) return true;").Length - 1 == 2, "JR-T-052: waiting cars read on the access lane and on the road lane (way in)");
            Check(sys.Contains("return AccessClear.HeldByPersonOnCrossing(person, here);") && sys.Contains("AccessClear.CarWaiting(gap, speed, takes, HeldByCrossing(car, accessLane))"),
                "JR-T-052: only a car whose own blocker is a person on this crossing counts as waiting");
            Check(sys.Contains("bool person = m_Walkers.TryLane(cb.m_Blocker, out HumanCurrentLane hl);") && !sys.Contains("m_HumanEntityData") && !sys.Contains("m_HumanLaneData"),
                "JR-T-052 + JR-T-052b: the waiting car's blocker is read through the shared Walkers (a person or an animal on foot)");
            Check(sys.Contains("AccessClear.FeederCarCounts(gap, speed, braking, clear, true, HeldByCrossing(car, accessLane), out bool waiting)") && sys.Contains("if (!Takes(car, accessLane)) continue;")
                && sys.Contains("m_Found.Length >= AccessClear.MaxFeeders"), "JR-T-052: feeder search bounded (MaxFeeders), path must take the access lane");
            Check(sys.Contains("if (!m_Cars.HasComponent(item)) return;") && sys.IndexOf("if (!m_Cars.HasComponent(item)) return;") < sys.IndexOf("m_Found.Add(item);"),
                "review F1: the feeder search keeps only cars (people and animals are in the moving tree too and must not use up MaxFeeders)");
            Check(!sys.Contains("GetStaticSearchTree") && sys.Split("m_MovingTree.Iterate(").Length - 1 == 3, "JR-T-052 / JR-T-053 / JR-T-053b: local moving-tree queries only (feeder; corridor car once per access and frame; proximity once per building path lane and frame), no other search");
            Check(sys.Contains("Add(AccessClearCounts.WaitingCarUpdates, 1);") && sys.Contains("Add(AccessClearCounts.WaitingCarHolds, 1);") && sys.Contains("Add(AccessClearCounts.FeederSearches, 1);"),
                "JR-T-052: waiting-car and feeder-search counters");
            Check(core.Contains("gap >= 0f") && core.Contains("UnmarkedCrossing.StandingSpeed"), "JR-T-052: a waiting car stands BEFORE the overlap (people pass 0.3.6 handles one on it)");
            Check(sys.Contains("AccessClear.OffAccessPlace(spot, p, m, len, AccessClear.SpotMargin, closed, ref occ, out float place, out bool free)") && sys.Contains("m_WaypointData.HasComponent(next) || m_TaxiStandData.HasComponent(next)"),
                "JR-T-051: waiters (incl. transit stop / taxi stand) on an access move to the nearest free place just off it (Core OffAccessPlace)");
            Check(sys.Contains("if (AccessClear.NearAccess(spot, m, AccessClear.SpotMargin) < 0) return false;")
                && sys.IndexOf("if (AccessClear.NearAccess(spot, m, AccessClear.SpotMargin) < 0) return false;") < sys.IndexOf("Occupancy occ = Others(person, lane.m_Lane, curve, m, geometry);"),
                "JR-T-051: a spot off every access returns untouched before anything is read (no re-place, no claims)");
            Check(!core.Contains("WaitingPlace(") && !core.Contains("ClaimHolds") && !core.Contains("SearchPlace") && !core.Contains("MoveSpot") && !sys.Contains("occ.Taken(y)"),
                "JR-T-051: the place grid, claims and the old spot move are gone");
            Check(sys.Contains("AccessClear.Step(ref st, AccessClear.Fresh(has, st, m_Frame), key, busy, roomShort, m_Frame, !final, out AccessClear.Event ev)")
                && sys.Contains("bool roomShort = !final && AccessClear.RoomShort("), "fix 2: no max wait and no room hold for waiters; caps kept for people walking through");
            Check(!sys.Contains("QueueFlip") && !File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "AccessClear.cs")).Contains("QueueFlip"), "fix 2: the queue flip is folded into the place rule (one general rule)");
            Check(set.Contains("PeopleKeepAccessesClear = AccessClear.DefaultOn;") && set.Contains("\"People keep building accesses clear\""), "own setting, default from Core, locale");
            Check(api.Contains("AccessClearSystem.Summary()"), "counters readable through the why API notes");
            Check(dev.Contains("JR-T-047 B2"), "DEVIATIONS documents B2");
            // fix 3 (re-review F1/F3/F5/F6/F8)
            Check(sys.Contains("GetComponentLookup<GroupMember>(true)") && sys.Contains("if (final && !follower && Place(") && sys.Contains("AccessClear.GroupReach(reach, Followers(o), gap)"),
                "F1: group followers are never placed; their leader's place reserves room for them");
            Check(sys.Contains("Add(AccessClearCounts.PlaceCapHits, 1);") && sys.Contains("if (read >= kMaxPeopleRead) { occ.Overflow = true; break; }") && sys.Contains("FixedList4096Bytes<float2> Areas"),
                "F3: people read capped at 256 per lane (one entry each, list holds 511), overflow counted");
            Check(sys.Split("AccessClear.WaiterGivesUp(").Length - 1 == 2 && sys.Contains("AccessClear.OwnSidePlace("), "F5: a waiter kept at the edge gets an own-side place (judged hold and game clamp)");
            Check(sys.Contains("if (AccessClear.FirstNoPlace(ref ns, m_Frame)) Add(AccessClearCounts.NoPlace, 1);") && sys.Contains("AccessClear.Stale(s, m_Frame, kSweepEvery)"), "F6: no waiting place counted once per person");
            Check(!sys.Contains("else if (noPlace)") && sys.Contains("                if (noPlace)\n"), "review JR-T-051: no waiting place counted whether or not Place changed the target (it moves them to the nearer edge and returns true)");
            Check(set.Contains("only when the version check passed at game start"), "F8: locale names the version gate");
            // JR-T-051b: every span widened by half its car lane width (one place, Core Widened), before any consumer reads it
            Check(sys.Contains("acc.Add(lo, hi, AccessHalfWidth(ov[j].m_Other));") && sys.Contains("acc.Spans = AccessClear.Widened(acc.Spans, acc.Half, len, 1f);")
                && sys.Contains("math.max(0f, nl.m_Width) * 0.5f") && sys.IndexOf("m_CurveData.TryGetComponent(lane.m_Lane, out Curve curve) && curve.m_Length > 0.01f && PaveAccesses(lane.m_Lane, ov, curve.m_Length, out Accesses acc)") > 0
                && sys.Contains("bool any = ReadAccesses(ov, len, out acc);"),
                "JR-T-051b: access spans widened by half the access car lane's own width (NetLaneData), read once per lane");
            // JR-T-051c: give-way on the game's span (Busy reads its car lanes), a car on the span counts only before the widened span,
            // the queue flip only on the car span; places / counters / room keep the widened span
            Check(sys.Contains("acc.Game = acc.Spans;") && sys.Contains("bool busy = Busy(ov, acc.Game, j, clear, beforeWide);")
                && sys.Contains("onSpanCounts && AccessClear.CarOnSpan(x + front, x + back, at, atEnd, speed)")
                && sys.Contains("int closed = AccessClear.ClosedSide(queued, y, p, qb, m, game, len);")
                && sys.Contains("AccessClear.RoomShort(forward, wlo, whi, false,") && sys.Contains("OwnSide(person, ref lane, curve, m, geometry, wlo, whi, forward)")
                && sys.Contains("int onIdx = m.IndexOn(p);"),
                "JR-T-051c: give-way on the game's car span; places, standing counters, room and own-side places on the widened span");
            Check(set.Contains("the whole width of the drive") && File.ReadAllText(Path.Combine(root, "JunctionRules", "Properties", "PublishConfiguration.xml")).Contains("the whole drive is now kept clear")
                && dev.Contains("JR-T-051b"), "JR-T-051b: locale, changelog and DEVIATIONS mention the widened drive");
        }
    }
}
