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

    public async Task<AppPaths?> ReadRememberedChoiceAsync(CancellationToken ct = default)
    {
        if (!File.Exists(ChoicePath)) return null;
        try
        {
            var value = await ReadAsync<RootPreference>(ChoicePath, ct);
            if (value.Version != 1 || !PathComparer.Equals(value.Machine, Environment.MachineName) ||
                !PathComparer.Equals(value.Source, Source) || !PathComparer.Equals(value.Destination, Destination))
                return null;
            var other = value.UsePortable ? LegacyPaths : PortablePaths;
            return value.OtherRegistry == await RegistryFingerprintAsync(other, ct)
                ? (value.UsePortable ? PortablePaths : LegacyPaths) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return null; }
    }

    public async Task RememberChoiceAsync(AppPaths active, CancellationToken ct = default)
    {
        if (active != PortablePaths && active != LegacyPaths)
            throw new InvalidOperationException("只能为本次安装保存数据目录选择。");
        RejectReparse(ChoicePath);
        var portable = active == PortablePaths;
        var other = portable ? LegacyPaths : PortablePaths;
        var fingerprint = await RegistryFingerprintAsync(other, ct);
        await _files.WriteJsonAsync(ChoicePath,
            new RootPreference(1, Environment.MachineName, Source, Destination, portable, fingerprint), cancellationToken: ct);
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
            throw new InvalidOperationException("The selected data path does not belong to this installation.");
        CheckLocations();
        RejectReparse(chosen.ServerRegistryPath);
        var selected = await new ServerRegistryService(chosen, _files).LoadAsync(ct);
        CheckGamePaths(selected.Servers);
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
        if (!HasData(Source) || HasData(Destination))
            throw new InvalidOperationException("Migration requires existing AppData and an empty portable data folder. Nothing was merged.");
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
                throw new InvalidOperationException("The data changed during migration or the copy could not be verified.");
            await _files.WriteJsonAsync(Path.Combine(stage, ReceiptName), new Receipt(1, Source, original), cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            CheckLocations();
            await ValidateAsync(LegacyPaths, ct, requireStopped: true);
            if (!Same(original, await ReadSnapshotAsync(Source, ct)))
                throw new InvalidOperationException("Data changed before migration could be activated.");
            if (Directory.Exists(Destination))
                Directory.Delete(Destination, recursive: false); // Never overwrite or merge existing data.
            Directory.Move(stage, Destination);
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

    public async Task VerifyLegacyDeletionAsync(AppPaths active, CancellationToken ct = default) =>
        _ = await InspectLegacyDeletionAsync(active, ct);

    private async Task<Receipt> InspectLegacyDeletionAsync(AppPaths active, CancellationToken ct)
    {
        if (!PathComparer.Equals(Normalize(active.LocalStateRoot), Destination))
            throw new InvalidOperationException("Select portable data before removing the old AppData copy.");
        CheckLocations();
        await ValidateAsync(LegacyPaths, ct);
        await ValidateAsync(PortablePaths, ct);
        var receipt = await ReadAsync<Receipt>(Path.Combine(Destination, ReceiptName), ct);
        if (receipt.Version != 1 || !PathComparer.Equals(Source, receipt.Source) ||
            !Same(receipt.Snapshot, await ReadSnapshotAsync(Source, ct)) ||
            !Same(receipt.Snapshot, await ReadSnapshotAsync(Destination, ct, skipReceipt: true), ignoreStartupLog: true))
            throw new InvalidOperationException("The old data or portable copy does not match the verified migration. Nothing was deleted.");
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
                throw new InvalidOperationException("Data changed while preparing cleanup.");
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
            throw new InvalidOperationException("The old and portable Manager data locations overlap.");
        RejectReparse(Source);
        RejectReparse(Destination);
        if (File.Exists(Source) || File.Exists(Destination))
            throw new InvalidOperationException("A Manager data path points to a file, not a folder.");
    }

    private void CheckGamePaths(IEnumerable<RegisteredServer> servers)
    {
        foreach (var server in servers)
        {
            RejectReparse(server.ServerRoot);
            if (Overlaps(Source, server.ServerRoot) || Overlaps(Destination, server.ServerRoot))
                throw new InvalidOperationException("A Manager data folder overlaps a registered PalServer installation.");
        }
    }

    private async Task ValidateAsync(AppPaths paths, CancellationToken ct, bool requireStopped = false)
    {
        var root = Normalize(paths.LocalStateRoot);
        RejectPending(root);
        RejectReparse(paths.ServerRegistryPath);
        if (!File.Exists(paths.ServerRegistryPath))
            throw new InvalidOperationException("Servers.json is missing; existing data was kept for recovery.");
        var document = await new ServerRegistryService(paths, _files).LoadAsync(ct);
        CheckGamePaths(document.Servers);
        foreach (var server in document.Servers)
        {
            if (requireStopped && ServerRootService.IsValidRoot(server.ServerRoot))
            {
                var context = PalContext.ForRegisteredServer(paths, server);
                var game = new ServerProcessService(context, new LoggingService(context));
                if ((await game.GetSnapshotAsync(ct)).IsRunning)
                    throw new InvalidOperationException("Stop the registered PalServer before migrating Manager data.");
                RejectReparse(context.ServerPaths.SaveRoot);
                if (Directory.Exists(context.ServerPaths.SaveRoot) &&
                    Directory.EnumerateFileSystemEntries(context.ServerPaths.SaveRoot, ".pal-*").Any())
                    throw new InvalidOperationException("Unfinished PalServer save transactions must be recovered before migration.");
            }
            var state = ServerStatePaths.ForRegisteredServer(paths, server);
            if (!HasData(state.StateRoot)) continue; // Registered but not yet initialized.
            var marker = await ReadAsync<StateActivationRecord>(Path.Combine(state.StateRoot, "StateActivation.json"), ct);
            if (marker.SchemaVersion != 1 || !PathComparer.Equals(marker.ServerId, server.Id) ||
                marker.Mode is not ("Migrated" or "NewWorld" or "AttachedExisting" or "EmptyNoWorld"))
                throw new InvalidOperationException("A registered server has an invalid activation record.");
            if (marker.Mode == "EmptyNoWorld") continue;
            var registry = await ReadAsync<SaveSlotRegistry>(state.RegistryPath, ct);
            if (registry.Version != 2 || registry.Slots is null || !registry.Slots.Any(slot => slot.Id == registry.ActiveSlotId))
                throw new InvalidOperationException("A registered server has an invalid world registry.");
            await ReadAsync<ManagerSettings>(state.ManagerSettingsPath, ct);
            await ReadAsync<PlayerActivityDocument>(state.PlayerActivityPath, ct);
            await ReadAsync<BuildStateDocument>(state.BuildStatePath, ct);
            var migration = await ReadAsync<JsonElement>(state.WorldSettingsMarkerPath, ct);
            if (migration.ValueKind != JsonValueKind.Object ||
                !migration.TryGetProperty("schemaVersion", out var version) ||
                !version.TryGetInt32(out var schema) || schema < 1 || schema > WorldSettingsService.CurrentProfileSchema)
                throw new InvalidOperationException("A registered server has invalid world settings state.");
            foreach (var slot in registry.Slots)
            {
                var profile = await ReadAsync<WorldSettingsProfile>(state.WorldProfilePath(slot.Id), ct);
                if (profile.SchemaVersion < 1 || profile.SchemaVersion > WorldSettingsService.CurrentProfileSchema ||
                    profile.SlotId != slot.Id || !PathComparer.Equals(profile.WorldGuid, slot.WorldGuid) ||
                    profile.Values is null || !Guid.TryParseExact(slot.WorldGuid, "N", out _))
                    throw new InvalidOperationException("A registered server has an invalid world settings profile.");
            }
        }
    }

    private static async Task<T> ReadAsync<T>(string path, CancellationToken ct)
    {
        RejectReparse(path);
        await using var stream = File.OpenRead(path);
        var result = await JsonSerializer.DeserializeAsync<T>(stream, ReadOptions, ct);
        if (result is null) throw new InvalidOperationException($"Missing data element: {Path.GetFileName(path)}.");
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
                throw new InvalidOperationException("Unfinished Manager state exists; recover it before migration or cleanup.");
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
            if (Directory.EnumerateFileSystemEntries(path)
                .Any(log => !PathComparer.Equals(Path.GetFileName(log), "Startup.log") || !File.Exists(log)))
                return true;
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
                throw new InvalidOperationException("The old data already contains a portable migration record.");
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
                    throw new InvalidOperationException("Manager data contains a link or reparse point.");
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
                    throw new InvalidOperationException("A Manager data path is a link or contains a reparse point.");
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
