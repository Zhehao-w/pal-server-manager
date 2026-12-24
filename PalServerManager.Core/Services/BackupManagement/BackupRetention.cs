using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed record BackupRetention(bool Enabled = true, int Updates = 3, int Rollbacks = 3, int Days = 90)
{
    internal void Validate()
    {
        if (Updates is < 1 or > 100 || Rollbacks is < 1 or > 100 || Days is < 1 or > 3650)
            throw new InvalidDataException("快照数量应为 1–100 份，保留时间应为 1–3650 天。");
    }

    public List<StoredBackup> Plan(IEnumerable<StoredBackup> items, DateTimeOffset now)
    {
        Validate();
        return items.Where(x => x.ArchivedUid is null && x.Entry.Kind is (BackupKind.PreUpdate or BackupKind.Protection))
            .GroupBy(x => (x.SlotId, x.Entry.Kind))
            .SelectMany(group => group.OrderByDescending(x => x.Entry.CapturedAt)
                .Where((item, index) => index > 0 && item.CanRemove &&
                    (index >= (group.Key.Kind == BackupKind.PreUpdate ? Updates : Rollbacks) ||
                     item.Entry.CapturedAt < now.AddDays(-Days))))
            .ToList();
    }
}

public sealed partial class BackupService
{
    private string RetentionPath => Path.Combine(context.StatePaths.StateRoot, "BackupRetention.json");
    internal sealed record RetentionState(BackupRetention Policy, DateOnly? LastCheck);
    private readonly SemaphoreSlim cleanupGate = new(1, 1);

    private async Task<RetentionState> ReadRetentionAsync()
    {
        PathSafety.RejectReparse(RetentionPath);
        if (!File.Exists(RetentionPath)) return new(new(), null);
        var state = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(RetentionPath), ManagerJson.Default.RetentionState);
        if (state?.Policy is null) throw new InvalidDataException("备份清理设置无效，已暂停清理。");
        state.Policy.Validate();
        return state;
    }

    public async Task<BackupRetention> GetRetentionAsync() => (await ReadRetentionAsync()).Policy;

    public async Task SetRetentionAsync(BackupRetention policy)
    {
        policy.Validate();
        await cleanupGate.WaitAsync();
        try
        {
            var state = await ReadRetentionAsync();
            await files.WriteJsonAsync(RetentionPath, state with { Policy = policy });
        }
        finally { cleanupGate.Release(); }
    }

    private Task? _startupMaintenance;
    public bool IsMaintaining => _startupMaintenance is { IsCompleted: false };

    public Task StartMaintenanceAsync()
    {
        lock (_sizeLock) return _startupMaintenance ??= CheckRetentionOnStartupAsync();
    }

    internal Task CheckRetentionOnStartupAsync() =>
        ServerOperations.For(context).MaintainAsync(() => MaintainAsync(null, null));

    private async Task MaintainAsync(int? slotId, string? createdPath)
    {
        await cleanupGate.WaitAsync();
        try
        {
            var state = await ReadRetentionAsync();
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (!state.Policy.Enabled || (slotId is null && state.LastCheck == today)) return;
            RequireCleanupAllowed();
            var registry = await slots.LoadAsync();
            if (slotId is null)
                await files.WriteJsonAsync(RetentionPath, state with { LastCheck = today });
            foreach (var slot in registry.Slots.Where(s => slotId is null || s.Id == slotId))
            {
                var entries = await ListWorldAsync(registry, slot.Id, default, includeNative: false);
                var created = entries.FirstOrDefault(x => x.Path == createdPath);
                // A clock change or copied future-dated folder must never evict the snapshot just published.
                if (createdPath != null && (created == null || entries.First(x => x.Kind == created.Kind) != created)) continue;
                var candidates = state.Policy.Plan(Describe(slot, entries), DateTimeOffset.Now);
                foreach (var group in candidates.Where(x => created == null || x.Entry.Kind == created.Kind).GroupBy(x => x.Entry.Kind))
                {
                    try { await RemoveVerifiedAsync(registry, group.ToArray(), automatic: true); }
                    catch (Exception ex) { await log.WriteAsync($"Skipped cleanup of {slot.WorldGuid} {group.Key}: {ex.Message}"); }
                }
            }
        }
        catch (Exception ex) { await log.WriteAsync($"Backup maintenance skipped: {ex.Message}"); }
        finally { cleanupGate.Release(); }
    }

    public async Task<string?> SpaceWarningAsync()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(BackupRoot)!);
            var free = drive.AvailableFreeSpace / 1073741824d;
            var total = await RecentStorageBytesAsync() / 1073741824d;
            return total >= 10 || free < 5 ? $"备份占用 {total:N1} GB，磁盘剩余 {free:N1} GB。建议检查备份空间。" : null;
        }
        catch (Exception ex) { await log.WriteAsync($"Cannot measure backup storage: {ex.Message}"); return "无法统计备份空间，请检查目录权限。"; }
    }
}
