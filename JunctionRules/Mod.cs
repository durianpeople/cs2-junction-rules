using System;
using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.SceneFlow;
using Game.Simulation;
using JunctionRules.Core;
using JunctionRules.Boxes;
using JunctionRules.Paint;
using JunctionRules.Settings;
using JunctionRules.Systems;

namespace JunctionRules
{
    /// <summary>
    /// Junction Rules, stage 1: run an unchanged, Burst-compiled copy of the game's car navigation
    /// (JunctionRules/Vanilla/) in the game's own slot, switchable against the game's own system.
    /// </summary>
    public class Mod : IMod
    {
        public static readonly ILog log = LogManager.GetLogger($"{nameof(JunctionRules)}.{nameof(Mod)}").SetShowsErrorsInUI(false);

        public static JunctionRulesSettings Settings { get; private set; }

        /// <summary>Version gate result, decided once at load. Fails safe (game's own) until decided.</summary>
        public static GateResult Gate { get; private set; } = VersionGate.Failed("not evaluated yet");

        /// <summary>True only when the copy pair and the probes were registered (gate allowed it and registration worked).</summary>
        public static bool CopyRegistered { get; private set; }

        public void OnLoad(UpdateSystem updateSystem)
        {
            log.Info($"{nameof(OnLoad)} version {typeof(Mod).Assembly.GetName().Version}, copy made from game {MadeFrom.GameVersion}");

            // 0.4.13 (JR-T-019): the API answers on this (Unity main) thread only
            Api.JunctionRulesApi.MarkMainThread();
            Settings = new JunctionRulesSettings(this);
            // 0.4.0 (JR-T-007-r): a key binding problem must not take the driving rules down with it (the tool then has no shortcut).
            try { Settings.RegisterKeyBindings(); }
            catch (Exception e) { log.Warn("yellow box tool shortcut not registered: " + e.GetType().Name + ": " + e.Message); }
            Settings.RegisterInOptionsUI();
            GameManager.instance.localizationManager.AddSource("en-US", new LocaleEN(Settings));
            AssetDatabase.global.LoadSettings(nameof(JunctionRules), Settings, new JunctionRulesSettings(this));
            try
            {
                string migrated = Settings.MigrateAfterLoad();
                if (migrated != null) log.Info(migrated);
                string diagnostics = Settings.MigrateDiagnostics();
                if (diagnostics != null) log.Info(diagnostics);
                string zipper = Settings.MigrateZipper();
                if (zipper != null) log.Info(zipper);
                string sight = Settings.MigrateSight();   // JR-T-088 step 5: saved 100 m -> 200 m once
                if (sight != null) log.Info(sight);
            }
            catch (Exception e)
            {
                log.Warn("settings migration failed (settings kept as loaded): " + e.GetType().Name + ": " + e.Message);
            }

            Gate = EvaluateGate(Settings.SkipCodeHashCheck);
            if (Gate.CopyAllowed) log.Info("version check: " + Gate.Verdict + ": " + Gate.Message);
            else log.Warn("version check: " + Gate.Verdict + ": " + Gate.Message);
            log.Info($"settings: car driving {Settings.CarDriving}, junction gap rule {Settings.GapRule}, waiting spot {Settings.WaitingSpot}, turning across oncoming gives way {(Settings.TurnAcrossGivesWay ? "on" : "off")}, cars never push through people on crossings {(Settings.NoPushThroughPeople ? "on" : "off")}, people pass a car that blocks a crossing after {(PeoplePass.On(Settings.PeoplePassEffectiveSeconds()) ? Settings.PeoplePassEffectiveSeconds().ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s" : "off")}, cars never stop on a zebra {(Settings.ZebraNonBlocking ? "on (room margin " + Settings.ZebraRoomMargin.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " m)" : "off")}, cars obey yellow boxes {(Settings.BoxObey ? "on (look past the car in front " + (Settings.BoxLookPast ? "on" : "off") + ")" : "off")}, {LookTuning.Describe(Settings.LookTuningValue())}, timing log {(Settings.DebugTiming ? "on" : "off")}, yellow box gap to road markings {Settings.YellowBoxMarkingMargin.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} m, yellow box gap to the kerb {Settings.YellowBoxKerbClearance.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} m, yellow box paint test {(Settings.YellowBoxPaintTest ? "on" : "off")} (paint onto {Settings.PaintLayers}), skip code hash check {(Settings.SkipCodeHashCheck ? "on" : "off")}, no parking in yellow boxes {(Settings.NoParkingInBoxes ? "on" : "off")}, hide road markings under yellow boxes {(Settings.HideMarkingsUnderBoxes ? "on" : "off")}, exit trace {(Settings.ExitTrace ? "on" : "off")}, zipper merge {(Settings.ZipperOn ? "on (look-up distance per zipper, " + Settings.ZipperPlanFromMetres.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m for zippers saved before 1.12.0 and new ones, minimum gap " + Settings.ZipperMinGapMetres.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " m, strongest braking for merging " + Settings.ZipperEasingRate.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " m/s2, turn timeout " + Settings.ZipperTurnTimeoutSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " s, log turns " + (Settings.ZipperLogTurns ? "on" : "off") + ")" : "off")}");

