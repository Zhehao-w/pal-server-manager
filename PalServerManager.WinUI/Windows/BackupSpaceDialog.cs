using System.Diagnostics;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static HaoHaoTianTian.PalHR.Windows.DataLocationDialog;

namespace HaoHaoTianTian.PalHR.Windows;

internal static partial class SteamServerDialogs
{
    internal static async Task CheckStorageAsync(InfoBar warning, BackupService service)
    {
        try
        {
            await service.StartMaintenanceAsync();
            if (warning.XamlRoot is not null) await RefreshWarningAsync(warning, service);
        }
        catch (Exception error)
        {
            if (warning.XamlRoot is null) return;
            warning.Message = $"无法检查备份空间：{error.Message}";
            warning.IsOpen = true;
        }
    }

    private static async Task RefreshWarningAsync(InfoBar warning, BackupService service)
    {
        var message = await service.SpaceWarningAsync();
        if (warning.XamlRoot is null) return;
        warning.Message = message ?? "";
        warning.IsOpen = message != null;
    }

    internal static async Task BackupSpaceAsync(XamlRoot root, ServerManagerService manager, InfoBar warning, Func<int, Task> restored)
    {
        var service = manager.Backups;
        await service.StartMaintenanceAsync();
        var feedback = "";
        while (true)
        {
            var items = await service.StorageAsync();
            var policy = await service.GetRetentionAsync();
            var total = await service.StorageBytesAsync();
            var body = Body();
            var managed = items.Where(x => x.Entry.Kind != BackupKind.Native).ToList();
            double Usage(BackupKind type) => items.Where(x => x.Entry.Kind == type && x.ArchivedUid == null).Sum(x => x.Entry.SizeMb);
            var archived = managed.Where(x => x.ArchivedUid != null || x.Entry.Kind == BackupKind.DeletedWorld).Sum(x => x.Entry.SizeMb);
            var other = Math.Max(0, total / 1048576d - managed.Sum(x => x.Entry.SizeMb));
            body.Children.Add(Card($"管理器备份 {Space(total / 1048576d)}",
                $"更新前 {Space(Usage(BackupKind.PreUpdate))}    回档前 {Space(Usage(BackupKind.Protection))}\n" +
                $"删除及未登记 {Space(archived)}    其他及未识别 {Space(other)}\n" +
                $"游戏自动备份另计 {Space(Usage(BackupKind.Native))}（只读） · " + Disk("备份盘", service.BackupRoot)));
            var usage = new ProgressBar { Maximum = Math.Max(1, total / 1048576d), HorizontalAlignment = HorizontalAlignment.Stretch };
            var releasable = Line("");
            body.Children.Add(releasable);
            body.Children.Add(usage);
            var restore = Button("恢复已删除世界…");
            StoredBackup? recovery = null;
            if (feedback.Length > 0) body.Children.Add(Line(feedback));
            var dialog = Dialog(root, "备份空间", body, "删除所选…");
            dialog.SecondaryButtonText = "立即清理…";
            var worlds = items.Select(x => (x.SlotId, x.Tag)).Distinct().ToList();
            var kinds = items.DistinctBy(x => x.Entry.Kind).Select(x => x.Entry).ToList();
            var world = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            var kind = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            world.Items.Add("全部世界");
            kind.Items.Add("全部类型");
            foreach (var (id, tag) in worlds) world.Items.Add($"{id} · {tag} · {Space(items.Where(x => x.SlotId == id && x.Tag == tag).Sum(x => x.Entry.SizeMb))}");
            foreach (var entry in kinds) kind.Items.Add(entry.KindLabel);
            world.SelectedIndex = kind.SelectedIndex = 0;
            var filters = new Grid { ColumnSpacing = 8 };
            filters.ColumnDefinitions.Add(new ColumnDefinition());
            filters.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(kind, 1);
            filters.Children.Add(world);
            filters.Children.Add(kind);
            body.Children.Add(filters);
            var sort = new CheckBox { Content = "按大小降序排列" };
            body.Children.Add(sort);
            var list = new ListView { MaxHeight = Math.Clamp(root.Size.Height * .32, 112, 340), SelectionMode = ListViewSelectionMode.Multiple };
            body.Children.Add(list);
            var summary = Line("");
            body.Children.Add(summary);
            var open = Button("打开管理器备份目录");
            var select = Button("选中可清理快照");
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            actions.Children.Add(open);
            actions.Children.Add(select);
            body.Children.Add(actions);
            body.Children.Add(restore);
            restore.Click += (_, _) =>
            {
                if (Selected() is not [{ CanRestore: true } selected]) return;
                recovery = selected;
                dialog.Hide();
            };
            var estimate = Line("");
            body.Children.Add(estimate);
            List<StoredBackup> planned = [];
            List<StoredBackup> Selected() => list.SelectedItems.Cast<ListViewItem>().Select(row => (StoredBackup)row.Tag).ToList();
            void Update()
            {
                var selected = Selected();
                dialog.IsPrimaryButtonEnabled = selected.Count > 0 && selected.All(x => x.CanRemove);
                restore.Visibility = selected.Count == 1 && selected[0].CanRestore ? Visibility.Visible : Visibility.Collapsed;
                open.Content = selected.Count == 1 ? "打开所选目录" : "打开管理器备份目录";
                open.IsEnabled = selected.Count == 1 || Directory.Exists(service.BackupRoot);
                summary.Text = selected.Count == 0 ? $"共 {list.Items.Count} 份 · 游戏备份及已登记世界每类最新快照受保护" :
                    $"已选 {Size(selected)}" + (dialog.IsPrimaryButtonEnabled ? "" : " · 包含受保护项目");
            }
            void Refresh()
            {
                usage.Value = policy.Plan(managed, DateTimeOffset.Now).Sum(x => x.Entry.SizeMb);
                releasable.Text = $"自动清理已{(policy.Enabled ? "开启" : "关闭")} · 全部世界按规则可释放 {Space(usage.Value)}";
                list.Items.Clear();
                var visible = items.Where(x => (world.SelectedIndex <= 0 || worlds[world.SelectedIndex - 1] == (x.SlotId, x.Tag))
                    && (kind.SelectedIndex <= 0 || kinds[kind.SelectedIndex - 1].Kind == x.Entry.Kind)).ToList();
                var ordered = sort.IsChecked == true ? visible.OrderByDescending(x => x.Entry.SizeMb) : visible.OrderByDescending(x => x.Entry.CapturedAt);
                foreach (var item in ordered)
                    list.Items.Add(new ListViewItem { Tag = item, Content = Line($"{item.Tag} · {item.Entry.DisplayText}" + (item.CanRemove ? "" : item.Entry.Kind == BackupKind.Native ? " · 游戏管理，只读" :
                        !item.Entry.HasManagerManifest || item.ArchivedUid != null ? " · 无法验证，不可删除" : " · 已锁定，保留最新快照")) });
                planned = policy.Plan(visible, DateTimeOffset.Now);
                dialog.IsSecondaryButtonEnabled = select.IsEnabled = planned.Count > 0;
                estimate.Text = $"当前列表 {Size(visible)}\n按已保存规则可清理 {Size(planned)}，不含未登记世界的历史快照及删除恢复副本。";
                Update();
            }
            sort.Checked += (_, _) => Refresh();
            sort.Unchecked += (_, _) => Refresh();
            world.SelectionChanged += (_, _) => Refresh();
            kind.SelectionChanged += (_, _) => Refresh();
            list.SelectionChanged += (_, _) => Update();
            select.Click += (_, _) =>
            {
                list.SelectedItems.Clear();
                foreach (ListViewItem row in list.Items)
                    if (planned.Contains((StoredBackup)row.Tag)) list.SelectedItems.Add(row);
            };
            open.Click += (_, _) =>
            {
                try
                {
                    var selected = Selected();
                    var folder = selected.Count == 1 ? selected[0].Entry.Path : service.BackupRoot;
                    if (Directory.Exists(folder)) Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose();
                }
                catch (Exception ex) { summary.Text = ex.Message; }
            };
            body.Children.Add(RetentionEditor(policy, async value =>
            {
                await service.SetRetentionAsync(value);
                policy = value;
                Refresh();
            }));
            Refresh();
            var result = await dialog.ShowAsync();
            if (recovery is { } item)
            {
                if (!await ManagerDialogs.ConfirmAsync(root, "恢复已删除世界",
                    $"{item.Tag}\n{item.Entry.DisplayText}\n停服后恢复为非当前世界，保留原编号、独立设置和恢复副本。不会更换当前世界或覆盖全局配置。")) continue;
                WorldImportResult? imported = null;
                if (await ManagerDialogs.ShowProgressAsync(root, "验证并恢复世界", async (_, ct) =>
                {
                    imported = await Task.Run(() => service.RestoreDeletedAsync(item, manager.Importer, ct), ct);
                }))
                {
                    await restored(imported!.Slot.Id);
                    feedback = $"已恢复 {imported.Slot.Tag}，可在选档时启动。{imported.CleanupWarning}";
                }
                continue;
            }
            if (result == ContentDialogResult.None) return;
            var batch = result == ContentDialogResult.Primary ? Selected() : planned;
            if (batch.Count == 0) continue;
            var detail = string.Join("\n", batch.GroupBy(x => (x.Tag, x.Entry.KindLabel))
                .Select(g => $"{g.Key.Tag} · {g.Key.KindLabel} · {g.Count()} 份"));
            var risk = batch.Any(x => x.ArchivedUid is not null || x.Entry.Kind == BackupKind.DeletedWorld)
                ? "\n包含未登记世界的历史快照或删除恢复副本，可能永久失去该世界的最后一份存档。" : "";
            if (!await ManagerDialogs.ConfirmAsync(root, "永久删除备份", $"{detail}\n\n预计释放 {Size(batch)}。删除后无法恢复。{risk}")) continue;
            try
            {
                await service.RemoveBatchAsync(batch);
                feedback = $"已清理 {Size(batch)}";
                await RefreshWarningAsync(warning, service);
            }
            catch (Exception ex) { feedback = $"清理中止，列表已刷新。{ex.Message}"; }
        }
    }

