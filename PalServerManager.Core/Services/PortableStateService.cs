using System.Security.Cryptography;
using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public enum StateRootChoice { Portable, Legacy, ExplicitChoiceRequired }

public sealed class PortableStateService(AppPaths legacyPaths)
{
    private const string ReceiptName = ".portable-migration.json";
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly SafeFileService _files = new();
    public AppPaths LegacyPaths { get; } = legacyPaths;
    public AppPaths PortablePaths { get; } = legacyPaths with { LocalStateRoot = Path.Combine(legacyPaths.InstallRoot, "Data") };
    private string Source => Normalize(LegacyPaths.LocalStateRoot);
    private string Destination => Normalize(PortablePaths.LocalStateRoot);

    public StateRootChoice Inspect()
    {
        CheckLocations();
        bool legacy = HasMeaningfulData(Source), portable = HasMeaningfulData(Destination);
        return legacy ? portable ? StateRootChoice.ExplicitChoiceRequired : StateRootChoice.Legacy : StateRootChoice.Portable;
    }

    // The choice is tied to this installation and this counterpart, not a
    // global default that can silently choose another data set after copying the ZIP.
    private string ChoicePath => Path.Combine(PortablePaths.InstallRoot, ".data-location.json");
    private sealed record RootPreference(int Version, string Machine, string Source, string Destination, bool UsePortable, string OtherRegistry);

