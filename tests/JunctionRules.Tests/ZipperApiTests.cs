using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using JunctionRules.Core;
using JunctionRules.Zipper;

namespace JunctionRules.Tests
{
    /// <summary>
    /// JR-T-081: the zipper API (JunctionRulesApi.ZipperList / ZipperAdd / ZipperRemove / ZipperPreview): request and lane
    /// ref parsing, the per-link decision, the connection status, the tool's texts (ZipperMessages), and repo checks that
    /// the Ctrl+M tool and the API share one edit path (Zipper/ZipperEdit.cs) and the API keeps the reflection contract.
    /// </summary>
    internal static partial class Program
    {
        private static void ZipperApiParseTests()
        {
            Check(ZipperApiLogic.ParseLaneRef(Json.TryParse("\"526672:1/2\"", out JsonValue v, out _) ? v : null, out ZipLaneRef r, out _)
                  && r.EdgeIndex == 526672 && r.EdgeVersion == 1 && r.Lane == 2, "lane ref: \"I:V/L\"");
            Check(r.ToString() == "526672:1/2", "lane ref ToString round trip: " + r);
            Check(ZipperApiLogic.ParseLaneRef(Json.TryParse("\"155358/0\"", out v, out _) ? v : null, out r, out _) && r.EdgeVersion == -1 && r.Lane == 0 && r.ToString() == "155358/0", "lane ref: \"I/L\" (version optional)");
            Check(ZipperApiLogic.ParseLaneRef(Json.TryParse("{\"edge\":{\"index\":7,\"version\":3},\"lane\":4}", out v, out _) ? v : null, out r, out _) && r.EdgeIndex == 7 && r.EdgeVersion == 3 && r.Lane == 4, "lane ref: object form");
            Check(ZipperApiLogic.ParseLaneRef(Json.TryParse("{\"edge\":\"7:3\",\"lane\":4}", out v, out _) ? v : null, out r, out _) && r.EdgeVersion == 3, "lane ref: object form with \"I:V\" edge");
            Check(r.Matches(7, 3, 4) && !r.Matches(7, 2, 4) && !r.Matches(7, 3, 5) && new ZipLaneRef(7, -1, 4).Matches(7, 9, 4), "lane ref matching (version -1 = any)");
            foreach (string bad in new[] { "\"526672:1\"", "\"/2\"", "\"a:1/2\"", "\"5:0/2\"", "\"5:1/-1\"", "\"5:1/256\"", "\"5:1/x\"", "12", "{\"edge\":5}", "{\"lane\":1}", "{\"edge\":5,\"lane\":-1}", "null" })
            {
                Json.TryParse(bad, out v, out _);
                Check(!ZipperApiLogic.ParseLaneRef(v, out _, out string why) && !string.IsNullOrEmpty(why), "bad lane ref refused: " + bad + " -> " + why);
            }

            // requests
            const string ok = "{\"node\":\"526700:1\",\"target\":\"155358:1/2\",\"sources\":[\"526672:1/2\",\"526672:1/3\"]}";
            Check(ZipperApiLogic.ParseRequest(ok, true, false, out ZipRequest q, out string reason) && reason == null
                  && q.NodeIndex == 526700 && q.NodeVersion == 1 && q.Target.ToString() == "155358:1/2" && q.Sources.Count == 2 && q.Sources[1].Lane == 3, "request: add with node \"I:V\"");
            Check(ZipperApiLogic.ParseRequest("{\"node\":{\"index\":9,\"version\":2},\"target\":\"1:1/0\",\"sources\":\"2:1/0\"}", true, false, out q, out _) && q.NodeVersion == 2 && q.Sources.Count == 1, "request: node object, single source string");
            Check(ZipperApiLogic.ParseRequest("{\"node\":9,\"target\":\"1:1/0\",\"sources\":[\"2:1/0\"]}", true, false, out q, out _) && q.NodeIndex == 9 && q.NodeVersion == -1, "request: node index only");
            Check(ZipperApiLogic.ParseRequest("{\"node\":9,\"target\":\"1:1/0\"}", false, false, out q, out _) && q.Sources.Count == 0, "request: remove without sources = all into the target");
            Check(ZipperApiLogic.ParseRequest("{\"node\":9,\"target\":\"1:1/0\",\"action\":\"remove\"}", true, true, out q, out _) && q.Action == "remove" && q.Sources.Count == 0, "request: preview remove without sources");
            Check(ZipperApiLogic.ParseRequest("{\"node\":9,\"target\":\"1:1/0\",\"sources\":[\"2:1/0\"]}", true, true, out q, out _) && q.Action == "add", "request: preview defaults to add");
            string[] badReq =
            {
                null, "", "[]", "{}", "{\"target\":\"1:1/0\",\"sources\":[\"2:1/0\"]}", "{\"node\":0,\"target\":\"1:1/0\",\"sources\":[\"2:1/0\"]}",
                "{\"node\":9,\"sources\":[\"2:1/0\"]}", "{\"node\":9,\"target\":\"1:1/0\"}", "{\"node\":9,\"target\":\"1:1/0\",\"sources\":[]}",
                "{\"node\":9,\"target\":\"1:1/0\",\"sources\":[\"2:1/0\",\"2:1/0\"]}", "{\"node\":9,\"target\":\"1:1/0\",\"sources\":5}",
                "{\"node\":9,\"target\":\"1:1/0\",\"sources\":[\"2:1/0\"],\"action\":\"add\"}",
            };
            foreach (string b in badReq)
                Check(!ZipperApiLogic.ParseRequest(b, true, false, out _, out string why) && !string.IsNullOrEmpty(why), "bad add request refused: " + (b ?? "null") + " -> " + why);
            Check(!ZipperApiLogic.ParseRequest("{\"node\":9,\"target\":\"1:1/0\",\"sources\":[\"2:1/0\"],\"action\":\"toggle\"}", true, true, out _, out reason) && reason.Contains("add"), "preview: bad action refused");
            Check(!ZipperApiLogic.ParseRequest("{\"node\":9,\"target\":\"1:1/0\",\"action\":\"add\"}", true, true, out _, out _), "preview add needs sources");

            // list filter
            Check(ZipperApiLogic.ParseFilter(null, out ZipFilter f, out _) && !f.HasNode && f.Area.Form == ApiFilterForm.All, "filter: null = all");
            Check(ZipperApiLogic.ParseFilter("{}", out f, out _) && !f.HasNode, "filter: {} = all");
            Check(ZipperApiLogic.ParseFilter("{\"node\":\"5:2\"}", out f, out _) && f.HasNode && f.NodeIndex == 5 && f.NodeVersion == 2, "filter: node");
            Check(ZipperApiLogic.ParseFilter("{\"x\":1828.35,\"z\":382.16,\"radius\":50}", out f, out _) && f.Area.Form == ApiFilterForm.Radius && f.Area.Passes(1830, 380), "filter: radius (BoxApi's)");
            Check(!ZipperApiLogic.ParseFilter("{\"node\":5,\"x\":1}", out _, out _) && !ZipperApiLogic.ParseFilter("{\"node\":0}", out _, out _) && !ZipperApiLogic.ParseFilter("{\"x\":1}", out _, out _), "filter: bad ones refused");
        }

