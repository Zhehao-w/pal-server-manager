using static HaoHaoTianTian.PalHR.Services.PathSafety;
using static HaoHaoTianTian.PalHR.Services.SteamInstallationService;
using System.Diagnostics;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace HaoHaoTianTian.PalHR.Windows;

internal static partial class SteamServerDialogs
{
    internal static async Task<string?> InstallAsync(Window owner, XamlRoot xaml, AppPaths app,
        ServerRegistryService registry, RegisteredServer? source, bool registered, RegisteredServer? recover = null)
    {
        var provider = new SteamCmdProvider();
        var body = Body();
        var cmd = AddFolder(owner, body, "SteamCMD 工具目录", "空目录将下载官方工具。继续即确认使用此位置的 Valve SteamCMD。",
            recover is null ? provider.SuggestToolDirectory() : provider.GetSteamCmdRoot(recover.ServerRoot) ?? "");
        var target = AddFolder(owner, body, "PalServer 安装目录", "请选择 Steam 游戏库之外的独立空目录。",
            recover?.ServerRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "PalServers", "Palworld"));
        if (recover is not null) cmd.IsEnabled = target.IsEnabled = false;
        TextBox? options = null;
        if (source is not null)
        {
            (int Worlds, int Players, long Bytes) size = default;
            if (!await ManagerDialogs.ShowProgressAsync(xaml, "统计迁移内容", async (_, ct) =>
            {
                size = await Task.Run(() => SteamSavedMigrationService.Estimate(new ServerPaths(source.ServerRoot), ct), ct);
            })) return null;
            body.Children.Add(DataLocationDialog.Line($"{size.Worlds} 个世界 · {size.Players} 份玩家存档 · 预计复制 {size.Bytes / 1048576d:N1} MB"));
            var binaries = Path.GetDirectoryName(new ServerPaths(source.ServerRoot).ShippingExe)!;
            var mods = Directory.Exists(Path.Combine(binaries, "Mods")) || Directory.Exists(Path.Combine(binaries, "ue4ss")) ||
                Directory.Exists(Path.Combine(source.ServerRoot, "Pal", "Content", "Paks", "~mods")) ||
                File.Exists(Path.Combine(binaries, "dwmapi.dll"));
            body.Children.Add(Card("迁移前检查", source.ServerRoot +
                "\n• 请先保存并停服。完整复制并验证 Pal\\Saved，包括存档、配置和内置备份。旧副本保留。\n• " +
                (mods ? "检测到可能的外部模组，请核对兼容性。" : "请核对外部模组。") + "Saved 之外的文件不会复制。"));
            options = new TextBox { Header = "原 Steam 启动参数（可选，手动填写）", PlaceholderText = "-port=8211 -publiclobby" };
            body.Children.Add(options);
            body.Children.Add(DataLocationDialog.Line("支持 -port、-publicport、-publicip、-publiclobby、-players、线程、日志及游戏数据 API 参数。留空使用默认启动方式。"));
        }
        var hint = DataLocationDialog.Line("");
        body.Children.Add(hint);
        var dialog = Dialog(xaml, recover is not null ? "恢复未完成的更新" : source is null ? "安装新服务器" : "迁移到 SteamCMD",
            body, recover is not null ? "重试下载" : source is null ? "确认安装" : "安装并迁移");
        var offeredResume = false;
        bool CanResume(string game) => source != null && SteamSavedMigrationService.HasCopy(source, game);
        void Check()
        {
            try
            {
                var tools = ExplicitRoot(cmd.Text.Trim());
                var game = ExplicitRoot(target.Text.Trim());
                ValidateDestination(tools, game, app, source);
                var resume = offeredResume = CanResume(game);
                if (options != null)
                {
                    options.IsEnabled = !resume;
                    dialog.PrimaryButtonText = resume ? "验证并继续接管" : "安装并迁移";
                }
                if (!resume) SteamServerOptions.Parse(options?.Text ?? "");
                var disk = new DriveInfo(Path.GetPathRoot(game)!);
                var existing = File.Exists(Path.Combine(tools, "steamcmd.exe"));
                hint.Text = $"{(existing ? "已找到 SteamCMD" : "将下载 SteamCMD")}   ·   {disk.Name} 可用 {disk.AvailableFreeSpace / 1073741824d:F1} GB";
                if (resume) hint.Text = "检测到已复制的存档。将复核原服务器与目标内容，保留目标启动参数，不重复下载或覆盖。";
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (Exception ex) { hint.Text = ex.Message; dialog.IsPrimaryButtonEnabled = false; }
        }
        var revision = 0;
        async void ScheduleCheck(object sender, TextChangedEventArgs e)
        {
            var current = ++revision;
            dialog.IsPrimaryButtonEnabled = false;
            await Task.Delay(250);
            if (current == revision) Check();
        }
        cmd.TextChanged += ScheduleCheck;
        target.TextChanged += ScheduleCheck;
        if (options is not null) options.TextChanged += ScheduleCheck;
        Check();
        while (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var tools = ExplicitRoot(cmd.Text.Trim());
            var game = ExplicitRoot(target.Text.Trim());
            var paths = new ServerPaths(game);
            var resume = CanResume(game);
            if (offeredResume != resume) { Check(); continue; }
            if (resume && !await ManagerDialogs.ConfirmAsync(xaml, "验证并继续接管",
                $"原服务器：{source!.ServerRoot}\n目标服务器：{game}\n请保持两端停服。仅在内容一致后继续。")) continue;
            var args = options?.Text ?? "";
            SteamCmdInstallation? installed = null;
            var ok = await ManagerDialogs.ShowProgressAsync(xaml, "正在准备服务器", async (progress, ct) =>
            {
                installed = await Task.Run(() => new SteamInstallationService(app, registry)
                    .InstallAsync(tools, game, args, source, registered, recover, progress, ct, resume), ct);
            }, resume ? "\n请核对两端存档与原登记，管理器不会覆盖现有副本。" : "\n下载中断时可在相同目录重试。");
            if (!ok) { Check(); continue; }
            var finish = Body();
            var ready = await VerifyResultAsync(finish, paths, installed!, source is null && recover is null);
            if (source is not null)
            {
                var summary = "已校验复制内容";
                try
                {
                    var copied = await Task.Run(() => SteamSavedMigrationService.Estimate(paths, default));
                    summary += $" · {copied.Worlds} 个世界 · {copied.Players} 份玩家存档";
                }
                catch (Exception) { summary += " · 无法重新统计目标目录"; }
                finish.Children.Add(Card(summary, "旧副本已保留。请只启动新服，核对世界、玩家进度及端口，再保存重启并测试连接。"));
                finish.Children.Add(await FirewallAsync(paths));
            }
            if (source is null && recover is null)
            {
                finish.Children.Add(DataLocationDialog.Line("初始化会设置本机 REST、启动服务器生成首个世界、保存并正常关服。也可以稍后自行运行 PalServer.exe。"));
                var open = Button("打开安装目录");
                open.Click += (_, _) => { try { Process.Start(new ProcessStartInfo(game) { UseShellExecute = true })?.Dispose(); }
                    catch { open.Content = "请复制上方路径手动打开"; } };
                finish.Children.Add(open);
            }
            var done = Dialog(xaml, source is not null ? "迁移完成" : "安装完成", finish,
                ready && source is null && recover is null ? "初始化服务器" : "");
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
        await ManagerDialogs.ShowProgressAsync(root, "初始化服务器", (progress, ct) =>
            SteamWorldInitializer.InitializeAsync(app, game, check, input.Value.Port, input.Value.Password, progress, ct),
            "\n若 PalServer 仍在运行，请先正常保存停服，再重新检查。");
    }

    internal static async Task ManageToolAsync(Window owner, XamlRoot root, AppPaths app, ServerRegistryService registry, string? game)
    {
        var provider = new SteamCmdProvider();
        var body = Body();
        var initial = provider.SuggestToolDirectory();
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
            if (await ManagerDialogs.ShowProgressAsync(root, "正在验证 SteamCMD", async (_, ct) =>
            {
                var tools = ExplicitRoot(path);
                if (Overlaps(tools, app.LocalStateRoot) || (await registry.LoadAsync(ct)).Servers.Any(item => Overlaps(item.ServerRoot, tools)))
                    throw new InvalidOperationException("工具目录不能与服务器或管理数据重叠。");
                if (game is null) await provider.InstallSteamCmdAsync(tools, ct);
                else await provider.RebindAsync(game, tools, ct);
            })) return;
        }
    }

