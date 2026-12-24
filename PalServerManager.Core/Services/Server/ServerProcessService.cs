using System.Diagnostics;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed class ServerProcessService(PalContext context, LoggingService log)
{
    private static readonly string[] ProcessNames = ["PalServer", "PalServer-Win64-Shipping-Cmd", "PalServer-Win64-Shipping"];

    public Task<ServerProcessSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => GetSnapshot(), cancellationToken);

    public ServerProcessSnapshot GetSnapshot() => GetSnapshot(context.ServerPaths);

    internal static bool IsServerExecutable(ServerPaths paths, string path) =>
        PathSafety.PathsEqual(path, paths.ServerExe) || PathSafety.PathsEqual(path, paths.ShippingCmdExe) ||
        PathSafety.PathsEqual(path, paths.ShippingExe);

    private static List<Process> FindProcesses(ServerPaths paths, bool retainHandles = false)
    {
        Exception? unknown = null;
        var matched = new List<Process>();
        try
        {
            foreach (var name in ProcessNames)
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    try
                    {
                        // Pin the Windows process object before checking its image. Never reopen by PID to kill.
                        if (retainHandles) _ = process.SafeHandle;
                        var path = process.MainModule?.FileName;
                        if (path is null) throw new InvalidOperationException("无法读取进程路径。");
                        if (IsServerExecutable(paths, path) && (!retainHandles || !process.HasExited)) matched.Add(process);
                        else process.Dispose();
                    }
                    catch (Exception error)
                    {
                        unknown ??= error;
                        process.Dispose();
                    }
                }
            }

            if (unknown is not null)
                throw new InvalidOperationException("无法确认 PalServer 进程状态，请检查运行权限。", unknown);
            return matched;
        }
        catch
        {
            foreach (var process in matched) process.Dispose();
            throw;
        }
    }

    internal static ServerProcessSnapshot GetSnapshot(ServerPaths paths)
    {
        var matched = FindProcesses(paths);
        try
        {
            var ids = matched.Select(p => p.Id).Distinct().Order().ToArray();
            var cpu = matched.Sum(p => TryRead(() => p.TotalProcessorTime.TotalSeconds));
            var memory = matched.Sum(p => TryRead(() => (double)p.WorkingSet64)) / (1024d * 1024d);
            var starts = matched.Select(p => TryRead(() => new DateTimeOffset(p.StartTime))).Where(v => v is not null).Cast<DateTimeOffset>().ToArray();
            return new ServerProcessSnapshot(ids.Length > 0, ids, cpu, memory, starts.Length == 0 ? null : starts.Min());
        }
        finally
        {
            foreach (var process in matched) process.Dispose();
        }
    }

    public void RequireStopped()
    {
        if (GetSnapshot().IsRunning) throw new InvalidOperationException("PalServer 已经在运行。");
    }

    // Retain the original OS handle for this transaction only. A path or PID alone
    // cannot prove that a running server belongs to this launch.
    internal sealed class Launch : IDisposable
    {
        public Process? Root { get; set; }
        public void Dispose() => Root?.Dispose();
    }

    internal async Task StartAsync(Launch launch, CancellationToken cancellationToken, bool firstRun = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (SteamCmdProvider.IsUpdatePending(context.ServerPaths.ServerRoot))
            throw new InvalidOperationException("SteamCMD 更新尚未完成。请先重试更新，再启动。");
        SteamSavedMigrationService.RequirePreviousStopped(context);
        RequireStopped();
        var startInfo = new ProcessStartInfo(context.ServerPaths.ServerExe)
        {
            WorkingDirectory = context.ServerPaths.ServerRoot,
            UseShellExecute = false,
            WindowStyle = firstRun ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden
        };
        foreach (var argument in SteamServerOptions.Read(context.ServerPaths)) startInfo.ArgumentList.Add(argument);
        launch.Root = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 PalServer。");
        if (!firstRun) await log.WriteAsync("Starting PalServer...", cancellationToken);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GetSnapshot().IsRunning) return;
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
        throw new TimeoutException("PalServer 进程在 30 秒内没有出现。 ");
    }

    internal async Task StopLaunchAsync(Launch? launch)
    {
        var root = GetRecoveryRoot(GetSnapshot(), launch);
        if (root is null) return;
        root.Kill(entireProcessTree: true);
        await WaitForExitAsync(TimeSpan.FromSeconds(20));
    }

    internal static Process? GetRecoveryRoot(ServerProcessSnapshot snapshot, Launch? launch)
    {
        var root = launch?.Root;
        if (root is null || root.HasExited)
        {
            if (!snapshot.IsRunning) return null;
        }
        else if (snapshot.ProcessIds.Contains(root.Id)) return root;
        throw new InvalidOperationException("无法确认运行中的服务器属于本次启动，已停止自动恢复并保留事务。");
    }

    public async Task<bool> ForceStopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targets = FindProcesses(context.ServerPaths, retainHandles: true);
        try
        {
            if (targets.Count == 0) return false;
            await log.WriteAsync($"FORCE STOP requested without saving. Process IDs: {string.Join(", ", targets.Select(p => p.Id))}", cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var process in targets)
            {
                // The launcher and shipping processes are individually verified. Do not kill unrelated children.
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
        }
        finally
        {
            foreach (var process in targets) process.Dispose();
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!GetSnapshot().IsRunning)
            {
                await log.WriteAsync("PalServer was force-stopped without saving.", cancellationToken);
                return true;
            }
            await Task.Delay(500, cancellationToken);
        }
        throw new TimeoutException("PalServer 进程在强制关服后仍未退出。 ");
    }

    public async Task WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!GetSnapshot().IsRunning) return;
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
        throw new TimeoutException("PalServer 在限定时间内没有退出。 ");
    }

    private static double TryRead(Func<double> read)
    {
        try { return read(); } catch { return 0; }
    }

    private static T? TryRead<T>(Func<T> read) where T : struct
    {
        try { return read(); } catch { return null; }
    }
}
