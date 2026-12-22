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
        if (IsBusy || !IsServerRunning) return;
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
            ShowError("预约时间必须晚于现在。");
            return;
        }
        _shutdown.Schedule(target);
        _lastScheduleRemainingSeconds = (target - DateTimeOffset.Now).TotalSeconds;
        HasSchedule = true;
        _scheduleAnnouncements.Clear();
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
        if (_settingsReady && !_initializingSettings) _ = PersistSettingsAsync();
        StatusMessage = value ? "空服自动处理已开启；将在成功读取玩家状态后计时。" : "空服自动处理已关闭。";
    }

    partial void OnIdleShutdownMinutesChanged(double value)
    {
        _shutdown.ResetIdle();
        if (!_settingsReady || _initializingSettings || !double.IsFinite(value) || value < 1 || value > 1440) return;
        var revision = Interlocked.Increment(ref _settingsWriteRevision);
        _ = PersistSettingsAfterDebounceAsync(revision);
    }

    partial void OnIdleShutdownPowerOffChanged(bool value)
    {
        if (_initializingSettings) return;
        StatusMessage = value ? "本次已开启：空服保存关服后关闭电脑；重新打开管理器后恢复为关闭。" : "空服处理将只保存并关服，电脑保持开启。";
    }

    private async Task TickShutdownAsync(DateTimeOffset now, CancellationToken token)
    {
        _shutdown.ExpireStaleSample(now);
        if (_shutdown.ScheduledAt is { } scheduled)
        {
            var remaining = scheduled - now;
            AutomationSummary = $"预约 {scheduled:MM-dd HH:mm} · 剩余 {FormatCountdown(remaining)}" +
                (SchedulePowerOff ? " · 将关闭电脑" : "");
            foreach (var threshold in new[] { 600, 300, 60, 10 })
            {
                if (_lastScheduleRemainingSeconds > threshold && remaining.TotalSeconds <= threshold &&
                    remaining.TotalSeconds > 0 && _scheduleAnnouncements.Add(threshold))
                    _ = AnnounceSafeAsync($"Server shutdown in {FormatAnnouncement(threshold)}. The world will be saved first.");
            }
            _lastScheduleRemainingSeconds = remaining.TotalSeconds;
            if (!IsBusy && remaining <= TimeSpan.Zero)
            {
                var powerOff = SchedulePowerOff;
                ClearSchedule();
                await RunOperationAsync(powerOff ? "预约保存关服并关闭电脑" : "预约保存并关服",
                    ct => _manager.SaveAndStopAsync(powerOff, ct));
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
        if (IsBusy || now < deadline || !await ConfirmEmptyServerAsync(token)) return;
        if (IsBusy || !IsServerRunning || !IdleShutdownEnabled || _shutdown.IdleDeadline != deadline) return;
        var power = IdleShutdownPowerOff;
        if (!await RunOperationAsync(power ? "空服保存关服并关闭电脑" : "空服保存并关服",
            ct => _manager.SaveAndStopAsync(power, ct)))
        {
            _shutdown.RetryIdle(DateTimeOffset.Now);
            if (_shutdown.IdleDeadline is not null) ShowError(StatusMessage + " 若持续无人在线，将在 5 分钟后重试。");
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
                await TickShutdownAsync(now, cancellationToken);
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
        _lastScheduleRemainingSeconds = null;
        HasSchedule = false;
        _scheduleAnnouncements.Clear();
    }

    private async Task PersistSettingsAsync()
    {
        try
        {
            await _settings.SaveAsync(new ManagerSettings
            {
                ExitAfterStop = ExitAfterStop,
                IdleShutdownEnabled = IdleShutdownEnabled,
                IdleShutdownMinutes = (int)Math.Clamp(Math.Round(IdleShutdownMinutes), 1, 1440)
            }, _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) { StatusMessage = $"保存空服设置失败：{exception.Message}"; }
    }

    private async Task PersistSettingsAfterDebounceAsync(long revision)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(400), _lifetime.Token);
            if (revision == Interlocked.Read(ref _settingsWriteRevision)) await PersistSettingsAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task AnnounceSafeAsync(string message)
    {
        if (!IsServerRunning) return;
        try { await _manager.AnnounceAsync(message, _lifetime.Token); }
        catch (Exception exception) when (exception is not OperationCanceledException) { StatusMessage = $"预约已设置，但广播失败：{exception.Message}"; }
    }

    private static string FormatAnnouncement(int seconds) => seconds >= 60 ? $"{seconds / 60} minute{(seconds == 60 ? "" : "s")}" : $"{seconds} seconds";
    private static string FormatCountdown(TimeSpan value) => value.TotalHours >= 1 ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}" : $"{Math.Max(0, value.Minutes):00}:{Math.Max(0, value.Seconds):00}";
}
