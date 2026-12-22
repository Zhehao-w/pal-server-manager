using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;
using HaoHaoTianTian.PalHR.Models;

namespace HaoHaoTianTian.PalHR.Services;

public sealed record SteamCmdInstallation(string ServerExe, string BuildId);
public sealed record SteamCmdUpdateStatus(string InstalledBuildId, string? AvailableBuildId, bool? UpdateAvailable);

public sealed class SteamCmdProvider
{
    public const string AppId = "2394010";
    private const string PendingName = ".pal-manager-steamcmd.pending";
    private const string ManagedName = ".pal-manager-steamcmd";
    private static readonly HttpClient Download = new() { Timeout = TimeSpan.FromMinutes(2) };
    private static readonly SemaphoreSlim Operations = new(1, 1);
    private readonly SafeFileService _files = new();
    private readonly Func<string, IEnumerable<string>, TimeSpan, CancellationToken, Task<string>> _run;
    public SteamCmdProvider() : this(RunAsync) { }
    internal SteamCmdProvider(Func<string, IEnumerable<string>, TimeSpan, CancellationToken, Task<string>> run) => _run = run;

    private static string Exe(string root) => Path.Combine(root, "steamcmd.exe");
    public static bool IsUpdatePending(string serverRoot) => File.Exists(Path.Combine(serverRoot, PendingName));

    public async Task InstallSteamCmdAsync(string steamCmdRoot, CancellationToken ct = default)
    {
        await Operations.WaitAsync(ct);
        try { await InstallSteamCmdCoreAsync(Root(steamCmdRoot), ct); }
        finally { Operations.Release(); }
    }

