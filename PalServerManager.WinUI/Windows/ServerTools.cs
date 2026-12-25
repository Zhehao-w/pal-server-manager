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
                    (provider.ToolReady(server, cmd)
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
        if (result == ContentDialogResult.Secondary) await LaunchOptionsAsync(root, manager, server);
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

    internal static async Task LaunchOptionsAsync(XamlRoot root, ServerManagerService manager, string server)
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
        var section = body;
        StackPanel Group(string name, bool expanded)
        {
            var panel = Body();
            body.Children.Add(new Expander { Header = name, Content = panel, IsExpanded = expanded,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
            return panel;
        }
        string Saved(string key) => args.FirstOrDefault(a => a.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))?.Split('=')[1] ?? "";
        void Field(string key, string label, string hint)
        {
            var box = new TextBox { Header = label, PlaceholderText = hint, Text = Saved(key) };
            fields.Add(key, box);
            section.Children.Add(box);
        }
        void Flag(string key, string label)
        {
            var box = new CheckBox { Content = label, IsChecked = args.Contains(key, StringComparer.OrdinalIgnoreCase) };
            flags.Add(key, box);
            section.Children.Add(box);
        }
        Field("-port", "本地游戏端口（UDP）", "8211");
        Field("-players", "最大玩家数（1–128，覆盖世界设置）", "使用世界设置");
        Flag("-publiclobby", "在社区服务器列表中公开");
        var network = Body();
        section = network;
        body.Children.Add(network);
        Field("-publicip", "公网 IP", "自动检测");
        Field("-publicport", "公网端口", "自动检测");
        section.Children.Add(Line("仅用于社区列表公布，不改变本地监听端口。关闭公开后保留上次保存的公网参数。"));
        section = Group("高级性能设置", args.Any(a => a.Contains("thread", StringComparison.OrdinalIgnoreCase)));
        section.Children.Add(Line("游戏 1.0 及以后建议优先使用默认线程设置。指定工作线程数需要下列三项同时开启。"));
        Flag("-useperfthreads", "启用性能线程");
        Flag("-NoAsyncLoadingThread", "禁用异步加载线程");
        Flag("-UseMultithreadForDS", "启用专用服务器多线程");
        Field("-NumberOfWorkerThreadsServer", "工作线程数", "游戏默认");
        section = Group("日志与 API", args.Any(a => a.StartsWith("-log", StringComparison.OrdinalIgnoreCase) || a.EndsWith("-api", StringComparison.OrdinalIgnoreCase)));
        var format = new ComboBox { Header = "日志格式", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var label in new[] { "游戏默认", "Text", "Json" }) format.Items.Add(label);
        format.SelectedIndex = args.FirstOrDefault(a => a.StartsWith("-logformat=", StringComparison.OrdinalIgnoreCase))?.ToLowerInvariant()
            switch { "-logformat=text" => 1, "-logformat=json" => 2, _ => 0 };
        section.Children.Add(format);
        Flag("-enable-gamedata-api", "启用游戏数据 API（默认关闭）");
        body.Children.Add(Line("原命令  PalServer.exe " + string.Join(' ', args), selectable: true));
        var preview = Line("", selectable: true);
        body.Children.Add(preview);
        var reset = Button("恢复默认参数");
        body.Children.Add(reset);
        var dialog = Dialog(root, "启动参数", body, "保存");
        string text = "";
        void Refresh()
        {
            network.Visibility = flags["-publiclobby"].IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            var tokens = new List<string>();
            dialog.IsPrimaryButtonEnabled = false;
            foreach (var (key, box) in fields)
            {
                var value = network.Visibility == Visibility.Collapsed && key is ("-publicip" or "-publicport")
                    ? Saved(key) : box.Text.Trim();
                if (value.Length == 0) continue;
                if (value.Any(char.IsWhiteSpace)) { preview.Text = $"{box.Header}不能包含空格。"; return; }
                tokens.Add(key + "=" + value);
            }
            tokens.AddRange(flags.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key));
            if (format.SelectedIndex > 0) tokens.Add("-logformat=" + format.SelectedItem);
            text = string.Join(' ', tokens);
            try { SteamServerOptions.Parse(text); }
            catch (InvalidOperationException error) { preview.Text = error.Message; return; }
            preview.Text = "下次启动  PalServer.exe " + text + (text.Length == 0 && original?.Length > 0 ? "\n保存后将移除原有全部参数。" : "");
            dialog.IsPrimaryButtonEnabled = true;
        }
        format.SelectionChanged += (_, _) => Refresh();
        foreach (var box in fields.Values) box.TextChanged += (_, _) => Refresh();
        foreach (var box in flags.Values)
        {
            box.Checked += (_, _) => Refresh();
            box.Unchecked += (_, _) => Refresh();
        }
        reset.Click += (_, _) =>
        {
            args = [];
            format.SelectedIndex = 0;
            foreach (var box in fields.Values) box.Text = "";
            foreach (var box in flags.Values) box.IsChecked = false;
            Refresh();
        };
        Refresh();
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await manager.RunExclusiveAsync("保存启动参数", _ => SteamServerOptions.SaveEditAsync(paths, original, text));
    }
}
