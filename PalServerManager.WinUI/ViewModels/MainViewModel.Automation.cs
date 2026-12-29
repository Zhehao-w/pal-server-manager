using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

namespace HaoHaoTianTian.PalHR.ViewModels;

public partial class MainViewModel
{
    [RelayCommand]
    private async Task SetScheduleAsync()
    {
        if (IsBusy || _monitor.Current is not { } server) return;
        if (double.IsNaN(ScheduleHour) || double.IsNaN(ScheduleMinute))
        {
            StatusMessage = "请输入完整的预约小时和分钟。";
            return;
        }
        var hour = (int)Math.Clamp(Math.Truncate(ScheduleHour), 0, 23);
        var minute = (int)Math.Clamp(Math.Truncate(ScheduleMinute), 0, 59);
        ScheduleHour = hour;
        ScheduleMinute = minute;
        var localDateTime = DateTime.SpecifyKind(ScheduleDate.Date.AddHours(hour).AddMinutes(minute), DateTimeKind.Unspecified);
        var target = new DateTimeOffset(localDateTime, TimeZoneInfo.Local.GetUtcOffset(localDateTime));
        if (target <= DateTimeOffset.Now)
        {
            StatusMessage = "预约时间必须晚于现在。";
            return;
        }
        _shutdown.Schedule(new(target, server), DateTimeOffset.Now);
        HasSchedule = true;
        var action = SchedulePowerOff ? "保存、关服并关闭电脑" : "保存并关服，电脑保持开启";
        StatusMessage = $"已预约 {target:yyyy-MM-dd HH:mm}：{action}。";
        await AnnounceSafeAsync($"Server shutdown scheduled for {target:yyyy-MM-dd HH:mm} (server local time). The world will be saved first.");
    }

    [RelayCommand]
    private void CancelSchedule()
    {
        ClearSchedule();
        StatusMessage = "预约已取消。";
    }

    partial void OnIdleShutdownEnabledChanged(bool value)
    {
        _shutdown.ResetIdle();
        if (!value) IdleShutdownPowerOff = false;
        QueueSettings();
        StatusMessage = value ? "空服自动处理已开启；将在成功读取玩家状态后计时。" : "空服自动处理已关闭。";
    }

    partial void OnIdleShutdownMinutesChanged(double value)
    {
        _shutdown.ResetIdle();
        if (!double.IsFinite(value) || value < 1 || value > 1440) return;
        _lastIdleMinutes = (int)Math.Round(value);
        QueueSettings();
    }

    partial void OnIdleShutdownPowerOffChanged(bool value)
    {
        if (_initializingSettings) return;
        StatusMessage = value ? "本次已开启：空服保存关服后关闭电脑；重新打开管理器后恢复为关闭。" : "空服处理将只保存并关服，电脑保持开启。";
    }

    [ObservableProperty] public partial string ShutdownMessage { get; set; } = "";
    [NotifyPropertyChangedFor(nameof(Available), nameof(CanOperate))]
    [ObservableProperty] public partial bool ShutdownPending { get; set; }
    [ObservableProperty] public partial string SaveTime { get; set; } = "本次尚未保存";

    private void RefreshPower()
    {
        var seconds = _manager.ShutdownSeconds;
        ShutdownPending = seconds > 0;
        ShutdownMessage = ShutdownPending ? $"Windows 将在约 {seconds} 秒后关机，请保存其他工作。" : "";
    }

    [RelayCommand]
    private async Task AbortShutdownAsync()
    {
        try
        {
            await _manager.CancelShutdownAsync();
            StatusMessage = "已取消 Windows 关机。";
        }
        catch (Exception error) { ShowError(error.Message); }
        finally { RefreshPower(); }
    }

