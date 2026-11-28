using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-058 (JR 1.6.7-lot, owner 26 Nov 2026): walkers give way on the car's WHOLE route between the road edge and the spot
    /// (Core AccessCorridor route corridor: RouteLane / NextRouteStep / RouteCloses / AlongRoute; system BuildRoute). Unit tests,
    /// repo greps and a 2-D offline model (cars on polylines through a lot / a pedestrian street, walkers and pets on their own
    /// paths, the game's car B1 / G23 stop and walker clamp) comparing 1.6.6 (mouth corridor only) with 1.6.7-lot.
    /// </summary>
    internal static partial class Program
    {
        // ---------------------------------------------------------------- unit tests

        /// <summary>
        /// JR-T-058p (re-check of 36310be, F1 / F2; owner: a walker is held at most 20 s per building, never more, whatever the
        /// pattern): A -> B -> A beyond RejoinSeconds, 3 and 4 buildings in turn (4 parked slots), a sixth live building fails
        /// open, the hard belt (21.5 s) on a bookkeeping restart, and the reviewer's seeded fuzz (300 seeds x 120 s, 1-5 buildings).
        /// </summary>
        private static void AccessRouteRecheckTests(uint f0)
        {
            uint Fam(int b) => AccessCorridor.BuildingFamily(400 + b, 1);
            uint KeyOf(int b, int k) => k == 0 ? AccessCorridor.Key(400 + b, 1) : AccessCorridor.RouteKey(400 + b, 1);
            const float Dt = 16f / 60f;
            // A -> B -> A beyond RejoinSeconds: A 10 s, B 25 s (A's parked clock goes stale), A again: a new visit with its own 20 s
            {
                var w = new AccessCorridor.WalkerState(); uint fr = f0; float a1 = 0f, b = 0f, a2 = 0f; int startsA2 = 0;
                for (int i = 0; i < 10 * 60 / 16; i++, fr += 16) if (AccessCorridor.Step(ref w, i > 0, AccessCorridor.Verdict.Hold, KeyOf(0, 0), fr, true, out _, out _, Fam(0))) a1 += Dt;
                for (int i = 0; i < 25 * 60 / 16; i++, fr += 16) if (AccessCorridor.Step(ref w, true, AccessCorridor.Verdict.Hold, KeyOf(1, 0), fr, true, out _, out _, Fam(1))) b += Dt;
                for (int i = 0; i < 30 * 60 / 16; i++, fr += 16)
                {
                    if (AccessCorridor.Step(ref w, true, AccessCorridor.Verdict.Hold, KeyOf(0, 1), fr, true, out AccessClear.Event e, out _, Fam(0))) a2 += Dt;
                    if (e == AccessClear.Event.HoldStart) startsA2++;
                }
                Check(a1 >= 9.5f && Math.Abs(b - AccessClear.MaxWaitSeconds) <= 0.3f && startsA2 == 1 && Math.Abs(a2 - AccessClear.MaxWaitSeconds) <= 0.3f,
                    $"JR-T-058p (re-check F2): A -> B -> A after more than RejoinSeconds: A {a1:0.0} s, B {b:0.0} s, back at A a new visit of 20 s ({a2:0.0} s, {startsA2} start)");
            }
            // 3 and 4 buildings in turn, a judgement each (the reviewer's 57.7 s case): each building its own clock, one start each
            foreach (int n in new[] { 3, 4, 5 })
            {
                var w = new AccessCorridor.WalkerState(); uint fr = f0; var held = new float[n]; int starts = 0, i = 0; float lastHeld = 0f;
                for (; i < 120 * 60 / 16; i++, fr += 16)
                {
                    int bi = i % n;
                    if (AccessCorridor.Step(ref w, i > 0, AccessCorridor.Verdict.Hold, KeyOf(bi, (i / n) % 2), fr, true, out AccessClear.Event e, out _, Fam(bi))) { held[bi] += Dt; lastHeld = (fr - f0) / 60f; }
                    if (e == AccessClear.Event.HoldStart) starts++;
                }
                float mx = held.Max();
                Check(starts == n && mx <= AccessClear.MaxWaitSeconds + 0.3f && lastHeld <= AccessClear.MaxWaitSeconds + n * Dt,
                    $"JR-T-058p (re-check F1/F2): {n} buildings in turn for 120 s: one episode each ({starts} starts), every building's 20 s runs out (last held at {lastHeld:0.0} s; 36310be restarted on every return)");
            }
            // a sixth live building while the walker's 5 (running + 4 parked) are live: fails open there, the others keep their clocks
            {
                var w = new AccessCorridor.WalkerState(); uint fr = f0; float sixth = 0f; var held = new float[6];
                for (int i = 0; i < 40 * 60 / 16; i++, fr += 16)
                {
                    int bi = i % 6;
                    bool h = AccessCorridor.Step(ref w, i > 0, AccessCorridor.Verdict.Hold, KeyOf(bi, 0), fr, true, out _, out _, Fam(bi));
                    if (h) held[bi] += Dt;
                }
                Check(held.Max() <= AccessClear.MaxWaitSeconds + 0.3f, $"JR-T-058p: 6 buildings in turn (4 parked slots): never over 20 s at one building ({held.Max():0.0} s; per building {string.Join(" / ", held.Select(x => x.ToString("0.0")))})");
                var w6 = new AccessCorridor.WalkerState(); fr = f0;
                for (int bi = 0; bi < 5; bi++, fr += 16) AccessCorridor.Step(ref w6, bi > 0, AccessCorridor.Verdict.Hold, KeyOf(bi, 0), fr, true, out _, out _, Fam(bi));
                bool h6 = AccessCorridor.Step(ref w6, true, AccessCorridor.Verdict.Hold, KeyOf(5, 0), fr, true, out _, out _, Fam(5));
                sixth = h6 ? 1f : 0f;
                bool keep = true;
                for (int bi = 0; bi < 4; bi++) keep &= AccessCorridor.FindParked(w6, Fam(bi), fr) >= 0;
                Check(!h6 && keep && w6.Family == Fam(4), "JR-T-058p: a sixth live building fails open (not held there), the 5 live clocks are kept (no restart)");
            }
            // the hard belt: a bookkeeping restart every judgement (family 0, two keys in turn, held throughout): released at 21.5 s
            {
                var w = new AccessCorridor.WalkerState(); uint fr = f0; float run = 0f; bool maxEv = false;
                for (int i = 0; i < 60 * 60 / 16; i++, fr += 16)
                {
                    bool h = AccessCorridor.Step(ref w, i > 0, AccessCorridor.Verdict.Hold, AccessCorridor.Key(500 + i % 2, 1), fr, true, out AccessClear.Event e, out _, 0u);
                    if (e == AccessClear.Event.MaxWait) maxEv = true;
                    if (!h) break;
                    run += Dt;
                }
                Check(maxEv && run <= AccessCorridor.BeltSeconds + Dt && run >= AccessCorridor.BeltSeconds - 2f * Dt,
                    $"JR-T-058p (re-check F1): the belt: a continuous hold whose episode restarts every judgement is released at {run:0.0} s (<= {AccessCorridor.BeltSeconds:0.0} s)");
                // a waiter while the car stands for walkers stays uncapped (Technical ruling 23 Nov): the belt does not count it
                var wu = new AccessCorridor.WalkerState(); fr = f0; bool still = true;
                for (int i = 0; i < 40 * 60 / 16; i++, fr += 16) still &= AccessCorridor.Step(ref wu, i > 0, AccessCorridor.Verdict.Hold, AccessCorridor.Key(510, 1), fr, false, out _, out _, Fam(9));
                Check(still, "JR-T-058p: an uncapped waiter hold is not cut by the belt");
            }
            // the reviewer's fuzz (seeded): 300 seeds x 120 s, 1-5 buildings, random verdicts and keys (2 per building), judged
            // every 8 frames; a visit = the building judged Hold at least every 20 s; hold per visit <= 21.5 s
            {
                float worst = 0f; int over = 0, runs = 0; var worstBy = new float[6];
                for (int nb = 1; nb <= 5; nb++)
                    for (int seed = 0; seed < 300; seed++)
                    {
                        float m = FuzzMaxVisit(seed * 7919 + nb, nb, 120f, f0);
                        worstBy[nb] = Math.Max(worstBy[nb], m); worst = Math.Max(worst, m); runs++;
                        if (m > AccessCorridor.BeltSeconds) over++;
                    }
                RecheckFuzzMax = worst;
                Console.WriteLine($"  JR-T-058p fuzz: {runs} runs, max hold per visit {worst:0.00} s (1..5 buildings: {string.Join(" / ", worstBy.Skip(1).Select(x => x.ToString("0.0")))})");
                Check(over == 0 && worst <= AccessCorridor.BeltSeconds && worst >= 15f,
                    $"JR-T-058p (re-check F1/F2): seeded fuzz 300 seeds x 120 s, 1-5 buildings: max hold per visit {worst:0.0} s <= {AccessCorridor.BeltSeconds:0.0} s ({over} runs over; 36310be 57.7 s)");
                float worst8 = 0f;
                for (int seed = 0; seed < 100; seed++) worst8 = Math.Max(worst8, FuzzMaxVisit(seed * 104729 + 8, 8, 120f, f0));
                Check(worst8 <= AccessCorridor.BeltSeconds, $"JR-T-058p: fuzz with 8 buildings (more than the slots): max hold per visit {worst8:0.0} s <= {AccessCorridor.BeltSeconds:0.0} s (fails open)");
            }
        }

        /// <summary>JR-T-058p: the worst fuzz hold per visit (s), for the digest.</summary>
        internal static float RecheckFuzzMax;

        /// <summary>
        /// JR-T-058p: one fuzz run: every 8 frames a random verdict (Hold / HoldHere / Inside / Leaving / None) at a random building
        /// of nb and one of its 2 keys; the held time is charged to the building the walker is held for (Core WalkerState.Family);
        /// a visit of a building ends after 20 s without a Hold judgement there. Returns the longest hold in one visit (s).
        /// </summary>
        private static float FuzzMaxVisit(int seed, int nb, float seconds, uint f0)
        {
            var rng = new Random(seed);
            var w = new AccessCorridor.WalkerState();
            var visitHeld = new float[nb]; var lastJudged = new uint[nb]; var seen = new bool[nb];
            float worst = 0f; uint fr = f0; bool has = false;
            // a sticky building (runs of judgements) or a fresh pick each time, per run
            double stick = rng.NextDouble();
            // half the runs Hold only (the reviewer's worst case), half mixed verdicts
            bool holdOnly = rng.Next(2) == 0;
            int cur = rng.Next(nb);
            for (int i = 0; i < seconds * 60 / 8; i++, fr += 8)
            {
                if (rng.NextDouble() > stick) cur = rng.Next(nb);
                double r = holdOnly ? 0.0 : rng.NextDouble();
                var v = r < 0.55 ? AccessCorridor.Verdict.Hold : r < 0.7 ? AccessCorridor.Verdict.HoldHere : r < 0.8 ? AccessCorridor.Verdict.Inside : r < 0.88 ? AccessCorridor.Verdict.Leaving : AccessCorridor.Verdict.None;
                uint fam = AccessCorridor.BuildingFamily(600 + cur, 1);
                uint key = v == AccessCorridor.Verdict.None ? 0u : rng.Next(2) == 0 ? AccessCorridor.Key(600 + cur, 1) : AccessCorridor.RouteKey(600 + cur, 1);
                if (AccessCorridor.Holds(v))
                {
                    if (!seen[cur] || unchecked(fr - lastJudged[cur]) > AccessCorridor.RejoinSeconds * 60) visitHeld[cur] = 0f;
                    seen[cur] = true; lastJudged[cur] = fr;
                }
                bool h = AccessCorridor.Step(ref w, has, v, key, fr, true, out _, out _, v == AccessCorridor.Verdict.None ? 0u : fam);
                has = true;
                if (h)
                {
                    int bi = -1;
                    for (int b = 0; b < nb; b++) if (AccessCorridor.BuildingFamily(600 + b, 1) == w.Family) bi = b;
                    if (bi >= 0) { visitHeld[bi] += 8f / 60f; worst = Math.Max(worst, visitHeld[bi]); }
                }
            }
            return worst;
        }

        private static void AccessRouteCoreTests()
        {
            const float Eps = 1e-3f;
            // one hold episode per access (JR-T-058): its mouth and route corridor keys and the Inside judgements between them
            {
                uint fam = AccessCorridor.Key(5, 1), k1 = fam, k2 = AccessCorridor.RouteKey(5, 1), f0 = 50000, f = f0;
                bool held = true, released = false; int maxEv = 0;
                var w = new AccessCorridor.WalkerState();
                for (int i = 0; ; i++, f += 16)
                {
                    // hold 1 s at the mouth key, Inside 0.5 s, hold 1 s at the route key, ...
                    int ph = i % 10;
                    var v = ph < 4 ? AccessCorridor.Verdict.Hold : ph < 6 ? AccessCorridor.Verdict.Inside : AccessCorridor.Verdict.Hold;
                    bool h = AccessCorridor.Step(ref w, i > 0, v, ph < 6 ? k1 : k2, f, true, out AccessClear.Event ev, out _, fam);
                    if (ev == AccessClear.Event.MaxWait) maxEv++;
                    if (AccessCorridor.Holds(v) && !h) { released = true; break; }
                    if (f - f0 > 40 * 60) { held = false; break; }
                }
                Check(held && released && maxEv == 1 && f - f0 <= AccessClear.MaxWaitSeconds * 60 + 32,
                    $"one episode per access: switching between its mouth and route corridors keeps the 20 s max wait ({(f - f0) / 60f:0.0} s, events {maxEv})");
                Check(!AccessCorridor.Step(ref w, true, AccessCorridor.Verdict.Hold, k2, f + 16, true, out _, out _, fam), "one episode per access: released for the episode at either key");
                var w2 = new AccessCorridor.WalkerState(); uint g = f0; bool off = true;
                for (int i = 0; i < 40 * 60 / 16; i++, g += 16)
                {
                    int ph = i % 10;
                    var v = ph < 4 ? AccessCorridor.Verdict.Hold : ph < 6 ? AccessCorridor.Verdict.Inside : AccessCorridor.Verdict.Hold;
                    bool h = AccessCorridor.Step(ref w2, i > 0, v, ph < 6 ? k1 : k2, g, true, out _, out _, 0u);
                    if (AccessCorridor.Holds(v) && !h) off = false;
                }
                Check(off, "family 0 (1.6.6 / the model's baseline): each key switch starts a new episode (the drop-off finding)");
                // JR-T-058n (merge review F1): two buildings alternating: each keeps its own clock (parked / restored), no restart per switch
                var w3 = new AccessCorridor.WalkerState(); uint g3 = f0; float lastHeld3 = -1f; int starts3 = 0;
                for (int i = 0; i < 40 * 60 / 16; i++, g3 += 16)
                {
                    int ph = i % 10;
                    var v = ph < 4 ? AccessCorridor.Verdict.Hold : ph < 6 ? AccessCorridor.Verdict.Inside : AccessCorridor.Verdict.Hold;
                    bool h = AccessCorridor.Step(ref w3, i > 0, v, ph < 6 ? k1 : AccessCorridor.Key(6, 1), g3, true, out AccessClear.Event e3, out _, ph < 6 ? fam : AccessCorridor.Key(6, 1));
                    if (h) lastHeld3 = (g3 - f0) / 60f;
                    if (e3 == AccessClear.Event.HoldStart) starts3++;
                }
                Check(starts3 == 2 && lastHeld3 > 15f && lastHeld3 <= AccessClear.MaxWaitSeconds + 1.6f,
                    $"JR-T-058n (merge review F1): a walker held alternately by two buildings' corridors keeps one episode PER building (2 starts, not one per switch): last held at {lastHeld3:0.0} s (<= 20 s + the second's start)");
                // JR-T-058b: one building = one episode whenever (a car past the access keyed by the building, a new car later)
                var w4 = new AccessCorridor.WalkerState();
                AccessCorridor.Step(ref w4, false, AccessCorridor.Verdict.Hold, k1, f0, true, out _, out _, fam);
                AccessCorridor.Step(ref w4, true, AccessCorridor.Verdict.Hold, k2, f0 + (uint)(AccessCorridor.RejoinSeconds * 60) + 32, true, out AccessClear.Event e4, out _, fam);
                Check(e4 != AccessClear.Event.HoldStart && w4.Hold.Key == k2, "JR-T-058b: the same building family goes on with the episode also after RejoinSeconds (as the same key always did)");
                var w5 = new AccessCorridor.WalkerState();
                uint famB = AccessCorridor.BuildingFamily(7, 1);
                AccessCorridor.Step(ref w5, false, AccessCorridor.Verdict.Hold, k1, f0, true, out _, out _, fam);
                AccessCorridor.Step(ref w5, true, AccessCorridor.Verdict.Hold, AccessCorridor.RouteKey(7, 1), f0 + (uint)(AccessCorridor.RejoinSeconds * 60) + 32, true, out AccessClear.Event e5, out _, famB);
                Check(e5 == AccessClear.Event.HoldStart, "another building after RejoinSeconds without a judgement starts a new episode");
                // JR-T-058n (merge review F1, the reviewer's repro): held every frame 30 s at building A, no judgement for a gap, then
                // 30 s at building B: B holds 20 s whatever the gap (2c8163c: gap 5 s -> 0.0 s at B); same building: no restart
                foreach (float gap in new[] { 5f, 25f })
                {
                    var wr = new AccessCorridor.WalkerState(); uint fr = f0; float atA = 0f, atB = 0f, atA2 = 0f;
                    uint famA = AccessCorridor.BuildingFamily(301, 1), famBb = AccessCorridor.BuildingFamily(302, 1);
                    for (int i = 0; i < 30 * 60 / 16; i++, fr += 16)
                        if (AccessCorridor.Step(ref wr, i > 0, AccessCorridor.Verdict.Hold, AccessCorridor.Key(301, 1), fr, true, out _, out _, famA)) atA += 16f / 60f;
                    fr += (uint)(gap * 60);
                    var ws = wr; uint fs = fr;
                    for (int i = 0; i < 30 * 60 / 16; i++, fr += 16)
                        if (AccessCorridor.Step(ref wr, true, AccessCorridor.Verdict.Hold, AccessCorridor.RouteKey(302, 1), fr, true, out _, out _, famBb)) atB += 16f / 60f;
                    for (int i = 0; i < 30 * 60 / 16; i++, fs += 16)
                        if (AccessCorridor.Step(ref ws, true, AccessCorridor.Verdict.Hold, AccessCorridor.RouteKey(301, 1), fs, true, out _, out _, famA)) atA2 += 16f / 60f;
                    Check(Math.Abs(atA - AccessClear.MaxWaitSeconds) <= 0.3f && Math.Abs(atB - AccessClear.MaxWaitSeconds) <= 0.3f,
                        $"JR-T-058n (merge review F1): gap {gap:0} s: held at building A {atA:0.0} s, then at building B {atB:0.0} s (20 s each: the release is not carried to another building)");
                    Check(atA2 == 0f, $"JR-T-058n: gap {gap:0} s: the same building (another corridor key) after its max wait: no restart ({atA2:0.0} s)");
                }
                // a building's parked episode comes back within RejoinSeconds: A 10 s, B 5 s, A again: A's clock goes on (released ~20 s after its start)
                {
                    var wp = new AccessCorridor.WalkerState(); uint fp = f0; float atA = 0f, atB = 0f;
                    uint famA = AccessCorridor.BuildingFamily(311, 1), famBp = AccessCorridor.BuildingFamily(312, 1);
                    int i = 0;
                    for (; i < 10 * 60 / 16; i++, fp += 16) if (AccessCorridor.Step(ref wp, i > 0, AccessCorridor.Verdict.Hold, AccessCorridor.Key(311, 1), fp, true, out _, out _, famA)) atA += 16f / 60f;
                    for (int k = 0; k < 5 * 60 / 16; k++, fp += 16) if (AccessCorridor.Step(ref wp, true, AccessCorridor.Verdict.Hold, AccessCorridor.Key(312, 1), fp, true, out _, out _, famBp)) atB += 16f / 60f;
                    bool startAgain = false;
                    for (int k = 0; k < 20 * 60 / 16; k++, fp += 16)
                    {
                        if (AccessCorridor.Step(ref wp, true, AccessCorridor.Verdict.Hold, AccessCorridor.RouteKey(311, 1), fp, true, out AccessClear.Event ep, out _, famA)) atA += 16f / 60f;
                        if (ep == AccessClear.Event.HoldStart) startAgain = true;
                    }
                    Check(!startAgain && atA >= 14f && atA <= 15.5f && atB >= 4.5f,
                        $"JR-T-058n: back at building A within RejoinSeconds: its parked episode goes on (held there {atA:0.0} s in all = 20 s from its start less the 5 s at B, no new start; B {atB:0.0} s)");
                }
                AccessRouteRecheckTests(f0);
                Check(AccessCorridor.BuildingFamily(5, 1) != AccessCorridor.Key(5, 1) && AccessCorridor.BuildingFamily(5, 1) != AccessCorridor.RouteKey(5, 1) && AccessCorridor.BuildingFamily(5, 1) != 0,
                    "a building family never equals a corridor key");
                // the reviewer's case in Core: one building's route key shared by successive cars (fixed) vs a key per car (8401e35)
                {
                    uint kb = AccessCorridor.RouteKey(9000, 1), fb = AccessCorridor.BuildingFamily(9000, 1), gr = f0;
                    var wf = new AccessCorridor.WalkerState(); var wc = new AccessCorridor.WalkerState();
                    float heldF = 0f, heldC = 0f;
                    for (int i = 0; i < 60 * 60 / 16; i++, gr += 16)
                    {
                        // a new car every 4 s holds the walker (4 s of holds, the car passes: 0.5 s Inside)
                        int ph = i % 15, car = i / 15;
                        var v = ph < 13 ? AccessCorridor.Verdict.Hold : AccessCorridor.Verdict.Inside;
                        if (AccessCorridor.Step(ref wf, i > 0, v, kb, gr, true, out _, out _, fb)) heldF += 16f / 60f;
                        // 8401e35: the car is the key and its own family, which only continued on the same family: a new car = a new episode (family 0 here)
                        uint kc = AccessCorridor.RouteKey(10000 + car, 1);
                        if (AccessCorridor.Step(ref wc, i > 0, v, kc, gr, true, out _, out _, 0u)) heldC += 16f / 60f;
                    }
                    Check(heldF <= AccessClear.MaxWaitSeconds + 0.6f && heldC > 2f * AccessClear.MaxWaitSeconds,
                        $"JR-T-058b (review F1): successive cars past the access: building key holds a walker {heldF:0.0} s in all (<= 20 s); a key per car (8401e35) {heldC:0.0} s");
                }
            }
            // the route lanes: the access lane and the building's own lanes; public road lanes never
            Check(AccessCorridor.RouteLane(true, false) && AccessCorridor.RouteLane(false, true) && !AccessCorridor.RouteLane(false, false), "route lane = access lane or building-owned lane (lot aisle, bay, connection)");
            Check(AccessCorridor.RouteEnd(AccessCorridor.NavParkingSpace) && AccessCorridor.RouteEnd(AccessCorridor.NavConnection) && AccessCorridor.RouteEnd(AccessCorridor.NavArea)
                && AccessCorridor.RouteEnd(AccessCorridor.NavTransformTarget) && !AccessCorridor.RouteEnd(0x1u | 0x4u), "the route ends at the first ParkingSpace / Connection / Area / spawn (TransformTarget) element");
            // the builder's steps: road before = lead; route = sample; road after = stop; after the spot = stop
            Check(AccessCorridor.NextRouteStep(false, false, false) == AccessCorridor.RouteAction.Lead, "a road lane before the route counts to the lead");
            Check(AccessCorridor.NextRouteStep(true, false, false) == AccessCorridor.RouteAction.Sample && AccessCorridor.NextRouteStep(true, true, false) == AccessCorridor.RouteAction.Sample, "route lanes are sampled");
            Check(AccessCorridor.NextRouteStep(false, true, false) == AccessCorridor.RouteAction.Stop, "a road lane after the route (the car left onto the road) ends it");
            Check(AccessCorridor.NextRouteStep(true, true, true) == AccessCorridor.RouteAction.Stop, "nothing after the spot element");
            // zones
            Check(AccessCorridor.ZoneOf(false, false) == AccessCorridor.Zone.Mouth && AccessCorridor.ZoneOf(true, false) == AccessCorridor.Zone.Lot
                && AccessCorridor.ZoneOf(true, true) == AccessCorridor.Zone.PedStreet && AccessCorridor.ZoneOf(false, true) == AccessCorridor.Zone.PedStreet, "zones: mouth / lot / ped-street (a pedestrian-street access wins)");
            // main 26 Nov: the pedestrian street's own length is never sampled; road mouths unchanged
            Check(AccessCorridor.MouthSamples(false, false) && AccessCorridor.MouthSamples(false, true) && AccessCorridor.MouthSamples(true, true) && !AccessCorridor.MouthSamples(true, false),
                "a mouth corridor on a pedestrian street samples only route lanes (the street length stays walker space); on a road as 1.6.6");
            // JR-T-058b (review F3): a pedestrian street by the game's marker (its through car lanes are all PublicOnly, not a
            // public-transport road), never by walking-lane width
            Check(AccessCorridor.PedStreetRoad(2, 2, false) && AccessCorridor.PedStreetLane(true, 0), "pedestrian street: every through car lane PublicOnly (private traffic only to reach a building), its walking lane is the street surface");
            Check(!AccessCorridor.PedStreetRoad(2, 0, false) && !AccessCorridor.PedStreetLane(AccessCorridor.PedStreetRoad(2, 0, false), 0),
                "a normal road with WIDE pavements (an 8 m sidewalk lane prefab: RoadBuilder, plaza) is not a pedestrian street: its car lanes are not PublicOnly");
            Check(!AccessCorridor.PedStreetRoad(4, 2, false), "a road with bus lanes beside normal lanes is not a pedestrian street");
            Check(!AccessCorridor.PedStreetRoad(2, 2, true), "a public-transport (bus-only) road is not a pedestrian street");
            Check(!AccessCorridor.PedStreetRoad(0, 0, false), "no through car lane (a footpath, a building): not a pedestrian street");
            Check(AccessCorridor.PedStreetCounts(AccessCorridor.CarLanePublicOnly) && !AccessCorridor.PedStreetCounts(AccessCorridor.CarLaneSideConnection),
                "building access lanes (SideConnection) are not counted (they join every road)");
            Check(!AccessCorridor.PedStreetLane(true, ZebraSections.PedestrianCrosswalk) && !AccessCorridor.PedStreetLane(true, AccessCorridor.PedestrianSideConnection),
                "a crossing or side-connection lane on a pedestrian street is not its surface");
            Check(AccessCorridor.CarLanePublicOnly == 0x8000u && AccessCorridor.CarLaneSideConnection == 0x8u, "mirrors Game.Net.CarLaneFlags.PublicOnly / SideConnection (decompile 13 Nov 2026)");
            // along the route
            var line = TPts.Of(CLine(0f, 0f, 0f, 20f));
            AccessCorridor.Finish(ref line, 1f);
            Check(Math.Abs(AccessCorridor.AlongRoute(ref line, 0.5f, 7.3f) - 7.3f) < 0.05f && Math.Abs(AccessCorridor.RouteLength(ref line) - 20f) < Eps, "along the route: projection metres; route length");
            var bend = TPts.Of(CLine(0f, 0f, 0f, 10f).Concat(CLine(0f, 10f, 10f, 10f).Skip(1)));
            AccessCorridor.Finish(ref bend, 1f);
            Check(Math.Abs(AccessCorridor.AlongRoute(ref bend, 5f, 10.4f) - 15f) < 0.1f, "along a bent route: the aisle point after the turn is 15 m along");
            // closing along the route: a car standing 3 m before the walker's point = waiting; 10 m = not (WaitReach 4)
            Check(AccessCorridor.RouteCloses(-4.5f, 7.5f, 0f, 0f, AccessCorridor.ClearSeconds, false, 4.5f, out bool w1, out float g1) && w1 && Math.Abs(g1 - 3f) < Eps, "standing 3 m before the crossing point: closed (waiting)");
            Check(!AccessCorridor.RouteCloses(-4.5f, 14.5f, 0f, 0f, AccessCorridor.ClearSeconds, false, 4.5f, out _, out _), "standing 10 m before it: open");
            // a car coming at 5 m/s reaches 12 m in 2.4 s < 2.5 s + 1 s: closed; 30 m: open
            float br = 5f * 5f / 10f;
            Check(AccessCorridor.RouteCloses(0f, 12f, 5f, br, AccessCorridor.ClearSeconds, false, 4.5f, out _, out _) && !AccessCorridor.RouteCloses(0f, 30f, 5f, br, AccessCorridor.ClearSeconds, false, 4.5f, out _, out _),
                "coming: G11 reach along the route (12 m at 5 m/s closed, 30 m open)");
            // beside the standing car (behind its front): closed only when it stands for walkers
            Check(!AccessCorridor.RouteCloses(-4.5f, 2f, 0f, 0f, AccessCorridor.ClearSeconds, false, 4.5f, out _, out _) && AccessCorridor.RouteCloses(-4.5f, 2f, 0f, 0f, AccessCorridor.ClearSeconds, true, 4.5f, out _, out _),
                "beside a standing car: closed only when its own blocker is a walker (JR-T-053 rule)");
            Check(Math.Abs(AccessCorridor.RearLead(-2.2f, 2.3f) + 4.5f) < Eps && AccessCorridor.PastRouteAhead(-4.5f, 35f) && !AccessCorridor.PastRouteAhead(-4.5f, 34f), "rear lead = -length; RouteAhead m past the front");
            // counters: split mouth / lot / ped-street, route cost
            var d = new long[AccessClearCounts.Count];
            d[AccessClearCounts.CorridorHolds] = 9; d[AccessClearCounts.CorridorHoldsLot] = 4; d[AccessClearCounts.CorridorHoldsPedStreet] = 2;
            d[AccessClearCounts.CorridorEntered] = 3; d[AccessClearCounts.CorridorEnteredLot] = 1; d[AccessClearCounts.CorridorEnteredPedStreet] = 1;
            d[AccessClearCounts.RouteBuilt] = 50; d[AccessClearCounts.RoutePoints] = 900; d[AccessClearCounts.RouteCars] = 70; d[AccessClearCounts.RouteCapHits] = 1;
            string tx = AccessClearCounts.Format(d, true);
            Check(tx.Contains("holds 9 (") && tx.Contains("mouth 3, lot 4, ped-street 2") && tx.Contains("entered occupied 3 (mouth 1, lot 1, ped-street 1, pavement route 0)") && tx.Contains("route built 50 (points 900, cars 70, cap hits 1)"),
                "B2 line: corridor holds and entered occupied split mouth / lot / ped-street; route cost: " + tx);
            var c1 = new long[AccessClearCounts.Count]; c1[AccessClearCounts.RouteBuilt] = 5;
            Check(!AccessClearCounts.Any(c1), "route cost counters alone make no log line");
        }

        private static void AccessRouteRepoTests()
        {
            string root = RepoRoot();
            string sys = T59Flat(File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs")));
            string core = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "AccessCorridor.cs"));
            Check(sys.Contains("AccessCorridor.Capped(final, cj.ForWalkers), out AccessClear.Event ev, out bool entered, cj.Family);") && sys.Contains("j.Family = cor.Family != 0 ? cor.Family : j.Key;")
                && sys.Contains("if (bldM != Entity.Null) cor.Family = AccessCorridor.BuildingFamily(bldM.Index, bldM.Version);"),
                "one hold episode per building across its mouth and route corridors (family = the building)");
            Check(sys.Contains("if (bldM == Entity.Null) bldM = s.Building;") && sys.Contains("s.Building = AccessBuilding(access);") && sys.Contains("if (building == Entity.Null && accessLane != Entity.Null) building = AccessBuilding(accessLane);")
                && sys.Contains("PathNode far = !al.m_StartNode.OwnerEquals(roadNode) ? al.m_StartNode : al.m_EndNode;")
                && sys.Contains("if (far.OwnerEquals(new PathNode(edges[k].m_Edge, (ushort)0))) return OwnerBuilding(edges[k].m_Edge);"),
                "JR-T-058n (merge review F1): mouth and route corridors take the access lane's own building (its building-end PathNode owner: the building sub-net edge at a node connected to the road edge) when no building lane is read");
            Check(!core.Contains("|| unchecked(frame - w.Hold.Last) <= RejoinSeconds") && core.Contains("family != 0 && w.Family == family && w.Hold.Key != 0 && w.Hold.Key != key && w.Hold.Episode != 0;"),
                "JR-T-058n (merge review F1): another family (building) never continues an episode (no time window across buildings)");
            int iK = sys.IndexOf("// JR-T-058b (review F1): keyed by the route's BUILDING");
            string kb = iK > 0 ? sys.Substring(iK, Math.Min(1200, sys.Length - iK)) : "";
            Check(kb.Contains("cor.Key = AccessCorridor.RouteKey(building.Index, building.Version);") && kb.Contains("cor.Family = AccessCorridor.BuildingFamily(building.Index, building.Version);")
                && kb.Contains("cor.Key = AccessCorridor.RouteKey(accessLane.Index, accessLane.Version);") && kb.Contains("if (body.Pts.Count < 2 || cor.Key == 0) { body.Pts.P.Clear(); body.Pts.Ys.Clear(); return; }")
                && !sys.Contains("RouteKey(car.Index"), "JR-T-058b (review F1): route corridors keyed by the building, else the access lane, never the car");
            int iB = sys.IndexOf("void BuildRoute(Entity car, ref Corridor cor, ref CorridorBody body)");
            string b = iB > 0 ? sys.Substring(iB, Math.Min(6000, sys.Length - iB)) : "";
            Check(b.Contains("AccessCorridor.NextRouteStep(IsRouteLane(nl.m_Lane, ref ped, ref accessLane, ref building), started, ended)") && b.Contains("AccessCorridor.RouteEnd((uint)nl.m_Flags)")
                && b.Contains("BayPose(nl.m_Lane, nl.m_CurvePosition.y, g, ref body.Pts, ref sampled)") && b.Contains("lead = AccessCorridor.RearLead(back, front);"),
                "route corridor: the car's own navigation lanes from its rear (or the route start) to the first spot element, the bay pose swept");
            Check(sys.Contains("VehicleUtils.CalculateParkingSpaceTarget(pl, pld, g, c, owner, curvePos, out float3 pos, out float3 f, out _);"), "bay pose = the game's own parking target (off the lane curve)");
            Check(b.Contains("AccessCorridor.Finish(ref body.Pts, carHalf);") && b.Contains("Add(AccessClearCounts.RouteBuilt, 1);") && b.Contains("Add(AccessClearCounts.RoutePoints, body.Pts.Count);"),
                "route corridor keeps JR-T-053's width model; built / points counted");
            Check(sys.Contains("if (cor.Route != 0 && !RouteClosed(ref cor, ref body, ref r, enters, insideNow, e, f, entryD, wayD))")
                && sys.Contains("AccessCorridor.RouteCloses(cor.Lead, along, cor.Speed, cor.Braking, AccessCorridor.ClearSeconds, cor.ForWalkers != 0, cor.Length, out _, out _)"),
                "route corridors close per walker: their crossing point along the car's route (coming / waiting / standing for walkers)");
            Check(sys.Contains("byte kind = CorridorPlan.Classify(((p.Mouth >> k) & 1ul) != 0, ref routeBuilds);") && sys.Contains("cor = default; cor.Route = 1; Add(AccessClearCounts.RouteCapHits, 1); }")
                && sys.Contains("Add(AccessClearCounts.RouteCapHits, 1); }") && sys.Contains("m_Cap = AccessCorridor.MaxRouteCars"),
                "bounded: route builds per frame and cars per search capped, cap hits counted");
            Check(sys.Contains("AccessCorridor.MouthSamples(ped, IsRouteLane(cl.m_Lane, ref pr0, ref accM, ref bldM))") && sys.Contains("AccessCorridor.MouthSamples(ped, IsRouteLane(nav[k].m_Lane, ref prk, ref accM, ref bldM))"),
                "pedestrian street: the mouth corridor never samples the street's own length");
            Check(sys.Contains("AccessCorridor.PedStreetLane(PedStreetOwner(ow.m_Owner), pedFlags)") && sys.Contains("(nd.m_RequiredLayers & Layer.PublicTransportRoad) != 0")
                && !core.Contains("PedStreetLaneWidth"), "JR-T-058b (review F3): pedestrian street by the game's marker (PublicOnly through car lanes, not a PT road), never by lane width");
            Check(sys.Contains("near = pedStreet;") && sys.Contains("if (building && OwnsCarLanes(o)) return true;"),
                "walkers on a pedestrian street's surface and on paths of a building with car lanes search for route cars (L1 pre-gate extended)");
            Check(sys.Contains("if (cj.Zone == (byte)AccessCorridor.Zone.Lot) Add(AccessClearCounts.CorridorHoldsLot, 1);") && sys.Contains("Add(AccessClearCounts.CorridorEnteredPedStreet, 1);"),
                "counters split by zone");
            // JR-T-051 literal (main 26 Nov): the waiter move is untouched (only waiters whose spot is on an access are moved)
            Check(sys.Contains("bool FinalSpot(Entity person, Entity lane, out bool stopWaiter, out float stopAt)") && !b.Contains("FinalSpot("), "route corridors never move waiters (JR-T-051 unchanged)");
            Check(!core.Contains("using Unity") && !core.Contains("unsafe"), "Core route: pure C#");
            Check(sys.Contains("public FixedList128Bytes<Entity> Lanes;") && sys.Contains("public FixedList128Bytes<Entity> Accs;"), "fixed-size lists (Burst-safe, no allocation)");
            Check(sys.Contains("public FixedList512Bytes<Entity> Cars;") && sys.Contains("FixedList512Bytes<Entity> accs") && sys.Contains("CopyNear(in nr.Na, ref accs);")
                && sys.Contains("if (na.Cars.Length >= na.Cars.Capacity) { full = true; continue; }"),
                "JR-T-058b (review F4): access lanes (15) and route cars (63 > MaxRouteCars) in separate lists; a full list still counts a cap hit");
        }

        // ---------------------------------------------------------------- 2-D model

        /// <summary>A polyline with per-point lane kinds (0 road / public street, 1 access lane, 2 lot / building lane; walkers: 0 road pavement, 1 near lane: building path, ped-street surface).</summary>
        internal sealed class RPath
        {
            public readonly List<float> X = new List<float>(), Z = new List<float>();
            public readonly List<byte> K = new List<byte>();
            public float[] S;
            public float Len;

            public static RPath Of(IList<(float x, float z)> corners, float radius, Func<float, float, byte> kind, float step = 0.5f)
            {
                var p = new RPath();
                var pts = new List<(float, float)> { corners[0] };
                for (int i = 1; i < corners.Count - 1; i++)
                {
                    var (ax, az) = corners[i - 1]; var (bx, bz) = corners[i]; var (cx, cz) = corners[i + 1];
                    float l1 = Dist(ax, az, bx, bz), l2 = Dist(bx, bz, cx, cz);
                    float ux = (ax - bx) / l1, uz = (az - bz) / l1, vx = (cx - bx) / l2, vz = (cz - bz) / l2;
                    float cos = Math.Clamp(ux * vx + uz * vz, -1f, 1f);
                    float half = (float)Math.Acos(cos) * 0.5f;
                    float t = half > 1e-3f ? radius / (float)Math.Tan(half) : 0f;
                    t = Math.Min(t, Math.Min(l1, l2) * 0.49f);
                    if (t < 0.05f) { pts.Add(corners[i]); continue; }
                    // quadratic Bezier fillet from b + u t to b + v t
                    (float, float) p0 = (bx + ux * t, bz + uz * t), p2 = (bx + vx * t, bz + vz * t);
                    for (int k = 0; k <= 12; k++)
                    {
                        float w = k / 12f, a = (1 - w) * (1 - w), m = 2 * w * (1 - w), c = w * w;
                        pts.Add((a * p0.Item1 + m * bx + c * p2.Item1, a * p0.Item2 + m * bz + c * p2.Item2));
                    }
                }
                pts.Add(corners[corners.Count - 1]);
                for (int i = 0; i < pts.Count; i++)
                {
                    var (x0, z0) = i == 0 ? pts[0] : pts[i - 1];
                    var (x1, z1) = pts[i];
                    float l = Dist(x0, z0, x1, z1);
                    int n = i == 0 ? 0 : Math.Max(1, (int)Math.Ceiling(l / step));
                    for (int k = i == 0 ? 0 : 1; k <= n; k++)
                    {
                        float w = n == 0 ? 0f : (float)k / n;
                        float x = x0 + (x1 - x0) * w, z = z0 + (z1 - z0) * w;
                        if (p.X.Count > 0 && Dist(p.X[p.X.Count - 1], p.Z[p.Z.Count - 1], x, z) < 0.05f) continue;
                        p.X.Add(x); p.Z.Add(z); p.K.Add(kind(x, z));
                    }
                }
                p.S = new float[p.X.Count];
                for (int i = 1; i < p.X.Count; i++) p.S[i] = p.S[i - 1] + Dist(p.X[i - 1], p.Z[i - 1], p.X[i], p.Z[i]);
                p.Len = p.S[p.S.Length - 1];
                return p;
            }

            public int Index(float s)
            {
                int i = Array.BinarySearch(S, s);
                if (i < 0) i = ~i - 1;
                return Math.Clamp(i, 0, S.Length - 2);
            }

            public (float x, float z) At(float s)
            {
                if (s <= 0f) { var (dx, dz) = Dir(0f); return (X[0] + dx * s, Z[0] + dz * s); }
                if (s >= Len) { var (dx, dz) = Dir(Len); return (X[X.Count - 1] + dx * (s - Len), Z[Z.Count - 1] + dz * (s - Len)); }
                int i = Index(s);
                float l = S[i + 1] - S[i], w = l > 1e-5f ? (s - S[i]) / l : 0f;
                return (X[i] + (X[i + 1] - X[i]) * w, Z[i] + (Z[i + 1] - Z[i]) * w);
            }

            public (float x, float z) Dir(float s)
            {
                int i = Index(Math.Clamp(s, 0f, Len));
                float l = S[i + 1] - S[i];
                return l > 1e-5f ? ((X[i + 1] - X[i]) / l, (Z[i + 1] - Z[i]) / l) : (1f, 0f);
            }

            public byte KindAt(float s) => K[Math.Clamp(Index(Math.Clamp(s, 0f, Len)) + 1, 0, K.Count - 1)];

            /// <summary>Nearest point of the path within [s0, s1] (extended straight past the ends): along s and lateral distance.</summary>
            public bool Project(float x, float z, float s0, float s1, out float along, out float lat)
            {
                along = 0f; lat = float.MaxValue;
                if (s1 < s0) return false;
                // the straight extension behind the start (a car's rear before the path start)
                if (s0 < 0f)
                {
                    var (dx, dz) = Dir(0f);
                    float t = (x - X[0]) * dx + (z - Z[0]) * dz;
                    if (t >= s0 && t <= Math.Min(0f, s1)) { along = t; lat = Math.Abs((x - X[0]) * dz - (z - Z[0]) * dx); }
                }
                float a = Math.Max(0f, s0), b = Math.Min(Len, s1);
                if (b > a)
                {
                    int i0 = Index(a), i1 = Index(b);
                    for (int i = i0; i <= i1; i++)
                    {
                        float ax = X[i], az = Z[i], dx = X[i + 1] - ax, dz = Z[i + 1] - az, l2 = dx * dx + dz * dz;
                        float t = l2 > 1e-8f ? ((x - ax) * dx + (z - az) * dz) / l2 : 0f;
                        float sa = S[i] + t * (S[i + 1] - S[i]);
                        if (sa < a) { t = (a - S[i]) / Math.Max(1e-5f, S[i + 1] - S[i]); sa = a; }
                        if (sa > b) { t = (b - S[i]) / Math.Max(1e-5f, S[i + 1] - S[i]); sa = b; }
                        t = Math.Clamp(t, 0f, 1f);
                        float px = ax + dx * t - x, pz = az + dz * t - z, d = (float)Math.Sqrt(px * px + pz * pz);
                        if (d < lat) { lat = d; along = sa; }
                    }
                }
                return lat < float.MaxValue;
            }
        }

        private static int TrailingZeros(uint v) { int n = 0; while (n < 32 && (v & (1u << n)) == 0) n++; return n; }
        private static int LeadingZeros(uint v) { int n = 0; while (n < 32 && (v & (0x80000000u >> n)) == 0) n++; return n; }

        private static float Dist(float ax, float az, float bx, float bz) => (float)Math.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz));

        private sealed class RCar
        {
            public int Id;
            public RPath Path;
            public float S, V, Len = 4.5f, Half = 0.95f, VRoad = 8f, VLot = 4f;
            public float DwellS = -1f, DwellLeft, GiveWayS = -1f, GiveWayLeft = -1f;
            public bool Dwelt, Done, Dwelling;
            public object Blocker;   // the walker the car stands for (its own blocker), or null
            public float StoodWalker;   // standing run for walkers (stuck measure)
            /// <summary>Bit mask of the scene accesses (access lanes) the car's path takes.</summary>
            public int Access;
            public Action<RCar> OnDwell;
            /// <summary>JR-T-061: the car's level (world y).</summary>
            public float Y;
            /// <summary>JR-T-065b: the car as a corridor build saw it (a reused corridor reads its build, never the live car).</summary>
            public RCar Snap() => (RCar)MemberwiseClone();

            public float Braking => V * V / 10f + V * (4f / 15f);
            public float Look => 1.0f + V * 0.8f + V * V / 8f;
            public (float x, float z) Front => Path.At(S);
            /// <summary>The route s range ahead: first route-lane s and the route's end (the drop-off spot before the dwell, else the road after the route).</summary>
            public bool Route(out float rStart, out float rEnd)
            {
                rStart = rEnd = 0f;
                int i = Path.Index(Math.Clamp(S - Len, 0f, Path.Len));
                // the run of route-lane points containing or following the rear
                int n = Path.K.Count;
                int a = -1;
                for (int k = i; k < n; k++) if (Path.K[k] != 0) { a = k; break; }
                if (a < 0) return false;
                int bI = a;
                while (bI + 1 < n && Path.K[bI + 1] != 0) bI++;
                rStart = Path.S[Math.Max(0, a - 1)];
                rEnd = Path.S[bI];
                if (DwellS >= 0f && !Dwelt && DwellS < rEnd && DwellS > rStart) rEnd = DwellS;
                if (Dwelt && S - Len < DwellS) rStart = Math.Min(rStart, DwellS - Len);
                return rEnd > S - Len;
            }
        }

        private sealed class RWalker
        {
            public RPath Path;
            public float S, Speed;
            public bool Pet, Done, HeldOnce;
            public int Lane;
            /// <summary>JR-T-065b: the walker's update slice (sliced runs: updated on frames with frame index % slices == Slot).</summary>
            public int Slot;
            public AccessCorridor.WalkerState St;
            public bool Has;
            public float Waited, ClampWait;
            /// <summary>JR-T-061: the walker's level (world y).</summary>
            public float Y;
            /// <summary>JR-T-058b: seconds this walker was held (corridor hold true), in all and in the current hold episode.</summary>
            public float Held, EpisodeHeld;
            /// <summary>JR-T-061: released by the max wait (the kept 20 s per building rule).</summary>
            public bool Released;
            /// <summary>JR-T-058n (merge review F1): seconds held per building (hold family), and the order the buildings held them.</summary>
            public Dictionary<uint, float> HeldBy = new Dictionary<uint, float>();
            public List<uint> HeldOrder = new List<uint>();
            /// <summary>JR-T-058n: the buildings whose corridor judged the walker Hold (whether or not the episode held them), in order.</summary>
            public List<uint> HoldJudgedOrder = new List<uint>();
            /// <summary>JR-T-058b: the 8401e35 episode rule's family (<see cref="Step8401"/>).</summary>
            public uint OldFamily;
            public Dictionary<int, bool> Out = new Dictionary<int, bool>();
        }

        /// <summary>One model corridor (TPts) with what closes it.</summary>
        private sealed class MCor
        {
            public TPts Pts;
            public RCar Car;
            public bool Route;
            /// <summary>The car's stop span counts only on its route lanes (route corridors; 1.6.7 mouth on a pedestrian street).</summary>
            public bool RouteLanesOnly;
            public float Lead;
            public uint Key, Family;
            public byte Zone;
            public float MinX, MaxX, MinZ, MaxZ;

            public void Box()
            {
                MinX = MinZ = float.MaxValue; MaxX = MaxZ = float.MinValue;
                for (int i = 0; i < Pts.Count; i++)
                {
                    float h = Pts.H(i);
                    MinX = Math.Min(MinX, Pts.X(i) - h); MaxX = Math.Max(MaxX, Pts.X(i) + h);
                    MinZ = Math.Min(MinZ, Pts.Z(i) - h); MaxZ = Math.Max(MaxZ, Pts.Z(i) + h);
                }
            }

            public MCor Clone() => (MCor)MemberwiseClone();
            public bool Near(float x, float z, float pad) => x >= MinX - pad && x <= MaxX + pad && z >= MinZ - pad && z <= MaxZ + pad;
        }

        internal sealed class RouteScene
        {
            public string Name;
            /// <summary>Car templates: path, every (s, exponential), length / half, dwell spot s on the path (drop-off; -1 none), give-way mean at the road (s, -1 none), access id.</summary>
            public List<(RPath Path, float Every, float Len, float Half, float DwellS, float DwellT, float GiveWayS, float GiveWayMean, int AccessMask, bool Pupils)> Cars = new();
            /// <summary>Walker templates: path builder (random), every (s), pet share, near lane (building path / ped-street surface).</summary>
            public List<(Func<Random, RPath> Path, float Every, float PetShare, bool Near)> Walkers = new();
            /// <summary>Access mouths: crossing point (x, z) for the 1.6.6 corridor, its id, pedestrian street.</summary>
            public List<(float X, float Z, bool PedStreet)> Accesses = new();
            /// <summary>JR-T-058n: the building of each access (index as <see cref="Accesses"/>); null = every access is <see cref="ModelBuilding"/>'s.</summary>
            public int[] AccessBuilding;
            public int BuildingOf(int ai) => AccessBuilding != null && ai >= 0 && ai < AccessBuilding.Length ? AccessBuilding[ai] : ModelBuilding;
            /// <summary>A car's building: the building of the first access its path takes.</summary>
            public int BuildingOfCar(int accessMask)
            {
                for (int ai = 0; ai < 32; ai++) if ((accessMask & (1 << ai)) != 0) return BuildingOf(ai);
                return ModelBuilding;
            }
            public Func<float, float, AccessCorridor.Zone> ZoneAt;
            public float B1Extra;
            /// <summary>JR-T-061: per car / walker template (index as <see cref="Cars"/> / <see cref="Walkers"/>; missing = 0): its level (world y, m).</summary>
            public List<float> CarY = new(), WalkerY = new();
            /// <summary>JR-T-061: per car template (missing = the model default): road / lot speed (m/s).</summary>
            public List<(float Road, float Lot)> CarSpeeds = new();
            /// <summary>JR-T-061 (1.6.10 finder): road metres before an access that lie on the road lane it branches off (the same edge); farther back = the previous edge / node, unread by 1.6.10.</summary>
            public float EdgeBack = 1000f;
        }

        internal sealed class RouteResult
        {
            public int[] Entered = new int[3], Holds = new int[3];
            public int Cars, CarHeldSteps, Stuck, MaxWaits, Walkers, Pets, Trapped, InBody, HeldOffRoute, Runs;
            public float WalkerWaitMax, EndStandMax;
            /// <summary>JR-T-058b (review F1): the longest time one walker was held in all (HoldMax) and in one hold episode; walkers held longer than <see cref="HoldBound"/> in all.</summary>
            public float HoldMax, EpisodeHoldMax;
            public int HeldOverBound;
            /// <summary>
            /// JR-T-058n (merge review F1): the longest time one walker was held at ONE building; HeldAtBAfterA = walkers held at
            /// least <see cref="FirstHeldBefore"/> s at the first building whose way a second building's corridor then closed (judged
            /// Hold); HeldAgainAtB = those of them held at least <see cref="SecondHeldAfter"/> s at that second building.
            /// </summary>
            public float BuildingHoldMax;
            public int HeldAgainAtB, HeldAtBAfterA;
            public double Steps, Built, RouteBuilt, RoutePts, Judged, Searches;
            /// <summary>JR-T-059 (ModeSerialLazy / ModePhased only): keys built (mouth / route / route capped), as the system counts them.</summary>
            public double KeysBuilt, MouthBuilds, RouteBuilds, RouteCapped;
            /// <summary>JR-T-065a (ModePhased / ModePhasedFiltered): walkers planned, their keys (after the reach prefilter), mouth keys the
            /// prefilter dropped, and the Stopwatch ticks of the collect / build / judge phases (the model's cost per update).</summary>
            public double PlannedWalkers, PlannedKeys, Dropped;
            public long PhaseTicks;
            /// <summary>JR-T-061: walker-updates let on in a closing car's stop span (the system's CorridorStopSpanFree), walkers done,
            /// mouth corridor builds, cars the finder checked, height-only skips (the 1.7.0 model's corridors on another level).</summary>
            public double StopSpanFree, WalkersDone, MouthCalls, CarsChecked, MouthClosed;
            /// <summary>JR-T-061: occupied entries by walkers the max wait / hard cap had released (the kept 20 s rule, not the finder).</summary>
            public int EnteredReleased;
            /// <summary>JR-T-065b: mouth keys served from the previous update's build (not in KeysBuilt / Built), of them closed.</summary>
            public double ReuseHits, ReusedClosed;
            /// <summary>JR-T-078 step 2 (ModePhasedGated): mouth keys the live-access gate answered open without a car search.</summary>
            public double GateSkipped;

            public void Add(RouteResult o)
            {
                GateSkipped += o.GateSkipped;
                StopSpanFree += o.StopSpanFree; EnteredReleased += o.EnteredReleased; WalkersDone += o.WalkersDone; MouthCalls += o.MouthCalls; CarsChecked += o.CarsChecked; MouthClosed += o.MouthClosed;
                for (int i = 0; i < 3; i++) { Entered[i] += o.Entered[i]; Holds[i] += o.Holds[i]; }
                Cars += o.Cars; CarHeldSteps += o.CarHeldSteps; Stuck += o.Stuck; MaxWaits += o.MaxWaits; Walkers += o.Walkers; Pets += o.Pets; Trapped += o.Trapped; InBody += o.InBody;
                HeldOffRoute += o.HeldOffRoute; Runs += o.Runs;
                WalkerWaitMax = Math.Max(WalkerWaitMax, o.WalkerWaitMax); EndStandMax = Math.Max(EndStandMax, o.EndStandMax);
                HoldMax = Math.Max(HoldMax, o.HoldMax); EpisodeHoldMax = Math.Max(EpisodeHoldMax, o.EpisodeHoldMax); HeldOverBound += o.HeldOverBound;
                BuildingHoldMax = Math.Max(BuildingHoldMax, o.BuildingHoldMax); HeldAgainAtB += o.HeldAgainAtB; HeldAtBAfterA += o.HeldAtBAfterA;
                Steps += o.Steps; Built += o.Built; RouteBuilt += o.RouteBuilt; RoutePts += o.RoutePts; Judged += o.Judged; Searches += o.Searches;
                KeysBuilt += o.KeysBuilt; MouthBuilds += o.MouthBuilds; RouteBuilds += o.RouteBuilds; RouteCapped += o.RouteCapped;
                PlannedWalkers += o.PlannedWalkers; PlannedKeys += o.PlannedKeys; Dropped += o.Dropped; PhaseTicks += o.PhaseTicks;
                ReuseHits += o.ReuseHits; ReusedClosed += o.ReusedClosed;
            }

            public int EnteredAll => Entered[0] + Entered[1] + Entered[2];
        }

        private const float RDt = 16f / 60f;

        /// <summary>JR-T-059: RouteRun corridor modes: eager (the 2-D model, every corridor built up front), serial lazy (1.6.8: built
        /// the first time a walker needs it, in walker order) and phased (1.6.9: collect, parallel build, parallel judge, serial apply).</summary>
        internal const int ModeEager = 0, ModeSerialLazy = 1, ModePhased = 2;
        /// <summary>JR-T-065a: ModePhased with the system's reach prefilter (Core CorridorReach) on each walker's mouth keys.</summary>
        internal const int ModePhasedFiltered = 3;
        /// <summary>JR-T-078 step 2: ModePhasedFiltered with the live-access gate (Core CorridorPlan.GateOpen): a mouth key no live car
        /// takes (no car with the access bit, the model's "the access is on its lanes") is answered open without MouthCor's car search.</summary>
        internal const int ModePhasedGated = 4;
        /// <summary>JR-T-059: route keys = this + the car id (mouth keys = the access index).</summary>
        private const long RouteKeyBase = 1000000;
        /// <summary>JR-T-059: a walker needs a mouth when it stands within this box of the access point (a superset of the judge's box
        /// test: corridor points within Reach of the access, widened by at most a few metres, + LookAhead + 0.5).</summary>
        private const float MouthNeedReach = AccessCorridor.Reach + AccessCorridor.LookAhead + 0.5f + 8f;

        /// <summary>JR-T-059: one walker's judgement (RouteRun's JudgeWalker).</summary>
        private sealed class RJudge
        {
            public AccessCorridor.Verdict Best;
            public float Limit;
            public uint Key, Fam;
            public byte Zone;
            public bool Any, RouteSeen;
            /// <summary>JR-T-061: corridors this walker was let on in the car's stop span (inWayNow + Inside).</summary>
            public int StopFree;
        }

        /// <summary>
        /// JR-T-058b (review F1): the hold-time bound per walker: one hold episode per walker and building holds at most
        /// <see cref="AccessClear.MaxWaitSeconds"/> from its first give-way (Core AccessClear.Expired), plus the hysteresis update
        /// after the last hold (0.27 s); the bound adds one commit window (<see cref="AccessClear.CommitSeconds"/>, 1.5 s).
        /// </summary>
        internal const float HoldBound = AccessClear.MaxWaitSeconds + AccessClear.CommitSeconds;

        /// <summary>Model versions: 1.6.6 (f98ac11, mouth corridor only), 8401e35 (JR-T-058 as reviewed), 1.6.7-lot with the JR-T-058b fixes.</summary>
        internal const int V166 = 0, V8401 = 1, VFixed = 2;
        /// <summary>JR-T-058n: 2c8163c's episode rule (another family continued the episode within 20 s: the release carried to the next building), emulated (<see cref="Step2c8"/>).</summary>
        internal const int V2c8 = 3;
        /// <summary>
        /// JR-T-061: the mouth corridor's car finder. Ideal = the 2-D model as before (every car taking the access within 40 m of
        /// path, the model's own braking); F1610 = JR 1.6.10's FindCorridorCar (the access lane, the road lane it branches off
        /// within <see cref="RouteScene.EdgeBack"/>, a 10 m box around the crossing; GetBrakingDistance(b 15, 4/15); 2-D);
        /// F170 = JR 1.7.0 (every car taking the access within PavementRoute.Reach along its route, lead v^2/2b + v tau + v (clear
        /// + margin), b 15, tau 0.767; corridor and walker route with heights, Core PavementRoute.HeightBand).
        /// </summary>
        internal const int FinderIdeal = 0, F1610 = 1, F170 = 2;
        /// <summary>The model's CarData.m_Braking for its cars (JR_braking_research 2.1: ordinary cars 15 m/s^2).</summary>
        internal const float ModelCarBraking = 15f;
        /// <summary>JR-T-058n: the two-building measure's thresholds (s).</summary>
        internal const float FirstHeldBefore = 19f, SecondHeldAfter = 15f;

        /// <summary>The model's one building (every scene is one building's accesses and lot): its entity id for the keys.</summary>
        private const int ModelBuilding = 9000;

        /// <summary>8401e35's RejoinSeconds (5 s), frozen for the emulation.</summary>
        internal const float Rejoin8401 = 5f;
        /// <summary>
        /// JR-T-058b: 8401e35's episode rule, emulated on the fixed Core (which continues an episode across keys of one family
        /// whenever, and across families within RejoinSeconds): another key went on with the episode only at the SAME family and
        /// within 5 s (<see cref="Rejoin8401"/>); every other key change started a new episode.
        /// </summary>
        private static bool Step8401(ref AccessCorridor.WalkerState st, ref uint oldFamily, bool has, AccessCorridor.Verdict v, uint key, uint frame, uint fam, out AccessClear.Event ev)
        {
            if (!AccessCorridor.Holds(v)) return AccessCorridor.Step(ref st, has, v, key, frame, true, out ev, out _, 0u);
            bool cont = fam != 0 && oldFamily == fam && st.Hold.Key != 0 && st.Hold.Key != key && st.Hold.Episode != 0
                && unchecked(frame - st.Hold.Last) <= Rejoin8401 * AccessClear.FramesPerSecond;
            st.Family = cont ? fam : 0u;
            bool h = AccessCorridor.Step(ref st, has, v, key, frame, true, out ev, out _, cont ? fam : 0u);
            oldFamily = fam;
            return h;
        }

        /// <summary>
        /// JR-T-058n (merge review F1): 2c8163c's episode rule, emulated on the fixed Core: a hold at ANOTHER family within 20 s of
        /// the last judgement continued the running episode (start, max wait, release), so it is passed the running family.
        /// JR-T-058p: so is a hold at the SAME key under another family, whenever (2c8163c's AccessClear.Step went on at the same
        /// key; the fixed Core starts that building's own episode there).
        /// </summary>
        private static bool Step2c8(ref AccessCorridor.WalkerState st, bool has, AccessCorridor.Verdict v, uint key, uint frame, uint fam, out AccessClear.Event ev)
        {
            if (AccessCorridor.Holds(v) && fam != 0 && st.Family != 0 && st.Family != fam && st.Hold.Key != 0 && st.Hold.Episode != 0
                && (st.Hold.Key == key || unchecked(frame - st.Hold.Last) <= 20f * AccessClear.FramesPerSecond))
                fam = st.Family;
            return AccessCorridor.Step(ref st, has, v, key, frame, true, out ev, out _, fam);
        }

        /// <summary>
        /// One 2-D run. lot = false: 1.6.6 (f98ac11: the mouth corridor only, Reach / Tail about the access crossing, a pedestrian
        /// street's length sampled); true: 1.6.7-lot (mouth corridor without the pedestrian-street length + route corridors per car).
        /// "Entered occupied" is measured the same way under both: a walker stepping into a car's route corridor (rear .. spot /
        /// road) while that car closes it for them (Core RouteCloses), split by the scene's zone at their position.
        /// </summary>
        /// <remarks>
        /// JR-T-065b: slices = 1 (default) updates every walker each 16 frames, cars stepping 16 frames (all earlier rows); slices = 16
        /// is the system's update slicing: one model step per frame (cars step 1/60 s), the walkers of slice frame % 16 judged and
        /// moved by their 16-frame step. reuseFrames (phased modes): a mouth key built at frame F is served from that build at F+1
        /// (age 1 .. reuseFrames - 1; AccessCorridor.ReuseFrames) unless netChange(frame) (the system's static-cache drop) or its car
        /// is gone; the reused corridor reads the car as built (RCar.Snap). reuseFrames = 1 never reuses (the 1.8.0 path).
        /// </remarks>
        internal static RouteResult RouteRun(RouteScene sc, int seed, int ver, float seconds = 600f, int mode = ModeEager, int routeCap = AccessCorridor.MaxRouteBuildsPerFrame, List<string> trace = null, int finder = FinderIdeal,
            int slices = 1, int reuseFrames = 1, Func<uint, bool> netChange = null, Action<string> reuseDecided = null, int slotShift = 0)
        {
            // JR-T-061: two levels meet only within the height band (the truth for every version: a car on another deck is no conflict)
            bool Level(float a, float b) => PavementRoute.SameLevel(a, b);
            bool lot = ver != V166;
            var rng = new Random(seed);
            var res = new RouteResult { Runs = 1 };
            var cars = new List<RCar>();
            var walkers = new List<RWalker>();
            int nextId = 1;
            var nextCar = sc.Cars.Select(c => c.Every * (float)rng.NextDouble()).ToArray();
            var nextWalk = sc.Walkers.Select(w => w.Every * (float)rng.NextDouble()).ToArray();
            uint frame = 100000;
            float Exp(float mean) => -mean * (float)Math.Log(1.0 - rng.NextDouble() * 0.999);
            const float WalkerPad = 0.25f;

            bool InBody(RCar c, float x, float z, float pad) => c.Path.Project(x, z, c.S - c.Len, c.S, out _, out float lat) && lat < c.Half + pad;
            // how deep a point is in the car's body + pad (> 0 = inside); the game's clamp never lets a walker step deeper
            float Depth(RCar c, float x, float z, float pad)
            {
                var fr = c.Front;
                if (Dist(x, z, fr.x, fr.z) > c.Len + c.Half + pad + 1f) return -1f;
                return c.Path.Project(x, z, c.S - c.Len, c.S, out _, out float lat) ? c.Half + pad - lat : -1f;
            }
            // passStanding: the people pass (1.4.x PeoplePass): after its wait a walker passes a STANDING car
            bool Blocked(float px, float pz, float qx, float qz, bool passStanding, float wy = 0f)
            {
                foreach (var c in cars)
                {
                    if (c.Done || (passStanding && c.V < PeoplePass.StandingSpeed) || !Level(c.Y, wy)) continue;
                    float dq = Depth(c, qx, qz, WalkerPad);
                    if (dq > 0f && dq > Depth(c, px, pz, WalkerPad) - 1e-3f) return true;
                }
                return false;
            }
            bool InStop(RCar c, float x, float z, out float along)
            {
                along = 0f;
                if (c.Dwelling && c.DwellLeft > 0f) return false;
                return c.Path.Project(x, z, c.S - 0.3f, c.S + c.Look, out along, out float lat) && lat < c.Half + 0.25f + sc.B1Extra && along > c.S - 0.3f;
            }

            // the car's stop span as one corridor reads it (its lanes; JR-T-058: route lanes only for route corridors)
            bool InStopOn(MCor m, float x, float z) => InStop(m.Car, x, z, out float al) && (!m.RouteLanesOnly || m.Car.Path.KindAt(al) != 0);

            // the route corridor of a car (the same in the policy and the measurement)
            MCor RouteCor(RCar c, bool policy)
            {
                if (!c.Route(out float rStart, out float rEnd)) return null;
                var pts = new List<(float, float)>();
                float lead, s0, s1;
                if (c.S - c.Len >= rStart - 0.01f || c.S > rStart)
                {
                    lead = -c.Len; s0 = c.S - c.Len; s1 = Math.Min(rEnd, c.S + AccessCorridor.RouteAhead);
                }
                else
                {
                    lead = rStart - c.S;
                    if (lead > AccessCorridor.RouteAhead) return null;
                    s0 = rStart; s1 = Math.Min(rEnd, rStart + AccessCorridor.RouteAhead - lead);
                }
                if (s1 - s0 < 0.5f) return null;
                for (float s = s0; ; s += AccessCorridor.RouteSampleStep)
                {
                    float ss = Math.Min(s, s1);
                    pts.Add(c.Path.At(ss));
                    if (ss >= s1 || pts.Count >= AccessCorridor.MaxPoints) break;
                }
                // JR-T-058b: the hold key as the SYSTEM derives it (BuildRoute): from the car's current lane (at its front) and the lanes
                // it reads ahead (up to RouteAhead past the front). 8401e35: the access lane met there, else the car itself (a car past
                // the access); fixed: the building of a lot / building lane met there, else the access lane (never the car)
                int bit = AccessAhead(c, AccessCorridor.RouteAhead);
                bool bld = c.Path.KindAt(c.S) == 2 || KindAhead(c, 2, c.S + AccessCorridor.RouteAhead);
                var m = new MCor { Pts = policy && finder == F170 ? TPts.OfY(pts, c.Y) : TPts.Of(pts), Car = c, Route = true, RouteLanesOnly = true, Lead = lead };
                // JR-T-058n: the access lane's own building when no building lane is read (system AccessBuilding)
                bool keyed = ver == VFixed || ver == V2c8;
                int cb = bit >= 0 ? sc.BuildingOf(bit) : sc.BuildingOfCar(c.Access);
                if (keyed && (bld || bit >= 0)) { m.Key = AccessCorridor.RouteKey(cb, 1); m.Family = AccessCorridor.BuildingFamily(cb, 1); }
                else if (bit >= 0) { m.Key = AccessCorridor.RouteKey(bit + 1, 1); m.Family = AccessCorridor.Key(bit + 1, 1); }
                else if (keyed && policy) return null;   // no route lane read: open (BuildRoute's Key 0); the measurement keeps the geometry
                else { m.Key = AccessCorridor.RouteKey(10000 + c.Id, 1); m.Family = m.Key; }
                bool ped = sc.Accesses.Any(a => a.PedStreet);
                m.Zone = (byte)AccessCorridor.ZoneOf(true, ped);
                AccessCorridor.Finish(ref m.Pts, c.Half);
                m.Box();
                return m;
            }

            // the first access lane (K 1) on the car's lanes from its front (current lane) to s1: the scene access nearest it (-1: none)
            int AccessAhead(RCar c, float ahead)
            {
                for (float s = c.S; s <= Math.Min(c.Path.Len, c.S + ahead); s += 0.5f)
                {
                    if (c.Path.KindAt(s) != 1) continue;
                    var q = c.Path.At(s);
                    int bi = -1; float bd = float.MaxValue;
                    for (int ai = 0; ai < sc.Accesses.Count; ai++)
                    {
                        if ((c.Access & (1 << ai)) == 0) continue;
                        float d = Dist(q.x, q.z, sc.Accesses[ai].X, sc.Accesses[ai].Z);
                        if (d < bd) { bd = d; bi = ai; }
                    }
                    return bi;
                }
                return -1;
            }
            bool KindAhead(RCar c, byte kind, float s1)
            {
                for (float s = c.S; s <= Math.Min(c.Path.Len, s1); s += 0.5f) if (c.Path.KindAt(s) == kind) return true;
                return false;
            }

            bool RouteClosesFor(MCor m, float x, float z)
            {
                float along = AccessCorridor.AlongRoute(ref m.Pts, x, z);
                RCar c = m.Car;
                bool standingDwell = c.Dwelling && c.DwellLeft > 0f;
                float v = standingDwell ? 0f : c.V;
                return AccessCorridor.RouteCloses(m.Lead, along, v, c.Braking, AccessCorridor.ClearSeconds, c.Blocker != null, c.Len, out _, out _);
            }

            // one walker against its candidate corridors (the policy's judgement; reads the walker and the corridors only: JR-T-059
            // runs it before any walker moves, in parallel)
            RJudge JudgeWalker(RWalker w, IEnumerable<MCor> cands)
            {
                var p0 = w.Path.At(w.S);
                bool near = w.Path.KindAt(w.S) != 0;
                var route = new List<(float, float)> { p0 };
                float remain = w.Path.Len - w.S;
                for (float d = AccessCorridor.RouteStep; d <= Math.Min(AccessCorridor.LookAhead, remain) + 1e-3f; d += AccessCorridor.RouteStep) route.Add(w.Path.At(w.S + d));
                var r = finder == F170 ? TPts.OfY(route, w.Y) : TPts.Of(route);
                int stopFree = 0;
                AccessCorridor.Verdict best = AccessCorridor.Verdict.None;
                float bestD = float.MaxValue, limit = 0f;
                uint key = 0, fam = 0;
                bool any = false, routeSeen = false;
                byte zone = 0;
                foreach (var m in cands)
                {
                    if (!m.Near(p0.x, p0.z, AccessCorridor.LookAhead + 0.5f)) continue;
                    // route corridors are found by the proximity search from near lanes only (building paths, ped-street surface)
                    if (m.Route && !near) continue;
                    if (m.Route) routeSeen = true;
                    any = true;
                    bool enters = AccessCorridor.Entry(ref m.Pts, ref r, out bool insideNow, out bool inCore, out float coreD, out int e, out float f, out float entryD, out _);
                    // the car's own stop span on the walker's way
                    // the car's stop span is read on its own lanes (3-D overlaps in the game: a car on another level never stops for this walker)
                    bool lvl = Level(m.Car.Y, w.Y);
                    bool inWayNow = lvl && InStopOn(m, p0.x, p0.z);
                    float wayD = float.PositiveInfinity;
                    if (!inWayNow && lvl)
                        for (int i = 1; i < r.Count; i++) if (InStopOn(m, r.X(i), r.Z(i))) { wayD = Math.Max(0f, (i - 0.5f) * AccessCorridor.RouteStep); break; }
                    if (!enters && !(wayD < float.PositiveInfinity)) continue;
                    if (m.Route)
                    {
                        float qx = p0.x, qz = p0.z;
                        if (!insideNow && enters && e > 0) { qx = r.X(e - 1) + (r.X(e) - r.X(e - 1)) * f; qz = r.Z(e - 1) + (r.Z(e) - r.Z(e - 1)) * f; }
                        if (!RouteClosesFor(m, qx, qz)) continue;
                    }
                    var v = AccessCorridor.JudgeWay(true, enters, insideNow, inCore, coreD, entryD, m.Car.Blocker == w || inWayNow, wayD, out bool atWay);
                    if (inWayNow && v == AccessCorridor.Verdict.Inside) stopFree++;
                    float lim = v == AccessCorridor.Verdict.HoldHere ? 0f : atWay ? Math.Max(0f, wayD - AccessCorridor.BackOff) : entryD;
                    var before = best; float bd = bestD;
                    bool stop = AccessCorridor.Merge(ref best, ref bestD, v, v == AccessCorridor.Verdict.Hold ? (atWay ? wayD : entryD) : 0f);
                    if (best != before || bestD != bd) { key = m.Key; fam = m.Family; limit = lim; zone = m.Zone; }
                    if (stop) break;
                }
                if (finder == F170 && best == AccessCorridor.Verdict.Hold) limit = DriveEdge(w, limit);   // 1.7.0 Judge: PavementRoute.DriveEdge
                return new RJudge { Best = best, Limit = limit, Key = key, Fam = fam, Zone = zone, Any = any, RouteSeen = routeSeen, StopFree = stopFree };
            }

            // JR-T-061: the hold edge never inside another access's mouth on the walker's way (the drive's widened spans, merged)
            float DriveEdge(RWalker w, float limit)
            {
                float stop = w.S + limit;
                var spans = new List<(float Lo, float Hi)>();
                foreach (var acc in sc.Accesses)
                {
                    if (!w.Path.Project(acc.X, acc.Z, 0f, w.Path.Len, out float sa, out float lat) || lat > 2f) continue;
                    spans.Add((sa - 1.5f, sa + 1.5f));
                }
                spans.Sort((x, y) => x.Lo.CompareTo(y.Lo));
                var merged = new List<(float Lo, float Hi)>();
                foreach (var sp in spans) { if (merged.Count > 0 && sp.Lo <= merged[^1].Hi) merged[^1] = (merged[^1].Lo, Math.Max(merged[^1].Hi, sp.Hi)); else merged.Add(sp); }
                foreach (var sp in merged) if (stop > sp.Lo && stop < sp.Hi && w.S < sp.Lo) return Math.Max(0f, sp.Lo - w.S);
                return limit;
            }

            // the mouth corridor of one access (1.6.6 / JR-T-053, MouthSamples in 1.6.7)
            MCor MouthCor(int ai)
            {
                var acc = sc.Accesses[ai];
                RCar best = null; float bestGap = float.MaxValue, bLo = 0f;
                if (finder != FinderIdeal) res.MouthCalls++;
                foreach (var c in cars)
                {
                    if (c.Done || (c.Access & (1 << ai)) == 0) continue;
                    if (!c.Path.Project(acc.X, acc.Z, 0f, c.Path.Len, out float sAt, out float lat) || lat > 3f) continue;
                    float lo = sAt - 1.75f, hi = sAt + 1.75f;
                    float gap = lo - c.S;
                    float v = c.Dwelling && c.DwellLeft > 0f ? 0f : c.V;
                    bool closes;
                    if (finder == F1610)
                    {
                        // 1.6.10 FindCorridorCar: (a) on the access lane, (b) on the road lane it branches off, before the branch (the
                        // same edge), (c) a 10 m box around the crossing (2-D: any level); GetBrakingDistance(b, 4/15)
                        byte kNow = c.Path.KindAt(c.S);
                        var fr = c.Front;
                        bool onAccess = kNow == 1 && gap > -(c.Len + 6f) && gap < 12f;
                        bool roadSame = kNow == 0 && gap >= 0f && gap <= sc.EdgeBack;
                        // the box car must still have the access lane AHEAD (1.6.10 Takes reads the navigation lanes, which hold
                        // lanes ahead of the current one only): its front before the access stretch's start
                        int ia = c.Path.Index(sAt);
                        while (ia > 0 && c.Path.K[ia] == 1) ia--;
                        bool box = c.S < c.Path.S[ia] && Math.Abs(fr.x - acc.X) <= AccessClear.FeederSearch && Math.Abs(fr.z - acc.Z) <= AccessClear.FeederSearch;
                        if (!onAccess && !roadSame && !box) continue;
                        res.CarsChecked++;
                        float g = gap;
                        if (!onAccess && !roadSame)
                        {
                            var dir = c.Path.Dir(c.S);
                            float dx = acc.X - fr.x, dz = acc.Z - fr.z;
                            g = Dist(acc.X, acc.Z, fr.x, fr.z) * (dx * dir.x + dz * dir.z >= 0f ? 1f : -1f);
                        }
                        float br = v * v / (2f * ModelCarBraking) + v * (4f / 15f);
                        closes = AccessCorridor.CarCloses(g, c.S - c.Len > hi, v, br, AccessCorridor.ClearSeconds, true, c.Blocker != null, c.Len, out _);
                    }
                    else if (finder == F170)
                    {
                        // 1.7.0: the access lane, then every car on the route lanes within Reach along its route (road side incl. the
                        // previous edge, lot side behind the mouth); takes the access (its path) = c.Access; the pavement-route lead
                        if (gap > PavementRoute.Reach) continue;
                        // past the crossing: only a car still on the access lane (its LaneObjects); a car on beyond is on no route lane
                        // (n) or on the lane it leads onto with its body still over the crossing (FindPullingOut)
                        if (gap < 0f && !(c.Path.KindAt(c.S) == 1 && gap > -(c.Len + 6f)) && !(c.S - c.Len <= hi && c.S >= lo)) continue;
                        res.CarsChecked++;
                        closes = PavementRoute.Closes(gap, c.S - c.Len > hi, v, ModelCarBraking, true, c.Blocker != null, c.Len, out _);
                    }
                    else
                    {
                        if (gap > 40f) continue;
                        closes = AccessCorridor.CarCloses(gap, c.S - c.Len > hi, v, c.Braking, AccessCorridor.ClearSeconds, true, c.Blocker != null, c.Len, out _);
                    }
                    if (closes && Math.Abs(gap) < Math.Abs(bestGap))
                    { best = c; bestGap = gap; bLo = sAt; }
                }
                if (best == null) return null;
                if (finder != FinderIdeal) res.MouthClosed++;
                // the access lane's end on the path, then Tail m
                RCar car = best;
                int iAt = car.Path.Index(bLo);
                int aEnd = iAt;
                while (aEnd + 1 < car.Path.K.Count && car.Path.K[aEnd + 1] == 1) aEnd++;
                float sEnd = car.Path.S[Math.Min(aEnd, car.Path.S.Length - 1)] + AccessCorridor.Tail;
                var pts = new List<(float, float)>();
                bool ped = acc.PedStreet;
                float s0 = Math.Max(car.S - car.Len, -car.Len);
                for (float s = s0; s <= Math.Min(sEnd, car.Path.Len); s += AccessCorridor.SampleStep)
                {
                    var q = car.Path.At(s);
                    if (!AccessCorridor.MouthSamples(lot && ped, car.Path.KindAt(s) != 0)) continue;
                    if (Dist(q.x, q.z, acc.X, acc.Z) > AccessCorridor.Reach) continue;
                    if (pts.Count >= AccessCorridor.MaxPoints) break;
                    pts.Add(q);
                }
                if (pts.Count < 2) return null;
                var m = new MCor { Pts = finder == F170 ? TPts.OfY(pts, car.Y) : TPts.Of(pts), Car = car, Key = AccessCorridor.Key(ai + 1, 1), Family = AccessCorridor.Key(ai + 1, 1), Zone = (byte)AccessCorridor.ZoneOf(false, ped), RouteLanesOnly = lot && ped };
                // JR-T-058b (fixed): the family is the building when the car's lanes read for the mouth corridor (its current lane, its
                // navigation lanes up to Tail past the access) include a lot / building lane (BuildCorridor), else the access key
                // JR-T-058n (merge review F1): else the access lane's own building (system AccessBuilding): always one in the model
                if (ver == VFixed || ver == V2c8) m.Family = AccessCorridor.BuildingFamily(sc.BuildingOf(ai), 1);
                AccessCorridor.Finish(ref m.Pts, car.Half);
                m.Box();
                return m;
            }

            int steps = (int)(seconds / RDt);
            var routeCors = new List<MCor>();
            var cors = new List<MCor>();
            // JR-T-065b: the car step (RDt unsliced) and the frames per model step; the last update's mouth builds (reuse source)
            float cdt = slices == 1 ? RDt : RDt / slices;
            uint fstep = (uint)(16 / slices);
            int walkerSeq = 0;
            var prevMouth = new Dictionary<long, (MCor M, RCar Live, uint Frame)>();
            for (int step = 0; step < steps * slices; step++, frame += fstep)
            {
                float t = step * cdt;
                bool InSlice(RWalker x) => slices == 1 || x.Slot == step % slices;
                // spawn cars (start clear) and walkers
                for (int k = 0; k < sc.Cars.Count; k++)
                {
                    if (t < nextCar[k]) continue;
                    var tpl = sc.Cars[k];
                    var start = tpl.Path.At(tpl.Len);
                    bool clear = !cars.Any(c => !c.Done && Dist(c.Front.x, c.Front.z, start.x, start.z) < tpl.Len + 3f) && !cars.Any(c => !c.Done && InBody(c, start.x, start.z, 1f));
                    if (clear)
                    {
                        // nobody standing where the car appears (a parked car pulls out only when its spot is clear)
                        var probe = new RCar { Path = tpl.Path, S = tpl.Len, Len = tpl.Len, Half = tpl.Half };
                        foreach (var w in walkers) { if (w.Done) continue; var q = w.Path.At(w.S); if (InBody(probe, q.x, q.z, 0.5f)) { clear = false; break; } }
                    }
                    if (!clear) { nextCar[k] = t + 1f; continue; }
                    var car = new RCar { Id = nextId++, Path = tpl.Path, S = tpl.Len, Len = tpl.Len, Half = tpl.Half, DwellS = tpl.DwellS, DwellLeft = tpl.DwellT, GiveWayS = tpl.GiveWayS, Access = tpl.AccessMask, Y = k < sc.CarY.Count ? sc.CarY[k] : 0f };
                    if (tpl.Half > 1.1f) { car.VRoad = 3f; car.VLot = 2.5f; }
                    if (k < sc.CarSpeeds.Count) { car.VRoad = sc.CarSpeeds[k].Road; car.VLot = sc.CarSpeeds[k].Lot; car.V = car.Path.KindAt(car.S) == 0 ? car.VRoad : car.VLot; }
                    if (tpl.GiveWayS >= 0f) car.GiveWayLeft = tpl.GiveWayMean > 0f ? Exp(tpl.GiveWayMean) : 0f;
                    if (tpl.Pupils)
                        car.OnDwell = c =>
                        {
                            var f = c.Path.At(c.S - c.Len * 0.5f);
                            for (int p = 0; p < 2; p++)
                            {
                                var path = RPath.Of(new[] { (f.x + 0.5f * p, f.z + 1.6f), (f.x + 0.5f * p, f.z + 14f) }, 1f, (x, z) => 1);
                                walkers.Add(new RWalker { Path = path, Speed = 1.2f, Lane = 99, Slot = (walkerSeq++ + slotShift) % slices });
                                res.Walkers++;
                            }
                        };
                    cars.Add(car);
                    nextCar[k] = t + Exp(tpl.Every);
                }
                for (int k = 0; k < sc.Walkers.Count; k++)
                {
                    if (t < nextWalk[k]) continue;
                    var tpl = sc.Walkers[k];
                    bool pet = rng.NextDouble() < tpl.PetShare;
                    walkers.Add(new RWalker { Path = tpl.Path(rng), Speed = pet ? 1.1f : 1.15f + 0.3f * (float)rng.NextDouble(), Pet = pet, Lane = k, Y = k < sc.WalkerY.Count ? sc.WalkerY[k] : 0f, Slot = (walkerSeq++ + slotShift) % slices });
                    res.Walkers++;
                    if (pet) res.Pets++;
                    nextWalk[k] = t + Exp(tpl.Every);
                }

                // corridors: the measurement's route corridors (every car) and the policy's
                routeCors.Clear();
                // JR-T-058b: the measurement's route corridors do not depend on the version's keys (every car's route geometry)
                foreach (var c in cars) if (!c.Done) { var m = RouteCor(c, false); if (m != null) routeCors.Add(m); }
                cors.Clear();
                if (mode == ModeEager)
                {
                    for (int ai = 0; ai < sc.Accesses.Count; ai++) { var m = MouthCor(ai); if (m != null) { cors.Add(m); res.Built++; } }
                    if (lot)
                        foreach (var c in cars)
                        {
                            if (c.Done) continue;
                            var m = RouteCor(c, true);
                            if (m != null) { cors.Add(m); res.Built++; res.RouteBuilt++; res.RoutePts += m.Pts.Count; }
                        }
                }
                res.Steps++;
                var lanesSearched = new HashSet<int>();

                // JR-T-059: the system's corridor work per update. ModeSerialLazy = 1.6.8 (each corridor built the first time a walker
                // needs it, in walker order, route builds capped); ModePhased = 1.6.9 (collect every walker's keys and classify them in
                // the same first-encounter order with Core CorridorPlan, build every key in parallel, judge every walker in parallel,
                // then apply in walker order). ModeEager (default) is the 2-D model as before (every corridor built up front).
                var built = new Dictionary<long, MCor>();
                var plannedKeys = new List<long>();
                var plannedKinds = new List<byte>();
                int routeBuilds = 0;
                MCor BuildKey(long k, byte kind) =>
                    kind == CorridorPlan.Mouth ? (mode == ModePhasedGated && GateOpenModel((int)k) ? null : MouthCor((int)k)) : kind == CorridorPlan.Route ? RouteCor(KeyCar(k), true) : null;
                // JR-T-078 step 2: the gate on the model's car pass (taken = some live car has the access on its path)
                bool GateOpenModel(int ai)
                {
                    bool taken = false;
                    foreach (var c in cars) if (!c.Done && (c.Access & (1 << ai)) != 0) { taken = true; break; }
                    bool open = CorridorPlan.GateOpen(false, true, true, taken, false, false);
                    if (open) lock (res) res.GateSkipped++;
                    return open;
                }
                RCar KeyCar(long k) { foreach (var c in cars) if (c.Id == (int)(k - RouteKeyBase)) return c; return null; }
                void CountBuild(byte kind, MCor m)
                {
                    res.KeysBuilt++;
                    if (kind == CorridorPlan.Mouth) res.MouthBuilds++;
                    else if (kind == CorridorPlan.Route) res.RouteBuilds++;
                    else res.RouteCapped++;
                    if (m != null) { res.Built++; if (m.Route) { res.RouteBuilt++; res.RoutePts += m.Pts.Count; } }
                }
                // the keys a walker needs this update, in its order (the system: overlap accesses, then near accesses / route cars):
                // every mouth whose corridor could meet the judge's box test (a superset), then every car when the walker is on a near lane
                List<long> Needs(RWalker w)
                {
                    var p = w.Path.At(w.S);
                    var ks = new List<long>();
                    for (int ai = 0; ai < sc.Accesses.Count; ai++)
                        if (Math.Abs(p.x - sc.Accesses[ai].X) <= MouthNeedReach && Math.Abs(p.z - sc.Accesses[ai].Z) <= MouthNeedReach) ks.Add(ai);
                    if (lot && w.Path.KindAt(w.S) != 0)
                        foreach (var c in cars) if (!c.Done) ks.Add(RouteKeyBase + c.Id);
                    return ks;
                }
                // JR-T-065a: the system's reach prefilter (AssembleJob.Prefilter) in the model: a mouth key is dropped when, over every
                // live car's stop span on the walker's samples, the way is clear (Core CorridorReach.WayClear: the system reads every
                // overlap of the walker's lane, a superset of any one car's lanes) and every route sample lies farther than
                // CorridorReach.Radius (the scene's largest car half) from the corridor centre (the access point: MouthCor keeps points
                // within Reach of it)
                List<long> Reach(RWalker w, List<long> ks)
                {
                    var p0 = w.Path.At(w.S);
                    float remain = w.Path.Len - w.S;
                    var smp = new List<(float x, float z)> { p0 };
                    for (float d = AccessCorridor.RouteStep; d <= Math.Min(AccessCorridor.LookAhead, remain) + 1e-3f; d += AccessCorridor.RouteStep) smp.Add(w.Path.At(w.S + d));
                    float maxHalf = 0f;
                    foreach (var tc in sc.Cars) maxHalf = Math.Max(maxHalf, tc.Half);
                    float radius = CorridorReach.Radius(maxHalf);
                    // beyond first (cheap); the stop spans only when some mouth key is beyond (the same result in either order)
                    var beyond = new bool[ks.Count];
                    bool anyBeyond = false;
                    for (int j = 0; j < ks.Count; j++)
                    {
                        if (ks[j] >= RouteKeyBase) continue;
                        var a = sc.Accesses[(int)ks[j]];
                        beyond[j] = smp.All(q => CorridorReach.Outside(a.X, a.Z, a.X, a.Z, q.x, q.z, radius));
                        anyBeyond |= beyond[j];
                    }
                    if (!anyBeyond) return ks;
                    bool inNow = false, blocker = false;
                    float nearest = float.PositiveInfinity;
                    foreach (var c in cars)
                    {
                        if (c.Blocker == w) blocker = true;
                        if (c.Done || !Level(c.Y, w.Y)) continue;
                        if (InStop(c, p0.x, p0.z, out _)) inNow = true;
                        for (int i = 1; i < smp.Count; i++)
                            if (InStop(c, smp[i].x, smp[i].z, out _)) { nearest = Math.Min(nearest, Math.Max(0f, (i - 0.5f) * AccessCorridor.RouteStep)); break; }
                    }
                    bool way = CorridorReach.WayClear(inNow, nearest, blocker);
                    var kept = new List<long>();
                    for (int j = 0; j < ks.Count; j++)
                    {
                        if (CorridorReach.Drop(ks[j] < RouteKeyBase, false, false, way, beyond[j])) { res.Dropped++; continue; }
                        kept.Add(ks[j]);
                    }
                    return kept;
                }
                RJudge[] judged = null;
                var walkerIndex = new Dictionary<RWalker, int>();
                bool phased = mode == ModePhased || mode == ModePhasedFiltered || mode == ModePhasedGated;
                var phaseClock = phased ? System.Diagnostics.Stopwatch.StartNew() : null;
                if (phased)
                {
                    // 1. collect (serial, walker order): keys classified on first encounter (the route cap keeps 1.6.8's order)
                    var live = walkers.Where(x => !x.Done && InSlice(x)).ToList();
                    var needs = new List<long>[live.Count];
                    for (int wi = 0; wi < live.Count; wi++)
                    {
                        walkerIndex[live[wi]] = wi;
                        needs[wi] = Needs(live[wi]);
                        // JR-T-065a: planned walkers / keys counted before the prefilter (as the system's PlannedWalkers / PlannedKeys)
                        if (needs[wi].Count > 0) { res.PlannedWalkers++; res.PlannedKeys += needs[wi].Count; }
                        // the reach prefilter (mouth keys only; route keys and their order untouched)
                        if (mode == ModePhasedFiltered || mode == ModePhasedGated) needs[wi] = Reach(live[wi], needs[wi]);
                    }
                    CorridorPlan.Plan(needs, k => k < RouteKeyBase, routeCap, plannedKeys, plannedKinds);
                    // 2. build every key once (parallel; a corridor reads only the cars, never a walker)
                    var cs = new MCor[plannedKeys.Count];
                    // JR-T-065b: a mouth key built last update (age 1) is served from that build (Core CorridorPlan.Reusable / CarGone)
                    var reused = new bool[plannedKeys.Count];
                    bool reuseOk = reuseFrames > 1 && CorridorPlan.ReuseAllowed(netChange != null && netChange(frame));
                    if (reuseOk)
                        for (int i = 0; i < cs.Length; i++)
                            if (plannedKinds[i] == CorridorPlan.Mouth && prevMouth.TryGetValue(plannedKeys[i], out var pe)
                                && CorridorPlan.Reusable(true, true, true, frame, pe.Frame, reuseFrames) && !CorridorPlan.CarGone(pe.M != null, pe.M == null || !pe.Live.Done))
                            { cs[i] = pe.M; reused[i] = true; }
                    Parallel.For(0, plannedKeys.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => { if (!reused[i]) cs[i] = BuildKey(plannedKeys[i], plannedKinds[i]); });
                    for (int i = 0; i < cs.Length; i++)
                    {
                        built[plannedKeys[i]] = cs[i];
                        if (reused[i]) { res.ReuseHits++; if (cs[i] != null) res.ReusedClosed++; }
                        else CountBuild(plannedKinds[i], cs[i]);
                    }
                    if (reuseFrames > 1)
                    {
                        // the next update's source: this update's mouth corridors (a reused one keeps its build frame), the car as built
                        var next = new Dictionary<long, (MCor M, RCar Live, uint Frame)>();
                        for (int i = 0; i < cs.Length; i++)
                        {
                            if (plannedKinds[i] != CorridorPlan.Mouth) continue;
                            if (reused[i]) { next[plannedKeys[i]] = prevMouth[plannedKeys[i]]; continue; }
                            MCor m = cs[i], snap = null;
                            if (m != null) { snap = m.Clone(); snap.Car = m.Car.Snap(); }
                            next[plannedKeys[i]] = (snap, m?.Car, frame);
                        }
                        prevMouth = next;
                    }
                    // 3. judge every walker (parallel; a judgement reads the walker's own state and the corridors)
                    judged = new RJudge[live.Count];
                    Parallel.For(0, live.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, wi =>
                        judged[wi] = JudgeWalker(live[wi], needs[wi].Select(k => built[k]).Where(m => m != null)));
                    res.PhaseTicks += phaseClock.ElapsedTicks;
                    // JR-T-065b (the R = 2 explanation, off the clock): the judgements a reused corridor decided, i.e. that differ from a
                    // fresh build of the same keys this frame (the finder counters are put back: the shadow builds are not the run's)
                    if (reuseDecided != null && reused.Any(x => x))
                    {
                        var fresh = new Dictionary<long, MCor>(built);
                        double mc = res.MouthCalls, ck = res.CarsChecked, mcl = res.MouthClosed;
                        for (int i = 0; i < cs.Length; i++) if (reused[i]) fresh[plannedKeys[i]] = MouthCor((int)plannedKeys[i]);
                        res.MouthCalls = mc; res.CarsChecked = ck; res.MouthClosed = mcl;
                        for (int wi = 0; wi < live.Count; wi++)
                        {
                            bool usesReused = false;
                            foreach (long k in needs[wi]) for (int i = 0; i < cs.Length; i++) if (reused[i] && plannedKeys[i] == k) usesReused = true;
                            if (!usesReused) continue;
                            RJudge jf = JudgeWalker(live[wi], needs[wi].Select(k => fresh[k]).Where(m => m != null)), jr = judged[wi];
                            if (jf.Best != jr.Best || jf.Key != jr.Key || jf.Fam != jr.Fam || jf.Limit != jr.Limit || jf.StopFree != jr.StopFree || jf.Any != jr.Any)
                                reuseDecided($"{step}: fresh {jf.Best} key {jf.Key} limit {jf.Limit:R} | reused {jr.Best} key {jr.Key} limit {jr.Limit:R}");
                        }
                    }
                }
                IEnumerable<MCor> Lazy(RWalker w)
                {
                    var list = new List<MCor>();
                    foreach (long k in Needs(w))
                    {
                        if (!built.TryGetValue(k, out MCor m))
                        {
                            byte kind = CorridorPlan.Classify(k < RouteKeyBase, ref routeBuilds, routeCap);
                            m = BuildKey(k, kind);
                            built[k] = m;
                            CountBuild(kind, m);
                        }
                        if (m != null) list.Add(m);
                    }
                    return list;
                }

                // walkers: judge (policy), move (game clamp), measure
                int ord = 0;
                foreach (var w in walkers)
                {
                    if (w.Done || !InSlice(w)) continue;
                    var p0 = w.Path.At(w.S);
                    float remain = w.Path.Len - w.S;
                    RJudge jw = phased ? judged[walkerIndex[w]] : JudgeWalker(w, mode == ModeSerialLazy ? Lazy(w) : cors);
                    if (jw.RouteSeen) lanesSearched.Add(w.Lane);
                    res.StopSpanFree += jw.StopFree;
                    AccessCorridor.Verdict best = jw.Best;
                    float limit = jw.Limit;
                    uint key = jw.Key, fam = jw.Fam;
                    byte zone = jw.Zone;
                    if (jw.Any) res.Judged++;
                    if (best == AccessCorridor.Verdict.None || best == AccessCorridor.Verdict.Inside) limit = float.MaxValue;
                    uint k0 = best == AccessCorridor.Verdict.None ? 0u : key;
                    AccessClear.Event ev;
                    bool hold = ver == V8401 ? Step8401(ref w.St, ref w.OldFamily, w.Has, best, k0, frame, fam, out ev)
                        : ver == V2c8 ? Step2c8(ref w.St, w.Has, best, k0, frame, fam, out ev)
                        : AccessCorridor.Step(ref w.St, w.Has, best, k0, frame, true, out ev, out _, ver == VFixed ? fam : 0u);
                    // JR-T-058p: the emulated older versions had no hard belt (AccessCorridor.Belt): never let it run for them
                    if (ver != VFixed) w.St.BeltLast = 0;
                    w.Has = true;
                    trace?.Add($"{step}/{ord++}: {best} key {key} family {fam} limit {limit:R} hold {hold} {ev}");
                    // JR-T-058b (review F1): hold time per walker (all) and per hold episode (a new episode starts at HoldStart)
                    if (ev == AccessClear.Event.HoldStart) w.EpisodeHeld = 0f;
                    if (hold) { w.Held += RDt; w.EpisodeHeld += RDt; res.HoldMax = Math.Max(res.HoldMax, w.Held); res.EpisodeHoldMax = Math.Max(res.EpisodeHoldMax, w.EpisodeHeld); }
                    // JR-T-058n: hold time per building (the judged corridor's family) and the order of the buildings
                    if (AccessCorridor.Holds(best) && fam != 0 && !w.HoldJudgedOrder.Contains(fam)) w.HoldJudgedOrder.Add(fam);
                    if (hold && fam != 0)
                    {
                        w.HeldBy.TryGetValue(fam, out float hb);
                        w.HeldBy[fam] = hb + RDt;
                        if (!w.HeldOrder.Contains(fam)) w.HeldOrder.Add(fam);
                        res.BuildingHoldMax = Math.Max(res.BuildingHoldMax, hb + RDt);
                    }
                    if (ev == AccessClear.Event.HoldStart)
                    {
                        res.Holds[zone]++;
                        // a hold whose edge lies off every car's route (the street length, the road): not car space
                        var hp = w.Path.At(w.S + Math.Min(limit, 8f) + 0.4f);
                        bool onRoute = routeCors.Any(m => m.Near(hp.x, hp.z, 0.5f) && AccessCorridor.Clearance(ref m.Pts, hp.x, hp.z) <= 0.5f);
                        if (!onRoute) res.HeldOffRoute++;
                    }
                    if (ev == AccessClear.Event.MaxWait) { res.MaxWaits++; w.Released = true; }
                    if (hold && best == AccessCorridor.Verdict.Inside) res.Trapped++;
                    float want = Math.Min(w.Speed * RDt, remain);
                    float allow = want;
                    if (hold) allow = Math.Max(0f, Math.Min(want, limit == float.MaxValue ? want : limit));
                    // the game's clamp: never into a car body
                    float moved = 0f;
                    bool pass = w.ClampWait >= PeoplePass.DefaultSeconds;
                    for (float d = 0.25f; d <= allow + 1e-4f; d += 0.25f)
                    {
                        float dd = Math.Min(d, allow);
                        var q = w.Path.At(w.S + dd);
                        if (Blocked(p0.x, p0.z, q.x, q.z, pass, w.Y)) break;
                        moved = dd;
                    }
                    if (allow > 0f && moved < allow && allow - moved < 0.25f)
                    {
                        var q = w.Path.At(w.S + allow);
                        if (!Blocked(p0.x, p0.z, q.x, q.z, pass, w.Y)) moved = allow;
                    }
                    w.ClampWait = moved < allow - 1e-4f ? w.ClampWait + RDt : 0f;
                    w.S += moved;
                    if (want > 1e-4f) w.Waited += RDt * (1f - moved / want);
                    if (hold && !w.HeldOnce) w.HeldOnce = true;
                    if (w.S >= w.Path.Len - 1e-3f) { w.Done = true; res.WalkersDone++; res.WalkerWaitMax = Math.Max(res.WalkerWaitMax, w.Waited); if (w.Held > HoldBound) res.HeldOverBound++; TwoBuildings(w, res); }
                    // measurement: stepped into a closing car's route corridor
                    var p1 = w.Path.At(w.S);
                    foreach (var m in routeCors)
                    {
                        if (!m.Near(p1.x, p1.z, 1f) || !Level(m.Car.Y, w.Y)) { w.Out[m.Car.Id] = true; continue; }
                        bool inside = AccessCorridor.Clearance(ref m.Pts, p1.x, p1.z) <= 0f;
                        bool closes = RouteClosesFor(m, p1.x, p1.z);
                        bool wasOut = w.Out.TryGetValue(m.Car.Id, out bool o) && o;
                        // the walker's own step (not the corridor growing over a walker standing still): outside this corridor
                        // before the step, inside it after, while it closes
                        bool stepIn = AccessCorridor.Clearance(ref m.Pts, p0.x, p0.z) > 0f;
                        if (inside && closes && wasOut && stepIn) { res.Entered[(int)sc.ZoneAt(p1.x, p1.z)]++; if (w.Released) res.EnteredReleased++;}
                        w.Out[m.Car.Id] = !inside && closes;
                        if (!inside && !closes) w.Out[m.Car.Id] = false;
                    }
                    foreach (var c in cars) if (!c.Done && c.V >= PeoplePass.StandingSpeed && Level(c.Y, w.Y) && InBody(c, p1.x, p1.z, 0f) && !InBody(c, p0.x, p0.z, 0f)) res.InBody++;
                }
                res.Searches += lanesSearched.Count;

                // cars: the game's walker stop (B1 / G23), queue, give-way, dwell
                var blockedBy = new Dictionary<RCar, List<RCar>>();
                foreach (var c in cars)
                {
                    if (c.Done) continue;
                    var l = new List<RCar>();
                    foreach (var o in cars)
                    {
                        if (o == c || o.Done) continue;
                        float look = c.Look + 7f;
                        foreach (float so in new[] { o.S - o.Len, o.S - o.Len * 0.5f, o.S })
                        {
                            var q = o.Path.At(so);
                            if (c.Path.Project(q.x, q.z, c.S + 0.01f, c.S + look, out _, out float lat) && lat < 1.4f) { l.Add(o); break; }
                        }
                    }
                    blockedBy[c] = l;
                }
                foreach (var c in cars)
                {
                    if (c.Done) continue;
                    float stopAt = float.MaxValue;
                    object blocker = null;
                    foreach (var w in walkers)
                    {
                        if (w.Done) continue;
                        var q = w.Path.At(w.S);
                        if (Level(c.Y, w.Y) && InStop(c, q.x, q.z, out float al) && al - c.S - 0.5f < stopAt && !InBody(c, q.x, q.z, 0f)) { stopAt = Math.Max(0f, al - c.S - 0.5f); blocker = w; }
                    }
                    foreach (var o in blockedBy[c])
                    {
                        // mutual: the older car goes
                        if (blockedBy.TryGetValue(o, out var ol) && ol.Contains(c) && c.Id < o.Id) continue;
                        float best2 = float.MaxValue;
                        foreach (float so in new[] { o.S - o.Len, o.S - o.Len * 0.5f, o.S })
                        {
                            var q = o.Path.At(so);
                            if (c.Path.Project(q.x, q.z, c.S + 0.01f, c.S + c.Look + 7f, out float al, out float lat) && lat < 1.4f) best2 = Math.Min(best2, al - c.S - 1.5f);
                        }
                        if (best2 < stopAt) { stopAt = Math.Max(0f, best2); blocker = null; }
                    }
                    if (c.GiveWayS >= 0f && c.GiveWayLeft > 0f && c.S <= c.GiveWayS + 0.01f)
                    {
                        float d = c.GiveWayS - c.S;
                        if (d < stopAt) { stopAt = d; blocker = null; }
                        if (d < 0.4f && c.V < 0.3f) c.GiveWayLeft -= cdt;
                    }
                    if (c.DwellS >= 0f && !c.Dwelt)
                    {
                        float d = c.DwellS - c.S;
                        if (d < stopAt) { stopAt = d; blocker = null; }
                        if (d < 0.4f && c.V < 0.3f)
                        {
                            if (!c.Dwelling) { c.Dwelling = true; c.OnDwell?.Invoke(c); }
                            c.DwellLeft -= cdt;
                            if (c.DwellLeft <= 0f) { c.Dwelt = true; c.Dwelling = false; }
                        }
                    }
                    float vmax = c.Path.KindAt(c.S) == 0 ? c.VRoad : c.VLot;
                    float vt = Math.Min(vmax, (float)Math.Sqrt(2f * 4f * Math.Max(0f, stopAt)));
                    c.V = Math.Max(0f, Math.Min(vt, c.V + 2f * cdt));
                    // the game never pushes: no move that puts a walker into the car's body (the car stops for them)
                    if (c.V > 0f)
                    {
                        var fr = c.Front;
                        float s1 = c.S + c.V * cdt;
                        foreach (var w in walkers)
                        {
                            if (w.Done) continue;
                            var q = w.Path.At(w.S);
                            if (Dist(q.x, q.z, fr.x, fr.z) > c.Len + 3f) continue;
                            if (Level(c.Y, w.Y) && c.Path.Project(q.x, q.z, c.S - c.Len, s1, out float al, out float lat) && lat < c.Half + 0.1f && al > c.S - 0.05f && !InBody(c, q.x, q.z, 0.1f))
                            { c.V = 0f; blocker = w; break; }
                        }
                    }
                    c.Blocker = c.V < 0.5f ? blocker : null;
                    if (c.V < 0.5f && blocker != null) { res.CarHeldSteps++; c.StoodWalker += cdt; }
                    else if (c.V >= 0.5f) c.StoodWalker = 0f;
                    c.S += c.V * cdt;
                    if (c.S >= c.Path.Len) { c.Done = true; res.Cars++; }
                }
                if (step % (64 * slices) == 0) { cars.RemoveAll(c => c.Done); walkers.RemoveAll(w => w.Done); }
            }
            foreach (var c in cars)
                if (!c.Done)
                {
                    res.EndStandMax = Math.Max(res.EndStandMax, c.StoodWalker);
                    if (c.StoodWalker > StuckSeconds) res.Stuck++;
                }
            foreach (var w in walkers) if (!w.Done) { res.WalkerWaitMax = Math.Max(res.WalkerWaitMax, w.Waited); if (w.Held > HoldBound) res.HeldOverBound++; TwoBuildings(w, res); }
            return res;
        }

        /// <summary>JR-T-058n: a walker done (or the run's end): held at a second building after the first.</summary>
        private static void TwoBuildings(RWalker w, RouteResult res)
        {
            if (w.HoldJudgedOrder.Count < 2) return;
            w.HeldBy.TryGetValue(w.HoldJudgedOrder[0], out float a);
            w.HeldBy.TryGetValue(w.HoldJudgedOrder[1], out float b);
            if (a >= FirstHeldBefore) { res.HeldAtBAfterA++; if (b >= SecondHeldAfter) res.HeldAgainAtB++; }
        }

        // ---------------------------------------------------------------- scenes

        private static byte LotKind(float x, float z) => z < 0f ? (byte)0 : z < 6f ? (byte)1 : (byte)2;
        private static AccessCorridor.Zone LotZone(float x, float z) => z < 3.5f ? AccessCorridor.Zone.Mouth : AccessCorridor.Zone.Lot;

        private static Func<Random, RPath> Pavement(float lo = -40f, float hi = 40f) => rng =>
        {
            float z = 1.75f + ((float)rng.NextDouble() - 0.5f) * 1.2f;
            bool east = rng.NextDouble() < 0.5;
            return RPath.Of(east ? new[] { (lo, z), (hi, z) } : new[] { (hi, z), (lo, z) }, 1f, (x, zz) => 0);
        };

        /// <summary>Lot paths crossing the aisle (lot sidewalks / invisible paths, unmarked): x in [x0, x1], from z0 to z1 (both ways).</summary>
        private static Func<Random, RPath> Crossers(float x0, float x1, float z0, float z1) => rng =>
        {
            // never along the drive itself (|x| < 4: walkers cross it, the pavement is its own walker template)
            float x = x0 + (x1 - x0) * (float)rng.NextDouble();
            if (Math.Abs(x) < 4f) x = x < 0f ? x - 4f : x + 4f;
            float xb = x + ((float)rng.NextDouble() - 0.5f) * 4f;
            if (Math.Abs(xb) < 3f || Math.Sign(xb) != Math.Sign(x)) xb = x;
            bool up = rng.NextDouble() < 0.5;
            return RPath.Of(up ? new[] { (x, z0), (xb, z1) } : new[] { (xb, z1), (x, z0) }, 1f, (xx, zz) => 1);
        };

        private static RouteScene LotAisleScene(float carEvery, float crossEvery, float pavEvery, float pets, string name)
        {
            var sc = new RouteScene { Name = name, ZoneAt = LotZone };
            sc.Accesses.Add((-1.5f, 1.75f, false));   // in (each direction its own access lane, as the game)
            sc.Accesses.Add((1.5f, 1.75f, false));    // out
            // bays nose-in north of the aisle (z 16 .. 21) at x -24 .. 24 (not the access)
            var bays = Enumerable.Range(-8, 17).Select(i => i * 3f).Where(x => Math.Abs(x) > 4f).ToArray();
            foreach (float xb in bays)
            {
                var inPath = RPath.Of(new[] { (-50f, -1.75f), (-1.5f, -1.75f), (-1.5f, 13.5f), (xb, 13.5f), (xb, 21f) }, 3.5f, LotKind);
                var outPath = RPath.Of(new[] { (xb, 21.5f), (xb, 10.5f), (1.5f, 10.5f), (1.5f, -1.75f), (50f, -1.75f) }, 3.5f, LotKind);
                float gw = outPath.S[outPath.K.FindLastIndex(k => k == 1)];
                sc.Cars.Add((inPath, carEvery * bays.Length, 4.5f, 0.95f, -1f, 0f, -1f, 0f, 1, false));
                sc.Cars.Add((outPath, carEvery * bays.Length, 4.5f, 0.95f, -1f, 0f, gw - 0.3f, 2f, 2, false));
            }
            sc.Walkers.Add((Crossers(-22f, 22f, 6.5f, 24f), crossEvery, pets, true));
            sc.Walkers.Add((Pavement(), pavEvery, pets, false));
            return sc;
        }

        private static RouteScene DropOffScene()
        {
            var sc = new RouteScene { Name = "drop-off: loop in x -8 / out x 8, cars stop 8 s at the drop-off (2 pupils out), crossers 2 s, stream 1 s", ZoneAt = LotZone };
            sc.Accesses.Add((-8f, 1.75f, false));
            sc.Accesses.Add((8f, 1.75f, false));
            var path = RPath.Of(new[] { (-50f, -1.75f), (-8f, -1.75f), (-8f, 11f), (8f, 11f), (8f, -1.75f), (50f, -1.75f) }, 3.5f, LotKind);
            // drop-off at x = 1.5 on the loop (front), give-way at the exit's road edge
            path.Project(1.5f, 11f, 0f, path.Len, out float sDrop, out _);
            int lastAccess = path.K.FindLastIndex(k => k == 1);
            sc.Cars.Add((path, 12f, 4.5f, 0.95f, sDrop, 8f, path.S[lastAccess] - 0.3f, 3f, 3, true));
            sc.Walkers.Add((Crossers(-5f, 5f, 4f, 25f), 2f, 0f, true));
            sc.Walkers.Add((Pavement(), 1f, 0f, false));
            return sc;
        }

        private static RouteScene ExitQueueScene()
        {
            var sc = new RouteScene { Name = "car park exit queue: 7 bays leaving every 5 s, road give-way 6 s, crossers 2.5 s, stream 0.8 s", ZoneAt = LotZone };
            sc.Accesses.Add((1.5f, 1.75f, false));
            foreach (float xb in new[] { -21f, -18f, -15f, -12f, -9f, -6f, -3f })
            {
                var outPath = RPath.Of(new[] { (xb, 21.5f), (xb, 10.5f), (1.5f, 10.5f), (1.5f, -1.75f), (50f, -1.75f) }, 3.5f, LotKind);
                int la = outPath.K.FindLastIndex(k => k == 1);
                sc.Cars.Add((outPath, 5f * 7f, 4.5f, 0.95f, -1f, 0f, outPath.S[la] - 0.3f, 6f, 1, false));
            }
            sc.Walkers.Add((Crossers(-20f, 0f, 6.5f, 24f), 2.5f, 0f, true));
            sc.Walkers.Add((Pavement(), 0.8f, 0f, false));
            return sc;
        }

        private static RouteScene PedStreetScene()
        {
            // the street surface z -6 .. 6 (walker space, its length NOT car route); the truck on the street's vehicle lane (z 0),
            // the access lane from there to the building (z 6 .. 9), the loading bay inside (z 9 .. 16)
            byte Kind(float x, float z) => z < 1f ? (byte)0 : z < 9f ? (byte)1 : (byte)2;
            var sc = new RouteScene { Name = "pedestrian-street access: truck in / out every 40 s, street stream 1 s (the street length stays walker space)", ZoneAt = (x, z) => AccessCorridor.Zone.PedStreet };
            sc.Accesses.Add((0f, 3f, true));   // in
            sc.Accesses.Add((0f, 3f, true));   // out
            var inPath = RPath.Of(new[] { (-60f, 0f), (0f, 0f), (0f, 16f) }, 5f, Kind);
            var outPath = RPath.Of(new[] { (0f, 17f), (0f, 0f), (60f, 0f) }, 5f, Kind);
            sc.Cars.Add((inPath, 40f, 8f, 1.25f, -1f, 0f, -1f, 0f, 1, false));
            sc.Cars.Add((outPath, 40f, 8f, 1.25f, -1f, 0f, -1f, 0f, 2, false));
            sc.Walkers.Add((rng =>
            {
                float z = -5.5f + 11f * (float)rng.NextDouble();
                float z2 = Math.Clamp(z + ((float)rng.NextDouble() - 0.5f) * 3f, -5.5f, 5.5f);
                bool east = rng.NextDouble() < 0.5;
                return RPath.Of(east ? new[] { (-40f, z), (40f, z2) } : new[] { (40f, z), (-40f, z2) }, 1f, (x, zz) => 1);
            }, 1f, 0.05f, true));
            return sc;
        }

        /// <summary>
        /// JR-T-058b (review F1): the reviewer's case. Cars and vans from a pedestrian street through the access into the building's
        /// own aisle (x 0 north to z 12, then east to the bays at x 30) and back out the same way on the parallel lane; walkers
        /// cross the aisle on the building's paths (x 6 .. 24) and the street stream walks the street. Nearly every car that holds
        /// an aisle crosser is already PAST the access (no access lane in its current + read lanes): 8401e35 keyed it by itself,
        /// so each new car restarted the crosser's 20 s.
        /// </summary>
        private static RouteScene PedStreetAisleScene()
        {
            byte Kind(float x, float z) => z < 1f ? (byte)0 : (z < 9f && Math.Abs(x) < 4f) ? (byte)1 : (byte)2;
            var sc = new RouteScene { Name = "pedestrian street + building aisle, cars past the access: a car in / out every 6 s, aisle crossers 2 s, street stream 1 s", ZoneAt = (x, z) => AccessCorridor.Zone.PedStreet };
            sc.Accesses.Add((-1.5f, 3f, true));   // in
            sc.Accesses.Add((1.5f, 3f, true));    // out
            foreach (float xb in new[] { 27f, 30f, 33f })
            {
                var inPath = RPath.Of(new[] { (-60f, 0f), (-1.5f, 0f), (-1.5f, 12f), (xb, 12f), (xb, 20f) }, 4f, Kind);
                var outPath = RPath.Of(new[] { (xb + 1f, 20.5f), (xb + 1f, 15f), (1.5f, 15f), (1.5f, 0f), (60f, 0f) }, 4f, Kind);
                sc.Cars.Add((inPath, 6f * 3f, 4.5f, 0.95f, -1f, 0f, -1f, 0f, 1, false));
                sc.Cars.Add((outPath, 6f * 3f, 4.5f, 0.95f, -1f, 0f, -1f, 0f, 2, false));
            }
            sc.Walkers.Add((rng =>
            {
                float x = 6f + 18f * (float)rng.NextDouble();
                bool up = rng.NextDouble() < 0.5;
                return RPath.Of(up ? new[] { (x, 7f), (x, 22f) } : new[] { (x, 22f), (x, 7f) }, 1f, (xx, zz) => 1);
            }, 2f, 0f, true));
            sc.Walkers.Add((rng =>
            {
                float z = -5.5f + 4.5f * (float)rng.NextDouble();
                bool east = rng.NextDouble() < 0.5;
                return RPath.Of(east ? new[] { (-40f, z), (40f, z) } : new[] { (40f, z), (-40f, z) }, 1f, (x, zz) => 1);
            }, 1f, 0.05f, true));
            return sc;
        }

        /// <summary>
        /// JR-T-058n (merge review F1): the reviewer's two-building case. A pedestrian street with building A's access at x 0 and
        /// building B's at x 25 (each an in and an out lane into its own yard, z 1 .. 9 access, then the yard); cars in / out of each
        /// every <paramref name="every"/> s; walkers walk the street over both access lanes (z 1.5 .. 5.5). A walker the max wait
        /// released at A reaches B within 20 s: 2c8163c carried the release there (never held at B); the fix holds them at B as
        /// at A (each building its own 20 s).
        /// </summary>
        private static RouteScene TwoBuildingStreetScene(float every) => BuildingStreetScene(every, 2);

        /// <summary>
        /// JR-T-058n / 058p (re-check F2): <paramref name="n"/> buildings 25 m apart on a pedestrian street (x 0, 25, 50 ..), each an
        /// in and an out lane into its own yard; walkers walk the street over every access. n = 2: the two-building scene.
        /// </summary>
        private static RouteScene BuildingStreetScene(float every, int n)
        {
            var xs = Enumerable.Range(0, n).Select(i => 25f * i).ToArray();
            byte Kind(float x, float z) => z < 1f ? (byte)0 : (z < 9f && xs.Any(x0 => Math.Abs(x - x0) < 4f)) ? (byte)1 : (byte)2;
            string name = n == 2 ? $"two buildings 25 m apart on a pedestrian street: cars in / out of each every {every:0} s, street walkers over both accesses"
                : $"{n} buildings 25 m apart on a pedestrian street: cars in / out of each every {every:0} s, street walkers over every access";
            var sc = new RouteScene { Name = name, ZoneAt = (x, z) => AccessCorridor.Zone.PedStreet };
            var bld = new List<int>();
            for (int i = 0; i < n; i++)
            {
                sc.Accesses.Add((xs[i] - 1.5f, 3f, true));   // in
                sc.Accesses.Add((xs[i] + 1.5f, 3f, true));   // out
                bld.Add(9001 + i); bld.Add(9001 + i);
            }
            sc.AccessBuilding = bld.ToArray();
            float xEnd = xs[n - 1] + 15f;
            int bit = 0;
            foreach (float x0 in xs)
            {
                var inPath = RPath.Of(new[] { (-60f, 0f), (x0 - 1.5f, 0f), (x0 - 1.5f, 16f) }, 4f, Kind);
                var outPath = RPath.Of(new[] { (x0 + 1.5f, 17f), (x0 + 1.5f, 0f), (80f, 0f) }, 4f, Kind);
                sc.Cars.Add((inPath, every, 4.5f, 0.95f, -1f, 0f, -1f, 0f, 1 << bit, false));
                sc.Cars.Add((outPath, every, 4.5f, 0.95f, -1f, 0f, -1f, 0f, 1 << (bit + 1), false));
                bit += 2;
            }
            sc.Walkers.Add((rng =>
            {
                float z = 1.5f + 4f * (float)rng.NextDouble();
                bool east = rng.NextDouble() < 0.5;
                return RPath.Of(east ? new[] { (-15f, z), (xEnd, z) } : new[] { (xEnd, z), (-15f, z) }, 1f, (x, zz) => 1);
            }, 3f, 0f, true));
            return sc;
        }

        /// <summary>JR-T-053 school gate in 2-D: a two-way drive at x 0 (lot lane to 1.8 m past the pavement start), the pavement stream, the school's own gate path joining beside the drive.</summary>
        private static RouteScene SchoolGateScene(string name, float carEvery, float carOut, float roadHold, float stream, float gate, float pets)
        {
            byte Kind(float x, float z) => z < 0f ? (byte)0 : z < 1.8f ? (byte)1 : (byte)2;
            var sc = new RouteScene { Name = name, ZoneAt = LotZone };
            sc.Accesses.Add((-1.2f, 1.75f, false));
            sc.Accesses.Add((1.2f, 1.75f, false));
            var inPath = RPath.Of(new[] { (-50f, -1.75f), (-1.2f, -1.75f), (-1.2f, 18f) }, 4f, Kind);
            var outPath = RPath.Of(new[] { (1.2f, 18f), (1.2f, -1.75f), (50f, -1.75f) }, 4f, Kind);
            int la = outPath.K.FindLastIndex(k => k == 1);
            if (carOut < 1f) sc.Cars.Add((inPath, carEvery / (1f - carOut), 4.5f, 0.95f, -1f, 0f, -1f, 0f, 1, false));
            sc.Cars.Add((outPath, carEvery / carOut, 4.5f, 0.95f, -1f, 0f, outPath.S[la] - 0.3f, roadHold, 2, false));
            if (stream < 1e8f) sc.Walkers.Add((Pavement(), stream, pets, false));
            if (gate < 1e8f)
                sc.Walkers.Add((rng =>
                {
                    bool east = rng.NextDouble() < 0.5;
                    bool outOf = rng.NextDouble() < 0.5;
                    var pts = new List<(float, float)> { (3.2f, 14f), (3.2f, 4f), (3.2f, 2.2f), (east ? 40f : -40f, 1.9f) };
                    if (!outOf) pts.Reverse();
                    // the gate path (z >= 3.5) is the school's own path (near lane), the pavement part a road pavement
                    return RPath.Of(pts, 1f, (x, z) => z >= 3.5f ? (byte)1 : (byte)0);
                }, gate, pets, true));
            return sc;
        }

        private static string RouteRow(RouteResult r) =>
            $"entered occupied {r.EnteredAll} (mouth {r.Entered[0]}, lot {r.Entered[1]}, ped-street {r.Entered[2]}) | cars through {r.Cars} | car-steps held by a walker {r.CarHeldSteps}"
            + $" | stuck cars {r.Stuck} (longest {r.EndStandMax:0} s) | walker wait max {r.WalkerWaitMax:0.0} s | max-wait releases {r.MaxWaits} | holds mouth/lot/ped {r.Holds[0]}/{r.Holds[1]}/{r.Holds[2]}"
            + $" | hold max per walker {r.HoldMax:0.0} s (episode {r.EpisodeHoldMax:0.0} s, per building {r.BuildingHoldMax:0.0} s, walkers over {HoldBound:0.0} s: {r.HeldOverBound})"
            + (r.HeldAtBAfterA > 0 ? $" | held >= {FirstHeldBefore:0} s at a first building then closed at a second {r.HeldAtBAfterA}, held >= {SecondHeldAfter:0} s there {r.HeldAgainAtB}" : "")
            + $" | held off any route {r.HeldOffRoute} | walkers {r.Walkers} (pets {r.Pets}) | held inside {r.Trapped} | in a car body {r.InBody}"
            + $" | per update: corridors {r.Built / r.Steps:0.00}, routes {r.RouteBuilt / r.Steps:0.00} ({(r.RouteBuilt > 0 ? r.RoutePts / r.RouteBuilt : 0):0.0} pts), judged {r.Judged / r.Steps:0.0}, searches {r.Searches / r.Steps:0.00}";

        private static RouteResult RouteSum(RouteScene sc, int seed0, int ver, int runs = 20)
        {
            var parts = new RouteResult[runs];
            Parallel.For(0, runs, new ParallelOptions { MaxDegreeOfParallelism = 6 }, k => parts[k] = RouteRun(sc, seed0 + k, ver));
            var sum = new RouteResult();
            foreach (var p in parts) sum.Add(p);
            return sum;
        }

        /// <summary>
        /// JR-T-058 scenes (20 x 600 s each): 1.6.6 (f98ac11, the mouth corridor) vs 1.6.7-lot (route corridors). New scenes with the
        /// B1 variant off and +0.5 m; the JR-T-053 school-gate scenes in 2-D with every B1 variant (regression).
        /// </summary>
        // where 1.6.7-lot measures worse than 1.6.6: printed plainly (the digest copies these lines)
        private static void Worse(string n, RouteResult a, RouteResult b)
        {
            var w = new List<string>();
            if (b.Entered[0] > a.Entered[0]) w.Add($"mouth entries {a.Entered[0]} -> {b.Entered[0]}");
            if (b.Cars < a.Cars) w.Add($"cars through {a.Cars} -> {b.Cars}");
            if (b.CarHeldSteps > a.CarHeldSteps) w.Add($"car-steps held {a.CarHeldSteps} -> {b.CarHeldSteps}");
            if (b.WalkerWaitMax > a.WalkerWaitMax + 0.5f) w.Add($"walker wait max {a.WalkerWaitMax:0.0} -> {b.WalkerWaitMax:0.0} s");
            if (b.MaxWaits > a.MaxWaits) w.Add($"max-wait releases {a.MaxWaits} -> {b.MaxWaits}");
            if (b.Stuck > a.Stuck) w.Add($"stuck {a.Stuck} -> {b.Stuck}");
            if (w.Count > 0) Console.WriteLine($"  WORSE {n}: " + string.Join("; ", w));
        }

        /// <summary>
        /// JR-T-058b (review F2): guards pinned to the fixed build's measured values (20 runs per row; the model is seeded, so a
        /// rerun gives the same numbers) plus small headroom: entries / car-steps held / walkers held off any route +5 % + 5
        /// (+20 car-steps), stuck cars +1, longest stuck +3 s, cars through -3 %, walker wait max +2 s. The comment on each pin is
        /// the measured row (entered / lot / stuck / longest / cars / car-steps held / walker wait max / held off any route).
        /// Walker wait max includes waits behind car bodies (the game's own clamp: dwelling trucks, bays), the same in 1.6.6.
        /// Every row also: hold max per walker &lt;= <see cref="HoldBound"/> and no walker over it.
        /// </summary>
        private readonly struct Pin
        {
            public readonly int Entered, Lot, Stuck, Longest, Cars, CarHeld, OffRoute;
            public readonly float WaitMax;
            public Pin(int entered, int lot, int stuck, int longest, int cars, int carHeld, float waitMax, int offRoute)
            { Entered = entered; Lot = lot; Stuck = stuck; Longest = longest; Cars = cars; CarHeld = carHeld; WaitMax = waitMax; OffRoute = offRoute; }
        }

        /// <summary>Fresh scenes, B1 off then B1 +0.5 m, in the order of the scene list.</summary>
        private static readonly Pin[] FreshPins =
        {
            new Pin(3011, 245, 1, 3, 1809, 5479, 44.5f, 707),  // lot aisle crossing [B1 off]: 2862 / 228 / 0 / 0 s / 1865 / 5199 / 42.5 s / 668
            new Pin(10486, 419, 1, 10, 826, 29963, 50.6f, 899),  // drop-off [B1 off]: 9981 / 394 / 0 / 7 s / 852 / 28517 / 48.6 s / 851
            new Pin(13847, 1553, 1, 14, 842, 37082, 53.7f, 8),  // car park exit queue [B1 off]: 13182 / 1474 / 0 / 11 s / 869 / 35297 / 51.7 s / 2
            new Pin(1849, 186, 1, 3, 1711, 4890, 55.5f, 495),  // pets in a lot [B1 off]: 1756 / 172 / 0 / 0 s / 1764 / 4638 / 53.5 s / 466
            new Pin(1591, 5, 1, 15, 512, 49919, 170.1f, 5),  // pedestrian-street access [B1 off]: 1510 / 0 / 0 / 12 s / 528 / 47522 / 168.1 s / 0
            new Pin(3487, 5, 1, 12, 2076, 70178, 381.3f, 35),  // pedestrian street + building aisle [B1 off]: 3316 / 0 / 0 / 9 s / 2141 / 66817 / 379.3 s / 28
            new Pin(5826, 953, 2, 22, 1472, 24420, 59.8f, 407),  // lot aisle crossing [B1 +0.50 m]: 5543 / 902 / 1 / 19 s / 1518 / 23238 / 57.8 s / 382
            new Pin(13427, 642, 3, 29, 454, 49344, 57.5f, 983),  // drop-off [B1 +0.50 m]: 12782 / 606 / 2 / 26 s / 469 / 46975 / 55.5 s / 931
            new Pin(14893, 3004, 10, 61, 330, 45420, 61.8f, 5),  // car park exit queue [B1 +0.50 m]: 14179 / 2856 / 9 / 58 s / 341 / 43238 / 59.8 s / 0
            new Pin(3141, 521, 1, 5, 1714, 18264, 45.2f, 378),  // pets in a lot [B1 +0.50 m]: 2986 / 491 / 0 / 2 s / 1768 / 17375 / 43.2 s / 355
            new Pin(2159, 5, 1, 11, 508, 55520, 243.3f, 5),  // pedestrian-street access [B1 +0.50 m]: 2051 / 0 / 0 / 8 s / 524 / 52857 / 241.3 s / 0
            new Pin(8778, 5, 1, 6, 669, 41333, 354.7f, 8),  // pedestrian street + building aisle [B1 +0.50 m]: 8355 / 0 / 0 / 3 s / 690 / 39345 / 352.7 s / 2
        };

        /// <summary>Regression scenes, per B1 variant (off, +0.35, +0.5, +0.9 m), in the order of the scene list.</summary>
        private static readonly Pin[] OldPins =
        {
            new Pin(1983, 5, 1, 7, 1089, 2768, 27.3f, 1352),  // school gate [B1 off]: 1883 / 0 / 0 / 4 s / 1123 / 2617 / 25.3 s / 1282
            new Pin(519, 7, 1, 3, 732, 243, 27.1f, 63),  // school gate + exit give-way 8 s [B [B1 off]: 489 / 1 / 0 / 0 s / 755 / 212 / 25.1 s / 55
            new Pin(572, 7, 1, 3, 1090, 38, 19.1f, 5),  // gate path only 2 s, cars 10 s leav [B1 off]: 540 / 1 / 0 / 0 s / 1124 / 17 / 17.1 s / 0
            new Pin(1736, 5, 1, 6, 1167, 1430, 27.8f, 2388),  // pavement stream only 0.6 s, cars 1 [B1 off]: 1648 / 0 / 0 / 3 s / 1204 / 1342 / 25.8 s / 2269
            new Pin(1199, 5, 1, 3, 1116, 1564, 31.3f, 1878),  // pets only [B1 off]: 1137 / 0 / 0 / 0 s / 1151 / 1470 / 29.3 s / 1783
            new Pin(50, 5, 1, 3, 394, 41, 11.1f, 265),  // quiet [B1 off]: 42 / 0 / 0 / 0 s / 407 / 20 / 9.1 s / 247
            new Pin(5443, 5, 12, 457, 991, 11180, 38.6f, 1124),  // school gate [B1 +0.35 m]: 5179 / 0 / 11 / 454 s / 1022 / 10628 / 36.6 s / 1065
            new Pin(1165, 10, 2, 48, 693, 1975, 27.0f, 62),  // school gate + exit give-way 8 s [B [B1 +0.35 m]: 1104 / 4 / 1 / 45 s / 715 / 1861 / 25.0 s / 54
            new Pin(571, 7, 1, 3, 1090, 66, 19.1f, 7),  // gate path only 2 s, cars 10 s leav [B1 +0.35 m]: 539 / 1 / 0 / 0 s / 1124 / 43 / 17.1 s / 1
            new Pin(7363, 5, 12, 285, 948, 18112, 37.9f, 1852),  // pavement stream only 0.6 s, cars 1 [B1 +0.35 m]: 7007 / 0 / 11 / 282 s / 978 / 17230 / 35.9 s / 1759
            new Pin(2596, 5, 7, 77, 1061, 7817, 38.1f, 1657),  // pets only [B1 +0.35 m]: 2467 / 0 / 6 / 74 s / 1094 / 7425 / 36.1 s / 1573
            new Pin(51, 5, 1, 3, 394, 114, 11.1f, 265),  // quiet [B1 +0.35 m]: 43 / 0 / 0 / 0 s / 407 / 89 / 9.1 s / 247
            new Pin(10642, 5, 22, 454, 835, 24191, 38.3f, 1010),  // school gate [B1 +0.50 m]: 10130 / 0 / 21 / 451 s / 861 / 23020 / 36.3 s / 957
            new Pin(3255, 10, 6, 234, 632, 6777, 30.0f, 66),  // school gate + exit give-way 8 s [B [B1 +0.50 m]: 3095 / 4 / 5 / 231 s / 652 / 6435 / 28.0 s / 58
            new Pin(567, 8, 1, 3, 1089, 123, 19.7f, 7),  // gate path only 2 s, cars 10 s leav [B1 +0.50 m]: 535 / 2 / 0 / 0 s / 1123 / 98 / 17.7 s / 1
            new Pin(7983, 5, 15, 433, 905, 20516, 36.8f, 1769),  // pavement stream only 0.6 s, cars 1 [B1 +0.50 m]: 7598 / 0 / 14 / 430 s / 934 / 19520 / 34.8 s / 1680
            new Pin(6150, 5, 11, 334, 855, 24573, 38.4f, 1269),  // pets only [B1 +0.50 m]: 5852 / 0 / 10 / 331 s / 882 / 23383 / 36.4 s / 1203
            new Pin(51, 5, 1, 3, 394, 133, 11.1f, 267),  // quiet [B1 +0.50 m]: 43 / 0 / 0 / 0 s / 407 / 107 / 9.1 s / 249
            new Pin(30327, 5, 41, 522, 213, 72329, 38.6f, 443),  // school gate [B1 +0.90 m]: 28878 / 0 / 40 / 519 s / 220 / 68865 / 36.6 s / 417
            new Pin(16200, 5, 15, 558, 172, 37457, 29.5f, 330),  // school gate + exit give-way 8 s [B [B1 +0.90 m]: 15423 / 0 / 14 / 555 s / 178 / 35654 / 27.5 s / 309
            new Pin(1661, 13, 1, 5, 927, 13642, 28.0f, 1923),  // gate path only 2 s, cars 10 s leav [B1 +0.90 m]: 1577 / 7 / 0 / 2 s / 956 / 12973 / 26.0 s / 1826
            new Pin(12990, 5, 27, 535, 669, 36619, 37.8f, 1326),  // pavement stream only 0.6 s, cars 1 [B1 +0.90 m]: 12366 / 0 / 26 / 532 s / 690 / 34856 / 35.8 s / 1258
            new Pin(12876, 5, 32, 488, 479, 53587, 36.8f, 658),  // pets only [B1 +0.90 m]: 12258 / 0 / 31 / 485 s / 494 / 51016 / 34.8 s / 621
            new Pin(89, 5, 1, 3, 390, 713, 22.5f, 312),  // quiet [B1 +0.90 m]: 80 / 0 / 0 / 0 s / 403 / 660 / 20.5 s / 292
        };

        private static void CheckPinned(string n, RouteResult b, Pin p)
        {
            Check(b.EnteredAll <= p.Entered, $"JR-T-058b {n}: entering an occupied corridor <= {p.Entered} ({b.EnteredAll})");
            Check(b.Entered[1] <= p.Lot, $"JR-T-058b {n}: entering an occupied lot route <= {p.Lot} ({b.Entered[1]})");
            Check(b.Stuck <= p.Stuck && b.EndStandMax <= p.Longest, $"JR-T-058b {n}: stuck cars <= {p.Stuck}, longest <= {p.Longest} s ({b.Stuck}, {b.EndStandMax:0} s)");
            Check(b.Cars >= p.Cars, $"JR-T-058b {n}: cars through >= {p.Cars} ({b.Cars})");
            Check(b.CarHeldSteps <= p.CarHeld, $"JR-T-058b {n}: car-steps held by a walker <= {p.CarHeld} ({b.CarHeldSteps})");
            Check(b.WalkerWaitMax <= p.WaitMax, $"JR-T-058b {n}: walker wait max <= {p.WaitMax:0.0} s ({b.WalkerWaitMax:0.0} s)");
            Check(b.HeldOffRoute <= p.OffRoute, $"JR-T-058b {n}: walkers held off any car route <= {p.OffRoute} ({b.HeldOffRoute})");
            Check(b.HoldMax <= HoldBound && b.HeldOverBound == 0,
                $"JR-T-058b (review F1/F2) {n}: hold max per walker <= {HoldBound:0.0} s = max wait + one commit window ({b.HoldMax:0.0} s, {b.HeldOverBound} over)");
        }

        private static void AccessRouteSceneTests()
        {
            var fresh = new (Func<RouteScene> Make, int Seed)[]
            {
                (() => LotAisleScene(15f, 2.5f, 2f, 0f, "lot aisle crossing: 30 bays, a car in / out every 15 s, aisle crossers 2.5 s, stream 2 s"), 58000),
                (DropOffScene, 58100),
                (ExitQueueScene, 58200),
                (() => LotAisleScene(15f, 3f, 3f, 1f, "pets in a lot: as the aisle scene, every walker a pet (3 s / 3 s)"), 58300),
                (PedStreetScene, 58400),
                (PedStreetAisleScene, 58450),
            };
            int pi = 0;
            foreach (float e in new[] { 0f, 0.5f })
                foreach (var f in fresh)
                {
                    RouteScene sc = f.Make();
                    sc.B1Extra = e;
                    string n = $"{sc.Name} [{(e > 0f ? $"B1 +{e:0.00} m" : "B1 off")}]";
                    RouteResult a = RouteSum(sc, f.Seed, V166), m = RouteSum(sc, f.Seed, V8401), b = RouteSum(sc, f.Seed, VFixed);
                    Console.WriteLine($"  ROUTE {n}: 1.6.6     [{RouteRow(a)}]");
                    Console.WriteLine($"  ROUTE {n}: 8401e35   [{RouteRow(m)}]");
                    Console.WriteLine($"  ROUTE {n}: 1.6.7-lot [{RouteRow(b)}]");
                    Worse(n, a, b);
                    Check(b.InBody == 0 && b.Trapped == 0, $"JR-T-058 {n}: never in a car body, never held inside the car's path");
                    CheckPinned(n, b, FreshPins[pi++]);
                    if (sc.Accesses.Any(x => x.PedStreet))
                        // (entries into the access part are pinned above, not held to 1.6.6: the per-walker 20 s max wait releases
                        // walkers 8401e35 held 77-94 s, and some of them walk into the truck's occupied route; see the digest, JR-T-058b)
                        Check(b.HeldOffRoute * 4 <= a.HeldOffRoute + 4,
                            $"JR-T-058 {n}: walkers on the street length are not held for the car (main 26 Nov) ({b.HeldOffRoute} vs {a.HeldOffRoute})");
                    else Check(b.Holds[1] > 0 && a.Holds[1] == 0 && (e == 0f ? b.Entered[1] * 2 <= a.Entered[1] + 4 : b.Entered[1] < a.Entered[1]),
                        $"JR-T-058 {n}: lot holds only with 1.6.7-lot; entering an occupied lot route halved (B1 off) / down (B1 +0.5) ({b.Entered[1]} vs {a.Entered[1]})");
                    if (f.Seed == 58450)
                        Check(m.HoldMax > HoldBound && b.HoldMax <= HoldBound,
                            $"JR-T-058b (review F1) {n}: cars past the access no longer restart a walker's 20 s (longest hold 8401e35 {m.HoldMax:0.0} s -> {b.HoldMax:0.0} s <= {HoldBound:0.0} s)");
                }
            // JR-T-058n (merge review F1): two buildings in a row; 2c8163c (the release carried to the next building) vs the fix
            foreach (float every in new[] { 3f, 5f })
            {
                RouteScene sc = TwoBuildingStreetScene(every);
                string n = $"{sc.Name} [B1 off]";
                int seed = 58470 + (int)every;
                RouteResult c = RouteSum(sc, seed, V2c8), b = RouteSum(sc, seed, VFixed);
                Console.WriteLine($"  ROUTE {n}: 2c8163c   [{RouteRow(c)}]");
                Console.WriteLine($"  ROUTE {n}: 1.6.8     [{RouteRow(b)}]");
                Check(b.InBody == 0 && b.Trapped == 0, $"JR-T-058n {n}: never in a car body, never held inside the car's path");
                Check(b.BuildingHoldMax <= HoldBound, $"JR-T-058n (merge review F1) {n}: hold max per walker and building <= {HoldBound:0.0} s ({b.BuildingHoldMax:0.0} s)");
                Check(c.HeldAgainAtB == 0 && c.HeldAtBAfterA > 0,
                    $"JR-T-058n {n}: 2c8163c emulation: a walker held {FirstHeldBefore:0} s at A is never held {SecondHeldAfter:0} s at B ({c.HeldAgainAtB} of {c.HeldAtBAfterA})");
                Check(b.HeldAgainAtB > 0 && b.HeldAgainAtB * 10 >= b.HeldAtBAfterA,
                    $"JR-T-058n (merge review F1) {n}: walkers held {FirstHeldBefore:0} s at A are held again at B (>= {SecondHeldAfter:0} s: {b.HeldAgainAtB} of {b.HeldAtBAfterA}, at least a tenth; 2c8163c none)");
            }
            // JR-T-058p (re-check F2): three buildings in a row (a walker can be held in turn by three buildings' corridors)
            foreach (float every in new[] { 3f, 5f })
            {
                RouteScene sc = BuildingStreetScene(every, 3);
                string n = $"{sc.Name} [B1 off]";
                RouteResult b = RouteSum(sc, 58480 + (int)every, VFixed);
                Console.WriteLine($"  ROUTE {n}: 1.6.8     [{RouteRow(b)}]");
                Check(b.InBody == 0 && b.Trapped == 0, $"JR-T-058p {n}: never in a car body, never held inside the car's path");
                Check(b.BuildingHoldMax <= HoldBound && b.BuildingHoldMax >= 15f,
                    $"JR-T-058p (re-check F1/F2) {n}: hold max per walker and building <= {HoldBound:0.0} s ({b.BuildingHoldMax:0.0} s; held, not idle)");
            }
            var old = new (Func<RouteScene> Make, int Seed)[]
            {
                (() => SchoolGateScene("school gate: stream 0.6 s + gate path 3 s, cars 10 s (80% leaving), pets 10%", 10f, 0.8f, 0f, 0.6f, 3f, 0.1f), 58500),
                (() => SchoolGateScene("school gate + exit give-way 8 s", 15f, 1f, 8f, 0.6f, 3f, 0.1f), 58600),
                (() => SchoolGateScene("gate path only 2 s, cars 10 s leaving", 10f, 1f, 0f, 1e9f, 2f, 0f), 58700),
                (() => SchoolGateScene("pavement stream only 0.6 s, cars 10 s (half leaving)", 10f, 0.5f, 0f, 0.6f, 1e9f, 0f), 58800),
                (() => SchoolGateScene("pets only: stream 1 s, cars 10 s", 10f, 0.5f, 0f, 1f, 1e9f, 1f), 58900),
                (() => SchoolGateScene("quiet: stream 5 s + gate 15 s, cars 30 s", 30f, 0.5f, 0f, 5f, 15f, 0f), 59000),
            };
            pi = 0;
            foreach (float e in B1Variants)
                foreach (var f in old)
                {
                    RouteScene sc = f.Make();
                    sc.B1Extra = e;
                    string n = $"{sc.Name} [{(e > 0f ? $"B1 +{e:0.00} m" : "B1 off")}]";
                    RouteResult a = RouteSum(sc, f.Seed, V166), m = RouteSum(sc, f.Seed, V8401), b = RouteSum(sc, f.Seed, VFixed);
                    Console.WriteLine($"  ROUTE regression {n}: 1.6.6     [{RouteRow(a)}]");
                    Console.WriteLine($"  ROUTE regression {n}: 8401e35   [{RouteRow(m)}]");
                    Console.WriteLine($"  ROUTE regression {n}: 1.6.7-lot [{RouteRow(b)}]");
                    Worse("regression " + n, a, b);
                    Check(b.InBody == 0 && b.Trapped == 0, $"JR-T-058 regression {n}: never in a car body / held inside");
                    CheckPinned("regression " + n, b, OldPins[pi++]);
                }
        }
    }
}
