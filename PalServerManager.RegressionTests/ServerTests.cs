using System.Reflection;
using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

internal static partial class RegressionCases
{
    internal static Task KeepAwakeLifetimeAsync()
    {
        var requests = new List<MemoryStream>();
        var fail = true;
        KeepAwakeService Create() => new(() =>
        {
            if (fail) throw new InvalidOperationException("simulated power API failure");
            var request = new MemoryStream();
            requests.Add(request);
            return request;
        });

        using var manager = Create();
        manager.SetRunning(false);
        Throws<InvalidOperationException>(() => manager.SetRunning(true));
        True(!manager.IsProtectionActive, "failed request reported active");
        fail = false;
        manager.SetRunning(true);
        manager.SetRunning(true);
        Equal(1, requests.Count);
        True(manager.IsProtectionActive && requests[0].CanRead, "missing protection");
        manager.SetRunning(false);
        True(!manager.IsProtectionActive && !requests[0].CanRead, "stopped server kept request");
        manager.SetRunning(true);
        manager.Dispose();
        manager.SetRunning(true);
        Equal(2, requests.Count);
        True(!requests[1].CanRead && !manager.IsProtectionActive, "late refresh revived disposed protection");
        using var reopened = Create();
        reopened.SetRunning(true);
        Equal(3, requests.Count);
        True(reopened.IsProtectionActive, "reattach did not acquire fresh request");
        return Task.CompletedTask;
    }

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
        timer.Schedule(now.AddSeconds(90), now);
        True(timer.TakeWarning(now) == null, "obsolete countdown announced");
        Equal(60, timer.TakeWarning(now.AddSeconds(30))!.Value);
        True(timer.TakeWarning(now.AddSeconds(31)) == null, "countdown repeated");
        Equal(7, timer.TakeWarning(now.AddSeconds(83))!.Value);
        timer.Schedule(now.AddSeconds(700), now);
        Equal(9, timer.TakeWarning(now.AddSeconds(691))!.Value);
        True(timer.TakeWarning(now.AddSeconds(700)) == null, "overdue countdown");
        timer.Schedule(null);
        timer.Observe(now.AddSeconds(40), 0, duration);
        Equal(now.AddSeconds(100), timer.IdleDeadline!.Value);
        return Task.CompletedTask;
    }

    internal static async Task WindowsShutdownAsync()
    {
        var calls = new List<string>();
        int code = 1190;
        var power = new PowerService(args => { calls.Add(args); return Task.FromResult(code); });
        await ThrowsAsync<InvalidOperationException>(power.ScheduleShutdownAsync);
        Equal(0, power.SecondsRemaining);
        await ThrowsAsync<InvalidOperationException>(power.CancelShutdownAsync);
        Equal(1, calls.Count);
        code = 0;
        await power.ScheduleShutdownAsync();
        True(power.SecondsRemaining is > 0 and <= 30 && calls.Last().StartsWith("/s /t 30 "), "missing Windows countdown");
        code = 5;
        await ThrowsAsync<InvalidOperationException>(power.CancelShutdownAsync);
        True(power.SecondsRemaining > 0, "cancel failure cleared countdown");
        code = 0;
        await power.CancelShutdownAsync();
        Equal("/a", calls.Last());
        Equal(0, power.SecondsRemaining);
        await ThrowsAsync<InvalidOperationException>(power.CancelShutdownAsync);
    }

    internal static Task MonitorSamplesAsync()
    {
        var monitor = new ServerMonitor();
        var start = DateTimeOffset.UnixEpoch;
        var sample = new ServerProcessSnapshot(true, [33], 1, 0, start);
        True(monitor.SampleCpu(sample, start) is null, "first CPU sample has no baseline");
        var next = sample with { TotalCpuSeconds = 1 + Environment.ProcessorCount * 5 };
        Equal(50d, monitor.SampleCpu(next, start.AddSeconds(10))!.Value);
        monitor.Succeeded(RestEndpoint.Info);
        monitor.Failed(RestEndpoint.Players);
        monitor.Failed(RestEndpoint.Players);
        True(monitor.Degraded && monitor.Connected && !monitor.IdentityFailed, "independent REST endpoint states");
        monitor.Succeeded(RestEndpoint.Players);
        True(!monitor.Degraded, "failure counter did not reset");
        True(monitor.SampleCpu(next with { StartedAt = start.AddSeconds(11) }, start.AddSeconds(20)) is null &&
            !monitor.Connected, "server restart reused old samples");
        return Task.CompletedTask;
    }

    internal static Task SharedServerOperationsAsync() => InTempAsync(async root =>
    {
        var f = await CreateDeleteFixtureAsync(root);
        var env = f.Env;
        using var http = new HttpClient(new SyntheticRest());
        var manager = env.Manager(http);
        var coordinator = ServerOperations.For(env.Context with { });
        await manager.RunExclusiveAsync("test", async ct =>
        {
            True(coordinator.IsBusy, "same installation used a different coordinator");
            await ThrowsAsync<InvalidOperationException>(() => CreateDeletion(f).DeleteAsync(1, f.ParkedUid));
            await ThrowsAsync<InvalidOperationException>(() => env.Backups.RemoveBatchAsync([]));
            await ThrowsAsync<InvalidOperationException>(() => env.Manager(http).RunExclusiveAsync("duplicate", _ => Task.CompletedTask));
            var other = CreateEnvironment(Path.Combine(root, "independent"));
            await other.Manager(http).RunExclusiveAsync("other", _ => Task.CompletedTask);
        });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = coordinator.MaintainAsync(() => release.Task);
        using var cancel = new CancellationTokenSource();
        var pending = coordinator.RunAsync(() => Task.CompletedTask, cancel.Token);
        True(!pending.IsCompleted, "operation overlapped cleanup");
        cancel.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => pending);
        release.SetResult();
        await cleanup;
        await coordinator.RunAsync(() => Task.CompletedTask);
        True(!manager.IsBusy && Directory.Exists(f.ParkedPath), "failed operation retained gate or touched world");
    });

    internal static async Task RecoveryOwnershipAsync()
    {
        var paths = new ServerPaths(Path.GetFullPath("synthetic-server"));
        True(ServerProcessService.IsServerExecutable(paths, paths.ShippingCmdExe), "shipping executable excluded");
        True(!ServerProcessService.IsServerExecutable(paths, Path.Combine(paths.ServerRoot, "other", "PalServer.exe")), "unrelated executable accepted");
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
        var rest = new PalRestApiService(paths, http, (_, _) => { });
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
        await ThrowsAsync<InvalidOperationException>(() => rest.RequireWorldAsync(new string('B', 32), default));
        if (OperatingSystem.IsWindows())
        {
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            Equal(Environment.ProcessId, RestListener.Owners(port).Single());
        }
        RestListener.RequireUniqueOwner([42], [42, 43]);
        foreach (int[] owners in new int[][] { [], [41], [41, 42] })
            await ThrowsAsync<IOException>(() => new PalRestApiService(paths, http,
                (_, _) => RestListener.RequireUniqueOwner(owners, [42])).GetInfoAsync());
        await ThrowsAsync<OperationCanceledException>(() => rest.GetInfoAsync(new CancellationToken(true)));
    });

    private const string WorldSection = "[/Script/Pal.PalGameWorldSettings]\r\n";

    internal static Task LaunchOptionsAsync() => InTempAsync(async root =>
    {
        var fixture = await CreateRestoreFixtureAsync(root);
        var env = fixture.Env;
        var context = env.Context;
        Directory.CreateDirectory(context.ServerPaths.ConfigRoot);
        await File.WriteAllTextAsync(context.ServerPaths.UserSettingsPath, $"DedicatedServerName={fixture.Registry.Slots[0].WorldGuid}");
        const string validIni = WorldSection + """OptionSettings=(RESTAPIEnabled=True,AdminPassword="synthetic",RESTAPIPort=8212)""";
        await File.WriteAllTextAsync(context.ServerPaths.SettingsPath, validIni);
        var option = Path.Combine(fixture.World, "WorldOption.sav");
        await File.WriteAllTextAsync(option, "original");
        using var http = new HttpClient(new SyntheticRest());
        var manager = env.Manager(http);
        manager.Launcher.ResolveWorldOptionAsync = _ => Task.FromResult(WorldOptionDecision.BackupAndDisable);
        manager.Launcher.ResolveUpdateProtectionAsync = (_, _, _) => Task.FromResult(UpdateProtectionDecision.Cancel);
        await ThrowsAsync<OperationCanceledException>(() => manager.StartActiveAsync());
        Equal("original", await File.ReadAllTextAsync(option));
        // Change the INI during the version prompt to force a profile-application
        // failure after the rename, without starting a real server process.
        manager.Launcher.ResolveUpdateProtectionAsync = async (_, _, _) =>
        {
            await File.WriteAllTextAsync(context.ServerPaths.SettingsPath, "invalid");
            return UpdateProtectionDecision.StartOnly;
        };
        await ThrowsAsync<InvalidOperationException>(() => manager.StartActiveAsync());
        Equal("original", await File.ReadAllTextAsync(option));
        True(!File.Exists(context.StatePaths.PendingOperationPath), "clean rollback left journal");
    });

    internal static Task StartupConfigurationAsync() => InTempAsync(async root =>
    {
        var fixture = await CreateRestoreFixtureAsync(root);
        var env = fixture.Env;
        var paths = env.Context.ServerPaths;
        Directory.CreateDirectory(paths.ConfigRoot);
        await File.WriteAllTextAsync(paths.UserSettingsPath, $"DedicatedServerName={fixture.Registry.Slots[0].WorldGuid}");
        using var http = new HttpClient(new SyntheticRest());
        var manager = env.Manager(http);
        var missing = await manager.CheckStartupConfigurationAsync();
        True(missing.Issues.Any(x => x.Contains("PalWorldSettings.ini", StringComparison.Ordinal)), "missing settings not reported");
        await File.WriteAllTextAsync(paths.SettingsPath, WorldSection + """OptionSettings=(RESTAPIEnabled=False,AdminPassword=" ",RESTAPIPort=65536)""");
        var invalid = await manager.CheckStartupConfigurationAsync();
        Equal(3, invalid.Issues.Count);
        True(invalid.RestPort is null, "invalid port unexpectedly usable");
        await ThrowsAsync<InvalidOperationException>(() => manager.StartActiveAsync());
        await ThrowsAsync<InvalidOperationException>(() => manager.RestartAsync());
        await ThrowsAsync<InvalidOperationException>(() => manager.CreateAndStartAsync("new", new(NewWorldSettingsMode.CopyCurrent)));
        True(!File.Exists(env.Context.StatePaths.PendingOperationPath), "invalid configuration entered a world transaction");
        Equal("live", await File.ReadAllTextAsync(Path.Combine(fixture.World, "Level.sav")));

        const string secret = "synthetic-marker-not-for-output";
        await File.WriteAllTextAsync(paths.SettingsPath, $"OptionSettings=({secret})");
        var malformed = await manager.CheckStartupConfigurationAsync();
        True(!string.Join(" ", malformed.Issues).Contains(secret, StringComparison.Ordinal), "raw INI contents leaked in report");
        await File.WriteAllTextAsync(paths.SettingsPath, WorldSection + $$"""OptionSettings=(RESTAPIEnabled=True,AdminPassword="{{secret}}")""");
        var ready = await manager.CheckStartupConfigurationAsync();
        True(ready.Passed, "valid configuration did not pass");
        var options = Path.Combine(paths.ServerRoot, ".pal-manager-launch.txt");
        await File.WriteAllTextAsync(options, "-port=0");
        True(await manager.CheckStartupConfigurationAsync() is { Passed: false, InvalidArguments: true }, "missing launch repair action");
        True(!(await ServerConfigurationService.InspectSetupAsync(paths)).Passed, "setup ignored invalid arguments");
        await ThrowsAsync<InvalidOperationException>(() => ServerConfigurationService.RequireLaunchConfigurationAsync(paths, default));
        File.Delete(options);
        var pending = Path.Combine(paths.ServerRoot, ".pal-manager-steamcmd.pending");
        File.WriteAllText(pending, "pending");
        True(await manager.CheckStartupConfigurationAsync() is { Passed: false, UpdatePending: true }, "missing update repair action");
        File.Delete(pending);
        Equal(8212, ready.RestPort!.Value);
        True(ready.ConnectionStatus.Contains("尚未验证", StringComparison.Ordinal), "static check implied a live connection");
        var handler = new SyntheticRest { Payload = $$"""{"worldguid":"{{fixture.Registry.Slots[0].WorldGuid}}"}""" };
        using var restHttp = new HttpClient(handler);
        var rest = new PalRestApiService(env.Context, restHttp, (_, _) => { });
        var verified = await ServerConfigurationService.VerifyRunningAsync(ready, rest, fixture.Registry.Slots[0].WorldGuid, default);
        True(verified.ConnectionStatus.StartsWith("已验证", StringComparison.Ordinal), "valid REST was not verified");
        var mismatch = await ServerConfigurationService.VerifyRunningAsync(ready, rest, new string('F', 32), default);
        True(!mismatch.Passed && mismatch.ConnectionStatus.Contains("不一致", StringComparison.Ordinal), "wrong world's REST result was treated as verified");
    });

    internal static Task RepairConfigurationAsync() => InTempAsync(async root =>
    {
        var fixture = await CreateRestoreFixtureAsync(root);
        var paths = fixture.Env.Context.ServerPaths;
        Directory.CreateDirectory(paths.ConfigRoot);
        await File.WriteAllTextAsync(paths.UserSettingsPath, $"DedicatedServerName={fixture.Registry.Slots[0].WorldGuid}");
        using var http = new HttpClient(new SyntheticRest());
        var manager = fixture.Env.Manager(http);
        const string valid = "OptionSettings=(RESTAPIEnabled=True,AdminPassword=\"test\")";
        foreach (var ambiguous in new[] { valid, "[Other]\n" + valid, WorldSection + ";" + valid,
            WorldSection + valid + "\n" + valid, WorldSection + "OptionSettings=(AdminPassword=\"a\",adminpassword=\"b\")",
            WorldSection + "OptionSettings=(RESTAPIEnabled=True AdminPassword=\"a\")" })
        {
            await File.WriteAllTextAsync(paths.SettingsPath, ambiguous);
            var blocked = await manager.CheckStartupConfigurationAsync();
            True(!blocked.Passed && !blocked.CanRepair, "ambiguous INI accepted");
        }

        const string prefix = "; " + valid + "\r\n" + WorldSection + "OptionSettings = ( Name = \"x,y\",Nested=(A=1,B=2),";
        await File.WriteAllTextAsync(paths.SettingsPath, prefix + "RESTAPIEnabled=False,RESTAPIPort=9001)\r\n", System.Text.Encoding.UTF8);
        var check = await ServerConfigurationService.InspectSetupAsync(paths);
        Equal(9001, check.RestPort!.Value);
        await ThrowsAsync<InvalidOperationException>(() => manager.RepairConfigurationAsync(check, 9001, ""));
        await ThrowsAsync<InvalidOperationException>(() => manager.RepairConfigurationAsync(check, 0, "x"));
        const string secret = "test,\"quoted\"\\secret";
        await ServerConfigurationService.RepairSetupAsync(paths, check, 9001, secret);
        var ready = await manager.CheckStartupConfigurationAsync();
        True(ready.Passed && ready.HasPassword && !ready.ToString().Contains(secret), "repair failed or exposed password");
        await manager.RepairConfigurationAsync(ready, 9002, "");
        var bytes = await File.ReadAllBytesAsync(paths.SettingsPath);
        True(bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble), "lost BOM");
        var content = await File.ReadAllTextAsync(paths.SettingsPath);
        True(content.StartsWith(prefix) && content.EndsWith(")\r\n"), "unrelated content changed");
        Equal(secret, PalRestApiService.ReadPassword(PalWorldIniDocument.Parse(content))!);
        Equal(2, Directory.GetFiles(paths.ConfigRoot).Length);
        await ThrowsAsync<InvalidOperationException>(() => manager.RepairConfigurationAsync(ready, 9003, ""));
        Equal(content, await File.ReadAllTextAsync(paths.SettingsPath));
        var current = await manager.CheckStartupConfigurationAsync();
        var slot = fixture.Registry.Slots[0];
        var editor = fixture.Env.WorldSettings;
        await File.WriteAllTextAsync(paths.SettingsPath, WorldSection +
            """OptionSettings=(ServerName="Local",ServerDescription="",ServerPassword="",ServerPlayerMaxNum=8,CrossplayPlatforms=(Steam),bIsShowJoinLeftMessage=True,bAllowClientMod=False,bIsUseBackupSaveData=True)""");
        var session = await editor.LoadEditorSessionAsync(slot);
        await File.AppendAllTextAsync(paths.SettingsPath, "\r\n; external edit");
        await ThrowsAsync<InvalidOperationException>(() => editor.SaveEditorResultAsync(slot, session,
            new WorldSettingsEditorResult(session.ProfileValues, session.GlobalValues, false)));
        True((await File.ReadAllTextAsync(paths.SettingsPath)).EndsWith("; external edit"), "external edit lost");
        await File.WriteAllTextAsync(paths.SettingsPath, content);
        await File.WriteAllTextAsync(paths.UserSettingsPath, "DedicatedServerName=" + new string('F', 32));
        var mismatch = await manager.CheckStartupConfigurationAsync();
        await File.AppendAllTextAsync(paths.UserSettingsPath, "\r\nDedicatedServerName=");
        await ThrowsAsync<InvalidOperationException>(() => fixture.Env.Slots.GetWorldGuidAsync());
        await ThrowsAsync<InvalidOperationException>(() => fixture.Env.Slots.SetWorldGuidAsync(new string('A', 32)));
        True(!(await ServerConfigurationService.InspectSetupAsync(paths)).CanRepair, "setup ignored conflicting world");
        True(!mismatch.Passed && !mismatch.CanRepair, "offline UID conflict ignored");
        await ThrowsAsync<InvalidOperationException>(() => manager.RepairConfigurationAsync(current, 9003, ""));
        Equal(content, await File.ReadAllTextAsync(paths.SettingsPath));
        foreach (var encoding in new[] { System.Text.Encoding.UTF8, System.Text.Encoding.Unicode })
        {
            const string header = "; 保留注释\r\nDedicatedServerName=";
            await File.WriteAllTextAsync(paths.UserSettingsPath, header + new string('F', 32), encoding);
            await fixture.Env.Slots.SetWorldGuidAsync(slot.WorldGuid);
            var actual = await File.ReadAllBytesAsync(paths.UserSettingsPath);
            True(actual.SequenceEqual(encoding.GetPreamble().Concat(encoding.GetBytes(header + slot.WorldGuid))), "INI encoding changed");
        }
        await File.WriteAllTextAsync(paths.SettingsPath, content, System.Text.Encoding.UTF8);
        var ini = await PalWorldIniDocument.LoadAsync(paths.SettingsPath);
        await ini.WriteAtomicAsync(paths.SettingsPath);
        True((await File.ReadAllBytesAsync(paths.SettingsPath)).SequenceEqual(
            System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(content))), "world INI lost BOM");
        await ServerConfigurationService.RequireLaunchConfigurationAsync(paths, default);
        await File.WriteAllTextAsync(Path.Combine(paths.ServerRoot, ".pal-manager-launch.txt"), "-port=0");
        await ThrowsAsync<InvalidOperationException>(() => ServerConfigurationService.RequireLaunchConfigurationAsync(paths, default));
    });

    internal static Task JsonCompatibilityAsync()
    {
        var legacy = new JsonSerializerOptions { WriteIndented = true };
        var profile = new WorldSettingsProfile
        {
            WorldGuid = new string('A', 32), Tag = "世界 <A>", UpdatedAtUtc = DateTimeOffset.UnixEpoch,
            Values = new() { ["ServerName"] = "游戏", ["ExpRate"] = "1.000000" }
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(profile, legacy);
        True(bytes.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(profile, ManagerJson.Default.WorldSettingsProfile)),
            "legacy world profile hash input changed");
        var registry = new ServerRegistryDocument { Servers = [new RegisteredServer("a", "世界", "synthetic")] };
        var camel = new JsonSerializerOptions(legacy) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        Equal(JsonSerializer.Serialize(registry, camel), JsonSerializer.Serialize(registry, ManagerJson.Registry.ServerRegistryDocument));
        Equal(JsonSerializer.Serialize(new { waittime = 10, message = "保存" }),
            JsonSerializer.Serialize(new ShutdownBody(10, "保存"), ManagerJson.Rest.ShutdownBody));
        Equal(JsonSerializer.Serialize(new { message = "保存" }),
            JsonSerializer.Serialize(new AnnouncementBody("保存"), ManagerJson.Rest.AnnouncementBody));
        return Task.CompletedTask;
    }

    internal static Task AtomicJsonAsync() => InTempAsync(async root =>
    {
        Throws<InvalidOperationException>(() => PathSafety.RequireChildName(".."));
        Throws<InvalidOperationException>(() => PathSafety.RequireInside(root, root + Path.DirectorySeparatorChar));
        True(!PathSafety.Overlaps(Path.Combine(root, "game"), Path.Combine(root, "game2")), "prefix collision");
        var service = new SafeFileService(); var path = Path.Combine(root, "state.json");
        await service.WriteJsonAsync(path, JsonSerializer.SerializeToElement(new { value = 1 }));
        Equal(1, JsonDocument.Parse(await File.ReadAllTextAsync(path)).RootElement.GetProperty("value").GetInt32());
        await File.WriteAllTextAsync(path, "{broken");
        await service.WriteJsonAsync(path, JsonSerializer.SerializeToElement(new { value = 2 }), keepPrevious: true);
        Equal(2, JsonDocument.Parse(await File.ReadAllTextAsync(path)).RootElement.GetProperty("value").GetInt32());
        await File.WriteAllTextAsync(Path.Combine(root, ".state.json.tmp-1-stale"), "stale");
        await Task.WhenAll(Enumerable.Range(3, 25).Select(value => service.WriteJsonAsync(path, JsonSerializer.SerializeToElement(new { value }))));
        _ = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        True(!Directory.EnumerateFiles(root, ".state.json.tmp-*").Any(), "stale temp remains");

        var profilePath = Path.Combine(root, "profile.json");
        await service.WriteJsonAsync(profilePath, JsonSerializer.SerializeToElement(new { value = "first" }), createOnly: true);
        await ThrowsAsync<IOException>(() => service.WriteJsonAsync(profilePath, JsonSerializer.SerializeToElement(new { value = "second" }), createOnly: true));
        using var destination = JsonDocument.Parse(await File.ReadAllTextAsync(profilePath));
        Equal("first", destination.RootElement.GetProperty("value").GetString()!);
        await service.WriteJsonAsync(profilePath, JsonSerializer.SerializeToElement(new { value = "third" }));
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
        var exe = Path.Combine(serverRoot, "PalServer.exe");
        var paths = new ServerPaths(serverRoot);
        const string wrongUid = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
        await File.WriteAllTextAsync(paths.UserSettingsPath, $"DedicatedServerName={wrongUid}");
        var before = SnapshotFiles(serverRoot);
        var blocked = await setup.CheckAttachAsync(exe);
        True(!blocked.CanAttach, "mismatched UID passed preflight");
        Equal(uid, blocked.ExpectedWorldUid!);
        Equal(wrongUid, blocked.ConfiguredWorldUid!);
        await ThrowsAsync<InvalidOperationException>(() => setup.RegisterAndAttachAsync(exe, "synthetic"));
        EqualFileSnapshots(before, SnapshotFiles(serverRoot));
        True(!File.Exists(app.ServerRegistryPath), "preflight failure created a registry");
        await File.WriteAllTextAsync(paths.UserSettingsPath, $"DedicatedServerName={uid}");
        var leftover = Path.Combine(paths.SaveRoot, ".pal-incomplete");
        Directory.CreateDirectory(leftover);
        True(!(await setup.CheckAttachAsync(exe)).CanAttach, "transaction residue passed preflight");
        Directory.Delete(leftover);
        True((await setup.CheckAttachAsync(exe)).CanAttach, "valid world rejected by preflight");
        var registered = await setup.RegisterAndAttachAsync(exe, "synthetic");
        Equal(registered.Id, (await registry.LoadAsync()).Servers.Single().Id);
        Equal(ServerStateKind.Ready, (await state.AssessAsync(registered)).Kind);
    });

    internal static Task ActiveRelocationAsync() => InTempAsync(async root =>
    {
        const string uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        const string wrongUid = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
        var app = AppPaths.ForExplicitRoots(Path.Combine(root, "App"), Path.Combine(root, "State"));
        var files = new SafeFileService();
        var registry = new ServerRegistryService(app, files);
        var state = new ServerStateService(app, files);
        var oldRoot = Path.Combine(root, "Old");
        var newRoot = Path.Combine(root, "New");
        FakeServer(oldRoot);
        FakeServer(newRoot);
        await WriteSyntheticIniAsync(oldRoot);
        await WriteSyntheticIniAsync(newRoot);
        CreateWorld(Path.Combine(new ServerPaths(oldRoot).ActivePath, uid));
        var registered = await new FirstRunServerSetupService(registry, state)
            .RegisterAndAttachAsync(Path.Combine(oldRoot, "PalServer.exe"), "relocate");
        var newPaths = new ServerPaths(newRoot);
        CreateWorld(Path.Combine(newPaths.ActivePath, uid));
        await File.WriteAllTextAsync(newPaths.UserSettingsPath, $"DedicatedServerName={wrongUid}");
        var exe = Path.Combine(newRoot, "PalServer.exe");
        await ThrowsAsync<InvalidOperationException>(() => registry.RelocateAsync(registered.Id, exe));
        Equal(oldRoot, (await registry.LoadAsync()).Servers.Single().ServerRoot);
        await File.WriteAllTextAsync(newPaths.UserSettingsPath, $"DedicatedServerName={uid}");
        var transaction = Path.Combine(new ServerPaths(oldRoot).SaveRoot, ".pal-pending");
        Directory.CreateDirectory(transaction);
        await ThrowsAsync<InvalidOperationException>(() => registry.RelocateAsync(registered.Id, exe));
        Directory.Delete(transaction);
        var context = PalContext.ForRegisteredServer(app, registered);
        var settings = new WorldSettingsService(context, new LoggingService(context), files);
        var profile = await settings.LoadProfileAsync(0, uid);
        profile.SchemaVersion = 2;
        profile.Values.Remove("AutoSaveSpan");
        var profilePath = settings.GetProfilePath(0);
        await files.WriteJsonAsync(profilePath, profile);
        var original = await File.ReadAllTextAsync(profilePath);
        Directory.Move(oldRoot, oldRoot + "-offline");
        profile.Values.Remove("DayTimeSpeedRate");
        await files.WriteJsonAsync(profilePath, profile);
        await ThrowsAsync<InvalidOperationException>(() => registry.RelocateAsync(registered.Id, exe));
        Equal(oldRoot, (await registry.LoadAsync()).Servers.Single().ServerRoot);
        await File.WriteAllTextAsync(profilePath, original);
        var before = SnapshotFiles(newRoot);
        var moved = await registry.RelocateAsync(registered.Id, exe);
        Equal(registered.Id, moved.Id);
        Equal(newRoot, (await registry.LoadAsync()).Servers.Single().ServerRoot);
        Equal(ServerStateKind.Ready, (await state.AssessAsync(moved)).Kind);
        EqualFileSnapshots(before, SnapshotFiles(newRoot));
        Equal(original, await File.ReadAllTextAsync(profilePath));
        var updated = PalContext.ForRegisteredServer(app, moved);
        var log = new LoggingService(updated);
        var slots = new SaveSlotService(updated, new ServerProcessService(updated, log), log, files);
        var relocated = new WorldSettingsService(updated, log, files);
        await relocated.InitializeAsync(await slots.LoadAsync());
        Equal(WorldSettingsService.CurrentProfileSchema, (await relocated.LoadProfileAsync(0, uid)).SchemaVersion);
        File.Delete(app.ServerRegistryPath);
        await ThrowsAsync<InvalidOperationException>(() => registry.LoadAsync());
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
                await manager.Launcher.RecoverCreateAndStartAsync(
                    1, transactionOld, currentParked, originalRegistry, originalRuntime, originalUser, originalBuildState,
                    recovery, createdProfile: oldWorldAlreadyParked);

                if (recovery.Count != 0)
                    throw new AggregateException("Synthetic create-world recovery did not verify cleanly.", recovery);
                var restored = await env.Slots.LoadAsync();
                Equal(0, restored.ActiveSlotId);
                Equal(1, restored.Slots.Count);
                Equal(oldUid, restored.Slots.Single().WorldGuid);
                Equal("old-world", await File.ReadAllTextAsync(Path.Combine(env.Context.ServerPaths.ActivePath, oldUid, "Level.sav")));
                True(!Directory.Exists(currentParked), "old active world remained parked after recovery");
                True(!Directory.Exists(transactionOld), "temporary old-world authority remained after recovery");
                Equal(!oldWorldAlreadyParked, File.Exists(env.Context.StatePaths.WorldProfilePath(1)));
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
