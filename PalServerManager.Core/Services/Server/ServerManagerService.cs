using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed class ServerManagerService(
    PalContext context, ServerProcessService processes, PalRestApiService rest, SaveSlotService slots,
    WorldSettingsService worldSettings, KeepAwakeService keepAwake, BackupService backups,
    WorldIdentityAuditService identity, WorldOptionService worldOptions, PalServerBuildService builds,
    OperationJournalService journal, SafeFileService safeFiles, IPowerService power, LoggingService log)
{
    public DateTimeOffset? LastSave { get; private set; }
    public int ShutdownSeconds => power.SecondsRemaining;
    public Task CancelShutdownAsync() => power.CancelShutdownAsync();

    private async Task SaveWorldAsync(CancellationToken token)
    {
        await rest.SaveAsync(token);
        LastSave = DateTimeOffset.Now;
    }

    public WorldImportService Importer { get; } = new(context, processes, slots, worldSettings, identity,
        new WorldDiscoveryService(context.ServerPaths, context.StatePaths), worldOptions, journal, log);
    public string ServerRoot => context.ServerPaths.ServerRoot;
    public BackupService Backups => backups;
    public bool SleepProtected => keepAwake.IsProtectionActive;
    private readonly ServerOperations _operations = ServerOperations.For(context);
    public WorldLauncher Launcher { get; } = new(context, processes, rest, slots, worldSettings, keepAwake,
        backups, identity, worldOptions, builds, journal, safeFiles, log);
    public bool IsBusy => _operations.IsBusy;

    public async Task<ServerConfigurationCheck> CheckStartupConfigurationAsync(CancellationToken ct = default)
    {
        var check = await ServerConfigurationService.InspectAsync(context.ServerPaths, ct);
        try
        {
            try { SteamSavedMigrationService.RequirePreviousStopped(context); }
            catch (InvalidOperationException error)
            {
                check = check with { Revision = null, Issues = [.. check.Issues, error.Message] };
            }
            var registry = await slots.LoadAsync(ct);
            var audit = await identity.AuditAsync(registry, cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
            if (!audit.IsValid)
            {
                var issues = audit.Issues.Select(issue => issue.Code switch
                {
                    "DedicatedServerNameMismatch" or "DedicatedServerNameInvalid" => "GameUserSettings.ini 的 DedicatedServerName 缺失或与当前世界 UID 不一致。",
                    "InterruptedOperation" => "存在未完成的存档操作，请先检查事务记录。",
                    "InvalidSaveFile" => issue.Message,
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
    { await RequireManagedServerAsync(token); await SaveWorldAsync(token); await log.WriteAsync("World save completed.", token); }, ct);

    public Task SaveAndStopAsync(bool powerOff, CancellationToken ct = default, ServerProcessSnapshot? expected = null) => RunExclusiveAsync("保存并关服", async token =>
    {
        var stopped = await SaveAndStopCoreAsync(token, expected: expected);
        if (!powerOff) return;
        if (!stopped) throw new InvalidOperationException("服务器没有运行，已取消关闭电脑。");
        await power.ScheduleShutdownAsync();
    }, ct);

    public Task ForceStopAsync(CancellationToken ct = default) => RunExclusiveAsync("不保存强制关服", async token =>
    {
        await processes.ForceStopAsync(token);
        keepAwake.SetRunning(false);
    }, ct);
    public Task RestartAsync(CancellationToken ct = default) => RunExclusiveAsync("保存并重启", async token =>
    {
        Launcher.RequireNoPendingDownload();
        await ServerConfigurationService.RequireLaunchConfigurationAsync(context.ServerPaths, token);
        await identity.AuditOrThrowAsync(await slots.LoadAsync(token), cancellationToken: token);
        if (!await SaveAndStopCoreAsync(token, "Server restart in 10 seconds. The world will be saved first.")) throw new InvalidOperationException("服务器没有运行，已取消重启。");
        await Launcher.StartAsync(null, token);
    }, ct);
    public Task StartActiveAsync(CancellationToken ct = default) => RunExclusiveAsync("启动服务器", token => Launcher.StartAsync(null, token), ct);

    public Task SwitchAndStartAsync(int slotId, CancellationToken ct = default) =>
        RunExclusiveAsync("切换存档并启动服务器", token => Launcher.StartAsync(slotId, token), ct);

    public Task CreateAndStartAsync(string tag, NewWorldSettingsChoice settings, CancellationToken ct = default) =>
        RunExclusiveAsync("创建并启动新存档", token => Launcher.CreateAsync(tag, settings, token), ct);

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
            Launcher.RequireNoPendingDownload();
            await ServerConfigurationService.RequireLaunchConfigurationAsync(context.ServerPaths, token);
        }
        if (wasRunning)
        {
            await Task.Run(() => backups.ValidateRestoreTargetAsync(registry, backup, token), token);
            await SaveAndStopCoreAsync(token);
            registry = await CheckTargetAsync();
        }
        await Task.Run(() => backups.RestoreAsync(registry, backup, token), token);
        if (restartAfterRestore || wasRunning) await Launcher.StartAsync(null, token);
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
                Launcher.RequireNoPendingDownload();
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
                    await builds.GetCurrentBuildAsync(token), token, progress);
            // An interrupted update already had a verified snapshot before SteamCMD was invoked.
            // Retrying repairs binaries; a successful update never starts the game automatically.
            return await provider.InstallOrUpdatePalServerAsync(steamCmdRoot, path, token, expectedBuild, progress);
        }, ct);

    public Task<T> RunExclusiveAsync<T>(string description, Func<CancellationToken, Task<T>> operation, CancellationToken ct = default) =>
        _operations.RunAsync(async () =>
        {
            await log.WriteAsync($"Operation started: {description}.", ct);
            try
            {
                var result = await operation(ct);
                await log.WriteAsync($"Operation completed: {description}.", ct);
                return result;
            }
            catch (Exception error)
            {
                await log.WriteAsync($"Operation failed ({description}): {error.Message}");
                throw;
            }
        }, ct);

    public Task RunExclusiveAsync(string description, Func<CancellationToken, Task> operation, CancellationToken ct = default) =>
        RunExclusiveAsync(description, async token => { await operation(token); return true; }, ct);

    private async Task<bool> SaveAndStopCoreAsync(CancellationToken ct, string message = "Server maintenance: shutting down in 10 seconds.",
        ServerProcessSnapshot? expected = null)
    {
        var server = processes.GetSnapshot();
        if (expected != null && !server.SameInstance(expected))
            throw new InvalidOperationException("服务器已停止或重启，已取消自动关服。");
        if (!server.IsRunning) return false;
        var uid = await RequireManagedServerAsync(ct);
        await SaveWorldAsync(ct);
        await rest.RequireWorldAsync(uid, ct);
        if (!server.SameInstance(processes.GetSnapshot()))
            throw new InvalidOperationException("保存期间服务器已停止或重启，已取消关服。");
        await rest.ShutdownAsync(10, message, ct);
        await processes.WaitForExitAsync(TimeSpan.FromMinutes(3), ct);
        keepAwake.SetRunning(false);
        return true;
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
