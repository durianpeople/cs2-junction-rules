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
    /// JR-T-084: the zipper panel (UI module: the game's DraggablePanel + TextInput) reads "zipperSelected",
    /// "zipperLookAhead", "zipperArrowInterval", "zipperSelectedLabel" and the limits "zipper{LookAhead,ArrowInterval}{Min,Max}"; it calls
    /// "setZipperLookAhead"/"setZipperArrowInterval" (typed value, int m) and "stepZipperLookAhead"/"stepZipperArrowInterval"
    /// (direction +1/-1, fine = Shift). The tool applies them to its selected zipper in its next frame (ZipperEdit.SetValues).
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
            AddUpdateBinding(new GetterValueBinding<bool>(kGroup, "zipperSelected", () => ToolOn && m_Tool.HasSelection));
            AddUpdateBinding(new GetterValueBinding<int>(kGroup, "zipperLookAhead", () => ToolOn ? (int)Math.Round(m_Tool.SelectedLookAhead) : 0));
            AddUpdateBinding(new GetterValueBinding<int>(kGroup, "zipperArrowInterval", () => ToolOn ? (int)Math.Round(m_Tool.SelectedArrowInterval) : 0));
            AddUpdateBinding(new GetterValueBinding<string>(kGroup, "zipperSelectedLabel", () => ToolOn ? m_Tool.SelectedLabel ?? "" : ""));
            // the limits (whole metres, ZipperLimits) for the fields' own clamping while typing
            AddBinding(new ValueBinding<int>(kGroup, "zipperLookAheadMin", (int)ZipperLimits.PlanFromMin));
            AddBinding(new ValueBinding<int>(kGroup, "zipperLookAheadMax", (int)ZipperLimits.PlanFromMax));
            AddBinding(new ValueBinding<int>(kGroup, "zipperArrowIntervalMin", (int)ZipperLimits.ArrowIntervalMin));
            AddBinding(new ValueBinding<int>(kGroup, "zipperArrowIntervalMax", (int)ZipperLimits.ArrowIntervalMax));
            AddBinding(new TriggerBinding<bool>(kGroup, "zipperFieldFocus", f => ZipperToolSystem.FieldFocused = f));   // review: Esc in a field must not leave the tool
            AddBinding(new TriggerBinding<int>(kGroup, "setZipperLookAhead", v => Request(() => m_Tool.RequestValues(v, null))));
            AddBinding(new TriggerBinding<int>(kGroup, "setZipperArrowInterval", v => Request(() => m_Tool.RequestValues(null, v))));
            AddBinding(new TriggerBinding<int, bool>(kGroup, "stepZipperLookAhead", (d, fine) => Request(() => m_Tool.RequestStep(true, d, fine))));
            AddBinding(new TriggerBinding<int, bool>(kGroup, "stepZipperArrowInterval", (d, fine) => Request(() => m_Tool.RequestStep(false, d, fine))));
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

        private bool ToolOn => m_ToolSystem != null && m_Tool != null && m_ToolSystem.activeTool == m_Tool;

        /// <summary>A panel edit, only while the tool is on. Never throws.</summary>
        private void Request(Action edit)
        {
            try { if (ToolOn) edit(); }
            catch (Exception e) { Mod.log.Error(e, "zipper panel: edit failed"); }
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