        private static void ZipperApiDecisionTests()
        {
            Check(ZipperApiLogic.Decide("add", false) == ZipLinkOutcome.Add && ZipperApiLogic.Decide("add", true) == ZipLinkOutcome.AlreadySaved, "decide: add");
            Check(ZipperApiLogic.Decide("remove", true) == ZipLinkOutcome.Remove && ZipperApiLogic.Decide("remove", false) == ZipLinkOutcome.NotSaved, "decide: remove");
            Check(ZipperApiLogic.Changes(ZipLinkOutcome.Add) && ZipperApiLogic.Changes(ZipLinkOutcome.Remove) && !ZipperApiLogic.Changes(ZipLinkOutcome.AlreadySaved) && !ZipperApiLogic.Changes(ZipLinkOutcome.NotSaved), "decide: which outcomes write");
            Check(ZipperApiLogic.OutcomeName(ZipLinkOutcome.AlreadySaved) == "already_saved" && ZipperApiLogic.OutcomeName(ZipLinkOutcome.NotSaved) == "not_saved", "outcome names");
            // the decision agrees with the tool's toggle (Core/ConnectionLogic.Toggle): saved -> remove, not saved -> add
            var saved = new List<ulong> { 11, 12 };
            Check(ConnectionLogic.Toggle(saved, 11) == LinkToggle.Remove && ZipperApiLogic.Decide("remove", true) == ZipLinkOutcome.Remove, "decide agrees with the tool toggle (saved)");
            Check(ConnectionLogic.Toggle(saved, 13) == LinkToggle.Add && ZipperApiLogic.Decide("add", false) == ZipLinkOutcome.Add, "decide agrees with the tool toggle (not saved)");

            // status
            Check(ZipperApiLogic.StatusOf(true, 2, 2) == ZipStatus.Ok, "status: 2 of 2 real = ok");
            Check(ZipperApiLogic.StatusOf(true, 3, 2) == ZipStatus.Partial, "status: 2 of 3 real = partial (active)");
            Check(ZipperApiLogic.StatusOf(true, 1, 1) == ZipStatus.Waiting, "status: one real link = waiting");
            Check(ZipperApiLogic.StatusOf(true, 2, 1) == ZipStatus.Broken, "status: 1 of 2 real = broken (inactive)");
            Check(ZipperApiLogic.StatusOf(false, 2, 2) == ZipStatus.Broken, "status: target gone = broken");
            Check(ZipperApiLogic.StatusOf(false, 2, 0) == ZipStatus.Broken, "status: target gone, no lanes = broken");
            Check(ZipperApiLogic.StatusName(ZipStatus.Ok) == "ok" && ZipperApiLogic.StatusName(ZipStatus.Broken) == "broken" && ZipperApiLogic.StateName(SourceState.Inactive) == "inactive", "status / state names");

            // after (preview)
            var now = new List<KeyValuePair<ulong, bool>> { new KeyValuePair<ulong, bool>(1, true) };
            var add = new List<KeyValuePair<ulong, bool>> { new KeyValuePair<ulong, bool>(2, true) };
            ZipperApiLogic.After(now, add, "add", out int n, out int m);
            Check(n == 2 && m == 2 && ConnectionLogic.IsActive(true, m), "after: second real link activates the zipper");
            ZipperApiLogic.After(now, new List<KeyValuePair<ulong, bool>> { new KeyValuePair<ulong, bool>(2, false) }, "add", out n, out m);
            Check(n == 2 && m == 1 && !ConnectionLogic.IsActive(true, m), "after: a link without a real lane does not activate");
            ZipperApiLogic.After(new List<KeyValuePair<ulong, bool>> { new KeyValuePair<ulong, bool>(1, true), new KeyValuePair<ulong, bool>(2, true) }, new List<KeyValuePair<ulong, bool>> { new KeyValuePair<ulong, bool>(2, true) }, "remove", out n, out m);
            Check(n == 1 && m == 1, "after: remove one of two");
            Check(ConnectionLogic.ActiveAfter(true, 1, true, LinkToggle.Add) == ConnectionLogic.IsActive(true, 2), "after agrees with the tool's ActiveAfter");

            // the tool's texts (unchanged from ZipperToolSystem.ToggleLink 1.10.0)
            Check(ZipperMessages.AfterAdd(false, false, 0, out bool warn) == "Saved, but the junction has no lane from there to here, so it shows broken (red dashed). Connect the lanes first." && warn, "text: add without a real lane (warning)");
            Check(ZipperMessages.AfterAdd(true, true, 2, out warn) == "Zipper on: 2 lanes take turns into this lane." && !warn, "text: zipper on");
            Check(ZipperMessages.AfterAdd(true, false, 1, out warn) == "Zipper lane saved. Add a second lane into this lane to start the zipper." && !warn, "text: first lane saved");
            Check(ZipperMessages.AfterRemove(false, false, 0) == "Zipper lane removed. No zipper here now.", "text: removed, none left");
            Check(ZipperMessages.AfterRemove(true, true, 2) == "Zipper lane removed. 2 lanes still take turns here.", "text: removed, still active");
            Check(ZipperMessages.AfterRemove(true, false, 1) == "Zipper lane removed. This lane is no longer a zipper (needs 2 lanes coming in).", "text: removed, inactive");
        }

