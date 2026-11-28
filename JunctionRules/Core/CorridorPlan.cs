using System;
using System.Collections.Generic;

namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-059 (JR 1.6.9, performance only: every judgement as 1.6.8). The walker corridor work of one update
    /// (Systems/AccessClearSystem.cs) runs in phases: COLLECT (serial, walker order: each walker's keys, the access lanes and route
    /// cars of 1.6.8's JudgeCorridor, in the same order), BUILD (every key once, in parallel), JUDGE (every walker, in parallel),
    /// APPLY (serial, walker order: B2 and the corridor holds). In 1.6.8 a corridor was built the first time a walker needed it
    /// (GetCorridor), in walker order; the only order effect was the route build cap (<see cref="AccessCorridor.MaxRouteBuildsPerFrame"/>):
    /// <see cref="Classify(bool, ref int, int)"/> runs in COLLECT on the first encounter of each key in that same walker x key
    /// order, so the same keys are capped. Pure C# (no Unity): the system and the offline model call the same code.
    /// </summary>
    public static class CorridorPlan
    {
        /// <summary>A key's build: an access lane's mouth corridor (JR-T-053), a car's route corridor (JR-T-058), or a route over the cap (open).</summary>
        public const byte Mouth = 0, Route = 1, RouteCapped = 2;

        /// <summary>The build of a key met for the first time this update (1.6.8 GetCorridor's branch): an access lane = its mouth,
        /// else a car's route while fewer than <paramref name="cap"/> routes were built, else capped (stays open, counted).</summary>
        public static byte Classify(bool accessLane, ref int routeBuilds, int cap)
        {
            if (accessLane) return Mouth;
            if (routeBuilds < cap) { routeBuilds++; return Route; }
            return RouteCapped;
        }

        /// <summary>As above with the system's cap, <see cref="AccessCorridor.MaxRouteBuildsPerFrame"/>.</summary>
        public static byte Classify(bool accessLane, ref int routeBuilds) => Classify(accessLane, ref routeBuilds, AccessCorridor.MaxRouteBuildsPerFrame);

        /// <summary>
        /// COLLECT for a whole update: every walker's keys in walker order, each key classified once on its first encounter.
        /// keys / kinds get the build list (BUILD reads it in any order: a corridor depends only on its key and the cars).
        /// Returns the number of keys.
        /// </summary>
        public static int Plan<T>(IReadOnlyList<IReadOnlyList<T>> walkerKeys, Func<T, bool> accessLane, int cap, List<T> keys, List<byte> kinds)
        {
            var seen = new HashSet<T>();
            int routeBuilds = 0;
            foreach (IReadOnlyList<T> ks in walkerKeys)
                foreach (T k in ks)
                {
                    if (!seen.Add(k)) continue;
                    keys.Add(k);
                    kinds.Add(Classify(accessLane(k), ref routeBuilds, cap));
                }
            return keys.Count;
        }

        /// <summary>
        /// The static caches (mouth statics, the access lanes of a walking lane, B2's access spans of a pavement lane) are dropped
        /// this update: the net changed (AccessLaneWatchSystem's generation moved), or it moved the update before (dropped twice:
        /// a change seen late by one frame never survives), a game was loaded, or the 4096-frame sweep.
        /// </summary>
        public static bool Invalidate(bool generationMoved, bool movedLastUpdate, bool loaded, bool sweep) =>
            generationMoved || movedLastUpdate || loaded || sweep;

        /// <summary>A cached mouth static is used only while the access lane's curve is the one it was made from (belt: also no curve then and now).</summary>
        public static bool StaticFresh(bool hadCurve, bool hasCurve, bool sameCurve) => hadCurve == hasCurve && (!hasCurve || sameCurve);

        /// <summary>
        /// JR-T-065b step 5 (pure performance): the access flag of overlap k of a walking lane, cached once per lane read
        /// (LaneAccs.AccessMask: bit k = overlap k's other lane is a SideConnection car lane) instead of one CarLane read per
        /// overlap per walker. Usable only when the mask was complete (valid: at most <see cref="MaskOverlaps"/> overlaps) and the
        /// live buffer has the length it was read from (the lane cache's own belt); else the caller reads the lane.
        /// </summary>
        public const int MaskOverlaps = 64;
        public static bool MaskUsable(bool valid, int cachedOverlaps, int liveOverlaps) => valid && cachedOverlaps == liveOverlaps && liveOverlaps <= MaskOverlaps;
        public static bool MaskBit(ulong mask, int k) => k >= 0 && k < MaskOverlaps && ((mask >> k) & 1ul) != 0;
        public static ulong WithBit(ulong mask, int k, bool on) => on && k >= 0 && k < MaskOverlaps ? mask | (1ul << k) : mask;

        /// <summary>
        /// JR-T-065b (owner 28 Nov 2026, JR 1.8.1's one behaviour change): whether a mouth corridor built at frame
        /// <paramref name="built"/> (and kept in the last update's build list) is used again at <paramref name="frame"/> instead of
        /// being rebuilt. All of: reuse is allowed this update (<paramref name="allowed"/> = the static caches are kept: no net
        /// change this update or the update before, no load, no sweep, the watcher runs: <see cref="Invalidate"/> false); the key
        /// was a mouth corridor then (<paramref name="wasMouth"/>) and is one now (<paramref name="isMouth"/>); its age (frames since
        /// the build, wrap-safe) is at least 1 (never the same frame: JR-T-059 removed 1.6.8's same-frame reuse) and below
        /// <paramref name="reuseFrames"/> (<see cref="AccessCorridor.ReuseFrames"/>; 1 = never). A reused corridor keeps its build
        /// frame, so a key is rebuilt at least every <paramref name="reuseFrames"/> frames whatever the reuse chain. The caller
        /// checks <see cref="CarGone"/> last (one lookup, only for a candidate).
        /// </summary>
        public static bool Reusable(bool allowed, bool wasMouth, bool isMouth, uint frame, uint built, int reuseFrames)
        {
            if (!allowed || !wasMouth || !isMouth || reuseFrames <= 1) return false;
            uint age = unchecked(frame - built);
            return age >= 1u && age < (uint)reuseFrames;
        }

        /// <summary>JR-T-065b: a closed corridor whose closing car no longer exists is rebuilt, never reused (a walker is never held for a removed car).</summary>
        public static bool CarGone(bool closed, bool carExists) => closed && !carExists;

        /// <summary>JR-T-065b: reuse is allowed this update exactly when the static caches are kept (<see cref="Invalidate"/> false and the watcher runs).</summary>
        public static bool ReuseAllowed(bool drop) => !drop;

        /// <summary>JR-T-078 step 2 (live-access gate): the gate is off (every mouth key built in full, 1.11.2), on (a key no car can
        /// close gets the open header without the car search) or shadow (built in full; the gate's verdict only counted).</summary>
        public const byte GateOff = 0, GateOn = 1, GateShadow = 2;

        /// <summary>JR-T-078 step 2: the gate setting from its text (JR_B2_GATE: "off", "shadow", anything else or nothing = on).</summary>
        public static byte GateModeOf(string text)
        {
            string t = text == null ? "" : text.Trim().ToLowerInvariant();
            if (t == "off" || t == "0") return GateOff;
            if (t == "shadow") return GateShadow;
            return GateOn;
        }

        /// <summary>The gate mode's name for the log.</summary>
        public static string GateName(byte mode) => mode == GateOff ? "off" : mode == GateShadow ? "shadow (full build too, mismatches counted)" : "on";

        /// <summary>
        /// JR-T-078 step 2: a car on a lane the access lane leads onto is in FindPullingOut's window (its curve position
        /// <paramref name="past"/> metres past the join, 0 to 2 * OnCrossingSlack + 12): it may still span the crossing.
        /// </summary>
        public static bool PullOutWindow(float past) => past >= 0f && past <= 2f * AccessCorridor.OnCrossingSlack + 12f;

        /// <summary>
        /// JR-T-078 step 2: a mouth key may skip its car search (the corridor is open, no near car) exactly when none of the
        /// finder's paths can find a car: the key is not the tracked walker's (its rows are read even for cars that do not take
        /// the access), the static has pavement route lanes (the fallback finder keeps its own counters), no car on the access
        /// lane itself (a), none in the pull-out window of a next lane (n), and no car's current lane, first navigation lanes or
        /// next path elements name the access lane (every car the route (r) or fallback finder can count takes it). A superset
        /// test: a key the full build would leave open may still be built; one it could close never skips.
        /// </summary>
        public static bool GateOpen(bool tracked, bool valid, bool hasRoute, bool taken, bool accessHasObjects, bool pullOut) =>
            !tracked && valid && hasRoute && !taken && !accessHasObjects && !pullOut;

        /// <summary>JR-T-078 step 2 (shadow): the full build disagrees with an open gate (it closed the corridor or found a near car).</summary>
        public static bool GateMismatch(bool gateOpen, bool closed, bool nearCar) => gateOpen && (closed || nearCar);

        /// <summary>B2's cached access spans of a pavement lane are used only for the same overlap count and lane length (belt).</summary>
        public static bool PaveFresh(int cachedOverlaps, int overlaps, float cachedLength, float length) => cachedOverlaps == overlaps && cachedLength == length;
    }
}
