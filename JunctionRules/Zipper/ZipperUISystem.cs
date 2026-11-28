using System;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Input;
using Game.Tools;
using Game.UI;
using UnityEngine.Scripting;

namespace JunctionRules.Zipper
{
    /// <summary>
    /// Switches the zipper tool on and off: the toolbar button (UI module JunctionRules.mjs: trigger "JunctionRules"/
    /// "toggleZipperTool", reads "JunctionRules"/"zipperToolActive"), the rebindable shortcut (default Ctrl+M) and the Options button.
    /// The shortcut is enabled only in a city or the editor (Junction Rules' YellowBoxUISystem pattern).
    /// </summary>
    public partial class ZipperUISystem : UISystemBase
    {
        public const string kGroup = "JunctionRules";

        private static ZipperUISystem s_Instance;
        private ToolSystem m_ToolSystem;
        private DefaultToolSystem m_DefaultTool;
        private ZipperToolSystem m_Tool;
        private ProxyAction m_ToggleAction;
        private bool m_InCity;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            s_Instance = this;
            m_ToolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            m_DefaultTool = World.GetOrCreateSystemManaged<DefaultToolSystem>();
            m_Tool = World.GetOrCreateSystemManaged<ZipperToolSystem>();
            try { m_ToggleAction = Mod.Settings?.GetAction(Settings.JunctionRulesSettings.kToggleZipperToolAction); }
            catch (Exception e) { Mod.log.Warn("zipper tool shortcut unavailable: " + e.GetType().Name + ": " + e.Message); }
            if (m_ToggleAction != null) m_ToggleAction.shouldBeEnabled = false;
            AddBinding(new TriggerBinding(kGroup, "toggleZipperTool", Toggle));
            AddUpdateBinding(new GetterValueBinding<bool>(kGroup, "zipperToolActive", () => m_ToolSystem != null && m_ToolSystem.activeTool == m_Tool));
        }

        [Preserve]
        protected override void OnDestroy()
        {
            if (s_Instance == this) s_Instance = null;
            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_InCity = mode.IsGameOrEditor();
            if (m_ToggleAction != null) m_ToggleAction.shouldBeEnabled = m_InCity;
        }

        [Preserve]
        protected override void OnUpdate()
        {
            base.OnUpdate();
            if (m_ToggleAction != null && m_ToggleAction.WasPerformedThisFrame()) Toggle();
        }

        /// <summary>Options button. Never throws.</summary>
        internal static void ToggleFromSettings()
        {
            try { s_Instance?.Toggle(); }
            catch (Exception e) { Mod.log.Error(e, "zipper tool: toggling failed"); }
        }

        private void Toggle()
        {
            if (!m_InCity) { Mod.log.Info("zipper tool: open a city first"); return; }
            m_ToolSystem.activeTool = m_ToolSystem.activeTool == m_Tool ? (ToolBaseSystem)m_DefaultTool : m_Tool;
        }
    }
}
