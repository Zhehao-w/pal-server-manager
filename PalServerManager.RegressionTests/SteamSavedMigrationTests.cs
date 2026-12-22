using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

internal static partial class RegressionCases
{
    internal static Task SteamSavedMigrationAsync() => InTempAsync(async root =>
    {
        var apps = Path.Combine(root, "Library", "steamapps");
        var oldRoot = Path.Combine(apps, "common", "PalServer");
        var newRoot = Path.Combine(root, "SteamCmdGame");
        FakeServer(oldRoot);
        FakeServer(newRoot);
        var original = new ServerPaths(oldRoot);
        var target = new ServerPaths(newRoot);
        var registration = RegisteredServer.Create("Migration fixture", oldRoot);
        var app = AppPaths.ForExplicitRoots(Path.Combine(root, "Manager"), Path.Combine(root, "State"));
        var migration = new SteamSavedMigrationService(app);
        True(SteamDesktopProvenance.IsSteamLibraryInstall(oldRoot), "desktop provenance was not recognized");
        True(!SteamDesktopProvenance.IsSteamLibraryInstall(newRoot), "isolated SteamCMD path was misidentified");
        await File.WriteAllTextAsync(Path.Combine(apps, "appmanifest_2394010.acf"), "synthetic desktop manifest");
        True(SteamDesktopProvenance.HasDedicatedServerManifest(oldRoot), "desktop manifest was not recognized");
        var active = Path.Combine(original.ActivePath, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        var parked = Path.Combine(original.SaveRoot, "a parked slot", "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB");
        CreateWorld(active);
        CreateWorld(parked);
        await File.WriteAllBytesAsync(Path.Combine(active, "Players", "one_dps.sav"), [3, 1, 4]);
        await WriteSyntheticIniAsync(oldRoot);
        Directory.CreateDirectory(Path.Combine(original.SavedRoot, "EmptyFolder"));
        var before = SnapshotFiles(oldRoot);

        var existing = Path.Combine(target.SavedRoot, "keep.user");
        await File.WriteAllTextAsync(existing, "untouched");
        await ThrowsAsync<InvalidOperationException>(() => migration.CopySavedAsync(registration, newRoot));
        Equal("untouched", await File.ReadAllTextAsync(existing));
        File.Delete(existing);

        var statePaths = ServerStatePaths.ForRegisteredServer(app, registration);
        Directory.CreateDirectory(statePaths.StateRoot);
        await File.WriteAllTextAsync(statePaths.PendingOperationPath, "{}");
        await ThrowsAsync<InvalidOperationException>(() => migration.CopySavedAsync(registration, newRoot));
        File.Delete(statePaths.PendingOperationPath);
        await ThrowsAsync<OperationCanceledException>(() => migration.CopySavedAsync(registration, newRoot, new CancellationToken(true)));
        await migration.CopySavedAsync(registration, newRoot);
        EqualFileSnapshots(SnapshotFiles(original.SavedRoot), SnapshotFiles(target.SavedRoot));
        True(Directory.Exists(Path.Combine(target.SavedRoot, "EmptyFolder")), "empty folder was not retained");
        EqualFileSnapshots(before, SnapshotFiles(oldRoot));
        Equal("synthetic desktop manifest", await File.ReadAllTextAsync(Path.Combine(apps, "appmanifest_2394010.acf")));
    });
}
