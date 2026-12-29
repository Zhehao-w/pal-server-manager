using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

namespace HaoHaoTianTian.PalHR.ViewModels;

public partial class MainViewModel
{
    private async Task RefreshStatusAsync(bool full, CancellationToken token)
    {
        await _refreshGate.WaitAsync(token);
        try
        {
            var now = DateTimeOffset.Now;
            if (!full && (Operating || now < _nextMonitorCycle)) return;
            var wasRunning = IsServerRunning;
            await RefreshProcessAsync(now, token);
            if (full || now >= _nextDisk) await RefreshDiskAsync(token);
            if (full && (!IsServerRunning || !_monitor.Connected))
            {
                try { ServerIdentity = $"{await _rest.GetConfiguredServerNameAsync(token)} · 服务器版本待连接"; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                { ServerIdentity = "无法读取服务器名 · 请检查启动配置"; }
            }
            if (IsServerRunning)
            {
                if (await RefreshInfoAsync(token))
                {
                    await RefreshPlayersAsync(token);
                    if (full || now >= _nextMetrics) await RefreshMetricsAsync(token);
                }
            }
            else
            {
                ResetStoppedDisplay();
                if (full || wasRunning) await RefreshRosterAsync(null, PlayerPresenceMode.ServerStopped, now, token);
            }
            if (!_monitor.IdentityFailed && !_monitor.Degraded) MonitorError = "";
            UpdatedAt = _monitor.HasFailures ? "部分数据未更新" : $"更新于 {DateTime.Now:HH:mm:ss}";
            _nextMonitorCycle = now.AddSeconds(10);
        }
        finally { _refreshGate.Release(); }
    }

    private async Task RunMonitorAsync(CancellationToken cancellationToken)
    {
        var recoveringFromFailure = MonitorError.Length > 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.Now;
                if (now >= _nextMonitorCycle && !Operating)
                {
                    if (recoveringFromFailure)
                    {
                        // Retry the whole initial refresh, including the roster of a
                        // stopped server. Incremental sampling alone may never revisit it.
                        await ReloadAsync(cancellationToken);
                        if (!_monitor.IdentityFailed) StatusMessage = IsServerRunning ? "服务器状态监测已恢复。" : "服务器状态监测已恢复；服务器当前未运行。";
                        recoveringFromFailure = false;
                    }
                    else await RefreshStatusAsync(full: false, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                recoveringFromFailure = true;
                _nextMonitorCycle = DateTimeOffset.Now.AddSeconds(10);
                MonitorError = $"状态刷新暂时失败，将自动重试：{exception.Message}";
            }

            try { await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    private async Task RefreshProcessAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        ServerProcessSnapshot snapshot;
        try { snapshot = await _processes.GetSnapshotAsync(cancellationToken); }
        catch (InvalidOperationException)
        {
            IsServerRunning = false;
            _monitor.Reset();
            ServerState = "状态未知";
            PowerState = "";
            _shutdown.ResetIdle();
            throw;
        }
        var changed = !snapshot.SameInstance(_monitor.Current);
        IsServerRunning = snapshot.IsRunning;
        ServerState = snapshot.IsRunning ? "运行中" : "已关闭";
        if (snapshot.IsRunning)
        {
            try { _keepAwake.SetRunning(true); }
            catch (Exception error) when (error is not OperationCanceledException) { /* show unconfirmed below; do not abort REST polling */ }
            PowerState = _keepAwake.IsProtectionActive ? "允许息屏 · 阻止睡眠" : "防睡眠未确认 · 将重试";
        }
        else
        {
            _keepAwake.SetRunning(false);
            PowerState = "";
        }
        Memory = snapshot.IsRunning ? $"{snapshot.MemoryMb:N0} MB" : "-";
        var cpu = _monitor.SampleCpu(snapshot, now);
        Cpu = cpu is { } value ? $"{value:N1}%" : snapshot.IsRunning ? "采样中" : "-";
        if (snapshot.StartedAt is { } started) Uptime = FormatDuration(now - started);
        if (changed)
        {
            _nextMetrics = DateTimeOffset.MinValue;
            _shutdown.ResetIdle();
            if (HasSchedule)
            {
                ClearSchedule();
                StatusMessage = "服务器已停止或重启，已取消原预约。";
            }
        }
    }

    private async Task<bool> RefreshInfoAsync(CancellationToken cancellationToken)
    {
        try
        {
            var registry = _registry ?? throw new InvalidOperationException("请先载入存档。");
            var info = await _rest.RequireWorldAsync(_slots.GetSlot(registry, registry.ActiveSlotId).WorldGuid, cancellationToken);
            ServerIdentity = $"{info.ServerName} · {info.Version}";
            var recovered = _monitor.IdentityFailed;
            MarkRestSuccess(RestEndpoint.Info);
            if (recovered)
                StatusMessage = "服务器身份已重新确认。";
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _shutdown.ResetIdle();
            MarkRestFailure(RestEndpoint.Info, exception);
            RestState = "未确认";
            PlayerCount = Fps = FrameTime = "-";
            MonitorError = $"无法确认服务器身份，已暂停空服计时。{exception.Message}";
            await RefreshRosterAsync(null, PlayerPresenceMode.Unknown, DateTimeOffset.Now, cancellationToken);
            return false;
        }
    }

    private async Task RefreshMetricsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var metrics = await _rest.GetMetricsAsync(cancellationToken);
            Fps = metrics.ServerFps is { } fps ? $"{fps:N1}" : "-";
            FrameTime = metrics.ServerFrameTime is { } frame ? $"{frame:N2} ms" : "-";
            if (metrics.CurrentPlayers is { } current)
            {
                if (current > 0) _shutdown.ResetIdle();
                PlayerCount = metrics.MaxPlayers is { } max ? $"{current} / {max}" : current.ToString();
            }
            else PlayerCount = "-";
            if (metrics.UptimeSeconds is { } seconds) Uptime = FormatDuration(TimeSpan.FromSeconds(seconds));
            MarkRestSuccess(RestEndpoint.Metrics);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            PlayerCount = Fps = FrameTime = "-";
            MarkRestFailure(RestEndpoint.Metrics, exception);
        }
        finally { _nextMetrics = DateTimeOffset.Now.AddSeconds(20); }
    }

    private async Task RefreshPlayersAsync(CancellationToken cancellationToken)
    {
        try
        {
            var players = await _rest.GetPlayersAsync(cancellationToken);
            var sampledAt = DateTimeOffset.Now;
            if (IdleShutdownEnabled && double.IsFinite(IdleShutdownMinutes))
                _shutdown.Observe(sampledAt, players.Count, TimeSpan.FromMinutes(Math.Clamp(Math.Round(IdleShutdownMinutes), 1, 1440)));
            else _shutdown.ResetIdle();
            await RefreshRosterAsync(players, PlayerPresenceMode.OnlineSnapshot, sampledAt, cancellationToken);
            MarkRestSuccess(RestEndpoint.Players);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _shutdown.ResetIdle();
            MarkRestFailure(RestEndpoint.Players, exception);
            await RefreshRosterAsync(null, PlayerPresenceMode.Unknown, DateTimeOffset.Now, cancellationToken);
        }
    }

    private Task RefreshDiskAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = Path.GetPathRoot(_context.ServerPaths.ServerRoot) ?? _context.ServerPaths.ServerRoot;
        var drive = new DriveInfo(root);
        FreeDisk = drive.IsReady ? $"{drive.AvailableFreeSpace / (1024d * 1024d * 1024d):N1} GB" : "-";
        _nextDisk = DateTimeOffset.Now.AddSeconds(60);
        return Task.CompletedTask;
    }

