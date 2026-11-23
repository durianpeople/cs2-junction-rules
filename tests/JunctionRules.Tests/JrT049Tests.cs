using System;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-049 (1.6.0-gap review fixes, 23 Nov 2026): F1 an exhausted moving-vehicle budget is the cautious side everywhere
    /// (box cap point = hidden, target = read) and is surfaced; F3 the capped vehicles' own footprints go through the module;
    /// F4 (main ruling "add floor") one 10 m near band in the module for every give-way site.
    /// </summary>
    internal static partial class Program
    {
        /// <summary>A moving source whose per-car-update budget is already spent: every line is cut short.</summary>
        private static ListMoving SpentMoving(params (VehicleBox box, int index, bool large)[] v)
        {
            ListMoving m = ListMoving.Of(v);
            m.Budget = 1; m.Tested = 1;
            return m;
        }

        // ---- F4 scene: a side road meeting a main road; the deciding car's nose at the give-way line (0, 0) facing north;
        // the main road's near lane runs east along z = 3.5 (x -100..100, 200 m), the conflict over x -2..2; a corner lot
        // (x -40..-3, z -30..2) hides the main road west of the junction from the nose.
        private static float[] CornerLot() => Lot(-40f, -3f, -30f, 2f);

        /// <summary>A car on the main road driving east with its front at x = front (4.2 m long, front bound 2.1).</summary>
        private static VehicleBox EastCar(float front) => Veh(front - 2.1f, 3.5f, 1f, 0f, 4.2f);

        /// <summary>S2-10 as built: a projected car on the conflicting lane is waited for unless the module says it is not read.</summary>
        private static bool ConflictWaits(float front, out SightView v)
        {
            v = EyeAt(0f, 0f);
            var lot = new BoxLines { Boxes = CornerLot() };
            var none = new ListMoving();
            float x = (front - 2.1f + 100f) / 200f;   // the car's reference point as a curve offset
            float gap = GiveWaySight.ConflictGap(x, 98f / 200f, 102f / 200f, false, 200f, 2.1f);
            if (GiveWaySight.ConflictAsks(true, true, false, false) && !GiveWaySight.Reads(ref v, ref lot, ref none, EastCar(front), 9, 1, gap)) return false;
            return true;
        }

        /// <summary>S2-12 as built: the junction lane starts at x = -5 (10 m, conflict at offset 0.3 = x -2); the feeding lane x -65..-5 (60 m).</summary>
        private static bool FeedingWaits(float front, out SightView v)
        {
            v = EyeAt(0f, 0f);
            var lot = new BoxLines { Boxes = CornerLot() };
            var none = new ListMoving();
            float x = (front - 2.1f + 65f) / 60f;
            float remaining = (1f - x) * 60f;
            float gap = GiveWaySight.FeedingGap(remaining, 2.1f, 0.3f, 10f);
            if (GiveWaySight.FeedingLanes && !GiveWaySight.Reads(ref v, ref lot, ref none, EastCar(front), 9, 1, gap)) return false;
            return true;
        }

        private static void JrT049Tests()
        {
            // ======== F1: an exhausted budget on a cap point = hidden (the credit ends there), not credited
            // the bend of BoxCapTests: the road past the lorry is seen free -> full carry-on; with the budget spent the first
            // point past the lorry's front is not known to be clear -> the lorry is judged standing at its front -> X held
            void East(float s, out float x, out float z) { x = 16f + (s - 13f); z = 20f; }
            RoomScan Bend(ListMoving moving)
            {
                RoomScan r = EyeScan(16.5f);
                r.Add(1f, 12f, 10f, 3, 1, 10f, true, VehicleBox.At(10f, 21f, 1f, 0f, -1.25f, 1.25f, -6f, 6f));
                var b = new BoxLines();
                for (float s = 14f; ; s += RoomScan.CapSampleStep)
                {
                    float t = s > 100f ? 100f : s;
                    East(t, out float px, out float pz);
                    r.PathPoint(ref b, ref moving, t, px, pz);
                    if (t >= 100f || !r.CapsPending) break;
                }
                r.FinishLookPast();
                return r;
            }
            RoomScan open = Bend(new ListMoving()), spent = Bend(SpentMoving());
            Check(open.HasRoom && open.CapsJudged == 0, "F1 control: bend, budget open: the road past the lorry is seen free, full carry-on (X goes)");
            Check(!spent.HasRoom && spent.BlockerIndex == 3 && spent.Refusal == (byte)LookPastRefusal.HiddenPastCarryOn && spent.CapsHeld == 1
                && spent.Sight.BudgetCuts >= 1 && Math.Abs(spent.MinRoomPredicted - 1f) < 1e-4f,
                "F1: budget exhausted on a cap point: the point counts as hidden: the lorry is credited only to its front (held, naming it), not past it");
            SightView pv = EyeAt(0f, 0f);
            var nb = new BoxLines();
            ListMoving pm = SpentMoving();
            Check(pv.PointLook(ref nb, ref pm, 0f, 50f) == SightView.HiddenUnread && pv.BudgetCuts == 1 && pv.BuildingTests == 0,
                "F1: a road point whose moving walk was cut = HiddenUnread (no building test)");

            // targets (give-way and box targets) with the budget spent: read (the cautious side), even behind a lorry
            var lorry = (VehicleBox.At(1.75f, 21f, 0f, -1f, -1.25f, 1.25f, -6f, 6f), 5, true);
            VehicleBox oncoming = Veh(5.25f, 62f, 0f, -1f, 4.2f);
            SightView tv = EyeAt(-1.75f, 0f), tOpen = EyeAt(-1.75f, 0f);
            ListMoving tm = SpentMoving(lorry), tmOpen = ListMoving.Of(lorry);
            Check(tv.Look(ref nb, ref tm, oncoming, 9, 1, out _, out _) == SightView.Seen && tv.BudgetCuts >= 1
                && tOpen.Look(ref nb, ref tmOpen, oncoming, 9, 1, out _, out _) == SightView.HiddenByVehicle,
                "F1: a target line cut by the budget reads clear: the car hidden behind the lorry is read (waited for, as stock)");

            // only blocking-class vehicles count against the budget (ListMoving mirrors JRSight.MovingOnLine)
            var cars = new (VehicleBox, int, bool)[40];
            for (int i = 0; i < cars.Length; i++) cars[i] = (Veh(30f, 5f + i, 1f, 0f, 4.2f), 100 + i, false);
            ListMoving small = ListMoving.Of(cars);
            small.Budget = 2;
            SightView sv = EyeAt(0f, 0f);
            Check(sv.PointLook(ref nb, ref small, 0f, 50f) == SightView.Seen && small.Visited == 40 && small.Tested == 0 && small.Cuts == 0,
                "F1: vehicles the class filter drops (cars, default A3) do not spend the budget");
            string root = RepoRoot();
            string js = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRSight.cs"));
            int cls = js.IndexOf("if (!AllBlock && !RoomScan.BlocksView((int)cd.m_SizeClass)) return;", StringComparison.Ordinal);
            int cnt = js.IndexOf("(*Items)++;", StringComparison.Ordinal);
            Check(cls > 0 && cnt > cls && js.Contains("(*Visits)++;") && js.Contains("public const int MovingVisitCeiling = 8 * MovingItemBudget;")
                && js.Contains("if (!it.Hit && Spent) { (*BudgetHits)++; cut = true; }") && js.Contains("if (Spent) { (*BudgetHits)++; cut = true; return false; }"),
                "F1 (job): the budget counts blocking-class items only (after the class filter); a visit ceiling bounds the cost; a cut walk is reported");

            // surfaced: timing line counter and why-slowed slot / JSON
            long[] d = new long[Stage2Counters.Count];
            d[Stage2Counters.SightBudgetHits] = 3;
            Check(Stage2Counters.SightBudgetHits == Stage2Counters.Count - 1
                && Stage2Counters.Format(2, d, 0, 0, 2, 2, 2).Contains("sight lines cut short by the moving-vehicle budget 3")
                && Stage2Counters.Format(2, new long[Stage2Counters.Count], 0, 0, 2, 2, 2).Contains("sight lines cut short by the moving-vehicle budget 0")
                && !Stage2Counters.Format(2, new long[Stage2Counters.Count], 0, 0, 2, 2, 0).Contains("moving-vehicle budget"),
                "F1: timing line names the budget cuts (look-past on, or any cut), counter appended last");
            string wj = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRWholeJunction.cs"));
            Check(wj.Contains("if (SightBudgetHits != 0) Add(counters, Stage2Counters.SightBudgetHits, SightBudgetHits);"), "F1: the job adds the car-update's cuts to the counter");
            var store = new WhyArrayStore(new long[WhySlot.Length]);
            WhyRecord r = default; r.Rule = WhyRule.Free; r.Limit = 1f;
            WhySlot.Write(ref store, 1, 77, in r, 1f, 0f, 0f, 1f, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5);
            Check(WhySlot.SightBudgetHits == 17 && WhySlot.Length == 18 && WhySlot.TryRead(ref store, out WhySample ws) && ws.SightBudgetHits == 5 && ws.GiveWayBeyond == 0,
                "F1: why slowed slot 17 (appended) carries the budget cuts");
            Check(js.Contains("t.SightBudgetHits = m_SightBudgetHits;"), "F1: the tracked car's why record takes the cuts (box and give-way)");

            // ======== F3: no occlusion code outside the module; the caps' own footprints go through PointLook
            string zs = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Core", "ZebraSections.cs"));
            Check(!zs.Contains("OwnHides") && zs.Contains("Sight.PointLook(ref buildings, ref moving, x, z, ref m_Caps)") && zs.Contains("public struct CapSet : IFootprints"),
                "F3: RoomScan.PathPoint passes the caps' Own / Own2 to SightView.PointLook (OwnHides deleted)");

            // ======== F4: one near band in the module (10 m), S2-10 and feeding alike
            // the conflict starts at x = -2: front at x = -7 is 5 m before it, at x = -17 15 m before it; both hidden by the corner lot
            SightView probe = EyeAt(0f, 0f);
            var lotOnly = new BoxLines { Boxes = CornerLot() };
            var noMoving = new ListMoving();
            Check(probe.Look(ref lotOnly, ref noMoving, EastCar(-7f), 9, 1, out _, out _) == SightView.HiddenByBuilding
                && probe.Look(ref lotOnly, ref noMoving, EastCar(-17f), 9, 1, out _, out _) == SightView.HiddenByBuilding,
                "F4 scene: the corner lot hides the fast car from the nose at 5 m and at 15 m before the conflict");
            float x5 = (-7f - 2.1f + 100f) / 200f;
            Check(Math.Abs(GiveWaySight.ConflictGap(x5, 0.49f, 0.51f, false, 200f, 2.1f) - 5f) < 1e-3f
                && Math.Abs(GiveWaySight.ConflictGap(1f - x5, 0.49f, 0.51f, true, 200f, 2.1f) - 5f) < 1e-3f,
                "F4: S2-10 gap = front to the conflict start, either driving direction (5 m)");
            Check(ConflictWaits(-7f, out SightView s5) && s5.Asked == 0, "F4: S2-10, a fast car hidden by the corner lot 5 m before the conflict is waited for (never asked)");
            Check(!ConflictWaits(-17f, out SightView s15) && s15.HiddenBuildingCount == 1, "F4: S2-10, the same car 15 m before the conflict is not waited for (hidden by the lot)");
            Check(FeedingWaits(-7f, out SightView f5) && f5.Asked == 0, "F4: feeding lane, a fast car hidden by the corner lot 5 m before the conflict is waited for (never asked)");
            Check(!FeedingWaits(-17f, out SightView f15) && f15.HiddenBuildingCount == 1, "F4: feeding lane, the same car 15 m before the conflict is not waited for");
            // exits: the same band (ExitWaits composes GiveWaySight.Reads as VehiclesBlock does)
            var lorryM = ListMoving.Of(lorry);
            SightView ev = EyeAt(-1.75f, 0f);
            Check(ExitWaits(ref ev, ref lorryM, Veh(5.25f, 30f, 0f, -1f, 4.2f), 9, 8f, false, 0f, 3f) && ev.Asked == 0,
                "F4: exit / entry, a target within 10 m is read without asking (the exit's own floor moved onto the module)");
            string eg = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "JunctionRules", "Stage2", "JRExitGiveWay.cs"));
            Check(js.Contains("if (!m_SightLookups || GiveWaySight.Near(frontGap)) return true;")
                && js.Contains("return GiveWaySight.Reads(ref m_GwSight, ref world.Buildings, ref world.Moving, box, target.Index, target.Version, frontGap);")
                && !eg.Contains("GiveWaySight.ExitAsks(front > cStart && rear < cEnd, gap, ExitGiveWay.PresentMetres)"),
                "F4: GiveWaySees applies the module's band for every site; no caller keeps its own floor");
            // radius and lot box unchanged
            Check(LookTuning.SightMetres(0) == 100f, "F4: the 100 m default sight stays");
        }
    }
}
