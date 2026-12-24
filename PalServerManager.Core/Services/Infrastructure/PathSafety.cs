namespace HaoHaoTianTian.PalHR.Services;

public static class PathSafety
{
    public static string RequireInside(string root, string path, bool allowRoot = false)
    {
        var fullRoot = Normalize(root);
        var fullPath = Normalize(path);
        if (!Under(fullPath, fullRoot) || !allowRoot && StringComparer.OrdinalIgnoreCase.Equals(fullPath, fullRoot))
            throw new InvalidOperationException($"拒绝不安全的路径：{fullPath}");
        return fullPath;
    }

    public static string RequireChildName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "0" or "." or ".." || name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException($"不安全的停放存档文件夹名称：{name}");
        return name;
    }

    public static void RejectReparse(string path)
    {
        for (string? current = Normalize(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("管理数据路径包含链接或重解析点。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    public static bool PathsEqual(string first, string second) => StringComparer.OrdinalIgnoreCase.Equals(Normalize(first), Normalize(second));
    private static bool Under(string path, string parent) => StringComparer.OrdinalIgnoreCase.Equals(path, parent) ||
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    public static bool Overlaps(string one, string two)
    {
        var a = Normalize(one);
        var b = Normalize(two);
        return Under(a, b) || Under(b, a);
    }
}