    internal static async Task<bool> UpdateAsync(XamlRoot root, string serverRoot, ServerManagerService manager, Action refreshNotice, bool direct)
    {
        var provider = new SteamCmdProvider();
        var paths = new ServerPaths(serverRoot);
        var desktop = SteamDesktopProvenance.IsSteamLibraryInstall(serverRoot);
        var managed = !desktop && SteamCmdProvider.HasBinding(serverRoot);
        string? cmd = null;
        try { if (managed) cmd = provider.GetSteamCmdRoot(serverRoot); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
        var bound = provider.ToolReady(serverRoot, cmd);
        var pendingDownload = SteamCmdProvider.IsUpdatePending(serverRoot);
        if (!direct)
        {
            var overview = Body();
            var description = desktop ? "Steam 桌面版 · 通过 Steam 更新" : managed ? "SteamCMD" : "独立安装 · 未绑定 SteamCMD";
            if (managed)
            {
                try { description += $" · Build {provider.InspectInstallation(serverRoot).BuildId}"; }
                catch (Exception error) { overview.Children.Add(DataLocationDialog.Line(error.Message)); }
            }
            overview.Children.Add(Card(description, serverRoot));
            if (managed) overview.Children.Add(Card(bound ? "SteamCMD 目录" : "请重新定位 SteamCMD", cmd ?? "工具路径不可用"));
            if (pendingDownload) overview.Children.Add(DataLocationDialog.Line("上次更新未完成，请先修复再开服。"));
            var open = Button("打开服务器目录");
            open.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(serverRoot) { UseShellExecute = true })?.Dispose(); }
                catch { open.Content = "请复制上方路径手动打开"; }
            };
            overview.Children.Add(open);
            overview.Children.Add(new Expander { Header = "网络与防火墙", Content = await FirewallAsync(paths),
                HorizontalAlignment = HorizontalAlignment.Stretch });
            var hub = Dialog(root, "服务器安装与更新", overview, !managed ? "迁移到 SteamCMD…" :
                !bound ? "重新定位工具…" : pendingDownload ? "修复更新…" : "检查更新");
            hub.SecondaryButtonText = "安装与重新定位…";
            var choice = await hub.ShowAsync();
            if (choice == ContentDialogResult.None) return false;
            if (choice == ContentDialogResult.Secondary)
            {
                await DataLocationDialog.OpenSetupAsync(root);
                return false;
            }
        }
        if (!bound || cmd == null)
        {
            await DataLocationDialog.OpenSetupAsync(root, action: managed ? " --tool" : " --migrate");
            return false;
        }
        var attempted = false;
        try
        {
            while (true)
            {
                var pending = SteamCmdProvider.IsUpdatePending(serverRoot);
                SteamCmdUpdateStatus? status = null;
                if (!pending && !await ManagerDialogs.ShowProgressAsync(root, "检查服务器更新", async (progress, ct) =>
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
                var unknown = !pending && status?.UpdateAvailable == null;
                var dialog = Dialog(root, "服务器更新", body, pending ? "修复更新" :
                    unknown ? "重试检查" : status?.UpdateAvailable == true ? "确认更新" : "");
                if (!pending) dialog.SecondaryButtonText = unknown ? "仍尝试更新…" : "重新检查";
                dialog.CloseButtonText = "稍后";
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.None) return false;
                if (unknown)
                {
                    if (result == ContentDialogResult.Primary) continue;
                    if (!await ManagerDialogs.ConfirmAsync(root, "确认尝试更新",
                        "暂时无法确认版本。继续将保存并停止正在运行的服务器。若下载中断，需要修复完成后才能开服。")) return false;
                }
                else if (result == ContentDialogResult.Secondary) continue;
                SteamCmdInstallation? installed = null;
                attempted = true;
                if (!await ManagerDialogs.ShowProgressAsync(root, "正在更新服务器", async (progress, ct) =>
                {
                    installed = await manager.UpdateSteamServerAsync(cmd, status?.UpdateAvailable == true ? status.AvailableBuildId : null, ct, progress);
                }, "\n请核对停服状态。若下载已中断，重试完成前无法开服。")) return false;
                var finish = Body();
                if (status is not null) finish.Children.Add(DataLocationDialog.Line($"更新前 Build {status.InstalledBuildId}"));
                var ready = await VerifyResultAsync(finish, paths, installed!, false, manager);
                var done = Dialog(root, "更新完成", finish, ready ? "启动当前世界" : "打开诊断");
                done.CloseButtonText = "关闭";
                if (await done.ShowAsync() != ContentDialogResult.Primary) return false;
                if (!ready) await DiagnosticsAsync(root, manager, serverRoot);
                return ready;
            }
        }
        finally { if (attempted) refreshNotice(); }
    }

    private static async Task<bool> VerifyResultAsync(StackPanel body, ServerPaths paths,
        SteamCmdInstallation installed, bool fresh, ServerManagerService? manager = null)
    {
        body.Children.Add(Card($"已安装 Build {installed.BuildId}", paths.ServerRoot));
        try
        {
            if (SteamCmdProvider.IsUpdatePending(paths.ServerRoot) ||
                new SteamCmdProvider().InspectInstallation(paths.ServerRoot).BuildId != installed.BuildId)
                throw new InvalidOperationException("安装状态已变化，请重新检查服务器更新。");
            _ = SteamServerOptions.Read(paths);
            var check = manager is null ? await ServerConfigurationService.InspectSetupAsync(paths)
                                        : await manager.CheckStartupConfigurationAsync();
            if (check.Running) throw new InvalidOperationException("检测到服务器正在运行，请先核对进程。");
            if (fresh)
            {
                if (!check.CanRepair) throw new InvalidOperationException("请检查 PalWorldSettings.ini 和服务器进程权限。");
                return true;
            }
            var uid = new WorldDiscoveryService(paths).DiscoverActive()?.WorldUid
                ?? throw new InvalidOperationException("未找到当前世界，请检查 SaveGames/0 和接入状态。");
            body.Children.Add(Card(check.Passed ? "本地配置通过 · 已停服" : "请在开服前检查配置",
                string.Join("\n", new[] { $"当前世界 UID  {uid}" }.Concat(check.Issues).Append(check.ConnectionStatus))));
            return check.Passed;
        }
        catch (Exception ex)
        {
            body.Children.Add(Card("文件已安装，开服前仍需检查", ex.Message));
            return false;
        }
    }

    private static async Task<StackPanel> FirewallAsync(ServerPaths paths)
    {
        var body = Body();
        string port;
        try { port = SteamServerOptions.GamePort(paths); }
        catch (Exception ex)
        {
            body.Children.Add(Card("无法确认 UDP 端口，请检查启动参数", ex.Message));
            return body;
        }
        string? listener = null;
        try { listener = await SteamServerOptions.FindListenerAsync(paths); } catch { /* show the candidate only */ }
        var game = listener ?? (File.Exists(paths.ShippingCmdExe) ? paths.ShippingCmdExe : paths.ShippingExe);
        body.Children.Add(Card($"游戏端口 UDP {port} · {(listener is null ? "未确认监听，以下为候选程序" : "正在监听")}", game));
        body.Children.Add(DataLocationDialog.Line("迁移或更换程序路径后，若朋友无法加入，请在入站规则中核对旧规则的程序路径。若显示候选程序，开服后可在「服务器安装与更新」复查实际监听进程。"));
        var copy = Button("复制程序路径");
        copy.Click += (_, _) => copy.Content = ManagerDialogs.CopyText(game) ? "已复制" : "请手动复制上方路径";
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
        panel.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(DataLocationDialog.Line(text, selectable: true));
        return new Border { Child = panel, Style = (Style)Application.Current.Resources["GroupedSurfaceStyle"], Padding = new Thickness(12) };
    }
}