    // A remembered root disappearing is different from a first launch with one data set.
    public async Task<AppPaths?> ResolveAsync(CancellationToken ct = default)
    {
        var choice = Inspect();
        if (File.Exists(ChoicePath))
        {
            try
            {
                var value = await ReadAsync<RootPreference>(ChoicePath, ct);
                var selected = value.UsePortable ? PortablePaths : LegacyPaths;
                if (value.Version != 1 || !HasState(selected)) return null;
                if (choice == StateRootChoice.ExplicitChoiceRequired)
                {
                    if (!PathComparer.Equals(value.Machine, Environment.MachineName) ||
                        !PathComparer.Equals(value.Source, Source) || !PathComparer.Equals(value.Destination, Destination))
                        return null;
                    var other = value.UsePortable ? LegacyPaths : PortablePaths;
                    return value.OtherRegistry == await RegistryFingerprintAsync(other, ct) ? selected : null;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            { return null; }
        }
        return choice switch
        {
            StateRootChoice.Legacy => LegacyPaths,
            StateRootChoice.Portable => PortablePaths,
            _ => null
        };
    }

    public async Task<string> DescribeAsync(AppPaths paths)
    {
        if (!HasMeaningfulData(paths.LocalStateRoot)) return "没有已保存的管理数据";
        RejectReparse(paths.ServerRegistryPath);
        if (!File.Exists(paths.ServerRegistryPath)) return "未找到 Servers.json，请先核对管理数据。";
        var registry = await new ServerRegistryService(paths, _files).LoadAsync();
        var summaries = new List<string>();
        foreach (var server in registry.Servers)
        {
            var state = ServerStatePaths.ForRegisteredServer(paths, server);
            var count = File.Exists(state.RegistryPath)
                ? (await ReadAsync<SaveSlotRegistry>(state.RegistryPath, default)).Slots.Count : 0;
            summaries.Add($"{server.DisplayName} · {count} 个世界");
        }
        var modified = File.GetLastWriteTime(paths.ServerRegistryPath);
        return string.Join("、", summaries.DefaultIfEmpty("尚未登记服务器")) + $"\n登记表更新于 {modified:g}";
    }

    public static bool HasState(AppPaths paths) => HasMeaningfulData(paths.LocalStateRoot);

    public async Task RememberChoiceAsync(AppPaths active, CancellationToken ct = default)
    {
        if (active != PortablePaths && active != LegacyPaths)
            throw new InvalidOperationException("只能为本次安装保存数据目录选择。");
        RejectReparse(ChoicePath);
        var portable = active == PortablePaths;
        var other = portable ? LegacyPaths : PortablePaths;
        var fingerprint = await RegistryFingerprintAsync(other, ct);
        var preference = new RootPreference(1, Environment.MachineName, Source, Destination, portable, fingerprint);
        if (File.Exists(ChoicePath))
        {
            try { if (await ReadAsync<RootPreference>(ChoicePath, ct) == preference) return; }
            catch (JsonException) { } // Replace an unreadable preference after explicit selection.
        }
        await _files.WriteJsonAsync(ChoicePath, preference, cancellationToken: ct);
    }

    public void ForgetChoice()
    {
        RejectReparse(ChoicePath);
        if (File.Exists(ChoicePath)) File.Delete(ChoicePath);
    }

    private static async Task<string> RegistryFingerprintAsync(AppPaths paths, CancellationToken ct)
    {
        RejectReparse(paths.ServerRegistryPath);
        if (!File.Exists(paths.ServerRegistryPath)) return "missing";
        await using var stream = File.OpenRead(paths.ServerRegistryPath);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    public bool CanOfferLegacyDeletion => Directory.Exists(Source) && File.Exists(Path.Combine(Destination, ReceiptName));

    public async Task EnsureWritableAsync(AppPaths chosen, CancellationToken ct = default)
    {
        var root = Normalize(chosen.LocalStateRoot);
        if (!PathComparer.Equals(root, Source) && !PathComparer.Equals(root, Destination))
            throw new InvalidOperationException("请选择当前安装对应的数据目录。");
        CheckLocations();
        RejectReparse(chosen.ServerRegistryPath);
        var selected = await new ServerRegistryService(chosen, _files).LoadAsync(ct);
        CheckGamePaths(selected.Servers, root);
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(root);
        var probe = Path.Combine(root, $".write-test-{Guid.NewGuid():N}");
        await using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await stream.WriteAsync(new byte[] { 1 }, ct);
        await stream.FlushAsync(ct);
    }

    public async Task MigrateAsync(CancellationToken ct = default)
    {
        CheckLocations();
        if (!HasMeaningfulData(Source) || HasMeaningfulData(Destination))
            throw new InvalidOperationException("请确认旧目录有数据且便携目录没有管理数据。未合并任何文件。");
        await ValidateAsync(LegacyPaths, ct, requireStopped: true);
        RejectPending(Destination);
        var original = await ReadSnapshotAsync(Source, ct);
        var stage = Path.Combine(PortablePaths.InstallRoot, $".data-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var directory in original.Directories)
                Directory.CreateDirectory(Path.Combine(stage, directory));
            foreach (var file in original.Files)
            {
                ct.ThrowIfCancellationRequested();
                var from = Path.Combine(Source, file.Name);
                RejectReparse(from);
                File.Copy(from, Path.Combine(stage, file.Name), overwrite: false);
            }
            await ValidateAsync(PortablePaths with { LocalStateRoot = stage }, ct);
            if (!Same(original, await ReadSnapshotAsync(stage, ct)) ||
                !Same(original, await ReadSnapshotAsync(Source, ct)))
                throw new InvalidOperationException("迁移时数据已变化或副本校验失败。");
            await _files.WriteJsonAsync(Path.Combine(stage, ReceiptName), new Receipt(1, Source, original), cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            CheckLocations();
            await ValidateAsync(LegacyPaths, ct, requireStopped: true);
            if (!Same(original, await ReadSnapshotAsync(Source, ct)))
                throw new InvalidOperationException("迁移完成前源数据已变化，请关闭其他写入程序后重试。");
            Publish(stage);
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                try { RejectReparseTree(stage); Directory.Delete(stage, recursive: true); }
                catch (IOException) { } catch (UnauthorizedAccessException) { } catch (InvalidOperationException) { }
            }
        }
    }

    private void Publish(string stage)
    {
        // Move the diagnostic-only folder aside, then recheck the exact directory we moved.
        // Never recursively delete a destination, even if it was empty during inspection.
        if (!Directory.Exists(Destination)) { Directory.Move(stage, Destination); return; }
        if (HasMeaningfulData(Destination)) throw new InvalidOperationException("便携目录已有数据，已取消迁移。");
        var previous = stage + ".startup";
        Directory.Move(Destination, previous);
        try
        {
            RejectReparse(previous);
            if (HasMeaningfulData(previous)) throw new InvalidOperationException("便携目录已变化，已取消迁移。");
            Directory.Move(stage, Destination);
        }
        catch
        {
            if (!Directory.Exists(Destination)) Directory.Move(previous, Destination);
            throw;
        }
        try
        {
            var logs = Path.Combine(previous, "Logs");
            if (Directory.Exists(logs))
            {
                File.Delete(Path.Combine(logs, "Startup.log"));
                Directory.Delete(logs);
            }
            Directory.Delete(previous);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // Keep unexpected files.
    }

    public async Task VerifyLegacyDeletionAsync(AppPaths active, CancellationToken ct = default) =>
        _ = await InspectLegacyDeletionAsync(active, ct);

    private async Task<Receipt> InspectLegacyDeletionAsync(AppPaths active, CancellationToken ct)
    {
        if (!PathComparer.Equals(Normalize(active.LocalStateRoot), Destination))
            throw new InvalidOperationException("请先选择便携数据，再清理旧副本。");
        CheckLocations();
        await ValidateAsync(LegacyPaths, ct);
        await ValidateAsync(PortablePaths, ct);
        var receipt = await ReadAsync<Receipt>(Path.Combine(Destination, ReceiptName), ct);
        if (receipt.Version != 1 || !PathComparer.Equals(Source, receipt.Source) ||
            !Same(receipt.Snapshot, await ReadSnapshotAsync(Source, ct)) ||
            !Same(receipt.Snapshot, await ReadSnapshotAsync(Destination, ct, skipReceipt: true), ignoreStartupLog: true))
            throw new InvalidOperationException("旧目录或便携副本已发生变化，无法确认两份数据一致，未删除任何文件。");
        return receipt;
    }

    public async Task DeleteVerifiedLegacyAsync(AppPaths active, CancellationToken ct = default)
    {
        var receipt = await InspectLegacyDeletionAsync(active, ct);
        ct.ThrowIfCancellationRequested();
        // Rename first so the final recursive delete is scoped to the verified copy, never
        // a newly created AppData root. If final verification fails restore the old name.
        var retired = Path.Combine(Path.GetDirectoryName(Source)!, $".pal-manager-retired-{Guid.NewGuid():N}");
        Directory.Move(Source, retired);
        try
        {
            if (!Same(receipt.Snapshot, await ReadSnapshotAsync(retired, ct)) ||
                !Same(receipt.Snapshot, await ReadSnapshotAsync(Destination, ct, skipReceipt: true), ignoreStartupLog: true))
                throw new InvalidOperationException("清理前数据已变化。");
        }
        catch
        {
            if (!Directory.Exists(Source)) Directory.Move(retired, Source);
            throw;
        }
        try { Directory.Delete(retired, recursive: true); }
        catch
        {
            if (!Directory.Exists(Source) && Directory.Exists(retired)) Directory.Move(retired, Source);
            throw;
        }
    }

    private void CheckLocations()
    {
        if (Overlaps(Source, Destination))
            throw new InvalidOperationException("旧目录与便携目录重叠，请将管理器移至独立目录。");
        RejectReparse(Source);
        RejectReparse(Destination);
        if (File.Exists(Source) || File.Exists(Destination))
            throw new InvalidOperationException("数据路径指向文件，请检查目录。");
    }

    private static void CheckGamePaths(IEnumerable<RegisteredServer> servers, params string[] roots)
    {
        foreach (var server in servers)
        {
            RejectReparse(server.ServerRoot);
            if (roots.Any(root => Overlaps(root, server.ServerRoot)))
                throw new InvalidOperationException("管理数据与 PalServer 安装目录重叠，请将管理器移至独立目录。");
        }
    }

    private async Task ValidateAsync(AppPaths paths, CancellationToken ct, bool requireStopped = false)
    {
        var root = Normalize(paths.LocalStateRoot);
        RejectPending(root);
        RejectReparse(paths.ServerRegistryPath);
        if (!File.Exists(paths.ServerRegistryPath))
            throw new InvalidOperationException("缺少 Servers.json，已保留现有数据，请先恢复登记表。");
        var document = await new ServerRegistryService(paths, _files).LoadAsync(ct);
        CheckGamePaths(document.Servers, Source, Destination);
        foreach (var server in document.Servers)
        {
            if (requireStopped && ServerRootService.IsValidRoot(server.ServerRoot))
            {
                var context = PalContext.ForRegisteredServer(paths, server);
                var game = new ServerProcessService(context, new LoggingService(context));
                if ((await game.GetSnapshotAsync(ct)).IsRunning)
                    throw new InvalidOperationException("请先关闭已登记的 PalServer。");
                RejectReparse(context.ServerPaths.SaveRoot);
                if (Directory.Exists(context.ServerPaths.SaveRoot) &&
                    Directory.EnumerateFileSystemEntries(context.ServerPaths.SaveRoot, ".pal-*").Any())
                    throw new InvalidOperationException("存在未完成的存档操作，请先恢复再迁移。");
            }
            var state = ServerStatePaths.ForRegisteredServer(paths, server);
            if (!HasData(state.StateRoot)) continue; // Registered but not yet initialized.
            RejectReparseTree(state.StateRoot);
            var marker = await ReadAsync<StateActivationRecord>(Path.Combine(state.StateRoot, "StateActivation.json"), ct);
            if (marker.SchemaVersion != 1 || !PathComparer.Equals(marker.ServerId, server.Id) ||
                marker.Mode is not ("Migrated" or "NewWorld" or "AttachedExisting" or "EmptyNoWorld"))
                throw new InvalidOperationException("服务器激活记录无效。");
            if (marker.Mode == "EmptyNoWorld") continue;
            await ServerStateService.ValidateStateAsync(state.StateRoot, server, ct, checkGameFiles: false);
        }
    }

    private static async Task<T> ReadAsync<T>(string path, CancellationToken ct)
    {
        RejectReparse(path);
        await using var stream = File.OpenRead(path);
        var result = await JsonSerializer.DeserializeAsync<T>(stream, ReadOptions, ct);
        if (result is null) throw new InvalidOperationException($"缺少数据文件 {Path.GetFileName(path)}.");
        return result;
    }

    private static void RejectPending(string root)
    {
        RejectReparse(root);
        var servers = Path.Combine(root, "Servers");
        RejectReparse(servers);
        if (!Directory.Exists(servers)) return;
        foreach (var folder in Directory.EnumerateDirectories(servers))
        {
            RejectReparse(folder);
            var name = Path.GetFileName(folder);
            if (name.StartsWith(".", StringComparison.Ordinal) || File.Exists(Path.Combine(folder, "PendingOperation.json")) ||
                File.Exists(Path.Combine(folder, "PendingOperation.json.previous")))
                throw new InvalidOperationException("管理器有未完成的操作，请先恢复再迁移或清理。");
        }
    }

    private static bool HasData(string path) => Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();

    private static bool HasMeaningfulData(string root)
    {
        if (!Directory.Exists(root)) return false;
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            if (!PathComparer.Equals(Path.GetFileName(path), "Logs") || !Directory.Exists(path)) return true;
            RejectReparse(path);
            foreach (var log in Directory.EnumerateFileSystemEntries(path))
            {
                RejectReparse(log);
                if (!PathComparer.Equals(Path.GetFileName(log), "Startup.log") || !File.Exists(log)) return true;
            }
        }
        return false;
    }

    private sealed record Entry(string Name, long Length, string Digest);
    private sealed record Snapshot(string[] Directories, Entry[] Files);
    private sealed record Receipt(int Version, string Source, Snapshot Snapshot);

    private static async Task<Snapshot> ReadSnapshotAsync(string root, CancellationToken ct, bool skipReceipt = false)
    {
        var dirs = new List<string>();
        var files = new List<Entry>();
        foreach (var (path, isDir) in Walk(root))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetRelativePath(root, path);
            if (isDir) { dirs.Add(name); continue; }
            if (skipReceipt && PathComparer.Equals(name, ReceiptName)) continue;
            if (PathComparer.Equals(name, ReceiptName))
                throw new InvalidOperationException("旧目录已包含便携迁移记录。");
            await using var stream = File.OpenRead(path);
            files.Add(new(name, stream.Length, Convert.ToHexString(await SHA256.HashDataAsync(stream, ct))));
        }
        return new(dirs.Order(StringComparer.Ordinal).ToArray(), files.OrderBy(file => file.Name, StringComparer.Ordinal).ToArray());
    }

    private static bool Same(Snapshot? a, Snapshot b, bool ignoreStartupLog = false)
    {
        if (a?.Directories is null || a.Files is null) return false;
        var startupLog = Path.Combine("Logs", "Startup.log");
        return a.Directories.Where(name => !ignoreStartupLog || !PathComparer.Equals(name, "Logs"))
                .SequenceEqual(b.Directories.Where(name => !ignoreStartupLog || !PathComparer.Equals(name, "Logs")), StringComparer.Ordinal) &&
            a.Files.Where(file => !ignoreStartupLog || !PathComparer.Equals(file.Name, startupLog))
                .SequenceEqual(b.Files.Where(file => !ignoreStartupLog || !PathComparer.Equals(file.Name, startupLog)));
    }

    private static void RejectReparseTree(string root) { foreach (var _ in Walk(root)) { } }

    private static IEnumerable<(string Path, bool IsDirectory)> Walk(string root)
    {
        RejectReparse(root);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            RejectReparse(folder);
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("数据目录包含链接或重解析点。");
                bool directory = (attributes & FileAttributes.Directory) != 0;
                if (directory) pending.Push(path);
                yield return (path, directory);
            }
        }
    }

    private static void RejectReparse(string path)
    {
        for (string? current = Normalize(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("管理数据路径包含链接或重解析点。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool Under(string path, string parent) => PathComparer.Equals(path, parent) ||
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    private static bool Overlaps(string one, string two) => Under(Normalize(one), Normalize(two)) || Under(Normalize(two), Normalize(one));
}
