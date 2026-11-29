using System;
using System.Runtime.CompilerServices;
using Game;
using Game.Rendering;
using Game.Simulation;

namespace JunctionRules.Zipper
{
    /// <summary>The "Zipper merge" settings as the zipper systems read them (clamped; safe before the settings exist).</summary>
    internal static class ZipperOptions
    {
        public static bool On => Mod.Settings != null && Mod.Settings.ZipperOn;
        public static float PlanFrom => ZipperLimits.PlanFrom(Mod.Settings?.ZipperPlanFromMetres ?? ZipperLimits.PlanFromDefault);
        public static float MinGap => ZipperLimits.MinGap(Mod.Settings?.ZipperMinGapMetres ?? ZipperLimits.MinGapDefault);
        /// <summary>JR-T-073 addendum C: ease to the game's own following distance instead of <see cref="MinGap"/> (default on).</summary>
        public static bool UseGameGap => Mod.Settings == null || Mod.Settings.ZipperUseGameGap;
        public static float EasingRate => ZipperLimits.EasingRate(Mod.Settings?.ZipperEasingRate ?? ZipperLimits.EasingRateDefault);
        public static float TimeoutSeconds => ZipperLimits.Timeout(Mod.Settings?.ZipperTurnTimeoutSeconds ?? ZipperLimits.TimeoutDefault);
        public static bool LogTurns => Mod.Settings != null && Mod.Settings.ZipperLogTurns;
        /// <summary>True while Junction Rules' driving copy drives the cars (the zipper acts only through it).</summary>
        public static bool CopyDrives => JunctionRules.Systems.CarDrivingSwitchSystem.Running == JunctionRules.Core.CarDrivingMode.JunctionRulesCopy;
    }

    /// <summary>
    /// JR-T-067 (1.10.0): registers the zipper module (Mod.OnLoad calls this inside its own try/catch, only when the
    /// version gate allows the copy: the zipper acts through the copy's navigation, S2-61/S2-62). The planner runs
    /// ahead of the game's car navigation (the copy runs after CarNavigationSystem.Actions); the tool, its UI binding,
    /// overlay and tooltip are idle until the tool is opened.
    /// </summary>
    internal static class ZipperRegistration
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Register(UpdateSystem updateSystem)
        {
            updateSystem.UpdateBefore<ZipperPlannerSystem, CarNavigationSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<ZipperToolSystem>(SystemUpdatePhase.ToolUpdate);
            updateSystem.UpdateAt<ZipperUISystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateBefore<ZipperOverlaySystem, OverlayRenderSystem>(SystemUpdatePhase.Rendering);
            updateSystem.UpdateAt<ZipperTooltipSystem>(SystemUpdatePhase.UITooltip);
            updateSystem.UpdateAt<ZipperArrowSystem>(SystemUpdatePhase.PreCulling);
            updateSystem.UpdateAt<ZipperMarkingSystem>(SystemUpdatePhase.PreCulling);   // JR-T-080: no lane line in the taper
        }
    }

    /// <summary>Settings-side entry point (never throws into the options UI).</summary>
    internal static class ZipperToolControl
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Toggle()
        {
            try { ZipperUISystem.ToggleFromSettings(); }
            catch (Exception e) { try { Mod.log.Error(e, "zipper tool: toggle failed"); } catch { } }
        }

        /// <summary>Options status line: what the zipper does now.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static string Status()
        {
            try
            {
                if (!Mod.Gate.CopyAllowed) return "Off: the version check did not allow Junction Rules' driving copy (the zipper acts through it).";
                if (!ZipperOptions.On) return $"Off (switch above). Zippers saved in this city: {ZipperPlannerSystem.SavedGroups}.";
                return $"On: {ZipperPlannerSystem.ActiveGroups} of {ZipperPlannerSystem.SavedGroups} zipper(s) active, {ZipperPlannerSystem.Flips} turn change(s), {ZipperPlannerSystem.CappedCars} car(s) eased this step, locks dropped {ZipperPlannerSystem.LocksDropped}, reversed {ZipperPlannerSystem.LocksReversed}; gap: {(ZipperOptions.UseGameGap ? "the game's following distance" : ZipperOptions.MinGap.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " m")}. Acts only while Junction Rules drives the cars.";
            }
            catch (Exception e) { return "Status unavailable: " + e.GetType().Name; }
        }
    }
}
