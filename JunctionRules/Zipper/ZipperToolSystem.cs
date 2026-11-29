using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Rendering;
using Game.Tools;
using Game.UI.Tooltip;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Scripting;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// The zipper tool (own tool; feels like Traffic's Lane Connector but only for zipper links; toolID, no prefab, net
    /// raycast, the game's apply / cancel actions, OverlayRenderSystem). Steps:
    /// - Click a junction: it is selected; its car lane ends show as dots (blue = sources, cars come in; orange = targets,
    ///   cars leave) and its zipper links as magenta curves.
    /// - Click a source dot: it is picked; a magenta line follows the cursor from it and snaps to a hovered target.
    /// - Click a target dot: toggles the link source -> target (adds it, or removes it when it is saved). The source stays
    ///   picked so more targets can be toggled (as Traffic). Clicking another source picks that one instead; clicking the
    ///   picked source unpicks it.
    /// - A target with 2 or more links whose real lanes match is a zipper (cars take turns); a link alone waits for a second.
    /// - The broken marker at the junction centre (a link whose edge was replaced) removes the broken links when clicked.
    /// - Right click: unpick the source, then deselect the junction, then leave. Esc: leave.
    /// - JR-T-084: one saved zipper of the junction is selected (the first one when the junction is selected; clicking an
    ///   orange dot of a saved zipper while no source is picked selects it; adding or removing a link selects that
    ///   zipper). The panel (UI module, ZipperUISystem) shows its look-up distance and arrow interval; the tool draws its
    ///   zone (its lanes back to the look-up distance) and applies the panel's edits in its frame (ZipperEdit.SetValues).
    /// Writes only its own buffer on the node; never adds Updated; never creates or changes lanes. Never throws out of a frame.
    /// </summary>
    public partial class ZipperToolSystem : ToolBaseSystem
    {
        public const string kToolID = "JunctionRules.ZipperTool";

        public override string toolID => kToolID;

        private static readonly Color kSource = new Color(0.3f, 0.85f, 1f, 0.9f);
        private static readonly Color kTarget = new Color(1f, 0.55f, 0.15f, 0.9f);
        private static readonly Color kHoverOutline = new Color(1f, 1f, 1f, 1f);
        private static readonly Color kNodeOutline = new Color(1f, 1f, 1f, 0.6f);
        private static readonly Color kZone = new Color(1f, 0.1f, 0.85f, 0.28f);
        private const float kZoneWidth = 2.6f;
        private const int kZoneMaxLanes = 64;
        private const float kDot = 1.4f;
        private const float kPickEnd = 1.6f;
        private const float kNodeMargin = 5f;
        private const float kMessageSeconds = 3f;

        /// <summary>Hint for ZipperTooltipSystem (main thread).</summary>
        internal static string Hint;
        internal static TooltipColor HintColor;

        private OverlayRenderSystem m_Overlay;
        private readonly List<LaneEnd> m_Ends = new List<LaneEnd>(16);
        private readonly List<ZipperConnection> m_Conns = new List<ZipperConnection>(4);
        private readonly List<Entity> m_Lanes = new List<Entity>(32);
        private readonly List<LaneLink> m_Links = new List<LaneLink>(32);
        private readonly List<ulong> m_Keys = new List<ulong>(4);
        /// <summary>Selected junction (Entity.Null = none, hovering only) and the picked source lane end.</summary>
        private Entity m_Node, m_HoverNode, m_LastNode;
        private bool m_HasSource;
        private LaneEnd m_Source;
        private float3 m_Cursor;
        private bool m_HasCursor;
        private int m_HoverEnd = -1, m_HoverConn = -1, m_HoverSource = -1;
        private string m_Message;
        private TooltipColor m_MessageColor;
        private float m_MessageUntil;
        /// <summary>JR-T-084: the selected zipper (target lane end key) of the selected junction, and its values now.</summary>
        private bool m_HasSel;
        private ulong m_SelKey;
        private ZipperConnection m_Sel;
        private readonly List<MergeGroups.ScanLane> m_Scan = new List<MergeGroups.ScanLane>(16);
        private readonly List<Entity> m_Temp = new List<Entity>(16);
        private readonly List<Entity> m_ZoneLanes = new List<Entity>(4);
        /// <summary>Panel edits queued by ZipperUISystem (UI thread = main thread), applied in the next tool frame.</summary>
        private float? m_PendingLook, m_PendingInterval;
        private int m_PendingLookStep, m_PendingIntervalStep;
        private bool m_PendingLookFine, m_PendingIntervalFine;

        /// <summary>The selected junction the tool is drawing (the overlay skips it).</summary>
        internal Entity ActiveNode => m_Node;

        /// <summary>For the panel: is a zipper selected, its look-up distance and arrow interval (m) and a short label.</summary>
        internal bool HasSelection => m_Sel != null;
        internal float SelectedLookAhead => m_Sel?.LookAhead ?? 0f;
        internal float SelectedArrowInterval => m_Sel?.ArrowInterval ?? 0f;
        internal string SelectedLabel { get; private set; } = "";

        /// <summary>The panel typed a value (clamped and saved in the next frame).</summary>
        internal void RequestValues(float? lookAhead, float? arrowInterval)
        {
            if (lookAhead.HasValue) { m_PendingLook = lookAhead; m_PendingLookStep = 0; }
            if (arrowInterval.HasValue) { m_PendingInterval = arrowInterval; m_PendingIntervalStep = 0; }
        }

        /// <summary>The panel stepped a value (Up/Down key or wheel; fine = Shift), from a value typed just before if any.</summary>
        internal void RequestStep(bool lookAhead, int direction, bool fine)
        {
            direction = Math.Sign(direction);
            if (lookAhead) { m_PendingLookStep += direction; m_PendingLookFine = fine; }
            else { m_PendingIntervalStep += direction; m_PendingIntervalFine = fine; }
        }

        public override PrefabBase GetPrefab() => null;

        public override bool TrySetPrefab(PrefabBase prefab) => false;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
        }

        [Preserve]
        protected override void OnStartRunning()
        {
            base.OnStartRunning();
            ResetState();
            applyAction.shouldBeEnabled = true;
            cancelAction.shouldBeEnabled = true;
            Mod.log.Info("zipper tool: on");
        }

        [Preserve]
        protected override void OnStopRunning()
        {
            FieldFocused = false;
            ResetState();
            Hint = null;
            base.OnStopRunning();
            Mod.log.Info("zipper tool: off");
        }

        private void ResetState()
        {
            m_Node = m_HoverNode = m_LastNode = Entity.Null;
            m_Ends.Clear();
            m_Conns.Clear();
            m_HasSource = false;
            m_HoverEnd = m_HoverConn = m_HoverSource = -1;
            m_Message = null;
            m_HasSel = false;
            m_Sel = null;
            SelectedLabel = "";
            ClearPending();
        }

        private void ClearPending()
        {
            m_PendingLook = m_PendingInterval = null;
            m_PendingLookStep = m_PendingIntervalStep = 0;
        }

        public override void InitializeRaycast()
        {
            base.InitializeRaycast();
            m_ToolRaycastSystem.collisionMask = CollisionMask.OnGround | CollisionMask.Overground;
            m_ToolRaycastSystem.typeMask = TypeMask.Net | TypeMask.Terrain;
            m_ToolRaycastSystem.netLayerMask = Layer.Road;
        }

        [Preserve]
        protected override JobHandle OnUpdate(JobHandle inputDeps)
        {
            try
            {
                // JR-T-084 review: while a panel field has focus, Esc only leaves the field (the UI blurs it); never the tool
                if (FieldFocused || UnityEngine.Time.frameCount - s_FieldBlurFrame <= 2) { Frame(); return inputDeps; }
                if (EscPressed()) { Leave(); return inputDeps; }
                if (cancelAction.WasPressedThisFrame())
                {
                    // step back like Traffic: picked source -> junction -> leave
                    if (m_HasSource) m_HasSource = false;
                    else if (m_Node != Entity.Null) { m_Node = Entity.Null; m_HasSource = false; }
                    else { Leave(); return inputDeps; }
                    m_Message = null;
                }
                Frame();
            }
            catch (Exception e)
            {
                Mod.log.Error(e, "zipper tool: frame failed (state reset)");
                try { ResetState(); } catch { }
            }
            return inputDeps;
        }

        /// <summary>JR-T-084: true while one of the zipper panel's text fields has keyboard focus (set by ZipperUISystem, main thread).</summary>
        internal static bool FieldFocused
        {
            get => s_FieldFocused;
            set { if (s_FieldFocused && !value) s_FieldBlurFrame = UnityEngine.Time.frameCount; s_FieldFocused = value; }
        }
        private static bool s_FieldFocused;
        /// <summary>Frame the field lost focus: Esc blurs the field first, and that same key press must not then leave the tool.</summary>
        private static int s_FieldBlurFrame = -100;

        private void Leave()
        {
            m_ToolSystem.activeTool = m_DefaultToolSystem;
        }

        private static bool EscPressed()
        {
            var kb = UnityEngine.InputSystem.Keyboard.current;
            return kb != null && kb.escapeKey.wasPressedThisFrame;
        }

        private void Frame()
        {
            EntityManager em = EntityManager;
            bool hasHit = GetRaycastResult(out Entity hitEntity, out Game.Common.RaycastHit hit);
            m_HasCursor = hasHit;
            m_Cursor = hit.m_HitPosition;
            if (m_Node != Entity.Null && !em.Exists(m_Node)) { m_Node = Entity.Null; m_HasSource = false; }
            m_HoverNode = hasHit ? ResolveNode(hitEntity, m_Cursor) : Entity.Null;
            m_HoverEnd = m_HoverConn = m_HoverSource = -1;
            m_Ends.Clear();
            m_Conns.Clear();
            if (m_Node == Entity.Null)
            {
                m_LastNode = Entity.Null;
                m_HasSource = false;
                m_HasSel = false;
                m_Sel = null;
                SelectedLabel = "";
                ClearPending();
                if (applyAction.WasPressedThisFrame() && m_HoverNode != Entity.Null) m_Node = m_HoverNode;
                else
                {
                    DrawHoverNode(em);
                    UpdateHint();
                    return;
                }
            }
            bool fresh = m_Node != m_LastNode;
            if (fresh)
            {
                m_LastNode = m_Node;
                m_HasSource = false;
                m_HasSel = false;
                ClearPending();
                Mod.log.Info($"zipper tool: junction {m_Node.Index} selected");
            }
            Resolve(em, hasHit);
            if (ApplyPending(em)) Resolve(em, hasHit);
            // the click that selected the junction does nothing else; a click that changed links or the junction re-resolves
            if (!fresh && applyAction.WasPressedThisFrame())
            {
                Click(em);
                if (m_Node != m_LastNode) { m_LastNode = m_Node; m_HasSource = false; m_HasSel = false; ClearPending(); }
                Resolve(em, hasHit);
            }
            Draw(em);
            UpdateHint();
        }

        private void Resolve(EntityManager em, bool hasHit)
        {
            m_HoverEnd = m_HoverConn = m_HoverSource = -1;
            ZipperConnections.FindLaneEnds(em, m_Node, m_Ends);
            ZipperConnections.Build(em, m_Node, m_Conns);
            if (m_HasSource) RefreshSource();
            RefreshSelection();
            if (hasHit) Pick(em, m_Cursor);
        }

        /// <summary>The selected zipper must still be saved on the junction; without one, the first saved zipper is selected.</summary>
        private void RefreshSelection()
        {
            m_Sel = null;
            if (m_HasSel)
                for (int c = 0; c < m_Conns.Count; c++)
                    if (m_Conns[c].TargetKey == m_SelKey && m_Conns[c].Sources.Count > 0) { m_Sel = m_Conns[c]; break; }
            if (m_Sel == null)
            {
                m_HasSel = false;
                for (int c = 0; c < m_Conns.Count; c++)
                    if (m_Conns[c].Sources.Count > 0) { m_Sel = m_Conns[c]; m_HasSel = true; m_SelKey = m_Sel.TargetKey; break; }
            }
            SelectedLabel = m_Sel == null ? "" : LabelFor(m_Sel);
        }

        private string LabelFor(ZipperConnection c)
        {
            int index = 0, count = 0;
            for (int i = 0; i < m_Conns.Count; i++)
            {
                if (m_Conns[i].Sources.Count == 0) continue;
                count++;
                if (m_Conns[i] == c) index = count;
            }
            string state = c.Active ? $"{c.Matched} lanes take turns" : "waits for a second lane";
            return count > 1 ? $"Zipper {index} of {count} at this junction: {state}" : $"Zipper at this junction: {state}";
        }

        private void Select(ulong targetKey)
        {
            m_HasSel = true;
            m_SelKey = targetKey;
            ClearPending();
        }

        /// <summary>The panel's queued edit for the selected zipper (ZipperEdit.SetValues, as the API). True when saved.</summary>
        private bool ApplyPending(EntityManager em)
        {
            if (m_PendingLook == null && m_PendingInterval == null && m_PendingLookStep == 0 && m_PendingIntervalStep == 0) return false;
            if (m_Sel == null) { ClearPending(); return false; }
            float? look = m_PendingLook, interval = m_PendingInterval;
            if (m_PendingLookStep != 0)
            {
                float v = m_PendingLook ?? m_Sel.LookAhead;
                for (int i = Math.Abs(m_PendingLookStep); i > 0; i--) v = ZipperLimits.StepLookAhead(v, Math.Sign(m_PendingLookStep), m_PendingLookFine);
                look = v;
            }
            if (m_PendingIntervalStep != 0)
            {
                float v = m_PendingInterval ?? m_Sel.ArrowInterval;
                for (int i = Math.Abs(m_PendingIntervalStep); i > 0; i--) v = ZipperLimits.StepArrowInterval(v, Math.Sign(m_PendingIntervalStep), m_PendingIntervalFine);
                interval = v;
            }
            ClearPending();
            ZipperEdit.SetValues(em, m_Node, m_Sel.Target, look, interval, "zipper tool", out bool changed);
            return changed;
        }

        /// <summary>The picked source must still be a lane end of the junction (it can vanish when the road is rebuilt).</summary>
        private void RefreshSource()
        {
            for (int i = 0; i < m_Ends.Count; i++)
                if (m_Ends[i].IsSource && m_Ends[i].Key == m_Source.Key) { m_Source = m_Ends[i]; return; }
            m_HasSource = false;
        }

        private void DrawHoverNode(EntityManager em)
        {
            if (m_HoverNode == Entity.Null || !em.HasComponent<NodeGeometry>(m_HoverNode)) return;
            Bounds3 b = em.GetComponentData<NodeGeometry>(m_HoverNode).m_Bounds;
            float3 c = MathUtils.Center(b);
            float d = math.max(4f, math.cmax(MathUtils.Size(b.xz)) + 2f);
            OverlayRenderSystem.Buffer buffer = m_Overlay.GetBuffer(out JobHandle deps);
            deps.Complete();
            buffer.DrawCircle(kNodeOutline, new Color(0f, 0f, 0f, 0f), 0.3f, 0, new float2(0f, 1f), c, d);
        }

        /// <summary>The node under the cursor: a node hit, or the end node of an edge when the hit is near that node's area.</summary>
        private Entity ResolveNode(Entity hitEntity, float3 hitPos)
        {
            EntityManager em = EntityManager;
            if (hitEntity == Entity.Null || !em.Exists(hitEntity)) return Entity.Null;
            if (em.HasComponent<Game.Net.Node>(hitEntity)) return hitEntity;
            if (!em.HasComponent<Edge>(hitEntity)) return Entity.Null;
            Edge edge = em.GetComponentData<Edge>(hitEntity);
            Entity best = Entity.Null;
            float bestD = float.MaxValue;
            foreach (Entity n in new[] { edge.m_Start, edge.m_End })
            {
                if (!em.HasComponent<NodeGeometry>(n) || !em.HasBuffer<ConnectedEdge>(n)) continue;
                Bounds3 b = em.GetComponentData<NodeGeometry>(n).m_Bounds;
                Bounds2 xz = MathUtils.Expand(b.xz, kNodeMargin);
                if (!MathUtils.Intersect(xz, hitPos.xz)) continue;
                float d = math.distance(MathUtils.Center(b.xz), hitPos.xz);
                if (d < bestD) { bestD = d; best = n; }
            }
            return best;
        }

        private void Pick(EntityManager em, float3 hitPos)
        {
            float bestD = kPickEnd;
            for (int i = 0; i < m_Ends.Count; i++)
            {
                float d = math.distance(m_Ends[i].Position.xz, hitPos.xz);
                if (d < bestD) { bestD = d; m_HoverEnd = i; }
            }
            if (m_HoverEnd >= 0)
            {
                // with a source picked, hovering a target over an existing link highlights that link (a click removes it)
                if (m_HasSource && !m_Ends[m_HoverEnd].IsSource)
                {
                    ulong tk = m_Ends[m_HoverEnd].Key;
                    for (int c = 0; c < m_Conns.Count; c++)
                    {
                        if (m_Conns[c].TargetKey != tk) continue;
                        for (int s = 0; s < m_Conns[c].Sources.Count; s++)
                            if (m_Conns[c].Sources[s].Key == m_Source.Key) { m_HoverConn = c; m_HoverSource = s; }
                    }
                }
                return;
            }
            if (!em.HasComponent<Game.Net.Node>(m_Node)) return;
            // the broken-zipper marker at the junction centre (a link whose edge was replaced or removed)
            float3 centre = em.GetComponentData<Game.Net.Node>(m_Node).m_Position;
            if (math.distance(centre.xz, hitPos.xz) > ZipperDraw.kMarkerSize * 0.6f) return;
            for (int c = 0; c < m_Conns.Count; c++)
                if (ZipperDraw.HasMissing(em, m_Conns[c], m_Ends)) { m_HoverConn = c; m_HoverSource = ZipperDraw.kMarker; return; }
        }

        private void Click(EntityManager em)
        {
            if (m_HoverEnd >= 0)
            {
                LaneEnd end = m_Ends[m_HoverEnd];
                if (end.IsSource)
                {
                    if (m_HasSource && m_Source.Key == end.Key) m_HasSource = false;
                    else { m_Source = end; m_HasSource = true; }
                    m_Message = null;
                }
                else if (!m_HasSource)
                {
                    ZipperConnection into = ConnectionInto(end.Key);
                    if (into != null && into.Sources.Count > 0)
                    {
                        Select(end.Key);
                        Say("Zipper selected: set its look-up distance and arrow interval in the panel.", TooltipColor.Success);
                    }
                    else Say("First click a lane end where cars come in (blue dot).", TooltipColor.Warning);
                }
                else ToggleLink(em, end);
                return;
            }
            if (m_HoverConn >= 0 && m_HoverSource == ZipperDraw.kMarker) { RemoveBroken(em, m_Conns[m_HoverConn]); return; }
            // nothing under the cursor: another junction is selected only while no source is picked (as Traffic)
            if (!m_HasSource && m_HoverNode != Entity.Null && m_HoverNode != m_Node) m_Node = m_HoverNode;
        }

        private ZipperConnection ConnectionInto(ulong targetKey)
        {
            for (int c = 0; c < m_Conns.Count; c++) if (m_Conns[c].TargetKey == targetKey) return m_Conns[c];
            return null;
        }

        /// <summary>Is there a real node lane from the picked source into the target? (the mod never creates lanes)</summary>
        private int RealLaneTo(EntityManager em, ulong targetKey)
        {
            ZipperConnections.RealLanes(em, m_Node, m_Lanes, m_Links);
            return ConnectionLogic.FindLane(m_Links, m_Source.Key, targetKey);
        }

        private LinkToggle ToggleFor(ZipperConnection c)
        {
            m_Keys.Clear();
            if (c != null) foreach (ZipperSource s in c.Sources) m_Keys.Add(s.Key);
            return ConnectionLogic.Toggle(m_Keys, m_Source.Key);
        }

        private void ToggleLink(EntityManager em, LaneEnd target)
        {
            ZipperConnection c = ConnectionInto(target.Key);
            LinkToggle t = ToggleFor(c);
            // JR-T-081: the same edit + report as the API (ZipperEdit); the source stays picked for the next target (as Traffic)
            ZipperEdit.Apply(em, m_Node, target.Id, m_Source.Id, t, "zipper tool");
            Select(target.Key);   // JR-T-084: the panel follows the zipper just edited
            ZipperConnection now = ZipperEdit.ConnectionInto(em, m_Node, target.Key);
            string text = ZipperEdit.Message(t, now, m_Source.Key, out bool warn);
            Say(text, warn ? TooltipColor.Warning : TooltipColor.Success);
        }

        /// <summary>The broken marker: removes only the links whose lanes are gone (a record without sources goes whole).</summary>
        private void RemoveBroken(EntityManager em, ZipperConnection c)
        {
            if (c.Sources.Count == 0)
            {
                ZipperStore.RemoveTarget(em, c.Node, c.Target);
                Mod.log.Info($"zipper tool: {c} removed (broken marker)");
                Say("Broken zipper removed.", TooltipColor.Success);
                return;
            }
            int removed = 0;
            for (int i = 0; i < c.Sources.Count; i++)
                if (!ZipperConnections.CurveFor(em, c.Sources[i], m_Ends, c.TargetKey, out _) && ZipperStore.RemoveLink(em, c.Node, c.Target, c.Sources[i].Id)) removed++;
            Mod.log.Info($"zipper tool: {c}: {removed} broken link(s) removed, {c.Sources.Count - removed} left");
            Say("Broken zipper lanes removed.", TooltipColor.Success);
        }

        private void Draw(EntityManager em)
        {
            OverlayRenderSystem.Buffer buffer = m_Overlay.GetBuffer(out JobHandle deps);
            deps.Complete();
            if (m_Sel != null) DrawZone(em, buffer, m_Sel);
            for (int c = 0; c < m_Conns.Count; c++)
                ZipperDraw.Connection(em, buffer, m_Conns[c], m_Ends, true, c == m_HoverConn ? m_HoverSource : -1);

            // the line from the picked source: to the hovered target (snapped), else to the cursor
            if (m_HasSource)
            {
                bool overTarget = m_HoverEnd >= 0 && !m_Ends[m_HoverEnd].IsSource;
                if (overTarget)
                {
                    if (m_HoverConn < 0)   // a new link (an existing one is highlighted for removal by ZipperDraw)
                    {
                        LaneEnd t = m_Ends[m_HoverEnd];
                        int li = RealLaneTo(em, t.Key);
                        if (li >= 0) buffer.DrawCurve(ZipperDraw.kZipper, em.GetComponentData<Curve>(m_Lanes[li]).m_Bezier, ZipperDraw.kWidth * 1.1f, new float2(1f, 1f));
                        else buffer.DrawDashedCurve(ZipperDraw.kBroken, ZipperConnections.Fit(m_Source, t), ZipperDraw.kWidth, ZipperDraw.kDash, ZipperDraw.kGap);
                    }
                }
                else if (m_HasCursor && math.distancesq(m_Cursor.xz, m_Source.Position.xz) > 1f && em.HasComponent<Game.Net.Node>(m_Node))
                {
                    float3 to = m_Cursor;
                    to.y = m_Source.Position.y;
                    float3 centre = em.GetComponentData<Game.Net.Node>(m_Node).m_Position;
                    centre.y = to.y;
                    if (math.distancesq(centre.xz, to.xz) < 0.01f) centre = to + m_Source.Direction;
                    Bezier4x3 line = NetUtils.FitCurve(new Line3.Segment(m_Source.Position, m_Source.Position + m_Source.Direction * 2f), new Line3.Segment(to, centre));
                    buffer.DrawCurve(ZipperDraw.kLone, line, ZipperDraw.kWidth, new float2(1f, 1f));
                }
            }

            for (int i = 0; i < m_Ends.Count; i++)
            {
                LaneEnd e = m_Ends[i];
                bool picked = m_HasSource && e.IsSource && e.Key == m_Source.Key;
                bool hover = i == m_HoverEnd;
                bool selected = m_Sel != null && !e.IsSource && e.Key == m_Sel.TargetKey;
                Color fill = picked ? ZipperDraw.kZipper : (e.IsSource ? kSource : kTarget);
                // the dots that can be clicked next are bright: sources first, then targets
                if (!picked && e.IsSource == m_HasSource) fill.a = 0.45f;
                Color outline = hover || picked ? kHoverOutline : selected ? ZipperDraw.kZipper : fill;
                float size = hover ? kDot * 1.25f : kDot;
                buffer.DrawCircle(outline, fill, hover || picked || selected ? 0.25f : 0f, 0, new float2(0f, 1f), e.Position, size);
            }
        }

        /// <summary>
        /// JR-T-084: the selected zipper's zone, the stretch its look-up distance covers: each linked lane from its merge
        /// point back through the lanes feeding it (MergeGroups.WalkBack, as the planner and the arrows), cut at the
        /// look-up distance. A wide faint band under the links, so a changed value shows at once.
        /// </summary>
        private void DrawZone(EntityManager em, OverlayRenderSystem.Buffer buffer, ZipperConnection c)
        {
            float look = c.LookAhead;
            m_ZoneLanes.Clear();
            foreach (ZipperSource s in c.Sources) if (s.RealLane != Entity.Null && em.Exists(s.RealLane)) m_ZoneLanes.Add(s.RealLane);
            foreach (Entity lane in m_ZoneLanes)
            {
                if (!em.HasComponent<Curve>(lane)) continue;
                Curve curve = em.GetComponentData<Curve>(lane);
                float mergeStart = MergeGroups.MergeStart(em, lane, m_ZoneLanes, out _);
                float sed = mergeStart * curve.m_Length;
                if (mergeStart > 0.01f) buffer.DrawCurve(kZone, MathUtils.Cut(curve.m_Bezier, new float2(0f, mergeStart)), kZoneWidth, new float2(1f, 1f));
                MergeGroups.WalkBack(em, m_Node, lane, sed, look, kZoneMaxLanes, m_Scan, m_Temp);
                foreach (MergeGroups.ScanLane sl in m_Scan)
                {
                    if (!em.HasComponent<Curve>(sl.Lane) || sl.Length <= 0.01f) continue;
                    float left = look - sl.EndDistance;
                    if (left <= 0f) continue;
                    Bezier4x3 bez = em.GetComponentData<Curve>(sl.Lane).m_Bezier;
                    // the part within the look-up distance: the lane's last 'left' metres (length fraction, close enough to draw)
                    if (left < sl.Length) bez = MathUtils.Cut(bez, new float2(1f - left / sl.Length, 1f));
                    buffer.DrawCurve(kZone, bez, kZoneWidth, new float2(1f, 1f));
                }
            }
        }

        private void UpdateHint()
        {
            if (m_Message != null && UnityEngine.Time.unscaledTime < m_MessageUntil) { SetHint(m_Message, m_MessageColor); return; }
            m_Message = null;
            if (m_Node == Entity.Null)
            {
                SetHint(m_HoverNode != Entity.Null ? "Click: edit the zipper lanes of this junction." : "Zipper tool: click a junction. Right click or Esc: leave.", TooltipColor.Info);
                return;
            }
            if (m_HoverConn >= 0 && m_HoverSource == ZipperDraw.kMarker)
            {
                SetHint("Broken zipper: a road it used was replaced or removed. Click: remove its broken lanes.", TooltipColor.Warning);
                return;
            }
            if (m_HoverEnd >= 0)
            {
                LaneEnd e = m_Ends[m_HoverEnd];
                if (e.IsSource)
                {
                    if (m_HasSource && e.Key == m_Source.Key) SetHint("Click: unpick this lane.", TooltipColor.Info);
                    else SetHint(m_HasSource ? "Click: start from this lane instead." : "Click: start from this lane (cars come in here).", TooltipColor.Info);
                }
                else if (!m_HasSource)
                {
                    ZipperConnection into = ConnectionInto(e.Key);
                    if (into != null && into.Sources.Count > 0)
                        SetHint(m_Sel == into ? "This zipper is selected: set its look-up distance and arrow interval in the panel."
                                              : "Click: select this zipper (its look-up distance and arrow interval show in the panel).", TooltipColor.Info);
                    else SetHint("Cars leave here. First click a lane end where cars come in (blue dot).", TooltipColor.Info);
                }
                else HintForTarget(e);
                return;
            }
            if (m_HasSource)
                SetHint("Click where they go (orange dot): adds a zipper lane (click again to remove). Right click: back.", TooltipColor.Info);
            else
                SetHint("Click a lane end where cars come in (blue dot). Right click: pick another junction.", TooltipColor.Info);
        }

        private void HintForTarget(LaneEnd target)
        {
            EntityManager em = EntityManager;
            ZipperConnection c = ConnectionInto(target.Key);
            LinkToggle t = ToggleFor(c);
            if (t == LinkToggle.Remove)
            {
                SetHint("Click: remove this zipper lane.", TooltipColor.Warning);
                return;
            }
            bool real = RealLaneTo(em, target.Key) >= 0;
            if (!real)
            {
                SetHint("Click: add a zipper lane here. The junction has no lane from there to here, so it would show broken.", TooltipColor.Warning);
                return;
            }
            bool present = c?.TargetPresent ?? true;
            bool active = ConnectionLogic.ActiveAfter(present, c?.Matched ?? 0, true, t);
            SetHint(active ? $"Click: add a zipper lane. Then {(c?.Matched ?? 0) + 1} lanes take turns into this lane."
                           : "Click: add a zipper lane. It starts working when a second lane comes into this lane.", TooltipColor.Success);
        }

        private void Say(string text, TooltipColor color)
        {
            m_Message = text;
            m_MessageColor = color;
            m_MessageUntil = UnityEngine.Time.unscaledTime + kMessageSeconds;
            SetHint(text, color);
        }

        private static void SetHint(string text, TooltipColor color)
        {
            Hint = text;
            HintColor = color;
        }
    }
}
