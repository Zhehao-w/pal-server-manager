using HaoHaoTianTian.PalHR.Services;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.ViewModels;
using HaoHaoTianTian.PalHR.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HaoHaoTianTian.PalHR;

public partial class App : Application
{
    public const string ProductName = "PalServerManager";
    public const string Version = ManagerProduct.Version;
    private static readonly HttpClient HttpClient = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
    private readonly Mutex _singleInstance;
    private readonly bool _isPrimary;

    public static MainWindow? MainWindow { get; private set; }

    public App()
    {
        _singleInstance = new Mutex(true, @"Local\PalServerManager-Standalone-v2", out _isPrimary);
        InitializeComponent();
        UnhandledException += (_, args) => LogFailure("WinUI", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception error) LogFailure("Runtime", error);
        };
    }

    private static AppPaths? _diagnostics;
    internal static void LogFailure(string stage, Exception error)
    {
        if (_diagnostics is { } paths) StartupDiagnosticsService.WriteFailure(paths, stage, error);
        else System.Diagnostics.Debug.WriteLine(error);
    }

    // Run through the published serializer, including trim and reflection settings.
    private static async Task<bool> VerifyPackageAsync()
    {
        var root = Directory.CreateTempSubdirectory("PalServerManager-check-").FullName;
        var context = new PalContext(AppPaths.ForExplicitRoots(Path.Combine(root, "App"), Path.Combine(root, "Data")),
            new ServerPaths(Path.Combine(root, "Server")), new ServerStatePaths(root));
        try
        {
            var settings = new SettingsService(context, new SafeFileService());
            await settings.SaveAsync(new ManagerSettings { IdleShutdownMinutes = 37 });
            if ((await settings.LoadAsync()).IdleShutdownMinutes != 37) return false;
            _diagnostics = context.AppPaths;
            var safeFiles = new SafeFileService();
            var logging = new LoggingService(context);
            var processes = new ServerProcessService(context, logging);
            var slots = new SaveSlotService(context, processes, logging, safeFiles);
            var worldSettings = new WorldSettingsService(context, logging, safeFiles);
            var identity = new WorldIdentityAuditService(context, slots, worldSettings);
            var backups = new BackupService(context, processes, slots, worldSettings, safeFiles, logging);
            var journal = new OperationJournalService(context, safeFiles);
            var deletion = new DeleteWorldService(context, processes, slots, identity, backups, safeFiles, journal, logging);
            var discovery = new WorldDiscoveryService(context.ServerPaths, context.StatePaths);
            var manager = new ServerManagerService(context, processes, new PalRestApiService(context, HttpClient),
                slots, worldSettings, new KeepAwakeService(), backups, identity, new WorldOptionService(slots, logging),
                new PalServerBuildService(context, safeFiles), journal, safeFiles, new PowerService(), logging);
            var registry = new SaveSlotRegistry { ActiveSlotId = 1 };
            for (int i = 0; i < 2; i++)
            {
                var slot = new SaveSlot { Id = i, Tag = $"测试{i}", ParkedFolder = $"Slot{i}", WorldGuid = Guid.NewGuid().ToString("N").ToUpperInvariant() };
                registry.Slots.Add(slot);
                var world = Directory.CreateDirectory(Path.Combine(slots.GetSlotPath(registry, i), slot.WorldGuid));
                foreach (var name in new[] { "Level.sav", "LevelMeta.sav" })
                    await File.WriteAllTextAsync(Path.Combine(world.FullName, name), "synthetic");
            }
            await slots.SaveAsync(registry);
            var vm = new SaveSelectorViewModel(slots, backups, worldSettings, deletion, manager);
            var selector = new SaveSelectorWindow(vm, worldSettings, slots, discovery, manager.Importer, manager, context.ServerPaths.ServerRoot, _ => Task.CompletedTask);
            return await selector.VerifyBindingAsync(registry);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Exercise WinUI initialization and bundled resources without loading any user state.
        if (Environment.GetCommandLineArgs() is [_, "--verify-package"])
        {
            var app = AppPaths.ForCurrentInstall();
            var expected = Path.Combine(Environment.CurrentDirectory, "Data");
            var portable = new PortableStateService(app).PortablePaths;
            var valid = PathSafety.PathsEqual(expected, portable.LocalStateRoot)
                && Resources["CompactPalButtonStyle"] is Style && ManagerDialogs.Notices().Length > 0
                && await VerifyPackageAsync();
            Environment.Exit(valid ? 0 : 1);
            return;
        }
        if (!_isPrimary)
        {
            _singleInstance.Dispose();
            Environment.Exit(0);
            return;
        }
        ServerSetupWindow? setup = null;
        DataLocationWindow? dataChoice = null;
        ServerPaths? selectedPaths = null;
        AppPaths? activeData = null;
        try
        {
            var safeFiles = new SafeFileService();
            var storage = new PortableStateService(AppPaths.ForCurrentInstall());
            var appPaths = await storage.ResolveAsync();
            if (appPaths is null)
            {
                dataChoice = new DataLocationWindow(storage);
                appPaths = await dataChoice.ChooseAsync();
                if (appPaths is null) return;
            }
            var automatic = dataChoice is null;
            activeData = appPaths;
            _diagnostics = appPaths;
            await storage.EnsureWritableAsync(appPaths);
            if (dataChoice is not null)
            {
                try
                {
                    if (dataChoice.Remember) await storage.RememberChoiceAsync(appPaths);
                    else storage.ForgetChoice();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    await new ContentDialog { XamlRoot = dataChoice.XamlRoot, Title = "已选用本次数据目录",
                        Content = DataLocationDialog.Line("无法更新目录偏好，请检查管理器所在目录的写入权限。"),
                        CloseButtonText = "继续" }.ShowAsync();
                }
                await DataLocationDialog.OfferOldCopyCleanupAsync(dataChoice.XamlRoot, storage, appPaths);
            }
            StartupDiagnosticsService.Write(appPaths);
            Task ShowDataLocationAsync(XamlRoot root) => DataLocationDialog.ShowAsync(root, storage, appPaths);
            var serverRegistry = new ServerRegistryService(appPaths, safeFiles);
            var serverState = new ServerStateService(appPaths, safeFiles);
            var firstRunSetup = new FirstRunServerSetupService(serverRegistry, serverState);
            var document = await serverRegistry.LoadAsync();
            var registered = document.Servers.FirstOrDefault(server => server.Id == document.SelectedServerId);
            var assessment = registered is null ? null : await serverState.AssessAsync(registered);
            var showSetup = Environment.GetCommandLineArgs().Skip(1).Any(arg => arg == "--setup");
            if (showSetup || assessment?.Kind != ServerStateKind.Ready || document.Servers.Count != 1)
            {
                setup = new ServerSetupWindow(appPaths, serverRegistry, serverState, firstRunSetup, ShowDataLocationAsync);
                var setupResult = setup.ShowAsync();
                dataChoice?.Close();
                dataChoice = null;
                registered = await setupResult;
                if (registered is null) return;
                var finalAssessment = await serverState.AssessAsync(registered);
                if (finalAssessment.Kind != ServerStateKind.Ready)
                    throw new InvalidOperationException(finalAssessment.Message);
            }
            if (automatic && storage.Inspect() != StateRootChoice.ExplicitChoiceRequired)
            {
                // Remember automatic first-time setup only once it has real state.
                try { await storage.RememberChoiceAsync(appPaths); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                { System.Diagnostics.Debug.WriteLine(error.Message); }
            }
            var context = new ServerRootService().CreateRegisteredContext(appPaths, registered!);
            selectedPaths = context.ServerPaths;
            StartupDiagnosticsService.Write(appPaths, registered);
            var logging = new LoggingService(context);
            var processes = new ServerProcessService(context, logging);
            var rest = new PalRestApiService(context, HttpClient);
            var slots = new SaveSlotService(context, processes, logging, safeFiles);
            var worldSettings = new WorldSettingsService(context, logging, safeFiles);
            var initialRegistry = await slots.LoadAsync();
            await worldSettings.InitializeAsync(initialRegistry);
            var identity = new WorldIdentityAuditService(context, slots, worldSettings);
            await identity.AuditOrThrowAsync(initialRegistry);
            var backups = new BackupService(context, processes, slots, worldSettings, safeFiles, logging);
            var roster = new PlayerRosterService(context, safeFiles);
            var keepAwake = new KeepAwakeService();
            var worldOptions = new WorldOptionService(slots, logging);
            var builds = new PalServerBuildService(context, safeFiles);
            var journal = new OperationJournalService(context, safeFiles);
            var deletion = new DeleteWorldService(context, processes, slots, identity, backups, safeFiles, journal, logging);
            var discovery = new WorldDiscoveryService(context.ServerPaths, context.StatePaths);
            var manager = new ServerManagerService(context, processes, rest, slots, worldSettings, keepAwake, backups, identity, worldOptions, builds, journal, safeFiles, new PowerService(), logging);
            SaveSelectorWindow? selector = null;
            StartupChoice? startupChoice = null;
            if (!processes.GetSnapshot().IsRunning)
            {
                var selectorViewModel = new SaveSelectorViewModel(slots, backups, worldSettings, deletion, manager);
                selector = new SaveSelectorWindow(selectorViewModel, worldSettings, slots, discovery, manager.Importer, manager, context.ServerPaths.ServerRoot, ShowDataLocationAsync);
                var selectorChoice = selector.ShowAsync();
                dataChoice?.Close();
                dataChoice = null;
                setup?.Dismiss(); // successor window is active before setup closes
                setup = null;
                startupChoice = await selectorChoice;
                if (startupChoice is null) return;

            }
            var viewModel = new MainViewModel(context, processes, rest, slots, backups, roster, manager, new SettingsService(context, safeFiles), worldSettings, keepAwake);
            MainWindow = new MainWindow(viewModel, worldSettings, manager, context.ServerPaths.ServerRoot, startupChoice, ShowDataLocationAsync);
            MainWindow.Activate();
            dataChoice?.Close();
            selector?.Dismiss();
            setup?.Dismiss();
        }
        catch (Exception exception)
        {
            LogFailure("Startup", exception);
            var window = new Window { Title = $"{ProductName} · v{Version}", SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop() };
            var panel = new StackPanel { Padding = new Thickness(32), Spacing = 12, Background = (Microsoft.UI.Xaml.Media.Brush)Resources["PalWindowTintBrush"] };
            panel.Children.Add(new TextBlock { Text = ProductName, FontSize = 14, Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["PalMutedTextBrush"] });
            panel.Children.Add(new TextBlock { Text = "管理器无法启动", FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = exception.Message, TextWrapping = TextWrapping.Wrap, MaxWidth = 640, Foreground = (Microsoft.UI.Xaml.Media.Brush)Resources["PalMutedTextBrush"] });
            if (activeData is { } data)
                panel.Children.Add(DataLocationDialog.Line($"本次数据目录：{data.LocalStateRoot}\n若管理数据缺失或无法写入，请先保留现有文件。不会改用另一份数据。", selectable: true));
            if (selectedPaths is { } paths)
            {
                var checkConfig = new Button { Content = "检查启动配置" };
                checkConfig.Click += async (_, _) =>
                {
                    if (!checkConfig.IsEnabled) return;
                    checkConfig.IsEnabled = false;
                    try { await ServerConfigurationDialog.ShowAsync(panel.XamlRoot, () => ServerConfigurationService.InspectSetupAsync(paths)); }
                    catch { checkConfig.Content = "无法检查配置，点击重试"; }
                    finally { checkConfig.IsEnabled = true; }
                };
                panel.Children.Add(checkConfig);
            }
            window.Content = panel;
            window.Activate();
            setup?.Dismiss();
            dataChoice?.Close();
        }
    }

}
