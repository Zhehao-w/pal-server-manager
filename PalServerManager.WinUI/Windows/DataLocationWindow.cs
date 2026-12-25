using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace HaoHaoTianTian.PalHR.Windows;

internal sealed class DataLocationWindow : Window
{
    private readonly TaskCompletionSource<AppPaths?> _choice = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CheckBox _remember = new() { Content = "记住此次选择", IsChecked = true };
    public bool Remember => _remember.IsChecked == true;
    public XamlRoot XamlRoot => ((FrameworkElement)Content).XamlRoot;

    internal DataLocationWindow(PortableStateService storage)
    {
        Title = $"{App.ProductName} · 选择数据目录";
        SystemBackdrop = new MicaBackdrop();
        var id = Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(this));
        WindowPlacement.CenterOnPrimaryDisplay(AppWindow.GetFromWindowId(id), id, 640, 510);
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "选择管理器数据", FontSize = 23,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var both = storage.Inspect() == StateRootChoice.ExplicitChoiceRequired;
        panel.Children.Add(DataLocationDialog.Line(both
            ? "发现两份管理器数据。请选择要使用的一份，两份数据不会合并。"
            : "上次的数据目录缺失或无法确认。请退出并恢复原目录，或明确选择下方目录继续，旧副本可能已过期。"));
        panel.Children.Add(_remember);
        panel.Children.Add(Choice("便携数据", storage.PortablePaths));
        panel.Children.Add(Choice("旧版 AppData 数据", storage.LegacyPaths));
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = (Brush)Application.Current.Resources["PalWindowTintBrush"] };
        Closed += (_, _) => _choice.TrySetResult(null);

        Border Choice(string title, AppPaths paths)
        {
            var available = PortableStateService.HasState(paths);
            var button = new Button { Content = available ? "使用" + title : "新建便携数据",
                IsEnabled = available || (paths == storage.PortablePaths && !PortableStateService.HasState(storage.LegacyPaths)) };
            button.Click += (_, _) => _choice.TrySetResult(paths);
            var card = new StackPanel { Padding = new Thickness(14), Spacing = 8 };
            card.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            card.Children.Add(DataLocationDialog.Line(paths.LocalStateRoot, selectable: true));
            var summary = DataLocationDialog.Line("正在读取…");
            card.Children.Add(summary);
            summary.Loaded += async (_, _) =>
            {
                try { summary.Text = await storage.DescribeAsync(paths); }
                catch { summary.Text = "无法读取登记信息，请检查此目录。"; }
            };
            if (button.IsEnabled) card.Children.Add(button);
            return new Border { Style = (Style)Application.Current.Resources["GroupedSurfaceStyle"], Child = card };
        }
    }

    internal Task<AppPaths?> ChooseAsync() { Activate(); return _choice.Task; }
}

internal static class DataLocationDialog
{
    internal static async Task ShowAsync(XamlRoot root, PortableStateService storage, AppPaths active)
    {
        var legacyActive = active == storage.LegacyPaths;
        var panel = new StackPanel { Spacing = 10, MaxWidth = 520 };
        panel.Children.Add(Line(legacyActive ? "本次正在使用旧版 AppData 数据。" : "本次正在使用便携数据。"));
        panel.Children.Add(Line(active.LocalStateRoot, selectable: true));
        var both = storage.Inspect() == StateRootChoice.ExplicitChoiceRequired;
        var canMigrate = legacyActive && !both && PortableStateService.HasState(active);
        if (canMigrate)
        {
            panel.Children.Add(Line("正常关闭所有已登记的 PalServer 后，可以把设置档、日志和历史备份复制到下方目录。迁移会保留旧副本，完成后可重启管理器切换目录。"));
            panel.Children.Add(Line(storage.PortablePaths.LocalStateRoot, selectable: true));
        }
        else if (legacyActive)
        {
            panel.Children.Add(Line("已存在另一份便携数据。要切换目录，请先取消记忆，再重开管理器。"));
        }
        else
        {
            panel.Children.Add(Line("换电脑时，关闭 PalServer 和管理器后，复制整个管理器目录（包含 Data）和整个 PalServer 目录。"));
        }

        if (both)
        {
            var feedback = Line("");
            var reset = new Button { Content = "下次重新选择数据目录" };
            reset.Click += (_, _) =>
            {
                try { storage.ForgetChoice(); feedback.Text = "重开管理器后会重新询问。本次数据目录不变。"; }
                catch (Exception error) { feedback.Text = $"无法取消记忆：{error.Message}"; }
            };
            panel.Children.Add(reset);
            panel.Children.Add(feedback);
        }

        var dialog = new ContentDialog { XamlRoot = root, Title = "数据位置", Content = panel,
            PrimaryButtonText = canMigrate ? "迁移到便携目录" : "",
            SecondaryButtonText = !legacyActive && storage.CanOfferLegacyDeletion ? "验证旧副本…" : "",
            CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Close };
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.Secondary)
        {
            await OfferOldCopyCleanupAsync(root, storage, active, verifyImmediately: true);
            return;
        }
        if (choice != ContentDialogResult.Primary) return;

