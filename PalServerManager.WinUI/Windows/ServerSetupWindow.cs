using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace HaoHaoTianTian.PalHR.Windows;

// Setup is deliberately separate from MainWindow: no server operation is created until state is ready.
public sealed class ServerSetupWindow : Window
{
    private readonly AppPaths _appPaths;
    private readonly SteamCmdProvider _steamCmd = new();
    private readonly Button _steamAction = new() { Content = "安装 PalServer…", Style = Style("CompactPalButtonStyle") };
    private readonly TextBlock _steamState = DataLocationDialog.Line("可通过 Valve SteamCMD 下载服务器，无需 Steam 账号。");
    private readonly ServerRegistryService _registry;
    private readonly ServerStateService _serverState;
    private readonly FirstRunServerSetupService _firstRunSetup;
    private readonly TextBlock _configStatus = DataLocationDialog.Line("等待选择服务器。");
    private readonly TextBlock _feedback = DataLocationDialog.Line("", selectable: true);
    private readonly ProgressRing _progress = new() { Width = 18, Height = 18 };
    private readonly Button _checkConfig = new() { Content = "检查启动配置…", Style = Style("CompactPalButtonStyle"), IsEnabled = false };
    private readonly TaskCompletionSource<RegisteredServer?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ComboBox _servers = new() { PlaceholderText = "选择已登记的服务器", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _candidates = new() { PlaceholderText = "选择自动发现的 PalServer", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 680, Foreground = Brush("PalTextBrush"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 680, Foreground = Brush("PalMutedTextBrush"), FontSize = 11 };
    private readonly Button _continue = new() { Content = "进入管理器", Style = Style("PrimaryPalButtonStyle") };
    private readonly Button _attach = new() { Content = "接入并继续", Style = Style("PrimaryPalButtonStyle") };
    private readonly Button _refresh = new() { Content = "重新检查", Style = Style("CompactPalButtonStyle") };
    private readonly Button _relocate = new() { Content = "重新定位", Style = Style("CompactPalButtonStyle") };
    private readonly Button _remove = new() { Content = "移除注册（保留状态）", Style = Style("CompactPalButtonStyle") };
    private readonly StackPanel _panel = new() { Spacing = 16, Padding = new Thickness(28, 18, 28, 26) };
    private readonly StackPanel _registryButtons = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly StackPanel _managementButtons = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Button _useDetected = new() { Content = "使用此服务器", Style = Style("CompactPalButtonStyle") };
    private readonly AppWindow _appWindow;
    private ServerRegistryDocument _document = new();
    private string? _pendingRoot;
    private bool _busy;
    private bool _dpiWatcherAttached;
    private double _lastRasterizationScale;

    public ServerSetupWindow(AppPaths appPaths, ServerRegistryService registry, ServerStateService serverState, FirstRunServerSetupService firstRunSetup, Func<XamlRoot, Task> showDataLocationAsync)
    {
        _appPaths = appPaths;
        _registry = registry;
        _serverState = serverState;
        _firstRunSetup = firstRunSetup;
        Title = $"{App.ProductName} · 服务器设置 · v{App.Version}";
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        var id = Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(this));
        _appWindow = AppWindow.GetFromWindowId(id);
        WindowPlacement.ConfigureTitleBar(_appWindow.TitleBar);
        Services.WindowPlacement.CenterOnPrimaryDisplay(_appWindow, id, 680, 700);
        ApplyResponsiveMinimum(_appWindow, id);

        var root = new Grid { Background = Brush("PalWindowTintBrush") };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(54) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var titleBar = new Grid
        {
            Background = Brush("PalTitleBarBrush"),
            Padding = new Thickness(18, 0, 18, 0),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new Image { Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/ManagerIconCircular.png")), Width = 24, Height = 24 });
        titleStack.Children.Add(new TextBlock { Text = App.ProductName, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        titleStack.Children.Add(new TextBlock { Text = "by Zhehao-w", Foreground = Brush("PalMutedTextBrush"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        titleStack.Children.Add(new TextBlock { Text = "·", Foreground = Brush("PalMutedTextBrush"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        titleStack.Children.Add(new TextBlock { Text = $"v{App.Version}", Foreground = Brush("PalMutedTextBrush"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        titleBar.Children.Add(titleStack);
        root.Children.Add(titleBar);
        SetTitleBar(titleBar);

        var heading = new StackPanel { Spacing = 5 };
        heading.Children.Add(new TextBlock { Text = "连接 PalServer", FontSize = 23, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        heading.Children.Add(DataLocationDialog.Line("核对服务器、当前世界和启动配置。接管只建立管理器数据，不启动服务器，也不修改游戏存档。"));
        _panel.Children.Add(heading);

        var browse = new Button { Content = "选择 PalServer.exe", Style = Style("CompactPalButtonStyle") };
        var detect = new Button { Content = "自动发现", Style = Style("CompactPalButtonStyle") };
        var dataLocation = new Button { Content = "数据位置…", Style = Style("CompactPalButtonStyle") };
        _registryButtons.Children.Add(browse);
        _registryButtons.Children.Add(detect);
        _registryButtons.Children.Add(_useDetected);
        _managementButtons.Children.Add(_relocate);
        _managementButtons.Children.Add(_remove);
        _managementButtons.Children.Add(dataLocation);
        _panel.Children.Add(Step("1  服务器", _servers, _candidates, _registryButtons, _managementButtons));
        _panel.Children.Add(Step("2  当前世界", _status, _summary));
        _panel.Children.Add(Step("3  启动配置", _configStatus, _checkConfig));
        _panel.Children.Add(Step("下载安装 · SteamCMD", _steamState, _steamAction));

        var footer = new StackPanel { Padding = new Thickness(20, 8, 20, 12), Spacing = 6,
            Background = Brush("PalTitleBarBrush") };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(_progress);
        actions.Children.Add(_refresh);
        actions.Children.Add(_continue);
        actions.Children.Add(_attach);
        footer.Children.Add(new ScrollViewer { MaxHeight = 100, Content = _feedback,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        footer.Children.Add(actions);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        root.SizeChanged += (_, args) =>
        {
            var narrow = args.NewSize.Width < 550;
            _registryButtons.Orientation = _managementButtons.Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;
            actions.Orientation = args.NewSize.Width < 340 ? Orientation.Vertical : Orientation.Horizontal;
        };
        var rootScroller = new ScrollViewer
        {
            Content = _panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(rootScroller, 1);
        root.Children.Add(rootScroller);
        Content = root;
        rootScroller.Loaded += (_, _) =>
        {
            if (_dpiWatcherAttached) return;
            _dpiWatcherAttached = true;
            var xamlRoot = rootScroller.XamlRoot;
            _lastRasterizationScale = xamlRoot.RasterizationScale;
            ApplyResponsiveMinimum(_appWindow, id);
            xamlRoot.Changed += (_, _) =>
            {
                var scale = xamlRoot.RasterizationScale;
                if (Math.Abs(scale - _lastRasterizationScale) < 0.001) return;
                _lastRasterizationScale = scale;
                ApplyResponsiveMinimum(_appWindow, id);
            };
            _appWindow.Changed += (_, args) =>
            {
                if (args.DidPositionChange) ApplyResponsiveMinimum(_appWindow, id);
            };
        };

        _appWindow.Closing += ServerSetupWindow_Closing;
        Closed += (_, _) => _completion.TrySetResult(null);
        _servers.SelectionChanged += async (_, _) => await RunAsync(PersistSelectionAndAssessAsync);
        _candidates.SelectionChanged += async (_, _) => await RunAsync(SelectCandidateAsync);
        detect.Click += async (_, _) => await RunAsync(async () =>
        {
            _candidates.Items.Clear();
            foreach (var rootPath in new ServerDiscoveryService().AutoDetect()) _candidates.Items.Add(rootPath);
            _candidates.Visibility = _candidates.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_document.Servers.Count > 0)
            {
                if (_candidates.Items.Count == 1) _candidates.SelectedIndex = 0;
                await AssessSelectedAsync();
                return;
            }
            if (_candidates.Items.Count == 1)
            {
                _candidates.SelectedIndex = 0;
                await SelectCandidateAsync();
                return;
            }
            _pendingRoot = null;
            RefreshSteamAction(null, false);
            _status.Text = _candidates.Items.Count == 0 ? "常见 Steam 位置中没有找到可用 PalServer。请选择 PalServer.exe。" : "请选择发现的 PalServer 安装。";
            _summary.Text = "";
            _attach.Visibility = _refresh.Visibility = Visibility.Collapsed;
            _attach.IsEnabled = _checkConfig.IsEnabled = false;
            _configStatus.Text = "等待选择服务器。";
        });
        browse.Click += async (_, _) => await RunAsync(async () =>
        {
            var path = await PickExeAsync();
            if (path is null) return;
            if (_document.Servers.Count == 0) await SelectPendingAsync(path);
            else await RegisterAsync(path);
        });
        _useDetected.Click += async (_, _) => await RunAsync(async () =>
        {
            if (_candidates.SelectedItem is not string path)
                throw new InvalidOperationException("请先选择自动发现的服务器。");
            await RegisterAsync(Path.Combine(path, "PalServer.exe"));
        });
        _relocate.Click += async (_, _) => await RunAsync(async () =>
        {
            var selected = SelectedServer(); if (selected is null) return;
            var path = await PickExeAsync(); if (path is null) return;
            await _registry.RelocateAsync(selected.Id, path);
            await RefreshAsync();
        });
        _remove.Click += async (_, _) => await RunAsync(async () =>
        {
            var selected = SelectedServer(); if (selected is null) return;
            if (!await ConfirmAsync("移除注册", "只删除 Servers.json 中的登记；每台服务器的状态文件与 PalServer 均保留。")) return;
            await _registry.RemoveRegistrationAsync(selected.Id);
            await RefreshAsync();
        });
        _continue.Click += (_, _) =>
        {
            var selected = SelectedServer();
            if (!_busy && selected is not null) _completion.TrySetResult(selected);
        };
        dataLocation.Click += async (_, _) => await RunAsync(() => showDataLocationAsync(root.XamlRoot));
        _refresh.Click += async (_, _) => await RunAsync(AssessSelectedAsync);
        _steamAction.Click += async (_, _) => await RunAsync(async () =>
        {
            var selected = SelectedServer();
            var recovery = selected is not null && SteamCmdProvider.IsUpdatePending(selected.ServerRoot) ? selected : null;
            var source = recovery is null ? selected : null;
            if (source is null && recovery is null && _pendingRoot is { } current &&
                SteamDesktopProvenance.IsSteamLibraryInstall(current))
                source = RegisteredServer.Create("Steam 服务器", current);
            var installed = await SteamServerDialogs.InstallAsync(this, root.XamlRoot, _appPaths, _registry,
                source, selected is not null, recovery);
            if (installed is null) return;
            if (selected is null)
            {
                await SelectPendingAsync(Path.Combine(installed, "PalServer.exe"));
                _feedback.Text = source is null ? "已安装。生成首个存档后点「重新检查」。" : "复制已验证。接入后可从新目录启动。";
            }
            else
            {
                await RefreshAsync();
                _feedback.Text = recovery is not null ? "SteamCMD 下载已恢复，服务器仍关闭。" : "已切换到新目录，保留原服务器的登记、设置和备份。";
            }
        });
        _checkConfig.Click += async (_, _) => await RunAsync(async () =>
        {
            var serverRoot = SelectedServer()?.ServerRoot ?? _pendingRoot;
            if (serverRoot is null)
            {
                _status.Text = "请先选择 PalServer.exe。";
                return;
            }
            var paths = new ServerPaths(serverRoot);
            var selected = SelectedServer();
            var initializing = selected is null || (await _serverState.AssessAsync(selected)).Kind
                is ServerStateKind.NeedsInitialization or ServerStateKind.EmptyNoWorld;
            await ServerConfigurationDialog.ShowAsync(root.XamlRoot, () => ServerConfigurationService.InspectSetupAsync(paths),
                initializing ? (check, port, password) => ServerConfigurationService.RepairSetupAsync(paths, check, port, password) : null);
            await AssessSelectedAsync();
        });
        _attach.Click += async (_, _) => await RunAsync(async () =>
        {
            if (_document.Servers.Count == 0)
            {
                if (_pendingRoot is null) return;
                var exe = Path.Combine(_pendingRoot, "PalServer.exe");
                var name = string.IsNullOrWhiteSpace(Path.GetFileName(_pendingRoot)) ? "PalServer" : Path.GetFileName(_pendingRoot);
                if (!await ConfirmAsync("接入当前世界", "将只登记当前世界，不修改游戏配置和存档。")) return;
                _feedback.Text = "正在登记服务器并建立、验证管理状态…";
                var registered = await _firstRunSetup.RegisterAndAttachAsync(exe, name);
                _completion.TrySetResult(registered);
                return;
            }
            var selected = SelectedServer(); if (selected is null) return;
            if (!await ConfirmAsync("接入当前世界",
                "将用当前 PalWorldSettings.ini 建立世界设置档。只接入当前世界；其他世界以后可在选档页导入。接入不会修改存档或游戏配置。")) return;
            _feedback.Text = "正在建立并验证管理状态…";
            await Task.Run(() => _serverState.AttachAsync(selected));
            await AssessSelectedAsync();
            _completion.TrySetResult(selected);
        });
    }

    public Task<RegisteredServer?> ShowAsync() { Activate(); _ = RunAsync(RefreshAsync); return _completion.Task; }
    public void Dismiss() => Close();

    private void ServerSetupWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_busy) return;
        args.Cancel = true;
        _status.Text = "当前服务器设置操作尚未完成，请等待完成后再关闭窗口。";
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    private static Style Style(string key) => (Style)Application.Current.Resources[key];

    private static Border Step(string title, params UIElement[] elements)
    {
        var card = new StackPanel { Spacing = 8, Padding = new Thickness(14, 11, 14, 12) };
        card.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        foreach (var element in elements) card.Children.Add(element);
        return new Border { Style = Style("GroupedSurfaceStyle"), Child = card };
    }

    private static void ApplyResponsiveMinimum(AppWindow appWindow, WindowId windowId)
    {
        var workArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary).WorkArea;
        if (appWindow.Presenter is not OverlappedPresenter presenter) return;
        presenter.PreferredMinimumWidth = Math.Min(Services.WindowPlacement.EffectivePixelsToPhysical(windowId, 330), workArea.Width);
        presenter.PreferredMinimumHeight = Math.Min(Services.WindowPlacement.EffectivePixelsToPhysical(windowId, 370), workArea.Height);
    }

    private async Task RegisterAsync(string exe)
    {
        var root = ServerRegistryService.ValidateSelectedExe(exe);
        var name = string.IsNullOrWhiteSpace(Path.GetFileName(root)) ? "PalServer" : Path.GetFileName(root);
        await _registry.RegisterFromExeAsync(exe, name);
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        _document = await _registry.LoadAsync();
        _servers.Items.Clear();
        foreach (var server in _document.Servers) _servers.Items.Add($"{server.DisplayName} · {server.ServerRoot}");
        var index = _document.Servers.FindIndex(server => server.Id == _document.SelectedServerId);
        _servers.SelectedIndex = index;
        var firstRun = _document.Servers.Count == 0;
        _servers.Visibility = firstRun ? Visibility.Collapsed : Visibility.Visible;
        _relocate.Visibility = _remove.Visibility = firstRun ? Visibility.Collapsed : Visibility.Visible;
        _useDetected.Visibility = firstRun ? Visibility.Collapsed : Visibility.Visible;
        _candidates.Visibility = firstRun && _candidates.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        await AssessSelectedAsync();
    }

    private RegisteredServer? SelectedServer() => _servers.SelectedIndex >= 0 && _servers.SelectedIndex < _document.Servers.Count
        ? _document.Servers[_servers.SelectedIndex] : null;

    private async Task PersistSelectionAndAssessAsync()
    {
        var server = SelectedServer();
        if (server is not null) await _registry.SelectAsync(server.Id);
        await AssessSelectedAsync();
    }

    private async Task AssessSelectedAsync()
    {
        var server = SelectedServer();
        RefreshSteamAction(server?.ServerRoot ?? _pendingRoot, server is not null);
        if (server is null)
        {
            if (_pendingRoot is not null) { await AssessPendingAsync(); return; }
            _status.Text = "还没有已登记的服务器。请自动发现，或选择 PalServer.exe。";
            _summary.Text = "选择后将在这里检查服务器与现有 SaveGames\\0。";
            _continue.Visibility = _attach.Visibility = Visibility.Collapsed;
            _continue.IsEnabled = _attach.IsEnabled = _relocate.IsEnabled = _remove.IsEnabled = false;
            _refresh.Visibility = Visibility.Collapsed;
            _checkConfig.IsEnabled = false;
            _configStatus.Text = "等待选择服务器。";
            return;
        }
        var result = await _serverState.AssessAsync(server);
        _status.Text = result.Message;
        _summary.Text = "管理器状态与游戏存档分开保存；接入不会改动 SaveGames。";
        _continue.IsEnabled = result.Kind == ServerStateKind.Ready;
        _continue.Visibility = result.Kind == ServerStateKind.Ready ? Visibility.Visible : Visibility.Collapsed;
        _attach.Visibility = Visibility.Collapsed;
        _attach.IsEnabled = false;
        if (result.Kind is ServerStateKind.NeedsInitialization or ServerStateKind.EmptyNoWorld)
            ShowAttachCheck(await _serverState.CheckAttachAsync(server), server.ServerRoot);
        _relocate.IsEnabled = _remove.IsEnabled = true;
        _refresh.Visibility = Visibility.Visible;
        if (result.Kind == ServerStateKind.InvalidServerRoot)
        {
            _configStatus.Text = "用「重新定位」选择搬迁后的 PalServer.exe，保留已有设置与备份。";
            _checkConfig.IsEnabled = false;
        }
        else await RefreshConfigSummaryAsync(server.ServerRoot);
    }

    private Task SelectCandidateAsync()
    {
        if (_document.Servers.Count != 0) return Task.CompletedTask;
        if (_candidates.SelectedItem is not string root) return Task.CompletedTask;
        return SelectPendingAsync(Path.Combine(root, "PalServer.exe"));
    }

    private async Task SelectPendingAsync(string exe)
    {
        _pendingRoot = ServerRegistryService.ValidateSelectedExe(exe);
        if (!_candidates.Items.Cast<object>().Any(item => string.Equals(item?.ToString(), _pendingRoot, StringComparison.OrdinalIgnoreCase)))
            _candidates.Items.Add(_pendingRoot);
        _candidates.SelectedItem = _pendingRoot;
        _candidates.Visibility = Visibility.Visible;
        await AssessPendingAsync();
    }

    private void RefreshSteamAction(string? path, bool registered)
    {
        _steamAction.IsEnabled = true;
        if (path is not null && SteamCmdProvider.IsUpdatePending(path) && registered)
        {
            _steamAction.Content = "恢复未完成的更新…";
            _steamState.Text = "下载完成之前不能开服。重新下载不会移除存档或启动服务器。";
        }
        else if (path is not null && HasSteamCmdBinding(path))
        {
            _steamAction.IsEnabled = false;
            _steamAction.Content = "已安装";
            _steamState.Text = "SteamCMD 管理此服务器。进入管理器后可检查并安装更新。";
        }
        else if (path is not null && SteamDesktopProvenance.IsSteamLibraryInstall(path))
        {
            _steamAction.Content = "迁移到 SteamCMD…";
            _steamState.Text = "Steam 客户端版仍可照常使用。也可以复制完整存档和设置，迁移到独立安装目录。";
        }
        else if (registered)
        {
            _steamAction.Content = "安装并迁移…";
            _steamState.Text = "把现有服务器存档迁移到管理器安装的 SteamCMD 服务器。旧副本保留。";
            _steamAction.IsEnabled = ServerRootService.IsValidRoot(path);
        }
        else
        {
            _steamAction.Content = "安装 PalServer…";
            _steamState.Text = "选择两个目录，匿名下载安装；不会自动启动服务器。";
        }
    }

    private bool HasSteamCmdBinding(string path)
    {
        try { return _steamCmd.GetSteamCmdRoot(path) is not null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { return false; }
    }

    private async Task AssessPendingAsync()
    {
        if (_pendingRoot is not { } path) return;
        RefreshSteamAction(path, false);
        _continue.Visibility = _attach.Visibility = Visibility.Collapsed;
        _continue.IsEnabled = _attach.IsEnabled = false;
        _refresh.Visibility = Visibility.Visible;
        ShowAttachCheck(await _firstRunSetup.CheckAttachAsync(Path.Combine(path, "PalServer.exe")), path);
        await RefreshConfigSummaryAsync(path);
    }

    private void ShowAttachCheck(ServerAttachCheck check, string path)
    {
        _status.Text = check.CanAttach ? "可以接入当前世界" : "暂不能接入";
        var details = new List<string> { path };
        if (check.ExpectedWorldUid is { } uid) details.Add($"当前世界 UID：{uid}");
        if (check.CanAttach) details.Add("将登记当前世界，其他存档可稍后导入。");
        else details.AddRange(check.Issues.Select(issue => "• " + issue));
        _summary.Text = string.Join(Environment.NewLine, details);
        _attach.Content = "接入并继续";
        _attach.IsEnabled = check.CanAttach;
        _attach.Visibility = Visibility.Visible;
    }

    private async Task RefreshConfigSummaryAsync(string root)
    {
        _checkConfig.IsEnabled = true;
        var check = await ServerConfigurationService.InspectSetupAsync(new ServerPaths(root));
        _configStatus.Text = check.Passed
            ? $"本地检查通过 · REST 端口 {check.RestPort}。尚未验证实际启动和联机。"
            : $"有 {check.Issues.Count} 项需检查。点「检查启动配置」查看处理方法；接入不等于启动。";
    }

    private async Task<string?> PickExeAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".exe");
        picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, Foreground = Brush("PalTextBrush") },
            PrimaryButtonText = "确认",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = _panel.XamlRoot
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        _progress.IsActive = true;
        _feedback.Text = "";
        _panel.IsHitTestVisible = false;
        try { await action(); }
        catch (Exception error) { _feedback.Text = "操作未完成：" + error.Message; }
        finally
        {
            _progress.IsActive = false;
            _panel.IsHitTestVisible = true;
            _busy = false;
        }
    }
}
