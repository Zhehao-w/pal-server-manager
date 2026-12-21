using System.Net;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed record ServerConfigurationCheck(
    string SettingsPath, IReadOnlyList<string> Issues, int? RestPort,
    string ConnectionStatus = "仅检查了本地文件，尚未验证服务器实际启动或 REST 连接。")
{
    public bool Passed => Issues.Count == 0;
}

public static class ServerConfigurationService
{
    public static async Task<ServerConfigurationCheck> InspectAsync(ServerPaths paths, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var issues = new List<string>();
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

        int? port = null;
        try
        {
            var ini = await PalWorldIniDocument.LoadAsync(paths.SettingsPath, ct);
            var configuration = PalRestApiService.ReadConfiguration(ini, out var restIssues);
            issues.AddRange(restIssues);
            port = configuration?.Port;
        }
        catch (FileNotFoundException)
        { issues.Add("找不到 PalWorldSettings.ini。首次配置时将服务器根目录的 DefaultPalWorldSettings.ini 复制到 WindowsServer 配置目录，重命名后再修改。"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { issues.Add("无法读取 PalWorldSettings.ini，请检查文件权限。"); }
        catch (InvalidOperationException)
        { issues.Add("无法解析 PalWorldSettings.ini。请检查 OptionSettings=(...) 是否完整、设置项以逗号分隔、双引号是否成对。"); }

        return new(paths.SettingsPath, issues.AsReadOnly(), port);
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
        try
        {
            var info = await rest.GetInfoAsync(ct);
            return check with { ConnectionStatus = string.Equals(info.WorldGuid, expectedWorldUid, StringComparison.OrdinalIgnoreCase)
                ? "已验证：本地 REST 可连接，返回的世界 UID 与当前登记一致。"
                : "REST 有响应，但世界 UID 与当前登记不一致；未确认接入。" };
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        { return check with { ConnectionStatus = "PalServer 正在运行，但 REST 拒绝认证。确认 AdminPassword 及端口；修改 INI 后要正常重启 PalServer。" }; }
        catch (Exception e) when (e is not OperationCanceledException)
        { return check with { ConnectionStatus = "PalServer 正在运行，但本地 REST 尚未验证。确认 REST 已启用、端口未被占用，并正常重启使配置生效。" }; }
    }
}