        var progress = new ContentDialog { XamlRoot = root, Title = "正在迁移并校验数据",
            Content = new StackPanel { Spacing = 12, Children =
            {
                new ProgressRing { IsActive = true, HorizontalAlignment = HorizontalAlignment.Left },
                Line("历史备份较大时可能需要几分钟。旧目录会保留。")
            } } };
        var progressTask = progress.ShowAsync();
        string result;
        var migrated = false;
        try
        {
            await Task.Run(() => storage.MigrateAsync());
            migrated = true;
            result = "已复制并校验便携数据，旧目录仍保留。建议立即重启管理器。继续使用旧目录产生的改动不会同步到便携副本。";
        }
        catch (Exception error) { result = $"迁移未完成，仍使用旧目录：{error.Message}"; }
        finally { progress.Hide(); await progressTask; }
        var finish = new ContentDialog { XamlRoot = root, Title = "迁移结果", Content = Line(result),
            PrimaryButtonText = migrated ? "重启并使用便携数据" : "", CloseButtonText = migrated ? "稍后重启" : "关闭" };
        if (await finish.ShowAsync() == ContentDialogResult.Primary)
        {
            await storage.EnsureWritableAsync(storage.PortablePaths);
            await storage.RememberChoiceAsync(storage.PortablePaths);
            await RestartAsync(root, "");
        }
    }

    internal static async Task OpenSetupAsync(XamlRoot root, bool scheduled = false, string action = "")
    {
        var warning = scheduled ? "当前预约将取消。" : "";
        if (await ManagerDialogs.ConfirmAsync(root, "重启管理器并进入设置",
            $"可以重新定位或接入服务器。仅重启管理器，不会关闭 PalServer。{warning}"))
            await RestartAsync(root, "--setup" + action);
    }

    private static async Task RestartAsync(XamlRoot root, string args)
    {
        // A successful restart exits this process without returning.
        try { Microsoft.Windows.AppLifecycle.AppInstance.Restart(args); }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.Message); }
        await new ContentDialog { XamlRoot = root, Title = "无法自动重启",
            Content = Line(args == "" ? "请手动重开管理器以使用便携数据。" : "请关闭管理器并使用 --setup 参数启动。"),
            CloseButtonText = "关闭" }.ShowAsync();
    }

    // Only invoked for the explicitly selected portable root, before its first
    // startup log/operation changes the verified copy.
    internal static async Task OfferOldCopyCleanupAsync(XamlRoot root, PortableStateService storage, AppPaths active, bool verifyImmediately = false)
    {
        if (active != storage.PortablePaths || !storage.CanOfferLegacyDeletion) return;
        var path = storage.LegacyPaths.LocalStateRoot;
        if (!verifyImmediately)
        {
            var panel = new StackPanel { Spacing = 10, MaxWidth = 520 };
            panel.Children.Add(Line("已选择便携数据。旧目录可以继续保留；只有确认它仍与迁移记录一致时才可清理。"));
            panel.Children.Add(Line(path, selectable: true));
            var dialog = new ContentDialog { XamlRoot = root, Title = "保留还是清理旧副本？", Content = panel,
                SecondaryButtonText = "验证旧副本…", CloseButtonText = "保留并继续", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() != ContentDialogResult.Secondary) return;
        }
        var check = new ContentDialog { XamlRoot = root, Title = "正在校验两份数据",
            Content = new ProgressRing { IsActive = true } };
        var checkTask = check.ShowAsync();
        Exception? failure = null;
        try { await Task.Run(() => storage.VerifyLegacyDeletionAsync(active)); }
        catch (Exception error) { failure = error; }
        finally { check.Hide(); await checkTask; }
        if (failure is not null)
        {
            await new ContentDialog { XamlRoot = root, Title = "已保留旧目录",
                Content = Line($"{failure.Message}\n\n新旧两份仍保留。请先核对便携设置和备份，不确定时继续保留；若服务器仍在运行，请关服后重试。"), CloseButtonText = "继续" }.ShowAsync();
            return;
        }
        if (!await ManagerDialogs.ConfirmAsync(root, "永久删除旧 AppData 副本",
            $"仅删除下列旧目录，包括里面的设置、日志和历史备份；不会删除当前 Data 或 PalServer 存档。\n\n{path}\n\n确定永久删除？")) return;

        var progress = new ContentDialog { XamlRoot = root, Title = "正在复核旧副本",
            Content = new ProgressRing { IsActive = true } };
        var progressTask = progress.ShowAsync();
        string result;
        try { await Task.Run(() => storage.DeleteVerifiedLegacyAsync(active)); result = "旧目录已删除。当前便携数据保持不变。"; }
        catch (Exception error) { result = $"未能完成清理：{error.Message}"; }
        finally { progress.Hide(); await progressTask; }
        await new ContentDialog { XamlRoot = root, Title = "清理结果", Content = Line(result), CloseButtonText = "继续" }.ShowAsync();
    }

    internal static TextBlock Line(string text, bool selectable = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = selectable, FontSize = 13
    };
}
