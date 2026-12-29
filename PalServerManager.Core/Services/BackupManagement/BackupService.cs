using static HaoHaoTianTian.PalHR.Services.FileTreeService;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed partial class BackupService(PalContext context, ServerProcessService processes, SaveSlotService slots, WorldSettingsService worldSettings, SafeFileService files, LoggingService log,
    Action<BackupCheckpoint, string>? checkpoint = null, Func<string, long, bool>? capacityProbe = null, Func<string, string>? volumeIdentity = null)
{
    public Task<IReadOnlyList<BackupEntry>> ListAsync(SaveSlotRegistry registry, CancellationToken cancellationToken = default) =>
        ListWorldAsync(registry, registry.ActiveSlotId, cancellationToken);

    private async Task<IReadOnlyList<BackupEntry>> ListWorldAsync(SaveSlotRegistry registry, int slotId, CancellationToken cancellationToken, bool includeNative = true) =>
        await Task.Run(() =>
        {
            var worldGuid = slots.GetSlot(registry, slotId).WorldGuid;
            var worldPath = Path.Combine(slots.GetSlotPath(registry, slotId), worldGuid);
            var sources = new[]
            {
                (BackupKind.Native, context.ServerPaths.BuiltInBackupRoot(worldPath)),
                (BackupKind.Protection, context.StatePaths.WorldBackupRoot(worldGuid))
            };
            var result = new List<BackupEntry>();
            foreach (var source in sources)
            {
                if (!includeNative && source.Item1 == BackupKind.Native) continue;
                if (!Directory.Exists(source.Item2)) continue;
                PathSafety.RejectReparse(source.Item2);
                foreach (var folder in Directory.EnumerateDirectories(source.Item2))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var native = source.Item1 == BackupKind.Native;
                    if (!native && ReadSnapshotInfo(folder, worldGuid)?.SlotId != slotId) continue;
                    if (ReadEntry(folder, native) is { } entry) result.Add(entry);
                }
            }
            return (IReadOnlyList<BackupEntry>)result.OrderByDescending(entry => entry.CapturedAt).ToArray();
        }, cancellationToken);

    // Listing needs the original slot as well as the UID. Restore and removal still verify the full snapshot.
    private static SnapshotManifest? ReadSnapshotInfo(string folder, string uid)
    {
        var path = Path.Combine(folder, "manager-manifest.json");
        if (!File.Exists(path)) return null;
        PathSafety.RejectReparse(path);
        try
        {
            var manifest = JsonSerializer.Deserialize(File.ReadAllBytes(path), ManagerJson.Default.SnapshotManifest);
            return uid.Equals(manifest?.WorldUid, StringComparison.OrdinalIgnoreCase) ? manifest : null;
        }
        catch (JsonException) { return null; }
    }

    private static BackupEntry? ReadEntry(string folder, bool isNative)
    {
        var name = Path.GetFileName(folder);
        var kind = isNative ? BackupKind.Native : name.StartsWith("pre-update-", StringComparison.OrdinalIgnoreCase) ? BackupKind.PreUpdate : BackupKind.Protection;
        if (!IsValidName(kind, name) || !IsValidBackup(folder)) return null;
        var timestamp = isNative ? name : name[^19..];
        var pattern = isNative ? "yyyy.MM.dd-HH.mm.ss" : "yyyyMMdd-HHmmss-fff";
        if (!DateTime.TryParseExact(timestamp, pattern, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return null;
        var capturedAt = new DateTimeOffset(parsed);
        var bytes = DirectoryBytes(folder);
        var playerCount = CountPlayerSaves(folder);
        var label = kind == BackupKind.PreUpdate ? "更新前保护" : isNative ? "游戏自动备份" : "回档前保护";
        return new BackupEntry(kind, label, name, capturedAt, capturedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), playerCount, bytes / (1024d * 1024d), folder)
        { HasManagerManifest = File.Exists(Path.Combine(folder, "manager-manifest.json")) };
    }

    public async Task<string> RestoreAsync(SaveSlotRegistry registry, BackupEntry backup, CancellationToken cancellationToken = default)
    {
        if (processes.GetSnapshot().IsRunning) throw new InvalidOperationException("回档前必须先关闭服务器。");
        var (sourcePath, manifest, profile) = await PrepareRestoreAsync(registry, backup, cancellationToken);
        var worldGuid = slots.GetSlot(registry, registry.ActiveSlotId).WorldGuid;
        var worldPath = GetActiveWorldPath(registry);
        var protectionRoot = PathSafety.RequireInside(context.StatePaths.BackupRoot, context.StatePaths.WorldBackupRoot(worldGuid));
        checkpoint?.Invoke(BackupCheckpoint.BeforeProtection, worldPath);
        var protectionPath = await CreateVerifiedSnapshotAsync(registry, registry.ActiveSlotId, worldPath, protectionRoot,
            $"before-rollback-{DateTime.Now:yyyyMMdd-HHmmss-fff}", "before-rollback", "", cancellationToken);
        var profilePath = worldSettings.GetProfilePath(registry.ActiveSlotId);
        var originalProfile = File.Exists(profilePath) ? await File.ReadAllBytesAsync(profilePath, cancellationToken) : null;

        // Both staging directories are under SaveGames, so every later rename stays on
        // the Palworld volume. The authoritative world was copied and hash-verified first.
        var token = Guid.NewGuid().ToString("N");
        var candidate = PathSafety.RequireInside(context.ServerPaths.SaveRoot, Path.Combine(context.ServerPaths.SaveRoot, $".pal-restore-candidate-{token}"));
        var oldPayload = PathSafety.RequireInside(context.ServerPaths.SaveRoot, Path.Combine(context.ServerPaths.SaveRoot, $".pal-restore-old-{token}"));
        var failedPayload = PathSafety.RequireInside(context.ServerPaths.SaveRoot, Path.Combine(context.ServerPaths.SaveRoot, $".pal-restore-failed-{token}"));
        Dictionary<string, string>? changedOriginal = null;
        var protectedHashes = PayloadHashes(protectionPath);
        var incoming = PayloadHashes(sourcePath);
        byte[]? installedProfile = null;
        void RequireProfile(byte[]? expected)
        {
            PathSafety.RejectReparse(profilePath);
            if (expected == null ? File.Exists(profilePath) :
                !File.Exists(profilePath) || !expected.AsSpan().SequenceEqual(File.ReadAllBytes(profilePath)))
                throw new InvalidOperationException("回档期间世界设置已由外部修改，已保留。");
        }
        var movedOriginal = new List<string>();
        var installed = new List<string>();
        var journal = new OperationJournalService(context, files);
        var operation = new PendingOperation { Type = "Restore", FromSlot = registry.ActiveSlotId, FromWorldUid = worldGuid,
            ToSlot = registry.ActiveSlotId, ToWorldUid = worldGuid };
        await journal.WriteAsync(operation, "ProtectionVerified", cancellationToken);
        await log.WriteAsync($"Restoring save {registry.ActiveSlotId} from {backup.Kind} backup '{backup.Name}'. Protection snapshot: {protectionPath}", cancellationToken);
        try
        {
            EnsureCapacity(context.ServerPaths.SaveRoot, PayloadBytes(sourcePath));
            Directory.CreateDirectory(candidate);
            CopyPayload(sourcePath, candidate, cancellationToken);
            checkpoint?.Invoke(BackupCheckpoint.AfterCopyBeforeVerify, candidate);
            RequireTree(candidate, incoming);
            if (manifest is not null) ValidateManifestPayload(manifest, candidate);
            VerifyPayload(worldPath, protectionPath);
            await journal.WriteAsync(operation, "CandidateVerified", cancellationToken);
            processes.RequireStopped();
            checkpoint?.Invoke(BackupCheckpoint.BeforeActiveReplace, worldPath);
            Directory.CreateDirectory(oldPayload);
            foreach (var item in EnumeratePayload(worldPath).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(item);
                MoveItem(item, Path.Combine(oldPayload, name));
                movedOriginal.Add(name);
                checkpoint?.Invoke(BackupCheckpoint.DuringRestore, name);
            }
            RejectReparsePoints(oldPayload);
            var stagedHashes = PayloadHashes(oldPayload);
            if (!HashMapsEqual(stagedHashes, protectedHashes))
            {
                changedOriginal = stagedHashes;
                throw new InvalidOperationException("快照完成后原世界已变化，已取消回档。");
            }
            await journal.WriteAsync(operation, "OriginalStaged", cancellationToken);
            foreach (var item in Directory.EnumerateFileSystemEntries(candidate).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(item);
                MoveItem(item, Path.Combine(worldPath, name));
                installed.Add(name);
                checkpoint?.Invoke(BackupCheckpoint.DuringRestore, name);
            }
            if (!HashMapsEqual(incoming, PayloadHashes(worldPath)))
                throw new InvalidOperationException("回档期间存档内容已变化。");
            if (profile is not null)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(profile, ManagerJson.Default.WorldSettingsProfile);
                await files.WriteBytesAsync(profilePath, bytes, keepPrevious: true, cancellationToken: cancellationToken,
                    beforeCommit: () => RequireProfile(originalProfile));
                installedProfile = bytes;
            }
            await new PalServerBuildService(context, files).InvalidateAsync(worldGuid, cancellationToken);
            await journal.WriteAsync(operation, "WorldVerified", cancellationToken);
        }
        catch (Exception restoreError)
        {
            try
            {
                checkpoint?.Invoke(BackupCheckpoint.DuringRecovery, worldPath);
                if (installed.Count > 0) Directory.CreateDirectory(failedPayload);
                foreach (var name in installed)
                    if (File.Exists(Path.Combine(worldPath, name)) || Directory.Exists(Path.Combine(worldPath, name)))
                        MoveItem(Path.Combine(worldPath, name), Path.Combine(failedPayload, name));
                foreach (var name in movedOriginal)
                    MoveItem(Path.Combine(oldPayload, name), Path.Combine(worldPath, name));
                if (changedOriginal is null) VerifyPayload(protectionPath, worldPath);
                else if (!HashMapsEqual(changedOriginal, PayloadHashes(worldPath)))
                    throw new IOException("恢复暂存世界时文件再次发生变化。");
                if (installedProfile != null)
                {
                    if (originalProfile == null) worldSettings.RemoveCreatedProfile(registry.ActiveSlotId, installedProfile);
                    else await files.WriteBytesAsync(profilePath, originalProfile, keepPrevious: true,
                        beforeCommit: () => RequireProfile(installedProfile));
                }
                foreach (var folder in new[] { failedPayload, candidate }.Where(Directory.Exists))
                    DeleteVerifiedTree(folder, incoming, partial: true);
                if (Directory.Exists(oldPayload)) Directory.Delete(oldPayload);
                journal.Complete();
                await log.WriteAsync($"Restore failed; original world verified and recovered. Protection snapshot: {protectionPath}", CancellationToken.None);
                throw new InvalidOperationException($"回档失败，原存档已恢复：{restoreError.Message}", restoreError);
            }
            catch (InvalidOperationException error) when (ReferenceEquals(error.InnerException, restoreError)) { throw; }
            catch (Exception recoveryError)
            {
                await log.WriteAsync($"Restore and recovery failed; journal and staging preserved: {recoveryError.Message}", CancellationToken.None);
                throw new AggregateException("回档失败，无法确认全部恢复数据，已保留事务记录和临时目录；请核查后再启动服务器。", restoreError, recoveryError);
            }
        }
        // Cleanup is deliberately outside the rollback catch. A cleanup failure must
        // never attempt recovery from a partly deleted old-payload directory.
        Directory.Delete(candidate);
        DeleteVerifiedTree(oldPayload, protectedHashes);
        journal.Complete();
        await MaintainAsync(registry.ActiveSlotId, protectionPath);
        await log.WriteAsync($"Save {registry.ActiveSlotId} was restored successfully. Existing WorldOption files and native backup history were preserved.", cancellationToken);
        return protectionPath;
    }

    public async Task<BackupEntry> CreatePreUpdateSnapshotAsync(SaveSlotRegistry registry, int slotId, string buildId, CancellationToken cancellationToken = default, IProgress<string>? progress = null)
    {
        if (processes.GetSnapshot().IsRunning) throw new InvalidOperationException("更新前保护快照必须在服务器启动前创建。");
        slots.ValidateSlot(registry, slotId);
        var slot = slots.GetSlot(registry, slotId);
        var worldPath = Path.Combine(slots.GetSlotPath(registry, slotId), slot.WorldGuid);
        var root = PathSafety.RequireInside(context.StatePaths.BackupRoot, context.StatePaths.WorldBackupRoot(slot.WorldGuid));
        var name = $"pre-update-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
        var destination = await Task.Run(() => CreateVerifiedSnapshotAsync(registry, slotId, worldPath, root, name, "pre-update", buildId, cancellationToken, progress), cancellationToken);
        var size = DirectoryBytes(destination, cancellationToken) / (1024d * 1024d);
        var count = CountPlayerSaves(destination);
        await MaintainAsync(slotId, destination);
        await log.WriteAsync($"Created pre-update snapshot for save {slot.Id}, world {slot.WorldGuid}, build {buildId}: {destination}", cancellationToken);
        return new BackupEntry(BackupKind.PreUpdate, "更新前保护", name, DateTimeOffset.Now, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), count, size, destination) { HasManagerManifest = true };
    }

    public async Task<string> CreateDeleteWorldSnapshotAsync(SaveSlotRegistry registry, SaveSlot slot, CancellationToken cancellationToken = default)
    {
        if (processes.GetSnapshot().IsRunning) throw new InvalidOperationException("服务器运行时不能创建删除保护快照。");
        if (slot.Id == registry.ActiveSlotId) throw new InvalidOperationException("不能删除当前存档。");
        var source = PathSafety.RequireInside(context.ServerPaths.SaveRoot, slots.GetSlotPath(registry, slot.Id));
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"找不到停放存档：{source}");
        RejectReparsePoints(source);
        var root = PathSafety.RequireInside(context.StatePaths.BackupRoot, context.StatePaths.WorldBackupRoot(slot.WorldGuid));
        var name = $"before-delete-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}";
        var final = PathSafety.RequireInside(root, Path.Combine(root, name));
        var incomplete = PathSafety.RequireInside(root, Path.Combine(root, $".incomplete-{name}"));
        var metadata = DeleteMetadataPaths(slot.Id);
        var bytes = DirectoryBytes(source, cancellationToken)
                    + metadata.Where(File.Exists).Sum(path => new FileInfo(path).Length);
        EnsureCapacity(root, bytes);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(incomplete);
        try
        {
            CopyItem(source, Path.Combine(incomplete, "parked"), cancellationToken);
            var metadataRoot = Path.Combine(incomplete, "metadata");
            Directory.CreateDirectory(metadataRoot);
            foreach (var path in metadata.Where(File.Exists)) CopyItem(path, Path.Combine(metadataRoot, Path.GetFileName(path)), cancellationToken);
            checkpoint?.Invoke(BackupCheckpoint.AfterCopyBeforeVerify, incomplete);
            var expected = HashDeleteSources(source, metadata);
            var actual = HashDeleteSnapshot(incomplete);
            if (!HashMapsEqual(expected, actual)) throw new InvalidOperationException("删除保护快照的文件校验失败；存档未删除。");
            var manifest = new DeleteWorldSnapshotManifest
            {
                SlotId = slot.Id, Label = slot.Tag, WorldUid = slot.WorldGuid, ParkedFolder = slot.ParkedFolder,
                FilesSha256 = actual
            };
            await files.WriteJsonAsync(Path.Combine(incomplete, "manager-delete-manifest.json"), manifest, keepPrevious: false, cancellationToken: cancellationToken);
            ValidateDeleteWorldSnapshot(incomplete, slot);
            checkpoint?.Invoke(BackupCheckpoint.BeforePublish, incomplete);
            MoveItem(incomplete, final);
            InvalidateStorage();
            await log.WriteAsync($"Created verified delete snapshot for save {slot.Id}, world {slot.WorldGuid}: {final}", cancellationToken);
            return final;
        }
        catch
        {
            // Incomplete copies are deliberately retained for diagnosis; they
            // are never presented as a valid protective snapshot.
            throw;
        }
    }

    public DeleteWorldSnapshotManifest ValidateDeleteWorldSnapshot(string snapshot, SaveSlot slot)
    {
        var root = PathSafety.RequireInside(context.StatePaths.WorldBackupRoot(slot.WorldGuid), snapshot);
        var path = Path.Combine(root, "manager-delete-manifest.json");
        RejectReparsePoints(root);
        var manifest = JsonSerializer.Deserialize(File.ReadAllBytes(path), ManagerJson.Default.DeleteWorldSnapshotManifest)
            ?? throw new InvalidOperationException("删除保护快照清单为空。");
        if (manifest.SlotId != slot.Id || !string.Equals(manifest.WorldUid, slot.WorldGuid, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(manifest.ParkedFolder, slot.ParkedFolder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("删除保护快照与所选存档身份不匹配。");
        if (!HashMapsEqual(manifest.FilesSha256, HashDeleteSnapshot(root)))
            throw new InvalidOperationException("删除保护快照清单的 SHA-256 校验失败。");
        return manifest;
    }

    public void RestoreDeletedWorldData(string snapshot, SaveSlot slot, string destination)
    {
        ValidateDeleteWorldSnapshot(snapshot, slot);
        var safeDestination = PathSafety.RequireInside(context.ServerPaths.SaveRoot, destination);
        if (Directory.Exists(safeDestination) || File.Exists(safeDestination)) throw new IOException("恢复位置已存在，不能覆盖其他存档。");
        var temporary = PathSafety.RequireInside(context.ServerPaths.SaveRoot,
            Path.Combine(context.ServerPaths.SaveRoot, $".pal-delete-restore-{Guid.NewGuid():N}"));
        CopyItem(Path.Combine(snapshot, "parked"), temporary, CancellationToken.None);
        if (!HashMapsEqual(HashDirectory(Path.Combine(snapshot, "parked")), HashDirectory(temporary)))
            throw new InvalidOperationException("删除事务回滚时，世界数据复制校验失败。");
        Directory.Move(temporary, safeDestination);
    }

    internal void RequireDeleteSourcesUnchanged(DeleteWorldSnapshotManifest snapshot, string staged)
    {
        RejectReparsePoints(staged);
        if (!HashMapsEqual(snapshot.FilesSha256, HashDeleteSources(staged, DeleteMetadataPaths(snapshot.SlotId))))
            throw new InvalidOperationException("快照完成后存档或管理数据已变化，已取消删除。");
    }

    internal static HashSet<string> VerifyStagedWorld(DeleteWorldSnapshotManifest snapshot, string staged, bool partial = false)
    {
        RejectReparsePoints(staged);
        var actual = HashDirectory(staged);
        if ((!partial && snapshot.FilesSha256.Keys.Count(k => k.StartsWith("parked/", StringComparison.Ordinal)) != actual.Count) ||
            actual.Any(item => !snapshot.FilesSha256.TryGetValue("parked/" + item.Key, out var hash) || hash != item.Value))
            throw new InvalidOperationException("暂存世界内容发生变化，已停止清理。");
        return actual.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private string[] DeleteMetadataPaths(int slotId)
    {
        var paths = new[]
        {
            context.StatePaths.RegistryPath, context.StatePaths.BuildStatePath,
            context.StatePaths.PlayerActivityPath, context.StatePaths.WorldProfilePath(slotId)
        };
        return paths.Concat(paths.Select(path => path + ".previous")).ToArray();
    }

    public static void RejectReparsePoints(string root) => FileTreeService.RejectReparseTree(root);

    private static Dictionary<string, string> HashDeleteSources(string parked, IEnumerable<string> metadata)
    {
        var map = HashDirectory(parked).ToDictionary(pair => "parked/" + pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var path in metadata.Where(File.Exists)) map["metadata/" + Path.GetFileName(path)] = HashFile(path);
        return map;
    }

    private static Dictionary<string, string> HashDeleteSnapshot(string root)
    {
        var metadata = Path.Combine(root, "metadata");
        return HashDeleteSources(Path.Combine(root, "parked"),
            Directory.Exists(metadata) ? Directory.EnumerateFiles(metadata) : []);
    }

    private async Task<string> CreateVerifiedSnapshotAsync(SaveSlotRegistry registry, int slotId, string worldPath,
        string root, string name, string type, string buildId, CancellationToken cancellationToken, IProgress<string>? progress = null)
    {
        if (!IsValidBackup(worldPath)) throw new InvalidOperationException("当前世界缺少非空的 Level.sav 和 LevelMeta.sav，或 Players 路径不是目录。");
        var total = PayloadBytes(worldPath);
        EnsureCapacity(root, total);
        Directory.CreateDirectory(root);
        var final = PathSafety.RequireInside(root, Path.Combine(root, name));
        if (Directory.Exists(final)) throw new IOException($"保护快照已存在：{final}");
        var incomplete = PathSafety.RequireInside(root, Path.Combine(root, $".incomplete-{name}-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(incomplete);
        // An interrupted or failed copy remains visibly incomplete and is never
        // listed as a valid backup. The authoritative world is untouched.
        long copied = 0, next = 0;
        int count = 0;
        CopyPayload(worldPath, incomplete, cancellationToken, target =>
        {
            if (progress is null) return;
            count++;
            copied += new FileInfo(target).Length;
            if (Environment.TickCount64 < next) return;
            next = Environment.TickCount64 + 200;
            progress.Report($"正在创建保护快照 · {count} 个文件 · {copied / 1048576d:N1} / {total / 1048576d:N1} MB");
        });
        progress?.Report("正在核对存档内容和快照清单…");
        // Archive local overrides separately. Restore must retain the live overrides.
        foreach (var nameInWorld in WorldOptionService.FileNames)
        {
            var source = PathSafety.RequireInside(worldPath, Path.Combine(worldPath, nameInWorld));
            if (File.Exists(source)) File.Copy(source, Path.Combine(incomplete, nameInWorld));
        }
        // A freshly created world has no player saves and may not have a Players directory yet.
        Directory.CreateDirectory(Path.Combine(incomplete, "Players"));
        checkpoint?.Invoke(BackupCheckpoint.AfterCopyBeforeVerify, incomplete);
        VerifyPayload(worldPath, incomplete);
        await CreateManifestAsync(registry, slotId, worldPath, type, buildId, incomplete, cancellationToken);
        ValidateSnapshotManifest(incomplete, slotId, slots.GetSlot(registry, slotId).WorldGuid, required: true);
        checkpoint?.Invoke(BackupCheckpoint.BeforePublish, incomplete);
        MoveItem(incomplete, final); // same Manager-state volume; publish only after verification
        InvalidateStorage();
        return final;
    }

    private void EnsureCapacity(string destination, long payloadBytes) =>
        FileTreeService.EnsureCapacity(destination, payloadBytes, capacityProbe);

    private void CopyPayload(string source, string destination, CancellationToken cancellationToken, Action<string>? copied = null)
    {
        foreach (var item in EnumeratePayload(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            CopyItem(item, Path.Combine(destination, Path.GetFileName(item)), cancellationToken, copied);
        }
    }

    private void VerifyPayload(string source, string destination)
    {
        if (!IsValidBackup(source) || !IsValidBackup(destination)) throw new InvalidOperationException("快照缺少非空的 Level.sav 和 LevelMeta.sav，或 Players 路径不是目录。");
        var expected = PayloadHashes(source);
        var actual = PayloadHashes(destination);
        if (!HashMapsEqual(expected, actual))
            throw new InvalidOperationException("快照文件数量或 SHA-256 校验不匹配；原存档未被替换。");
    }

    private static SnapshotManifest? ValidateSnapshotManifest(string path, int slotId, string uid, bool required)
    {
        var manifestPath = Path.Combine(path, "manager-manifest.json");
        if (!File.Exists(manifestPath))
        {
            if (required) throw new InvalidOperationException("管理器备份缺少清单。");
            return null;
        }
        var manifest = JsonSerializer.Deserialize(File.ReadAllBytes(manifestPath), ManagerJson.Default.SnapshotManifest)
            ?? throw new InvalidOperationException("管理器备份清单为空。");
        if (manifest.SlotId != slotId || !string.Equals(manifest.WorldUid, uid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("备份清单与当前存档不匹配。");
        if (manifest.WorldSettingsProfile is null ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest.WorldSettingsProfile, ManagerJson.Default.WorldSettingsProfile))),
                manifest.WorldSettingsProfileHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("备份清单的世界设置校验失败。");
        if (manifest.WorldOptionSha256 is not null && !HashMapsEqual(manifest.WorldOptionSha256, OptionHashes(path)))
            throw new InvalidOperationException("快照中的 WorldOption 校验失败。");
        ValidateManifestPayload(manifest, path);
        return manifest;
    }

    private static void ValidateManifestPayload(SnapshotManifest manifest, string path)
    {
        if (manifest.PayloadSha256 is not null)
        {
            var actual = PayloadHashes(path);
            if (!HashMapsEqual(actual, manifest.PayloadSha256))
                throw new InvalidOperationException("备份清单的文件哈希不匹配。");
            if (manifest.PayloadBytes != PayloadBytes(path)) throw new InvalidOperationException("备份清单的文件大小不匹配。");
        }
    }

    private static Dictionary<string, string> OptionHashes(string root) => WorldOptionService.FileNames
        .Where(name => File.Exists(Path.Combine(root, name)))
        .ToDictionary(name => name, name => HashFile(Path.Combine(root, name)));

    private static long PayloadBytes(string root) => PayloadFiles(root).Sum(path => new FileInfo(path).Length);

    private static Dictionary<string, string> PayloadHashes(string root) => PayloadFiles(root).ToDictionary(
        path => Path.GetRelativePath(root, path).Replace('\\', '/'),
        path => HashFile(path), StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> PayloadFiles(string root) => EnumeratePayload(root).SelectMany(path =>
        File.Exists(path) ? [path] : Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories));

    private string GetActiveWorldPath(SaveSlotRegistry registry)
    {
        var worldGuid = slots.GetSlot(registry, registry.ActiveSlotId).WorldGuid;
        var path = PathSafety.RequireInside(context.ServerPaths.SaveRoot, Path.Combine(context.ServerPaths.ActivePath, worldGuid));
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"找不到当前世界文件夹：{path}");
        return path;
    }

    internal async Task ValidateRestoreTargetAsync(SaveSlotRegistry registry, BackupEntry backup, CancellationToken cancellationToken)
    {
        await PrepareRestoreAsync(registry, backup, cancellationToken);
    }

    private async Task<(string SourcePath, SnapshotManifest? Manifest, WorldSettingsProfile? Profile)> PrepareRestoreAsync(
        SaveSlotRegistry registry, BackupEntry backup, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(context.StatePaths.PendingOperationPath))
            throw new InvalidOperationException("存在未完成的存档事务，已拒绝回档。");
        slots.ValidateSlot(registry, registry.ActiveSlotId);
        var slot = slots.GetSlot(registry, registry.ActiveSlotId);
        var worldPath = GetActiveWorldPath(registry);
        var sourcePath = ValidateSource(worldPath, slot.WorldGuid, backup);
        RejectReparsePoints(sourcePath);
        var manifest = ValidateSnapshotManifest(sourcePath, slot.Id, slot.WorldGuid, required: backup.Kind != BackupKind.Native);
        // Game backups and older manifests have no saved hashes to compare, but
        // verify that their payload can be read before stopping the server.
        if (manifest?.PayloadSha256 is null)
            foreach (var path in PayloadFiles(sourcePath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
                _ = await SHA256.HashDataAsync(stream, cancellationToken);
            }

        WorldSettingsProfile? profile = null;
        if (backup.RestoreWorldSettings)
        {
            if (manifest?.WorldSettingsProfile is null)
                throw new InvalidOperationException("该备份没有管理器清单，无法恢复历史世界设置。");
            profile = await worldSettings.PrepareProfileSnapshotAsync(slot, manifest.WorldSettingsProfile, cancellationToken);
        }
        var protectionRoot = context.StatePaths.WorldBackupRoot(slot.WorldGuid);
        var saveRoot = context.ServerPaths.SaveRoot;
        var liveBytes = PayloadBytes(worldPath);
        var candidateBytes = PayloadBytes(sourcePath);
        if (SameVolume(protectionRoot, saveRoot))
            EnsureCapacity(saveRoot, checked(liveBytes + candidateBytes));
        else
        {
            EnsureCapacity(protectionRoot, liveBytes);
            EnsureCapacity(saveRoot, candidateBytes);
        }
        return (sourcePath, manifest, profile);
    }

    private string ValidateSource(string worldPath, string worldGuid, BackupEntry backup)
    {
        if (!IsValidName(backup.Kind, backup.Name)) throw new InvalidOperationException("备份名称无效。");
        var root = backup.Kind == BackupKind.Native ? context.ServerPaths.BuiltInBackupRoot(worldPath) : context.StatePaths.WorldBackupRoot(worldGuid);
        var source = PathSafety.RequireInside(root, Path.Combine(root, backup.Name));
        if (!string.Equals(Path.GetFullPath(backup.Path), source, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("备份与当前世界不匹配，请重新选择。");
        if (!IsValidBackup(source)) throw new InvalidOperationException("所选备份不完整，必须包含非空的 Level.sav 和 LevelMeta.sav。");
        return source;
    }

    private static bool IsValidName(BackupKind kind, string name) =>
        kind == BackupKind.Native ? NativeNameRegex().IsMatch(name) : kind == BackupKind.PreUpdate ? PreUpdateNameRegex().IsMatch(name) : kind == BackupKind.Protection && ProtectionNameRegex().IsMatch(name);

    private static bool IsValidBackup(string path) =>
        WorldDiscoveryService.InvalidSaveFile(path) is null && !File.Exists(Path.Combine(path, "Players"));

    private static int CountPlayerSaves(string root)
    {
        var players = Path.Combine(root, "Players");
        return Directory.Exists(players)
            ? Directory.EnumerateFiles(players, "*.sav", SearchOption.TopDirectoryOnly)
                .Count(path => !Path.GetFileName(path).EndsWith("_dps.sav", StringComparison.OrdinalIgnoreCase))
            : 0;
    }

    private static IEnumerable<string> EnumeratePayload(string worldPath) =>
        Directory.EnumerateFileSystemEntries(worldPath).Where(path => !ShouldPreserve(Path.GetFileName(path)) &&
            !string.Equals(Path.GetFileName(path), "manager-manifest.json", StringComparison.OrdinalIgnoreCase));

    private static bool ShouldPreserve(string name) =>
        string.Equals(name, "backup", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "WorldOption.sav", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "WorldOptions.sav", StringComparison.OrdinalIgnoreCase);

    private async Task CreateManifestAsync(SaveSlotRegistry registry, int slotId, string worldPath, string type, string buildId, string destination, CancellationToken cancellationToken)
    {
        var slot = slots.GetSlot(registry, slotId);
        var profile = await worldSettings.LoadProfileAsync(slot.Id, slot.WorldGuid, cancellationToken);
        var profileBytes = JsonSerializer.SerializeToUtf8Bytes(profile, ManagerJson.Default.WorldSettingsProfile);
        var manifest = new SnapshotManifest
        {
            CreatedUtc = DateTimeOffset.UtcNow,
            SnapshotType = type,
            ManagerVersion = ManagerProduct.Version,
            PalServerBuildId = buildId,
            SlotId = slot.Id,
            WorldUid = slot.WorldGuid,
            ManagementTag = slot.Tag,
            WorldSettingsProfile = profile,
            WorldSettingsProfileHash = Convert.ToHexString(SHA256.HashData(profileBytes)),
            PlayerSaveCount = CountPlayerSaves(worldPath),
            WorldOptionSha256 = OptionHashes(worldPath),
            PayloadSha256 = PayloadHashes(destination),
            PayloadBytes = PayloadBytes(destination)
        };
        await files.WriteJsonAsync(Path.Combine(destination, "manager-manifest.json"), manifest, keepPrevious: false, cancellationToken: cancellationToken);
    }

    private string? Volume(string path) => volumeIdentity?.Invoke(path) ?? Path.GetPathRoot(Path.GetFullPath(path));
    private bool SameVolume(string a, string b) => string.Equals(Volume(a), Volume(b), StringComparison.OrdinalIgnoreCase);

    private void MoveItem(string source, string destination)
    {
        if (!SameVolume(source, destination))
            throw new InvalidOperationException("禁止跨卷移动存档或保护快照；必须复制并验证。");
        if (Directory.Exists(source)) Directory.Move(source, destination);
        else File.Move(source, destination);
    }

    private void CopyItem(string source, string destination, CancellationToken cancellationToken, Action<string>? copied = null) =>
        FileTreeService.Copy(source, destination, cancellationToken, target =>
        {
            checkpoint?.Invoke(BackupCheckpoint.DuringCopy, target);
            copied?.Invoke(target);
        }, overwrite: true);

    [GeneratedRegex("^\\d{4}\\.\\d{2}\\.\\d{2}-\\d{2}\\.\\d{2}\\.\\d{2}$", RegexOptions.CultureInvariant)] private static partial Regex NativeNameRegex();
    [GeneratedRegex("^before-rollback-\\d{8}-\\d{6}-\\d{3}$", RegexOptions.CultureInvariant)] private static partial Regex ProtectionNameRegex();
    [GeneratedRegex("^pre-update-\\d{8}-\\d{6}-\\d{3}$", RegexOptions.CultureInvariant)] private static partial Regex PreUpdateNameRegex();
}
