using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed class WorldLauncher(
    PalContext context, ServerProcessService processes, PalRestApiService rest, SaveSlotService slots,
    WorldSettingsService worldSettings, KeepAwakeService keepAwake, BackupService backups,
    WorldIdentityAuditService identity, WorldOptionService worldOptions, PalServerBuildService builds,
    OperationJournalService journal, SafeFileService safeFiles, LoggingService log)
{
    public Func<WorldOptionConflict, Task<WorldOptionDecision>>? ResolveWorldOptionAsync { get; set; }
    public Func<SaveSlot, string, string?, Task<UpdateProtectionDecision>>? ResolveUpdateProtectionAsync { get; set; }

    internal void RequireNoPendingDownload()
    {
        if (SteamCmdProvider.IsUpdatePending(context.ServerPaths.ServerRoot))
            throw new InvalidOperationException("上次 SteamCMD 下载或更新尚未完成。请先通过「服务器更新」重试，再启动。");
        SteamSavedMigrationService.RequirePreviousStopped(context);
    }

    private async Task TryKeepAwakeAsync(CancellationToken ct)
    {
        try { keepAwake.SetRunning(true); }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            await log.WriteAsync($"Keep-awake unavailable: {error.Message}", ct);
        }
    }

    internal async Task StartAsync(int? slotId, CancellationToken ct)
    {
        RequireNoPendingDownload();
        processes.RequireStopped();
        await ServerConfigurationService.RequireLaunchConfigurationAsync(context.ServerPaths, ct);
        var registry = await slots.LoadAsync(ct);
        await identity.AuditOrThrowAsync(registry, cancellationToken: ct);
        var current = slots.GetSlot(registry, registry.ActiveSlotId);
        var target = slots.GetSlot(registry, slotId ?? current.Id);
        slots.ValidateSlot(registry, target.Id);
        var conflicts = worldOptions.Detect(registry, target.Id);
        foreach (var conflict in conflicts)
        {
            if (ResolveWorldOptionAsync is null || await ResolveWorldOptionAsync(conflict) != WorldOptionDecision.BackupAndDisable)
                throw new OperationCanceledException("检测到 WorldOption 文件，用户取消了启动。");
        }

        var op = new PendingOperation
        {
            Type = current.Id == target.Id ? "Start" : "SwitchAndStart",
            FromSlot = current.Id, FromWorldUid = current.WorldGuid,
            ToSlot = target.Id, ToWorldUid = target.WorldGuid
        };
        var build = await builds.GetCurrentBuildAsync(ct);
        var previous = (await builds.LoadAsync(ct)).Worlds.GetValueOrDefault(target.WorldGuid);
        var firstLaunch = PalServerBuildService.NeedsProtection(previous, build);
        if (firstLaunch)
            op.RecoverySnapshotPath = await backups.FindMatchingSnapshotAsync(registry, target.Id, ct);
        if (firstLaunch && op.RecoverySnapshotPath is null)
        {
            var decision = ResolveUpdateProtectionAsync is null ? UpdateProtectionDecision.SnapshotAndStart
                : await ResolveUpdateProtectionAsync(target, build, previous?.GameVersion);
            if (decision == UpdateProtectionDecision.Cancel) throw new OperationCanceledException("用户取消了首次版本启动。");
            if (decision == UpdateProtectionDecision.SnapshotAndStart)
                op.RecoverySnapshotPath = (await backups.CreatePreUpdateSnapshotAsync(registry, target.Id, build, ct)).Path;
        }

        var runtimeIni = await File.ReadAllBytesAsync(context.ServerPaths.SettingsPath, ct);
        var userIni = await File.ReadAllBytesAsync(context.ServerPaths.UserSettingsPath, ct);
        foreach (var conflict in conflicts)
            op.DisabledOptions.Add(conflict.FilePath, WorldOptionService.DisabledPath(conflict));
        var renamed = new Stack<WorldOptionConflict>();
        using var launch = new ServerProcessService.Launch();
        var switched = false;
        processes.RequireStopped();
        await journal.WriteAsync(op, "Prepared", ct);
        try
        {
            processes.RequireStopped();
            foreach (var conflict in conflicts)
            {
                var disabled = WorldOptionService.Disable(conflict, op.DisabledOptions[conflict.FilePath]);
                renamed.Push(conflict);
                await worldOptions.LogDisabledAsync(conflict, disabled, ct);
            }
            await worldSettings.ApplyProfileToRuntimeAsync(target.Id, target.WorldGuid, ct);
            await journal.WriteAsync(op, "ProfileApplied", ct);
            if (current.Id != target.Id)
            {
                await slots.SwitchAsync(registry, target.Id, ct);
                switched = true;
                await journal.WriteAsync(op, "SaveMoved", ct);
            }
            else
            {
                await slots.SetWorldGuidAsync(target.WorldGuid, ct);
                await journal.WriteAsync(op, "DedicatedServerNameUpdated", ct);
            }

            await processes.StartAsync(launch, ct);
            await TryKeepAwakeAsync(ct);
            var info = await rest.WaitForReadyAsync(processes, TimeSpan.FromSeconds(firstLaunch ? 240 : 90), ct);
            if (!string.Equals(info.WorldGuid, target.WorldGuid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"启动后的世界 UID 不匹配。预期 {target.WorldGuid}，实际 {info.WorldGuid}。");
            await journal.WriteAsync(op, "WorldVerified", ct);
            await identity.AuditOrThrowAsync(await slots.LoadAsync(ct), checkInterruptedOperation: false, cancellationToken: ct);
            await builds.MarkSuccessfulAsync(target, build, ct, info.Version);
            await log.WriteAsync($"Server is ready: {info.ServerName} ({info.Version}), world {info.WorldGuid}.", ct);
            await journal.WriteAsync(op, "Completed", ct);
            journal.Complete();
        }
        catch (Exception originalError)
        {
            var recovery = new List<Exception>();
            try
            {
                await processes.StopLaunchAsync(launch);
                keepAwake.SetRunning(false);
                if (switched) await slots.SwitchAsync(await slots.LoadAsync(), current.Id);
                foreach (var conflict in renamed)
                    File.Move(op.DisabledOptions[conflict.FilePath], conflict.FilePath);
                await RestoreFileAsync(context.ServerPaths.SettingsPath, runtimeIni, recovery);
                await RestoreFileAsync(context.ServerPaths.UserSettingsPath, userIni, recovery);
                await identity.AuditOrThrowAsync(await slots.LoadAsync(), checkInterruptedOperation: false);
            }
            catch (Exception error) { recovery.Add(error); }
            if (recovery.Count > 0)
                throw new AggregateException($"启动失败，自动恢复未能完全验证。事务记录已保留在 {context.StatePaths.PendingOperationPath}。", new[] { originalError }.Concat(recovery));
            journal.Complete();
            throw;
        }
    }

    internal async Task CreateAsync(string tag, NewWorldSettingsChoice choice, CancellationToken ct)
    {
        RequireNoPendingDownload();
        var validatedTag = SaveSlotService.ValidateTag(tag);
        if (processes.GetSnapshot().IsRunning) throw new InvalidOperationException("创建新存档前必须关闭服务器。");
        await ServerConfigurationService.RequireLaunchConfigurationAsync(context.ServerPaths, ct);
        var registry = await slots.LoadAsync(ct);
        await identity.AuditOrThrowAsync(registry, cancellationToken: ct);
        var current = slots.GetSlot(registry, registry.ActiveSlotId);
        var newId = registry.NextSlotId; while (registry.Slots.Any(slot => slot.Id == newId)) newId++;
        var profilePath = worldSettings.GetProfilePath(newId);
        if (File.Exists(profilePath) || Directory.Exists(profilePath))
            throw new IOException($"新存档 {newId} 的世界设置路径已存在，已保留原有内容。请先检查该 profile。");
        var parkedName = SaveSlotService.NewParkedFolderName(newId, validatedTag);
        var newParked = PathSafety.RequireInside(context.ServerPaths.SaveRoot, Path.Combine(context.ServerPaths.SaveRoot, parkedName));
        var currentParked = Path.Combine(context.ServerPaths.SaveRoot, current.ParkedFolder);
        var transactionOld = Path.Combine(context.ServerPaths.SaveRoot, $".pal-new-old-{Guid.NewGuid():N}");
        if (Directory.Exists(currentParked)) throw new IOException($"无法停放当前存档，目标已存在：{currentParked}");
        if (Directory.Exists(newParked) || File.Exists(newParked)) throw new IOException($"新存档的规范停放目录已存在：{newParked}");
        var originalRegistry = registry.Revision!;
        slots.RequireRevision(originalRegistry);
        var originalBuildState = File.Exists(context.StatePaths.BuildStatePath)
            ? await File.ReadAllBytesAsync(context.StatePaths.BuildStatePath, ct)
            : null;
        var runtimeIni = await File.ReadAllBytesAsync(context.ServerPaths.SettingsPath, ct);
        var userIni = await File.ReadAllBytesAsync(context.ServerPaths.UserSettingsPath, ct);
        using var launch = new ServerProcessService.Launch();
        processes.RequireStopped();
        byte[]? createdProfile = null;
        var op = new PendingOperation { Type = "CreateAndStart", FromSlot = current.Id, FromWorldUid = current.WorldGuid, ToSlot = newId };
        await journal.WriteAsync(op, "Prepared", ct);
        try
        {
            var values = await worldSettings.PrepareNewWorldRuntimeAsync(choice, current.Id, current.WorldGuid, ct);
            await journal.WriteAsync(op, "ProfileApplied", ct);
            processes.RequireStopped();
            Directory.Move(context.ServerPaths.ActivePath, transactionOld);
            Directory.CreateDirectory(context.ServerPaths.ActivePath);
            await slots.ClearWorldGuidForGenerationAsync(ct);
            await processes.StartAsync(launch, ct); await TryKeepAwakeAsync(ct);
            var info = await rest.WaitForReadyAsync(processes, TimeSpan.FromSeconds(120), ct);
            if (!Guid.TryParseExact(info.WorldGuid, "N", out var generatedGuid))
                throw new InvalidOperationException("PalServer 返回的新世界 UID 无效，已拒绝注册新存档。");
            var expectedUid = generatedGuid.ToString("N").ToUpperInvariant();
            if (registry.Slots.Any(slot => string.Equals(slot.WorldGuid, expectedUid, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"PalServer 生成了已登记的重复世界 UID {expectedUid}，已拒绝注册新存档。");
            // REST can become ready before PalServer writes the first world save to disk.
            await rest.SaveFirstWorldAsync(slots, expectedUid, ct);
            var generatedUid = slots.DiscoverActiveWorldGuid();
            if (!string.Equals(info.WorldGuid, generatedUid, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"新世界的 REST UID {info.WorldGuid} 与磁盘 UID {generatedUid} 不一致。");
            createdProfile = await worldSettings.CommitNewWorldProfileAsync(newId, generatedUid, validatedTag, values, ct);
            Directory.Move(transactionOld, currentParked);
            registry.Slots.Add(new SaveSlot { Id = newId, Tag = validatedTag, ParkedFolder = parkedName, WorldGuid = generatedUid, CreatedAtUtc = DateTimeOffset.UtcNow.ToString("O") });
            registry.ActiveSlotId = newId; registry.NextSlotId = newId + 1;
            await slots.SetWorldGuidAsync(generatedUid, ct); await slots.SaveAsync(registry, ct);
            op.ToWorldUid = generatedUid;
            await identity.AuditOrThrowAsync(registry, checkInterruptedOperation: false, cancellationToken: ct);
            await builds.MarkSuccessfulAsync(slots.GetSlot(registry, newId), await builds.GetCurrentBuildAsync(ct), ct, info.Version);
            await journal.WriteAsync(op, "Completed", ct); journal.Complete();
        }
        catch (Exception originalError)
        {
            var recovery = new List<Exception>();
            await RecoverCreateAndStartAsync(newId, transactionOld, currentParked, originalRegistry, runtimeIni, userIni,
                originalBuildState, recovery, createdProfile, registry.Revision!, launch);
            if (recovery.Count == 0) journal.Complete();
            if (recovery.Count > 0)
                throw new AggregateException("新世界创建失败，且旧世界未能完全自动恢复；事务记录已保留。", new[] { originalError }.Concat(recovery));
            throw;
        }
    }

    internal async Task RecoverCreateAndStartAsync(
        int newSlotId,
        string transactionOld,
        string currentParked,
        byte[] originalRegistry,
        byte[] runtimeIni,
        byte[] userIni,
        byte[]? originalBuildState,
        List<Exception> recovery,
        byte[]? createdProfile,
        byte[] expectedRegistry,
        ServerProcessService.Launch? launch = null)
    {
        try { await processes.StopLaunchAsync(launch); keepAwake.SetRunning(false); }
        catch (Exception error) { recovery.Add(error); return; }

        var temporaryAuthority = Directory.Exists(transactionOld);
        var parkedAuthority = Directory.Exists(currentParked);
        if (temporaryAuthority || parkedAuthority)
        {
            try
            {
                if (temporaryAuthority && parkedAuthority)
                    throw new InvalidOperationException("旧世界同时存在于临时目录与规范停放目录，恢复来源不唯一；已保留事务记录。 ");

                var authority = temporaryAuthority ? transactionOld : currentParked;
                if (Directory.Exists(context.ServerPaths.ActivePath))
                {
                    var failedNew = Path.Combine(context.ServerPaths.SaveRoot,
                        $"0 - failed-new-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
                    Directory.Move(context.ServerPaths.ActivePath, failedNew);
                }
                if (Directory.Exists(context.ServerPaths.ActivePath))
                    throw new IOException("恢复旧世界前 active 目录仍然存在，已停止自动恢复。 ");
                Directory.Move(authority, context.ServerPaths.ActivePath);
            }
            catch (Exception error) { recovery.Add(error); }
        }

        await RestoreFileAsync(context.ServerPaths.SettingsPath, runtimeIni, recovery);
        await RestoreFileAsync(context.ServerPaths.UserSettingsPath, userIni, recovery);
        try
        {
            await safeFiles.WriteBytesAsync(context.StatePaths.RegistryPath, originalRegistry, keepPrevious: true,
                beforeCommit: () => slots.RequireRevision(expectedRegistry));
        }
        catch (Exception error) { recovery.Add(error); }
        await RestoreOptionalFileAsync(context.StatePaths.BuildStatePath, originalBuildState, recovery);
        if (createdProfile != null)
        {
            try { worldSettings.RemoveCreatedProfile(newSlotId, createdProfile); }
            catch (Exception error) { recovery.Add(error); }
        }
        try
        {
            var restored = await slots.LoadAsync(CancellationToken.None);
            await identity.AuditOrThrowAsync(restored, checkInterruptedOperation: false, cancellationToken: CancellationToken.None);
        }
        catch (Exception error) { recovery.Add(error); }
    }

    private async Task RestoreFileAsync(string path, byte[] content, List<Exception> errors)
    { try { await safeFiles.WriteBytesAsync(path, content, keepPrevious: true); } catch (Exception e) { errors.Add(e); } }
    private async Task RestoreOptionalFileAsync(string path, byte[]? content, List<Exception> errors)
    {
        try
        {
            if (content is null)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            await safeFiles.WriteBytesAsync(path, content, keepPrevious: true);
        }
        catch (Exception e) { errors.Add(e); }
    }
}
