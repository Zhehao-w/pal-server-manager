using System.Security.Cryptography;
using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;
using static HaoHaoTianTian.PalHR.Services.FileTreeService;

namespace HaoHaoTianTian.PalHR.Services;

public sealed record StoredBackup(int SlotId, string Tag, BackupEntry Entry, bool CanRemove, string? ArchivedUid = null)
{
    public bool AlreadyRegistered { get; init; }
    public bool CanRestore => Entry.Kind == BackupKind.DeletedWorld && !AlreadyRegistered;
}

public sealed partial class BackupService
{
    public string BackupRoot => context.StatePaths.BackupRoot;

    private readonly Lock _sizeLock = new();
    private Task<long>? _size;
    private long _expires;

    // Share the scan between the selector and dashboard. Explicit storage views always refresh.
    internal Task<long> RecentStorageBytesAsync()
    {
        lock (_sizeLock)
        {
            if (_size == null || _size.IsFaulted || Environment.TickCount64 >= _expires)
            {
                _size = StorageBytesAsync();
                _expires = Environment.TickCount64 + 60_000;
            }
            return _size;
        }
    }

    private void InvalidateStorage()
    {
        lock (_sizeLock) _size = null;
    }

    public Task<long> StorageBytesAsync(CancellationToken ct = default) =>
        Task.Run(() => Directory.Exists(BackupRoot) ? DirectoryBytes(BackupRoot, ct) : 0L, ct);

    public async Task<List<StoredBackup>> StorageAsync(CancellationToken ct = default)
    {
        var registry = await slots.LoadAsync(ct);
        var result = new List<StoredBackup>();
        foreach (var slot in registry.Slots)
        {
            var entries = await ListWorldAsync(registry, slot.Id, ct);
            result.AddRange(Describe(slot, entries));
        }
        result.AddRange(await Task.Run(() => DeletedCopies(registry), ct));
        return result;
    }

    private static IEnumerable<StoredBackup> Describe(SaveSlot slot, IReadOnlyList<BackupEntry> entries)
    {
        var newest = entries.GroupBy(x => x.Kind).ToDictionary(g => g.Key, g => g.Max(x => x.CapturedAt));
        return entries.Select(x => new StoredBackup(slot.Id, slot.Tag, x,
            x.Kind != BackupKind.Native && x.HasManagerManifest && x.CapturedAt < newest[x.Kind]));
    }

