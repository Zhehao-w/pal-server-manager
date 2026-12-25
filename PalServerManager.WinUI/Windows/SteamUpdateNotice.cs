using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HaoHaoTianTian.PalHR.Windows;

internal sealed class SteamUpdateNotice(InfoBar banner, Button button, Button summary, string serverRoot) : IDisposable
{
    private readonly SteamCmdProvider _provider = new();
    private readonly CancellationTokenSource _lifetime = new();
    private DispatcherQueueTimer? _timer;
    private bool _checking, _disposed;

    private bool _recheck;
    internal bool IsShortcut(object sender) => ReferenceEquals(sender, summary) || ReferenceEquals(sender, button);
    internal void OnStatusClick(object sender, RoutedEventArgs e, RoutedEventHandler open)
    {
        if (_recheck) Refresh();
        else open(sender, e);
    }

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
        _recheck = false;
        banner.IsOpen = false;
        summary.Content = "正在检查更新…";
        summary.IsEnabled = false;
        try
        {
            if (SteamCmdProvider.IsUpdatePending(serverRoot))
            {
                Present("上次更新未完成", "完成修复后才能开服。", "重试更新");
                return;
            }
            if (!SteamCmdProvider.HasBinding(serverRoot))
            {
                Present(null);
                summary.Content = SteamDesktopProvenance.IsSteamLibraryInstall(serverRoot) ? "由 Steam 管理" : "未绑定 SteamCMD";
                return;
            }
            var cmd = _provider.GetSteamCmdRoot(serverRoot);
            if (cmd is null || !_provider.ToolReady(serverRoot, cmd))
            {
                Present("请重新定位 SteamCMD", "请重新确认工具所在目录。", "重新定位");
                return;
            }
            var status = await _provider.CheckForUpdateAsync(cmd, serverRoot, _lifetime.Token);
            if (_disposed) return;
            _recheck = status.UpdateAvailable != true;
            summary.Content = status.UpdateAvailable == false ? $"已是最新 · {DateTime.Now:HH:mm}" : "检查失败 · 重试";
            Present(status.UpdateAvailable == true ? "有可用的服务器更新" : null,
                $"Build {status.InstalledBuildId} → {status.AvailableBuildId} · 确认后才会停服。");
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception)
        {
            if (!_disposed) { _recheck = true; Present(null); summary.Content = "检查失败 · 重试"; }
        }
        finally { _checking = false; if (!_disposed) summary.IsEnabled = true; }
    }

    private void Present(string? text, string message = "", string action = "查看更新")
    {
        if (text != null) summary.Content = text;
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
