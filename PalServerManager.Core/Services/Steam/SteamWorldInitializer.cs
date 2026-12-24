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
        var log = new LoggingService(context);
        var processes = new ServerProcessService(context, log);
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
        using var launch = new ServerProcessService.Launch();
        await processes.StartAsync(launch, ct, firstRun: true);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        var rest = new PalRestApiService(context, http);
        var info = await rest.WaitForReadyAsync(processes, TimeSpan.FromMinutes(5), ct);
        progress.Report("正在保存首个世界并核对世界 UID…");
        var slots = new SaveSlotService(context, processes, log, new SafeFileService());
        await rest.SaveFirstWorldAsync(slots, info.WorldGuid, ct);
        progress.Report("已保存，等待正常关服…");
        await rest.ShutdownAsync(5, "Initial world saved.", ct);
        await processes.WaitForExitAsync(TimeSpan.FromMinutes(2), ct);
    }
}
