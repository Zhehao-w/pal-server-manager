using System.Security.Cryptography;
using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public static class SteamDesktopProvenance
{
    // Standard Steam libraries contain steamapps/common/<installation>.
    // Do not depend on the manifest being present: a partial/uninstalled library
    // still isn't a safe SteamCMD installation destination.
    public static bool IsSteamLibraryInstall(string serverRoot, bool tool = false)
    {
        for (var directory = new DirectoryInfo(Path.GetFullPath(serverRoot)); directory is not null; directory = directory.Parent)
            if ((directory.Name.Equals("common", StringComparison.OrdinalIgnoreCase) &&
                directory.Parent?.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase) == true) ||
                File.Exists(Path.Combine(directory.FullName, "steam.exe")) ||
                (File.Exists(Path.Combine(directory.FullName, "steamapps", "libraryfolders.vdf")) &&
                 !(tool && File.Exists(Path.Combine(directory.FullName, "steamcmd.exe")))))
                return true;
        return false;
    }

    public static bool HasDedicatedServerManifest(string serverRoot)
    {
        for (var directory = new DirectoryInfo(Path.GetFullPath(serverRoot)); directory is not null; directory = directory.Parent)
            if (directory.Name.Equals("common", StringComparison.OrdinalIgnoreCase) &&
                directory.Parent is { } apps && apps.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase))
                return File.Exists(Path.Combine(apps.FullName, "appmanifest_2394010.acf"));
        return false;
    }
}

public sealed class SteamSavedMigrationService(AppPaths app, IProgress<string>? progress = null)
{
    public static (int Worlds, int Players, long Bytes) Estimate(ServerPaths paths, CancellationToken ct)
    {
        long bytes = 0;
        int worlds = 0, players = 0;
        foreach (var (file, directory) in FileTreeService.Walk(paths.SavedRoot))
        {
            ct.ThrowIfCancellationRequested();
            if (directory) continue;
            bytes += new FileInfo(file).Length;
            var parts = Path.GetRelativePath(paths.SaveRoot, file).Split(Path.DirectorySeparatorChar);
            if (parts.Length is not (3 or 4) || !Guid.TryParseExact(parts[1], "N", out _)) continue;
            if (parts.Length == 3 && parts[2].Equals("Level.sav", StringComparison.OrdinalIgnoreCase)) worlds++;
            if (parts.Length == 4 && parts[2].Equals("Players", StringComparison.OrdinalIgnoreCase) &&
                file.EndsWith(".sav", StringComparison.OrdinalIgnoreCase) && !file.EndsWith("_dps.sav", StringComparison.OrdinalIgnoreCase)) players++;
        }
        return (worlds, players, bytes);
    }

    private const string Origin = ".pal-manager-steam-source.json";
    private const string PreviousSteamInstallFile = "PreviousSteamInstall.json";
    internal sealed record PreviousSteamInstall(string SourceRoot);

    public async Task<RegisteredServer> MigrateRegisteredAsync(ServerRegistryService registry, RegisteredServer source,
        string targetServerRoot, CancellationToken cancellationToken = default)
    {
        var document = await registry.LoadAsync(cancellationToken);
        if (!document.Servers.Contains(source))
            throw new InvalidOperationException("源服务器的登记已变化，请重新选择。");
        await CopySavedAsync(source, targetServerRoot, cancellationToken);
        var state = ServerStatePaths.ForRegisteredServer(app, source);
        // Commit before changing the registry. If relocation fails, this record is inert at the old path.
        await new SafeFileService().WriteJsonAsync(Path.Combine(state.StateRoot, PreviousSteamInstallFile),
            new PreviousSteamInstall(Path.GetFullPath(source.ServerRoot)),
            cancellationToken: cancellationToken);
        return await registry.RelocateAsync(source.Id, new ServerPaths(targetServerRoot).ServerExe, cancellationToken);
    }

