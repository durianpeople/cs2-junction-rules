using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using JunctionRules.Core;
using Unity.Entities;
using Unity.Mathematics;

namespace JunctionRules.Boxes
{
    /// <summary>
    /// 0.4.2-probe (JR-T-007b): the box OUTLINE of a junction node or a building exit (0.4.3: car exit, was 'entrance'), read from the game (read-only)
    /// and solved by the game-independent Core (CarriagewayOutline.BuildStraight / EntranceBox.BuildStraight, both on
    /// StraightBox.Solve). One shape for the paint (Paint/YellowBoxPaintSystem.cs) and the tool's hover outline
    /// (YellowBoxToolSystem.cs). Moved here from the paint system (FootwayWidths, EdgeLeftEnd, MarkedCrossings, Sample);
    /// new: inner node curves, yield / signal flags, conflict paths, stop / give-way lines. Never writes anything.
    /// </summary>
    internal static class BoxShapes
    {
        internal sealed class Shape
        {
            public List<V3> Outline;
            public string Failure;
            public List<string> Notes = new List<string>();
            public int Arms;
            public bool Roundabout;
            /// <summary>The edges (and nodes) the shape was read from: a change to any of them needs a rebuild.</summary>
            public List<Entity> Sources = new List<Entity>();
            public V3 Position;
            /// <summary>1.9.1 (JR-T-066c F4): Position was set (an exit with no road fails before it is; the hover then draws
            /// no marker rather than one at the world origin).</summary>
            public bool HasPosition;
            /// <summary>Exit box only: window along the edge (metres) and the edge's own part.</summary>
            public double From, To;
            /// <summary>0.4.4 exit box only: the road is divided and the box covers the building's side (Carriageways) only.</summary>
            public bool Divided;
            public uint Carriageways = MedianSplit.AllCarriageways;
            /// <summary>1.10.0 (JR-T-066b): the hover's no-box highlight (Core BoxHover.NoBoxRing of the arms' road-edge mouth
            /// points, or a marker circle); never painted.</summary>
            public List<V3> Hint;
            /// <summary>0.4.8 (JR-T-014b): junction box only: one line naming the solved shape (CarriagewayResult.ShapeSummary), for logs.</summary>
            public string Summary;
        }

        // ------------------------------------------------------------------ junction

        /// <summary>
        /// 0.4.7 (JR-T-013c, G5): the node's road arms in the order Junction() numbers them ("arm 1" = first): its
        /// ConnectedEdge entries that exist, are roads (Game.Net.Road), start or end at the node and carry the node-end
        /// geometry. Same filter as the arm loop of Junction(), which uses this list.
        /// </summary>
        internal static List<Entity> ArmEdges(EntityManager em, Entity node)
        {
            var r = new List<Entity>();
            if (!em.Exists(node) || !em.HasBuffer<ConnectedEdge>(node)) return r;
            DynamicBuffer<ConnectedEdge> connected = em.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < connected.Length; i++)
            {
                Entity e = connected[i].m_Edge;
                if (!em.Exists(e) || !em.HasComponent<Edge>(e) || !em.HasComponent<Game.Net.Road>(e)) continue;
                Edge edge = em.GetComponentData<Edge>(e);
                bool isStart = edge.m_Start == node, isEnd = edge.m_End == node;
                if (!isStart && !isEnd) continue;
                if (isStart ? !em.HasComponent<StartNodeGeometry>(e) : !em.HasComponent<EndNodeGeometry>(e)) continue;
                r.Add(e);
            }
            return r;
        }

        /// <summary>0.4.7 (G5): street name (the edge's Aggregated street, NameSystem label; null when none), road prefab name and edge composition width of one road edge, for log lines.</summary>
        internal static ArmLabel Label(EntityManager em, Entity edge, Game.UI.NameSystem names, PrefabSystem prefabs)
        {
            string name = null, prefab = null;
            float width = 0f;
            try
            {
                if (names != null && em.HasComponent<Aggregated>(edge))
                {
                    Entity agg = em.GetComponentData<Aggregated>(edge).m_Aggregate;
                    if (agg != Entity.Null && em.Exists(agg)) name = names.GetRenderedLabelName(agg);
                }
                if (prefabs != null && em.HasComponent<PrefabRef>(edge)) prefab = prefabs.GetPrefabName(em.GetComponentData<PrefabRef>(edge).m_Prefab);
                if (em.HasComponent<Composition>(edge))
                {
                    Entity comp = em.GetComponentData<Composition>(edge).m_Edge;
                    if (em.HasComponent<NetCompositionData>(comp)) width = em.GetComponentData<NetCompositionData>(comp).m_Width;
                }
            }
            catch (Exception) { /* a label is diagnostics only */ }
            return new ArmLabel(name, prefab, width);
        }

        /// <summary>
        /// The junction box of a node: arms from its connected road edges (node slice outer + inner curves, footway
        /// insets), markings (zebras on the node, stop / give-way lines on the arms), the yield flags of the node's car
        /// lanes per arm, signals, and the car-path conflict points; then CarriagewayOutline.BuildStraight.
        /// </summary>
        internal static Shape Junction(EntityManager em, Entity node, double kerbInset, double margin)
        {
            Shape s = GatherJunction(em, node, kerbInset, margin, out JunctionSolveInput input);
            if (input != null) Finish(s, input.Solve());
            return s;
        }

        /// <summary>
        /// JR-T-074: a solved shape onto its gathered Shape (the notes after the gather notes, outline, failure, summary),
        /// the same fields 1.11.0 set at the end of Junction / Entrance.
        /// </summary>
        internal static void Finish(Shape s, SolveResult r)
        {
            s.Notes.AddRange(r.Notes);
            if (r.Summary != null) s.Summary = r.Summary;
            s.Outline = r.Outline;
            s.Failure = r.Failure;
        }

