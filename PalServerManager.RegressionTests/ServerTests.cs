using System.Reflection;
using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

internal static partial class RegressionCases
{
    internal static Task ShutdownTimingAsync()
    {
        var timer = new ShutdownScheduler();
        var now = DateTimeOffset.UnixEpoch;
        var duration = TimeSpan.FromMinutes(1);
        timer.Observe(now, 0, duration);
        timer.Observe(now.AddSeconds(20), 0, duration);
        Equal(now + duration, timer.IdleDeadline!.Value);
        timer.Observe(now.AddSeconds(40), 0, duration);
        timer.Observe(now.AddSeconds(60), 0, duration);
        timer.RetryIdle(now.AddMinutes(1));
        Equal(now.AddMinutes(6), timer.IdleDeadline!.Value);
        timer.Observe(now.AddSeconds(65), 1, duration);
        True(timer.IdleDeadline is null, "player arrival did not cancel retry");
        timer.Observe(now, 0, duration);
        timer.ExpireStaleSample(now.AddSeconds(31));
        True(timer.IdleDeadline is null, "missing samples counted as idle");
        timer.Schedule(now.AddHours(1));
        timer.Observe(now, 0, duration);
        True(timer.IdleDeadline is null, "schedule did not supersede idle timer");
        timer.Schedule(null);
        timer.Observe(now.AddSeconds(40), 0, duration);
        Equal(now.AddSeconds(100), timer.IdleDeadline!.Value);
        return Task.CompletedTask;
    }

    internal static async Task RecoveryOwnershipAsync()
    {
        var stopped = new ServerProcessSnapshot(false, [], 0, 0, null);
        var unrelated = new ServerProcessSnapshot(true, [int.MaxValue], 0, 0, null);
        True(ServerProcessService.GetRecoveryRoot(stopped, null) is null, "unexpected recovery target");
        await ThrowsAsync<InvalidOperationException>(() => Task.FromResult(ServerProcessService.GetRecoveryRoot(unrelated, null)));
        // Only exercise target selection. Never invoke a process termination API.
        using var launch = new ServerProcessService.Launch { Root = System.Diagnostics.Process.GetCurrentProcess() };
        await ThrowsAsync<InvalidOperationException>(() => Task.FromResult(ServerProcessService.GetRecoveryRoot(unrelated, launch)));
        var matching = unrelated with { ProcessIds = [launch.Root.Id] };
        True(ReferenceEquals(launch.Root, ServerProcessService.GetRecoveryRoot(matching, launch)), "original handle lost");
    }

    internal static Task RestContractsAsync() => InTempAsync(async root =>
    {
        var paths = CreateEnvironment(root).Context;
        Directory.CreateDirectory(paths.ServerPaths.ConfigRoot);
        await File.WriteAllTextAsync(paths.ServerPaths.SettingsPath, """OptionSettings=(ServerName="Test, 1.1",RESTAPIEnabled = True,AdminPassword="fake",RESTAPIPort=8212)""");
        var handler = new SyntheticRest();
        using var http = new HttpClient(handler);
        var rest = new PalRestApiService(paths, http);
        Equal("Test, 1.1", await rest.GetConfiguredServerNameAsync());
        foreach (var invalid in new[] { "{}", """{"players":null}""", """{"players":{}}""", "[]" })
        {
            handler.Payload = invalid;
            await ThrowsAsync<InvalidDataException>(() => rest.GetPlayersAsync());
        }
        handler.Payload = """{"players":[]}""";
        Equal(0, (await rest.GetPlayersAsync()).Count);
        handler.Payload = """{"players":[{"name":"test","building_count":119,"level":1}]}""";
        Equal("test", (await rest.GetPlayersAsync()).Single().Name);
        handler.Payload = null;
        await ThrowsAsync<TimeoutException>(() => rest.GetInfoAsync());
        handler.Payload = """{"version":"v1.1.0","servername":"test","worldguid":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""";
        Equal("v1.1.0", (await rest.GetInfoAsync()).Version);
        await ThrowsAsync<OperationCanceledException>(() => rest.GetInfoAsync(new CancellationToken(true)));
    });

