using System.Security.Cryptography;

namespace HaoHaoTianTian.PalHR.Services;

internal static class FileTreeService
{
    internal static void RejectReparseTree(string root) { foreach (var _ in Walk(root)) { } }

    internal static IEnumerable<(string Path, bool IsDirectory)> Walk(string root)
    {
        PathSafety.RejectReparse(root);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            PathSafety.RejectReparse(folder);
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("数据目录包含链接或重解析点。");
                bool directory = (attributes & FileAttributes.Directory) != 0;
                if (directory) pending.Push(path);
                yield return (path, directory);
            }
        }
    }

    internal static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static bool HashMapsEqual(IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> actual) =>
        expected.Count == actual.Count && expected.All(pair => actual.TryGetValue(pair.Key, out var hash) &&
            string.Equals(hash, pair.Value, StringComparison.OrdinalIgnoreCase));

    // Delete only inventoried files. Non-recursive directory removal leaves late arrivals intact.
    internal static void DeleteKnownTree(string root, IReadOnlySet<string> known)
    {
        var tree = Walk(root).ToList();
        var files = tree.Where(x => !x.IsDirectory).Select(x => x.Path).ToList();
        if (files.Count != known.Count ||
            files.Any(file => !known.Contains(Path.GetRelativePath(root, file).Replace('\\', '/'))))
            throw new InvalidOperationException("目录内容已变化，已停止清理。");
        foreach (var file in files) File.Delete(file);
        foreach (var folder in tree.Where(x => x.IsDirectory).Reverse()) Directory.Delete(folder.Path);
        Directory.Delete(root);
    }

    internal static void Copy(string source, string destination, CancellationToken ct, Action<string>? copied = null, bool overwrite = false)
    {
        PathSafety.RejectReparse(source);
        PathSafety.RejectReparse(destination);
        void CopyFile(string file, string target)
        {
            ct.ThrowIfCancellationRequested();
            File.Copy(file, target, overwrite);
            copied?.Invoke(target);
        }
        if (File.Exists(source)) { CopyFile(source, destination); return; }
        Directory.CreateDirectory(destination);
        foreach (var (path, directory) in Walk(source))
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(destination, Path.GetRelativePath(source, path));
            if (directory) Directory.CreateDirectory(target);
            else CopyFile(path, target);
        }
    }

    internal static void EnsureCapacity(string destination, long size, Func<string, long, bool>? probe = null)
    {
        var required = checked(size + Math.Max(8L * 1024 * 1024, size / 20));
        if (!(probe?.Invoke(destination, required) ??
            new DriveInfo(Path.GetPathRoot(Path.GetFullPath(destination))!).AvailableFreeSpace >= required))
            throw new IOException($"目标空间不足，至少需要 {required:N0} 字节。目录 {destination}");
    }
}
