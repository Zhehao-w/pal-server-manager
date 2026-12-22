using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

internal static partial class RegressionCases
{
    internal static Task SteamCmdProviderAsync() => InTempAsync(async root =>
    {
        Equal("12345", SteamCmdProvider.ParsePublicBuild("""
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
        True(SteamCmdProvider.ParsePublicBuild("""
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
        True((await provider.CheckForUpdateAsync(command, server)).UpdateAvailable is null, "missing SteamCMD reported a known update");
    });
    internal static Task SteamCmdInstallLifecycleAsync() => InTempAsync(async root =>
    {
        var tools = Path.Combine(root, "Steam CMD");
        var game = Path.Combine(root, "test server");
        var paths = new ServerPaths(game);
        Directory.CreateDirectory(tools);
        await File.WriteAllTextAsync(Path.Combine(tools, "steamcmd.exe"), "synthetic stub; never executed");
        var incomingBuild = "100";
        var publicBuild = "101";
        string[] lastArgs = [];
        var provider = new SteamCmdProvider(async (command, arguments, _, ct) =>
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
        Equal("100", (await provider.InstallOrUpdatePalServerAsync(tools, game)).BuildId);
        True(lastArgs.Contains("validate"), "initial install omitted validation");
        True(!SteamCmdProvider.IsUpdatePending(game), "verified install left a pending marker");
        Equal(tools, provider.GetSteamCmdRoot(game)!);
        True(Directory.Exists(paths.SavedRoot), "new server did not expose an empty Saved directory for setup");
        True((await provider.CheckForUpdateAsync(tools, game)).UpdateAvailable == true, "newer public build was not reported");
        publicBuild = "99";
        True((await provider.CheckForUpdateAsync(tools, game)).UpdateAvailable is null, "older public build was reported as current or newer");
        await ThrowsAsync<InvalidOperationException>(() => provider.InstallOrUpdatePalServerAsync(tools, game, expectedBuild: "101"));
        True(!lastArgs.Contains("validate"), "routine update unnecessarily requested repairs");
        True(SteamCmdProvider.IsUpdatePending(game), "failed expected build did not preserve the incomplete marker");
        incomingBuild = "101";
        Equal("101", (await provider.InstallOrUpdatePalServerAsync(tools, game, expectedBuild: "101")).BuildId);
        True(lastArgs.Contains("validate"), "incomplete update retry skipped validation");
        True(!SteamCmdProvider.IsUpdatePending(game), "verified repair did not clear the incomplete marker");
    });
}