            // The copy pair and the probes are registered only when the gate allows the copy. Their types are named only
            // inside CopyPair (NoInlining), so on another game version, where loading them could throw TypeLoadException,
            // nothing here touches them and the game's own system keeps running.
            CopyRegistered = false;
            if (Gate.CopyAllowed)
            {
                try
                {
                    CopyPair.Register(updateSystem);
                    CopyRegistered = true;
                }
                catch (Exception e)
                {
                    log.Error(e, "registering the Junction Rules copy failed; car driving stays with the game's own system");
                    Gate = VersionGate.Failed("registering the copy: " + e.GetType().Name + ": " + e.Message);
                    // UpdateAfter/UpdateBefore create systems at registration, Enabled. Register already switches off what
                    // it made (finally); this repeats it in case Register failed before its own try (e.g. at JIT time).
                    DisableCopyLeftovers(updateSystem.World, "after the failed registration");
                }
            }
            else
            {
                log.Info("Junction Rules copy and timing probes not registered (version check did not allow the copy)");
            }
            // 0.3.6 (JR-T-008): people and cyclists pass a vehicle standing on their crossing. Own system after the
            // game's HumanNavigationSystem; no game code copied. Registered only when the version gate allowed the copy
            // (it relies on the 1.6.4f1 meaning of the blocker and the crossing clamp); a failure leaves the rest running.
            if (Gate.CopyAllowed)
            {
                try
                {
                    updateSystem.UpdateAfter<PeoplePassSystem, HumanNavigationSystem>(SystemUpdatePhase.GameSimulation);
                }
                catch (Exception e)
                {
                    log.Error(e, "registering the people-pass system failed; people wait for standing cars as in the game");
                }
            }
            // JR-T-014d (G11) BEGIN: people give way at unmarked crossings (person side, own system after the game's
            // HumanNavigationSystem, no game code copied); its always-on diagnostics drain runs in the same system.
            log.Info("settings (G11): people give way at unmarked crossings " + (Settings.PeopleGiveWayUnmarked ? "on" : "off"));
            if (Gate.CopyAllowed)
            {
                try
                {
                    updateSystem.UpdateAfter<UnmarkedCrossingSystem, HumanNavigationSystem>(SystemUpdatePhase.GameSimulation);
                }
                catch (Exception e)
                {
                    log.Error(e, "registering the unmarked-crossing system failed; people cross unmarked crossings as in 0.4.7");
                }
            }
            // JR-T-014d (G11) END
            // JR-T-047 (B2) BEGIN: people keep building accesses clear (person side, own system after the game's
            // HumanNavigationSystem, no game code copied); its always-on counters run with the setting off too.
            // Order (review F6): the game's UpdateSystem runs the systems registered after one reference system in
            // registration order (AddSystemUpdate sorts the reference list by add index), so this runs after PeoplePassSystem
            // and UnmarkedCrossingSystem; keep it registered last. B2 hands a person held by a standing vehicle to the people
            // pass (AccessClear.Defer), so it never re-holds a person the people pass released.
            log.Info("settings (B2): people keep building accesses clear " + (Settings.PeopleKeepAccessesClear ? "on" : "off"));
            if (Gate.CopyAllowed)
            {
                try
                {
                    updateSystem.UpdateAfter<AccessClearSystem, HumanNavigationSystem>(SystemUpdatePhase.GameSimulation);
                }
                catch (Exception e)
                {
                    log.Error(e, "registering the access-clear system failed; people at building accesses behave as in 1.5.0");
                }
                // JR-T-059 (1.6.9, performance only): the net-change watcher lets B2 keep its static corridor caches across updates;
                // not registered = the caches are read fresh every update (1.6.8)
                try
                {
                    updateSystem.UpdateAt<AccessLaneWatchSystem>(SystemUpdatePhase.ModificationEnd);
                }
                catch (Exception e)
                {
                    log.Error(e, "registering the access lane watcher failed; the access-clear caches are rebuilt every update");
                }
            }
            // JR-T-047 (B2) END
            // JR-T-052b BEGIN (owner 19 Nov 2026): pets and animals on pedestrian lanes are treated like people. The same three
            // person systems run once more for animals (Systems/AnimalWalkerSystems.cs, shared walker read Systems/Walkers.cs),
            // after the game's AnimalNavigationSystem: an animal's target is set there (only on UpdateFrame 5 / 9 / 13), so a hold
            // or pass written after HumanNavigationSystem would be overwritten. Same order as for people (registration order):
            // people pass, G11, B2 (B2 defers to the pass).
            if (Gate.CopyAllowed)
            {
                try
                {
                    updateSystem.UpdateAfter<AnimalPeoplePassSystem, AnimalNavigationSystem>(SystemUpdatePhase.GameSimulation);
                    updateSystem.UpdateAfter<AnimalUnmarkedCrossingSystem, AnimalNavigationSystem>(SystemUpdatePhase.GameSimulation);
                    updateSystem.UpdateAfter<AnimalAccessClearSystem, AnimalNavigationSystem>(SystemUpdatePhase.GameSimulation);
                }
                catch (Exception e)
                {
                    log.Error(e, "registering the animal walker systems failed; animals on pedestrian lanes behave as in 1.6.1");
                }
            }
            // JR-T-052b END
            // The switch runs ahead of the game's car navigation in every step, with or without the copy. Registered
            // last, after CopyRegistered is final: UpdateBefore creates the switch (runs its OnCreate) right here. The
            // switch does not depend on that order (it gets the copy lazily in its first update, see
            // CarDrivingSwitchSystem), but registering it last keeps the two in step. The copy and the probes are
            // already off at this point (CopyPair.Register's finally); the switch's first update, ahead of both
            // navigation slots, writes all four Enabled flags of the step.
            foreach (SystemUpdatePhase phase in new[] { SystemUpdatePhase.GameSimulation, SystemUpdatePhase.LoadSimulation })
            {
                updateSystem.UpdateBefore<CarDrivingSwitchSystem, CarNavigationSystem>(phase);
            }