        /// <summary>JR-T-084: ZipperSet request parsing, clamping and texts.</summary>
        private static void ZipperApiSetTests()
        {
            Check(ZipperApiLogic.ParseSet("{\"node\":\"12:1\",\"target\":\"5:1/2\",\"lookAhead\":180}", out ZipSetRequest q, out string why)
                  && q.NodeIndex == 12 && q.NodeVersion == 1 && q.Target.Matches(5, 1, 2) && q.HasLookAhead && q.LookAhead == 180 && !q.HasArrowInterval, "set: look-up only");
            Check(ZipperApiLogic.ParseSet("{\"node\":12,\"target\":\"5/2\",\"arrowInterval\":40}", out q, out why) && !q.HasLookAhead && q.HasArrowInterval && q.ArrowInterval == 40, "set: interval only");
            Check(ZipperApiLogic.ParseSet("{\"node\":12,\"target\":\"5/2\",\"lookAhead\":100,\"arrowInterval\":null,\"x\":1}", out q, out why) && q.HasLookAhead && !q.HasArrowInterval, "set: null = keep; unknown keys ignored");
            foreach (string bad in new[] { "{\"node\":12,\"target\":\"5/2\"}", "{\"node\":12,\"target\":\"5/2\",\"lookAhead\":\"120\"}", "{\"node\":12,\"target\":\"5/2\",\"arrowInterval\":true}",
                "{\"target\":\"5/2\",\"lookAhead\":100}", "{\"node\":12,\"lookAhead\":100}", "{\"node\":12,\"target\":\"5/2\",\"lookAhead\":100,\"sources\":[\"1/1\"]}",
                "{\"node\":12,\"target\":\"5/2\",\"lookAhead\":100,\"action\":\"add\"}", "[1]", "nope" })
                Check(!ZipperApiLogic.ParseSet(bad, out _, out why) && !string.IsNullOrEmpty(why), "set refused: " + bad + " -> " + why);
            Check(ZipperApiLogic.SetLookAhead(180, out bool adj) == 180f && !adj, "set: 180 m kept");
            Check(ZipperApiLogic.SetLookAhead(400, out adj) == 250f && adj && ZipperApiLogic.SetLookAhead(10, out adj) == 50f && adj, "set: look-up clamped to 50-250 (adjusted)");
            Check(ZipperApiLogic.SetLookAhead(1e300, out adj) == 250f && adj && ZipperApiLogic.SetArrowInterval(-1e300, out adj) == 10f && adj, "set: a huge request clamps to the range end (review fix)");
            Check(ZipperApiLogic.SetLookAhead(123.4, out adj) == 123f && adj, "set: look-up rounded to whole metres (adjusted)");
            Check(ZipperApiLogic.SetArrowInterval(25, out adj) == 25f && !adj && ZipperApiLogic.SetArrowInterval(5, out adj) == 10f && adj && ZipperApiLogic.SetArrowInterval(500, out adj) == 100f && adj, "set: interval clamped to 10-100");
            Check(ZipperMessages.AfterSet(true, 180f, 30f) == "Zipper updated: look-up distance 180 m, arrows every 30 m." && ZipperMessages.AfterSet(false, 120f, 25f).StartsWith("No change: "), "set: texts");
        }