    private async Task InstallSteamCmdCoreAsync(string root, CancellationToken ct)
    {
        if (File.Exists(Exe(root))) return;
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new InvalidOperationException("请选择空目录，或选择已有 steamcmd.exe 的目录。");
        Directory.CreateDirectory(root);
        var temp = Path.Combine(root, $".steamcmd-bootstrap-{Guid.NewGuid():N}.tmp");
        try
        {
            using var response = await Download.GetAsync("https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip",
                HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps ||
                response.RequestMessage.RequestUri.Host != "steamcdn-a.akamaihd.net")
                throw new InvalidDataException("SteamCMD 的下载地址发生了意外变化。");
            using var downloadTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            downloadTimeout.CancelAfter(TimeSpan.FromMinutes(2));
            await using var source = await response.Content.ReadAsStreamAsync(downloadTimeout.Token);
            using var bytes = new MemoryStream();
            var buffer = new byte[65536];
            int read;
            while ((read = await source.ReadAsync(buffer, downloadTimeout.Token)) > 0)
            {
                if (bytes.Length + read > 32 * 1024 * 1024) throw new InvalidDataException("SteamCMD ZIP 大小不符合预期。");
                bytes.Write(buffer, 0, read);
            }
            bytes.Position = 0;
            using var archive = new ZipArchive(bytes, ZipArchiveMode.Read);
            var exe = archive.Entries.SingleOrDefault(entry => entry.FullName.Equals("steamcmd.exe", StringComparison.OrdinalIgnoreCase));
            if (exe is null || exe.Length is < 2 or > 32 * 1024 * 1024) throw new InvalidDataException("官方 ZIP 未提供有效的 steamcmd.exe。");
            await using (var unpacked = exe.Open())
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await unpacked.CopyToAsync(output, downloadTimeout.Token);
                await output.FlushAsync(downloadTimeout.Token);
                if (output.Length != exe.Length) throw new InvalidDataException("SteamCMD 下载未完成。");
            }
            using (var stream = File.OpenRead(temp))
                if (stream.ReadByte() != 'M' || stream.ReadByte() != 'Z') throw new InvalidDataException("SteamCMD 文件无效。");
            File.Move(temp, Exe(root), overwrite: false);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public string? GetSteamCmdRoot(string serverRoot)
    {
        var root = Root(serverRoot);
        string? Read(string name)
        {
            var marker = Path.Combine(root, name);
            if (!File.Exists(marker)) return null;
            if ((File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 || new FileInfo(marker).Length > 32768)
                throw new InvalidDataException("SteamCMD 安装记录无效。");
            return Root(File.ReadAllText(marker).Trim());
        }
        var managed = Read(ManagedName);
        var pending = Read(PendingName);
        if (managed is not null && pending is not null && !PathEqual(managed, pending))
            throw new InvalidOperationException("SteamCMD 安装记录不一致。");
        return managed ?? pending;
    }

    public SteamCmdInstallation InspectInstallation(string serverRoot)
    {
        var root = Root(serverRoot);
        if (!File.Exists(Path.Combine(root, ManagedName)))
            throw new InvalidOperationException("此目录不是由本管理器安装的 SteamCMD 专用服务器。");
        return InspectFiles(root);
    }

    private static SteamCmdInstallation InspectFiles(string root)
    {
        var paths = new ServerPaths(root);
        if (!File.Exists(paths.ServerExe) ||
            (!File.Exists(paths.ShippingExe) && !File.Exists(paths.ShippingCmdExe)))
            throw new InvalidOperationException("未找到完整的 PalServer 安装。");
        var manifest = Path.Combine(root, "steamapps", $"appmanifest_{AppId}.acf");
        if (!File.Exists(manifest) || new FileInfo(manifest).Length > 1024 * 1024)
            throw new InvalidOperationException("SteamCMD 未写入有效的安装清单。");
        var app = ParseVdf(File.ReadAllText(manifest)).GetValueOrDefault("AppState") as Dictionary<string, object>;
        var flags = app?.GetValueOrDefault("StateFlags") as string;
        var build = app?.GetValueOrDefault("buildid") as string;
        if (app?.GetValueOrDefault("appid") as string != AppId ||
            !int.TryParse(flags, out var state) || state != 4 || !ulong.TryParse(build, out var id) || id == 0)
            throw new InvalidOperationException("SteamCMD 没有确认 PalServer 已完整安装。");
        return new(paths.ServerExe, build!);
    }

    public async Task<SteamCmdInstallation> InstallOrUpdatePalServerAsync(string steamCmdRoot, string serverRoot, CancellationToken ct = default, string? expectedBuild = null)
    {
        var (cmd, root) = Separate(steamCmdRoot, serverRoot);
        if (expectedBuild is not null && (!ulong.TryParse(expectedBuild, out var expected) || expected == 0))
            throw new ArgumentException("预期的 Steam 构建号无效。");
        await Operations.WaitAsync(ct);
        try
        {
            var pending = Path.Combine(root, PendingName);
            var managed = Path.Combine(root, ManagedName);
            var existing = File.Exists(managed);
            var recovering = File.Exists(pending);
            if (!existing && !recovering && Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
                throw new InvalidOperationException("请选择空的服务器目录。不能覆盖 Steam 客户端安装或其他现有文件。");
            var binding = GetSteamCmdRoot(root);
            if (binding is not null && !PathEqual(binding, cmd))
                throw new InvalidOperationException("此服务器已绑定到另一个 SteamCMD 目录。");
            RequireStopped(root);
            await InstallSteamCmdCoreAsync(cmd, ct);
            Directory.CreateDirectory(root);
            if (!recovering)
                await _files.WriteBytesAsync(pending, System.Text.Encoding.UTF8.GetBytes(cmd), cancellationToken: ct, createOnly: true);
            RequireStopped(root);
            var args = new List<string> { "+force_install_dir", root, "+login", "anonymous", "+app_update", AppId };
            if (!existing || recovering) args.Add("validate");
            args.Add("+quit");
            var output = await _run(cmd, args, TimeSpan.FromMinutes(90), ct);
            if (!Regex.IsMatch(output, @"(?im)^\s*(?:Success!\s+App\s+'2394010'\s+(?:fully installed|already up to date)\.?)"))
                throw new InvalidOperationException("SteamCMD 未确认安装或更新成功。请重试；完成前请勿启动服务器。");
            var installation = InspectFiles(root);
            if (expectedBuild is not null && ulong.Parse(installation.BuildId) < ulong.Parse(expectedBuild))
                throw new InvalidOperationException("安装清单仍未达到需要的 Steam 构建号；请稍后重试。");
            Directory.CreateDirectory(new ServerPaths(root).SavedRoot);
            await _files.WriteTextAsync(managed, cmd, cancellationToken: ct);
            File.Delete(pending);
            return installation;
        }
        finally { Operations.Release(); }
    }

    public async Task<SteamCmdUpdateStatus> CheckForUpdateAsync(string steamCmdRoot, string serverRoot, CancellationToken ct = default)
    {
        var (cmd, root) = Separate(steamCmdRoot, serverRoot);
        await Operations.WaitAsync(ct);
        try
        {
            var installed = InspectInstallation(root);
            if (IsUpdatePending(root) || !File.Exists(Exe(cmd)) || GetSteamCmdRoot(root) is not { } bound || !PathEqual(bound, cmd)) return new(installed.BuildId, null, null);
            string? available;
            try
            {
                var output = await _run(cmd, ["+login", "anonymous", "+app_info_update", "1", "+app_info_print", AppId, "+quit"],
                    TimeSpan.FromMinutes(2), ct);
                available = ParsePublicBuild(output);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            { available = null; }
            if (available is null || ulong.Parse(available) < ulong.Parse(installed.BuildId))
                return new(installed.BuildId, null, null);
            return new(installed.BuildId, available, ulong.Parse(available) > ulong.Parse(installed.BuildId));
        }
        finally { Operations.Release(); }
    }

    internal static string? ParsePublicBuild(string output)
    {
        var start = Regex.Match(output, "(?m)^\\s*\"" + AppId + "\"\\s*\\{");
        if (!start.Success) return null;
        Dictionary<string, object>? node = ParseVdf(output[start.Index..], firstOnly: true);
        foreach (var key in new[] { AppId, "depots", "branches", "public" })
            node = node?.GetValueOrDefault(key) as Dictionary<string, object>;
        var value = node?.GetValueOrDefault("buildid") as string;
        return ulong.TryParse(value, out var id) && id > 0 ? value : null;
    }

    private static Dictionary<string, object> ParseVdf(string input, bool firstOnly = false)
    {
        var tokens = Regex.Matches(input, "\"((?:\\\\.|[^\"\\\\])*)\"|([{}])");
        var i = 0;
        Dictionary<string, object> Read(bool nested, int depth)
        {
            if (depth > 64) throw new InvalidDataException("Steam 安装清单层级无效。");
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            while (i < tokens.Count)
            {
                var key = tokens[i++];
                if (nested && key.Value == "}") return result;
                if (!key.Groups[1].Success || i >= tokens.Count) break;
                var value = tokens[i++];
                if (value.Value == "{") result[key.Groups[1].Value] = Read(true, depth + 1);
                else if (value.Groups[1].Success) result[key.Groups[1].Value] = value.Groups[1].Value;
                else break;
                if (!nested && firstOnly) return result;
            }
            if (nested) throw new InvalidDataException("Steam 安装清单不完整。");
            return result;
        }
        return Read(false, 0);
    }

    private static async Task<string> RunAsync(string cmd, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var settings = new ProcessStartInfo(Exe(cmd)) { WorkingDirectory = cmd, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in args) settings.ArgumentList.Add(arg);
        using var process = Process.Start(settings) ?? throw new InvalidOperationException("无法启动 SteamCMD。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var stdout = ReadTailAsync(process.StandardOutput, deadline.Token);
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
            try { await Task.WhenAll(stdout, stderr); } catch (OperationCanceledException) { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("SteamCMD 等待超时。");
        }
    }

    private static async Task<string> ReadTailAsync(StreamReader reader, CancellationToken ct)
    {
        const int max = 1024 * 1024;
        var text = new System.Text.StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            text.Append(buffer, 0, count);
            if (text.Length > max) text.Remove(0, text.Length - max);
        }
        return text.ToString();
    }

    private static void RequireStopped(string root)
    {
        if (File.Exists(Path.Combine(root, "PalServer.exe")) && ServerProcessService.GetSnapshot(new ServerPaths(root)).IsRunning)
            throw new InvalidOperationException("请先关闭此 PalServer，再更新服务器文件。");
    }

    private static string Root(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Contains('"') || path.Any(char.IsControl) ||
            path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part.StartsWith('+')))
            throw new ArgumentException("请输入完整的本地 Windows 目录。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (root.StartsWith(@"\\", StringComparison.Ordinal) || PathEqual(root, Path.GetPathRoot(root)!))
            throw new ArgumentException("不能使用网络目录或磁盘根目录。");
        for (string? part = root; part is not null; part = Path.GetDirectoryName(part))
        {
            try { if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw new IOException("不能使用链接或重定向目录。"); }
            catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
        }
        for (string? part = root; part is not null; part = Path.GetDirectoryName(part))
            if (File.Exists(Path.Combine(part, "steam.exe")) ||
                (Path.GetFileName(part).Equals("common", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(Path.GetFileName(Path.GetDirectoryName(part)), "steamapps", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("请选择 Steam 客户端库之外的独立目录。");
        return root;
    }

    private static (string Cmd, string Server) Separate(string cmd, string server)
    {
        var a = Root(cmd);
        var b = Root(server);
        if (PathEqual(a, b) || b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("SteamCMD 与 PalServer 必须使用不同、互不包含的目录。");
        return (a, b);
    }
    private static bool PathEqual(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
