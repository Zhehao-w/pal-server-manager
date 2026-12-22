using System.Diagnostics;
using System.Net.NetworkInformation;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public static class SteamWorldInitializer
{
    // Only called after explicit confirmation for a newly installed, empty server.
    public static async Task InitializeAsync(AppPaths app, string root, ServerConfigurationCheck check, int port, string password,
        IProgress<string> progress, CancellationToken ct)
    {
        var context = PalContext.ForRegisteredServer(app, RegisteredServer.Create("初始化", root));
        var paths = context.ServerPaths;
        var processes = new ServerProcessService(context, new LoggingService(context));
        var provider = new SteamCmdProvider();
        var cmd = provider.GetSteamCmdRoot(root);
        if (cmd is null || !provider.IsApproved(root, cmd) || SteamCmdProvider.IsUpdatePending(root))
            throw new InvalidOperationException("请先确认 SteamCMD 并完成安装。");
        provider.InspectInstallation(root);
        void RequireEmpty()
        {
            processes.RequireStopped();
            if (Directory.Exists(paths.SaveRoot) && Directory.EnumerateFileSystemEntries(paths.SaveRoot).Any())
                throw new InvalidOperationException("已发现存档，请重新检查并接入，不能重复初始化。");
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port))
                throw new InvalidOperationException("REST 端口已被占用，请换一个端口。");
        }
        RequireEmpty();
        await ServerConfigurationService.RepairSetupAsync(paths, check, port, password, ct);
        RequireEmpty();
        ct.ThrowIfCancellationRequested();
        progress.Report("正在首次启动，等待世界创建。取消只停止等待，不会强制结束 PalServer。");
        using var launch = Process.Start(new ProcessStartInfo(paths.ServerExe) { WorkingDirectory = root, UseShellExecute = false })
            ?? throw new InvalidOperationException("无法启动 PalServer。");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        var rest = new PalRestApiService(context, http);
        var started = DateTime.UtcNow;
        var end = started.AddMinutes(5);
        while (DateTime.UtcNow < end)
        {
            await Task.Delay(2000, ct);
            if (!(await processes.GetSnapshotAsync(ct)).IsRunning)
            {
                if (launch.HasExited && DateTime.UtcNow - started > TimeSpan.FromSeconds(30))
                    throw new InvalidOperationException("PalServer 已退出，请检查服务器日志后重试。");
                continue;
            }
            ServerInfo info;
            try { info = await rest.GetInfoAsync(ct); }
            catch (Exception error) when (error is HttpRequestException or TimeoutException or IOException) { continue; }
            if (!Guid.TryParseExact(info.WorldGuid, "N", out _) || !Directory.Exists(Path.Combine(paths.ActivePath, info.WorldGuid)))
                continue;
            var world = new WorldDiscoveryService(paths);
            progress.Report("正在保存首个世界并核对世界 UID…");
            await rest.SaveAsync(ct);
            while (DateTime.UtcNow < end && !File.Exists(Path.Combine(paths.ActivePath, info.WorldGuid, "Level.sav")))
                await Task.Delay(1000, ct);
            if (!string.Equals(world.DiscoverActive()?.WorldUid, info.WorldGuid, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals((await rest.GetInfoAsync(ct)).WorldGuid, info.WorldGuid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("无法确认首个世界的身份，未发送关服指令。");
            progress.Report("已保存，等待正常关服…");
            await rest.ShutdownAsync(5, "Initial world saved.", ct);
            await processes.WaitForExitAsync(TimeSpan.FromMinutes(2), ct);
            return;
        }
        throw new TimeoutException("首个世界初始化超时，请检查 PalServer 窗口。");
    }
}