        /// <summary>
        /// JR-T-074: Junction's ECS reads (main thread). A failure before the solve is set on the Shape and 'input' is
        /// null; otherwise 'input' is the plain snapshot the solve needs (safe on a worker, the fingerprint's source).
        /// </summary>
        internal static Shape GatherJunction(EntityManager em, Entity node, double kerbInset, double margin, out JunctionSolveInput input)
        {
            input = null;
            var s = new Shape();
            if (!em.Exists(node) || em.HasComponent<Deleted>(node) || !em.HasComponent<Game.Net.Node>(node) || !em.HasBuffer<ConnectedEdge>(node)) { s.Failure = "node gone"; return s; }
            float3 np = em.GetComponentData<Game.Net.Node>(node).m_Position;
            s.Position = new V3(np.x, np.y, np.z);
            s.HasPosition = true;
            s.Sources.Add(node);
            var arms = new List<ArmInput>();
            var armEdges = new List<Entity>();
            var kerbNotes = new List<string>();
            DynamicBuffer<ConnectedEdge> connected = em.GetBuffer<ConnectedEdge>(node, true);
            for (int i = 0; i < connected.Length; i++)
            {
                Entity e = connected[i].m_Edge;
                if (!em.Exists(e) || !em.HasComponent<Edge>(e)) continue;
                s.Sources.Add(e);
                if (!em.HasComponent<Game.Net.Road>(e)) AddOnce(s.Notes, "non-road edge(s) (path) at the node skipped as arms");
            }
            // 0.4.7 (G5): the arms through ArmEdges, so the log's arm list numbers them as the failure text does
            foreach (Entity e in ArmEdges(em, node))
            {
                Edge edge = em.GetComponentData<Edge>(e);
                bool isStart = edge.m_Start == node;
                EdgeNodeGeometry g = isStart ? em.GetComponentData<StartNodeGeometry>(e).m_Geometry : em.GetComponentData<EndNodeGeometry>(e).m_Geometry;
                // Outer curves m_Left.m_Left / m_Right.m_Right; inner curves m_Left.m_Right / m_Right.m_Left (the halves meet
                // at the middle). Index 0 = the .a end = the mouth.
                var arm = new ArmInput { OuterA = Sample(g.m_Left.m_Left), OuterB = Sample(g.m_Right.m_Right) };
                if (g.m_MiddleRadius > 0f) s.Roundabout = true;
                else
                {
                    arm.InnerA = Sample(g.m_Left.m_Right);
                    arm.InnerB = Sample(g.m_Right.m_Left);
                    // each half's width at the mouth, measured (no middle-offset sign convention needed)
                    arm.HalfA = V2.Distance(arm.OuterA[0].XZ, arm.InnerA[0].XZ);
                    arm.HalfB = V2.Distance(arm.OuterB[0].XZ, arm.InnerB[0].XZ);
                    // 0.4.8 (JR-T-014b, G5): the game's corner kerb data (node composition sync offsets, node-end sync
                    // targets; Core KerbRemap), used only where the one-kerb shape is refused
                    if (em.HasComponent<Composition>(e))
                    {
                        Composition comp = em.GetComponentData<Composition>(e);
                        Entity nodeComp = isStart ? comp.m_StartNode : comp.m_EndNode;
                        if (nodeComp != Entity.Null && em.HasComponent<NetCompositionData>(nodeComp))
                        {
                            NetCompositionData ncd = em.GetComponentData<NetCompositionData>(nodeComp);
                            arm.RemapA = new KerbRemap { Outer = Ctrl(g.m_Left.m_Left), Inner = Ctrl(g.m_Left.m_Right), Offsets = F4(ncd.m_SyncVertexOffsetsLeft), Targets = F4(g.m_SyncVertexTargetsLeft), OuterIsLeft = true, Half = ncd.m_Width * 0.5 + ncd.m_MiddleOffset };
                            arm.RemapB = new KerbRemap { Outer = Ctrl(g.m_Right.m_Right), Inner = Ctrl(g.m_Right.m_Left), Offsets = F4(ncd.m_SyncVertexOffsetsRight), Targets = F4(g.m_SyncVertexTargetsRight), OuterIsLeft = false, Half = ncd.m_Width * 0.5 - ncd.m_MiddleOffset };
                        }
                    }
                }
                if (FootwayWidths(em, e, isStart, out double footLeft, out double footRight, out string src, s.Notes))
                {
                    V2 edgeLeft = EdgeLeftEnd(em, e, isStart, out bool haveEdge);
                    if (haveEdge) CarriagewayOutline.AssignSides(arm.OuterA[0].XZ, arm.OuterB[0].XZ, edgeLeft, footLeft, footRight, out arm.InsetA, out arm.InsetB);
                    else
                    {
                        arm.InsetA = isStart ? footLeft : footRight; arm.InsetB = isStart ? footRight : footLeft;
                        AddOnce(s.Notes, "no edge geometry: footway sides assumed");
                    }
                    kerbNotes.Add($"{arm.InsetA:0.00}|{arm.InsetB:0.00}{src}");
                }
                else kerbNotes.Add("unknown");
                arm.InsetA += kerbInset; arm.InsetB += kerbInset;
                arms.Add(arm);
                armEdges.Add(e);
            }
            s.Arms = arms.Count;
            // 1.10.0 (JR-T-066b): the hover highlight for a junction that gets no box (owner 28 Nov 2026)
            var mouthPts = new List<V3> { s.Position };
            foreach (ArmInput a in arms) { mouthPts.Add(a.OuterA[0]); mouthPts.Add(a.OuterB[0]); }
            s.Hint = BoxHover.NoBoxRing(mouthPts);
            if (arms.Count < 2) { s.Failure = $"{arms.Count} arm(s)"; return s; }
            if (s.Roundabout)
            {
                // 0.4.12 (G26, owner: a box never paints over a median nose or ISLAND): the outline from the outer curves would
                // cover the roundabout's centre island (the tool already refuses roundabouts, BoxSelection; this keeps a saved
                // one from being painted / driven)
                s.Failure = "roundabout: the box would cover the centre island (never on a median or island)";
                return s;
            }
            var markings = MarkedCrossings(em, node, out int unmarked);
            int zebras = markings.Count, stopLines = 0, noses = 0;
            foreach (Entity e in armEdges) stopLines += StopLines(em, e, markings, em.GetComponentData<Edge>(e).m_Start == node);
            for (int k = 0; k < armEdges.Count; k++)
            {
                noses += MedianNoses(em, armEdges[k], node, markings, s.Notes, out string through);
                if (through != null) { s.Failure = $"arm {k + 1}: {through} (never on a median)"; return s; }
            }
            if (noses > 0) s.Notes.Add($"{noses} median nose(s) at the mouths: kept clear like a marking (+ margin)");
            ReadLanes(em, node, arms, out bool signals, out List<LanePath> paths, out ArmLaneCounts[] counts);
            // 0.4.3 (owner ruling 3): a building's own access road arm yields unless the signs say otherwise
            var signed = new List<bool>(arms.Count);
            var own = new List<bool>(arms.Count);
            for (int k = 0; k < arms.Count; k++) { signed.Add(arms[k].Yielding); own.Add(BoxFacts.IsBuildingRoad(em, armEdges[k])); }
            if (own.Contains(true))
            {
                bool[] y = ExitRules.ArmYield(signed, own, signals);
                bool changed = false;
                for (int k = 0; k < arms.Count; k++) { changed |= arms[k].Yielding != y[k]; arms[k].Yielding = y[k]; }
                s.Notes.Add(changed ? "building access junction: the building's own road arm yields (no signs, no signals)" : "building access junction: arms as signed" + (signals ? " (signals: all equal)" : ""));
            }
            input = new JunctionSolveInput
            {
                Arms = arms, Centre = new V2(np.x, np.z), Markings = markings, Margin = margin, Paths = paths, Signals = signals, Keep = BoxStore.Keep,
                KerbNotes = kerbNotes, KerbInset = kerbInset, Zebras = zebras, StopLines = stopLines, Unmarked = unmarked,
            };
            for (int k = 0; k < arms.Count; k++) input.CountText.Add(counts[k].Describe());
            return s;
        }

