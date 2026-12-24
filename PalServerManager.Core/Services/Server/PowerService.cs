using System.Diagnostics;

namespace HaoHaoTianTian.PalHR.Services;

public interface IPowerService
{
    Task ScheduleShutdownAsync();
    Task CancelShutdownAsync();
    int SecondsRemaining { get; }
}

public sealed class PowerService : IPowerService
{
    private readonly Func<string, Task<int>> _run;
    private long? _deadline;
    private bool _pending;

    public PowerService() : this(RunWindowsAsync) { }
    internal PowerService(Func<string, Task<int>> run) => _run = run;

    public int SecondsRemaining => _deadline is long end
        ? Math.Max(0, (int)Math.Ceiling((end - Environment.TickCount64) / 1000d)) : 0;

    public Task ScheduleShutdownAsync() => ExecuteAsync(false);
    public Task CancelShutdownAsync() => ExecuteAsync(true);

    private async Task ExecuteAsync(bool cancel)
    {
        if (_pending || cancel != (SecondsRemaining > 0))
            throw new InvalidOperationException("关机状态已变化，请重新确认。");
        _pending = true;
        try
        {
            var start = Environment.TickCount64;
            var code = await _run(cancel ? "/a" : "/s /t 30 /c \"Palworld server shutdown completed.\"");
            if (code != 0)
            {
                if (cancel && code == 1116) _deadline = null;
                throw new InvalidOperationException((cancel ? "未能取消 Windows 关机" : "服务器已停止，Windows 未接受关机请求") + $"（退出码 {code}）。");
            }
            _deadline = cancel ? null : start + 30_000;
        }
        finally { _pending = false; }
    }

    private static async Task<int> RunWindowsAsync(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), arguments)
        {
            UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("无法启动 Windows 关机命令。");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }
}
