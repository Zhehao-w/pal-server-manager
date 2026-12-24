using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

internal static partial class RegressionCases
{
    internal static Task SteamCmdProviderAsync() => InTempAsync(async root =>
    {
        Equal("12345", SteamManifest.ParsePublicBuild("""
            Steam Console Client
            "2394010"
            {
                "depots" {
                    "branches" {
                        "private" { "buildid" "9876" }
                        "public" { "buildid" "12345" }
                    }
                }
            }
            """)!);
        True(SteamManifest.ParsePublicBuild("""
            "2394010" { "depots" { "branches" { "other" { "buildid" "9876" } } } }
            """) is null, "private branch was treated as public");
        var command = Path.Combine(root, "SteamCMD with spaces");
        var server = Path.Combine(root, "game");
        FakeServer(server);
        var provider = new SteamCmdProvider();
        await ThrowsAsync<ArgumentException>(() => provider.InstallOrUpdatePalServerAsync(server, Path.Combine(server, "child")));
        await ThrowsAsync<InvalidOperationException>(() => provider.InstallOrUpdatePalServerAsync(command, server));
        True(!Directory.Exists(command), "nonempty target started SteamCMD bootstrap");
        var paths = new ServerPaths(server);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.ShippingExe)!);
        await File.WriteAllTextAsync(paths.ShippingExe, "synthetic executable");
        await File.WriteAllTextAsync(Path.Combine(server, ".pal-manager-steamcmd"), command);
        var manifestDir = Path.Combine(server, "steamapps");
        Directory.CreateDirectory(manifestDir);
        await File.WriteAllTextAsync(Path.Combine(manifestDir, "appmanifest_2394010.acf"),
            """
            "AppState" { "appid" "2394010" "StateFlags" "4" "buildid" "12345" }
            """);
        Equal("12345", provider.InspectInstallation(server).BuildId);
        var context = PalContext.ForRegisteredServer(new AppPaths(root, Path.Combine(root, "State")), RegisteredServer.Create("synthetic", server));
        var builds = new PalServerBuildService(context, new SafeFileService());
        var initial = await builds.GetCurrentBuildAsync();
        var manifest = Path.Combine(manifestDir, "appmanifest_2394010.acf");
        await File.WriteAllTextAsync(manifest, (await File.ReadAllTextAsync(manifest)).Replace("12345", "12346"));
        True(initial != await builds.GetCurrentBuildAsync(), "SteamCMD content-only update missed");
        True((await provider.CheckForUpdateAsync(command, server)).UpdateAvailable is null, "missing SteamCMD reported a known update");
        await File.WriteAllTextAsync(manifest, (await File.ReadAllTextAsync(manifest)).Replace("\"4\"", "\"6\""));
        Throws<InvalidOperationException>(() => provider.InspectInstallation(server));
        Equal("12346", SteamManifest.ReadManifest(manifest, desktop: true));
        await File.WriteAllTextAsync(manifest, (await File.ReadAllTextAsync(manifest)).Replace("\"6\"", "\"2\""));
        Throws<InvalidOperationException>(() => SteamManifest.ReadManifest(manifest, desktop: true));
    });
    internal static Task SteamCmdInstallLifecycleAsync() => InTempAsync(async root =>
    {
        var manager = Path.Combine(root, "Manager");
        var tools = Path.Combine(manager, "Steam CMD");
        var game = Path.Combine(root, "test server");
        var paths = new ServerPaths(game);
        Directory.CreateDirectory(tools);
        await File.WriteAllTextAsync(Path.Combine(tools, "steamcmd.exe"), "synthetic stub; never executed");
        var incomingBuild = "100";
        var publicBuild = "101";
        string[] lastArgs = [];
        var provider = new SteamCmdProvider(manager, async (command, arguments, _, ct) =>
        {
            Equal(tools, command);
            lastArgs = arguments.ToArray();
            if (lastArgs.Contains("+app_info_print"))
                return "\"2394010\" { \"depots\" { \"branches\" { \"public\" { \"buildid\" \"" + publicBuild + "\" } } } }";
            Equal(game, lastArgs[1]);
            True(SteamCmdProvider.IsUpdatePending(game), "operation had no persisted incomplete marker before download");
            Directory.CreateDirectory(Path.GetDirectoryName(paths.ShippingCmdExe)!);
            await File.WriteAllTextAsync(paths.ServerExe, "launcher", ct);
            await File.WriteAllTextAsync(paths.ShippingCmdExe, "shipping", ct);
            var manifestRoot = Path.Combine(game, "steamapps");
            Directory.CreateDirectory(manifestRoot);
            await File.WriteAllTextAsync(Path.Combine(manifestRoot, "appmanifest_2394010.acf"),
                "\"AppState\" { \"appid\" \"2394010\" \"StateFlags\" \"4\" \"buildid\" \"" + incomingBuild + "\" }", ct);
            return "Success! App '2394010' fully installed.";
        });
        var app = AppPaths.ForExplicitRoots(manager, Path.Combine(root, "state"));
        var installer = new SteamInstallationService(app, new ServerRegistryService(app, new SafeFileService()), provider);
        var progress = new Progress<string>();
        await ThrowsAsync<InvalidOperationException>(() => installer.InstallAsync(tools, app.LocalStateRoot, "", null, false, null, progress, default));
        Equal("100", (await installer.InstallAsync(tools, game, "", null, false, null, progress, default)).BuildId);
        True(lastArgs.Contains("validate"), "initial install omitted validation");
        True(!SteamCmdProvider.IsUpdatePending(game), "verified install left a pending marker");
        Equal(tools, provider.GetSteamCmdRoot(game)!);
        True(!new SteamCmdProvider().IsApproved(game, tools), "game marker alone approved automatic execution");
        var moved = Path.Combine(root, "New Manager");
        Directory.Move(manager, moved);
        tools = Path.Combine(moved, "Steam CMD");
        var movedProvider = new SteamCmdProvider(moved, (_, _, _, _) => throw new Exception("unexpected execution"));
        Equal(tools, movedProvider.GetSteamCmdRoot(game)!);
        Directory.CreateDirectory(Path.Combine(tools, "steamapps"));
        await File.WriteAllTextAsync(Path.Combine(tools, "steamapps", "libraryfolders.vdf"), "synthetic");
        Equal(tools, movedProvider.GetSteamCmdRoot(game)!);
        Directory.Move(moved, manager);
        tools = Path.Combine(manager, "Steam CMD");
        True(Directory.Exists(paths.SavedRoot), "new server did not expose an empty Saved directory for setup");
        True((await provider.CheckForUpdateAsync(tools, game)).UpdateAvailable == true, "newer public build was not reported");
        publicBuild = "99";
        True((await provider.CheckForUpdateAsync(tools, game)).UpdateAvailable is null, "older public build was reported as current or newer");
        await ThrowsAsync<InvalidOperationException>(() => provider.InstallOrUpdatePalServerAsync(tools, game, expectedBuild: "101"));
        True(!lastArgs.Contains("validate"), "routine update unnecessarily requested repairs");
        True(SteamCmdProvider.IsUpdatePending(game), "failed expected build did not preserve the incomplete marker");
        // Reopen with no UI-supplied target, then relocate the tool while recovery is pending.
        var external = Path.Combine(root, "Other tools");
        Directory.Move(tools, external);
        tools = external;
        await provider.RebindAsync(game, tools);
        Equal(tools, provider.GetSteamCmdRoot(game)!);
        await ThrowsAsync<InvalidOperationException>(() => provider.InstallOrUpdatePalServerAsync(tools, game));
        True(SteamCmdProvider.IsUpdatePending(game), "stale retry cleared the required public build");
        incomingBuild = "101";
        Equal("101", (await provider.InstallOrUpdatePalServerAsync(tools, game)).BuildId);
        True(lastArgs.Contains("validate"), "incomplete update retry skipped validation");
        True(!SteamCmdProvider.IsUpdatePending(game), "verified repair did not clear the incomplete marker");
        Equal(tools, provider.GetSteamCmdRoot(game)!);
        await SteamServerOptions.SaveAsync(paths, "-port=9211 -publiclobby", default);
        Equal("9211", SteamServerOptions.GamePort(paths));
        Throws<InvalidOperationException>(() => SteamServerOptions.Parse("-port=0"));
        Throws<InvalidOperationException>(() => SteamServerOptions.Parse("-port=8211 -Port=9999"));
        Throws<InvalidOperationException>(() => SteamServerOptions.Parse("-unknown"));
        Equal(7, SteamServerOptions.Parse("-players=32 -enable-gamedata-api -logformat=Json -useperfthreads -NoAsyncLoadingThread -UseMultithreadForDS -NumberOfWorkerThreadsServer=4").Length);
        foreach (var bad in new[] { "-players=0", "-players=129", "-logformat=xml", "-enable-gamedata-api=true",
            "-NumberOfWorkerThreadsServer=2", "-players=2 -Players=3", "-port=+1", "-publicport=65536", "-publicip=1", "-publicip=127.1", "-publicip=[::1]" })
            Throws<InvalidOperationException>(() => SteamServerOptions.Parse(bad));
        var original = SteamServerOptions.ReadText(paths);
        await SteamServerOptions.SaveEditAsync(paths, original, "-port=08211 -publicip=203.0.113.1 -publicport=9000 -UseMultithreadForDS");
        await ThrowsAsync<InvalidOperationException>(() => SteamServerOptions.SaveEditAsync(paths, original, ""));
        Equal("8211", SteamServerOptions.GamePort(paths));
    });
}
