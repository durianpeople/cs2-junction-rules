using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-061 (JR 1.7.0, owner 26 Nov 2026): walkers on a ROAD PAVEMENT give way to cars coming along the building route. The
    /// JR-T-058 rule (the whole car route between the road and the building entry is car space; walkers give way there like a
    /// pedestrian crossing a road with no zebra) reaches the pavement mouth: for every access lane a walker's way crosses (any
    /// walking lane), the mouth corridor closes for every candidate car whose path takes that access, measured ALONG ITS ROUTE:
    /// <list type="bullet">
    /// <item>road side: the road lane the access branches off (up to the branch point) and its parallel lanes of the same
    ///   carriageway (lane changes), then backwards through the node lanes into the previous edge(s), as far as
    ///   <see cref="Reach"/>; lot side: the building / lot lanes that end where a way-out access lane starts, backwards the same way.
    ///   Static per access lane (Systems/AccessClearSystem.cs MouthStatic.Route, kept with JR-T-059's invalidation), at most
    ///   <see cref="MaxLanes"/> lanes, each with its along-route metres to the crossing (<see cref="Gap"/>).</item>
    /// <item>dynamic per update: the cars on those lanes (LaneObject buffers; parked cars are on parking lanes, never read; at most
    ///   <see cref="MaxCarsChecked"/> per corridor), a car counts only when its current or navigation lanes / path elements
    ///   really reach the access lane (a car going straight past never closes it).</item>
    /// <item>"early enough" (<see cref="Lead"/>): closed when the car's along-route gap to the crossing is within
    ///   lead = v^2/(2b) + v*tau + v*(clear + margin): the car's stop distance with the per-class braking b of its prefab
    ///   (CarData.m_Braking: 15 cars / taxis / bikes, 13 vans / trucks / ambulances / post, 12 buses / garbage / fire, 20 police,
    ///   9 hearses: JR_braking_research 2.1), tau = <see cref="Tau"/> (the game's safeTimeStep = 4/15 + safety time, 0.37-0.77 s
    ///   per driver, research 2.3: the upper end, so every driver gets the walker's wait in time), the walker's time across the
    ///   corridor <see cref="AccessCorridor.ClearSeconds"/> (2.5 s: ~3 m car + margins at 1.3 m/s) and
    ///   <see cref="UnmarkedCrossing.MarginSeconds"/> (1 s). A slow car far away is outside its own lead: the walker goes. The
    ///   walker waits at the corridor's EDGE (AccessCorridor.Entry / JudgeWay, unchanged).</item>
    /// <item>height (<see cref="HeightBand"/>): a corridor segment and a walker point further apart in height than 2 m never meet,
    ///   wherever corridors are judged (mouth, route, pavement route, B2's feeder search). ParkingHall03's floors are 5 m apart
    ///   (live road graph: decks at y 605, 610, ..., 635); 2 m is under half a floor (0.5 m spare each way for kerbs and the
    ///   pavement step) and a 15 % ramp stays within the band for 13 m, so a car coming down a ramp to the walker's floor still
    ///   closes the corridor where it reaches that floor. The filter is on the corridor geometry (where the car will be), not on
    ///   the car's own current height: a car on the ramp above is coming to this floor and must close it.</item>
    /// </list>
    /// Pure C# (no Unity); the system and the offline model use the same code.
    /// </summary>
    public static class PavementRoute
    {
        /// <summary>Reaction allowance (s): the game's safeTimeStep upper end (4/15 + 0.5; JR_braking_research 2.3, fits median 0.48).</summary>
        public const float Tau = 0.767f;

        /// <summary>Along-route metres searched back from the crossing (the lead of a car at 72 km/h with b = 15: 13.3 + 15.3 + 70 = 98.7 m).</summary>
        public const float Reach = 100f;

        /// <summary>Most route lanes per access lane (static; the rest of the graph is not read, counted).</summary>
        public const int MaxLanes = 24;

        /// <summary>Most owner entities (edges, nodes, buildings) scanned for lanes by one access lane's static walk.</summary>
        public const int MaxOwnerScans = 24;

        /// <summary>Most cars checked on the route lanes of one corridor per update (more: counted as a cap hit; the corridor stays as found).</summary>
        public const int MaxCarsChecked = 48;

        /// <summary>Most path elements read (from PathOwner.m_ElementIndex) to see that a car far back on the route takes the access lane.</summary>
        public const int MaxPathElements = 12;

        /// <summary>Most lanes an access lane leads onto that are read for a car pulling out / in across the crossing.</summary>
        public const int MaxNextLanes = 4;

        /// <summary>Height band (m): corridor segments further from the walker's height are another level (see the class notes).</summary>
        public const float HeightBand = 2f;

        /// <summary>Stop distance v^2/(2b) + v*tau (m); 0 for v &lt;= 0, b &lt;= 0 = no physical part (reaction only).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float StopDistance(float speed, float braking, float tau)
        {
            if (!(speed > 0f)) return 0f;
            float phys = braking > 0f ? 0.5f * speed * speed / braking : 0f;
            return phys + speed * (tau > 0f ? tau : 0f);
        }

        /// <summary>lead = v^2/(2b) + v*tau + v*(clear + margin) (m).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Lead(float speed, float braking, float tau, float clearTime, float marginSeconds) =>
            StopDistance(speed, braking, tau) + (speed > 0f ? speed : 0f) * ((clearTime > 0f ? clearTime : 0f) + (marginSeconds > 0f ? marginSeconds : 0f));

        /// <summary>The lead with the rule's constants (<see cref="Tau"/>, <see cref="AccessCorridor.ClearSeconds"/>, <see cref="UnmarkedCrossing.MarginSeconds"/>).</summary>
        public static float Lead(float speed, float braking) => Lead(speed, braking, Tau, AccessCorridor.ClearSeconds, UnmarkedCrossing.MarginSeconds);

        /// <summary>
        /// The mouth corridor is closed by this car (JR-T-053's <see cref="AccessCorridor.CarCloses"/>: coming / on the crossing /
        /// waiting / standing for walkers), with the coming reach = <see cref="Lead(float, float)"/>: CarCloses' coming test is
        /// UnmarkedCrossing.CarBlocks (reach = braking + v * (clear + 1 s) &gt;= gap), so braking = <see cref="StopDistance"/> with
        /// tau = <see cref="Tau"/> makes it exactly the lead. gap = along-route metres from the car's front to the crossing start.
        /// </summary>
        public static bool Closes(float gap, bool rearPast, float speed, float braking, bool takes, bool walkerBound, float carLength, out bool waiting) =>
            AccessCorridor.CarCloses(gap, rearPast, speed, StopDistance(speed > 0f ? speed : 0f, braking, Tau), AccessCorridor.ClearSeconds, takes, walkerBound, carLength, out waiting);

        /// <summary>Along-route gap (m) of a car at curve delta x on a route lane: (tEnd - x) * lane length + the lane's metres after its end to the crossing - the car's front offset.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Gap(float tEnd, float x, float laneLength, float after, float front) =>
            (tEnd - x) * laneLength + after - (front > 0f ? front : 0f);

        /// <summary>The car is past the route lane's branch point (on a lane it leaves at tEnd &lt; 1: a car past it goes on along the road).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool PastBranch(float x, float tEnd) => x >= tEnd;

        /// <summary>
        /// Cheap reject before the path read: a moving car whose lead is shorter than its gap, and which is not within
        /// <see cref="AccessClear.WaitReach"/> (a standing / waiting car), cannot close the corridor whichever way it goes.
        /// </summary>
        public static bool TooFar(float gap, float speed, float braking)
        {
            if (gap > Reach) return true;
            bool standing = speed < UnmarkedCrossing.StandingSpeed && speed > -UnmarkedCrossing.StandingSpeed;
            if (standing) return gap > AccessClear.WaitReach;
            return gap > Lead(speed > 0f ? speed : 0f, braking);
        }

        /// <summary>The next lane back (a predecessor ending where this route lane starts) is searched while its exit is within <see cref="Reach"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Expand(float afterOfPredecessor) => afterOfPredecessor < Reach;

        /// <summary>A predecessor's metres after its end: the route lane's own metres up to its exit (tEnd * length) + its after.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float AfterOf(float tEnd, float laneLength, float after) => tEnd * laneLength + after;

        /// <summary>Linear height between two route points (NaN when either is unknown).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Lerp(float a, float b, float t) => float.IsNaN(a) || float.IsNaN(b) ? float.NaN : a + (b - a) * t;

        /// <summary>Two heights are on the same level (within <see cref="HeightBand"/>); unknown (NaN) = same level (never filtered).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool SameLevel(float a, float b)
        {
            if (float.IsNaN(a) || float.IsNaN(b)) return true;
            float d = a - b;
            return d <= HeightBand && d >= -HeightBand;
        }

        /// <summary>A corridor segment (heights ya, yb, at fraction t) and a point at height y are on the same level.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool SameLevel(float ya, float yb, float t, float y) => SameLevel(Lerp(ya, yb, t), y);

        /// <summary>
        /// The hold point never inside another access's mouth on the walker's way: a drive has an in and an out access lane side
        /// by side (the lane's widened access spans, merged per drive, AccessClear.Widened), and holding at the edge of the far
        /// one would park the walker on the near one. tp = the walker, limit = the hold point (curve deltas on their lane): a
        /// limit inside a span the walker is not in moves back to that span's near edge (never behind the walker).
        /// </summary>
        public static float DriveEdge(float tp, float limit, in AccessClear.Spans drives)
        {
            for (int i = 0; i < drives.Count; i++)
            {
                float lo = drives.Lo(i), hi = drives.Hi(i);
                if (!(limit > lo && limit < hi)) continue;
                if (limit >= tp && tp < lo) return lo;
                if (limit <= tp && tp > hi) return hi;
            }
            return limit;
        }

        /// <summary>Seconds to the crossing at the car's speed (+infinity standing or moving away; 0 on it).</summary>
        public static float Eta(float gap, float speed)
        {
            if (!(gap > 0f)) return 0f;
            if (!(speed >= UnmarkedCrossing.StandingSpeed)) return float.PositiveInfinity;
            return gap / speed;
        }

        // ------------------------------------------------------------------ walker readout (JR-T-061 item 5)

        /// <summary>The corridor kinds of the walker readout.</summary>
        public enum Kind : byte { Mouth = 0, Route = 1, PavementRoute = 2, PedStreet = 3 }

        /// <summary>Why one corridor holds a walker or lets them go (the readout's reason per corridor and for the verdict).</summary>
        public enum Reason : byte
        {
            None = 0,
            /// <summary>The corridor is open: no car on its access lane / route lanes closes it.</summary>
            NoCar = 1,
            /// <summary>Open: the nearest car taking the access is farther than its lead (too slow or too far).</summary>
            CarTooSlowOrFar = 2,
            /// <summary>Closed, but the walker's way (8 m ahead) never enters it.</summary>
            NotOnWay = 3,
            /// <summary>Closed, but its segments on the walker's way are on another level (height band).</summary>
            Height = 4,
            /// <summary>Closed, the walker would enter it: held at its edge.</summary>
            Hold = 5,
            /// <summary>In the corridor's margin with the car's body path ahead: held where they stand.</summary>
            HoldHere = 6,
            /// <summary>Inside the car's body path: let through (never trapped; the car waits).</summary>
            InsideSpan = 7,
            /// <summary>In the span the car's own pedestrian test stops it for: let through.</summary>
            StopSpan = 8,
            /// <summary>The car's own blocker is this walker (it waits for them): let through.</summary>
            Blocker = 9,
            /// <summary>In the margin, leaving: not held by this corridor.</summary>
            Leaving = 10,
            /// <summary>A route corridor whose car does not reach the walker's crossing point in time.</summary>
            RouteNotClosing = 11,
            /// <summary>Released: 20 s max wait per walker per building ran out.</summary>
            MaxWait = 12,
            /// <summary>Released: the hard cap (21.5 s) ran out.</summary>
            HardCap = 13,
            /// <summary>The corridor's edge lies farther along the walker's next lane: judged again there.</summary>
            Later = 14,
            /// <summary>Another corridor on the way decided (nearer hold or inside one).</summary>
            OtherCorridor = 15,
        }

        public static string KindText(Kind k) => k == Kind.Route ? "route" : k == Kind.PavementRoute ? "pavement-route" : k == Kind.PedStreet ? "ped-street" : "mouth";

        public static string ReasonText(Reason r)
        {
            switch (r)
            {
                case Reason.NoCar: return "no car";
                case Reason.CarTooSlowOrFar: return "car too slow / far";
                case Reason.NotOnWay: return "not on the walker's way";
                case Reason.Height: return "height (another level)";
                case Reason.Hold: return "hold at the edge";
                case Reason.HoldHere: return "hold here (margin, body path ahead)";
                case Reason.InsideSpan: return "let through: inside the car's path";
                case Reason.StopSpan: return "let through: in the car's stop span";
                case Reason.Blocker: return "let through: the car waits for this walker";
                case Reason.Leaving: return "let through: leaving the margin";
                case Reason.RouteNotClosing: return "route car not closing at this point";
                case Reason.MaxWait: return "let through: 20 s max wait (per building)";
                case Reason.HardCap: return "let through: hard cap 21.5 s";
                case Reason.Later: return "edge on the next lane: judged there";
                case Reason.OtherCorridor: return "another corridor decided";
                default: return "none";
            }
        }

        /// <summary>The per-corridor reason from a verdict (AccessCorridor.JudgeWay) and why it was reached.</summary>
        public static Reason FromVerdict(AccessCorridor.Verdict v, bool carsBlocker, bool inWay)
        {
            switch (v)
            {
                case AccessCorridor.Verdict.Hold: return Reason.Hold;
                case AccessCorridor.Verdict.HoldHere: return Reason.HoldHere;
                case AccessCorridor.Verdict.Leaving: return Reason.Leaving;
                case AccessCorridor.Verdict.Inside: return inWay ? Reason.StopSpan : carsBlocker ? Reason.Blocker : Reason.InsideSpan;
                default: return Reason.NotOnWay;
            }
        }

        /// <summary>One car of the readout.</summary>
        public struct CarRow
        {
            public long Car, Lane;
            public float Gap, Speed, Lead, Eta, Dy;
            public bool Takes, Closes;
        }

        /// <summary>One judged corridor of the readout.</summary>
        public sealed class CorridorRow
        {
            public Kind Kind;
            public long Access, Key, Building, Car, CarLane;
            public bool Closed;
            public float Gap, Speed, Lead, Eta, Dy;
            public Reason Reason;
            public List<CarRow> Cars = new List<CarRow>();
        }

        /// <summary>The walker readout: lane, corridors judged, cars found, verdict + reason (plain data; built on the main thread).</summary>
        public sealed class WalkerReadout
        {
            public long Walker, Lane, LaneOwner;
            public string LanePrefab, OwnerPrefab;
            public uint Frame;
            public float X, Y, Z;
            public string Verdict = "go";
            public Reason Reason;
            public bool Held;
            public float HeldSeconds;
            public List<CorridorRow> Corridors = new List<CorridorRow>();

            public string Json()
            {
                var ci = CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                sb.Append("{\"walker\":\"").Append(Key(Walker)).Append("\",\"frame\":").Append(Frame.ToString(ci));
                sb.Append(",\"position\":[").Append(Num(X)).Append(',').Append(Num(Y)).Append(',').Append(Num(Z)).Append(']');
                sb.Append(",\"lane\":\"").Append(Key(Lane)).Append("\",\"laneOwner\":\"").Append(Key(LaneOwner)).Append('"');
                if (LanePrefab != null) sb.Append(",\"lanePrefab\":\"").Append(Esc(LanePrefab)).Append('"');
                if (OwnerPrefab != null) sb.Append(",\"ownerPrefab\":\"").Append(Esc(OwnerPrefab)).Append('"');
                sb.Append(",\"verdict\":\"").Append(Verdict).Append("\",\"reason\":\"").Append(Esc(ReasonText(Reason))).Append('"');
                sb.Append(",\"held\":").Append(Held ? "true" : "false").Append(",\"heldSeconds\":").Append(Num(HeldSeconds));
                sb.Append(",\"corridors\":[");
                for (int i = 0; i < Corridors.Count; i++)
                {
                    CorridorRow c = Corridors[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"kind\":\"").Append(KindText(c.Kind)).Append("\",\"access\":").Append(KeyOrNull(c.Access));
                    sb.Append(",\"building\":").Append(KeyOrNull(c.Building)).Append(",\"closed\":").Append(c.Closed ? "true" : "false");
                    sb.Append(",\"car\":").Append(KeyOrNull(c.Car)).Append(",\"carLane\":").Append(KeyOrNull(c.CarLane));
                    sb.Append(",\"gap\":").Append(Num(c.Gap)).Append(",\"speed\":").Append(Num(c.Speed)).Append(",\"lead\":").Append(Num(c.Lead));
                    sb.Append(",\"eta\":").Append(Num(c.Eta)).Append(",\"heightDiff\":").Append(Num(c.Dy));
                    sb.Append(",\"reason\":\"").Append(Esc(ReasonText(c.Reason))).Append("\",\"cars\":[");
                    for (int k = 0; k < c.Cars.Count; k++)
                    {
                        CarRow r = c.Cars[k];
                        if (k > 0) sb.Append(',');
                        sb.Append("{\"car\":\"").Append(Key(r.Car)).Append("\",\"lane\":").Append(KeyOrNull(r.Lane));
                        sb.Append(",\"gap\":").Append(Num(r.Gap)).Append(",\"speed\":").Append(Num(r.Speed)).Append(",\"lead\":").Append(Num(r.Lead));
                        sb.Append(",\"eta\":").Append(Num(r.Eta)).Append(",\"heightDiff\":").Append(Num(r.Dy));
                        sb.Append(",\"takesAccess\":").Append(r.Takes ? "true" : "false").Append(",\"closes\":").Append(r.Closes ? "true" : "false").Append('}');
                    }
                    sb.Append("]}");
                }
                sb.Append("]}");
                return sb.ToString();
            }
        }

        /// <summary>"index:version" of an entity key (JunctionWatch key layout: index in the high 32 bits).</summary>
        public static string Key(long k) => JunctionWatch.KeyIndex(k).ToString(CultureInfo.InvariantCulture) + ":" + JunctionWatch.KeyVersion(k).ToString(CultureInfo.InvariantCulture);

        private static string KeyOrNull(long k) => k == 0 ? "null" : "\"" + Key(k) + "\"";

        private static string Num(float v) => float.IsNaN(v) || float.IsInfinity(v) ? "null" : Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture);

        private static string Esc(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s)
            {
                if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
                else if (ch < 0x20) sb.Append(' ');
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        /// <summary>Parses the readout's arguments: null / "{}" = read; {"walker":"index:version"} = track; {"walker":null} / {"clear":true} = stop.</summary>
        public static bool ParseArgs(string json, out bool set, out long walker, out string bad)
        {
            set = false;
            walker = 0;
            bad = null;
            if (string.IsNullOrWhiteSpace(json)) return true;
            string s = json.Trim();
            if (s == "{}") return true;
            if (s.Replace(" ", "").Contains("\"clear\":true")) { set = true; return true; }
            int i = s.IndexOf("\"walker\"", StringComparison.Ordinal);
            if (i < 0) { bad = "expected {\"walker\":\"index:version\"}, {\"walker\":null} or {\"clear\":true}"; return false; }
            int c = s.IndexOf(':', i + 8);
            if (c < 0) { bad = "walker: missing value"; return false; }
            string rest = s.Substring(c + 1).TrimStart();
            set = true;
            if (rest.StartsWith("null", StringComparison.Ordinal)) return true;
            if (!rest.StartsWith("\"", StringComparison.Ordinal)) { bad = "walker: expected \"index:version\""; return false; }
            int e = rest.IndexOf('"', 1);
            if (e < 0) { bad = "walker: unterminated string"; return false; }
            string v = rest.Substring(1, e - 1);
            int colon = v.IndexOf(':');
            if (colon <= 0 || !int.TryParse(v.Substring(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
                || !int.TryParse(v.Substring(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver) || idx <= 0 || ver <= 0)
            { bad = "walker: expected \"index:version\" with positive numbers"; return false; }
            walker = JunctionWatch.Key(idx, ver);
            return true;
        }
    }
}
