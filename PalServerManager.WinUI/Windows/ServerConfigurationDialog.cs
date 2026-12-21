using System.Diagnostics;
using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HaoHaoTianTian.PalHR.Windows;

internal static class ServerConfigurationDialog
{
    internal static async Task ShowAsync(XamlRoot root, ServerConfigurationCheck check)
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 550 };
        panel.Children.Add(Line(check.Passed
            ? $"本地启动与 REST 配置检查通过（端口 {check.RestPort}）。"
            : "本地配置存在以下问题："));
        foreach (var issue in check.Issues) panel.Children.Add(Line("• " + issue));
        panel.Children.Add(Line(check.ConnectionStatus));
        panel.Children.Add(Line(check.SettingsPath, small: true));
        panel.Children.Add(Line(
            "修改时请先正常关服，保留现有 INI 副本，再在 OptionSettings=(...) 内编辑 RESTAPIEnabled=True、RESTAPIPort=8212（或你正在用的其他端口）和 AdminPassword。保存后重新检查，再启动 PalServer。" +
            "管理器只连接本机 127.0.0.1，无需向公网开放 REST 端口。", small: true));

        var location = Path.GetDirectoryName(check.SettingsPath);
        var feedback = Line("", small: true);
        if (File.Exists(check.SettingsPath) || Directory.Exists(location))
        {
            var fileExists = File.Exists(check.SettingsPath);
            var open = new Button { Content = fileExists ? "用记事本打开配置" : "打开配置文件夹", HorizontalAlignment = HorizontalAlignment.Left };
            open.Click += (_, _) =>
            {
                try
                {
                    var start = new ProcessStartInfo(fileExists ? "notepad.exe" : "explorer.exe") { UseShellExecute = false };
                    start.ArgumentList.Add(fileExists ? check.SettingsPath : location!);
                    Process.Start(start)?.Dispose();
                }
                catch { feedback.Text = "无法打开，请复制上方路径手动处理。"; }
            };
            panel.Children.Add(open);
            panel.Children.Add(feedback);
        }
        var dialog = new ContentDialog { XamlRoot = root, Title = "检查启动配置",
            Content = new ScrollViewer { MaxHeight = 450, Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Close };
        await dialog.ShowAsync();
    }

    private static TextBlock Line(string text, bool small = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = small ? 12 : 14
    };
}
