using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;
using HaoHaoTianTian.PalHR.ViewModels;
using HaoHaoTianTian.PalHR.Windows;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace HaoHaoTianTian.PalHR;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }
    private readonly StartupChoice? _startupChoice;
    private readonly Func<XamlRoot, Task> _showDataLocationAsync;
    private readonly ServerManagerService _manager;
    private readonly string _serverRoot;
    private readonly SteamUpdateNotice _steamNotice;
    private readonly AppWindow _appWindow;
    private bool _initialized;
    private bool _allowClose;

    public MainWindow(MainViewModel viewModel, WorldSettingsService worldSettings, ServerManagerService manager, string serverRoot, StartupChoice? startupChoice, Func<XamlRoot, Task> showDataLocationAsync)
    {
        ViewModel = viewModel;
        _startupChoice = startupChoice;
        _showDataLocationAsync = showDataLocationAsync;
        _manager = manager;
        _serverRoot = serverRoot;
        InitializeComponent();
        _steamNotice = new SteamUpdateNotice(UpdateBanner, SteamUpdateNoticeButton, serverRoot);
        VersionRun.Text = $"v{App.Version}";
        Title = $"{App.ProductName} · v{App.Version}";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        SystemBackdrop = new MicaBackdrop();

        var windowId = Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(this));
        _appWindow = AppWindow.GetFromWindowId(windowId);
        WindowPlacement.ConfigureTitleBar(_appWindow.TitleBar);
        WindowPlacement.CenterOnPrimaryDisplay(_appWindow, windowId, 1040, 850);
        WindowPlacement.Fit(_appWindow, RootGrid, Viewport, Dashboard, 640, 664);

        ViewModel.ConfirmAsync = ShowConfirmationAsync;
        ViewModel.ChooseBackupAsync = (backups, running) => ManagerDialogs.ChooseBackupAsync(
            RootGrid.XamlRoot, ViewModel.ActiveSave, backups, running ? RestoreMode.Restart : RestoreMode.Restore);
        ViewModel.ShowWorldSettingsEditorAsync = (session, running) =>
            WorldSettingsEditorDialog.ShowAsync(RootGrid.XamlRoot, session, worldSettings, running, allowRestart: true);
        manager.ResolveWorldOptionAsync = ShowWorldOptionConflictAsync;
        manager.ResolveUpdateProtectionAsync = ShowUpdateProtectionAsync;
        ViewModel.RequestClose += (_, _) =>
        {
            void CloseOnUiThread()
            {
                _allowClose = true;
                Close();
            }
            if (DispatcherQueue.HasThreadAccess) CloseOnUiThread();
            else DispatcherQueue.TryEnqueue(CloseOnUiThread);
        };
        _appWindow.Closing += AppWindow_Closing;
        Activated += MainWindow_Activated;
        Closed += (_, _) => { _steamNotice.Dispose(); ViewModel.Dispose(); };
    }

    private void AppTitleBar_Loaded(object sender, RoutedEventArgs e) => UpdateTitleBarInset();

    private void AppTitleBar_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarInset();

    private void UpdateTitleBarInset()
    {
        if (!ExtendsContentIntoTitleBar || AppTitleBar.XamlRoot is null) return;
        var scale = AppTitleBar.XamlRoot.RasterizationScale;
        if (scale <= 0) return;
        AuthorLabel.Visibility = AppTitleBar.ActualWidth >= 940 ? Visibility.Visible : Visibility.Collapsed;
        RefreshTime.Visibility = AppTitleBar.ActualWidth >= 820 ? Visibility.Visible : Visibility.Collapsed;
        TitleBarRightInsetColumn.Width = new GridLength(_appWindow.TitleBar.RightInset / scale);
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        if (ViewModel.IsBusy)
        {
            args.Cancel = true;
            ViewModel.StatusMessage = "当前操作尚未完成，请等待完成后再关闭管理器。";
            return;
        }
        args.Cancel = true;
        try
        {
            if (!await ViewModel.ConfirmExitAsync()) return;
        }
        catch (Exception error)
        {
            ViewModel.ShowError($"未退出管理器：{error.Message}");
            return;
        }
        _allowClose = true;
        Close();
    }

    private async void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (_initialized) return;
        _initialized = true;
        _steamNotice.Start(periodic: true);
        ViewModel.IsBusy = true;
        try { await SteamServerDialogs.CheckStorageAsync(BackupWarning, _manager.Backups); }
        finally { ViewModel.IsBusy = false; }
        await ViewModel.InitializeAsync();
        if (_startupChoice is not null) await ViewModel.ExecuteStartupChoiceAsync(_startupChoice);
    }

    private Task<bool> ShowConfirmationAsync(string title, string message) =>
        ManagerDialogs.ConfirmAsync(RootGrid.XamlRoot, title, message);

    private async Task<WorldOptionDecision> ShowWorldOptionConflictAsync(WorldOptionConflict conflict)
    {
        var folder = new Button { Content = "打开所在文件夹", HorizontalAlignment = HorizontalAlignment.Left, Style = Style("CompactPalButtonStyle") };
        folder.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{conflict.FilePath}\"") { UseShellExecute = true })?.Dispose();
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = $"检测到 {System.IO.Path.GetFileName(conflict.FilePath)}。它可能覆盖 PalWorldSettings.ini，使游戏实际设置与管理器中保存的设置不同。", TextWrapping = TextWrapping.Wrap, MaxWidth = 560 });
        panel.Children.Add(new TextBlock { Text = "将重命名并保留原文件。取消启动时不会修改它。", Foreground = Brush("PalMutedTextBrush"), FontSize = 11, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(folder);
        var dialog = new ContentDialog { XamlRoot = RootGrid.XamlRoot, Title = "检测到世界本地设置文件", Content = panel, PrimaryButtonText = "备份并停用后启动", CloseButtonText = "取消启动", DefaultButton = ContentDialogButton.Close };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? WorldOptionDecision.BackupAndDisable : WorldOptionDecision.Cancel;
    }

    private async Task<UpdateProtectionDecision> ShowUpdateProtectionAsync(SaveSlot slot, string build, string? previousVersion)
    {
        var body = new StackPanel { Spacing = 10 };
        var buildLabel = build.StartsWith("steam:", StringComparison.Ordinal)
            ? "Steam Build " + build.Split('|')[0][6..]
            : "本地安装";
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(build)))[..12];
        body.Children.Add(new TextBlock { Text = $"存档 {slot.Id} · {slot.Tag} 尚未在当前 Palworld Dedicated Server 版本下成功启动。", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = "建议在首次启动前创建完整保护快照（包括维度帕鲁终端数据）。", Foreground = Brush("PalMutedTextBrush"), FontSize = 11, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new Border
        {
            Style = Style("GroupedSurfaceStyle"),
            Padding = new Thickness(12, 8, 12, 8),
            Child = new TextBlock { Text = $"上次运行  {previousVersion ?? "未记录"}\n当前安装  {buildLabel} · {fingerprint}", FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis }
        });
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "首次启动或版本变更",
            Content = body,
            PrimaryButtonText = "创建快照并启动",
            SecondaryButtonText = "仅启动",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        return await dialog.ShowAsync() switch { ContentDialogResult.Primary => UpdateProtectionDecision.SnapshotAndStart, ContentDialogResult.Secondary => UpdateProtectionDecision.StartOnly, _ => UpdateProtectionDecision.Cancel };
    }

    private async void OpenServerSetup_Click(object sender, RoutedEventArgs e) =>
        await OpenSettingsAsync(() => DataLocationDialog.OpenSetupAsync(RootGrid.XamlRoot, ViewModel.HasSchedule));

    private async void OpenSteamUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.HasSchedule)
        {
            await new ContentDialog { XamlRoot = RootGrid.XamlRoot, Title = "先取消当前预约",
                Content = DataLocationDialog.Line("服务器更新可能需要较长时间。为避免预约在更新期间触发，请先取消预约。"),
                CloseButtonText = "知道了" }.ShowAsync();
            return;
        }
        if (ViewModel.IsBusy) return;
        var start = false;
        if (!await OpenSettingsAsync(async () =>
        {
            start = await SteamServerDialogs.UpdateAsync(RootGrid.XamlRoot, _serverRoot, _manager, _steamNotice.Refresh);
        })) return;
        if (start) await ViewModel.StartWorldAsync();
        else await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    private async void OpenDataLocation_Click(object sender, RoutedEventArgs e) =>
        await OpenSettingsAsync(() => _showDataLocationAsync(RootGrid.XamlRoot));

    private async Task<bool> OpenSettingsAsync(Func<Task> show)
    {
        if (ViewModel.IsBusy) return false;
        ViewModel.IsBusy = true;
        try { await ViewModel.FlushSettingsAsync(); await show(); return true; }
        catch (Exception error) { ViewModel.ShowError($"无法完成设置：{error.Message}"); return false; }
        finally { ViewModel.IsBusy = false; }
    }

    private async void CheckStartupConfiguration_Click(object sender, RoutedEventArgs e) =>
        await OpenSettingsAsync(() => ServerConfigurationDialog.ShowAsync(RootGrid.XamlRoot, _manager));

    private async void LaunchOptions_Click(object sender, RoutedEventArgs e) =>
        await OpenSettingsAsync(() => SteamServerDialogs.LaunchOptionsAsync(RootGrid.XamlRoot, _serverRoot));

    private async void Diagnostics_Click(object sender, RoutedEventArgs e) =>
        await OpenSettingsAsync(() => SteamServerDialogs.DiagnosticsAsync(RootGrid.XamlRoot, _manager, _serverRoot));

    private async void About_Click(object sender, RoutedEventArgs e) =>
        await OpenSettingsAsync(() => ManagerDialogs.ShowAboutAsync(RootGrid.XamlRoot));

    private async void BackupSpace_Click(object sender, RoutedEventArgs e) =>
        await OpenSettingsAsync(() => SteamServerDialogs.BackupSpaceAsync(RootGrid.XamlRoot, _manager.Backups, BackupWarning));

    public Visibility Running(bool running) => running ? Visibility.Visible : Visibility.Collapsed;
    public Visibility Stopped(bool running) => Running(!running);

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsServerRunning) await ViewModel.StartWorldAsync();
    }

    private async void ChooseWorld_Click(object sender, RoutedEventArgs e)
    {
        int? id = null;
        await OpenSettingsAsync(async () =>
        {
            var list = new ListView { MaxHeight = 340, SelectionMode = ListViewSelectionMode.Single };
            foreach (var world in ViewModel.Worlds)
                list.Items.Add(new ListViewItem { Content = $"{world.Id} · {world.Tag}", Tag = world.Id });
            var dialog = new ContentDialog { XamlRoot = RootGrid.XamlRoot, Title = "选择要启动的世界",
                PrimaryButtonText = "启动所选世界", CloseButtonText = "取消", Content = list, IsPrimaryButtonEnabled = false };
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedIndex >= 0;
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && list.SelectedItem is ListViewItem item) id = (int)item.Tag;
        });
        if (id.HasValue && !ViewModel.IsServerRunning) await ViewModel.StartWorldAsync(id);
    }

    private void Actions_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var grid = (Grid)sender;
        var compact = args.NewSize.Width < 746;
        for (int i = 3; i < 6; i++)
            grid.ColumnDefinitions[i].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        foreach (FrameworkElement item in grid.Children)
        {
            var index = Grid.GetColumn(item) + 3 * Grid.GetRow(item);
            Grid.SetRow(item, compact ? index / 3 : 0);
            Grid.SetColumn(item, compact ? index % 3 : index);
        }
    }

    private void CopyUid_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.StatusMessage = ManagerDialogs.CopyText(ViewModel.WorldUid) ? "存档 UID 已复制。" : ViewModel.WorldUid;
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    private static Style Style(string key) => (Style)Application.Current.Resources[key];
}
