using Game.Tools;
using Game.UI.Localization;
using Game.UI.Tooltip;
using UnityEngine.Scripting;

namespace JunctionRules.Boxes
{
    /// <summary>
    /// 1.10.0 (JR-T-066b; owner clarification 28 Nov 2026): while the yellow box tool (Ctrl+Y) is active and the hovered
    /// junction or exit cannot get a box, the mouse tooltip says why in plain words (YellowBoxToolSystem.TooltipText =
    /// Core/BoxReasonText.For). Pattern of Traffic's LaneConnectorToolTooltipSystem / Anarchy's tooltip system:
    /// TooltipSystemBase.AddMouseTooltip with a StringTooltip, registered in SystemUpdatePhase.UITooltip.
    /// </summary>
    public partial class YellowBoxTooltipSystem : TooltipSystemBase
    {
        private ToolSystem m_ToolSystem;
        private YellowBoxToolSystem m_Tool;
        private StringTooltip m_Tooltip;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_Tool = World.GetOrCreateSystemManaged<YellowBoxToolSystem>();
            m_Tooltip = new StringTooltip { path = "junctionRulesNoBox", color = TooltipColor.Warning };
        }

        [Preserve]
        protected override void OnUpdate()
        {
            if (m_ToolSystem.activeTool != m_Tool) return;
            string text = m_Tool.TooltipText;
            if (string.IsNullOrEmpty(text)) return;
            m_Tooltip.value = LocalizedString.Value(text);
            AddMouseTooltip(m_Tooltip);
        }
    }
}
