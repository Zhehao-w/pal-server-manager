using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed partial class WorldSettingsService(PalContext context, LoggingService log, SafeFileService files)
{
    public const int CurrentProfileSchema = 3;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string[] GuildLifecycleKeys =
    [
        "bAutoResetGuildNoOnlinePlayers",
        "AutoResetGuildTimeNoOnlinePlayers",
        "AutoTransferMasterCheckIntervalSeconds",
        "AutoTransferMasterThresholdDays"
    ];
    private static readonly string[] ProfileSchema3Keys =
    [
        "AutoSaveSpan",
        "DropItemMaxNum",
        "DropItemAliveMaxHours",
        "BuildObjectHpRate"
    ];

    public async Task InitializeAsync(SaveSlotRegistry registry, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(context.StatePaths.WorldSettingsRoot);
        if (File.Exists(context.StatePaths.WorldSettingsMarkerPath))
        {
            await UpgradeExistingProfilesAsync(registry, cancellationToken);
            return;
        }
        var current = await ReadValuesAsync(context.ServerPaths.SettingsPath, ProfileDefinitions, cancellationToken);
        foreach (var slot in registry.Slots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = GetProfilePath(slot.Id);
            if (File.Exists(path)) continue;
            var profile = NewProfile(slot.Id, slot.WorldGuid, slot.Tag, current);
            await WriteProfileAtomicAsync(path, profile, cancellationToken, overwrite: false);
            await log.WriteAsync($"Created initial world-settings profile for save {slot.Id} from the current runtime INI.", cancellationToken);
        }
        var marker = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = CurrentProfileSchema,
            completedAtUtc = DateTimeOffset.UtcNow,
            source = "PalWorldSettings.ini"
        }, JsonOptions);
        await WriteBytesAtomicAsync(context.StatePaths.WorldSettingsMarkerPath, marker, cancellationToken);
        await log.WriteAsync("Initialized per-save world-settings profiles.", cancellationToken);
    }

    public async Task<WorldSettingsEditorSession> LoadEditorSessionAsync(SaveSlot slot, CancellationToken cancellationToken = default)
    {
        var iniRevision = Revision(context.ServerPaths.SettingsPath);
        var profileRevision = Revision(GetProfilePath(slot.Id));
        var profile = await LoadProfileAsync(slot.Id, slot.WorldGuid, cancellationToken);
        var globals = await ReadValuesAsync(context.ServerPaths.SettingsPath, GlobalDefinitions, cancellationToken);
        return new WorldSettingsEditorSession(slot.Id, slot.Tag, slot.WorldGuid,
            new Dictionary<string, string>(profile.Values, StringComparer.OrdinalIgnoreCase), globals, false)
        { IniRevision = iniRevision, ProfileRevision = profileRevision };
    }

    public async Task<WorldSettingsEditorSession> CreateDraftSessionAsync(
        NewWorldSettingsMode mode,
        SaveSlot activeSlot,
        Dictionary<string, string>? existingCustom,
        Dictionary<string, string>? existingGlobals = null,
        CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> values;
        if (existingCustom is not null) values = FilterValues(existingCustom, ProfileDefinitions);
        else if (mode == NewWorldSettingsMode.GameDefaults) values = await GetDefaultValuesAsync(cancellationToken);
        else
        {
            var current = await LoadProfileAsync(activeSlot.Id, activeSlot.WorldGuid, cancellationToken);
            values = new Dictionary<string, string>(current.Values, StringComparer.OrdinalIgnoreCase);
        }
        var globals = existingGlobals is null
            ? await ReadValuesAsync(context.ServerPaths.SettingsPath, GlobalDefinitions, cancellationToken)
            : FilterValues(existingGlobals, GlobalDefinitions);
        return new WorldSettingsEditorSession(-1, "新存档（尚未创建）", "", values, globals, true);
    }

    public Task<Dictionary<string, string>> ImportCurrentIniAsync(CancellationToken cancellationToken = default) =>
        ReadValuesAsync(context.ServerPaths.SettingsPath, ProfileDefinitions, cancellationToken);

    public Task<Dictionary<string, string>> ImportProfileFromIniAsync(string path, CancellationToken cancellationToken = default) =>
        ReadValuesAsync(Path.GetFullPath(path), ProfileDefinitions, cancellationToken);

    public async Task<Dictionary<string, string>> ResolveExistingWorldSourceAsync(
        ExistingWorldSettingsChoice choice, SaveSlotRegistry registry, CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> values = choice.Mode switch
        {
            ExistingWorldSettingsMode.ActiveProfile => new((await LoadProfileAsync(registry.ActiveSlotId,
                registry.Slots.Single(slot => slot.Id == registry.ActiveSlotId).WorldGuid, cancellationToken)).Values, StringComparer.OrdinalIgnoreCase),
            ExistingWorldSettingsMode.OtherProfile when choice.SourceSlotId is { } id && registry.Slots.Any(slot => slot.Id == id) =>
                new((await LoadProfileAsync(id, registry.Slots.Single(slot => slot.Id == id).WorldGuid, cancellationToken)).Values,
                    StringComparer.OrdinalIgnoreCase),
            ExistingWorldSettingsMode.OtherProfile => throw new InvalidOperationException("请选择已登记的设置来源存档。"),
            ExistingWorldSettingsMode.CurrentServerIni => await ImportCurrentIniAsync(cancellationToken),
            ExistingWorldSettingsMode.GameDefaults => await GetDefaultValuesAsync(cancellationToken),
            ExistingWorldSettingsMode.Custom when choice.CustomValues is not null => FilterValues(choice.CustomValues, ProfileDefinitions),
            ExistingWorldSettingsMode.Custom => throw new InvalidOperationException("尚未完成自定义世界设置。"),
            ExistingWorldSettingsMode.ExternalIni when !string.IsNullOrWhiteSpace(choice.ExternalIniPath) =>
                await ImportProfileFromIniAsync(choice.ExternalIniPath, cancellationToken),
            ExistingWorldSettingsMode.ExternalIni => throw new InvalidOperationException("请选择外部 PalWorldSettings.ini。"),
            _ => throw new InvalidOperationException("未知的世界设置来源。")
        };
        ValidateProfileValues(values);
        return values;
    }

    public async Task<Dictionary<string, string>> GetDefaultValuesAsync(CancellationToken cancellationToken = default)
    {
        var values = await ReadValuesAsync(context.ServerPaths.DefaultWorldSettingsPath, ProfileDefinitions, cancellationToken);
        if (!File.Exists(context.StatePaths.NewWorldDefaultsPath)) return values;

        await using var stream = new FileStream(context.StatePaths.NewWorldDefaultsPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        var overrides = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("新世界默认设置覆盖文件为空。");
        foreach (var pair in overrides)
        {
            var definition = ProfileDefinitions.FirstOrDefault(item => string.Equals(item.Key, pair.Key, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"新世界默认设置包含未知参数 {pair.Key}。");
            values[definition.Key] = pair.Value;
        }
        ValidateProfileValues(values);
        return values;
    }

    private static byte[] Revision(string path) => SHA256.HashData(File.ReadAllBytes(path));

    public async Task SaveEditorResultAsync(SaveSlot slot, WorldSettingsEditorSession session,
        WorldSettingsEditorResult result, CancellationToken cancellationToken = default)
    {
        var profilePath = GetProfilePath(slot.Id);
        void CheckIni()
        {
            if (!Revision(context.ServerPaths.SettingsPath).AsSpan().SequenceEqual(session.IniRevision))
                throw new InvalidOperationException("服务器配置已被修改，请重新打开世界设置。");
        }
        void CheckSession()
        {
            CheckIni();
            if (session.SlotId != slot.Id || session.WorldGuid != slot.WorldGuid ||
                !Revision(profilePath).AsSpan().SequenceEqual(session.ProfileRevision))
                throw new InvalidOperationException("存档或世界设置已变化，请重新打开世界设置。");
        }
        CheckSession();
        var oldProfile = await File.ReadAllBytesAsync(profilePath, cancellationToken);
        var profile = NewProfile(slot.Id, slot.WorldGuid, slot.Tag, FilterValues(result.ProfileValues, ProfileDefinitions));
        var updated = JsonSerializer.SerializeToUtf8Bytes(profile, JsonOptions);
        await files.WriteBytesAsync(profilePath, updated, true, cancellationToken, beforeCommit: CheckSession);
        try
        {
            await ApplyValuesToIniAsync(FilterValues(result.GlobalValues, GlobalDefinitions), cancellationToken, CheckIni);
        }
        catch
        {
            await files.WriteBytesAsync(profilePath, oldProfile, cancellationToken: CancellationToken.None, beforeCommit: () =>
            {
                if (!File.ReadAllBytes(profilePath).AsSpan().SequenceEqual(updated))
                    throw new InvalidOperationException("世界设置被外部修改，已保留当前内容。");
            });
            throw;
        }
        await log.WriteAsync($"World-settings profile saved for save {slot.Id}.", cancellationToken);
    }

    public async Task ApplyProfileToRuntimeAsync(int slotId, string expectedWorldGuid, CancellationToken cancellationToken = default)
    {
        var profile = await LoadProfileAsync(slotId, expectedWorldGuid, cancellationToken);
        await ApplyValuesToIniAsync(profile.Values, cancellationToken);
        await log.WriteAsync($"Applied world-settings profile for save {slotId} to PalWorldSettings.ini.", cancellationToken);
    }

    public async Task UpdateProfileTagAsync(SaveSlot slot, CancellationToken cancellationToken = default)
    {
        var profile = await LoadProfileAsync(slot.Id, slot.WorldGuid, cancellationToken);
        if (string.Equals(profile.Tag, slot.Tag, StringComparison.Ordinal)) return;
        profile.Tag = slot.Tag;
        profile.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await WriteProfileAtomicAsync(GetProfilePath(slot.Id), profile, cancellationToken, overwrite: true);
    }

    public async Task CreateProfileForNewSlotAsync(
        int slotId,
        string worldGuid,
        string tag,
        NewWorldSettingsChoice choice,
        int activeSlotId,
        string activeWorldGuid,
        CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> values = choice.Mode switch
        {
            NewWorldSettingsMode.GameDefaults => await GetDefaultValuesAsync(cancellationToken),
            NewWorldSettingsMode.Custom when choice.CustomValues is not null => FilterValues(choice.CustomValues, ProfileDefinitions),
            NewWorldSettingsMode.Custom => throw new InvalidOperationException("新存档的自定义世界设置尚未完成。 "),
            _ => new Dictionary<string, string>((await LoadProfileAsync(activeSlotId, activeWorldGuid, cancellationToken)).Values, StringComparer.OrdinalIgnoreCase)
        };
        var profile = NewProfile(slotId, worldGuid, tag, values);
        var profilePath = GetProfilePath(slotId);
        await WriteProfileAtomicAsync(profilePath, profile, cancellationToken, overwrite: false);
        try
        {
            if (choice.GlobalValues is not null)
                await ApplyValuesToIniAsync(FilterValues(choice.GlobalValues, GlobalDefinitions), cancellationToken);
        }
        catch
        {
            if (File.Exists(profilePath)) File.Delete(profilePath);
            throw;
        }
    }

    public async Task<Dictionary<string, string>> PrepareNewWorldRuntimeAsync(
        NewWorldSettingsChoice choice,
        int activeSlotId,
        string activeWorldGuid,
        CancellationToken cancellationToken = default)
    {
        Dictionary<string, string> values = choice.Mode switch
        {
            NewWorldSettingsMode.GameDefaults => await GetDefaultValuesAsync(cancellationToken),
            NewWorldSettingsMode.Custom when choice.CustomValues is not null => FilterValues(choice.CustomValues, ProfileDefinitions),
            NewWorldSettingsMode.Custom => throw new InvalidOperationException("新存档的自定义世界设置尚未完成。"),
            _ => new Dictionary<string, string>((await LoadProfileAsync(activeSlotId, activeWorldGuid, cancellationToken)).Values, StringComparer.OrdinalIgnoreCase)
        };
        ValidateProfileValues(values);
        if (choice.GlobalValues is not null) await ApplyValuesToIniAsync(FilterValues(choice.GlobalValues, GlobalDefinitions), cancellationToken);
        await ApplyValuesToIniAsync(values, cancellationToken);
        return values;
    }

    public Task CommitNewWorldProfileAsync(int slotId, string worldGuid, string tag, Dictionary<string, string> values, CancellationToken cancellationToken = default) =>
        WriteProfileAtomicAsync(GetProfilePath(slotId), NewProfile(slotId, worldGuid, tag, values), cancellationToken, overwrite: false);

    public void DeleteProfileIfExists(int slotId)
    {
        var path = GetProfilePath(slotId);
        if (File.Exists(path)) File.Delete(path);
    }

    public Task<byte[]> CaptureRuntimeIniAsync(CancellationToken cancellationToken = default) =>
        File.ReadAllBytesAsync(context.ServerPaths.SettingsPath, cancellationToken);

    public Task RestoreRuntimeIniAsync(byte[] content, CancellationToken cancellationToken = default) =>
        WriteBytesAtomicAsync(context.ServerPaths.SettingsPath, content, cancellationToken);

    public Task<WorldSettingsProfile> LoadProfileAsync(int slotId, string expectedWorldGuid, CancellationToken cancellationToken = default) =>
        ReadProfileAsync(slotId, expectedWorldGuid, false, cancellationToken);

    internal async Task<WorldSettingsProfile> ReadProfileAsync(int slotId, string expectedWorldGuid, bool previewUpgrade, CancellationToken cancellationToken)
    {
        var path = GetProfilePath(slotId);
        if (!File.Exists(path)) throw new InvalidOperationException($"存档 {slotId} 缺少世界设置 profile；为防止套用其他存档设置，已取消启动。 ");
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            var profile = await JsonSerializer.DeserializeAsync<WorldSettingsProfile>(stream, JsonOptions, cancellationToken)
                ?? throw new InvalidOperationException("profile 内容为空。 ");
            if (profile.SchemaVersion is < 1 or > CurrentProfileSchema || profile.SlotId != slotId ||
                !string.Equals(profile.WorldGuid, expectedWorldGuid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("profile 的存档编号或世界 UID 不匹配。 ");
            if (profile.Values is null) throw new InvalidOperationException("profile 缺少 Values。 ");
            if (profile.SchemaVersion != CurrentProfileSchema)
            {
                if (!previewUpgrade) throw new InvalidOperationException("世界设置尚未升级。");
                await FillUpgradeValuesAsync(profile, cancellationToken);
            }
            profile.Values = FilterValues(profile.Values, ProfileDefinitions);
            if (profile.Values.Count != ProfileDefinitions.Count)
                throw new InvalidOperationException("profile 缺少受管理的世界设置。 ");
            ValidateProfileValues(profile.Values);
            return profile;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new InvalidOperationException($"存档 {slotId} 的世界设置 profile 无效：{exception.Message} 已取消启动。", exception);
        }
    }

    public string GetProfilePath(int slotId) => context.StatePaths.WorldProfilePath(slotId);

    internal async Task<WorldSettingsProfile> PrepareProfileSnapshotAsync(SaveSlot slot, WorldSettingsProfile profile, CancellationToken cancellationToken)
    {
        if (profile.SlotId != slot.Id || !string.Equals(profile.WorldGuid, slot.WorldGuid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("历史世界设置不属于当前存档。");
        if (profile.SchemaVersion is < 1 or > CurrentProfileSchema || profile.Values is null)
            throw new InvalidOperationException("不支持该历史世界设置版本，或清单缺少设置值。");

        var values = FilterValues(new Dictionary<string, string>(profile.Values, StringComparer.OrdinalIgnoreCase), ProfileDefinitions);
        var missingNewKeys = ProfileKeysAddedAfter(profile.SchemaVersion).Where(key => !values.ContainsKey(key)).ToArray();
        if (missingNewKeys.Length > 0)
        {
            // The old snapshot could not contain these settings. Preserve the active
            // world's current values instead of introducing new defaults on restore.
            var current = await LoadProfileAsync(slot.Id, slot.WorldGuid, cancellationToken);
            foreach (var key in missingNewKeys) values[key] = current.Values[key];
        }
        // A setting already required by the old schema must still be present and valid.
        return NewProfile(slot.Id, slot.WorldGuid, slot.Tag, values);
    }

    public async Task RestoreProfileSnapshotAsync(SaveSlot slot, WorldSettingsProfile profile, CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareProfileSnapshotAsync(slot, profile, cancellationToken);
        await WritePreparedProfileSnapshotAsync(slot, prepared, cancellationToken);
    }

    internal async Task WritePreparedProfileSnapshotAsync(SaveSlot slot, WorldSettingsProfile profile, CancellationToken cancellationToken)
    {
        await WriteProfileAtomicAsync(GetProfilePath(slot.Id), profile, cancellationToken, overwrite: true);
        await log.WriteAsync($"Restored historical world-settings profile for save {slot.Id} from a manager snapshot.", cancellationToken);
    }

    private async Task ApplyValuesToIniAsync(Dictionary<string, string> values, CancellationToken cancellationToken, Action? check = null)
    {
        var document = await PalWorldIniDocument.LoadAsync(context.ServerPaths.SettingsPath, cancellationToken);
        foreach (var pair in values) document.SetValue(pair.Key, pair.Value);
        await document.WriteAtomicAsync(context.ServerPaths.SettingsPath, cancellationToken, check);
    }

    private static async Task<Dictionary<string, string>> ReadValuesAsync(
        string path,
        IReadOnlyList<WorldSettingDefinition> definitions,
        CancellationToken cancellationToken)
    {
        var document = await PalWorldIniDocument.LoadAsync(path, cancellationToken);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions) values[definition.Key] = document.GetRequiredValue(definition.Key);
        return values;
    }

    private static Dictionary<string, string> FilterValues(
        IReadOnlyDictionary<string, string> source,
        IReadOnlyList<WorldSettingDefinition> definitions)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            if (source.TryGetValue(definition.Key, out var value)) result[definition.Key] = value;
        }
        return result;
    }

    private static WorldSettingsProfile NewProfile(int slotId, string worldGuid, string tag, Dictionary<string, string> values)
    {
        ValidateProfileValues(values);
        return new WorldSettingsProfile
        {
            SlotId = slotId,
            WorldGuid = worldGuid.ToUpperInvariant(),
            Tag = tag,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Values = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase)
        };
    }

    private async Task<Dictionary<string, string>> FillUpgradeValuesAsync(WorldSettingsProfile profile,
        CancellationToken cancellationToken, Dictionary<string, string>? currentUpgradeValues = null)
    {
        var keysToAdd = ProfileKeysAddedAfter(profile.SchemaVersion);
        currentUpgradeValues ??= await ReadValuesAsync(
            context.ServerPaths.SettingsPath,
            ProfileDefinitions.Where(item => GuildLifecycleKeys.Contains(item.Key, StringComparer.OrdinalIgnoreCase) ||
                                             ProfileSchema3Keys.Contains(item.Key, StringComparer.OrdinalIgnoreCase)).ToArray(),
            cancellationToken);
        foreach (var key in keysToAdd)
        {
            if (!profile.Values.ContainsKey(key)) profile.Values[key] = currentUpgradeValues[key];
        }
        return currentUpgradeValues;
    }

    private async Task UpgradeExistingProfilesAsync(SaveSlotRegistry registry, CancellationToken cancellationToken)
    {
        Dictionary<string, string>? currentUpgradeValues = null;
        foreach (var slot in registry.Slots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = GetProfilePath(slot.Id);
            if (!File.Exists(path)) continue;
            WorldSettingsProfile? profile;
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
                profile = await JsonSerializer.DeserializeAsync<WorldSettingsProfile>(stream, JsonOptions, cancellationToken);
            }
            catch (JsonException exception)
            {
                throw new InvalidOperationException($"存档 {slot.Id} 的世界设置 profile 已损坏，无法安全升级：{exception.Message}", exception);
            }
            if (profile is null) throw new InvalidOperationException($"存档 {slot.Id} 的世界设置 profile 为空，无法安全升级。");
            if (profile.SchemaVersion >= CurrentProfileSchema) continue;
            if (profile.SchemaVersion is < 1 or > 2 || profile.SlotId != slot.Id ||
                !string.Equals(profile.WorldGuid, slot.WorldGuid, StringComparison.OrdinalIgnoreCase) || profile.Values is null)
            {
                await log.WriteAsync($"Skipped world-settings upgrade for save {slot.Id}: profile identity or schema is invalid.", cancellationToken);
                continue;
            }
            var previousSchema = profile.SchemaVersion;
            currentUpgradeValues = await FillUpgradeValuesAsync(profile, cancellationToken, currentUpgradeValues);
            profile.SchemaVersion = CurrentProfileSchema;
            profile.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await WriteProfileAtomicAsync(path, profile, cancellationToken, overwrite: true);
            await log.WriteAsync($"Upgraded world-settings profile for save {slot.Id} from schema {previousSchema} to schema {CurrentProfileSchema}.", cancellationToken);
        }
    }

    private static IEnumerable<string> ProfileKeysAddedAfter(int schema) => schema switch
    {
        1 => GuildLifecycleKeys.Concat(ProfileSchema3Keys),
        2 => ProfileSchema3Keys,
        _ => []
    };

    public static void ValidateProfileValues(IReadOnlyDictionary<string, string> values) =>
        WorldSettingsValueValidator.ValidateProfile(values);

    private Task WriteProfileAtomicAsync(string path, WorldSettingsProfile profile, CancellationToken cancellationToken, bool overwrite) =>
        files.WriteJsonAsync(path, profile, JsonOptions, keepPrevious: overwrite, cancellationToken: cancellationToken, createOnly: !overwrite);

    private Task WriteBytesAtomicAsync(string path, byte[] content, CancellationToken cancellationToken) =>
        files.WriteBytesAsync(path, content, keepPrevious: true, cancellationToken: cancellationToken);
}