        /// <summary>
        /// Per arm: STOP / Give Way (CarLaneFlags.Stop 0x800 / Yield 0x400, set on the node's car lanes by
        /// LaneSystem.cs 7108-7118 from the arm's priority, incl. the Traffic mod's signs) counted over the car lanes
        /// that start at that arm's mouth, with the through ones (CarLaneFlags.Forward, LaneSystem.cs 7054) apart;
        /// the arm yields per Core/ArmYield.cs (JR-T-007b-r F4: its through lanes yield, or with no through movement
        /// most of its lanes; a lone Give Way turn lane on a main-road arm no longer makes it yielding); signals (CarLaneFlags.TrafficLights, LaneSystem.cs 7122-7125) make all arms equal. Also
        /// the car paths for the conflict points: the node's car lanes, minus master lanes (Game.Net.MasterLane: the
        /// merged multi-lane stand-in) and unsafe lanes (CarLaneFlags.Unsafe: u-turns / forbidden-looking moves).
        /// </summary>
        private static void ReadLanes(EntityManager em, Entity node, List<ArmInput> arms, out bool signals, out List<LanePath> paths, out ArmLaneCounts[] counts)
        {
            signals = false;
            paths = new List<LanePath>();
            counts = new ArmLaneCounts[arms.Count];
            for (int k = 0; k < counts.Length; k++) counts[k] = new ArmLaneCounts();
            try { ReadLaneList(em, node, arms, ref signals, paths, counts); }
            finally
            {
                bool[] y = ArmYield.Classify(counts);
                for (int k = 0; k < arms.Count; k++) arms[k].Yielding = y[k];
            }
        }

        private static void ReadLaneList(EntityManager em, Entity node, List<ArmInput> arms, ref bool signals, List<LanePath> paths, ArmLaneCounts[] counts)
        {
            if (!em.HasBuffer<Game.Net.SubLane>(node)) return;
            DynamicBuffer<Game.Net.SubLane> subs = em.GetBuffer<Game.Net.SubLane>(node, true);
            for (int i = 0; i < subs.Length; i++)
            {
                Entity l = subs[i].m_SubLane;
                if (!em.Exists(l) || em.HasComponent<Deleted>(l) || !em.HasComponent<Game.Net.CarLane>(l) || !em.HasComponent<Curve>(l)) continue;
                if (em.HasComponent<MasterLane>(l)) continue;
                CarLaneFlags f = em.GetComponentData<Game.Net.CarLane>(l).m_Flags;
                if ((f & CarLaneFlags.TrafficLights) != 0) signals = true;
                Bezier4x3 bz = em.GetComponentData<Curve>(l).m_Bezier;
                {
                    // every car lane counts for its arm (the arm whose mouth it starts at)
                    int best = -1;
                    double bestD = double.MaxValue;
                    var a = new V2(bz.a.x, bz.a.z);
                    for (int k = 0; k < arms.Count; k++)
                    {
                        double d = BoxPaintGeometry.DistanceToSegment(a, arms[k].OuterA[0].XZ, arms[k].OuterB[0].XZ);
                        if (d < bestD) { bestD = d; best = k; }
                    }
                    if (best >= 0 && bestD < CarriagewayOutline.CrossingAssignMax)
                        counts[best].Add((f & (CarLaneFlags.Stop | CarLaneFlags.Yield)) != 0, (f & CarLaneFlags.Forward) != 0);
                }
                if ((f & CarLaneFlags.Unsafe) != 0 || !em.HasComponent<Lane>(l)) continue;
                Lane lane = em.GetComponentData<Lane>(l);
                var pts = new List<V2>(17);
                for (int k = 0; k <= 16; k++) { float3 p = MathUtils.Position(bz, k / 16f); pts.Add(new V2(p.x, p.z)); }
                paths.Add(new LanePath(pts, Key(lane.m_StartNode), Key(lane.m_EndNode)));
            }
        }

        /// <summary>JR-T-007b-r F9: the PathNode's full 64-bit key (Core LanePath.Key), not its 32-bit hash.</summary>
        private static long Key(Game.Pathfind.PathNode n) => LanePath.Key(n.GetOwnerIndex(), n.GetLaneIndex(), n.GetCurvePos(), n.IsSecondary());

        // ------------------------------------------------------------------ exit (0.4.0-0.4.2: "entrance")

        /// <summary>
        /// The exit box (0.4.3, owner ruling 4: the exit point is the yielding arm's mouth centre, so the box is centred on
        /// the building's CAR EXIT on the road, BoxFacts.Exits, not on the lot middle): the window along the edge
        /// (EntranceLength centred on the exit point, from the edge part's
        /// nearer mouth corners, margin clear of mouths and markings), then EntranceBox.BuildStraight (road mouths =
        /// priority, the driveway = the yielding arm without a mouth of its own).
        /// </summary>
        internal static Shape Entrance(EntityManager em, BoxFacts.Access a, double kerbInset, double length, double margin) => Entrance(em, a, kerbInset, length, margin, null);

        /// <summary>
        /// 0.4.4 (JR-T-011, owner 16 Nov 2026): 'side' = a point on the building's side of the road (the building's
        /// position): on a divided road (Core/MedianSplit) the box runs from that side's kerb to the median only. Null =
        /// kerb to kerb (0.4.3).
        /// </summary>
        internal static Shape Entrance(EntityManager em, BoxFacts.Access a, double kerbInset, double length, double margin, V2? side) =>
            Entrance(em, a, kerbInset, length, margin, side, double.NaN, double.NaN);