        private static void ZipperApiRepoTests()
        {
            string root = RepoRoot();
            if (root == null) { Check(false, "repo root found"); return; }
            string tool = File.ReadAllText(Path.Combine(root, "JunctionRules", "Zipper", "ZipperToolSystem.cs"));
            string api = File.ReadAllText(Path.Combine(root, "JunctionRules", "Api", "JunctionRulesApi.Zipper.cs"));
            string edit = File.ReadAllText(Path.Combine(root, "JunctionRules", "Zipper", "ZipperEdit.cs"));
            // one edit path: both call ZipperEdit.Apply / ConnectionInto / Message; neither writes links itself
            foreach (string m in new[] { "ZipperEdit.Apply(", "ZipperEdit.ConnectionInto(", "ZipperEdit.Message(" })
                Check(tool.Contains(m) && api.Contains(m), "tool and API share " + m);
            Check(!tool.Contains("ZipperStore.AddLinks(") && !api.Contains("ZipperStore.AddLinks(") && edit.Contains("ZipperStore.AddLinks("), "link adds only in ZipperEdit");
            Check(Regex.Matches(tool, @"ZipperStore\.RemoveLink\(").Count == 1 && tool.Contains("private void RemoveBroken(") && !api.Contains("ZipperStore.RemoveLink(") && edit.Contains("ZipperStore.RemoveLink("), "link removes in ZipperEdit (the tool keeps only its broken-marker cleanup)");
            Check(!Regex.IsMatch(tool, "\"Zipper (on|lane)") && edit.Contains("ZipperMessages."), "the tool's texts live in ZipperMessages only");
            Check(api.Contains("ZipperConnections.FindLaneEnds(") && tool.Contains("ZipperConnections.FindLaneEnds("), "tool and API use the same lane ends (the tool's dots)");
            // reflection contract
            Check(Regex.IsMatch(api, @"public const int ZipperApiVersion\s*="), "API: ZipperApiVersion is a public const int field");
            foreach (string m in new[] { "ZipperList(string filterJson)", "ZipperAdd(string json)", "ZipperRemove(string json)", "ZipperPreview(string json)", "ZipperSet(string json)" })
                Check(api.Contains("public static string " + m), "API: public static string " + m);
            Check(Regex.Matches(api, @"=> Run\(""zipper_").Count == 5, "API: every zipper method runs in the shared Run wrapper (main thread, not_ready, never throws)");
            Check(ZipperApiLogic.ZipperApiVersion == 2 && BoxApi.ApiVersion == 1, "ApiVersion stays 1 (older bridges keep binding); ZipperApiVersion 2 (JR-T-084, additive)");
            // JR-T-084: ZipperSet writes through the shared edit (as the tool's panel); ZIPPER carries the values
            string tool2 = StripComments(tool), api2 = StripComments(api);
            Check(api2.Contains("ZipperEdit.SetValues(") && !api2.Contains("ZipperStore.SetValues(") && !tool2.Contains("ZipperStore.SetValues("), "API (and the tool panel) set values through ZipperEdit.SetValues only");
            Check(api2.Contains(".Prop(\"lookAhead\", (int)c.LookAhead).Prop(\"arrowInterval\", (int)c.ArrowInterval)"), "ZIPPER lists lookAhead and arrowInterval");
        }
    }
}
