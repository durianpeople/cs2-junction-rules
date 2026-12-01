// JR-T-088 step 2: the CarryOn evaluator (pure Core). The owner's 12 cases plus edges. Cars 4.5 m, x needs 5.5 m (1 m margin).
// Positions: metres past the box far edge along x's path; a vehicle's position is its rear.
using System;
using System.Collections.Generic;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal struct T088Data : ICarryOnData
    {
        public CarryOnVehicle[] V;
        public CarryOnItem[] I;
        public CarryOnAnswer[] A;
        public int VehicleCount => V.Length;
        public CarryOnVehicle GetVehicle(int i) => V[i];
        public CarryOnItem GetItem(int k) => I[k];
        public CarryOnAnswer GetAnswer(int i) => A[i];
        public void SetAnswer(int i, CarryOnAnswer a) => A[i] = a;
    }

    internal sealed class T088Scene
    {
        public const float Car = 4.5f;
        /// <summary>The scan's credit time step today (JRWholeJunction ScanLane: GetBrakingDistance(its CarData, v, x's safeTimeStep));
        /// safeTimeStep = 4/15 s + the driving style's safety time, typical 0.3 s (range 0.367-0.767 s, BoxEase / ZipStock).</summary>
        public const float SafeStep = StopPoint.GameStep + 0.3f;
        private readonly List<CarryOnVehicle> _v = new List<CarryOnVehicle>();
        private readonly List<CarryOnItem[]> _items = new List<CarryOnItem[]>();
        private CarryOnItem[] _x = new CarryOnItem[0];
        public float Sight = 100f;

        /// <summary>Adds a vehicle (km/h now, one and two updates ago; NaN = no history); returns its index.</summary>
        public int Add(float rear, float kmh, float kmh1, float kmh2, bool seen = true, float length = Car, float braking = 15f)
        {
            float v = kmh / 3.6f;
            _v.Add(new CarryOnVehicle
            {
                Speed = v, Speed1 = kmh1 / 3.6f, Speed2 = kmh2 / 3.6f, Length = length, Rear = rear, Front = rear + length, Seen = seen,
                BrakingCredit = CarryOn.StockBraking(v, braking, SafeStep),
            });
            _items.Add(new CarryOnItem[0]);
            return _v.Count - 1;
        }

        public int Steady(float rear, float kmh, bool seen = true, float length = Car, float braking = 15f) => Add(rear, kmh, kmh, kmh, seen, length, braking);
        public void Path(int i, params CarryOnItem[] items) => _items[i] = items;
        public void XPath(params CarryOnItem[] items) => _x = items;

        public CarryOnResult Run(out T088Data data)
        {
            var all = new List<CarryOnItem>();
            var vs = _v.ToArray();
            for (int i = 0; i < vs.Length; i++)
            {
                vs[i].ItemStart = all.Count;
                vs[i].ItemCount = _items[i].Length;
                all.AddRange(_items[i]);
            }
            var scene = new CarryOnScene
            {
                SightEnd = Sight, WalkingPace = StopPoint.DefaultWalkingPace, Margin = RoomScan.DefaultMargin, XLength = Car,
                XItemStart = all.Count, XItemCount = _x.Length,
            };
            all.AddRange(_x);
            data = new T088Data { V = vs, I = all.ToArray(), A = new CarryOnAnswer[vs.Length] };
            return CarryOn.Decide(in scene, ref data);
        }

        public CarryOnResult Run() => Run(out _);
    }

    internal static partial class Program
    {
        private static bool Near088(float a, float b) => Math.Abs(a - b) < 0.01f;

        private static void JrT088CarryOnTests()
        {
            float nan = float.NaN;

            // Case 1: x, c1, [c2 c3 hidden], bus B steady 30 with its front hidden, green at 60, nothing known past -> Ease.
            {
                var s = new T088Scene();
                int c1 = s.Steady(0.5f, 10f);
                int c2 = s.Steady(6f, 10f, seen: false);
                int c3 = s.Steady(12f, 10f, seen: false);
                int b = s.Steady(18f, 30f, length: 12f, braking: 12f);
                s.Path(c1, CarryOnItem.Car(c2, 6f), CarryOnItem.Car(c3, 12f), CarryOnItem.Car(b, 18f), CarryOnItem.Light(CarryOnSignal.Go, 60f));
                s.Path(b, CarryOnItem.HiddenSpan(30f, 45f), CarryOnItem.Light(CarryOnSignal.Go, 60f));
                s.XPath(CarryOnItem.Car(c1, 0.5f), CarryOnItem.Car(c2, 6f), CarryOnItem.Car(c3, 12f), CarryOnItem.Car(b, 18f));
                CarryOnResult r = s.Run(out T088Data d);
                Check(d.A[b].Kind == CarryOnAnswerKind.NotYes && d.A[b].Reason == CarryOnReason.NothingKnown, "JR-T-088 case 1: bus with hidden front past a green, nothing known -> NotYes");
                Check(d.A[c1].Kind == CarryOnAnswerKind.NotYes && d.A[c1].ViaHidden && !d.A[c1].StopKnown, "JR-T-088 case 1: c1 follows the bus past hidden c2/c3 -> NotYes, P unknown");
                Check(r.Verdict == CarryOnVerdict.Ease && r.Decider == c1 && !r.StopKnown, "JR-T-088 case 1: x eases");
            }
            // Case 2: the black car turns off x's path: nothing seen on x's path -> Go unlimited.
            {
                var s = new T088Scene();
                int k = s.Steady(1f, 15f);
                s.Path(k, CarryOnItem.Clear(6f, 100f));
                s.XPath(CarryOnItem.Clear(0f, 100f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Go && r.Unlimited && r.Decider == -1 && r.Reason == CarryOnReason.NothingSeen, "JR-T-088 case 2: car turning off x's path -> Go");
            }
            // Case 3: car braking at 20 km/h for a turn, clear road -> Go.
            {
                var s = new T088Scene();
                int c = s.Add(1f, 20f, 24f, 28f);
                s.Path(c, CarryOnItem.Clear(6f, 100f));
                s.XPath(CarryOnItem.Car(c, 1f));
                CarryOnResult r = s.Run(out T088Data d);
                Check(d.A[c].Kind == CarryOnAnswerKind.Yes && d.A[c].Reason == CarryOnReason.ClearRoad, "JR-T-088 case 3: braking at 20 with clear road -> Yes");
                Check(r.Verdict == CarryOnVerdict.Go && r.Unlimited, "JR-T-088 case 3: x goes");
            }
            // Case 4: car at 4 km/h speeding up, clear road -> Go.
            {
                var s = new T088Scene();
                int c = s.Add(0.5f, 4f, 3f, 2f);
                s.Path(c, CarryOnItem.Clear(5f, 100f));
                s.XPath(CarryOnItem.Car(c, 0.5f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Go && r.Unlimited && r.Reason == CarryOnReason.ClearRoad, "JR-T-088 case 4: 4 km/h speeding up, clear road -> Go");
            }
            // Case 5: car standing, clear road -> Wait.
            {
                var s = new T088Scene();
                int c = s.Add(1f, 0f, 0f, 0f);
                s.Path(c, CarryOnItem.Clear(6f, 100f));
                s.XPath(CarryOnItem.Car(c, 1f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Wait && r.Reason == CarryOnReason.Standing && r.StopKnown && Near088(r.Stop, 1f), "JR-T-088 case 5: standing car, clear road -> Wait, P = rear");
            }
            // Case 6: as 1, bus braking at 20, no control within sight -> Ease, P = c1 rear + braking.
            {
                var s = new T088Scene();
                int c1 = s.Steady(0.5f, 10f);
                int c2 = s.Steady(6f, 10f, seen: false);
                int b = s.Add(12f, 20f, 25f, 30f, length: 12f, braking: 12f);
                s.Path(c1, CarryOnItem.Car(c2, 6f), CarryOnItem.Car(b, 12f));
                s.Path(b, CarryOnItem.HiddenSpan(24f, 40f));
                s.XPath(CarryOnItem.Car(c1, 0.5f));
                CarryOnResult r = s.Run(out T088Data d);
                float want = 0.5f + CarryOn.StockBraking(10f / 3.6f, 15f, T088Scene.SafeStep);
                Check(d.A[b].Reason == CarryOnReason.NothingKnown, "JR-T-088 case 6: braking bus, nothing known -> NotYes");
                Check(r.Verdict == CarryOnVerdict.Ease && !r.StopKnown && Near088(r.Stop, want), "JR-T-088 case 6: x eases, P = c1 rear + braking (" + r.Stop + ")");
            }
            // Case 7: car at 2 m, 30 km/h, red at 40, road between seen -> Go, P = 35.5.
            {
                var s = new T088Scene();
                int c = s.Steady(2f, 30f);
                s.Path(c, CarryOnItem.Light(CarryOnSignal.Stop, 40f));
                s.XPath(CarryOnItem.Car(c, 2f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Go && !r.Unlimited && r.StopKnown && Near088(r.Stop, 35.5f) && r.Reason == CarryOnReason.RedLight,
                    "JR-T-088 case 7: red at 40 -> Go, P = 35.5 (" + r.Stop + ")");
            }
            // Case 8: car at 3 m, 30 km/h, green at 20, clear road past -> Go.
            {
                var s = new T088Scene();
                int c = s.Steady(3f, 30f);
                s.Path(c, CarryOnItem.Light(CarryOnSignal.Go, 20f), CarryOnItem.Clear(20f, 100f));
                s.XPath(CarryOnItem.Car(c, 3f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Go && r.Unlimited, "JR-T-088 case 8: green then clear road -> Go");
            }
            // Case 9: c at 1 m, 20 km/h; second box 12-20; D standing at 25 at a red at 31 -> Go, P = 7.5 (c waits before the box).
            {
                var s = new T088Scene();
                int c = s.Steady(1f, 20f);
                int dd = s.Add(25f, 0f, 0f, 0f);
                s.Path(c, CarryOnItem.BoxAt(12f, 20f), CarryOnItem.Car(dd, 25f));
                s.Path(dd, CarryOnItem.Stop(31f));
                s.XPath(CarryOnItem.Car(c, 1f), CarryOnItem.Car(dd, 25f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Go && r.StopKnown && Near088(r.Stop, 7.5f) && r.Reason == CarryOnReason.FollowsNotYes,
                    "JR-T-088 case 9: packed before the second box -> Go, P = 7.5 (" + r.Stop + ")");
            }
            // Case 10: c, a hidden car at 7, D standing at 14 (seen), green at 40. c follows D's NotYes through the hidden car, so its
            // P is not packed behind D: P = c rear + its stock credit (GetBrakingDistance, safe step). (a) c rear 0.5 at 15 km/h:
            // P = 0.5 + 0.58 + 2.36 = 3.44 -> Ease. (b) c rear 1 at 25 km/h: P = 1 + 1.61 + 3.94 = 6.54 >= 5.5 -> Go, same mechanism.
            for (int variant = 0; variant < 2; variant++)
            {
                float rear = variant == 0 ? 0.5f : 1f, kmh = variant == 0 ? 15f : 25f;
                var s = new T088Scene();
                int c = s.Steady(rear, kmh);
                int h = s.Steady(7f, kmh, seen: false);
                int dd = s.Add(14f, 0f, 0f, 0f);
                s.Path(c, CarryOnItem.Car(h, 7f), CarryOnItem.Car(dd, 14f), CarryOnItem.Light(CarryOnSignal.Go, 40f));
                s.Path(dd, CarryOnItem.Light(CarryOnSignal.Go, 40f));
                s.XPath(CarryOnItem.Car(c, rear), CarryOnItem.Car(h, 7f), CarryOnItem.Car(dd, 14f));
                CarryOnResult r = s.Run(out T088Data d);
                float p10 = rear + CarryOn.StockBraking(kmh / 3.6f, 15f, T088Scene.SafeStep);
                CarryOnVerdict want = variant == 0 ? CarryOnVerdict.Ease : CarryOnVerdict.Go;
                Check(d.A[c].Reason == CarryOnReason.FollowsNotYes && d.A[c].ViaHidden && d.A[c].Via == dd && !r.StopKnown && r.Decider == c
                    && Near088(r.Stop, p10) && r.Verdict == want,
                    "JR-T-088 case 10" + (variant == 0 ? "a" : "b") + ": standing D past a hidden car -> P = rear + stock credit " + r.Stop + " -> " + want);
            }
            // Case 11: as 10, D steady at 25 with clear road -> Go.
            {
                var s = new T088Scene();
                int c = s.Steady(1f, 25f);
                int h = s.Steady(7f, 25f, seen: false);
                int dd = s.Steady(14f, 25f);
                s.Path(c, CarryOnItem.Car(h, 7f), CarryOnItem.Car(dd, 14f));
                s.Path(dd, CarryOnItem.Clear(19f, 100f));
                s.XPath(CarryOnItem.Car(c, 1f));
                CarryOnResult r = s.Run(out T088Data d);
                Check(d.A[c].Kind == CarryOnAnswerKind.Yes && d.A[c].ViaHidden && r.Verdict == CarryOnVerdict.Go && r.Unlimited,
                    "JR-T-088 case 11: D steady with clear road, seen past the hidden car -> Go");
            }
            // Case 12: car standing at a green, waiting to turn across oncoming traffic -> Wait.
            {
                var s = new T088Scene();
                int c = s.Add(2f, 0f, 0f, 0f);
                s.Path(c, CarryOnItem.Light(CarryOnSignal.Go, 6.5f), CarryOnItem.YieldMust(7f));
                s.XPath(CarryOnItem.Car(c, 2f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Wait && Near088(r.Stop, 2f), "JR-T-088 case 12: standing turner at a green -> Wait");
            }
            // Case 12b: moving towards the give-way it must make -> NotYes at the line, packed.
            {
                var s = new T088Scene();
                int c = s.Steady(1f, 15f);
                s.Path(c, CarryOnItem.Light(CarryOnSignal.Go, 8f), CarryOnItem.YieldMust(9f));
                s.XPath(CarryOnItem.Car(c, 1f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Ease && r.Reason == CarryOnReason.GiveWayMust && r.StopKnown && Near088(r.Stop, 4.5f),
                    "JR-T-088 case 12b: moving turner, give-way at 9 -> Ease, P = 4.5");
            }

            // Edge: braking exactly at walking pace -> NotYes (walking pace), x eases (car moving).
            {
                var s = new T088Scene();
                int c = s.Add(0.5f, 5f, 7f, 9f);
                s.Path(c, CarryOnItem.Clear(5f, 100f));
                s.XPath(CarryOnItem.Car(c, 0.5f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Ease && r.Reason == CarryOnReason.WalkingPace, "JR-T-088 edge: braking at exactly walking pace -> NotYes, Ease");
            }
            // Edge: speeding up at 2 km/h, clear road -> Go; same speed with no history -> not speeding up -> Ease.
            {
                var s = new T088Scene();
                int c = s.Add(0.5f, 2f, 1f, 0.5f);
                s.Path(c, CarryOnItem.Clear(5f, 100f));
                s.XPath(CarryOnItem.Car(c, 0.5f));
                Check(s.Run().Verdict == CarryOnVerdict.Go, "JR-T-088 edge: 2 km/h speeding up, clear road -> Go");
                var s2 = new T088Scene();
                int c2 = s2.Add(0.5f, 2f, nan, nan);
                s2.Path(c2, CarryOnItem.Clear(5f, 100f));
                s2.XPath(CarryOnItem.Car(c2, 0.5f));
                Check(s2.Run().Reason == CarryOnReason.WalkingPace, "JR-T-088 edge: 2 km/h without history = not speeding up -> NotYes");
                var s3 = new T088Scene();
                int c3 = s3.Add(0.5f, 2f, 1f, 1.5f);
                s3.Path(c3, CarryOnItem.Clear(5f, 100f));
                s3.XPath(CarryOnItem.Car(c3, 0.5f));
                Check(s3.Run().Reason == CarryOnReason.WalkingPace, "JR-T-088 edge: rose once after a fall (two-update rule) -> not speeding up");
            }
            // Edge: nothing known within the radius (clear road starts past the sight end) -> NotYes, Ease.
            {
                var s = new T088Scene { Sight = 50f };
                int c = s.Steady(1f, 20f);
                s.Path(c, CarryOnItem.Light(CarryOnSignal.Go, 30f), CarryOnItem.Light(CarryOnSignal.Stop, 55f), CarryOnItem.Clear(60f, 100f));
                s.XPath(CarryOnItem.Car(c, 1f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Ease && r.Reason == CarryOnReason.NothingKnown && !r.StopKnown, "JR-T-088 edge: nothing known within sight -> Ease");
            }
            // Edge: packing that would land on a zebra waits before it: D standing at 20, zebra 10-16 -> c rear 5.5 = needed -> Go.
            {
                var s = new T088Scene();
                int c = s.Steady(1f, 20f);
                int dd = s.Add(20f, 0f, 0f, 0f);
                s.Path(c, CarryOnItem.ZebraAt(10f, 16f, false), CarryOnItem.Car(dd, 20f));
                s.XPath(CarryOnItem.Car(c, 1f));
                CarryOnResult r = s.Run();
                Check(r.Verdict == CarryOnVerdict.Go && r.StopKnown && Near088(r.Stop, 5.5f), "JR-T-088 edge: chain packing stops before an empty zebra -> P = 5.5 (" + r.Stop + ")");
            }
            // Edge: two-vehicle chain packs nose to tail behind a standing car (any processing order).
            {
                var s = new T088Scene();
                int c1 = s.Steady(0.5f, 20f);
                int c2 = s.Steady(8f, 20f);
                int dd = s.Add(20f, 0f, 0f, 0f);
                s.Path(c1, CarryOnItem.Car(c2, 8f), CarryOnItem.Car(dd, 20f));
                s.Path(c2, CarryOnItem.Car(dd, 20f));
                s.XPath(CarryOnItem.Car(c1, 0.5f));
                CarryOnResult r = s.Run(out T088Data d);
                Check(Near088(d.A[c2].Stop, 14.5f) && r.Verdict == CarryOnVerdict.Go && Near088(r.Stop, 9f), "JR-T-088 edge: chain packed, c2 14.5, c1 9 -> Go (" + r.Stop + ")");
            }
            // Edge: people on a zebra -> NotYes at the zebra, packed before it.
            {
                var s = new T088Scene();
                int c = s.Steady(0.5f, 20f);
                s.Path(c, CarryOnItem.ZebraAt(8f, 12f, true), CarryOnItem.Clear(12f, 100f));
                s.XPath(CarryOnItem.Car(c, 0.5f));
                CarryOnResult r = s.Run();
                Check(r.Reason == CarryOnReason.ZebraPeople && r.Verdict == CarryOnVerdict.Ease && Near088(r.Stop, 3.5f), "JR-T-088 edge: people at a zebra -> Ease, P = 3.5");
            }
            // Edge: hidden span then a red -> NotYes, P unknown (rear + braking); hidden span then clear road only -> NothingKnown.
            {
                var s = new T088Scene();
                int c = s.Steady(1f, 20f);
                s.Path(c, CarryOnItem.HiddenSpan(6f, 20f), CarryOnItem.Light(CarryOnSignal.Stop, 40f));
                s.XPath(CarryOnItem.Car(c, 1f));
                CarryOnResult r = s.Run();
                Check(r.Reason == CarryOnReason.RedLight && !r.StopKnown && r.Verdict == CarryOnVerdict.Ease, "JR-T-088 edge: red past a hidden span -> NotYes, P unknown");
                var s2 = new T088Scene();
                int c2 = s2.Steady(1f, 20f);
                s2.Path(c2, CarryOnItem.HiddenSpan(6f, 20f), CarryOnItem.Clear(20f, 100f));
                s2.XPath(CarryOnItem.Car(c2, 1f));
                Check(s2.Run().Reason == CarryOnReason.NothingKnown, "JR-T-088 edge: clear road past a hidden span is not known -> NothingKnown");
            }
            // Ruling (b): a clear stretch short of the sight end is looked past (a red after it decides; nothing after it = not known).
            {
                var s = new T088Scene();
                int c = s.Steady(1f, 20f);
                s.Path(c, CarryOnItem.Clear(6f, 30f), CarryOnItem.Light(CarryOnSignal.Stop, 30f));
                s.XPath(CarryOnItem.Car(c, 1f));
                CarryOnResult r = s.Run();
                Check(r.Reason == CarryOnReason.RedLight && r.StopKnown && Near088(r.Stop, 25.5f), "JR-T-088 ruling b: short clear stretch then red -> NotYes, P 25.5");
                var s2 = new T088Scene();
                int c2 = s2.Steady(1f, 20f);
                s2.Path(c2, CarryOnItem.Clear(6f, 30f));
                s2.XPath(CarryOnItem.Car(c2, 1f));
                Check(s2.Run().Reason == CarryOnReason.ClearRoad, "JR-T-088 owner ruling 1 Dec (was ruling b NothingKnown): clear only to 30 of 100 m sight -> Yes");
                Check(CarryOn.ClearRoadSaysYes(CarryOnItem.Clear(6f, 100f), false, 100f) && !CarryOn.ClearRoadSaysYes(CarryOnItem.Clear(6f, 100f), true, 100f),
                    "JR-T-088 ruling b: clear to the sight end says Yes unless behind a hidden span");
            }
            // Owner ruling 1 Dec: seen clear front -> Yes without clear road to the sight end.
            {
                Check(!CarryOn.ClearRoadNeedsFullSight && CarryOn.ClearRoadSaysYes(CarryOnItem.Clear(6f, 30f), false, 100f),
                    "JR-T-088 owner ruling 1 Dec: switch off, a short seen-clear stretch counts");
                // (1) clear front, then a hidden span, no controls -> Yes.
                var s = new T088Scene();
                int c = s.Steady(1f, 20f);
                s.Path(c, CarryOnItem.Clear(5.5f, 20f), CarryOnItem.HiddenSpan(20f, 45f));
                s.XPath(CarryOnItem.Car(c, 1f));
                CarryOnResult r = s.Run(out T088Data d);
                Check(d.A[c].Kind == CarryOnAnswerKind.Yes && d.A[c].Reason == CarryOnReason.ClearFrontPastHidden && d.A[c].ViaHidden
                    && r.Verdict == CarryOnVerdict.Go && r.Unlimited, "JR-T-088 owner ruling 1 Dec: clear front then hidden span, no controls -> Yes, Go");
                // (2) clear front, then a red at 30 -> NotYes, packed front AT the line: P = 30 - 4.5 = 25.5.
                var s2 = new T088Scene();
                int c2 = s2.Steady(1f, 20f);
                s2.Path(c2, CarryOnItem.Clear(5.5f, 30f), CarryOnItem.Light(CarryOnSignal.Stop, 30f));
                s2.XPath(CarryOnItem.Car(c2, 1f));
                CarryOnResult r2 = s2.Run(out T088Data d2);
                Check(d2.A[c2].Kind == CarryOnAnswerKind.NotYes && r2.Reason == CarryOnReason.RedLight && r2.StopKnown && Near088(r2.Stop, 25.5f)
                    && r2.Verdict == CarryOnVerdict.Go && !r2.Unlimited, "JR-T-088 owner ruling 1 Dec: clear front then red -> NotYes, P packed 25.5 (" + r2.Stop + ")");
                // (2b) clear front, hidden span, then a red -> NotYes, P unknown (the hidden span stays between).
                var s2b = new T088Scene();
                int c2b = s2b.Steady(1f, 20f);
                s2b.Path(c2b, CarryOnItem.Clear(5.5f, 15f), CarryOnItem.HiddenSpan(15f, 25f), CarryOnItem.Light(CarryOnSignal.Stop, 30f));
                s2b.XPath(CarryOnItem.Car(c2b, 1f));
                CarryOnResult r2b = s2b.Run();
                Check(r2b.Reason == CarryOnReason.RedLight && !r2b.StopKnown, "JR-T-088 owner ruling 1 Dec: clear front, hidden span, red -> NotYes, P unknown");
                // (3) hidden directly in front, nothing else -> NotYes (front not known), unchanged.
                var s3 = new T088Scene();
                int c3 = s3.Steady(1f, 20f);
                s3.Path(c3, CarryOnItem.HiddenSpan(5.5f, 40f));
                s3.XPath(CarryOnItem.Car(c3, 1f));
                CarryOnResult r3 = s3.Run(out T088Data d3);
                Check(d3.A[c3].Kind == CarryOnAnswerKind.NotYes && d3.A[c3].Reason == CarryOnReason.NothingKnown && r3.Verdict == CarryOnVerdict.Ease,
                    "JR-T-088 owner ruling 1 Dec: hidden directly in front, nothing else -> NotYes, Ease");
            }
            // Edge: an unseen car nearest on x's path is skipped; the next seen car decides. Amber = NotYes. Loop = Cycle.
            {
                var s = new T088Scene();
                int h = s.Steady(1f, 20f, seen: false);
                int c = s.Steady(8f, 20f);
                s.Path(c, CarryOnItem.Light(CarryOnSignal.Amber, 30f));
                s.XPath(CarryOnItem.Car(h, 1f), CarryOnItem.Car(c, 8f));
                CarryOnResult r = s.Run();
                Check(r.Decider == c && r.Reason == CarryOnReason.AmberLight && r.Verdict == CarryOnVerdict.Go && Near088(r.Stop, 25.5f), "JR-T-088 edge: unseen nearest skipped, amber at 30 -> P 25.5");
                var s2 = new T088Scene();
                int a = s2.Steady(1f, 20f);
                int b = s2.Steady(8f, 20f);
                s2.Path(a, CarryOnItem.Car(b, 8f));
                s2.Path(b, CarryOnItem.Car(a, 1f));
                s2.XPath(CarryOnItem.Car(a, 1f));
                Check(s2.Run().Reason == CarryOnReason.Cycle, "JR-T-088 edge: vehicles referring to each other -> Cycle NotYes");
            }
        }
    }
}
