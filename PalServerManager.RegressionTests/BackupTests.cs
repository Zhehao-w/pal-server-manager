using System.Security.Cryptography;
using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

internal static partial class RegressionCases
{
    internal static Task WrongRestoreTargetAsync() => InTempAsync(async root =>
    {
        var (env, registry, world, entry) = await CreateRestoreFixtureAsync(root);
        Directory.CreateDirectory(env.Context.ServerPaths.ConfigRoot);
        await File.WriteAllTextAsync(env.Context.ServerPaths.UserSettingsPath, $"DedicatedServerName={registry.Slots[0].WorldGuid}");
        using var http = new HttpClient(new SyntheticRest());
        var manager = env.Manager(http);
        var before = SnapshotFiles(world);
        await ThrowsAsync<InvalidOperationException>(() => manager.RestoreBackupAsync(1, entry, false));
        await ThrowsAsync<InvalidOperationException>(() => manager.RestoreBackupAsync(0, entry with { Path = root }, false));
        EqualFileSnapshots(before, SnapshotFiles(world));
        True(!File.Exists(env.Context.StatePaths.PendingOperationPath), "wrong target started a transaction");
    });

    internal static Task RetentionAsync() => InTempAsync(async root =>
    {
        var (env, registry, _, native) = await CreateRestoreFixtureAsync(root);
        var service = env.Backups;
        var defaults = new BackupRetention();
        Equal(defaults, await service.GetRetentionAsync());
        await ThrowsAsync<InvalidDataException>(() => service.SetRetentionAsync(defaults with { Days = 0 }));
        async Task<BackupEntry> Snapshot()
        {
            await Task.Delay(15);
            return await service.CreatePreUpdateSnapshotAsync(registry, 0, "test");
        }

        var first = await Snapshot();
        await Snapshot();
        await Snapshot();
        var latest = await Snapshot();
        True(!Directory.Exists(first.Path), "fourth update did not prune the first snapshot");
        var kept = await service.StorageAsync();
        Equal(3, kept.Count(x => x.Entry.Kind == BackupKind.PreUpdate));
        Equal(0, defaults.Plan(kept, DateTimeOffset.Now).Count);
        Equal(2, defaults.Plan(kept, DateTimeOffset.Now.AddDays(91)).Count);
        var one = defaults with { Updates = 1, Rollbacks = 1 };
        await service.SetRetentionAsync(one with { Enabled = false });
        await service.CheckRetentionOnStartupAsync();
        await Snapshot();
        Equal(4, (await service.StorageAsync()).Count(x => x.Entry.Kind == BackupKind.PreUpdate));
        await service.SetRetentionAsync(one);
        var pending = env.Context.StatePaths.PendingOperationPath;
        await File.WriteAllTextAsync(pending, "{}");
        var batch = one.Plan(await service.StorageAsync(), DateTimeOffset.Now);
        await ThrowsAsync<InvalidOperationException>(() => service.RemoveBatchAsync(batch));
        await service.CheckRetentionOnStartupAsync();
        True(batch.All(x => Directory.Exists(x.Entry.Path)), "pending cleanup removed files");
        File.Delete(pending);
        await service.CheckRetentionOnStartupAsync();
        True(!Directory.Exists(latest.Path), "daily sweep did not run");
        var rollback = await service.RestoreAsync(registry, native);
        var next = await service.RestoreAsync(registry, native);
        True(!Directory.Exists(rollback) && Directory.Exists(next), "rollback limit ignored");
        await service.SetRetentionAsync(defaults);
        await Snapshot();
        await Snapshot();
        await service.SetRetentionAsync(one);
        await service.CheckRetentionOnStartupAsync();
        var items = await service.StorageAsync();
        Equal(3, items.Count(x => x.Entry.Kind == BackupKind.PreUpdate));
        Equal(2, items.Count(x => x.CanRemove));
        var selected = one.Plan(items, DateTimeOffset.Now);
        Equal(2, selected.Count);
        await ThrowsAsync<InvalidOperationException>(() => service.RemoveBatchAsync(
            [.. selected, items.Single(x => x.Entry.Kind == BackupKind.Protection)]));
        True(selected.All(x => Directory.Exists(x.Entry.Path)), "invalid batch partly deleted");
        await service.RemoveBatchAsync(selected);
        Equal(3, (await service.StorageAsync()).Count);
        True(Directory.Exists(native.Path) && Directory.Exists(next), "cross-kind cleanup");
    });

