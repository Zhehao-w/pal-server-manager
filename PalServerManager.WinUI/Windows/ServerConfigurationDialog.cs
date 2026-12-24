using System.Diagnostics;
using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HaoHaoTianTian.PalHR.Windows;

internal static class ServerConfigurationDialog
{
    internal static Task ShowAsync(XamlRoot root, ServerManagerService manager, Action? update = null) =>
        ShowAsync(root, () => manager.CheckStartupConfigurationAsync(),
            (check, port, password) => manager.RepairConfigurationAsync(check, port, password),
            () => SteamServerDialogs.LaunchOptionsAsync(root, manager, manager.ServerRoot), update);

    internal static async Task ShowAsync(XamlRoot root, Func<Task<ServerConfigurationCheck>> inspect,
        Func<ServerConfigurationCheck, int, string, Task>? repair = null, Func<Task>? options = null, Action? update = null)
    {
        var message = "";
        while (true)
        {
            var check = await inspect();
            var dialog = CreateReport(root, check, message, repair is not null);
            var editOptions = check.InvalidArguments && options != null;
            var resume = !editOptions && check.UpdatePending && update != null;
            if (editOptions || resume)
            {
                dialog.SecondaryButtonText = editOptions ? "修改启动参数" : "修复更新";
                if (check.Issues.Count == 1) dialog.PrimaryButtonText = "";
            }
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Secondary)
            {
                if (editOptions) await options!();
                if (resume) { update!(); return; }
                message = "";
                continue;
            }
            if (result == ContentDialogResult.None) return;
            message = "";
            if (result != ContentDialogResult.Primary || repair is null) continue;
            var input = await EditAsync(root, check);
            if (input is null) continue;
            try
            {
                await repair(check, input.Value.Port, input.Value.Password);
                message = "配置已保存并重新检查，下次启动生效。";
            }
            catch
            {
                message = "未能保存。请确认服务器已停止、配置未被其他程序修改且有写入权限。";
            }
        }
    }

    internal static async Task<(int Port, string Password)?> EditAsync(XamlRoot root, ServerConfigurationCheck check, bool initialize = false)
    {
        var port = new TextBox { Header = "REST 端口", Text = (check.RestPort ?? 8212).ToString() };
        var password = new PasswordBox { Header = "管理员密码", PasswordRevealMode = PasswordRevealMode.Hidden,
            PlaceholderText = check.HasPassword ? "留空保留现有密码" : "请输入新密码" };
        var error = Line("");
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Line("将启用 REST 并直接保存到 PalWorldSettings.ini，不生成备份。请勿将 REST 端口开放到公网。"));
        panel.Children.Add(port);
        panel.Children.Add(password);
        panel.Children.Add(error);
        var dialog = new ContentDialog { XamlRoot = root, Title = initialize ? "首次启动并保存世界" : "快速修复启动配置", Content = panel,
            PrimaryButtonText = initialize ? "保存配置并初始化" : "保存并复查", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        var number = 0;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (!int.TryParse(port.Text, out number) || number is < 1 or > 65535)
                error.Text = "端口应为 1 到 65535 之间的整数。";
            else if ((!check.HasPassword || password.Password.Length > 0) && string.IsNullOrWhiteSpace(password.Password)
                     || password.Password.Any(char.IsControl))
                error.Text = "请输入有效的管理员密码。";
            else return;
            args.Cancel = true;
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? (number, password.Password) : null;
    }

    private static ContentDialog CreateReport(XamlRoot root, ServerConfigurationCheck check, string message, bool editable)
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 550 };
        if (message.Length > 0) panel.Children.Add(Line(message));
        if (check.Issues.Count == 0) panel.Children.Add(Line($"本地 REST 端口  {check.RestPort}"));
        foreach (var issue in check.Issues) panel.Children.Add(Line("• " + issue));
        panel.Children.Add(Line(check.ConnectionStatus));
        panel.Children.Add(Line(check.SettingsPath, small: true));
        if (!editable || !check.CanRepair)
            panel.Children.Add(Line("请正常关服后再修改配置。已接入的服务器可在选档页或主窗口修复。", small: true));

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
        return new ContentDialog { XamlRoot = root, Title = check.Passed ? "配置检查通过" : "启动配置需要处理",
            PrimaryButtonText = editable && check.CanRepair ? (check.Passed ? "修改 REST" : "快速修复 REST") : "",
            SecondaryButtonText = "重新检查",
            Content = new ScrollViewer { MaxHeight = Math.Clamp(root.Size.Height - 180, 120, 450), Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Close };
    }

    private static TextBlock Line(string text, bool small = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = small ? 12 : 14
    };
}
