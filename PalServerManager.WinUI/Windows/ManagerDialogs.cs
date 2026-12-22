using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HaoHaoTianTian.PalHR.Windows;

internal enum RestoreMode { Restore, Start, Restart }

internal static class ManagerDialogs
{
    internal static string Notices()
    {
        static string Read(string name)
        {
            using var stream = typeof(ManagerDialogs).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidDataException($"缺少许可文件 {name}");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        return Read("LICENSE") + "\n\n" + Read("ASSETS.md");
    }

    internal static async Task ShowAboutAsync(XamlRoot root)
    {
        var text = Note(Notices());
        text.IsTextSelectionEnabled = true;
        await new ContentDialog
        {
            XamlRoot = root, Title = $"{App.ProductName} v{App.Version}", CloseButtonText = "关闭",
            Content = new ScrollViewer { Content = text, MaxHeight = Math.Clamp(root.Size.Height - 210, 120, 480) }
        }.ShowAsync();
    }

    internal static bool CopyText(string text)
    {
        try
        {
            var data = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(text);
            global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            return true;
        }
        catch { return false; }
    }

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 };

    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = title, Content = Note(message),
            PrimaryButtonText = title, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public static async Task<BackupEntry?> ChooseBackupAsync(XamlRoot root, string world,
        IReadOnlyList<BackupEntry> backups, RestoreMode mode)
    {
        if (backups.Count == 0)
        {
            await new ContentDialog { XamlRoot = root, Title = "没有可用备份",
                Content = Note($"存档「{world}」暂无完整备份。"), CloseButtonText = "知道了" }.ShowAsync();
            return null;
        }
        var list = new ListView
        {
            ItemsSource = backups, DisplayMemberPath = nameof(BackupEntry.DisplayText),
            SelectionMode = ListViewSelectionMode.Single, MaxHeight = Math.Min(320, root.Size.Height * 0.4)
        };
        var settings = new CheckBox { Content = "同时恢复快照中的世界设置", IsEnabled = false };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(Note(mode == RestoreMode.Restart
            ? "将先保存并正常关服，创建保护快照后回档，再启动同一世界。"
            : "回档前会创建保护快照。默认保留当前世界设置。"));
        content.Children.Add(list);
        content.Children.Add(settings);
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = $"回档 · {world}", Content = content,
            PrimaryButtonText = mode switch
            {
                RestoreMode.Restart => "保存、回档并重启",
                RestoreMode.Start => "回档并启动",
                _ => "恢复此备份"
            },
            IsPrimaryButtonEnabled = false, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        list.SelectionChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = list.SelectedItem is BackupEntry;
            settings.IsEnabled = list.SelectedItem is BackupEntry { HasManagerManifest: true };
            settings.IsChecked = false;
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || list.SelectedItem is not BackupEntry selected) return null;
        return selected with { RestoreWorldSettings = settings.IsEnabled && settings.IsChecked == true };
    }

    public static async Task<(string Tag, NewWorldSettingsMode Mode)?> NewWorldAsync(XamlRoot root)
    {
        var tag = new TextBox { Header = "存档标签", PlaceholderText = "例如：周末联机", MaxLength = 40 };
        var source = new ComboBox
        {
            Header = "世界设置", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "复制当前世界设置", "游戏默认设置", "自定义设置…" }, SelectedIndex = 0
        };
        var hint = Note("标签仅用于区分存档，不会更改游戏内名称。");
        var form = new StackPanel { Spacing = 14, Children = { tag, source, hint } };
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = "新建世界", Content = form, IsPrimaryButtonEnabled = false,
            PrimaryButtonText = "创建并启动", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        source.SelectionChanged += (_, _) => dialog.PrimaryButtonText = source.SelectedIndex == 2 ? "下一步" : "创建并启动";
        tag.TextChanged += (_, _) =>
        {
            try
            {
                SaveSlotService.ValidateTag(tag.Text);
                hint.Text = "创建后会停放当前存档，启动新世界。";
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (InvalidOperationException error) { hint.Text = error.Message; dialog.IsPrimaryButtonEnabled = false; }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        return (tag.Text.Trim(), source.SelectedIndex switch
        {
            1 => NewWorldSettingsMode.GameDefaults, 2 => NewWorldSettingsMode.Custom, _ => NewWorldSettingsMode.CopyCurrent
        });
    }
    internal static async Task<bool> ShowProgressAsync(XamlRoot root, string title, Func<IProgress<string>, CancellationToken, Task> action,
        string failureHint = "")
    {
        using var cancel = new CancellationTokenSource();
        var status = DataLocationDialog.Line("正在准备…");
        var panel = new StackPanel { Spacing = 12, MaxWidth = 520 };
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

}
