using System;
using Game.Tools;
using Game.UI.Localization;
using Game.UI.Tooltip;
using UnityEngine.Scripting;

namespace JunctionRules.Zipper
{
    /// <summary>The zipper tool's step hint next to the mouse (game tooltip, UITooltip phase). Idle outside the tool.</summary>
    public partial class ZipperTooltipSystem : TooltipSystemBase
    {
        private ToolSystem m_ToolSystem;
        private ZipperToolSystem m_Tool;
        private StringTooltip m_Tooltip;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_Tool = World.GetOrCreateSystemManaged<ZipperToolSystem>();
            m_Tooltip = new StringTooltip { path = "zipperMergeHint" };
        }

        [Preserve]
        protected override void OnUpdate()
        {
            try
            {
                if (m_ToolSystem.activeTool != m_Tool) return;
                string hint = ZipperToolSystem.Hint;
                if (string.IsNullOrEmpty(hint)) return;
                m_Tooltip.value = LocalizedString.Value(hint);
                m_Tooltip.color = ZipperToolSystem.HintColor;
                AddMouseTooltip(m_Tooltip);
            }
            catch (Exception e)
            {
                Mod.log.Error(e, "zipper tool hint failed this frame");
            }
        }
    }
}