        /// <summary>
        /// 0.4.9 (G14): as above over a JOINT window [jointFrom, jointTo] (metres along the edge) of several boxes on this edge
        /// (Core/ExitBoxWindows): the box's own window must still be valid, and the joint one must keep the margins
        /// (Core EntranceBox.WindowFits), else Failure is set and the caller keeps the boxes apart. NaN = the box's own window.
        /// </summary>
        internal static Shape Entrance(EntityManager em, BoxFacts.Access a, double kerbInset, double length, double margin, V2? side, double jointFrom, double jointTo)
        {
            Shape s = GatherEntrance(em, a, kerbInset, length, margin, side, jointFrom, jointTo, out EntranceSolveInput input);
            if (input != null) Finish(s, input.Solve());
            return s;
        }

        /// <summary>JR-T-074: Entrance's ECS reads and window (main thread); 'input' null = failed before the solve.</summary>
        internal static Shape GatherEntrance(EntityManager em, BoxFacts.Access a, double kerbInset, double length, double margin, V2? side, double jointFrom, double jointTo, out EntranceSolveInput input)
        {
            input = null;
            var s = new Shape();
            Entity e = a.Edge;
            if (e == Entity.Null || !em.Exists(e) || !em.HasComponent<Edge>(e) || !em.HasComponent<Curve>(e) || !em.HasComponent<Composition>(e)) { s.Failure = "no road at the exit"; return s; }
            Edge ed = em.GetComponentData<Edge>(e);
            s.Sources.Add(e); s.Sources.Add(ed.m_Start); s.Sources.Add(ed.m_End);
            s.Position = new V3(a.Point.x, a.Point.y, a.Point.z);
            s.HasPosition = true;
            bool known = FootwayWidths(em, e, true, out double footL, out double footR, out string src, s.Notes);
            Entity compEnt = em.GetComponentData<Composition>(e).m_Edge;
            double half = em.HasComponent<NetCompositionData>(compEnt) ? em.GetComponentData<NetCompositionData>(compEnt).m_Width * 0.5 : 0;
            if (!(half > 0)) { s.Failure = "road has no composition width"; return s; }
            Bezier4x3 curve = em.GetComponentData<Curve>(e).m_Bezier;
            bool compLeftIsGeomLeft = true;
            if (em.HasComponent<EdgeGeometry>(e))
            {
                float3 lp = em.GetComponentData<EdgeGeometry>(e).m_Start.m_Left.a;
                float3 tan = MathUtils.Tangent(curve, 0f);
                compLeftIsGeomLeft = V2.Cross(new V2(tan.x, tan.z), new V2(lp.x - curve.a.x, lp.z - curve.a.z)) >= 0;
            }
            else AddOnce(s.Notes, "no edge geometry: footway sides assumed");
            // 0.4.4: divided road = the building's side only, kerb to median (Core/MedianSplit, composition frame)
            V2 hold = new V2(a.Point.x, a.Point.z);
            // 0.4.12 (G26): ANY median bounds it (also on a one-way road), 'margin' clear of the median's real edge (the
            // divider piece), and a divider between the kerb and the exit's carriageway moves the near side in past it
            if (side.HasValue && MedianSide(em, e, a.T, side.Value, margin, out SideSpanResult span, out bool buildingCompLeft) && span.Divided)
            {
                if (span.Degenerate) { s.Failure = $"the exit's lanes between the kerb / median are narrower than the {margin:0.0} m margins (never on a median)"; return s; }
                MedianSplit.Insets(half, footL, footR, span, buildingCompLeft, out footL, out footR);
                s.Divided = true;
                s.Carriageways = span.CarriagewayMask;
                // the exit point held inside the box (review F1 of 0.4.2) moves off the median onto the side's middle
                float3 tn = MathUtils.Tangent(curve, a.T);
                V2 leftDir = new V2(tn.x, tn.z).Normalized.Left;
                double xm = (span.Lo + span.Hi) * 0.5;
                hold = hold + leftDir * (compLeftIsGeomLeft ? -xm : xm);
                s.Notes.Add($"divided road: box on the building's side only ({(buildingCompLeft ? "composition left" : "composition right")}, x {span.Lo:0.00}..{span.Hi:0.00} m, carriageways 0x{span.CarriagewayMask:X}"
                    + (span.FarCut ? $", stops {margin:0.0} m before the median" : "") + (span.NearCut ? $", starts {margin:0.0} m past a median between the kerb and the exit's lanes" : "")
                    + (span.FromPieces ? ", median edges from its pieces" : ", median edges from the lane gap") + ")");
            }
            double gl = (compLeftIsGeomLeft ? footL : footR) + kerbInset, gr = (compLeftIsGeomLeft ? footR : footL) + kerbInset;
            // markings on this stretch: zebras at both end nodes, stop / give-way lines on the edge
            var markings = MarkedCrossings(em, ed.m_Start, out _);
            markings.AddRange(MarkedCrossings(em, ed.m_End, out _));
            StopLines(em, e, markings);
            int nAll = Math.Max(2, (int)Math.Ceiling(a.LengthM) + 1);
            var cl = new List<V2>(nAll);
            var al = new List<double>(nAll);
            for (int i = 0; i < nAll; i++)
            {
                double m = a.LengthM * i / (nAll - 1);
                float3 p = MathUtils.Position(curve, BoxFacts.TAt(curve, (float)m));
                cl.Add(new V2(p.x, p.z)); al.Add(m);
            }
            var spans = new List<AlongSpan>();
            foreach (var m in markings) if (EntranceBox.StripAlong(cl, al, m, half, out AlongSpan sp)) spans.Add(sp);
            if (!EntranceBox.Window(a.AlongM, length, a.MinM, a.MaxM, margin, spans, out double from, out double to, out string why)) { s.Failure = why; return s; }
            if (!double.IsNaN(jointFrom) && !double.IsNaN(jointTo))
            {
                if (!EntranceBox.WindowFits(jointFrom, jointTo, a.MinM, a.MaxM, margin, spans, out string jointWhy)) { s.Failure = "joint box: " + jointWhy; return s; }
                from = jointFrom;
                to = jointTo;
            }
            s.From = from; s.To = to;
            int n = Math.Max(2, (int)Math.Ceiling(to - from) + 1);
            var centre = new List<V3>(n);
            for (int i = 0; i < n; i++)
            {
                float t = BoxFacts.TAt(curve, (float)(from + (to - from) * i / (n - 1)));
                float3 p = MathUtils.Position(curve, t);
                centre.Add(new V3(p.x, p.y, p.z));
            }
            // 0.4.3: the exit stays inside (review F1)
            input = new EntranceSolveInput
            {
                Centre = centre, Half = half, FootLeft = gl, FootRight = gr, Markings = markings, Margin = margin, Hold = hold, Keep = BoxStore.Keep,
                AlongM = a.AlongM, MinM = a.MinM, MaxM = a.MaxM, From = from, To = to, Length = length, SpanCount = spans.Count,
                Known = known, NoteFootL = footL, NoteFootR = footR, Src = src, KerbInset = kerbInset,
            };
            return s;
        }

