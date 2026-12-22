using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HaoHaoTianTian.PalHR.Windows;

internal sealed class SteamUpdateNotice(InfoBar banner, Button button, string serverRoot) : IDisposable
{
    private readonly SteamCmdProvider _provider = new();
    private readonly CancellationTokenSource _lifetime = new();
    private DispatcherQueueTimer? _timer;
    private bool _checking, _disposed;

    internal void Start(bool periodic)
    {
        Refresh();
        if (!periodic) return;
        _timer = button.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromHours(6);
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }
    internal void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_checking || _disposed) return;
        _checking = true;
        try
        {
            if (SteamCmdProvider.IsUpdatePending(serverRoot))
            {
                Present("上次更新未完成", "完成修复后才能开服。", "重试更新");
                return;
            }
            if (!SteamCmdProvider.HasBinding(serverRoot)) { Present(null); return; }
            var cmd = _provider.GetSteamCmdRoot(serverRoot);
            if (cmd is null) { Present(null); return; }
            if (!_provider.IsApproved(serverRoot, cmd) || !File.Exists(Path.Combine(cmd, "steamcmd.exe")))
            {
                Present("SteamCMD 需要重新确认", "请在服务器设置中重新定位工具。", "进入设置");
                return;
            }
            var status = await _provider.CheckForUpdateAsync(cmd, serverRoot, _lifetime.Token);
            if (_disposed) return;
            Present(status.UpdateAvailable == true ? "有可用的服务器更新" : null,
                $"Build {status.InstalledBuildId} → {status.AvailableBuildId} · 确认后才会停服。");
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception)
        {
            if (!_disposed) Present(SteamCmdProvider.IsUpdatePending(serverRoot) ? "更新未完成 · 重试" : null);
        }
        finally { _checking = false; }
    }

    private void Present(string? text, string message = "", string action = "查看更新")
    {
        banner.Title = text ?? "";
        banner.Message = message;
        button.Content = action;
        banner.IsOpen = text is not null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer?.Stop();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
