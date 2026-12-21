using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

internal static partial class RegressionCases
{
    internal static Task PortableStateMigrationAsync() => InTempAsync(async root =>
    {
        var app = AppPaths.ForExplicitRoots(Path.Combine(root, "App"), Path.Combine(root, "Legacy"));
        Directory.CreateDirectory(app.InstallRoot);
        var service = new PortableStateService(app);
        Equal(StateRootChoice.Portable, service.Inspect());
        True(!Directory.Exists(service.PortablePaths.LocalStateRoot), "root selection touched disk");
        var game = Path.Combine(root, "Game"); FakeServer(game);
        var files = new SafeFileService();
        var server = await new ServerRegistryService(app, files).RegisterFromExeAsync(Path.Combine(game, "PalServer.exe"), "synthetic");
        Equal(StateRootChoice.Legacy, service.Inspect());
        var state = ServerStatePaths.ForRegisteredServer(app, server);
        const string uid = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var paths = new ServerPaths(game);
        await WriteSyntheticIniAsync(game);
        await File.WriteAllTextAsync(paths.UserSettingsPath, $"DedicatedServerName={uid}");
        CreateWorld(Path.Combine(paths.ActivePath, uid));
        await new ServerStateService(app, files).AttachAsync(server);
        var history = Path.Combine(state.WorldBackupRoot(uid), "synthetic-history");
        Directory.CreateDirectory(history);
        await File.WriteAllTextAsync(Path.Combine(history, "Level.sav"), "verified history");
        var originalManagerFiles = SnapshotFiles(app.LocalStateRoot);
        var originalGameFiles = SnapshotFiles(game);
        await File.WriteAllTextAsync(state.PendingOperationPath, "{}");
        await ThrowsAsync<InvalidOperationException>(() => service.MigrateAsync());
        True(!Directory.Exists(service.PortablePaths.LocalStateRoot), "pending migration created target");
        File.Move(state.PendingOperationPath, state.PendingOperationPath + ".previous");
        await ThrowsAsync<InvalidOperationException>(() => service.MigrateAsync());
        File.Delete(state.PendingOperationPath + ".previous");
        var gamePaths = new ServerPaths(game);
        Directory.CreateDirectory(gamePaths.SaveRoot);
        var interrupted = Path.Combine(gamePaths.SaveRoot, ".pal-interrupted");
        Directory.CreateDirectory(interrupted);
        await ThrowsAsync<InvalidOperationException>(() => service.MigrateAsync());
        Directory.Delete(interrupted);
        await service.MigrateAsync();
        Equal(StateRootChoice.ExplicitChoiceRequired, service.Inspect());
        True(service.CanOfferLegacyDeletion, "verified migration not available for manual cleanup");
        var expectedCopy = SnapshotFiles(service.PortablePaths.LocalStateRoot);
        True(expectedCopy.Remove(".portable-migration.json"), "migration receipt missing");
        EqualFileSnapshots(originalManagerFiles, expectedCopy);
        await service.VerifyLegacyDeletionAsync(service.PortablePaths);
        await ThrowsAsync<InvalidOperationException>(() => service.MigrateAsync());
        await ThrowsAsync<InvalidOperationException>(() => service.DeleteVerifiedLegacyAsync(app));
        var changed = Path.Combine(state.StateRoot, "external.txt");
        await File.WriteAllTextAsync(changed, "unexpected post-migration write");
        await ThrowsAsync<InvalidOperationException>(() => service.DeleteVerifiedLegacyAsync(service.PortablePaths));
        True(File.Exists(changed), "cleanup touched changed old data");
        File.Delete(changed);
        Directory.CreateDirectory(service.PortablePaths.AppLogRoot);
        await File.WriteAllTextAsync(Path.Combine(service.PortablePaths.AppLogRoot, "Startup.log"), "portable startup");
        await service.DeleteVerifiedLegacyAsync(service.PortablePaths);
        Equal(StateRootChoice.Portable, service.Inspect());
        True(File.Exists(service.PortablePaths.ServerRegistryPath), "verified portable copy was removed");
        EqualFileSnapshots(originalGameFiles, SnapshotFiles(game));
        var relocatedRegistry = await new ServerRegistryService(service.PortablePaths, files).LoadAsync();
        Equal(server.Id, relocatedRegistry.Servers.Single().Id);
        Equal(ServerStateKind.Ready, (await new ServerStateService(service.PortablePaths, files).AssessAsync(server)).Kind);
    });
}
