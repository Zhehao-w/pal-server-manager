using System.Diagnostics;
using System.Net;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public static class SteamServerOptions
{
    private static string OptionsPath(ServerPaths paths) => Path.Combine(paths.ServerRoot, ".pal-manager-launch.txt");

    public static string[] Parse(string text)
    {
        var args = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arg in args)
        {
            var pair = arg.Split('=', 2);
            var valid = pair[0].ToLowerInvariant() switch
            {
                "-port" or "-publicport" => pair.Length == 2 && pair[1].Length <= 5 && pair[1].All(char.IsAsciiDigit) && ushort.TryParse(pair[1], out var port) && port > 0,
                "-publicip" => pair.Length == 2 && IsAddress(pair[1]),
                "-publiclobby" or "-useperfthreads" or "-noasyncloadingthread" or "-usemultithreadfords" => pair.Length == 1,
                _ => false
            };
            if (!valid || !seen.Add(pair[0])) throw new InvalidOperationException("启动参数无效、重复或不在支持列表中。");
        }
        return args;
    }

    private static bool IsAddress(string value) =>
        IPAddress.TryParse(value, out var address) &&
        (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? address.ToString() == value
            : !value.Contains('%') && !value.Contains('['));

    public static string? ReadText(ServerPaths paths)
    {
        var file = OptionsPath(paths);
        if (!File.Exists(file)) return null;
        if (new FileInfo(file).Length > 4096 || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("启动参数文件无效。");
        return File.ReadAllText(file);
    }

    public static string[] Read(ServerPaths paths) => Parse(ReadText(paths) ?? "");

    public static Task SaveEditAsync(ServerPaths paths, string? original, string text) =>
        new SafeFileService().WriteBytesAsync(OptionsPath(paths),
            System.Text.Encoding.UTF8.GetBytes(string.Join(' ', Parse(text))), beforeCommit: () =>
            {
                if (ReadText(paths) != original)
                    throw new InvalidOperationException("启动参数已被其他程序修改，请关闭后重新打开。");
            });

    public static Task SaveAsync(ServerPaths paths, string text, CancellationToken ct) =>
        new SafeFileService().WriteTextAsync(OptionsPath(paths), string.Join(' ', Parse(text)), cancellationToken: ct);

    public static string GamePort(ServerPaths paths) =>
        Read(paths).FirstOrDefault(arg => arg.StartsWith("-port=", StringComparison.OrdinalIgnoreCase)) is { } arg
            ? arg[6..].TrimStart('0') : "8211";

    // Only report a listener when the UDP endpoint belongs to a process from this installation.
    public static async Task<string?> FindListenerAsync(ServerPaths paths)
    {
        var pids = ServerProcessService.GetSnapshot(paths).ProcessIds;
        if (pids.Count == 0) return null;
        var port = GamePort(paths);
        using var netstat = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netstat.exe"), "-ano -p UDP")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
        if (netstat is null) return null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string lines;
        try { lines = await netstat.StandardOutput.ReadToEndAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            if (!netstat.HasExited) netstat.Kill();
            return null;
        }
        foreach (var line in lines.Split('\n'))
        {
            var columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length < 4 || !columns[1].EndsWith(":" + port, StringComparison.Ordinal) ||
                !int.TryParse(columns[^1], out var pid) || !pids.Contains(pid)) continue;
            using var process = Process.GetProcessById(pid);
            var file = process.MainModule?.FileName;
            if (new[] { paths.ServerExe, paths.ShippingExe, paths.ShippingCmdExe }.Contains(file, StringComparer.OrdinalIgnoreCase))
                return file;
        }
        return null;
    }
}
