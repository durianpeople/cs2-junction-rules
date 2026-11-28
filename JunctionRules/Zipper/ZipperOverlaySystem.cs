using System;
using System.Collections.Generic;
using Game;
using Game.Common;
using Game.Rendering;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine.Scripting;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// Draws every zipper connection in the city while the zipper tool is active (magenta = zipper, dim red dashed =
    /// broken), and nothing in any other tool (never over Traffic's Lane Connector). The junction the tool is working on
    /// is drawn by the tool itself. Draw-only; idle (one tool check per frame) otherwise.
    /// </summary>
    public partial class ZipperOverlaySystem : GameSystemBase
    {
        private OverlayRenderSystem m_Overlay;
        private ToolSystem m_ToolSystem;
        private ZipperToolSystem m_Tool;
        private EntityQuery m_Query;
        private readonly List<ZipperConnection> m_Conns = new List<ZipperConnection>(4);
        private readonly List<LaneEnd> m_Ends = new List<LaneEnd>(16);

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_Overlay = World.GetOrCreateSystemManaged<OverlayRenderSystem>();
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_Tool = World.GetOrCreateSystemManaged<ZipperToolSystem>();
            m_Query = GetEntityQuery(ComponentType.ReadOnly<ZipperLink>(), ComponentType.ReadOnly<Game.Net.Node>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
        }

        [Preserve]
        protected override void OnUpdate()
        {
            try
            {
                // Only inside the zipper tool. Traffic's Lane Connector is left exactly as it is (owner 28 Nov 2026).
                if (m_ToolSystem.activeTool != m_Tool || m_Query.IsEmptyIgnoreFilter) return;
                EntityManager em = EntityManager;
                Entity skip = m_Tool.ActiveNode;
                using (NativeArray<Entity> nodes = m_Query.ToEntityArray(Allocator.Temp))
                {
                    OverlayRenderSystem.Buffer buffer = default;
                    bool got = false;
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        if (nodes[i] == skip) continue;
                        ZipperConnections.Build(em, nodes[i], m_Conns);
                        if (m_Conns.Count == 0) continue;
                        if (!got)
                        {
                            buffer = m_Overlay.GetBuffer(out JobHandle deps);
                            deps.Complete();
                            got = true;
                        }
                        m_Ends.Clear();
                        bool endsReady = false;
                        foreach (ZipperConnection c in m_Conns)
                        {
                            ZipperDraw.Connection(em, buffer, c, m_Ends, endsReady);
                            endsReady = m_Ends.Count > 0;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Mod.log.Error(e, "zipper overlay failed this frame");
            }
        }
    }
}
