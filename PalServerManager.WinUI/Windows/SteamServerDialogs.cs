using System.Diagnostics;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace HaoHaoTianTian.PalHR.Windows;

internal static class SteamServerDialogs
{
    internal static async Task<string?> InstallAsync(Window owner, XamlRoot xaml, AppPaths app,
        ServerRegistryService registry, RegisteredServer? source, bool registered, RegisteredServer? recover = null)
    {
        var provider = new SteamCmdProvider();
        var body = Body();
        var cmd = AddFolder(owner, body, "SteamCMD 工具目录", "Valve 下载工具；与服务器文件分开。",
            recover is null ? Path.Combine(app.InstallRoot, "Tools", "SteamCMD") :
                provider.GetSteamCmdRoot(recover.ServerRoot) ?? "");
        var target = AddFolder(owner, body, "PalServer 安装目录", "使用 Steam 库之外的空目录；可选择其他磁盘。",
            recover?.ServerRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "PalServers", "Palworld"));
        if (recover is not null)
        {
            cmd.IsEnabled = target.IsEnabled = false;
            body.Children.Add(DataLocationDialog.Line("重试上一次未完成的下载。不重新登记服务器，不启动服务器。"));
        }
        if (source is not null)
        {
            body.Children.Add(Card("迁移来源", source.ServerRoot +
                "\n复制并核对完整 Pal\\Saved，包括世界、内置备份和配置。保留旧副本；请先保存停服，之后不要同时启动两份。Steam 启动选项或 Saved 之外手装的模组需单独核对。"));
        }

