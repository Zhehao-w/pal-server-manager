using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaoHaoTianTian.PalHR.Models;
using HaoHaoTianTian.PalHR.Services;

namespace HaoHaoTianTian.PalHR.ViewModels;

public partial class SaveSelectorViewModel(SaveSlotService slots, BackupService backups, WorldSettingsService worldSettings, DeleteWorldService deletion, ServerManagerService manager) : ObservableObject
{
    private SaveSlotRegistry? _registry;
    public Func<Task<(string Tag, NewWorldSettingsMode Mode)?>>? NewWorldAsync { get; set; }
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }
    public Func<IReadOnlyList<BackupEntry>, Task<BackupEntry?>>? ChooseBackupAsync { get; set; }
    public Func<WorldSettingsEditorSession, Task<WorldSettingsEditorResult?>>? EditWorldSettingsAsync { get; set; }
    public event EventHandler<StartupChoice?>? Completed;

    public ObservableCollection<SaveSlotDisplay> Saves { get; } = [];
    [ObservableProperty] public partial SaveSlotDisplay? SelectedSave { get; set; }
    [ObservableProperty] public partial string EditTag { get; set; } = "";
    [ObservableProperty] public partial string SelectedSaveText { get; set; } = "未选择";
    [ObservableProperty] public partial string Feedback { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }

    public async Task InitializeAsync()
    {
        try { await ReloadAsync(); }
        catch (Exception exception)
        {
            App.LogFailure("SaveSelector.Load", exception);
            Feedback = $"读取存档失败：{exception.Message}";
        }
    }

    partial void OnSelectedSaveChanged(SaveSlotDisplay? value)
    {
        EditTag = "";
        Feedback = "";
        SelectedSaveText = value is null ? "未选择" : $"{value.Id} · {value.Tag}";
        NotifySelectionCommands();
    }

    private void NotifySelectionCommands()
    {
        RenameTagCommand.NotifyCanExecuteChanged();
        StartSelectedCommand.NotifyCanExecuteChanged();
        EditSelectedWorldSettingsCommand.NotifyCanExecuteChanged();
        DeleteWorldCommand.NotifyCanExecuteChanged();
        RollbackCommand.NotifyCanExecuteChanged();
    }

    partial void OnEditTagChanged(string value) => RenameTagCommand.NotifyCanExecuteChanged();

    partial void OnIsBusyChanged(bool value)
    {
        NotifySelectionCommands();
        CreateCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private bool CanRollback() => CanStartSelected() && SelectedSave!.Id == _registry?.ActiveSlotId;
    private bool CanRenameTag() =>
        !IsBusy && SelectedSave is not null && !string.IsNullOrWhiteSpace(EditTag) &&
        !string.Equals(EditTag.Trim(), SelectedSave.Tag, StringComparison.Ordinal);

    private bool CanStartSelected() => !IsBusy && SelectedSave is not null;
    private bool CanDeleteWorld() => !IsBusy && SelectedSave is not null && _registry is not null && SelectedSave.Id != _registry.ActiveSlotId;
    private bool CanRunStandaloneAction() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanDeleteWorld))]
    private async Task DeleteWorldAsync()
    {
        if (IsBusy || SelectedSave is null || ConfirmAsync is null) return;
        var selected = SelectedSave;
        if (!await ConfirmAsync("删除存档", $"编号：{selected.Id}\n标签：{selected.Tag}\n世界 UID：{selected.WorldUid}\n\n服务器必须已关闭，当前存档不能删除。管理器会先创建并验证可恢复的保护快照，再删除此停放存档。继续吗？")) return;
        IsBusy = true;
        try
        {
            var snapshot = await Task.Run(() => deletion.DeleteAsync(selected.Id, selected.WorldUid));
            await ReloadAsync();
            Feedback = $"存档 {selected.Id} 已删除，保护快照保留：{snapshot}";
        }
        catch (Exception exception) { Feedback = $"删除失败：{exception.Message}"; }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanStartSelected))]
    private async Task EditSelectedWorldSettingsAsync()
    {
        if (IsBusy || SelectedSave is null || _registry is null || EditWorldSettingsAsync is null) return;
        IsBusy = true;
        try
        {
            var slot = slots.GetSlot(_registry, SelectedSave.Id);
            var session = await worldSettings.LoadEditorSessionAsync(slot);
            var result = await EditWorldSettingsAsync(session);
            if (result is null) return;
            await manager.RunExclusiveAsync("保存世界设置", ct => worldSettings.SaveEditorResultAsync(slot, session, result, ct));
            Feedback = "世界设置已保存，将在此存档下次启动时生效。";
        }
        catch (Exception exception) { Feedback = $"世界设置操作失败：{exception.Message}"; }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanRenameTag))]
    private async Task RenameTagAsync()
    {
        if (IsBusy || SelectedSave is null) return;
        var selectedId = SelectedSave.Id;
        IsBusy = true;
        try
        {
            await manager.RunExclusiveAsync("修改存档标签", async ct =>
            {
                await slots.RenameTagAsync(selectedId, EditTag, ct);
                await ReloadAsync(selectedId);
                if (_registry is not null) await worldSettings.UpdateProfileTagAsync(slots.GetSlot(_registry, selectedId), ct);
            });
            EditTag = "";
            Feedback = "标签已更新";
        }
        catch (Exception exception) { Feedback = $"标签修改失败：{exception.Message}"; }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanStartSelected))]
    private void StartSelected()
    {
        if (!IsBusy && SelectedSave is not null) Completed?.Invoke(this, new StartupChoice(StartupMode.Existing, SelectedSave.Id));
    }

    [RelayCommand(CanExecute = nameof(CanRunStandaloneAction))]
    private async Task CreateAsync()
    {
        if (IsBusy || _registry is null || NewWorldAsync is null) return;
        IsBusy = true;
        try
        {
            if (await NewWorldAsync() is not { } choice) return;
            var tag = SaveSlotService.ValidateTag(choice.Tag);
            var settings = new NewWorldSettingsChoice(choice.Mode);
            if (choice.Mode == NewWorldSettingsMode.Custom)
            {
                if (EditWorldSettingsAsync is null || ConfirmAsync is null) return;
                var active = slots.GetSlot(_registry, _registry.ActiveSlotId);
                var session = await worldSettings.CreateDraftSessionAsync(choice.Mode, active, null);
                var result = await EditWorldSettingsAsync(session);
                if (result is null || !await ConfirmAsync("创建并启动", $"已配置「{tag}」。启动后将停放当前世界。")) return;
                settings = new NewWorldSettingsChoice(choice.Mode, result.ProfileValues, result.GlobalValues);
            }
            Completed?.Invoke(this, new StartupChoice(StartupMode.Create, Tag: tag, WorldSettings: settings));
        }
        catch (Exception exception) { Feedback = $"无法创建新存档：{exception.Message}"; }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanRollback))]
    private async Task RollbackAsync()
    {
        if (!CanRollback() || _registry is null || ChooseBackupAsync is null) return;
        IsBusy = true;
        try
        {
            var available = await backups.ListAsync(_registry);
            var choice = await ChooseBackupAsync(available);
            if (choice is not null) Completed?.Invoke(this, new StartupChoice(StartupMode.Rollback, _registry.ActiveSlotId, Backup: choice));
        }
        catch (Exception exception) { Feedback = $"读取备份失败：{exception.Message}"; }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanRunStandaloneAction))]
    private void Cancel()
    {
        if (!IsBusy) Completed?.Invoke(this, null);
    }

    private async Task ReloadAsync(int? selectId = null)
    {
        _registry = await slots.LoadAsync();
        var displays = await slots.GetDisplaysAsync(_registry);
        var targetId = selectId ?? _registry.ActiveSlotId;
        Saves.Clear();
        foreach (var display in displays) Saves.Add(display);
        SelectedSave = Saves.FirstOrDefault(save => save.Id == targetId) ?? Saves.FirstOrDefault();
    }

    public Task RefreshSavesAsync(int? selectId = null) => ReloadAsync(selectId);
}
