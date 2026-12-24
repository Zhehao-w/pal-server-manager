using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed class WorldOptionService(SaveSlotService slots, LoggingService log)
{
    internal static readonly string[] FileNames = ["WorldOption.sav", "WorldOptions.sav"];

    public IReadOnlyList<WorldOptionConflict> Detect(SaveSlotRegistry registry, int slotId)
    {
        var slot = slots.GetSlot(registry, slotId);
        var world = Path.Combine(slots.GetSlotPath(registry, slotId), slot.WorldGuid);
        var result = new List<WorldOptionConflict>();
        foreach (var name in FileNames)
        {
            var path = PathSafety.RequireInside(world, Path.Combine(world, name));
            if (!File.Exists(path)) continue;
            var info = new FileInfo(path);
            var conflict = new WorldOptionConflict(slot.WorldGuid, path, info.Length, info.LastWriteTimeUtc);
            result.Add(conflict);
        }
        return result;
    }

    public async Task<string> BackupAndDisableAsync(WorldOptionConflict conflict, CancellationToken cancellationToken = default)
    {
        var disabled = Disable(conflict);
        await LogDisabledAsync(conflict, disabled, cancellationToken);
        return disabled;
    }

    public static string DisabledPath(WorldOptionConflict conflict) =>
        conflict.FilePath + $".disabled-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";

    public string Disable(WorldOptionConflict conflict) => Disable(conflict, DisabledPath(conflict));

    internal static string Disable(WorldOptionConflict conflict, string disabled)
    {
        if (!File.Exists(conflict.FilePath)) throw new FileNotFoundException("WorldOption 文件已经不存在。", conflict.FilePath);
        var file = new FileInfo(conflict.FilePath);
        if (file.Length != conflict.Length || file.LastWriteTimeUtc != conflict.LastWriteTimeUtc)
            throw new IOException("WorldOption 文件已变化，请重新启动。");
        File.Move(conflict.FilePath, disabled);
        return disabled;
    }

    public Task LogDisabledAsync(WorldOptionConflict conflict, string disabledPath,
        CancellationToken cancellationToken = default) =>
        log.WriteAsync($"World-local options file was backed up and disabled: {conflict.FilePath} -> {disabledPath}", cancellationToken);
}