    internal static Task LaunchOptionsAsync() => InTempAsync(async root =>
    {
        var fixture = await CreateRestoreFixtureAsync(root);
        var env = fixture.Env;
        var context = env.Context;
        Directory.CreateDirectory(context.ServerPaths.ConfigRoot);
        await File.WriteAllTextAsync(context.ServerPaths.UserSettingsPath, $"DedicatedServerName={fixture.Registry.Slots[0].WorldGuid}");
        // Bad runtime INI forces a failure after the rename, before process launch.
        await File.WriteAllTextAsync(context.ServerPaths.SettingsPath, "invalid");
        var option = Path.Combine(fixture.World, "WorldOption.sav");
        await File.WriteAllTextAsync(option, "original");
        using var http = new HttpClient(new SyntheticRest());
        var manager = env.Manager(http);
        manager.ResolveWorldOptionAsync = _ => Task.FromResult(WorldOptionDecision.BackupAndDisable);
        manager.ResolveUpdateProtectionAsync = (_, _, _) => Task.FromResult(UpdateProtectionDecision.Cancel);
        await ThrowsAsync<OperationCanceledException>(() => manager.StartActiveAsync());
        Equal("original", await File.ReadAllTextAsync(option));
        manager.ResolveUpdateProtectionAsync = (_, _, _) => Task.FromResult(UpdateProtectionDecision.StartOnly);
        await ThrowsAsync<InvalidOperationException>(() => manager.StartActiveAsync());
        Equal("original", await File.ReadAllTextAsync(option));
        True(!File.Exists(context.StatePaths.PendingOperationPath), "clean rollback left journal");
    });

    internal static Task AtomicJsonAsync() => InTempAsync(async root =>
    {
        var service = new SafeFileService(); var path = Path.Combine(root, "state.json");
        await service.WriteJsonAsync(path, new { value = 1 });
        Equal(1, JsonDocument.Parse(await File.ReadAllTextAsync(path)).RootElement.GetProperty("value").GetInt32());
        await File.WriteAllTextAsync(path, "{broken");
        await service.WriteJsonAsync(path, new { value = 2 }, keepPrevious: true);
        Equal(2, JsonDocument.Parse(await File.ReadAllTextAsync(path)).RootElement.GetProperty("value").GetInt32());
        await File.WriteAllTextAsync(Path.Combine(root, ".state.json.tmp-1-stale"), "stale");
        await Task.WhenAll(Enumerable.Range(3, 25).Select(value => service.WriteJsonAsync(path, new { value })));
        _ = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        True(!Directory.EnumerateFiles(root, ".state.json.tmp-*").Any(), "stale temp remains");
    });

    internal static Task FirstRunSetupAsync() => InTempAsync(async root =>
    {
        var app = AppPaths.ForExplicitRoots(Path.Combine(root, "App"), Path.Combine(root, "State"));
        var files = new SafeFileService();
        var registry = new ServerRegistryService(app, files);
        var state = new ServerStateService(app, files);
        var setup = new FirstRunServerSetupService(registry, state);
        var serverRoot = Path.Combine(root, "PalServer");
        FakeServer(serverRoot);

        await ThrowsAsync<InvalidOperationException>(() => setup.RegisterAndAttachAsync(
            Path.Combine(serverRoot, "PalServer.exe"), "synthetic"));
        Equal(0, (await registry.LoadAsync()).Servers.Count);

        var uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        CreateWorld(Path.Combine(serverRoot, "Pal", "Saved", "SaveGames", "0", uid), "existing");
        await WriteSyntheticIniAsync(serverRoot);
        var registered = await setup.RegisterAndAttachAsync(Path.Combine(serverRoot, "PalServer.exe"), "synthetic");
        Equal(registered.Id, (await registry.LoadAsync()).Servers.Single().Id);
        Equal(ServerStateKind.Ready, (await state.AssessAsync(registered)).Kind);
    });

