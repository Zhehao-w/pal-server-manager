using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

namespace HaoHaoTianTian.PalHR.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly PalContext _context;
    private readonly ServerProcessService _processes;
    private readonly PalRestApiService _rest;
    private readonly SaveSlotService _slots;
    private readonly BackupService _backups;
    private readonly PlayerRosterService _roster;
    private readonly ServerManagerService _manager;
    private readonly SettingsService _settings;
    private readonly WorldSettingsService _worldSettings;
    private readonly KeepAwakeService _keepAwake;
    private readonly CancellationTokenSource _lifetime = new();
    private SaveSlotRegistry? _registry;
    private readonly ServerMonitor _monitor = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private DateTimeOffset _nextMetrics;
    private DateTimeOffset _nextDisk;
    private DateTimeOffset _nextMonitorCycle;
    private DateTimeOffset _nextPlayerDurationUpdate;
    private readonly ShutdownScheduler _shutdown = new();
    private bool _initializingSettings;
    private bool _settingsReady;
    private bool _initialized;
    private int _lastIdleMinutes = 15;
    private long _settingsWriteRevision;

    public MainViewModel(
        PalContext context,
        ServerProcessService processes,
        PalRestApiService rest,
        SaveSlotService slots,
        BackupService backups,
        PlayerRosterService roster,
        ServerManagerService manager,
        SettingsService settings,
        WorldSettingsService worldSettings,
        KeepAwakeService keepAwake)
    {
        _context = context;
        _processes = processes;
        _rest = rest;
        _slots = slots;
        _backups = backups;
        _roster = roster;
        _manager = manager;
        _settings = settings;
        _worldSettings = worldSettings;
        _keepAwake = keepAwake;
    }

    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }
    public Func<IReadOnlyList<BackupEntry>, bool, Task<BackupEntry?>>? ChooseBackupAsync { get; set; }
    public Func<WorldSettingsEditorSession, bool, Task<WorldSettingsEditorResult?>>? ShowWorldSettingsEditorAsync { get; set; }
    public event EventHandler? RequestClose;

    [ObservableProperty] public partial string ServerIdentity { get; set; } = "正在读取 ServerName…";
    [ObservableProperty] public partial string ServerState { get; set; } = "检测中";
    [ObservableProperty] public partial string PowerState { get; set; } = "";
    [ObservableProperty] public partial string ActiveSave { get; set; } = "-";
    [ObservableProperty] public partial string WorldUid { get; set; } = "-";
    [ObservableProperty] public partial string PlayerCount { get; set; } = "-";
    [ObservableProperty] public partial string PlayerRosterSummary { get; set; } = "正在读取存档…";
    [ObservableProperty] public partial string RestState { get; set; } = "检测中";
    [ObservableProperty] public partial string Fps { get; set; } = "-";
    [ObservableProperty] public partial string FrameTime { get; set; } = "-";
    [ObservableProperty] public partial string Cpu { get; set; } = "-";
    [ObservableProperty] public partial string Memory { get; set; } = "-";
    [ObservableProperty] public partial string Uptime { get; set; } = "-";
    [ObservableProperty] public partial string FreeDisk { get; set; } = "-";
    [ObservableProperty] public partial string StatusMessage { get; set; } = "正在连接服务器…";
    [ObservableProperty] public partial string UpdatedAt { get; set; } = "尚未刷新";
    [ObservableProperty] public partial DateTimeOffset ScheduleDate { get; set; } = DateTimeOffset.Now.Date;
    [ObservableProperty] public partial double ScheduleHour { get; set; } = 23;
    [ObservableProperty] public partial double ScheduleMinute { get; set; } = 30;
    [ObservableProperty] public partial bool SchedulePowerOff { get; set; } = true;
    [ObservableProperty] public partial bool IdleShutdownEnabled { get; set; } = true;
    [ObservableProperty] public partial double IdleShutdownMinutes { get; set; } = 15;
    [ObservableProperty] public partial bool IdleShutdownPowerOff { get; set; }
    [ObservableProperty] public partial string AutomationSummary { get; set; } = "正在读取自动关服设置…";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ErrorMessage), nameof(HasError))]
    public partial string OperationError { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ErrorMessage), nameof(HasError))]
    public partial string MonitorError { get; set; } = "";
    public string ErrorMessage => OperationError.Length > 0 ? OperationError : MonitorError;
    public bool HasError => ErrorMessage.Length > 0;
    private DateTimeOffset _clearStatusAt;
    partial void OnStatusMessageChanged(string value) => _clearStatusAt = DateTimeOffset.Now.AddSeconds(8);
    internal void ShowError(string message)
    {
        StatusMessage = "";
        OperationError = message;
    }

    private bool Operating => IsBusy || _manager.IsBusy;
    [NotifyPropertyChangedFor(nameof(Available), nameof(CanOperate))]
    [ObservableProperty] public partial bool EditingWorld { get; set; }
    public bool Available => !IsBusy && !EditingWorld && !ShutdownPending;
    public bool CanOperate => Available && IsServerRunning;
    [NotifyPropertyChangedFor(nameof(Available), nameof(CanOperate))]
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [NotifyPropertyChangedFor(nameof(CanOperate))]
    [ObservableProperty] public partial bool IsServerRunning { get; set; }
    [ObservableProperty] public partial bool HasSchedule { get; set; }

    public ObservableCollection<PlayerInfo> Players { get; } = [];

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        var token = _lifetime.Token;
        IsBusy = true;
        try
        {
            await ReloadAsync(token);
            if (!_monitor.IdentityFailed) StatusMessage = IsServerRunning ? "服务器状态已连接。" : "服务器当前未运行。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            MonitorError = $"初始化刷新失败，将自动重试：{exception.Message}";
            RestState = "不可用";
            _nextMonitorCycle = DateTimeOffset.Now.AddSeconds(1);
        }
        finally
        {
            IsBusy = false;
            if (!token.IsCancellationRequested)
            {
                _ = RunMonitorAsync(token);
                _ = RunAutomationClockAsync(token);
            }
        }
    }

    private async Task LoadInitialSettingsAsync(CancellationToken token)
    {
        if (_settingsReady) return;
        _initializingSettings = true;
        try
        {
            var saved = await _settings.LoadAsync(token);
            ExitAfterStop = saved.ExitAfterStop;
            IdleShutdownEnabled = saved.IdleShutdownEnabled;
            IdleShutdownMinutes = saved.IdleShutdownMinutes;
            IdleShutdownPowerOff = false;
            _settingsReady = true;
        }
        finally { _initializingSettings = false; }
    }

    [ObservableProperty] public partial bool ExitAfterStop { get; set; }
    partial void OnExitAfterStopChanged(bool value)
    {
        QueueSettings();
    }

    public IReadOnlyList<SaveSlot> Worlds => _registry?.Slots ?? [];
    public Task StartWorldAsync(int? slotId = null) =>
        RunOperationAsync("启动服务器", ct => slotId is int id ? _manager.SwitchAndStartAsync(id, ct) : _manager.StartActiveAsync(ct));

    public async Task ExecuteStartupChoiceAsync(StartupChoice choice)
    {
        switch (choice.Mode)
        {
            case StartupMode.Existing when choice.SlotId is { } slotId:
                await StartWorldAsync(slotId);
                break;
            case StartupMode.Create when choice.Tag is { } tag:
                await RunOperationAsync("创建并启动新存档", token => _manager.CreateAndStartAsync(
                    tag,
                    choice.WorldSettings ?? new NewWorldSettingsChoice(NewWorldSettingsMode.CopyCurrent),
                    token));
                break;
            case StartupMode.Rollback when choice.Backup is { } backup && choice.SlotId is { } restoreId:
                await RunOperationAsync("回档并启动服务器", token => _manager.RestoreBackupAsync(restoreId, backup, true, token));
                break;
            default:
                StatusMessage = "启动选择无效，未对存档执行操作。";
                break;
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        OperationError = "";
        try { await ReloadAsync(); if (!_monitor.IdentityFailed) StatusMessage = "状态已刷新。"; }
        catch (Exception error) { ShowError($"刷新失败：{error.Message}"); }
        finally { IsBusy = false; }
    }

    internal Task ReloadAsync() => ReloadAsync(_lifetime.Token);

    private async Task ReloadAsync(CancellationToken token)
    {
        await LoadInitialSettingsAsync(token);
        _registry = await _slots.LoadAsync(token);
        UpdateSlotIdentity();
        await RefreshStatusAsync(full: true, token);
    }

    [RelayCommand]
    private async Task SaveAsync() => await RunOperationAsync("保存世界", token => _manager.SaveAsync(token));

    [RelayCommand]
    private async Task RestartAsync()
    {
        if (IsBusy || !IsServerRunning) return;
        if (!await Confirm("保存并重启", $"将保存当前存档 {ActiveSave}，全服广播后等待 10 秒正常关服，再以同一存档启动。\n\n当前在线玩家：{PlayerCount}\n\n继续吗？")) return;
        ClearSchedule();
        await RunOperationAsync("保存并重启服务器", token => _manager.RestartAsync(token));
    }

    [RelayCommand]
    private Task SaveStopAsync() => StopAndCloseAsync("保存并关服",
        "将保存世界并广播，10 秒后关服。",
        token => _manager.SaveAndStopAsync(false, token));

    [RelayCommand]
    private Task ForceStopAsync() => StopAndCloseAsync("不保存强制关服",
        "将立即结束服务器进程。上次保存后的进度可能永久丢失。",
        _manager.ForceStopAsync);

    private async Task StopAndCloseAsync(string action, string warning, Func<CancellationToken, Task> stop)
    {
        if (!CanOperate || !await Confirm(action, $"当前世界：{ActiveSave} · 在线 {PlayerCount}\n\n{warning}")) return;
        ClearSchedule();
        if (await RunOperationAsync(action, stop) && ExitAfterStop)
        {
            try { await FlushSettingsAsync(); }
            catch (Exception error) { ShowError($"关服成功，管理设置保存失败，未退出：{error.Message}"); return; }
            RequestClose?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private async Task RollbackAsync()
    {
        if (IsBusy || _registry is null || ChooseBackupAsync is null) return;
        try
        {
            IsBusy = true;
            var targetId = _registry.ActiveSlotId;
            var available = await _backups.ListAsync(_registry, _lifetime.Token);
            var wasRunning = IsServerRunning;
            var choice = await ChooseBackupAsync(available, wasRunning);
            IsBusy = false;
            if (choice is null) return;
            ClearSchedule();
            await RunOperationAsync(wasRunning ? "保存、回档并重启服务器" : "恢复当前存档备份",
                token => _manager.RestoreBackupAsync(targetId, choice, wasRunning, token));
        }
        catch (Exception exception) { ShowError($"无法开始回档：{exception.Message}"); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task EditWorldSettingsAsync()
    {
        if (!Available || _registry is null || ShowWorldSettingsEditorAsync is null) return;
        EditingWorld = true;
        try
        {
            var slot = _slots.GetSlot(_registry, _registry.ActiveSlotId);
            var session = await _worldSettings.LoadEditorSessionAsync(slot, _lifetime.Token);
            var result = await ShowWorldSettingsEditorAsync(session, IsServerRunning);
            if (result is null) return;
            if (result.RestartRequested && IsServerRunning &&
                (ConfirmAsync is null || !await ConfirmAsync("保存世界设置并重启", $"将先保存当前存档 {ActiveSave}，全服广播后正常关服，再应用新设置并启动。\n\n当前在线玩家：{PlayerCount}\n\n继续吗？"))) return;
            if (Operating || _manager.ShutdownSeconds > 0)
                throw new InvalidOperationException("正在执行服务器操作或关机，未保存修改。");
            await _manager.RunExclusiveAsync("保存世界设置", async ct =>
            {
                var current = await _slots.LoadAsync(ct);
                if (current.ActiveSlotId != slot.Id || _slots.GetSlot(current, slot.Id).WorldGuid != slot.WorldGuid)
                    throw new InvalidOperationException("活动世界已改变，请刷新。");
                await _worldSettings.SaveEditorResultAsync(slot, session, result, ct);
            }, _lifetime.Token);
            if (result.RestartRequested && IsServerRunning)
            {
                ClearSchedule();
                await RunOperationAsync("应用世界设置并重启服务器", token => _manager.RestartAsync(token));
            }
            else
            {
                StatusMessage = IsServerRunning
                    ? "世界设置已保存；修改将在服务器下次启动后生效。"
                    : "世界设置已保存；下次启动此存档时生效。";
            }
        }
        catch (Exception exception) { ShowError($"世界设置操作失败：{exception.Message}"); }
        finally { EditingWorld = false; }
    }

    private async Task<bool> RunOperationAsync(string description, Func<CancellationToken, Task> operation, bool refreshAfterOperation = true)
    {
        if (IsBusy) return false;
        if (_manager.ShutdownSeconds > 0) { ShowError("请先取消 Windows 关机。"); return false; }
        IsBusy = true;
        OperationError = "";
        StatusMessage = $"{description}，请稍候…";
        var succeeded = false;
        try
        {
            await operation(_lifetime.Token);
            succeeded = true;
            StatusMessage = $"{description}已完成。";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (OperationCanceledException) { StatusMessage = $"{description}已取消。"; }
        catch (Exception exception) { ShowError($"{description}失败：{exception.Message}"); }
        finally
        {
            RefreshPower();
            try { if (refreshAfterOperation && !_lifetime.IsCancellationRequested) await ReloadAsync(); }
            catch (Exception error)
            {
                ShowError((HasError ? ErrorMessage : StatusMessage) + $" 刷新失败：{error.Message}");
            }
            finally { IsBusy = false; }
        }
        return succeeded;
    }

    private void UpdateSlotIdentity()
    {
        if (_registry is null) return;
        var slot = _slots.GetSlot(_registry, _registry.ActiveSlotId);
        ActiveSave = $"{slot.Id} · {slot.Tag}";
        WorldUid = slot.WorldGuid;
    }

    public async Task<bool> ConfirmExitAsync()
    {
        if (IsBusy) return false;
        IsBusy = true;
        try
        {
            try { await FlushSettingsAsync(); }
            catch (Exception error)
            {
                if (ConfirmAsync is null || !await ConfirmAsync("管理设置保存失败", $"{error.Message}\n放弃未保存的设置并继续退出？")) return false;
            }
            if (_manager.ShutdownSeconds > 0)
                return ConfirmAsync != null && await ConfirmAsync("Windows 正在倒计时关机", "退出后 Windows 仍会关机，且无法再通过管理器撤销。确定退出？");
            bool? running;
            try { running = (await _processes.GetSnapshotAsync(_lifetime.Token)).IsRunning; }
            catch (InvalidOperationException) { running = null; }
            if (running == false && !HasSchedule) return true;
            var message = running switch
            {
                true => "服务器仍在运行。退出后服务器将继续运行，但防睡眠保护、监控和空服自动关服会停止。",
                null => "无法确认服务器状态。退出不会关服，防睡眠保护、监控和空服自动关服会停止。",
                false => "服务器已关闭。"
            };
            if (HasSchedule) message += "\n\n当前预约将被取消，重新打开管理器后不会恢复。";
            if (ConfirmAsync is null || !await ConfirmAsync("退出管理器", message)) return false;
            ClearSchedule();
            return true;
        }
        finally { IsBusy = false; }
    }

    private async Task<bool> Confirm(string title, string message)
    {
        if (IsBusy || ConfirmAsync is null) return false;
        IsBusy = true;
        try { return await ConfirmAsync(title, message); }
        finally { IsBusy = false; }
    }

    private static string FormatDuration(TimeSpan value) => value.TotalDays >= 1 ? $"{(int)value.TotalDays}天 {value:hh\\:mm\\:ss}" : value.ToString(@"hh\:mm\:ss");

    public void Dispose()
    {
        _lifetime.Cancel();
        _keepAwake.Dispose();
        _roster.Dispose();
        _lifetime.Dispose();
    }

}