        // ------------------------------------------------------------------ shared readers (moved from the paint system, 0.4.0)

        /// <summary>0.4.8 (JR-T-014b): a curve's four control points (a = the mouth for node-slice curves).</summary>
        internal static V3[] Ctrl(Bezier4x3 c) => new[] { new V3(c.a.x, c.a.y, c.a.z), new V3(c.b.x, c.b.y, c.b.z), new V3(c.c.x, c.c.y, c.c.z), new V3(c.d.x, c.d.y, c.d.z) };

        internal static double[] F4(float4 v) => new double[] { v.x, v.y, v.z, v.w };

        internal static List<V3> Sample(Bezier4x3 c)
        {
            const int n = 16;   // kerb corner curves: 16 chords keep the kerb within a few cm of the curve
            var r = new List<V3>(n + 1);
            for (int i = 0; i <= n; i++)
            {
                float3 p = MathUtils.Position(c, i / (float)n);
                r.Add(new V3(p.x, p.y, p.z));
            }
            return r;
        }

        /// <summary>
        /// Footway width each side of an arm, from the EDGE composition's LANES (CarriagewayOutline.FootwayWidths):
        /// carriageway = min..max of NetCompositionLane.m_Position.x +- NetLaneData(m_Lane).m_Width / 2 over road, bicycle
        /// and parking lanes; footway = the rest of NetCompositionData.m_Width each side. Not pieces: a Small Road
        /// "Sidewalk With Parking Piece 5" holds both the parking lane and the pavement (see CarriagewayOutline header).
        /// Fallback when the edge composition has no lanes: the node composition, rebuilding the lane positions the way
        /// the game does (piece offset + NetPieceLane.m_Position, x mirrored on an inverted section;
        /// NetCompositionHelpers.cs 1424-1443). 'source' is "" for the edge composition, "n" for the fallback. On false a
        /// "footway unknown" note is added.
        /// </summary>
        internal static bool FootwayWidths(EntityManager em, Entity edge, bool isStart, out double left, out double right, out string source, List<string> notes)
        {
            left = right = 0;
            source = "";
            if (!em.HasComponent<Composition>(edge)) { AddOnce(notes, "footway unknown (no composition): box edge at the outer edge"); return false; }
            Composition comp = em.GetComponentData<Composition>(edge);
            string why = "no edge composition";
            if (comp.m_Edge != Entity.Null && em.HasComponent<NetCompositionData>(comp.m_Edge))
            {
                float width = em.GetComponentData<NetCompositionData>(comp.m_Edge).m_Width;
                var spans = new List<CompositionLaneSpan>();
                if (em.HasBuffer<NetCompositionLane>(comp.m_Edge))
                {
                    DynamicBuffer<NetCompositionLane> lanes = em.GetBuffer<NetCompositionLane>(comp.m_Edge, true);
                    for (int k = 0; k < lanes.Length; k++)
                    {
                        NetCompositionLane l = lanes[k];
                        if (!em.HasComponent<NetLaneData>(l.m_Lane)) continue;
                        NetLaneData ld = em.GetComponentData<NetLaneData>(l.m_Lane);
                        spans.Add(new CompositionLaneSpan(l.m_Position.x, ld.m_Width, CarriagewayOutline.IsCarriagewayLane((int)(l.m_Flags | ld.m_Flags))));
                    }
                }
                if (CarriagewayOutline.FootwayWidths(spans, width, out left, out right, out why))
                {
                    // 0.4.0: a stop bay narrows the pavement only at the stop (CarriagewayOutline.StopBayFootway, heuristic)
                    const CompositionFlags.Side stop = CompositionFlags.Side.PrimaryStop | CompositionFlags.Side.SecondaryStop | CompositionFlags.Side.TertiaryStop;
                    CompositionFlags cf = em.GetComponentData<NetCompositionData>(comp.m_Edge).m_Flags;
                    double l0 = left, r0 = right;
                    left = CarriagewayOutline.StopBayFootway(l0, r0, (cf.m_Left & stop) != 0);
                    right = CarriagewayOutline.StopBayFootway(r0, l0, (cf.m_Right & stop) != 0);
                    if (left != l0 || right != r0) { source = "s"; AddOnce(notes, "stop bay on an arm: that side's footway taken as the other side's (heuristic, 's')"); }
                    return true;
                }
                why = "edge composition: " + why;
            }
            Entity c = isStart ? comp.m_StartNode : comp.m_EndNode;
            if (c != Entity.Null && em.HasComponent<NetCompositionData>(c) && em.HasBuffer<NetCompositionPiece>(c))
            {
                float width = em.GetComponentData<NetCompositionData>(c).m_Width;
                DynamicBuffer<NetCompositionPiece> pieces = em.GetBuffer<NetCompositionPiece>(c, true);
                var spans = new List<CompositionLaneSpan>();
                for (int i = 0; i < pieces.Length; i++)
                {
                    NetCompositionPiece p = pieces[i];
                    if (!em.HasBuffer<NetPieceLane>(p.m_Piece)) continue;
                    bool invert = (p.m_SectionFlags & NetSectionFlags.Invert) != 0;
                    DynamicBuffer<NetPieceLane> pl = em.GetBuffer<NetPieceLane>(p.m_Piece, true);
                    for (int k = 0; k < pl.Length; k++)
                    {
                        if (!em.HasComponent<NetLaneData>(pl[k].m_Lane)) continue;
                        NetLaneData ld = em.GetComponentData<NetLaneData>(pl[k].m_Lane);
                        double x = p.m_Offset.x + (invert ? -pl[k].m_Position.x : pl[k].m_Position.x);
                        spans.Add(new CompositionLaneSpan(x, ld.m_Width, CarriagewayOutline.IsCarriagewayLane((int)(ld.m_Flags | pl[k].m_ExtraFlags))));
                    }
                }
                if (CarriagewayOutline.FootwayWidths(spans, width, out left, out right, out string why2))
                {
                    // The start-node composition is mirrored against the edge frame (CompositionSelectSystem.GetNodeFlags
                    // XORs General.Invert and inverts the side flags when isStart; GetCompositionPieces then reverses the
                    // sections), so its x < 0 is the edge's RIGHT. Swap back into the edge frame AssignSides expects.
                    if (isStart) { double t = left; left = right; right = t; }
                    source = "n"; return true;
                }
                why += "; node composition: " + why2;
            }
            AddOnce(notes, "footway unknown (" + why + "): box edge at the outer edge");
            return false;
        }

