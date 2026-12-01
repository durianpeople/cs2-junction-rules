namespace JunctionRules.Core
{
    /// <summary>
    /// JR-T-088 step 5 (owner ruling 1, 1 Dec 2026): one-time migration of "Driver's sight distance" (key
    /// BoxLookAheadMetres) when its default went from 100 m to 200 m (<see cref="RoomScan.LookPastSightMetres"/>).
    /// A saved 100 was the old default, so it becomes 200 once; any other saved value is kept. A player who sets 100
    /// again after the migration keeps it (the schema version is saved with the settings and never reset).
    ///
    /// Schema (the hidden SightSettingsVersion setting):
    ///   0 = never migrated: a fresh install or settings saved by 1.13.0 or older (default 100 m);
    ///   1 = JR-T-088 step 5: default 200 m; a saved 100 moved to 200.
    /// A fresh install loads the new default 200 (SetDefaults runs before the load), so the migration only stores 1.
    /// </summary>
    public static class SightSettingsMigration
    {
        /// <summary>Sight settings schema version this build writes.</summary>
        public const int Current = 1;

        /// <summary>The default before JR-T-088 step 5 (m).</summary>
        public const int OldDefaultMetres = 100;

        /// <summary>True when the stored schema is older than <see cref="Current"/> (the caller then stores Current and saves).</summary>
        public static bool Due(int storedVersion) => storedVersion < Current;

        /// <summary>The sight distance (m) after migrating from <paramref name="storedVersion"/>: an older save holding
        /// the old default 100 gets the new default (<see cref="RoomScan.LookPastSightMetres"/>, 200); anything else keeps
        /// the loaded value <paramref name="loaded"/> (the setting's slider clamps it to its range).</summary>
        public static int SightMetres(int storedVersion, int loaded)
            => Due(storedVersion) && loaded == OldDefaultMetres ? (int)RoomScan.LookPastSightMetres : loaded;
    }
}