        var progress = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        var result = new InfoBar { IsClosable = false, IsOpen = false };
        body.Children.Add(progress);
        var cancel = Button("取消当前操作");
        cancel.Visibility = Visibility.Collapsed;
        body.Children.Add(cancel);
        body.Children.Add(result);
        var hints = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        body.Children.Add(hints);
        var title = recover is not null ? "恢复未完成的更新" : source is not null ? "从 Steam 迁移 PalServer" : "安装 PalServer";
        var dialog = Dialog(xaml, title, body,
            recover is not null ? "重试下载" : source is not null ? "安装并迁移" : "开始安装");
        string? installedRoot = null;
        var busy = false;
        CancellationTokenSource? active = null;
        cancel.Click += (_, _) => { cancel.IsEnabled = false; active?.Cancel(); };
        dialog.Closing += (_, args) => { if (busy) args.Cancel = true; };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            args.Cancel = true;
            using var operation = new CancellationTokenSource();
            active = operation;
            busy = true;
            dialog.IsPrimaryButtonEnabled = false;
            progress.Visibility = cancel.Visibility = Visibility.Visible;
            cancel.IsEnabled = true;
            result.IsOpen = true;
            result.Severity = InfoBarSeverity.Informational;
            var toolsPath = cmd.Text.Trim();
            var serverPath = target.Text.Trim();
            cmd.IsEnabled = target.IsEnabled = false;
            try
            {
                toolsPath = ExplicitRoot(toolsPath);
                serverPath = ExplicitRoot(serverPath);
                ValidateDestination(toolsPath, serverPath, app, source);
                var destination = new ServerPaths(serverPath);
                if (recover is null && Directory.Exists(destination.SavedRoot) &&
                    Directory.EnumerateFileSystemEntries(destination.SavedRoot).Any())
                    throw new InvalidOperationException("目标已包含实际存档或配置，未运行 SteamCMD。请选择空目录；若已复制并确认是同一世界，请使用「重新定位」。");
                var document = await registry.LoadAsync(operation.Token);
                if (document.Servers.Any(item => item.Id != recover?.Id && Overlaps(item.ServerRoot, serverPath)))
                    throw new InvalidOperationException("所选安装位置和已有服务器重叠。请选择另一个独立目录。");
                if (source is not null)
                {
                    var oldContext = PalContext.ForRegisteredServer(app, source);
                    new ServerProcessService(oldContext, new LoggingService(oldContext)).RequireStopped();
                    if (registered && (await new ServerStateService(app, new SafeFileService()).AssessAsync(source, operation.Token)).Kind != ServerStateKind.Ready)
                        throw new InvalidOperationException("原有服务的登记状态不完整。请先处理服务器设置，再迁移。");
                }
                // Allow reusing the exact newly installed destination after a recoverable migration interruption.
                // The copy service independently refuses to overwrite nonempty Saved.
                result.Message = "正在准备 SteamCMD，并下载或验证 PalServer。首次下载可能需要几分钟。";
                var installation = await provider.InstallOrUpdatePalServerAsync(toolsPath, serverPath, operation.Token);
                if (source is not null)
                {
                    result.Message = "正在复制并校验游戏存档和配置。请勿重新开启旧服务器。";
                    var migration = new SteamSavedMigrationService(app);
                    if (registered) await migration.MigrateRegisteredAsync(registry, source, serverPath, operation.Token);
                    else await migration.CopySavedAsync(source, serverPath, operation.Token);
                }
                if (source is null && recover is null)
                    await PrepareInitialConfigAsync(serverPath);
                installedRoot = serverPath;
                result.Severity = InfoBarSeverity.Success;
                result.Title = recover is not null ? "下载已完成" : source is not null ? "存档和配置已迁移" : "服务器已安装";
                result.Message = $"Build {installation.BuildId} · 没有启动服务器。";
                dialog.CloseButtonText = "完成";
                if (source is null && recover is null)
                {
                    hints.Children.Add(DataLocationDialog.Line("新服务器：在该目录运行 PalServer.exe 一次，等它生成首个存档，停止它，再回到设置点「重新检查」。"));
                    var folder = Button("打开安装目录");
                    folder.Click += (_, _) => OpenFolder(serverPath, result);
                    hints.Children.Add(folder);
                }
                if (source is not null)
                    hints.Children.Add(Card("新路径的防火墙规则", FirewallGuide(serverPath)));
                hints.Visibility = Visibility.Visible;
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                result.Severity = InfoBarSeverity.Warning;
                result.Title = "操作已取消";
                result.Message = "原服务器和存档未删除。如果下载未完成，可以在相同目录重试。";
            }
            catch (Exception ex)
            {
                result.Severity = InfoBarSeverity.Error;
                result.Title = "操作未完成";
                result.Message = ex.Message;
            }
            finally
            {
                busy = false;
                active = null;
                progress.Visibility = cancel.Visibility = Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = installedRoot is null;
                cmd.IsEnabled = target.IsEnabled = installedRoot is null && recover is null;
                deferral.Complete();
            }
        };
        await dialog.ShowAsync();
        return installedRoot;
    }

    internal static async Task UpdateAsync(XamlRoot xaml, string serverRoot, ServerManagerService manager, Action refreshNotice)
    {
        var provider = new SteamCmdProvider();
        var cmd = provider.GetSteamCmdRoot(serverRoot);
        if (cmd is null)
        {
            await new ContentDialog { XamlRoot = xaml, Title = "通过 Steam 客户端更新",
                Content = DataLocationDialog.Line("这个目录不由管理器的 SteamCMD 更新。可在「服务器设置」接入，或保存停服后迁移到独立目录。"),
                CloseButtonText = "关闭" }.ShowAsync();
            return;
        }

        var body = Body();
        body.Children.Add(Card("当前安装目录", serverRoot));
        var version = Card("Steam 公开版本", "点击检查更新可查看当前安装与 Steam 公开版的 Build ID。");
        body.Children.Add(version);
        var versionText = (TextBlock)((StackPanel)version.Child).Children[1];
        var check = Button("检查更新");
        body.Children.Add(check);
        var progress = new ProgressBar { IsIndeterminate = true, Visibility = Visibility.Collapsed };
        var feedback = new InfoBar { IsClosable = false };
        body.Children.Add(progress);
        var cancel = Button("取消当前操作");
        cancel.Visibility = Visibility.Collapsed;
        body.Children.Add(cancel);
        body.Children.Add(feedback);
        body.Children.Add(DataLocationDialog.Line("更新会保存并正常停服，验证当前世界的保护快照后更新游戏文件。完成后保持关服，需你手动启动。"));
        body.Children.Add(new Expander
        {
            Header = "迁移之后连不上？",
            Content = DataLocationDialog.Line(FirewallGuide(serverRoot), selectable: true),
            HorizontalAlignment = HorizontalAlignment.Stretch
        });
        var dialog = Dialog(xaml, "服务器更新", body, "确认更新");
        var busy = false;
        string? available = null;
        bool complete = false;
        CancellationTokenSource? active = null;
        cancel.Click += (_, _) => { cancel.IsEnabled = false; active?.Cancel(); };
        void SetBusy(bool value)
        {
            busy = value;
            check.IsEnabled = !value && !complete;
            dialog.IsPrimaryButtonEnabled = !value && !complete;
            progress.Visibility = cancel.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            cancel.IsEnabled = value;
        }
        void Present(string title, string message, InfoBarSeverity severity)
        {
            feedback.IsOpen = true; feedback.Title = title; feedback.Message = message; feedback.Severity = severity;
        }
        dialog.Closing += (_, args) => { if (busy) args.Cancel = true; };

        async Task ReadVersionAsync()
        {
            if (busy || complete) return;
            if (SteamCmdProvider.IsUpdatePending(serverRoot))
            {
                versionText.Text = "上一次更新未完成。先重试修复游戏文件，再启动服务器。";
                dialog.PrimaryButtonText = "重试更新";
                available = null;
                return;
            }
            using var operation = new CancellationTokenSource();
            active = operation;
            SetBusy(true);
            try
            {
                var info = await provider.CheckForUpdateAsync(cmd, serverRoot, operation.Token);
                available = info.UpdateAvailable == true ? info.AvailableBuildId : null;
                versionText.Text = $"已装 {info.InstalledBuildId} · Steam {info.AvailableBuildId ?? "未知"}";
                if (info.UpdateAvailable == true)
                    Present("有新版本", "确认后才会停服、下载和更新。", InfoBarSeverity.Warning);
                else if (info.UpdateAvailable == false)
                    Present("已是当前版本", "无需更新。", InfoBarSeverity.Success);
                else
                    Present("无法确定是否有更新", "可以稍后再查，或主动让 SteamCMD 尝试更新。", InfoBarSeverity.Informational);
                SetBusy(false);
                dialog.IsPrimaryButtonEnabled = info.UpdateAvailable != false;
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                SetBusy(false);
                Present("已取消检查", "没有修改服务器。", InfoBarSeverity.Informational);
            }
            catch (Exception ex)
            {
                available = null;
                SetBusy(false);
                Present("无法读取版本", ex.Message, InfoBarSeverity.Warning);
            }
            finally { active = null; }
        }
        body.Loaded += async (_, _) => await ReadVersionAsync();
        check.Click += async (_, _) => await ReadVersionAsync();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            args.Cancel = true;
            using var operation = new CancellationTokenSource();
            active = operation;
            SetBusy(true);
            Present("正在更新", "正在处理停服、保护快照及 SteamCMD 更新。请等待完成。", InfoBarSeverity.Informational);
            try
            {
                var installation = await manager.UpdateSteamServerAsync(cmd, available, operation.Token);
                complete = true;
                versionText.Text = $"已确认本地 Build {installation.BuildId}";
                Present("更新完成", "服务器仍处于关闭状态。准备好后从管理器启动。", InfoBarSeverity.Success);
                dialog.CloseButtonText = "完成";
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                Present("已取消更新", "管理器没有自动开服。若下载已开始，完成重试前不能启动。", InfoBarSeverity.Warning);
            }
            catch (Exception ex)
            {
                Present("更新未完成", ex.Message + " 管理器没有自动启动服务器。", InfoBarSeverity.Error);
            }
            finally { active = null; SetBusy(false); deferral.Complete(); }
        };
        await dialog.ShowAsync();
        refreshNotice();
    }

    internal static string FirewallGuide(string serverRoot)
    {
        var paths = new ServerPaths(serverRoot);
        var game = File.Exists(paths.ShippingCmdExe) ? paths.ShippingCmdExe : paths.ShippingExe;
        return $"启动路径变了。如果朋友连不上，在 Windows 搜索「高级安全 Windows Defender 防火墙」→ 入站规则。检查原 PalServer 规则的程序路径；针对新目录的 PalServer.exe 或实际监听的游戏进程添加规则。\n\n{game}\n\n沿用原规则的网络配置文件和来源范围，只允许实际游戏 UDP 端口（默认 8211，自定义则用原端口）。不要开放 REST 或 RCON。不自动修改防火墙。";
    }

    private static async Task PrepareInitialConfigAsync(string serverRoot)
    {
        var paths = new ServerPaths(serverRoot);
        if (!File.Exists(paths.SettingsPath) && File.Exists(paths.DefaultWorldSettingsPath))
            await new SafeFileService().WriteBytesAsync(paths.SettingsPath,
                await File.ReadAllBytesAsync(paths.DefaultWorldSettingsPath), createOnly: true);
    }

    private static void ValidateDestination(string cmd, string target, AppPaths app, RegisteredServer? source)
    {
        if (Overlaps(cmd, target) || Overlaps(cmd, app.LocalStateRoot) ||
            Overlaps(target, app.InstallRoot) || Overlaps(target, app.LocalStateRoot) ||
            (source is not null && (Overlaps(source.ServerRoot, target) || Overlaps(source.ServerRoot, cmd))))
            throw new InvalidOperationException("SteamCMD、服务器、原服务器与管理器数据不能重叠。");
        if (SteamDesktopProvenance.IsSteamLibraryInstall(cmd) || SteamDesktopProvenance.IsSteamLibraryInstall(target))
            throw new InvalidOperationException("请使用 Steam 游戏库以外的目录。");
    }

    private static string ExplicitRoot(string value)
    {
        if (!Path.IsPathFullyQualified(value)) throw new InvalidOperationException("请输入完整路径，例如 D:\\PalServers\\Palworld。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    }

    private static bool Overlaps(string a, string b)
    {
        var left = ExplicitRoot(a);
        var right = ExplicitRoot(b);
        static string Boundary(string path) => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        return left.Equals(right, StringComparison.OrdinalIgnoreCase) ||
            left.StartsWith(Boundary(right), StringComparison.OrdinalIgnoreCase) ||
            right.StartsWith(Boundary(left), StringComparison.OrdinalIgnoreCase);
    }

    private static TextBox AddFolder(Window owner, StackPanel body, string label, string explanation, string value)
    {
        var field = new StackPanel { Spacing = 5 };
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var box = new TextBox { Text = value, PlaceholderText = "D:\\PalServers\\..." };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, label);
        var browse = Button("浏览…");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(browse, $"浏览{label}");
        browse.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null) box.Text = folder.Path;
            }
            catch (Exception) { box.PlaceholderText = "无法打开浏览器，请直接输入路径"; }
        };
        box.IsEnabledChanged += (_, _) => browse.IsEnabled = box.IsEnabled;
        Grid.SetColumn(browse, 1);
        row.Children.Add(box);
        row.Children.Add(browse);
        field.Children.Add(new TextBlock { Text = label, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        field.Children.Add(row);
        field.Children.Add(DataLocationDialog.Line(explanation));
        body.Children.Add(field);
        return box;
    }

    private static void OpenFolder(string root, InfoBar result)
    {
        try { Process.Start(new ProcessStartInfo(root) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { result.Message = $"无法打开目录。可手动前往：{root}\n{ex.Message}"; }
    }
    private static ContentDialog Dialog(XamlRoot xaml, string title, StackPanel body, string action) => new()
    {
        XamlRoot = xaml, Title = title, PrimaryButtonText = action, CloseButtonText = "关闭",
        DefaultButton = ContentDialogButton.Close, Content = new ScrollViewer
        {
            Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = Math.Max(150, xaml.Size.Height - 132)
        }
    };
    private static StackPanel Body() => new() { Spacing = 12, MaxWidth = 520 };
    private static Button Button(string title) => new()
        { Content = title, Style = (Style)Application.Current.Resources["CompactPalButtonStyle"] };
    private static Border Card(string title, string text)
    {
        var panel = new StackPanel { Spacing = 5 };
        panel.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(DataLocationDialog.Line(text, selectable: true));
        return new Border { Child = panel, Style = (Style)Application.Current.Resources["GroupedSurfaceStyle"], Padding = new Thickness(12) };
    }
}
