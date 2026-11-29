using System;
using System.Collections.Generic;
using Game.Common;
using Game.Tools;
using JunctionRules.Core;
using JunctionRules.Zipper;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace JunctionRules.Api
{
    /// <summary>
    /// JR-T-081: zipper links through the API (the bridge's cs2_zipper), the same reflection contract as the yellow box
    /// methods: static string -> string, JSON in / out, main thread only, never throws, not_ready when JR cannot answer.
    /// The bridge checks ZipperApiVersion (const int, additive: ApiVersion stays 1 so older bridges keep binding) and the
    /// presence of the methods.
    ///
    /// Addressing (what the bridge passes straight from cs2_junction_lanes, no resolving on its side):
    ///   node   = the junction: index, "index:version" or {"index":I,"version":V} (version optional = current one)
    ///   target = the lane cars merge INTO, from lanesOut: "edgeIndex:edgeVersion/laneIndex" (e.g. "155358:1/2")
    ///   sources= the lanes whose cars take turns, from lanesIn: ["526672:1/2","526672:1/3"]
    /// laneIndex is the lane's PathNode lane index (low byte), as the bridge lists it; it is the zipper record's lane byte.
    /// A lane ref may also be {"edge":I|"I:V"|{index,version},"lane":L}.
    ///
    /// Same path as the Ctrl+M tool: lane ends from ZipperConnections.FindLaneEnds (the tool's dots: sources = blue,
    /// targets = orange), writes through ZipperEdit.Apply (the tool's click) / ZipperStore, the result read back from the
    /// saved state (ZipperConnections.Build) with the tool's texts (ZipperMessages). As with the tool, a link is saved even
    /// when the junction has no real lane from the source into the target: it shows broken and "warning" is true. A zipper
    /// takes effect only when 2+ saved sources have real lanes into the target (ConnectionLogic.IsActive). The writes are
    /// immediate (applied:"immediate"); the overlay, arrows and planner pick them up on their next update.
    ///
    ///   ZipperList({} | {"node":..} | {"x","z","radius"} | {"minX","minZ","maxX","maxZ"})
    ///     -> {ok,apiVersion,modVersion,action:"zipper_list",zipperApiVersion,enabled,count,zippers:[ZIPPER]}
    ///   ZipperAdd({"node","target","sources":[..]})   ZipperRemove({"node","target"(,"sources")})
    ///     -> {ok,...,action:"zipper_add"|"zipper_remove",zipperApiVersion,enabled,node,target,applied,changed,
    ///         links:[{source,outcome,realLane}],message,warning,zipper:ZIPPER|null}
    ///     Remove without sources removes every link into the target. Refusals: already_saved (add, nothing new),
    ///     not_saved (remove, nothing saved), no_such_lane / wrong_side (+ laneEnds {sources,targets}), not_found, bad_target.
    ///   ZipperPreview({"node","target","sources"(,"action":"add"|"remove")}) -> the same without writing, plus
    ///     for, would ("add"|"remove"|"refuse"), wouldApply, error/reason on a refusal, after {sources,matched,active,status}.
    ///   ZipperSet({"node","target","lookAhead"?: m,"arrowInterval"?: m})   (JR-T-084, ZipperApiVersion 2)
    ///     -> {ok,...,action:"zipper_set",zipperApiVersion,enabled,node,position,target,applied:"immediate",changed,
    ///         lookAhead,arrowInterval (the values now), adjusted:{lookAhead?: requested, arrowInterval?: requested}
    ///         (only values that were clamped to the range / rounded to whole metres), message, zipper:ZIPPER}
    ///     At least one value. Look-up distance 50-250 m (how far before the merge point the zipper plans the cars, also
    ///     how far back the merge arrows go), arrow interval 10-100 m; both whole metres, set on every link of the zipper.
    ///     Refusals: bad_target (bad request), not_found (node), not_saved (no zipper into that target at the node).
    ///   ZIPPER = {node,position:[x,z],target,targetPresent,active,matched,status ok|partial|waiting|broken,
    ///             lookAhead,arrowInterval (m, the values in use; JR-T-084), lookAheadSaved,arrowIntervalSaved (false =
    ///             a zipper saved before 1.12.0 that uses the former global value / 25 m until it is edited),
    ///             sources:[{lane,state active|inactive|broken,realLane:"I:V"|null}]}
    /// enabled = the master switch (setting "Zipper merge"); links are kept and edited while it is off, cars ignore them.
    /// </summary>
    public static partial class JunctionRulesApi
    {
        public const int ZipperApiVersion = ZipperApiLogic.ZipperApiVersion;

        public static string ZipperList(string filterJson) => Run("zipper_list", filterJson, ZipperListCore);
        public static string ZipperAdd(string json) => Run("zipper_add", json, s => ZipperEditCore("zipper_add", "add", s, false));
        public static string ZipperRemove(string json) => Run("zipper_remove", json, s => ZipperEditCore("zipper_remove", "remove", s, false));
        public static string ZipperPreview(string json) => Run("zipper_preview", json, s => ZipperEditCore("zipper_preview", null, s, true));
        /// <summary>JR-T-084 (ZipperApiVersion 2): sets a zipper's look-up distance and/or arrow interval.</summary>
        public static string ZipperSet(string json) => Run("zipper_set", json, ZipperSetCore);

        private static bool ZipperEnabled => Mod.Settings != null && Mod.Settings.ZipperOn;

        private static JsonOut ZipBegin(bool ok, string action)
        {
            JsonOut j = BoxApi.Begin(ok, ModVersion, action);
            j.Prop("zipperApiVersion", ZipperApiVersion).Prop("enabled", ZipperEnabled);
            return j;
        }

        private static string ZipError(string action, string code, string reason, Action<JsonOut> extra = null)
        {
            JsonOut j = ZipBegin(false, action);
            j.Prop("error", code).Prop("reason", reason ?? "");
            extra?.Invoke(j);
            return j.EndObject().ToString();
        }

        private static string Id(Entity e) => e.Index + ":" + e.Version;

        private static string Ref(LaneEndId id) => ZipLaneRef.Text(id.Edge.Index, id.Edge.Version, id.Lane);

        // ------------------------------------------------------------------ list

        private static string ZipperListCore(string json)
        {
            if (!ZipperApiLogic.ParseFilter(json, out ZipFilter f, out string bad)) return ZipError("zipper_list", BoxApiErrors.BadTarget, bad);
            EntityManager em = Em;
            var conns = new List<ZipperConnection>();
            var all = new List<ZipperConnection>();
            if (f.HasNode)
            {
                Entity n = Find(em, f.NodeIndex, f.NodeVersion, ComponentType.ReadOnly<Game.Net.Node>());
                if (n == Entity.Null) return ZipError("zipper_list", BoxApiErrors.NotFound, NoNode(f.NodeIndex, f.NodeVersion));
                ZipperConnections.Build(em, n, conns);
                all.AddRange(conns);
            }
            else
            {
                using (EntityQuery q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<ZipperLink>() }, None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() } }))
                using (NativeArray<Entity> nodes = q.ToEntityArray(Allocator.Temp))
                {
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        float3 p = NodePos(em, nodes[i]);
                        if (!f.Area.Passes(p.x, p.z)) continue;
                        ZipperConnections.Build(em, nodes[i], conns);
                        all.AddRange(conns);
                    }
                }
            }
            JsonOut j = ZipBegin(true, "zipper_list");
            j.Prop("count", all.Count).Name("zippers").BeginArray();
            foreach (ZipperConnection c in all) WriteConnection(em, j, c);
            j.EndArray();
            return j.EndObject().ToString();
        }

        private static string NoNode(int index, int version) => $"no node {index}" + (version >= 0 ? ":" + version : "") + " in this city";

        private static float3 NodePos(EntityManager em, Entity n) =>
            em.HasComponent<Game.Net.Node>(n) ? em.GetComponentData<Game.Net.Node>(n).m_Position : default;

        private static void WriteConnection(EntityManager em, JsonOut j, ZipperConnection c)
        {
            float3 p = NodePos(em, c.Node);
            int matched = 0;
            foreach (ZipperSource s in c.Sources) if (s.RealLane != Entity.Null) matched++;
            ZipStatus st = ZipperApiLogic.StatusOf(c.TargetPresent, c.Sources.Count, matched);
            j.BeginObject().Prop("node", Id(c.Node));
            j.Name("position").BeginArray().Value(p.x, 2).Value(p.z, 2).EndArray();
            j.Prop("target", Ref(c.Target)).Prop("targetPresent", c.TargetPresent).Prop("active", c.Active).Prop("matched", c.Matched)
             .Prop("status", ZipperApiLogic.StatusName(st));
            j.Prop("lookAhead", (int)c.LookAhead).Prop("arrowInterval", (int)c.ArrowInterval)
             .Prop("lookAheadSaved", c.LookAheadDm != 0).Prop("arrowIntervalSaved", c.ArrowIntervalDm != 0);
            j.Name("sources").BeginArray();
            foreach (ZipperSource s in c.Sources)
            {
                j.BeginObject().Prop("lane", Ref(s.Id)).Prop("state", ZipperApiLogic.StateName(s.State));
                if (s.RealLane != Entity.Null) j.Prop("realLane", Id(s.RealLane)); else j.Name("realLane").Null();
                j.EndObject();
            }
            j.EndArray().EndObject();
        }

        // ------------------------------------------------------------------ add / remove / preview

        private static string ZipperEditCore(string action, string fixedAction, string json, bool preview)
        {
            bool isRemove = fixedAction == "remove";
            if (!ZipperApiLogic.ParseRequest(json, !isRemove, preview, out ZipRequest req, out string bad)) return ZipError(action, BoxApiErrors.BadTarget, bad);
            string what = fixedAction ?? req.Action;
            EntityManager em = Em;
            Entity node = Find(em, req.NodeIndex, req.NodeVersion, ComponentType.ReadOnly<Game.Net.Node>());
            if (node == Entity.Null || !em.HasBuffer<Game.Net.ConnectedEdge>(node)) return ZipError(action, BoxApiErrors.NotFound, NoNode(req.NodeIndex, req.NodeVersion));

            var ends = new List<LaneEnd>();
            ZipperConnections.FindLaneEnds(em, node, ends);
            var conns = new List<ZipperConnection>();
            ZipperConnections.Build(em, node, conns);
            Action<JsonOut> laneEnds = j => WriteLaneEnds(j, ends);

            // the target: an orange dot (cars enter the road here); for remove also a saved target whose road is gone
            ZipperConnection conn = null;
            LaneEndId target = default;
            bool targetFound = false;
            foreach (LaneEnd e in ends)
            {
                if (!req.Target.Matches(e.Id.Edge.Index, e.Id.Edge.Version, e.Id.Lane)) continue;
                if (e.IsSource) continue;
                target = e.Id; targetFound = true; break;
            }
            if (!targetFound && what == "remove")
                foreach (ZipperConnection c in conns)
                    if (req.Target.Matches(c.Target.Edge.Index, c.Target.Edge.Version, c.Target.Lane)) { target = c.Target; targetFound = true; break; }
            if (!targetFound)
            {
                bool wrong = false;
                foreach (LaneEnd e in ends) if (e.IsSource && req.Target.Matches(e.Id.Edge.Index, e.Id.Edge.Version, e.Id.Lane)) wrong = true;
                return wrong
                    ? ZipError(action, ZipperApiErrors.WrongSide, $"target {req.Target} is a lane where cars come in (a source, blue dot): the target is where they go, from lanesOut (orange dot)", laneEnds)
                    : ZipError(action, ZipperApiErrors.NoSuchLane, $"target {req.Target} is no lane end of junction {Id(node)} where cars leave (orange dot)", laneEnds);
            }
            ulong targetKey = ZipperConnections.KeyOf(target);
            foreach (ZipperConnection c in conns) if (c.TargetKey == targetKey) conn = c;

            // the sources: blue dots (cars come in); for remove also saved sources whose road is gone; none on remove = all saved
            var sources = new List<LaneEndId>();
            if (req.Sources.Count == 0 && conn != null) foreach (ZipperSource s in conn.Sources) sources.Add(s.Id);
            foreach (ZipLaneRef r in req.Sources)
            {
                bool found = false;
                foreach (LaneEnd e in ends)
                    if (e.IsSource && r.Matches(e.Id.Edge.Index, e.Id.Edge.Version, e.Id.Lane)) { sources.Add(e.Id); found = true; break; }
                if (!found && what == "remove" && conn != null)
                    foreach (ZipperSource s in conn.Sources)
                        if (r.Matches(s.Id.Edge.Index, s.Id.Edge.Version, s.Id.Lane)) { sources.Add(s.Id); found = true; break; }
                if (found) continue;
                bool wrong = false;
                foreach (LaneEnd e in ends) if (!e.IsSource && r.Matches(e.Id.Edge.Index, e.Id.Edge.Version, e.Id.Lane)) wrong = true;
                return wrong
                    ? ZipError(action, ZipperApiErrors.WrongSide, $"source {r} is a lane where cars leave (a target, orange dot): sources come from lanesIn (blue dot)", laneEnds)
                    : ZipError(action, ZipperApiErrors.NoSuchLane, $"source {r} is no lane end of junction {Id(node)} where cars come in (blue dot)", laneEnds);
            }

            // decisions (Core/ZipperApiLogic.Decide) and the real-lane facts (the tool's RealLaneTo)
            var lanes = new List<Entity>();
            var links = new List<LaneLink>();
            ZipperConnections.RealLanes(em, node, lanes, links);
            var outcomes = new List<ZipLinkOutcome>();
            var real = new List<bool>();
            var saved = new List<KeyValuePair<ulong, bool>>();
            var changed = new List<KeyValuePair<ulong, bool>>();
            if (conn != null) foreach (ZipperSource s in conn.Sources) saved.Add(new KeyValuePair<ulong, bool>(s.Key, s.RealLane != Entity.Null));
            bool any = false;
            foreach (LaneEndId s in sources)
            {
                ulong key = ZipperConnections.KeyOf(s);
                bool isSaved = ZipperStore.IndexOfLink(em, node, target, s) >= 0;
                ZipLinkOutcome o = ZipperApiLogic.Decide(what, isSaved);
                bool r = ConnectionLogic.FindLane(links, key, targetKey) >= 0 && TargetAtNode(ends, target);
                outcomes.Add(o);
                real.Add(r);
                if (ZipperApiLogic.Changes(o)) { any = true; changed.Add(new KeyValuePair<ulong, bool>(key, r)); }
            }
            if (!any && what == "remove" && req.Sources.Count == 0 && conn != null) any = true;   // an old target-only record
            string refusalCode = null, refusalReason = null;
            if (!any)
            {
                if (what == "remove")
                {
                    refusalCode = ZipperApiErrors.NotSaved;
                    refusalReason = sources.Count == 0 ? $"no zipper lanes are saved into {req.Target} at junction {Id(node)}" : "none of these zipper lanes is saved: nothing to remove";
                }
                else
                {
                    refusalCode = ZipperApiErrors.AlreadySaved;
                    refusalReason = "every one of these zipper lanes is saved already: nothing to add";
                }
            }

            if (preview)
            {
                ZipperApiLogic.After(saved, changed, what, out int nSources, out int nMatched);
                bool present = TargetAtNode(ends, target);
                JsonOut p = ZipBegin(true, action);
                p.Prop("for", what).Prop("would", refusalCode != null ? "refuse" : what).Prop("wouldApply", refusalCode == null);
                if (refusalCode != null) p.Prop("error", refusalCode).Prop("reason", refusalReason);
                WriteHead(p, node, target, sources, outcomes, real);
                p.Name("after").BeginObject().Prop("sources", nSources).Prop("matched", nMatched)
                 .Prop("active", ConnectionLogic.IsActive(present, nMatched))
                 .Prop("status", ZipperApiLogic.StatusName(ZipperApiLogic.StatusOf(present, nSources, nMatched))).EndObject();
                p.Name("zipper");
                if (conn != null) WriteConnection(em, p, conn); else p.Null();
                return p.EndObject().ToString();
            }

            if (refusalCode != null)
                return ZipError(action, refusalCode, refusalReason, j => { WriteHead(j, node, target, sources, outcomes, real); j.Name("zipper"); if (conn != null) WriteConnection(em, j, conn); else j.Null(); });

            // writes: the tool's edit per link (ZipperEdit.Apply); remove-all of a target with no sources left = the store's RemoveTarget
            LinkToggle t = what == "remove" ? LinkToggle.Remove : LinkToggle.Add;
            ulong lastKey = 0;
            for (int i = 0; i < sources.Count; i++)
            {
                if (!ZipperApiLogic.Changes(outcomes[i])) continue;
                ZipperEdit.Apply(em, node, target, sources[i], t, "zipper API");
                lastKey = ZipperConnections.KeyOf(sources[i]);
            }
            if (what == "remove" && req.Sources.Count == 0) ZipperStore.RemoveTarget(em, node, target);   // also an old target-only record
            ZipperConnection now = ZipperEdit.ConnectionInto(em, node, targetKey);
            string message = ZipperEdit.Message(t, now, lastKey, out bool warn);
            if (t == LinkToggle.Add) for (int i = 0; i < sources.Count; i++) if (outcomes[i] == ZipLinkOutcome.Add && !real[i]) warn = true;
            if (warn) message = ZipperMessages.NoRealLane;
            JsonOut o2 = ZipBegin(true, action);
            WriteHead(o2, node, target, sources, outcomes, real);
            o2.Prop("applied", "immediate").Prop("changed", true).Prop("message", message).Prop("warning", warn);
            o2.Name("zipper");
            if (now != null) WriteConnection(em, o2, now); else o2.Null();
            return o2.EndObject().ToString();
        }

        // ------------------------------------------------------------------ set (JR-T-084)

        private static string ZipperSetCore(string json)
        {
            const string action = "zipper_set";
            if (!ZipperApiLogic.ParseSet(json, out ZipSetRequest req, out string bad)) return ZipError(action, BoxApiErrors.BadTarget, bad);
            EntityManager em = Em;
            Entity node = Find(em, req.NodeIndex, req.NodeVersion, ComponentType.ReadOnly<Game.Net.Node>());
            if (node == Entity.Null) return ZipError(action, BoxApiErrors.NotFound, NoNode(req.NodeIndex, req.NodeVersion));
            var conns = new List<ZipperConnection>();
            ZipperConnections.Build(em, node, conns);
            ZipperConnection conn = null;
            foreach (ZipperConnection c in conns)
                if (req.Target.Matches(c.Target.Edge.Index, c.Target.Edge.Version, c.Target.Lane)) { conn = c; break; }
            if (conn == null) return ZipError(action, ZipperApiErrors.NotSaved, $"no zipper is saved into {req.Target} at junction {Id(node)} (ZipperList shows the saved ones)");
            bool adjLook = false, adjInterval = false;
            float? look = req.HasLookAhead ? ZipperApiLogic.SetLookAhead(req.LookAhead, out adjLook) : (float?)null;
            float? interval = req.HasArrowInterval ? ZipperApiLogic.SetArrowInterval(req.ArrowInterval, out adjInterval) : (float?)null;
            ZipperEdit.SetValues(em, node, conn.Target, look, interval, "zipper API", out bool changed);
            ZipperConnection now = ZipperEdit.ConnectionInto(em, node, conn.TargetKey) ?? conn;
            JsonOut j = ZipBegin(true, action);
            float3 p = NodePos(em, node);
            j.Prop("node", Id(node));
            j.Name("position").BeginArray().Value(p.x, 2).Value(p.z, 2).EndArray();
            j.Prop("target", Ref(conn.Target)).Prop("applied", "immediate").Prop("changed", changed)
             .Prop("lookAhead", (int)now.LookAhead).Prop("arrowInterval", (int)now.ArrowInterval);
            j.Name("adjusted").BeginObject();
            if (adjLook) j.Prop("lookAhead", req.LookAhead, 2);
            if (adjInterval) j.Prop("arrowInterval", req.ArrowInterval, 2);
            j.EndObject();
            j.Prop("message", ZipperMessages.AfterSet(changed, now.LookAhead, now.ArrowInterval));
            j.Name("zipper");
            WriteConnection(em, j, now);
            return j.EndObject().ToString();
        }

        /// <summary>The target road still meets the node (a removed target's edge may be gone).</summary>
        private static bool TargetAtNode(List<LaneEnd> ends, LaneEndId target)
        {
            foreach (LaneEnd e in ends) if (!e.IsSource && e.Id.Equals(target)) return true;
            return false;
        }

        private static void WriteHead(JsonOut j, Entity node, LaneEndId target, List<LaneEndId> sources, List<ZipLinkOutcome> outcomes, List<bool> real)
        {
            float3 p = NodePos(Em, node);
            j.Prop("node", Id(node));
            j.Name("position").BeginArray().Value(p.x, 2).Value(p.z, 2).EndArray();
            j.Prop("target", Ref(target));
            j.Name("links").BeginArray();
            for (int i = 0; i < sources.Count && i < outcomes.Count; i++)
                j.BeginObject().Prop("source", Ref(sources[i])).Prop("outcome", ZipperApiLogic.OutcomeName(outcomes[i])).Prop("realLane", real[i]).EndObject();
            j.EndArray();
        }

        private static void WriteLaneEnds(JsonOut j, List<LaneEnd> ends)
        {
            j.Name("laneEnds").BeginObject();
            j.Name("sources").BeginArray();
            foreach (LaneEnd e in ends) if (e.IsSource) j.Value(Ref(e.Id));
            j.EndArray().Name("targets").BeginArray();
            foreach (LaneEnd e in ends) if (!e.IsSource) j.Value(Ref(e.Id));
            j.EndArray().EndObject();
        }
    }
}
