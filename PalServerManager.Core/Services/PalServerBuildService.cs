using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed partial class PalServerBuildService(PalContext context, SafeFileService files)
{
    public async Task<string> GetCurrentBuildAsync(CancellationToken cancellationToken = default)
    {
        var paths = context.ServerPaths;
        if (!File.Exists(paths.ServerExe)) throw new FileNotFoundException("找不到 PalServer.exe。", paths.ServerExe);
        var parts = new List<string>();
        var parent = Directory.GetParent(paths.ServerRoot);
        if (parent?.Name.Equals("common", StringComparison.OrdinalIgnoreCase) == true && parent.Parent is { } steamApps)
        {
            var manifest = Path.Combine(steamApps.FullName, "appmanifest_2394010.acf");
            if (File.Exists(manifest))
            {
                var match = BuildIdRegex().Match(await File.ReadAllTextAsync(manifest, cancellationToken));
                if (match.Success) parts.Add("steam:" + match.Groups[1].Value);
            }
        }

        // SteamCMD and copied installations may have no manifest. The launcher
        // can stay unchanged across updates to the actual game binaries.
        foreach (var path in new[] { paths.ServerExe, paths.ShippingExe, paths.ShippingCmdExe })
        {
            if (!File.Exists(path)) continue;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            parts.Add(Path.GetFileName(path) + ":" + Convert.ToHexString(hash));
        }
        return string.Join("|", parts);
    }

    public async Task InvalidateAsync(string worldUid, CancellationToken ct)
    {
        var state = await LoadAsync(ct);
        if (state.Worlds.Remove(worldUid))
            await files.WriteJsonAsync(context.StatePaths.BuildStatePath, state, keepPrevious: true, cancellationToken: ct);
    }

    public async Task<BuildStateDocument> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(context.StatePaths.BuildStatePath)) return new BuildStateDocument();
        try
        {
            await using var stream = new FileStream(context.StatePaths.BuildStatePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            return await JsonSerializer.DeserializeAsync<BuildStateDocument>(stream, SafeFileService.DefaultJsonOptions, cancellationToken)
                   ?? throw new InvalidOperationException("版本状态文件为空。");
        }
        catch (JsonException exception) { throw new InvalidOperationException($"WorldBuildState.json 已损坏：{exception.Message}", exception); }
    }

    public async Task<bool> NeedsProtectionAsync(string worldUid, string build, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(cancellationToken);
        return NeedsProtection(state.Worlds.GetValueOrDefault(worldUid), build);
    }

    public static bool NeedsProtection(WorldBuildState? previous, string build) =>
        previous?.LastSuccessfulBuild != build;

    public async Task MarkSuccessfulAsync(SaveSlot slot, string build, CancellationToken cancellationToken = default, string? gameVersion = null)
    {
        var state = await LoadAsync(cancellationToken);
        state.Worlds[slot.WorldGuid] = new WorldBuildState { SlotId = slot.Id, WorldUid = slot.WorldGuid, LastSuccessfulBuild = build, GameVersion = gameVersion, VerifiedUtc = DateTimeOffset.UtcNow };
        await files.WriteJsonAsync(context.StatePaths.BuildStatePath, state, keepPrevious: true, cancellationToken: cancellationToken);
    }

    [GeneratedRegex("\"buildid\"\\s+\"(\\d+)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex BuildIdRegex();
}
