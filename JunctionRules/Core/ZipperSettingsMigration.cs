namespace JunctionRules.Core
{
    /// <summary>
    /// 1.10.1 (JR-T-068): one-time settings migration for the "Zipper merge" group. 1.10.0 saved "Gap between merging
    /// cars" (key <c>ZipperGapSeconds</c>, a time gap at the merge point); 1.10.1 replaces it with "Minimum gap" (m) and
    /// "Easing rate" (m/s²) and no longer has the key. The game ignores a saved key the settings class does not have, so
    /// the old value is never read; the migration saves the settings once so the file is rewritten without it.
    ///
    /// Schema (the hidden ZipperSettingsVersion setting):
    ///   0 = never migrated: a fresh install or settings saved by 1.10.0 or older (may hold <c>ZipperGapSeconds</c>);
    ///   1 = 1.10.1-1.11.0: written without the removed keys;
    ///   2 = 1.11.1 (JR-T-073 addendum C): "Use the game's following distance" (ZipperUseGameGap) is set on for every
    ///       older save, so the new default applies to existing settings too.
    /// The new settings load at their defaults when the file has no value for them (SetDefaults runs before the load).
    /// </summary>
    public static class ZipperSettingsMigration
    {
        /// <summary>Zipper settings schema version this build writes.</summary>
        public const int Current = 2;

        /// <summary>Saved keys this build no longer has (dropped by the one save of the migration).</summary>
        public static readonly string[] RemovedKeys = { "ZipperGapSeconds" };

        /// <summary>True when the stored schema is older than <see cref="Current"/> (the caller then stores Current and saves).</summary>
        public static bool Due(int storedVersion) => storedVersion < Current;

        /// <summary>Schema version that introduced "Use the game's following distance".</summary>
        public const int UseGameGapSince = 2;

        /// <summary>"Use the game's following distance" after migrating from <paramref name="storedVersion"/>: on for any
        /// older schema, else the loaded value <paramref name="loaded"/>.</summary>
        public static bool UseGameGap(int storedVersion, bool loaded) => storedVersion < UseGameGapSince || loaded;
    }
}