        /// <summary>
        /// 0.4.4 (JR-T-011): the building side's span of the edge composition (Core/MedianSplit.SideSpan over the EDGE
        /// composition's NetCompositionLane: m_Position.x, NetLaneData m_Width, m_Carriageway, m_Flags | NetLaneData
        /// m_Flags). 'side' = a point on the building's side; compLeft = that side is the composition's left (x &lt; 0), the
        /// same frame test as Entrance (EdgeGeometry m_Start.m_Left.a against the curve tangent). False = no composition.
        /// </summary>
        internal static bool MedianSide(EntityManager em, Entity edge, float t, V2 side, out SideSpanResult span, out bool compLeft) =>
            MedianSide(em, edge, t, side, 0, out span, out compLeft);

        /// <summary>
        /// 0.4.12 (JR-T-018, G26): as above with the median pieces (Dividers) and 'margin' kept clear of a median's edge
        /// (Core/MedianSplit.SideSpan).
        /// </summary>
        internal static bool MedianSide(EntityManager em, Entity edge, float t, V2 side, double margin, out SideSpanResult span, out bool compLeft)
        {
            span = new SideSpanResult { CarriagewayMask = MedianSplit.AllCarriageways };
            compLeft = true;
            if (!em.HasComponent<Composition>(edge) || !em.HasComponent<Curve>(edge)) return false;
            Entity ce = em.GetComponentData<Composition>(edge).m_Edge;
            if (ce == Entity.Null || !em.HasBuffer<NetCompositionLane>(ce)) return false;
            Bezier4x3 curve = em.GetComponentData<Curve>(edge).m_Bezier;
            bool compLeftIsGeomLeft = true;
            if (em.HasComponent<EdgeGeometry>(edge))
            {
                float3 lp = em.GetComponentData<EdgeGeometry>(edge).m_Start.m_Left.a;
                float3 tan0 = MathUtils.Tangent(curve, 0f);
                compLeftIsGeomLeft = V2.Cross(new V2(tan0.x, tan0.z), new V2(lp.x - curve.a.x, lp.z - curve.a.z)) >= 0;
            }
            float3 p = MathUtils.Position(curve, t), tan = MathUtils.Tangent(curve, t);
            bool posCross = V2.Cross(new V2(tan.x, tan.z), new V2(side.X - p.x, side.Z - p.z)) >= 0;
            compLeft = posCross == compLeftIsGeomLeft;
            DynamicBuffer<NetCompositionLane> lanes = em.GetBuffer<NetCompositionLane>(ce, true);
            var info = new List<CompositionLaneInfo>(lanes.Length);
            for (int k = 0; k < lanes.Length; k++)
            {
                NetCompositionLane l = lanes[k];
                if (!em.HasComponent<NetLaneData>(l.m_Lane)) continue;
                NetLaneData ld = em.GetComponentData<NetLaneData>(l.m_Lane);
                info.Add(new CompositionLaneInfo(l.m_Position.x, ld.m_Width, l.m_Carriageway, (int)(l.m_Flags | ld.m_Flags)));
            }
            return MedianSplit.SideSpan(info, Dividers(em, ce), compLeft, margin, out span);
        }

        /// <summary>
        /// 0.4.12 (JR-T-018, G26): a composition's median / divider pieces: NetCompositionPiece with NetPieceFlags.BlockTraffic
        /// (set from NetDividerPiece.m_BlockTraffic, NetInitializeSystem.cs 1276-1286; the same test RoadBuilder uses for its
        /// own "is median", NetworkConfigExtensionsUtil.IsMedian), not Underground / Overhead (pipes, cables), x from
        /// m_Offset.x - m_Size.x / 2 to m_Offset.x + m_Size.x / 2 (composition frame, as the lanes). Live 17 Nov: Sunset
        /// Street 1155147 "Median Piece 2" x -1..1, Ironplace Avenue 663337 "Median Piece 2" x -1..1.
        /// </summary>
        internal static List<DividerInfo> Dividers(EntityManager em, Entity composition)
        {
            var r = new List<DividerInfo>();
            if (composition == Entity.Null || !em.HasBuffer<NetCompositionPiece>(composition)) return r;
            DynamicBuffer<NetCompositionPiece> pieces = em.GetBuffer<NetCompositionPiece>(composition, true);
            for (int i = 0; i < pieces.Length; i++)
            {
                NetCompositionPiece p = pieces[i];
                if ((p.m_PieceFlags & NetPieceFlags.BlockTraffic) == 0) continue;
                if ((p.m_SectionFlags & (NetSectionFlags.Underground | NetSectionFlags.Overhead)) != 0) continue;
                r.Add(new DividerInfo(p.m_Offset.x - p.m_Size.x * 0.5, p.m_Offset.x + p.m_Size.x * 0.5));
            }
            return r;
        }