    private void MarkRestSuccess(RestEndpoint endpoint)
    {
        _monitor.Succeeded(endpoint);
        UpdateRestState();
    }

    private void MarkRestFailure(RestEndpoint endpoint, Exception exception)
    {
        var failures = _monitor.Failed(endpoint);
        UpdateRestState();
        if (failures >= 2) MonitorError = $"REST {endpoint} 连续失败：{exception.Message}";
    }

    private void ResetStoppedDisplay()
    {
        RestState = "已关闭";
        Fps = FrameTime = Cpu = Memory = Uptime = "-";
        PlayerCount = "-";
        _monitor.Reset();
    }

    private async Task RefreshRosterAsync(
        IReadOnlyList<RestPlayer>? onlinePlayers,
        PlayerPresenceMode mode,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (_registry is null) return;
        var slot = _slots.GetSlot(_registry, _registry.ActiveSlotId);
        var playersDirectory = Path.Combine(_slots.GetSlotPath(_registry, slot.Id), slot.WorldGuid, "Players");
        var snapshot = await _roster.RefreshAsync(slot.WorldGuid, playersDirectory, onlinePlayers, mode, now, cancellationToken);
        ApplyPlayerSnapshot(snapshot);
        _nextPlayerDurationUpdate = now.AddMinutes(1);
    }

    private void ApplyPlayerSnapshot(PlayerRosterSnapshot snapshot)
    {
        if (!Players.SequenceEqual(snapshot.Players))
        {
            Players.Clear();
            foreach (var player in snapshot.Players) Players.Add(player);
        }
        PlayerRosterSummary = snapshot.PresenceKnown
            ? $"在线 {snapshot.OnlineCount} · 存档 {snapshot.SavedCount}"
            : $"在线状态未知 · 存档 {snapshot.SavedCount}";
    }

    private void UpdateRestState() => RestState = _monitor.Degraded
        ? (_monitor.Connected ? "部分异常" : "异常")
        : (_monitor.Connected ? "正常" : "重试中");
}
