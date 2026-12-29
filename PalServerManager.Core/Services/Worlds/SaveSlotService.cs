using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed partial class SaveSlotService(PalContext context, ServerProcessService processes, LoggingService log, SafeFileService files)
{
    public async Task<SaveSlotRegistry> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(context.StatePaths.RegistryPath))
            throw new InvalidOperationException("管理状态缺少 SaveSlots.json；请先从服务器设置中接入现有世界，不能自动重建登记。");
        try
        {
            var bytes = await File.ReadAllBytesAsync(context.StatePaths.RegistryPath, cancellationToken);
            var registry = JsonSerializer.Deserialize(bytes, ManagerJson.Default.SaveSlotRegistry)
                ?? throw new InvalidOperationException("SaveSlots.json 为空。");
            registry.Revision = bytes;
            ValidateRegistry(registry);
            return registry;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new InvalidOperationException($"SaveSlots.json 无效：{exception.Message}", exception);
        }
    }

    internal void RequireRevision(byte[] expected)
    {
        if (!expected.AsSpan().SequenceEqual(File.ReadAllBytes(context.StatePaths.RegistryPath)))
            throw new InvalidOperationException("存档登记已由其他程序修改，请刷新后重新操作。");
    }

    public async Task SaveAsync(SaveSlotRegistry registry, CancellationToken cancellationToken = default, Action? beforeCommit = null)
    {
        ValidateRegistry(registry);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(registry, ManagerJson.Default.SaveSlotRegistry);
        var expected = registry.Revision;
        await files.WriteBytesAsync(context.StatePaths.RegistryPath, bytes, keepPrevious: true,
            cancellationToken: cancellationToken, beforeCommit: () =>
            {
                beforeCommit?.Invoke();
                if (expected != null) RequireRevision(expected);
            });
        registry.Revision = bytes;
    }

    public async Task<long> WorldBytesAsync(int id, string expectedUid, CancellationToken ct = default)
    {
        var registry = await LoadAsync(ct);
        var slot = GetSlot(registry, id);
        if (slot.WorldGuid != expectedUid) throw new InvalidOperationException("存档已变更，请刷新。");
        var folder = PathSafety.RequireInside(context.ServerPaths.SaveRoot, Path.Combine(GetSlotPath(registry, id), slot.WorldGuid));
        return await Task.Run(() => FileTreeService.DirectoryBytes(folder, ct), ct);
    }

    public async Task<IReadOnlyList<SaveSlotDisplay>> GetDisplaysAsync(SaveSlotRegistry registry, CancellationToken cancellationToken = default)
    {
        var history = await new PalServerBuildService(context, files).LoadAsync(cancellationToken);
        return await Task.Run(() => registry.Slots.OrderBy(slot => slot.Id).Select(slot =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = GetSlotPath(registry, slot.Id);
            var world = Path.Combine(path, slot.WorldGuid);
            if (WorldDiscoveryService.InvalidSaveFile(world) is { } invalid)
                return new SaveSlotDisplay(slot.Id, slot.Tag, "不完整", slot.WorldGuid, "-", "-", $"{invalid} 无效");
            var level = new FileInfo(Path.Combine(world, "Level.sav"));
            var playersPath = Path.Combine(world, "Players");
            var playerCount = Directory.Exists(playersPath) ? Directory.EnumerateFiles(playersPath, "*.sav").Count(file => !Path.GetFileName(file).EndsWith("_dps.sav", StringComparison.OrdinalIgnoreCase)) : 0;
            return new SaveSlotDisplay(slot.Id, slot.Tag, slot.Id == registry.ActiveSlotId ? "当前" : "待选", slot.WorldGuid, $"{level.Length / (1024d * 1024d):N2} MB", playerCount.ToString(CultureInfo.InvariantCulture), level.LastWriteTime.ToString("yyyy-MM-dd HH:mm"))
            {
                LastVersion = history.Worlds.GetValueOrDefault(slot.WorldGuid)?.GameVersion ?? "版本未记录"
            };
        }).ToArray(), cancellationToken);
    }

    public SaveSlot GetSlot(SaveSlotRegistry registry, int slotId) =>
        registry.Slots.FirstOrDefault(slot => slot.Id == slotId) ?? throw new InvalidOperationException($"存档 {slotId} 未登记。 ");

    public string GetSlotPath(SaveSlotRegistry registry, int slotId)
    {
        var slot = GetSlot(registry, slotId);
        return slotId == registry.ActiveSlotId ? context.ServerPaths.ActivePath : Path.Combine(context.ServerPaths.SaveRoot, slot.ParkedFolder);
    }

    public async Task RenameTagAsync(int slotId, string tag, CancellationToken cancellationToken = default)
    {
        if (processes.GetSnapshot().IsRunning) throw new InvalidOperationException("修改标签前必须先关闭服务器。 ");
        var newTag = ValidateTag(tag);
        var registry = await LoadAsync(cancellationToken);
        var slot = GetSlot(registry, slotId);
        var oldTag = slot.Tag;
        var oldParked = slot.ParkedFolder;
        var newParked = NewParkedFolderName(slotId, newTag);
        var oldPath = PathSafety.RequireInside(context.ServerPaths.SaveRoot, Path.Combine(context.ServerPaths.SaveRoot, oldParked));
        var newPath = PathSafety.RequireInside(context.ServerPaths.SaveRoot, Path.Combine(context.ServerPaths.SaveRoot, newParked));
        var parkedNameChanged = !string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase);
        var moved = false;

        if (parkedNameChanged && (Directory.Exists(newPath) || File.Exists(newPath)))
            throw new IOException($"新标签与已有文件夹冲突：{newPath}");

        if (slotId != registry.ActiveSlotId && parkedNameChanged)
        {
            if (!Directory.Exists(oldPath)) throw new DirectoryNotFoundException($"找不到停放存档：{oldPath}");
            await Task.Run(() => Directory.Move(oldPath, newPath), cancellationToken);
            moved = true;
        }

        try
        {
            slot.Tag = newTag;
            slot.ParkedFolder = newParked;
            await SaveAsync(registry, cancellationToken);
        }
        catch
        {
            slot.Tag = oldTag;
            slot.ParkedFolder = oldParked;
            if (moved && Directory.Exists(newPath) && !Directory.Exists(oldPath)) Directory.Move(newPath, oldPath);
            throw;
        }
        await log.WriteAsync($"Save {slotId} label changed from \"{oldTag}\" to \"{newTag}\".", cancellationToken);
    }

    public async Task<SaveSlotRegistry> SwitchAsync(SaveSlotRegistry registry, int targetSlotId, CancellationToken cancellationToken = default)
    {
        if (processes.GetSnapshot().IsRunning) throw new InvalidOperationException("切换存档前必须先关闭服务器。 ");
        if (registry.Revision is { } revision) RequireRevision(revision);
        var currentId = registry.ActiveSlotId;
        var target = GetSlot(registry, targetSlotId);
        ValidateSlot(registry, targetSlotId);
        if (currentId == targetSlotId)
        {
            await SetWorldGuidAsync(target.WorldGuid, cancellationToken);
            await log.WriteAsync($"Save {targetSlotId} is already active; DedicatedServerName was verified.", cancellationToken);
            return registry;
        }

        ValidateSlot(registry, currentId);
        var current = GetSlot(registry, currentId);
        var targetPath = PathSafety.RequireInside(context.ServerPaths.SaveRoot, GetSlotPath(registry, targetSlotId));
        var currentParked = PathSafety.RequireInside(context.ServerPaths.SaveRoot, Path.Combine(context.ServerPaths.SaveRoot, current.ParkedFolder));
        var temporary = PathSafety.RequireInside(context.ServerPaths.SaveRoot, Path.Combine(context.ServerPaths.SaveRoot, $".pal-switch-{Guid.NewGuid():N}"));
        if (Directory.Exists(currentParked)) throw new IOException($"无法停放当前存档，目标已存在：{currentParked}");

        await log.WriteAsync($"Switching from save {currentId} to save {targetSlotId}...", cancellationToken);
        await Task.Run(() =>
        {
            Directory.Move(context.ServerPaths.ActivePath, temporary);
            try
            {
                Directory.Move(targetPath, context.ServerPaths.ActivePath);
                Directory.Move(temporary, currentParked);
            }
            catch
            {
                if (Directory.Exists(temporary) && !Directory.Exists(context.ServerPaths.ActivePath)) Directory.Move(temporary, context.ServerPaths.ActivePath);
                else if (Directory.Exists(temporary) && Directory.Exists(context.ServerPaths.ActivePath) && !Directory.Exists(targetPath))
                {
                    Directory.Move(context.ServerPaths.ActivePath, targetPath);
                    Directory.Move(temporary, context.ServerPaths.ActivePath);
                }
                throw;
            }
        }, cancellationToken);

        try
        {
            await SetWorldGuidAsync(target.WorldGuid, cancellationToken);
            registry.ActiveSlotId = targetSlotId;
            await SaveAsync(registry, cancellationToken);
        }
        catch
        {
            registry.ActiveSlotId = currentId;
            await Task.Run(() =>
            {
                Directory.Move(context.ServerPaths.ActivePath, temporary);
                Directory.Move(currentParked, context.ServerPaths.ActivePath);
                Directory.Move(temporary, targetPath);
            }, CancellationToken.None);
            await SetWorldGuidAsync(current.WorldGuid, CancellationToken.None);
            throw;
        }
        await log.WriteAsync($"Save {targetSlotId} is now active.", cancellationToken);
        return registry;
    }

    public Task<string> GetWorldGuidAsync(CancellationToken cancellationToken = default) =>
        ReadWorldGuidAsync(context.ServerPaths, cancellationToken);

    internal static async Task<string> ReadWorldGuidAsync(ServerPaths paths, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(paths.UserSettingsPath, cancellationToken);
        return ValidateWorldGuid(UniqueEntry(content).Value.Trim());
    }

    private static Group UniqueEntry(string content)
    {
        var match = DedicatedServerNameRegex().Match(content);
        if (!match.Success || match.NextMatch().Success)
            throw new InvalidOperationException("GameUserSettings.ini 中 DedicatedServerName 缺失或重复。");
        return match.Groups[1];
    }

    public Task SetWorldGuidAsync(string worldGuid, CancellationToken cancellationToken = default) =>
        WriteGuidAsync(ValidateWorldGuid(worldGuid), cancellationToken);

    public Task ClearWorldGuidForGenerationAsync(CancellationToken cancellationToken = default) =>
        WriteGuidAsync("", cancellationToken);

    private async Task WriteGuidAsync(string value, CancellationToken ct)
    {
        var path = context.ServerPaths.UserSettingsPath;
        var original = await File.ReadAllBytesAsync(path, ct);
        var (content, encoding) = IniText.Decode(original);
        var entry = UniqueEntry(content);
        if (value.Length == 0 || entry.Length > 0) ValidateWorldGuid(entry.Value.Trim());
        var updated = content.Remove(entry.Index, entry.Length).Insert(entry.Index, value);
        await files.WriteBytesAsync(path, IniText.Encode(updated, encoding), keepPrevious: true, cancellationToken: ct, beforeCommit: () =>
        {
            if (!original.AsSpan().SequenceEqual(File.ReadAllBytes(path)))
                throw new InvalidOperationException("GameUserSettings.ini 已被外部修改，请重新检查当前世界。");
        });
    }

    public string DiscoverActiveWorldGuid()
    {
        if (!Directory.Exists(context.ServerPaths.ActivePath)) throw new DirectoryNotFoundException($"找不到 active 存档目录：{context.ServerPaths.ActivePath}");
        var worlds = Directory.EnumerateDirectories(context.ServerPaths.ActivePath).Select(Path.GetFileName)
            .Where(name => name is not null && WorldGuidRegex().IsMatch(name)).Cast<string>().ToArray();
        if (worlds.Length != 1) throw new InvalidOperationException($"新世界生成后应只有一个世界 UID 目录，实际为 {worlds.Length} 个。");
        return ValidateWorldGuid(worlds[0]);
    }

    public async Task WaitForActiveWorldSaveAsync(string expectedWorldGuid, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var expected = ValidateWorldGuid(expectedWorldGuid);
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(context.ServerPaths.ActivePath))
            {
                var worlds = Directory.EnumerateDirectories(context.ServerPaths.ActivePath).Select(Path.GetFileName)
                    .Where(name => name is not null && WorldGuidRegex().IsMatch(name)).Cast<string>().ToArray();
                if (worlds.Length > 1 || worlds.Length == 1 && !string.Equals(worlds[0], expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("新世界目录与 REST UID 不一致，已停止注册以防切错存档。");
                var world = Path.Combine(context.ServerPaths.ActivePath, expected);
                if (WorldDiscoveryService.InvalidSaveFile(world) is null) return;
            }
            await Task.Delay(500, cancellationToken);
        }
        throw new TimeoutException($"REST 已就绪，但 {timeout.TotalSeconds:0} 秒内未看到新世界的 Level.sav 和 LevelMeta.sav；已停止注册。");
    }

    public void ValidateSlot(SaveSlotRegistry registry, int slotId)
    {
        var slot = GetSlot(registry, slotId);
        var path = PathSafety.RequireInside(context.ServerPaths.SaveRoot, GetSlotPath(registry, slotId));
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"找不到存档 {slotId}：{path}");
        if (WorldDiscoveryService.InvalidSaveFile(Path.Combine(path, slot.WorldGuid)) is { } invalid)
            throw new InvalidOperationException($"存档 {slotId} 的 {invalid} 缺失、为空或是链接。");
    }

    public static string ValidateTag(string tag)
    {
        var value = tag.Trim();
        if (value.Length is < 1 or > 40) throw new InvalidOperationException("存档标签必须为 1 到 40 个字符。 ");
        return value;
    }

    [GeneratedRegex("^0 - Slot ([0-9]{3,}) - (.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ParkedFolderRegex();

    internal static (int Id, string Tag)? ParseParkedFolder(string name)
    {
        var match = ParkedFolderRegex().Match(name);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var id) || id == int.MaxValue) return null;
        var tag = match.Groups[2].Value;
        return NewParkedFolderName(id, tag) == name ? (id, tag) : null;
    }

    internal static int NextFreeId(string saveRoot, SaveSlotRegistry? registry = null)
    {
        var next = registry?.NextSlotId ?? 0;
        if (registry != null && registry.Slots.Any(slot => slot.Id >= next))
            throw new InvalidOperationException("NextSlotId 无效，不能安全分配新编号。");
        // Parked worlds can be present before their first registration.
        var parked = Directory.EnumerateDirectories(saveRoot)
            .Select(path => ParseParkedFolder(Path.GetFileName(path))?.Id).ToHashSet();
        while (parked.Contains(next)) next++;
        if (next == int.MaxValue) throw new InvalidOperationException("无法分配新存档编号。");
        return next;
    }

    public static string NewParkedFolderName(int slotId, string tag)
    {
        var label = tag.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars()) label = label.Replace(invalid, '_');
        label = WhitespaceRegex().Replace(label, " ").Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(label)) label = "未命名";
        if (label.Length > 32) label = label[..32].TrimEnd(' ', '.');
        return PathSafety.RequireChildName($"0 - Slot {slotId:D3} - {label}");
    }

    private static void ValidateRegistry(SaveSlotRegistry registry)
    {
        if (registry.Slots.Count == 0) throw new InvalidOperationException("没有登记任何存档。 ");
        if (registry.Slots.Select(slot => slot.Id).Distinct().Count() != registry.Slots.Count) throw new InvalidOperationException("存在重复存档编号。 ");
        if (!registry.Slots.Any(slot => slot.Id == registry.ActiveSlotId)) throw new InvalidOperationException("当前存档编号未登记。 ");
        var duplicate = registry.Slots.GroupBy(slot => ValidateWorldGuid(slot.WorldGuid), StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"重复世界 UID {duplicate.Key}：{string.Join("；", duplicate.Select(slot => $"{slot.Id} · {slot.Tag}"))}。两个世界会共用客户端 LocalData，可能混合地图和本地世界状态。 ");
        if (registry.Slots.Select(slot => slot.ParkedFolder).Distinct(StringComparer.OrdinalIgnoreCase).Count() != registry.Slots.Count)
            throw new InvalidOperationException("多个存档登记了同一个停放目录。 ");
        foreach (var slot in registry.Slots)
        {
            slot.WorldGuid = ValidateWorldGuid(slot.WorldGuid);
            PathSafety.RequireChildName(slot.ParkedFolder);
        }
    }

    private static string ValidateWorldGuid(string value)
    {
        var normalized = value.Trim().ToUpperInvariant();
        if (!WorldGuidRegex().IsMatch(normalized)) throw new InvalidOperationException($"世界 UID 无效：{value}");
        return normalized;
    }

    [GeneratedRegex("^[0-9A-Fa-f]{32}$", RegexOptions.CultureInvariant)] private static partial Regex WorldGuidRegex();
    [GeneratedRegex("(?im)^[ \\t]*DedicatedServerName[ \\t]*=([^\\r\\n]*)", RegexOptions.CultureInvariant)] private static partial Regex DedicatedServerNameRegex();
    [GeneratedRegex("\\s+", RegexOptions.CultureInvariant)] private static partial Regex WhitespaceRegex();
}
