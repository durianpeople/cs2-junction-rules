using System;
using System.Diagnostics;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-045 (1.6.0-gap, owner rulings 23 Nov 2026): the ONE sight module (Core SightView) and the give-way reads that ask it.
    /// The eye is the deciding vehicle's front tip; a target is seen when either end within the radius has a clear line; blockers
    /// = kept footprints, every blocking vehicle around (IMovingSight; here a list), buildings (ISightTest; here BoxLines).
    /// </summary>
    internal static partial class Program
    {
        /// <summary>The tests' "moving search tree": a list of vehicle elements, each named by its controller, large or not.</summary>
        private struct ListMoving : IMovingSight
        {
            public VehicleBox[] Boxes;
            public int[] Index;
            public bool[] Large;
            /// <summary>JR-T-061s: each element's size tier (null = from Large: 3 / 1).</summary>
            public byte[] Tier;
            public int Queries, Visited;
            /// <summary>JR-T-049: the job's budget as in JRSight.MovingSight: most blocking-class items tested (0 = no limit), and the cuts.</summary>
            public int Budget, Tested, Cuts;

            public bool LineHit(float ax, float az, float bx, float bz, int selfIndex, int selfVersion, int targetIndex, int targetVersion, int minTier,
                out int occluderIndex, out int occluderVersion, out bool cut)
            {
                occluderIndex = 0; occluderVersion = 0; cut = false;
                Queries++;
                if (Budget > 0 && Tested >= Budget) { Cuts++; cut = true; return false; }
                for (int k = 0; Boxes != null && k < Boxes.Length; k++)
                {
                    Visited++;
                    int tier = Tier != null ? Tier[k] : Large[k] ? VehicleTier.Large : VehicleTier.Car;
                    if (tier < minTier) continue;   // JR-T-061s: the tier rule (as JRSight.MovingOnLine)
                    if (Budget > 0 && Tested >= Budget) { Cuts++; cut = true; return false; }
                    Tested++;
                    if (SightView.SameVehicle(Index[k], 1, selfIndex, selfVersion) || SightView.SameVehicle(Index[k], 1, targetIndex, targetVersion)) continue;
                    VehicleBox b = Boxes[k];
                    if (SightLine.SightBlocked(ax, az, bx, bz, b.X, b.Z, b.Fx, b.Fz, b.MinX, b.MaxX, b.MinZ, b.MaxZ))
                    {
                        occluderIndex = Index[k]; occluderVersion = 1;
                        return true;
                    }
                }
                return false;
            }

            /// <summary>JR-T-061s: elements with their size tiers.</summary>
            public static ListMoving Tiered(params (VehicleBox box, int index, byte tier)[] v)
            {
                var m = new ListMoving { Boxes = new VehicleBox[v.Length], Index = new int[v.Length], Large = new bool[v.Length], Tier = new byte[v.Length] };
                for (int i = 0; i < v.Length; i++) { m.Boxes[i] = v[i].box; m.Index[i] = v[i].index; m.Tier[i] = v[i].tier; m.Large[i] = v[i].tier == VehicleTier.Large; }
                return m;
            }

            public static ListMoving Of(params (VehicleBox box, int index, bool large)[] v)
            {
                var m = new ListMoving { Boxes = new VehicleBox[v.Length], Index = new int[v.Length], Large = new bool[v.Length] };
                for (int i = 0; i < v.Length; i++) { m.Boxes[i] = v[i].box; m.Index[i] = v[i].index; m.Large[i] = v[i].large; }
                return m;
            }
        }

        /// <summary>A vehicle centred at (x, z) facing (fx, fz), length len, width 2.5 m.</summary>
        private static VehicleBox Veh(float x, float z, float fx, float fz, float len, float width = 2.5f)
            => VehicleBox.At(x, z, fx, fz, -0.5f * width, 0.5f * width, -0.5f * len, 0.5f * len);

        /// <summary>An axis-aligned building lot (x0..x1, z0..z1) as a BoxLines footprint.</summary>
        private static float[] Lot(float x0, float x1, float z0, float z1)
            => new[] { 0.5f * (x0 + x1), 0.5f * (z0 + z1), 0f, 1f, -0.5f * (x1 - x0), 0.5f * (x1 - x0), -0.5f * (z1 - z0), 0.5f * (z1 - z0) };

        private static SightView EyeAt(float x, float z, int self = 1, float radius = 100f, bool allBlock = false)
        {
            SightView v = SightView.Begin(radius, allBlock);
            v.SetSelf(self, 1);
            v.SetEye(x, z);
            return v;
        }

        private static void SightModuleTests()
        {
            var noB = new BoxLines();
            var noM = new ListMoving();

            // ======== the eye sits at the front tip (owner ruling 23 Nov 2026)
            VehicleBox own = VehicleBox.At(10f, 20f, 0f, 1f, -0.9f, 0.9f, -2.1f, 2.4f);
            Check(SightView.FrontTip(own, out float ex, out float ez) && Math.Abs(ex - 10f) < 1e-4f && Math.Abs(ez - 22.4f) < 1e-4f,
                "eye = front tip: Transform position + forward x the front bound of the geometry (north: (10, 22.4))");
            VehicleBox ownEast = VehicleBox.At(10f, 20f, 1f, 0f, -0.9f, 0.9f, -2.1f, 2.4f);
            Check(SightView.FrontTip(ownEast, out ex, out ez) && Math.Abs(ex - 12.4f) < 1e-4f && Math.Abs(ez - 20f) < 1e-4f,
                "eye = front tip, turned with the vehicle (east: (12.4, 20))");
            Check(!SightView.FrontTip(default, out _, out _), "no footprint: no front tip (callers keep their fallbacks)");
            Check(!SightView.Begin(100f, false).HasEye && SightView.Begin(100f, false).Look(ref noB, ref noM, Veh(0f, 50f, 0f, 1f, 4f), 9, 1, out _, out _) == SightView.Seen,
                "no eye: every target is seen (the stock reading)");

            // ======== straight road + a truck hides the car behind it
            // eye (0, 0) north; lorry 12 m centred at z = 20; car 4.2 m at z = 40, same lane
            var lorry = ListMoving.Of((Veh(0f, 20f, 0f, 1f, 12f), 5, true));
            SightView s1 = EyeAt(0f, 0f);
            byte v1 = s1.Look(ref noB, ref lorry, Veh(0f, 40f, 0f, 1f, 4.2f), 9, 1, out int o1, out _);
            Check(v1 == SightView.HiddenByVehicle && o1 == 5 && s1.HiddenVehicleCount == 1 && s1.FirstOccluderIndex == 5,
                "straight road: a car behind a lorry in its lane is hidden (both ends), the lorry named");
            var van = ListMoving.Of((Veh(0f, 20f, 0f, 1f, 6f), 5, false));
            Check(EyeAt(0f, 0f).Look(ref noB, ref van, Veh(0f, 40f, 0f, 1f, 4.2f), 9, 1, out _, out _) == SightView.Seen
                && EyeAt(0f, 0f, allBlock: true).Look(ref noB, ref van, Veh(0f, 40f, 0f, 1f, 4.2f), 9, 1, out _, out _) == SightView.HiddenByVehicle,
                "A3: a van hides only with All vehicles");

            // ======== a bend: the eye sees past the lorry to a car that has turned out of its shadow
            // road bends east past z = 30: the car at (14, 36) facing east
            Check(EyeAt(0f, 0f).Look(ref noB, ref lorry, Veh(14f, 36f, 1f, 0f, 4.2f), 9, 1, out _, out _) == SightView.Seen,
                "bend: a car round the bend is seen past the lorry");

            // ======== either end: front visible only = seen; both hidden = not read
            // a lorry offset to the right (x 2.6..5.1, z 12..17) hides the REAR of a long van at x = 5 whose front (z 34) is in view
            var side = ListMoving.Of((VehicleBox.At(3.85f, 14.5f, 0f, 1f, -1.25f, 1.25f, -2.5f, 2.5f), 5, true));
            VehicleBox longVan = Veh(5f, 30f, 0f, 1f, 8f);   // rear (5, 26), front (5, 34)
            SightView rearOnly = EyeAt(0f, 0f); rearOnly.RearOnly = true;
            byte vFront = EyeAt(0f, 0f).Look(ref noB, ref side, longVan, 9, 1, out _, out _);
            byte vRear = rearOnly.Look(ref noB, ref side, longVan, 9, 1, out _, out _);
            Check(vRear == SightView.HiddenByVehicle && vFront == SightView.Seen,
                "either end: rear hidden but front visible = seen (1.6.0-cap rear-only: hidden)");
            var wide = ListMoving.Of((VehicleBox.At(3f, 18f, 0f, 1f, -2f, 2f, -6f, 6f), 5, true));
            Check(EyeAt(0f, 0f).Look(ref noB, ref wide, Veh(5f, 40f, 0f, 1f, 4.2f), 9, 1, out _, out _) == SightView.HiddenByVehicle,
                "either end: both ends hidden = not read");

            // ======== an off-route vehicle casts a shadow (ruling 4: the moving tree, not only the car's route)
            // a bus crossing on the side road at (8, 20) facing east hides a car at (16, 40)
            var bus = ListMoving.Of((Veh(8f, 20f, 1f, 0f, 12f, 3f), 6, true));
            Check(EyeAt(0f, 0f).Look(ref noB, ref bus, Veh(16f, 40f, 0f, 1f, 4.2f), 9, 1, out int ob, out _) == SightView.HiddenByVehicle && ob == 6,
                "off-route: a bus on a crossing street (never on the car's path) hides a car behind it");

            // ======== building shadow
            var corner = new BoxLines { Boxes = Lot(2f, 20f, 5f, 25f) };
            SightView sb = EyeAt(0f, 0f);
            Check(sb.Look(ref corner, ref noM, Veh(30f, 30f, 1f, 0f, 4.2f), 9, 1, out _, out _) == SightView.HiddenByBuilding && sb.HiddenBuildingCount == 1,
                "building: a car behind a lot box is hidden by the building");
            Check(EyeAt(0f, 0f).Look(ref corner, ref noM, Veh(0f, 30f, 0f, 1f, 4.2f), 9, 1, out _, out _) == SightView.Seen,
                "building: a car straight ahead beside the lot is seen");

            // ======== radius edge
            Check(EyeAt(0f, 0f).Look(ref noB, ref noM, Veh(0f, 99.9f + 2.1f, 0f, 1f, 4.2f), 9, 1, out _, out _) == SightView.Seen,
                "radius edge: a car whose rear is 99.9 m away is seen");
            SightView sBeyond = EyeAt(0f, 0f);
            Check(sBeyond.Look(ref noB, ref noM, Veh(0f, 100.1f + 2.1f, 0f, 1f, 4.2f), 9, 1, out _, out _) == SightView.Beyond && sBeyond.BeyondCount == 1,
                "radius edge: rear at 100.1 m (front further) is beyond sight");
            Check(EyeAt(0f, 0f).Look(ref noB, ref noM, Veh(0f, 101f, 0f, -1f, 4.2f), 9, 1, out _, out _) == SightView.Seen,
                "radius edge: an oncoming car (front towards the eye at 98.9 m) is seen by its front");

            // ======== an artic never hides itself; the own vehicle never blocks
            // target artic: tractor at z 50 (index 9), trailer z 38..50 (also index 9: its controller)
            var artic = ListMoving.Of((Veh(0f, 44f, 0f, 1f, 12f), 9, true), (Veh(0f, 52f, 0f, 1f, 4f), 9, true));
            Check(EyeAt(0f, 0f).Look(ref noB, ref artic, Veh(0f, 52f, 0f, 1f, 4f), 9, 1, out _, out _) == SightView.Seen,
                "artic: its own trailer never hides the tractor (the target's own elements)");
            // own vehicle: an artic deciding, eye at the tractor's front tip; its own trailer and tractor in the moving list
            var ownArtic = ListMoving.Of((Veh(0f, -2f, 0f, 1f, 4f), 1, true), (Veh(0f, -10f, 0f, 1f, 12f), 1, true));
            Check(EyeAt(0f, 0f, self: 1).Look(ref noB, ref ownArtic, Veh(0f, 40f, 0f, -1f, 4.2f), 9, 1, out _, out _) == SightView.Seen
                && EyeAt(0f, 0f, self: 1).Look(ref noB, ref ownArtic, Veh(0f, -40f, 0f, 1f, 4.2f), 9, 1, out _, out _) == SightView.Seen,
                "own vehicle: the deciding artic's own tractor and trailer never block its eye (also looking back along itself)");
            SightView kept = EyeAt(0f, 0f, self: 1);
            kept.AddBlocker(Veh(0f, -10f, 0f, 1f, 12f), 1, 1);
            Check(kept.Look(ref noB, ref noM, Veh(0f, -40f, 0f, 1f, 4.2f), 9, 1, out _, out _) == SightView.Seen,
                "own vehicle: a kept footprint of the own vehicle never blocks");

            // ======== nose at a side-road give-way line sees along the main road past the corner plot (owner ruling 23 Nov)
            // main road along x (carriageway z -7..0 ... 7); the side road comes from the south; the car's nose is at the give-way
            // line z = -7.5, its centre 2.25 m back. Corner plot lot box x -40..-6, z -40..-8 (1 m behind the footway).
            var plot = new BoxLines { Boxes = Lot(-40f, -6f, -40f, -8f) };
            VehicleBox sideCar = Veh(0f, -9.75f, 0f, 1f, 4.5f, 1.8f);
            SightView.FrontTip(sideCar, out float nx, out float nz);
            SightView nose = EyeAt(nx, nz);
            SightView oldEye = EyeAt(sideCar.X, sideCar.Z);   // 1.6.0-cap: the lane point (the vehicle's reference point = its centre)
            VehicleBox mainCar = Veh(-50f, -1.75f, 1f, 0f, 4.2f);
            Check(Math.Abs(nz + 7.5f) < 1e-4f && nose.Look(ref plot, ref noM, mainCar, 9, 1, out _, out _) == SightView.Seen
                && oldEye.Look(ref plot, ref noM, mainCar, 9, 1, out _, out _) == SightView.HiddenByBuilding,
                "nose at the side-road give-way line: sees a main-road car 50 m along past the corner plot (from the car's centre the plot hid it)");

            // ======== the blocker cap: nearest first, counters
            SightView capv = EyeAt(0f, 0f);
            for (int k = 0; k < SightView.MaxBlockers; k++) capv.AddBlocker(Veh(30f, 20f + 10f * k, 0f, 1f, 8f), 20 + k, 1);
            bool nearKept = capv.AddBlocker(Veh(0f, 15f, 0f, 1f, 8f), 40, 1);
            bool farRefused = !capv.AddBlocker(Veh(0f, 200f, 0f, 1f, 8f), 41, 1);
            Check(nearKept && farRefused && capv.BlockerCapHits == 2 && capv.Blockers == SightView.MaxBlockers
                && capv.Look(ref noB, ref noM, Veh(0f, 40f, 0f, 1f, 4.2f), 9, 1, out int oc, out _) == SightView.HiddenByVehicle && oc == 40,
                "cap: a 9th nearer blocker replaces the farthest kept, a farther one is refused; both counted as cap hits");

            // ======== the counters: cheapest first (kept footprints, then the moving tree, then buildings)
            var mv = ListMoving.Of((Veh(0f, 20f, 0f, 1f, 12f), 5, true));
            var bl = new BoxLines { Boxes = Lot(50f, 60f, 50f, 60f) };
            SightView cnt = EyeAt(0f, 0f);
            cnt.Look(ref bl, ref mv, Veh(0f, 40f, 0f, 1f, 4.2f), 9, 1, out _, out _);   // hidden by the moving lorry: no building query
            cnt.Look(ref bl, ref mv, Veh(10f, 40f, 0f, 1f, 4.2f), 9, 1, out _, out _);  // seen: rear line clear
            Check(cnt.Asked == 2 && cnt.Lines == 3 && cnt.MovingTests == 3 && cnt.BuildingTests == 1 && bl.Queries == 1,
                "counters: a line hidden by a vehicle asks no building; a seen rear stops before the front");

            // ======== the box path cut uses the module's radius (LeavesSight = SightLine.FirstExit with Radius)
            SightView cut = EyeAt(0f, 0f, radius: 50f);
            Check(cut.LeavesSight(0f, 0f, 0f, 100f / 3f, 0f, 200f / 3f, 0f, 100f, 0f, 1f, out float tc) && Math.Abs(tc - 0.5f) < 0.01f,
                "path cut: a straight lane 0..100 m leaves a 50 m sight at t = 0.5");
        }

        /// <summary>
        /// JR-T-045 give-way reads: a target counted only because of its projection is waited for only when seen; physical
        /// presence is never asked; the module is signal-blind. Exits: Core ExitGiveWay.VehicleBlocks (the job's VehiclesBlock
        /// decision) composed with GiveWaySight.ExitAsks + SightView, as VehiclesBlock does.
        /// </summary>
        private static bool ExitWaits(ref SightView v, ref ListMoving m, VehicleBox target, int index, float gap, bool occupies, float speed, float delta)
        {
            float braking = speed * speed / 10f;
            if (GiveWaySight.ExitAsks(occupies))
            {
                var nb = new BoxLines();
                if (!GiveWaySight.Reads(ref v, ref nb, ref m, target, index, 1, gap)) return false;
            }
            return ExitGiveWay.VehicleBlocks(gap, occupies, speed, braking, delta);
        }

        private static void GiveWaySightTests()
        {
            var noM = new ListMoving();
            // turner (left-hand traffic: turning right across the oncoming road) with its nose at (-1.75, 0) facing north; the
            // oncoming road has two lanes x 1.75 (inner: a lorry also turning right, standing at z 15..27) and x 5.25 (outer)
            var lorry = ListMoving.Of((VehicleBox.At(1.75f, 21f, 0f, -1f, -1.25f, 1.25f, -6f, 6f), 5, true));
            VehicleBox oncoming = Veh(5.25f, 62f, 0f, -1f, 4.2f);   // front (5.25, 59.9) towards the turner
            const float gap = 60f, speed = 13.9f, delta = 3f;     // 50 km/h; 2 s + 3 s + braking reaches 89 m >= 60: stock waits
            SightView a = EyeAt(-1.75f, 0f);
            SightView b = EyeAt(-1.75f, 0f);
            Check(ExitWaits(ref b, ref noM, oncoming, 9, gap, false, speed, delta),
                "give-way: a seen oncoming car is waited for exactly as 1.6.0-cap (same projection, same verdict)");
            Check(!ExitWaits(ref a, ref lorry, oncoming, 9, gap, false, speed, delta) && a.HiddenVehicleCount == 1 && a.FirstOccluderIndex == 5,
                "give-way: the turner does not wait for an oncoming car hidden behind the opposing turning lorry (named)");
            // physically present (on the conflict, or within PresentMetres) is never filtered: waited for even when hidden
            SightView c = EyeAt(-1.75f, 0f);
            Check(ExitWaits(ref c, ref lorry, Veh(5.25f, 30f, 0f, -1f, 4.2f), 9, 8f, false, 0f, delta) && ExitWaits(ref c, ref lorry, oncoming, 9, -1f, true, 0f, delta)
                && c.Asked == 0,
                "give-way: a vehicle physically present (within 10 m / on the conflict) is never asked: waited for even when hidden");
            // beyond the radius: a fast car 130 m away whose projection reaches the conflict (stock waits) is not waited for
            SightView d = EyeAt(-1.75f, 0f);
            VehicleBox far = Veh(5.25f, 132f, 0f, -1f, 4.2f);
            Check(ExitGiveWay.VehicleBlocks(130f, false, 27.8f, 27.8f * 27.8f / 10f, delta) && !ExitWaits(ref d, ref noM, far, 9, 130f, false, 27.8f, delta)
                && d.BeyondCount == 1,
                "give-way: beyond the 100 m sight a 100 km/h car whose projection reaches the conflict is not waited for");
            // a car never counted by the projection stays not counted (the filter only removes)
            SightView e = EyeAt(-1.75f, 0f);
            Check(!ExitWaits(ref e, ref noM, oncoming, 9, gap, false, 2f, 0f), "give-way: the filter never adds a wait");

            // signalised = unsignalised: the module takes no signal input; for the same geometry and live lanes (lanes whose
            // signal does not skip the car) the waited-for set is identical. Random scenes: verdict with the signal path (green,
            // FeedingSignal.Skips false) and without one.
            var r = new Random(4501);
            int diff = 0, asked = 0;
            for (int i = 0; i < 20000; i++)
            {
                float tz = 5f + (float)r.NextDouble() * 140f, tx = 1.75f + 3.5f * r.Next(2), sp = (float)r.NextDouble() * 30f, dl = (float)r.NextDouble() * 5f;
                bool withLorry = r.Next(2) == 0;
                var mv = withLorry ? ListMoving.Of((VehicleBox.At(1.75f, 10f + (float)r.NextDouble() * 30f, 0f, -1f, -1.25f, 1.25f, -6f, 6f), 5, true)) : noM;
                VehicleBox t = Veh(tx, tz + 2.1f, 0f, -1f, 4.2f);
                bool signalSkips = FeedingSignal.Skips(true, FeedingSignal.Go, 0, 0, 10f, 50f);
                SightView un = EyeAt(-1.75f, 0f), sg = EyeAt(-1.75f, 0f);
                bool wUn = ExitWaits(ref un, ref mv, t, 9, tz, false, sp, dl);
                bool wSg = !signalSkips && ExitWaits(ref sg, ref mv, t, 9, tz, false, sp, dl);
                if (wUn != wSg) diff++;
                asked += un.Asked;
            }
            Check(diff == 0 && asked > 10000, $"give-way: signalised (green) = unsignalised for the same geometry and live lanes (20000 scenes, {diff} differ, {asked} asked)");

            // the sites (source): one question each, after the existing signal / priority facts, before the budget (exits)
            string root = RepoRoot();
            string eg = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRExitGiveWay.cs"));
            string wj = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            string it = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Vanilla", "JRCarLaneSpeedIterator.cs"));
            string js = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRSight.cs"));
            int egFilter = eg.IndexOf("if (GiveWaySight.ExitAsks(front > cStart && rear < cEnd) && !GiveWaySees(reads.m_Self, e, e, gap)) continue;", StringComparison.Ordinal);
            int egBudget = eg.IndexOf("if (++budget.m_Vehicles > ExitGiveWay.MaxVehiclesPerScan)", StringComparison.Ordinal);
            Check(egFilter > 0 && egBudget > egFilter, "exits: one sight question per target not physically present, before the budget count (item 10)");
            int fSignal = wj.IndexOf("if (FeedingSignal.Skips(true, signal, signalFlags, otherPriority", StringComparison.Ordinal);
            int fFilter = wj.IndexOf("float gwGap = GiveWaySight.FeedingGap(remaining, ", StringComparison.Ordinal);   // JR-T-091: split into locals (same call, same skip)
            fFilter = fFilter > 0 && wj.IndexOf("bool gwSees = GiveWaySees(self, e, e, gwGap);", fFilter, StringComparison.Ordinal) > fFilter && wj.IndexOf("if (!gwSees) continue;", fFilter, StringComparison.Ordinal) > fFilter ? fFilter : -1;
            Check(fSignal > 0 && fFilter > fSignal, "feeding lanes: the sight question after the priority and signal facts");
            Check(it.Contains("bool jrAsks = jrInScope && m_JR.RuleOn && JunctionRules.Core.GiveWaySight.ConflictAsks(jrProjected,")   // JR-T-091: same test as locals
                && it.Contains("bool jrSees = !jrAsks || m_JR.GiveWaySees(m_Entity, laneObject.m_LaneObject, entity, JunctionRules.Core.GiveWaySight.ConflictGap(laneObject.m_CurvePosition.x, @float.z, @float.w, flag2, m_Curve.m_Length, m_JR.FrontBound(laneObject.m_LaneObject)));")
                && it.Contains("if (!jrSees) continue;"),
                "conflicting lanes (S2-10): only a car counted by its projection is asked; trains and crossing lanes never");
            Check(js.Contains("if (FrontTipEye(self, out float2 eye)) m_GwSight.SetEye(eye.x, eye.y);") && js.Contains("if (!m_GwSight.HasEye) { DbgSightNote(GwSight.NoView); return true; }")
                && !js.Contains("LaneSignal") && !js.Contains("m_Signal"),
                "give-way view: one per car-update, eye = the front tip, no eye = read everything; signal-blind");
            string st = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Settings", "JunctionRulesSettings.cs"));
            int a1 = st.IndexOf("public int BoxLookAheadMetres { get; set; }", StringComparison.Ordinal), a3 = st.IndexOf("public BoxViewBlockers BoxViewBlockers { get; set; }", StringComparison.Ordinal);
            Check(a1 > 0 && a3 > 0 && st.Substring(a1 - 200, 200).Contains("[SettingsUISection(kSection, kDrivingGroup)]") && st.Substring(a3 - 120, 120).Contains("[SettingsUISection(kSection, kDrivingGroup)]")
                && !st.Substring(a1 - 400, 400).Contains("LookPastSubSettingsDisabled") && !st.Substring(a3 - 400, 400).Contains("LookPastSubSettingsDisabled")
                && st.Contains("\"Driver's sight distance (m)\"") && st.Contains("\"What blocks the view\""),
                "settings (item 13): A1 \"Driver's sight distance\" and A3 \"What blocks the view\" in the Driving group, always enabled (property names kept)");
            Check(GiveWaySight.ConflictAsks(true, true, false, false) && !GiveWaySight.ConflictAsks(false, true, false, false)
                && !GiveWaySight.ConflictAsks(true, true, true, false) && !GiveWaySight.ConflictAsks(true, true, false, true)
                && !GiveWaySight.ExitAsks(true) && GiveWaySight.ExitAsks(false)
                && GiveWaySight.Near(10f) && GiveWaySight.Near(-3f) && GiveWaySight.Near(float.NaN) && !GiveWaySight.Near(10.01f) && GiveWaySight.NearMetres == ExitGiveWay.PresentMetres,
                "item 8: physical presence never asked (raw position counts, occupies, within 10 m); trains / crossing lanes never asked");
        }

        /// <summary>JR-T-045 numbers (printed, digest): either-end / nearest-first flips vs 1.6.0-cap, give-way far-car rate, profile.</summary>
        private static void SightNumbersTests()
        {
            var none = new BoxLines();
            // ---- box verdict flips vs 1.6.0-cap (RearOnly + KeepFirst), the BoxCapTests random generator with x offsets
            var rc = new Random(4545);
            int flipsEither = 0, flipsNearest = 0, flipsBoth = 0, admitMore = 0, admitLess = 0, n = 0;
            for (int i = 0; i < 40000; i++)
            {
                bool allBlock = rc.Next(4) == 0;
                RoomScan gap = EyeScan(4.2f + (float)rc.NextDouble() * 12f, true, allBlock);
                gap.SightLeft = 20f + (float)rc.NextDouble() * 80f;
                RoomScan cap = gap, rearOnly = gap, keepFirst = gap;
                cap.Sight.RearOnly = true; cap.Sight.KeepFirst = true;
                rearOnly.Sight.RearOnly = true;
                keepFirst.Sight.KeepFirst = true;
                float pos = (float)rc.NextDouble() * 20f - 2f;
                for (int k = rc.Next(1, 12); k > 0; k--)
                {
                    float sp = (float)rc.NextDouble() * 12f, cr = (float)rc.NextDouble() * 15f, x = (float)rc.NextDouble() * 6f - 3f;
                    float l = 4f + (float)rc.NextDouble() * 12f; bool lg = rc.Next(3) == 0;
                    VehicleBox vb = OnRoad(pos, l, x);
                    gap.Add(pos, l, cr, 10 + k, 1, sp, lg, vb); cap.Add(pos, l, cr, 10 + k, 1, sp, lg, vb);
                    rearOnly.Add(pos, l, cr, 10 + k, 1, sp, lg, vb); keepFirst.Add(pos, l, cr, 10 + k, 1, sp, lg, vb);
                    pos += l + (float)rc.NextDouble() * 8f;
                }
                gap.FinishLookPast(); cap.FinishLookPast(); rearOnly.FinishLookPast(); keepFirst.FinishLookPast();
                n++;
                if (gap.HasRoom != cap.HasRoom) { flipsBoth++; if (gap.HasRoom) admitMore++; else admitLess++; }
                if (keepFirst.HasRoom != cap.HasRoom) flipsEither++;   // either end alone (nearest-first off)
                if (rearOnly.HasRoom != cap.HasRoom) flipsNearest++;  // nearest-first alone (rear only)
            }
            Console.WriteLine($"  JR-T-045 box verdict flips vs 1.6.0-cap (40000 random eye scans, x offsets -3..3 m, 1-11 vehicles): either end + nearest-first {flipsBoth} (admits {admitMore}, refuses {admitLess}); either end alone {flipsEither}; nearest-first alone {flipsNearest}");
            Check(n == 40000, "flip scan ran");

            // ---- give-way: how often a far car is no longer waited for (beyond 100 m) on fast roads (straight road, no blockers)
            foreach (float kmh in new[] { 50f, 70f, 90f, 110f, 130f })
            {
                float v = kmh / 3.6f;
                var r = new Random(4600 + (int)kmh);
                int waited = 0, dropped = 0;
                for (int i = 0; i < 20000; i++)
                {
                    float gapM = 10f + (float)r.NextDouble() * 290f, dl = 1f + (float)r.NextDouble() * 5f;
                    float braking = v * v / 10f;
                    if (!ExitGiveWay.VehicleBlocks(gapM, false, v, braking, dl)) continue;
                    waited++;
                    SightView sv = EyeAt(0f, 0f);
                    var nm = new ListMoving();
                    if (!sv.Sees(ref none, ref nm, Veh(3.5f, gapM + 2.1f, 0f, -1f, 4.2f), 9, 1)) dropped++;
                }
                Console.WriteLine($"  JR-T-045 give-way far cars, {kmh:0} km/h (gap 10-300 m, own delta 1-6 s, braking v^2/10): stock waits for {waited}, of them beyond 100 m sight (no longer waited for) {dropped} ({(waited > 0 ? 100.0 * dropped / waited : 0):0.0}%)");
            }

            // ---- profile: cost per deciding car, the module vs the 1.6.0-cap reading (no tree), 8 kept + 30 around
            var rp = new Random(4700);
            int cars = 20000;
            var around = new (VehicleBox, int, bool)[30];
            for (int k = 0; k < around.Length; k++) around[k] = (Veh((float)rp.NextDouble() * 120f - 60f, (float)rp.NextDouble() * 120f - 20f, 0f, 1f, 4f + (float)rp.NextDouble() * 10f), 100 + k, rp.Next(3) == 0);
            var tree = ListMoving.Of(around);
            var targets = new VehicleBox[12];
            for (int k = 0; k < targets.Length; k++) targets[k] = OnRoad(5f + 8f * k, 4.2f, (float)rp.NextDouble() * 4f - 2f);
            long linesGap = 0, linesCap = 0, treeVisits = 0;
            var sw = Stopwatch.StartNew();
            for (int c = 0; c < cars; c++)
            {
                SightView v = EyeAt(0f, 0f); v.RearOnly = true; v.KeepFirst = true;
                var nm = new ListMoving();
                for (int k = 0; k < targets.Length; k++) { v.Look(ref none, ref nm, targets[k], 10 + k, 1, out _, out _); if (k % 3 == 0) v.AddBlocker(targets[k], 10 + k, 1); }
                linesCap += v.Lines;
            }
            double capUs = sw.Elapsed.TotalMilliseconds * 1000.0 / cars;
            sw.Restart();
            for (int c = 0; c < cars; c++)
            {
                SightView v = EyeAt(0f, 0f);
                tree.Visited = 0;
                for (int k = 0; k < targets.Length; k++) { v.Look(ref none, ref tree, targets[k], 10 + k, 1, out _, out _); if (k % 3 == 0) v.AddBlocker(targets[k], 10 + k, 1); }
                linesGap += v.Lines; treeVisits += tree.Visited;
            }
            double gapUs = sw.Elapsed.TotalMilliseconds * 1000.0 / cars;
            Console.WriteLine($"  JR-T-045 profile (12 targets per deciding car, 30 vehicles around; managed, not Burst): 1.6.0-cap reading {capUs:0.00} us/car, {linesCap / (double)cars:0.0} lines; 1.6.0-gap {gapUs:0.00} us/car, {linesGap / (double)cars:0.0} lines, {treeVisits / (double)cars:0} vehicle tests");
            Check(gapUs > 0 && capUs > 0, "profile ran");
        }
    }
}
