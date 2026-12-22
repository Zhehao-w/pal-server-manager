using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed class PalRestApiService(PalContext context, HttpClient httpClient)
{
    private readonly Action<ServerPaths, int> _checkOwner = RestListener.RequireOwner;

    internal PalRestApiService(PalContext context, HttpClient http, Action<ServerPaths, int> checkOwner)
        : this(context, http) => _checkOwner = checkOwner;

    public async Task<ServerInfo> RequireWorldAsync(string expected, CancellationToken ct)
    {
        var info = await GetInfoAsync(ct);
        if (!Guid.TryParseExact(expected, "N", out _) || !string.Equals(expected, info.WorldGuid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("REST 世界 UID 与当前存档不一致，请检查服务器和 REST 端口。");
        return info;
    }

    internal async Task<ServerInfo> WaitForReadyAsync(ServerProcessService processes, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout); Exception? last = null;
        while (DateTimeOffset.UtcNow < deadline && (await processes.GetSnapshotAsync(ct)).IsRunning)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = await GetInfoAsync(ct);
                if (Guid.TryParseExact(info.WorldGuid, "N", out _)) return info;
            }
            catch (Exception e) when (e is not OperationCanceledException) { last = e; }
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        if (!(await processes.GetSnapshotAsync(ct)).IsRunning) throw new InvalidOperationException("PalServer 在 REST API 就绪前意外退出。", last);
        throw new TimeoutException($"PalServer 已运行，但 REST API 在 {(int)timeout.TotalSeconds} 秒内没有就绪。", last);
    }

    internal async Task SaveFirstWorldAsync(SaveSlotService slots, string uid, CancellationToken ct)
    {
        await RequireWorldAsync(uid, ct);
        await SaveAsync(ct);
        await slots.WaitForActiveWorldSaveAsync(uid, TimeSpan.FromSeconds(60), ct);
        await RequireWorldAsync(uid, ct);
    }

    private DateTime _configurationWriteTimeUtc;
    private RestConfiguration? _configuration;

    public async Task<string> GetConfiguredServerNameAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(context.ServerPaths.SettingsPath)) return "ServerName 未知";
        var settings = await PalWorldIniDocument.LoadAsync(context.ServerPaths.SettingsPath, cancellationToken);
        return settings.TryGetValue("ServerName", out var name) ? PalWorldIniDocument.Unquote(name) : "ServerName 未知";
    }

    public async Task<ServerInfo> GetInfoAsync(CancellationToken cancellationToken = default)
    {
        using var document = await SendAsync(HttpMethod.Get, "info", null, TimeSpan.FromSeconds(4), cancellationToken);
        var root = document.RootElement;
        return new ServerInfo(
            ReadString(root, "servername", "serverName") ?? "未知服务器",
            ReadString(root, "version") ?? "-",
            (ReadString(root, "worldguid", "worldGuid") ?? "").ToUpperInvariant());
    }

    public async Task<ServerMetrics> GetMetricsAsync(CancellationToken cancellationToken = default)
    {
        using var document = await SendAsync(HttpMethod.Get, "metrics", null, TimeSpan.FromSeconds(4), cancellationToken);
        var root = document.RootElement;
        return new ServerMetrics(
            ReadDouble(root, "serverfps", "serverFps"),
            ReadDouble(root, "serverframetime", "serverFrameTime"),
            ReadInt(root, "currentplayernum", "currentPlayerNum"),
            ReadInt(root, "maxplayernum", "maxPlayerNum"),
            ReadDouble(root, "uptime"));
    }

    public async Task<IReadOnlyList<RestPlayer>> GetPlayersAsync(CancellationToken cancellationToken = default)
    {
        using var document = await SendAsync(HttpMethod.Get, "players", null, TimeSpan.FromSeconds(4), cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !TryGet(document.RootElement, out var players, "players") || players.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("REST players 缺少有效的玩家列表，无法确认在线人数。");
        var result = new List<RestPlayer>();
        foreach (var player in players.EnumerateArray())
        {
            result.Add(new RestPlayer(
                ReadString(player, "name") ?? "-",
                ReadInt(player, "level") ?? 0,
                ReadDouble(player, "ping"),
                ReadString(player, "playerId", "playerid") ?? "-",
                ReadString(player, "userId", "userid") ?? "-",
                ReadString(player, "accountName", "account") ?? "-"));
        }
        return result;
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        using var _ = await SendAsync(HttpMethod.Post, "save", null, TimeSpan.FromSeconds(30), cancellationToken, allowEmptyResponse: true);
    }

    public async Task ShutdownAsync(int waitSeconds, string message, CancellationToken cancellationToken = default)
    {
        using var _ = await SendAsync(HttpMethod.Post, "shutdown", JsonSerializer.Serialize(new ShutdownBody(waitSeconds, message), ManagerJson.Rest.ShutdownBody), TimeSpan.FromSeconds(30), cancellationToken, allowEmptyResponse: true);
    }

    public async Task AnnounceAsync(string message, CancellationToken cancellationToken = default)
    {
        using var _ = await SendAsync(HttpMethod.Post, "announce", JsonSerializer.Serialize(new AnnouncementBody(message), ManagerJson.Rest.AnnouncementBody), TimeSpan.FromSeconds(5), cancellationToken, allowEmptyResponse: true);
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string endpoint, string? body, TimeSpan timeout, CancellationToken cancellationToken, bool allowEmptyResponse = false)
    {
        var configuration = await GetConfigurationAsync(cancellationToken);
        await Task.Run(() => _checkOwner(context.ServerPaths, configuration.Port), cancellationToken);
        using var request = new HttpRequestMessage(method, $"http://127.0.0.1:{configuration.Port}/v1/api/{endpoint.TrimStart('/')}");
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{configuration.Password}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        byte[] payload;
        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token);
            response.EnsureSuccessStatusCode();
            payload = await response.Content.ReadAsByteArrayAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"REST {endpoint} 请求超时。", error);
        }
        var isEmpty = payload.Length == 0 || payload.All(static value => value is 0x20 or 0x09 or 0x0D or 0x0A);
        if (isEmpty)
        {
            if (allowEmptyResponse) return JsonDocument.Parse("{}");
            throw new InvalidDataException($"REST {endpoint} 返回了空响应。");
        }
        return JsonDocument.Parse(payload);
    }

    private async Task<RestConfiguration> GetConfigurationAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(context.ServerPaths.SettingsPath)) throw new FileNotFoundException("找不到 PalWorldSettings.ini。", context.ServerPaths.SettingsPath);
        var writeTime = File.GetLastWriteTimeUtc(context.ServerPaths.SettingsPath);
        if (_configuration is { } cached && writeTime == _configurationWriteTimeUtc) return cached;

        var settings = await PalWorldIniDocument.LoadAsync(context.ServerPaths.SettingsPath, cancellationToken);
        var configuration = ReadConfiguration(settings, out var issues)
            ?? throw new InvalidOperationException(string.Join(" ", issues));
        _configurationWriteTimeUtc = writeTime;
        return _configuration = configuration;
    }

    internal static RestConfiguration? ReadConfiguration(PalWorldIniDocument settings, out List<string> issues)
    {
        issues = [];
        if (!settings.TryGetValue("RESTAPIEnabled", out var enabled) ||
            !string.Equals(enabled, "True", StringComparison.OrdinalIgnoreCase))
            issues.Add("在 OptionSettings 内设置 RESTAPIEnabled=True。");

        var password = ReadPassword(settings);
        if (password is null)
            issues.Add("在 OptionSettings 内设置非空的 AdminPassword，密码用双引号括住。");

        var port = ReadPort(settings);
        if (port is null)
            issues.Add("将 RESTAPIPort 设置为 1 到 65535 之间的整数；默认是 8212。");

        return issues.Count == 0 ? new RestConfiguration(password!, port!.Value) : null;
    }

    internal static string? ReadPassword(PalWorldIniDocument settings)
    {
        if (!settings.TryGetValue("AdminPassword", out var raw) || raw.Length < 2 || raw[0] != '"' || raw[^1] != '"') return null;
        var password = PalWorldIniDocument.Unquote(raw);
        return string.IsNullOrWhiteSpace(password) || password.Any(char.IsControl) ? null : password;
    }

    internal static int? ReadPort(PalWorldIniDocument settings)
    {
        if (!settings.TryGetValue("RESTAPIPort", out var rawPort)) return 8212;
        return int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535
            ? port : null;
    }

    internal void ResetConfiguration() => _configuration = null;

    private static string? ReadString(JsonElement element, params string[] names)
    {
        if (!TryGet(element, out var value, names)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static double? ReadDouble(JsonElement element, params string[] names)
    {
        if (!TryGet(element, out var value, names)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        return double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) ? number : null;
    }

    private static int? ReadInt(JsonElement element, params string[] names)
    {
        var number = ReadDouble(element, names);
        return number is null ? null : Convert.ToInt32(number.Value, CultureInfo.InvariantCulture);
    }

    private static bool TryGet(JsonElement element, out JsonElement value, params string[] names)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (names.Any(name => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