    internal static async Task CarryOriginAsync(PalContext context, SafeFileService files, CancellationToken ct)
    {
        var source = Path.Combine(context.ServerPaths.ServerRoot, Origin);
        if (!File.Exists(source)) return;
        PathSafety.RejectReparse(source);
        var previous = ReadPrevious(source);
        await files.WriteJsonAsync(Path.Combine(context.StatePaths.StateRoot, PreviousSteamInstallFile), previous,
            cancellationToken: ct, createOnly: true);
        RequirePreviousStopped(context);
    }

    private static PreviousSteamInstall ReadPrevious(string marker)
    {
        if (new FileInfo(marker).Length > 32768)
            throw new InvalidOperationException("旧 Steam 安装记录不完整。请核对管理器数据。");
        var previous = JsonSerializer.Deserialize(File.ReadAllBytes(marker), ManagerJson.Default.PreviousSteamInstall);
        if (previous is null || string.IsNullOrWhiteSpace(previous.SourceRoot) || !Path.IsPathFullyQualified(previous.SourceRoot))
            throw new InvalidOperationException("旧 Steam 安装位置不完整。请核对管理器数据。");
        return previous;
    }

    internal static void RequirePreviousStopped(PalContext context, Func<ServerPaths, bool>? isRunning = null)
    {
        var marker = Path.Combine(context.StatePaths.StateRoot, PreviousSteamInstallFile);
        if (!File.Exists(marker)) return;
        var prior = ReadPrevious(marker);
        var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(prior.SourceRoot));
        // The marker belongs to this Server ID, not its first destination. It is
        // inactive at the old path (including if migration could not rebind the registry).
        if (sourceRoot.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(context.ServerPaths.ServerRoot)),
            StringComparison.OrdinalIgnoreCase)) return;
        var source = new ServerPaths(sourceRoot);
        if (isRunning is null ? ServerProcessService.GetSnapshot(source).IsRunning : isRunning(source))
            throw new InvalidOperationException("旧 Steam 服务器仍在运行。请先保存并关闭旧副本，再启动迁移后的服务器。");
    }

    // Copies only game-managed Saved data. Same-ID registry relocation is a separate
    // operation and requires an independent identity check against the copied world.
    public async Task CopySavedAsync(RegisteredServer source, string targetServerRoot, CancellationToken cancellationToken = default)
    {
        var original = PalContext.ForRegisteredServer(app, source);
        var target = new ServerPaths(Path.GetFullPath(targetServerRoot));
        if (!ServerRootService.IsValidRoot(original.ServerPaths.ServerRoot) || !File.Exists(target.ServerExe))
            throw new InvalidOperationException("源或目标缺少有效的 PalServer 安装。");
        if (SteamDesktopProvenance.IsSteamLibraryInstall(target.ServerRoot))
            throw new InvalidOperationException("迁移目标不能位于 Steam 客户端管理的目录。");

        var sourceSaved = original.ServerPaths.SavedRoot;
        var targetSaved = target.SavedRoot;
        var targetParent = Path.GetDirectoryName(targetSaved)!;
        if (PathSafety.Overlaps(original.ServerPaths.ServerRoot, target.ServerRoot))
            throw new InvalidOperationException("迁移源和目标必须是两个互不包含的独立目录。");
        PathSafety.RejectReparse(sourceSaved);
        PathSafety.RejectReparse(targetSaved);
        RequireStoppedAndClean();
        RequireEmptyTarget();

        Directory.CreateDirectory(targetParent);
        var stage = Path.Combine(targetParent, $".pal-saved-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            var sourceBefore = await InventoryAsync(sourceSaved, cancellationToken);
            var total = sourceBefore.Values.Sum(item => item.Length);
            FileTreeService.EnsureCapacity(stage, total);
            long copied = 0;
            var nextReport = Environment.TickCount64;
            foreach (var (relative, expected) in sourceBefore)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = Path.Combine(stage, relative);
                if (expected.IsDirectory)
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                var originalFile = Path.Combine(sourceSaved, relative);
                await using (var input = new FileStream(originalFile, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true))
                await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    await input.CopyToAsync(output, cancellationToken);
                    await output.FlushAsync(cancellationToken);
                    output.Flush(flushToDisk: true);
                }
                File.SetLastWriteTimeUtc(destination, expected.LastWriteTimeUtc);
                copied += expected.Length;
                if (Environment.TickCount64 >= nextReport)
                {
                    progress?.Report($"正在迁移 · {copied / 1048576d:N1} / {total / 1048576d:N1} MB");
                    nextReport = Environment.TickCount64 + 200;
                }
            }

            progress?.Report("正在核对源文件与迁移副本…");
            Verify(sourceBefore, await InventoryAsync(stage, cancellationToken));
            Verify(sourceBefore, await InventoryAsync(sourceSaved, cancellationToken));
            PathSafety.RejectReparse(targetSaved);
            RequireStoppedAndClean();
            RequireEmptyTarget();
            cancellationToken.ThrowIfCancellationRequested();

            // Keep the origin with the new installation even if first attachment happens after a restart.
            await new SafeFileService().WriteJsonAsync(Path.Combine(target.ServerRoot, Origin),
                new PreviousSteamInstall(Path.GetFullPath(source.ServerRoot)), cancellationToken: cancellationToken);
            RequireStoppedAndClean();
            // Windows cannot rename over an empty directory. Never delete a nonempty
            // target: a concurrently added file makes this nonrecursive delete fail.
            if (Directory.Exists(targetSaved)) Directory.Delete(targetSaved, recursive: false);
            Directory.Move(stage, targetSaved);
        }
        finally
        {
            try { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void RequireStoppedAndClean()
        {
            var targetContext = original with { ServerPaths = target };
            new ServerProcessService(original, new LoggingService(original)).RequireStopped();
            new ServerProcessService(targetContext, new LoggingService(targetContext)).RequireStopped();
            if (File.Exists(original.StatePaths.PendingOperationPath) || HasTransactions(original.ServerPaths) || HasTransactions(target))
                throw new InvalidOperationException("发现未完成的存档事务，请先处理再迁移。");
        }

        void RequireEmptyTarget()
        {
            if (File.Exists(targetSaved) || (Directory.Exists(targetSaved) && Directory.EnumerateFileSystemEntries(targetSaved).Any()))
                throw new InvalidOperationException("目标 Pal/Saved 不为空，不会覆盖或合并存档。请另选安装目录。");
        }
    }

    private static bool HasTransactions(ServerPaths paths) => Directory.Exists(paths.SaveRoot) &&
        Directory.EnumerateFileSystemEntries(paths.SaveRoot, ".pal-*", SearchOption.TopDirectoryOnly).Any();

    private sealed record Fingerprint(bool IsDirectory, long Length, string Hash, DateTime LastWriteTimeUtc);

    private static async Task<Dictionary<string, Fingerprint>> InventoryAsync(string root, CancellationToken token)
    {
        var result = new Dictionary<string, Fingerprint>(StringComparer.OrdinalIgnoreCase);
        foreach (var (item, directory) in FileTreeService.Walk(root))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, item);
            if (directory) result.Add(relative, new(true, 0, "", default));
            else
            {
                await using var stream = new FileStream(item, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                result.Add(relative, new(false, stream.Length, hash, File.GetLastWriteTimeUtc(item)));
            }
        }
        return result;
    }

    private static void Verify(Dictionary<string, Fingerprint> expected, Dictionary<string, Fingerprint> actual)
    {
        if (expected.Count != actual.Count || expected.Any(item => !actual.TryGetValue(item.Key, out var copy) ||
            item.Value.IsDirectory != copy.IsDirectory || item.Value.Length != copy.Length || item.Value.Hash != copy.Hash))
            throw new InvalidOperationException("Pal/Saved 校验失败。原始存档未改动，请重新检查后再迁移。");
    }
}
