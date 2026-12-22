using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HaoHaoTianTian.PalHR.Windows;

internal sealed class SteamUpdateNotice(Button button, string serverRoot) : IDisposable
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
                Present("更新未完成 · 重试");
                return;
            }
            var cmd = _provider.GetSteamCmdRoot(serverRoot);
            if (cmd is null) { Present(null); return; }
            var status = await _provider.CheckForUpdateAsync(cmd, serverRoot, _lifetime.Token);
            if (_disposed) return;
            Present(status.UpdateAvailable == true ? "有服务器更新" : null);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception)
        {
            if (!_disposed) Present(SteamCmdProvider.IsUpdatePending(serverRoot) ? "更新未完成 · 重试" : null);
        }
        finally { _checking = false; }
    }

    private void Present(string? text)
    {
        if (text is not null) button.Content = text;
        button.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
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
