using System.Collections.Generic;
using System.Globalization;
using JunctionRules.Core;

namespace JunctionRules.Zipper
{
    // JR-T-081: the game-independent half of the zipper API (JunctionRulesApi.ZipperList / ZipperAdd / ZipperRemove /
    // ZipperPreview): request parsing, lane refs, the per-link decision, the connection status and the texts the Ctrl+M
    // tool shows after a click (ZipperMessages, shared by the tool and the API). The game half is
    // Api/JunctionRulesApi.Zipper.cs + Zipper/ZipperEdit.cs. Unit-tested (tests ZipperApiTests).

    /// <summary>
    /// A road lane end at a junction as the bridge's cs2_junction_lanes lists it: "edgeIndex:edgeVersion/laneIndex"
    /// (version optional: "edgeIndex/laneIndex"); laneIndex = the lane's PathNode lane index (low byte), i.e. the
    /// zipper record's lane byte.
    /// </summary>
    public struct ZipLaneRef
    {
        public int EdgeIndex;
        /// <summary>-1 = not given (any live edge with that index connected to the node).</summary>
        public int EdgeVersion;
        public int Lane;

        public ZipLaneRef(int edgeIndex, int edgeVersion, int lane) { EdgeIndex = edgeIndex; EdgeVersion = edgeVersion; Lane = lane; }

        public bool Matches(int edgeIndex, int edgeVersion, int lane) =>
            edgeIndex == EdgeIndex && lane == Lane && (EdgeVersion < 0 || EdgeVersion == edgeVersion);

        public override string ToString() => Text(EdgeIndex, EdgeVersion, Lane);

        public static string Text(int edgeIndex, int edgeVersion, int lane)
        {
            var ci = CultureInfo.InvariantCulture;
            return edgeIndex.ToString(ci) + (edgeVersion >= 0 ? ":" + edgeVersion.ToString(ci) : "") + "/" + lane.ToString(ci);
        }
    }

    /// <summary>A parsed ZipperAdd / ZipperRemove / ZipperPreview request.</summary>
    public sealed class ZipRequest
    {
        public int NodeIndex;
        /// <summary>-1 = not given (the node's current version).</summary>
        public int NodeVersion = -1;
        public ZipLaneRef Target;
        public readonly List<ZipLaneRef> Sources = new List<ZipLaneRef>(4);
        /// <summary>Preview only: what a ZipperAdd / ZipperRemove with the same request would do ("add" | "remove").</summary>
        public string Action = "add";
    }

    /// <summary>JR-T-084: a parsed ZipperSet request (a value not given stays as it is).</summary>
    public sealed class ZipSetRequest
    {
        public int NodeIndex;
        public int NodeVersion = -1;
        public ZipLaneRef Target;
        public bool HasLookAhead, HasArrowInterval;
        /// <summary>As requested (m), before clamping.</summary>
        public double LookAhead, ArrowInterval;
    }

    /// <summary>A parsed ZipperList filter: one node, or BoxApi's spatial filter (all / x,z,radius / bbox).</summary>
    public struct ZipFilter
    {
        public bool HasNode;
        public int NodeIndex, NodeVersion;
        public ApiFilter Area;
    }

    /// <summary>What one requested link does.</summary>
    public enum ZipLinkOutcome { Add, AlreadySaved, Remove, NotSaved }

    /// <summary>A zipper connection's overall state (ZipperList "status").</summary>
    public enum ZipStatus
    {
        /// <summary>Active and every saved source has a real node lane into the target: all take turns.</summary>
        Ok,
        /// <summary>Active on 2+ sources, but some saved sources have no real lane (drawn broken, left out).</summary>
        Partial,
        /// <summary>Not active yet: every saved source has a real lane but fewer than 2 (needs a second lane).</summary>
        Waiting,
        /// <summary>Not active and something is missing: the target road is gone or a source has no real lane.</summary>
        Broken,
    }

