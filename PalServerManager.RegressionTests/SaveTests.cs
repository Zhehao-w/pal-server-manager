using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

internal static partial class RegressionCases
{
    internal static Task DuplicateUidAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root);
        var uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var registry = Registry(uid, uid);
        await env.Files.WriteJsonAsync(env.Context.StatePaths.RegistryPath, registry);
        await ThrowsAsync<InvalidOperationException>(() => env.Slots.LoadAsync());
    });

    internal static Task IdentityMismatchAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root);
        var uid0 = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"; var uid1 = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
        var registry = Registry(uid0, uid1);
        CreateWorld(Path.Combine(env.Context.ServerPaths.ActivePath, uid0), "one");
        var parked = Path.Combine(env.Context.ServerPaths.SaveRoot, registry.Slots[1].ParkedFolder);
        CreateWorld(Path.Combine(parked, uid1), "two"); CreateWorld(Path.Combine(parked, uid0), "duplicate");
        Directory.CreateDirectory(Path.GetDirectoryName(env.Context.ServerPaths.UserSettingsPath)!);
        await File.WriteAllTextAsync(env.Context.ServerPaths.UserSettingsPath, $"DedicatedServerName={uid1}");
        await env.Files.WriteJsonAsync(env.Context.StatePaths.RegistryPath, registry);
        await WriteProfileAsync(env, registry.Slots[0], uid1);
        await WriteProfileAsync(env, registry.Slots[1], uid1);
        var audit = await env.Identity.AuditAsync(registry);
        True(audit.Issues.Any(issue => issue.Code == "DirectoryUidMismatch" || issue.Code == "AmbiguousWorldDirectory"), "parked mismatch not detected");
        True(audit.Issues.Any(issue => issue.Code == "ProfileIdentity"), "profile mismatch not detected");
        True(audit.Issues.Any(issue => issue.Code == "DedicatedServerNameMismatch"), "active runtime mismatch not detected");
    });

    internal static async Task NewWorldSaveWaitAsync()
    {
        await InTempAsync(async root =>
        {
            var env = CreateEnvironment(root);
            const string expected = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
            var world = Path.Combine(env.Context.ServerPaths.ActivePath, expected);
            var writer = Task.Run(async () =>
            {
                await Task.Delay(300);
                Directory.CreateDirectory(world);
                await File.WriteAllBytesAsync(Path.Combine(world, "Level.sav"), [1]);
                await Task.Delay(300);
                await File.WriteAllBytesAsync(Path.Combine(world, "LevelMeta.sav"), [2]);
            });
            await env.Slots.WaitForActiveWorldSaveAsync(expected, TimeSpan.FromSeconds(3));
            await writer;
            True(File.Exists(Path.Combine(world, "LevelMeta.sav")), "wait returned before the complete initial save");
        });
        await InTempAsync(async root =>
        {
            var env = CreateEnvironment(root);
            CreateWorld(Path.Combine(env.Context.ServerPaths.ActivePath, "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"), "wrong");
            await ThrowsAsync<InvalidOperationException>(() =>
                env.Slots.WaitForActiveWorldSaveAsync("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", TimeSpan.FromSeconds(2)));
        });
    }

    internal static Task ExistingWorldAttachAsync() => InTempAsync(async root =>
    {
        var serverRoot = Path.Combine(root, "PalServer"); FakeServer(serverRoot);
        var app = AppPaths.ForExplicitRoots(Path.Combine(root, "App"), Path.Combine(root, "State"));
        var files = new SafeFileService();
        var server = await new ServerRegistryService(app, files).RegisterFromExeAsync(Path.Combine(serverRoot, "PalServer.exe"), "synthetic");
        var service = new ServerStateService(app, files);
        const string activeUid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        const string parkedUid = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
        var active = Path.Combine(serverRoot, "Pal", "Saved", "SaveGames", "0", activeUid);
        var parked = Path.Combine(serverRoot, "Pal", "Saved", "SaveGames", "0 - Slot 002 - Other", parkedUid);
        CreateWorld(active, "active-save"); CreateWorld(parked, "parked-save");
        await WriteSyntheticIniAsync(serverRoot);
        Equal(ServerStateKind.NeedsInitialization, (await service.AssessAsync(server)).Kind);
        Equal(1, service.DiscoverWorlds(server).Count);
        await service.AttachAsync(server);
        Equal(ServerStateKind.Ready, (await service.AssessAsync(server)).Kind);
        var state = ServerStatePaths.ForRegisteredServer(app, server);
        var registry = JsonSerializer.Deserialize<SaveSlotRegistry>(await File.ReadAllTextAsync(state.RegistryPath))!;
        Equal(1, registry.Slots.Count);
        Equal(0, registry.ActiveSlotId);
        Equal(SaveSlotService.NewParkedFolderName(0, "世界 0"), registry.Slots.Single().ParkedFolder);
        True(File.Exists(state.WorldProfilePath(0)), "active world profile missing");
        Equal("active-save", await File.ReadAllTextAsync(Path.Combine(active, "Level.sav")));
        Equal("parked-save", await File.ReadAllTextAsync(Path.Combine(parked, "Level.sav")));
        var discovered = await new WorldDiscoveryService(new ServerPaths(serverRoot), state).ScanAsync(registry);
        Equal(WorldDiscoveryStatus.Importable, discovered.Worlds.Single(world => world.WorldUid == parkedUid).Status);
        True(!Directory.Exists(Path.Combine(serverRoot, "Pal", "Saved", "AdminScripts")), "attach created a server-side Manager directory");

        var archive = Path.Combine(state.WorldBackupRoot(activeUid), "historical", "metadata");
        Directory.CreateDirectory(archive);
        await File.WriteAllTextAsync(Path.Combine(archive, "manifest.json"), "{incomplete");
        Equal(ServerStateKind.Ready, (await service.AssessAsync(server)).Kind);

        // The same damage to authoritative state still blocks startup.
        await File.WriteAllTextAsync(state.NewWorldDefaultsPath, "{incomplete");
        Equal(ServerStateKind.InvalidState, (await service.AssessAsync(server)).Kind);
        File.Delete(state.NewWorldDefaultsPath);

        // Previously activated state remains readable without its former source directory.
        await files.WriteJsonAsync(service.MarkerPath(server), new StateActivationRecord { ServerId = server.Id, Mode = "Migrated" });
        Equal(ServerStateKind.Ready, (await service.AssessAsync(server)).Kind);
    });

    internal static Task AttachSafetyAsync() => InTempAsync(async root =>
    {
        var serverRoot = Path.Combine(root, "PalServer"); FakeServer(serverRoot);
        var app = AppPaths.ForExplicitRoots(Path.Combine(root, "App"), Path.Combine(root, "State"));
        var files = new SafeFileService();
        var server = await new ServerRegistryService(app, files).RegisterFromExeAsync(Path.Combine(serverRoot, "PalServer.exe"), "synthetic");
        var service = new ServerStateService(app, files);
        await ThrowsAsync<InvalidOperationException>(() => service.AttachAsync(server));
        const string uid = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
        CreateWorld(Path.Combine(serverRoot, "Pal", "Saved", "SaveGames", "0", uid), "active");
        var extra = Path.Combine(serverRoot, "Pal", "Saved", "SaveGames", "0 - Slot 001 - Copy");
        CreateWorld(Path.Combine(extra, uid), "copy");
        await WriteSyntheticIniAsync(serverRoot);
        var activeMeta = Path.Combine(serverRoot, "Pal", "Saved", "SaveGames", "0", uid, "LevelMeta.sav");
        File.Delete(activeMeta);
        await ThrowsAsync<InvalidOperationException>(() => service.AttachAsync(server));
        var state = ServerStatePaths.ForRegisteredServer(app, server).StateRoot;
        True(!File.Exists(Path.Combine(state, "StateActivation.json")), "incomplete active world was activated");
        await File.WriteAllTextAsync(activeMeta, "synthetic-meta");
        // An extra disk folder is not silently adopted or made authoritative on first attach.
        Equal(1, service.DiscoverWorlds(server).Count);
        Directory.Delete(extra, true);
        await File.WriteAllTextAsync(Path.Combine(state, "PendingOperation.json"), "{}");
        Equal(ServerStateKind.Interrupted, (await service.AssessAsync(server)).Kind);
        await ThrowsAsync<InvalidOperationException>(() => service.AttachAsync(server));
        File.Delete(Path.Combine(state, "PendingOperation.json"));
        await File.WriteAllTextAsync(Path.Combine(state, "unrecognized.json"), "{}");
        Equal(ServerStateKind.InvalidState, (await service.AssessAsync(server)).Kind);
        await ThrowsAsync<InvalidOperationException>(() => service.AttachAsync(server));
        True(!File.Exists(Path.Combine(state, "StateActivation.json")), "untrusted state was activated");
    });

    internal static async Task DeleteWorldSuccessAsync()
    {
        await InTempAsync(async root =>
        {
            var fixture = await CreateDeleteFixtureAsync(root);
            var beforeActive = await File.ReadAllBytesAsync(Path.Combine(fixture.Env.Context.ServerPaths.ActivePath, fixture.ActiveUid, "Level.sav"));
            var history = await fixture.Env.Backups.CreatePreUpdateSnapshotAsync(await fixture.Env.Slots.LoadAsync(), 1, "old");
            var service = CreateDeletion(fixture);
            var snapshot = await service.DeleteAsync(1, fixture.ParkedUid);
            True(Directory.Exists(snapshot), "protective snapshot missing");
            True(File.Exists(Path.Combine(snapshot, "manager-delete-manifest.json")), "snapshot manifest missing");
            True(File.Exists(Path.Combine(snapshot, "parked", fixture.ParkedUid, "backup", "world", "native.sav")), "built-in backup omitted from delete snapshot");
            True(File.Exists(Path.Combine(snapshot, "parked", fixture.ParkedUid, "WorldOption.sav")), "WorldOption omitted from delete snapshot");
            True(!Directory.Exists(fixture.ParkedPath), "parked world remains");
            var registry = await fixture.Env.Slots.LoadAsync();
            Equal(1, registry.Slots.Count); Equal(fixture.ActiveUid, registry.Slots[0].WorldGuid);
            True(!File.Exists(fixture.Env.Context.StatePaths.WorldProfilePath(1)), "deleted profile remains");
            True(!File.Exists(fixture.Env.Context.StatePaths.WorldProfilePath(1) + ".previous"), "deleted previous profile remains");
            True(!(await ReadBuildAsync(fixture.Env)).Worlds.ContainsKey(fixture.ParkedUid), "deleted build state remains");
            True(!(await ReadActivityAsync(fixture.Env)).Worlds.ContainsKey(fixture.ParkedUid), "deleted activity state remains");
            True((await ReadBuildAsync(fixture.Env)).Worlds.ContainsKey(fixture.ActiveUid), "retained build state lost");
            True((await ReadActivityAsync(fixture.Env)).Worlds.ContainsKey(fixture.ActiveUid), "retained activity state lost");
            var afterActive = await File.ReadAllBytesAsync(Path.Combine(fixture.Env.Context.ServerPaths.ActivePath, fixture.ActiveUid, "Level.sav"));
            True(beforeActive.SequenceEqual(afterActive), "active world changed");
            True(!File.Exists(fixture.Env.Context.StatePaths.PendingOperationPath), "successful delete retained journal");
            await fixture.Env.Identity.AuditOrThrowAsync(registry);
            var storage = fixture.Env.Backups;
            var copy = (await storage.StorageAsync()).Single(x => x.Entry.Kind == BackupKind.DeletedWorld);
            Equal(snapshot, copy.Entry.Path);
            var archived = (await storage.StorageAsync()).Single(x => x.Entry.Path == history.Path);
            Equal(0, new BackupRetention().Plan([archived, copy], DateTimeOffset.Now.AddYears(1)).Count);
            await storage.RemoveBatchAsync([archived]);
            True(!Directory.Exists(history.Path) && Directory.Exists(snapshot), "wrong archive removed");
            Equal(0, new BackupRetention().Plan([copy], DateTimeOffset.Now.AddYears(1)).Count);
            var unexpected = Path.Combine(snapshot, "unrelated.txt");
            await File.WriteAllTextAsync(unexpected, "preserve");
            var changed = (await storage.StorageAsync()).Single(x => x.Entry.Kind == BackupKind.DeletedWorld);
            await ThrowsAsync<InvalidOperationException>(() => storage.RestoreDeletedAsync(changed, NewImporter(fixture.Env, fixture.Env.Discovery)));
            await ThrowsAsync<InvalidOperationException>(() => storage.RemoveBatchAsync([changed]));
            True(File.Exists(unexpected), "unknown file removed");
            File.Delete(unexpected);
            var importer = NewImporter(fixture.Env, fixture.Env.Discovery);
            var restored = await storage.RestoreDeletedAsync(copy, importer);
            Equal(1, restored.Slot.Id);
            Equal(fixture.ParkedUid, restored.Slot.WorldGuid);
            var updated = await fixture.Env.Slots.LoadAsync();
            Equal(registry.ActiveSlotId, updated.ActiveSlotId);
            Equal(registry.NextSlotId, updated.NextSlotId);
            await fixture.Env.Identity.AuditOrThrowAsync(updated);
            var world = Path.Combine(fixture.Env.Slots.GetSlotPath(updated, 1), fixture.ParkedUid);
            True(await fixture.Env.Slots.WorldBytesAsync(1, fixture.ParkedUid) > new FileInfo(Path.Combine(world, "Level.sav")).Length, "world usage omits other files");
            await ThrowsAsync<InvalidOperationException>(() => fixture.Env.Slots.WorldBytesAsync(1, fixture.ActiveUid));
            Equal("dps-data", await File.ReadAllTextAsync(Path.Combine(world, "Players", "person_dps.sav")));
            True(Directory.Exists(snapshot), "recovery source removed");
            await ThrowsAsync<InvalidOperationException>(() => storage.RestoreDeletedAsync(copy, importer));
            copy = (await storage.StorageAsync()).Single(x => x.Entry.Kind == BackupKind.DeletedWorld);
            True(!copy.CanRestore, "duplicate restore offered");
            await storage.RemoveBatchAsync([copy]);
            True(!Directory.Exists(snapshot), "manual removal did not remove deleted-world archive");
        });
        await InTempAsync(async root =>
        {
            var fixture = await CreateDeleteFixtureAsync(root);
            var noncanonical = Path.Combine(fixture.Env.Context.ServerPaths.SaveRoot, "legitimate-older-folder");
            Directory.Move(fixture.ParkedPath, noncanonical);
            var registry = await fixture.Env.Slots.LoadAsync();
            registry.Slots.Single(slot => slot.Id == 1).ParkedFolder = "legitimate-older-folder";
            await fixture.Env.Slots.SaveAsync(registry);
            var snapshot = await CreateDeletion(fixture).DeleteAsync(1, fixture.ParkedUid);
            True(Directory.Exists(snapshot) && !Directory.Exists(noncanonical), "noncanonical registered world was not safely deleted");
            Equal(1, (await fixture.Env.Slots.LoadAsync()).Slots.Count);
        });
    }

    internal static async Task DeleteWorldRefusalsAsync()
    {
        await InTempAsync(async root =>
        {
            var fixture = await CreateDeleteFixtureAsync(root);
            await ThrowsAsync<InvalidOperationException>(() => CreateDeletion(fixture).DeleteAsync(0, fixture.ActiveUid));
            await ThrowsAsync<InvalidOperationException>(() => CreateDeletion(fixture, running: () => true).DeleteAsync(1, fixture.ParkedUid));
            True(Directory.Exists(fixture.ParkedPath), "refusal changed parked world");
            await File.WriteAllTextAsync(fixture.Env.Context.StatePaths.PendingOperationPath, "{}");
            await ThrowsAsync<InvalidOperationException>(() => CreateDeletion(fixture).DeleteAsync(1, fixture.ParkedUid));
            File.Delete(fixture.Env.Context.StatePaths.PendingOperationPath);
            var registry = await fixture.Env.Slots.LoadAsync();
            registry.Slots[1].WorldGuid = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
            await fixture.Env.Slots.SaveAsync(registry);
            await ThrowsAsync<InvalidOperationException>(() => CreateDeletion(fixture).DeleteAsync(1, fixture.ParkedUid));
            True(Directory.Exists(fixture.ParkedPath) && File.Exists(fixture.Env.Context.StatePaths.WorldProfilePath(1)), "identity refusal changed data");
        });
        await InTempAsync(async root =>
        {
            var fixture = await CreateDeleteFixtureAsync(root);
            var blockedBackup = fixture.Env.WithBackupHooks(capacityProbe: (_, _) => false);
            await ThrowsAsync<IOException>(() => CreateDeletion(fixture, blockedBackup).DeleteAsync(1, fixture.ParkedUid));
            True(Directory.Exists(fixture.ParkedPath), "snapshot failure changed world");
            Equal(2, (await fixture.Env.Slots.LoadAsync()).Slots.Count);
            True(!File.Exists(fixture.Env.Context.StatePaths.PendingOperationPath), "snapshot failure created journal");
        });
    }

    internal static async Task DeleteWorldFailureAsync()
    {
        foreach (var change in new[] { "file", "registry", "identity", "staged" })
            await InTempAsync(async root =>
            {
                var f = await CreateDeleteFixtureAsync(root);
                var late = Path.Combine(f.ParkedPath, f.ParkedUid, "late.sav");
                var registry = await f.Env.Slots.LoadAsync();
                var service = CreateDeletion(f, checkpoint: step =>
                {
                    if (step == DeleteWorldCheckpoint.SnapshotCreated)
                    {
                        if (change == "file") File.WriteAllText(late, "late");
                        if (change == "registry")
                        {
                            registry.Slots.Single(x => x.Id == 0).Tag = "changed";
                            f.Env.Slots.SaveAsync(registry).GetAwaiter().GetResult();
                        }
                    }
                    if (step == DeleteWorldCheckpoint.BeforePurge && change == "staged")
                    {
                        var stage = Directory.GetDirectories(f.Env.Context.ServerPaths.SaveRoot, ".pal-delete-*").Single();
                        File.WriteAllText(Path.Combine(stage, f.ParkedUid, "late.sav"), "late");
                    }
                });
                await ThrowsAsync<InvalidOperationException>(() => service.DeleteAsync(1, change == "identity" ? f.ActiveUid : f.ParkedUid));
                await AssertDeleteRolledBackAsync(f);
                if (change is "file" or "staged") Equal("late", File.ReadAllText(late));
                if (change == "registry") Equal("changed", (await f.Env.Slots.LoadAsync()).Slots.Single(x => x.Id == 0).Tag);
            });
        await InTempAsync(async root =>
        {
            var f = await CreateDeleteFixtureAsync(root);
            var service = CreateDeletion(f, checkpoint: step =>
            {
                if (step != DeleteWorldCheckpoint.MetadataUpdated) return;
                var updated = f.Env.Slots.LoadAsync().GetAwaiter().GetResult();
                updated.Slots.Single().Tag = "later-edit";
                f.Env.Slots.SaveAsync(updated).GetAwaiter().GetResult();
            });
            await ThrowsAsync<AggregateException>(() => service.DeleteAsync(1, f.ParkedUid));
            Equal("later-edit", (await f.Env.Slots.LoadAsync()).Slots.Single().Tag);
            True(Directory.Exists(f.ParkedPath) && File.Exists(f.Env.Context.StatePaths.PendingOperationPath),
                "concurrent registry edit must retain world and journal");
        });
        foreach (var failure in new[] { DeleteWorldCheckpoint.WorldStaged, DeleteWorldCheckpoint.MetadataUpdated, DeleteWorldCheckpoint.BeforePurge })
        {
            await InTempAsync(async root =>
            {
                var fixture = await CreateDeleteFixtureAsync(root);
                var service = CreateDeletion(fixture, checkpoint: point => { if (point == failure) throw new IOException("synthetic transaction failure"); });
                await ThrowsAsync<IOException>(() => service.DeleteAsync(1, fixture.ParkedUid));
                await AssertDeleteRolledBackAsync(fixture);
                True(Directory.EnumerateDirectories(fixture.Env.Context.StatePaths.WorldBackupRoot(fixture.ParkedUid), "before-delete-*").Any(), "recovery snapshot lost on failed transaction");
            });
        }
        await InTempAsync(async root =>
        {
            var fixture = await CreateDeleteFixtureAsync(root);
            var service = CreateDeletion(fixture, purge: path =>
            {
                File.Delete(Path.Combine(path, fixture.ParkedUid, "Level.sav"));
                throw new IOException("synthetic partial purge");
            });
            await ThrowsAsync<IOException>(() => service.DeleteAsync(1, fixture.ParkedUid));
            await AssertDeleteRolledBackAsync(fixture);
        });
        await InTempAsync(async root =>
        {
            var fixture = await CreateDeleteFixtureAsync(root);
            var service = CreateDeletion(fixture, purge: path =>
            {
                File.WriteAllText(Path.Combine(path, "late.sav"), "late");
                throw new IOException("late write during purge");
            });
            await ThrowsAsync<AggregateException>(() => service.DeleteAsync(1, fixture.ParkedUid));
            var stage = Directory.GetDirectories(fixture.Env.Context.ServerPaths.SaveRoot, ".pal-delete-*").Single();
            Equal("late", File.ReadAllText(Path.Combine(stage, "late.sav")));
            True(File.Exists(fixture.Env.Context.StatePaths.PendingOperationPath), "ambiguous purge lost journal");
        });
        await InTempAsync(async root =>
        {
            var fixture = await CreateDeleteFixtureAsync(root);
            var service = CreateDeletion(fixture, purge: _ =>
            {
                Directory.CreateDirectory(fixture.ParkedPath); // external path claim during transaction
                File.WriteAllText(Path.Combine(fixture.ParkedPath, "foreign.txt"), "not the registered world");
                throw new IOException("synthetic ambiguous path");
            });
            await ThrowsAsync<AggregateException>(() => service.DeleteAsync(1, fixture.ParkedUid));
            True(File.Exists(Path.Combine(fixture.ParkedPath, "foreign.txt")), "ambiguous external data was removed");
            True(Directory.EnumerateDirectories(fixture.Env.Context.ServerPaths.SaveRoot, ".pal-delete-*").Any(), "staged original was removed despite ambiguity");
            True(File.Exists(fixture.Env.Context.StatePaths.PendingOperationPath), "ambiguous recovery lost transaction authority");
        });
    }

    internal static async Task AssertDeleteRolledBackAsync(DeleteFixture fixture)
    {
        True(File.Exists(Path.Combine(fixture.ParkedPath, fixture.ParkedUid, "Level.sav")), "failed delete lost world data");
        True(File.Exists(Path.Combine(fixture.ParkedPath, fixture.ParkedUid, "backup", "world", "native.sav")), "failed delete lost built-in backup");
        Equal(2, (await fixture.Env.Slots.LoadAsync()).Slots.Count);
        True(File.Exists(fixture.Env.Context.StatePaths.WorldProfilePath(1)), "failed delete lost profile");
        True((await ReadBuildAsync(fixture.Env)).Worlds.ContainsKey(fixture.ParkedUid), "failed delete lost build state");
        True((await ReadActivityAsync(fixture.Env)).Worlds.ContainsKey(fixture.ParkedUid), "failed delete lost player activity");
        True(!File.Exists(fixture.Env.Context.StatePaths.PendingOperationPath), "verified rollback retained journal");
        await fixture.Env.Identity.AuditOrThrowAsync(await fixture.Env.Slots.LoadAsync());
    }

    internal static DeleteWorldService CreateDeletion(DeleteFixture fixture, BackupService? backup = null,
        Action<DeleteWorldCheckpoint>? checkpoint = null, Func<bool>? running = null, Action<string>? purge = null) =>
        new(fixture.Env.Context, fixture.Env.Processes, fixture.Env.Slots,
            fixture.Env.Identity,
            backup ?? fixture.Env.Backups, fixture.Env.Files,
            new OperationJournalService(fixture.Env.Context, fixture.Env.Files), fixture.Env.Log,
            checkpoint, running, purge);

    internal static async Task<DeleteFixture> CreateDeleteFixtureAsync(string root)
    {
        var env = CreateEnvironment(root);
        const string activeUid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        const string parkedUid = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
        var registry = Registry(activeUid, parkedUid);
        var active = Path.Combine(env.Context.ServerPaths.ActivePath, activeUid);
        var parkedPath = Path.Combine(env.Context.ServerPaths.SaveRoot, registry.Slots[1].ParkedFolder);
        var parked = Path.Combine(parkedPath, parkedUid);
        CreateWorld(active, "active-world"); CreateWorld(parked, "parked-world");
        Directory.CreateDirectory(Path.Combine(parked, "backup", "world"));
        await File.WriteAllTextAsync(Path.Combine(parked, "backup", "world", "native.sav"), "native-backup");
        await File.WriteAllTextAsync(Path.Combine(parked, "WorldOption.sav"), "option-data");
        await File.WriteAllTextAsync(Path.Combine(parked, "Players", "person_dps.sav"), "dps-data");
        Directory.CreateDirectory(Path.GetDirectoryName(env.Context.ServerPaths.UserSettingsPath)!);
        await File.WriteAllTextAsync(env.Context.ServerPaths.UserSettingsPath, $"DedicatedServerName={activeUid}");
        await env.Slots.SaveAsync(registry);
        await WriteProfileAsync(env, registry.Slots[0], activeUid);
        await WriteProfileAsync(env, registry.Slots[1], parkedUid);
        var build = new BuildStateDocument();
        build.Worlds[activeUid] = new WorldBuildState { SlotId = 0, WorldUid = activeUid };
        build.Worlds[parkedUid] = new WorldBuildState { SlotId = 1, WorldUid = parkedUid };
        await env.Files.WriteJsonAsync(env.Context.StatePaths.BuildStatePath, build);
        var activity = new PlayerActivityDocument();
        activity.Worlds[activeUid] = new PlayerWorldActivity();
        activity.Worlds[parkedUid] = new PlayerWorldActivity();
        await env.Files.WriteJsonAsync(env.Context.StatePaths.PlayerActivityPath, activity);
        return new DeleteFixture(env, activeUid, parkedUid, parkedPath);
    }

    internal static async Task<BuildStateDocument> ReadBuildAsync(TestEnvironment env) =>
        JsonSerializer.Deserialize<BuildStateDocument>(await File.ReadAllBytesAsync(env.Context.StatePaths.BuildStatePath))!;
    internal static async Task<PlayerActivityDocument> ReadActivityAsync(TestEnvironment env) =>
        JsonSerializer.Deserialize<PlayerActivityDocument>(await File.ReadAllBytesAsync(env.Context.StatePaths.PlayerActivityPath))!;

    internal static Task FreshPcAttachAsync() => InTempAsync(async root =>
    {
        var serverRoot = Path.Combine(root, "CopiedPalServer"); FakeServer(serverRoot);
        await WriteSyntheticIniAsync(serverRoot);
        var saveRoot = Path.Combine(serverRoot, "Pal", "Saved", "SaveGames");
        const string a = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", b = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
        var active = Path.Combine(saveRoot, "0", a);
        var parked = Path.Combine(saveRoot, "0 - Slot 004 - manually copied", b);
        CreateWorld(active, "copied-active"); CreateWorld(parked, "copied-parked");
        await File.WriteAllBytesAsync(Path.Combine(parked, "Players", "person_dps.sav"), [1, 7, 9]);
        var before = SnapshotFiles(saveRoot);
        var app = AppPaths.ForExplicitRoots(Path.Combine(root, "App"), Path.Combine(root, "FreshState"));
        True(!File.Exists(app.ServerRegistryPath) && !Directory.Exists(app.ServersStateRoot), "fresh PC already had Manager state");
        var files = new SafeFileService();
        var registration = new ServerRegistryService(app, files);
        var registered = await registration.RegisterFromExeAsync(Path.Combine(serverRoot, "PalServer.exe"), "copied server");
        Equal(registered.Id, (await registration.LoadAsync()).SelectedServerId!);
        var service = new ServerStateService(app, files);
        Equal(1, service.DiscoverWorlds(registered).Count);
        await service.AttachAsync(registered);
        Equal(ServerStateKind.Ready, (await new ServerStateService(app, files).AssessAsync(registered)).Kind);
        var state = ServerStatePaths.ForRegisteredServer(app, registered);
        var registry = JsonSerializer.Deserialize<SaveSlotRegistry>(await File.ReadAllTextAsync(state.RegistryPath))!;
        Equal(1, registry.Slots.Count); Equal(a, registry.Slots.Single(slot => slot.Id == registry.ActiveSlotId).WorldGuid);
        Equal(SaveSlotService.NewParkedFolderName(0, "世界 0"), registry.Slots.Single().ParkedFolder);
        True(registry.Slots.All(slot => File.Exists(state.WorldProfilePath(slot.Id))), "attached profiles missing");
        var activeProfile = JsonSerializer.Deserialize<WorldSettingsProfile>(await File.ReadAllTextAsync(state.WorldProfilePath(0)))!;
        Equal(SyntheticProfileValues()["ExpRate"], activeProfile.Values["ExpRate"]);
        var report = await new WorldDiscoveryService(new ServerPaths(serverRoot), state).ScanAsync(registry);
        Equal(WorldDiscoveryStatus.Importable, report.Worlds.Single(world => world.WorldUid == b).Status);
        EqualFileSnapshots(before, SnapshotFiles(saveRoot));
    });

    internal static Task WorldDiscoveryAsync() => InTempAsync(async root =>
    {
        var fixture = await CreateDeleteFixtureAsync(root); var env = fixture.Env;
        var saveRoot = env.Context.ServerPaths.SaveRoot;
        var discovery = env.Discovery;
        var registry = await env.Slots.LoadAsync();
        var initial = await discovery.ScanAsync(registry);
        Equal(WorldDiscoveryStatus.RegisteredHealthy, initial.Worlds.Single(world => world.FolderName == "0").Status);
        Equal(WorldDiscoveryStatus.RegisteredHealthy, initial.Worlds.Single(world => world.FolderName == registry.Slots[1].ParkedFolder).Status);
        True(initial.Profiles.All(profile => profile.Status == WorldProfileStatus.ProfileHealthy), "healthy profiles not recognized");
        const string c = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", d = "DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD";
        var extra = Path.Combine(saveRoot, "manual-extra"); CreateWorld(Path.Combine(extra, c), "extra");
        await File.WriteAllTextAsync(Path.Combine(extra, c, "WorldOption.sav"), "option");
        var report = await discovery.ScanAsync(registry);
        var candidate = report.Worlds.Single(world => world.FolderName == "manual-extra");
        Equal(WorldDiscoveryStatus.Importable, candidate.Status);
        True(candidate.CanImport && candidate.HasWorldOption && candidate.UnusualFolderName, "world option or import flag missing");
        CreateWorld(Path.Combine(saveRoot, "duplicate-registered", fixture.ActiveUid), "duplicate");
        CreateWorld(Path.Combine(saveRoot, "duplicate-unknown", c), "duplicate");
        report = await discovery.ScanAsync(registry);
        Equal(WorldDiscoveryStatus.DuplicateUid, report.Worlds.Single(world => world.FolderName == "duplicate-registered").Status);
        Equal(WorldDiscoveryStatus.DuplicateUid, report.Worlds.Single(world => world.FolderName == "manual-extra").Status);
        Equal(WorldDiscoveryStatus.DuplicateUid, report.Worlds.Single(world => world.FolderName == "duplicate-unknown").Status);
        var incomplete = Path.Combine(saveRoot, "incomplete"); CreateWorld(Path.Combine(incomplete, d), "incomplete");
        File.Delete(Path.Combine(incomplete, d, "LevelMeta.sav"));
        var ambiguous = Path.Combine(saveRoot, "ambiguous"); CreateWorld(Path.Combine(ambiguous, d), "first");
        CreateWorld(Path.Combine(ambiguous, "EEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEE"), "second");
        CreateWorld(Path.Combine(saveRoot, ".pal-switch-evidence", "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF"), "ignored");
        CreateWorld(Path.Combine(extra, c, "backup", "world", "11111111111111111111111111111111"), "native backup");
        report = await discovery.ScanAsync(registry);
        Equal(WorldDiscoveryStatus.Incomplete, report.Worlds.Single(world => world.FolderName == "incomplete").Status);
        Equal(WorldDiscoveryStatus.Incomplete, report.Worlds.Single(world => world.FolderName == "ambiguous").Status);
        True(report.Worlds.All(world => !world.FolderName.StartsWith(".pal-", StringComparison.Ordinal)), "transaction artifact discovered");
        True(report.Worlds.All(world => world.WorldUid != "11111111111111111111111111111111"), "nested backup discovered");
        var parkedMeta = Path.Combine(fixture.ParkedPath, fixture.ParkedUid, "LevelMeta.sav");
        File.Delete(parkedMeta);
        report = await discovery.ScanAsync(registry);
        Equal(WorldDiscoveryStatus.RegisteredIncomplete, report.Worlds.Single(world => world.SlotId == 1).Status);
        await File.WriteAllTextAsync(parkedMeta, "synthetic-meta");
        Directory.Delete(fixture.ParkedPath, true);
        report = await discovery.ScanAsync(registry);
        Equal(WorldDiscoveryStatus.RegisteredMissing, report.Worlds.Single(world => world.SlotId == 1).Status);
        CreateWorld(Path.Combine(fixture.ParkedPath, d), "wrong world");
        report = await discovery.ScanAsync(registry);
        Equal(WorldDiscoveryStatus.RegisteredIdentityMismatch, report.Worlds.Single(world => world.SlotId == 1).Status);
        True(!report.Worlds.Single(world => world.SlotId == 1).CanImport, "mismatched registered world offered for import");
        Directory.Delete(env.Context.ServerPaths.ActivePath, true);
        CreateWorld(Path.Combine(env.Context.ServerPaths.ActivePath, d), "wrong active world");
        report = await discovery.ScanAsync(registry);
        Equal(WorldDiscoveryStatus.RegisteredIdentityMismatch, report.Worlds.Single(world => world.FolderName == "0").Status);
        True(report.Worlds.All(world => world.FolderName != "0" || !world.CanImport), "mismatched active world offered for import");
    });

    internal static Task ReadOnlyRescanAsync() => InTempAsync(async root =>
    {
        var fixture = await CreateDeleteFixtureAsync(root); var env = fixture.Env;
        var discovery = env.Discovery;
        var registry = await env.Slots.LoadAsync();
        var beforeSaves = SnapshotFiles(env.Context.ServerPaths.SaveRoot);
        var beforeState = SnapshotFiles(env.Context.StatePaths.StateRoot);
        var first = await discovery.ScanAsync(registry); var second = await discovery.ScanAsync(registry);
        Equal(string.Join('|', first.Worlds.Select(world => world.Status)), string.Join('|', second.Worlds.Select(world => world.Status)));
        EqualFileSnapshots(beforeSaves, SnapshotFiles(env.Context.ServerPaths.SaveRoot));
        EqualFileSnapshots(beforeState, SnapshotFiles(env.Context.StatePaths.StateRoot));
        var profilePath = env.Context.StatePaths.WorldProfilePath(1);
        File.Delete(profilePath);
        Equal(WorldProfileStatus.ProfileMissing, (await discovery.ScanAsync(registry)).Profiles.Single(profile => profile.SlotId == 1).Status);
        await File.WriteAllTextAsync(profilePath, "{broken");
        Equal(WorldProfileStatus.ProfileInvalid, (await discovery.ScanAsync(registry)).Profiles.Single(profile => profile.SlotId == 1).Status);
        await WriteProfileAsync(env, registry.Slots[1], "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC");
        Equal(WorldProfileStatus.ProfileIdentityMismatch, (await discovery.ScanAsync(registry)).Profiles.Single(profile => profile.SlotId == 1).Status);
        var orphan = env.Context.StatePaths.WorldProfilePath(99);
        await File.WriteAllTextAsync(orphan, "{}");
        Equal(WorldProfileStatus.OrphanProfile, (await discovery.ScanAsync(registry)).Profiles.Single(profile => profile.Path == orphan).Status);
        True(File.Exists(profilePath) && File.Exists(orphan), "rescan repaired or deleted profiles");
    });

    internal static Task ExistingWorldImportAsync() => InTempAsync(async root =>
    {
        var fixture = await CreateDeleteFixtureAsync(root); var env = fixture.Env;
        var registry = await env.Slots.LoadAsync(); registry.NextSlotId = 3; await env.Slots.SaveAsync(registry);
        await WriteSyntheticIniAsync(env.Context.ServerPaths.ServerRoot);
        var runtime = await PalWorldIniDocument.LoadAsync(env.Context.ServerPaths.SettingsPath);
        runtime.SetValue("ExpRate", "7.000000"); await runtime.WriteAtomicAsync(env.Context.ServerPaths.SettingsPath);
        var defaultIni = Path.Combine(env.Context.ServerPaths.ServerRoot, "DefaultPalWorldSettings.ini");
        File.Copy(env.Context.ServerPaths.SettingsPath, defaultIni);
        var defaults = await PalWorldIniDocument.LoadAsync(defaultIni); defaults.SetValue("ExpRate", "9.000000");
        await defaults.WriteAtomicAsync(defaultIni);
        var external = Path.Combine(root, "other-PalWorldSettings.ini"); File.Copy(defaultIni, external);
        var other = await PalWorldIniDocument.LoadAsync(external); other.SetValue("ExpRate", "11.000000");
        await other.WriteAtomicAsync(external);
        var sourceProfile = JsonSerializer.Deserialize<WorldSettingsProfile>(await File.ReadAllTextAsync(env.Context.StatePaths.WorldProfilePath(1)))!;
        sourceProfile.Values["ExpRate"] = "5.000000";
        await env.Files.WriteJsonAsync(env.Context.StatePaths.WorldProfilePath(1), sourceProfile);
        var discovery = env.Discovery;
        var importer = NewImporter(env, discovery);
        var originalActive = SnapshotFiles(env.Context.ServerPaths.ActivePath);
        var originalParked = SnapshotFiles(fixture.ParkedPath);
        var runtimeBefore = await File.ReadAllBytesAsync(env.Context.ServerPaths.SettingsPath);
        var custom = SyntheticProfileValues(); custom["ExpRate"] = "13.000000";
        var externalRoot = Path.Combine(root, "old-server", "SaveGames");
        var cases = new (string Uid, ExistingWorldSettingsChoice Choice, string ExpectedRate)[]
        {
            ("CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC", new(ExistingWorldSettingsMode.ActiveProfile), SyntheticProfileValues()["ExpRate"]),
            ("DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD", new(ExistingWorldSettingsMode.OtherProfile, SourceSlotId: 1), "5.000000"),
            ("EEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEE", new(ExistingWorldSettingsMode.CurrentServerIni), "7.000000"),
            ("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF", new(ExistingWorldSettingsMode.GameDefaults), "9.000000"),
            ("11111111111111111111111111111111", new(ExistingWorldSettingsMode.Custom, CustomValues: custom), "13.000000"),
            ("22222222222222222222222222222222", new(ExistingWorldSettingsMode.ExternalIni, ExternalIniPath: external), "11.000000")
        };
        for (var index = 0; index < cases.Length; index++)
        {
            var item = cases[index];
            var sourceContainer = index == 0
                ? Path.Combine(env.Context.ServerPaths.SaveRoot, "manual-extra")
                : Path.Combine(externalRoot, index == 1 ? "0" : $"old-world-{index}");
            var world = Path.Combine(sourceContainer, item.Uid);
            CreateWorld(world, "import-data-" + index);
            await File.WriteAllBytesAsync(Path.Combine(world, "Players", "person_dps.sav"), [3, 4, 5, (byte)index]);
            if (index == 1) await File.WriteAllTextAsync(Path.Combine(world, "WorldOption.sav"), "option-data");
            var before = SnapshotFiles(world);
            var registryBeforeScan = await File.ReadAllBytesAsync(env.Context.StatePaths.RegistryPath);
            var selection = index == 3 ? world : sourceContainer; // direct UID selection is also supported.
            var report = await discovery.ScanSourceAsync(selection, await env.Slots.LoadAsync());
            Equal(WorldDiscoveryStatus.Importable, report.Worlds.Single().Status);
            var registryAfterScan = await File.ReadAllBytesAsync(env.Context.StatePaths.RegistryPath);
            True(registryBeforeScan.SequenceEqual(registryAfterScan), "rescan auto-registered world");
            var result = await importer.ImportAsync(selection, item.Uid, "tag-" + index, item.Choice);
            var slot = result.Slot;
            Equal(index + 3, slot.Id);
            Equal(SaveSlotService.NewParkedFolderName(slot.Id, slot.Tag), slot.ParkedFolder);
            Equal(item.ExpectedRate, (await env.WorldSettings.LoadProfileAsync(slot.Id, item.Uid)).Values["ExpRate"]);
            var destinationWorld = Path.Combine(env.Context.ServerPaths.SaveRoot, slot.ParkedFolder, item.Uid);
            if (index == 1)
            {
                var disabled = Directory.EnumerateFiles(destinationWorld, "WorldOption.sav.disabled-*").Single();
                Equal("option-data", await File.ReadAllTextAsync(disabled));
                True(!File.Exists(Path.Combine(destinationWorld, "WorldOption.sav")), "imported WorldOption remains active");
                var copied = SnapshotFiles(destinationWorld);
                foreach (var file in before.Where(file => file.Key != "WorldOption.sav"))
                    True(copied.TryGetValue(file.Key, out var hash) && hash == file.Value, "imported file changed: " + file.Key);
            }
            else EqualFileSnapshots(before, SnapshotFiles(destinationWorld));
            if (index == 0) True(!Directory.Exists(sourceContainer), "old noncanonical in-server source was not cleaned");
            else EqualFileSnapshots(before, SnapshotFiles(world));
            True(result.CleanupWarning is null, "unexpected import cleanup warning");
            EqualFileSnapshots(originalActive, SnapshotFiles(env.Context.ServerPaths.ActivePath));
            EqualFileSnapshots(originalParked, SnapshotFiles(fixture.ParkedPath));
            var runtimeAfter = await File.ReadAllBytesAsync(env.Context.ServerPaths.SettingsPath);
            True(runtimeBefore.SequenceEqual(runtimeAfter), "import changed global/runtime INI");
            var after = await env.Slots.LoadAsync();
            Equal(index + 4, after.NextSlotId);
            True(after.Slots.Any(existing => existing.Id == 0 && existing.WorldGuid == fixture.ActiveUid) &&
                 after.Slots.Any(existing => existing.Id == 1 && existing.WorldGuid == fixture.ParkedUid), "existing slots changed");
        }
        CreateWorld(Path.Combine(externalRoot, "another-0", "33333333333333333333333333333333"), "batch-a");
        CreateWorld(Path.Combine(externalRoot, "another-1", "44444444444444444444444444444444"), "batch-b");
        CreateWorld(Path.Combine(externalRoot, "backup", "55555555555555555555555555555555"), "ignored-history");
        var batch = await discovery.ScanSourceAsync(externalRoot, await env.Slots.LoadAsync());
        Equal(2, batch.ImportableCount);
        True(batch.Worlds.All(world => world.FolderName != "backup"), "source scan descended into backup history");
        var retainedSource = Path.Combine(env.Context.ServerPaths.SaveRoot, "manual-with-extra");
        const string retainedUid = "66666666666666666666666666666666";
        CreateWorld(Path.Combine(retainedSource, retainedUid), "retained-source");
        await File.WriteAllTextAsync(Path.Combine(retainedSource, "unrelated-note.txt"), "keep me");
        var retained = await importer.ImportAsync(retainedSource, retainedUid, "retained", new(ExistingWorldSettingsMode.ActiveProfile));
        True(retained.CleanupWarning is not null && Directory.Exists(retainedSource), "extra source content was silently deleted");
        True(File.Exists(Path.Combine(env.Context.ServerPaths.SaveRoot, retained.Slot.ParkedFolder, retainedUid, "Level.sav")),
            "successful canonical copy was rolled back because old source was retained");
    });

    internal static Task CanonicalWorldAdoptionAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root);
        const string activeUid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        const string parkedUid = "55555555555555555555555555555555";
        var registry = new SaveSlotRegistry { ActiveSlotId = 0, NextSlotId = 1, Slots =
        [new SaveSlot { Id = 0, Tag = "current", WorldGuid = activeUid, ParkedFolder = "0 - Slot 000 - current" }] };
        CreateWorld(Path.Combine(env.Context.ServerPaths.ActivePath, activeUid), "active");
        var canonicalFolder = Path.Combine(env.Context.ServerPaths.SaveRoot, "0 - Slot 005 - Raid World");
        var world = Path.Combine(canonicalFolder, parkedUid);
        CreateWorld(world, "copied-parked-world");
        await File.WriteAllTextAsync(Path.Combine(world, "WorldOption.sav"), "original-option-bytes");
        Directory.CreateDirectory(Path.GetDirectoryName(env.Context.ServerPaths.UserSettingsPath)!);
        await File.WriteAllTextAsync(env.Context.ServerPaths.UserSettingsPath, $"DedicatedServerName={activeUid}");
        await env.Slots.SaveAsync(registry);
        await WriteProfileAsync(env, registry.Slots[0], activeUid);
        var discovery = env.Discovery;
        var beforeScanSaves = SnapshotFiles(env.Context.ServerPaths.SaveRoot);
        var beforeScanState = SnapshotFiles(env.Context.StatePaths.StateRoot);
        var report = await discovery.ScanAsync(registry);
        var candidate = report.Worlds.Single(item => item.WorldUid == parkedUid);
        True(candidate.CanImport, "canonical copied world was not reported as importable");
        EqualFileSnapshots(beforeScanSaves, SnapshotFiles(env.Context.ServerPaths.SaveRoot));
        EqualFileSnapshots(beforeScanState, SnapshotFiles(env.Context.StatePaths.StateRoot));

        var result = await NewImporter(env, discovery).ImportAsync(candidate.FolderPath, parkedUid, "ignored UI tag",
            new(ExistingWorldSettingsMode.ActiveProfile));
        Equal(5, result.Slot.Id);
        Equal("Raid World", result.Slot.Tag);
        Equal("0 - Slot 005 - Raid World", result.Slot.ParkedFolder);
        True(Directory.Exists(world), "adoption moved or replaced the UID path");
        Equal(2, Directory.EnumerateDirectories(env.Context.ServerPaths.SaveRoot).Count());
        True(!File.Exists(Path.Combine(world, "WorldOption.sav")), "adopted WorldOption remained active");
        Equal("original-option-bytes", await File.ReadAllTextAsync(Directory.EnumerateFiles(world, "WorldOption.sav.disabled-*").Single()));
        var after = await env.Slots.LoadAsync();
        Equal(6, after.NextSlotId);
        True(after.Slots.Any(slot => slot.Id == 5 && slot.WorldGuid == parkedUid), "adopted slot was not registered");
        var profile = await env.WorldSettings.LoadProfileAsync(5, parkedUid);
        Equal("Raid World", profile.Tag);
    });

    internal static Task CanonicalAdoptionWorldOptionRecoveryAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root);
        const string activeUid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        const string parkedUid = "55555555555555555555555555555555";
        var registry = new SaveSlotRegistry { ActiveSlotId = 0, NextSlotId = 1, Slots =
        [new SaveSlot { Id = 0, Tag = "current", WorldGuid = activeUid, ParkedFolder = "0 - Slot 000 - current" }] };
        CreateWorld(Path.Combine(env.Context.ServerPaths.ActivePath, activeUid), "active");
        var canonicalFolder = Path.Combine(env.Context.ServerPaths.SaveRoot, "0 - Slot 005 - Raid World");
        var world = Path.Combine(canonicalFolder, parkedUid);
        CreateWorld(world, "copied-parked-world");
        var worldOption = Path.Combine(world, "WorldOption.sav");
        await File.WriteAllBytesAsync(worldOption, [1, 3, 5, 7, 9]);
        Directory.CreateDirectory(Path.GetDirectoryName(env.Context.ServerPaths.UserSettingsPath)!);
        await File.WriteAllTextAsync(env.Context.ServerPaths.UserSettingsPath, $"DedicatedServerName={activeUid}");
        await env.Slots.SaveAsync(registry);
        await WriteProfileAsync(env, registry.Slots[0], activeUid);
        var registryBefore = await File.ReadAllBytesAsync(env.Context.StatePaths.RegistryPath);
        var worldBefore = SnapshotFiles(world);
        var discovery = env.Discovery;
        var importer = NewImporter(env, discovery, checkpoint: point =>
        {
            if (point == WorldImportCheckpoint.AfterWorldOptionRename) throw new IOException("synthetic post-rename failure");
        });

        await ThrowsAsync<IOException>(() => importer.ImportAsync(canonicalFolder, parkedUid, "ignored",
            new(ExistingWorldSettingsMode.ActiveProfile)));
        var registryAfter = await File.ReadAllBytesAsync(env.Context.StatePaths.RegistryPath);
        True(registryBefore.SequenceEqual(registryAfter),
            "failed adoption committed registry changes");
        EqualFileSnapshots(worldBefore, SnapshotFiles(world));
        var restoredOption = await File.ReadAllBytesAsync(worldOption);
        True(File.Exists(worldOption) && restoredOption.SequenceEqual(new byte[] { 1, 3, 5, 7, 9 }),
            "WorldOption filename or bytes were not restored");
        True(!File.Exists(env.WorldSettings.GetProfilePath(5)), "failed adoption retained an uncommitted profile");
        True(!File.Exists(env.Context.StatePaths.PendingOperationPath), "verified recovery retained the operation journal");
    });

    internal static Task WorldImportRefusalsAsync() => InTempAsync(async root =>
    {
        var fixture = await CreateDeleteFixtureAsync(root); var env = fixture.Env;
        var discovery = env.Discovery;
        const string uid = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
        var folder = Path.Combine(env.Context.ServerPaths.SaveRoot, "manual-candidate");
        var world = Path.Combine(folder, uid); CreateWorld(world, "candidate");
        var originalFiles = SnapshotFiles(folder);
        var registryBefore = await File.ReadAllBytesAsync(env.Context.StatePaths.RegistryPath);
        var choice = new ExistingWorldSettingsChoice(ExistingWorldSettingsMode.ActiveProfile);
        await ThrowsAsync<InvalidOperationException>(() => NewImporter(env, discovery, running: () => true).ImportAsync(folder, uid, "tag", choice));
        await File.WriteAllTextAsync(env.Context.StatePaths.PendingOperationPath, "{}");
        await ThrowsAsync<InvalidOperationException>(() => NewImporter(env, discovery).ImportAsync(folder, uid, "tag", choice));
        File.Delete(env.Context.StatePaths.PendingOperationPath);
        await ThrowsAsync<InvalidOperationException>(() => NewImporter(env, discovery).ImportAsync(folder, "DDDDDDDDDDDDDDDDDDDDDDDDDDDDDDDD", "tag", choice));
        CreateWorld(Path.Combine(env.Context.ServerPaths.SaveRoot, "duplicate-candidate", uid), "copy");
        await ThrowsAsync<InvalidOperationException>(() => NewImporter(env, discovery).ImportAsync(folder, uid, "tag", choice));
        Directory.Delete(Path.Combine(env.Context.ServerPaths.SaveRoot, "duplicate-candidate"), true);
        File.Delete(Path.Combine(world, "LevelMeta.sav"));
        await ThrowsAsync<InvalidOperationException>(() => NewImporter(env, discovery).ImportAsync(folder, uid, "tag", choice));
        await File.WriteAllTextAsync(Path.Combine(world, "LevelMeta.sav"), "synthetic-meta");
        await ThrowsAsync<InvalidOperationException>(() => NewImporter(env, discovery).ImportAsync(folder, uid, " ", choice));
        foreach (var failure in new[] { WorldImportCheckpoint.BeforeProfileWrite, WorldImportCheckpoint.BeforeRegistryCommit })
        {
            var importer = NewImporter(env, discovery, checkpoint: point => { if (point == failure) throw new IOException("synthetic metadata fault"); });
            await ThrowsAsync<IOException>(() => importer.ImportAsync(folder, uid, "tag", choice));
            var registryAfterFailure = await File.ReadAllBytesAsync(env.Context.StatePaths.RegistryPath);
            True(registryBefore.SequenceEqual(registryAfterFailure), "failed import changed registry");
            True(!File.Exists(env.Context.StatePaths.WorldProfilePath(2)), "failed import left active profile");
            True(!File.Exists(env.Context.StatePaths.PendingOperationPath), "failed import left transaction despite verified rollback");
        }
        EqualFileSnapshots(originalFiles, SnapshotFiles(folder));
        True(!Directory.EnumerateDirectories(env.Context.ServerPaths.SaveRoot, ".pal-import-*").Any(), "failed import left staging content");
        True(!Directory.Exists(Path.Combine(env.Context.ServerPaths.SaveRoot, SaveSlotService.NewParkedFolderName(2, "tag"))),
            "failed import left canonical destination");

        var changed = await env.Slots.LoadAsync();
        changed.Slots[0].Tag = "external edit";
        var competing = NewImporter(env, discovery, checkpoint: point =>
        {
            if (point == WorldImportCheckpoint.BeforeRegistryCommit)
                File.WriteAllBytes(env.Context.StatePaths.RegistryPath, JsonSerializer.SerializeToUtf8Bytes(changed, ManagerJson.Default.SaveSlotRegistry));
        });
        await ThrowsAsync<AggregateException>(() => competing.ImportAsync(folder, uid, "tag", choice));
        Equal("external edit", (await env.Slots.LoadAsync()).Slots[0].Tag);
        True(File.Exists(env.Context.StatePaths.PendingOperationPath), "ambiguous import lost journal");
        EqualFileSnapshots(originalFiles, SnapshotFiles(folder));
    });

    internal static WorldImportService NewImporter(TestEnvironment env, WorldDiscoveryService discovery,
        Action<WorldImportCheckpoint>? checkpoint = null, Func<bool>? running = null) =>
        new(env.Context, env.Processes, env.Slots, env.WorldSettings,
            env.Identity, discovery,
            new WorldOptionService(env.Slots, env.Log), new OperationJournalService(env.Context, env.Files), env.Log, checkpoint, running);


    internal static Task ActiveRenameCollisionIsRejectedAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root);
        const string uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var slot = new SaveSlot
        {
            Id = 0,
            Tag = "old",
            WorldGuid = uid,
            ParkedFolder = SaveSlotService.NewParkedFolderName(0, "old")
        };
        var registry = new SaveSlotRegistry { ActiveSlotId = 0, NextSlotId = 1, Slots = [slot] };
        CreateWorld(Path.Combine(env.Context.ServerPaths.ActivePath, uid));
        await env.Slots.SaveAsync(registry);

        var collisionName = SaveSlotService.NewParkedFolderName(0, "new");
        var collisionPath = Path.Combine(env.Context.ServerPaths.SaveRoot, collisionName);
        Directory.CreateDirectory(collisionPath);
        await ThrowsAsync<IOException>(() => env.Slots.RenameTagAsync(0, "new"));

        var restored = await env.Slots.LoadAsync();
        Equal("old", restored.Slots.Single().Tag);
        Equal(SaveSlotService.NewParkedFolderName(0, "old"), restored.Slots.Single().ParkedFolder);
        True(Directory.Exists(collisionPath), "rename collision path was modified");
    });

    internal static Task JournalCompletionRemovesAuthorityLastAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root);
        var journal = new OperationJournalService(env.Context, env.Files);
        var operation = new PendingOperation
        {
            Type = "Synthetic",
            FromSlot = 0,
            FromWorldUid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            ToSlot = 1,
            ToWorldUid = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"
        };
        await journal.WriteAsync(operation, "Prepared");
        await journal.WriteAsync(operation, "Verified");
        True(File.Exists(env.Context.StatePaths.PendingOperationPath), "current journal authority missing before completion");
        True(File.Exists(env.Context.StatePaths.PendingOperationPath + ".previous"), "previous journal copy missing before completion");
        journal.Complete();
        True(!File.Exists(env.Context.StatePaths.PendingOperationPath), "current journal authority survived completion");
        True(!File.Exists(env.Context.StatePaths.PendingOperationPath + ".previous"), "previous journal copy survived completion");
    });

    internal static async Task FirstAttachCleansPreservedEmptyStateAsync()
    {
        await InTempAsync(async root =>
        {
            var serverRoot = Path.Combine(root, "PalServer");
            var installRoot = Path.Combine(root, "App");
            var localStateRoot = Path.Combine(root, "LocalState");
            Directory.CreateDirectory(serverRoot);
            Directory.CreateDirectory(installRoot);
            Directory.CreateDirectory(localStateRoot);
            File.WriteAllBytes(Path.Combine(serverRoot, "PalServer.exe"), [0]);

            var server = RegisteredServer.Create("synthetic server", serverRoot);
            var app = AppPaths.ForExplicitRoots(installRoot, localStateRoot);
            var context = PalContext.ForRegisteredServer(app, server);
            const string uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
            CreateWorld(Path.Combine(context.ServerPaths.ActivePath, uid));
            Directory.CreateDirectory(context.ServerPaths.ConfigRoot);
            await File.WriteAllTextAsync(context.ServerPaths.SettingsPath, RenderProfileIni(SyntheticProfileValues()));
            await File.WriteAllTextAsync(context.ServerPaths.UserSettingsPath, $"DedicatedServerName={uid}");

            Directory.CreateDirectory(context.StatePaths.StateRoot);
            var files = new SafeFileService();
            await files.WriteJsonAsync(Path.Combine(context.StatePaths.StateRoot, "StateActivation.json"), new StateActivationRecord
            {
                ServerId = server.Id,
                Mode = "EmptyNoWorld"
            });

            var state = new ServerStateService(app, files);
            Equal(ServerStateKind.EmptyNoWorld, (await state.AssessAsync(server)).Kind);
            await state.AttachAsync(server);
            Equal(ServerStateKind.Ready, (await state.AssessAsync(server)).Kind);

            var preservedPrefix = Path.GetFileName(context.StatePaths.StateRoot) + ".empty-before-attach-";
            var leftovers = Directory.EnumerateDirectories(app.ServersStateRoot)
                .Where(path => Path.GetFileName(path).StartsWith(preservedPrefix, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Equal(0, leftovers.Length);
        });
    }
}
