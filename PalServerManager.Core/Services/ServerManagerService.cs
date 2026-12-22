using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed class ServerManagerService(
    PalContext context, ServerProcessService processes, PalRestApiService rest, SaveSlotService slots,
    WorldSettingsService worldSettings, KeepAwakeService keepAwake, BackupService backups,
    WorldIdentityAuditService identity, WorldOptionService worldOptions, PalServerBuildService builds,
    OperationJournalService journal, SafeFileService safeFiles, IPowerService power, LoggingService log)
{
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    public Func<WorldOptionConflict, Task<WorldOptionDecision>>? ResolveWorldOptionAsync { get; set; }
    public Func<SaveSlot, string, string?, Task<UpdateProtectionDecision>>? ResolveUpdateProtectionAsync { get; set; }
    public bool IsBusy => _operationGate.CurrentCount == 0;

    public async Task<ServerConfigurationCheck> CheckStartupConfigurationAsync(CancellationToken ct = default)
    {
        var check = await ServerConfigurationService.InspectAsync(context.ServerPaths, ct);
        try
        {
            var registry = await slots.LoadAsync(ct);
            var audit = await identity.AuditAsync(registry, cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            if (!audit.IsValid)
            {
                var issues = audit.Issues.Select(issue => issue.Code switch
                {
                    "DedicatedServerNameMismatch" or "DedicatedServerNameInvalid" => "GameUserSettings.ini 的 DedicatedServerName 缺失或与当前世界 UID 不一致。",
                    "InterruptedOperation" => "存在未完成的存档操作，请先检查事务记录。",
                    "ProfileIdentity" => "存档设置无效或与登记的世界 UID 不一致。",
                    _ => "存档目录或世界 UID 与登记不一致，请检查是否有缺失或重复的世界。"
                }).Distinct();
                return check with { Revision = null, Issues = [.. check.Issues, .. issues] };
            }
            if (!check.Running) return check;
            return await ServerConfigurationService.VerifyRunningAsync(check, rest,
                slots.GetSlot(registry, registry.ActiveSlotId).WorldGuid, ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return check with { Revision = null, Issues = [.. check.Issues, "无法确认当前世界。请检查 DedicatedServerName、世界 UID、设置档及未完成的存档操作。"] };
        }
    }

    public Task RepairConfigurationAsync(ServerConfigurationCheck check, int port, string password, CancellationToken ct = default) =>
        RunExclusiveAsync("修复启动配置", async token =>
        {
            await identity.AuditOrThrowAsync(await slots.LoadAsync(token), cancellationToken: token);
            await ServerConfigurationService.RepairAsync(context.ServerPaths, check, port, password, token);
            rest.ResetConfiguration();
        }, ct);

    public Task SaveAsync(CancellationToken ct = default) => RunExclusiveAsync("保存世界", async token =>
    { await RequireManagedServerAsync(token); await rest.SaveAsync(token); await log.WriteAsync("World save completed.", token); }, ct);

    public Task SaveAndStopAsync(bool powerOff, CancellationToken ct = default) => RunExclusiveAsync("保存并关服", async token =>
    {
        var stopped = await SaveAndStopCoreAsync(token);
        if (!powerOff) return;
        if (!stopped) throw new InvalidOperationException("服务器没有运行，已取消关闭电脑。");
        power.ScheduleShutdown();
    }, ct);

    public Task ForceStopAsync(CancellationToken ct = default) => RunExclusiveAsync("不保存强制关服", token => processes.ForceStopAsync(token), ct);
    public Task RestartAsync(CancellationToken ct = default) => RunExclusiveAsync("保存并重启", async token =>
    {
        RequireNoPendingDownload();
        await ServerConfigurationService.RequireLaunchConfigurationAsync(context.ServerPaths, token);
        await identity.AuditOrThrowAsync(await slots.LoadAsync(token), cancellationToken: token);
        if (!await SaveAndStopCoreAsync(token, "Server restart in 10 seconds. The world will be saved first.")) throw new InvalidOperationException("服务器没有运行，已取消重启。");
        await StartActiveTransactionalAsync(token);
    }, ct);
    public Task StartActiveAsync(CancellationToken ct = default) => RunExclusiveAsync("启动服务器", StartActiveTransactionalAsync, ct);

    public Task SwitchAndStartAsync(int slotId, CancellationToken ct = default) =>
        RunExclusiveAsync("切换存档并启动服务器", token => StartTransactionalAsync(slotId, token), ct);

    public Task CreateAndStartAsync(string tag, NewWorldSettingsChoice settings, CancellationToken ct = default) =>
        RunExclusiveAsync("创建并启动新存档", token => CreateAndStartCoreAsync(tag, settings, token), ct);

    public Task RestoreBackupAsync(int expectedSlotId, BackupEntry backup, bool restartAfterRestore, CancellationToken ct = default) => RunExclusiveAsync("回档", async token =>
    {
        async Task<SaveSlotRegistry> CheckTargetAsync()
        {
            var current = await slots.LoadAsync(token);
            if (current.ActiveSlotId != expectedSlotId)
                throw new InvalidOperationException("当前存档已变化，请重新选择备份。");
            await identity.AuditOrThrowAsync(current, cancellationToken: token);
            return current;
        }

        var registry = await CheckTargetAsync();
        var wasRunning = processes.GetSnapshot().IsRunning;
        if (restartAfterRestore || wasRunning)
        {
            RequireNoPendingDownload();
            await ServerConfigurationService.RequireLaunchConfigurationAsync(context.ServerPaths, token);
        }
        if (wasRunning)
        {
            await Task.Run(() => backups.ValidateRestoreTargetAsync(registry, backup, token), token);
            await SaveAndStopCoreAsync(token);
            registry = await CheckTargetAsync();
        }
        await Task.Run(() => backups.RestoreAsync(registry, backup, token), token);
        if (restartAfterRestore || wasRunning) await StartActiveTransactionalAsync(token);
    }, ct);

    public Task<SteamCmdInstallation> UpdateSteamServerAsync(string steamCmdRoot, string? expectedBuild, CancellationToken ct = default, IProgress<string>? progress = null)
        => RunExclusiveAsync("更新 PalServer", async token =>
        {
            var path = context.ServerPaths.ServerRoot;
            var provider = new SteamCmdProvider();
            if (SteamDesktopProvenance.IsSteamLibraryInstall(path))
                throw new InvalidOperationException("这个目录由 Steam 客户端更新，请先迁移到独立目录。");

            progress?.Report("正在验证 SteamCMD 和当前世界…");
            await provider.RequireApprovedToolAsync(path, steamCmdRoot, token);
            var registry = await slots.LoadAsync(token);
            await identity.AuditOrThrowAsync(registry, cancellationToken: token);
            if (processes.GetSnapshot().IsRunning)
            {
                RequireNoPendingDownload();
                var check = await CheckStartupConfigurationAsync(token);
                if (!check.Running || !check.Passed)
                    throw new InvalidOperationException("无法确认当前世界的 REST，未停服或更新。请检查配置，或先手动保存停服。");
                progress?.Report("正在保存世界并等待正常停服…");
                await SaveAndStopCoreAsync(token, "Server update: shutting down in 10 seconds.");
                registry = await slots.LoadAsync(token);
                await identity.AuditOrThrowAsync(registry, cancellationToken: token);
            }
            processes.RequireStopped();
            progress?.Report("正在检查更新前的保护快照…");
            if (!SteamCmdProvider.IsUpdatePending(path))
                await backups.CreatePreUpdateSnapshotAsync(registry, registry.ActiveSlotId,
                    await builds.GetCurrentBuildAsync(token), token);
            // An interrupted update already had a verified snapshot before SteamCMD was invoked.
            // Retrying repairs binaries; a successful update never starts the game automatically.
            return await provider.InstallOrUpdatePalServerAsync(steamCmdRoot, path, token, expectedBuild, progress);
        }, ct);

    private void RequireNoPendingDownload()
    {
        if (SteamCmdProvider.IsUpdatePending(context.ServerPaths.ServerRoot))
            throw new InvalidOperationException("上次 SteamCMD 下载或更新尚未完成。请先通过「服务器更新」重试，再启动。");
        SteamSavedMigrationService.RequirePreviousStopped(context);
    }

    public async Task<T> RunExclusiveAsync<T>(string description, Func<CancellationToken, Task<T>> operation, CancellationToken ct = default)
    {
        if (!await _operationGate.WaitAsync(0, ct)) throw new InvalidOperationException("另一个服务器操作正在进行，请稍候。");
        try { await log.WriteAsync($"Operation started: {description}.", ct); var result = await operation(ct); await log.WriteAsync($"Operation completed: {description}.", ct); return result; }
        catch (Exception error) { await log.WriteAsync($"Operation failed ({description}): {error.Message}", CancellationToken.None); throw; }
        finally { _operationGate.Release(); }
    }

    public Task RunExclusiveAsync(string description, Func<CancellationToken, Task> operation, CancellationToken ct = default) =>
        RunExclusiveAsync(description, async token => { await operation(token); return true; }, ct);

    private async Task TryKeepAwakeAsync(CancellationToken ct)
    {
        try { await keepAwake.EnsureRunningAsync(ct); }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            await log.WriteAsync($"Keep-awake unavailable: {error.Message}", ct);
        }
    }

    private Task StartActiveTransactionalAsync(CancellationToken ct) => StartTransactionalAsync(null, ct);

    private async Task StartTransactionalAsync(int? slotId, CancellationToken ct)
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
            var info = await WaitForRestReadyAsync(TimeSpan.FromSeconds(firstLaunch ? 240 : 90), ct);
            await TryKeepAwakeAsync(ct);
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

    private async Task<bool> SaveAndStopCoreAsync(CancellationToken ct, string message = "Server maintenance: shutting down in 10 seconds.")
    {
        if (!processes.GetSnapshot().IsRunning) return false;
        var uid = await RequireManagedServerAsync(ct);
        await rest.SaveAsync(ct);
        await rest.RequireWorldAsync(uid, ct);
        await rest.ShutdownAsync(10, message, ct);
        await processes.WaitForExitAsync(TimeSpan.FromMinutes(3), ct);
        return true;
    }

    private async Task<ServerInfo> WaitForRestReadyAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout); Exception? last = null;
        while (DateTimeOffset.UtcNow < deadline && processes.GetSnapshot().IsRunning)
        {
            ct.ThrowIfCancellationRequested();
            try { return await rest.GetInfoAsync(ct); } catch (Exception e) when (e is not OperationCanceledException) { last = e; }
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        if (!processes.GetSnapshot().IsRunning) throw new InvalidOperationException("PalServer 在 REST API 就绪前意外退出。", last);
        throw new TimeoutException($"PalServer 已运行，但 REST API 在 {(int)timeout.TotalSeconds} 秒内没有就绪。", last);
    }

    private async Task CreateAndStartCoreAsync(string tag, NewWorldSettingsChoice choice, CancellationToken ct)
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
        var originalRegistry = await File.ReadAllBytesAsync(context.StatePaths.RegistryPath, ct);
        var originalBuildState = File.Exists(context.StatePaths.BuildStatePath)
            ? await File.ReadAllBytesAsync(context.StatePaths.BuildStatePath, ct)
            : null;
        var runtimeIni = await File.ReadAllBytesAsync(context.ServerPaths.SettingsPath, ct);
        var userIni = await File.ReadAllBytesAsync(context.ServerPaths.UserSettingsPath, ct);
        using var launch = new ServerProcessService.Launch();
        processes.RequireStopped();
        var createdProfile = false;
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
            var info = await WaitForRestReadyAsync(TimeSpan.FromSeconds(120), ct);
            await TryKeepAwakeAsync(ct);
            if (!Guid.TryParseExact(info.WorldGuid, "N", out var generatedGuid))
                throw new InvalidOperationException("PalServer 返回的新世界 UID 无效，已拒绝注册新存档。");
            var expectedUid = generatedGuid.ToString("N").ToUpperInvariant();
            if (registry.Slots.Any(slot => string.Equals(slot.WorldGuid, expectedUid, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"PalServer 生成了已登记的重复世界 UID {expectedUid}，已拒绝注册新存档。");
            // REST can become ready before PalServer writes the first world save to disk.
            await rest.SaveFirstWorldAsync(slots, expectedUid, ct);
            var generatedUid = slots.DiscoverActiveWorldGuid();
            if (!string.Equals(info.WorldGuid, generatedUid, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"新世界的 REST UID {info.WorldGuid} 与磁盘 UID {generatedUid} 不一致。");
            await worldSettings.CommitNewWorldProfileAsync(newId, generatedUid, validatedTag, values, ct);
            createdProfile = true;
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
                originalBuildState, recovery, createdProfile, launch);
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
        bool createdProfile,
        ServerProcessService.Launch? launch = null)
    {
        try { await processes.StopLaunchAsync(launch); }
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
                cancellationToken: CancellationToken.None);
        }
        catch (Exception error) { recovery.Add(error); }
        await RestoreOptionalFileAsync(context.StatePaths.BuildStatePath, originalBuildState, recovery);
        if (createdProfile)
        {
            try { worldSettings.DeleteProfileIfExists(newSlotId); }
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
    private async Task<string> RequireManagedServerAsync(CancellationToken ct)
    {
        var registry = await slots.LoadAsync(ct);
        var uid = slots.GetSlot(registry, registry.ActiveSlotId).WorldGuid;
        if (!string.Equals(uid, await slots.GetWorldGuidAsync(ct), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前存档与服务器配置不一致，操作已取消。");
        await rest.RequireWorldAsync(uid, ct);
        return uid;
    }

    public async Task AnnounceAsync(string message, CancellationToken ct)
    {
        await RequireManagedServerAsync(ct);
        await rest.AnnounceAsync(message, ct);
    }
}
