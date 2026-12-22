using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

internal sealed record WorldSettingsMarker(int schemaVersion, DateTimeOffset completedAtUtc, string source);
internal sealed record ShutdownBody(int waittime, string message);
internal sealed record AnnouncementBody(string message);

// Snapshot hashes depend on the original indented property order. Only Servers.json uses camel case.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, WriteIndented = true)]
[JsonSerializable(typeof(ServerRegistryDocument))]
[JsonSerializable(typeof(StateActivationRecord))]
[JsonSerializable(typeof(SaveSlotRegistry))]
[JsonSerializable(typeof(ManagerSettings))]
[JsonSerializable(typeof(PlayerActivityDocument))]
[JsonSerializable(typeof(BuildStateDocument))]
[JsonSerializable(typeof(PendingOperation))]
[JsonSerializable(typeof(WorldSettingsProfile))]
[JsonSerializable(typeof(WorldSettingsMarker))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(SnapshotManifest))]
[JsonSerializable(typeof(DeleteWorldSnapshotManifest))]
[JsonSerializable(typeof(BackupService.RetentionState))]
[JsonSerializable(typeof(PortableStateService.RootPreference))]
[JsonSerializable(typeof(PortableStateService.Receipt))]
[JsonSerializable(typeof(SteamCmdProvider.DownloadRecord))]
[JsonSerializable(typeof(SteamSavedMigrationService.PreviousSteamInstall))]
[JsonSerializable(typeof(ShutdownBody))]
[JsonSerializable(typeof(AnnouncementBody))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class ManagerJson : JsonSerializerContext
{
    internal static readonly ManagerJson Registry = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true
    });
    internal static readonly ManagerJson Lenient = new(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    internal static readonly ManagerJson Rest = new(new JsonSerializerOptions());

    internal static async Task<T> ReadRequiredAsync<T>(string path, CancellationToken ct)
    {
        PathSafety.RejectReparse(path);
        if (!File.Exists(path)) throw new FileNotFoundException("缺少必需的管理状态文件。", path);
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(stream, Lenient.Info<T>(), ct)
            ?? throw new InvalidOperationException($"{Path.GetFileName(path)} 内容为空。");
    }

    internal JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>?)GetTypeInfo(typeof(T))
        ?? throw new NotSupportedException($"Missing JSON contract for {typeof(T).Name}.");
}
