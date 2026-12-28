using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed record ServerConfigurationCheck(
    string SettingsPath, IReadOnlyList<string> Issues, int? RestPort,
    string ConnectionStatus = "仅检查了本地配置和端口，尚未验证服务器实际启动或 REST 连接。")
{
    public bool InvalidArguments { get; internal init; }
    public bool UpdatePending { get; internal init; }
    public bool ConnectionFailed { get; internal init; }
    public bool Passed => Issues.Count == 0 && !ConnectionFailed;
    public bool Running { get; init; }
    public bool HasPassword { get; internal init; }
    internal byte[]? Revision { get; init; }
    public bool CanRepair => Revision is not null;
}

public static class ServerConfigurationService
{
    public static async Task<ServerConfigurationCheck> InspectAsync(ServerPaths paths, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var issues = new List<string>();
        var invalidArguments = false;
        var pending = SteamCmdProvider.IsUpdatePending(paths.ServerRoot);
        if (pending)
            issues.Add("SteamCMD 更新未完成，请先通过「服务器安装与更新」重试。");
        try { _ = SteamServerOptions.Read(paths); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            invalidArguments = true;
            issues.Add("启动参数文件不可读或参数无效，请检查「管理设置 → 启动参数」及文件权限。");
        }
        if (!File.Exists(paths.ServerExe))
            issues.Add("找不到 PalServer.exe，请重新定位或在 Steam 验证专用服务器文件。");

        try
        {
            await using var file = File.OpenRead(paths.UserSettingsPath);
        }
        catch (FileNotFoundException) { issues.Add("找不到 GameUserSettings.ini。请先在管理器外运行 PalServer 一次，再正常关服。"); }
        catch (DirectoryNotFoundException) { issues.Add("找不到 GameUserSettings.ini。请先在管理器外运行 PalServer 一次，再正常关服。"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { issues.Add("无法读取 GameUserSettings.ini，请检查文件权限。"); }

        bool? running = null;
        try { running = (await Task.Run(() => ServerProcessService.GetSnapshot(paths), ct)).IsRunning; }
        catch (InvalidOperationException) { issues.Add("无法确认 PalServer 进程状态，请检查运行权限。"); }

        int? port = null;
        byte[]? revision = null;
        var hasPassword = false;
        try
        {
            var bytes = await File.ReadAllBytesAsync(paths.SettingsPath, ct);
            var ini = Parse(bytes);
            PalRestApiService.ReadConfiguration(ini, out var restIssues);
            issues.AddRange(restIssues);
            port = PalRestApiService.ReadPort(ini);
            hasPassword = PalRestApiService.ReadPassword(ini) is not null;
            if (running == false) revision = SHA256.HashData(bytes);
        }
        catch (FileNotFoundException)
        { issues.Add("找不到 PalWorldSettings.ini。首次配置时将服务器根目录的 DefaultPalWorldSettings.ini 复制到 WindowsServer 配置目录，重命名后再修改。"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { issues.Add("无法读取 PalWorldSettings.ini，请检查文件权限。"); }
        catch (DecoderFallbackException) { issues.Add("请将 PalWorldSettings.ini 保存为 UTF-8。"); }
        catch (InvalidOperationException)
        { issues.Add("请检查 PalGameWorldSettings 下的 OptionSettings，确保配置及各键没有重复，括号、逗号和引号完整。"); }

        if (running == false && port is { } restPort && RestListener.IsPortInUse(restPort))
            issues.Add($"REST 端口 {restPort} 已被占用，请换一个端口。");

        return new(paths.SettingsPath, issues.AsReadOnly(), port) { InvalidArguments = invalidArguments, UpdatePending = pending, Revision = revision, HasPassword = hasPassword, Running = running == true };
    }

    public static async Task<ServerConfigurationCheck> InspectSetupAsync(ServerPaths paths, CancellationToken ct = default)
    {
        var check = await InspectAsync(paths, ct);
        try
        {
            await ValidateSetupWorldAsync(paths, ct);
            return check;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return check with { Revision = null, Issues = [.. check.Issues,
                "无法确认当前世界，请检查 SaveGames/0 中的世界 UID 是否唯一且与 DedicatedServerName 一致。"] };
        }
    }

    private static async Task ValidateSetupWorldAsync(ServerPaths paths, CancellationToken ct)
    {
        var active = new WorldDiscoveryService(paths).DiscoverActive();
        if (active is not null && !string.Equals(active.WorldUid, await SaveSlotService.ReadWorldGuidAsync(paths, ct), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("世界 UID 与 DedicatedServerName 不一致。");
    }

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static PalWorldIniDocument Parse(byte[] bytes) =>
        PalWorldIniDocument.Parse(Utf8.GetString(bytes).TrimStart('\uFEFF'), requireWorldSection: true);

    public static async Task RepairSetupAsync(ServerPaths paths, ServerConfigurationCheck check, int port, string password, CancellationToken ct = default)
    {
        await ValidateSetupWorldAsync(paths, ct);
        await RepairAsync(paths, check, port, password, ct);
    }

    internal static async Task RepairAsync(ServerPaths paths, ServerConfigurationCheck check, int port, string password, CancellationToken ct = default)
    {
        if (port is < 1 or > 65535 || password.Any(char.IsControl) ||
            (string.IsNullOrWhiteSpace(password) && (password.Length > 0 || !check.HasPassword)))
            throw new InvalidOperationException("请检查端口和管理员密码。");

        var path = paths.SettingsPath;
        byte[] ReadCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (!check.CanRepair || check.SettingsPath != path || ServerProcessService.GetSnapshot(paths).IsRunning)
                throw new InvalidOperationException("请先正常关服，再重新检查配置。");
            var current = File.ReadAllBytes(path);
            if (!SHA256.HashData(current).AsSpan().SequenceEqual(check.Revision))
                throw new InvalidOperationException("配置已更改，请重新检查。");
            return current;
        }

        var original = ReadCurrent();
        var ini = Parse(original);
        ini.SetValue("RESTAPIEnabled", "True");
        ini.SetValue("RESTAPIPort", port.ToString(CultureInfo.InvariantCulture));
        if (password.Length > 0) ini.SetValue("AdminPassword", PalWorldIniDocument.Quote(password));
        var bytes = Utf8.GetBytes(ini.Render());
        if (original.AsSpan().StartsWith(Encoding.UTF8.Preamble)) bytes = [.. Encoding.UTF8.Preamble, .. bytes];
        if (PalRestApiService.ReadConfiguration(Parse(bytes), out _) is null)
            throw new InvalidOperationException("新配置无效，未写入。");
        await new SafeFileService().WriteBytesAsync(path, bytes, cancellationToken: ct, beforeCommit: () => ReadCurrent());
    }

    internal static async Task RequireLaunchConfigurationAsync(ServerPaths paths, CancellationToken ct)
    {
        var check = await InspectAsync(paths, ct);
        if (!check.Passed)
            throw new InvalidOperationException($"启动配置检查未通过，未启动服务器。{string.Join(" ", check.Issues)} 请打开“检查启动配置”查看处理步骤。");
    }

    internal static async Task<ServerConfigurationCheck> VerifyRunningAsync(
        ServerConfigurationCheck check, PalRestApiService rest, string expectedWorldUid, CancellationToken ct)
    {
        if (!check.Passed) return check;
        rest.ResetConfiguration();
        try
        {
            var info = await rest.GetInfoAsync(ct);
            var matches = string.Equals(info.WorldGuid, expectedWorldUid, StringComparison.OrdinalIgnoreCase);
            return check with { ConnectionFailed = !matches, ConnectionStatus = matches
                ? "已验证：本地 REST 可连接，返回的世界 UID 与当前登记一致。"
                : "REST 有响应，但世界 UID 与当前登记不一致；未确认接入。" };
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        { return check with { ConnectionFailed = true, ConnectionStatus = "PalServer 正在运行，但 REST 拒绝认证。确认 AdminPassword 及端口；修改 INI 后要正常重启 PalServer。" }; }
        catch (Exception e) when (e is not OperationCanceledException)
        { return check with { ConnectionFailed = true, ConnectionStatus = "PalServer 正在运行，但本地 REST 尚未验证。确认 REST 已启用、端口未被占用，并正常重启使配置生效。" }; }
    }
}