    internal static Task SnapshotStorageAsync() => InTempAsync(async root =>
    {
        var (env, registry, world, _) = await CreateRestoreFixtureAsync(root);
        var snapshots = env.Backups;
        var first = await snapshots.CreatePreUpdateSnapshotAsync(registry, registry.ActiveSlotId, "old");
        Equal(first.Path, (await snapshots.FindMatchingSnapshotAsync(registry, registry.ActiveSlotId, default))!);
        await File.AppendAllTextAsync(Path.Combine(world, "Level.sav"), "changed");
        True(await snapshots.FindMatchingSnapshotAsync(registry, registry.ActiveSlotId, default) is null, "reused stale world");
        var total = await snapshots.StorageBytesAsync();
        Equal(Directory.EnumerateFiles(snapshots.BackupRoot, "*", SearchOption.AllDirectories)
            .Sum(file => new FileInfo(file).Length), total);
        var listing = await snapshots.StorageAsync();
        await ThrowsAsync<InvalidOperationException>(() => snapshots.RemoveOldAsync(listing.First(x => x.Entry.Kind == BackupKind.Native)));
        var old = listing.Single(x => x.Entry.Path == first.Path);
        await ThrowsAsync<InvalidOperationException>(() => snapshots.RemoveOldAsync(old));
        await Task.Delay(30);
        var latest = await snapshots.CreatePreUpdateSnapshotAsync(registry, registry.ActiveSlotId, "new");
        Directory.SetLastWriteTimeUtc(first.Path, DateTime.UtcNow.AddDays(1));
        var selected = (await snapshots.StorageAsync()).Single(x => x.Entry.Path == first.Path);
        True(selected.CanRemove, "touching an older directory changed snapshot order");
        var level = Path.Combine(latest.Path, "Level.sav");
        var original = await File.ReadAllBytesAsync(level);
        await File.AppendAllTextAsync(level, "corrupt");
        await ThrowsAsync<InvalidOperationException>(() => snapshots.RemoveOldAsync(selected));
        True(Directory.Exists(first.Path), "removed good snapshot with corrupt successor");
        await File.WriteAllBytesAsync(level, original);
        await snapshots.RemoveOldAsync(selected);
        True(!Directory.Exists(first.Path) && Directory.Exists(latest.Path), "wrong snapshot cleaned");
    });

    internal static Task DpsRollbackAsync() => InTempAsync(async root =>
    {
        var (env, registry, world, entry) = await CreateRestoreFixtureAsync(root);
        var uid = registry.Slots[0].WorldGuid;
        var backupService = env.Backups;
        var expectedDps = await File.ReadAllBytesAsync(Path.Combine(entry.Path, "Players", "P1_dps.sav"));
        Equal("1", (await env.Slots.GetDisplaysAsync(registry))[0].Players);
        Equal(1, entry.PlayerCount);
        var builds = new PalServerBuildService(env.Context, env.Files);
        await builds.MarkSuccessfulAsync(registry.Slots[0], "current");
        await backupService.RestoreAsync(registry, entry);
        True(await builds.NeedsProtectionAsync(uid, "current"), "restore retained build acceptance");
        var restoredDps = await File.ReadAllBytesAsync(Path.Combine(world, "Players", "P1_dps.sav"));
        True(expectedDps.SequenceEqual(restoredDps), "DPS bytes changed during rollback");
    });