    public static class ZipperApiErrors
    {
        /// <summary>A lane ref names no lane end of the junction (the reply lists the junction's lane ends).</summary>
        public const string NoSuchLane = "no_such_lane";
        /// <summary>A source ref is a lane where cars leave (a target), or the target ref a lane where cars come in.</summary>
        public const string WrongSide = "wrong_side";
        /// <summary>ZipperAdd: every requested link is saved already (nothing to add).</summary>
        public const string AlreadySaved = "already_saved";
        /// <summary>ZipperRemove: none of the requested links is saved (nothing to remove).</summary>
        public const string NotSaved = "not_saved";
    }

    public static class ZipperApiLogic
    {
        /// <summary>1 = JR-T-081 (list/add/remove/preview); 2 = JR-T-084 (1.12.0): ZipperSet and per-zipper
        /// "lookAhead" / "arrowInterval" in every ZIPPER (additive).</summary>
        public const int ZipperApiVersion = 2;

        public static readonly string[] PreviewActions = { "add", "remove" };

        // ---- parsing

        /// <summary>"I:V/L" | "I/L" | {"edge":I|"I:V"|{"index":I,"version":V},"lane":L}.</summary>
        public static bool ParseLaneRef(JsonValue v, out ZipLaneRef r, out string reason)
        {
            r = new ZipLaneRef(0, -1, -1);
            if (v == null) { reason = "missing lane ref"; return false; }
            if (v.Kind == JsonKind.String)
            {
                string s = v.String.Trim();
                int slash = s.IndexOf('/');
                if (slash <= 0 || !ParseIdText(s.Substring(0, slash), out r.EdgeIndex, out r.EdgeVersion)
                    || !int.TryParse(s.Substring(slash + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out r.Lane) || r.Lane > 255)
                {
                    reason = "lane ref \"" + s + "\" must be \"edgeIndex:edgeVersion/laneIndex\" as cs2_junction_lanes lists it (e.g. \"526672:1/2\")";
                    return false;
                }
                reason = null;
                return true;
            }
            if (v.IsObject)
            {
                JsonValue lane = v.Get("lane");
                if (!ParseIdValue(v.Get("edge"), out r.EdgeIndex, out r.EdgeVersion, out string why)) { reason = "lane ref \"edge\": " + why; return false; }
                if (lane == null || !lane.TryInt(out r.Lane) || r.Lane < 0 || r.Lane > 255) { reason = "lane ref \"lane\" must be a whole number 0..255"; return false; }
                reason = null;
                return true;
            }
            reason = "a lane ref is \"edgeIndex:edgeVersion/laneIndex\" or {\"edge\":..,\"lane\":L}";
            return false;
        }

        /// <summary>
        /// {"node":I|"I:V"|{"index":I,"version":V}, "target":ref, "sources":[ref,..](, "action":"add"|"remove")}. Add and
        /// preview need at least one source; remove without sources removes every link into the target.
        /// </summary>
        public static bool ParseRequest(string json, bool sourcesRequired, bool allowAction, out ZipRequest req, out string reason)
        {
            req = null;
            if (!Json.TryParse(json, out JsonValue v, out string err)) { reason = "request is not valid JSON: " + err; return false; }
            if (v == null || !v.IsObject) { reason = "request must be a JSON object {\"node\":..,\"target\":\"I:V/L\",\"sources\":[\"I:V/L\",..]}"; return false; }
            var r = new ZipRequest();
            if (!v.Has("node")) { reason = "give \"node\": the junction (index, \"index:version\" or {\"index\",\"version\"})"; return false; }
            if (!ParseIdValue(v.Get("node"), out r.NodeIndex, out r.NodeVersion, out string why)) { reason = "\"node\": " + why; return false; }
            if (!v.Has("target")) { reason = "give \"target\": the lane cars merge into, from lanesOut (\"edgeIndex:edgeVersion/laneIndex\")"; return false; }
            if (!ParseLaneRef(v.Get("target"), out r.Target, out why)) { reason = "\"target\": " + why; return false; }
            JsonValue src = v.Get("sources");
            if (src != null && src.Kind != JsonKind.Null)
            {
                if (src.Kind == JsonKind.String || src.IsObject) { if (!ParseLaneRef(src, out ZipLaneRef one, out why)) { reason = "\"sources\": " + why; return false; } r.Sources.Add(one); }
                else if (src.Kind == JsonKind.Array)
                {
                    foreach (JsonValue e in src.Array)
                    {
                        if (!ParseLaneRef(e, out ZipLaneRef one, out why)) { reason = "\"sources\": " + why; return false; }
                        bool dup = false;
                        foreach (ZipLaneRef x in r.Sources) if (x.EdgeIndex == one.EdgeIndex && x.Lane == one.Lane) dup = true;
                        if (dup) { reason = "\"sources\": " + one + " is given twice"; return false; }
                        r.Sources.Add(one);
                    }
                }
                else { reason = "\"sources\" must be a list of lane refs from lanesIn"; return false; }
            }
            if (allowAction && v.Has("action"))
            {
                JsonValue a = v.Get("action");
                string s = a != null && a.Kind == JsonKind.String ? a.String.Trim().ToLowerInvariant() : null;
                if (s != "add" && s != "remove") { reason = "\"action\" must be \"add\" or \"remove\" (what the preview is for)"; return false; }
                r.Action = s;
            }
            else if (!allowAction && v.Has("action")) { reason = "\"action\" goes only with ZipperPreview"; return false; }
            bool needSources = sourcesRequired && (!allowAction || r.Action == "add");
            if (needSources && r.Sources.Count == 0) { reason = "give \"sources\": the lanes (from lanesIn) whose cars take turns into the target"; return false; }
            req = r;
            reason = null;
            return true;
        }

        /// <summary>
        /// JR-T-084: {"node":..,"target":ref,"lookAhead":m?,"arrowInterval":m?}: at least one value, each a finite number
        /// (metres); "sources" / "action" are refused (a value belongs to the whole zipper into the target).
        /// </summary>
        public static bool ParseSet(string json, out ZipSetRequest req, out string reason)
        {
            req = null;
            if (!Json.TryParse(json, out JsonValue v, out string err)) { reason = "request is not valid JSON: " + err; return false; }
            if (v == null || !v.IsObject) { reason = "request must be a JSON object {\"node\":..,\"target\":\"I:V/L\",\"lookAhead\":m,\"arrowInterval\":m}"; return false; }
            var r = new ZipSetRequest();
            if (!v.Has("node")) { reason = "give \"node\": the junction (index, \"index:version\" or {\"index\",\"version\"})"; return false; }
            if (!ParseIdValue(v.Get("node"), out r.NodeIndex, out r.NodeVersion, out string why)) { reason = "\"node\": " + why; return false; }
            if (!v.Has("target")) { reason = "give \"target\": the lane the zipper merges into, from lanesOut (\"edgeIndex:edgeVersion/laneIndex\")"; return false; }
            if (!ParseLaneRef(v.Get("target"), out r.Target, out why)) { reason = "\"target\": " + why; return false; }
            if (v.Has("sources") || v.Has("action")) { reason = "ZipperSet takes no \"sources\" or \"action\": the values belong to the whole zipper into the target"; return false; }
            if (!OptionalMetres(v, "lookAhead", out r.HasLookAhead, out r.LookAhead, out reason)) return false;
            if (!OptionalMetres(v, "arrowInterval", out r.HasArrowInterval, out r.ArrowInterval, out reason)) return false;
            if (!r.HasLookAhead && !r.HasArrowInterval)
            {
                reason = $"give \"lookAhead\" ({ZipperLimits.PlanFromMin:0}-{ZipperLimits.PlanFromMax:0} m) and/or \"arrowInterval\" ({ZipperLimits.ArrowIntervalMin:0}-{ZipperLimits.ArrowIntervalMax:0} m)";
                return false;
            }
            req = r;
            reason = null;
            return true;
        }

        private static bool OptionalMetres(JsonValue v, string name, out bool has, out double value, out string reason)
        {
            has = false; value = 0; reason = null;
            JsonValue x = v.Get(name);
            if (x == null || x.Kind == JsonKind.Null) return true;
            if (x.Kind != JsonKind.Number || !x.TryFinite(out value)) { reason = $"\"{name}\" must be a number of metres"; return false; }
            has = true;
            return true;
        }

        /// <summary>JR-T-084: the look-up distance ZipperSet stores for a requested value (clamped 50-250, whole metres);
        /// <paramref name="adjusted"/> = it differs from the request.</summary>
        public static float SetLookAhead(double requested, out bool adjusted)
        {
            float used = ZipperLimits.LookAhead((float)System.Math.Max(-1e6, System.Math.Min(1e6, requested)));   // a huge request is the range end, not the default (float overflow = infinity)
            adjusted = used != requested;
            return used;
        }

        /// <summary>JR-T-084: the arrow interval ZipperSet stores (clamped 10-100, whole metres).</summary>
        public static float SetArrowInterval(double requested, out bool adjusted)
        {
            float used = ZipperLimits.ArrowInterval((float)System.Math.Max(-1e6, System.Math.Min(1e6, requested)));
            adjusted = used != requested;
            return used;
        }

        /// <summary>ZipperList filter: null / "" / {} = all; {"node":..}; {"x","z","radius"}; {"minX","minZ","maxX","maxZ"}.</summary>
        public static bool ParseFilter(string json, out ZipFilter f, out string reason)
        {
            f = default;
            f.NodeVersion = -1;
            if (!string.IsNullOrWhiteSpace(json) && Json.TryParse(json, out JsonValue v, out _) && v != null && v.IsObject && v.Has("node"))
            {
                if (v.Members.Count != 1) { reason = "a node filter takes only \"node\""; return false; }
                if (!ParseIdValue(v.Get("node"), out f.NodeIndex, out f.NodeVersion, out string why)) { reason = "\"node\": " + why; return false; }
                f.HasNode = true;
                reason = null;
                return true;
            }
            return BoxApi.ParseFilter(json, out f.Area, out reason);
        }

        /// <summary>I | "I" | "I:V" | {"index":I,"version":V} (version optional).</summary>
        public static bool ParseIdValue(JsonValue v, out int index, out int version, out string reason)
        {
            index = 0; version = -1;
            if (v == null || v.Kind == JsonKind.Null) { reason = "missing entity id"; return false; }
            if (v.Kind == JsonKind.Number)
            {
                if (!v.TryInt(out index) || index <= 0) { reason = "entity index must be a whole number > 0"; return false; }
                reason = null;
                return true;
            }
            if (v.Kind == JsonKind.String)
            {
                if (!ParseIdText(v.String, out index, out version)) { reason = "must be \"index:version\" (positive whole numbers)"; return false; }
                reason = null;
                return true;
            }
            if (v.IsObject)
            {
                JsonValue i = v.Get("index"), ver = v.Get("version");
                if (i == null || !i.TryInt(out index) || index <= 0) { reason = "\"index\" must be a whole number > 0"; return false; }
                if (ver != null && ver.Kind != JsonKind.Null && (!ver.TryInt(out version) || version <= 0)) { reason = "\"version\" must be a whole number > 0"; return false; }
                reason = null;
                return true;
            }
            reason = "must be an entity index, \"index:version\" or {\"index\":I,\"version\":V}";
            return false;
        }

        private static bool ParseIdText(string s, out int index, out int version)
        {
            index = 0; version = -1;
            if (s == null) return false;
            s = s.Trim();
            int colon = s.IndexOf(':');
            string i = colon < 0 ? s : s.Substring(0, colon);
            if (!int.TryParse(i, NumberStyles.None, CultureInfo.InvariantCulture, out index) || index <= 0) return false;
            if (colon < 0) return true;
            return int.TryParse(s.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out version) && version > 0;
        }

        // ---- decisions

        /// <summary>One requested link: add (not saved yet) / already saved; remove (saved) / not saved.</summary>
        public static ZipLinkOutcome Decide(string action, bool saved) =>
            action == "remove" ? (saved ? ZipLinkOutcome.Remove : ZipLinkOutcome.NotSaved) : (saved ? ZipLinkOutcome.AlreadySaved : ZipLinkOutcome.Add);

        public static bool Changes(ZipLinkOutcome o) => o == ZipLinkOutcome.Add || o == ZipLinkOutcome.Remove;

        public static string OutcomeName(ZipLinkOutcome o) =>
            o == ZipLinkOutcome.Add ? "add" : o == ZipLinkOutcome.Remove ? "remove" : o == ZipLinkOutcome.AlreadySaved ? "already_saved" : "not_saved";

        /// <summary>
        /// The connection after the request, from the saved sources' real-lane flags: <paramref name="saved"/> = (source
        /// key, has a real lane) for the links saved now; the request adds / removes <paramref name="changed"/>. Returns
        /// (sources, matched) after; active = ConnectionLogic.IsActive.
        /// </summary>
        public static void After(IReadOnlyList<KeyValuePair<ulong, bool>> saved, IReadOnlyList<KeyValuePair<ulong, bool>> changed, string action, out int sources, out int matched)
        {
            var now = new Dictionary<ulong, bool>();
            foreach (KeyValuePair<ulong, bool> s in saved) now[s.Key] = s.Value;
            foreach (KeyValuePair<ulong, bool> c in changed)
            {
                if (action == "remove") now.Remove(c.Key);
                else now[c.Key] = c.Value;
            }
            sources = now.Count;
            matched = 0;
            foreach (bool m in now.Values) if (m) matched++;
        }

        public static ZipStatus StatusOf(bool targetPresent, int sources, int matched)
        {
            bool active = ConnectionLogic.IsActive(targetPresent, matched);
            if (active) return matched == sources ? ZipStatus.Ok : ZipStatus.Partial;
            return targetPresent && matched == sources ? ZipStatus.Waiting : ZipStatus.Broken;
        }

        public static string StatusName(ZipStatus s) =>
            s == ZipStatus.Ok ? "ok" : s == ZipStatus.Partial ? "partial" : s == ZipStatus.Waiting ? "waiting" : "broken";

        public static string StateName(SourceState s) =>
            s == SourceState.Active ? "active" : s == SourceState.Inactive ? "inactive" : "broken";
    }

