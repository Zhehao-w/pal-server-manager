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
        body.Children.Add(Card(status, server));
        body.Children.Add(Card("磁盘可用空间", Disk("服务器", server) + "\n" + Disk("管理器备份", manager.Backups.BackupRoot)));
        body.Children.Add(Card(check.Passed ? "世界与配置检查通过" : "世界或配置需要检查",
            string.Join("\n", check.Issues.Append(check.ConnectionStatus))));
        body.Children.Add(Line(manager.SleepProtected ? "防睡眠保护已生效" : "防睡眠保护未激活或尚未确认"));
        body.Children.Add(await FirewallAsync(paths));
        var dialog = Dialog(root, "服务器诊断", body, "检查与修复配置");
        dialog.SecondaryButtonText = "启动参数";
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary) await ServerConfigurationDialog.ShowAsync(root, manager);
        if (result == ContentDialogResult.Secondary) await LaunchOptionsAsync(root, server);
    }

    private static string Disk(string name, string folder)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(folder)!);
            return $"{name} · {drive.Name} · {drive.AvailableFreeSpace / 1073741824d:N1} GB";
        }
        catch (Exception) { return $"{name} · 无法读取磁盘信息"; }
    }

    internal static async Task LaunchOptionsAsync(XamlRoot root, string server)
    {
        var paths = new ServerPaths(server);
        var body = Body();
        var original = SteamServerOptions.ReadText(paths);
        string[] args;
        try { args = SteamServerOptions.Parse(original ?? ""); }
        catch (InvalidOperationException)
        {
            args = [];
            body.Children.Add(Line("原启动参数无效。保存将替换整个参数文件，关闭可保留原文件。"));
        }
        body.Children.Add(Line("下次通过管理器启动时生效。留空使用游戏默认值，修改游戏端口后请核对防火墙和端口转发。"));
        var fields = new Dictionary<string, TextBox>();
        var flags = new Dictionary<string, CheckBox>();
        void Field(string key, string label, string hint)
        {
            var value = args.FirstOrDefault(a => a.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase));
            var box = new TextBox { Header = label, PlaceholderText = hint, Text = value?.Split('=')[1] ?? "" };
            fields.Add(key, box);
            body.Children.Add(box);
        }
        void Flag(string key, string label)
        {
            var box = new CheckBox { Content = label, IsChecked = args.Contains(key, StringComparer.OrdinalIgnoreCase) };
            flags.Add(key, box);
            body.Children.Add(box);
        }
        Field("-port", "本地游戏端口（UDP）", "8211");
        Field("-publicport", "对外公布端口", "映射后的端口");
        Field("-publicip", "对外公布 IP", "自动检测");
        Flag("-publiclobby", "在社区服务器列表中公开");
        Flag("-useperfthreads", "启用性能线程");
        Flag("-NoAsyncLoadingThread", "禁用异步加载线程");
        Flag("-UseMultithreadForDS", "启用专用服务器多线程");
        var preview = Line("", selectable: true);
        body.Children.Add(preview);
        var reset = Button("恢复默认参数");
        body.Children.Add(reset);
        var dialog = Dialog(root, "启动参数", body, "保存");
        string text = "";
        void Refresh()
        {
            var tokens = new List<string>();
            foreach (var (key, box) in fields)
            {
                var value = box.Text.Trim();
                if (value.Length == 0) continue;
                var token = key + "=" + value;
                try
                {
                    if (SteamServerOptions.Parse(token).Length != 1) throw new InvalidOperationException();
                }
                catch (InvalidOperationException)
                {
                    preview.Text = $"{box.Header}请填写{(key == "-publicip" ? "有效 IP 地址" : "1 到 65535 之间的整数")}。";
                    dialog.IsPrimaryButtonEnabled = false;
                    return;
                }
                tokens.Add(token);
            }
            tokens.AddRange(flags.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key));
            text = string.Join(' ', tokens);
            preview.Text = tokens.Count == 0 ? "使用默认启动方式" : text;
            dialog.IsPrimaryButtonEnabled = true;
        }
        foreach (var box in fields.Values) box.TextChanged += (_, _) => Refresh();
        foreach (var box in flags.Values)
        {
            box.Checked += (_, _) => Refresh();
            box.Unchecked += (_, _) => Refresh();
        }
        reset.Click += (_, _) =>
        {
            foreach (var box in fields.Values) box.Text = "";
            foreach (var box in flags.Values) box.IsChecked = false;
        };
        Refresh();
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await SteamServerOptions.SaveEditAsync(paths, original, text);
    }

    internal static async Task BackupSpaceAsync(XamlRoot root, BackupService service)
    {
        while (true)
        {
            var items = await service.StorageAsync();
            var body = Body();
            var total = await service.StorageBytesAsync();
            body.Children.Add(Card($"管理器备份目录 · {total / 1048576d:N1} MB", service.BackupRoot));
            body.Children.Add(Line($"已登记世界备份（含游戏自动备份） · {items.Count} 份 · 共 {items.Sum(x => x.Entry.SizeMb):N1} MB"));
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
                open.Content = Selected() is null ? "打开管理器备份目录" : "打开所选目录";
                open.IsEnabled = Selected() != null || Directory.Exists(service.BackupRoot);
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
                    var folder = Selected()?.Entry.Path ?? service.BackupRoot;
                    if (Directory.Exists(folder))
                        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose();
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