    private List<StoredBackup> DeletedCopies(SaveSlotRegistry registry)
    {
        var result = new List<StoredBackup>();
        if (!Directory.Exists(BackupRoot)) return result;
        PathSafety.RejectReparse(BackupRoot);
        foreach (var root in Directory.EnumerateDirectories(BackupRoot))
        {
            var uid = Path.GetFileName(root);
            if (!Guid.TryParseExact(uid, "N", out _)) continue;
            var registered = registry.Slots.Any(s => uid.Equals(s.WorldGuid, StringComparison.OrdinalIgnoreCase));
            PathSafety.RejectReparse(root);
            foreach (var path in registered ? Array.Empty<string>() : Directory.EnumerateDirectories(root))
            {
                if (ReadEntry(path, false) is not { HasManagerManifest: true } entry) continue;
                SnapshotManifest? manifest;
                try { manifest = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(path, "manager-manifest.json")), ManagerJson.Default.SnapshotManifest); }
                catch (JsonException) { continue; }
                if (manifest is null || !uid.Equals(manifest.WorldUid, StringComparison.OrdinalIgnoreCase)) continue;
                var removable = manifest is { SchemaVersion: 1, PayloadSha256: not null, WorldOptionSha256: not null };
                result.Add(new(manifest.SlotId, $"{manifest.ManagementTag} · 未登记 · {uid}", entry, removable, uid));
            }
            foreach (var path in Directory.EnumerateDirectories(root, "before-delete-*"))
            {
                var name = Path.GetFileName(path);
                if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^before-delete-[0-9]{8}-[0-9]{6}-[0-9]{3}-[a-f0-9]{32}\z")) continue;
                RejectReparsePoints(path);
                var file = Path.Combine(path, "manager-delete-manifest.json");
                if (!File.Exists(file)) continue;
                DeleteWorldSnapshotManifest? m;
                try { m = JsonSerializer.Deserialize(File.ReadAllBytes(file), ManagerJson.Default.DeleteWorldSnapshotManifest); }
                catch (JsonException) { continue; }
                if (m is not { SchemaVersion: 1, FilesSha256.Count: > 0 } ||
                    !uid.Equals(m.WorldUid, StringComparison.OrdinalIgnoreCase)) continue;
                var bytes = DirectoryBytes(path);
                result.Add(new(m.SlotId, $"{m.Label} · {(registered ? "已登记" : "已删除")} · {uid}", new BackupEntry(BackupKind.DeletedWorld,
                    "删除恢复副本", name, m.CreatedUtc, m.CreatedUtc.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    CountPlayerSaves(Path.Combine(path, "parked", uid)), bytes / 1048576d, path), true) { AlreadyRegistered = registered });
            }
        }
        return result;
    }

    public Task<WorldImportResult> RestoreDeletedAsync(StoredBackup selected, WorldImportService importer, CancellationToken ct = default) =>
        ServerOperations.For(context).RunAsync(async () =>
        {
            RequireCleanupAllowed();
            processes.RequireStopped();
            var registry = await slots.LoadAsync(ct);
            if (importer.Context != context || !selected.CanRestore || !DeletedCopies(registry).Contains(selected))
                throw new InvalidOperationException("恢复副本已变化或世界已登记，请刷新列表。");
            var path = selected.Entry.Path;
            var (slot, manifest) = VerifyDeletedCopy(path);
            var profilePath = Path.Combine(path, "metadata", Path.GetFileName(context.StatePaths.WorldProfilePath(slot.Id)));
            var profile = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(profilePath, ct), ManagerJson.Default.WorldSettingsProfile)
                ?? throw new InvalidDataException("副本缺少有效设置档。");
            var prepared = await worldSettings.PrepareProfileSnapshotAsync(slot, profile, ct);
            return await importer.ImportCoreAsync(Path.Combine(path, "parked", slot.WorldGuid), slot.WorldGuid, manifest.Label,
                new(ExistingWorldSettingsMode.Custom, CustomValues: prepared.Values), ct, slot.Id, () =>
                {
                    var current = ValidateDeleteWorldSnapshot(path, slot);
                    if (!HashMapsEqual(manifest.FilesSha256, current.FilesSha256))
                        throw new InvalidOperationException("恢复期间副本已变化。");
                });
        }, ct);

    private (SaveSlot Slot, DeleteWorldSnapshotManifest Manifest) VerifyDeletedCopy(string path)
    {
        var m = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(path, "manager-delete-manifest.json")),
            ManagerJson.Default.DeleteWorldSnapshotManifest) ?? throw new InvalidDataException("恢复清单缺失。");
        var slot = new SaveSlot { Id = m.SlotId, Tag = m.Label, WorldGuid = Path.GetFileName(Path.GetDirectoryName(path)!), ParkedFolder = m.ParkedFolder };
        var verified = ValidateDeleteWorldSnapshot(path, slot);
        if (Walk(path).Count(x => !x.IsDirectory) != verified.FilesSha256.Count + 1)
            throw new InvalidOperationException("恢复副本包含未登记文件，已取消操作。");
        return (slot, verified);
    }

    private void RequireCleanupAllowed()
    {
        if (File.Exists(context.StatePaths.PendingOperationPath) || SteamCmdProvider.IsUpdatePending(context.ServerPaths.ServerRoot))
            throw new InvalidOperationException("有未完成的操作，请恢复后再清理。");
    }

    public Task RemoveOldAsync(StoredBackup selected) => RemoveBatchAsync([selected]);

    public Task RemoveBatchAsync(IReadOnlyList<StoredBackup> selected) =>
        ServerOperations.For(context).RunAsync(async () =>
            await RemoveVerifiedAsync(await slots.LoadAsync(), selected.Distinct().ToArray(), automatic: false));

    private async Task RemoveVerifiedAsync(SaveSlotRegistry registry, StoredBackup[] selected, bool automatic)
    {
        RequireCleanupAllowed();
        var verified = new List<(string Path, Dictionary<string, string> Files)>();
        (string Path, Dictionary<string, string> Files) Check(BackupEntry entry, int slotId, string uid)
        {
            var path = ValidateSource("", uid, entry);
            RejectReparsePoints(path);
            var manifest = ValidateSnapshotManifest(path, slotId, uid, true)!;
            if (manifest.SchemaVersion != 1 || manifest.PayloadSha256 is null || manifest.WorldOptionSha256 is null ||
                manifest.SnapshotType != (entry.Kind == BackupKind.PreUpdate ? "pre-update" : "before-rollback") ||
                Walk(path).Count(x => !x.IsDirectory) != manifest.PayloadSha256.Count + manifest.WorldOptionSha256.Count + 1)
                throw new InvalidOperationException("快照无法完整验证，已取消清理。");
            var expected = new Dictionary<string, string>(manifest.PayloadSha256, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in manifest.WorldOptionSha256) expected.Add(pair.Key, pair.Value);
            expected.Add("manager-manifest.json", HashFile(Path.Combine(path, "manager-manifest.json")));
            return (path, expected);
        }

        var archived = selected.Where(x => x.ArchivedUid is not null).ToArray();
        if (archived.Length > 0)
        {
            if (automatic) throw new InvalidOperationException("未登记世界的历史快照只能手动清理。");
            await Task.Run(() =>
            {
                var current = DeletedCopies(registry).ToHashSet();
                foreach (var item in archived)
                {
                    if (!item.CanRemove || !current.Contains(item)) throw new InvalidOperationException("历史快照已变化，请重新选择。");
                    verified.Add(Check(item.Entry, item.SlotId, item.ArchivedUid!));
                }
            });
        }
        foreach (var group in selected.Where(x => x.ArchivedUid is null).GroupBy(x => (x.SlotId, x.Entry.Kind)))
        {
            if (group.Key.Kind == BackupKind.DeletedWorld && !automatic)
            {
                await Task.Run(() =>
                {
                    var copies = DeletedCopies(registry);
                    foreach (var item in group)
                    {
                        if (!copies.Contains(item)) throw new InvalidOperationException("恢复副本已变化，请重新选择。");
                        var path = item.Entry.Path;
                        var (_, m) = VerifyDeletedCopy(path);
                        var expected = new Dictionary<string, string>(m.FilesSha256, StringComparer.OrdinalIgnoreCase)
                        {
                            ["manager-delete-manifest.json"] = HashFile(Path.Combine(path, "manager-delete-manifest.json"))
                        };
                        verified.Add((path, expected));
                    }
                });
                continue;
            }
            if (group.Key.Kind is not (BackupKind.PreUpdate or BackupKind.Protection))
                throw new InvalidOperationException("不支持清理这类备份。");
            var slot = slots.GetSlot(registry, group.Key.SlotId);
            var entries = await ListWorldAsync(registry, slot.Id, default, includeNative: false);
            var current = Describe(slot, entries).Where(x => x.Entry.Kind == group.Key.Kind).ToList();
            if (group.Any(x => !x.CanRemove || !current.Contains(x)))
                throw new InvalidOperationException("请保留每类最新快照，或重新检查列表。");
            await Task.Run(() =>
            {
                var latest = current.First().Entry;
                var root = context.StatePaths.WorldBackupRoot(slot.WorldGuid);
                var newest = Directory.EnumerateDirectories(root).Select(Path.GetFileName)
                    .Where(name => IsValidName(latest.Kind, name!)).Max(StringComparer.Ordinal);
                if (newest != latest.Name) throw new InvalidOperationException("最新快照不完整，已保留旧快照。");
                Check(latest, slot.Id, slot.WorldGuid);
                foreach (var item in group) verified.Add(Check(item.Entry, slot.Id, slot.WorldGuid));
            });
        }
        await Task.Run(async () =>
        {
            foreach (var (path, known) in verified)
            {
                RequireCleanupAllowed();
                try { DeleteVerifiedTree(path, known); }
                finally { InvalidateStorage(); }
                await log.WriteAsync($"Removed snapshot (automatic={automatic}): {path}");
            }
        });
    }

    // Reuse only a fully verified snapshot of the same world, overrides and settings.
    internal Task<string?> FindMatchingSnapshotAsync(SaveSlotRegistry registry, int slotId, CancellationToken ct) =>
        Task.Run(async () =>
        {
            var slot = slots.GetSlot(registry, slotId);
            var root = context.StatePaths.WorldBackupRoot(slot.WorldGuid);
            if (!Directory.Exists(root)) return null;
            PathSafety.RejectReparse(root);
            var path = Directory.EnumerateDirectories(root, "pre-update-*")
                .Where(x => IsValidName(BackupKind.PreUpdate, Path.GetFileName(x))).OrderDescending().FirstOrDefault();
            if (path is null) return null;
            var world = Path.Combine(slots.GetSlotPath(registry, slotId), slot.WorldGuid);
            RejectReparsePoints(world);
            ct.ThrowIfCancellationRequested();
            SnapshotManifest? manifest;
            try
            {
                RejectReparsePoints(path);
                manifest = ValidateSnapshotManifest(path, slotId, slot.WorldGuid, true);
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { return null; }
            if (manifest?.PayloadSha256 is null || manifest.WorldOptionSha256 is null ||
                !IsValidBackup(path) || !HashMapsEqual(manifest.WorldOptionSha256, OptionHashes(world)) ||
                !HashMapsEqual(manifest.PayloadSha256, PayloadHashes(world))) return null;
            var profile = await worldSettings.LoadProfileAsync(slot.Id, slot.WorldGuid, ct);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(profile, ManagerJson.Default.WorldSettingsProfile);
            return manifest.WorldSettingsProfileHash == Convert.ToHexString(SHA256.HashData(bytes)) ? path : null;
        }, ct);
}