            // JR-T-007b-r F6: the box shape parameters (paint list + Options) are in place before any tool hover.
            try { JunctionRules.Boxes.BoxStore.LoadParams("mod load"); }
            catch (Exception e) { log.Warn("yellow boxes: shape parameters not loaded: " + e.GetType().Name + ": " + e.Message); }

            // Stage 3 probe (0.3.0-probe): yellow box paint test, draw-only, default off. Registered last and on its own:
            // if it fails, the copy, stage 2 and the timing probes above are already in place and unaffected.
            try
            {
                PaintRegistration.Register(updateSystem);
            }
            catch (Exception e)
            {
                log.Error(e, "registering the yellow box paint test failed; painting is unavailable, the rest of Junction Rules is not affected");
                PaintRegistration.DisableLeftover(updateSystem.World);
            }

            // 0.4.0-probe (JR-T-007): yellow box selection tool + its toggle (toolbar button, shortcut, Options button).
            // Idle until the owner opens it. On its own try/catch: a failure leaves everything above in place.
            try
            {
                Boxes.BoxRegistration.Register(updateSystem);
            }
            catch (Exception e)
            {
                log.Error(e, "registering the yellow box tool failed; the tool is unavailable, the rest of Junction Rules is not affected");
            }

            // 1.10.0 (JR-T-067): zipper merge module (planner + tool + overlay). It acts through the copy's navigation
            // (S2-61/S2-62), so it is registered only when the gate allowed the copy. Own try/catch: a failure leaves
            // everything above in place.
            if (Gate.CopyAllowed)
            {
                try
                {
                    Zipper.ZipperRegistration.Register(updateSystem);
                }
                catch (Exception e)
                {
                    log.Error(e, "registering the zipper merge failed; zippers do nothing, the rest of Junction Rules is not affected");
                }
            }
        }

