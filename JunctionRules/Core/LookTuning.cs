using System.Threading;

namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-040 (1.6.0, owner 22 Nov 2026): the look-ahead settings, packed into one int handed to the navigation job
    /// next to the stage 2 mode (whose 32 bits are all taken). Every field is 0 at its default, so a tuning of 0 (also a
    /// job struct made with <c>default</c>, as the tests do) is exactly the 1.5.0 behaviour.
    /// Bits 0-7: look-ahead distance at a box in steps of <see cref="SightStep"/> m (0 = <see cref="RoomScan.LookPastSightMetres"/>).
    /// Bits 8-15: JR-T-056 (1.6.6, owner ruling 25 Nov 2026) "Walking pace" in km/h + 1 (0 = <see cref="StopPoint.DefaultWalkingPaceKmh"/>,
    /// 5 km/h; 1 = off). Until 1.6.4 these bits held the retired A2 "clearly moving" speed (a different setting key, never read
    /// back into these bits: the int is built from the settings at run time, not saved).
    /// Bits 16-19: give-way look-ahead time in half seconds + 1 (0 = <see cref="ArrivalProjection.StockLookAhead"/>, 2 s).
    /// Bit 20: who blocks the view: 0 = large vehicles only (default), 1 = all vehicles.
    /// Bits 21-24 (JR-T-049, owner ruling 23 Nov 2026): building shadow inset in half metres + 1 (0 = <see cref="DefaultInset"/>, 2 m).
    /// Bit 25 (JR-T-087, owner fix request 30 Nov 2026): 1 = the roundabout entry rule is OFF (default 0 = on).
    /// Pure arithmetic: Burst-safe.
    /// </summary>
    public static class LookTuning
    {
        public const float SightMin = 25f, SightMax = 250f, SightStep = 5f;
        public const float LookAheadMin = 0f, LookAheadMax = 6f, LookAheadStep = 0.5f;
        /// <summary>JR-T-049: "Building shadow inset" (m): 0 = the full lot; default 2 m.</summary>
        public const float InsetMin = 0f, InsetMax = 5f, InsetStep = 0.5f, DefaultInset = 2f;

        private const int SightMask = 0xFF;
        private const int WalkShift = 8, WalkMask = 0xFF << WalkShift;
        private const int AheadShift = 16, AheadMask = 0xF << AheadShift;
        public const int AllVehiclesBit = 1 << 20;
        private const int InsetShift = 21, InsetMask = 0xF << InsetShift;
        /// <summary>JR-T-087: set = "Roundabout entry rule" off.</summary>
        public const int RoundaboutEntryOffBit = 1 << 25;

        /// <summary>As below with the default building shadow inset (2 m).</summary>
        public static int Pack(float sightMetres, float lookAheadSeconds, bool allVehiclesBlock)
            => Pack(sightMetres, lookAheadSeconds, allVehiclesBlock, DefaultInset);

        /// <summary>As below with the default walking pace (5 km/h).</summary>
        public static int Pack(float sightMetres, float lookAheadSeconds, bool allVehiclesBlock, float buildingInsetMetres)
            => Pack(sightMetres, lookAheadSeconds, allVehiclesBlock, buildingInsetMetres, StopPoint.DefaultWalkingPaceKmh);

        /// <summary>As below with the roundabout entry rule on (default).</summary>
        public static int Pack(float sightMetres, float lookAheadSeconds, bool allVehiclesBlock, float buildingInsetMetres, float walkingPaceKmh)
            => Pack(sightMetres, lookAheadSeconds, allVehiclesBlock, buildingInsetMetres, walkingPaceKmh, true);

        /// <summary>The settings as one int (values snapped to the slider steps and clamped to the ranges; defaults = 0).</summary>
        public static int Pack(float sightMetres, float lookAheadSeconds, bool allVehiclesBlock, float buildingInsetMetres, float walkingPaceKmh, bool roundaboutEntryRule)
        {
            int t = 0;
            float w = Clamp(walkingPaceKmh, StopPoint.WalkingPaceKmhMin, StopPoint.WalkingPaceKmhMax);
            int wk = (int)System.Math.Round(w);
            if (wk != StopPoint.DefaultWalkingPaceKmh) t |= ((wk + 1) << WalkShift) & WalkMask;
            float s = Clamp(sightMetres, SightMin, SightMax);
            int si = (int)System.Math.Round(s / SightStep);
            if (si * SightStep != RoomScan.LookPastSightMetres) t |= si & SightMask;
            float a = Clamp(lookAheadSeconds, LookAheadMin, LookAheadMax);
            int hs = (int)System.Math.Round(a * 2f);
            if (hs * 0.5f != ArrivalProjection.StockLookAhead) t |= ((hs + 1) << AheadShift) & AheadMask;
            if (allVehiclesBlock) t |= AllVehiclesBit;
            float bi = Clamp(buildingInsetMetres, InsetMin, InsetMax);
            int hm = (int)System.Math.Round(bi * 2f);
            if (hm * 0.5f != DefaultInset) t |= ((hm + 1) << InsetShift) & InsetMask;
            if (!roundaboutEntryRule) t |= RoundaboutEntryOffBit;
            return t;
        }

        /// <summary>A1 "Driver's sight distance": the sight radius around the front tip (m; box look-past and give-way, JR-T-045).</summary>
        public static float SightMetres(int tuning)
        {
            int si = tuning & SightMask;
            return si == 0 ? RoomScan.LookPastSightMetres : si * SightStep;
        }

        /// <summary>JR-T-056: "Walking pace" (km/h; 0 = off): a seen vehicle this slow or slower counts as standing.</summary>
        public static int WalkingPaceKmh(int tuning)
        {
            int wk = (tuning & WalkMask) >> WalkShift;
            return wk == 0 ? StopPoint.DefaultWalkingPaceKmh : wk - 1;
        }

        /// <summary>JR-T-056: the walking pace in m/s (0 = off).</summary>
        public static float WalkingPace(int tuning) => StopPoint.WalkingPace(WalkingPaceKmh(tuning));

        /// <summary>A3: every vehicle blocks the view (false = large vehicles only).</summary>
        public static bool AllVehiclesBlock(int tuning) => (tuning & AllVehiclesBit) != 0;

        /// <summary>JR-T-049: the building shadow inset (m, every side of a building footprint used for sight).</summary>
        public static float BuildingInset(int tuning)
        {
            int hm = (tuning & InsetMask) >> InsetShift;
            return hm == 0 ? DefaultInset : (hm - 1) * 0.5f;
        }

        /// <summary>JR-T-087: the roundabout entry rule is off.</summary>
        public static bool RoundaboutEntryOff(int tuning) => (tuning & RoundaboutEntryOffBit) != 0;

        /// <summary>A4: the give-way look-ahead time (s).</summary>
        public static float LookAhead(int tuning)
        {
            int hs = (tuning & AheadMask) >> AheadShift;
            return hs == 0 ? ArrivalProjection.StockLookAhead : (hs - 1) * 0.5f;
        }

        public static string Describe(int tuning)
        {
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            int wk = WalkingPaceKmh(tuning);
            return "driver's sight " + SightMetres(tuning).ToString("0", ci) + " m, seen vehicles count at their stop point"
                + (wk > 0 ? " (walking pace " + wk.ToString(ci) + " km/h or slower = standing)" : " (walking pace off)")
                + ", view blocked by " + (AllVehiclesBlock(tuning) ? "all vehicles" : "large vehicles only")
                + ", give-way look-ahead " + LookAhead(tuning).ToString("0.0", ci) + " s"
                + ", building shadow inset " + BuildingInset(tuning).ToString("0.0", ci) + " m"
                + ", roundabout entry rule " + (RoundaboutEntryOff(tuning) ? "off" : "on");
        }

        private static float Clamp(float v, float lo, float hi) => !(v >= lo) ? lo : v > hi ? hi : v;
    }

    /// <summary>JR-T-040 (setting A3 "What blocks the view"): who hides what lies behind it from a driver at a box.</summary>
    public enum BoxViewBlockers
    {
        /// <summary>Only large vehicles (JR-T-061s: size tier 3, Core VehicleTier: buses and big trucks, incl. the game's SizeClass Large). Default.</summary>
        LargeVehicles = 0,
        /// <summary>JR-T-061s: tiers 1-3 hide, by the size-tier rule (a part hides only from a viewer and a target no bigger than itself; two-wheelers never).</summary>
        AllVehicles = 1,
    }

    /// <summary>JR-T-040: the look-ahead tuning for the next step (main thread writes, the copy's OnUpdate reads; as Stage2Handoff).</summary>
    public static class TuningHandoff
    {
        private static int s_Tuning;
        private static int s_Logged = -1;

        public static int Requested => Volatile.Read(ref s_Tuning);

        /// <summary>Publishes the tuning; returns a log line when it changed (or the first time), else null.</summary>
        public static string Publish(int tuning)
        {
            Volatile.Write(ref s_Tuning, tuning);
            if (tuning == s_Logged) return null;
            bool first = s_Logged == -1;
            s_Logged = tuning;
            return (first ? "look-ahead settings: " : "look-ahead settings changed (applies at the next simulation step): ") + LookTuning.Describe(tuning);
        }
    }
}