        /// <summary>
        /// 0.4.12 (JR-T-018, G26, owner 17 Nov 2026: junction boxes never paint over a median nose or island). An arm's
        /// median at the junction is its NODE composition's divider piece (NetCompositionPiece with BlockTraffic, above
        /// ground; Composition.m_StartNode / m_EndNode). Live 17 Nov, node 621408, Sunset Street arms 953631 / 1155147: the
        /// node end carries "Median Intersection Piece 2" (flat road surface, no BlockTraffic: drivable) and "Median End
        /// Piece 2" (BlockTraffic | PreserveShape: the raised nose, NetPieceData m_Width 2, m_Length 0.6; mesh z -0.3..0.3;
        /// "Median End Piece 5": 5 x 1.6). The nose is added to 'into' as a strip across the median at the mouth, as long
        /// (along the arm) as the piece (NetCompositionPiece.m_Size.z = NetPieceData.m_Length, NetCompositionHelpers.cs
        /// 795-797), from the mouth inward: CarriagewayOutline.StopDistances then starts the box 'margin' past its junction
        /// side and a nose past the kerb lines holds the mouth (as a zebra). Cross position: node composition x on the
        /// node-end halves (m_Left = [outer left, middle], m_Right = [middle, outer right], split at m_MiddleOffset; the
        /// node mesh's own mapping, BatchMeshHelpers.cs 650-656). A BlockTraffic piece WITHOUT PreserveShape on a node end
        /// is a median running on through the junction (no median break): 'through' names it and the caller builds no box.
        /// Returns how many noses were added.
        /// </summary>
        internal static int MedianNoses(EntityManager em, Entity edge, Entity node, List<CrosswalkStrip> into, out string through) =>
            MedianNoses(em, edge, node, into, null, out through);

        /// <summary>
        /// Review 1 F3 / F4 (0.4.12): the nose's cross position comes from the EDGE's own median piece (edge composition frame,
        /// the same frame test as Entrance: EdgeGeometry left against the curve tangent), mapped linearly onto the edge's end
        /// line at this node (the mouth); the node piece gives only its presence, width and length. The node composition's own
        /// frame mirrors at an end node (GeometrySystem 824 / 868 / 2495 negate m_MiddleOffset), so an asymmetric median read
        /// in the node frame could land mirrored; the edge frame cannot. No edge median piece near it: the node halves
        /// (NodeMouth) as before. 'notes' gets a line when a node's data is missing (no silent skip).
        /// </summary>
        internal static int MedianNoses(EntityManager em, Entity edge, Entity node, List<CrosswalkStrip> into, List<string> notes, out string through)
        {
            through = null;
            if (!em.HasComponent<Edge>(edge) || !em.HasComponent<Composition>(edge)) return 0;
            bool isStart = em.GetComponentData<Edge>(edge).m_Start == node;
            Composition comp = em.GetComponentData<Composition>(edge);
            Entity nc = isStart ? comp.m_StartNode : comp.m_EndNode;
            if (nc == Entity.Null || !em.HasBuffer<NetCompositionPiece>(nc) || !em.HasComponent<NetCompositionData>(nc)
                || (isStart ? !em.HasComponent<StartNodeGeometry>(edge) : !em.HasComponent<EndNodeGeometry>(edge)))
            {
                AddOnce(notes, $"median noses not read on road {edge.Index} (no node composition / pieces / node geometry)");
                return 0;
            }
            EdgeNodeGeometry g = isStart ? em.GetComponentData<StartNodeGeometry>(edge).m_Geometry : em.GetComponentData<EndNodeGeometry>(edge).m_Geometry;
            NetCompositionData ncd = em.GetComponentData<NetCompositionData>(nc);
            float3 tl = MathUtils.Tangent(g.m_Left.m_Right, 0f), tr = MathUtils.Tangent(g.m_Right.m_Left, 0f);
            V2 inward = new V2(tl.x + tr.x, tl.z + tr.z).Normalized;
            DynamicBuffer<NetCompositionPiece> pieces = em.GetBuffer<NetCompositionPiece>(nc, true);
            var list = new List<MedianPiece>();
            for (int i = 0; i < pieces.Length; i++)
            {
                NetCompositionPiece p = pieces[i];
                if ((p.m_SectionFlags & (NetSectionFlags.Underground | NetSectionFlags.Overhead)) != 0) continue;
                list.Add(new MedianPiece(p.m_Offset.x, p.m_Size.x, p.m_Size.z, (p.m_PieceFlags & NetPieceFlags.BlockTraffic) != 0, (p.m_PieceFlags & NetPieceFlags.PreserveShape) != 0));
            }
            // edge frame: the end line of the edge at this node, composition left -> right
            List<DividerInfo> edgeDividers = Dividers(em, comp.m_Edge);
            double edgeWidth = em.HasComponent<NetCompositionData>(comp.m_Edge) ? em.GetComponentData<NetCompositionData>(comp.m_Edge).m_Width : 0;
            if (edgeDividers.Count > 0 && edgeWidth > 0 && em.HasComponent<EdgeGeometry>(edge) && em.HasComponent<Curve>(edge))
            {
                EdgeGeometry eg = em.GetComponentData<EdgeGeometry>(edge);
                Bezier4x3 curve = em.GetComponentData<Curve>(edge).m_Bezier;
                float3 lp0 = eg.m_Start.m_Left.a, tan0 = MathUtils.Tangent(curve, 0f);
                bool compLeftIsGeomLeft = V2.Cross(new V2(tan0.x, tan0.z), new V2(lp0.x - curve.a.x, lp0.z - curve.a.z)) >= 0;
                float3 gl = isStart ? eg.m_Start.m_Left.a : eg.m_End.m_Left.d, gr = isStart ? eg.m_Start.m_Right.a : eg.m_End.m_Right.d;
                V2 cl = compLeftIsGeomLeft ? new V2(gl.x, gl.z) : new V2(gr.x, gr.z), cr = compLeftIsGeomLeft ? new V2(gr.x, gr.z) : new V2(gl.x, gl.z);
                var edgeMouth = new NodeMouth(cl, (cl + cr) * 0.5, (cl + cr) * 0.5, cr, edgeWidth, 0);
                if (MedianNose.PlaceOnEdge(list, edgeDividers))
                    return MedianNose.AddStrips(edgeMouth, inward, list, into, out through);
            }
            var mouth = new NodeMouth(
                new V2(g.m_Left.m_Left.a.x, g.m_Left.m_Left.a.z), new V2(g.m_Left.m_Right.a.x, g.m_Left.m_Right.a.z),
                new V2(g.m_Right.m_Left.a.x, g.m_Right.m_Left.a.z), new V2(g.m_Right.m_Right.a.x, g.m_Right.m_Right.a.z),
                ncd.m_Width, ncd.m_MiddleOffset);
            return MedianNose.AddStrips(mouth, inward, list, into, out through);
        }

