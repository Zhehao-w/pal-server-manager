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
                "-port" or "-publicport" => pair.Length == 2 && ushort.TryParse(pair[1], out var port) && port > 0,
                "-publicip" => pair.Length == 2 && IPAddress.TryParse(pair[1], out _),
                "-publiclobby" or "-useperfthreads" or "-noasyncloadingthread" or "-usemultithreadfords" => pair.Length == 1,
                _ => false
            };
            if (!valid || !seen.Add(pair[0])) throw new InvalidOperationException("启动参数无效、重复或不在支持列表中。");
        }
        return args;
    }

    public static string[] Read(ServerPaths paths)
    {
        var file = OptionsPath(paths);
        if (!File.Exists(file)) return [];
        if (new FileInfo(file).Length > 4096 || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("启动参数文件无效。");
        return Parse(File.ReadAllText(file));
    }

    public static Task SaveAsync(ServerPaths paths, string text, CancellationToken ct) =>
        new SafeFileService().WriteTextAsync(OptionsPath(paths), string.Join(' ', Parse(text)), cancellationToken: ct);

    public static string GamePort(ServerPaths paths) =>
        Read(paths).FirstOrDefault(arg => arg.StartsWith("-port=", StringComparison.OrdinalIgnoreCase))?[6..] ?? "8211";

    // Only report a listener when the UDP endpoint belongs to a process from this installation.
    public static async Task<string?> FindListenerAsync(ServerPaths paths)
    {
        var pids = ServerProcessService.GetSnapshot(paths).ProcessIds;
        if (pids.Count == 0) return null;
        var port = GamePort(paths);
        using var netstat = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netstat.exe"), "-ano -p UDP")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
        if (netstat is null) return null;
        var lines = await netstat.StandardOutput.ReadToEndAsync();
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
