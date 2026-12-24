using System.Text.Json;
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
        True(new SteamCmdProvider().GetSteamCmdRoot(oldRoot) is null, "desktop install failed update routing");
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
        var estimate = SteamSavedMigrationService.Estimate(original, default);
        Equal(2, estimate.Worlds);
        Equal(0, estimate.Players);
        True(estimate.Bytes > 0, "migration estimate omitted payload");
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
        var files = new SafeFileService();
        var first = new FirstRunServerSetupService(new ServerRegistryService(app, files), new ServerStateService(app, files));
        var attached = await first.RegisterAndAttachAsync(target.ServerExe, "After migration");
        var context = PalContext.ForRegisteredServer(app, attached);
        var checkedPath = "";
        Throws<InvalidOperationException>(() => SteamSavedMigrationService.RequirePreviousStopped(context, paths =>
        {
            checkedPath = paths.ServerRoot;
            return true;
        }));
        Equal(oldRoot, checkedPath);
        Equal("synthetic desktop manifest", await File.ReadAllTextAsync(Path.Combine(apps, "appmanifest_2394010.acf")));
    });
    internal static Task SteamSameIdMigrationAsync() => InTempAsync(async root =>
    {
        var oldRoot = Path.Combine(root, "Steam", "steamapps", "common", "PalServer");
        var newRoot = Path.Combine(root, "PalServers", "new");
        FakeServer(oldRoot);
        FakeServer(newRoot);
        const string uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var source = new ServerPaths(oldRoot);
        await WriteSyntheticIniAsync(oldRoot);
        await File.WriteAllTextAsync(source.UserSettingsPath, $"DedicatedServerName={uid}");
        CreateWorld(Path.Combine(source.ActivePath, uid));
        var app = AppPaths.ForExplicitRoots(Path.Combine(root, "Manager"), Path.Combine(root, "State"));
        var files = new SafeFileService();
        var registry = new ServerRegistryService(app, files);
        var states = new ServerStateService(app, files);
        var original = await new FirstRunServerSetupService(registry, states).RegisterAndAttachAsync(source.ServerExe, "Original");
        var initialContext = PalContext.ForRegisteredServer(app, original);
        var snapshots = initialContext.StatePaths.WorldBackupRoot(uid);
        Directory.CreateDirectory(snapshots);
        await File.WriteAllTextAsync(Path.Combine(snapshots, "retained"), "snapshot");
        var sourceBefore = SnapshotFiles(oldRoot);
        var migration = new SteamSavedMigrationService(app);
        await migration.CopySavedAsync(original, newRoot);
        True(SteamSavedMigrationService.HasCopy(original, newRoot), "published copy not detected");
        var extra = Path.Combine(new ServerPaths(newRoot).SavedRoot, "unexpected.sav");
        await File.WriteAllTextAsync(extra, "retain");
        await ThrowsAsync<InvalidOperationException>(() => migration.MigrateRegisteredAsync(registry, original, newRoot, resume: true));
        Equal(original, (await registry.LoadAsync()).Servers.Single());
        Equal("retain", await File.ReadAllTextAsync(extra));
        File.Delete(extra);
        var relocated = await migration.MigrateRegisteredAsync(registry, original, newRoot, resume: true);
        Equal(original.Id, relocated.Id);
        Equal(relocated, (await registry.LoadAsync()).Servers.Single());
        Equal(ServerStateKind.Ready, (await states.AssessAsync(relocated)).Kind);
        Equal("snapshot", await File.ReadAllTextAsync(Path.Combine(snapshots, "retained")));
        var context = PalContext.ForRegisteredServer(app, relocated);
        SteamSavedMigrationService.RequirePreviousStopped(context);
        EqualFileSnapshots(SnapshotFiles(source.SavedRoot), SnapshotFiles(context.ServerPaths.SavedRoot));
        // Same guard on the old registration is inert, even if migration did not commit relocation.
        SteamSavedMigrationService.RequirePreviousStopped(initialContext,
            _ => throw new InvalidOperationException("source path must not block itself"));
        // Preview markers used to include a destination; existing markers remain valid after a move.
        var marker = Path.Combine(context.StatePaths.StateRoot, "PreviousSteamInstall.json");
        await files.WriteJsonAsync(marker, JsonSerializer.SerializeToElement(new { SourceRoot = oldRoot, NewRoot = newRoot }));
        var movedRoot = Path.Combine(root, "Relocated");
        Directory.Move(newRoot, movedRoot);
        var moved = await registry.RelocateAsync(relocated.Id, new ServerPaths(movedRoot).ServerExe);
        Equal(original.Id, moved.Id);
        Equal(ServerStateKind.Ready, (await states.AssessAsync(moved)).Kind);
        var movedContext = PalContext.ForRegisteredServer(app, moved);
        var checkedPath = "";
        await ThrowsAsync<InvalidOperationException>(() => Task.Run(() =>
            SteamSavedMigrationService.RequirePreviousStopped(movedContext, paths =>
            {
                checkedPath = paths.ServerRoot;
                return true;
            })));
        Equal(oldRoot, checkedPath);
        SteamSavedMigrationService.RequirePreviousStopped(movedContext, _ => false);
        EqualFileSnapshots(sourceBefore, SnapshotFiles(oldRoot));
    });
}