        /// <summary>
        /// Switches off any copy or probe system that exists in the world, so nothing of the copy runs next to the game's
        /// own system while the switch leaves it alone. Never throws. Used when registration or creation failed.
        /// </summary>
        internal static void DisableCopyLeftovers(Unity.Entities.World world, string when)
        {
            try
            {
                int n = CopyPair.DisableAnyExisting(world);
                log.Warn($"switched off {n} existing Junction Rules copy/probe system(s) {when}");
            }
            catch (Exception e)
            {
                log.Error(e, $"switching off the Junction Rules copy/probe systems {when} failed");
            }
        }

        /// <summary>
        /// Version first (a mismatch always keeps the game's own system and never hashes), then the code hash in its own
        /// try/catch inside VersionGate.Check, so a hashing exception after a version match counts as a hash mismatch.
        /// </summary>
        private static GateResult EvaluateGate(bool skipHashCheck)
        {
            GateResult result = VersionGate.Check(MadeFrom.GameVersion, ReadGameVersion, MadeFrom.VanillaCodeHash, HashVanillaCode, skipHashCheck);
            if (result.Verdict == GateVerdict.CodeMismatch || result.Verdict == GateVerdict.PassHashSkipped)
            {
                try
                {
                    foreach (var kv in IlHasher.HashEach(typeof(CarNavigationSystem), typeof(CarLaneSpeedIterator)))
                    {
                        log.Info($"vanilla code hash {kv.Key}: {kv.Value}");
                    }
                    log.Info($"vanilla code hash (all): {HashVanillaCode()}; game full version {Game.Version.current.fullVersion}");
                }
                catch (Exception e)
                {
                    log.Warn("vanilla code hash diagnostics failed: " + e.GetType().Name + ": " + e.Message);
                }
            }
            return result;
        }

        private static string ReadGameVersion() => Game.Version.current.version;

        private static string HashVanillaCode() => IlHasher.Hash(typeof(CarNavigationSystem), typeof(CarLaneSpeedIterator));

        public void OnDispose()
        {
            log.Info(nameof(OnDispose));
            // JR-T-013e (G2 F4): painting off and the road markings hidden under boxes shown again
            try { PaintControl.Shutdown(); } catch (Exception e) { log.Error(e, "switching the yellow box paint off on dispose failed"); }
            if (Settings != null)
            {
                Settings.UnregisterInOptionsUI();
                Settings = null;
            }
        }
    }
}
