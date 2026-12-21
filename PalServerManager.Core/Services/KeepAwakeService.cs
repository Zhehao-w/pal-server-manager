using System.Diagnostics;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed class KeepAwakeService(PalContext context, ServerProcessService processes, LoggingService log)
{
    private readonly SemaphoreSlim _bindingGate = new(1, 1);
    private readonly object _watcherSync = new();
    private Task? _watcher;
    private int _boundPid;

    // A remembered PID alone is not a health check: the helper may have exited,
    // or another Manager session may own the binding.
    public bool IsProtectionActive
    {
        get
        {
            var pid = Volatile.Read(ref _boundPid);
            return pid > 0 && HasReadySignal(pid);
        }
    }

    public async Task EnsureRunningAsync(CancellationToken cancellationToken = default)
    {
        if (!await EnsureCurrentBindingAsync(cancellationToken)) return;
        lock (_watcherSync)
        {
            if (_watcher is null || _watcher.IsCompleted)
                _watcher = WatchServerProcessAsync();
        }
    }

    private async Task<bool> EnsureCurrentBindingAsync(CancellationToken cancellationToken)
    {
        await _bindingGate.WaitAsync(cancellationToken);
        try
        {
            var server = await processes.GetSnapshotAsync(cancellationToken);
            if (!server.IsRunning)
            {
                Volatile.Write(ref _boundPid, 0);
                return false;
            }

            var preferredPid = SelectServerPid(server);
            if (HasReadySignal(preferredPid))
            {
                Volatile.Write(ref _boundPid, preferredPid);
                return true;
            }

            Volatile.Write(ref _boundPid, 0);
            var nativePath = context.AppPaths.KeepAwakeExecutable;
            if (!File.Exists(nativePath))
                throw new FileNotFoundException("缺少原生防睡眠辅助程序 PalServer-KeepAwake.exe。", nativePath);
            try
            {
                using var helper = Process.Start(new ProcessStartInfo(nativePath, $"--pid {preferredPid}")
                {
                    WorkingDirectory = context.AppPaths.InstallRoot,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                if (helper is null) throw new InvalidOperationException("无法创建防睡眠辅助进程。");
                var startup = Stopwatch.StartNew();
                while (!HasReadySignal(preferredPid))
                {
                    if (helper.HasExited && helper.ExitCode != 0)
                        throw new InvalidOperationException($"原生防睡眠辅助程序启动失败，退出代码 {helper.ExitCode}。");
                    if (startup.Elapsed >= TimeSpan.FromMilliseconds(1500))
                        throw new InvalidOperationException("原生防睡眠辅助程序未确认生效。");
                    await Task.Delay(50, cancellationToken);
                }
                Volatile.Write(ref _boundPid, preferredPid);
                return true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await log.WriteAsync($"Native keep-awake helper could not start for PalServer PID {preferredPid}: {exception.Message}", cancellationToken);
                throw;
            }
        }
        finally
        {
            _bindingGate.Release();
        }
    }

    private async Task WatchServerProcessAsync()
    {
        while (true)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                if (!await EnsureCurrentBindingAsync(CancellationToken.None)) return;
            }
            catch (Exception exception)
            {
                try { await log.WriteAsync($"Native keep-awake rebind check failed: {exception.Message}", CancellationToken.None); }
                catch { }
            }
        }
    }

    private static bool HasReadySignal(int pid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            // Never keep this handle between checks: the event must disappear
            // automatically when its helper dies without a clean shutdown.
            if (!EventWaitHandle.TryOpenExisting($@"Local\PalServerKeepAwakeReady-v3-{pid}", out var ready))
                return false;
            using (ready) return ready.WaitOne(0);
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (WaitHandleCannotBeOpenedException) { return false; }
    }

    private int SelectServerPid(ServerProcessSnapshot snapshot)
    {
        var preferredPaths = new[]
        {
            context.ServerPaths.ShippingExe,
            context.ServerPaths.ShippingCmdExe,
            context.ServerPaths.ServerExe
        }.Select(Path.GetFullPath).ToArray();

        foreach (var preferredPath in preferredPaths)
        {
            foreach (var pid in snapshot.ProcessIds)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    var processPath = process.MainModule?.FileName;
                    if (processPath is not null &&
                        string.Equals(Path.GetFullPath(processPath), preferredPath, StringComparison.OrdinalIgnoreCase))
                        return pid;
                }
                catch { }
            }
        }

        return snapshot.ProcessIds.First();
    }
}
