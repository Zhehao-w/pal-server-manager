using System.Diagnostics;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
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
    private static int? _unconfirmedPid;
    private static readonly SemaphoreSlim Operations = new(1, 1);
    private readonly SafeFileService _files = new();
    private readonly Func<string, IEnumerable<string>, TimeSpan, CancellationToken, Task<string>> _run;
    private readonly string _install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    private readonly bool _verify;
    public SteamCmdProvider() : this((cmd, args, timeout, ct) => RunAsync(cmd, args, timeout, ct)) => _verify = true;
    internal SteamCmdProvider(string install, Func<string, IEnumerable<string>, TimeSpan, CancellationToken, Task<string>> run)
        : this(run) => _install = Path.TrimEndingDirectorySeparator(install);
    internal SteamCmdProvider(Func<string, IEnumerable<string>, TimeSpan, CancellationToken, Task<string>> run) => _run = run;

    private sealed record DownloadRecord(string Tool, string Operation, string? PreviousBuild, string? ExpectedBuild);
    private const string RelativePrefix = "@manager/";
    private string StorePath(string cmd) => cmd.StartsWith(_install + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        ? RelativePrefix + Path.GetRelativePath(_install, cmd) : cmd;

    private string ExpandPath(string value)
    {
        if (!value.StartsWith(RelativePrefix, StringComparison.Ordinal)) return Root(value, tool: true);
        var expanded = Path.GetFullPath(value[RelativePrefix.Length..], _install);
        if (!expanded.StartsWith(_install + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SteamCMD 相对路径超出管理器目录。");
        return Root(expanded, tool: true);
    }

    private static string Exe(string root) => Path.Combine(root, "steamcmd.exe");
    public static bool IsUpdatePending(string serverRoot) => File.Exists(Path.Combine(serverRoot, PendingName));

    public async Task InstallSteamCmdAsync(string steamCmdRoot, CancellationToken ct = default)
    {
        await Operations.WaitAsync(ct);
        try { await InstallSteamCmdCoreAsync(Root(steamCmdRoot, tool: true), ct); }
        finally { Operations.Release(); }
    }

    private async Task InstallSteamCmdCoreAsync(string root, CancellationToken ct)
    {
        if (File.Exists(Exe(root)))
        {
            if (_verify) await VerifyValveAsync(Exe(root), ct);
            return;
        }
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new InvalidOperationException("请选择空目录，或选择已有 steamcmd.exe 的目录。");
        Directory.CreateDirectory(root);
        var temp = Path.Combine(root, $".steamcmd-bootstrap-{Guid.NewGuid():N}.exe");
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
            if (_verify) await VerifyValveAsync(temp, ct);
            File.Move(temp, Exe(root), overwrite: false);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // Approval lives outside the game directory. Copied registrations cannot authorize a new executable.
    private string Approval(string root, string cmd)
    {
        var key = string.Join("\n", Environment.MachineName, Environment.UserName, root, cmd).ToUpperInvariant();
        return Path.Combine(_install, ".steamcmd-trust", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    }

    public bool IsApproved(string root, string cmd) => !_verify || File.Exists(Approval(root, cmd));
    private async Task ApproveAsync(string root, string cmd, CancellationToken ct)
    {
        if (_verify && !IsApproved(root, cmd)) await _files.WriteTextAsync(Approval(root, cmd), "1", cancellationToken: ct);
    }

    public static bool HasBinding(string root) => IsUpdatePending(root) || File.Exists(Path.Combine(root, ManagedName));

    private static DownloadRecord? ReadRecord(string root)
    {
        var name = IsUpdatePending(root) ? PendingName : ManagedName;
        var path = Path.Combine(root, name);
        if (!File.Exists(path)) return null;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length > 32768)
            throw new InvalidDataException("SteamCMD 安装记录无效。");
        var raw = File.ReadAllText(path).Trim();
        // Earlier previews stored only the absolute tool directory.
        if (!raw.StartsWith('{')) return new(raw, "legacy", null, null);
        var record = JsonSerializer.Deserialize<DownloadRecord>(raw);
        if (record is null || string.IsNullOrWhiteSpace(record.Tool) ||
            record.ExpectedBuild is { } build && (!ulong.TryParse(build, out var id) || id == 0))
            throw new InvalidDataException("SteamCMD 下载记录无效。");
        return record;
    }

    public string? GetSteamCmdRoot(string serverRoot)
    {
        if (SteamDesktopProvenance.IsSteamLibraryInstall(serverRoot)) return null;
        return ReadRecord(Root(serverRoot)) is { } record ? ExpandPath(record.Tool) : null;
    }

    public async Task RequireApprovedToolAsync(string root, string cmd, CancellationToken ct)
    {
        if (GetSteamCmdRoot(root) is not { } current || !PathEqual(current, cmd) ||
            !IsApproved(root, cmd) || !File.Exists(Exe(cmd)))
            throw new InvalidOperationException("请先在服务器设置中重新定位并确认 SteamCMD。");
        if (_verify) await VerifyValveAsync(Exe(cmd), ct);
    }

    public async Task RebindAsync(string serverRoot, string steamCmdRoot, CancellationToken ct = default)
    {
        var (cmd, root) = Separate(steamCmdRoot, serverRoot);
        await Operations.WaitAsync(ct);
        try
        {
            var record = ReadRecord(root) ?? throw new InvalidOperationException("未找到 SteamCMD 安装记录。");
            await InstallSteamCmdCoreAsync(cmd, ct);
            await ApproveAsync(root, cmd, ct);
            var marker = Path.Combine(root, IsUpdatePending(root) ? PendingName : ManagedName);
            await _files.WriteJsonAsync(marker, record with { Tool = StorePath(cmd) }, cancellationToken: ct);
        }
        finally { Operations.Release(); }
    }

    // Use Windows Authenticode policy (including timestamp and chain validation).
    // The file name is passed as data, never interpolated into the PowerShell program.
    private static async Task VerifyValveAsync(string path, CancellationToken ct)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("SteamCMD 不能是链接。");
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        start.Environment["PAL_VERIFY_FILE"] = path;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("""
            $ErrorActionPreference = 'Stop'
            $s = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath $env:PAL_VERIFY_FILE
            if ($s.Status -ne 'Valid' -or $s.SignerCertificate.GetNameInfo('SimpleName', $false) -notin @('Valve','Valve Corp.','Valve Corporation','Valve Corp')) { exit 1 }
            exit 0
            """);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法验证 Valve 签名。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("验证 SteamCMD 数字签名超时。");
        }
        if (process.ExitCode != 0) throw new InvalidDataException("无法验证 SteamCMD 的 Valve 数字签名，未运行。请使用官方工具或选择空目录重新下载。");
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
        return new(paths.ServerExe, ReadManifest(Path.Combine(root, "steamapps", $"appmanifest_{AppId}.acf")));
    }

    internal static string ReadManifest(string manifest)
    {
        if (!File.Exists(manifest) || new FileInfo(manifest).Length > 1024 * 1024)
            throw new InvalidOperationException("SteamCMD 未写入有效的安装清单。");
        var app = ParseVdf(File.ReadAllText(manifest)).GetValueOrDefault("AppState") as Dictionary<string, object>;
        var flags = app?.GetValueOrDefault("StateFlags") as string;
        var build = app?.GetValueOrDefault("buildid") as string;
        if (app?.GetValueOrDefault("appid") as string != AppId ||
            !int.TryParse(flags, out var state) || state != 4 || !ulong.TryParse(build, out var id) || id == 0)
            throw new InvalidOperationException("SteamCMD 没有确认 PalServer 已完整安装。");
        return build!;
    }

    public async Task<SteamCmdInstallation> InstallOrUpdatePalServerAsync(string steamCmdRoot, string serverRoot, CancellationToken ct = default, string? expectedBuild = null, IProgress<string>? progress = null)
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
            var record = ReadRecord(root);
            var binding = record is null ? null : ExpandPath(record.Tool);
            if (recovering && record?.ExpectedBuild is { } minimum &&
                (expectedBuild is null || ulong.Parse(minimum) > ulong.Parse(expectedBuild))) expectedBuild = minimum;
            if (binding is not null && !PathEqual(binding, cmd))
                throw new InvalidOperationException("此服务器已绑定到另一个 SteamCMD 目录。");
            RequireStopped(root);
            progress?.Report("正在准备并验证 Valve SteamCMD…");
            await InstallSteamCmdCoreAsync(cmd, ct);
            await ApproveAsync(root, cmd, ct);
            Directory.CreateDirectory(root);
            var previous = recovering ? record?.PreviousBuild : existing ? InspectFiles(root).BuildId : null;
            var request = new DownloadRecord(StorePath(cmd), recovering ? record!.Operation : existing ? "update" : "install",
                previous, expectedBuild);
            await _files.WriteJsonAsync(pending, request, cancellationToken: ct, createOnly: !recovering);
            progress?.Report(recovering ? "正在恢复下载并校验游戏文件…" : "正在下载 PalServer 文件…");
            RequireStopped(root);
            var args = new List<string> { "+force_install_dir", root, "+login", "anonymous", "+app_update", AppId };
            if (!existing || recovering) args.Add("validate");
            args.Add("+quit");
            var output = _verify
                ? await RunAsync(cmd, args, TimeSpan.FromMinutes(90), ct, progress)
                : await _run(cmd, args, TimeSpan.FromMinutes(90), ct);
            if (!Regex.IsMatch(output, @"(?im)^\s*(?:Success!\s+App\s+'2394010'\s+(?:fully installed|already up to date)\.?)"))
                throw new InvalidOperationException("SteamCMD 未确认安装或更新成功。请重试；完成前请勿启动服务器。");
            progress?.Report("正在核对安装清单和 Build ID…");
            var installation = InspectFiles(root);
            if (ulong.Parse(installation.BuildId) < Math.Max(ulong.Parse(expectedBuild ?? "0"), ulong.Parse(previous ?? "0")))
                throw new InvalidOperationException("安装清单仍未达到需要的 Steam 构建号；请稍后重试。");
            Directory.CreateDirectory(new ServerPaths(root).SavedRoot);
            await _files.WriteTextAsync(managed, StorePath(cmd), cancellationToken: ct);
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
            if (!IsApproved(root, cmd) || IsUpdatePending(root) || !File.Exists(Exe(cmd)) || GetSteamCmdRoot(root) is not { } bound || !PathEqual(bound, cmd)) return new(installed.BuildId, null, null);
            string? available;
            try
            {
                if (_verify) await VerifyValveAsync(Exe(cmd), ct);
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

    private static async Task<string> RunAsync(string cmd, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct, IProgress<string>? progress = null)
    {
        var settings = new ProcessStartInfo(Exe(cmd)) { WorkingDirectory = cmd, UseShellExecute = false,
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

    private static void RequireStopped(string root)
    {
        if (ServerProcessService.GetSnapshot(new ServerPaths(root)).IsRunning)
            throw new InvalidOperationException("请先关闭此 PalServer，再更新服务器文件。");
    }

    private static string Root(string path, bool tool = false)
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
        if (SteamDesktopProvenance.IsSteamLibraryInstall(root, tool))
            throw new InvalidOperationException("请选择 Steam 客户端库之外的独立目录。");
        return root;
    }

    private static (string Cmd, string Server) Separate(string cmd, string server)
    {
        var a = Root(cmd, tool: true);
        var b = Root(server);
        if (PathEqual(a, b) || b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("SteamCMD 与 PalServer 必须使用不同、互不包含的目录。");
        return (a, b);
    }
    private static bool PathEqual(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
