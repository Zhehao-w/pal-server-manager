using System.Text.RegularExpressions;

namespace HaoHaoTianTian.PalHR.Services;

internal static class SteamManifest
{
    private const string AppId = SteamCmdProvider.AppId;

    internal static string ReadManifest(string manifest, bool desktop = false)
    {
        if (!File.Exists(manifest) || new FileInfo(manifest).Length > 1024 * 1024)
            throw new InvalidOperationException("SteamCMD 未写入有效的安装清单。");
        var app = ParseVdf(File.ReadAllText(manifest)).GetValueOrDefault("AppState") as Dictionary<string, object>;
        var flags = app?.GetValueOrDefault("StateFlags") as string;
        var build = app?.GetValueOrDefault("buildid") as string;
        // The Steam client may flag a fully installed build (4) as update required (2).
        // Only desktop build identification accepts that exact combination.
        if (app?.GetValueOrDefault("appid") as string != AppId ||
            !int.TryParse(flags, out var state) || (state != 4 && !(desktop && state == 6)) ||
            !ulong.TryParse(build, out var id) || id == 0)
            throw new InvalidOperationException("SteamCMD 没有确认 PalServer 已完整安装。");
        return build!;
    }

    internal static string? ParsePublicBuild(string output)
    {
        var start = Regex.Match(output, "(?m)^\\s*\"" + AppId + "\"\\s*\\{");
        if (!start.Success) return null;
        Dictionary<string, object>? node = ParseVdf(output[start.Index..], firstOnly: true);
        foreach (var key in new[] { AppId, "depots", "branches", "public" })
            node = node?.GetValueOrDefault(key) as Dictionary<string, object>;
        var value = node?.GetValueOrDefault("buildid") as string;
        return ulong.TryParse(value, out var id) && id > 0 ? value : null;
    }

    private static Dictionary<string, object> ParseVdf(string input, bool firstOnly = false)
    {
        var tokens = Regex.Matches(input, "\"((?:\\\\.|[^\"\\\\])*)\"|([{}])");
        var i = 0;
        Dictionary<string, object> Read(bool nested, int depth)
        {
            if (depth > 64) throw new InvalidDataException("Steam 安装清单层级无效。");
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            while (i < tokens.Count)
            {
                var key = tokens[i++];
                if (nested && key.Value == "}") return result;
                if (!key.Groups[1].Success || i >= tokens.Count) break;
                var value = tokens[i++];
                if (value.Value == "{") result[key.Groups[1].Value] = Read(true, depth + 1);
                else if (value.Groups[1].Success) result[key.Groups[1].Value] = value.Groups[1].Value;
                else break;
                if (!nested && firstOnly) return result;
            }
            if (nested) throw new InvalidDataException("Steam 安装清单不完整。");
            return result;
        }
        return Read(false, 0);
    }
}
