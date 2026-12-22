using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

namespace HaoHaoTianTian.PalHR.ViewModels;

public partial class MainViewModel
{
    private async Task RefreshAllAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.Now;
        await RefreshProcessAsync(now, cancellationToken);
        await RefreshDiskAsync(cancellationToken);
        if (!IsServerRunning || !_hasRestSuccess)
        {
            try { ServerIdentity = $"{await _rest.GetConfiguredServerNameAsync(cancellationToken)} · 服务器版本待连接"; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            { ServerIdentity = "无法读取服务器名 · 请检查启动配置"; }
        }
        if (IsServerRunning)
        {
            if (await RefreshInfoAsync(cancellationToken))
            {
                await RefreshMetricsAsync(cancellationToken);
                await RefreshPlayersAsync(cancellationToken);
            }
        }
        else
        {
            ResetStoppedDisplay();
            await RefreshRosterAsync(null, PlayerPresenceMode.ServerStopped, now, cancellationToken);
        }
        SetRefreshDeadlines(now);
        UpdatedAt = $"更新于 {DateTime.Now:HH:mm:ss}";
    }

    private async Task RunMonitorAsync(CancellationToken cancellationToken)
    {
        var recoveringFromFailure = OperationFailed;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.Now;
                if (now >= _nextMonitorCycle && !IsBusy)
                {
                    _nextMonitorCycle = now.AddSeconds(10);
                    if (recoveringFromFailure)
                    {
                        // Retry the whole initial refresh, including the roster of a
                        // stopped server. Incremental sampling alone may never revisit it.
                        await ReloadAsync(cancellationToken);
                        if (_infoFailures == 0) StatusMessage = IsServerRunning ? "服务器状态监测已恢复。" : "服务器状态监测已恢复；服务器当前未运行。";
                        recoveringFromFailure = false;
                    }
                    else
                    {
                        if (now >= _nextProcess) await RefreshProcessAsync(now, cancellationToken);
                        if (now >= _nextDisk) await RefreshDiskAsync(cancellationToken);
                        if (IsServerRunning)
                        {
                            if ((now >= _nextPlayers || now >= _nextMetrics) && await RefreshInfoAsync(cancellationToken))
                            {
                                if (now >= _nextPlayers) await RefreshPlayersAsync(cancellationToken);
                                if (now >= _nextMetrics) await RefreshMetricsAsync(cancellationToken);
                            }
                        }
                        else ResetStoppedDisplay();
                        UpdatedAt = $"更新于 {DateTime.Now:HH:mm:ss}";
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                recoveringFromFailure = true;
                _nextMonitorCycle = DateTimeOffset.Now.AddSeconds(10);
                if (!OperationFailed) ShowError($"状态刷新暂时失败，将自动重试：{exception.Message}");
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
            ServerState = "状态未知";
            PowerState = "";
            _shutdown.ResetIdle();
            throw;
        }
        var wasRunning = IsServerRunning;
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
        if (_previousProcess is { } previous && _previousProcessAt is { } previousAt && snapshot.IsRunning)
        {
            var elapsed = (now - previousAt).TotalSeconds;
            var cpuDelta = snapshot.TotalCpuSeconds - previous.TotalCpuSeconds;
            Cpu = elapsed > 0 && cpuDelta >= 0 ? $"{Math.Clamp(cpuDelta / elapsed * 100 / Environment.ProcessorCount, 0, 100):N1}%" : "-";
        }
        else Cpu = snapshot.IsRunning ? "采样中" : "-";
        if (snapshot.StartedAt is { } started) Uptime = FormatDuration(now - started);
        _previousProcess = snapshot;
        _previousProcessAt = now;
        _nextProcess = now.AddSeconds(10);

        if (snapshot.IsRunning && !wasRunning)
        {
            _nextMetrics = _nextPlayers = DateTimeOffset.MinValue;
            _shutdown.ResetIdle();
        }
        else if (!snapshot.IsRunning && wasRunning)
        {
            _shutdown.ResetIdle();
            await RefreshRosterAsync(null, PlayerPresenceMode.ServerStopped, now, cancellationToken);
        }
    }

    private async Task<bool> RefreshInfoAsync(CancellationToken cancellationToken)
    {
        try
        {
            var registry = _registry ?? throw new InvalidOperationException("请先载入存档。");
            var info = await _rest.RequireWorldAsync(_slots.GetSlot(registry, registry.ActiveSlotId).WorldGuid, cancellationToken);
            ServerIdentity = $"{info.ServerName} · {info.Version}";
            var recovered = _infoFailures > 0;
            MarkRestSuccess(RestEndpoint.Info);
            if (recovered && StatusMessage.StartsWith("无法确认服务器身份", StringComparison.Ordinal))
                StatusMessage = "服务器身份已重新确认。";
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _shutdown.ResetIdle();
            MarkRestFailure(RestEndpoint.Info, exception);
            RestState = "未确认";
            PlayerCount = Fps = FrameTime = "-";
            if (!OperationFailed || StatusMessage.StartsWith("无法确认服务器身份", StringComparison.Ordinal))
                ShowError($"无法确认服务器身份，已暂停空服计时。{exception.Message}");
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
            if (metrics.UptimeSeconds is { } seconds) Uptime = FormatDuration(TimeSpan.FromSeconds(seconds));
            MarkRestSuccess(RestEndpoint.Metrics);
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { MarkRestFailure(RestEndpoint.Metrics, exception); }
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
        finally { _nextPlayers = DateTimeOffset.Now.AddSeconds(10); }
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
        SetFailures(endpoint, 0);
        _hasRestSuccess = true;
        UpdateRestState();
    }

    private void MarkRestFailure(RestEndpoint endpoint, Exception exception)
    {
        var failures = GetFailures(endpoint) + 1;
        SetFailures(endpoint, failures);
        UpdateRestState();
        if (failures >= 2 && !OperationFailed) StatusMessage = $"REST {endpoint} 连续失败：{exception.Message}";
    }

    private void ResetStoppedDisplay()
    {
        RestState = "已关闭";
        Fps = FrameTime = Cpu = Memory = Uptime = "-";
        PlayerCount = "-";
        _infoFailures = _metricsFailures = _playersFailures = 0;
        _hasRestSuccess = false;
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

    private int GetFailures(RestEndpoint endpoint) => endpoint switch
    {
        RestEndpoint.Info => _infoFailures,
        RestEndpoint.Metrics => _metricsFailures,
        _ => _playersFailures
    };

    private void SetFailures(RestEndpoint endpoint, int value)
    {
        if (endpoint == RestEndpoint.Info) _infoFailures = value;
        else if (endpoint == RestEndpoint.Metrics) _metricsFailures = value;
        else _playersFailures = value;
    }

    private void UpdateRestState()
    {
        RestState = _infoFailures >= 2 || _metricsFailures >= 2 || _playersFailures >= 2
            ? (_hasRestSuccess ? "部分异常" : "异常")
            : (_hasRestSuccess ? "正常" : "重试中");
    }

    private void SetRefreshDeadlines(DateTimeOffset now)
    {
        _nextProcess = now.AddSeconds(10);
        _nextMetrics = now.AddSeconds(20);
        _nextPlayers = now.AddSeconds(10);
        _nextDisk = now.AddSeconds(60);
        _nextMonitorCycle = now.AddSeconds(10);
    }

    private void ForceRefreshDue() =>
        _nextProcess = _nextMetrics = _nextPlayers = _nextDisk = _nextMonitorCycle = DateTimeOffset.MinValue;
}