        /// <summary>The edge's left kerb end at this node (EdgeGeometry m_Start.m_Left.a at the start node, m_End.m_Left.d at the end).</summary>
        internal static V2 EdgeLeftEnd(EntityManager em, Entity edge, bool isStart, out bool ok)
        {
            ok = em.HasComponent<EdgeGeometry>(edge);
            if (!ok) return default;
            EdgeGeometry eg = em.GetComponentData<EdgeGeometry>(edge);
            float3 p = isStart ? eg.m_Start.m_Left.a : eg.m_End.m_Left.d;
            return new V2(p.x, p.z);
        }

        /// <summary>
        /// The node's marked crossings: crosswalk sub-lanes (PedestrianLane.Crosswalk) without Unsafe (Unsafe = the node
        /// composition has no Crosswalk flag, no zebra drawn: LaneSystem.cs 8571-8580). Painted width = the lane prefab's
        /// NetLaneData.m_Width plus the larger NodeLane width offset (LaneSystem.cs 8566-8567).
        /// </summary>
        internal static List<CrosswalkStrip> MarkedCrossings(EntityManager em, Entity node, out int unmarked)
        {
            var r = new List<CrosswalkStrip>();
            unmarked = 0;
            if (node == Entity.Null || !em.Exists(node) || !em.HasBuffer<Game.Net.SubLane>(node)) return r;
            DynamicBuffer<Game.Net.SubLane> subs = em.GetBuffer<Game.Net.SubLane>(node, true);
            for (int i = 0; i < subs.Length; i++)
            {
                Entity l = subs[i].m_SubLane;
                if (!em.Exists(l) || em.HasComponent<Deleted>(l) || !em.HasComponent<Game.Net.PedestrianLane>(l) || !em.HasComponent<Curve>(l)) continue;
                PedestrianLaneFlags f = em.GetComponentData<Game.Net.PedestrianLane>(l).m_Flags;
                if ((f & PedestrianLaneFlags.Crosswalk) == 0) continue;
                if ((f & PedestrianLaneFlags.Unsafe) != 0) { unmarked++; continue; }
                double width = 0;
                if (em.HasComponent<PrefabRef>(l))
                {
                    Entity prefab = em.GetComponentData<PrefabRef>(l).m_Prefab;
                    if (em.HasComponent<NetLaneData>(prefab)) width = em.GetComponentData<NetLaneData>(prefab).m_Width;
                }
                if (em.HasComponent<NodeLane>(l))
                {
                    float2 wo = em.GetComponentData<NodeLane>(l).m_WidthOffset;
                    width += Math.Max(0, Math.Max(wo.x, wo.y));
                }
                Bezier4x3 bz = em.GetComponentData<Curve>(l).m_Bezier;
                r.Add(new CrosswalkStrip(new V2(bz.a.x, bz.a.z), new V2(bz.d.x, bz.d.z), width));
            }
            return r;
        }

        /// <summary>
        /// 0.4.2: the edge's painted stop / give-way lines, added to 'into'; returns how many. They are the edge's
        /// secondary "crossing" lanes (Game.Net.SecondaryLane; SecondaryLaneSystem.cs 453-586: a lane with
        /// SecondaryNetLaneFlags.Crossing laid across the end of each car lane, RequireStop 0x2000 / RequireYield 0x20000
        /// decide which; optional ones are not created at all, line 837). Kept: drawn (CullingInfo present: hidden lanes
        /// get no CullingInfo / MeshBatch, m_HideLaneTypes, line 1915), not parking-bay markings
        /// (SecondaryLaneDataFlags.FitToParkingSpaces 0x10), and running ACROSS the road (|cos| &lt; 0.5 to the edge
        /// curve there; side markings run along it). Painted width (thickness along the road) = the larger of the lane
        /// prefab's NetLaneData.m_Width and its mesh size NetLaneGeometryData.m_Size.x (mesh bounds across the lane,
        /// NetInitializeSystem.cs 1817-1839): the larger is the conservative value.
        /// JR-T-007b-r F10: nearStart true / false keeps only the lines on this node's half of the edge (curve
        /// parameter below / above 0.5 at the line's middle); null keeps all (entrance boxes: the whole stretch).
        /// </summary>
        internal static int StopLines(EntityManager em, Entity edge, List<CrosswalkStrip> into, bool? nearStart = null)
        {
            if (!em.HasBuffer<Game.Net.SubLane>(edge) || !em.HasComponent<Curve>(edge)) return 0;
            Bezier4x3 ec = em.GetComponentData<Curve>(edge).m_Bezier;
            DynamicBuffer<Game.Net.SubLane> subs = em.GetBuffer<Game.Net.SubLane>(edge, true);
            int added = 0;
            for (int i = 0; i < subs.Length; i++)
            {
                Entity l = subs[i].m_SubLane;
                if (!em.Exists(l) || em.HasComponent<Deleted>(l) || !em.HasComponent<Game.Net.SecondaryLane>(l) || !em.HasComponent<Curve>(l)) continue;
                if (!em.HasComponent<CullingInfo>(l) || !em.HasComponent<PrefabRef>(l)) continue;
                Entity prefab = em.GetComponentData<PrefabRef>(l).m_Prefab;
                if (em.HasComponent<SecondaryLaneData>(prefab) && (em.GetComponentData<SecondaryLaneData>(prefab).m_Flags & SecondaryLaneDataFlags.FitToParkingSpaces) != 0) continue;
                Bezier4x3 bz = em.GetComponentData<Curve>(l).m_Bezier;
                var a = new V2(bz.a.x, bz.a.z);
                var d = new V2(bz.d.x, bz.d.z);
                V2 dir = (d - a).Normalized;
                if (dir.Length < 0.5) continue;
                MathUtils.Distance(ec.xz, ((bz.a + bz.d) * 0.5f).xz, out float t);
                if (nearStart.HasValue && (nearStart.Value ? t > 0.5f : t < 0.5f)) continue;
                float3 tan = MathUtils.Tangent(ec, t);
                V2 road = new V2(tan.x, tan.z).Normalized;
                if (Math.Abs(V2.Dot(dir, road)) >= 0.5) continue;
                double width = 0;
                if (em.HasComponent<NetLaneData>(prefab)) width = em.GetComponentData<NetLaneData>(prefab).m_Width;
                if (em.HasComponent<NetLaneGeometryData>(prefab)) width = Math.Max(width, em.GetComponentData<NetLaneGeometryData>(prefab).m_Size.x);
                into.Add(new CrosswalkStrip(a, d, width, true));
                added++;
            }
            return added;
        }

        internal static void AddOnce(List<string> notes, string s) { if (notes != null && !notes.Contains(s)) notes.Add(s); }
    }
}
