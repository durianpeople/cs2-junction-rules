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

        /// <summary>The selected junction the tool is drawing (the overlay skips it).</summary>
        internal Entity ActiveNode => m_Node;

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
                Mod.log.Info($"zipper tool: junction {m_Node.Index} selected");
            }
            Resolve(em, hasHit);
            // the click that selected the junction does nothing else; a click that changed links or the junction re-resolves
            if (!fresh && applyAction.WasPressedThisFrame())
            {
                Click(em);
                if (m_Node != m_LastNode) { m_LastNode = m_Node; m_HasSource = false; }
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
            if (hasHit) Pick(em, m_Cursor);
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
                else if (!m_HasSource) Say("First click a lane end where cars come in (blue dot).", TooltipColor.Warning);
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
            if (t == LinkToggle.Remove)
            {
                ZipperStore.RemoveLink(em, m_Node, target.Id, m_Source.Id);
                Mod.log.Info($"zipper tool: node {m_Node.Index} link {m_Source.Id} -> {target.Id} removed");
            }
            else
            {
                ZipperStore.AddLinks(em, m_Node, target.Id, new[] { m_Source.Id });
                Mod.log.Info($"zipper tool: node {m_Node.Index} link {m_Source.Id} -> {target.Id} added");
            }
            // report the result from the saved state (the source stays picked for the next target, as Traffic)
            var conns = new List<ZipperConnection>();
            ZipperConnections.Build(em, m_Node, conns);
            ZipperConnection now = null;
            foreach (ZipperConnection x in conns) if (x.TargetKey == target.Key) now = x;
            if (t == LinkToggle.Remove)
            {
                if (now == null) Say("Zipper lane removed. No zipper here now.", TooltipColor.Success);
                else if (now.Active) Say($"Zipper lane removed. {now.Matched} lanes still take turns here.", TooltipColor.Success);
                else Say("Zipper lane removed. This lane is no longer a zipper (needs 2 lanes coming in).", TooltipColor.Success);
                return;
            }
            bool real = false;
            if (now != null) foreach (ZipperSource s in now.Sources) if (s.Key == m_Source.Key) real = s.RealLane != Entity.Null;
            if (!real) Say("Saved, but the junction has no lane from there to here, so it shows broken (red dashed). Connect the lanes first.", TooltipColor.Warning);
            else if (now.Active) Say($"Zipper on: {now.Matched} lanes take turns into this lane.", TooltipColor.Success);
            else Say("Zipper lane saved. Add a second lane into this lane to start the zipper.", TooltipColor.Success);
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
                Color fill = picked ? ZipperDraw.kZipper : (e.IsSource ? kSource : kTarget);
                // the dots that can be clicked next are bright: sources first, then targets
                if (!picked && e.IsSource == m_HasSource) fill.a = 0.45f;
                Color outline = hover || picked ? kHoverOutline : fill;
                float size = hover ? kDot * 1.25f : kDot;
                buffer.DrawCircle(outline, fill, hover || picked ? 0.25f : 0f, 0, new float2(0f, 1f), e.Position, size);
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
                else if (!m_HasSource) SetHint("Cars leave here. First click a lane end where cars come in (blue dot).", TooltipColor.Info);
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
