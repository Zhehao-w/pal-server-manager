using System.Diagnostics;
using System.Text.RegularExpressions;

namespace HaoHaoTianTian.PalHR.Services;

internal static class SteamCmdProcess
{
    private static int? _unconfirmedPid;

    internal static async Task<string> RunAsync(string cmd, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct, IProgress<string>? progress = null)
    {
        var settings = new ProcessStartInfo(Path.Combine(cmd, "steamcmd.exe")) { WorkingDirectory = cmd, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in args) settings.ArgumentList.Add(arg);
        if (_unconfirmedPid is { } pid)
        {
            try
            {
                using var previous = Process.GetProcessById(pid);
                if (!previous.HasExited) throw new IOException($"SteamCMD 进程 {pid} 尚未退出。");
            }
            catch (ArgumentException) { }
            _unconfirmedPid = null;
        }
        using var process = Process.Start(settings) ?? throw new InvalidOperationException("无法启动 SteamCMD。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var stdout = ReadTailAsync(process.StandardOutput, deadline.Token, progress);
        var stderr = ReadTailAsync(process.StandardError, deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var output = await stdout;
            var errors = await stderr;
            if (process.ExitCode != 0) throw new InvalidOperationException($"SteamCMD 退出代码 {process.ExitCode}。");
            return output + "\n" + errors;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(stop.Token); }
            catch (OperationCanceledException)
            {
                _unconfirmedPid = process.Id;
                throw new IOException($"SteamCMD 进程 {process.Id} 尚未退出，请检查进程后重试。");
            }
            try { await Task.WhenAll(stdout, stderr); } catch (OperationCanceledException) { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("SteamCMD 等待超时。");
        }
    }

    private static async Task<string> ReadTailAsync(StreamReader reader, CancellationToken ct, IProgress<string>? progress = null)
    {
        const int max = 1024 * 1024;
        var text = new System.Text.StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            text.Append(buffer, 0, count);
            if (progress is not null)
            {
                var match = Regex.Match(new string(buffer, 0, count), @"progress:\s*(\d{1,3}(?:\.\d+)?)", RegexOptions.IgnoreCase);
                if (match.Success) progress.Report($"SteamCMD · 当前阶段进度 {match.Groups[1].Value}%");
            }
            if (text.Length > max) text.Remove(0, text.Length - max);
        }
        return text.ToString();
    }
}
