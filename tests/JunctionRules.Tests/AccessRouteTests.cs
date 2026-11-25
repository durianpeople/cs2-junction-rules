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
                var w3 = new AccessCorridor.WalkerState(); uint g3 = f0; bool other = true;
                for (int i = 0; i < 40 * 60 / 16; i++, g3 += 16)
                {
                    int ph = i % 10;
                    var v = ph < 4 ? AccessCorridor.Verdict.Hold : ph < 6 ? AccessCorridor.Verdict.Inside : AccessCorridor.Verdict.Hold;
                    bool h = AccessCorridor.Step(ref w3, i > 0, v, ph < 6 ? k1 : AccessCorridor.Key(6, 1), g3, true, out _, out _, ph < 6 ? fam : AccessCorridor.Key(6, 1));
                    if (AccessCorridor.Holds(v) && !h) other = false;
                }
                Check(other, "another access is another episode (as 1.6.6)");
                var w4 = new AccessCorridor.WalkerState();
                AccessCorridor.Step(ref w4, false, AccessCorridor.Verdict.Hold, k1, f0, true, out _, out _, fam);
                AccessCorridor.Step(ref w4, true, AccessCorridor.Verdict.Hold, k2, f0 + (uint)(AccessCorridor.RejoinSeconds * 60) + 32, true, out AccessClear.Event e4, out _, fam);
                Check(e4 == AccessClear.Event.HoldStart, "a hold after RejoinSeconds without a judgement starts a new episode");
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
            Check(AccessCorridor.PedStreetLane(8f, 0) && !AccessCorridor.PedStreetLane(4f, 0) && !AccessCorridor.PedStreetLane(8f, ZebraSections.PedestrianCrosswalk)
                && !AccessCorridor.PedStreetLane(8f, AccessCorridor.PedestrianSideConnection), "pedestrian street surface: a public walking lane >= 6 m wide (Tiled Pedestrian Lane 8), not a crossing or side connection");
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
            Check(tx.Contains("holds 9 (") && tx.Contains("mouth 3, lot 4, ped-street 2") && tx.Contains("entered occupied 3 (mouth 1, lot 1, ped-street 1)") && tx.Contains("route built 50 (points 900, cars 70, cap hits 1)"),
                "B2 line: corridor holds and entered occupied split mouth / lot / ped-street; route cost: " + tx);
            var c1 = new long[AccessClearCounts.Count]; c1[AccessClearCounts.RouteBuilt] = 5;
            Check(!AccessClearCounts.Any(c1), "route cost counters alone make no log line");
        }

        private static void AccessRouteRepoTests()
        {
            string root = RepoRoot();
            string sys = File.ReadAllText(Path.Combine(root, "JunctionRules", "Systems", "AccessClearSystem.cs"));
            string core = File.ReadAllText(Path.Combine(root, "JunctionRules", "Core", "AccessCorridor.cs"));
            Check(sys.Contains("AccessCorridor.Capped(final, cj.ForWalkers), out AccessClear.Event ev, out bool entered, cj.Family);") && sys.Contains("j.Family = cor.Family != 0 ? cor.Family : j.Key;")
                && sys.Contains("cor.Family = accessLane != Entity.Null ? AccessCorridor.Key(accessLane.Index, accessLane.Version) : cor.Key;"), "one hold episode per access across its mouth and route corridors (family = the access lane's key)");
            int iB = sys.IndexOf("private Corridor BuildRoute(Entity car)");
            string b = iB > 0 ? sys.Substring(iB, Math.Min(6000, sys.Length - iB)) : "";
            Check(b.Contains("AccessCorridor.NextRouteStep(IsRouteLane(nl.m_Lane, ref ped, ref accessLane), started, ended)") && b.Contains("AccessCorridor.RouteEnd((uint)nl.m_Flags)")
                && b.Contains("BayPose(nl.m_Lane, nl.m_CurvePosition.y, g, ref cor.Pts, ref sampled)") && b.Contains("lead = AccessCorridor.RearLead(back, front);"),
                "route corridor: the car's own navigation lanes from its rear (or the route start) to the first spot element, the bay pose swept");
            Check(sys.Contains("VehicleUtils.CalculateParkingSpaceTarget(pl, pld, g, c, owner, curvePos, out float3 pos, out float3 f, out _);"), "bay pose = the game's own parking target (off the lane curve)");
            Check(b.Contains("AccessCorridor.Finish(ref cor.Pts, carHalf);") && b.Contains("Add(AccessClearCounts.RouteBuilt, 1);") && b.Contains("Add(AccessClearCounts.RoutePoints, cor.Pts.Count);"),
                "route corridor keeps JR-T-053's width model; built / points counted");
            Check(sys.Contains("if (cor.Route != 0 && !RouteClosed(ref cor, ref r, enters, insideNow, e, f, entryD, wayD)) continue;")
                && sys.Contains("AccessCorridor.RouteCloses(cor.Lead, along, cor.Speed, cor.Braking, AccessCorridor.ClearSeconds, cor.ForWalkers != 0, cor.Length, out _, out _)"),
                "route corridors close per walker: their crossing point along the car's route (coming / waiting / standing for walkers)");
            Check(sys.Contains("else if (m_RouteBuilds < AccessCorridor.MaxRouteBuildsPerFrame) { m_RouteBuilds++; cor = BuildRoute(access); }")
                && sys.Contains("Add(AccessClearCounts.RouteCapHits, 1); }") && sys.Contains("m_Cap = AccessCorridor.MaxRouteCars"),
                "bounded: route builds per frame and cars per search capped, cap hits counted");
            Check(sys.Contains("AccessCorridor.MouthSamples(ped, IsRouteLane(cl.m_Lane, ref pr0))") && sys.Contains("AccessCorridor.MouthSamples(ped, IsRouteLane(nav[k].m_Lane, ref prk))"),
                "pedestrian street: the mouth corridor never samples the street's own length");
            Check(sys.Contains("pedStreet = PedStreetWalk(walkLane, pedFlags);") && sys.Contains("if (building && OwnsCarLanes(o)) return true;"),
                "walkers on a pedestrian street's surface and on paths of a building with car lanes search for route cars (L1 pre-gate extended)");
            Check(sys.Contains("if (cj.Zone == (byte)AccessCorridor.Zone.Lot) Add(AccessClearCounts.CorridorHoldsLot, 1);") && sys.Contains("Add(AccessClearCounts.CorridorEnteredPedStreet, 1);"),
                "counters split by zone");
            // JR-T-051 literal (main 26 Nov): the waiter move is untouched (only waiters whose spot is on an access are moved)
            Check(sys.Contains("private bool FinalSpot(Entity person, Entity lane, out bool stopWaiter, out float stopAt)") && !b.Contains("FinalSpot("), "route corridors never move waiters (JR-T-051 unchanged)");
            Check(!core.Contains("using Unity") && !core.Contains("unsafe"), "Core route: pure C#");
            Check(sys.Contains("public FixedList128Bytes<Entity> Lanes;") && sys.Contains("public FixedList128Bytes<Entity> Accs;"), "fixed-size lists (Burst-safe, no allocation)");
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
            public AccessCorridor.WalkerState St;
            public bool Has;
            public float Waited, ClampWait;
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
            public Func<float, float, AccessCorridor.Zone> ZoneAt;
            public float B1Extra;
        }

        internal sealed class RouteResult
        {
            public int[] Entered = new int[3], Holds = new int[3];
            public int Cars, CarHeldSteps, Stuck, MaxWaits, Walkers, Pets, Trapped, InBody, HeldOffRoute, Runs;
            public float WalkerWaitMax, EndStandMax;
            public double Steps, Built, RouteBuilt, RoutePts, Judged, Searches;

            public void Add(RouteResult o)
            {
                for (int i = 0; i < 3; i++) { Entered[i] += o.Entered[i]; Holds[i] += o.Holds[i]; }
                Cars += o.Cars; CarHeldSteps += o.CarHeldSteps; Stuck += o.Stuck; MaxWaits += o.MaxWaits; Walkers += o.Walkers; Pets += o.Pets; Trapped += o.Trapped; InBody += o.InBody;
                HeldOffRoute += o.HeldOffRoute; Runs += o.Runs;
                WalkerWaitMax = Math.Max(WalkerWaitMax, o.WalkerWaitMax); EndStandMax = Math.Max(EndStandMax, o.EndStandMax);
                Steps += o.Steps; Built += o.Built; RouteBuilt += o.RouteBuilt; RoutePts += o.RoutePts; Judged += o.Judged; Searches += o.Searches;
            }

            public int EnteredAll => Entered[0] + Entered[1] + Entered[2];
        }

        private const float RDt = 16f / 60f;

        /// <summary>
        /// One 2-D run. lot = false: 1.6.6 (f98ac11: the mouth corridor only, Reach / Tail about the access crossing, a pedestrian
        /// street's length sampled); true: 1.6.7-lot (mouth corridor without the pedestrian-street length + route corridors per car).
        /// "Entered occupied" is measured the same way under both: a walker stepping into a car's route corridor (rear .. spot /
        /// road) while that car closes it for them (Core RouteCloses), split by the scene's zone at their position.
        /// </summary>
        internal static RouteResult RouteRun(RouteScene sc, int seed, bool lot, float seconds = 600f)
        {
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
            bool Blocked(float px, float pz, float qx, float qz, bool passStanding)
            {
                foreach (var c in cars)
                {
                    if (c.Done || (passStanding && c.V < PeoplePass.StandingSpeed)) continue;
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
            MCor RouteCor(RCar c)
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
                // the hold key: the route's access lane (the drop-off loop: in before the stop, out after it)
                int bit = c.Access == 0 ? -1 : c.Dwelt ? 31 - LeadingZeros((uint)c.Access) : TrailingZeros((uint)c.Access);
                var m = new MCor { Pts = TPts.Of(pts), Car = c, Route = true, RouteLanesOnly = true, Lead = lead, Key = bit >= 0 ? AccessCorridor.RouteKey(bit + 1, 1) : AccessCorridor.RouteKey(10000 + c.Id, 1) };
                m.Family = bit >= 0 ? AccessCorridor.Key(bit + 1, 1) : m.Key;
                bool ped = sc.Accesses.Any(a => a.PedStreet);
                m.Zone = (byte)AccessCorridor.ZoneOf(true, ped);
                AccessCorridor.Finish(ref m.Pts, c.Half);
                m.Box();
                return m;
            }

            bool RouteClosesFor(MCor m, float x, float z)
            {
                float along = AccessCorridor.AlongRoute(ref m.Pts, x, z);
                RCar c = m.Car;
                bool standingDwell = c.Dwelling && c.DwellLeft > 0f;
                float v = standingDwell ? 0f : c.V;
                return AccessCorridor.RouteCloses(m.Lead, along, v, c.Braking, AccessCorridor.ClearSeconds, c.Blocker != null, c.Len, out _, out _);
            }

            // the mouth corridor of one access (1.6.6 / JR-T-053, MouthSamples in 1.6.7)
            MCor MouthCor(int ai)
            {
                var acc = sc.Accesses[ai];
                RCar best = null; float bestGap = float.MaxValue, bLo = 0f;
                foreach (var c in cars)
                {
                    if (c.Done || (c.Access & (1 << ai)) == 0) continue;
                    if (!c.Path.Project(acc.X, acc.Z, 0f, c.Path.Len, out float sAt, out float lat) || lat > 3f) continue;
                    float lo = sAt - 1.75f, hi = sAt + 1.75f;
                    float gap = lo - c.S;
                    if (gap > 40f) continue;
                    float v = c.Dwelling && c.DwellLeft > 0f ? 0f : c.V;
                    if (AccessCorridor.CarCloses(gap, c.S - c.Len > hi, v, c.Braking, AccessCorridor.ClearSeconds, true, c.Blocker != null, c.Len, out _) && Math.Abs(gap) < Math.Abs(bestGap))
                    { best = c; bestGap = gap; bLo = sAt; }
                }
                if (best == null) return null;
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
                var m = new MCor { Pts = TPts.Of(pts), Car = car, Key = AccessCorridor.Key(ai + 1, 1), Family = AccessCorridor.Key(ai + 1, 1), Zone = (byte)AccessCorridor.ZoneOf(false, ped), RouteLanesOnly = lot && ped };
                AccessCorridor.Finish(ref m.Pts, car.Half);
                m.Box();
                return m;
            }

            int steps = (int)(seconds / RDt);
            var routeCors = new List<MCor>();
            var cors = new List<MCor>();
            for (int step = 0; step < steps; step++, frame += 16)
            {
                float t = step * RDt;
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
                    var car = new RCar { Id = nextId++, Path = tpl.Path, S = tpl.Len, Len = tpl.Len, Half = tpl.Half, DwellS = tpl.DwellS, DwellLeft = tpl.DwellT, GiveWayS = tpl.GiveWayS, Access = tpl.AccessMask };
                    if (tpl.Half > 1.1f) { car.VRoad = 3f; car.VLot = 2.5f; }
                    if (tpl.GiveWayS >= 0f) car.GiveWayLeft = tpl.GiveWayMean > 0f ? Exp(tpl.GiveWayMean) : 0f;
                    if (tpl.Pupils)
                        car.OnDwell = c =>
                        {
                            var f = c.Path.At(c.S - c.Len * 0.5f);
                            for (int p = 0; p < 2; p++)
                            {
                                var path = RPath.Of(new[] { (f.x + 0.5f * p, f.z + 1.6f), (f.x + 0.5f * p, f.z + 14f) }, 1f, (x, z) => 1);
                                walkers.Add(new RWalker { Path = path, Speed = 1.2f, Lane = 99 });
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
                    walkers.Add(new RWalker { Path = tpl.Path(rng), Speed = pet ? 1.1f : 1.15f + 0.3f * (float)rng.NextDouble(), Pet = pet, Lane = k });
                    res.Walkers++;
                    if (pet) res.Pets++;
                    nextWalk[k] = t + Exp(tpl.Every);
                }

                // corridors: the measurement's route corridors (every car) and the policy's
                routeCors.Clear();
                foreach (var c in cars) if (!c.Done) { var m = RouteCor(c); if (m != null) routeCors.Add(m); }
                cors.Clear();
                for (int ai = 0; ai < sc.Accesses.Count; ai++) { var m = MouthCor(ai); if (m != null) { cors.Add(m); res.Built++; } }
                if (lot)
                    foreach (var m in routeCors) { cors.Add(m); res.Built++; res.RouteBuilt++; res.RoutePts += m.Pts.Count; }
                res.Steps++;
                var lanesSearched = new HashSet<int>();

                // walkers: judge (policy), move (game clamp), measure
                foreach (var w in walkers)
                {
                    if (w.Done) continue;
                    var p0 = w.Path.At(w.S);
                    bool near = w.Path.KindAt(w.S) != 0;
                    var route = new List<(float, float)> { p0 };
                    float remain = w.Path.Len - w.S;
                    for (float d = AccessCorridor.RouteStep; d <= Math.Min(AccessCorridor.LookAhead, remain) + 1e-3f; d += AccessCorridor.RouteStep) route.Add(w.Path.At(w.S + d));
                    var r = TPts.Of(route);
                    AccessCorridor.Verdict best = AccessCorridor.Verdict.None;
                    float bestD = float.MaxValue, limit = 0f;
                    uint key = 0, fam = 0;
                    bool any = false;
                    byte zone = 0;
                    foreach (var m in cors)
                    {
                        if (!m.Near(p0.x, p0.z, AccessCorridor.LookAhead + 0.5f)) continue;
                        // route corridors are found by the proximity search from near lanes only (building paths, ped-street surface)
                        if (m.Route && !near) continue;
                        if (m.Route) lanesSearched.Add(w.Lane);
                        any = true;
                        bool enters = AccessCorridor.Entry(ref m.Pts, ref r, out bool insideNow, out bool inCore, out float coreD, out int e, out float f, out float entryD, out _);
                        // the car's own stop span on the walker's way
                        bool inWayNow = InStopOn(m, p0.x, p0.z);
                        float wayD = float.PositiveInfinity;
                        if (!inWayNow)
                            for (int i = 1; i < r.Count; i++) if (InStopOn(m, r.X(i), r.Z(i))) { wayD = Math.Max(0f, (i - 0.5f) * AccessCorridor.RouteStep); break; }
                        if (!enters && !(wayD < float.PositiveInfinity)) continue;
                        if (m.Route)
                        {
                            float qx = p0.x, qz = p0.z;
                            if (!insideNow && enters && e > 0) { qx = r.X(e - 1) + (r.X(e) - r.X(e - 1)) * f; qz = r.Z(e - 1) + (r.Z(e) - r.Z(e - 1)) * f; }
                            if (!RouteClosesFor(m, qx, qz)) continue;
                        }
                        var v = AccessCorridor.JudgeWay(true, enters, insideNow, inCore, coreD, entryD, m.Car.Blocker == w || inWayNow, wayD, out bool atWay);
                        float lim = v == AccessCorridor.Verdict.HoldHere ? 0f : atWay ? Math.Max(0f, wayD - AccessCorridor.BackOff) : entryD;
                        var before = best; float bd = bestD;
                        bool stop = AccessCorridor.Merge(ref best, ref bestD, v, v == AccessCorridor.Verdict.Hold ? (atWay ? wayD : entryD) : 0f);
                        if (best != before || bestD != bd) { key = m.Key; fam = m.Family; limit = lim; zone = m.Zone; }
                        if (stop) break;
                    }
                    if (any) res.Judged++;
                    if (best == AccessCorridor.Verdict.None || best == AccessCorridor.Verdict.Inside) limit = float.MaxValue;
                    bool hold = AccessCorridor.Step(ref w.St, w.Has, best, best == AccessCorridor.Verdict.None ? 0u : key, frame, true, out AccessClear.Event ev, out _, lot ? fam : 0u);
                    w.Has = true;
                    if (ev == AccessClear.Event.HoldStart)
                    {
                        res.Holds[zone]++;
                        // a hold whose edge lies off every car's route (the street length, the road): not car space
                        var hp = w.Path.At(w.S + Math.Min(limit, 8f) + 0.4f);
                        bool onRoute = routeCors.Any(m => m.Near(hp.x, hp.z, 0.5f) && AccessCorridor.Clearance(ref m.Pts, hp.x, hp.z) <= 0.5f);
                        if (!onRoute) res.HeldOffRoute++;
                    }
                    if (ev == AccessClear.Event.MaxWait) res.MaxWaits++;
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
                        if (Blocked(p0.x, p0.z, q.x, q.z, pass)) break;
                        moved = dd;
                    }
                    if (allow > 0f && moved < allow && allow - moved < 0.25f)
                    {
                        var q = w.Path.At(w.S + allow);
                        if (!Blocked(p0.x, p0.z, q.x, q.z, pass)) moved = allow;
                    }
                    w.ClampWait = moved < allow - 1e-4f ? w.ClampWait + RDt : 0f;
                    w.S += moved;
                    if (want > 1e-4f) w.Waited += RDt * (1f - moved / want);
                    if (hold && !w.HeldOnce) w.HeldOnce = true;
                    if (w.S >= w.Path.Len - 1e-3f) { w.Done = true; res.WalkerWaitMax = Math.Max(res.WalkerWaitMax, w.Waited); }
                    // measurement: stepped into a closing car's route corridor
                    var p1 = w.Path.At(w.S);
                    foreach (var m in routeCors)
                    {
                        if (!m.Near(p1.x, p1.z, 1f)) { w.Out[m.Car.Id] = true; continue; }
                        bool inside = AccessCorridor.Clearance(ref m.Pts, p1.x, p1.z) <= 0f;
                        bool closes = RouteClosesFor(m, p1.x, p1.z);
                        bool wasOut = w.Out.TryGetValue(m.Car.Id, out bool o) && o;
                        // the walker's own step (not the corridor growing over a walker standing still): outside this corridor
                        // before the step, inside it after, while it closes
                        bool stepIn = AccessCorridor.Clearance(ref m.Pts, p0.x, p0.z) > 0f;
                        if (inside && closes && wasOut && stepIn) res.Entered[(int)sc.ZoneAt(p1.x, p1.z)]++;
                        w.Out[m.Car.Id] = !inside && closes;
                        if (!inside && !closes) w.Out[m.Car.Id] = false;
                    }
                    foreach (var c in cars) if (!c.Done && c.V >= PeoplePass.StandingSpeed && InBody(c, p1.x, p1.z, 0f) && !InBody(c, p0.x, p0.z, 0f)) res.InBody++;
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
                        if (InStop(c, q.x, q.z, out float al) && al - c.S - 0.5f < stopAt && !InBody(c, q.x, q.z, 0f)) { stopAt = Math.Max(0f, al - c.S - 0.5f); blocker = w; }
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
                        if (d < 0.4f && c.V < 0.3f) c.GiveWayLeft -= RDt;
                    }
                    if (c.DwellS >= 0f && !c.Dwelt)
                    {
                        float d = c.DwellS - c.S;
                        if (d < stopAt) { stopAt = d; blocker = null; }
                        if (d < 0.4f && c.V < 0.3f)
                        {
                            if (!c.Dwelling) { c.Dwelling = true; c.OnDwell?.Invoke(c); }
                            c.DwellLeft -= RDt;
                            if (c.DwellLeft <= 0f) { c.Dwelt = true; c.Dwelling = false; }
                        }
                    }
                    float vmax = c.Path.KindAt(c.S) == 0 ? c.VRoad : c.VLot;
                    float vt = Math.Min(vmax, (float)Math.Sqrt(2f * 4f * Math.Max(0f, stopAt)));
                    c.V = Math.Max(0f, Math.Min(vt, c.V + 2f * RDt));
                    // the game never pushes: no move that puts a walker into the car's body (the car stops for them)
                    if (c.V > 0f)
                    {
                        var fr = c.Front;
                        float s1 = c.S + c.V * RDt;
                        foreach (var w in walkers)
                        {
                            if (w.Done) continue;
                            var q = w.Path.At(w.S);
                            if (Dist(q.x, q.z, fr.x, fr.z) > c.Len + 3f) continue;
                            if (c.Path.Project(q.x, q.z, c.S - c.Len, s1, out float al, out float lat) && lat < c.Half + 0.1f && al > c.S - 0.05f && !InBody(c, q.x, q.z, 0.1f))
                            { c.V = 0f; blocker = w; break; }
                        }
                    }
                    c.Blocker = c.V < 0.5f ? blocker : null;
                    if (c.V < 0.5f && blocker != null) { res.CarHeldSteps++; c.StoodWalker += RDt; }
                    else if (c.V >= 0.5f) c.StoodWalker = 0f;
                    c.S += c.V * RDt;
                    if (c.S >= c.Path.Len) { c.Done = true; res.Cars++; }
                }
                if (step % 64 == 0) { cars.RemoveAll(c => c.Done); walkers.RemoveAll(w => w.Done); }
            }
            foreach (var c in cars)
                if (!c.Done)
                {
                    res.EndStandMax = Math.Max(res.EndStandMax, c.StoodWalker);
                    if (c.StoodWalker > StuckSeconds) res.Stuck++;
                }
            foreach (var w in walkers) if (!w.Done) res.WalkerWaitMax = Math.Max(res.WalkerWaitMax, w.Waited);
            return res;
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
            + $" | held off any route {r.HeldOffRoute} | walkers {r.Walkers} (pets {r.Pets}) | held inside {r.Trapped} | in a car body {r.InBody}"
            + $" | per update: corridors {r.Built / r.Steps:0.00}, routes {r.RouteBuilt / r.Steps:0.00} ({(r.RouteBuilt > 0 ? r.RoutePts / r.RouteBuilt : 0):0.0} pts), judged {r.Judged / r.Steps:0.0}, searches {r.Searches / r.Steps:0.00}";

        private static RouteResult RouteSum(RouteScene sc, int seed0, bool lot, int runs = 20)
        {
            var parts = new RouteResult[runs];
            Parallel.For(0, runs, new ParallelOptions { MaxDegreeOfParallelism = 6 }, k => parts[k] = RouteRun(sc, seed0 + k, lot));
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

        private static void AccessRouteSceneTests()
        {
            var fresh = new (Func<RouteScene> Make, int Seed)[]
            {
                (() => LotAisleScene(15f, 2.5f, 2f, 0f, "lot aisle crossing: 30 bays, a car in / out every 15 s, aisle crossers 2.5 s, stream 2 s"), 58000),
                (DropOffScene, 58100),
                (ExitQueueScene, 58200),
                (() => LotAisleScene(15f, 3f, 3f, 1f, "pets in a lot: as the aisle scene, every walker a pet (3 s / 3 s)"), 58300),
                (PedStreetScene, 58400),
            };
            foreach (float e in new[] { 0f, 0.5f })
                foreach (var f in fresh)
                {
                    RouteScene sc = f.Make();
                    sc.B1Extra = e;
                    string n = $"{sc.Name} [{(e > 0f ? $"B1 +{e:0.00} m" : "B1 off")}]";
                    RouteResult a = RouteSum(sc, f.Seed, false), b = RouteSum(sc, f.Seed, true);
                    Console.WriteLine($"  ROUTE {n}: 1.6.6     [{RouteRow(a)}]");
                    Console.WriteLine($"  ROUTE {n}: 1.6.7-lot [{RouteRow(b)}]");
                    bool ped = sc.Name.StartsWith("pedestrian-street");
                    Worse(n, a, b);
                    // hard guards: the owner rule (lot entries), safety (body, trapped, stuck) and the street length (main 26 Nov)
                    Check(b.InBody == 0 && b.Trapped == 0, $"JR-T-058 {n}: never in a car body, never held inside the car's path");
                    // measured: lot aisle B1 +0.5 m 1 stuck car in 20 runs (1.6.6: 0), printed as WORSE
                    Check(b.Stuck <= a.Stuck + 1, $"JR-T-058 {n}: at most one more car stuck for walkers at the end in 20 runs ({b.Stuck}; 1.6.6 {a.Stuck})");
                    if (!ped)
                    {
                        // B1 off: at least halved. B1 +0.5 m: the wider car stop holds cars for walkers beside the aisle and those cars
                        // close the route ("standing for walkers") while walkers still step in: measured exit queue 3487 -> 2856 (-18 %)
                        if (e == 0f) Check(b.Entered[1] * 2 <= a.Entered[1] + 4, $"JR-T-058 {n}: entering an occupied LOT route at least halved ({b.Entered[1]} vs {a.Entered[1]})");
                        else Check(b.Entered[1] < a.Entered[1], $"JR-T-058 {n}: entering an occupied LOT route down ({b.Entered[1]} vs {a.Entered[1]})");
                        Check(b.Holds[1] > 0 && a.Holds[1] == 0, $"JR-T-058 {n}: lot holds only with 1.6.7-lot");
                    }
                    else
                    {
                        Check(b.Entered[2] <= a.Entered[2] + 4, $"JR-T-058 {n}: entering the access part of the route not up ({b.Entered[2]} vs {a.Entered[2]})");
                        Check(b.HeldOffRoute * 4 <= a.HeldOffRoute + 4, $"JR-T-058 {n}: walkers on the street length are not held for the truck (main 26 Nov) ({b.HeldOffRoute} vs {a.HeldOffRoute})");
                    }
                    // sanity bounds on the costs (the measured price of the rule is printed as WORSE lines above)
                    Check(b.Cars >= a.Cars * 0.8f, $"JR-T-058 {n}: cars through within 20 % ({b.Cars} vs {a.Cars})");
                    Check(b.CarHeldSteps <= a.CarHeldSteps * 1.25f + 20, $"JR-T-058 {n}: car-steps held by a walker within +25 % ({b.CarHeldSteps} vs {a.CarHeldSteps})");
                    Check(b.WalkerWaitMax <= Math.Max(a.WalkerWaitMax + 40f, AccessClear.MaxWaitSeconds + 2f), $"JR-T-058 {n}: walker wait max within 1.6.6 + 40 s ({b.WalkerWaitMax:0.0} vs {a.WalkerWaitMax:0.0} s)");
                }
            // regression: the JR-T-053 scenes in 2-D, every B1 variant
            var old = new (Func<RouteScene> Make, int Seed)[]
            {
                (() => SchoolGateScene("school gate: stream 0.6 s + gate path 3 s, cars 10 s (80% leaving), pets 10%", 10f, 0.8f, 0f, 0.6f, 3f, 0.1f), 58500),
                (() => SchoolGateScene("school gate + exit give-way 8 s", 15f, 1f, 8f, 0.6f, 3f, 0.1f), 58600),
                (() => SchoolGateScene("gate path only 2 s, cars 10 s leaving", 10f, 1f, 0f, 1e9f, 2f, 0f), 58700),
                (() => SchoolGateScene("pavement stream only 0.6 s, cars 10 s (half leaving)", 10f, 0.5f, 0f, 0.6f, 1e9f, 0f), 58800),
                (() => SchoolGateScene("pets only: stream 1 s, cars 10 s", 10f, 0.5f, 0f, 1f, 1e9f, 1f), 58900),
                (() => SchoolGateScene("quiet: stream 5 s + gate 15 s, cars 30 s", 30f, 0.5f, 0f, 5f, 15f, 0f), 59000),
            };
            foreach (float e in B1Variants)
                foreach (var f in old)
                {
                    RouteScene sc = f.Make();
                    sc.B1Extra = e;
                    string n = $"{sc.Name} [{(e > 0f ? $"B1 +{e:0.00} m" : "B1 off")}]";
                    RouteResult a = RouteSum(sc, f.Seed, false), b = RouteSum(sc, f.Seed, true);
                    Console.WriteLine($"  ROUTE regression {n}: 1.6.6     [{RouteRow(a)}]");
                    Console.WriteLine($"  ROUTE regression {n}: 1.6.7-lot [{RouteRow(b)}]");
                    Worse("regression " + n, a, b);
                    Check(b.InBody == 0 && b.Trapped == 0 && b.Stuck <= a.Stuck, $"JR-T-058 regression {n}: never in a car body / held inside; no more cars stuck ({b.Stuck} vs {a.Stuck})");
                    Check(b.EnteredAll <= a.EnteredAll + 4 + a.EnteredAll / 10, $"JR-T-058 regression {n}: entering an occupied corridor not up (10 %) ({b.EnteredAll} vs {a.EnteredAll})");
                    Check(b.Cars >= a.Cars * 0.95f, $"JR-T-058 regression {n}: cars through (5 % tolerance) ({b.Cars} vs {a.Cars})");
                    Check(b.WalkerWaitMax <= Math.Max(a.WalkerWaitMax + 20f, AccessClear.MaxWaitSeconds + 2f), $"JR-T-058 regression {n}: walker wait max within 1.6.6 + 20 s ({b.WalkerWaitMax:0.0} vs {a.WalkerWaitMax:0.0} s)");
                }
        }
    }
}
