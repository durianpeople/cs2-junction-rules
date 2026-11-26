using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JunctionRules.Core;

// JR-T-061 (JR 1.7.0): pavement walkers give way along the building route (Core PavementRoute). Core: the lead formula and its
// constants, the height band, the route gap, the readout's arguments and JSON; the brief's five unit scenarios; the offline
// harness side by side with 1.6.10's finder (AccessRouteTests RouteRun, finder F1610 / F170); repo pins on the system.
namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>One walker route against one finished corridor, as the system judges it (Entry + JudgeWay; no stop span).</summary>
        private static AccessCorridor.Verdict T61Judge(TPts cor, TPts route, out float limit)
        {
            bool enters = AccessCorridor.Entry(ref cor, ref route, out bool insideNow, out bool inCore, out float coreD, out _, out _, out float entryD, out _);
            limit = entryD;
            if (!enters) return AccessCorridor.Verdict.None;
            return AccessCorridor.JudgeWay(true, enters, insideNow, inCore, coreD, entryD, false, float.PositiveInfinity, out _);
        }

        /// <summary>The access lane's corridor (a drive along x = 0 from the road z -1.75 to the lot z 12), finished for a car of half width 0.95, at level y (NaN = 2-D).</summary>
        private static TPts T61Drive(float y)
        {
            var pts = CLine(0f, -1.75f, 0f, 12f, 1f).ToList();
            TPts t = float.IsNaN(y) ? TPts.Of(pts) : TPts.OfY(pts, y);
            AccessCorridor.Finish(ref t, 0.95f);
            return t;
        }

        /// <summary>A pavement walker's route: 8 m ahead (the system's LookAhead) along z 1.75 from x0 heading +x, at level y.</summary>
        private static TPts T61Walk(float x0, float y)
        {
            var pts = CLine(x0, 1.75f, x0 + AccessCorridor.LookAhead, 1.75f, AccessCorridor.RouteStep).ToList();
            return float.IsNaN(y) ? TPts.Of(pts) : TPts.OfY(pts, y);
        }

        private static void JrT061CoreTests()
        {
            const float Eps = 1e-3f;
            // the formula: lead = v^2/(2b) + v*tau + v*(clear + margin)
            Check(Math.Abs(PavementRoute.StopDistance(15f, 15f, PavementRoute.Tau) - (7.5f + 15f * 0.767f)) < Eps, "stop distance = v^2/2b + v tau (15 m/s, b 15: 7.5 + 11.5 m)");
            float lead15 = PavementRoute.Lead(15f, 15f);
            Check(Math.Abs(lead15 - (7.5f + 15f * 0.767f + 15f * (AccessCorridor.ClearSeconds + UnmarkedCrossing.MarginSeconds))) < Eps && Math.Abs(lead15 - 71.505f) < 0.01f,
                $"lead at 15 m/s, b 15 = 7.5 + 11.5 + 15 x (2.5 + 1) = 71.5 m (got {lead15:0.00})");
            Check(PavementRoute.Lead(0f, 15f) == 0f && PavementRoute.Lead(-3f, 15f) == 0f && PavementRoute.StopDistance(5f, 0f, 0.5f) == 2.5f, "standing / reversing: no lead; b 0 = reaction only");
            Check(PavementRoute.Lead(10f, 9f) > PavementRoute.Lead(10f, 15f) && PavementRoute.Lead(10f, 15f) > PavementRoute.Lead(10f, 20f), "per class: a hearse (b 9) needs more lead than a car (15), a police car (20) less");
            Check(PavementRoute.Tau == 0.767f && PavementRoute.HeightBand == 2f && PavementRoute.Reach == 100f && PavementRoute.MaxLanes == 24 && PavementRoute.MaxCarsChecked == 48,
                "constants: tau 0.767 s (safeTimeStep top), height band 2 m, reach 100 m, 24 route lanes, 48 cars per corridor");
            Check(PavementRoute.Lead(20f, 15f) > PavementRoute.Reach == false && PavementRoute.Lead(20f, 15f) < PavementRoute.Reach, "reach 100 m covers the lead of a car at 72 km/h (b 15)");
            // Closes = CarCloses with braking = the stop distance (exactly the lead for a coming car)
            Check(PavementRoute.Closes(71f, false, 15f, 15f, true, false, 4.5f, out _) && !PavementRoute.Closes(72f, false, 15f, 15f, true, false, 4.5f, out _), "a car at 15 m/s closes inside its lead (71 m) and not outside (72 m)");
            // 1.6.10's lead on the same car (GetBrakingDistance 4/15): 64 m (the extra half second of reaction is the 1.7.0 caution)
            float old = 15f * 15f / 30f + 15f * (4f / 15f) + 15f * (AccessCorridor.ClearSeconds + UnmarkedCrossing.MarginSeconds);
            Check(Math.Abs(old - 64f) < 0.01f && lead15 - old > 7f && lead15 - old < 8f, "tau 0.767 instead of 4/15: +0.5 s x v (7.5 m at 15 m/s) over 1.6.10's lead");
            // the gap along the route
            Check(Math.Abs(PavementRoute.Gap(0.5f, 0.25f, 40f, 12f, 2.3f) - (10f + 12f - 2.3f)) < Eps, "gap = (tEnd - x) x length + after - front");
            Check(PavementRoute.PastBranch(0.6f, 0.5f) && !PavementRoute.PastBranch(0.4f, 0.5f), "a car past the branch point goes on along the road (skipped)");
            Check(PavementRoute.Expand(99f) && !PavementRoute.Expand(100f) && Math.Abs(PavementRoute.AfterOf(0.5f, 40f, 5f) - 25f) < Eps, "the walk expands while within reach; after of a predecessor");
            Check(PavementRoute.TooFar(101f, 30f, 15f) && PavementRoute.TooFar(5f, 0f, 15f) && !PavementRoute.TooFar(3f, 0f, 15f) && !PavementRoute.TooFar(50f, 15f, 15f) && PavementRoute.TooFar(80f, 15f, 15f),
                "pre-filter: beyond reach / a standing car beyond the wait reach / beyond the lead are never closing");
            Check(Math.Abs(PavementRoute.Eta(30f, 10f) - 3f) < Eps && float.IsPositiveInfinity(PavementRoute.Eta(30f, 0.1f)) && PavementRoute.Eta(-1f, 5f) == 0f, "eta = gap / speed");
            // height
            Check(PavementRoute.SameLevel(0f, 2f) && !PavementRoute.SameLevel(0f, 2.01f) && PavementRoute.SameLevel(float.NaN, 9f) && !PavementRoute.SameLevel(605f, 610f),
                "height band 2 m: ParkingHall03 decks 5 m apart are other levels; unknown = same level");
            Check(PavementRoute.SameLevel(0f, 5f, 0.3f, 1.5f) && !PavementRoute.SameLevel(0f, 5f, 0.9f, 1.5f), "a ramp segment is on the walker's level where it is within the band");
            // AccessCorridor with heights: corridor = car body + margin, unchanged in plan
            TPts flat = T61Drive(float.NaN), same = T61Drive(0.3f), above = T61Drive(5f);
            Check(Math.Abs(AccessCorridor.Clearance(ref flat, 3f, 4f) - AccessCorridor.Clearance(ref same, 3f, 0f, 4f)) < Eps,
                "same level: clearance (car body + margin) identical to the 2-D one");
            Check(AccessCorridor.Clearance(ref above, 0f, 0f, 4f) > 1e6f || float.IsPositiveInfinity(AccessCorridor.Clearance(ref above, 0f, 0f, 4f)), "a corridor on the deck above is no clearance for a walker below");

            // the brief's five unit scenarios (pavement walker at x -5 walking +x across the drive at z 1.75)
            TPts walk = T61Walk(-5f, 0f);
            // 1. a car at 15 m/s on the road, 60 m along its route before the crossing (the previous edge: 1.6.10 never read it)
            bool c1 = PavementRoute.Closes(60f, false, 15f, 15f, true, false, 4.5f, out _);
            TPts d0 = T61Drive(0f);
            var v1 = T61Judge(d0, walk, out float lim1);
            Check(c1 && v1 == AccessCorridor.Verdict.Hold && lim1 > 0f && lim1 < 5f, $"1: car at 15 m/s 60 m back on the road closes the mouth; the walker waits at the EDGE ({lim1:0.00} m ahead, before the span)");
            // 2. a car turning OUT of the building from a lot lane at 11 m/s, 30 m before the crossing
            bool c2 = PavementRoute.Closes(30f, false, 11f, 15f, true, false, 4.5f, out _);
            Check(c2 && T61Judge(d0, walk, out float lim2) == AccessCorridor.Verdict.Hold && lim2 > 0f, "2: car leaving at 11 m/s 30 m back on the lot lane closes it; the walker waits at the edge");
            // 3. two floors: the car's corridor on the deck above never holds the walker below
            Check(T61Judge(above, walk, out _) == AccessCorridor.Verdict.None && T61Judge(T61Drive(float.NaN), walk, out _) == AccessCorridor.Verdict.Hold,
                "3: two floors: the corridor 5 m above never holds the walker (2-D, as 1.6.10, it did)");
            var walkUp = T61Walk(-5f, 5f);
            Check(T61Judge(above, walkUp, out _) == AccessCorridor.Verdict.Hold, "3b: a walker on that deck is still held by it");
            // 4. a slow car far away: outside its own lead (2 m/s, 30 m: lead 8.7 m)
            Check(!PavementRoute.Closes(30f, false, 2f, 15f, true, false, 4.5f, out _) && PavementRoute.Lead(2f, 15f) < 9f, "4: a slow car far away does not close the corridor: the walker goes");
            // 5. a car going straight past the access (its path never takes it)
            Check(!PavementRoute.Closes(10f, false, 15f, 15f, false, false, 4.5f, out _) && !PavementRoute.Closes(0f, false, 0f, 15f, false, true, 4.5f, out _),
                "5: a car going straight past (does not take the access) never closes it: the walker goes");
            // kept: on the crossing = let through (never trapped)
            TPts onSpan = T61Walk(-0.2f, 0f);
            Check(T61Judge(d0, onSpan, out _) == AccessCorridor.Verdict.Inside, "kept: a walker already on the crossing clears it (Inside, never held)");

            // owner ruling 26 Nov (binding; keeps 1.6.3's behaviour): a car STANDING at the access closes it whatever binds it
            // (road traffic, a queue): walkers wait; on the crossing itself a car not standing for walkers leaves it to the game's
            // clamp + the 2 s pass (PeoplePass 0.3.6, as 1.6.10); the 20 s max wait per walker per building unchanged
            Check(PavementRoute.Closes(2f, false, 0f, 15f, true, false, 4.5f, out bool wRoad) && wRoad, "ruling 26 Nov: a car standing 2 m before the crossing for ROAD traffic (blocker not a walker) closes it: walkers wait");
            Check(PavementRoute.Closes(3.9f, false, 0.05f, 15f, true, false, 4.5f, out _) && !PavementRoute.Closes(4.5f, false, 0f, 15f, true, false, 4.5f, out _),
                "ruling 26 Nov: within the wait reach (4 m) only, as 1.6.10");
            Check(PavementRoute.Closes(-2f, false, 0f, 15f, true, true, 4.5f, out bool wB) && wB && !PavementRoute.Closes(-2f, false, 0f, 15f, true, false, 4.5f, out _),
                "on the crossing: closed for a car standing for walkers; for road traffic the game's clamp + 2 s pass decide (as 1.6.10)");
            Check(AccessClear.MaxWaitSeconds == 20f, "20 s max wait per walker per building unchanged");

            // the hold edge is the DRIVE's edge (in + out access lanes side by side: widened spans merged)
            var drv = default(AccessClear.Spans);
            drv.Add(0.40f, 0.52f);
            Check(Math.Abs(PavementRoute.DriveEdge(0.30f, 0.47f, in drv) - 0.40f) < Eps && Math.Abs(PavementRoute.DriveEdge(0.60f, 0.45f, in drv) - 0.52f) < Eps,
                "drive edge: a hold point inside the drive (the far access lane's edge) moves back to the drive's near edge, either direction");
            Check(PavementRoute.DriveEdge(0.30f, 0.38f, in drv) == 0.38f && PavementRoute.DriveEdge(0.45f, 0.48f, in drv) == 0.48f,
                "drive edge: a hold point before the drive, or a walker already in it (never pushed back), unchanged");

            // readout arguments and JSON
            Check(PavementRoute.ParseArgs(null, out bool s0, out long w0, out _) && !s0 && w0 == 0 && PavementRoute.ParseArgs("{}", out s0, out _, out _) && !s0, "readout args: null / {} = read");
            Check(PavementRoute.ParseArgs("{\"walker\":\"123:4\"}", out bool s1, out long w1, out _) && s1 && JunctionWatch.KeyIndex(w1) == 123 && JunctionWatch.KeyVersion(w1) == 4, "readout args: track index:version");
            Check(PavementRoute.ParseArgs("{\"walker\":null}", out bool s2, out long w2, out _) && s2 && w2 == 0 && PavementRoute.ParseArgs("{\"clear\": true}", out bool s3, out _, out _) && s3, "readout args: stop");
            Check(!PavementRoute.ParseArgs("{\"walker\":\"x\"}", out _, out _, out string bad) && bad != null && !PavementRoute.ParseArgs("{\"car\":1}", out _, out _, out _), "readout args: bad input refused with a reason");
            var ro = new PavementRoute.WalkerReadout { Walker = JunctionWatch.Key(7, 1), Lane = JunctionWatch.Key(9, 2), Frame = 160, X = 1f, Y = 2f, Z = 3f, Verdict = "hold", Reason = PavementRoute.Reason.Hold, Held = true, HeldSeconds = 1.25f, LanePrefab = "Pave \"A\"" };
            var cr = new PavementRoute.CorridorRow { Kind = PavementRoute.Kind.PavementRoute, Access = JunctionWatch.Key(11, 1), Car = JunctionWatch.Key(12, 1), Closed = true, Gap = 40f, Speed = 15f, Lead = 71.5f, Eta = 2.67f, Dy = 0.2f, Reason = PavementRoute.Reason.Hold };
            cr.Cars.Add(new PavementRoute.CarRow { Car = JunctionWatch.Key(12, 1), Lane = JunctionWatch.Key(13, 1), Gap = 40f, Speed = 15f, Lead = 71.5f, Eta = float.PositiveInfinity, Dy = float.NaN, Takes = true, Closes = true });
            ro.Corridors.Add(cr);
            string js = ro.Json();
            Check(js.StartsWith("{\"walker\":\"7:1\",\"frame\":160,\"position\":[1,2,3],\"lane\":\"9:2\",\"laneOwner\":\"0:0\"") && js.Contains("\"lanePrefab\":\"Pave \\\"A\\\"\"")
                && js.Contains("\"verdict\":\"hold\",\"reason\":\"hold at the edge\",\"held\":true,\"heldSeconds\":1.25")
                && js.Contains("{\"kind\":\"pavement-route\",\"access\":\"11:1\",\"building\":null,\"closed\":true,\"car\":\"12:1\",\"carLane\":null,\"gap\":40,\"speed\":15,\"lead\":71.5,\"eta\":2.67,\"heightDiff\":0.2")
                && js.Contains("\"cars\":[{\"car\":\"12:1\",\"lane\":\"13:1\",\"gap\":40,\"speed\":15,\"lead\":71.5,\"eta\":null,\"heightDiff\":null,\"takesAccess\":true,\"closes\":true}]"),
                "readout JSON fields (walker, frame, position, lane, verdict, reason, held, corridors[kind, access, building, closed, car, gap, speed, lead, eta, heightDiff, reason, cars[]]): " + js);
            Check(PavementRoute.FromVerdict(AccessCorridor.Verdict.Inside, false, true) == PavementRoute.Reason.StopSpan && PavementRoute.FromVerdict(AccessCorridor.Verdict.Inside, true, false) == PavementRoute.Reason.Blocker
                && PavementRoute.FromVerdict(AccessCorridor.Verdict.Hold, false, false) == PavementRoute.Reason.Hold, "readout reasons from the verdict");

            // counters: the pavement-route split on the log line
            var d = new long[AccessClearCounts.Count];
            d[AccessClearCounts.CorridorHolds] = 9; d[AccessClearCounts.PaveRouteHolds] = 5; d[AccessClearCounts.CorridorEntered] = 2; d[AccessClearCounts.PaveRouteEntered] = 1;
            d[AccessClearCounts.PaveRouteBuilt] = 40; d[AccessClearCounts.PaveRouteLanes] = 300; d[AccessClearCounts.PaveRouteLanesRead] = 120; d[AccessClearCounts.PaveRouteCarsChecked] = 90;
            d[AccessClearCounts.HeightSkips] = 3;
            string tx = AccessClearCounts.Format(d, true);
            Check(tx.Contains("pavement route 5)") && tx.Contains("pavement route 1)") && tx.Contains("pavement route: built 40, holds 5 (lanes 300, lanes read 120, cars checked 90, cap hits 0, fallbacks 0)") && tx.Contains("height skips 3"),
                "log line: holds / entered split adds pavement route; pavement route built, holds and cost; height skips: " + tx);
            Check(AccessClearCounts.Count == 53 && AccessClearCounts.PaveRouteBuilt == 44 && AccessClearCounts.HeightSkips == 52, "53 counters (9 new at the end)");
        }

        // ---------------------------------------------------------------- offline harness: 1.6.10 vs 1.7.0 side by side

        /// <summary>JR-T-061: a car park on a fast road: through traffic both ways at 15 m/s, cars turning in at 15 m/s, cars leaving at 11 m/s on the lot lane, the pavement stream; the access in the middle of a 60 m edge (1.6.10 reads 30 m of road).</summary>
        internal static RouteScene T61FastRoadScene(float every = 14f)
        {
            var sc = new RouteScene { Name = $"car-park mouth on a fast road (in + out every {every:0} s, 15 m/s road, 11 m/s lot lane, pavement 1.5 s)", ZoneAt = LotZone, EdgeBack = 30f };
            sc.Accesses.Add((-1.5f, 1.75f, false));
            sc.Accesses.Add((1.5f, 1.75f, false));
            var inPath = RPath.Of(new[] { (-160f, -1.75f), (-1.5f, -1.75f), (-1.5f, 40f) }, 4f, LotKind);
            var outPath = RPath.Of(new[] { (1.5f, 60f), (1.5f, -1.75f), (160f, -1.75f) }, 4f, LotKind);
            var east = RPath.Of(new[] { (-160f, -1.75f), (160f, -1.75f) }, 1f, (x, z) => 0);
            var west = RPath.Of(new[] { (160f, -5.25f), (-160f, -5.25f) }, 1f, (x, z) => 0);
            int la = outPath.K.FindLastIndex(k => k == 1);
            sc.Cars.Add((inPath, every, 4.5f, 0.95f, -1f, 0f, -1f, 0f, 1, false)); sc.CarSpeeds.Add((15f, 6f));
            sc.Cars.Add((outPath, every, 4.5f, 0.95f, -1f, 0f, outPath.S[la] - 0.3f, 1.5f, 2, false)); sc.CarSpeeds.Add((15f, 11f));
            sc.Cars.Add((east, 6f, 4.5f, 0.95f, -1f, 0f, -1f, 0f, 0, false)); sc.CarSpeeds.Add((15f, 15f));
            sc.Cars.Add((west, 6f, 4.5f, 0.95f, -1f, 0f, -1f, 0f, 0, false)); sc.CarSpeeds.Add((15f, 15f));
            sc.Walkers.Add((Pavement(-60f, 60f), 1.5f, 0f, false));
            return sc;
        }

        /// <summary>JR-T-061: two floors: a deck aisle 5 m above the pavement (its access over the walkers' crossing) and a ground access 20 m on.</summary>
        internal static RouteScene T61TwoFloorScene()
        {
            var sc = new RouteScene { Name = "two floors: deck access 5 m above the pavement crossing + ground access 20 m on", ZoneAt = LotZone, EdgeBack = 30f };
            sc.Accesses.Add((0f, 1.75f, false));    // the deck's (cars at y 5)
            sc.Accesses.Add((20f, 1.75f, false));   // the ground one (cars at y 0)
            var deck = RPath.Of(new[] { (0f, -30f), (0f, 40f) }, 1f, (x, z) => z < 0f ? (byte)2 : z < 6f ? (byte)1 : (byte)2);
            var ground = RPath.Of(new[] { (-120f, -1.75f), (20f, -1.75f), (20f, 40f) }, 4f, LotKind);
            sc.Cars.Add((deck, 8f, 4.5f, 0.95f, -1f, 0f, -1f, 0f, 1, false)); sc.CarSpeeds.Add((8f, 8f)); sc.CarY.Add(5f);
            sc.Cars.Add((ground, 16f, 4.5f, 0.95f, -1f, 0f, -1f, 0f, 2, false)); sc.CarSpeeds.Add((8f, 5f)); sc.CarY.Add(0f);
            sc.Walkers.Add((Pavement(-40f, 40f), 1.5f, 0f, false));
            return sc;
        }

        internal static RouteResult T61Sum(RouteScene sc, int finder, int runs, int seed0 = 6100)
        {
            var parts = new RouteResult[runs];
            Parallel.For(0, runs, new ParallelOptions { MaxDegreeOfParallelism = 6 }, k => parts[k] = RouteRun(sc, seed0 + k, VFixed, 600f, ModeEager, AccessCorridor.MaxRouteBuildsPerFrame, null, finder));
            var sum = new RouteResult();
            foreach (var p in parts) sum.Add(p);
            return sum;
        }

        internal static string T61Row(RouteResult r) =>
            $"entered occupied {r.EnteredAll} (mouth {r.Entered[0]}, lot {r.Entered[1]}; after a max-wait release {r.EnteredReleased}) | holds {r.Holds[0] + r.Holds[1] + r.Holds[2]} | stop-span free {r.StopSpanFree:0}"
            + $" | car-steps held {r.CarHeldSteps} | walker wait max {r.WalkerWaitMax:0.0} s | hold max {r.HoldMax:0.0} s (over {HoldBound:0.0} s: {r.HeldOverBound}) | max-wait releases {r.MaxWaits}"
            + $" | cars through {r.Cars} | walkers through {r.WalkersDone:0} | held inside {r.Trapped} | into a moving car {r.InBody}"
            + $" | per update: mouth builds {r.MouthCalls / Math.Max(1.0, r.Steps):0.00} (closed {r.MouthClosed / Math.Max(1.0, r.Steps):0.00}), cars checked {r.CarsChecked / Math.Max(1.0, r.Steps):0.00}";

        private static void JrT061SceneTests()
        {
            const int Runs = 10;
            var scenes = new (string Key, RouteScene Scene)[]
            {
                ("fast-road", T61FastRoadScene()),
                ("fast-road-30", T61FastRoadScene(30f)),
                ("school-gate", SchoolGateWithEdge(SchoolGateScene("school gate (cars every 20 s, half out, road give-way 3 s, pavement 1.5 s, gate 4 s)", 20f, 0.5f, 3f, 1.5f, 4f, 0f))),
                ("two-floors", T61TwoFloorScene()),
                ("lot-aisle", SchoolGateWithEdge(LotAisleScene(3f, 3f, 1.5f, 0f, "lot aisle crossing (cars 3 s, crossers 3 s, pavement 1.5 s)"))),
            };
            var results = new Dictionary<string, (RouteResult A, RouteResult B)>();
            foreach (var (key, sc) in scenes)
            {
                RouteResult a = T61Sum(sc, F1610, Runs), b = T61Sum(sc, F170, Runs);
                results[key] = (a, b);
                Console.WriteLine($"  NUMBERS JR-T-061 {sc.Name} [{Runs} x 600 s] 1.6.10: " + T61Row(a));
                Console.WriteLine($"  NUMBERS JR-T-061 {sc.Name} [{Runs} x 600 s] 1.7.0 : " + T61Row(b));
                // kept for every scene and both versions: never held inside a car's path, never stepped into a moving car, bounded holds
                Check(a.Trapped == 0 && b.Trapped == 0 && b.HeldOverBound == 0 && b.HoldMax <= HoldBound + 1e-3f, $"{key}: never held inside, holds within {HoldBound:0.0} s (1.7.0)");
                Check(b.InBody <= a.InBody, $"{key}: 1.7.0 walkers step into a moving car body no more often than 1.6.10 ({a.InBody} -> {b.InBody})");
            }
            foreach (var k in new[] { "fast-road", "fast-road-30" })
            {
                var (fa, fb) = results[k];
                // closed early enough (route lead) and for as long as the car's body spans the crossing (pulling out / in): fewer
                // walkers step into an occupied mouth. Stop-span free (walker-updates let on because the car stands for them) is
                // counted only while a mouth is closed, so it grows with the longer closures: reported, not judged
                Check(fb.EnteredAll < fa.EnteredAll && fb.EnteredAll - fb.EnteredReleased < fa.EnteredAll - fa.EnteredReleased, $"{k}: fewer walkers enter an occupied mouth ({fa.EnteredAll} -> {fb.EnteredAll}; not after a release {fa.EnteredAll - fa.EnteredReleased} -> {fb.EnteredAll - fb.EnteredReleased})");
                Check(fb.Cars >= fa.Cars * 0.97, $"{k}: car throughput kept ({fa.Cars} -> {fb.Cars})");
            }
            var (ga, gb) = results["school-gate"];
            Check(gb.EnteredAll < ga.EnteredAll && gb.MaxWaits <= ga.MaxWaits + 5 && gb.WalkerWaitMax <= HoldBound, $"school gate: fewer walkers enter an occupied mouth ({ga.EnteredAll} -> {gb.EnteredAll}), max-wait releases {ga.MaxWaits} -> {gb.MaxWaits}, wait max {gb.WalkerWaitMax:0.0} s");
            var (la, lb) = results["lot-aisle"];
            // saturated aisle (a car every 3 s): entries are almost all after the kept 20 s release in both versions
            Check(lb.EnteredAll <= la.EnteredAll * 1.06 && lb.EnteredAll - lb.EnteredReleased <= la.EnteredAll - la.EnteredReleased + 60, $"lot aisle (saturated): entries within 6% ({la.EnteredAll} -> {lb.EnteredAll}; not after a release {la.EnteredAll - la.EnteredReleased} -> {lb.EnteredAll - lb.EnteredReleased})");
            var (ta, tb) = results["two-floors"];
            Check(tb.Holds[0] + tb.Holds[1] < ta.Holds[0] + ta.Holds[1] && tb.EnteredAll <= ta.EnteredAll, $"two floors: the deck above no longer holds walkers below (holds {ta.Holds[0] + ta.Holds[1]} -> {tb.Holds[0] + tb.Holds[1]}), entries not worse");
        }

        private static RouteScene SchoolGateWithEdge(RouteScene sc) { sc.EdgeBack = 30f; return sc; }

        // ---------------------------------------------------------------- repo pins

        private static void JrT061RepoTests()
        {
            string root = RepoRoot();
            string sys = T59Flat(File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs")));
            string core = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "PavementRoute.cs"));
            string api = File.ReadAllText(Path.Combine(root, "JunctionRules", "Api", "JunctionRulesApi.cs"));
            Check(!core.Contains("using Unity") && !core.Contains("unsafe"), "Core PavementRoute: pure C#, no Unity");
            Check(sys.Contains("if (m_LaneData.TryGetComponent(access, out Lane al2)) RouteLanesOf(access, in al2, lo * ac.m_Length, ref s);") && sys.Contains("public FixedList512Bytes<RouteLane> Route;"),
                "per access: the pavement route lanes are part of the cached mouth static (built on a static miss only, JR-T-059 invalidation)");
            int iF = sys.IndexOf("public bool FindCorridorCar(Entity access, in MouthStatic s", StringComparison.Ordinal);
            int iE = sys.IndexOf("public LaneAccs LaneAccessList(", StringComparison.Ordinal);
            string fc = iF > 0 && iE > iF ? sys.Substring(iF, iE - iF) : "";
            int iFb = fc.IndexOf("private bool FindFallback(", StringComparison.Ordinal);
            string main = iFb > 0 ? fc.Substring(0, iFb) : "";
            Check(main.Length > 0 && main.Contains("m_LaneObjects.TryGetBuffer(rl.Lane, out DynamicBuffer<LaneObject> ro)") && !main.Contains("m_MovingTree") && main.Contains("if (s.Route.Length == 0)"),
                "per access, no moving-tree search: the access lane's and its route lanes' LaneObjects (the 10 m box only when no route lane resolved)");
            Check(main.Contains("if (m_ParkedCarData.HasComponent(e) || !Candidate(e, out CarData data, out float front, out float back)) continue;") && main.Contains("if (carsChecked >= PavementRoute.MaxCarsChecked) { capped = true; break; }")
                && sys.Contains("if (s.Route.Length >= PavementRoute.MaxLanes) return false;") && sys.Contains("if (scans >= PavementRoute.MaxOwnerScans) { capped = true; return; }"),
                "bounded: parked cars never candidates, caps on cars per corridor, lanes per access and owners scanned");
            Check(main.Contains("bool closes = takes && PavementRoute.Closes(gap, false, speed, data.m_Braking, true, WalkerBound(e), front - back, out waiting);") && sys.Contains("public bool TakesRoute(Entity car, Entity access)"),
                "a route car closes only when its own lanes / path take the access (straight past: never), with its own braking (per class)");
            Check(sys.Contains("if (!PavementRoute.SameLevel(t.m_Position.y, point.y)) { Add(AccessClearCounts.HeightSkips, 1); continue; }") && sys.Split("PavementRoute.SameLevel(").Length - 1 == 3 && sys.Contains("if (!PavementRoute.SameLevel(t.m_Position.y, my)) continue;")
                && sys.Contains("r.Add(new float4(t.m_Position.xz, 0f, tp), t.m_Position.y);") && sys.Contains("public void Add(float3 q) { P.Add(new float3(q.xz, 0f)); Ys.Add(q.y); }"),
                "height band everywhere corridors are judged: corridor and walker route points carry heights (mouth, route, pavement route), the box feeders (fallback, B2) filtered");
            Check(sys.Contains("if (FindPullingOut(access, in s, ref found, track, ref why)) return true;") && sys.Contains("ScanStarting(eo, al.m_EndNode, access, ref s);") && sys.Contains("public FixedList128Bytes<RouteLane> Next;"),
                "per access: the lanes the access lane leads onto are static (cached); a car pulling out / in keeps the mouth closed while its body spans the crossing");
            Check(sys.Contains("j.Limit = PavementRoute.DriveEdge(tp, j.Limit, in drives.Spans);"), "held at the drive's edge (never on the other access lane of the same drive)");
            Check(sys.Contains("if (cj.Pave != 0) m_B.Add(AccessClearCounts.PaveRouteHolds, 1);") || sys.Contains("if (cj.Pave != 0) Add(AccessClearCounts.PaveRouteHolds, 1);"), "pavement-route holds counted");
            // the readout: opt-in, bounded, read-only
            Check(sys.Contains("if (m_WhyWalker != Entity.Null && entities[i] == m_WhyWalker) WhyStart(lanes[i], transforms[i]);") && sys.Contains("if (track && m_Plans[slot].Person == m_WhyWalker)")
                && sys.Contains("m_Track = whyWalker != Entity.Null") && sys.Contains("public static string WhyWalkerJson(string argsJson, out string bad)") && sys.Contains("m_Last.Complete();"),
                "walker readout: one tracked walker (no work when none), keys in KEYS, car rows in BUILD, corridors in JUDGE, verdict in APPLY; the API completes the last update before reading");
            Check(api.Contains("public static string WhyWalker(string argsJson) => Run(\"why_walker\", argsJson, WhyWalkerCore);"), "API: JunctionRulesApi.WhyWalker (why_walker), main thread, JSON in / out");
            // not this job's files (the sight coder's)
            Check(!sys.Contains("SightLine"), "the sight tier files are not touched by the access rule");
        }
    }
}
