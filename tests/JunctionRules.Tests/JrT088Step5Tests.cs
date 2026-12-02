// JR-T-088 step 5 (owner ruling 1, 1 Dec 2026): the driver's sight radius defaults to 200 m (was 100 m); a saved 100
// becomes 200 once (Core SightSettingsMigration, settings MigrateSight); 0 in the tuning still means the default.
using System.IO;
using JunctionRules.Core;

namespace JunctionRules.Tests
{
    internal static partial class Program
    {
        /// <summary>JR-T-088 step 5: the offline sims (box set, look-past scenes, Fernbrook replay) and the 100 m scenario tests
        /// keep the 100 m sight they were measured at, so their guarded baselines stay comparable across versions; the shipped
        /// default is <see cref="RoomScan.LookPastSightMetres"/> (200 m).</summary>
        internal const float SimSightMetres = 100f;

        private static void JrT088Step5Tests()
        {
            // ---- default 200 m
            Check(RoomScan.LookPastSightMetres == 200f && RoomScan.SightPast(0f) == 200f && RoomScan.SightPast(30f) == 170f,
                "JR-T-088 s5: sight radius default 200 m (SightPast from the front bumper)");
            Check(LookTuning.SightMin <= 200f && 200f <= LookTuning.SightMax && 200f / LookTuning.SightStep == 40f && LookTuning.SightMax / LookTuning.SightStep <= 0xFF,
                "JR-T-088 s5: 200 m lies on the slider (25-250 step 5) and 250/5 = 50 fits the 8-bit sight field");

            // ---- LookTuning round trip: 0 = default 200; 100 / 250 are explicit
            Check(LookTuning.SightMetres(0) == 200f && LookTuning.Pack(200f, 2f, false) == 0,
                "JR-T-088 s5 tuning: 0 encodes the 200 m default and 200 packs to 0");
            int t100 = LookTuning.Pack(100f, 2f, false), t250 = LookTuning.Pack(250f, 2f, false);
            Check(t100 == 20 && LookTuning.SightMetres(t100) == 100f && t250 == 50 && LookTuning.SightMetres(t250) == 250f,
                $"JR-T-088 s5 tuning: 100 m -> 20 -> 100 m, 250 m -> 50 -> 250 m ({t100}, {t250})");
            Check(LookTuning.SightMetres(LookTuning.Pack(0f, 2f, false)) == LookTuning.SightMin,
                "JR-T-088 s5 tuning: 0 m clamps to the slider minimum (25 m), never read back as the default");
            Check(LookTuning.Describe(0).StartsWith("driver's sight 200 m,"), $"JR-T-088 s5 tuning: log line names 200 m ({LookTuning.Describe(0)})");

            // ---- migration: saved 100 -> 200 once; other values kept; not again after the schema is stored
            Check(SightSettingsMigration.Current == 1 && SightSettingsMigration.OldDefaultMetres == 100
                && SightSettingsMigration.Due(0) && !SightSettingsMigration.Due(1),
                "JR-T-088 s5 migration: schema 1, due only for a stored 0");
            Check(SightSettingsMigration.SightMetres(0, 100) == 200, "JR-T-088 s5 migration: an old save holding 100 (the old default) gets 200");
            bool kept = true;
            foreach (int v in new[] { 25, 50, 95, 105, 150, 200, 250 }) kept &= SightSettingsMigration.SightMetres(0, v) == v;
            Check(kept, "JR-T-088 s5 migration: any other saved value (25, 50, 95, 105, 150, 200, 250) is kept");
            Check(SightSettingsMigration.SightMetres(1, 100) == 100 && SightSettingsMigration.SightMetres(1, 150) == 150,
                "JR-T-088 s5 migration: after it ran (schema 1) a 100 the player sets again is kept");
            // simulate two loads: the first migrates and stores the schema; the player picks 100; the second load keeps it
            int version = 0, sight = 100;
            if (SightSettingsMigration.Due(version)) { sight = SightSettingsMigration.SightMetres(version, sight); version = SightSettingsMigration.Current; }
            bool first = sight == 200 && version == 1;
            sight = 100;
            if (SightSettingsMigration.Due(version)) { sight = SightSettingsMigration.SightMetres(version, sight); version = SightSettingsMigration.Current; }
            Check(first && sight == 100 && version == 1, "JR-T-088 s5 migration: 100 -> 200 on the first load only; a later 100 survives the next load");

            // ---- wiring (source text): hidden schema not reset in SetDefaults, migration run at load, default follows the const
            string root = RepoRoot();
            if (root == null) { Check(false, "repo root found"); return; }
            string src = Path.Combine(root, "JunctionRules");
            string set = File.ReadAllText(Path.Combine(src, "Settings", "JunctionRulesSettings.cs"));
            string mod = File.ReadAllText(Path.Combine(src, "Mod.cs"));
            int defs = set.IndexOf("public override void SetDefaults()", System.StringComparison.Ordinal);
            int defsEnd = set.IndexOf("public string MigrateAfterLoad()", System.StringComparison.Ordinal);
            Check(set.Contains("[SettingsUIHidden]\n        public int SightSettingsVersion { get; set; }") || set.Contains("[SettingsUIHidden]\r\n        public int SightSettingsVersion { get; set; }"),
                "JR-T-088 s5 settings: hidden SightSettingsVersion");
            Check(defs > 0 && defsEnd > defs && set.Substring(defs, defsEnd - defs).IndexOf("SightSettingsVersion", System.StringComparison.Ordinal) < 0
                && set.Contains("BoxLookAheadMetres = (int)RoomScan.LookPastSightMetres;"),
                "JR-T-088 s5 settings: SetDefaults sets the sight from the const and never resets the schema");
            Check(set.Contains("BoxLookAheadMetres = SightSettingsMigration.SightMetres(from, before);") && set.Contains("SightSettingsVersion = SightSettingsMigration.Current;")
                && mod.Contains("Settings.MigrateSight()") && mod.IndexOf("Settings.MigrateSight()", System.StringComparison.Ordinal) > mod.IndexOf("AssetDatabase.global.LoadSettings(", System.StringComparison.Ordinal),
                "JR-T-088 s5 settings: MigrateSight stores the schema and runs after the settings load");
            Check(set.Contains("Default 200 m. Shorter:") && !set.Contains("Default 100 m."), "JR-T-088 s5 settings: description says Default 200 m");
        }
    }
}
