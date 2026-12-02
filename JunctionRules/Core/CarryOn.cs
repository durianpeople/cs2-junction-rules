namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-088 (owner-approved rule, 1 Dec 2026): "will this vehicle carry on?" for the box room test. Pure decision, no data
    /// gathering: the job (Systems step) fills an <see cref="ICarryOnData"/> and calls <see cref="Decide{T}"/>.
    ///
    /// For each vehicle the deciding car x SEES (processed far to near; any order works, a fixed-point pass resolves
    /// references), using only what x can see, the answer is <see cref="CarryOnAnswerKind.Yes"/> or NotYes:
    /// Step 1, its own motion: standing, or at or below the walking pace AND not speeding up (braking at walking pace included)
    /// -> NotYes. Speeding up = the speed rose over the last update and did not fall the update before (two-update history as
    /// StopPoint's brake lights; no history = not speeding up).
    /// Step 2, the first thing on ITS OWN path (<see cref="CarryOnItem"/> list, sorted by position):
    /// seen vehicle -> its answer; seen clear road / green light / another box / a junction with no sign / an empty zebra
    /// -> look past; red / amber light, stop line, give-way exit, a give-way it must make, people at a zebra -> NotYes;
    /// a hidden span (or an unseen vehicle) -> skip it and take the nearest KNOWN thing further along: a seen vehicle (its
    /// answer) or a junction control (red / amber / stop line / give-way -> NotYes; green, no sign -> look past).
    /// End of the walk (end of items or the sight end): OWNER RULING 1 Dec 2026, "seen clear front": if clear road was seen
    /// before any hidden span (<see cref="ClearRoadSaysYes"/>), the answer is Yes, even when a hidden span follows it
    /// (it does NOT need clear road to the sight end). Clear road only after a hidden span is not "known enough"; with no
    /// seen-clear front, nothing known within sight -> NotYes (NothingKnown).
    /// Stop point P (where its rear will stand, metres past the box far edge): KNOWN when the reason is a seen line or a seen
    /// stopping vehicle with a known P, and nothing hidden on the way: packed (front at the line, or 1 m behind the stopping
    /// vehicle's rear), moved back to stand before any box / zebra its body would overlap (as RoomScan.PackedRoom). Standing /
    /// walking pace: its rear. Otherwise its rear + its stock braking distance (the caller's GetBrakingDistance credit).
    /// x: nothing seen on its path, or the nearest seen vehicle says Yes -> Go (unlimited); else Go iff P >= x length +
    /// margin, else Ease (nearest vehicle moving) or Wait (standing). Emergency vehicles are exempt: the caller skips them.
    /// Burst-safe: structs, no managed allocation, no recursion.
    /// </summary>
    public static class CarryOn
    {
        /// <summary>Spacing behind a stopping vehicle when packing (m): the game's CheckSpace +1 m (RoomScan.Spacing).</summary>
        public const float Spacing = RoomScan.Spacing;

        /// <summary>
        /// Speeding up: the speed rose over the latest update (<paramref name="speed1"/> -> <paramref name="speed"/>) and did not
        /// fall over the one before (<paramref name="speed2"/> -> <paramref name="speed1"/>). NaN history = not speeding up.
        /// </summary>
        public static bool SpeedingUp(float speed, float speed1, float speed2)
        {
            if (float.IsNaN(speed1) || float.IsNaN(speed2)) return false;
            return speed > speed1 && speed1 >= speed2;
        }

        /// <summary>Step 1: its own motion says NotYes (standing, or at / below walking pace and not speeding up).</summary>
        public static bool SlowSelf(in CarryOnVehicle v, float walkingPace)
        {
            if (!(v.Speed > StopPoint.StandingSpeed)) return true;
            return StopPoint.Stands(v.Speed, walkingPace) && !SpeedingUp(v.Speed, v.Speed1, v.Speed2);
        }

        /// <summary>
        /// OWNER RULING 1 Dec 2026 (replaces main ruling (b)): false = "seen clear front -> Yes": a clear stretch seen before
        /// any hidden span lets the walk end in Yes without clear road to the sight end; the walk still looks past it, so a
        /// seen vehicle or a red / amber / stop line / give-way further on decides first. true = the old ruling (b): only clear
        /// road seen to (or past) the sight end counts.
        /// </summary>
        public const bool ClearRoadNeedsFullSight = false;

        /// <summary>
        /// The ONE clear-road branch: does this ClearTo item make the walk's end a Yes? Never behind a hidden span; with
        /// <see cref="ClearRoadNeedsFullSight"/> only when it reaches the sight end. The walk looks past the item either way.
        /// </summary>
        public static bool ClearRoadSaysYes(in CarryOnItem clear, bool hiddenBefore, float sightEnd)
        {
            if (hiddenBefore) return false;
            return !ClearRoadNeedsFullSight || !(clear.B < sightEnd);
        }

        /// <summary>The game's braking distance (VehicleUtils.GetBrakingDistance): v^2 / (2 b) + v t; b &lt;= 0 = 0.</summary>
        public static float StockBraking(float speed, float braking, float timeStep)
            => speed > 0f && braking > 0f ? 0.5f * speed * speed / braking + speed * timeStep : 0f;

        /// <summary>
        /// Packs a body of <paramref name="length"/> m whose front would be at <paramref name="front"/> so it never overlaps a box
        /// or zebra on the items <paramref name="start"/>..start+count (moved back to stand before each zone it would overlap).
        /// Returns its rear.
        /// </summary>
        public static float PackRear<T>(ref T data, int start, int count, float front, float length) where T : struct, ICarryOnData
        {
            for (int k = start + count - 1; k >= start; k--)
            {
                CarryOnItem it = data.GetItem(k);
                if (it.Kind != CarryOnItemKind.Box && it.Kind != CarryOnItemKind.Zebra) continue;
                if (!(it.A < front)) continue;                  // zone ahead of the body's front
                if (!(it.B > front - length)) continue;         // zone behind the body
                front = it.A;                                   // stands before the zone
            }
            return front - length;
        }

        /// <summary>
        /// Answers every vehicle (<see cref="ICarryOnData.SetAnswer"/>) and decides for x. <paramref name="scene"/> gives x's own
        /// path items, the sight end, the walking pace, the margin and x's whole length.
        /// </summary>
        public static CarryOnResult Decide<T>(in CarryOnScene scene, ref T data) where T : struct, ICarryOnData
        {
            int n = data.VehicleCount;
            for (int i = 0; i < n; i++) data.SetAnswer(i, default);
            for (int pass = 0; pass <= n; pass++)
            {
                bool pending = false, progress = false;
                for (int i = 0; i < n; i++)
                {
                    if (data.GetAnswer(i).Kind != CarryOnAnswerKind.Pending) continue;
                    CarryOnAnswer a = Evaluate(in scene, ref data, i);
                    if (a.Kind == CarryOnAnswerKind.Pending) { pending = true; continue; }
                    data.SetAnswer(i, a);
                    progress = true;
                }
                if (!pending || !progress) break;
            }
            for (int i = 0; i < n; i++)
            {
                if (data.GetAnswer(i).Kind != CarryOnAnswerKind.Pending) continue;
                CarryOnVehicle v = data.GetVehicle(i);
                data.SetAnswer(i, new CarryOnAnswer
                {
                    Kind = CarryOnAnswerKind.NotYes, Reason = CarryOnReason.Cycle, Stop = v.Rear + (v.BrakingCredit > 0f ? v.BrakingCredit : 0f),
                    StopKnown = false, Via = -1,
                });
            }
            return ForX(in scene, ref data);
        }

        private static CarryOnResult ForX<T>(in CarryOnScene scene, ref T data) where T : struct, ICarryOnData
        {
            float needed = scene.XLength + scene.Margin;
            CarryOnResult r = new CarryOnResult { Verdict = CarryOnVerdict.Go, Unlimited = true, Stop = float.MaxValue, Decider = -1, Needed = needed };
            int end = scene.XItemStart + scene.XItemCount;
            for (int k = scene.XItemStart; k < end; k++)
            {
                CarryOnItem it = data.GetItem(k);
                if (it.Kind != CarryOnItemKind.Vehicle) continue;
                int j = it.Vehicle;
                if (j < 0 || j >= data.VehicleCount || !data.GetVehicle(j).Seen) continue;   // not seen by x: not read
                CarryOnAnswer a = data.GetAnswer(j);
                r.Decider = j;
                r.Reason = a.Reason;
                if (a.Kind == CarryOnAnswerKind.Yes) return r;
                r.Unlimited = false;
                r.Stop = a.Stop;
                r.StopKnown = a.StopKnown;
                if (a.Stop >= needed) return r;
                r.Verdict = data.GetVehicle(j).Speed > StopPoint.StandingSpeed ? CarryOnVerdict.Ease : CarryOnVerdict.Wait;
                return r;
            }
            r.Reason = CarryOnReason.NothingSeen;
            return r;
        }

        /// <summary>One vehicle's answer, or Pending when it depends on a vehicle not answered yet.</summary>
        private static CarryOnAnswer Evaluate<T>(in CarryOnScene scene, ref T data, int i) where T : struct, ICarryOnData
        {
            CarryOnVehicle v = data.GetVehicle(i);
            float credit = v.BrakingCredit > 0f ? v.BrakingCredit : 0f;
            if (SlowSelf(in v, scene.WalkingPace))
            {
                return new CarryOnAnswer
                {
                    Kind = CarryOnAnswerKind.NotYes,
                    Reason = v.Speed > StopPoint.StandingSpeed ? CarryOnReason.WalkingPace : CarryOnReason.Standing,
                    Stop = v.Rear, StopKnown = true, Via = -1,
                };
            }
            bool hidden = false, clearFront = false;
            int end = v.ItemStart + v.ItemCount;
            for (int k = v.ItemStart; k < end; k++)
            {
                CarryOnItem it = data.GetItem(k);
                if (!(it.A < scene.SightEnd)) break;            // past the sight: not known
                CarryOnReason line = CarryOnReason.None;
                switch (it.Kind)
                {
                    case CarryOnItemKind.Vehicle:
                    {
                        int j = it.Vehicle;
                        if (j < 0 || j >= data.VehicleCount || j == i || !data.GetVehicle(j).Seen) { hidden = true; continue; }
                        CarryOnAnswer aj = data.GetAnswer(j);
                        if (aj.Kind == CarryOnAnswerKind.Pending) return default;
                        if (aj.Kind == CarryOnAnswerKind.Yes)
                            return new CarryOnAnswer { Kind = CarryOnAnswerKind.Yes, Reason = CarryOnReason.FollowsYes, Stop = float.MaxValue, Via = j, ViaHidden = hidden };
                        CarryOnAnswer na = new CarryOnAnswer { Kind = CarryOnAnswerKind.NotYes, Reason = CarryOnReason.FollowsNotYes, Via = j, ViaHidden = hidden };
                        if (!hidden && aj.StopKnown)
                        {
                            // JR-T-089 3c: A - B = the shift from j's own scan m into this range's (0 but on a rejoined stretch)
                            float rear = PackRear(ref data, v.ItemStart, k - v.ItemStart, aj.Stop + (it.A - it.B) - Spacing, v.Length);
                            na.Stop = rear > v.Rear ? rear : v.Rear;
                            na.StopKnown = true;
                        }
                        else na.Stop = v.Rear + credit;
                        return na;
                    }
                    case CarryOnItemKind.ClearTo:
                        if (ClearRoadSaysYes(in it, hidden, scene.SightEnd)) clearFront = true;
                        continue;                                // look past: what follows may still stop it
                    case CarryOnItemKind.Hidden:
                        hidden = true;
                        continue;
                    case CarryOnItemKind.Signal:
                        if (it.State == CarryOnSignal.Go) continue;
                        line = it.State == CarryOnSignal.Amber ? CarryOnReason.AmberLight : CarryOnReason.RedLight;
                        break;
                    case CarryOnItemKind.Zebra:
                        if (!it.Occupied) continue;
                        line = CarryOnReason.ZebraPeople;
                        break;
                    case CarryOnItemKind.Box:
                    case CarryOnItemKind.Junction:
                        continue;
                    case CarryOnItemKind.StopLine: line = CarryOnReason.StopLine; break;
                    case CarryOnItemKind.GiveWayExit: line = CarryOnReason.GiveWayExit; break;
                    case CarryOnItemKind.GiveWayMust: line = CarryOnReason.GiveWayMust; break;
                    default: continue;
                }
                CarryOnAnswer la = new CarryOnAnswer { Kind = CarryOnAnswerKind.NotYes, Reason = line, Via = -1, ViaHidden = hidden, LineAt = it.A };
                if (!hidden)
                {
                    float rear = PackRear(ref data, v.ItemStart, k - v.ItemStart, it.A, v.Length);
                    la.Stop = rear > v.Rear ? rear : v.Rear;
                    la.StopKnown = true;
                }
                else la.Stop = v.Rear + credit;
                return la;
            }
            if (clearFront)                                     // owner ruling 1 Dec: seen clear front, nothing stops it after
                return new CarryOnAnswer
                {
                    Kind = CarryOnAnswerKind.Yes, Reason = hidden ? CarryOnReason.ClearFrontPastHidden : CarryOnReason.ClearRoad,
                    Stop = float.MaxValue, Via = -1, ViaHidden = hidden,
                };
            return new CarryOnAnswer { Kind = CarryOnAnswerKind.NotYes, Reason = CarryOnReason.NothingKnown, Stop = v.Rear + credit, Via = -1, ViaHidden = hidden };
        }
    }

    /// <summary>JR-T-088: what an item on a vehicle's path is.</summary>
    public enum CarryOnItemKind : byte
    {
        /// <summary>Another vehicle (<see cref="CarryOnItem.Vehicle"/> = its index; not seen by x = a hidden span).</summary>
        Vehicle = 0,
        /// <summary>A signal at A (<see cref="CarryOnItem.State"/>).</summary>
        Signal = 1,
        /// <summary>A stop sign's line at A.</summary>
        StopLine = 2,
        /// <summary>A give-way exit (yield onto a road) at A.</summary>
        GiveWayExit = 3,
        /// <summary>A give-way the vehicle must make at A (turn across oncoming traffic, merging with priority traffic).</summary>
        GiveWayMust = 4,
        /// <summary>Another yellow box [A, B]: look past; nobody packs inside it.</summary>
        Box = 5,
        /// <summary>A zebra [A, B]; <see cref="CarryOnItem.Occupied"/> = people on / at it (NotYes), else look past; nobody packs on it.</summary>
        Zebra = 6,
        /// <summary>A span [A, B] x cannot see.</summary>
        Hidden = 7,
        /// <summary>Clear road seen from A to B.</summary>
        ClearTo = 8,
        /// <summary>A junction with no sign for this vehicle at A: look past.</summary>
        Junction = 9,
    }

    /// <summary>JR-T-088: a signal's state for the vehicle.</summary>
    public enum CarryOnSignal : byte { Go = 0, Stop = 1, Amber = 2 }

    /// <summary>
    /// JR-T-088: one item on a vehicle's own path. Positions in metres past the box far edge along x's path, continuing along
    /// the vehicle's own path where it leaves x's. A vehicle's items are sorted by <see cref="A"/> and start ahead of its front.
    /// </summary>
    public struct CarryOnItem
    {
        public CarryOnItemKind Kind;
        public CarryOnSignal State;
        public bool Occupied;
        public int Vehicle;
        public float A, B;

        /// <summary>A vehicle at its rear <paramref name="at"/>. JR-T-089 3c: B = its rear in its own scan m (A - B = shift into the reader's range).</summary>
        public static CarryOnItem Car(int index, float at) => new CarryOnItem { Kind = CarryOnItemKind.Vehicle, Vehicle = index, A = at, B = at };
        public static CarryOnItem Light(CarryOnSignal state, float at) => new CarryOnItem { Kind = CarryOnItemKind.Signal, State = state, A = at, B = at };
        public static CarryOnItem Stop(float at) => new CarryOnItem { Kind = CarryOnItemKind.StopLine, A = at, B = at };
        public static CarryOnItem YieldExit(float at) => new CarryOnItem { Kind = CarryOnItemKind.GiveWayExit, A = at, B = at };
        public static CarryOnItem YieldMust(float at) => new CarryOnItem { Kind = CarryOnItemKind.GiveWayMust, A = at, B = at };
        public static CarryOnItem BoxAt(float a, float b) => new CarryOnItem { Kind = CarryOnItemKind.Box, A = a, B = b };
        public static CarryOnItem ZebraAt(float a, float b, bool occupied) => new CarryOnItem { Kind = CarryOnItemKind.Zebra, A = a, B = b, Occupied = occupied };
        public static CarryOnItem HiddenSpan(float a, float b) => new CarryOnItem { Kind = CarryOnItemKind.Hidden, A = a, B = b };
        public static CarryOnItem Clear(float a, float b) => new CarryOnItem { Kind = CarryOnItemKind.ClearTo, A = a, B = b };
        public static CarryOnItem JunctionAt(float at) => new CarryOnItem { Kind = CarryOnItemKind.Junction, A = at, B = at };
    }

    /// <summary>JR-T-088: one vehicle (positions in metres past the box far edge along x's path).</summary>
    public struct CarryOnVehicle
    {
        /// <summary>Forward speed now, one update ago, two updates ago (m/s; NaN history = none).</summary>
        public float Speed, Speed1, Speed2;
        /// <summary>Whole length (trailers included), rear and front positions.</summary>
        public float Length, Rear, Front;
        /// <summary>Its stock braking distance at its current speed (caller: VehicleUtils.GetBrakingDistance, safe time step).</summary>
        public float BrakingCredit;
        /// <summary>x sees it.</summary>
        public bool Seen;
        /// <summary>Its own-path items in the flat item list (<see cref="ICarryOnData.GetItem"/>).</summary>
        public int ItemStart, ItemCount;
    }

    /// <summary>JR-T-088: x and the scene.</summary>
    public struct CarryOnScene
    {
        /// <summary>Where x's sight ends along the paths (m past the box far edge); items at or past it are not known.</summary>
        public float SightEnd;
        /// <summary>Walking pace (m/s; 0 = off): StopPoint.WalkingPace(setting).</summary>
        public float WalkingPace;
        /// <summary>Room margin (m) and x's whole length (trailers included).</summary>
        public float Margin, XLength;
        /// <summary>x's own-path items (only its Vehicle items are read: the nearest seen one decides).</summary>
        public int XItemStart, XItemCount;
    }

    public enum CarryOnAnswerKind : byte { Pending = 0, Yes = 1, NotYes = 2 }

    /// <summary>JR-T-088: why a vehicle answered as it did (for WhySlowed later).</summary>
    public enum CarryOnReason : byte
    {
        None = 0,
        /// <summary>Clear road seen in front of it (nothing hidden after it, nothing that stops it within sight).</summary>
        ClearRoad = 1,
        /// <summary>The vehicle in front of it carries on.</summary>
        FollowsYes = 2,
        /// <summary>It stands.</summary>
        Standing = 3,
        /// <summary>At or below walking pace, not speeding up.</summary>
        WalkingPace = 4,
        /// <summary>The vehicle in front of it does not carry on.</summary>
        FollowsNotYes = 5,
        RedLight = 6,
        AmberLight = 7,
        StopLine = 8,
        GiveWayExit = 9,
        GiveWayMust = 10,
        /// <summary>People on / at a zebra in front of it.</summary>
        ZebraPeople = 11,
        /// <summary>Nothing known in front of it within sight.</summary>
        NothingKnown = 12,
        /// <summary>Vehicles that refer to each other in a loop (bad input): NotYes.</summary>
        Cycle = 13,
        /// <summary>x only: no seen vehicle on its path.</summary>
        NothingSeen = 14,
        /// <summary>Owner ruling 1 Dec: clear road seen in front of it, then a hidden span, and nothing known that stops it: Yes.</summary>
        ClearFrontPastHidden = 15,
    }

    /// <summary>JR-T-088: one vehicle's answer.</summary>
    public struct CarryOnAnswer
    {
        public CarryOnAnswerKind Kind;
        public CarryOnReason Reason;
        /// <summary>Its stop point (rear, m past the box far edge); float.MaxValue for Yes.</summary>
        public float Stop;
        /// <summary>P packed from a seen line / seen stopping vehicle (else rear + braking).</summary>
        public bool StopKnown;
        /// <summary>The answer passed through a hidden span.</summary>
        public bool ViaHidden;
        /// <summary>The vehicle whose answer it took (-1 = none).</summary>
        public int Via;
        /// <summary>The line read for a line reason (m).</summary>
        public float LineAt;
    }

    public enum CarryOnVerdict : byte { Go = 0, Ease = 1, Wait = 2 }

    /// <summary>JR-T-088: x's decision.</summary>
    public struct CarryOnResult
    {
        public CarryOnVerdict Verdict;
        /// <summary>Go with unlimited room (nothing seen or the nearest says Yes).</summary>
        public bool Unlimited;
        /// <summary>P (m past the box far edge), and whether it is packed from known facts.</summary>
        public float Stop;
        public bool StopKnown;
        /// <summary>The nearest seen vehicle on x's path (-1 = none) and its reason.</summary>
        public int Decider;
        public CarryOnReason Reason;
        /// <summary>Room x needs (length + margin).</summary>
        public float Needed;
    }

    /// <summary>JR-T-088: the data the decision reads (job: NativeArrays; tests: arrays).</summary>
    public interface ICarryOnData
    {
        int VehicleCount { get; }
        CarryOnVehicle GetVehicle(int i);
        CarryOnItem GetItem(int k);
        CarryOnAnswer GetAnswer(int i);
        void SetAnswer(int i, CarryOnAnswer a);
    }
}