    internal static Task RegistrationBoundaryRollbackAsync() => InTempAsync(async root =>
    {
        var app = AppPaths.ForExplicitRoots(Path.Combine(root, "App"), Path.Combine(root, "State"));
        var files = new SafeFileService();
        var registry = new ServerRegistryService(app, files);
        var existingRoot = Path.Combine(root, "ExistingPalServer");
        var newRoot = Path.Combine(root, "NewPalServer");
        FakeServer(existingRoot); FakeServer(newRoot);
        var existing = RegisteredServer.Create("existing", existingRoot);
        await files.WriteJsonAsync(app.ServerRegistryPath, new ServerRegistryDocument
        {
            SelectedServerId = existing.Id,
            Servers = [existing]
        });
        await File.WriteAllTextAsync(app.ServersStateRoot, "synthetic obstruction");

        await ThrowsAsync<IOException>(() => registry.RegisterFromExeAsync(
            Path.Combine(newRoot, "PalServer.exe"), "new"));
        var restored = await registry.LoadAsync();
        Equal(1, restored.Servers.Count);
        Equal(existing.Id, restored.Servers.Single().Id);
        Equal(existing.Id, restored.SelectedServerId!);

        File.Delete(app.ServersStateRoot);
        var registered = await registry.RegisterFromExeAsync(Path.Combine(newRoot, "PalServer.exe"), "new");
        var retried = await registry.LoadAsync();
        Equal(2, retried.Servers.Count);
        Equal(registered.Id, retried.SelectedServerId!);
    });

