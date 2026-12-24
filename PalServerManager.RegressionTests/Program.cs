using static RegressionCases;

var tests = new (string Name, Func<Task> Run)[]
{
    ("generated JSON preserves historical snapshot bytes, registry and REST bodies", JsonCompatibilityAsync),
    ("per-world retention, daily limits and batch validation", RetentionAsync),
    ("matching snapshot reuse and safe cleanup", SnapshotStorageAsync),
    ("restore rejects mismatched slot and path", WrongRestoreTargetAsync),
    ("shared server operation coordination", SharedServerOperationsAsync),
    ("monitor resets process and REST samples", MonitorSamplesAsync),
    ("manager-owned sleep protection, retry and reattach", KeepAwakeLifetimeAsync),
    ("Windows shutdown acceptance and cancellation (simulated)", WindowsShutdownAsync),
    ("idle shutdown freshness, priority and retry", ShutdownTimingAsync),
    ("create-world rollback authority", CreateWorldRollbackRestoresBothAuthoritiesAsync),
    ("roster snapshot and shutdown persistence", PlayerRosterSnapshotAndShutdownPersistenceAsync),
    ("flush latest manager settings before exit", FlushManagerSettingsAsync),
    ("world-setting ranges", () => { WorldSettingRangesAreEnforced(); return Task.CompletedTask; }),
    ("active rename collision", ActiveRenameCollisionIsRejectedAsync),
    ("journal completion authority", JournalCompletionRemovesAuthorityLastAsync),
    ("first-attach cleanup", FirstAttachCleansPreservedEmptyStateAsync),
    ("recovery refuses unrelated server processes", RecoveryOwnershipAsync),
    ("1.1 REST contracts, timeout and cancellation", RestContractsAsync),
    ("REST repair preserves unrelated settings and rejects stale or ambiguous input", RepairConfigurationAsync),
    ("launcher checks configuration before starting or touching saves", StartupConfigurationAsync),
    ("restore preflight validates before any snapshot or replacement", RestorePreflightAsync),
    ("legacy snapshot profile restores current-schema settings", LegacySnapshotProfileAsync),
    ("launch cancellation and failure preserve WorldOption", LaunchOptionsAsync),
    ("atomic JSON create/replace/stale/concurrent", AtomicJsonAsync),
    ("duplicate registered world UID hard block", DuplicateUidAsync),
    ("identity audit detects parked/active/profile mismatch", IdentityMismatchAsync),
    ("WorldOption detection and reversible disable", WorldOptionAsync),
    ("per-world build acceptance is independent", BuildStateAsync),
    ("pre-update manifest, DPS, and optional settings restore", SnapshotManifestAsync),
    ("DPS excluded from roster count and preserved by rollback", DpsRollbackAsync),
    ("standalone app/state/server path separation", SeparatedPathsAsync),
    ("explicit state roots remain isolated and diagnosable", StateRootIsolationAsync),
    ("verified snapshot failures never replace live world", SnapshotFailureAsync),
    ("restore faults recover world or retain journal", RestoreFailureAsync),
    ("logical cross-volume restore uses only same-volume renames", LogicalCrossVolumeAsync),
    ("SteamCMD build status, install paths and interruption marker", SteamCmdProviderAsync),
    ("SteamCMD install confirms the requested build and recovers failed update", SteamCmdInstallLifecycleAsync),
    ("Steam desktop Saved copy and source preservation", SteamSavedMigrationAsync),
    ("Steam migration rebinds the same server ID and retains Manager backups", SteamSameIdMigrationAsync),
    ("server registry and broken-path relocation", RegistryFlowAsync),
    ("active relocation preserves ID and rejects unsafe target", ActiveRelocationAsync),
    ("portable data migration, root selection and verified cleanup", PortableStateMigrationAsync),
    ("existing PalServer worlds attach without modifying saves", ExistingWorldAttachAsync),
    ("incomplete active world and invalid Manager state fail closed", AttachSafetyAsync),
    ("new world waits for its first disk save and rejects wrong UID", NewWorldSaveWaitAsync),
    ("zero-player world can create protection and restore", ZeroPlayerRestoreAsync),
    ("inactive world deletion snapshots and cleans metadata", DeleteWorldSuccessAsync),
    ("world deletion refuses unsafe state and preserves originals", DeleteWorldRefusalsAsync),
    ("world deletion failures restore data and metadata", DeleteWorldFailureAsync),
    ("fresh PC attaches manually copied worlds without touching saves", FreshPcAttachAsync),
    ("world discovery reports managed, unmanaged, duplicate and incomplete states", WorldDiscoveryAsync),
    ("rescan is read-only and profiles reconcile without repair", ReadOnlyRescanAsync),
    ("canonical copy import uses monotonic IDs and selected settings", ExistingWorldImportAsync),
    ("canonical parked world is adopted in place after read-only discovery", CanonicalWorldAdoptionAsync),
    ("canonical adoption restores WorldOption after post-rename failure", CanonicalAdoptionWorldOptionRecoveryAsync),
    ("import refuses unsafe state and rolls back metadata failures", WorldImportRefusalsAsync),
    ("first-run setup attaches atomically from the registry perspective", FirstRunSetupAsync),
    ("registration restores the registry when state directory creation fails", RegistrationBoundaryRollbackAsync)
};
var selectedTests = args.Length == 0 ? tests : tests.Where(test => args.Any(filter =>
    test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray();
if (selectedTests.Length == 0)
{
    Console.Error.WriteLine("No regression tests matched the supplied filters.");
    Environment.ExitCode = 1;
    return;
}
var failures = new List<string>();
foreach (var test in selectedTests)
{
    Console.WriteLine($"RUN {test.Name}");
    try { await test.Run(); Console.WriteLine($"PASS {test.Name}"); }
    catch (Exception error) { failures.Add($"FAIL {test.Name}: {error}"); Console.WriteLine(failures[^1]); }
}
if (failures.Count > 0)
{
    Console.Error.WriteLine($"{failures.Count} of {selectedTests.Length} reliability regression groups failed.");
    Environment.ExitCode = 1;
    return;
}
Console.WriteLine($"All {selectedTests.Length} reliability regression groups passed.");
