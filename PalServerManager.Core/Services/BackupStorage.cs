using System.Security.Cryptography;
using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;
using static HaoHaoTianTian.PalHR.Services.FileTreeService;

namespace HaoHaoTianTian.PalHR.Services;

public sealed record StoredBackup(int SlotId, string Tag, BackupEntry Entry, bool CanRemove);

public sealed partial class BackupService
{
    public string BackupRoot => context.StatePaths.BackupRoot;

    public Task<long> StorageBytesAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        if (!Directory.Exists(BackupRoot)) return 0L;
        long total = 0;
        foreach (var (path, directory) in Walk(BackupRoot))
        {
            ct.ThrowIfCancellationRequested();
            if (!directory) total += new FileInfo(path).Length;
        }
        return total;
    }, ct);

    public async Task<List<StoredBackup>> StorageAsync(CancellationToken ct = default)
    {
        var registry = await slots.LoadAsync(ct);
        var result = new List<StoredBackup>();
        foreach (var slot in registry.Slots)
        {
            var entries = await ListWorldAsync(registry, slot.Id, ct);
            var newest = entries.FirstOrDefault(IsManaged);
            foreach (var entry in entries)
                result.Add(new(slot.Id, slot.Tag, entry, IsManaged(entry) && entry != newest));
        }
        return result;
    }

    private static bool IsManaged(BackupEntry entry) => entry.Kind != BackupKind.Native && entry.HasManagerManifest;

    public async Task RemoveOldAsync(StoredBackup selected)
    {
        var registry = await slots.LoadAsync();
        await Task.Run(async () =>
        {
            var slot = slots.GetSlot(registry, selected.SlotId);
            var entries = await ListWorldAsync(registry, slot.Id, default);
            if (slot.Tag != selected.Tag || !selected.CanRemove || !IsManaged(selected.Entry) || !entries.Contains(selected.Entry))
                throw new InvalidOperationException("仅能清理旧的管理器保护快照，请重新检查列表。");
            var latest = entries.FirstOrDefault(IsManaged);
            if (latest is null || latest.CapturedAt <= selected.Entry.CapturedAt)
                throw new InvalidOperationException("必须保留最新快照。");
            var latestPath = ValidateSource("", slot.WorldGuid, latest);
            RejectReparsePoints(latestPath);
            if (ValidateSnapshotManifest(latestPath, registry, slot.Id, true) is not { PayloadSha256: not null, WorldOptionSha256: not null })
                throw new InvalidOperationException("最新快照缺少完整性信息，已保留旧快照。");
            var path = ValidateSource("", slot.WorldGuid, selected.Entry);
            RejectReparsePoints(path);
            var manifest = ValidateSnapshotManifest(path, registry, slot.Id, true)!;
            if (manifest.PayloadSha256 is null || manifest.WorldOptionSha256 is null ||
                Directory.Exists(Path.Combine(path, "backup")) || File.Exists(Path.Combine(path, "backup")))
                throw new InvalidOperationException("备份内容无法完整验证，已取消清理。");
            if (File.Exists(context.StatePaths.PendingOperationPath) || SteamCmdProvider.IsUpdatePending(context.ServerPaths.ServerRoot))
                throw new InvalidOperationException("有未完成的操作，请恢复后再清理。");
            Directory.Delete(path, recursive: true);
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
                manifest = ValidateSnapshotManifest(path, registry, slotId, true);
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { return null; }
            if (manifest?.PayloadSha256 is null || manifest.WorldOptionSha256 is null ||
                !IsValidBackup(path) || !HashMapsEqual(manifest.WorldOptionSha256, OptionHashes(world)) ||
                !HashMapsEqual(manifest.PayloadSha256, PayloadHashes(world))) return null;
            var profile = await worldSettings.LoadProfileAsync(slot.Id, slot.WorldGuid, ct);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(profile, SafeFileService.DefaultJsonOptions);
            return manifest.WorldSettingsProfileHash == Convert.ToHexString(SHA256.HashData(bytes)) ? path : null;
        }, ct);
}