    internal static Task BuildStateAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root); var service = new PalServerBuildService(env.Context, env.Files); var build = await service.GetCurrentBuildAsync();
        var a = new SaveSlot { Id = 0, WorldGuid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" };
        var b = new SaveSlot { Id = 1, WorldGuid = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB" };
        True(await service.NeedsProtectionAsync(a.WorldGuid, build), "new world should need protection");
        await service.MarkSuccessfulAsync(a, build, gameVersion: "v1.1.0");
        Equal("v1.1.0", (await service.LoadAsync()).Worlds[a.WorldGuid].GameVersion!);
        var shipping = env.Context.ServerPaths.ShippingExe;
        Directory.CreateDirectory(Path.GetDirectoryName(shipping)!);
        await File.WriteAllBytesAsync(shipping, [1]);
        var initial = await service.GetCurrentBuildAsync();
        await File.WriteAllBytesAsync(shipping, [2]);
        True(initial != await service.GetCurrentBuildAsync(), "Shipping change missed");
        True(!await service.NeedsProtectionAsync(a.WorldGuid, build), "accepted world repeated prompt");
        True(await service.NeedsProtectionAsync(b.WorldGuid, build), "one world incorrectly acknowledged another world");
        True(await service.NeedsProtectionAsync(a.WorldGuid, build + "-new"), "new build was incorrectly accepted");
    });

    internal static Task SeparatedPathsAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root); var c = env.Context;
        True(c.AppPaths.InstallRoot != c.StatePaths.StateRoot && c.StatePaths.StateRoot != c.ServerPaths.ServerRoot, "path domains overlap");
        True(!c.StatePaths.StateRoot.StartsWith(c.ServerPaths.ServerRoot, StringComparison.OrdinalIgnoreCase), "state is inside PalServer");
        True(c.AppPaths.KeepAwakeExecutable == Path.Combine(root, "App", "Helpers", "PalServer-KeepAwake.exe"), "helper is not install-relative");
        True(c.ServerPaths.BuiltInBackupRoot(Path.Combine(c.ServerPaths.ActivePath, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"))
            .StartsWith(c.ServerPaths.SaveRoot, StringComparison.OrdinalIgnoreCase), "native backup escaped server root");
        var uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var registry = new SaveSlotRegistry { ActiveSlotId = 0, NextSlotId = 1,
            Slots = [new SaveSlot { Id = 0, Tag = "fake", WorldGuid = uid, ParkedFolder = "0 - Slot 000 - fake" }] };
        CreateWorld(Path.Combine(c.ServerPaths.ActivePath, uid), "fake world");
        await ThrowsAsync<InvalidOperationException>(() => env.Slots.LoadAsync());
        True(!File.Exists(c.StatePaths.RegistryPath), "empty standalone state was silently imported");
        await env.Files.WriteJsonAsync(c.StatePaths.RegistryPath, registry);
        Equal(0, (await env.Slots.LoadAsync()).ActiveSlotId);
        await new SettingsService(c, env.Files).SaveAsync(new ManagerSettings());
        True(File.Exists(c.StatePaths.ManagerSettingsPath), "ManagerSettings not written to state root");
        await WriteProfileAsync(env, registry.Slots[0], uid);
        True(File.Exists(env.WorldSettings.GetProfilePath(0)), "profile not written to state root");
        var journal = new OperationJournalService(c, env.Files);
        await journal.WriteAsync(new PendingOperation { Type = "Synthetic" }, "Prepared");
        True(File.Exists(c.StatePaths.PendingOperationPath), "journal not written to state root");
        journal.Complete();
        await new PalServerBuildService(c, env.Files).MarkSuccessfulAsync(registry.Slots[0], "fake:1");
        True(File.Exists(c.StatePaths.BuildStatePath), "build state not written to state root");
        await env.Log.WriteAsync("synthetic test");
        True(File.Exists(c.StatePaths.LogPath), "log not written to state root");
        Directory.CreateDirectory(c.ServerPaths.ConfigRoot);
        await File.WriteAllTextAsync(c.ServerPaths.SettingsPath, "OptionSettings=(AdminPassword=\"fake\")");
        await File.WriteAllTextAsync(c.ServerPaths.UserSettingsPath, $"DedicatedServerName={uid}");
        True(File.Exists(c.ServerPaths.SettingsPath) && File.Exists(c.ServerPaths.UserSettingsPath), "game config missing");
        using var roster = new PlayerRosterService(c, env.Files);
        await roster.RefreshAsync(uid, Path.Combine(c.ServerPaths.ActivePath, uid, "Players"), [],
            PlayerPresenceMode.ServerStopped, DateTimeOffset.UtcNow);
        True(File.Exists(c.StatePaths.PlayerActivityPath), "player activity not written to state root");
        True(!File.Exists(Path.Combine(c.AppPaths.InstallRoot, "SaveSlots.json")), "state leaked into install root");
    });

    internal static Task StateRootIsolationAsync() => InTempAsync(async root =>
    {
        var install = Path.Combine(root, "App");
        var serverRoot = Path.Combine(root, "PalServer");
        FakeServer(serverRoot);
        var appA = AppPaths.ForExplicitRoots(install, Path.Combine(root, "StateA"));
        var appB = AppPaths.ForExplicitRoots(install, Path.Combine(root, "StateB"));
        var files = new SafeFileService();
        var registryA = new ServerRegistryService(appA, files);
        var registryB = new ServerRegistryService(appB, files);
        var serverA = await registryA.RegisterFromExeAsync(Path.Combine(serverRoot, "PalServer.exe"), "A");
        var serverB = await registryB.RegisterFromExeAsync(Path.Combine(serverRoot, "PalServer.exe"), "B");
        True(serverA.Id != serverB.Id, "independent state roots reused a server ID");
        Equal(serverA.Id, (await registryA.LoadAsync()).SelectedServerId!);
        Equal(serverB.Id, (await registryB.LoadAsync()).SelectedServerId!);
        True(!appA.ServerRegistryPath.Equals(appB.ServerRegistryPath, StringComparison.OrdinalIgnoreCase), "registry paths overlapped");
        var aState = ServerStatePaths.ForRegisteredServer(appA, serverA);
        var bState = ServerStatePaths.ForRegisteredServer(appB, serverB);
        await files.WriteJsonAsync(aState.RegistryPath, new SaveSlotRegistry());
        True(!File.Exists(bState.RegistryPath), "state A leaked into state B");
        var diagnostic = StartupDiagnosticsService.Describe(appA, serverA);
        True(diagnostic.Contains(appA.LocalStateRoot, StringComparison.Ordinal) &&
             diagnostic.Contains(appA.ServerRegistryPath, StringComparison.Ordinal) &&
             diagnostic.Contains(aState.StateRoot, StringComparison.Ordinal) &&
             diagnostic.Contains(serverA.Id, StringComparison.Ordinal), "startup diagnostics omitted state identity");
        True(!diagnostic.Contains(appB.LocalStateRoot, StringComparison.Ordinal), "startup diagnostics crossed state roots");
    });

    internal static Task RegistryFlowAsync() => InTempAsync(async root =>
    {
        var app = new AppPaths(Path.Combine(root, "App"), Path.Combine(root, "LocalState"));
        var files = new SafeFileService(); var registry = new ServerRegistryService(app, files);
        Equal(0, (await registry.LoadAsync()).Servers.Count);
        var firstRoot = Path.Combine(root, "One"); FakeServer(firstRoot);
        var first = await registry.RegisterFromExeAsync(Path.Combine(firstRoot, "PalServer.exe"), "Office server");
        True(Directory.Exists(ServerStatePaths.ForRegisteredServer(app, first).StateRoot), "per-server state root not created");
        Equal(first.Id, (await registry.LoadAsync()).SelectedServerId!);
        var secondRoot = Path.Combine(root, "Two"); FakeServer(secondRoot);
        var second = await registry.RegisterFromExeAsync(Path.Combine(secondRoot, "PalServer.exe"), "Backup server");
        Equal(2, (await registry.LoadAsync()).Servers.Count);
        True(first.Id != second.Id, "server ID reused");
        await ThrowsAsync<InvalidOperationException>(() => registry.RegisterFromExeAsync(Path.Combine(secondRoot, "PalServer.exe"), "duplicate"));
        File.Delete(Path.Combine(firstRoot, "PalServer.exe"));
        var state = new ServerStateService(app, files);
        Equal(ServerStateKind.InvalidServerRoot, (await state.AssessAsync(first)).Kind);
        var relocatedRoot = Path.Combine(root, "Relocated"); FakeServer(relocatedRoot);
        var relocated = await registry.RelocateAsync(first.Id, Path.Combine(relocatedRoot, "PalServer.exe"));
        Equal(first.Id, relocated.Id);
        Equal(ServerStateKind.NeedsInitialization, (await state.AssessAsync(relocated)).Kind);
        await registry.RemoveRegistrationAsync(first.Id);
        True(Directory.Exists(ServerStatePaths.ForRegisteredServer(app, first).StateRoot), "removing registration deleted state");
    });

    internal static async Task CreateWorldRollbackRestoresBothAuthoritiesAsync()
    {
        foreach (var oldWorldAlreadyParked in new[] { false, true })
        {
            await InTempAsync(async root =>
            {
                var env = CreateEnvironment(root);
                const string oldUid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
                const string newUid = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
                var oldSlot = new SaveSlot
                {
                    Id = 0,
                    Tag = "old",
                    WorldGuid = oldUid,
                    ParkedFolder = SaveSlotService.NewParkedFolderName(0, "old")
                };
                var registry = new SaveSlotRegistry { ActiveSlotId = 0, NextSlotId = 1, Slots = [oldSlot] };
                CreateWorld(Path.Combine(env.Context.ServerPaths.ActivePath, oldUid), "old-world");
                Directory.CreateDirectory(env.Context.ServerPaths.ConfigRoot);
                await File.WriteAllTextAsync(env.Context.ServerPaths.SettingsPath, "runtime-original");
                await File.WriteAllTextAsync(env.Context.ServerPaths.UserSettingsPath, $"DedicatedServerName={oldUid}");
                await env.Slots.SaveAsync(registry);
                await WriteProfileAsync(env, oldSlot, oldUid);
                var originalBuildDocument = new BuildStateDocument();
                originalBuildDocument.Worlds[oldUid] = new WorldBuildState
                {
                    SlotId = 0,
                    WorldUid = oldUid,
                    LastSuccessfulBuild = "synthetic:old",
                    VerifiedUtc = DateTimeOffset.UtcNow
                };
                await env.Files.WriteJsonAsync(env.Context.StatePaths.BuildStatePath, originalBuildDocument);

                var originalRegistry = await File.ReadAllBytesAsync(env.Context.StatePaths.RegistryPath);
                var originalRuntime = await File.ReadAllBytesAsync(env.Context.ServerPaths.SettingsPath);
                var originalUser = await File.ReadAllBytesAsync(env.Context.ServerPaths.UserSettingsPath);
                var originalBuildState = await File.ReadAllBytesAsync(env.Context.StatePaths.BuildStatePath);
                var transactionOld = Path.Combine(env.Context.ServerPaths.SaveRoot, $".pal-new-old-{Guid.NewGuid():N}");
                var currentParked = Path.Combine(env.Context.ServerPaths.SaveRoot, oldSlot.ParkedFolder);

                Directory.Move(env.Context.ServerPaths.ActivePath, transactionOld);
                Directory.CreateDirectory(env.Context.ServerPaths.ActivePath);
                CreateWorld(Path.Combine(env.Context.ServerPaths.ActivePath, newUid), "generated-world");
                if (oldWorldAlreadyParked) Directory.Move(transactionOld, currentParked);

                var newSlot = new SaveSlot
                {
                    Id = 1,
                    Tag = "new",
                    WorldGuid = newUid,
                    ParkedFolder = SaveSlotService.NewParkedFolderName(1, "new")
                };
                await WriteProfileAsync(env, newSlot, newUid);
                registry.Slots.Add(newSlot);
                registry.ActiveSlotId = 1;
                registry.NextSlotId = 2;
                await env.Slots.SaveAsync(registry);
                await env.Slots.SetWorldGuidAsync(newUid);
                await File.WriteAllTextAsync(env.Context.ServerPaths.SettingsPath, "runtime-mutated");
                var mutatedBuildDocument = new BuildStateDocument();
                mutatedBuildDocument.Worlds[oldUid] = originalBuildDocument.Worlds[oldUid];
                mutatedBuildDocument.Worlds[newUid] = new WorldBuildState
                {
                    SlotId = 1,
                    WorldUid = newUid,
                    LastSuccessfulBuild = "synthetic:new",
                    VerifiedUtc = DateTimeOffset.UtcNow
                };
                await env.Files.WriteJsonAsync(env.Context.StatePaths.BuildStatePath, mutatedBuildDocument, keepPrevious: true);

                var journal = new OperationJournalService(env.Context, env.Files);
                await journal.WriteAsync(new PendingOperation
                {
                    Type = "CreateAndStart",
                    FromSlot = 0,
                    FromWorldUid = oldUid,
                    ToSlot = 1,
                    ToWorldUid = newUid
                }, "SyntheticFailure");

                using var http = new HttpClient(new SyntheticRest());
                var manager = env.Manager(http);
                var recovery = new List<Exception>();
                await manager.RecoverCreateAndStartAsync(
                    1, transactionOld, currentParked, originalRegistry, originalRuntime, originalUser, originalBuildState, recovery);

                if (recovery.Count != 0)
                    throw new AggregateException("Synthetic create-world recovery did not verify cleanly.", recovery);
                var restored = await env.Slots.LoadAsync();
                Equal(0, restored.ActiveSlotId);
                Equal(1, restored.Slots.Count);
                Equal(oldUid, restored.Slots.Single().WorldGuid);
                Equal("old-world", await File.ReadAllTextAsync(Path.Combine(env.Context.ServerPaths.ActivePath, oldUid, "Level.sav")));
                True(!Directory.Exists(currentParked), "old active world remained parked after recovery");
                True(!Directory.Exists(transactionOld), "temporary old-world authority remained after recovery");
                True(!File.Exists(env.Context.StatePaths.WorldProfilePath(1)), "failed new-world profile survived recovery");
                var restoredRegistryBytes = await File.ReadAllBytesAsync(env.Context.StatePaths.RegistryPath);
                var restoredRuntimeBytes = await File.ReadAllBytesAsync(env.Context.ServerPaths.SettingsPath);
                var restoredUserBytes = await File.ReadAllBytesAsync(env.Context.ServerPaths.UserSettingsPath);
                var restoredBuildStateBytes = await File.ReadAllBytesAsync(env.Context.StatePaths.BuildStatePath);
                True(originalRegistry.SequenceEqual(restoredRegistryBytes), "registry bytes were not restored");
                True(originalRuntime.SequenceEqual(restoredRuntimeBytes), "runtime INI bytes were not restored");
                True(originalUser.SequenceEqual(restoredUserBytes), "GameUserSettings.ini bytes were not restored");
                True(originalBuildState.SequenceEqual(restoredBuildStateBytes), "build-state bytes were not restored");
                await env.Identity.AuditOrThrowAsync(restored, checkInterruptedOperation: false);
                True(File.Exists(env.Context.StatePaths.PendingOperationPath), "recovery helper cleared transaction authority before caller completion");
                journal.Complete();
            });
        }
    }

    internal static Task PlayerRosterSnapshotAndShutdownPersistenceAsync() => InTempAsync(async root =>
    {
        var env = CreateEnvironment(root);
        const string uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var players = Path.Combine(env.Context.ServerPaths.ActivePath, uid, "Players");
        Directory.CreateDirectory(players);
        var roster = new PlayerRosterService(env.Context, env.Files);
        var started = DateTimeOffset.UtcNow.AddMinutes(-2);
        await roster.RefreshAsync(
            uid,
            players,
            [new RestPlayer("Tester", 42, 12, "player-1", "user-1", "account-1")],
            PlayerPresenceMode.OnlineSnapshot,
            started);

        var gate = GetRosterGate(roster);
        await gate.WaitAsync();
        try
        {
            var renderedAt = started.AddMinutes(5);
            var read = Task.Run(() => roster.GetCurrentSnapshot(renderedAt));
            var winner = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(1)));
            True(ReferenceEquals(winner, read), "GetCurrentSnapshot blocked on the async refresh gate");
            var snapshot = await read;
            Equal(1, snapshot.OnlineCount);
            Equal("5 分钟", snapshot.Players.Single().OnlineDuration);
        }
        finally
        {
            gate.Release();
        }

        var dispose = Task.Run(roster.Dispose);
        await dispose.WaitAsync(TimeSpan.FromSeconds(2));
        var activityBytes = await File.ReadAllBytesAsync(env.Context.StatePaths.PlayerActivityPath);
        var activity = JsonSerializer.Deserialize<PlayerActivityDocument>(activityBytes)
            ?? throw new InvalidOperationException("PlayerActivity.json was empty after shutdown persistence.");
        var record = activity.Worlds[uid].Players["PLAYER-1"];
        True(record.LastLeftUtc is not null, "Dispose no longer persisted the tracked session end.");
    });

    internal static SemaphoreSlim GetRosterGate(PlayerRosterService roster) =>
        (SemaphoreSlim)(typeof(PlayerRosterService).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(roster)
            ?? throw new InvalidOperationException("PlayerRosterService gate field was not found."));
}
