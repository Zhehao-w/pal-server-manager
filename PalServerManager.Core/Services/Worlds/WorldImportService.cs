using static HaoHaoTianTian.PalHR.Services.FileTreeService;
using System.Text.RegularExpressions;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public enum WorldImportCheckpoint { AfterWorldOptionRename, BeforeProfileWrite, BeforeRegistryCommit, FileCopied }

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
        var registry = await slots.LoadAsync(cancellationToken);
        var oldRegistry = registry.Revision!;
        await identity.AuditOrThrowAsync(registry, cancellationToken: cancellationToken);
        var candidate = await RequireCandidateAsync(registry, selectedPath, expectedUid, cancellationToken);
        var canonical = TryGetCanonicalAdoption(candidate, registry);
        var inPlace = canonical.HasValue;
        if (!inPlace && (registry.NextSlotId <= registry.Slots.Max(slot => slot.Id) || registry.NextSlotId == int.MaxValue))
            throw new InvalidOperationException("NextSlotId 无效，不能安全分配新编号。");
        var normalizedTag = canonical?.Tag ?? SaveSlotService.ValidateTag(tag);
        var id = canonical?.Id ?? restoredId ?? registry.NextSlotId;
        if (restoredId != null && (id < 0 || id >= registry.NextSlotId || registry.Slots.Any(s => s.Id == id)))
            throw new InvalidOperationException("原存档编号无法安全复用，请核对登记。");
        var folderName = SaveSlotService.NewParkedFolderName(id, normalizedTag);
        var destination = PathSafety.RequireInside(context.ServerPaths.SaveRoot,
            Path.Combine(context.ServerPaths.SaveRoot, folderName));
        if (!inPlace && (Directory.Exists(destination) || File.Exists(destination)))
            throw new IOException($"规范停放目录已存在，不能覆盖：{destination}");
        var values = await settings.ResolveExistingWorldSourceAsync(sourceSettings, registry, cancellationToken);
        var slot = new SaveSlot { Id = id, Tag = normalizedTag,
            WorldGuid = candidate.WorldUid!, ParkedFolder = folderName,
            CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O") };
        var profilePath = settings.GetProfilePath(slot.Id);
        if (File.Exists(profilePath) || File.Exists(profilePath + ".previous"))
            throw new InvalidOperationException("目标编号已有设置档或历史文件；拒绝覆盖。");

        var worldSource = candidate.WorldPath!;
        var sourceHashes = HashDirectory(worldSource);
        var desired = new SaveSlotRegistry { Version = registry.Version, Revision = oldRegistry, ActiveSlotId = registry.ActiveSlotId,
            NextSlotId = Math.Max(registry.NextSlotId, checked(slot.Id + 1)), Slots = registry.Slots.Concat([slot]).ToList() };
        slots.RequireRevision(oldRegistry);
        var staging = PathSafety.RequireInside(context.ServerPaths.SaveRoot,
            Path.Combine(context.ServerPaths.SaveRoot, $".pal-import-{Guid.NewGuid():N}"));
        var expected = inPlace ? HashDirectory(destination) : sourceHashes.ToDictionary(pair => slot.WorldGuid + "/" + pair.Key, pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);
        var operation = new PendingOperation { Type = inPlace ? "AdoptCanonicalWorld" : "ImportWorld", FromSlot = registry.ActiveSlotId,
            FromWorldUid = registry.Slots.Single(item => item.Id == registry.ActiveSlotId).WorldGuid,
            ToSlot = slot.Id, ToWorldUid = slot.WorldGuid, SourcePath = worldSource, QuarantinePath = destination };
        byte[]? createdProfile = null;
        var journalCreated = false;
        var published = false;
        var disabled = new List<(string Original, string Disabled)>();
        try
        {
            if (!inPlace)
            {
                Copy(worldSource, Path.Combine(staging, slot.WorldGuid), cancellationToken,
                    _ => checkpoint?.Invoke(WorldImportCheckpoint.FileCopied));
                RequireTree(staging, expected);
            }
            if (IsRunning()) throw new InvalidOperationException("PalServer 已启动，已取消导入。");
            await RequireCandidateAsync(registry, selectedPath, expectedUid, cancellationToken);
            await journal.WriteAsync(operation, inPlace ? "ValidatedInPlace" : "CopiedAndVerified", cancellationToken);
            journalCreated = true;
            if (!inPlace)
            {
                Directory.Move(staging, destination);
                published = true;
                await journal.WriteAsync(operation, "Published", cancellationToken);
            }
            foreach (var conflict in worldOptions.Detect(desired, slot.Id))
            {
                var renamed = worldOptions.Disable(conflict);
                disabled.Add((conflict.FilePath, renamed));
                var key = slot.WorldGuid + "/" + Path.GetFileName(conflict.FilePath);
                expected.Add(slot.WorldGuid + "/" + Path.GetFileName(renamed), expected[key]);
                expected.Remove(key);
                checkpoint?.Invoke(WorldImportCheckpoint.AfterWorldOptionRename);
                await worldOptions.LogDisabledAsync(conflict, renamed, cancellationToken);
            }
            checkpoint?.Invoke(WorldImportCheckpoint.BeforeProfileWrite);
            createdProfile = await settings.CommitNewWorldProfileAsync(slot.Id, slot.WorldGuid, slot.Tag, values, cancellationToken);
            await settings.LoadProfileAsync(slot.Id, slot.WorldGuid, cancellationToken);
            await journal.WriteAsync(operation, "ProfilePrepared", cancellationToken);

            if (!inPlace) RequireTree(worldSource, sourceHashes);
            await identity.AuditOrThrowAsync(registry, checkInterruptedOperation: false, cancellationToken: cancellationToken);
            checkpoint?.Invoke(WorldImportCheckpoint.BeforeRegistryCommit);
            verify?.Invoke();
            await slots.SaveAsync(desired, cancellationToken, () =>
            {
                RequireTree(destination, expected);
                if (IsRunning()) throw new InvalidOperationException("服务器已启动，已取消导入。");
            });
        }
        catch (Exception original)
        {
            try
            {
                slots.RequireRevision(oldRegistry);
                if (inPlace)
                {
                    foreach (var pair in disabled) File.Move(pair.Disabled, pair.Original);
                    RequireTree(worldSource, sourceHashes);
                }
                else if (published) DeleteVerifiedTree(destination, expected);
                else if (Directory.Exists(staging)) DeleteVerifiedTree(staging, expected, partial: true);
                settings.RemoveCreatedProfile(slot.Id, createdProfile);
                if (journalCreated) journal.Complete();
            }
            catch (Exception recoveryError)
            {
                throw new AggregateException("导入失败且无法验证自动回滚，保留事务供检查。", original, recoveryError);
            }
            throw;
        }

        journal.Complete();
        string? warning = null;
        if (!inPlace)
        {
            try { warning = CleanupCurrentSaveGamesSource(candidate, sourceHashes, destination, expected); }
            catch (Exception error) { warning = $"已导入存档，但旧来源未能移除：{error.Message} 请检查重复 UID 文件夹。"; }
        }
        try { await log.WriteAsync($"{operation.Type}: {id} ({slot.Tag}), UID {slot.WorldGuid}, {folderName}. {warning}", CancellationToken.None); }
        catch (Exception error) { warning = $"{warning} 导入已完成，但日志写入失败：{error.Message}".Trim(); }
        return new(slot, warning);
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

    private static readonly Regex CanonicalFolderRegex = new("^0 - Slot ([0-9]{3,}) - (.+)$", RegexOptions.CultureInvariant);

    private string? CleanupCurrentSaveGamesSource(WorldObservation candidate, Dictionary<string, string> sourceHashes,
        string destination, Dictionary<string, string> expected)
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
        if (!string.Equals(container, candidate.WorldPath, StringComparison.OrdinalIgnoreCase) &&
             Directory.EnumerateFileSystemEntries(container, "*", SearchOption.TopDirectoryOnly)
                 .Any(path => !string.Equals(path, candidate.WorldPath, StringComparison.OrdinalIgnoreCase)))
            return "已导入存档，但旧来源含额外内容或已变化，未自动删除；请检查重复 UID 文件夹。";
        RequireTree(destination, expected);
        if (IsRunning()) return "服务器已启动，已保留原存档。";
        DeleteVerifiedTree(candidate.WorldPath!, sourceHashes);
        if (!PathSafety.PathsEqual(container, candidate.WorldPath!)) Directory.Delete(container);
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
