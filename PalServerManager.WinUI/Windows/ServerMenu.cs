using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HaoHaoTianTian.PalHR.Windows;

internal sealed class ServerMenu(Func<bool> busy, Action<bool> setBusy, Action<string> report, Func<Task>? flush = null)
{
    internal bool IsOpen { get; private set; }

    internal async Task<bool> RunAsync(Func<Task> show, bool allowMonitoring = false)
    {
        if (IsOpen || busy()) return false;
        IsOpen = true;
        if (!allowMonitoring) setBusy(true);
        try
        {
            if (flush is not null && !allowMonitoring) await flush();
            await show();
            return true;
        }
        catch (Exception error) { report($"无法完成设置：{error.Message}"); return false; }
        finally
        {
            if (!allowMonitoring) setBusy(false);
            IsOpen = false;
        }
    }

    internal void Populate(MenuFlyout menu, FrameworkElement root, ServerManagerService manager, string server, Func<XamlRoot, Task> location,
        RoutedEventHandler setup, RoutedEventHandler update, RoutedEventHandler backups)
    {
        // Keep the dashboard's optional two-way bound toggle after the common server actions.
        void Add(string text, RoutedEventHandler click, int? index = null)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += click;
            menu.Items.Insert(index ?? menu.Items.Count, item);
        }

        Add("服务器安装与更新…", update, 0);
        Add("切换或重新定位服务器…", setup, 1);
        Add("启动参数…", async (_, _) => await RunAsync(() => SteamServerDialogs.LaunchOptionsAsync(root.XamlRoot, manager, server), allowMonitoring: true), 2);
        Add("服务器诊断…", async (_, _) => await RunAsync(() => SteamServerDialogs.DiagnosticsAsync(root.XamlRoot, manager, server), allowMonitoring: true), 3);
        Add("备份空间…", backups, 4);
        Add("数据位置…", async (_, _) => await RunAsync(() => location(root.XamlRoot)));
        Add("关于与许可…", async (_, _) => await RunAsync(() => ManagerDialogs.ShowAboutAsync(root.XamlRoot), allowMonitoring: true));
    }
}
