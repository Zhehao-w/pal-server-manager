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
}