    private async Task TickShutdownAsync(DateTimeOffset now, CancellationToken token)
    {
        _shutdown.ExpireStaleSample(now);
        if (_shutdown.Scheduled is { At: var scheduled, Server: var server })
        {
            var remaining = scheduled - now;
            AutomationSummary = $"预约 {scheduled:MM-dd HH:mm} · 剩余 {FormatCountdown(remaining)}" +
                (SchedulePowerOff ? " · 将关闭电脑" : "");
            if (_shutdown.TakeWarning(now) is int seconds)
                _ = AnnounceSafeAsync($"Server shutdown in {FormatAnnouncement(seconds)}. The world will be saved first.");
            if (!Operating && remaining <= TimeSpan.Zero)
            {
                var powerOff = SchedulePowerOff;
                ClearSchedule();
                await RunOperationAsync(powerOff ? "预约保存关服并关闭电脑" : "预约保存并关服",
                    ct => _manager.SaveAndStopAsync(powerOff, ct, server));
            }
            return;
        }

        if (!_settingsReady)
        {
            AutomationSummary = "空服自动关服暂未启用：正在重试读取管理设置";
            return;
        }
        if (!IdleShutdownEnabled || !IsServerRunning || _shutdown.IdleDeadline is not { } deadline)
        {
            AutomationSummary = !IdleShutdownEnabled ? "空服自动关服已关闭" :
                $"空服 {IdleShutdownMinutes:0} 分钟后保存关服" + (IdleShutdownPowerOff ? " · 将关闭电脑" : "");
            return;
        }
        AutomationSummary = $"空服倒计时 {FormatCountdown(deadline - now)}" + (IdleShutdownPowerOff ? " · 将关闭电脑" : "");
        if (Operating || now < deadline || !await ConfirmEmptyServerAsync(token)) return;
        if (Operating || !IsServerRunning || !IdleShutdownEnabled || _shutdown.IdleDeadline != deadline) return;
        var power = IdleShutdownPowerOff;
        if (!await RunOperationAsync(power ? "空服保存关服并关闭电脑" : "空服保存并关服",
            ct => _manager.SaveAndStopAsync(power, ct, _monitor.Current)))
        {
            _shutdown.RetryIdle(DateTimeOffset.Now);
            if (_shutdown.IdleDeadline is not null) ShowError(OperationError + " 若持续无人在线，将在 5 分钟后重试。");
        }
    }

    private async Task RunAutomationClockAsync(CancellationToken cancellationToken)
    {
        var recoveringFromFailure = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.Now;
                RefreshPower();
                if (_manager.LastSave is { } saved) SaveTime = $"管理器保存于 {saved:HH:mm:ss}";
                if (!ShutdownPending) await TickShutdownAsync(now, cancellationToken);
                if (!IsBusy && _clearStatusAt <= now) StatusMessage = "";
                if (now >= _nextPlayerDurationUpdate && Players.Any(player => player.Status == "在线"))
                {
                    ApplyPlayerSnapshot(_roster.GetCurrentSnapshot(now));
                    _nextPlayerDurationUpdate = now.AddMinutes(1);
                }
                if (recoveringFromFailure)
                {
                    StatusMessage = "自动操作计时已恢复。";
                    recoveringFromFailure = false;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                recoveringFromFailure = true;
                StatusMessage = $"自动操作计时暂时失败，将自动重试：{exception.Message}";
            }

            try { await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    private async Task<bool> ConfirmEmptyServerAsync(CancellationToken cancellationToken)
    {
        try
        {
            var players = await _rest.GetPlayersAsync(cancellationToken);
            if (players.Count > 0) _shutdown.ResetIdle();
            return players.Count == 0;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _shutdown.ResetIdle();
            MarkRestFailure(RestEndpoint.Players, exception);
            StatusMessage = "空服确认失败，自动关服已推迟；将在重新确认空服后重新计时。";
            return false;
        }
    }

    private void ClearSchedule()
    {
        _shutdown.Schedule(null);
        HasSchedule = false;
        SchedulePowerOff = false;
    }

    private void QueueSettings()
    {
        if (!_settingsReady || _initializingSettings) return;
        _settings.Stage(new ManagerSettings
        {
            ExitAfterStop = ExitAfterStop,
            IdleShutdownEnabled = IdleShutdownEnabled,
            IdleShutdownMinutes = _lastIdleMinutes
        });
        _ = PersistSettingsAfterDebounceAsync(++_settingsWriteRevision, _lifetime.Token);
    }

    private async Task PersistSettingsAfterDebounceAsync(long revision, CancellationToken token)
    {
        try
        {
            await Task.Delay(400, token);
            if (revision == _settingsWriteRevision) await _settings.FlushAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { ShowError($"保存管理设置失败：{error.Message}"); }
    }

    internal Task FlushSettingsAsync() => _settings.FlushAsync();

    private async Task AnnounceSafeAsync(string message)
    {
        if (!IsServerRunning) return;
        try { await _manager.AnnounceAsync(message, _lifetime.Token); }
        catch (Exception exception) when (exception is not OperationCanceledException) { StatusMessage = $"预约已设置，但广播失败：{exception.Message}"; }
    }

    private static string FormatAnnouncement(int seconds) => seconds >= 60 && seconds % 60 == 0 ? $"{seconds / 60} minute{(seconds == 60 ? "" : "s")}" : $"{seconds} seconds";
    private static string FormatCountdown(TimeSpan value) => value.TotalHours >= 1 ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}" : $"{Math.Max(0, value.Minutes):00}:{Math.Max(0, value.Seconds):00}";
}