    internal static Task SnapshotManifestAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root); var uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var slot = new SaveSlot { Id = 0, Tag = "snapshot", WorldGuid = uid, ParkedFolder = "0 - Slot 000 - snapshot" };
        var registry = new SaveSlotRegistry { ActiveSlotId = 0, NextSlotId = 1, Slots = [slot] };
        var world = Path.Combine(env.Context.ServerPaths.ActivePath, uid); CreateWorld(world, "original");
        await File.WriteAllBytesAsync(Path.Combine(world, "Players", "P1.sav"), [1]);
        var dps = new byte[] { 4, 5, 6 }; await File.WriteAllBytesAsync(Path.Combine(world, "Players", "P1_dps.sav"), dps);
        Directory.CreateDirectory(Path.GetDirectoryName(env.Context.ServerPaths.UserSettingsPath)!); await File.WriteAllTextAsync(env.Context.ServerPaths.UserSettingsPath, $"DedicatedServerName={uid}");
        await env.Files.WriteJsonAsync(env.Context.StatePaths.RegistryPath, registry); await WriteProfileAsync(env, slot, uid);
        var backupService = env.Backups;
        var option = Path.Combine(world, "WorldOption.sav");
        await File.WriteAllTextAsync(option, "archived");
        var snapshot = await backupService.CreatePreUpdateSnapshotAsync(registry, 0, "steam:101");
        Equal("archived", await File.ReadAllTextAsync(Path.Combine(snapshot.Path, "WorldOption.sav")));
        await File.WriteAllTextAsync(option, "live override");
        True(snapshot.HasManagerManifest && File.Exists(Path.Combine(snapshot.Path, "manager-manifest.json")), "manifest missing");
        var snapshotDps = await File.ReadAllBytesAsync(Path.Combine(snapshot.Path, "Players", "P1_dps.sav"));
        True(dps.SequenceEqual(snapshotDps), "pre-update DPS bytes changed");
        var profile = await env.WorldSettings.LoadProfileAsync(0, uid); profile.Values["DayTimeSpeedRate"] = "2";
        await env.Files.WriteJsonAsync(env.WorldSettings.GetProfilePath(0), profile, keepPrevious: true);
        await File.WriteAllTextAsync(Path.Combine(world, "Level.sav"), "mutated");
        await backupService.RestoreAsync(registry, snapshot with { RestoreWorldSettings = true });
        var restored = await env.WorldSettings.LoadProfileAsync(0, uid);
        Equal("1", restored.Values["DayTimeSpeedRate"]);
        Equal("live override", await File.ReadAllTextAsync(option));
        await File.WriteAllTextAsync(Path.Combine(snapshot.Path, "WorldOption.sav"), "corrupt");
        await ThrowsAsync<InvalidOperationException>(() => backupService.RestoreAsync(registry, snapshot));
    });

    internal static Task RestorePreflightAsync() => InTempAsync(async root =>
    {
        var (env, registry, world, native) = await CreateRestoreFixtureAsync(root);
        var slot = registry.Slots[0];
        Directory.CreateDirectory(env.Context.ServerPaths.ConfigRoot);
        await File.WriteAllTextAsync(env.Context.ServerPaths.UserSettingsPath, $"DedicatedServerName={slot.WorldGuid}");
        var snapshot = await env.Backups.CreatePreUpdateSnapshotAsync(registry, slot.Id, "steam:preflight");
        await env.Backups.ValidateRestoreTargetAsync(registry, snapshot, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(snapshot.Path, "Level.sav"), "corrupt but nonempty");
        using var http = new HttpClient(new SyntheticRest());
        var manager = env.Manager(http);
        await ThrowsAsync<InvalidOperationException>(() => manager.RestoreBackupAsync(slot.Id, snapshot, false));
        // A snapshot changed after preflight is also rejected by the restore entry point.
        await ThrowsAsync<InvalidOperationException>(() => env.Backups.RestoreAsync(registry, snapshot));
        await ThrowsAsync<InvalidOperationException>(() => manager.RestoreBackupAsync(slot.Id,
            native with { RestoreWorldSettings = true }, false));
        Equal("live", await File.ReadAllTextAsync(Path.Combine(world, "Level.sav")));
        True(!File.Exists(env.Context.StatePaths.PendingOperationPath), "invalid backup began restore transaction");
        True(!(await env.Backups.ListAsync(registry)).Any(x => x.Kind == BackupKind.Protection), "invalid backup created protection snapshot");
    });

    internal static async Task LegacySnapshotProfileAsync()
    {
        foreach (var schema in new[] { 1, 2 })
        {
            await InTempAsync(async root =>
            {
                var (env, registry, world, _) = await CreateRestoreFixtureAsync(root);
                var slot = registry.Slots[0];
                Directory.CreateDirectory(env.Context.ServerPaths.ConfigRoot);
                await File.WriteAllTextAsync(env.Context.ServerPaths.UserSettingsPath, $"DedicatedServerName={slot.WorldGuid}");
                var snapshot = await env.Backups.CreatePreUpdateSnapshotAsync(registry, slot.Id, "steam:legacy");
                var manifestPath = Path.Combine(snapshot.Path, "manager-manifest.json");
                var manifest = JsonSerializer.Deserialize<SnapshotManifest>(await File.ReadAllBytesAsync(manifestPath),
                    new JsonSerializerOptions { WriteIndented = true })!;
                var historical = manifest.WorldSettingsProfile!;
                historical.SchemaVersion = schema;
                historical.Values["DayTimeSpeedRate"] = "3";
                historical.Values.Remove("AutoSaveSpan");
                historical.Values.Remove("DropItemMaxNum");
                historical.Values.Remove("DropItemAliveMaxHours");
                historical.Values.Remove("BuildObjectHpRate");
                if (schema == 1)
                {
                    historical.Values.Remove("bAutoResetGuildNoOnlinePlayers");
                    historical.Values.Remove("AutoResetGuildTimeNoOnlinePlayers");
                    historical.Values.Remove("AutoTransferMasterCheckIntervalSeconds");
                    historical.Values.Remove("AutoTransferMasterThresholdDays");
                }

                async Task WriteHistoricalManifestAsync()
                {
                    manifest.WorldSettingsProfileHash = Convert.ToHexString(SHA256.HashData(
                        JsonSerializer.SerializeToUtf8Bytes(historical, new JsonSerializerOptions { WriteIndented = true })));
                    await env.Files.WriteJsonAsync(manifestPath, manifest, keepPrevious: false);
                }

                var current = await env.WorldSettings.LoadProfileAsync(slot.Id, slot.WorldGuid);
                current.Values["BuildObjectHpRate"] = "2";
                current.Values["bAutoResetGuildNoOnlinePlayers"] = "True";
                await env.Files.WriteJsonAsync(env.WorldSettings.GetProfilePath(slot.Id), current);
                await File.WriteAllTextAsync(Path.Combine(world, "Level.sav"), "live changed");
                var chosen = snapshot with { RestoreWorldSettings = true };
                using var http = new HttpClient(new SyntheticRest());
                var manager = env.Manager(http);

                // Schema migration must not silently fill a setting already required by the historical schema.
                historical.Values.Remove("DayTimeSpeedRate");
                await WriteHistoricalManifestAsync();
                await ThrowsAsync<InvalidOperationException>(() => manager.RestoreBackupAsync(slot.Id, chosen, false));
                Equal("live changed", await File.ReadAllTextAsync(Path.Combine(world, "Level.sav")));

                historical.Values["DayTimeSpeedRate"] = "3";
                await WriteHistoricalManifestAsync();
                var archiveBefore = await File.ReadAllBytesAsync(manifestPath);
                await manager.RestoreBackupAsync(slot.Id, chosen, false);
                var restored = await env.WorldSettings.LoadProfileAsync(slot.Id, slot.WorldGuid);
                Equal("live", await File.ReadAllTextAsync(Path.Combine(world, "Level.sav")));
                Equal(WorldSettingsService.CurrentProfileSchema, restored.SchemaVersion);
                Equal("3", restored.Values["DayTimeSpeedRate"]);
                Equal("2", restored.Values["BuildObjectHpRate"]);
                Equal(schema == 1 ? "True" : "False", restored.Values["bAutoResetGuildNoOnlinePlayers"]);
                var archiveAfter = await File.ReadAllBytesAsync(manifestPath);
                True(archiveBefore.SequenceEqual(archiveAfter), "historical backup was modified");
            });
        }
    }

    internal static async Task SnapshotFailureAsync()
    {
        foreach (var fault in new[] { BackupCheckpoint.BeforeProtection, BackupCheckpoint.DuringCopy,
                     BackupCheckpoint.AfterCopyBeforeVerify, BackupCheckpoint.BeforePublish })
        {
            await InTempAsync(async root =>
            {
                var fixture = await CreateRestoreFixtureAsync(root);
                var backup = FaultyBackup(fixture, (point, path) =>
                {
                    if (point != fault) return;
                    if (point == BackupCheckpoint.AfterCopyBeforeVerify) File.Delete(Path.Combine(path, "Level.sav"));
                    else throw new IOException("synthetic snapshot fault");
                });
                await ThrowsAsync<Exception>(() => backup.RestoreAsync(fixture.Registry, fixture.Native));
                Equal("live", await File.ReadAllTextAsync(Path.Combine(fixture.World, "Level.sav")));
                True(!File.Exists(fixture.Env.Context.StatePaths.PendingOperationPath), "pre-replace failure left a journal");
                True(!(await backup.ListAsync(fixture.Registry)).Any(x => x.Kind == BackupKind.Protection), "incomplete snapshot was published");
            });
        }
        await InTempAsync(async root =>
        {
            var fixture = await CreateRestoreFixtureAsync(root);
            var backup = FaultyBackup(fixture, null, (_, _) => false);
            await ThrowsAsync<IOException>(() => backup.RestoreAsync(fixture.Registry, fixture.Native));
            Equal("live", await File.ReadAllTextAsync(Path.Combine(fixture.World, "Level.sav")));
        });
        await InTempAsync(async root =>
        {
            var fixture = await CreateRestoreFixtureAsync(root);
            var backup = FaultyBackup(fixture, (point, path) =>
            {
                if (point == BackupCheckpoint.AfterCopyBeforeVerify) File.WriteAllText(Path.Combine(path, "Level.sav"), "evil");
            });
            await ThrowsAsync<InvalidOperationException>(() => backup.RestoreAsync(fixture.Registry, fixture.Native));
            Equal("live", await File.ReadAllTextAsync(Path.Combine(fixture.World, "Level.sav")));
        });
    }

    internal static async Task RestoreFailureAsync()
    {
        await InTempAsync(async root =>
        {
            var f = await CreateRestoreFixtureAsync(root);
            var late = Path.Combine(f.World, "late.sav");
            var backup = FaultyBackup(f, (step, _) =>
            {
                if (step == BackupCheckpoint.BeforeActiveReplace) File.WriteAllText(late, "late");
            });
            await ThrowsAsync<InvalidOperationException>(() => backup.RestoreAsync(f.Registry, f.Native));
            Equal("late", File.ReadAllText(late));
            Equal("live", File.ReadAllText(Path.Combine(f.World, "Level.sav")));
        });
        foreach (var fault in new[] { BackupCheckpoint.BeforeActiveReplace, BackupCheckpoint.DuringRestore })
        {
            await InTempAsync(async root =>
            {
                var fixture = await CreateRestoreFixtureAsync(root); var moves = 0;
                var backup = FaultyBackup(fixture, (point, _) =>
                {
                    if (point == fault && (point != BackupCheckpoint.DuringRestore || ++moves == 3))
                        throw new IOException("synthetic restore fault");
                });
                await ThrowsAsync<InvalidOperationException>(() => backup.RestoreAsync(fixture.Registry, fixture.Native));
                Equal("live", await File.ReadAllTextAsync(Path.Combine(fixture.World, "Level.sav")));
                True((await File.ReadAllBytesAsync(Path.Combine(fixture.World, "Players", "P1_dps.sav"))).SequenceEqual(new byte[] { 1, 2, 3 }), "live DPS changed after recovery");
                True(!File.Exists(fixture.Env.Context.StatePaths.PendingOperationPath), "recovered restore retained journal");
                var protection = (await backup.ListAsync(fixture.Registry)).Single(x => x.Kind == BackupKind.Protection);
                True(File.Exists(Path.Combine(protection.Path, "manager-manifest.json")), "protection manifest missing");
            });
        }
        await InTempAsync(async root =>
        {
            var fixture = await CreateRestoreFixtureAsync(root);
            var backup = FaultyBackup(fixture, (point, _) =>
            {
                if (point is BackupCheckpoint.DuringRestore or BackupCheckpoint.DuringRecovery) throw new IOException("synthetic unrecoverable fault");
            });
            await ThrowsAsync<AggregateException>(() => backup.RestoreAsync(fixture.Registry, fixture.Native));
            True(File.Exists(fixture.Env.Context.StatePaths.PendingOperationPath), "unrecovered failure lost journal");
            True(Directory.EnumerateDirectories(fixture.Env.Context.ServerPaths.SaveRoot, ".pal-restore-old-*").Any(), "old payload evidence missing");
        });
    }

    internal static Task LogicalCrossVolumeAsync() => InTempAsync(async root =>
    {
        var fixture = await CreateRestoreFixtureAsync(root);
        var stateRoot = Path.GetFullPath(fixture.Env.Context.StatePaths.StateRoot);
        var serverRoot = Path.GetFullPath(fixture.Env.Context.ServerPaths.ServerRoot);
        string LogicalVolume(string path)
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(stateRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return "manager-volume";
            if (full.StartsWith(serverRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return "palworld-volume";
            throw new InvalidOperationException("Unexpected path outside fake roots: " + full);
        }
        var requirements = new List<long>();
        var service = new BackupService(fixture.Env.Context, fixture.Env.Processes, fixture.Env.Slots,
            fixture.Env.WorldSettings, fixture.Env.Files, fixture.Env.Log,
            capacityProbe: (_, bytes) => { requirements.Add(bytes); return true; }, volumeIdentity: LogicalVolume);
        await service.ValidateRestoreTargetAsync(fixture.Registry, fixture.Native, default);
        Equal(2, requirements.Count);
        var constrained = FaultyBackup(fixture, null, (_, bytes) => bytes <= requirements.Max());
        await ThrowsAsync<IOException>(() => constrained.ValidateRestoreTargetAsync(fixture.Registry, fixture.Native, default));
        var protection = await service.RestoreAsync(fixture.Registry, fixture.Native);
        Equal("back", await File.ReadAllTextAsync(Path.Combine(fixture.World, "Level.sav")));
        True((await File.ReadAllBytesAsync(Path.Combine(fixture.World, "Players", "P1_dps.sav")))
            .SequenceEqual(new byte[] { 7, 8, 9 }), "DPS did not survive cross-volume restore");
        True(protection.StartsWith(stateRoot, StringComparison.OrdinalIgnoreCase), "protection snapshot not in Manager state");
        True(File.Exists(Path.Combine(protection, "manager-manifest.json")), "cross-volume manifest missing");
        True(!File.Exists(fixture.Env.Context.StatePaths.PendingOperationPath), "successful restore retained journal");
    });

    internal static BackupService FaultyBackup(RestoreFixture f, Action<BackupCheckpoint, string>? fault,
        Func<string, long, bool>? capacity = null) =>
        new(f.Env.Context, f.Env.Processes, f.Env.Slots, f.Env.WorldSettings, f.Env.Files, f.Env.Log, fault, capacity);

    internal static async Task<RestoreFixture> CreateRestoreFixtureAsync(string root)
    {
        var env = CreateEnvironment(root); var uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var slot = new SaveSlot { Id = 0, Tag = "synthetic", WorldGuid = uid, ParkedFolder = "0 - Slot 000 - synthetic" };
        var registry = new SaveSlotRegistry { ActiveSlotId = 0, NextSlotId = 1, Slots = [slot] };
        var world = Path.Combine(env.Context.ServerPaths.ActivePath, uid); CreateWorld(world, "live");
        await File.WriteAllBytesAsync(Path.Combine(world, "Players", "P1.sav"), [4]);
        await File.WriteAllBytesAsync(Path.Combine(world, "Players", "P1_dps.sav"), [1, 2, 3]);
        await env.Files.WriteJsonAsync(env.Context.StatePaths.RegistryPath, registry);
        await WriteProfileAsync(env, slot, uid);
        var native = Path.Combine(env.Context.ServerPaths.BuiltInBackupRoot(world), "2026.09.15-12.00.00");
        CreateWorld(native, "back");
        await File.WriteAllBytesAsync(Path.Combine(native, "Players", "P1.sav"), [9]);
        await File.WriteAllBytesAsync(Path.Combine(native, "Players", "P1_dps.sav"), [7, 8, 9]);
        var service = env.Backups;
        var entry = (await service.ListAsync(registry)).Single(x => x.Kind == BackupKind.Native);
        return new RestoreFixture(env, registry, world, entry);
    }

    internal static Task ZeroPlayerRestoreAsync() => InTempAsync(async root =>
    {
        var fixture = await CreateRestoreFixtureAsync(root);
        Directory.Delete(Path.Combine(fixture.World, "Players"), true);
        Directory.Delete(Path.Combine(fixture.Native.Path, "Players"), true);
        Directory.CreateDirectory(Path.Combine(fixture.Native.Path, "Players"));
        var backups = new BackupService(fixture.Env.Context, fixture.Env.Processes, fixture.Env.Slots,
            fixture.Env.WorldSettings, fixture.Env.Files, fixture.Env.Log);
        var protection = await backups.RestoreAsync(fixture.Registry, fixture.Native);
        Equal("back", await File.ReadAllTextAsync(Path.Combine(fixture.World, "Level.sav")));
        True(Directory.Exists(Path.Combine(protection, "Players")), "empty player folder missing from protection snapshot");
        Equal("live", await File.ReadAllTextAsync(Path.Combine(protection, "Level.sav")));
        True(!File.Exists(fixture.Env.Context.StatePaths.PendingOperationPath), "restore journal remains");
    });

    internal static BackupService CreateDeleteBackup(DeleteFixture fixture, Func<string, long, bool>? capacityProbe = null) =>
        new(fixture.Env.Context, fixture.Env.Processes, fixture.Env.Slots, fixture.Env.WorldSettings, fixture.Env.Files, fixture.Env.Log, capacityProbe: capacityProbe);
}
