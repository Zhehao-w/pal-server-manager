using System.Diagnostics;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static HaoHaoTianTian.PalHR.Windows.DataLocationDialog;

namespace HaoHaoTianTian.PalHR.Windows;

internal static partial class SteamServerDialogs
{
    internal static async Task DiagnosticsAsync(XamlRoot root, ServerManagerService manager, string server)
    {
        var paths = new ServerPaths(server);
        var check = await manager.CheckStartupConfigurationAsync();
        var body = Body();
        var provider = new SteamCmdProvider();
        var status = File.Exists(paths.ServerExe) ? "已找到启动程序" : "缺少 PalServer.exe";
        if (SteamCmdProvider.IsUpdatePending(server)) status = "下载未完成，请在服务器更新中重试";
        else if (SteamCmdProvider.HasBinding(server))
        {
            try
            {
                var cmd = provider.GetSteamCmdRoot(server);
                status = $"Steam Build {provider.InspectInstallation(server).BuildId} · " +
                    (cmd != null && provider.IsApproved(server, cmd) && File.Exists(Path.Combine(cmd, "steamcmd.exe"))
                        ? "工具已绑定" : "请重新定位 SteamCMD");
            }
            catch (Exception ex) { status = ex.Message; }
        }
        var drive = new DriveInfo(Path.GetPathRoot(server)!);
        body.Children.Add(Card(status, $"{server}\n磁盘剩余 {drive.AvailableFreeSpace / 1073741824d:N1} GB"));
        body.Children.Add(Card(check.Passed ? "世界与配置检查通过" : "世界或配置需要检查",
            string.Join("\n", check.Issues.Append(check.ConnectionStatus))));
        body.Children.Add(Line(manager.SleepProtected ? "防睡眠保护已生效" : "防睡眠保护未激活或尚未确认"));
        body.Children.Add(await FirewallAsync(paths));
        if (await Dialog(root, "服务器诊断", body, "检查与修复配置").ShowAsync() == ContentDialogResult.Primary)
            await ServerConfigurationDialog.ShowAsync(root, manager);
    }

    internal static async Task LaunchOptionsAsync(XamlRoot root, string server)
    {
        var paths = new ServerPaths(server);
        var body = Body();
        var status = Line("");
        string initial;
        try { initial = string.Join(' ', SteamServerOptions.Read(paths)); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        { initial = ""; status.Text = ex.Message + " 保存将替换原参数。"; }
        var field = new TextBox { Header = "下次通过管理器启动时生效", Text = initial, TextWrapping = TextWrapping.Wrap,
            PlaceholderText = "-port=8211 -publiclobby" };
        body.Children.Add(field);
        body.Children.Add(Line("可用参数  -port、-publicport、-publicip、-publiclobby、-useperfthreads、-NoAsyncLoadingThread、-UseMultithreadForDS。用空格分隔，留空恢复默认。"));
        body.Children.Add(Line("修改游戏端口后，请同步检查防火墙与路由器端口转发。"));
        body.Children.Add(status);
        var dialog = Dialog(root, "启动参数", body, "保存");
        while (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            try { await SteamServerOptions.SaveAsync(paths, field.Text, default); return; }
            catch (Exception ex) { status.Text = ex.Message; }
        }
    }

    internal static async Task BackupSpaceAsync(XamlRoot root, BackupService service)
    {
        while (true)
        {
            var items = await service.StorageAsync();
            var body = Body();
            body.Children.Add(Line($"已登记世界可回档备份 · {items.Count} 份 · 共 {items.Sum(x => x.Entry.SizeMb):N1} MB"));
            var filter = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            filter.Items.Add("全部世界");
            var worlds = items.Select(x => (x.SlotId, x.Tag)).Distinct().ToList();
            foreach (var world in worlds) filter.Items.Add($"{world.SlotId} · {world.Tag}");
            filter.SelectedIndex = 0;
            var list = new ListView { MaxHeight = Math.Clamp(root.Size.Height * .38, 108, 380), SelectionMode = ListViewSelectionMode.Single };
            var summary = Line("");
            var open = Button("打开所选目录");
            body.Children.Add(filter);
            body.Children.Add(list);
            body.Children.Add(summary);
            body.Children.Add(open);
            body.Children.Add(Line("只可清理旧的管理器快照。保留每个世界最新的保护快照、游戏自动备份与已删除世界的恢复副本。"));
            var dialog = Dialog(root, "备份空间", body, "清理所选快照…");
            StoredBackup? Selected() => (list.SelectedItem as ListViewItem)?.Tag as StoredBackup;
            void Update()
            {
                dialog.IsPrimaryButtonEnabled = Selected()?.CanRemove == true;
                open.IsEnabled = Selected() != null;
            }
            void Refresh()
            {
                list.Items.Clear();
                var visible = items.Where(x => filter.SelectedIndex <= 0 || x.SlotId == worlds[filter.SelectedIndex - 1].SlotId).ToList();
                foreach (var item in visible)
                    list.Items.Add(new ListViewItem { Tag = item, Content = Line($"{item.Tag} · {item.Entry.DisplayText}") });
                summary.Text = $"当前列表 {visible.Count} 份 · {visible.Sum(x => x.Entry.SizeMb):N1} MB";
                Update();
            }
            filter.SelectionChanged += (_, _) => Refresh();
            list.SelectionChanged += (_, _) => Update();
            open.Click += (_, _) =>
            {
                try
                {
                    if (Selected() is { } item && Directory.Exists(item.Entry.Path))
                        Process.Start(new ProcessStartInfo(item.Entry.Path) { UseShellExecute = true })?.Dispose();
                }
                catch (Exception ex) { summary.Text = ex.Message; }
            };
            Refresh();
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || Selected() is not { } selected) return;
            if (await ManagerDialogs.ConfirmAsync(root, "永久删除快照", $"{selected.Tag} · {selected.Entry.DisplayText}\n{selected.Entry.Path}\n\n删除后无法恢复。"))
                await service.RemoveOldAsync(selected);
        }
    }
}