    /// <summary>
    /// The texts the Ctrl+M tool shows after a click (ZipperToolSystem.ToggleLink, unchanged since 1.10.0), shared with the
    /// API's "message". warn = the tool shows it as a warning (orange).
    /// </summary>
    public static class ZipperMessages
    {
        public const string NoRealLane = "Saved, but the junction has no lane from there to here, so it shows broken (red dashed). Connect the lanes first.";

        /// <summary>After adding a link: <paramref name="real"/> = the added source has a real node lane into the target.</summary>
        public static string AfterAdd(bool real, bool active, int matched, out bool warn)
        {
            warn = !real;
            if (!real) return NoRealLane;
            if (active) return $"Zipper on: {matched} lanes take turns into this lane.";
            return "Zipper lane saved. Add a second lane into this lane to start the zipper.";
        }

        /// <summary>JR-T-084: after setting a zipper's values (tool panel and API).</summary>
        public static string AfterSet(bool changed, float lookAhead, float arrowInterval) =>
            (changed ? "Zipper updated: " : "No change: ") +
            $"look-up distance {lookAhead.ToString("0", CultureInfo.InvariantCulture)} m, arrows every {arrowInterval.ToString("0", CultureInfo.InvariantCulture)} m.";

        /// <summary>After removing a link: <paramref name="left"/> = links still saved into the target.</summary>
        public static string AfterRemove(bool left, bool active, int matched)
        {
            if (!left) return "Zipper lane removed. No zipper here now.";
            if (active) return $"Zipper lane removed. {matched} lanes still take turns here.";
            return "Zipper lane removed. This lane is no longer a zipper (needs 2 lanes coming in).";
        }
    }
}