    private static string Space(double mb) => mb >= 1024 ? $"{mb / 1024:N2} GB" : $"{mb:N1} MB";

    private static string Size(List<StoredBackup> items) => $"{items.Count} 份 · {items.Sum(x => x.Entry.SizeMb):N2} MB";

    private static Expander RetentionEditor(BackupRetention policy, Func<BackupRetention, Task> save)
    {
        var panel = Body();
        var enabled = new ToggleSwitch { Header = "自动清理", IsOn = policy.Enabled };
        panel.Children.Add(enabled);
        NumberBox Field(string name, int value, int max)
        {
            var field = new NumberBox { Header = name, Minimum = 1, Maximum = max, Value = value,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            panel.Children.Add(field);
            return field;
        }
        var updates = Field("每个世界保留更新前快照（份）", policy.Updates, 100);
        var rollbacks = Field("每个世界保留回档前快照（份）", policy.Rollbacks, 100);
        var days = Field("保留天数", policy.Days, 3650);
        panel.Children.Add(Line("超出数量或天数即可清理，每类至少留一份。启动时每天检查一次，新快照完成后检查同类。手动清理不受开关影响。"));
        var feedback = Line("");
        var apply = Button("保存规则");
        var reset = Button("恢复默认值");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(apply);
        row.Children.Add(reset);
        panel.Children.Add(row);
        panel.Children.Add(feedback);
        var section = new Expander { Content = panel, HorizontalAlignment = HorizontalAlignment.Stretch };
        void Title() => section.Header = $"清理设置 · 自动清理已{(policy.Enabled ? "开启" : "关闭")}";
        Title();
        reset.Click += (_, _) =>
        {
            var defaults = new BackupRetention();
            enabled.IsOn = defaults.Enabled;
            updates.Value = defaults.Updates;
            rollbacks.Value = defaults.Rollbacks;
            days.Value = defaults.Days;
            feedback.Text = "点击保存规则后生效。";
        };
        apply.Click += async (_, _) =>
        {
            apply.IsEnabled = false;
            try
            {
                if (new[] { updates.Value, rollbacks.Value, days.Value }.Any(x => !double.IsInteger(x)))
                    throw new InvalidOperationException("请填写整数。");
                var value = new BackupRetention(enabled.IsOn, (int)updates.Value, (int)rollbacks.Value, (int)days.Value);
                await save(value);
                policy = value;
                Title();
                feedback.Text = "规则已保存。";
            }
            catch (Exception ex) { feedback.Text = ex.Message; }
            finally { apply.IsEnabled = true; }
        };
        return section;
    }
}
