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
    private static async Task<bool> RunAsync(XamlRoot root, string title, Func<IProgress<string>, CancellationToken, Task> action,
        string failureHint = "")
    {
        using var cancel = new CancellationTokenSource();
        var status = DataLocationDialog.Line("正在准备…");
        var panel = Body();
        panel.Children.Add(status);
        panel.Children.Add(new ProgressBar { IsIndeterminate = true });
        var dialog = new ContentDialog { XamlRoot = root, Title = title, Content = panel, CloseButtonText = "取消操作" };
        var busy = true;
        dialog.Closing += (_, args) =>
        {
            if (!busy) return;
            args.Cancel = true;
            cancel.Cancel();
            status.Text = "正在取消，请稍候…";
        };
        var shown = dialog.ShowAsync();
        string error;
        try
        {
            await action(new Progress<string>(message => status.Text = message), cancel.Token);
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { error = "已取消操作。"; }
        catch (Exception ex) { error = ex.Message; }
        finally { busy = false; dialog.Hide(); await shown; }
        await new ContentDialog { XamlRoot = root, Title = "操作未完成",
            Content = DataLocationDialog.Line(error + failureHint, selectable: true), CloseButtonText = "返回" }.ShowAsync();
        return false;
    }

    internal static async Task<string?> InstallAsync(Window owner, XamlRoot xaml, AppPaths app,
        ServerRegistryService registry, RegisteredServer? source, bool registered, RegisteredServer? recover = null)
    {
        var provider = new SteamCmdProvider();
        var body = Body();
        var cmd = AddFolder(owner, body, "SteamCMD 工具目录", "空目录将下载官方工具。继续即确认使用此位置的 Valve SteamCMD。",
            recover is null ? Path.Combine(app.InstallRoot, "Tools", "SteamCMD") : provider.GetSteamCmdRoot(recover.ServerRoot) ?? "");
        var target = AddFolder(owner, body, "PalServer 安装目录", "请选择 Steam 游戏库之外的独立空目录。",
            recover?.ServerRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "PalServers", "Palworld"));
        if (recover is not null) cmd.IsEnabled = target.IsEnabled = false;
        TextBox? options = null;
        if (source is not null)
        {
            var binaries = Path.GetDirectoryName(new ServerPaths(source.ServerRoot).ShippingExe)!;
            var mods = Directory.Exists(Path.Combine(binaries, "Mods")) || Directory.Exists(Path.Combine(binaries, "ue4ss")) ||
                Directory.Exists(Path.Combine(source.ServerRoot, "Pal", "Content", "Paks", "~mods")) ||
                File.Exists(Path.Combine(binaries, "dwmapi.dll"));
            body.Children.Add(Card("迁移前检查", source.ServerRoot +
                "\n• 请先保存并停服。完整复制并验证 Pal\\Saved，包括存档、配置和内置备份。旧副本保留。\n• " +
                (mods ? "检测到可能的外部模组，请核对兼容性。" : "请核对外部模组。") + "Saved 之外的文件不会复制。"));
            options = new TextBox { Header = "原 Steam 启动参数（可选，手动填写）", PlaceholderText = "-port=8211 -publiclobby" };
            body.Children.Add(options);
            body.Children.Add(DataLocationDialog.Line("支持 -port、-publicport、-publicip、-publiclobby 和常用多线程参数。留空使用默认启动方式。"));
        }
        var hint = DataLocationDialog.Line("");
        body.Children.Add(hint);
        var dialog = Dialog(xaml, recover is not null ? "恢复未完成的更新" : source is null ? "安装新服务器" : "迁移到 SteamCMD",
            body, recover is not null ? "重试下载" : source is null ? "确认安装" : "安装并迁移");
        void Check()
        {
            try
            {
                var tools = ExplicitRoot(cmd.Text.Trim());
                var game = ExplicitRoot(target.Text.Trim());
                ValidateDestination(tools, game, app, source);
                SteamServerOptions.Parse(options?.Text ?? "");
                var disk = new DriveInfo(Path.GetPathRoot(game)!);
                var existing = File.Exists(Path.Combine(tools, "steamcmd.exe"));
                hint.Text = $"{(existing ? "已找到 SteamCMD" : "将下载 SteamCMD")}   ·   {disk.Name} 可用 {disk.AvailableFreeSpace / 1073741824d:F1} GB";
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (Exception ex) { hint.Text = ex.Message; dialog.IsPrimaryButtonEnabled = false; }
        }
        cmd.TextChanged += (_, _) => Check();
        target.TextChanged += (_, _) => Check();
        if (options is not null) options.TextChanged += (_, _) => Check();
        Check();
        while (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var tools = ExplicitRoot(cmd.Text.Trim());
            var game = ExplicitRoot(target.Text.Trim());
            var paths = new ServerPaths(game);
            var args = options?.Text ?? "";
            SteamCmdInstallation? installed = null;
            var ok = await RunAsync(xaml, "正在准备服务器", async (progress, ct) =>
            {
                ValidateDestination(tools, game, app, source);
                if (recover is null && Directory.Exists(paths.SavedRoot) && Directory.EnumerateFileSystemEntries(paths.SavedRoot).Any())
                    throw new InvalidOperationException("目标已有存档或配置，不会覆盖。若已完成复制，请使用「重新定位」。");
                var document = await registry.LoadAsync(ct);
                if (document.Servers.Any(item => Overlaps(item.ServerRoot, tools) ||
                        item.Id != recover?.Id && Overlaps(item.ServerRoot, game)))
                    throw new InvalidOperationException("工具或安装目录与已有服务器重叠。");
                if (source is not null)
                {
                    var context = PalContext.ForRegisteredServer(app, source);
                    new ServerProcessService(context, new LoggingService(context)).RequireStopped();
                    var state = new ServerStateService(app, new SafeFileService());
                    if (registered && (await state.AssessAsync(source, ct)).Kind != ServerStateKind.Ready)
                        throw new InvalidOperationException("请先完成原服务器接入，再迁移。");
                    if (!registered && !(await state.CheckAttachAsync(source, ct)).CanAttach)
                        throw new InvalidOperationException("请先解决原服务器的接入问题，再迁移。");
                }
                if (recover is not null) await provider.RequireApprovedToolAsync(game, tools, ct);
                installed = await provider.InstallOrUpdatePalServerAsync(tools, game, ct, progress: progress);
                if (source is not null)
                {
                    progress.Report("正在复制并校验存档和配置，请保持旧服务器关闭…");
                    await SteamServerOptions.SaveAsync(paths, args, ct);
                    var migration = new SteamSavedMigrationService(app);
                    if (registered) await migration.MigrateRegisteredAsync(registry, source, game, ct);
                    else await migration.CopySavedAsync(source, game, ct);
                }
                else if (recover is null && !File.Exists(paths.SettingsPath) && File.Exists(paths.DefaultWorldSettingsPath))
                    await new SafeFileService().WriteBytesAsync(paths.SettingsPath,
                        await File.ReadAllBytesAsync(paths.DefaultWorldSettingsPath, ct), createOnly: true, cancellationToken: ct);
            }, "\n下载中断时可在相同目录重试。");
            if (!ok) continue;
            var finish = Body();
            finish.Children.Add(Card($"Build {installed!.BuildId} · 已停服", game));
            if (source is not null) finish.Children.Add(await FirewallAsync(paths));
            if (source is null && recover is null)
            {
                finish.Children.Add(DataLocationDialog.Line("初始化会设置本机 REST、启动服务器生成首个世界、保存并正常关服。也可以稍后自行运行 PalServer.exe。"));
                var open = Button("打开安装目录");
                open.Click += (_, _) => { try { Process.Start(new ProcessStartInfo(game) { UseShellExecute = true })?.Dispose(); }
                    catch { open.Content = "请复制上方路径手动打开"; } };
                finish.Children.Add(open);
            }
            var done = Dialog(xaml, source is not null ? "迁移完成" : "安装完成", finish,
                source is null && recover is null ? "初始化服务器" : "");
            done.CloseButtonText = "完成";
            if (await done.ShowAsync() == ContentDialogResult.Primary) await InitializeAsync(xaml, app, game);
            return game;
        }
        return null;
    }

    internal static async Task InitializeAsync(XamlRoot root, AppPaths app, string game)
    {
        var check = await ServerConfigurationService.InspectSetupAsync(new ServerPaths(game));
        if (!check.CanRepair) throw new InvalidOperationException("请先检查启动配置文件和服务器进程。");
        var input = await ServerConfigurationDialog.EditAsync(root, check, initialize: true);
        if (input is null) return;
        await RunAsync(root, "初始化服务器", (progress, ct) =>
            SteamWorldInitializer.InitializeAsync(app, game, check, input.Value.Port, input.Value.Password, progress, ct),
            "\n若 PalServer 仍在运行，请先正常保存停服，再重新检查。");
    }

    internal static async Task ManageToolAsync(Window owner, XamlRoot root, AppPaths app, ServerRegistryService registry, string? game)
    {
        var provider = new SteamCmdProvider();
        var body = Body();
        var initial = Path.Combine(app.InstallRoot, "Tools", "SteamCMD");
        if (game is not null)
        {
            body.Children.Add(Card("绑定服务器", game));
            try { initial = provider.GetSteamCmdRoot(game) ?? initial; }
            catch { body.Children.Add(DataLocationDialog.Line("原路径不可用，请重新选择。")); }
        }
        var field = AddFolder(owner, body, "SteamCMD 目录", "选择已有官方工具或空目录。确认后将验证 Valve 数字签名。", initial);
        var dialog = Dialog(root, "管理 SteamCMD", body, game is null ? "下载安装" : "确认并绑定");
        while (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var path = field.Text.Trim();
            if (await RunAsync(root, "正在验证 SteamCMD", async (_, ct) =>
            {
                var tools = ExplicitRoot(path);
                if (Overlaps(tools, app.LocalStateRoot) || (await registry.LoadAsync(ct)).Servers.Any(item => Overlaps(item.ServerRoot, tools)))
                    throw new InvalidOperationException("工具目录不能与服务器或管理数据重叠。");
                if (game is null) await provider.InstallSteamCmdAsync(tools, ct);
                else await provider.RebindAsync(game, tools, ct);
            })) return;
        }
    }

    internal static async Task<bool> UpdateAsync(XamlRoot root, string serverRoot, ServerManagerService manager, Action refreshNotice)
    {
        var provider = new SteamCmdProvider();
        if (SteamDesktopProvenance.IsSteamLibraryInstall(serverRoot) || !SteamCmdProvider.HasBinding(serverRoot))
        {
            if (await ManagerDialogs.ConfirmAsync(root, "进入服务器设置", "请通过 Steam 客户端更新，或停服后迁移到独立的 SteamCMD 目录。"))
                await DataLocationDialog.OpenSetupAsync(root);
            return false;
        }
        string? cmd;
        try { cmd = provider.GetSteamCmdRoot(serverRoot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            cmd = null;
        }
        if (cmd is null || !provider.IsApproved(serverRoot, cmd) || !File.Exists(Path.Combine(cmd, "steamcmd.exe")))
        {
            if (await ManagerDialogs.ConfirmAsync(root, "重新定位 SteamCMD", "当前工具不可用或尚未确认。请进入服务器设置，选择「重新定位 SteamCMD…」。"))
                await DataLocationDialog.OpenSetupAsync(root);
            return false;
        }
        var attempted = false;
        try
        {
            var paths = new ServerPaths(serverRoot);
            while (true)
            {
                var pending = SteamCmdProvider.IsUpdatePending(serverRoot);
                SteamCmdUpdateStatus? status = null;
                if (!pending && !await RunAsync(root, "检查服务器更新", async (progress, ct) =>
                {
                    progress.Report("正在查询 Steam 公开版本…");
                    status = await provider.CheckForUpdateAsync(cmd, serverRoot, ct);
                })) return false;
                var body = Body();
                body.Children.Add(Card("当前安装目录", serverRoot));
                body.Children.Add(Card(pending ? "上次更新未完成" : status?.UpdateAvailable switch
                {
                    true => "有可用更新", false => "已是最新版本", _ => "暂时无法确认版本"
                }, pending ? "请完成修复后再启动。" : $"当前 Build {status?.InstalledBuildId}   →   Steam {status?.AvailableBuildId ?? "未知"}"));
                if (status?.UpdateAvailable != false)
                    body.Children.Add(DataLocationDialog.Line("更新会保存并正常停服，验证保护快照后下载。完成后由你选择是否启动。"));
                body.Children.Add(new Expander { Header = "迁移后连不上？查看防火墙设置", Content = await FirewallAsync(paths),
                    HorizontalAlignment = HorizontalAlignment.Stretch });
                var dialog = Dialog(root, "服务器更新", body, pending ? "重试更新" : status?.UpdateAvailable == false ? "" : "确认更新");
                dialog.SecondaryButtonText = "重新检查";
                dialog.CloseButtonText = "稍后";
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Secondary) continue;
                if (result != ContentDialogResult.Primary) return false;
                SteamCmdInstallation? installed = null;
                attempted = true;
                if (!await RunAsync(root, "正在更新服务器", async (progress, ct) =>
                {
                    installed = await manager.UpdateSteamServerAsync(cmd, status?.UpdateAvailable == true ? status.AvailableBuildId : null, ct, progress);
                }, "\n请核对停服状态。若下载已中断，重试完成前无法开服。")) return false;
                return await new ContentDialog { XamlRoot = root, Title = "更新完成", Content = DataLocationDialog.Line($"已验证 Build {installed!.BuildId}。服务器已关闭。"),
                    PrimaryButtonText = "启动当前世界", CloseButtonText = "保持关闭", DefaultButton = ContentDialogButton.Close }.ShowAsync() == ContentDialogResult.Primary;
            }
        }
        finally { if (attempted) refreshNotice(); }
    }

    private static async Task<StackPanel> FirewallAsync(ServerPaths paths)
    {
        var body = Body();
        string? listener = null;
        try { listener = await SteamServerOptions.FindListenerAsync(paths); } catch { /* show the candidate only */ }
        var game = listener ?? (File.Exists(paths.ShippingCmdExe) ? paths.ShippingCmdExe : paths.ShippingExe);
        body.Children.Add(Card($"游戏端口 UDP {SteamServerOptions.GamePort(paths)} · {(listener is null ? "候选程序" : "正在监听")}", game));
        body.Children.Add(DataLocationDialog.Line("程序路径已改变。若朋友无法加入，请在入站规则中核对旧规则的程序路径。若显示候选程序，开服后可在「服务器更新」复查实际监听进程。"));
        var copy = Button("复制程序路径");
        copy.Click += (_, _) =>
        {
            try
            {
                var data = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
                data.SetText(game);
                global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
                copy.Content = "已复制";
            }
            catch { copy.Content = "请手动复制上方路径"; }
        };
        var open = Button("打开高级防火墙");
        open.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WF.msc")) { UseShellExecute = true })?.Dispose(); }
            catch { open.Content = "请按 Win + R，输入 wf.msc"; }
        };
        body.Children.Add(copy);
        body.Children.Add(open);
        body.Children.Add(DataLocationDialog.Line("入站规则 → 新建规则 → 自定义 → 此程序路径 → UDP 和实际本地游戏端口 → 仅允许原来源范围及网络配置文件。保留旧服时请另建规则。不要开放 REST 或 RCON。管理器不会修改防火墙。"));
        return body;
    }

    private static void ValidateDestination(string cmd, string target, AppPaths app, RegisteredServer? source)
    {
        if (Overlaps(cmd, target) || Overlaps(cmd, app.LocalStateRoot) ||
            Overlaps(target, app.InstallRoot) || Overlaps(target, app.LocalStateRoot) ||
            (source is not null && (Overlaps(source.ServerRoot, target) || Overlaps(source.ServerRoot, cmd))))
            throw new InvalidOperationException("SteamCMD、服务器、原服务器与管理器数据不能重叠。");
        if (SteamDesktopProvenance.IsSteamLibraryInstall(cmd, tool: true) || SteamDesktopProvenance.IsSteamLibraryInstall(target))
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
