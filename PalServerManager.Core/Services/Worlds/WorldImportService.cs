using static HaoHaoTianTian.PalHR.Services.FileTreeService;
using System.Text.RegularExpressions;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public enum WorldImportCheckpoint { AfterWorldOptionRename, BeforeProfileWrite, BeforeRegistryCommit }

/// <summary>Imports an explicitly selected world by verified copy, or safely adopts an existing canonical parked slot.</summary>
public sealed class WorldImportService(
    PalContext context, ServerProcessService processes, SaveSlotService slots,
    WorldSettingsService settings, WorldIdentityAuditService identity,
    WorldDiscoveryService discovery, WorldOptionService worldOptions,
    OperationJournalService journal, LoggingService log,
    Action<WorldImportCheckpoint>? checkpoint = null, Func<bool>? serverRunning = null)
{
    internal PalContext Context => context;
    private bool IsRunning() => serverRunning?.Invoke() ?? processes.GetSnapshot().IsRunning;

    public Task<WorldImportResult> ImportAsync(string sourcePath, string expectedUid, string tag,
        ExistingWorldSettingsChoice sourceSettings, CancellationToken cancellationToken = default) =>
        ServerOperations.For(context).RunAsync(() => ImportCoreAsync(sourcePath, expectedUid, tag, sourceSettings, cancellationToken), cancellationToken);

    // Caller holds the installation writer lock during verification and import.
    internal async Task<WorldImportResult> ImportCoreAsync(string sourcePath, string expectedUid, string tag,
        ExistingWorldSettingsChoice sourceSettings, CancellationToken cancellationToken, int? restoredId = null, Action? verify = null)
    {
        if (IsRunning()) throw new InvalidOperationException("导入前必须关闭 PalServer。");
        if (File.Exists(context.StatePaths.PendingOperationPath)) throw new InvalidOperationException("存在未完成的存档事务，不能导入。");
        var selectedPath = Path.GetFullPath(sourcePath);
        var oldRegistry = await File.ReadAllBytesAsync(context.StatePaths.RegistryPath, cancellationToken);
        var registry = await slots.LoadAsync(cancellationToken);
        RequireOriginalRegistry(oldRegistry);
        await identity.AuditOrThrowAsync(registry, cancellationToken: cancellationToken);
        var candidate = await RequireCandidateAsync(registry, selectedPath, expectedUid, cancellationToken);
        var canonical = TryGetCanonicalAdoption(candidate, registry);
        if (canonical is not null)
            return await AdoptCanonicalAsync(registry, oldRegistry, candidate, canonical.Value.Id, canonical.Value.Tag,
                sourceSettings, cancellationToken);
        if (registry.NextSlotId < 0 || registry.NextSlotId <= registry.Slots.Max(slot => slot.Id) ||
            registry.NextSlotId == int.MaxValue)
            throw new InvalidOperationException("NextSlotId 无效，不能安全分配新编号。");

        var normalizedTag = SaveSlotService.ValidateTag(tag);
        var id = restoredId ?? registry.NextSlotId;
        if (restoredId != null && (id < 0 || id >= registry.NextSlotId || registry.Slots.Any(s => s.Id == id)))
            throw new InvalidOperationException("原存档编号无法安全复用，请核对登记。");
        var folderName = SaveSlotService.NewParkedFolderName(id, normalizedTag);
        var destination = PathSafety.RequireInside(context.ServerPaths.SaveRoot,
            Path.Combine(context.ServerPaths.SaveRoot, folderName));
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException($"规范停放目录已存在，不能覆盖：{destination}");
        var values = await settings.ResolveExistingWorldSourceAsync(sourceSettings, registry, cancellationToken);
        var slot = new SaveSlot { Id = id, Tag = normalizedTag,
            WorldGuid = candidate.WorldUid!, ParkedFolder = folderName,
            CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O") };
        var profilePath = settings.GetProfilePath(slot.Id);
        if (File.Exists(profilePath) || File.Exists(profilePath + ".previous"))
            throw new InvalidOperationException("目标编号已有设置档或历史文件；拒绝覆盖。");

        var worldSource = candidate.WorldPath!;
        BackupService.RejectReparsePoints(worldSource); // Deep checks belong to copy, not Rescan.
        var sourceHashes = HashDirectory(worldSource);
        var desired = new SaveSlotRegistry { Version = registry.Version, ActiveSlotId = registry.ActiveSlotId,
            NextSlotId = Math.Max(registry.NextSlotId, checked(slot.Id + 1)), Slots = registry.Slots.Concat([slot]).ToList() };
        RequireOriginalRegistry(oldRegistry);
        var staging = PathSafety.RequireInside(context.ServerPaths.SaveRoot,
            Path.Combine(context.ServerPaths.SaveRoot, $".pal-import-{Guid.NewGuid():N}"));
        var publishedWorld = Path.Combine(destination, slot.WorldGuid);
        var operation = new PendingOperation { Type = "ImportWorld", FromSlot = registry.ActiveSlotId,
            FromWorldUid = registry.Slots.Single(item => item.Id == registry.ActiveSlotId).WorldGuid,
            ToSlot = slot.Id, ToWorldUid = slot.WorldGuid, SourcePath = worldSource, QuarantinePath = destination };
        var journalCreated = false;
        Dictionary<string, string>? publishedHashes = null;
        try
        {
            Directory.CreateDirectory(staging);
            FileTreeService.Copy(worldSource, Path.Combine(staging, slot.WorldGuid), cancellationToken);
            if (!HashMapsEqual(sourceHashes, HashDirectory(worldSource)) ||
                !HashMapsEqual(sourceHashes, HashDirectory(Path.Combine(staging, slot.WorldGuid))))
                throw new InvalidOperationException("复制后的文件校验失败，未登记导入存档。");
            if (IsRunning()) throw new InvalidOperationException("复制期间 PalServer 已启动，已取消导入。");
            await RequireCandidateAsync(registry, selectedPath, expectedUid, cancellationToken);

            await journal.WriteAsync(operation, "CopiedAndVerified", cancellationToken);
            journalCreated = true;
            Directory.Move(staging, destination); // Publish on the destination SaveGames volume.
            await journal.WriteAsync(operation, "Published", cancellationToken);
            foreach (var conflict in worldOptions.Detect(desired, slot.Id))
                await worldOptions.BackupAndDisableAsync(conflict, cancellationToken);
            publishedHashes = HashDirectory(publishedWorld);
            checkpoint?.Invoke(WorldImportCheckpoint.BeforeProfileWrite);
            await settings.CommitNewWorldProfileAsync(slot.Id, slot.WorldGuid, slot.Tag, values, cancellationToken);
            await settings.LoadProfileAsync(slot.Id, slot.WorldGuid, cancellationToken);
            await journal.WriteAsync(operation, "ProfilePrepared", cancellationToken);

            var beforeCommit = await File.ReadAllBytesAsync(context.StatePaths.RegistryPath, cancellationToken);
            if (IsRunning() || !oldRegistry.SequenceEqual(beforeCommit) ||
                !HashMapsEqual(sourceHashes, HashDirectory(worldSource)) ||
                !HashMapsEqual(publishedHashes, HashDirectory(publishedWorld)))
                throw new InvalidOperationException("导入期间服务器、来源或登记内容发生变化；已取消。");
            await identity.AuditOrThrowAsync(registry, checkInterruptedOperation: false, cancellationToken: cancellationToken);
            checkpoint?.Invoke(WorldImportCheckpoint.BeforeRegistryCommit);
            verify?.Invoke();
            await slots.SaveAsync(desired, cancellationToken, () => RequireOriginalRegistry(oldRegistry));
            journal.Complete();
        }
        catch (Exception original)
        {
            var recoveryErrors = new List<Exception>();
            try
            {
                var current = await slots.LoadAsync();
                if (current.Slots.Any(item => item.Id == slot.Id &&
                        item.WorldGuid.Equals(slot.WorldGuid, StringComparison.OrdinalIgnoreCase) &&
                        item.ParkedFolder.Equals(slot.ParkedFolder, StringComparison.OrdinalIgnoreCase)) &&
                    current.NextSlotId == desired.NextSlotId)
                {
                    await settings.LoadProfileAsync(slot.Id, slot.WorldGuid);
                    journal.Complete();
                    return await FinishCommittedAsync(slot, candidate, sourceHashes);
                }
                var afterFailure = await File.ReadAllBytesAsync(context.StatePaths.RegistryPath);
                if (!oldRegistry.SequenceEqual(afterFailure))
                    throw new InvalidOperationException("登记内容已变化，保留事务证据供检查。");
                if (Directory.Exists(destination))
                {
                    if (publishedHashes is null || !HashMapsEqual(publishedHashes, HashDirectory(publishedWorld)))
                        throw new InvalidOperationException("已发布目录状态不明，保留事务证据供检查。");
                    BackupService.RejectReparsePoints(destination);
                    Directory.Delete(destination, recursive: true);
                }
                if (Directory.Exists(staging))
                {
                    BackupService.RejectReparsePoints(staging);
                    Directory.Delete(staging, recursive: true);
                }
                settings.DeleteProfileIfExists(slot.Id);
                if (journalCreated) journal.Complete();
            }
            catch (Exception recoveryError) { recoveryErrors.Add(recoveryError); }
            if (recoveryErrors.Count > 0)
                throw new AggregateException("导入失败且无法验证自动回滚；保留事务证据供检查。", new[] { original }.Concat(recoveryErrors));
            throw;
        }

        return await FinishCommittedAsync(slot, candidate, sourceHashes);
    }


    private (int Id, string Tag)? TryGetCanonicalAdoption(WorldObservation candidate, SaveSlotRegistry registry)
    {
        var saveRoot = Path.GetFullPath(context.ServerPaths.SaveRoot).TrimEnd(Path.DirectorySeparatorChar);
        var source = Path.GetFullPath(candidate.FolderPath).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(Path.GetDirectoryName(source), saveRoot, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(source), "0", StringComparison.OrdinalIgnoreCase)) return null;
        var match = CanonicalFolderRegex.Match(Path.GetFileName(source));
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var id) || id < 0 || id == int.MaxValue)
            return null;
        var tag = SaveSlotService.ValidateTag(match.Groups[2].Value);
        if (!string.Equals(SaveSlotService.NewParkedFolderName(id, tag), Path.GetFileName(source), StringComparison.Ordinal))
            return null;
        // An occupied number remains registry authority; use the ordinary copy import with NextSlotId.
        return registry.Slots.Any(slot => slot.Id == id) ? null : (id, tag);
    }

    private void RequireOriginalRegistry(byte[] expected)
    {
        if (IsRunning() || !expected.AsSpan().SequenceEqual(File.ReadAllBytes(context.StatePaths.RegistryPath)))
            throw new InvalidOperationException("服务器已启动或登记已变化，已中止导入。");
    }

    private async Task<WorldImportResult> AdoptCanonicalAsync(SaveSlotRegistry registry, byte[] oldRegistry, WorldObservation candidate,
        int slotId, string tag, ExistingWorldSettingsChoice sourceSettings, CancellationToken cancellationToken)
    {
        var folderName = Path.GetFileName(candidate.FolderPath.TrimEnd(Path.DirectorySeparatorChar));
        var worldSource = candidate.WorldPath!;
        BackupService.RejectReparsePoints(candidate.FolderPath);
        BackupService.RejectReparsePoints(worldSource);
        var sourceHashes = HashDirectory(worldSource);
        var values = await settings.ResolveExistingWorldSourceAsync(sourceSettings, registry, cancellationToken);
        var slot = new SaveSlot { Id = slotId, Tag = tag, WorldGuid = candidate.WorldUid!, ParkedFolder = folderName,
            CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O") };
        var profilePath = settings.GetProfilePath(slot.Id);
        if (File.Exists(profilePath) || File.Exists(profilePath + ".previous"))
            throw new InvalidOperationException("规范目录中的编号已有设置档或历史文件；不能原位接入。");
        var desired = new SaveSlotRegistry { Version = registry.Version, ActiveSlotId = registry.ActiveSlotId,
            NextSlotId = Math.Max(registry.NextSlotId, checked(slot.Id + 1)), Slots = registry.Slots.Concat([slot]).ToList() };
        var operation = new PendingOperation { Type = "AdoptCanonicalWorld", FromSlot = registry.ActiveSlotId,
            FromWorldUid = registry.Slots.Single(item => item.Id == registry.ActiveSlotId).WorldGuid,
            ToSlot = slot.Id, ToWorldUid = slot.WorldGuid, SourcePath = worldSource, QuarantinePath = candidate.FolderPath };
        RequireOriginalRegistry(oldRegistry);
        var disabledOptions = new List<(string Original, string Disabled)>();
        var journalCreated = false;
        try
        {
            await RequireCandidateAsync(registry, candidate.FolderPath, slot.WorldGuid, cancellationToken);
            await journal.WriteAsync(operation, "ValidatedInPlace", cancellationToken);
            journalCreated = true;
            foreach (var conflict in worldOptions.Detect(desired, slot.Id))
            {
                var disabled = worldOptions.Disable(conflict);
                disabledOptions.Add((conflict.FilePath, disabled));
                checkpoint?.Invoke(WorldImportCheckpoint.AfterWorldOptionRename);
                await worldOptions.LogDisabledAsync(conflict, disabled, cancellationToken);
            }
            checkpoint?.Invoke(WorldImportCheckpoint.BeforeProfileWrite);
            await settings.CommitNewWorldProfileAsync(slot.Id, slot.WorldGuid, slot.Tag, values, cancellationToken);
            await settings.LoadProfileAsync(slot.Id, slot.WorldGuid, cancellationToken);
            await journal.WriteAsync(operation, "ProfilePrepared", cancellationToken);
            var beforeCommit = await File.ReadAllBytesAsync(context.StatePaths.RegistryPath, cancellationToken);
            if (IsRunning() || !oldRegistry.SequenceEqual(beforeCommit) ||
                !SameHashesExceptDisabledOptions(sourceHashes, HashDirectory(worldSource), worldSource, disabledOptions))
                throw new InvalidOperationException("原位接入期间服务器、来源或登记内容发生变化；已取消。");
            await RequireCandidateAsync(registry, candidate.FolderPath, slot.WorldGuid, cancellationToken);
            await identity.AuditOrThrowAsync(registry, checkInterruptedOperation: false, cancellationToken: cancellationToken);
            checkpoint?.Invoke(WorldImportCheckpoint.BeforeRegistryCommit);
            await slots.SaveAsync(desired, cancellationToken, () => RequireOriginalRegistry(oldRegistry));
            journal.Complete();
        }
        catch (Exception original)
        {
            var recoveryErrors = new List<Exception>();
            try
            {
                var afterFailure = await File.ReadAllBytesAsync(context.StatePaths.RegistryPath);
                if (!oldRegistry.SequenceEqual(afterFailure))
                    throw new InvalidOperationException("登记内容已变化，保留事务证据供检查。");
                settings.DeleteProfileIfExists(slot.Id);
                foreach (var pair in disabledOptions.AsEnumerable().Reverse())
                {
                    if (!File.Exists(pair.Disabled) || File.Exists(pair.Original))
                        throw new InvalidOperationException("WorldOption 回滚状态不明确，保留事务证据供检查。");
                    File.Move(pair.Disabled, pair.Original);
                }
                if (File.Exists(profilePath) || File.Exists(profilePath + ".previous"))
                    throw new InvalidOperationException("未提交的世界设置档未能清理，保留事务证据供检查。");
                if (!HashMapsEqual(sourceHashes, HashDirectory(worldSource)))
                    throw new InvalidOperationException("原位来源未恢复到接入前状态，保留事务证据供检查。");
                if (journalCreated) journal.Complete();
            }
            catch (Exception recoveryError) { recoveryErrors.Add(recoveryError); }
            if (recoveryErrors.Count > 0)
                throw new AggregateException("原位接入失败且无法验证自动回滚；保留事务证据供检查。",
                    new[] { original }.Concat(recoveryErrors));
            throw;
        }
        string? warning = null;
        try { await log.WriteAsync($"Adopted canonical save {slot.Id} ({slot.Tag}) in place, UID {slot.WorldGuid}, folder {slot.ParkedFolder}.", CancellationToken.None); }
        catch (Exception error) { warning = $"原位接入已完成，但日志写入失败：{error.Message}"; }
        return new(slot, warning);
    }

    private static bool SameHashesExceptDisabledOptions(IReadOnlyDictionary<string, string> expected,
        IReadOnlyDictionary<string, string> actual, string worldRoot,
        IEnumerable<(string Original, string Disabled)> disabled)
    {
        var adjusted = new Dictionary<string, string>(actual, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in disabled)
        {
            var disabledKey = Path.GetRelativePath(worldRoot, pair.Disabled).Replace('\\', '/');
            if (disabledKey is not null && adjusted.Remove(disabledKey, out var hash))
                adjusted[Path.GetRelativePath(worldRoot, pair.Original).Replace('\\', '/')] = hash;
        }
        return HashMapsEqual(expected, adjusted);
    }

    private static readonly Regex CanonicalFolderRegex = new("^0 - Slot ([0-9]{3,}) - (.+)$", RegexOptions.CultureInvariant);

    private async Task<WorldImportResult> FinishCommittedAsync(SaveSlot slot, WorldObservation candidate,
        Dictionary<string, string> sourceHashes)
    {
        string? warning = null;
        try { warning = CleanupCurrentSaveGamesSource(candidate, sourceHashes); }
        catch (Exception error) { warning = $"已导入存档，但旧来源未能移除：{error.Message} 请检查重复 UID 文件夹。"; }
        try { await log.WriteAsync($"Imported save {slot.Id} ({slot.Tag}), UID {slot.WorldGuid}, canonical folder {slot.ParkedFolder}. {warning}", CancellationToken.None); }
        catch (Exception error) { warning = $"{warning} 导入已完成，但日志写入失败：{error.Message}".Trim(); }
        return new(slot, warning);
    }

    private string? CleanupCurrentSaveGamesSource(WorldObservation candidate, Dictionary<string, string> sourceHashes)
    {
        var saveRoot = Path.GetFullPath(context.ServerPaths.SaveRoot).TrimEnd(Path.DirectorySeparatorChar);
        var source = Path.GetFullPath(candidate.FolderPath).TrimEnd(Path.DirectorySeparatorChar);
        string? container = null;
        if (string.Equals(Path.GetDirectoryName(source), saveRoot, StringComparison.OrdinalIgnoreCase))
            container = source;
        else if (string.Equals(source, candidate.WorldPath, StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(source)!;
            if (string.Equals(Path.GetDirectoryName(parent), saveRoot, StringComparison.OrdinalIgnoreCase))
                container = parent;
        }
        if (container is null) return null; // External sources are never removed.
        PathSafety.RequireInside(saveRoot, container);
        PathSafety.RequireChildName(Path.GetFileName(container));
        if (!Directory.Exists(container)) return "已导入存档，但原 SaveGames 来源已消失；请检查来源目录。";
        BackupService.RejectReparsePoints(container);
        if ((!string.Equals(container, candidate.WorldPath, StringComparison.OrdinalIgnoreCase) &&
             Directory.EnumerateFileSystemEntries(container, "*", SearchOption.TopDirectoryOnly)
                 .Any(path => !string.Equals(path, candidate.WorldPath, StringComparison.OrdinalIgnoreCase))) ||
            !HashMapsEqual(sourceHashes, HashDirectory(candidate.WorldPath!)))
            return "已导入存档，但旧来源含额外内容或已变化，未自动删除；请检查重复 UID 文件夹。";
        Directory.Delete(container, recursive: true);
        return null;
    }

    private async Task<WorldObservation> RequireCandidateAsync(SaveSlotRegistry registry, string selectedPath,
        string expectedUid, CancellationToken cancellationToken)
    {
        var report = await discovery.ScanSourceAsync(selectedPath, registry, cancellationToken);
        var candidate = report.Worlds.SingleOrDefault(world =>
            string.Equals(world.FolderPath, selectedPath, StringComparison.OrdinalIgnoreCase));
        if (candidate is null || !candidate.CanImport || candidate.WorldPath is null ||
            !string.Equals(candidate.WorldUid, expectedUid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("候选存档已变化、损坏或 UID 重复；请重新扫描。");
        return candidate;
    }
}
